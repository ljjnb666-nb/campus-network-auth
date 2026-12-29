package main

import (
	"bytes"
	"context"
	"crypto/ed25519"
	"crypto/sha256"
	"encoding/json"
	"errors"
	"fmt"
	"io"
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

func TestTransferRetriesAndResumesAfterCancel(t *testing.T) {
	dir := t.TempDir()
	name := filepath.Join(dir, "fixture.part")
	release := updatefeed.Release{Version: "2.0.0", Bytes: 8, PackageSHA256: strings.Repeat("a", 64)}
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	calls, interrupted := 0, 0
	client := &http.Client{Transport: roundTripFunc(func(req *http.Request) (*http.Response, error) {
		calls++
		var rangeRequest, contentRange, body string
		size, status := int64(8), http.StatusOK
		switch calls {
		case 1:
			body = "ab"
		case 2:
			return nil, context.DeadlineExceeded
		case 3:
			rangeRequest, contentRange, body, size, status = "bytes=2-", "bytes 2-7/8", "cd", 6, http.StatusPartialContent
		case 4:
			rangeRequest, contentRange, body, size, status = "bytes=4-", "bytes 4-7/8", "efgh", 4, http.StatusPartialContent
		default:
			t.Fatal("unexpected retry")
		}
		if req.Header.Get("Range") != rangeRequest || rangeRequest != "" && req.Header.Get("If-Range") != `"same"` {
			t.Fatalf("unexpected resume request %v", req.Header)
		}
		header := make(http.Header)
		header.Set("Content-Range", contentRange)
		header.Set("ETag", `"same"`)
		return &http.Response{StatusCode: status, Header: header, Body: io.NopCloser(strings.NewReader(body)), ContentLength: size}, nil
	})}
	partial, err := os.OpenFile(name, os.O_CREATE|os.O_RDWR, 0600)
	if err != nil {
		t.Fatal(err)
	}
	err = downloadWithRetry(ctx, client, partial, release, "", func(event transferEvent) {
		if event.Phase != "reconnecting" {
			return
		}
		interrupted++
		if event.RetrySeconds != int64(1<<(interrupted-1)) {
			t.Fatalf("unexpected backoff %#v", event)
		}
		if interrupted == 3 {
			cancel()
		}
	})
	_ = partial.Close()
	if !errors.Is(err, context.Canceled) || calls != 3 {
		t.Fatalf("canceled transfer: %v requests=%d", err, calls)
	}
	if record, err := os.ReadFile(name + ".resume"); err != nil || bytes.Contains(record, []byte("://")) {
		t.Fatalf("resume record leaked a distribution address or was missing: %v", err)
	}
	partial, err = os.OpenFile(name, os.O_RDWR, 0600)
	if err != nil {
		t.Fatal(err)
	}
	defer partial.Close()
	if err := downloadWithRetry(context.Background(), client, partial, release, "", nil); err != nil {
		t.Fatal(err)
	}
	if data, err := os.ReadFile(name); err != nil || string(data) != "abcdefgh" {
		t.Fatalf("resumed bytes %q: %v", data, err)
	}
}

func TestLegacyResumeRecordMigratesBeforeNetwork(t *testing.T) {
	dir := t.TempDir()
	file, err := os.Create(filepath.Join(dir, "package.part"))
	if err != nil {
		t.Fatal(err)
	}
	defer file.Close()
	if _, err := file.WriteString("part"); err != nil {
		t.Fatal(err)
	}
	release := updatefeed.Release{Bytes: 8, PackageSHA256: strings.Repeat("a", 64)}
	target := distributionOrigin() + "/packages/" + release.PackageSHA256 + ".exe"
	recordPath := file.Name() + ".resume"
	if err := saveCheckpoint(recordPath, resumeRecord{offerDigest(release), target, `"stable"`}); err != nil {
		t.Fatal(err)
	}
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	client := &http.Client{Transport: roundTripFunc(func(req *http.Request) (*http.Response, error) {
		raw, err := os.ReadFile(recordPath)
		if err != nil || bytes.Contains(raw, []byte("://")) {
			t.Fatal("legacy address was not removed before the request")
		}
		if req.Header.Get("Range") != "bytes=4-" || req.Header.Get("If-Range") != `"stable"` {
			t.Fatal("valid legacy transfer was reset")
		}
		cancel()
		return nil, context.Canceled
	})}
	if err := downloadWithRetry(ctx, client, file, release, "", nil); !errors.Is(err, context.Canceled) {
		t.Fatal(err)
	}
}

func TestTransferHandlesChangedRepresentationAndRangeFallback(t *testing.T) {
	for _, kind := range []string{"200", "416", "changed", "wrong total", "overlong"} {
		t.Run(kind, func(t *testing.T) {
			file, err := os.CreateTemp(t.TempDir(), "partial-")
			if err != nil {
				t.Fatal(err)
			}
			defer file.Close()
			if _, err := file.WriteString("old!"); err != nil {
				t.Fatal(err)
			}
			release := updatefeed.Release{Version: "2.0.0", Bytes: 8, PackageSHA256: strings.Repeat("a", 64)}
			target := distributionOrigin() + "/packages/" + release.PackageSHA256 + ".exe"
			if err := saveCheckpoint(file.Name()+".resume", resumeRecord{offerDigest(release), target, `"old"`}); err != nil {
				t.Fatal(err)
			}
			calls := 0
			client := &http.Client{Transport: roundTripFunc(func(req *http.Request) (*http.Response, error) {
				calls++
				header := make(http.Header)
				header.Set("ETag", `"new"`)
				status, size, body := http.StatusOK, int64(8), "new body"
				if calls == 1 {
					if req.Header.Get("If-Range") != `"old"` || req.Header.Get("Range") != "bytes=4-" {
						t.Fatalf("resume headers: %v", req.Header)
					}
					switch kind {
					case "416", "wrong total":
						status, size, body = http.StatusRequestedRangeNotSatisfiable, 0, ""
						header.Set("Content-Range", "bytes */8")
						if kind == "wrong total" {
							header.Set("Content-Range", "bytes */7")
						}
					case "changed":
						status, size, body = http.StatusPartialContent, 4, "body"
						header.Set("Content-Range", "bytes 4-7/8")
					case "overlong":
						size, body = -1, "new body!"
					}
				} else if req.Header.Get("Range") != "" || req.Header.Get("If-Range") != "" || calls != 2 {
					t.Fatalf("unexpected restart %v", req.Header)
				}
				return &http.Response{StatusCode: status, Header: header, ContentLength: size, Body: io.NopCloser(strings.NewReader(body))}, nil
			})}
			err = downloadPackage(client, file, release, "")
			data, readErr := os.ReadFile(file.Name())
			if readErr != nil {
				t.Fatal(readErr)
			}
			switch kind {
			case "wrong total":
				if !errors.Is(err, errPackageResponse) || string(data) != "old!" {
					t.Fatalf("unexpected result: %v: %q", err, data)
				}
			case "overlong":
				if !errors.Is(err, errPackageResponse) || len(data) != 0 {
					t.Fatalf("unexpected result: %v: %q", err, data)
				}
			default:
				if err != nil || string(data) != "new body" {
					t.Fatalf("unexpected result: %v: %q", err, data)
				}
			}
		})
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

func TestTransferBudgetRequiresNewProgress(t *testing.T) {
	b := transferBudget{high: 100}
	for i := 0; i < 8; i++ {
		if !b.retry(100) {
			t.Fatal("retry denied too early")
		}
	}
	if b.retry(0) || b.retry(100) {
		t.Fatal("restart reset the budget")
	}
	if !b.retry(101) {
		t.Fatal("new progress did not renew budget")
	}
}
