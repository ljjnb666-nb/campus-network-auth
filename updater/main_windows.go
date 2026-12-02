//go:build windows

// CheZhi.Update verifies and stages Windows update packages without executing them.
package main

import (
	"bytes"
	"context"
	"crypto/ed25519"
	"crypto/rand"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"strconv"
	"strings"
	"syscall"
	"time"
	"unsafe"

	"chezhi.local/windowsupdater/internal/wintransaction"
	"chezhi.local/windowsupdater/updatefeed"
	"golang.org/x/sys/windows"
)

const origin = "https://update.082515.online"

var trustedKeys string // Release tooling must pin distinct Ed25519 public keys.
var currentVersion string
var minimumSequence string // Linker-pinned initial replay protection.
var channel = "stable"

func readLimited(reader io.Reader, max int64) ([]byte, error) {
	data, err := io.ReadAll(io.LimitReader(reader, max+1))
	if int64(len(data)) > max {
		return nil, errors.New("size limit exceeded")
	}
	return data, err
}

func response(client *http.Client, path string, offset int64) (*http.Response, error) {
	req, err := http.NewRequest(http.MethodGet, origin+path, nil)
	if err != nil {
		return nil, err
	}
	req.Header.Set("Accept-Encoding", "identity")
	if offset != 0 {
		req.Header.Set("Range", fmt.Sprintf("bytes=%d-", offset))
	}
	res, err := client.Do(req)
	if err != nil {
		return nil, errors.New("update distribution unavailable")
	}
	return res, nil
}

func get(client *http.Client, path string, max int64) ([]byte, error) {
	res, err := response(client, path, 0)
	if err != nil {
		return nil, err
	}
	defer res.Body.Close()
	if res.StatusCode != 200 {
		return nil, errors.New("unexpected distribution response")
	}
	return readLimited(res.Body, max)
}

func mutex() (func(), error) {
	name, _ := syscall.UTF16PtrFromString(`Local\CheZhi.Update.Stage.v1`)
	handle, _, last := syscall.NewLazyDLL("kernel32.dll").NewProc("CreateMutexW").Call(0, 0, uintptr(unsafe.Pointer(name)))
	if handle == 0 {
		return nil, errors.New("updater lock unavailable")
	}
	closeHandle := func() { syscall.CloseHandle(syscall.Handle(handle)) }
	if last == syscall.Errno(183) {
		closeHandle()
		return nil, errors.New("updater already running")
	}
	return closeHandle, nil
}

func saveCheckpoint(path string, state updatefeed.Checkpoint) error {
	f, err := os.CreateTemp(filepath.Dir(path), ".state-")
	if err != nil {
		return err
	}
	defer os.Remove(f.Name())
	err = json.NewEncoder(f).Encode(state)
	if err == nil {
		err = f.Sync()
	}
	closed := f.Close()
	if err != nil {
		return err
	}
	if closed != nil {
		return closed
	}
	return os.Rename(f.Name(), path)
}

// catalogSession keeps the checkpoint outside the replaceable application
// directory. An updater from any installed version resumes the same sequence.
func catalogSession(root string, client *http.Client, keys []ed25519.PublicKey, name string, floor uint64) (func() (updatefeed.Catalog, error), error) {
	path := filepath.Join(root, "checkpoint.json")
	var checkpoint updatefeed.Checkpoint
	if f, err := wintransaction.OpenReadLocked(path); err == nil {
		body, err := readLimited(f, 2048)
		f.Close()
		if err != nil || json.Unmarshal(body, &checkpoint) != nil {
			return nil, errors.New("invalid update checkpoint")
		}
	} else if !os.IsNotExist(err) {
		return nil, err
	}
	return func() (updatefeed.Catalog, error) {
		catalog, next, err := fetchCatalog(client, keys, name, checkpoint, floor, time.Now())
		if err != nil {
			return updatefeed.Catalog{}, err
		}
		if err := saveCheckpoint(path, next); err != nil {
			return updatefeed.Catalog{}, err
		}
		checkpoint = next
		return catalog, nil
	}, nil
}

type downloadProgress struct {
	downloaded, total, transferred int64
	started, reported              time.Time
}

func (p *downloadProgress) Write(b []byte) (int, error) {
	n := len(b)
	p.downloaded += int64(n)
	p.transferred += int64(n)
	now := time.Now()
	if now.Sub(p.reported) >= time.Second || p.downloaded == p.total {
		seconds := now.Sub(p.started).Seconds()
		var speed int64
		if seconds > 0 {
			speed = int64(float64(p.transferred) / seconds)
		}
		_ = json.NewEncoder(os.Stderr).Encode(map[string]int64{"downloaded": p.downloaded, "remaining": p.total - p.downloaded, "bytes_per_second": speed})
		p.reported = now
	}
	return n, nil
}

func stage(client *http.Client, root string, release updatefeed.Release) error {
	verified := filepath.Join(root, release.PackageSHA256+".verified.exe")
	if _, err := os.Lstat(verified); err == nil {
		return verifyQuarantinedPackage(verified, release)
	} else if !os.IsNotExist(err) {
		return err
	}
	part := filepath.Join(root, release.PackageSHA256+".part")
	partial, err := wintransaction.OpenUpdateFile(part, syscall.GENERIC_READ|syscall.GENERIC_WRITE, syscall.OPEN_ALWAYS)
	if err != nil {
		return err
	}
	defer partial.Close()
	info, err := partial.Stat()
	if err != nil {
		return err
	}
	offset := info.Size()
	if offset > release.Bytes {
		return errors.New("partial package exceeds signed size")
	}
	if offset < release.Bytes {
		res, err := response(client, "/packages/"+release.PackageSHA256+".exe", offset)
		if err != nil {
			return err
		}
		defer res.Body.Close()
		if res.StatusCode == http.StatusPartialContent && offset > 0 {
			expected := fmt.Sprintf("bytes %d-%d/%d", offset, release.Bytes-1, release.Bytes)
			if res.Header.Get("Content-Range") != expected {
				return errors.New("invalid resume range")
			}
		} else if res.StatusCode == 200 {
			offset = 0
		} else {
			return errors.New("unexpected package response")
		}
		remaining := release.Bytes - offset
		if res.ContentLength >= 0 && res.ContentLength != remaining {
			return errors.New("package response length mismatch")
		}
		if _, err := partial.Seek(offset, io.SeekStart); err != nil {
			return err
		}
		if offset == 0 {
			if err := partial.Truncate(0); err != nil {
				return err
			}
		}
		now := time.Now()
		progress := &downloadProgress{downloaded: offset, total: release.Bytes, started: now, reported: now}
		written, err := io.Copy(io.MultiWriter(partial, progress), io.LimitReader(res.Body, remaining+1))
		if err == nil {
			err = partial.Sync()
		}
		if err != nil {
			return errors.New("download interrupted; partial saved")
		}
		if written != remaining {
			return errors.New("package download size mismatch")
		}
	}
	if _, err := partial.Seek(0, io.SeekStart); err != nil {
		return err
	}
	err = release.VerifyPackage(partial)
	closeErr := partial.Close()
	if err != nil {
		_ = os.Remove(part)
		return err
	}
	if closeErr != nil {
		return closeErr
	}
	// The system verifier needs the real extension. This file is never executed here.
	quarantine := filepath.Join(root, release.PackageSHA256+".unverified.exe")
	if _, err := os.Lstat(quarantine); err == nil {
		return errors.New("quarantined package needs operator review")
	} else if !os.IsNotExist(err) {
		return err
	}
	if err := os.Rename(part, quarantine); err != nil {
		return err
	}
	if err := verifyQuarantinedPackage(quarantine, release); err != nil {
		return err
	}
	return os.Rename(quarantine, verified)
}

func verifyQuarantinedPackage(path string, release updatefeed.Release) error {
	locked, err := wintransaction.OpenReadLocked(path)
	if err != nil {
		return err
	}
	defer locked.Close()
	if err := release.VerifyPackage(locked); err != nil {
		return err
	}
	return publisher(path, release.PublisherSHA256)
}

func publisher(path, expected string) error {
	shell := filepath.Join(os.Getenv("SystemRoot"), "System32", "WindowsPowerShell", "v1.0", "powershell.exe")
	ctx, cancel := context.WithTimeout(context.Background(), 45*time.Second)
	defer cancel()
	script := `$ErrorActionPreference='Stop'; Import-Module (Join-Path $PSHOME 'Modules\Microsoft.PowerShell.Security\Microsoft.PowerShell.Security.psd1'); $s=Get-AuthenticodeSignature -LiteralPath $env:CHEZHI_PACKAGE; if($s.Status -ne 'Valid' -or $null -eq $s.SignerCertificate){exit 3}; $h=[Security.Cryptography.SHA256]::Create(); try { [BitConverter]::ToString($h.ComputeHash($s.SignerCertificate.RawData)).Replace('-','').ToLowerInvariant() } finally {$h.Dispose()}`
	c := exec.CommandContext(ctx, shell, "-NoProfile", "-NonInteractive", "-Command", script)
	c.Env = append(os.Environ(), "CHEZHI_PACKAGE="+path)
	actual, err := c.Output()
	if err != nil || strings.TrimSpace(string(actual)) != expected {
		return errors.New("Authenticode publisher verification failed")
	}
	return nil
}

func fetchCatalog(client *http.Client, keys []ed25519.PublicKey, channel string, checkpoint updatefeed.Checkpoint, floor uint64, now time.Time) (updatefeed.Catalog, updatefeed.Checkpoint, error) {
	body, err := get(client, "/"+channel+"/catalog-envelope.json", 48*1024)
	if err != nil {
		return updatefeed.Catalog{}, checkpoint, err
	}
	var envelope struct {
		Catalog   []byte `json:"catalog"`
		Signature []byte `json:"signature"`
	}
	if err := json.Unmarshal(body, &envelope); err != nil {
		return updatefeed.Catalog{}, checkpoint, errors.New("invalid catalog envelope")
	}
	catalog, next, err := updatefeed.Accept(envelope.Catalog, envelope.Signature, keys, channel, checkpoint, now)
	if err != nil {
		return updatefeed.Catalog{}, checkpoint, err
	}
	if catalog.Sequence < floor {
		return updatefeed.Catalog{}, checkpoint, errors.New("catalog below trusted sequence floor")
	}
	return catalog, next, nil
}

func offerDigest(release updatefeed.Release) string {
	// The feed only admits this fixed, canonical release structure.
	raw, _ := json.Marshal(release)
	return fmt.Sprintf("%x", sha256.Sum256(raw))
}

func matchesOffer(release *updatefeed.Release, approved string) bool {
	return release != nil && offerDigest(*release) == approved
}

var errOfferChanged = errors.New("selected offer changed")

func stageSelected(client *http.Client, root string, release *updatefeed.Release, approved string, refresh func() (updatefeed.Catalog, error)) error {
	if !matchesOffer(release, approved) {
		return errOfferChanged
	}
	if err := stage(client, root, *release); err != nil {
		return err
	}
	latest, err := refresh()
	if err != nil {
		return err
	}
	if !matchesOffer(latest.Release, approved) {
		return errOfferChanged
	}
	return nil
}

func localCohort(root string) ([32]byte, error) {
	var cohort [32]byte
	path := filepath.Join(root, "rollout-cohort")
	file, err := wintransaction.OpenReadLocked(path)
	if err == nil {
		defer file.Close()
		data, err := readLimited(file, int64(len(cohort)))
		if err != nil || len(data) != len(cohort) || bytes.Equal(data, cohort[:]) {
			return cohort, errors.New("invalid rollout cohort")
		}
		copy(cohort[:], data)
		return cohort, nil
	}
	if !os.IsNotExist(err) {
		return cohort, err
	}
	if _, err := rand.Read(cohort[:]); err != nil {
		return cohort, err
	}
	file, err = wintransaction.OpenUpdateFile(path, syscall.GENERIC_WRITE, syscall.CREATE_NEW)
	if err != nil {
		return cohort, err
	}
	_, writeErr := file.Write(cohort[:])
	return cohort, errors.Join(writeErr, file.Sync(), file.Close())
}

func evaluateLocalOffer(catalog updatefeed.Catalog, root, installed string) (updatefeed.OfferPolicy, error) {
	var cohort [32]byte
	if catalog.Release != nil && catalog.Release.RolloutPercent > 0 && catalog.Release.RolloutPercent < 100 {
		var err error
		cohort, err = localCohort(root)
		if err != nil {
			return updatefeed.OfferPolicy{}, err
		}
	}
	return updatefeed.EvaluateOffer(catalog, installed, cohort)
}

func run(operation, approved string, desktopPID uint32) error {
	switch operation {
	case "check":
		if approved != "" {
			return errors.New("check does not take an offer digest")
		}
	case "stage", "install":
		if pin, err := hex.DecodeString(approved); err != nil || len(pin) != sha256.Size ||
			approved != strings.ToLower(approved) {
			return errors.New("operation requires the selected offer digest")
		}
		if operation == "install" && (installProduct != desktopProduct || desktopPID == 0) {
			return errors.New("this build does not enable desktop installation")
		}
	default:
		return errors.New("use check, stage <offer_sha256>, or install <offer_sha256>")
	}
	floor, keys, err := releaseTrust()
	if err != nil {
		return err
	}
	releaseLock, err := mutex()
	if err != nil {
		return err
	}
	defer releaseLock()
	cache, err := windows.KnownFolderPath(windows.FOLDERID_LocalAppData, windows.KF_FLAG_DEFAULT)
	if err != nil {
		return err
	}
	closeCache, err := wintransaction.LeaseDirectories(cache)
	if err != nil {
		return err
	}
	defer closeCache()
	root := filepath.Join(cache, "CheZhi.Update."+channel)
	if err := os.Mkdir(root, 0700); err != nil && !os.IsExist(err) {
		return err
	}
	closeDirectories, err := wintransaction.LeaseDirectories(root)
	if err != nil {
		return err
	}
	defer closeDirectories()
	client := &http.Client{Timeout: 4 * time.Minute, CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}
	refresh, err := catalogSession(root, client, keys, channel, floor)
	if err != nil {
		return err
	}
	return executeUpdate(operation, approved, desktopPID, root, client, refresh)
}

func releaseTrust() (uint64, []ed25519.PublicKey, error) {
	if channel != "stable" && channel != "internal" {
		return 0, nil, errors.New("unsupported update channel")
	}
	if _, err := updatefeed.IsNewer(currentVersion, currentVersion); err != nil {
		return 0, nil, errors.New("updater has no build-time version")
	}
	floor, err := strconv.ParseUint(minimumSequence, 10, 64)
	if err != nil || floor == 0 {
		return 0, nil, errors.New("updater has no trusted sequence floor")
	}
	var keys []ed25519.PublicKey
	for _, value := range strings.Split(trustedKeys, ",") {
		key, err := hex.DecodeString(value)
		if err != nil || len(key) != ed25519.PublicKeySize {
			return 0, nil, errors.New("updater has no trusted release key")
		}
		keys = append(keys, key)
	}
	return floor, keys, nil
}

func executeUpdate(operation, approved string, desktopPID uint32, root string, client *http.Client, refresh func() (updatefeed.Catalog, error)) error {
	catalog, err := refresh()
	if err != nil {
		return err
	}
	if operation != "check" && !matchesOffer(catalog.Release, approved) {
		fmt.Println("offer-changed")
		return nil
	}
	if catalog.Release == nil {
		fmt.Println("no-release")
		return nil
	}
	policy, err := evaluateLocalOffer(catalog, root, currentVersion)
	if err != nil {
		return err
	}
	if !policy.Eligible {
		fmt.Println("up-to-date")
		return nil
	}
	if operation == "install" {
		return installStaged(root, *catalog.Release, refresh, desktopPID)
	}
	if operation == "stage" {
		if err := stageSelected(client, root, catalog.Release, approved, refresh); errors.Is(err, errOfferChanged) {
			fmt.Println("offer-changed")
			return nil
		} else if err != nil {
			return err
		}
	}
	return json.NewEncoder(os.Stdout).Encode(struct {
		*updatefeed.Release
		OfferSHA256      string `json:"offer_sha256"`
		Required         bool   `json:"required"`
		PolicyValidUntil int64  `json:"policy_valid_until"`
	}{catalog.Release, offerDigest(*catalog.Release), policy.Required, catalog.Expires.Unix()})
}

func main() {
	if len(os.Args) >= 2 && os.Args[1] == "recover" {
		var pid uint64
		var err error
		switch len(os.Args) {
		case 2:
		case 3:
			pid, err = strconv.ParseUint(os.Args[2], 10, 32)
			if err == nil && pid == 0 {
				err = errors.New("invalid recovery desktop process ID")
			}
		default:
			err = errors.New("invalid recovery arguments")
		}
		if err == nil {
			err = recoverInstalled(uint32(pid))
		}
		if err != nil {
			fmt.Fprintln(os.Stderr, err)
			os.Exit(1)
		}
		return
	}
	if len(os.Args) < 2 || len(os.Args) > 4 || (os.Args[1] == "install") != (len(os.Args) == 4) {
		fmt.Fprintln(os.Stderr, "use check, stage <offer_sha256>, or the desktop install handoff")
		os.Exit(2)
	}
	var approved string
	var desktopPID uint32
	if len(os.Args) >= 3 {
		approved = os.Args[2]
	}
	if len(os.Args) == 4 {
		pin, digestErr := hex.DecodeString(approved)
		pid, pidErr := strconv.ParseUint(os.Args[3], 10, 32)
		if digestErr != nil || len(pin) != sha256.Size || strings.ToLower(approved) != approved || pidErr != nil {
			fmt.Fprintln(os.Stderr, "invalid desktop install handoff")
			os.Exit(2)
		}
		desktopPID = uint32(pid)
	}
	if err := run(os.Args[1], approved, desktopPID); err != nil {
		if os.Args[1] == "install" && errors.Is(err, wintransaction.ErrInsufficientSpace) {
			fmt.Fprintln(os.Stdout, "SPACE")
		}
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
}
