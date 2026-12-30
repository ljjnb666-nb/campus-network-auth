//go:build windows

package main

import (
	"bytes"
	"crypto/rand"
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"strings"
	"time"

	"chezhi.local/windowsupdater/installtxn"
	"chezhi.local/windowsupdater/internal/desktopinstall"
	"chezhi.local/windowsupdater/internal/startup"
	"chezhi.local/windowsupdater/internal/wintransaction"
	"chezhi.local/windowsupdater/updatefeed"
	"chezhi.local/windowsupdater/velopackbundle"
	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/registry"
)

// Installation is enabled only in a build explicitly stamped for the
// installed product. Portable candidates can continue to check and stage.
var installProduct string

const (
	legacyDesktopProduct = "CheZhiCampus"
	desktopExe           = "CheZhi-LicensedCandidate.exe"
	workerDir            = "worker"
	workerExe            = "CheZhi.Update.exe"
	journalPrefix        = "transaction-"
)

func installedDesktopRoot(local string) (string, error) {
	registered, kind, err := registeredDesktopLocation()
	if err != nil {
		return "", err
	}
	if registered == "" {
		return filepath.Join(local, desktopProduct()), nil
	}
	return validateRegisteredDesktopRoot(local, registered, kind)
}

func registeredDesktopLocation() (string, uint32, error) {
	key, err := registry.OpenKey(registry.CURRENT_USER, `Software\Microsoft\Windows\CurrentVersion\Uninstall\`+desktopProduct(), registry.QUERY_VALUE)
	if errors.Is(err, registry.ErrNotExist) {
		return "", 0, nil
	}
	if err != nil {
		return "", 0, err
	}
	defer key.Close()
	registered, kind, err := key.GetStringValue("InstallLocation")
	if errors.Is(err, registry.ErrNotExist) {
		return "", 0, nil
	}
	if err == nil && (kind != registry.SZ || strings.TrimSpace(registered) == "") {
		return "", 0, errors.New("invalid registered installation location")
	}
	return registered, kind, err
}

func validateRegisteredDesktopRoot(local, registered string, kind uint32) (string, error) {
	root := filepath.Join(local, desktopProduct())
	candidate, err := canonicalDesktopRoot(local, registered, kind)
	if err != nil {
		return "", err
	}
	if strings.EqualFold(root, candidate) {
		return root, nil
	}
	if _, err := os.Lstat(root); !os.IsNotExist(err) {
		return "", errors.New("ambiguous default and custom desktop installation paths")
	}
	return candidate, nil
}

func canonicalDesktopRoot(local, raw string, kind uint32) (string, error) {
	registered := strings.TrimRight(strings.ReplaceAll(raw, "/", `\`), `\`)
	candidate := filepath.Clean(registered)
	volume := filepath.VolumeName(candidate)
	if kind != registry.SZ || len(volume) != 2 || !filepath.IsAbs(candidate) || strings.ContainsAny(candidate[2:], ":\r\n\x00\"") ||
		!strings.EqualFold(candidate, registered) || !strings.EqualFold(filepath.Base(candidate), desktopProduct()) {
		return "", errors.New("invalid registered desktop installation path")
	}
	for _, part := range strings.Split(candidate[3:], `\`) {
		if strings.HasSuffix(part, ".") || strings.HasSuffix(part, " ") {
			return "", errors.New("noncanonical installed directory component")
		}
	}
	transactionPrefix := strings.ToLower(filepath.Join(local, transactionRootName()) + string(filepath.Separator))
	if strings.HasPrefix(strings.ToLower(candidate), transactionPrefix) {
		return "", errors.New("installation overlaps private transaction data")
	}
	drive, err := windows.UTF16PtrFromString(volume + `\`)
	if err != nil || windows.GetDriveType(drive) != windows.DRIVE_FIXED {
		return "", errors.New("installation is outside a fixed local disk")
	}
	return candidate, nil
}

type desktopTransaction struct {
	stopSession          bool
	root, state, payload string
	old, candidate       velopackbundle.Identity
	installation         *desktopinstall.Installation
	lease                *os.File
	receipt              *startup.Receipt
	authorize            func() error
	beforeExit           bool
	workerPin            string
	progress             func(string)
	openProgress         func() (func(string), func())
}

func (t *desktopTransaction) report(phase string) {
	if t.progress != nil {
		t.progress(phase)
	}
}

func (t *desktopTransaction) lock() error {
	if t.lease != nil {
		return nil
	}
	lease, err := wintransaction.Acquire(t.state)
	if err != nil {
		return err
	}
	_, err = os.Lstat(filepath.Join(t.state, workerDir, "manual-install", "pending"))
	if !os.IsNotExist(err) {
		_ = lease.Close()
		if err != nil {
			return err
		}
		return errors.New("manual installation needs recovery")
	}
	t.lease = lease
	return nil
}

func (t *desktopTransaction) unlock() {
	if t.lease != nil {
		_ = t.lease.Close()
		t.lease = nil
	}
}

func (t *desktopTransaction) Preflight() error {
	t.report("正在检查安装条件并保留原版本")
	if err := t.checkCapacity(t.payload); err != nil {
		return err
	}
	if err := t.installation.Retain(t.previousPackage(), t.old); err != nil {
		return err
	}
	if err := t.authorize(); err != nil {
		return err
	}
	return wintransaction.CheckReplaceable(filepath.Join(t.root, "current"))
}

func (t *desktopTransaction) previousPackage() string {
	return filepath.Join(t.root, "packages", t.old.ID+"-"+t.old.Version+"-full.nupkg")
}

func (t *desktopTransaction) checkCapacity(candidatePath string) error {
	return desktopinstall.CheckUpgradeSpace(t.root, t.state, t.previousPackage(), candidatePath, t.old, t.candidate)
}

func (t *desktopTransaction) Apply() error {
	t.report("正在安装新版本文件")
	return t.installation.Apply(t.payload, t.old, t.candidate, nil)
}

func (t *desktopTransaction) VerifyNew() error {
	t.report("正在核验已安装的文件")
	if err := t.installation.VerifyApplied(t.payload, t.candidate); err != nil {
		return err
	}
	var err error
	t.report("正在启动并检查新版本")
	t.receipt, err = t.startVerified(t.candidate.Version, "installed", func() (string, func() error, func(), error) {
		return t.installation.OpenVerifiedProgram(t.payload, t.candidate)
	})
	return err
}

func (t *desktopTransaction) startVerified(version, display string, open func() (string, func() error, func(), error)) (*startup.Receipt, error) {
	program, guard, release, err := open()
	if err != nil {
		return nil, err
	}
	t.unlock()
	// Display hint only. The nonce receipt and commit decision remain authoritative.
	env := append(os.Environ(), "CHEZHI_UPDATE_DISPLAY="+display)
	return startup.StartWithLease(program, filepath.Dir(program), version, env, 30*time.Second, guard, release)
}

func (t *desktopTransaction) Restore() error {
	if t.receipt != nil {
		t.receipt.Abort()
		t.receipt = nil
	}
	t.report("安装遇到问题，正在恢复原版本")
	if err := t.lock(); err != nil {
		return err
	}
	return t.installation.Restore(t.old, nil)
}

func (t *desktopTransaction) VerifyOld() error {
	return t.installation.VerifyRestored(t.old)
}

func imageSHA(path string) ([]byte, error) {
	image, err := wintransaction.OpenReadLocked(path)
	if err != nil {
		return nil, err
	}
	defer image.Close()
	hash := sha256.New()
	const maxImage = 128 << 20
	size, err := io.Copy(hash, io.LimitReader(image, maxImage+1))
	if err != nil {
		return nil, err
	}
	if size == 0 || size > maxImage {
		return nil, errors.New("invalid update worker image size")
	}
	return hash.Sum(nil), nil
}

func checkDetachedWorker(state, root string) error {
	actual, err := os.Executable()
	if err != nil {
		return err
	}
	worker := filepath.Join(state, workerDir)
	if !strings.EqualFold(filepath.Clean(actual), filepath.Join(worker, workerExe)) {
		return errors.New("installation requires the detached worker in the private transaction directory")
	}
	closeWorker, err := wintransaction.LeaseDirectories(worker)
	if err != nil {
		return err
	}
	defer closeWorker()
	if err := wintransaction.EnsurePrivateDirectory(worker); err != nil {
		return err
	}
	closeCurrent, err := wintransaction.LeaseDirectories(filepath.Join(root, "current"))
	if err != nil {
		return err
	}
	defer closeCurrent()
	detached, err := imageSHA(actual)
	if err != nil {
		return err
	}
	installed, err := imageSHA(filepath.Join(root, "current", workerExe))
	if err != nil {
		return err
	}
	if !bytes.Equal(detached, installed) {
		return errors.New("detached helper is different from the installed helper")
	}
	return nil
}

func awaitDesktopExit(stopSession bool, pid uint32, input *os.File, output *os.File) error {
	if installProduct != desktopProduct() || pid == 0 || pid == uint32(os.Getpid()) ||
		currentVersion == "" || trustedKeys == "" || minimumSequence == "" {
		return errors.New("install handoff requires a configured desktop updater")
	}
	local, err := windows.KnownFolderPath(windows.FOLDERID_LocalAppData, windows.KF_FLAG_DEFAULT)
	if err != nil {
		return err
	}
	root, err := installedDesktopRoot(local)
	if err != nil {
		return err
	}
	state := filepath.Join(local, transactionRootName())
	if err := checkDetachedWorker(state, root); err != nil {
		return err
	}
	return handoffWithWindow(pid, filepath.Join(root, "current", desktopExe), input, output, shutdownWindow(stopSession))
}

func handoffFromDesktop(pid uint32, root string, input, output *os.File) error {
	return handoffFromExecutable(pid, filepath.Join(root, "current", desktopExe), input, output)
}

func handoffFromExecutable(pid uint32, expectedPath string, input, output *os.File) error {
	return handoffWithWindow(pid, expectedPath, input, output, approvalWindow)
}

func handoffWithWindow(pid uint32, expectedPath string, input, output *os.File, window time.Duration) error {
	for _, pipe := range []*os.File{input, output} {
		kind, err := windows.GetFileType(windows.Handle(pipe.Fd()))
		if err != nil || kind != windows.FILE_TYPE_PIPE {
			return errors.New("handoff requires redirected desktop pipes")
		}
	}
	handle, err := openDesktopProcess(pid, expectedPath)
	if err != nil {
		return err
	}
	defer windows.CloseHandle(handle)
	return waitForApprovedExit(handle, input, output, window-5*time.Second)
}

func openDesktopProcess(pid uint32, expectedPath string) (windows.Handle, error) {
	var ownerSession, workerSession uint32
	if pid == 0 || pid == uint32(os.Getpid()) || windows.ProcessIdToSessionId(pid, &ownerSession) != nil ||
		windows.ProcessIdToSessionId(uint32(os.Getpid()), &workerSession) != nil || ownerSession != workerSession {
		return 0, errors.New("desktop is outside the update worker session")
	}
	handle, err := windows.OpenProcess(windows.SYNCHRONIZE|windows.PROCESS_QUERY_LIMITED_INFORMATION, false, pid)
	if err != nil {
		return 0, err
	}
	path := make([]uint16, 32768)
	size := uint32(len(path))
	err = windows.QueryFullProcessImageName(handle, 0, &path[0], &size)
	if err != nil || !strings.EqualFold(windows.UTF16ToString(path[:size]), expectedPath) {
		windows.CloseHandle(handle)
		return 0, errors.New("unexpected desktop executable for installation handoff")
	}
	return handle, nil
}

func waitForApprovedExit(handle windows.Handle, input io.Reader, output io.Writer, timeout time.Duration) error {
	deadline := time.Now().Add(timeout)
	var err error
	if _, err = io.WriteString(output, "READY\n"); err != nil {
		return err
	}
	approved := make(chan bool, 1)
	go func() {
		var command [6]byte
		_, err := io.ReadFull(input, command[:])
		approved <- err == nil && string(command[:]) == "exit\r\n"
	}()
	select {
	case ok := <-approved:
		if !ok {
			return errors.New("desktop did not approve the installation")
		}
	case <-time.After(time.Until(deadline)):
		return errors.New("desktop installation approval timed out")
	}
	remaining := time.Until(deadline)
	if remaining <= 0 {
		return errors.New("desktop exit budget exhausted")
	}
	status, err := windows.WaitForSingleObject(handle, uint32(remaining.Milliseconds()))
	if err != nil || status != windows.WAIT_OBJECT_0 {
		return errors.New("desktop did not exit normally within the maintenance window")
	}
	var code uint32
	if err := windows.GetExitCodeProcess(handle, &code); err != nil || code != 0 {
		return errors.New("desktop exited without successful shutdown")
	}
	return nil
}

func awaitingRecovery(state string) (bool, error) {
	journal, err := findRecoveryJournal(state)
	return journal != "", err
}

func findRecoveryJournal(state string) (string, error) {
	entries, err := os.ReadDir(state)
	if err != nil {
		return "", err
	}
	var found string
	for _, entry := range entries {
		if !strings.HasPrefix(entry.Name(), journalPrefix) {
			continue
		}
		path := filepath.Join(state, entry.Name())
		if !entry.IsDir() || entry.Type()&os.ModeSymlink != 0 {
			return "", errors.New("invalid transaction directory")
		}
		if err := wintransaction.EnsurePrivateDirectory(path); err != nil {
			return "", err
		}
		pending, err := installtxn.NeedsRecovery(path)
		if err != nil {
			return "", err
		}
		if pending {
			if found != "" {
				return "", errors.New("multiple desktop transactions need recovery")
			}
			found = path
		}
	}
	return found, nil
}

func installStaged(cache string, release updatefeed.Release, refresh func() (updatefeed.Catalog, error), desktopPID uint32, stopSession bool) error {
	if installProduct != desktopProduct() {
		return errors.New("this build does not enable desktop installation")
	}
	local, err := windows.KnownFolderPath(windows.FOLDERID_LocalAppData, windows.KF_FLAG_DEFAULT)
	if err != nil {
		return err
	}
	closeLocal, err := wintransaction.LeaseDirectories(local)
	if err != nil {
		return err
	}
	defer closeLocal()
	state := filepath.Join(local, transactionRootName())
	root, err := installedDesktopRoot(local)
	if err != nil {
		return err
	}
	if err := wintransaction.EnsurePrivateDirectory(state); err != nil {
		return err
	}
	closeState, err := wintransaction.LeaseDirectories(state)
	if err != nil {
		return err
	}
	defer closeState()
	closeRoot, err := wintransaction.LeaseDirectories(root)
	if err != nil {
		return err
	}
	defer closeRoot()
	if err := wintransaction.CheckInstallationACL(root); err != nil {
		return err
	}

	tx := &desktopTransaction{root: root, state: state,
		old:       velopackbundle.Identity{ID: desktopProduct(), MainExe: desktopExe, Version: currentVersion},
		candidate: velopackbundle.Identity{ID: desktopProduct(), MainExe: desktopExe, Version: release.Version}}
	if err := checkDetachedWorker(state, root); err != nil {
		return err
	}
	image, err := imageSHA(filepath.Join(state, workerDir, workerExe))
	if err != nil {
		return err
	}
	tx.workerPin = hex.EncodeToString(image)
	tx.openProgress = func() (func(string), func()) {
		return showWorkerProgress(release.Version, filepath.Join(root, "current", desktopExe))
	}

	tx.stopSession = stopSession
	return tx.applyApprovedOffer(cache, release, refresh, func() error {
		return awaitDesktopExit(stopSession, desktopPID, os.Stdin, os.Stdout)
	})
}

func (t *desktopTransaction) applyApprovedOffer(cache string, release updatefeed.Release, refresh func() (updatefeed.Catalog, error), handoff func() error) error {
	// The desktop still owns the installation lease during read-only backup.
	// Never request shutdown until the retained package and live offer pass.
	return withInstallPayload(cache, release, t.candidate, refresh, func(payload string) error {
		t.beforeExit = true
		var closeProgress func()
		defer func() {
			t.unlock()
			if closeProgress != nil {
				closeProgress()
			}
		}()
		t.authorize = func() error {
			return authorizeHandoff(t.stopSession, cache, release, refresh, handoff, func() error {
				if t.openProgress != nil {
					t.progress, closeProgress = t.openProgress()
				}
				t.report("正在等待安装权限")
				if err := t.lock(); err != nil {
					return err
				}
				if pending, err := awaitingRecovery(t.state); err != nil || pending {
					return errors.Join(errors.New("pending or invalid desktop transaction requires recovery"), err)
				}
				// Recompare the retained package under our own exclusive lease.
				if err := t.installation.VerifyRestored(t.old); err != nil {
					return err
				}
				t.beforeExit = false
				return nil
			})
		}
		return t.install(payload)
	})
}

// One budget covers approval, exit and reacquiring the installation lease.
const approvalWindow = time.Minute

// Only an explicit session shutdown gets the longer offline interval.
// Ordinary installs and recovery retain the original one-minute ceiling.
func shutdownWindow(stopSession bool) time.Duration {
	if stopSession {
		return 150 * time.Second
	}
	return approvalWindow
}

var errShortWindow = errors.New("catalog expires during shutdown window")

// This approval is confined to one verified payload and one synchronous
// desktop shutdown. Never persist it or reuse it on a later click.
func authorizeHandoff(stopSession bool, cache string, release updatefeed.Release, refresh func() (updatefeed.Catalog, error), handoff, acquire func() error) error {
	catalog, err := refresh()
	if err != nil {
		return err
	}
	return finishHandoff(stopSession, cache, release, catalog, handoff, acquire, time.Now)
}

func finishHandoff(stopSession bool, cache string, release updatefeed.Release, catalog updatefeed.Catalog, handoff, acquire func() error, now func() time.Time) error {
	start := now()
	if err := validateInstallCatalog(cache, release, catalog, start); err != nil {
		return err
	}
	window := shutdownWindow(stopSession)
	if !catalog.Expires.After(start.Add(window)) {
		return errShortWindow
	}
	if err := handoff(); err != nil {
		return err
	}
	if err := acquire(); err != nil {
		return err
	}
	end := now()
	if end.Before(start) || end.Sub(start) > window {
		return errors.New("desktop installation approval expired")
	}
	return validateInstallCatalog(cache, release, catalog, end)
}

func (t *desktopTransaction) install(payload string) error {
	var random [16]byte
	if _, err := rand.Read(random[:]); err != nil {
		return err
	}
	journal := filepath.Join(t.state, journalPrefix+hex.EncodeToString(random[:]))
	installation, err := desktopinstall.Open(t.root, journal)
	if err != nil {
		return err
	}
	defer installation.Close()
	t.installation, t.payload = installation, payload
	if t.workerPin != "" {
		if err := saveRecoveryPlan(journal, t.old.Version, t.workerPin); err != nil {
			return err
		}
		identity, err := wintransaction.DirectoryIdentity(t.root)
		if err != nil {
			return err
		}
		if err := saveCheckpoint(filepath.Join(journal, recoveryDestination), recoveryLocation{Root: t.root, Identity: identity}); err != nil {
			return err
		}
	}
	defer func() {
		if t.receipt != nil {
			t.receipt.Abort()
		}
	}()
	if err := installtxn.Install(journal, t); err != nil {
		if t.workerPin != "" && !t.beforeExit {
			if errors.Is(err, installtxn.ErrRecovered) {
				return errors.Join(err, t.restartOld("restored"))
			}
			// A post-backup catalog failure may leave the installation entirely
			// unchanged. Reopen it only after verifying the retained package and
			// confirming that no incomplete mutation is recorded.
			if pending, stateErr := installtxn.NeedsRecovery(journal); stateErr == nil && !pending &&
				t.installation.VerifyRestored(t.old) == nil {
				return errors.Join(err, t.restartOld("unchanged"))
			}
		}
		return err
	}
	if err := t.receipt.Commit(); err != nil {
		if errors.Is(err, startup.ErrChangedBeforeCommit) {
			result := installtxn.RollbackUnstarted(journal, t, err)
			if t.workerPin != "" && errors.Is(result, installtxn.ErrRecovered) {
				return errors.Join(result, t.restartOld("restored"))
			}
			return result
		}
		return fmt.Errorf("release committed but desktop restart was not confirmed: %w", err)
	}
	t.report("安装完成")
	return nil
}
