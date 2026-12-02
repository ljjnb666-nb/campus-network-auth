package main

import (
	"bytes"
	"errors"
	"os"
	"path/filepath"
	"regexp"
	"strings"
	"testing"

	"chezhi.local/windowsupdater/installtxn"
	"chezhi.local/windowsupdater/internal/desktopinstall"
	"chezhi.local/windowsupdater/internal/wintransaction"
	"chezhi.local/windowsupdater/velopackbundle"
	"golang.org/x/sys/windows"
)

// An embedded nil adapter makes any attempted installation or rollback fail.
type diskFullPreflight struct {
	installtxn.Adapter
	retain func() error
}

func (a diskFullPreflight) Preflight() error { return a.retain() }

func isDiskFull(err error) bool {
	return errors.Is(err, windows.ERROR_DISK_FULL) || errors.Is(err, windows.ERROR_HANDLE_DISK_FULL)
}

func hostedTestVolume(t *testing.T) (string, uint64) {
	t.Helper()
	volume := os.Getenv("CHEZHI_TEST_DISK_FULL_VOLUME")
	if volume == "" {
		t.Skip("requires a disposable hosted VHD")
	}
	if os.Getenv("GITHUB_ACTIONS") != "true" || os.Getenv("RUNNER_ENVIRONMENT") != "github-hosted" ||
		!regexp.MustCompile(`^[A-Za-z]:\\$`).MatchString(volume) ||
		strings.EqualFold(filepath.VolumeName(volume), filepath.VolumeName(os.Getenv("RUNNER_TEMP"))) ||
		strings.EqualFold(filepath.VolumeName(volume), filepath.VolumeName(os.Getenv("SystemRoot"))) {
		t.Fatal("refusing to fill a non-fixture volume")
	}
	root := windows.StringToUTF16Ptr(volume)
	var label [64]uint16
	if err := windows.GetVolumeInformation(root, &label[0], uint32(len(label)), nil, nil, nil, nil, 0); err != nil ||
		windows.UTF16ToString(label[:]) != "CheZhiM10BTest" {
		t.Fatalf("fixture volume label mismatch: %v", err)
	}
	var capacity uint64
	if err := windows.GetDiskFreeSpaceEx(root, nil, &capacity, nil); err != nil || capacity < 48*mib || capacity > 192*mib {
		t.Fatalf("fixture volume size is outside bounds: %d bytes (%v)", capacity, err)
	}
	return volume, capacity
}

const mib = 1 << 20

func TestHostedDiskFullDuringBackup(t *testing.T) {
	volume, capacity := hostedTestVolume(t)
	base := os.Getenv("CHEZHI_TEST_TRANSACTION_FIXTURE")
	product := filepath.Base(base)
	if !regexp.MustCompile(`^CheZhiM10BFixture[0-9a-f]{12}$`).MatchString(product) {
		t.Fatal("expected an isolated fixture product")
	}
	source, err := os.Open(os.Getenv("CHEZHI_TEST_DISK_FULL_PACKAGE"))
	if err != nil {
		t.Fatal(err)
	}
	defer source.Close()
	info, err := source.Stat()
	if err != nil || info.Size() <= 2*mib {
		t.Fatalf("fixture package must exceed the released reserve: %v", err)
	}
	want := velopackbundle.Identity{ID: product, Version: "1.0.0", MainExe: "VelopackFixture.exe"}
	installed := os.DirFS(filepath.Join(base, "installation"))
	verifyInstalled := func() {
		t.Helper()
		if err := velopackbundle.VerifyInstalled(source, info.Size(), want, installed); err != nil {
			t.Fatalf("fixture release A differs from its package: %v", err)
		}
	}
	verifyInstalled()
	journal, err := os.MkdirTemp(volume, "chezhi-journal-")
	if err != nil {
		t.Fatal(err)
	}
	if err := wintransaction.RequireFreeBytes(journal, uint64(info.Size())); err != nil {
		t.Fatalf("initial capacity check must pass: %v", err)
	}
	reserve := filepath.Join(volume, "chezhi-reserve.bin")
	block := make([]byte, mib)
	if err := os.WriteFile(reserve, block, 0600); err != nil {
		t.Fatal(err)
	}
	fillHostedVolume(t, volume, capacity)
	if err := os.Remove(reserve); err != nil {
		t.Fatal(err)
	}
	err = installtxn.Install(journal, diskFullPreflight{retain: func() error {
		return installtxn.RetainRollback(journal, source, want, installed)
	}})
	if !isDiskFull(err) {
		t.Fatalf("expected native disk-full during rollback backup: %v", err)
	}
	entries, err := os.ReadDir(journal)
	if err != nil || len(entries) != 0 {
		t.Fatalf("failed preflight left rollback files or markers: %v (%v)", entries, err)
	}
	verifyInstalled()
	t.Log("FIXTURE_WINDOWS_NATIVE_DISK_FULL_ROLLBACK_BACKUP_NO_MUTATION_PASS")
}

func fillHostedVolume(t *testing.T, volume string, capacity uint64) string {
	t.Helper()
	block := make([]byte, mib)
	path := filepath.Join(volume, "chezhi-fill.bin")
	fill, err := os.OpenFile(path, os.O_WRONLY|os.O_CREATE|os.O_EXCL, 0600)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() {
		_ = fill.Close()
		if err := os.Remove(path); err != nil && !errors.Is(err, os.ErrNotExist) {
			t.Error(err)
		}
	})
	for _, size := range []int{mib, 4096} {
		var writeErr error
		for limit := capacity/uint64(size) + 1; limit > 0; limit-- {
			if _, writeErr = fill.Write(block[:size]); writeErr != nil {
				break
			}
		}
		if !isDiskFull(writeErr) {
			t.Fatalf("expected native disk-full writing %d-byte blocks: %v", size, writeErr)
		}
	}
	if err := fill.Close(); err != nil {
		t.Fatal(err)
	}
	return path
}

type nativeApplyDiskFull struct {
	installtxn.Adapter
	preflight func() error
	apply     func() error
	restore   func() error
	verify    func() error
}

func (a nativeApplyDiskFull) Preflight() error { return a.preflight() }
func (a nativeApplyDiskFull) Apply() error     { return a.apply() }
func (a nativeApplyDiskFull) Restore() error   { return a.restore() }
func (a nativeApplyDiskFull) VerifyOld() error { return a.verify() }

func TestHostedDiskFullDuringApply(t *testing.T) {
	volume, capacity := hostedTestVolume(t)
	base := os.Getenv("CHEZHI_TEST_TRANSACTION_FIXTURE")
	old := velopackbundle.Identity{ID: filepath.Base(base), Version: "1.0.0", MainExe: "VelopackFixture.exe"}
	next := old
	next.Version = "1.1.0"
	root := filepath.Join(volume, "installation-copy")
	packageA := os.Getenv("CHEZHI_TEST_DISK_FULL_PACKAGE")
	packageB := filepath.Join(base, "bundle-B.nupkg")
	journal := filepath.Join(t.TempDir(), "private-journal")
	installer, err := desktopinstall.Open(root, journal)
	if err != nil {
		t.Fatal(err)
	}
	defer installer.Close()
	var output bytes.Buffer
	var fillPath string
	var observedFull bool
	a := nativeApplyDiskFull{
		preflight: func() error {
			if err := desktopinstall.CheckUpgradeSpace(root, journal, packageA, packageB, old, next); err != nil {
				return err
			}
			return installer.Retain(packageA, old)
		},
		apply: func() error {
			// Simulate another writer consuming space after preflight and the
			// durable pending marker, immediately before running Velopack.
			fillPath = fillHostedVolume(t, volume, capacity)
			err := installer.Apply(packageB, old, next, &output)
			observedFull = err != nil && regexp.MustCompile(
				`(?i)os error (112|39)\b|not enough space on the disk|disk is full`,
			).MatchString(output.String())
			return err
		},
		restore: func() error {
			// The operator or OS has made room again. No installed files are
			// touched by the test to make space for native recovery.
			if err := os.Remove(fillPath); err != nil {
				return err
			}
			return installer.Restore(old, &output)
		},
		verify: func() error { return installer.VerifyRestored(old) },
	}
	err = installtxn.Install(journal, a)
	if !observedFull || !errors.Is(err, installtxn.ErrRecovered) {
		t.Fatalf("real Velopack disk-full and successful rollback required: %v\n%s", err, output.String())
	}
	pending, err := installtxn.NeedsRecovery(journal)
	if pending || err != nil {
		t.Fatalf("recovered transaction is still pending: %t (%v)", pending, err)
	}
	t.Log("FIXTURE_WINDOWS_NATIVE_DISK_FULL_VELOPACK_RESTORED_A_PASS")
}
