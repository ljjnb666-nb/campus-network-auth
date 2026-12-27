//go:build windows

package main

import (
	"bytes"
	"crypto/ed25519"
	"crypto/sha256"
	"encoding/hex"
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

	"chezhi.local/windowsupdater/installtxn"
	"chezhi.local/windowsupdater/internal/startup"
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
	selfSigned := os.Getenv("CHEZHI_HANDOFF_TRUST") == "ed25519"
	if fixture == "" || (!selfSigned && pin == "") {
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
	secret := uiFixtureSigner()
	key := secret.Public().(ed25519.PublicKey)
	schema, catalogPath, mode := updatefeed.Schema, "/internal/catalog-envelope.json", "signed"
	if selfSigned {
		if pin != "" {
			t.Fatal("Ed25519 fixture received a commercial publisher pin")
		}
		schema, catalogPath, mode = updatefeed.SelfSignedSchema, "/self-signed"+catalogPath, "ed25519"
		release.PackageSignature, err = updatefeed.SignPackageClaim("internal", release, actualFixtureSetupTrust(t, key))
		if err != nil {
			t.Fatal(err)
		}
	}
	var withdrawn atomic.Bool
	var downloadRequests atomic.Int32
	now := time.Now().UTC().Truncate(time.Second)
	server := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case catalogPath:
			catalog := updatefeed.Catalog{Schema: schema, Channel: "internal",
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
		catalog, next, err := fetchCatalogForScope(client, []ed25519.PublicKey{key}, schema, "internal", checkpoint, 51, time.Now())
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
	base := os.Getenv("CHEZHI_HANDOFF_BASE")
	if base == "" {
		t.Fatal("missing installer fixture")
	}
	if selfSigned && os.Getenv("CHEZHI_M10B_FIXTURE_FAIL_B") == "1" {
		state := filepath.Join(base, wintransaction.RootName)
		old := velopackbundle.Identity{ID: filepath.Base(base), MainExe: "VelopackFixture.exe", Version: "1.0.0"}
		next := old
		next.Version = release.Version
		installation := filepath.Join(base, "installation")
		worker, err := imageSHA(filepath.Join(installation, "current", workerExe))
		if err != nil {
			t.Fatal(err)
		}
		tx := &desktopTransaction{root: installation, state: state, old: old, candidate: next, workerPin: hex.EncodeToString(worker)}
		err = tx.applyApprovedOffer(root, release, refresh, func() error { return nil })
		if !errors.Is(err, installtxn.ErrRecovered) || !errors.Is(err, startup.ErrInvalidReceipt) || tx.receipt == nil {
			t.Fatalf("rejected Ed25519 B did not restore A: %v", err)
		}
		if err := tx.receipt.Wait(5 * time.Second); err != nil {
			t.Fatal(err)
		}
		t.Log("FIXTURE_ED25519_LICENSE_ROLLBACK_PASS")
		return
	}
	if err := verifyOccupiedFixtureStaysAtA(base, filepath.Join(base, "bundle-B.nupkg")); err != nil {
		t.Fatal(err)
	}
	t.Log("FIXTURE_WINDOWS_OCCUPIED_INSTALL_REFUSED_NO_MUTATION_PASS")
	uiRoot := filepath.Join(base, "data", "ui-inbox")
	if err := os.Mkdir(uiRoot, 0700); err != nil {
		t.Fatal(err)
	}
	ca := filepath.Join(t.TempDir(), "ui-ca.der")
	if err := os.WriteFile(ca, server.Certificate().Raw, 0600); err != nil {
		t.Fatal(err)
	}
	runInstalledUpdatePanel(t, base, approved, mode, server.URL, ca)
	if downloadRequests.Load() != 2 {
		t.Fatal("WinForms did not retrieve the signed package from distribution")
	}
	identity := velopackbundle.Identity{ID: filepath.Base(base), MainExe: "VelopackFixture.exe"}
	refuse := func(_ string) error { t.Fatal("unexpected apply"); return nil }
	if !selfSigned {
		t.Run("package mirror", func(t *testing.T) { testSignedPackageMirror(t, body, release, identity) })
		wrongSigner := release
		wrongSigner.PublisherSHA256 = strings.Repeat("0", 64)
		if err := withInstallPayload(root, wrongSigner, identity, refresh, refuse); err == nil || !strings.Contains(err.Error(), "Authenticode") {
			t.Fatalf("wrong publisher result: %v", err)
		}
	}
	if err := withInstallPayload(root, release, identity, func() (updatefeed.Catalog, error) {
		return updatefeed.Catalog{}, errors.New("test distribution offline")
	}, refuse); err == nil {
		t.Fatal("unavailable catalog accepted")
	}
	if err := withInstallPayload(uiRoot, release, identity, refresh, func(path string) error {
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
		outer := filepath.Join(uiRoot, release.PackageSHA256+".verified.exe")
		if err := os.Rename(outer, outer+".moved"); err == nil {
			return errors.New("verified Setup could be replaced during apply")
		}
		return nil
	}); err != nil {
		t.Fatal(err)
	}
	original, err := os.ReadFile(filepath.Join(base, "data", "identity.txt"))
	if err != nil {
		t.Fatal(err)
	}
	health, err := os.ReadFile(filepath.Join(base, "data", "health.txt"))
	if err != nil || !bytes.Equal(health, append([]byte("B:"), original...)) {
		t.Fatal("detached updater did not preserve the installed identity")
	}
	if committed, err := os.ReadFile(filepath.Join(base, "data", "committed.txt")); err != nil || string(committed) != "B" {
		t.Fatal("installed B did not receive commit after the WinForms handoff")
	}
	t.Log("FIXTURE_PRODUCTION_TRANSACTION_ENTRY_PASS")
	withdrawn.Store(true)
	if err := stageSelected(client, root, offer.Release, approved, refresh); !errors.Is(err, errOfferChanged) {
		t.Fatalf("cached package still stageable after withdrawal: %v", err)
	}
	if err := withInstallPayload(root, release, identity, refresh, refuse); err == nil || !strings.Contains(err.Error(), "withdrawn") {
		t.Fatalf("withdrawn manifest result: %v", err)
	}
	t.Log("FIXTURE_SIGNED_HTTPS_INSTALL_HANDOFF_PASS " + mode)
}

func TestDesktopTransactionFixture(t *testing.T) {
	base := os.Getenv("CHEZHI_TEST_TRANSACTION_FIXTURE")
	if base == "" {
		t.Skip("requires the isolated Windows installation fixture")
	}
	path := filepath.Join(base, "bundle-B.nupkg")
	if err := verifyOccupiedFixtureStaysAtA(base, path); err != nil {
		t.Fatal(err)
	}
	t.Log("FIXTURE_WINDOWS_OCCUPIED_INSTALL_REFUSED_NO_MUTATION_PASS")
	if err := applyDesktopFixture(t, base, path, func() error { return nil }); err != nil {
		t.Fatal(err)
	}
}

func verifyOccupiedFixtureStaysAtA(base, candidatePath string) error {
	root, state := filepath.Join(base, "installation"), filepath.Join(base, wintransaction.RootName)
	if err := wintransaction.EnsurePrivateDirectory(state); err != nil {
		return err
	}
	old := velopackbundle.Identity{ID: filepath.Base(base), MainExe: "VelopackFixture.exe", Version: "1.0.0"}
	next := old
	next.Version = "1.1.0"
	tx := &desktopTransaction{root: root, state: state, old: old, candidate: next, authorize: func() error { return nil }}
	if err := tx.lock(); err != nil {
		return err
	}
	defer tx.unlock()
	occupied, err := wintransaction.OpenReadLocked(filepath.Join(root, "current", old.MainExe))
	if err != nil {
		return err
	}
	err = tx.install(candidatePath)
	occupied.Close()
	if !errors.Is(err, wintransaction.ErrFileInUse) {
		return fmt.Errorf("occupied installation did not fail preflight: %v", err)
	}
	if pending, err := awaitingRecovery(state); err != nil || pending {
		return errors.New("occupied installation unexpectedly recorded a pending mutation")
	}
	source, err := wintransaction.OpenReadLocked(tx.previousPackage())
	if err != nil {
		return err
	}
	defer source.Close()
	info, err := source.Stat()
	if err != nil {
		return err
	}
	return velopackbundle.VerifyInstalled(source, info.Size(), old, os.DirFS(root))
}

func applyDesktopFixture(t *testing.T, base, payload string, authorize func() error) error {
	if !strings.HasPrefix(filepath.Base(base), "CheZhiM10BFixture") {
		return errors.New("unexpected isolated product")
	}
	state := filepath.Join(base, wintransaction.RootName)
	if err := wintransaction.EnsurePrivateDirectory(state); err != nil {
		return err
	}
	old := velopackbundle.Identity{ID: filepath.Base(base), MainExe: "VelopackFixture.exe", Version: "1.0.0"}
	next := old
	next.Version = "1.1.0"
	tx := &desktopTransaction{root: filepath.Join(base, "installation"), state: state, old: old, candidate: next,
		authorize: func() error { return errOfferChanged }}
	if err := tx.lock(); err != nil {
		return err
	}
	defer tx.unlock()
	if err := tx.install(payload); !errors.Is(err, errOfferChanged) {
		return fmt.Errorf("post-backup authorization was not enforced: %v", err)
	}
	if pending, err := awaitingRecovery(state); err != nil || pending {
		return errors.New("failed preflight left a rollback obligation")
	}
	tx.authorize = authorize
	if err := tx.install(payload); err != nil {
		return err
	}
	if err := tx.receipt.Wait(5 * time.Second); err != nil {
		return err
	}
	original, err := os.ReadFile(filepath.Join(base, "data", "identity.txt"))
	if err != nil {
		return err
	}
	health, err := os.ReadFile(filepath.Join(base, "data", "health.txt"))
	if err != nil || !bytes.Equal(health, append([]byte("B:"), original...)) {
		return errors.New("candidate did not report the installed identity")
	}
	t.Log("FIXTURE_PRODUCTION_TRANSACTION_ENTRY_PASS")
	return nil
}

// The hosted packaging workflow installs the actual A, then supplies the
// actual B, with a healthy and a deliberately corrupted receipt case.
func actualFixtureSetupTrust(t *testing.T, catalogKey ed25519.PublicKey) ed25519.PrivateKey {
	t.Helper()
	oldScope, oldPackage, oldPublishers := updateTrustScope, trustedPackageKeys, trustedPublishers
	oldCatalog, oldRecovery := trustedKeys, recoveryAuthority
	oldFloor, oldVersion, oldChannel := minimumSequence, currentVersion, channel
	t.Cleanup(func() {
		updateTrustScope, trustedPackageKeys, trustedPublishers = oldScope, oldPackage, oldPublishers
		trustedKeys, recoveryAuthority = oldCatalog, oldRecovery
		minimumSequence, currentVersion, channel = oldFloor, oldVersion, oldChannel
	})
	setupKey := ed25519.NewKeyFromSeed(bytes.Repeat([]byte{0x42}, ed25519.SeedSize))
	recoveryKey := ed25519.NewKeyFromSeed(bytes.Repeat([]byte{0x43}, ed25519.SeedSize))
	updateTrustScope, trustedPublishers = updatefeed.SelfSignedSchema, ""
	trustedKeys = hex.EncodeToString(catalogKey)
	trustedPackageKeys = hex.EncodeToString(setupKey.Public().(ed25519.PublicKey))
	recoveryAuthority = hex.EncodeToString(recoveryKey.Public().(ed25519.PublicKey))
	minimumSequence, currentVersion, channel = "40", "1.0.0", "internal"
	return setupKey
}

func TestActualInstalledCandidateUpgrade(t *testing.T) {
	setup := os.Getenv("CHEZHI_HOSTED_SIGNED_CANDIDATE_SETUP")
	if setup == "" {
		t.Skip("requires the hosted actual installation")
	}
	if os.Getenv("GITHUB_ACTIONS") != "true" || os.Getenv("RUNNER_ENVIRONMENT") != "github-hosted" {
		t.Fatal("actual product rollback requires the disposable Windows runner")
	}
	local := os.Getenv("LOCALAPPDATA")
	root := filepath.Join(local, legacyDesktopProduct)
	program := filepath.Join(root, "current", desktopExe)
	before, err := imageSHA(program)
	if err != nil {
		t.Fatal(err)
	}
	worker, err := imageSHA(filepath.Join(root, "current", workerExe))
	if err != nil {
		t.Fatal(err)
	}
	old := velopackbundle.Identity{ID: legacyDesktopProduct, MainExe: desktopExe, Version: "1.0.0"}
	next := old
	next.Version = "1.1.0"
	body, err := os.ReadFile(setup)
	if err != nil {
		t.Fatal(err)
	}
	release := updatefeed.Release{Version: next.Version, Commit: strings.Repeat("a", 40), Policy: "normal",
		Bytes: int64(len(body)), PackageSHA256: fmt.Sprintf("%x", sha256.Sum256(body)),
		PublisherSHA256: os.Getenv("CHEZHI_HOSTED_CANDIDATE_SIGNER")}
	key := uiFixtureSigner()
	catalogKey := key.Public().(ed25519.PublicKey)
	schema, catalogPath := updatefeed.Schema, "/internal/catalog-envelope.json"
	var packageKeys []ed25519.PublicKey
	publishers := []string{release.PublisherSHA256}
	selfSigned := os.Getenv("CHEZHI_HOSTED_CANDIDATE_TRUST") == "ed25519"
	if selfSigned {
		if release.PublisherSHA256 != "" {
			t.Fatal("Ed25519 fixture received a commercial publisher pin")
		}
		schema, catalogPath = updatefeed.SelfSignedSchema, "/self-signed"+catalogPath
		setupKey := actualFixtureSetupTrust(t, catalogKey)
		release.PackageSignature, err = updatefeed.SignPackageClaim("internal", release, setupKey)
		if err != nil {
			t.Fatal(err)
		}
		packageKeys, err = configuredPackageKeys([]ed25519.PublicKey{catalogKey})
		if err != nil {
			t.Fatal(err)
		}
		publishers = nil
	}
	now := time.Now().UTC().Truncate(time.Second)
	catalog := updatefeed.Catalog{Schema: schema, Channel: "internal",
		Sequence: 51, Issued: now, Expires: now.Add(time.Hour), Release: &release}
	raw, err := json.Marshal(catalog)
	if err != nil {
		t.Fatal(err)
	}
	var downloaded atomic.Int32
	server := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case catalogPath:
			_ = json.NewEncoder(w).Encode(map[string][]byte{"catalog": raw, "signature": ed25519.Sign(key, raw)})
		case "/packages/" + release.PackageSHA256 + ".exe":
			downloaded.Add(1)
			http.ServeContent(w, r, "fixture.exe", time.Time{}, bytes.NewReader(body))
		default:
			http.NotFound(w, r)
		}
	}))
	defer server.Close()
	client := server.Client()
	transport := client.Transport
	client.Transport = roundTripFunc(func(req *http.Request) (*http.Response, error) {
		local := req.Clone(req.Context())
		local.URL.Host = strings.TrimPrefix(server.URL, "https://")
		return transport.RoundTrip(local)
	})
	cache := t.TempDir()
	refresh, err := catalogSessionForScope(cache, client, []ed25519.PublicKey{catalogKey}, "internal", 51, schema, publishers, packageKeys)
	if err != nil {
		t.Fatal(err)
	}
	if err := stageSelected(client, cache, &release, offerDigest(release), refresh); err != nil {
		t.Fatal(err)
	}
	if downloaded.Load() != 1 {
		t.Fatal("expected one verified download from the isolated distributor")
	}
	tx := &desktopTransaction{root: root, state: filepath.Join(local, wintransaction.RootName),
		old: old, candidate: next, workerPin: fmt.Sprintf("%x", worker)}
	// The host closed A after the first-start check. The regular desktop
	// consent and process handoff are independently covered by the WinForms test.
	err = tx.applyApprovedOffer(cache, release, refresh, func() error { return nil })
	healthy := os.Getenv("CHEZHI_HOSTED_HEALTHY_CANDIDATE") == "1"
	if healthy {
		if err != nil || tx.receipt == nil {
			t.Fatalf("expected the healthy signed B to commit and restart: %v", err)
		}
	} else if !errors.Is(err, installtxn.ErrRecovered) || !errors.Is(err, startup.ErrInvalidReceipt) || tx.receipt == nil {
		t.Fatalf("expected the unhealthy B to be rejected and A restarted: %v", err)
	}
	after, err := imageSHA(program)
	if err != nil || bytes.Equal(before, after) == healthy {
		t.Fatalf("unexpected installed application after the transaction: %v", err)
	}
	if pending, err := awaitingRecovery(tx.state); err != nil || pending {
		t.Fatalf("installation did not clear the pending state: %v", err)
	}
	if healthy {
		actualWorker, err := imageSHA(filepath.Join(root, "current", workerExe))
		if err != nil || !strings.EqualFold(fmt.Sprintf("%x", actualWorker), os.Getenv("CHEZHI_HOSTED_EXPECTED_B_WORKER")) ||
			bytes.Equal(actualWorker, worker) {
			t.Fatalf("the installed updater did not change to the approved B build: %v", err)
		}
		if selfSigned {
			t.Log("FIXTURE_ACTUAL_ED25519_HTTPS_HEALTHY_B_COMMITTED_PASS")
		} else {
			t.Log("FIXTURE_ACTUAL_SIGNED_HTTPS_HEALTHY_B_COMMITTED_PASS")
		}
	} else {
		if selfSigned {
			t.Log("FIXTURE_ACTUAL_ED25519_HTTPS_BAD_B_RESTORED_A_PASS")
		} else {
			t.Log("FIXTURE_ACTUAL_SIGNED_HTTPS_BAD_B_RESTORED_A_PASS")
		}
	}
}
