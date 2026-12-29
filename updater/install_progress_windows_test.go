package main

import (
	"image"
	"image/png"
	"os"
	"path/filepath"
	"runtime"
	"testing"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
)

func TestWorkerProgressWindow(t *testing.T) {
	if os.Getenv("CHEZHI_FIXTURE_INTERACTIVE") != "1" {
		t.Skip("requires an interactive Windows desktop")
	}
	showPhase, finish := showWorkerProgress("1.0.9", os.Getenv("CHEZHI_FIXTURE_BRAND_IMAGE"))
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
	if dpi := progressUser.NewProc("GetDpiForWindow"); dpi.Find() == nil {
		value, _, _ := dpi.Call(window)
		t.Logf("native installer window DPI=%d", value)
	}
	getItem := progressUser.NewProc("GetDlgItem")
	label, _, _ := getItem.Call(window, installStageLabel)
	bar, _, _ := getItem.Call(window, installMarquee)
	style, _, _ := progressUser.NewProc("GetWindowLongW").Call(bar, ^uintptr(15))
	if label == 0 || bar == 0 || style&0x1f != 0x0d {
		t.Fatalf("missing phase label or indeterminate progress bar (label=%x bar=%x style=%x)", label, bar, style)
	}
	text := progressUser.NewProc("SendMessageW")
	for index, phase := range []string{"正在安装新版本文件", "正在核验已安装的文件", "安装完成", "安装遇到问题，正在恢复原版本"} {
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
		if evidence := os.Getenv("CHEZHI_NATIVE_EVIDENCE"); evidence != "" {
			names := []string{"worker-applying.png", "worker-verifying.png", "worker-complete.png", "worker-rollback.png"}
			captureWorkerWindow(t, window, filepath.Join(evidence, names[index]))
		}
	}
}

func captureWorkerWindow(t *testing.T, window uintptr, path string) {
	t.Helper()
	runtime.LockOSThread()
	defer runtime.UnlockOSThread()
	if dpi := progressUser.NewProc("SetThreadDpiAwarenessContext"); dpi.Find() == nil {
		prior, _, _ := dpi.Call(^uintptr(1))
		if prior != 0 {
			defer dpi.Call(prior)
		}
	}
	var bounds installRect
	if ok, _, _ := progressUser.NewProc("GetClientRect").Call(window, uintptr(unsafe.Pointer(&bounds))); ok == 0 {
		t.Fatal("installer window bounds unavailable")
	}
	width, height := int(bounds.right-bounds.left), int(bounds.bottom-bounds.top)
	if width < 200 || height < 150 || width > 2000 || height > 1000 {
		t.Fatalf("unexpected installer bounds %dx%d", width, height)
	}
	screen, _, _ := progressUser.NewProc("GetDC").Call(0)
	defer progressUser.NewProc("ReleaseDC").Call(0, screen)
	dc, _, _ := progressGDI.NewProc("CreateCompatibleDC").Call(screen)
	defer progressGDI.NewProc("DeleteDC").Call(dc)
	type dibHeader struct {
		size                    uint32
		width, height           int32
		planes, bits            uint16
		compression, imageBytes uint32
		xPixels, yPixels        int32
		colors, important       uint32
	}
	info := dibHeader{size: 40, width: int32(width), height: -int32(height), planes: 1, bits: 32}
	var pixels *byte
	bitmap, _, _ := progressGDI.NewProc("CreateDIBSection").Call(dc, uintptr(unsafe.Pointer(&info)), 0, uintptr(unsafe.Pointer(&pixels)), 0, 0)
	if bitmap == 0 || pixels == nil {
		t.Fatal("cannot allocate installer screenshot")
	}
	defer progressGDI.NewProc("DeleteObject").Call(bitmap)
	selectObject := progressGDI.NewProc("SelectObject")
	previous, _, _ := selectObject.Call(dc, bitmap)
	defer selectObject.Call(dc, previous)
	if ok, _, _ := progressUser.NewProc("PrintWindow").Call(window, dc, 3); ok == 0 {
		t.Fatal("cannot capture installer window")
	}
	img := image.NewRGBA(image.Rect(0, 0, width, height))
	bgra := unsafe.Slice(pixels, len(img.Pix))
	for i := 0; i < len(bgra); i += 4 {
		img.Pix[i], img.Pix[i+1], img.Pix[i+2], img.Pix[i+3] = bgra[i+2], bgra[i+1], bgra[i], 255
	}
	file, err := os.Create(path)
	if err != nil {
		t.Fatal(err)
	}
	defer file.Close()
	if err := png.Encode(file, img); err != nil {
		t.Fatal(err)
	}
}
