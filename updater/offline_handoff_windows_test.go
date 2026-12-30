package main

import (
	"errors"
	"testing"
	"time"

	"chezhi.local/windowsupdater/updatefeed"
)

func TestFinalCheckBeforeDisconnect(t *testing.T) {
	release := updatefeed.Release{Version: "1.2.3", RolloutPercent: 100}
	catalog := updatefeed.Catalog{Release: &release, Expires: time.Now().Add(time.Hour)}
	var order string
	refresh := func() (updatefeed.Catalog, error) {
		if order != "" {
			t.Fatal("network request after shutdown")
		}
		order += "check"
		return catalog, nil
	}
	shutdown := func() error { order += "-exit"; return nil }
	acquire := func() error { order += "-lock"; return nil }
	if err := authorizeHandoff("", release, refresh, shutdown, acquire); err != nil || order != "check-exit-lock" {
		t.Fatal(order, err)
	}
	order = ""
	catalog.Release = nil
	if err := authorizeHandoff("", release, refresh, shutdown, acquire); !errors.Is(err, errOfferChanged) || order != "check" {
		t.Fatal("withdrawal must keep desktop open", err)
	}
	catalog.Release = &release
	order = ""
	if err := authorizeHandoff("", release, refresh, func() error { return errors.New("cancel") }, acquire); err == nil || order != "check" {
		t.Fatal("cancel advanced", err)
	}
	for _, delay := range []time.Duration{time.Minute + 1, time.Second} {
		clock := time.Now()
		catalog.Expires = clock.Add(delay)
		if delay > time.Minute {
			catalog.Expires = clock.Add(time.Hour)
		}
		if err := finishHandoff("", release, catalog, func() error { clock = clock.Add(delay); return nil }, acquire, func() time.Time { return clock }); err == nil {
			t.Fatal("expired handoff accepted")
		}
	}
}
