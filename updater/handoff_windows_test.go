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
	"net/http/httptest"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"chezhi.local/windowsupdater/internal/wintransaction"
	"chezhi.local/windowsupdater/updatefeed"
	"chezhi.local/windowsupdater/velopackbundle"
)

func TestDirectoryLeaseBlocksReplacementAndLinks(t *testing.T) {
	parent := t.TempDir()
	dir := filepath.Join(parent, "inbox")
	if err := os.Mkdir(dir, 0700); err != nil {
		t.Fatal(err)
	}
	closeLease, err := wintransaction.LeaseDirectories(dir)
	if err != nil {
		t.Fatal(err)
	}
	defer closeLease()
	if err := os.Rename(dir, dir+"-moved"); err == nil {
		t.Fatal("directory replaced with lease open")
	}
	alias := filepath.Join(parent, "alias")
	output, err := exec.Command("cmd.exe", "/d", "/c", "mklink", "/J", alias, dir).CombinedOutput()
	if err != nil {
		t.Fatalf("could not create test junction: %v %s", err, output)
	}
	if closeAlias, err := wintransaction.LeaseDirectories(alias); err == nil {
		closeAlias()
		t.Fatal("junction accepted")
	}
}

// The hosted workflow supplies a Velopack Setup signed using a disposable
// Windows publisher certificate provisioned on that runner for this test.
func TestSignedVelopackInstallHandoff(t *testing.T) {
	fixture := os.Getenv("CHEZHI_HANDOFF_SETUP")
	pin := os.Getenv("CHEZHI_HANDOFF_PUBLISHER")
	if fixture == "" || pin == "" {
		t.Skip("signed Velopack Setup supplied in the hosted installation workflow")
	}
	body, err := os.ReadFile(fixture)
	if err != nil {
		t.Fatal(err)
	}
	expected, err := os.ReadFile(os.Getenv("CHEZHI_HANDOFF_REFERENCE"))
	if err != nil {
		t.Fatal(err)
	}
	release := updatefeed.Release{
		Version: "1.1.0", Commit: strings.Repeat("a", 40), Policy: "normal",
		Bytes: int64(len(body)), PackageSHA256: fmt.Sprintf("%x", sha256.Sum256(body)), PublisherSHA256: pin,
	}
	key, secret, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	var withdrawn atomic.Bool
	var downloadRequests atomic.Int32
	now := time.Now().UTC().Truncate(time.Second)
	server := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/internal/catalog-envelope.json":
			catalog := updatefeed.Catalog{Schema: updatefeed.Schema, Channel: "internal",
				Sequence: 51, Issued: now, Expires: now.Add(time.Hour), Release: &release}
			if withdrawn.Load() {
				catalog.Sequence, catalog.Release = 52, nil
			}
			raw, _ := json.Marshal(catalog)
			_ = json.NewEncoder(w).Encode(map[string][]byte{"catalog": raw, "signature": ed25519.Sign(secret, raw)})
		case "/packages/" + release.PackageSHA256 + ".exe":
			downloadRequests.Add(1)
			http.ServeContent(w, r, "fixture.exe", time.Time{}, bytes.NewReader(body))
		default:
			http.NotFound(w, r)
		}
	}))
	defer server.Close()
	client := server.Client()
	transport := client.Transport
	client.Transport = roundTripFunc(func(req *http.Request) (*http.Response, error) {
		repl := req.Clone(req.Context())
		repl.URL.Host = strings.TrimPrefix(server.URL, "https://")
		return transport.RoundTrip(repl)
	})
	root := t.TempDir()
	var checkpoint updatefeed.Checkpoint
	refresh := func() (updatefeed.Catalog, error) {
		catalog, next, err := fetchCatalog(client, []ed25519.PublicKey{key}, "internal", checkpoint, 51, time.Now())
		if err == nil {
			checkpoint = next
		}
		return catalog, err
	}
	offer, err := refresh()
	if err != nil {
		t.Fatal(err)
	}
	if err := stageSelected(client, root, offer.Release, strings.Repeat("0", 64), refresh); !errors.Is(err, errOfferChanged) || downloadRequests.Load() != 0 {
		t.Fatalf("stale offer reached download: %v", err)
	}
	approved := offerDigest(*offer.Release)
	if err := stageSelected(client, root, offer.Release, approved, refresh); err != nil || downloadRequests.Load() != 1 {
		t.Fatal(err)
	}
	driver, base := os.Getenv("CHEZHI_HANDOFF_DRIVER"), os.Getenv("CHEZHI_HANDOFF_BASE")
	if driver == "" || base == "" {
		t.Fatal("missing installer fixture")
	}
	identity := velopackbundle.Identity{ID: filepath.Base(base), MainExe: "VelopackFixture.exe"}
	refuse := func(_ string) error { t.Fatal("unexpected apply"); return nil }
	wrongSigner := release
	wrongSigner.PublisherSHA256 = strings.Repeat("0", 64)
	if err := withInstallPayload(root, wrongSigner, identity, refresh, refuse); err == nil || !strings.Contains(err.Error(), "Authenticode") {
		t.Fatalf("wrong publisher result: %v", err)
	}
	if err := withInstallPayload(root, release, identity, func() (updatefeed.Catalog, error) {
		return updatefeed.Catalog{}, errors.New("test distribution offline")
	}, refuse); err == nil {
		t.Fatal("unavailable catalog accepted")
	}
	if err := withInstallPayload(root, release, identity, refresh, func(path string) error {
		f, err := os.Open(path)
		if err != nil {
			return err
		}
		actual, err := io.ReadAll(f)
		_ = f.Close()
		if err != nil || !bytes.Equal(actual, expected) {
			return errors.New("locked installer payload differs from the generated release")
		}
		if err := os.Rename(path, path+".moved"); err == nil {
			return errors.New("installer payload could be replaced during apply")
		}
		outer := filepath.Join(root, release.PackageSHA256+".verified.exe")
		if err := os.Rename(outer, outer+".moved"); err == nil {
			return errors.New("verified Setup could be replaced during apply")
		}
		command := exec.Command(driver, base, "healthy", "install", path)
		command.Stdout, command.Stderr = os.Stdout, os.Stderr
		return command.Run()
	}); err != nil {
		t.Fatal(err)
	}
	withdrawn.Store(true)
	if err := stageSelected(client, root, offer.Release, approved, refresh); !errors.Is(err, errOfferChanged) {
		t.Fatalf("cached package still stageable after withdrawal: %v", err)
	}
	if err := withInstallPayload(root, release, identity, refresh, refuse); err == nil || !strings.Contains(err.Error(), "withdrawn") {
		t.Fatalf("withdrawn manifest result: %v", err)
	}
	t.Log("FIXTURE_SIGNED_HTTPS_INSTALL_HANDOFF_PASS")
}
