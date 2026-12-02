package main

import (
	"crypto/ed25519"
	"encoding/hex"
	"encoding/json"
	"errors"
	"net/http"
	"os"
	"path/filepath"
	"time"

	"chezhi.local/windowsupdater/internal/wintransaction"
	"chezhi.local/windowsupdater/updatefeed"
)

// Independently provided recovery build inputs. Network responses never
// supply or change this trust configuration.
var recoveryAuthority string
var recoveryGrant string
var recoverySignature string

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

func buildRecoveryTrust(name string, floor uint64, keys []ed25519.PublicKey) (uint64, string, error) {
	if recoveryGrant == "" && recoverySignature == "" {
		return 1, "", nil
	}
	authority, publicErr := hex.DecodeString(recoveryAuthority)
	raw, grantErr := hex.DecodeString(recoveryGrant)
	signature, sigErr := hex.DecodeString(recoverySignature)
	if publicErr != nil || grantErr != nil || sigErr != nil {
		return 0, "", errors.New("invalid build-time recovery encoding")
	}
	grant, digest, err := updatefeed.VerifyRecovery(raw, signature, authority, name, floor, keys)
	return grant.Epoch, digest, err
}

// The recovered state is a separate atomic record so a pre-recovery binary
// cannot overwrite it by saving to the legacy checkpoint path.
func catalogSession(root string, client *http.Client, keys []ed25519.PublicKey, name string, floor uint64) (func() (updatefeed.Catalog, error), error) {
	epoch, digest, err := buildRecoveryTrust(name, floor, keys)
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
		catalog, next, err := fetchCatalog(client, keys, name, checkpoint, floor, time.Now())
		if err != nil {
			return updatefeed.Catalog{}, err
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
