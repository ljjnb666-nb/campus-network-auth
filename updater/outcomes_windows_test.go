package main

import (
	"bytes"
	"errors"
	"io"
	"net/http"
	"testing"
	"time"

	"chezhi.local/windowsupdater/installtxn"
	"chezhi.local/windowsupdater/updatefeed"
)

func TestLocalOutcomeReportUsesOnlyCoarseCounts(t *testing.T) {
	root := t.TempDir()
	now := time.Date(2026, 12, 1, 5, 0, 0, 0, time.UTC)
	record := func(action string) func(string) {
		return func(result string) {
			if err := nextOutcome(root, "internal", action, result, now); err != nil {
				t.Fatal(err)
			}
		}
	}
	call := func(action string, setupErr error) {
		t.Helper()
		err := executeUpdate(action, "", root, &http.Client{}, func() (updatefeed.Catalog, error) {
			return updatefeed.Catalog{}, setupErr
		}, nil, record(action))
		if !errors.Is(err, setupErr) {
			t.Fatalf("observing changed the update result: %v", err)
		}
	}
	call("check", nil)
	call("check", errDistributionInterrupted)
	call("stage", nil)
	call("install", errors.Join(installtxn.ErrRecovered, errors.New("fixture-only raw error details")))
	var out bytes.Buffer
	if err := exportOutcomes(root, "internal", &out); err != nil {
		t.Fatal(err)
	}
	if bytes.Contains(out.Bytes(), []byte("raw error")) {
		t.Fatal("report leaked raw error data")
	}
	got, err := updatefeed.ParseOutcomeSummary(out.Bytes())
	if err != nil || got.Day != "2026-12-01" || got.Counts["check.no_offer"] != 1 ||
		got.Counts["check.distribution"] != 1 || got.Counts["stage.state_changed"] != 1 ||
		got.Counts["install.rolled_back"] != 1 || got.Counts["install.applied"] != 0 {
		t.Fatalf("wrong measured outcomes: %+v (%v)", got, err)
	}
	now = now.Add(24 * time.Hour)
	call("check", nil)
	out.Reset()
	if err := exportOutcomes(root, "internal", &out); err != nil {
		t.Fatal(err)
	}
	got, err = updatefeed.ParseOutcomeSummary(out.Bytes())
	if err != nil || got.Day != "2026-12-02" || len(got.Counts) != 1 {
		t.Fatalf("new day includes old counts: %+v (%v)", got, err)
	}
	if err := exportOutcomes(root, "stable", io.Discard); err == nil {
		t.Fatal("internal counts exported as stable")
	}
}
