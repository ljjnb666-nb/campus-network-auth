package startup

import (
	"bytes"
	"errors"
	"io"
	"path/filepath"
	"testing"
	"time"
)

func TestFailedStartReleasesLease(t *testing.T) {
	dir := t.TempDir()
	released := 0
	receipt, err := StartWithLease(filepath.Join(dir, "missing.exe"), dir, "1.0.0", nil, time.Second,
		func() error { return nil }, func() { released++ })
	if err == nil || receipt != nil || released != 1 {
		t.Fatalf("failed start result %v, releases=%d", err, released)
	}
}

type testInput struct {
	io.Writer
	close func()
}

func (i testInput) Close() error { i.close(); return nil }

func TestReceiptKeepsLeaseUntilDecision(t *testing.T) {
	for _, outcome := range []string{"commit", "abort", "changed"} {
		t.Run(outcome, func(t *testing.T) {
			var written bytes.Buffer
			closed, released := false, false
			exited := make(chan struct{})
			receipt := &Receipt{
				input: testInput{Writer: &written, close: func() { closed = true; close(exited) }},
				done:  exited,
				guard: func() error {
					if released {
						t.Fatal("lease released before commit validation")
					}
					if outcome == "changed" {
						return errors.New("fixture membership changed")
					}
					return nil
				},
				release: func() {
					if !closed || released {
						t.Fatal("lease release before close or more than once")
					}
					released = true
				},
			}
			if outcome == "abort" {
				receipt.Abort()
			} else {
				err := receipt.Commit()
				if outcome == "changed" && !errors.Is(err, ErrChangedBeforeCommit) {
					t.Fatal(err)
				}
				if outcome == "commit" && err != nil {
					t.Fatal(err)
				}
			}
			receipt.Abort()
			expected := ""
			if outcome == "commit" {
				expected = "commit\n"
			}
			if !released || written.String() != expected {
				t.Fatalf("unexpected decision %q, released=%v", written.String(), released)
			}
		})
	}
}
