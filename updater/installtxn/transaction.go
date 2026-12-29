// Package installtxn coordinates an update with a local, caller-owned journal.
// Callers must hold the installation lock and supply verified immutable inputs.
package installtxn

import (
	"errors"
	"fmt"
	"os"
	"path/filepath"
)

var ErrRecovered = errors.New("previous release restored")
var ErrInterrupted = errors.New("previous installation was interrupted")

type Adapter interface {
	// Preflight must confirm authorization, normal application shutdown, and
	// package identity before any installation change.
	Preflight() error
	Apply() error
	VerifyNew() error
	Restore() error
	VerifyOld() error
}

type phase string

const (
	pending   phase = "pending"
	committed phase = "committed"
	restored  phase = "restored"
)

// NeedsRecovery reports a durable outstanding rollback obligation.
func NeedsRecovery(root string) (bool, error) {
	state, err := load(root)
	return state == pending, err
}

func marker(root string, state phase) error {
	f, err := os.OpenFile(filepath.Join(root, string(state)), os.O_WRONLY|os.O_CREATE|os.O_EXCL, 0600)
	if err != nil {
		return err
	}
	// Marker presence is the entire record. No partially written payload exists.
	syncErr := f.Sync()
	closeErr := f.Close()
	return errors.Join(syncErr, closeErr)
}

func has(root string, state phase) (bool, error) {
	info, err := os.Lstat(filepath.Join(root, string(state)))
	if os.IsNotExist(err) {
		return false, nil
	}
	if err != nil {
		return false, err
	}
	if !info.Mode().IsRegular() || info.Size() != 0 {
		return false, errors.New("invalid transaction marker")
	}
	return true, nil
}

func load(root string) (phase, error) {
	info, err := os.Lstat(root)
	if err != nil {
		return "", err
	}
	if !info.IsDir() {
		return "", errors.New("invalid transaction directory")
	}
	p, e := has(root, pending)
	if e != nil {
		return "", e
	}
	c, e := has(root, committed)
	if e != nil {
		return "", e
	}
	r, e := has(root, restored)
	if e != nil {
		return "", e
	}
	switch {
	case c && r || !p && (c || r):
		return "", errors.New("inconsistent transaction journal")
	case c:
		return committed, nil
	case r:
		return restored, nil
	case p:
		return pending, nil
	default:
		return "", nil
	}
}

func rollback(root string, a Adapter, reason error) error {
	if err := a.Restore(); err != nil {
		return errors.Join(reason, fmt.Errorf("rollback failed: %w", err))
	}
	if err := a.VerifyOld(); err != nil {
		return errors.Join(reason, fmt.Errorf("old build unhealthy: %w", err))
	}
	if err := marker(root, restored); err != nil {
		return errors.Join(reason, err)
	}
	return errors.Join(ErrRecovered, reason)
}

// Recover retries a rollback if the process was interrupted during a change.
func Recover(root string, a Adapter) error {
	state, err := load(root)
	if err != nil {
		return err
	}
	if state == pending {
		return rollback(root, a, ErrInterrupted)
	}
	return nil
}

// RollbackUnstarted reverses the durable decision only when the caller has
// confirmed the child never received commit and has already exited.
func RollbackUnstarted(root string, a Adapter, reason error) error {
	state, err := load(root)
	if err != nil {
		return errors.Join(reason, err)
	}
	if state != committed {
		return errors.Join(reason, errors.New("missing committed marker for unstarted candidate"))
	}
	if err := os.Remove(filepath.Join(root, string(committed))); err != nil {
		return errors.Join(reason, err)
	}
	return rollback(root, a, reason)
}

// Install records a restoration obligation before running the installer.
func Install(root string, a Adapter) error {
	state, err := load(root)
	if err != nil {
		return err
	}
	if state != "" {
		return errors.New("use a new transaction directory or recover the pending operation")
	}
	if err = a.Preflight(); err != nil {
		return err
	}
	if err = marker(root, pending); err != nil {
		return err
	}
	if err = a.Apply(); err != nil {
		return rollback(root, a, err)
	}
	if err = a.VerifyNew(); err != nil {
		return rollback(root, a, err)
	}
	// A marker failure is ambiguous. Leave the journal for the next invocation.
	return marker(root, committed)
}
