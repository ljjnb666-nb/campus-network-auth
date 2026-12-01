//go:build windows

// This binary drives synthetic Velopack installers in Windows CI only.
package main

import (
	"bytes"
	"context"
	"crypto/sha256"
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"time"

	"chezhi.local/windowsupdater/installtxn"
	"chezhi.local/windowsupdater/internal/wintransaction"
	"chezhi.local/windowsupdater/velopackbundle"
)

type fixture struct {
	base, scenario string
	journal        string
	original       []byte
	newPackage     string
	lease          *os.File
}

func (f *fixture) holdLease() error {
	root := filepath.Join(f.base, wintransaction.RootName)
	if err := wintransaction.EnsurePrivateDirectory(root); err != nil {
		return err
	}
	lease, err := wintransaction.Acquire(root)
	if err != nil {
		return err
	}
	f.lease = lease
	return nil
}

func (f *fixture) releaseLease() {
	if f.lease != nil {
		_ = f.lease.Close()
		f.lease = nil
	}
}

func (f fixture) updater(pkg string) error {
	if f.lease == nil {
		return errors.New("installer lease required")
	}
	ctx, cancel := context.WithTimeout(context.Background(), 90*time.Second)
	defer cancel()
	c := exec.CommandContext(ctx, filepath.Join(f.base, "installation", "Update.exe"), "apply", "--norestart", "--package", pkg)
	c.Dir = f.base
	c.Stdout = os.Stdout
	c.Stderr = os.Stderr
	return c.Run()
}

func (f fixture) health(label string, fail bool) error {
	target := filepath.Join(f.base, "data", "health.txt")
	if err := os.Remove(target); err != nil && !os.IsNotExist(err) {
		return err
	}
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	defer cancel()
	c := exec.CommandContext(ctx, filepath.Join(f.base, "installation", "current", "VelopackFixture.exe"), "--m10b-fixture")
	c.Dir = f.base
	c.Env = append(os.Environ(), "CHEZHI_M10B_FIXTURE_FAIL_B=0")
	if fail {
		c.Env = append(c.Env, "CHEZHI_M10B_FIXTURE_FAIL_B=1")
	}
	if err := c.Run(); err != nil {
		return err
	}
	actual, err := os.ReadFile(target)
	if err != nil {
		return err
	}
	if !bytes.Equal(actual, append([]byte(label+":"), f.original...)) {
		return errors.New("startup receipt or fixture identity mismatched")
	}
	return nil
}

func (f fixture) oldIdentity() velopackbundle.Identity {
	return velopackbundle.Identity{ID: filepath.Base(f.base), Version: "1.0.0", MainExe: "VelopackFixture.exe"}
}

func (f *fixture) Preflight() error {
	if err := f.holdLease(); err != nil {
		return err
	}
	if err := f.health("A", false); err != nil {
		return err
	}
	installed := filepath.Join(f.base, "installation")
	source, err := os.Open(filepath.Join(installed, "packages", f.oldIdentity().ID+"-1.0.0-full.nupkg"))
	if err != nil {
		return err
	}
	defer source.Close()
	if err := installtxn.RetainRollback(f.journal, source, f.oldIdentity(), os.DirFS(installed)); err != nil {
		return err
	}
	fmt.Println("FIXTURE_INSTALLED_ROLLBACK_PACKAGE_MATCH_PASS")
	return nil
}

func (f *fixture) Apply() error {
	defer f.releaseLease()
	pkg := f.newPackage
	if pkg == "" {
		pkg = filepath.Join(f.base, "bundle-B.nupkg")
	}
	return f.updater(pkg)
}
func (f fixture) VerifyNew() error {
	if f.scenario == "crash" {
		os.Exit(73)
	}
	return f.health("B", f.scenario == "unhealthy")
}
func (f *fixture) Restore() error {
	if err := f.holdLease(); err != nil {
		return err
	}
	defer f.releaseLease()
	old, err := installtxn.OpenRollback(f.journal, os.Open)
	if err != nil {
		return err
	}
	defer old.Close()
	return f.updater(old.Name())
}

func (f fixture) VerifyOld() error {
	old, err := installtxn.OpenRollback(f.journal, os.Open)
	if err != nil {
		return err
	}
	defer old.Close()
	info, err := old.Stat()
	if err != nil {
		return err
	}
	if err := velopackbundle.VerifyInstalled(old, info.Size(), f.oldIdentity(), os.DirFS(filepath.Join(f.base, "installation"))); err != nil {
		return err
	}
	return f.health("A", false)
}

func extractFixtureBundle(base, label string) error {
	release := filepath.Join(base, "release-"+label)
	setups, err := filepath.Glob(filepath.Join(release, "*-win-Setup.exe"))
	if err != nil || len(setups) != 1 {
		return errors.New("expected one fixture Setup")
	}
	packages, err := filepath.Glob(filepath.Join(release, "*-full.nupkg"))
	if err != nil || len(packages) != 1 {
		return errors.New("expected one fixture full package")
	}
	setup, err := os.Open(setups[0])
	if err != nil {
		return err
	}
	defer setup.Close()
	info, err := setup.Stat()
	if err != nil {
		return err
	}
	payload, err := velopackbundle.Payload(setup, info.Size())
	if err != nil {
		return err
	}
	if _, err := velopackbundle.Payload(setup, info.Size()-512); err == nil {
		return errors.New("truncated Setup accepted")
	}
	version := "1.0.0"
	if label == "B" {
		version = "1.1.0"
	}
	if err := velopackbundle.ValidateArchive(payload, payload.Size(), velopackbundle.Identity{
		ID: filepath.Base(base), Version: version, MainExe: "VelopackFixture.exe",
	}); err != nil {
		return err
	}
	reference, err := os.Open(packages[0])
	if err != nil {
		return err
	}
	defer reference.Close()
	referenceHash := sha256.New()
	if _, err := io.Copy(referenceHash, reference); err != nil {
		return err
	}
	bundleHash := sha256.New()
	if _, err := io.Copy(bundleHash, payload); err != nil {
		return err
	}
	if !bytes.Equal(referenceHash.Sum(nil), bundleHash.Sum(nil)) {
		return errors.New("Setup bundle differs from Velopack full package")
	}
	if _, err := payload.Seek(0, io.SeekStart); err != nil {
		return err
	}
	dst, err := os.OpenFile(filepath.Join(base, "bundle-"+label+".nupkg"), os.O_WRONLY|os.O_CREATE|os.O_EXCL, 0600)
	if err != nil {
		return err
	}
	_, copyErr := io.Copy(dst, payload)
	return errors.Join(copyErr, dst.Close())
}

func run() error {
	if (len(os.Args) != 4 && len(os.Args) != 5) || os.Getenv("GITHUB_ACTIONS") != "true" {
		return errors.New("driver is for the isolated Windows CI fixture")
	}
	base, scenario, action := os.Args[1], os.Args[2], os.Args[3]
	var newPackage string
	if len(os.Args) == 5 {
		newPackage = os.Args[4]
		if scenario != "healthy" || action != "install" ||
			!filepath.IsAbs(newPackage) || !strings.HasSuffix(newPackage, ".nupkg") {
			return errors.New("invalid signed handoff fixture package")
		}
	}
	if !strings.HasPrefix(filepath.Base(base), "CheZhiM10BFixture") {
		return errors.New("invalid fixture root")
	}
	if scenario == "bundle" && action == "extract" {
		if err := extractFixtureBundle(base, "A"); err != nil {
			return err
		}
		if err := extractFixtureBundle(base, "B"); err != nil {
			return err
		}
		fmt.Println("FIXTURE_VELOPACK_SETUP_PAYLOAD_MATCH_PASS")
		return nil
	}
	if scenario != "healthy" && scenario != "unhealthy" && scenario != "crash" {
		return errors.New("invalid scenario")
	}
	original, err := os.ReadFile(filepath.Join(base, "data", "identity.txt"))
	if err != nil {
		return err
	}
	path := filepath.Join(base, "journal-"+scenario)
	f := fixture{base: base, scenario: scenario, journal: path, original: original, newPackage: newPackage}
	defer f.releaseLease()
	if action == "recover" && scenario == "crash" {
		err = installtxn.Recover(path, &f)
		if errors.Is(err, installtxn.ErrRecovered) && errors.Is(err, installtxn.ErrInterrupted) {
			fmt.Println("FIXTURE_VELOPACK_INTERRUPTED_PROCESS_RESTORED_PASS")
			return nil
		}
		return fmt.Errorf("interrupted fixture did not recover: %v", err)
	}
	if action != "install" {
		return errors.New("invalid action")
	}
	if _, err := os.Lstat(path); !os.IsNotExist(err) {
		return errors.New("fixture transaction directory already exists")
	}
	if err = wintransaction.EnsurePrivateDirectory(path); err != nil {
		return err
	}
	err = installtxn.Install(path, &f)
	if scenario == "unhealthy" {
		if !errors.Is(err, installtxn.ErrRecovered) {
			return fmt.Errorf("unhealthy fixture did not recover: %v", err)
		}
		fmt.Println("FIXTURE_VELOPACK_AUTOMATIC_ROLLBACK_DPAPI_PASS")
		return nil
	}
	if err != nil {
		return err
	}
	if scenario != "healthy" {
		return errors.New("crash scenario unexpectedly returned")
	}
	fmt.Println("FIXTURE_VELOPACK_A_TO_B_DPAPI_PASS")
	return nil
}

func main() {
	if err := run(); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
}
