// This binary drives synthetic Velopack installers in Windows CI only.
package main

import (
	"bytes"
	"context"
	"errors"
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"time"

	"chezhi.local/windowsupdater/installtxn"
)

type fixture struct {
	base, scenario string
	original       []byte
}

func (f fixture) updater(label string) error {
	packages, err := filepath.Glob(filepath.Join(f.base, "release-"+label, "*-full.nupkg"))
	if err != nil || len(packages) != 1 {
		return errors.New("fixture package not found")
	}
	ctx, cancel := context.WithTimeout(context.Background(), 90*time.Second)
	defer cancel()
	c := exec.CommandContext(ctx, filepath.Join(f.base, "installation", "Update.exe"), "apply", "--norestart", "--package", packages[0])
	c.Dir = f.base
	c.Stdout = os.Stdout
	c.Stderr = os.Stderr
	return c.Run()
}

func (f fixture) health(label string, fail bool) error {
	target := filepath.Join(f.base, "data", "health.txt")
	if err := os.Remove(target); err != nil && !os.IsNotExist(err) {
		return err
	}
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	defer cancel()
	c := exec.CommandContext(ctx, filepath.Join(f.base, "installation", "current", "VelopackFixture.exe"), "--m10b-fixture")
	c.Dir = f.base
	c.Env = append(os.Environ(), "CHEZHI_M10B_FIXTURE_FAIL_B=0")
	if fail {
		c.Env = append(c.Env, "CHEZHI_M10B_FIXTURE_FAIL_B=1")
	}
	if err := c.Run(); err != nil {
		return err
	}
	actual, err := os.ReadFile(target)
	if err != nil {
		return err
	}
	if !bytes.Equal(actual, append([]byte(label+":"), f.original...)) {
		return errors.New("startup receipt or fixture identity mismatched")
	}
	return nil
}

func (f fixture) Preflight() error { return f.VerifyOld() }
func (f fixture) Apply() error     { return f.updater("B") }
func (f fixture) VerifyNew() error {
	if f.scenario == "crash" {
		os.Exit(73)
	}
	return f.health("B", f.scenario == "unhealthy")
}
func (f fixture) Restore() error   { return f.updater("A") }
func (f fixture) VerifyOld() error { return f.health("A", false) }

func run() error {
	if len(os.Args) != 4 || os.Getenv("GITHUB_ACTIONS") != "true" {
		return errors.New("driver is for the isolated Windows CI fixture")
	}
	base, scenario, action := os.Args[1], os.Args[2], os.Args[3]
	if !strings.HasPrefix(filepath.Base(base), "CheZhiM10BFixture") {
		return errors.New("invalid fixture root")
	}
	if scenario != "healthy" && scenario != "unhealthy" && scenario != "crash" {
		return errors.New("invalid scenario")
	}
	original, err := os.ReadFile(filepath.Join(base, "data", "identity.txt"))
	if err != nil {
		return err
	}
	path := filepath.Join(base, "journal-"+scenario)
	f := fixture{base, scenario, original}
	if action == "recover" && scenario == "crash" {
		err = installtxn.Recover(path, f)
		if errors.Is(err, installtxn.ErrRecovered) && errors.Is(err, installtxn.ErrInterrupted) {
			fmt.Println("FIXTURE_VELOPACK_INTERRUPTED_PROCESS_RESTORED_PASS")
			return nil
		}
		return fmt.Errorf("interrupted fixture did not recover: %v", err)
	}
	if action != "install" {
		return errors.New("invalid action")
	}
	if err = os.Mkdir(path, 0700); err != nil {
		return err
	}
	err = installtxn.Install(path, f)
	if scenario == "unhealthy" {
		if !errors.Is(err, installtxn.ErrRecovered) {
			return fmt.Errorf("unhealthy fixture did not recover: %v", err)
		}
		fmt.Println("FIXTURE_VELOPACK_AUTOMATIC_ROLLBACK_DPAPI_PASS")
		return nil
	}
	if err != nil {
		return err
	}
	if scenario != "healthy" {
		return errors.New("crash scenario unexpectedly returned")
	}
	fmt.Println("FIXTURE_VELOPACK_A_TO_B_DPAPI_PASS")
	return nil
}

func main() {
	if err := run(); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
}
