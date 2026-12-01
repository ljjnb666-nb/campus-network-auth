//go:build windows

package main

import (
	"context"
	"crypto/ed25519"
	"crypto/tls"
	"crypto/x509"
	"encoding/json"
	"errors"
	"fmt"
	"net/http"
	"net/url"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func TestMain(m *testing.M) {
	// This branch is compiled exclusively into disposable go test binaries.
	if mode := os.Getenv("CHEZHI_TEST_UI_WORKER"); mode != "" && len(os.Args) >= 2 &&
		(os.Args[1] == "check" || os.Args[1] == "stage") {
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
	switch {
	case len(os.Args) == 2 && os.Args[1] == "check":
	case len(os.Args) == 3 && os.Args[1] == "stage":
		approved = os.Args[2]
	default:
		return errors.New("invalid isolated update operation")
	}
	if mode == "synthetic" {
		const digest = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
		if os.Args[1] == "stage" && approved != digest {
			return errors.New("synthetic staging offer did not match")
		}
		return json.NewEncoder(os.Stdout).Encode(map[string]string{"version": "1.1.0", "offer_sha256": digest, "notes": "isolated UI confirmation"})
	}
	if mode != "signed" {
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
	transport := &http.Transport{TLSClientConfig: &tls.Config{RootCAs: ca, MinVersion: tls.VersionTLS12}}
	defer transport.CloseIdleConnections()
	client := &http.Client{
		Timeout:       45 * time.Second,
		CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse },
		Transport: roundTripFunc(func(req *http.Request) (*http.Response, error) {
			if req.URL.Host != "update.082515.online" ||
				(req.URL.Path != "/internal/catalog-envelope.json" && !strings.HasPrefix(req.URL.Path, "/packages/")) {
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
	refresh, err := catalogSession(root, client, keys, channel, floor)
	if err != nil {
		return err
	}
	return executeUpdate(os.Args[1], approved, 0, root, client, refresh)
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
	t.Log("FIXTURE_WINFORMS_DOWNLOAD_NO_YES_PASS " + mode)
}

func TestInstalledUpdatePanelInteraction(t *testing.T) {
	base := selfUpgradeFixtureBase(t)
	runInstalledUpdatePanel(t, base, strings.Repeat("a", 64), "synthetic", "", "")
}
