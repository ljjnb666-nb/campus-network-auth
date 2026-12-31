package main

import (
	"context"
	"crypto/ed25519"
	"encoding/hex"
	"encoding/json"
	"errors"
	"net/http"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"time"

	"chezhi.local/windowsupdater/internal/wintransaction"
	"chezhi.local/windowsupdater/updatefeed"
)

// Independently provided recovery build inputs. Network responses never
// supply or change this trust configuration.
var recoveryAuthority string
var recoveryGrant string
var recoverySignature string

// SHA256 digests of independently trusted Authenticode certificates.
var trustedPublishers string

// An empty scope is the existing Authenticode build. The linker selects a
// separate Ed25519 build and pins its Setup keys independently of catalog keys.
var updateTrustScope string
var trustedPackageKeys string

var errUntrustedPublisher = errors.New("catalog publisher is outside the updater trust pins")

func configuredPackageKeys(catalogKeys []ed25519.PublicKey) ([]ed25519.PublicKey, error) {
	if updateTrustScope != updatefeed.SelfSignedSchema || trustedPublishers != "" {
		return nil, errors.New("invalid self-signed updater build scope")
	}
	pins, err := parseTrustedPublishers(trustedPackageKeys)
	if err != nil {
		return nil, errors.New("one or two distinct build-time Ed25519 Setup keys required")
	}
	authority, err := hex.DecodeString(recoveryAuthority)
	if err != nil || len(authority) != ed25519.PublicKeySize {
		return nil, errors.New("independent Ed25519 recovery authority required")
	}
	for _, key := range catalogKeys {
		if slices.Equal(key, authority) {
			return nil, errors.New("catalog and recovery key roles overlap")
		}
	}
	keys := make([]ed25519.PublicKey, 0, len(pins))
	for _, pin := range pins {
		key, _ := hex.DecodeString(pin)
		if slices.Equal(key, authority) || slices.ContainsFunc(catalogKeys, func(catalog ed25519.PublicKey) bool {
			return slices.Equal(catalog, key)
		}) {
			return nil, errors.New("Setup signing key roles overlap")
		}
		keys = append(keys, ed25519.PublicKey(key))
	}
	return keys, nil
}

func parseTrustedPublishers(value string) ([]string, error) {
	pins := strings.Split(value, ",")
	if len(pins) > 2 || (len(pins) == 2 && pins[0] == pins[1]) {
		return nil, errors.New("one or two distinct Authenticode publisher pins required")
	}
	for _, pin := range pins {
		certDigest, err := hex.DecodeString(pin)
		if err != nil || len(certDigest) != 32 || strings.ToLower(pin) != pin || strings.Trim(pin, "0") == "" {
			return nil, errors.New("updater has no valid build-time Authenticode publisher pin")
		}
	}
	return pins, nil
}

type recoveryCheckpoint struct {
	Authority   string
	Epoch       uint64
	GrantSHA256 string
	Checkpoint  updatefeed.Checkpoint
}

func loadCheckpoint(path string, state any) (bool, error) {
	f, err := wintransaction.OpenReadLocked(path)
	if os.IsNotExist(err) {
		return false, nil
	}
	if err != nil {
		return false, err
	}
	defer f.Close()
	body, err := readLimited(f, 2048)
	if err != nil || json.Unmarshal(body, state) != nil {
		return false, errors.New("invalid update checkpoint")
	}
	return true, nil
}

func recoveryTrustForScope(scope, name string, floor uint64, keys, packages []ed25519.PublicKey) (uint64, string, error) {
	if recoveryGrant == "" && recoverySignature == "" {
		return 1, "", nil
	}
	authority, publicErr := hex.DecodeString(recoveryAuthority)
	raw, grantErr := hex.DecodeString(recoveryGrant)
	signature, sigErr := hex.DecodeString(recoverySignature)
	if publicErr != nil || grantErr != nil || sigErr != nil {
		return 0, "", errors.New("invalid build-time recovery encoding")
	}
	grant, digest, err := updatefeed.VerifyRecoveryForSchema(raw, signature, authority, scope, name, floor, keys, packages)
	return grant.Epoch, digest, err
}

// The recovered state is a separate atomic record so a pre-recovery binary
// cannot overwrite it by saving to the legacy checkpoint path.
func catalogSession(root string, client *http.Client, keys []ed25519.PublicKey, name string, floor uint64, publishers []string) (func() (updatefeed.Catalog, error), error) {
	if len(publishers) == 0 {
		return nil, errors.New("Authenticode publisher pins are required")
	}
	return catalogSessionForScope(root, client, keys, name, floor, updatefeed.Schema, publishers, nil)
}

func catalogSessionForScope(root string, client *http.Client, keys []ed25519.PublicKey, name string, floor uint64,
	scope string, publishers []string, packages []ed25519.PublicKey) (func() (updatefeed.Catalog, error), error) {
	return catalogSessionWithContext(context.Background(), root, client, keys, name, floor, scope, publishers, packages)
}

func catalogSessionWithContext(ctx context.Context, root string, client *http.Client, keys []ed25519.PublicKey, name string, floor uint64,
	scope string, publishers []string, packages []ed25519.PublicKey) (func() (updatefeed.Catalog, error), error) {
	if scope == updatefeed.Schema && (len(publishers) == 0 || len(packages) != 0) ||
		scope == updatefeed.SelfSignedSchema && (len(publishers) != 0 || len(packages) == 0) ||
		(scope != updatefeed.Schema && scope != updatefeed.SelfSignedSchema) {
		return nil, errors.New("catalog session does not match the fixed trust scope")
	}
	epoch, digest, err := recoveryTrustForScope(scope, name, floor, keys, packages)
	if err != nil {
		return nil, err
	}
	recoveredPath := filepath.Join(root, "recovered-checkpoint.json")
	var prior recoveryCheckpoint
	exists, err := loadCheckpoint(recoveredPath, &prior)
	if err != nil {
		return nil, err
	}
	var checkpoint updatefeed.Checkpoint
	legacyPath := filepath.Join(root, "checkpoint.json")
	if exists {
		if len(prior.Authority) != 64 || prior.Epoch < 2 || len(prior.GrantSHA256) != 64 || prior.Checkpoint.Sequence == 0 ||
			len(prior.Checkpoint.CatalogSHA256) != 64 {
			return nil, errors.New("invalid recovery checkpoint")
		}
		if prior.Authority != recoveryAuthority || epoch < prior.Epoch || (epoch == prior.Epoch && digest != prior.GrantSHA256) {
			return nil, errors.New("updater trust epoch was superseded")
		}
		if epoch == prior.Epoch {
			checkpoint = prior.Checkpoint
		}
	}
	if epoch == 1 {
		if _, err := loadCheckpoint(legacyPath, &checkpoint); err != nil {
			return nil, err
		}
	}
	return func() (updatefeed.Catalog, error) {
		catalog, next, err := fetchCatalogWithContext(ctx, client, keys, scope, name, checkpoint, floor, time.Now)
		if err != nil {
			return updatefeed.Catalog{}, err
		}
		if catalog.Release != nil {
			if scope == updatefeed.SelfSignedSchema {
				if err := updatefeed.VerifyPackageClaim(name, *catalog.Release, packages); err != nil {
					return updatefeed.Catalog{}, errors.Join(errPackageIntegrity, err)
				}
			} else if !slices.Contains(publishers, catalog.Release.PublisherSHA256) {
				return updatefeed.Catalog{}, errUntrustedPublisher
			}
		}
		// The same verified sequence and digest are already durable.
		if next == checkpoint {
			return catalog, nil
		}
		if epoch == 1 {
			err = saveCheckpoint(legacyPath, next)
		} else {
			err = saveCheckpoint(recoveredPath, recoveryCheckpoint{Authority: recoveryAuthority, Epoch: epoch, GrantSHA256: digest, Checkpoint: next})
		}
		if err != nil {
			return updatefeed.Catalog{}, err
		}
		checkpoint = next
		return catalog, nil
	}, nil
}
