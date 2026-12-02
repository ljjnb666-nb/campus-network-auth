package installtxn

import (
	"crypto/sha256"
	"crypto/subtle"
	"encoding/hex"
	"errors"
	"io"
	"io/fs"
	"os"
	"path/filepath"

	"chezhi.local/windowsupdater/velopackbundle"
)

const rollbackPackage = "rollback.nupkg"
const rollbackDigest = "rollback.sha256"
const maxRollbackBytes = 512 << 20

// RetainRollback copies the exact installed release outside Velopack's cache.
// The caller owns the private transaction directory and a lease on the
// quiescent installation. A pending marker must be written only after success.
func RetainRollback(journal string, source *os.File, want velopackbundle.Identity, installed fs.FS) (result error) {
	info, err := source.Stat()
	if err != nil {
		return err
	}
	if !info.Mode().IsRegular() || info.Size() < 1 || info.Size() > maxRollbackBytes {
		return errors.New("invalid local rollback package size or type")
	}
	path := filepath.Join(journal, rollbackPackage)
	retained, err := os.OpenFile(path, os.O_RDWR|os.O_CREATE|os.O_EXCL, 0600)
	if err != nil {
		return err
	}
	defer func() {
		if result != nil {
			result = errors.Join(result, os.Remove(path))
		}
	}()
	hash := sha256.New()
	n, err := io.Copy(io.MultiWriter(retained, hash), io.NewSectionReader(source, 0, info.Size()))
	if err == nil && n != info.Size() {
		err = errors.New("cached rollback package changed while copying")
	}
	if err == nil {
		err = velopackbundle.VerifyInstalled(retained, n, want, installed)
	}
	if err == nil {
		err = retained.Sync()
	}
	if err = errors.Join(err, retained.Close()); err != nil {
		return err
	}
	digestPath := filepath.Join(journal, rollbackDigest)
	digest, err := os.OpenFile(digestPath, os.O_WRONLY|os.O_CREATE|os.O_EXCL, 0600)
	if err != nil {
		return err
	}
	defer func() {
		if result != nil {
			result = errors.Join(result, os.Remove(digestPath))
		}
	}()
	_, writeErr := io.WriteString(digest, hex.EncodeToString(hash.Sum(nil)))
	return errors.Join(writeErr, digest.Sync(), digest.Close())
}

// OpenRollback revalidates the retained package for recovery. open must
// return a stable read handle. The caller keeps it until the installer exits.
func OpenRollback(journal string, open func(string) (*os.File, error)) (*os.File, error) {
	digest, err := open(filepath.Join(journal, rollbackDigest))
	if err != nil {
		return nil, err
	}
	expected, readErr := io.ReadAll(io.LimitReader(digest, sha256.Size*2+1))
	_ = digest.Close()
	raw, decodeErr := hex.DecodeString(string(expected))
	if readErr != nil || decodeErr != nil || len(raw) != sha256.Size {
		return nil, errors.New("rollback digest missing or invalid")
	}
	file, err := open(filepath.Join(journal, rollbackPackage))
	if err != nil {
		return nil, err
	}
	hash := sha256.New()
	n, err := io.Copy(hash, io.LimitReader(file, maxRollbackBytes+1))
	if err != nil || n < 1 || n > maxRollbackBytes || subtle.ConstantTimeCompare(hash.Sum(nil), raw) != 1 {
		_ = file.Close()
		return nil, errors.New("retained rollback package no longer matches its digest")
	}
	if _, err := file.Seek(0, io.SeekStart); err != nil {
		_ = file.Close()
		return nil, err
	}
	return file, nil
}
