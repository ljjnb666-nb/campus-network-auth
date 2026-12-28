package main

import (
	"bytes"
	"crypto/ed25519"
	"crypto/sha256"
	"encoding/json"
	"errors"
	"fmt"
	"net/http"
	"net/http/httptest"
	"net/url"
	"os"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"chezhi.local/windowsupdater/updatefeed"
	"chezhi.local/windowsupdater/velopackbundle"
)

const fixtureMirror = "update-fixture-mirror.invalid"

func TestPackageMirrorPinValidation(t *testing.T) {
	for _, bad := range []string{"http://other.invalid", "1.1.1.1", "other.invalid:443", "user@other.invalid",
		"other.invalid/file", "other.invalid?query", "-other.invalid", "other.invalid.", "update.082515.online"} {
		if _, err := mirrorOrigin(bad); err == nil {
			t.Errorf("accepted unsupported mirror pin %s", bad)
		}
	}
	if got, err := mirrorOrigin(fixtureMirror); err != nil || got != "https://"+fixtureMirror {
		t.Fatalf("valid pin rejected: %s (%v)", got, err)
	}
}

func TestPackageDownloadRefusesUnexpectedRangeWithoutMirror(t *testing.T) {
	partial, err := os.CreateTemp(t.TempDir(), "partial-")
	if err != nil {
		t.Fatal(err)
	}
	defer partial.Close()
	if _, err := partial.WriteString("part"); err != nil {
		t.Fatal(err)
	}
	client := &http.Client{Transport: roundTripFunc(func(req *http.Request) (*http.Response, error) {
		if req.URL.Host == fixtureMirror {
			t.Fatal("invalid primary range triggered failover")
		}
		return &http.Response{StatusCode: http.StatusPartialContent, Header: http.Header{"Content-Range": []string{"bytes 1-7/8"}},
			Body: http.NoBody, ContentLength: 4}, nil
	})}
	if err := downloadPackage(client, partial, updatefeed.Release{Bytes: 8, PackageSHA256: strings.Repeat("a", 64)}, fixtureMirror); err == nil ||
		!strings.Contains(err.Error(), "invalid resume range") {
		t.Fatalf("unexpected download result: %v", err)
	}
	if state, err := os.ReadFile(partial.Name()); err != nil || string(state) != "part" {
		t.Fatalf("invalid response touched the partial: %v", err)
	}
}

func testSignedPackageMirror(t *testing.T, setup []byte, release updatefeed.Release, identity velopackbundle.Identity) {
	cut := len(setup) / 3
	catalogPath := "/internal/catalog-envelope.json"
	packagePath := "/packages/" + release.PackageSHA256 + ".exe"
	secret := uiFixtureSigner()
	now := time.Now().UTC().Truncate(time.Second)
	var withdrawn, withdrawDuringMirror, tamperMirror atomic.Bool
	var primaryCatalog, primaryDownload, mirrorDownload atomic.Int32

	primary := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case catalogPath:
			primaryCatalog.Add(1)
			catalog := updatefeed.Catalog{Schema: updatefeed.Schema, Channel: "internal", Sequence: 51, Issued: now, Expires: now.Add(time.Hour), Release: &release}
			if withdrawn.Load() {
				catalog.Sequence, catalog.Release = 52, nil
			}
			raw, _ := json.Marshal(catalog)
			_ = json.NewEncoder(w).Encode(map[string][]byte{"catalog": raw, "signature": ed25519.Sign(secret, raw)})
		case packagePath:
			primaryDownload.Add(1)
			w.Header().Set("Content-Length", fmt.Sprint(len(setup)))
			_, _ = w.Write(setup[:cut])
		default:
			t.Error("unexpected primary route")
			http.NotFound(w, r)
		}
	}))
	defer primary.Close()
	mirror := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path != packagePath || r.Header.Get("Range") != fmt.Sprintf("bytes=%d-", cut) {
			t.Errorf("mirror received an unexpected request: path %s range %q", r.URL.Path, r.Header.Get("Range"))
			http.NotFound(w, r)
			return
		}
		mirrorDownload.Add(1)
		if withdrawDuringMirror.Load() {
			withdrawn.Store(true)
		}
		body := setup
		if tamperMirror.Load() {
			body = bytes.Clone(setup)
			body[cut] ^= 1
		}
		http.ServeContent(w, r, "fixture.exe", time.Time{}, bytes.NewReader(body))
	}))
	defer mirror.Close()
	client := &http.Client{CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse },
		Transport: roundTripFunc(func(r *http.Request) (*http.Response, error) {
			var server *httptest.Server
			switch "https://" + r.URL.Host {
			case origin:
				server = primary
			case "https://" + fixtureMirror:
				server = mirror
			default:
				return nil, errors.New("unexpected distribution host")
			}
			target, err := url.Parse(server.URL)
			if err != nil {
				return nil, err
			}
			req := r.Clone(r.Context())
			req.URL.Host = target.Host
			return server.Client().Transport.RoundTrip(req)
		})}
	pin := packageMirrorHost
	packageMirrorHost = fixtureMirror
	defer func() { packageMirrorHost = pin }()

	keys := []ed25519.PublicKey{secret.Public().(ed25519.PublicKey)}
	var checkpoint updatefeed.Checkpoint
	refresh := func() (updatefeed.Catalog, error) {
		catalog, next, err := fetchCatalog(client, keys, "internal", checkpoint, 51, func() time.Time { return now })
		if err == nil {
			checkpoint = next
		}
		return catalog, err
	}
	approved := offerDigest(release)
	root := t.TempDir()
	if err := stageSelected(client, root, &release, approved, refresh); err != nil {
		t.Fatal(err)
	}
	if verified, err := os.ReadFile(filepath.Join(root, release.PackageSHA256+".verified.exe")); err != nil ||
		!bytes.Equal(verified, setup) || fmt.Sprintf("%x", sha256.Sum256(verified)) != release.PackageSHA256 {
		t.Fatalf("resumed installer did not match signed bytes: %v", err)
	}

	withdrawDuringMirror.Store(true)
	root = t.TempDir()
	if err := stageSelected(client, root, &release, approved, refresh); !errors.Is(err, errOfferChanged) {
		t.Fatalf("withdrawal during mirror transfer was ignored: %v", err)
	}
	ran := false
	if err := withInstallPayload(root, release, identity, refresh, func(string) error {
		ran = true
		return nil
	}); err == nil || ran {
		t.Fatal("a mirrored package passed the install gate after primary withdrawal")
	}
	tamperMirror.Store(true)
	root = t.TempDir()
	if err := stage(client, root, release); err == nil {
		t.Fatal("tampered mirror response passed the signed digest")
	}
	if _, err := os.Stat(filepath.Join(root, release.PackageSHA256+".verified.exe")); !os.IsNotExist(err) {
		t.Fatal("tampered mirror response was promoted")
	}
	if primaryCatalog.Load() < 3 || primaryDownload.Load() != 3 || mirrorDownload.Load() != 3 {
		t.Fatalf("unexpected requests: catalog=%d primary=%d mirror=%d", primaryCatalog.Load(), primaryDownload.Load(), mirrorDownload.Load())
	}
	t.Log("FIXTURE_SIGNED_PACKAGE_MIRROR_RESUME_AND_PRIMARY_WITHDRAWAL_PASS")
}
