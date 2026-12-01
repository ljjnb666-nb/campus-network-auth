//go:build windows

package main

import (
	"crypto/sha256"
	"fmt"
	"io"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"chezhi.local/windowsupdater/updatefeed"
)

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
	if err := run("check"); err == nil || !strings.Contains(err.Error(), "build-time version") {
		t.Fatalf("missing configuration did not fail closed: %v", err)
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
