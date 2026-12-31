package main

import (
	"runtime"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
)

var (
	progressUser  = windows.NewLazySystemDLL("user32.dll")
	progressGDI   = windows.NewLazySystemDLL("gdi32.dll")
	progressShell = windows.NewLazySystemDLL("shell32.dll")
)

const installProgressClass = "CheZhiInstallProgress"
const installStageLabel = 101
const installMarquee = 102
const installFirstStep = 110

type installRect struct{ left, top, right, bottom int32 }
type installDrawItem struct {
	kind, id, item, action, state uint32
	window, dc                    uintptr
	rect                          installRect
	data                          uintptr
}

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

func installWindowProc(background, track, blue, recovery uintptr, step, pulse *int32, hwnd, message, wParam, lParam uintptr) uintptr {
	switch message {
	case 0x10: // The worker owns the installation lifetime.
		return 0
	case 0x138: // WM_CTLCOLORSTATIC
		id, _, _ := progressUser.NewProc("GetDlgCtrlID").Call(lParam)
		color, surface, brush := uintptr(0x361e17), uintptr(0xfff8f7), background
		if id >= installFirstStep && id < installFirstStep+4 {
			surface, brush = 0xfae9e1, track
			if int32(id-installFirstStep) == *step {
				color, surface, brush = 0xffffff, 0xf57e37, blue
			}
		}
		progressGDI.NewProc("SetTextColor").Call(wParam, color)
		progressGDI.NewProc("SetBkColor").Call(wParam, surface)
		return brush
	case 0x2b: // WM_DRAWITEM for the indeterminate track.
		// Copy the temporary DRAWITEMSTRUCT while the message is active.
		// Never turn an arbitrary LPARAM into a Go pointer.
		var item installDrawItem
		var copied uintptr
		if wParam != installMarquee || lParam == 0 ||
			windows.ReadProcessMemory(windows.CurrentProcess(), lParam, (*byte)(unsafe.Pointer(&item)), unsafe.Sizeof(item), &copied) != nil ||
			copied != unsafe.Sizeof(item) || item.id != installMarquee {
			break
		}
		fill := progressUser.NewProc("FillRect")
		fill.Call(item.dc, uintptr(unsafe.Pointer(&item.rect)), track)
		band := item.rect
		if *step != 3 {
			width := band.right - band.left
			start := min(*pulse, 134-*pulse) * width / 100
			band.left += max(start, 0)
			band.right = min(band.right, item.rect.left+start+width/3)
		}
		if band.right > band.left {
			brush := blue
			if *step < 0 {
				brush = recovery
			}
			fill.Call(item.dc, uintptr(unsafe.Pointer(&band)), brush)
		}
		return 1
	}
	result, _, _ := progressUser.NewProc("DefWindowProcW").Call(hwnd, message, wParam, lParam)
	return result
}

// This surface belongs to the detached worker. Closing the old desktop for
// handoff leaves the installation visible without holding its image open.
func showWorkerProgress(version, iconPath string) (func(string), func()) {
	phases := make(chan string, 1)
	done := make(chan struct{})
	closed := make(chan struct{})
	var icon uintptr
	if iconPath != "" {
		progressShell.NewProc("ExtractIconExW").Call(uintptr(unsafe.Pointer(installText(iconPath))), 0, uintptr(unsafe.Pointer(&icon)), 0, 1)
	}
	go func() { defer close(closed); runInstallWindow(version, icon, phases, done) }()
	return func(phase string) {
			select {
			case <-phases:
			default:
			}
			phases <- phase
		}, func() {
			close(done)
			select {
			case <-closed:
			case <-time.After(time.Second):
			}
		}
}

func runInstallWindow(version string, icon uintptr, phases <-chan string, done <-chan struct{}) {
	runtime.LockOSThread()
	defer runtime.UnlockOSThread()
	if icon != 0 {
		defer progressUser.NewProc("DestroyIcon").Call(icon)
	}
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
	track, _, _ := progressGDI.NewProc("CreateSolidBrush").Call(0xfae9e1)
	blue, _, _ := progressGDI.NewProc("CreateSolidBrush").Call(0xf57e37)
	recovery, _, _ := progressGDI.NewProc("CreateSolidBrush").Call(0x2069b5)
	defer progressGDI.NewProc("DeleteObject").Call(background)
	defer progressGDI.NewProc("DeleteObject").Call(track)
	defer progressGDI.NewProc("DeleteObject").Call(blue)
	defer progressGDI.NewProc("DeleteObject").Call(recovery)
	instance, _, _ := windows.NewLazySystemDLL("kernel32.dll").NewProc("GetModuleHandleW").Call(0)
	name, _ := windows.UTF16PtrFromString(installProgressClass)
	var step int32
	pulse := int32(24)
	procedure := windows.NewCallback(func(hwnd, message, wParam, lParam uintptr) uintptr {
		return installWindowProc(background, track, blue, recovery, &step, &pulse, hwnd, message, wParam, lParam)
	})
	class := installWindowClass{procedure: procedure, instance: instance, background: background, icon: icon,
		name: uintptr(unsafe.Pointer(name))}
	class.size = uint32(unsafe.Sizeof(class))
	if atom, _, _ := progressUser.NewProc("RegisterClassExW").Call(uintptr(unsafe.Pointer(&class))); atom == 0 {
		return
	}
	defer progressUser.NewProc("UnregisterClassW").Call(uintptr(unsafe.Pointer(name)), instance)
	metric := progressUser.NewProc("GetSystemMetrics")
	screenWidth, _, _ := metric.Call(0)
	screenHeight, _, _ := metric.Call(1)
	width, height := scale(520), scale(270)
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
	child := func(class, value string, x, y, width, height, style, font, id uintptr) uintptr {
		handle, _, _ := create.Call(0, uintptr(unsafe.Pointer(installText(class))), uintptr(unsafe.Pointer(installText(value))), 0x50000000|style,
			scale(x), scale(y), scale(width), scale(height), window, id, instance, 0)
		if font != 0 {
			send.Call(handle, 0x30, font, 0)
		} // WM_SETFONT
		return handle
	}
	titleX := uintptr(24)
	if icon != 0 {
		image := child("STATIC", "", 24, 20, 36, 36, 3, 0, 0)
		send.Call(image, 0x170, icon, 0) // STM_SETICON
		titleX = 72
	}
	child("STATIC", "更新澈知科技 "+version, titleX, 21, 424, 36, 0, titleFont, 0)
	steps := [4]uintptr{}
	for i, name := range []string{"准备", "安装", "核验", "完成"} {
		steps[i] = child("STATIC", name, 24+uintptr(i)*119, 70, 110, 27, 0x201, bodyFont, installFirstStep+uintptr(i))
	}
	detail := child("STATIC", "正在准备安装", 24, 114, 466, 28, 0, bodyFont, installStageLabel)
	bar := child("STATIC", "", 24, 152, 466, 9, 0x0d, 0, installMarquee) // SS_OWNERDRAW
	child("STATIC", "安装完成后将自动打开澈知科技。", 24, 181, 466, 26, 0, bodyFont, 0)
	progressUser.NewProc("ShowWindow").Call(window, 5)
	progressUser.NewProc("UpdateWindow").Call(window)
	peek := progressUser.NewProc("PeekMessageW")
	dispatch := progressUser.NewProc("DispatchMessageW")
	setText := progressUser.NewProc("SetWindowTextW")
	invalidate := progressUser.NewProc("InvalidateRect")
	updatePhase := func(phase string) {
		setText.Call(detail, uintptr(unsafe.Pointer(installText(phase))))
		step = installationStep(phase)
		for _, label := range steps {
			invalidate.Call(label, 0, 1)
		}
	}
	tick := time.NewTicker(30 * time.Millisecond)
	defer tick.Stop()
	var completeUntil time.Time
	for {
		select {
		case <-done:
			select {
			case phase := <-phases:
				updatePhase(phase)
			default:
			}
			if step != 3 {
				return
			}
			// Keep the actual commit visible briefly without delaying interactive startup.
			completeUntil = time.Now().Add(650 * time.Millisecond)
			done = nil
		case phase := <-phases:
			updatePhase(phase)
		case <-tick.C:
			if !completeUntil.IsZero() && time.Now().After(completeUntil) {
				return
			}
			pulse = (pulse + 3) % 134
		}
		invalidate.Call(bar, 0, 0)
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

func installationStep(phase string) int32 {
	switch phase {
	case "正在安装新版本文件":
		return 1
	case "正在核验已安装的文件", "正在启动并检查新版本":
		return 2
	case "安装完成":
		return 3
	case "安装遇到问题，正在恢复原版本":
		return -1
	default:
		return 0
	}
}
