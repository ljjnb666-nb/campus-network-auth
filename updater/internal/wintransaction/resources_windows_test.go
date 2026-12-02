//go:build windows

package wintransaction

import (
	"errors"
	"math"
	"os"
	"path/filepath"
	"testing"
)

func TestVolumeCapacityReadsWindowsAvailableBytesWithoutAllocating(t *testing.T) {
	dir := t.TempDir()
	if err := RequireFreeBytes(dir, 0); err != nil {
		t.Fatal(err)
	}
	if err := RequireFreeBytes(dir, math.MaxUint64); !errors.Is(err, ErrInsufficientSpace) {
		t.Fatalf("real volume did not reject an unsatisfiable reservation: %v", err)
	}
}

func TestWindowsSharingDenialAndRelease(t *testing.T) {
	dir := t.TempDir()
	path := filepath.Join(dir, "application.exe")
	if err := os.WriteFile(path, []byte("fixture bytes"), 0600); err != nil {
		t.Fatal(err)
	}
	inUse, err := OpenReadLocked(path)
	if err != nil {
		t.Fatal(err)
	}
	err = CheckReplaceable(dir)
	inUse.Close()
	if !errors.Is(err, ErrFileInUse) {
		t.Fatalf("missing sharing denial: %v", err)
	}
	if err := CheckReplaceable(dir); err != nil {
		t.Fatal(err)
	}
	content, err := os.ReadFile(path)
	if err != nil || string(content) != "fixture bytes" {
		t.Fatalf("probe changed the file: %q %v", content, err)
	}
}
