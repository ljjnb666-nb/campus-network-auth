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
	"chezhi.local/windowsupdater/internal/desktopinstall"
	"chezhi.local/windowsupdater/internal/startup"
	"chezhi.local/windowsupdater/internal/wintransaction"
	"chezhi.local/windowsupdater/velopackbundle"
)

type fixture struct {
	base, scenario string
	original       []byte
	newPackage     string
	lease          *os.File
	receipt        *startup.Receipt
	installation   *desktopinstall.Installation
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

func (f fixture) health(label string) error {
	target := filepath.Join(f.base, "data", "health.txt")
	if err := os.Remove(target); err != nil && !os.IsNotExist(err) {
		return err
	}
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	defer cancel()
	c := exec.CommandContext(ctx, filepath.Join(f.base, "installation", "current", "VelopackFixture.exe"), "--m10b-fixture")
	c.Dir = f.base
	c.Env = append(os.Environ(), "CHEZHI_M10B_FIXTURE_FAIL_B=0")
	if err := c.Run(); err != nil {
		return err
	}
	return f.checkIdentity(label)
}

func (f fixture) checkIdentity(label string) error {
	target := filepath.Join(f.base, "data", "health.txt")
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
	if err := f.health("A"); err != nil {
		return err
	}
	installed := filepath.Join(f.base, "installation")
	source := filepath.Join(installed, "packages", f.oldIdentity().ID+"-1.0.0-full.nupkg")
	if err := f.installation.Retain(source, f.oldIdentity()); err != nil {
		return err
	}
	fmt.Println("FIXTURE_INSTALLED_ROLLBACK_PACKAGE_MATCH_PASS")
	return nil
}

func (f fixture) candidatePackage() string {
	if f.newPackage != "" {
		return f.newPackage
	}
	return filepath.Join(f.base, "bundle-B.nupkg")
}

func (f fixture) newIdentity() velopackbundle.Identity {
	identity := f.oldIdentity()
	identity.Version = "1.1.0"
	return identity
}

func (f *fixture) Apply() error {
	if f.scenario == "crash-current-gap" {
		if err := os.Rename(filepath.Join(f.base, "installation", "current"), filepath.Join(f.base, "gap-original-current")); err != nil {
			f.releaseLease()
			return err
		}
		os.Exit(75)
	}
	if f.scenario == "tampered-engine" {
		engine := filepath.Join(f.base, "installation", "Update.exe")
		if err := os.Rename(engine, engine+".verified-fixture"); err != nil {
			f.releaseLease()
			return err
		}
		if err := os.WriteFile(engine, []byte("isolated invalid executable"), 0600); err != nil {
			f.releaseLease()
			return err
		}
	}
	err := f.installation.Apply(f.candidatePackage(), f.oldIdentity(), f.newIdentity(), os.Stdout)
	if err != nil {
		f.releaseLease()
	}
	return err
}

func (f *fixture) verifyCandidateFiles() error {
	defer f.releaseLease()
	return f.installation.VerifyApplied(f.candidatePackage(), f.newIdentity())
}

func (f *fixture) VerifyNew() error {
	if f.scenario == "crash" {
		os.Exit(73)
	}
	if err := f.verifyCandidateFiles(); err != nil {
		return err
	}
	fmt.Println("FIXTURE_VELOPACK_CANDIDATE_FILES_MATCH_PASS")
	for _, name := range []string{"health.txt", "committed.txt"} {
		if err := os.Remove(filepath.Join(f.base, "data", name)); err != nil && !os.IsNotExist(err) {
			return err
		}
	}
	env := append(os.Environ(), "CHEZHI_M10B_FIXTURE_FAIL_B=0")
	if f.scenario == "unhealthy" {
		env = append(env, "CHEZHI_M10B_FIXTURE_FAIL_B=1")
	}
	executable := filepath.Join(f.base, "installation", "current", "VelopackFixture.exe")
	expected := "1.1.0"
	if f.scenario == "wrong-receipt" {
		expected = "1.2.0"
	}
	receipt, err := startup.Start(executable, f.base, expected, env, 30*time.Second)
	if err != nil {
		return err
	}
	if err := f.checkIdentity("B"); err != nil {
		receipt.Abort()
		_ = receipt.Wait(5 * time.Second)
		return err
	}
	f.receipt = receipt
	if f.scenario == "crash-after-receipt" {
		os.Exit(74)
	}
	return nil
}
func (f *fixture) Restore() error {
	deadline := time.Now().Add(5 * time.Second)
	for {
		err := f.holdLease()
		if err == nil {
			break
		}
		if f.scenario != "crash-after-receipt" || !errors.Is(err, wintransaction.ErrDesktopBusy) || !time.Now().Before(deadline) {
			return err
		}
		time.Sleep(50 * time.Millisecond)
	}
	defer f.releaseLease()
	return f.installation.Restore(f.oldIdentity(), os.Stdout)
}

func (f fixture) VerifyOld() error {
	if err := f.installation.VerifyRestored(f.oldIdentity()); err != nil {
		return err
	}
	return f.health("A")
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
	if scenario != "healthy" && scenario != "unhealthy" && scenario != "wrong-receipt" &&
		scenario != "crash" && scenario != "crash-after-receipt" && scenario != "tampered-engine" && scenario != "crash-current-gap" {
		return errors.New("invalid scenario")
	}
	original, err := os.ReadFile(filepath.Join(base, "data", "identity.txt"))
	if err != nil {
		return err
	}
	path := filepath.Join(base, "journal-"+scenario)
	if action == "install" {
		if _, err := os.Lstat(path); !os.IsNotExist(err) {
			return errors.New("fixture transaction directory already exists")
		}
	} else if action != "recover" || scenario == "healthy" || scenario == "unhealthy" || scenario == "wrong-receipt" {
		return errors.New("invalid action")
	}
	installation, err := desktopinstall.Open(filepath.Join(base, "installation"), path)
	if err != nil {
		return err
	}
	defer installation.Close()
	f := fixture{base: base, scenario: scenario, original: original, newPackage: newPackage, installation: installation}
	defer f.releaseLease()
	defer func() {
		if f.receipt != nil {
			f.receipt.Abort()
		}
	}()
	if action == "recover" {
		err = installtxn.Recover(path, &f)
		if errors.Is(err, installtxn.ErrRecovered) && errors.Is(err, installtxn.ErrInterrupted) {
			if scenario == "crash-after-receipt" {
				if _, err := os.Lstat(filepath.Join(base, "data", "committed.txt")); !errors.Is(err, os.ErrNotExist) {
					return errors.New("candidate passed commit gate after transaction process loss")
				}
				fmt.Println("FIXTURE_VELOPACK_LOST_RECEIPT_PARENT_ROLLBACK_PASS")
			} else {
				fmt.Println("FIXTURE_VELOPACK_INTERRUPTED_PROCESS_RESTORED_PASS")
			}
			return nil
		}
		return fmt.Errorf("interrupted fixture did not recover: %v", err)
	}
	err = installtxn.Install(path, &f)
	if scenario == "tampered-engine" {
		if !errors.Is(err, velopackbundle.ErrUpdaterMismatch) || errors.Is(err, installtxn.ErrRecovered) {
			return fmt.Errorf("expected a pending transaction after engine substitution: %v", err)
		}
		if err := f.checkIdentity("A"); err != nil {
			return err
		}
		fmt.Println("FIXTURE_UNTRUSTED_VELOPACK_ENGINE_REFUSED_PASS")
		return nil
	}
	if scenario == "unhealthy" || scenario == "wrong-receipt" {
		if !errors.Is(err, installtxn.ErrRecovered) || !errors.Is(err, startup.ErrInvalidReceipt) {
			return fmt.Errorf("%s fixture did not recover: %v", scenario, err)
		}
		if scenario == "wrong-receipt" {
			fmt.Println("FIXTURE_VELOPACK_WRONG_RECEIPT_ROLLBACK_PASS")
		} else {
			fmt.Println("FIXTURE_VELOPACK_AUTOMATIC_ROLLBACK_DPAPI_PASS")
		}
		return nil
	}
	if err != nil {
		return err
	}
	if scenario != "healthy" {
		return errors.New("crash scenario unexpectedly returned")
	}
	if err := f.receipt.Commit(); err != nil {
		return err
	}
	if err := f.receipt.Wait(5 * time.Second); err != nil {
		return err
	}
	committed, err := os.ReadFile(filepath.Join(base, "data", "committed.txt"))
	if err != nil || string(committed) != "B" {
		return errors.New("candidate did not receive its commit acknowledgment")
	}
	fmt.Println("FIXTURE_VELOPACK_STARTUP_RECEIPT_COMMIT_PASS")
	fmt.Println("FIXTURE_VELOPACK_A_TO_B_DPAPI_PASS")
	return nil
}

func main() {
	if err := run(); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
}
