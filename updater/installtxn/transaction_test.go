package installtxn

import (
	"errors"
	"os"
	"path/filepath"
	"reflect"
	"testing"
)

type fixture struct {
	calls []string
	fail  string
}

func (f *fixture) call(name string) error {
	f.calls = append(f.calls, name)
	if f.fail == name {
		return errors.New("fixture failure")
	}
	return nil
}
func (f *fixture) Preflight() error { return f.call("preflight") }
func (f *fixture) Apply() error     { return f.call("apply") }
func (f *fixture) VerifyNew() error { return f.call("verifyNew") }
func (f *fixture) Restore() error   { return f.call("restore") }
func (f *fixture) VerifyOld() error { return f.call("verifyOld") }

func TestRestoreOnNewHealthFailure(t *testing.T) {
	root := t.TempDir()
	f := &fixture{fail: "verifyNew"}
	if err := Install(root, f); !errors.Is(err, ErrRecovered) {
		t.Fatal(err)
	}
	if !reflect.DeepEqual(f.calls, []string{"preflight", "apply", "verifyNew", "restore", "verifyOld"}) {
		t.Fatal(f.calls)
	}
	if state, err := load(root); err != nil || state != restored {
		t.Fatal(state, err)
	}
	f.calls = nil
	if err := Recover(root, f); err != nil || len(f.calls) != 0 {
		t.Fatal(err, f.calls)
	}
}

func TestInterruptedRestoreIsRetried(t *testing.T) {
	root := t.TempDir()
	if err := marker(root, pending); err != nil {
		t.Fatal(err)
	}
	f := &fixture{fail: "restore"}
	if err := Recover(root, f); err == nil || errors.Is(err, ErrRecovered) {
		t.Fatal(err)
	}
	f.fail = ""
	if err := Recover(root, f); !errors.Is(err, ErrRecovered) || !errors.Is(err, ErrInterrupted) {
		t.Fatal(err)
	}
}

func TestRollbackWhenCommitWasNeverDelivered(t *testing.T) {
	root := t.TempDir()
	f := &fixture{}
	if err := Install(root, f); err != nil {
		t.Fatal(err)
	}
	f.calls = nil
	reason := errors.New("candidate changed before commit")
	if err := RollbackUnstarted(root, f, reason); !errors.Is(err, ErrRecovered) || !errors.Is(err, reason) {
		t.Fatal(err)
	}
	if !reflect.DeepEqual(f.calls, []string{"restore", "verifyOld"}) {
		t.Fatal(f.calls)
	}
	if state, err := load(root); state != restored || err != nil {
		t.Fatal(state, err)
	}
}

func TestRejectPreflightAndCorruptState(t *testing.T) {
	root := t.TempDir()
	f := &fixture{fail: "preflight"}
	if err := Install(root, f); err == nil || len(f.calls) != 1 {
		t.Fatal(err, f.calls)
	}
	if err := os.WriteFile(filepath.Join(root, "committed"), nil, 0600); err != nil {
		t.Fatal(err)
	}
	if err := Recover(root, f); err == nil || len(f.calls) != 1 {
		t.Fatal(err, f.calls)
	}
}
