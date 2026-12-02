//go:build windows

package main

import (
	"context"
	"crypto/ed25519"
	"crypto/tls"
	"crypto/x509"
	"encoding/json"
	"fmt"
	"net"
	"net/http"
	"net/http/httptest"
	"net/url"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"chezhi.local/windowsupdater/updatefeed"
)

func selfUpgradeFixtureBase(t *testing.T) string {
	t.Helper()
	base := os.Getenv("CHEZHI_TEST_TRANSACTION_FIXTURE")
	if base == "" {
		t.Skip("requires isolated Velopack installation")
	}
	if !filepath.IsAbs(base) || !strings.HasPrefix(filepath.Base(base), "CheZhiM10BFixture") {
		t.Fatal("unexpected isolated product")
	}
	return base
}

func TestInstalledWorkerCatalogProbe(t *testing.T) {
	if os.Getenv("CHEZHI_TEST_WORKER_PROBE") != "1" {
		t.Skip("spawned by the updater replacement fixture")
	}
	base := selfUpgradeFixtureBase(t)
	if currentVersion != os.Getenv("CHEZHI_TEST_EXPECT_WORKER") {
		t.Fatalf("running updater version is %q", currentVersion)
	}
	endpoint, err := url.Parse(os.Getenv("CHEZHI_TEST_WORKER_ENDPOINT"))
	if err != nil || endpoint.Scheme != "https" || endpoint.Hostname() != "127.0.0.1" ||
		endpoint.Port() == "" || endpoint.User != nil || endpoint.Path != "" || endpoint.RawQuery != "" {
		t.Fatal("expected an isolated loopback HTTPS endpoint")
	}
	certBytes, err := os.ReadFile(os.Getenv("CHEZHI_TEST_WORKER_CA"))
	if err != nil {
		t.Fatal(err)
	}
	cert, err := x509.ParseCertificate(certBytes)
	if err != nil {
		t.Fatal(err)
	}
	ca := x509.NewCertPool()
	ca.AddCert(cert)
	transport := &http.Transport{
		TLSClientConfig: &tls.Config{RootCAs: ca, MinVersion: tls.VersionTLS12},
		DialContext:     (&net.Dialer{Timeout: 3 * time.Second}).DialContext,
	}
	defer transport.CloseIdleConnections()
	client := &http.Client{
		Timeout:       5 * time.Second,
		CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse },
		Transport: roundTripFunc(func(req *http.Request) (*http.Response, error) {
			if req.URL.Host != "update.082515.online" || req.URL.Path != "/internal/catalog-envelope.json" {
				return nil, fmt.Errorf("unexpected catalog destination in self-upgrade test")
			}
			request := req.Clone(req.Context())
			request.URL.Host = endpoint.Host
			request.Host = endpoint.Host
			return transport.RoundTrip(request)
		}),
	}
	floor, keys, err := releaseTrust()
	if err != nil {
		t.Fatal(err)
	}
	publishers, err := parseTrustedPublishers(trustedPublishers)
	if err != nil {
		t.Fatal(err)
	}
	cache := filepath.Join(base, "data", "worker-checkpoint")
	refresh, err := catalogSession(cache, client, keys, channel, floor, publishers)
	if err != nil {
		t.Fatal(err)
	}
	err = executeUpdate("check", "", cache, client, refresh, nil, nil)
	want := os.Getenv("CHEZHI_TEST_WORKER_ERROR")
	if want == "" && err != nil || want != "" && (err == nil || !strings.Contains(err.Error(), want)) {
		t.Fatalf("worker catalog verification: %v, want %q", err, want)
	}
	if err != nil {
		t.Log(err)
	}
}

func TestInstalledWorkerSelfUpgrade(t *testing.T) {
	base := selfUpgradeFixtureBase(t)
	phase := os.Getenv("CHEZHI_TEST_WORKER_PHASE")
	const replay = "catalog replay or sequence conflict"
	type probe struct {
		name, result, failure string
	}
	version := "1.0.0"
	var probes []probe
	switch phase {
	case "installed":
		probes = []probe{{"below-floor", "", "trusted sequence floor"}, {"normal", `"version":"1.1.0"`, ""}}
	case "upgraded":
		version = "1.1.0"
		probes = []probe{
			{"older", "", replay}, {"conflict", "", replay},
			{"forged", "", "untrusted catalog signature"},
			{"unapproved-publisher", "", "outside the updater trust pins"},
			{"normal", "up-to-date", ""}, {"successor-withdrawal", "no-release", ""}, {"withdrawal", "no-release", ""},
		}
	case "restored":
		probes = []probe{{"normal", "", replay}, {"withdrawal", "no-release", ""}}
	case "new-key-only":
		version = "1.1.0"
		probes = []probe{
			{"successor-withdrawal", "no-release", ""},
			{"legacy-future", "", "untrusted catalog signature"},
			{"successor-older", "", replay},
		}
	default:
		t.Fatal("missing self-upgrade lifecycle stage")
	}
	if err := os.Mkdir(filepath.Join(base, "data", "worker-checkpoint"), 0700); err != nil && !os.IsExist(err) {
		t.Fatal(err)
	}
	timePath := filepath.Join(base, "data", "worker-checkpoint", "test-issued.txt")
	if phase == "installed" {
		if err := os.WriteFile(timePath, []byte(time.Now().UTC().Truncate(time.Second).Format(time.RFC3339)), 0600); err != nil {
			t.Fatal(err)
		}
	}
	recordedTime, err := os.ReadFile(timePath)
	if err != nil {
		t.Fatal(err)
	}
	issued, err := time.Parse(time.RFC3339, string(recordedTime))
	if err != nil {
		t.Fatal(err)
	}
	// These seeds and their matching binary pins are public test data.
	// They are never used in a release build.
	var seed [32]byte
	for i := range seed {
		seed[i] = byte(i + 1)
	}
	trusted := ed25519.NewKeyFromSeed(seed[:])
	seed[0] = 0xfe
	successor := ed25519.NewKeyFromSeed(seed[:])
	seed[0] = 0xff
	untrusted := ed25519.NewKeyFromSeed(seed[:])

	publisherPin := os.Getenv("CHEZHI_TEST_WORKER_PUBLISHER")
	if _, err := parseTrustedPublishers(publisherPin); err != nil {
		t.Fatal(err)
	}
	var selected atomic.Int32
	server := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path != "/internal/catalog-envelope.json" {
			http.NotFound(w, r)
			return
		}
		name := probes[int(selected.Load())].name
		release := updatefeed.Release{
			Version: "1.1.0", Commit: strings.Repeat("a", 40), Policy: "normal",
			Bytes: 1024, PackageSHA256: strings.Repeat("b", 64), PublisherSHA256: publisherPin,
		}
		catalog := updatefeed.Catalog{Schema: updatefeed.Schema, Channel: "internal",
			Sequence: 51, Issued: issued, Expires: issued.Add(time.Hour), Release: &release}
		signer := trusted
		switch name {
		case "below-floor":
			catalog.Sequence = 39
		case "older":
			catalog.Sequence = 50
		case "conflict":
			release.Notes = "changed on the same sequence"
		case "withdrawal":
			catalog.Sequence, catalog.Release = 52, nil
		case "successor-withdrawal":
			catalog.Sequence, catalog.Release, signer = 52, nil, successor
		case "legacy-future":
			catalog.Sequence = 53
		case "successor-older":
			catalog.Sequence, signer = 50, successor
		case "forged":
			catalog.Sequence, signer = 52, untrusted
		case "unapproved-publisher":
			catalog.Sequence = 53
			release.PublisherSHA256 = strings.Repeat("0", 63) + "1"
		}
		raw, _ := json.Marshal(catalog)
		_ = json.NewEncoder(w).Encode(map[string][]byte{"catalog": raw, "signature": ed25519.Sign(signer, raw)})
	}))
	defer server.Close()
	certPath := filepath.Join(t.TempDir(), "test-ca.der")
	if err := os.WriteFile(certPath, server.Certificate().Raw, 0600); err != nil {
		t.Fatal(err)
	}
	program := filepath.Join(base, "installation", "current", workerExe)
	if phase == "new-key-only" {
		program = filepath.Join(base, "NewKeyOnlyWorker.exe")
	}
	for index, check := range probes {
		t.Run(check.name, func(t *testing.T) {
			selected.Store(int32(index))
			ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
			defer cancel()
			child := exec.CommandContext(ctx, program, "-test.run=^TestInstalledWorkerCatalogProbe$", "-test.v")
			child.Env = append(os.Environ(),
				"CHEZHI_TEST_WORKER_PROBE=1",
				"CHEZHI_TEST_WORKER_ENDPOINT="+server.URL,
				"CHEZHI_TEST_WORKER_CA="+certPath,
				"CHEZHI_TEST_EXPECT_WORKER="+version,
				"CHEZHI_TEST_WORKER_ERROR="+check.failure)
			out, err := child.CombinedOutput()
			if err != nil || !strings.Contains(string(out), "--- PASS: TestInstalledWorkerCatalogProbe") ||
				!strings.Contains(string(out), check.result+check.failure) {
				t.Fatalf("installed worker did not meet %s expectations: %v\n%s", phase, err, out)
			}
		})
	}
	if !t.Failed() {
		t.Log("FIXTURE_SIGNED_WORKER_REPLAY_STATE_" + strings.ToUpper(phase) + "_PASS")
	}
}
