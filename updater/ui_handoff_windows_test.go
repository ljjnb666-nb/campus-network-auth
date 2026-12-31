//go:build windows

package main

import (
	"bytes"
	"context"
	"crypto/ed25519"
	"crypto/tls"
	"crypto/x509"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"net/http"
	"net/url"
	"os"
	"os/exec"
	"path/filepath"
	"strconv"
	"strings"
	"testing"
	"time"

	"chezhi.local/windowsupdater/internal/wintransaction"
	"chezhi.local/windowsupdater/updatefeed"
	"chezhi.local/windowsupdater/velopackbundle"
)

func TestMain(m *testing.M) {
	// This branch is compiled exclusively into disposable go test binaries.
	if mode := os.Getenv("CHEZHI_TEST_UI_WORKER"); mode != "" && len(os.Args) >= 2 &&
		(os.Args[1] == "check" || os.Args[1] == "stage" || os.Args[1] == "stage-desktop" || os.Args[1] == "install") {
		if err := fixtureUpdateCommand(mode); err != nil {
			fmt.Fprintln(os.Stderr, err)
			os.Exit(1)
		}
		os.Exit(0)
	}
	os.Exit(m.Run())
}

func fixtureUpdateCommand(mode string) error {
	base := os.Getenv("CHEZHI_TEST_TRANSACTION_FIXTURE")
	if !filepath.IsAbs(base) || !strings.HasPrefix(filepath.Base(base), "CheZhiM10BFixture") || currentVersion != "1.0.0" {
		return errors.New("unexpected isolated UI updater")
	}
	var approved string
	var desktopPID uint64
	switch {
	case len(os.Args) == 2 && os.Args[1] == "check":
	case len(os.Args) == 3 && (os.Args[1] == "stage" || os.Args[1] == "stage-desktop"):
		approved = os.Args[2]
	case len(os.Args) == 4 && os.Args[1] == "install":
		approved = os.Args[2]
		pid, err := strconv.ParseUint(os.Args[3], 10, 32)
		if err != nil || pid == 0 {
			return errors.New("invalid fixture desktop PID")
		}
		desktopPID = pid
	default:
		return errors.New("invalid isolated update operation")
	}
	installed := filepath.Join(base, "installation")
	state := filepath.Join(base, wintransaction.RootName)
	handoff := func() error {
		if err := checkDetachedWorker(state, installed); err != nil {
			return err
		}
		return handoffFromExecutable(uint32(desktopPID), filepath.Join(installed, "current", "UpdatePanelFixture.exe"), os.Stdin, os.Stdout)
	}
	result := filepath.Join(base, "data", "ui-worker-completed")
	if mode == "synthetic" {
		const digest = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
		if os.Args[1] != "check" && approved != digest {
			return errors.New("synthetic staging offer did not match")
		}
		if desktopPID != 0 {
			if err := handoff(); err != nil {
				return err
			}
			return os.WriteFile(result, []byte(mode), 0600)
		}
		return json.NewEncoder(os.Stdout).Encode(map[string]string{"version": "1.1.0", "offer_sha256": digest, "notes": "isolated UI confirmation"})
	}
	if mode != "signed" && mode != "ed25519" {
		return errors.New("unknown isolated update mode")
	}
	endpoint, err := url.Parse(os.Getenv("CHEZHI_TEST_UI_ENDPOINT"))
	if err != nil || endpoint.Scheme != "https" || endpoint.Hostname() != "127.0.0.1" || endpoint.Port() == "" ||
		endpoint.User != nil || endpoint.Path != "" || endpoint.RawQuery != "" {
		return errors.New("expected isolated loopback HTTPS")
	}
	raw, err := os.ReadFile(os.Getenv("CHEZHI_TEST_UI_CA"))
	if err != nil {
		return err
	}
	cert, err := x509.ParseCertificate(raw)
	if err != nil {
		return err
	}
	ca := x509.NewCertPool()
	ca.AddCert(cert)
	catalogPath := "/internal/catalog-envelope.json"
	if mode == "ed25519" {
		catalogPath = "/self-signed" + catalogPath
	}
	transport := &http.Transport{TLSClientConfig: &tls.Config{RootCAs: ca, MinVersion: tls.VersionTLS12}}
	defer transport.CloseIdleConnections()
	client := &http.Client{
		Timeout:       45 * time.Second,
		CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse },
		Transport: roundTripFunc(func(req *http.Request) (*http.Response, error) {
			if req.URL.Host != "update.082515.online" ||
				(req.URL.Path != catalogPath && !strings.HasPrefix(req.URL.Path, "/packages/")) {
				return nil, errors.New("unexpected distribution request during UI test")
			}
			request := req.Clone(req.Context())
			request.URL.Host, request.Host = endpoint.Host, endpoint.Host
			return transport.RoundTrip(request)
		}),
	}
	floor, keys, err := releaseTrust()
	if err != nil {
		return err
	}
	root := filepath.Join(base, "data", "ui-inbox")
	var refresh func() (updatefeed.Catalog, error)
	if mode == "ed25519" {
		packageKeys, keyErr := configuredPackageKeys(keys)
		if keyErr != nil {
			return keyErr
		}
		refresh, err = catalogSessionForScope(root, client, keys, channel, floor, updatefeed.SelfSignedSchema, nil, packageKeys)
	} else {
		publishers, pinErr := parseTrustedPublishers(trustedPublishers)
		if pinErr != nil {
			return pinErr
		}
		refresh, err = catalogSession(root, client, keys, channel, floor, publishers)
	}
	if err != nil {
		return err
	}
	install := func(release updatefeed.Release) error {
		identity := velopackbundle.Identity{ID: filepath.Base(base), MainExe: "VelopackFixture.exe", Version: currentVersion}
		candidate := identity
		candidate.Version = release.Version
		digest, err := imageSHA(filepath.Join(state, workerDir, workerExe))
		if err != nil {
			return err
		}
		tx := &desktopTransaction{root: installed, state: state, old: identity, candidate: candidate, workerPin: hex.EncodeToString(digest)}
		if err := tx.applyApprovedOffer(root, release, refresh, handoff); err != nil {
			return err
		}
		return tx.receipt.Wait(5 * time.Second)
	}
	operation := os.Args[1]
	ctx := context.Background()
	var report func(transferEvent)
	if operation == "stage-desktop" {
		// Match the desktop helper's cancellation pipe, progress stream and
		// canonical stage outcome while keeping the isolated catalog and keys.
		operation = "stage"
		var cancel context.CancelFunc
		ctx, cancel = context.WithCancel(ctx)
		defer cancel()
		go func() {
			var signal [1]byte
			if n, readErr := os.Stdin.Read(signal[:]); n != 0 || readErr != nil {
				cancel()
			}
		}()
		encoder := json.NewEncoder(os.Stderr)
		report = func(event transferEvent) { _ = encoder.Encode(event) }
	}
	var recordErr error
	err = executeUpdateWithProgress(ctx, operation, approved, root, client, refresh, install, func(outcome string) {
		recordErr = nextOutcome(root, channel, operation, outcome, time.Now())
	}, report)
	if err := errors.Join(err, recordErr); err != nil {
		return err
	}
	if operation == "install" {
		return os.WriteFile(result, []byte(mode), 0600)
	}
	return nil
}

func uiFixtureSigner() ed25519.PrivateKey {
	var seed [32]byte
	for i := range seed {
		seed[i] = byte(i + 1)
	}
	return ed25519.NewKeyFromSeed(seed[:])
}

func runInstalledUpdatePanel(t *testing.T, base, pin, mode, serverURL, ca string) {
	t.Helper()
	ctx, cancel := context.WithTimeout(context.Background(), 100*time.Second)
	defer cancel()
	program := filepath.Join(base, "installation", "current", "UpdatePanelFixture.exe")
	cmd := exec.CommandContext(ctx, program)
	cmd.Env = append(os.Environ(),
		"CHEZHI_TEST_TRANSACTION_FIXTURE="+base, "CHEZHI_TEST_UI_WORKER="+mode,
		"CHEZHI_TEST_UI_APPROVED="+pin, "CHEZHI_TEST_UI_ENDPOINT="+serverURL, "CHEZHI_TEST_UI_CA="+ca)
	if out, err := cmd.CombinedOutput(); err != nil {
		t.Fatalf("WinForms update interaction failed: %v\n%s", err, out)
	}
	finished := filepath.Join(base, "data", "ui-worker-completed")
	deadline := time.Now().Add(60 * time.Second)
	for {
		raw, err := os.ReadFile(finished)
		if err == nil && string(raw) == mode {
			break
		}
		if err != nil && !os.IsNotExist(err) || !time.Now().Before(deadline) {
			t.Fatalf("detached updater did not report completion: %v", err)
		}
		time.Sleep(100 * time.Millisecond)
	}
	if mode == "signed" || mode == "ed25519" {
		var exported bytes.Buffer
		if err := exportOutcomes(filepath.Join(base, "data", "ui-inbox"), "internal", &exported); err != nil {
			t.Fatal(err)
		}
		summary, err := updatefeed.ParseOutcomeSummary(exported.Bytes())
		if err != nil || summary.Counts["check.offer"] == 0 || summary.Counts["stage.ready"] != 1 ||
			summary.Counts["install.applied"] != 1 {
			t.Fatalf("signed desktop outcomes did not match the completed update: %+v (%v)", summary, err)
		}
		t.Log("FIXTURE_SIGNED_WINFORMS_OUTCOME_EXPORT_PASS")
	}
	t.Log("FIXTURE_WINFORMS_DOWNLOAD_NO_YES_PASS " + mode)
	t.Log("FIXTURE_WINFORMS_DETACHED_WORKER_EXIT_PASS " + mode)
}

func TestInstalledUpdatePanelInteraction(t *testing.T) {
	base := selfUpgradeFixtureBase(t)
	runInstalledUpdatePanel(t, base, strings.Repeat("a", 64), "synthetic", "", "")
}
