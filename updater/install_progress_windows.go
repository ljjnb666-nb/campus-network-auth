package main

import (
	"runtime"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
)

var (
	progressUser     = windows.NewLazySystemDLL("user32.dll")
	progressGDI      = windows.NewLazySystemDLL("gdi32.dll")
	progressControls = windows.NewLazySystemDLL("comctl32.dll")
)

const installProgressClass = "CheZhiInstallProgress"
const installStageLabel = 101
const installMarquee = 102

type installWindowClass struct {
	size, style                                               uint32
	procedure                                                 uintptr
	classExtra, windowExtra                                   int32
	instance, icon, cursor, background, menu, name, smallIcon uintptr
}

type installMessage struct {
	window         uintptr
	message        uint32
	wParam, lParam uintptr
	time           uint32
	x, y           int32
	private        uint32
}

func installText(s string) *uint16 {
	p, _ := windows.UTF16PtrFromString(s)
	return p
}

func installWindowProc(background, hwnd, message, wParam, lParam uintptr) uintptr {
	switch message {
	case 0x10: // The worker owns the installation lifetime.
		return 0
	case 0x138: // WM_CTLCOLORSTATIC
		progressGDI.NewProc("SetTextColor").Call(wParam, 0x361e17)
		progressGDI.NewProc("SetBkMode").Call(wParam, 1)
		return background
	}
	result, _, _ := progressUser.NewProc("DefWindowProcW").Call(hwnd, message, wParam, lParam)
	return result
}

// This surface belongs to the detached worker. Closing the old desktop for
// handoff leaves the installation visible without holding its image open.
func showWorkerProgress(version string) (func(string), func()) {
	phases := make(chan string, 1)
	done := make(chan struct{})
	go runInstallWindow(version, phases, done)
	return func(phase string) {
		select {
		case <-phases:
		default:
		}
		phases <- phase
	}, func() { close(done) }
}

func runInstallWindow(version string, phases <-chan string, done <-chan struct{}) {
	runtime.LockOSThread()
	defer runtime.UnlockOSThread()
	select {
	case <-done:
		return
	default:
	}
	setDPI := progressUser.NewProc("SetThreadDpiAwarenessContext")
	if setDPI.Find() == nil {
		setDPI.Call(^uintptr(1))
	} // System-aware, with scaling on secondary monitors.
	dpi := uintptr(96)
	getDPI := progressUser.NewProc("GetDpiForSystem")
	if getDPI.Find() == nil {
		if value, _, _ := getDPI.Call(); value > 0 {
			dpi = value
		}
	}
	scale := func(n uintptr) uintptr { return (n*dpi + 48) / 96 }
	background, _, _ := progressGDI.NewProc("CreateSolidBrush").Call(0xfff8f7)
	defer progressGDI.NewProc("DeleteObject").Call(background)
	instance, _, _ := windows.NewLazySystemDLL("kernel32.dll").NewProc("GetModuleHandleW").Call(0)
	name, _ := windows.UTF16PtrFromString(installProgressClass)
	procedure := windows.NewCallback(func(hwnd, message, wParam, lParam uintptr) uintptr {
		return installWindowProc(background, hwnd, message, wParam, lParam)
	})
	class := installWindowClass{procedure: procedure, instance: instance, background: background,
		name: uintptr(unsafe.Pointer(name))}
	class.size = uint32(unsafe.Sizeof(class))
	if atom, _, _ := progressUser.NewProc("RegisterClassExW").Call(uintptr(unsafe.Pointer(&class))); atom == 0 {
		return
	}
	defer progressUser.NewProc("UnregisterClassW").Call(uintptr(unsafe.Pointer(name)), instance)
	metric := progressUser.NewProc("GetSystemMetrics")
	screenWidth, _, _ := metric.Call(0)
	screenHeight, _, _ := metric.Call(1)
	width, height := scale(520), scale(240)
	if width > screenWidth || height > screenHeight {
		return
	}
	create := progressUser.NewProc("CreateWindowExW")
	window, _, _ := create.Call(0, uintptr(unsafe.Pointer(name)), uintptr(unsafe.Pointer(installText("澈知科技"))), 0x00c00000,
		(screenWidth-width)/2, (screenHeight-height)/2, width, height, 0, 0, instance, 0)
	if window == 0 {
		return
	}
	defer progressUser.NewProc("DestroyWindow").Call(window)
	font := func(size, weight uintptr) uintptr {
		face, _ := windows.UTF16PtrFromString("Microsoft YaHei UI")
		value, _, _ := progressGDI.NewProc("CreateFontW").Call(-scale(size), 0, 0, 0, weight, 0, 0, 0, 1, 0, 0, 5, 0, uintptr(unsafe.Pointer(face)))
		return value
	}
	bodyFont, titleFont := font(15, 400), font(22, 700)
	send := progressUser.NewProc("SendMessageW")
	defer progressGDI.NewProc("DeleteObject").Call(bodyFont)
	defer progressGDI.NewProc("DeleteObject").Call(titleFont)
	child := func(class, value string, y, height, style, font, id uintptr) uintptr {
		handle, _, _ := create.Call(0, uintptr(unsafe.Pointer(installText(class))), uintptr(unsafe.Pointer(installText(value))), 0x50000000|style,
			scale(24), scale(y), scale(466), scale(height), window, id, instance, 0)
		if font != 0 {
			send.Call(handle, 0x30, font, 0)
		} // WM_SETFONT
		return handle
	}
	child("STATIC", "更新澈知科技 "+version, 18, 36, 0, titleFont, 0)
	detail := child("STATIC", "正在准备安装", 68, 35, 0, bodyFont, installStageLabel)
	controls := [2]uint32{8, 0x20} // ICC_PROGRESS_CLASS
	progressControls.NewProc("InitCommonControlsEx").Call(uintptr(unsafe.Pointer(&controls)))
	bar := child("msctls_progress32", "", 110, 16, 0x08, 0, installMarquee) // PBS_MARQUEE
	send.Call(bar, 0x40a, 1, 35)                                            // PBM_SETMARQUEE
	child("STATIC", "请保持电脑开启，直到安装完成。", 146, 26, 0, bodyFont, 0)
	progressUser.NewProc("ShowWindow").Call(window, 5)
	progressUser.NewProc("UpdateWindow").Call(window)
	peek := progressUser.NewProc("PeekMessageW")
	dispatch := progressUser.NewProc("DispatchMessageW")
	setText := progressUser.NewProc("SetWindowTextW")
	tick := time.NewTicker(30 * time.Millisecond)
	defer tick.Stop()
	for {
		select {
		case <-done:
			return
		case phase := <-phases:
			setText.Call(detail, uintptr(unsafe.Pointer(installText(phase))))
		case <-tick.C:
		}
		var message installMessage
		for {
			waiting, _, _ := peek.Call(uintptr(unsafe.Pointer(&message)), 0, 0, 0, 1)
			if waiting == 0 {
				break
			}
			dispatch.Call(uintptr(unsafe.Pointer(&message)))
		}
	}
}
