//go:build windows

package main

import (
	"bytes"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"chezhi.local/windowsupdater/internal/wintransaction"
	"chezhi.local/windowsupdater/velopackbundle"
	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/registry"
)

func TestRegisteredDesktopRootKeepsDestination(t *testing.T) {
	local, alternative := t.TempDir(), t.TempDir()
	standard := filepath.Join(local, desktopProduct())
	custom := filepath.Join(alternative, "Custom Apps", desktopProduct())
	if root, err := validateRegisteredDesktopRoot(local, standard, registry.SZ); err != nil || root != standard {
		t.Fatalf("default destination was not retained: %v", err)
	}
	if root, err := validateRegisteredDesktopRoot(local, custom, registry.SZ); err != nil || root != custom {
		t.Fatalf("registered custom destination was not retained: %v", err)
	}
	for _, invalid := range []string{`\\example.invalid\remote\` + desktopProduct(), filepath.Join(alternative, "OtherProduct"),
		filepath.Join(local, transactionRootName(), desktopProduct())} {
		if _, err := validateRegisteredDesktopRoot(local, invalid, registry.SZ); err == nil {
			t.Fatal("invalid destination accepted")
		}
	}
	if err := os.Mkdir(standard, 0700); err != nil {
		t.Fatal(err)
	}
	if _, err := validateRegisteredDesktopRoot(local, custom, registry.SZ); err == nil {
		t.Fatal("ambiguous installation accepted")
	}
}

func TestRecoveryLocationRefusesDirectoryReplacement(t *testing.T) {
	local, journal, custom := t.TempDir(), t.TempDir(), t.TempDir()
	root := filepath.Join(custom, desktopProduct())
	if err := os.Mkdir(root, 0700); err != nil {
		t.Fatal(err)
	}
	identity, err := wintransaction.DirectoryIdentity(root)
	if err != nil {
		t.Fatal(err)
	}
	if err := saveCheckpoint(filepath.Join(journal, recoveryDestination), recoveryLocation{Root: root, Identity: identity}); err != nil {
		t.Fatal(err)
	}
	location, err := recordedRecoveryLocation(local, journal)
	if err != nil || location.Root != root || location.Identity != identity {
		t.Fatalf("recorded recovery location: %+v, %v", location, err)
	}
	if err := validateRecoveryDirectory(root, identity); err != nil {
		t.Fatal(err)
	}
	if err := os.Rename(root, filepath.Join(custom, "original")); err != nil {
		t.Fatal(err)
	}
	if err := os.Mkdir(root, 0700); err != nil {
		t.Fatal(err)
	}
	if err := validateRecoveryDirectory(root, identity); err == nil {
		t.Fatal("replacement directory was accepted")
	}
	if err := saveCheckpoint(filepath.Join(journal, recoveryDestination), root); err != nil {
		t.Fatal(err)
	}
	if _, err := recordedRecoveryLocation(local, journal); err == nil {
		t.Fatal("legacy custom directory without identity was accepted")
	}
}

func TestInstallLeaseRefusesPendingManualRecovery(t *testing.T) {
	state := filepath.Join(t.TempDir(), wintransaction.RootName)
	if err := wintransaction.EnsurePrivateDirectory(state); err != nil {
		t.Fatal(err)
	}
	manual := filepath.Join(state, workerDir, "manual-install")
	if err := os.MkdirAll(manual, 0700); err != nil {
		t.Fatal(err)
	}
	marker := filepath.Join(manual, "pending")
	if err := os.WriteFile(marker, []byte("1.1.2"), 0600); err != nil {
		t.Fatal(err)
	}
	tx := desktopTransaction{state: state}
	defer tx.unlock()
	if err := tx.lock(); err == nil || err.Error() != "manual installation needs recovery" {
		t.Fatalf("expected pending manual recovery to block automatic installation: %v", err)
	}
	if err := os.Remove(marker); err != nil {
		t.Fatal(err)
	}
	if err := tx.lock(); err != nil {
		t.Fatalf("automatic installation remained blocked after manual recovery: %v", err)
	}
}

func TestInstallDesktopChild(t *testing.T) {
	if os.Getenv("CHEZHI_TEST_INSTALL_DESKTOP_CHILD") != "1" {
		return
	}
	var status [1]byte
	if _, err := io.ReadFull(os.Stdin, status[:]); err != nil {
		os.Exit(3)
	}
	os.Exit(int(status[0]))
}

func TestInstallHandoffRequiresApprovalAndCleanDesktopExit(t *testing.T) {
	for _, tc := range []struct {
		name     string
		approval string
		exit     *byte
		want     string
	}{
		{name: "clean exit", approval: "exit\r\n", exit: bytePtr(0)},
		{name: "crash", approval: "exit\r\n", exit: bytePtr(17), want: "successful shutdown"},
		{name: "canceled", want: "did not approve"},
		{name: "still active", approval: "exit\r\n", want: "did not exit normally"},
	} {
		t.Run(tc.name, func(t *testing.T) {
			exe, err := os.Executable()
			if err != nil {
				t.Fatal(err)
			}
			child := exec.Command(exe, "-test.run=^TestInstallDesktopChild$")
			child.Env = append(os.Environ(), "CHEZHI_TEST_INSTALL_DESKTOP_CHILD=1")
			stdin, err := child.StdinPipe()
			if err != nil {
				t.Fatal(err)
			}
			if err := child.Start(); err != nil {
				t.Fatal(err)
			}
			defer func() { stdin.Close(); child.Wait() }()
			handle, err := windows.OpenProcess(windows.SYNCHRONIZE|windows.PROCESS_QUERY_LIMITED_INFORMATION, false, uint32(child.Process.Pid))
			if err != nil {
				t.Fatal(err)
			}
			defer windows.CloseHandle(handle)
			if tc.exit != nil {
				if _, err := stdin.Write([]byte{*tc.exit}); err != nil {
					t.Fatal(err)
				}
			}
			timeout := 3 * time.Second
			if tc.exit == nil {
				timeout = 40 * time.Millisecond
			}
			var reply bytes.Buffer
			err = waitForApprovedExit(handle, strings.NewReader(tc.approval), &reply, timeout)
			if reply.String() != "READY\n" || (tc.want == "" && err != nil) ||
				(tc.want != "" && (err == nil || !strings.Contains(err.Error(), tc.want))) {
				t.Fatalf("handoff got %q and %v, want %q", reply.String(), err, tc.want)
			}
		})
	}
}

func bytePtr(value byte) *byte { return &value }

func TestRecoveryPlanRejectsInvalidRecords(t *testing.T) {
	root := t.TempDir()
	digest := strings.Repeat("a", 64)
	for _, tc := range []struct{ version, pin string }{
		{"../1.0.0", digest}, {"01.0.0", digest}, {"1.0.0", strings.ToUpper(digest)}, {"1.0.0", "broken"},
	} {
		if err := saveRecoveryPlan(root, tc.version, tc.pin); err == nil {
			t.Fatalf("accepted invalid recovery evidence %q", tc.version)
		}
	}
	if err := saveRecoveryPlan(root, "1.0.0", digest); err != nil {
		t.Fatal(err)
	}
	if version, pin, err := readRecoveryPlan(root); err != nil || version != "1.0.0" || pin != digest {
		t.Fatalf("recovery plan changed: %q %q %v", version, pin, err)
	}
	if err := saveRecoveryPlan(root, "1.0.0", digest); err == nil {
		t.Fatal("existing recovery plan was overwritten")
	}
	if err := os.WriteFile(filepath.Join(root, recoveryPlan), []byte("1.0.0\n"+digest+"\nextra\n"), 0600); err != nil {
		t.Fatal(err)
	}
	if _, _, err := readRecoveryPlan(root); err == nil {
		t.Fatal("oversupplied recovery plan was accepted")
	}
}

func TestOfflineRestoreReopensRetainedDesktop(t *testing.T) {
	base := os.Getenv("CHEZHI_TEST_TRANSACTION_FIXTURE")
	if base == "" {
		t.Skip("requires the isolated Windows installation fixture")
	}
	if !strings.HasPrefix(filepath.Base(base), "CheZhiM10BFixture") {
		t.Fatal("unexpected isolated product")
	}
	tx := &desktopTransaction{
		root: filepath.Join(base, "installation"), state: filepath.Join(base, wintransaction.RootName),
		old: velopackbundle.Identity{ID: filepath.Base(base), MainExe: "VelopackFixture.exe", Version: "1.0.0"},
	}
	defer tx.unlock()
	if err := tx.lock(); err != nil {
		t.Fatal(err)
	}
	scenario := os.Getenv("CHEZHI_TEST_RECOVERY_SCENARIO")
	if scenario != "crash" && scenario != "crash-current-gap" {
		t.Fatal("unsupported recovery fixture case")
	}
	journal := filepath.Join(base, "journal-"+scenario)
	worker := filepath.Join(base, "build-A", workerExe)
	if err := verifyRecoveryWorker(journal, worker, tx.old); err != nil {
		t.Fatal("retained rollback package did not authorize the recovery worker")
	}
	wrong := filepath.Join(t.TempDir(), "CheZhi.Update.exe")
	if err := os.WriteFile(wrong, []byte("changed worker"), 0600); err != nil {
		t.Fatal(err)
	}
	if err := verifyRecoveryWorker(journal, wrong, tx.old); err == nil {
		t.Fatal("recovery accepted substituted worker")
	}
	t.Log("FIXTURE_OFFLINE_RECOVERY_WORKER_PIN_PASS")
	if scenario == "crash-current-gap" {
		current := filepath.Join(tx.root, "current")
		if _, err := os.Lstat(current); !os.IsNotExist(err) {
			t.Fatal("crash fixture did not leave a directory gap")
		}
		if err := os.Mkdir(current, 0700); err != nil {
			t.Fatal(err)
		}
		sentinel := filepath.Join(current, "unexpected.txt")
		if err := os.WriteFile(sentinel, []byte("preserve this unrecognized directory"), 0600); err != nil {
			t.Fatal(err)
		}
		if err := tx.recover(journal); err == nil {
			t.Fatal("recovery must not replace an existing directory without a manifest")
		}
		if actual, err := os.ReadFile(sentinel); err != nil || string(actual) != "preserve this unrecognized directory" {
			t.Fatal("recovery changed an unrecognized current directory")
		}
		if _, err := os.Lstat(filepath.Join(current, "sq.version")); !os.IsNotExist(err) {
			t.Fatal("recovery seeded an existing directory")
		}
		if err := os.Rename(current, filepath.Join(base, "gap-foreign-current")); err != nil {
			t.Fatal(err)
		}
		t.Log("FIXTURE_RECOVERY_PRESERVES_UNRECOGNIZED_DIRECTORY_PASS")
	}
	if err := tx.recover(journal); err != nil {
		t.Fatal(err)
	}
	if err := tx.receipt.Wait(5 * time.Second); err != nil {
		t.Fatal(err)
	}
	committed, err := os.ReadFile(filepath.Join(base, "data", "committed.txt"))
	if err != nil || string(committed) != "A" {
		t.Fatal("restored desktop did not complete startup")
	}
	t.Log("FIXTURE_OFFLINE_RECOVERY_REOPENED_A_PASS")
	if scenario == "crash-current-gap" {
		t.Log("FIXTURE_VELOPACK_CURRENT_DIRECTORY_GAP_RECOVERED_PASS")
	}
}
