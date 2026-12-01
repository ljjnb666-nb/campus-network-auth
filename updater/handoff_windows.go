//go:build windows

package main

import (
	"bytes"
	"crypto/sha256"
	"errors"
	"io"
	"os"
	"path/filepath"
	"strings"
	"syscall"
	"time"

	"chezhi.local/windowsupdater/updatefeed"
	"chezhi.local/windowsupdater/velopackbundle"
)

// leaseDirectories holds each path component open without delete sharing
// before opening its child. Path-based readers cannot reach a substituted
// parent while these handles are held.
func leaseDirectories(root string) (func(), error) {
	if !filepath.IsAbs(root) {
		return nil, errors.New("updater directory must be absolute")
	}
	root = filepath.Clean(root)
	volume := filepath.VolumeName(root)
	if len(volume) != 2 || volume[1] != ':' {
		return nil, errors.New("updater directory must be on a local drive")
	}
	current := volume + string(filepath.Separator)
	components := strings.Split(strings.TrimPrefix(root, current), string(filepath.Separator))
	var handles []syscall.Handle
	closeAll := func() {
		for i := len(handles) - 1; i >= 0; i-- {
			_ = syscall.CloseHandle(handles[i])
		}
	}
	for _, component := range components {
		if component == "" || strings.Contains(component, ":") {
			closeAll()
			return nil, errors.New("unsafe updater directory component")
		}
		current = filepath.Join(current, component)
		p, err := syscall.UTF16PtrFromString(current)
		if err != nil {
			closeAll()
			return nil, err
		}
		h, err := syscall.CreateFile(p, syscall.GENERIC_READ, syscall.FILE_SHARE_READ|syscall.FILE_SHARE_WRITE, nil,
			syscall.OPEN_EXISTING, syscall.FILE_FLAG_BACKUP_SEMANTICS|syscall.FILE_FLAG_OPEN_REPARSE_POINT, 0)
		if err != nil {
			closeAll()
			return nil, err
		}
		handles = append(handles, h)
		var info syscall.ByHandleFileInformation
		if err := syscall.GetFileInformationByHandle(h, &info); err != nil ||
			info.FileAttributes&(syscall.FILE_ATTRIBUTE_DIRECTORY|syscall.FILE_ATTRIBUTE_REPARSE_POINT) != syscall.FILE_ATTRIBUTE_DIRECTORY {
			closeAll()
			return nil, errors.New("unsafe updater directory identity")
		}
	}
	return closeAll, nil
}

// withInstallPayload verifies the cached Setup, extracts its full package
// without executing Setup, and rechecks live publication immediately before
// passing a read-locked package to a synchronous installation adapter.
// The caller owns the updater mutex and supplies the same catalog refresh
// that enforces signature, expiration, channel and the sequence checkpoint.
func withInstallPayload(root string, approved updatefeed.Release, identity velopackbundle.Identity, refresh func() (updatefeed.Catalog, error), apply func(string) error) error {
	closeDirectories, err := leaseDirectories(root)
	if err != nil {
		return err
	}
	defer closeDirectories()

	outerPath := filepath.Join(root, approved.PackageSHA256+".verified.exe")
	outer, err := openReadLocked(outerPath)
	if err != nil {
		return err
	}
	defer outer.Close()
	if err := approved.VerifyPackage(outer); err != nil {
		return err
	}
	if err := publisher(outerPath, approved.PublisherSHA256); err != nil {
		return err
	}
	payload, err := velopackbundle.Payload(outer, approved.Bytes)
	if err != nil {
		return err
	}
	identity.Version = approved.Version
	if err := velopackbundle.ValidateArchive(payload, payload.Size(), identity); err != nil {
		return err
	}

	target, err := os.CreateTemp(root, ".apply-*.nupkg")
	if err != nil {
		return err
	}
	path := target.Name()
	defer os.Remove(path)
	digest := sha256.New()
	_, copyErr := io.Copy(io.MultiWriter(target, digest), payload)
	syncErr := target.Sync()
	if err := errors.Join(copyErr, syncErr, target.Close()); err != nil {
		return err
	}
	input, err := openReadLocked(path)
	if err != nil {
		return err
	}
	defer input.Close()
	asOpened := sha256.New()
	if _, err := io.Copy(asOpened, input); err != nil {
		return err
	}
	if !bytes.Equal(digest.Sum(nil), asOpened.Sum(nil)) {
		return errors.New("extracted package changed before handoff")
	}

	catalog, err := refresh()
	if err != nil {
		return err
	}
	if !time.Now().Before(catalog.Expires) || catalog.Release == nil || *catalog.Release != approved {
		return errors.New("staged update was withdrawn, changed or expired")
	}
	if approved.RolloutPercent > 0 && approved.RolloutPercent < 100 {
		policy, err := evaluateLocalOffer(catalog, root, currentVersion)
		if err != nil {
			return err
		}
		if !policy.Eligible {
			return errors.New("staged update does not apply to this rollout cohort")
		}
	}
	return apply(path)
}
