//go:build windows

// Package desktopinstall applies full Velopack packages under the shared
// desktop lease. The caller validates the release signature and authorization.
package desktopinstall

import (
	"context"
	"errors"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"time"

	"chezhi.local/windowsupdater/installtxn"
	"chezhi.local/windowsupdater/internal/wintransaction"
	"chezhi.local/windowsupdater/velopackbundle"
	"golang.org/x/sys/windows"
)

type Installation struct {
	root, journal string
	closePaths    func()
}

// Open leases the existing installation and private journal directories.
// The journal must be outside the installation that Velopack can replace.
func Open(root, journal string) (*Installation, error) {
	if !filepath.IsAbs(root) || !filepath.IsAbs(journal) {
		return nil, errors.New("installation and journal must be absolute")
	}
	below, err := filepath.Rel(root, journal)
	if err == nil && below != ".." && !strings.HasPrefix(below, ".."+string(filepath.Separator)) {
		return nil, errors.New("journal must be outside the Velopack installation")
	}
	closeRoot, err := wintransaction.LeaseDirectories(root)
	if err != nil {
		return nil, err
	}
	closeParent, err := wintransaction.LeaseDirectories(filepath.Dir(journal))
	if err != nil {
		closeRoot()
		return nil, err
	}
	if err := wintransaction.EnsurePrivateDirectory(journal); err != nil {
		closeParent()
		closeRoot()
		return nil, err
	}
	closeJournal, err := wintransaction.LeaseDirectories(journal)
	if err != nil {
		closeParent()
		closeRoot()
		return nil, err
	}
	return &Installation{root: root, journal: journal, closePaths: func() {
		closeJournal()
		closeParent()
		closeRoot()
	}}, nil
}

func (i *Installation) Close() { i.closePaths() }

func CheckUpgradeSpace(root, state, previousPath, nextPath string, old, next velopackbundle.Identity) error {
	oldPacked, oldExpanded, err := measurePackage(previousPath, old)
	if err != nil {
		return err
	}
	newPacked, newExpanded, err := measurePackage(nextPath, next)
	if err != nil {
		return err
	}
	// Keep room for the incoming package and expanded files, as well as
	// expansion of the retained release if the upgrade must be undone.
	const volumeOverhead = 8 << 20
	installation := newPacked + newExpanded + oldExpanded + volumeOverhead
	if strings.EqualFold(filepath.VolumeName(root), filepath.VolumeName(state)) {
		return wintransaction.RequireFreeBytes(root, installation+oldPacked)
	}
	if err := wintransaction.RequireFreeBytes(state, oldPacked+volumeOverhead); err != nil {
		return err
	}
	return wintransaction.RequireFreeBytes(root, installation)
}

func measurePackage(path string, identity velopackbundle.Identity) (uint64, uint64, error) {
	closeDirectory, err := wintransaction.LeaseDirectories(filepath.Dir(path))
	if err != nil {
		return 0, 0, err
	}
	defer closeDirectory()
	archive, err := wintransaction.OpenReadLocked(path)
	if err != nil {
		return 0, 0, err
	}
	defer archive.Close()
	info, err := archive.Stat()
	if err != nil {
		return 0, 0, err
	}
	if info.Size() <= 0 || info.Size() > 512<<20 {
		return 0, 0, errors.New("invalid capacity-check package size")
	}
	expanded, err := velopackbundle.ArchiveExpandedSize(archive, info.Size(), identity)
	return uint64(info.Size()), expanded, err
}

func (i *Installation) Retain(sourcePath string, old velopackbundle.Identity) error {
	closePackages, err := wintransaction.LeaseDirectories(filepath.Dir(sourcePath))
	if err != nil {
		return err
	}
	defer closePackages()
	source, err := wintransaction.OpenReadLocked(sourcePath)
	if err != nil {
		return err
	}
	defer source.Close()
	return installtxn.RetainRollback(i.journal, source, old, os.DirFS(i.root))
}

func (i *Installation) Apply(nextPath string, old, next velopackbundle.Identity, output io.Writer) error {
	closePackageDirectory, err := wintransaction.LeaseDirectories(filepath.Dir(nextPath))
	if err != nil {
		return err
	}
	defer closePackageDirectory()
	bundle, err := wintransaction.OpenReadLocked(nextPath)
	if err != nil {
		return err
	}
	defer bundle.Close()
	return i.run(bundle, old, &next, output)
}

func (i *Installation) Restore(old velopackbundle.Identity, output io.Writer) error {
	bundle, err := installtxn.OpenRollback(i.journal, wintransaction.OpenReadLocked)
	if err != nil {
		return err
	}
	defer bundle.Close()
	return i.run(bundle, old, nil, output)
}

// run checks the installer against the preflight-authenticated reference.
// Keep its read handle until Windows has opened the process image.
func (i *Installation) run(bundle *os.File, old velopackbundle.Identity, next *velopackbundle.Identity, output io.Writer) error {
	retained, err := installtxn.OpenRollback(i.journal, wintransaction.OpenReadLocked)
	if err != nil {
		return err
	}
	defer retained.Close()
	info, err := retained.Stat()
	if err != nil {
		return err
	}
	enginePath := filepath.Join(i.root, "Update.exe")
	engine, err := wintransaction.OpenReadLocked(enginePath)
	if err != nil {
		return err
	}
	defer engine.Close()
	if err := velopackbundle.VerifyUpdater(retained, info.Size(), old, engine); err != nil {
		return err
	}
	if next != nil {
		if _, err := engine.Seek(0, io.SeekStart); err != nil {
			return err
		}
		info, err := bundle.Stat()
		if err != nil {
			return err
		}
		// A change to the Velopack engine requires its own recovery procedure.
		// The signed desktop payload can still upgrade the CheZhi Go helper.
		if err := velopackbundle.VerifyUpdater(bundle, info.Size(), *next, engine); err != nil {
			return err
		}
	} else if err := i.restoreMissingManifest(retained, info.Size(), old); err != nil {
		return err
	}
	closeCurrent, err := wintransaction.LeaseDirectories(filepath.Join(i.root, "current"))
	if err != nil {
		return err
	}
	ctx, cancel := context.WithTimeout(context.Background(), 90*time.Second)
	defer cancel()
	cmd := exec.CommandContext(ctx, enginePath, "apply", "--norestart", "--package", bundle.Name())
	cmd.Dir = i.root
	cmd.Stdout, cmd.Stderr = output, output
	if err := cmd.Start(); err != nil {
		closeCurrent()
		return err
	}
	closeCurrent()
	_ = engine.Close()
	return cmd.Wait()
}

// Velopack can be interrupted between moving away the old current directory
// and publishing the new one. Its apply command needs current/sq.version even
// when it is restoring a full package. Publish only a verified manifest and
// let Velopack do the installation and registration work.
func (i *Installation) restoreMissingManifest(retained io.ReaderAt, size int64, old velopackbundle.Identity) error {
	target := filepath.Join(i.root, "current")
	if _, err := os.Lstat(target); err == nil {
		return nil
	} else if !errors.Is(err, os.ErrNotExist) {
		return err
	}
	pending, err := installtxn.NeedsRecovery(i.journal)
	if err != nil {
		return err
	}
	if !pending {
		return errors.New("missing current directory without a pending rollback")
	}
	manifest, err := velopackbundle.RecoveryManifest(retained, size, old)
	if err != nil {
		return err
	}
	staged, err := os.MkdirTemp(i.root, ".recovery-current-*")
	if err != nil {
		return err
	}
	defer os.Remove(staged)
	path := filepath.Join(staged, "sq.version")
	defer os.Remove(path)
	file, err := os.OpenFile(path, os.O_WRONLY|os.O_CREATE|os.O_EXCL, 0600)
	if err != nil {
		return err
	}
	_, writeErr := file.Write(manifest)
	if err := errors.Join(writeErr, file.Sync(), file.Close()); err != nil {
		return err
	}
	source, err := windows.UTF16PtrFromString(staged)
	if err != nil {
		return err
	}
	destination, err := windows.UTF16PtrFromString(target)
	if err != nil {
		return err
	}
	return windows.MoveFileEx(source, destination, windows.MOVEFILE_WRITE_THROUGH)
}

func (i *Installation) VerifyApplied(path string, candidate velopackbundle.Identity) error {
	closePackageDirectory, err := wintransaction.LeaseDirectories(filepath.Dir(path))
	if err != nil {
		return err
	}
	defer closePackageDirectory()
	bundle, err := wintransaction.OpenReadLocked(path)
	if err != nil {
		return err
	}
	defer bundle.Close()
	return i.verifyInstalled(bundle, candidate)
}

// OpenVerifiedProgram pins the application image for process creation.
// The caller holds the ancestry leases for current and the approved package.
func (i *Installation) OpenVerifiedProgram(path string, candidate velopackbundle.Identity) (*os.File, error) {
	bundle, err := wintransaction.OpenReadLocked(path)
	if err != nil {
		return nil, err
	}
	defer bundle.Close()
	return i.openVerifiedProgram(bundle, candidate)
}

func (i *Installation) OpenRestoredProgram(old velopackbundle.Identity) (*os.File, error) {
	bundle, err := installtxn.OpenRollback(i.journal, wintransaction.OpenReadLocked)
	if err != nil {
		return nil, err
	}
	defer bundle.Close()
	return i.openVerifiedProgram(bundle, old)
}

func (i *Installation) openVerifiedProgram(bundle *os.File, candidate velopackbundle.Identity) (*os.File, error) {
	info, err := bundle.Stat()
	if err != nil {
		return nil, err
	}
	if err := velopackbundle.ValidateArchive(bundle, info.Size(), candidate); err != nil {
		return nil, err
	}
	program, err := wintransaction.OpenReadLocked(filepath.Join(i.root, "current", candidate.MainExe))
	if err != nil {
		return nil, err
	}
	if err := velopackbundle.VerifyProgram(bundle, info.Size(), candidate, program); err != nil {
		program.Close()
		return nil, err
	}
	return program, nil
}

func (i *Installation) VerifyRestored(old velopackbundle.Identity) error {
	bundle, err := installtxn.OpenRollback(i.journal, wintransaction.OpenReadLocked)
	if err != nil {
		return err
	}
	defer bundle.Close()
	return i.verifyInstalled(bundle, old)
}

func (i *Installation) verifyInstalled(bundle *os.File, identity velopackbundle.Identity) error {
	info, err := bundle.Stat()
	if err != nil {
		return err
	}
	return velopackbundle.VerifyInstalled(bundle, info.Size(), identity, os.DirFS(i.root))
}
