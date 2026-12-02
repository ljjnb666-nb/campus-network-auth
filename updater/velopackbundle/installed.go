package velopackbundle

import (
	"archive/zip"
	"bytes"
	"crypto/sha256"
	"errors"
	"fmt"
	"io"
	"io/fs"
	"strings"
)

var ErrUpdaterMismatch = errors.New("installed Velopack engine differs from the retained engine")

// RecoveryManifest returns only the validated version manifest from a retained
// package. Velopack needs it to locate an installation after a directory gap.
func RecoveryManifest(src io.ReaderAt, size int64, want Identity) ([]byte, error) {
	if err := ValidateArchive(src, size, want); err != nil {
		return nil, err
	}
	reader, err := zip.NewReader(src, size)
	if err != nil {
		return nil, err
	}
	for _, entry := range reader.File {
		if entry.Name == "lib/app/sq.version" {
			return manifest(entry, want)
		}
	}
	return nil, errors.New("full package lacks the recovery manifest")
}

// VerifyUpdater checks the actual opened Update.exe against the engine in
// an already authenticated full package, including before a rollback.
func VerifyUpdater(src io.ReaderAt, size int64, want Identity, updater io.Reader) error {
	if err := verifyPackageFile(src, size, want, "lib/app/Squirrel.exe", updater); err != nil {
		return errors.Join(ErrUpdaterMismatch, err)
	}
	return nil
}

func VerifyProgram(src io.ReaderAt, size int64, want Identity, program io.Reader) error {
	return verifyPackageFile(src, size, want, "lib/app/"+want.MainExe, program)
}

func VerifyDesktopWorker(src io.ReaderAt, size int64, want Identity, worker io.Reader) error {
	return verifyPackageFile(src, size, want, "lib/app/CheZhi.Update.exe", worker)
}

func verifyPackageFile(src io.ReaderAt, size int64, want Identity, name string, installed io.Reader) error {
	if err := ValidateArchive(src, size, want); err != nil {
		return err
	}
	reader, err := zip.NewReader(src, size)
	if err != nil {
		return err
	}
	for _, entry := range reader.File {
		if entry.Name != name {
			continue
		}
		archive, err := entry.Open()
		if err != nil {
			return err
		}
		defer archive.Close()
		size := int64(entry.UncompressedSize64)
		expected, err := fileDigest(archive, size)
		if err != nil {
			return err
		}
		actual, err := fileDigest(installed, size)
		if err == nil && bytes.Equal(actual, expected) {
			return nil
		}
		return errors.New("installed bytes differ from full package")
	}
	return errors.New("file is absent from full package")
}

// VerifyInstalled compares a Velopack full package to the live version it
// would restore. The caller must hold a private, quiescent installation
// lease that prevents links or concurrent modifications to installed.
func VerifyInstalled(src io.ReaderAt, size int64, want Identity, installed fs.FS) error {
	if err := ValidateArchive(src, size, want); err != nil {
		return err
	}
	reader, err := zip.NewReader(src, size)
	if err != nil {
		return err
	}
	expected := make(map[string]*zip.File, len(reader.File))
	directories := map[string]struct{}{"current": {}}
	for _, entry := range reader.File {
		name, ok := strings.CutPrefix(entry.Name, "lib/app/")
		if !ok {
			continue
		}
		target := "current/" + name
		switch name {
		case want.ID + "_ExecutionStub.exe":
			target = want.ID + ".exe"
		case "Squirrel.exe":
			target = "Update.exe"
		}
		if _, duplicate := expected[target]; duplicate {
			return errors.New("rollback package maps multiple entries to one installed file")
		}
		expected[target] = entry
		for i := strings.LastIndexByte(target, '/'); i >= 0; i = strings.LastIndexByte(target[:i], '/') {
			directories[target[:i]] = struct{}{}
		}
	}
	root, err := fs.ReadDir(installed, ".")
	if err != nil {
		return err
	}
	rootFiles := make(map[string]fs.DirEntry, len(root))
	for _, entry := range root {
		rootFiles[entry.Name()] = entry
	}
	if entry := rootFiles["current"]; entry == nil || !entry.IsDir() {
		return errors.New("missing or linked Velopack current directory")
	}
	for _, name := range []string{want.ID + ".exe", "Update.exe"} {
		if rootFiles[name] == nil || !rootFiles[name].Type().IsRegular() || expected[name] == nil {
			return errors.New("rollback package or installation lacks required Velopack root executable")
		}
		if err := matchInstalledFile(installed, name, expected[name]); err != nil {
			return fmt.Errorf("rollback file %s: %w", name, err)
		}
		delete(expected, name)
	}
	err = fs.WalkDir(installed, "current", func(path string, entry fs.DirEntry, err error) error {
		if err != nil {
			return err
		}
		if entry.IsDir() {
			if _, exists := directories[path]; exists {
				return nil
			}
		} else if entry.Type().IsRegular() {
			if archive := expected[path]; archive != nil {
				if err := matchInstalledFile(installed, path, archive); err != nil {
					return fmt.Errorf("rollback file %s: %w", path, err)
				}
				delete(expected, path)
				return nil
			}
		}
		return fmt.Errorf("unexpected installed path %s", path)
	})
	if err == nil && len(expected) != 0 {
		return errors.New("rollback package contains files missing from the installed build")
	}
	return err
}

func matchInstalledFile(installed fs.FS, name string, entry *zip.File) error {
	opened, err := installed.Open(name)
	if err != nil {
		return err
	}
	defer opened.Close()
	stat, err := opened.Stat()
	size := int64(entry.UncompressedSize64)
	if err != nil || !stat.Mode().IsRegular() || stat.Size() != size {
		return errors.New("unexpected installed file size or type")
	}
	archive, err := entry.Open()
	if err != nil {
		return err
	}
	defer archive.Close()
	archiveDigest, err := fileDigest(archive, size)
	if err != nil {
		return err
	}
	installedDigest, err := fileDigest(opened, size)
	if err != nil {
		return err
	}
	if !bytes.Equal(archiveDigest, installedDigest) {
		return errors.New("installed bytes differ from rollback package")
	}
	return nil
}

func fileDigest(src io.Reader, size int64) ([]byte, error) {
	hash := sha256.New()
	n, err := io.Copy(hash, io.LimitReader(src, size+1))
	if err != nil {
		return nil, err
	}
	if n != size {
		return nil, errors.New("file length changed during validation")
	}
	return hash.Sum(nil), nil
}
