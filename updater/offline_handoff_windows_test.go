package main

import (
	"errors"
	"testing"
	"time"

	"chezhi.local/windowsupdater/updatefeed"
)

func TestSessionShutdownWindow(t *testing.T) {
	if err := run("install-stop", "", 0); err == nil {
		t.Fatal("invalid session handoff admitted")
	}
	if shutdownWindow(false) != time.Minute || shutdownWindow(true) != 150*time.Second {
		t.Fatal("unexpected installation window")
	}
	release := updatefeed.Release{Version: "1.2.3", RolloutPercent: 100}
	withdrawn := func() (updatefeed.Catalog, error) {
		return updatefeed.Catalog{Expires: time.Now().Add(time.Hour)}, nil
	}
	forbidden := func() error { t.Fatal("withdrawn update started shutdown"); return nil }
	if err := authorizeHandoff(true, "", release, withdrawn, forbidden, forbidden); !errors.Is(err, errOfferChanged) {
		t.Fatal("unexpected withdrawal result", err)
	}
	for _, tc := range []struct {
		delay, lifetime time.Duration
		stop, ok        bool
	}{
		{65 * time.Second, time.Hour, true, true},
		{100 * time.Second, time.Hour, true, true},
		{125 * time.Second, time.Hour, true, true},
		{time.Second, 150 * time.Second, false, false},
		{time.Second, 149 * time.Second, false, false},
		{time.Second, 150*time.Second + time.Nanosecond, true, true},
		{145*time.Second + time.Nanosecond, time.Hour, true, false},
		{-6 * time.Second, time.Hour, true, false},
	} {
		clock := time.Now()
		catalog := updatefeed.Catalog{Release: &release, Expires: clock.Add(tc.lifetime)}
		started := false
		err := finishHandoff(true, "", release, catalog, func() error {
			started = true
			clock = clock.Add(tc.delay)
			return nil
		}, func() error { clock = clock.Add(5 * time.Second); return nil }, func() time.Time { return clock })
		if started != tc.stop || (err == nil) != tc.ok || (!started && !errors.Is(err, errShortWindow)) {
			t.Fatalf("unexpected shutdown %+v started=%t err=%v", tc, started, err)
		}
	}
}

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
	if err := authorizeHandoff(false, "", release, refresh, shutdown, acquire); err != nil || order != "check-exit-lock" {
		t.Fatal(order, err)
	}
	order = ""
	catalog.Release = nil
	if err := authorizeHandoff(false, "", release, refresh, shutdown, acquire); !errors.Is(err, errOfferChanged) || order != "check" {
		t.Fatal("withdrawal must keep desktop open", err)
	}
	catalog.Release = &release
	order = ""
	if err := authorizeHandoff(false, "", release, refresh, func() error { return errors.New("cancel") }, acquire); err == nil || order != "check" {
		t.Fatal("cancel advanced", err)
	}
	for _, delay := range []time.Duration{time.Minute + 1, time.Second} {
		clock := time.Now()
		catalog.Expires = clock.Add(delay)
		if delay > time.Minute {
			catalog.Expires = clock.Add(time.Hour)
		}
		if err := finishHandoff(false, "", release, catalog, func() error { clock = clock.Add(delay); return nil }, acquire, func() time.Time { return clock }); err == nil {
			t.Fatal("expired handoff accepted")
		}
	}
}

func TestInstallWindowAndReplies(t *testing.T) {
	refresh := func() (updatefeed.Catalog, error) { return updatefeed.Catalog{}, nil }
	if err := executeUpdate("install", "withdrawn", "", nil, refresh, nil, nil); !errors.Is(err, errOfferChanged) {
		t.Fatal("missing release must refuse install", err)
	}
	for err, want := range map[error]string{errShortWindow: "SHORT", errOfferChanged: "STALE", errPackageIntegrity: "BADPK", errInstallReview: "CHECK", errors.New("unknown"): "ERROR"} {
		if got := installReply(err); got != want {
			t.Fatal(got, want)
		}
	}
	clock := time.Now()
	release := updatefeed.Release{Version: "1.2.3", RolloutPercent: 100}
	catalog := updatefeed.Catalog{Release: &release, Expires: clock.Add(time.Minute)}
	started := false
	stop := func() error { started = true; clock = clock.Add(49 * time.Second); return nil }
	lock := func() error { clock = clock.Add(6 * time.Second); return nil }
	now := func() time.Time { return clock }
	if err := finishHandoff(false, "", release, catalog, stop, lock, now); !errors.Is(err, errShortWindow) || started {
		t.Fatal("unsafe shutdown", err)
	}
	catalog.Expires = clock.Add(time.Hour)
	if err := finishHandoff(false, "", release, catalog, stop, lock, now); err != nil || !started {
		t.Fatal("slow shutdown", err)
	}
}
