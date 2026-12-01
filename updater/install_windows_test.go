//go:build windows

package main

import (
	"bytes"
	"io"
	"os"
	"os/exec"
	"strings"
	"testing"
	"time"

	"golang.org/x/sys/windows"
)

func TestInstallDesktopChild(t *testing.T) {
	if os.Getenv("CHEZHI_TEST_INSTALL_DESKTOP_CHILD") != "1" {
		return
	}
	var status [1]byte
	if _, err := io.ReadFull(os.Stdin, status[:]); err != nil {
		os.Exit(3)
	}
	os.Exit(int(status[0]))
}

func TestInstallHandoffRequiresApprovalAndCleanDesktopExit(t *testing.T) {
	for _, tc := range []struct {
		name     string
		approval string
		exit     *byte
		want     string
	}{
		{name: "clean exit", approval: "exit\r\n", exit: bytePtr(0)},
		{name: "crash", approval: "exit\r\n", exit: bytePtr(17), want: "successful shutdown"},
		{name: "canceled", want: "did not approve"},
		{name: "still active", approval: "exit\r\n", want: "did not exit normally"},
	} {
		t.Run(tc.name, func(t *testing.T) {
			exe, err := os.Executable()
			if err != nil {
				t.Fatal(err)
			}
			child := exec.Command(exe, "-test.run=^TestInstallDesktopChild$")
			child.Env = append(os.Environ(), "CHEZHI_TEST_INSTALL_DESKTOP_CHILD=1")
			stdin, err := child.StdinPipe()
			if err != nil {
				t.Fatal(err)
			}
			if err := child.Start(); err != nil {
				t.Fatal(err)
			}
			defer func() { stdin.Close(); child.Wait() }()
			handle, err := windows.OpenProcess(windows.SYNCHRONIZE|windows.PROCESS_QUERY_LIMITED_INFORMATION, false, uint32(child.Process.Pid))
			if err != nil {
				t.Fatal(err)
			}
			defer windows.CloseHandle(handle)
			if tc.exit != nil {
				if _, err := stdin.Write([]byte{*tc.exit}); err != nil {
					t.Fatal(err)
				}
			}
			timeout := 3 * time.Second
			if tc.exit == nil {
				timeout = 40 * time.Millisecond
			}
			var reply bytes.Buffer
			err = waitForApprovedExit(handle, strings.NewReader(tc.approval), &reply, timeout)
			if reply.String() != "READY\n" || (tc.want == "" && err != nil) ||
				(tc.want != "" && (err == nil || !strings.Contains(err.Error(), tc.want))) {
				t.Fatalf("handoff got %q and %v, want %q", reply.String(), err, tc.want)
			}
		})
	}
}

func bytePtr(value byte) *byte { return &value }
