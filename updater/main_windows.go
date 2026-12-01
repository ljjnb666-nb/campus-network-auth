//go:build windows

// CheZhi.Update verifies and stages Windows update packages without executing them.
package main

import (
	"context"
	"crypto/ed25519"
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

	"chezhi.local/windowsupdater/updatefeed"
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

func regular(path string) (os.FileInfo, error) {
	st, err := os.Lstat(path)
	if err == nil && !st.Mode().IsRegular() {
		return nil, errors.New("unsafe update file")
	}
	return st, err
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
	var offset int64
	if st, err := regular(part); err == nil {
		offset = st.Size()
	} else if !os.IsNotExist(err) {
		return err
	}
	if offset > release.Bytes {
		return errors.New("partial package exceeds signed size")
	}
	if offset < release.Bytes {
		res, err := response(client, "/packages/"+release.PackageSHA256+".exe", offset)
		if err != nil {
			return err
		}
		defer res.Body.Close()
		flags := os.O_CREATE | os.O_WRONLY | os.O_TRUNC
		if res.StatusCode == http.StatusPartialContent && offset > 0 {
			expected := fmt.Sprintf("bytes %d-%d/%d", offset, release.Bytes-1, release.Bytes)
			if res.Header.Get("Content-Range") != expected {
				return errors.New("invalid resume range")
			}
			flags = os.O_CREATE | os.O_WRONLY | os.O_APPEND
		} else if res.StatusCode == 200 {
			offset = 0
		} else {
			return errors.New("unexpected package response")
		}
		remaining := release.Bytes - offset
		if res.ContentLength >= 0 && res.ContentLength != remaining {
			return errors.New("package response length mismatch")
		}
		file, err := os.OpenFile(part, flags, 0600)
		if err != nil {
			return err
		}
		now := time.Now()
		progress := &downloadProgress{downloaded: offset, total: release.Bytes, started: now, reported: now}
		written, err := io.Copy(io.MultiWriter(file, progress), io.LimitReader(res.Body, remaining+1))
		if err == nil {
			err = file.Sync()
		}
		closeErr := file.Close()
		if err != nil {
			return errors.New("download interrupted; partial saved")
		}
		if closeErr != nil {
			return closeErr
		}
		if written != remaining {
			return errors.New("package download size mismatch")
		}
	}
	file, err := os.Open(part)
	if err != nil {
		return err
	}
	err = release.VerifyPackage(file)
	file.Close()
	if err != nil {
		_ = os.Remove(part)
		return err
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

func openReadLocked(path string) (*os.File, error) {
	name, err := syscall.UTF16PtrFromString(path)
	if err != nil {
		return nil, err
	}
	handle, err := syscall.CreateFile(name, syscall.GENERIC_READ, syscall.FILE_SHARE_READ, nil,
		syscall.OPEN_EXISTING, syscall.FILE_FLAG_OPEN_REPARSE_POINT, 0)
	if err != nil {
		return nil, err
	}
	var info syscall.ByHandleFileInformation
	err = syscall.GetFileInformationByHandle(handle, &info)
	if err != nil || info.FileAttributes&(syscall.FILE_ATTRIBUTE_DIRECTORY|syscall.FILE_ATTRIBUTE_REPARSE_POINT) != 0 || info.NumberOfLinks != 1 {
		_ = syscall.CloseHandle(handle)
		return nil, errors.New("unsafe staged package identity")
	}
	return os.NewFile(uintptr(handle), path), nil
}

func verifyQuarantinedPackage(path string, release updatefeed.Release) error {
	locked, err := openReadLocked(path)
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

func run(operation string) error {
	if operation != "check" && operation != "stage" {
		return errors.New("use check or stage")
	}
	if channel != "stable" && channel != "internal" {
		return errors.New("unsupported update channel")
	}
	if _, err := updatefeed.IsNewer(currentVersion, currentVersion); err != nil {
		return errors.New("updater has no build-time version")
	}
	floor, err := strconv.ParseUint(minimumSequence, 10, 64)
	if err != nil || floor == 0 {
		return errors.New("updater has no trusted sequence floor")
	}
	var keys []ed25519.PublicKey
	for _, value := range strings.Split(trustedKeys, ",") {
		key, err := hex.DecodeString(value)
		if err != nil || len(key) != ed25519.PublicKeySize {
			return errors.New("updater has no trusted release key")
		}
		keys = append(keys, key)
	}
	releaseLock, err := mutex()
	if err != nil {
		return err
	}
	defer releaseLock()
	cache, err := os.UserCacheDir()
	if err != nil {
		return err
	}
	root := filepath.Join(cache, "CheZhi.Update."+channel)
	if err := os.Mkdir(root, 0700); err != nil && !os.IsExist(err) {
		return err
	}
	if st, err := os.Lstat(root); err != nil || !st.IsDir() {
		return errors.New("unsafe updater directory")
	}
	path := filepath.Join(root, "checkpoint.json")
	var checkpoint updatefeed.Checkpoint
	if _, err := regular(path); err == nil {
		f, err := os.Open(path)
		if err != nil {
			return err
		}
		body, err := readLimited(f, 2048)
		f.Close()
		if err != nil || json.Unmarshal(body, &checkpoint) != nil {
			return errors.New("invalid update checkpoint")
		}
	} else if !os.IsNotExist(err) {
		return err
	}
	client := &http.Client{Timeout: 4 * time.Minute, CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}
	refresh := func() (updatefeed.Catalog, error) {
		catalog, next, err := fetchCatalog(client, keys, channel, checkpoint, floor, time.Now())
		if err != nil {
			return updatefeed.Catalog{}, err
		}
		if err := saveCheckpoint(path, next); err != nil {
			return updatefeed.Catalog{}, err
		}
		checkpoint = next
		return catalog, nil
	}
	catalog, err := refresh()
	if err != nil {
		return err
	}
	if catalog.Release == nil {
		fmt.Println("no-release")
		return nil
	}
	newer, err := updatefeed.IsNewer(catalog.Release.Version, currentVersion)
	if err != nil {
		return err
	}
	if !newer {
		fmt.Println("up-to-date")
		return nil
	}
	if operation == "stage" {
		if err := stage(client, root, *catalog.Release); err != nil {
			return err
		}
		latest, err := refresh()
		if err != nil {
			return err
		}
		if latest.Release == nil || *latest.Release != *catalog.Release {
			return errors.New("staged update was withdrawn or changed")
		}
	}
	return json.NewEncoder(os.Stdout).Encode(catalog.Release)
}

func main() {
	if len(os.Args) != 2 {
		fmt.Fprintln(os.Stderr, "use check or stage")
		os.Exit(2)
	}
	if err := run(os.Args[1]); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
}
