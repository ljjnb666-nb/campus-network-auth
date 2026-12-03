package main

import (
	"bytes"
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
	"path/filepath"
	"strings"
	"testing"
	"time"

	"chezhi.local/windowsupdater/updatefeed"
)

func TestSelfSignedUpdateRejectsCrossScopeAndChangedSetup(t *testing.T) {
	setupKey, setupSecret, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	catalogKey, catalogSecret, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	authority, _, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	oldScope, oldPackages, oldPublishers, oldAuthority := updateTrustScope, trustedPackageKeys, trustedPublishers, recoveryAuthority
	oldKeys, oldFloor, oldVersion, oldChannel := trustedKeys, minimumSequence, currentVersion, channel
	defer func() {
		updateTrustScope, trustedPackageKeys, trustedPublishers, recoveryAuthority = oldScope, oldPackages, oldPublishers, oldAuthority
		trustedKeys, minimumSequence, currentVersion, channel = oldKeys, oldFloor, oldVersion, oldChannel
	}()
	updateTrustScope, trustedPublishers = updatefeed.SelfSignedSchema, ""
	trustedPackageKeys, trustedKeys, recoveryAuthority = hex.EncodeToString(setupKey), hex.EncodeToString(catalogKey), hex.EncodeToString(authority)
	minimumSequence, currentVersion, channel = "40", "1.0.0", "internal"
	packages, err := configuredPackageKeys([]ed25519.PublicKey{catalogKey})
	if err != nil {
		t.Fatal(err)
	}

	body := []byte("isolated Setup fixture")
	release := updatefeed.Release{Version: "1.1.0", Commit: strings.Repeat("a", 40), Policy: "normal",
		Bytes: int64(len(body)), PackageSHA256: fmt.Sprintf("%x", sha256.Sum256(body))}
	release.PackageSignature, err = updatefeed.SignPackageClaim(channel, release, setupSecret)
	if err != nil {
		t.Fatal(err)
	}
	root := t.TempDir()
	path := filepath.Join(root, release.PackageSHA256+".verified.exe")
	if err := os.WriteFile(path, body, 0600); err != nil {
		t.Fatal(err)
	}
	if err := verifyQuarantinedPackage(path, release); err != nil {
		t.Fatal(err)
	}
	now := time.Now().UTC().Add(-time.Minute)
	catalog := updatefeed.Catalog{Schema: updatefeed.SelfSignedSchema, Channel: channel, Sequence: 41,
		Issued: now, Expires: now.Add(time.Hour), Release: &release}
	client := &http.Client{Transport: roundTripFunc(func(r *http.Request) (*http.Response, error) {
		if r.URL.String() != origin+"/self-signed/internal/catalog-envelope.json" {
			t.Fatalf("incorrect trust endpoint: %s", r.URL)
		}
		raw, _ := json.Marshal(catalog)
		envelope, _ := json.Marshal(map[string][]byte{"catalog": raw, "signature": ed25519.Sign(catalogSecret, raw)})
		return &http.Response{StatusCode: http.StatusOK, Body: io.NopCloser(bytes.NewReader(envelope))}, nil
	})}
	refresh, err := catalogSessionForScope(root, client, []ed25519.PublicKey{catalogKey}, channel, 40,
		updatefeed.SelfSignedSchema, nil, packages)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := refresh(); err != nil {
		t.Fatal(err)
	}
	commercial := release
	commercial.PackageSignature, commercial.PublisherSHA256 = "", strings.Repeat("b", 64)
	catalog.Schema, catalog.Release, catalog.Sequence = updatefeed.Schema, &commercial, 42
	if _, err := refresh(); err == nil || verifyQuarantinedPackage(path, commercial) == nil {
		t.Fatal("self-signed build accepted a commercial manifest or package")
	}
	catalog.Schema, catalog.Release = updatefeed.SelfSignedSchema, nil
	if _, err := refresh(); err != nil {
		t.Fatalf("different scope consumed sequence number: %v", err)
	}
	body[0] ^= 1
	if err := os.WriteFile(path, body, 0600); err != nil {
		t.Fatal(err)
	}
	if err := verifyQuarantinedPackage(path, release); err == nil {
		t.Fatal("self-signed build accepted a changed Setup")
	}
	updateTrustScope = ""
	if verifyReleaseProof(path, release) == nil {
		t.Fatal("commercial build accepted a self-signed Setup claim")
	}
}

func TestRecoveryGrantReplacesPoisonedSequenceWithoutResettingNewEpoch(t *testing.T) {
	pair := func() (ed25519.PublicKey, ed25519.PrivateKey) {
		pub, key, err := ed25519.GenerateKey(rand.Reader)
		if err != nil {
			t.Fatal(err)
		}
		return pub, key
	}
	oldPub, old := pair()
	newPub, next := pair()
	authority, recovery := pair()

	originalAuthority, originalGrant, originalSig := recoveryAuthority, recoveryGrant, recoverySignature
	defer func() {
		recoveryAuthority, recoveryGrant, recoverySignature = originalAuthority, originalGrant, originalSig
	}()
	now := time.Now().UTC().Truncate(time.Second)
	var body []byte
	serve := func(sequence uint64, signer ed25519.PrivateKey) {
		raw, err := json.Marshal(updatefeed.Catalog{Schema: updatefeed.Schema, Channel: "internal",
			Sequence: sequence, Issued: now, Expires: now.Add(time.Hour)})
		if err != nil {
			t.Fatal(err)
		}
		body, err = json.Marshal(map[string][]byte{"catalog": raw, "signature": ed25519.Sign(signer, raw)})
		if err != nil {
			t.Fatal(err)
		}
	}
	root := t.TempDir()
	client := &http.Client{Transport: roundTripFunc(func(req *http.Request) (*http.Response, error) {
		return &http.Response{StatusCode: http.StatusOK, Body: io.NopCloser(bytes.NewReader(body))}, nil
	})}
	active := func(keys ...ed25519.PublicKey) (func() (updatefeed.Catalog, error), error) {
		return catalogSession(root, client, keys, "internal", 40, []string{strings.Repeat("c", 64)})
	}
	refresh := func(keys ...ed25519.PublicKey) func() (updatefeed.Catalog, error) {
		t.Helper()
		run, err := active(keys...)
		if err != nil {
			t.Fatal(err)
		}
		return run
	}
	serve(^uint64(0), old)
	if _, err := refresh(oldPub)(); err != nil {
		t.Fatal(err)
	}
	legacyPath := filepath.Join(root, "checkpoint.json")
	legacy, err := os.ReadFile(legacyPath)
	if err != nil {
		t.Fatal(err)
	}

	grant := updatefeed.RecoveryGrant{Schema: updatefeed.RecoverySchema, Channel: "internal", Epoch: 2, Floor: 40,
		CatalogKeys: []string{hex.EncodeToString(newPub)}}
	installGrant := func(g updatefeed.RecoveryGrant, signer ed25519.PrivateKey) {
		raw, err := json.Marshal(g)
		if err != nil {
			t.Fatal(err)
		}
		recoveryAuthority = hex.EncodeToString(authority)
		recoveryGrant, recoverySignature = hex.EncodeToString(raw), hex.EncodeToString(ed25519.Sign(signer, raw))
	}
	installGrant(grant, old)
	if _, err := active(newPub); err == nil {
		t.Fatal("compromised catalog key authorized recovery")
	}
	wrongChannel := grant
	wrongChannel.Channel = "stable"
	installGrant(wrongChannel, recovery)
	if _, err := active(newPub); err == nil {
		t.Fatal("cross-channel recovery grant accepted")
	}
	installGrant(grant, recovery)
	if _, err := active(oldPub); err == nil {
		t.Fatal("recovery grant accepted the wrong catalog key")
	}
	serve(40, old)
	if _, err := refresh(newPub)(); err == nil {
		t.Fatal("retired key accepted after recovery")
	}
	if _, err := os.Stat(filepath.Join(root, "recovered-checkpoint.json")); !os.IsNotExist(err) {
		t.Fatal("failed catalog overwrote the checkpoint")
	}
	serve(40, next)
	run := refresh(newPub)
	if _, err := run(); err != nil {
		t.Fatal(err)
	}
	serve(41, next)
	if _, err := run(); err != nil {
		t.Fatal(err)
	}
	serve(40, next)
	if _, err := refresh(newPub)(); err == nil {
		t.Fatal("reopening the same grant reset the new checkpoint")
	}
	if after, err := os.ReadFile(legacyPath); err != nil || !bytes.Equal(after, legacy) {
		t.Fatalf("recovery modified the legacy evidence: %v", err)
	}
	var alternative ed25519.PrivateKey
	authority, alternative = pair()
	grant.Epoch++
	installGrant(grant, alternative)
	if _, err := active(newPub); err == nil {
		t.Fatal("a different authority superseded the established recovery root")
	}

	recoveryGrant, recoverySignature = "", ""
	if _, err := active(oldPub); err == nil {
		t.Fatal("epoch-aware updater downgraded the recovered state")
	}
}

func TestCatalogCannotAuthorizeAnUnpinnedPublisher(t *testing.T) {
	pub, private, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	first, next := strings.Repeat("a", 64), strings.Repeat("b", 64)
	pins, err := parseTrustedPublishers(first + "," + next)
	if err != nil || len(pins) != 2 {
		t.Fatalf("could not pin two publishers: %v", err)
	}
	for _, bad := range []string{"", first + "," + first, strings.Repeat("0", 64), strings.ToUpper(first)} {
		if _, err := parseTrustedPublishers(bad); err == nil {
			t.Fatal("invalid publisher policy accepted")
		}
	}
	now := time.Now().UTC().Add(-time.Minute)
	release := &updatefeed.Release{Version: "1.2.3", Commit: strings.Repeat("c", 40), Policy: "recommended",
		PackageSHA256: strings.Repeat("d", 64), PublisherSHA256: strings.Repeat("e", 64), Bytes: 128, MinimumVersion: "1.2.3"}
	catalog := updatefeed.Catalog{Schema: updatefeed.Schema, Channel: "internal", Sequence: 9999, Issued: now,
		Expires: now.Add(time.Hour), Release: release}
	client := &http.Client{Transport: roundTripFunc(func(*http.Request) (*http.Response, error) {
		raw, err := json.Marshal(catalog)
		if err != nil {
			t.Fatal(err)
		}
		body, err := json.Marshal(map[string][]byte{"catalog": raw, "signature": ed25519.Sign(private, raw)})
		if err != nil {
			t.Fatal(err)
		}
		return &http.Response{StatusCode: 200, Body: io.NopCloser(bytes.NewReader(body))}, nil
	})}
	root := t.TempDir()
	refresh, err := catalogSession(root, client, []ed25519.PublicKey{pub}, "internal", 40, pins)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := refresh(); !errors.Is(err, errUntrustedPublisher) {
		t.Fatalf("signature authorized its own publisher: %v", err)
	}
	if _, err := os.Stat(filepath.Join(root, "checkpoint.json")); !os.IsNotExist(err) {
		t.Fatal("unapproved publisher advanced the on-disk checkpoint")
	}
	for seq, pin := range pins {
		catalog.Sequence = uint64(40 + seq)
		release.PublisherSHA256 = pin
		if _, err := refresh(); err != nil {
			t.Fatalf("pinned publisher refused during rollover: %v", err)
		}
	}
}
