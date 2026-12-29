package main

import (
	"os"
	"testing"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
)

func TestWorkerProgressWindow(t *testing.T) {
	if os.Getenv("CHEZHI_FIXTURE_INTERACTIVE") != "1" {
		t.Skip("requires an interactive Windows desktop")
	}
	showPhase, finish := showWorkerProgress("fixture", "")
	defer finish()
	find := func() uintptr {
		name := installText(installProgressClass)
		window, _, _ := progressUser.NewProc("FindWindowW").Call(uintptr(unsafe.Pointer(name)), 0)
		if visible, _, _ := progressUser.NewProc("IsWindowVisible").Call(window); visible == 0 {
			return 0
		}
		return window
	}
	var window uintptr
	deadline := time.Now().Add(5 * time.Second)
	for window == 0 && time.Now().Before(deadline) {
		time.Sleep(20 * time.Millisecond)
		window = find()
	}
	if window == 0 {
		t.Fatal("detached installer progress window was not created")
	}
	getItem := progressUser.NewProc("GetDlgItem")
	label, _, _ := getItem.Call(window, installStageLabel)
	bar, _, _ := getItem.Call(window, installMarquee)
	style, _, _ := progressUser.NewProc("GetWindowLongW").Call(bar, ^uintptr(15))
	if label == 0 || bar == 0 || style&0x1f != 0x0d {
		t.Fatalf("missing phase label or indeterminate progress bar (label=%x bar=%x style=%x)", label, bar, style)
	}
	text := progressUser.NewProc("SendMessageW")
	for _, phase := range []string{"正在安装新版本文件", "正在核验已安装的文件", "安装遇到问题，正在恢复原版本"} {
		showPhase(phase)
		deadline := time.Now().Add(2 * time.Second)
		var displayed string
		for time.Now().Before(deadline) {
			var buffer [128]uint16
			text.Call(label, 0xd, uintptr(len(buffer)), uintptr(unsafe.Pointer(&buffer[0]))) // WM_GETTEXT
			displayed = windows.UTF16ToString(buffer[:])
			if displayed == phase {
				break
			}
			time.Sleep(20 * time.Millisecond)
		}
		if displayed != phase {
			t.Fatalf("displayed %q, expected %q", displayed, phase)
		}
	}
}
