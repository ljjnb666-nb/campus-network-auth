package main

import (
	"bytes"
	"crypto/ed25519"
	"crypto/rand"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"chezhi.local/windowsupdater/updatefeed"
)

func TestPublicStableCheckStage(t *testing.T) {
	pair := func() (ed25519.PublicKey, ed25519.PrivateKey) {
		pub, key, err := ed25519.GenerateKey(rand.Reader)
		if err != nil {
			t.Fatal(err)
		}
		return pub, key
	}
	catalogKey, catalogSecret := pair()
	setupKey, setupSecret := pair()
	authority, authoritySecret := pair()
	oldChannel, oldHost, oldVersion := channel, publicUpdateHost, currentVersion
	oldScope, oldSetup, oldRecovery := updateTrustScope, trustedPackageKeys, recoveryAuthority
	oldFloor, oldCatalog := minimumSequence, trustedKeys
	oldProduct, oldGrant, oldSignature := installProduct, recoveryGrant, recoverySignature
	installProduct = "CheZhiCampusPublic"
	minimumSequence, trustedKeys = "41", hex.EncodeToString(catalogKey)
	t.Cleanup(func() {
		channel, publicUpdateHost, currentVersion = oldChannel, oldHost, oldVersion
		updateTrustScope, trustedPackageKeys, recoveryAuthority = oldScope, oldSetup, oldRecovery
		minimumSequence, trustedKeys = oldFloor, oldCatalog
		installProduct, recoveryGrant, recoverySignature = oldProduct, oldGrant, oldSignature
	})
	channel, publicUpdateHost, currentVersion = updatefeed.PublicStable, "updates.example.test", "1.0.0"
	updateTrustScope, trustedPackageKeys, recoveryAuthority = updatefeed.SelfSignedSchema, hex.EncodeToString(setupKey), hex.EncodeToString(authority)
	if desktopProduct() != "CheZhiCampusPublic" || transactionRootName() != "CheZhiCampusPublic.Update.Transactions" {
		t.Fatal("shared product state")
	}
	if err := run("validate-public-config", "", 0); err != nil {
		t.Fatal(err)
	}
	grant, _ := json.Marshal(updatefeed.RecoveryGrant{Schema: updatefeed.SelfSignedRecoverySchema, Channel: channel,
		Epoch: 2, Floor: 41, CatalogKeys: []string{trustedKeys}, PackageKeys: []string{trustedPackageKeys}})
	recoveryGrant = hex.EncodeToString(grant)
	recoverySignature = hex.EncodeToString(ed25519.Sign(setupSecret, grant))
	if err := run("validate-public-config", "", 0); err == nil {
		t.Fatal("wrong recovery signer accepted")
	}
	recoverySignature = hex.EncodeToString(ed25519.Sign(authoritySecret, grant))
	if err := run("validate-public-config", "", 0); err != nil {
		t.Fatal("valid recovery configuration rejected", err)
	}
	recoveryGrant, recoverySignature = "", ""
	packages, err := configuredPackageKeys([]ed25519.PublicKey{catalogKey})
	if err != nil {
		t.Fatal(err)
	}
	body := []byte("TEST payload; never executed")
	rel := updatefeed.Release{Version: "1.1.0", Notes: "修复托盘恢复；新增手动更新选择", Commit: strings.Repeat("a", 40), Policy: "normal", Bytes: int64(len(body)), PackageSHA256: fmt.Sprintf("%x", sha256.Sum256(body))}
	rel.PackageSignature, err = updatefeed.SignPackageClaim(channel, rel, setupSecret)
	if err != nil {
		t.Fatal(err)
	}
	now := time.Now().UTC().Add(-time.Minute).Truncate(time.Second)
	catalog := updatefeed.Catalog{Schema: updatefeed.SelfSignedSchema, Channel: channel, Sequence: 42, Issued: now, Expires: updatefeed.PublicExpiry(now), Release: &rel}
	raw, _ := json.Marshal(catalog)
	envelope := func(raw []byte, secret ed25519.PrivateKey) []byte {
		data, _ := json.Marshal(map[string][]byte{"catalog": raw, "signature": ed25519.Sign(secret, raw)})
		return data
	}
	response := envelope(raw, catalogSecret)
	var catalogRequests, packageRequests atomic.Int32
	server := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/self-signed/public-stable/catalog-envelope.json":
			catalogRequests.Add(1)
			w.Write(response)
		case "/packages/" + rel.PackageSHA256 + ".exe":
			packageRequests.Add(1)
			w.Write(body)
		default:
			t.Errorf("wrong test route %s", r.URL.Path)
			w.WriteHeader(http.StatusNotFound)
		}
	}))
	defer server.Close()
	transport := server.Client().Transport
	client := &http.Client{Transport: roundTripFunc(func(r *http.Request) (*http.Response, error) {
		if r.URL.Scheme != "https" || r.URL.Host != publicUpdateHost {
			t.Fatalf("request escaped pinned origin: %s", r.URL)
		}
		local := r.Clone(r.Context())
		local.URL.Host = strings.TrimPrefix(server.URL, "https://")
		return transport.RoundTrip(local)
	})}
	root := t.TempDir()
	refresh, err := catalogSessionForScope(root, client, []ed25519.PublicKey{catalogKey}, channel, 41, updatefeed.SelfSignedSchema, nil, packages)
	if err != nil {
		t.Fatal(err)
	}
	if err := executeUpdate("check", "", root, client, refresh, nil, nil); err != nil {
		t.Fatal(err)
	}
	currentVersion = rel.Version
	output, err := os.CreateTemp(t.TempDir(), "stdout")
	if err != nil {
		t.Fatal(err)
	}
	defer output.Close()
	checkErr := func() error {
		previous := os.Stdout
		os.Stdout = output
		defer func() { os.Stdout = previous }()
		return executeUpdate("check", "", root, client, refresh, nil, nil)
	}()
	if checkErr != nil {
		t.Fatal(checkErr)
	}
	var result map[string]string
	if _, err := output.Seek(0, io.SeekStart); err != nil {
		t.Fatal(err)
	}
	if err := json.NewDecoder(output).Decode(&result); err != nil ||
		result["result"] != "current-release" || result["version"] != rel.Version ||
		result["notes"] != rel.Notes || len(result) != 3 {
		t.Fatalf("unexpected display-only result: %v (%v)", result, err)
	}
	if catalogRequests.Load() != 2 || packageRequests.Load() != 0 {
		t.Fatal("check must fetch only one catalog per request and never download a package")
	}
	currentVersion = "1.0.0"
	if err := executeUpdate("stage", offerDigest(rel), root, client, refresh, nil, nil); err != nil {
		t.Fatal(err)
	}
	file, err := os.Open(filepath.Join(root, rel.PackageSHA256+".verified.exe"))
	if err != nil {
		t.Fatal(err)
	}
	got, err := io.ReadAll(file)
	file.Close()
	if err != nil || !bytes.Equal(got, body) {
		t.Fatal("staged bytes mismatch", err)
	}
	response = envelope(raw, setupSecret)
	if _, err := refresh(); err == nil {
		t.Fatal("accepted catalog signed by Setup role")
	}
	catalog.Sequence++
	catalog.Channel = "stable"
	changed, _ := json.Marshal(catalog)
	response = envelope(changed, catalogSecret)
	if _, err := refresh(); err == nil {
		t.Fatal("accepted legacy stable catalog")
	}
	catalog.Channel, catalog.Issued, catalog.Expires = channel, now.Add(-2*time.Hour), now.Add(-time.Hour)
	changed, _ = json.Marshal(catalog)
	response = envelope(changed, catalogSecret)
	if _, err := refresh(); err == nil {
		t.Fatal("accepted expired public catalog")
	}
	if verifyErr := updatefeed.VerifyPackageClaim("stable", rel, packages); verifyErr == nil {
		t.Fatal("public proof replayed under stable")
	}
	if eligible, _ := updatefeed.IsNewer(rel.Version, rel.Version); eligible {
		t.Fatal("accepted same version")
	}
}
