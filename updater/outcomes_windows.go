package main

import (
	"encoding/json"
	"errors"
	"io"
	"path/filepath"
	"time"

	"chezhi.local/windowsupdater/installtxn"
	"chezhi.local/windowsupdater/internal/wintransaction"
	"chezhi.local/windowsupdater/updatefeed"
)

const outcomeFile = "outcomes-v1.json"

func outcomeForError(err error) string {
	switch {
	case errors.Is(err, installtxn.ErrRecovered):
		return "rolled_back"
	case errors.Is(err, errDistributionInterrupted):
		return "distribution"
	case errors.Is(err, errUntrustedPublisher), errors.Is(err, errAuthenticodePublisher):
		return "publisher"
	case errors.Is(err, wintransaction.ErrInsufficientSpace):
		return "space"
	case errors.Is(err, wintransaction.ErrFileInUse), errors.Is(err, wintransaction.ErrDesktopBusy):
		return "occupied"
	case errors.Is(err, errOfferChanged):
		return "state_changed"
	default:
		return "other"
	}
}

func nextOutcome(root, channel, action, outcome string, now time.Time) error {
	path := filepath.Join(root, outcomeFile)
	var existing updatefeed.OutcomeSummary
	found, err := loadCheckpoint(path, &existing)
	if err != nil {
		return err
	}
	day := now.UTC().Format(time.DateOnly)
	if !found || existing.Day != day {
		existing = updatefeed.OutcomeSummary{Schema: updatefeed.OutcomeSchema, Channel: channel, Day: day, Counts: map[string]uint64{}}
	} else if existing.Validate() != nil || existing.Channel != channel {
		return errors.New("invalid local outcome summary")
	}
	existing.Counts[action+"."+outcome]++
	if err := existing.Validate(); err != nil {
		return err
	}
	return saveCheckpoint(path, existing)
}

func exportOutcomes(root, channel string, out io.Writer) error {
	var state updatefeed.OutcomeSummary
	found, err := loadCheckpoint(filepath.Join(root, outcomeFile), &state)
	if err != nil {
		return err
	}
	if !found || state.Validate() != nil || state.Channel != channel {
		return errors.New("no valid local outcome summary")
	}
	return json.NewEncoder(out).Encode(state)
}
