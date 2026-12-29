//go:build windows

package main

import (
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"strings"

	"chezhi.local/windowsupdater/installtxn"
	"chezhi.local/windowsupdater/internal/desktopinstall"
	"chezhi.local/windowsupdater/internal/wintransaction"
	"chezhi.local/windowsupdater/updatefeed"
	"chezhi.local/windowsupdater/velopackbundle"
	"golang.org/x/sys/windows"
)

const recoveryPlan = "recovery.txt"
const recoveryDestination = "installation-root.json"

func validRecoveryPlan(version, pin string) bool {
	_, versionErr := updatefeed.IsNewer(version, version)
	digest, digestErr := hex.DecodeString(pin)
	return versionErr == nil && digestErr == nil && len(digest) == 32 && strings.ToLower(pin) == pin
}

func saveRecoveryPlan(journal, version, pin string) error {
	if !validRecoveryPlan(version, pin) {
		return errors.New("invalid desktop recovery plan")
	}
	f, err := os.OpenFile(filepath.Join(journal, recoveryPlan), os.O_WRONLY|os.O_CREATE|os.O_EXCL, 0600)
	if err != nil {
		return err
	}
	_, writeErr := io.WriteString(f, version+"\n"+pin+"\n")
	return errors.Join(writeErr, f.Sync(), f.Close())
}

func readRecoveryPlan(journal string) (version, pin string, err error) {
	f, err := wintransaction.OpenReadLocked(filepath.Join(journal, recoveryPlan))
	if err != nil {
		return "", "", err
	}
	defer f.Close()
	raw, err := readLimited(f, 128)
	if err != nil {
		return "", "", err
	}
	fields := strings.Split(string(raw), "\n")
	if len(fields) != 3 || fields[2] != "" || !validRecoveryPlan(fields[0], fields[1]) {
		return "", "", errors.New("invalid desktop recovery plan")
	}
	return fields[0], fields[1], nil
}

func (t *desktopTransaction) restartOld() error {
	receipt, err := t.startVerified(t.old.Version, func() (*os.File, error) {
		return t.installation.OpenRestoredProgram(t.old)
	})
	if err != nil {
		return fmt.Errorf("previous version restored but restart failed: %w", err)
	}
	t.receipt = receipt
	defer receipt.Abort()
	return receipt.Commit()
}

func (t *desktopTransaction) recover(journal string) error {
	installation, err := desktopinstall.Open(t.root, journal)
	if err != nil {
		return err
	}
	defer installation.Close()
	t.installation = installation
	if err := installtxn.Recover(journal, t); !errors.Is(err, installtxn.ErrRecovered) {
		if err != nil {
			return err
		}
		return errors.New("no pending transaction at the recorded recovery point")
	}
	return t.restartOld()
}

func recoverInstalled(desktopPID uint32) error {
	if installProduct != desktopProduct() {
		return errors.New("this build does not enable desktop recovery")
	}
	dropMutex, err := mutex()
	if err != nil {
		return err
	}
	defer dropMutex()
	local, err := windows.KnownFolderPath(windows.FOLDERID_LocalAppData, windows.KF_FLAG_DEFAULT)
	if err != nil {
		return err
	}
	state := filepath.Join(local, transactionRootName())
	root, err := installedDesktopRoot(local)
	if err != nil {
		return err
	}
	closeRoot, err := wintransaction.LeaseDirectories(root)
	if err != nil {
		return err
	}
	defer closeRoot()
	closeState, err := wintransaction.LeaseDirectories(state)
	if err != nil {
		return err
	}
	defer closeState()
	if err := wintransaction.EnsurePrivateDirectory(state); err != nil {
		return err
	}
	worker := filepath.Join(state, workerDir)
	actual, err := os.Executable()
	if err != nil || !strings.EqualFold(filepath.Clean(actual), filepath.Join(worker, workerExe)) {
		return errors.New("recovery requires the detached updater in the private transaction directory")
	}
	closeWorker, err := wintransaction.LeaseDirectories(worker)
	if err != nil {
		return err
	}
	defer closeWorker()
	if err := wintransaction.EnsurePrivateDirectory(worker); err != nil {
		return err
	}
	t := &desktopTransaction{root: root, state: state}
	defer t.unlock()
	journal, err := findRecoveryJournal(state)
	if err != nil {
		return err
	}
	if journal == "" {
		return errors.New("no interrupted desktop installation to recover")
	}
	closeJournal, err := wintransaction.LeaseDirectories(journal)
	if err != nil {
		return err
	}
	defer closeJournal()
	var recordedRoot string
	found, err := loadCheckpoint(filepath.Join(journal, recoveryDestination), &recordedRoot)
	if err != nil {
		return err
	}
	if !found {
		recordedRoot = filepath.Join(local, desktopProduct())
	}
	if !strings.EqualFold(recordedRoot, root) {
		return errors.New("installation path differs from the pending update transaction")
	}
	version, expected, err := readRecoveryPlan(journal)
	if err != nil {
		return err
	}
	image, err := imageSHA(actual)
	if err != nil || hex.EncodeToString(image) != expected || currentVersion != version {
		return errors.New("recovery worker does not match the retained desktop version")
	}
	t.old = velopackbundle.Identity{ID: desktopProduct(), Version: version, MainExe: desktopExe}
	if err := verifyRecoveryWorker(journal, actual, t.old); err != nil {
		return err
	}
	if desktopPID != 0 {
		if err := handoffFromDesktop(desktopPID, root, os.Stdin, os.Stdout); err != nil {
			return err
		}
	}
	if err := t.lock(); err != nil {
		return err
	}
	return t.recover(journal)
}

func verifyRecoveryWorker(journal, executable string, old velopackbundle.Identity) error {
	retained, err := installtxn.OpenRollback(journal, wintransaction.OpenReadLocked)
	if err != nil {
		return err
	}
	defer retained.Close()
	info, err := retained.Stat()
	if err != nil {
		return err
	}
	worker, err := wintransaction.OpenReadLocked(executable)
	if err != nil {
		return err
	}
	defer worker.Close()
	return velopackbundle.VerifyDesktopWorker(retained, info.Size(), old, worker)
}
