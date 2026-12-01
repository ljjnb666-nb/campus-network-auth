//go:build windows

package main

import (
	"bytes"
	"crypto/rand"
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"strings"
	"time"

	"chezhi.local/windowsupdater/installtxn"
	"chezhi.local/windowsupdater/internal/desktopinstall"
	"chezhi.local/windowsupdater/internal/startup"
	"chezhi.local/windowsupdater/internal/wintransaction"
	"chezhi.local/windowsupdater/updatefeed"
	"chezhi.local/windowsupdater/velopackbundle"
	"golang.org/x/sys/windows"
)

// Installation is enabled only in a build explicitly stamped for the
// installed product. Portable candidates can continue to check and stage.
var installProduct string

const (
	desktopProduct = "CheZhiCampus"
	desktopExe     = "CheZhi-LicensedCandidate.exe"
	workerDir      = "worker"
	workerExe      = "CheZhi.Update.exe"
	journalPrefix  = "transaction-"
)

type desktopTransaction struct {
	root, state, payload string
	old, candidate       velopackbundle.Identity
	installation         *desktopinstall.Installation
	lease                *os.File
	receipt              *startup.Receipt
	authorize            func() error
}

func (t *desktopTransaction) lock() error {
	if t.lease != nil {
		return nil
	}
	lease, err := wintransaction.Acquire(t.state)
	if err == nil {
		t.lease = lease
	}
	return err
}

func (t *desktopTransaction) unlock() {
	if t.lease != nil {
		_ = t.lease.Close()
		t.lease = nil
	}
}

func (t *desktopTransaction) Preflight() error {
	rollback := filepath.Join(t.root, "packages", t.old.ID+"-"+t.old.Version+"-full.nupkg")
	if err := t.installation.Retain(rollback, t.old); err != nil {
		return err
	}
	return t.authorize()
}

func (t *desktopTransaction) Apply() error {
	return t.installation.Apply(t.payload, t.old, t.candidate, nil)
}

func (t *desktopTransaction) VerifyNew() error {
	if err := t.installation.VerifyApplied(t.payload, t.candidate); err != nil {
		return err
	}
	current := filepath.Join(t.root, "current")
	closeCurrent, err := wintransaction.LeaseDirectories(current)
	if err != nil {
		return err
	}
	defer closeCurrent()
	program, err := t.installation.OpenVerifiedProgram(t.payload, t.candidate)
	if err != nil {
		return err
	}
	defer program.Close()
	t.unlock()
	t.receipt, err = startup.Start(program.Name(), current, t.candidate.Version, nil, 30*time.Second)
	return err
}

func (t *desktopTransaction) Restore() error {
	if err := t.lock(); err != nil {
		return err
	}
	return t.installation.Restore(t.old, nil)
}

func (t *desktopTransaction) VerifyOld() error {
	return t.installation.VerifyRestored(t.old)
}

func imageSHA(path string) ([]byte, error) {
	image, err := wintransaction.OpenReadLocked(path)
	if err != nil {
		return nil, err
	}
	defer image.Close()
	hash := sha256.New()
	const maxImage = 128 << 20
	size, err := io.Copy(hash, io.LimitReader(image, maxImage+1))
	if err != nil {
		return nil, err
	}
	if size == 0 || size > maxImage {
		return nil, errors.New("invalid update worker image size")
	}
	return hash.Sum(nil), nil
}

func checkDetachedWorker(state, root string) error {
	actual, err := os.Executable()
	if err != nil {
		return err
	}
	worker := filepath.Join(state, workerDir)
	if !strings.EqualFold(filepath.Clean(actual), filepath.Join(worker, workerExe)) {
		return errors.New("installation requires the detached worker in the private transaction directory")
	}
	closeWorker, err := wintransaction.LeaseDirectories(worker)
	if err != nil {
		return err
	}
	defer closeWorker()
	if err := wintransaction.EnsurePrivateDirectory(worker); err != nil {
		return err
	}
	closeCurrent, err := wintransaction.LeaseDirectories(filepath.Join(root, "current"))
	if err != nil {
		return err
	}
	defer closeCurrent()
	detached, err := imageSHA(actual)
	if err != nil {
		return err
	}
	installed, err := imageSHA(filepath.Join(root, "current", workerExe))
	if err != nil {
		return err
	}
	if !bytes.Equal(detached, installed) {
		return errors.New("detached helper is different from the installed helper")
	}
	return nil
}

func awaitDesktopExit(pid uint32, input *os.File, output *os.File) error {
	if installProduct != desktopProduct || pid == 0 || pid == uint32(os.Getpid()) ||
		currentVersion == "" || trustedKeys == "" || minimumSequence == "" {
		return errors.New("install handoff requires a configured desktop updater")
	}
	for _, pipe := range []*os.File{input, output} {
		kind, err := windows.GetFileType(windows.Handle(pipe.Fd()))
		if err != nil || kind != windows.FILE_TYPE_PIPE {
			return errors.New("install handoff requires redirected desktop pipes")
		}
	}
	var ownerSession, workerSession uint32
	if windows.ProcessIdToSessionId(pid, &ownerSession) != nil ||
		windows.ProcessIdToSessionId(uint32(os.Getpid()), &workerSession) != nil || ownerSession != workerSession {
		return errors.New("desktop is outside the update worker session")
	}
	handle, err := windows.OpenProcess(windows.SYNCHRONIZE|windows.PROCESS_QUERY_LIMITED_INFORMATION, false, pid)
	if err != nil {
		return err
	}
	defer windows.CloseHandle(handle)
	local, err := windows.KnownFolderPath(windows.FOLDERID_LocalAppData, windows.KF_FLAG_DEFAULT)
	if err != nil {
		return err
	}
	root, state := filepath.Join(local, desktopProduct), filepath.Join(local, wintransaction.RootName)
	path := make([]uint16, 32768)
	size := uint32(len(path))
	err = windows.QueryFullProcessImageName(handle, 0, &path[0], &size)
	if err != nil || !strings.EqualFold(windows.UTF16ToString(path[:size]), filepath.Join(root, "current", desktopExe)) {
		return errors.New("unexpected desktop executable for installation handoff")
	}
	if err := checkDetachedWorker(state, root); err != nil {
		return err
	}
	return waitForApprovedExit(handle, input, output, 30*time.Second)
}

func waitForApprovedExit(handle windows.Handle, input io.Reader, output io.Writer, timeout time.Duration) error {
	var err error
	if _, err = io.WriteString(output, "READY\n"); err != nil {
		return err
	}
	approved := make(chan bool, 1)
	go func() {
		var command [6]byte
		_, err := io.ReadFull(input, command[:])
		approved <- err == nil && string(command[:]) == "exit\r\n"
	}()
	select {
	case ok := <-approved:
		if !ok {
			return errors.New("desktop did not approve the installation")
		}
	case <-time.After(timeout):
		return errors.New("desktop installation approval timed out")
	}
	status, err := windows.WaitForSingleObject(handle, uint32(timeout.Milliseconds()))
	if err != nil || status != windows.WAIT_OBJECT_0 {
		return errors.New("desktop did not exit normally within the maintenance window")
	}
	var code uint32
	if err := windows.GetExitCodeProcess(handle, &code); err != nil || code != 0 {
		return errors.New("desktop exited without successful shutdown")
	}
	return nil
}

func awaitingRecovery(state string) (bool, error) {
	entries, err := os.ReadDir(state)
	if err != nil {
		return false, err
	}
	for _, entry := range entries {
		if !strings.HasPrefix(entry.Name(), journalPrefix) {
			continue
		}
		path := filepath.Join(state, entry.Name())
		if !entry.IsDir() || entry.Type()&os.ModeSymlink != 0 {
			return false, errors.New("invalid transaction directory")
		}
		if err := wintransaction.EnsurePrivateDirectory(path); err != nil {
			return false, err
		}
		pending, err := installtxn.NeedsRecovery(path)
		if err != nil || pending {
			return pending, err
		}
	}
	return false, nil
}

func installStaged(cache string, release updatefeed.Release, refresh func() (updatefeed.Catalog, error), desktopPID uint32) error {
	if installProduct != desktopProduct {
		return errors.New("this build does not enable desktop installation")
	}
	local, err := windows.KnownFolderPath(windows.FOLDERID_LocalAppData, windows.KF_FLAG_DEFAULT)
	if err != nil {
		return err
	}
	closeLocal, err := wintransaction.LeaseDirectories(local)
	if err != nil {
		return err
	}
	defer closeLocal()
	state, root := filepath.Join(local, wintransaction.RootName), filepath.Join(local, desktopProduct)
	if err := wintransaction.EnsurePrivateDirectory(state); err != nil {
		return err
	}
	closeState, err := wintransaction.LeaseDirectories(state)
	if err != nil {
		return err
	}
	defer closeState()
	closeRoot, err := wintransaction.LeaseDirectories(root)
	if err != nil {
		return err
	}
	defer closeRoot()

	tx := &desktopTransaction{root: root, state: state,
		old:       velopackbundle.Identity{ID: desktopProduct, MainExe: desktopExe, Version: currentVersion},
		candidate: velopackbundle.Identity{ID: desktopProduct, MainExe: desktopExe, Version: release.Version}}
	tx.authorize = func() error { return revalidateInstallOffer(cache, release, refresh) }
	if err := checkDetachedWorker(state, root); err != nil {
		return err
	}

	return withInstallPayload(cache, release, tx.candidate, refresh, func(payload string) error {
		if err := awaitDesktopExit(desktopPID, os.Stdin, os.Stdout); err != nil {
			return err
		}
		if err := tx.lock(); err != nil {
			return err
		}
		defer tx.unlock()
		if pending, err := awaitingRecovery(state); err != nil || pending {
			return errors.Join(errors.New("pending or invalid desktop transaction requires recovery"), err)
		}
		return tx.install(payload)
	})
}

func (t *desktopTransaction) install(payload string) error {
	var random [16]byte
	if _, err := rand.Read(random[:]); err != nil {
		return err
	}
	journal := filepath.Join(t.state, journalPrefix+hex.EncodeToString(random[:]))
	installation, err := desktopinstall.Open(t.root, journal)
	if err != nil {
		return err
	}
	defer installation.Close()
	t.installation, t.payload = installation, payload
	defer func() {
		if t.receipt != nil {
			t.receipt.Abort()
		}
	}()
	if err := installtxn.Install(journal, t); err != nil {
		return err
	}
	if err := t.receipt.Commit(); err != nil {
		return fmt.Errorf("release committed but desktop restart was not confirmed: %w", err)
	}
	return nil
}
