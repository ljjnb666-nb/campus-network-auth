//go:build windows

package main

import (
	"bytes"
	"crypto/sha256"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"time"

	"chezhi.local/windowsupdater/internal/wintransaction"
	"chezhi.local/windowsupdater/updatefeed"
	"chezhi.local/windowsupdater/velopackbundle"
)

// withInstallPayload verifies the cached Setup, extracts its full package
// without executing Setup, and rechecks live publication immediately before
// passing a read-locked package to a synchronous installation adapter.
// The caller owns the updater mutex and supplies the same catalog refresh
// that enforces signature, expiration, channel and the sequence checkpoint.
func withInstallPayload(root string, approved updatefeed.Release, identity velopackbundle.Identity, refresh func() (updatefeed.Catalog, error), apply func(string) error) error {
	closeDirectories, err := wintransaction.LeaseDirectories(root)
	if err != nil {
		return err
	}
	defer closeDirectories()

	outerPath := filepath.Join(root, approved.PackageSHA256+".verified.exe")
	outer, err := wintransaction.OpenReadLocked(outerPath)
	if err != nil {
		if errors.Is(err, os.ErrNotExist) {
			return errors.Join(errPackageIntegrity, err)
		}
		return err
	}
	defer outer.Close()
	if err := approved.VerifyPackage(outer); err != nil {
		return errors.Join(errPackageIntegrity, err)
	}
	if err := verifyReleaseProof(outerPath, approved); err != nil {
		return errors.Join(errPackageIntegrity, err)
	}
	payload, err := velopackbundle.Payload(outer, approved.Bytes)
	if err != nil {
		return errors.Join(errPackageIntegrity, err)
	}
	identity.Version = approved.Version
	if err := velopackbundle.ValidateArchive(payload, payload.Size(), identity); err != nil {
		return errors.Join(errPackageIntegrity, err)
	}
	if err := wintransaction.RequireFreeBytes(root, uint64(payload.Size())); err != nil {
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
	input, err := wintransaction.OpenReadLocked(path)
	if err != nil {
		return err
	}
	defer input.Close()
	asOpened := sha256.New()
	if _, err := io.Copy(asOpened, input); err != nil {
		return err
	}
	if !bytes.Equal(digest.Sum(nil), asOpened.Sum(nil)) {
		return fmt.Errorf("extracted package changed before handoff: %w", errPackageIntegrity)
	}

	if err := revalidateInstallOffer(root, approved, refresh); err != nil {
		return err
	}
	return apply(path)
}

func revalidateInstallOffer(root string, approved updatefeed.Release, refresh func() (updatefeed.Catalog, error)) error {
	catalog, err := refresh()
	if err != nil {
		return err
	}
	return validateInstallCatalog(root, approved, catalog, time.Now())
}

func validateInstallCatalog(root string, approved updatefeed.Release, catalog updatefeed.Catalog, now time.Time) error {
	if !now.Before(catalog.Expires) || catalog.Release == nil || *catalog.Release != approved {
		return fmt.Errorf("staged update was withdrawn, changed or expired: %w", errOfferChanged)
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
	return nil
}
