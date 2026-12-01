//go:build windows

package wintransaction

import (
	"bufio"
	"context"
	"errors"
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func TestPrivateJournalAndExclusiveDesktopLease(t *testing.T) {
	parent := t.TempDir()
	ordinary := filepath.Join(parent, "ordinary")
	if err := os.Mkdir(ordinary, 0700); err != nil {
		t.Fatal(err)
	}
	if err := EnsurePrivateDirectory(ordinary); err == nil {
		t.Fatal("existing directory with inherited ACL accepted")
	}
	root := filepath.Join(parent, "private")
	if err := EnsurePrivateDirectory(root); err != nil {
		t.Fatal(err)
	}
	if err := EnsurePrivateDirectory(root); err != nil {
		t.Fatalf("cannot reuse protected journal directory: %v", err)
	}
	first, err := Acquire(root)
	if err != nil {
		t.Fatal(err)
	}
	defer first.Close()
	if second, err := Acquire(root); !errors.Is(err, ErrDesktopBusy) {
		if second != nil {
			second.Close()
		}
		t.Fatalf("parallel updater was not refused: %v", err)
	}
	if err := first.Close(); err != nil {
		t.Fatal(err)
	}
	next, err := Acquire(root)
	if err != nil {
		t.Fatalf("closed desktop still holds the installer lease: %v", err)
	}
	next.Close()
	if err := os.WriteFile(filepath.Join(ordinary, lockName), []byte("existing files fixture"), 0600); err != nil {
		t.Fatal(err)
	}
	if ordinaryLock, err := Acquire(ordinary); err == nil {
		ordinaryLock.Close()
		t.Fatal("existing lock file with inherited ACL accepted")
	}
}

func TestDesktopAndUpdaterExcludeEachOtherAcrossProcesses(t *testing.T) {
	exe := os.Getenv("CHEZHI_DESKTOP_LEASE_FIXTURE")
	if exe == "" {
		t.Skip("desktop lease fixture built by Windows contract workflow")
	}
	root := filepath.Join(t.TempDir(), RootName)
	ctx, cancel := context.WithTimeout(context.Background(), 20*time.Second)
	defer cancel()
	process := exec.CommandContext(ctx, exe, root)
	in, err := process.StdinPipe()
	if err != nil {
		t.Fatal(err)
	}
	out, err := process.StdoutPipe()
	if err != nil {
		t.Fatal(err)
	}
	process.Stderr = os.Stderr
	if err := process.Start(); err != nil {
		t.Fatal(err)
	}
	defer func() { in.Close(); _ = process.Wait() }()
	line, err := bufio.NewReader(out).ReadString('\n')
	if err != nil || strings.TrimSpace(line) != "READY" {
		t.Fatalf("desktop failed to acquire lease: %q %v", line, err)
	}
	if err := EnsurePrivateDirectory(root); err != nil {
		t.Fatalf("Go rejected the directory created by the desktop: %v", err)
	}
	if lease, err := Acquire(root); !errors.Is(err, ErrDesktopBusy) {
		if lease != nil {
			lease.Close()
		}
		t.Fatalf("installer acquired lease while desktop was active: %v", err)
	}
	_, _ = fmt.Fprintln(in, "close")
	_ = in.Close()
	if err := process.Wait(); err != nil {
		t.Fatal(err)
	}
	installer, err := Acquire(root)
	if err != nil {
		t.Fatal(err)
	}
	defer installer.Close()
	reply, err := exec.CommandContext(ctx, exe, root).CombinedOutput()
	var exit *exec.ExitError
	if !errors.As(err, &exit) || exit.ExitCode() != 3 || strings.TrimSpace(string(reply)) != "BUSY" {
		t.Fatalf("desktop was not blocked during install: %q %v", reply, err)
	}
	t.Log("desktop and updater honored the same Windows lease in separate processes")
}

func TestDesktopStartupRecognizesDurableRecoveryObligation(t *testing.T) {
	exe := os.Getenv("CHEZHI_DESKTOP_LEASE_FIXTURE")
	if exe == "" {
		t.Skip("desktop lease fixture built by Windows contract workflow")
	}
	root := filepath.Join(t.TempDir(), RootName)
	if err := EnsurePrivateDirectory(root); err != nil {
		t.Fatal(err)
	}
	journal := filepath.Join(root, "transaction-fixture")
	if err := EnsurePrivateDirectory(journal); err != nil {
		t.Fatal(err)
	}
	check := func(want string) {
		t.Helper()
		actual, err := exec.Command(exe, root, "journal").CombinedOutput()
		if err != nil || strings.TrimSpace(string(actual)) != want {
			t.Fatalf("want %q, got %q: %v", want, actual, err)
		}
	}
	check("READY")
	if err := os.WriteFile(filepath.Join(journal, "pending"), nil, 0600); err != nil {
		t.Fatal(err)
	}
	check("PENDING")
	if err := os.WriteFile(filepath.Join(journal, "committed"), nil, 0600); err != nil {
		t.Fatal(err)
	}
	check("READY")
}
