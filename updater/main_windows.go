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
	"regexp"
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

// Public distribution is an independent, binary-pinned HTTPS hostname.
var publicUpdateHost string

func distributionOrigin() string {
	if channel == updatefeed.PublicStable {
		return "https://" + publicUpdateHost
	}
	return origin
}

var trustedKeys string // Release tooling must pin distinct Ed25519 public keys.
var currentVersion string
var minimumSequence string // Linker-pinned initial replay protection.
var channel = "stable"

var visibleUpdateLinks = regexp.MustCompile(`(?i)(?:(?:[a-z][a-z0-9+.-]*://|www\.|mailto:)[^\s<>\x{3000}-\x{9fff}]+|\b(?:[a-z0-9-]+\.)+[a-z]{2,}(?::[0-9]+)?(?:/[^\s<>\x{3000}-\x{9fff}]*)?)`)

func updateDisplayText(value string) string {
	return strings.TrimSpace(visibleUpdateLinks.ReplaceAllString(value, ""))
}

func readLimited(reader io.Reader, max int64) ([]byte, error) {
	data, err := io.ReadAll(io.LimitReader(reader, max+1))
	if int64(len(data)) > max {
		return nil, errors.New("size limit exceeded")
	}
	return data, err
}

func get(ctx context.Context, client *http.Client, path string, max int64) ([]byte, error) {
	res, err := requestDistribution(ctx, client, distributionOrigin()+path, 0, "")
	if err != nil {
		if ctx.Err() != nil {
			return nil, ctx.Err()
		}
		return nil, distributionError(err)
	}
	defer res.Body.Close()
	if res.StatusCode != 200 {
		if temporaryHTTP(res.StatusCode) {
			return nil, errDistributionInterrupted
		}
		return nil, fmt.Errorf("%w: unexpected catalog HTTP %d", errPackageResponse, res.StatusCode)
	}
	body, err := io.ReadAll(io.LimitReader(res.Body, max+1))
	if err != nil {
		if ctx.Err() != nil {
			return nil, ctx.Err()
		}
		return nil, errDistributionInterrupted
	}
	if int64(len(body)) > max {
		return nil, errors.New("size limit exceeded")
	}
	return body, nil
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

func saveCheckpoint(path string, state any) error {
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
	downloaded, total int64
	reported          time.Time
	report            func(transferEvent)
}

func (p *downloadProgress) Write(b []byte) (int, error) {
	n := len(b)
	p.downloaded += int64(n)
	now := time.Now()
	if p.report != nil && (now.Sub(p.reported) >= 200*time.Millisecond || p.downloaded == p.total) {
		p.report(transferEvent{"downloading", p.downloaded, p.total, 0})
		p.reported = now
	}
	return n, nil
}

func stage(client *http.Client, root string, release updatefeed.Release) error {
	return stageWithProgress(context.Background(), client, root, release, nil)
}

var errPackageIntegrity = errors.New("package failed verification")
var errCatalogVerification = errors.New("catalog failed verification")

type catalogVerificationError struct{ error }

func (err catalogVerificationError) Unwrap() error        { return err.error }
func (err catalogVerificationError) Is(target error) bool { return target == errCatalogVerification }

func stageWithProgress(ctx context.Context, client *http.Client, root string, release updatefeed.Release, report func(transferEvent)) error {
	verifyProgress := func() {
		if report != nil {
			report(transferEvent{"verifying", release.Bytes, release.Bytes, 0})
		}
	}
	verified := filepath.Join(root, release.PackageSHA256+".verified.exe")
	if _, err := os.Lstat(verified); err == nil {
		verifyProgress()
		if err := verifyQuarantinedPackage(verified, release); err != nil {
			return errors.Join(errPackageIntegrity, err)
		}
		return nil
	} else if !os.IsNotExist(err) {
		return err
	}
	part := filepath.Join(root, release.PackageSHA256+".part")
	partial, err := wintransaction.OpenUpdateFile(part, syscall.GENERIC_READ|syscall.GENERIC_WRITE, syscall.OPEN_ALWAYS)
	if err != nil {
		return err
	}
	defer partial.Close()
	packageClient := *client
	packageClient.Timeout = 0 // Each transfer has a bounded inactivity deadline.
	if err := downloadWithRetry(ctx, &packageClient, partial, release, packageMirrorHost, report); err != nil {
		return err
	}
	verifyProgress()
	if _, err := partial.Seek(0, io.SeekStart); err != nil {
		return err
	}
	err = release.VerifyPackage(partial)
	closeErr := partial.Close()
	if err != nil {
		_ = os.Remove(part)
		_ = os.Remove(part + ".resume")
		return errors.Join(errPackageIntegrity, err)
	}
	if closeErr != nil {
		return closeErr
	}
	_ = os.Remove(part + ".resume")
	if err := ctx.Err(); err != nil {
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
		return errors.Join(errPackageIntegrity, err)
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
	return verifyReleaseProof(path, release)
}

var errAuthenticodePublisher = errors.New("Authenticode publisher verification failed")

func verifyReleaseProof(path string, release updatefeed.Release) error {
	switch updateTrustScope {
	case "":
		if release.PackageSignature != "" {
			return errUntrustedPublisher
		}
		return publisher(path, release.PublisherSHA256)
	case updatefeed.SelfSignedSchema:
		_, catalogKeys, err := releaseTrust()
		if err != nil {
			return err
		}
		packageKeys, err := configuredPackageKeys(catalogKeys)
		if err != nil {
			return err
		}
		return updatefeed.VerifyPackageClaim(channel, release, packageKeys)
	default:
		return errors.New("invalid updater build scope")
	}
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
		return errAuthenticodePublisher
	}
	return nil
}

func fetchCatalog(client *http.Client, keys []ed25519.PublicKey, channel string, checkpoint updatefeed.Checkpoint, floor uint64, now func() time.Time) (updatefeed.Catalog, updatefeed.Checkpoint, error) {
	return fetchCatalogForScope(client, keys, updatefeed.Schema, channel, checkpoint, floor, now)
}

func fetchCatalogForScope(client *http.Client, keys []ed25519.PublicKey, scope, channel string, checkpoint updatefeed.Checkpoint, floor uint64, now func() time.Time) (updatefeed.Catalog, updatefeed.Checkpoint, error) {
	return fetchCatalogWithContext(context.Background(), client, keys, scope, channel, checkpoint, floor, now)
}

func fetchCatalogWithContext(ctx context.Context, client *http.Client, keys []ed25519.PublicKey, scope, channel string, checkpoint updatefeed.Checkpoint, floor uint64, now func() time.Time) (updatefeed.Catalog, updatefeed.Checkpoint, error) {
	path := "/" + channel + "/catalog-envelope.json"
	if scope == updatefeed.SelfSignedSchema {
		path = "/self-signed" + path
	} else if scope != updatefeed.Schema {
		return updatefeed.Catalog{}, checkpoint, errors.New("invalid updater build scope")
	}
	body, err := get(ctx, client, path, 48*1024)
	if err != nil {
		return updatefeed.Catalog{}, checkpoint, err
	}
	var envelope struct {
		Catalog   []byte `json:"catalog"`
		Signature []byte `json:"signature"`
	}
	if err := json.Unmarshal(body, &envelope); err != nil {
		return updatefeed.Catalog{}, checkpoint, catalogVerificationError{errors.New("invalid catalog envelope")}
	}
	catalog, next, err := updatefeed.AcceptForSchema(envelope.Catalog, envelope.Signature, keys, scope, channel, checkpoint, now())
	if err != nil {
		return updatefeed.Catalog{}, checkpoint, catalogVerificationError{err}
	}
	if catalog.Sequence < floor {
		return updatefeed.Catalog{}, checkpoint, catalogVerificationError{errors.New("catalog below trusted sequence floor")}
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
	return stageSelectedWithProgress(context.Background(), client, root, release, approved, refresh, nil)
}

func stageSelectedWithProgress(ctx context.Context, client *http.Client, root string, release *updatefeed.Release, approved string, refresh func() (updatefeed.Catalog, error), report func(transferEvent)) error {
	if !matchesOffer(release, approved) {
		return errOfferChanged
	}
	if err := stageWithProgress(ctx, client, root, *release, report); err != nil {
		return err
	}
	latest, err := refreshForTransfer(ctx, refresh, release.Bytes, report)
	if err != nil {
		return err
	}
	if !matchesOffer(latest.Release, approved) {
		return errOfferChanged
	}
	return nil
}

func refreshForTransfer(ctx context.Context, refresh func() (updatefeed.Catalog, error), downloaded int64, report func(transferEvent)) (updatefeed.Catalog, error) {
	var budget transferBudget
	for delay := time.Second; ; delay = nextTransferDelay(delay) {
		if err := ctx.Err(); err != nil {
			return updatefeed.Catalog{}, err
		}
		catalog, err := refresh()
		if !errors.Is(err, errDistributionInterrupted) || !budget.retry(downloaded) {
			return catalog, err
		}
		if err := waitTransferRetry(ctx, delay, downloaded, downloaded, report); err != nil {
			return updatefeed.Catalog{}, err
		}
	}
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

func validatePublicDistribution() error {
	if channel != updatefeed.PublicStable || updateTrustScope != updatefeed.SelfSignedSchema ||
		installProduct != desktopProduct() || !validDistributionHost(publicUpdateHost) ||
		distributionOrigin() == origin || packageMirrorHost != "" {
		return errors.New("public update distribution is not configured")
	}
	return nil
}

func run(operation, approved string, desktopPID uint32) error {
	stopSession := operation == "install-stop"
	if stopSession {
		operation = "install"
	}
	desktopStage := operation == "stage-desktop"
	if desktopStage {
		operation = "stage"
	}
	if operation == "validate-public-config" {
		if approved != "" || desktopPID != 0 {
			return errors.New("configuration validation takes no arguments")
		}
		if err := validatePublicDistribution(); err != nil {
			return err
		}
		floor, keys, err := releaseTrust()
		if err != nil {
			return err
		}
		packages, err := configuredPackageKeys(keys)
		if err != nil {
			return err
		}
		_, _, err = recoveryTrustForScope(updateTrustScope, channel, floor, keys, packages)
		return err
	}
	switch operation {
	case "check", "stats":
		if approved != "" {
			return errors.New("operation does not take an offer digest")
		}
	case "stage", "install":
		if pin, err := hex.DecodeString(approved); err != nil || len(pin) != sha256.Size ||
			approved != strings.ToLower(approved) {
			return errors.New("operation requires the selected offer digest")
		}
		if operation == "install" && (installProduct != desktopProduct() || desktopPID == 0) {
			return errors.New("this build does not enable desktop installation")
		}
	default:
		return errors.New("use check, stats, stage <offer_sha256>, or install <offer_sha256>")
	}
	if !updatefeed.SupportedChannel(channel) {
		return errors.New("unsupported update channel")
	}
	var floor uint64
	var keys, packages []ed25519.PublicKey
	var publishers []string
	scope := updatefeed.Schema
	cachePrefix := "CheZhi.Update."
	switch updateTrustScope {
	case "":
		if trustedPackageKeys != "" {
			return errors.New("unexpected Ed25519 Setup keys in commercial build")
		}
	case updatefeed.SelfSignedSchema:
		scope = updateTrustScope
		cachePrefix = "CheZhi.Update.SelfSigned."
	default:
		return errors.New("invalid updater build scope")
	}
	if channel == updatefeed.PublicStable {
		if err := validatePublicDistribution(); err != nil {
			return err
		}
	}
	if operation != "stats" {
		var err error
		floor, keys, err = releaseTrust()
		if err != nil {
			return err
		}
		if scope == updatefeed.SelfSignedSchema {
			packages, err = configuredPackageKeys(keys)
		} else {
			publishers, err = parseTrustedPublishers(trustedPublishers)
		}
		if err != nil {
			return err
		}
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
	root := filepath.Join(cache, cachePrefix+channel)
	if operation != "stats" {
		if err := os.Mkdir(root, 0700); err != nil && !os.IsExist(err) {
			return err
		}
	}
	closeDirectories, err := wintransaction.LeaseDirectories(root)
	if err != nil {
		return err
	}
	defer closeDirectories()
	if operation == "stats" {
		return exportOutcomes(root, channel, os.Stdout)
	}
	timeout := 4 * time.Minute
	if operation == "install" || operation == "stage" || operation == "check" && channel == updatefeed.PublicStable {
		timeout = 10 * time.Second
	}
	client := &http.Client{Timeout: timeout, CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	refresh, err := catalogSessionWithContext(ctx, root, client, keys, channel, floor, scope, publishers, packages)
	if err != nil {
		return err
	}
	if operation == "install" {
		query := refresh
		refresh = func() (updatefeed.Catalog, error) {
			catalog, err := query()
			if err != nil {
				return catalog, errors.Join(errInstallReview, err)
			}
			return catalog, nil
		}
	}
	install := func(release updatefeed.Release) error {
		return installStaged(root, release, refresh, desktopPID, stopSession)
	}
	var report func(transferEvent)
	if operation == "stage" {
		// The desktop owns the redirected stdin writer for this download.
		// Losing it must release the stage lock even if the UI could not send
		// its cancel byte. A standalone stage may have no stdin.
		go func() {
			var signal [1]byte
			if n, err := os.Stdin.Read(signal[:]); n != 0 || desktopStage && err != nil {
				cancel()
			}
		}()
		encoder := json.NewEncoder(os.Stderr)
		report = func(event transferEvent) { _ = encoder.Encode(event) }
	}
	return executeUpdateWithProgress(ctx, operation, approved, root, client, refresh, install, func(result string) {
		// Local audit persistence is best effort and never changes the actual
		// update verdict or reports unconfirmed attempts as successful.
		_ = nextOutcome(root, channel, operation, result, time.Now())
	}, report)
}

func releaseTrust() (uint64, []ed25519.PublicKey, error) {
	if !updatefeed.SupportedChannel(channel) {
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

func executeUpdate(operation, approved, root string, client *http.Client, refresh func() (updatefeed.Catalog, error), install func(updatefeed.Release) error, observe func(string)) (err error) {
	return executeUpdateWithProgress(context.Background(), operation, approved, root, client, refresh, install, observe, nil)
}

func executeUpdateWithProgress(ctx context.Context, operation, approved, root string, client *http.Client, refresh func() (updatefeed.Catalog, error), install func(updatefeed.Release) error, observe func(string), report func(transferEvent)) (err error) {
	outcome := "other"
	defer func() {
		if observe != nil {
			if err != nil {
				outcome = outcomeForError(err)
			}
			observe(outcome)
		}
	}()
	var catalog updatefeed.Catalog
	if operation == "stage" {
		catalog, err = refreshForTransfer(ctx, refresh, 0, report)
	} else {
		catalog, err = refresh()
	}
	if err != nil {
		return err
	}
	if operation != "check" && !matchesOffer(catalog.Release, approved) {
		outcome = "state_changed"
		if operation == "install" {
			return errOfferChanged
		}
		fmt.Println("offer-changed")
		return nil
	}
	if catalog.Release == nil {
		outcome = "no_offer"
		fmt.Println("no-release")
		return nil
	}
	if operation == "check" && channel == updatefeed.PublicStable && catalog.Release.Version == currentVersion {
		outcome = "no_offer"
		return json.NewEncoder(os.Stdout).Encode(struct {
			Result  string `json:"result"`
			Version string `json:"version"`
			Notes   string `json:"notes"`
		}{"current-release", catalog.Release.Version, updateDisplayText(catalog.Release.Notes)})
	}
	policy, err := evaluateLocalOffer(catalog, root, currentVersion)
	if err != nil {
		return err
	}
	if !policy.Eligible {
		if operation == "install" {
			return errOfferChanged
		}
		outcome = "no_offer"
		if operation == "check" && channel == updatefeed.PublicStable {
			fmt.Println("no-applicable-update")
		} else {
			fmt.Println("up-to-date")
		}
		return nil
	}
	if operation == "install" {
		if install == nil {
			return errors.New("no desktop installation handler")
		}
		outcome = "applied"
		return install(*catalog.Release)
	}
	outcome = "offer"
	if operation == "stage" {
		outcome = "ready"
		if err := stageSelectedWithProgress(ctx, client, root, catalog.Release, approved, refresh, report); errors.Is(err, errOfferChanged) {
			outcome = "state_changed"
			fmt.Println("offer-changed")
			return nil
		} else if err != nil {
			return err
		}
	}
	visibleRelease := *catalog.Release
	visibleRelease.Notes = updateDisplayText(visibleRelease.Notes)
	return json.NewEncoder(os.Stdout).Encode(struct {
		*updatefeed.Release
		OfferSHA256      string `json:"offer_sha256"`
		Required         bool   `json:"required"`
		PolicyValidUntil int64  `json:"policy_valid_until"`
	}{&visibleRelease, offerDigest(*catalog.Release), policy.Required, catalog.Expires.Unix()})
}

var errInstallReview = errors.New("installation publication review failed")

func installReply(err error) string {
	switch {
	case errors.Is(err, wintransaction.ErrInsufficientSpace):
		return "SPACE"
	case errors.Is(err, wintransaction.ErrUnsafeInstallACL):
		return "ACLNO"
	case errors.Is(err, errShortWindow):
		return "SHORT"
	case errors.Is(err, errOfferChanged):
		return "STALE"
	case errors.Is(err, errPackageIntegrity):
		return "BADPK"
	case errors.Is(err, errInstallReview), errors.Is(err, errCatalogVerification), errors.Is(err, errUntrustedPublisher):
		return "CHECK"
	}
	return "ERROR"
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
			if desktopPID := pid; desktopPID != 0 && errors.Is(err, wintransaction.ErrUnsafeInstallACL) {
				fmt.Fprintln(os.Stdout, "ACLNO")
			}
			fmt.Fprintln(os.Stderr, updateDisplayText(err.Error()))
			os.Exit(1)
		}
		return
	}
	if len(os.Args) < 2 || len(os.Args) > 4 || (os.Args[1] == "install" || os.Args[1] == "install-stop") != (len(os.Args) == 4) {
		fmt.Fprintln(os.Stderr, "use check, stats, stage <offer_sha256>, or the desktop install handoff")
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
		if os.Args[1] == "install" || os.Args[1] == "install-stop" {
			fmt.Fprintln(os.Stdout, installReply(err))
		}
		if os.Args[1] == "stage" || os.Args[1] == "stage-desktop" {
			code := "stage-failed"
			switch {
			case errors.Is(err, errDistributionInterrupted):
				code = "stage-paused"
			case errors.Is(err, errPackageIntegrity), errors.Is(err, errUntrustedPublisher):
				code = "stage-integrity"
			case errors.Is(err, errCatalogVerification):
				code = "stage-catalog"
			case errors.Is(err, errPackageResponse):
				code = "stage-response"
			case errors.Is(err, wintransaction.ErrInsufficientSpace), errors.Is(err, syscall.Errno(112)), errors.Is(err, syscall.Errno(39)):
				code = "stage-space"
			case errors.Is(err, os.ErrPermission):
				code = "stage-cache"
			}
			fmt.Fprintln(os.Stdout, code)
		}
		fmt.Fprintln(os.Stderr, updateDisplayText(err.Error()))
		os.Exit(1)
	}
}
