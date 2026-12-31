//go:build windows

package main

import (
	"bytes"
	"crypto/ed25519"
	"crypto/rand"
	"crypto/sha256"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"chezhi.local/windowsupdater/internal/wintransaction"
	"chezhi.local/windowsupdater/updatefeed"
)

func TestUpdateDisplayTextRemovesAddresses(t *testing.T) {
	for _, note := range []string{"Fix transfer https://example.invalid/releases", "Fix transfer example.invalid:4080/releases"} {
		if got := updateDisplayText(note); got != "Fix transfer" {
			t.Fatalf("unexpected visible update text %q", got)
		}
	}
}

type roundTripFunc func(*http.Request) (*http.Response, error)

func (f roundTripFunc) RoundTrip(req *http.Request) (*http.Response, error) { return f(req) }

func TestStageResumeRejectsUnsignedPackage(t *testing.T) {
	root := t.TempDir()
	body := "fixture-unsigned"
	sum := fmt.Sprintf("%x", sha256.Sum256([]byte(body)))
	release := updatefeed.Release{Bytes: int64(len(body)), PackageSHA256: sum, PublisherSHA256: strings.Repeat("a", 64)}
	path := filepath.Join(root, sum+".part")
	if err := os.WriteFile(path, []byte(body[:5]), 0600); err != nil {
		t.Fatal(err)
	}
	client := &http.Client{Transport: roundTripFunc(func(req *http.Request) (*http.Response, error) {
		if req.URL.Host != "update.082515.online" || req.Header.Get("Range") != "bytes=5-" {
			t.Fatal("unexpected request")
		}
		return &http.Response{StatusCode: 206, Header: http.Header{"Content-Range": []string{fmt.Sprintf("bytes 5-%d/%d", len(body)-1, len(body))}},
			Body: io.NopCloser(strings.NewReader(body[5:])), ContentLength: int64(len(body) - 5)}, nil
	})}
	err := stage(client, root, release)
	if err == nil || !strings.Contains(err.Error(), "Authenticode") {
		t.Fatalf("wrong result %v", err)
	}
	if _, err := os.Stat(filepath.Join(root, sum+".verified.exe")); !os.IsNotExist(err) {
		t.Fatal("untrusted package published")
	}
	if b, err := os.ReadFile(filepath.Join(root, sum+".unverified.exe")); err != nil || string(b) != body {
		t.Fatal("unexpected quarantine contents")
	}
}

func TestReleaseBuildIsDisabledWithoutPins(t *testing.T) {
	if err := run("check", "", 0); err == nil || !strings.Contains(err.Error(), "build-time version") {
		t.Fatalf("missing configuration did not fail closed: %v", err)
	}
}

func TestStageRequiresExactSelectedOffer(t *testing.T) {
	if err := run("stage", "", 0); err == nil || !strings.Contains(err.Error(), "selected offer") {
		t.Fatalf("stage without a selected offer: %v", err)
	}
	selected := updatefeed.Release{Version: "1.2.0", Notes: "Reviewed", Policy: "normal", PackageSHA256: strings.Repeat("a", 64)}
	digest := offerDigest(selected)
	if !matchesOffer(&selected, digest) || matchesOffer(nil, digest) {
		t.Fatal("original or withdrawn offer evaluated incorrectly")
	}
	changed := selected
	changed.Notes = "Changed"
	if matchesOffer(&changed, digest) {
		t.Fatal("changed metadata accepted with the same package")
	}
	changed = selected
	changed.PackageSHA256 = strings.Repeat("b", 64)
	if matchesOffer(&changed, digest) {
		t.Fatal("different package accepted with the same version")
	}
}

func TestStageRefusesHardLinkedPartialBeforeNetworkOrWrite(t *testing.T) {
	root := t.TempDir()
	victim := filepath.Join(root, "fixture.txt")
	if err := os.WriteFile(victim, []byte("do not change"), 0600); err != nil {
		t.Fatal(err)
	}
	release := updatefeed.Release{Bytes: 100, PackageSHA256: strings.Repeat("a", 64)}
	if err := os.Link(victim, filepath.Join(root, release.PackageSHA256+".part")); err != nil {
		t.Fatal(err)
	}
	client := &http.Client{Transport: roundTripFunc(func(_ *http.Request) (*http.Response, error) {
		t.Fatal("hard-linked partial reached the distribution endpoint")
		return nil, nil
	})}
	if err := stage(client, root, release); err == nil || !strings.Contains(err.Error(), "unsafe") {
		t.Fatalf("hard-linked partial was not rejected: %v", err)
	}
	if data, err := os.ReadFile(victim); err != nil || string(data) != "do not change" {
		t.Fatalf("file sharing changed the existing fixture: %v", err)
	}
}

func TestRolloutCohortIsPersistedInPrivateUpdaterDirectory(t *testing.T) {
	root := t.TempDir()
	first, err := localCohort(root)
	if err != nil || first == ([32]byte{}) {
		t.Fatalf("could not create local cohort: %v", err)
	}
	again, err := localCohort(root)
	if err != nil || again != first {
		t.Fatalf("cohort changed between updater calls: %v", err)
	}
	if err := os.WriteFile(filepath.Join(root, "rollout-cohort"), []byte{1}, 0600); err != nil {
		t.Fatal(err)
	}
	if _, err := localCohort(root); err == nil {
		t.Fatal("corrupt cohort silently reassigned")
	}
}

func TestWindowsUpdateMutex(t *testing.T) {
	release, err := mutex()
	if err != nil {
		t.Fatal(err)
	}
	defer release()
	if close, err := mutex(); err == nil {
		close()
		t.Fatal("second updater accepted")
	}
}

func TestFetchCatalogRejectsFirstInstallBelowFloor(t *testing.T) {
	key, secret, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	now := time.Date(2026, 12, 1, 0, 0, 0, 0, time.UTC)
	value := updatefeed.Catalog{Schema: updatefeed.Schema, Channel: "internal", Sequence: 12, Issued: now, Expires: now.Add(time.Hour)}
	raw, err := json.Marshal(value)
	if err != nil {
		t.Fatal(err)
	}
	sig := ed25519.Sign(secret, raw)
	client := &http.Client{Transport: roundTripFunc(func(req *http.Request) (*http.Response, error) {
		if req.URL.Path != "/internal/catalog-envelope.json" {
			t.Fatal("unexpected update route")
		}
		body, err := json.Marshal(map[string][]byte{"catalog": raw, "signature": sig})
		if err != nil {
			t.Fatal(err)
		}
		return &http.Response{StatusCode: 200, Body: io.NopCloser(bytes.NewReader(body))}, nil
	})}
	keys := []ed25519.PublicKey{key}
	empty := updatefeed.Checkpoint{}
	clock := func() time.Time { return now }
	if _, state, err := fetchCatalog(client, keys, "internal", empty, 13, clock); err == nil || state != empty {
		t.Fatalf("below-floor response accepted: %+v, %v", state, err)
	}
	if _, state, err := fetchCatalog(client, keys, "internal", empty, 12, clock); err != nil || state.Sequence != 12 {
		t.Fatalf("at-floor response rejected: %+v, %v", state, err)
	}
}

type expiresOnEOF struct {
	io.Reader
	expire func()
}

func (body expiresOnEOF) Read(p []byte) (int, error) {
	n, err := body.Reader.Read(p)
	if err == io.EOF {
		body.expire()
	}
	return n, err
}

func TestFetchCatalogRejectsExpiryWhileReceivingBody(t *testing.T) {
	key, secret, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	issued := time.Date(2026, 12, 1, 0, 0, 0, 0, time.UTC)
	expires := issued.Add(time.Hour)
	now := expires.Add(-time.Second)
	catalog := updatefeed.Catalog{Schema: updatefeed.Schema, Channel: "internal", Sequence: 12, Issued: issued, Expires: expires}
	raw, err := json.Marshal(catalog)
	if err != nil {
		t.Fatal(err)
	}
	envelope, err := json.Marshal(map[string][]byte{"catalog": raw, "signature": ed25519.Sign(secret, raw)})
	if err != nil {
		t.Fatal(err)
	}
	client := &http.Client{Transport: roundTripFunc(func(*http.Request) (*http.Response, error) {
		body := expiresOnEOF{Reader: bytes.NewReader(envelope), expire: func() { now = expires }}
		return &http.Response{StatusCode: 200, Body: io.NopCloser(body)}, nil
	})}
	checkpoint := updatefeed.Checkpoint{}
	_, next, err := fetchCatalog(client, []ed25519.PublicKey{key}, "internal", checkpoint, 12, func() time.Time { return now })
	if !errors.Is(err, errCatalogVerification) || err.Error() != "catalog outside validity window" || next != checkpoint {
		t.Fatalf("catalog expired during receive: checkpoint %+v, error %v", next, err)
	}
}

func TestReadLockRejectsMutationAndHardLinks(t *testing.T) {
	root := t.TempDir()
	p := filepath.Join(root, "fixture.exe")
	if err := os.WriteFile(p, []byte("fixture"), 0600); err != nil {
		t.Fatal(err)
	}
	h, err := wintransaction.OpenReadLocked(p)
	if err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(p, []byte("changed"), 0600); err == nil {
		h.Close()
		t.Fatal("write opened while verification locked")
	}
	if err := os.Rename(p, p+".renamed"); err == nil {
		h.Close()
		t.Fatal("rename opened while verification locked")
	}
	if err := h.Close(); err != nil {
		t.Fatal(err)
	}
	if err := os.Link(p, p+".linked"); err != nil {
		t.Fatal(err)
	}
	if file, err := wintransaction.OpenReadLocked(p); err == nil {
		file.Close()
		t.Fatal("hard-linked package accepted")
	}
}

func TestAuthenticodeChecksSignedSystemFixtureAndRejectsWrongSigner(t *testing.T) {
	shell := filepath.Join(os.Getenv("SystemRoot"), "System32", "WindowsPowerShell", "v1.0", "powershell.exe")
	raw, err := exec.Command(shell, "-NoProfile", "-NonInteractive", "-Command",
		`$ErrorActionPreference='Stop'; Import-Module (Join-Path $PSHOME 'Modules\Microsoft.PowerShell.Security\Microsoft.PowerShell.Security.psd1'); $s=Get-AuthenticodeSignature -LiteralPath (Join-Path $PSHOME 'powershell.exe'); if($s.Status -ne 'Valid'){ Write-Output ($s.Status.ToString()+' '+$s.StatusMessage+' '+$PSHOME); exit 3 }; $h=[Security.Cryptography.SHA256]::Create(); try {[BitConverter]::ToString($h.ComputeHash($s.SignerCertificate.RawData)).Replace('-','').ToLowerInvariant()} finally {$h.Dispose()}`).CombinedOutput()
	if err != nil {
		t.Fatalf("system signature: %v %s", err, raw)
	}
	pin := strings.TrimSpace(string(raw))
	data, err := os.ReadFile(shell)
	if err != nil {
		t.Fatal(err)
	}
	root := t.TempDir()
	digest := fmt.Sprintf("%x", sha256.Sum256(data))
	fixture := filepath.Join(root, digest+".verified.exe")
	if err := os.WriteFile(fixture, data, 0600); err != nil {
		t.Fatal(err)
	}
	release := updatefeed.Release{Bytes: int64(len(data)), PackageSHA256: digest, PublisherSHA256: pin}
	client := &http.Client{Transport: roundTripFunc(func(req *http.Request) (*http.Response, error) {
		t.Fatal("repeated staging attempted a new download")
		return nil, nil
	})}
	if err := stage(client, root, release); err != nil {
		t.Fatalf("could not reuse staged package: %v", err)
	}
	release.PublisherSHA256 = strings.Repeat("0", 64)
	if err := stage(client, root, release); err == nil {
		t.Fatal("staged package with wrong signer accepted")
	}
	release.PublisherSHA256 = pin
	if err := os.WriteFile(fixture, bytes.Repeat([]byte{1}, len(data)), 0600); err != nil {
		t.Fatal(err)
	}
	if err := stage(client, root, release); err == nil {
		t.Fatal("tampered staged package accepted")
	}
}

func TestCatalogSessionPreservesReplayFloorAcrossKeyRotation(t *testing.T) {
	oldPublic, oldPrivate, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	newPublic, newPrivate, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	now := time.Now().UTC().Add(-time.Minute)
	var body []byte
	serve := func(sequence uint64, signer ed25519.PrivateKey) {
		t.Helper()
		raw, err := json.Marshal(updatefeed.Catalog{
			Schema: updatefeed.Schema, Channel: "internal", Sequence: sequence, Issued: now, Expires: now.Add(time.Hour),
		})
		if err != nil {
			t.Fatal(err)
		}
		body, err = json.Marshal(map[string][]byte{"catalog": raw, "signature": ed25519.Sign(signer, raw)})
		if err != nil {
			t.Fatal(err)
		}
	}
	client := &http.Client{Transport: roundTripFunc(func(req *http.Request) (*http.Response, error) {
		if req.URL.String() != origin+"/internal/catalog-envelope.json" {
			t.Fatal("unexpected catalog route")
		}
		return &http.Response{StatusCode: 200, Body: io.NopCloser(bytes.NewReader(body))}, nil
	})}
	root := t.TempDir()
	start := func(keys ...ed25519.PublicKey) func() (updatefeed.Catalog, error) {
		t.Helper()
		refresh, err := catalogSession(root, client, keys, "internal", 40, []string{strings.Repeat("c", 64)})
		if err != nil {
			t.Fatal(err)
		}
		return refresh
	}
	expect := func(refresh func() (updatefeed.Catalog, error), sequence uint64) {
		t.Helper()
		catalog, err := refresh()
		if err != nil || catalog.Sequence != sequence {
			t.Fatalf("expected accepted catalog %d, got %d: %v", sequence, catalog.Sequence, err)
		}
	}
	serve(40, oldPrivate)
	expect(start(oldPublic), 40)

	overlap := start(oldPublic, newPublic)
	expect(overlap, 40)
	serve(41, newPrivate)
	expect(overlap, 41)

	newOnly := start(newPublic)
	expect(newOnly, 41)
	serve(42, oldPrivate)
	if _, err := newOnly(); err == nil {
		t.Fatal("new-only updater accepted a higher sequence signed with the retired key")
	}
	serve(40, newPrivate)
	if _, err := start(newPublic)(); err == nil {
		t.Fatal("trusted new key replayed a publication below the persisted checkpoint")
	}
	serve(41, newPrivate)
	expect(start(newPublic), 41)
}
