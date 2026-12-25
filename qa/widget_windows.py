#!/usr/bin/env python3
"""Windows counterpart of run.sh's Xlib/spectacle widget section (ctypes + Pillow).

Only windows owned by the shell process are touched: screenshots use PrintWindow
(never a desktop grab) and input is posted to the window (the user's mouse, keyboard,
focus and clipboard stay untouched). One JSON line per check is appended to <checks>.

Usage: widget_windows.py <shell-windows-pid> <out-dir> <base-url> <checks.ndjson>

EVA_QA_OPEN_BROWSER=1 also clicks "Maximized", which opens a tab in the default
browser — opt-in because the harness cannot close that tab again.

STALE-STATE NOTE (Wave 9, 2026-12-25): the chip-coordinate sections below (Talk,
Screen/Partial attach, Rec/Audio toggles) target UI that Wave 4 REMOVED from the
widget (§5.4: no Talk/Rec/Audio chips; §5.1 Wave 9: 2×2 grids, 400×280 default,
min 380×240) — they have been stale since Wave 4 and need a full rewrite against
the binding §5.1 sketch on the Windows work machine (unverifiable on the Linux
dev box). New DIP geometry for that rewrite (§5.1 Wave 9, default 400×280):
  ● (23,51) · 📷 (55,51) · 📎 (23,83) · + (55,83)   [capture 2×2]
  ▷ (345,51) · ▾ (377,51) · ⚙ (377,83)             [right controls 2×2]
  prompt centre (200,141) · window buttons row 0: ◎ (327,19) ✕ (353,19) □ (379,19)
  (no minimize button — ✕ hides to tray; tray Quit is the only shutdown)
"""
import ctypes
import json
import os
import subprocess
import sys
import time
import urllib.request
from ctypes import wintypes as W

from PIL import Image

PID, OUT, BASE, CHECKS = int(sys.argv[1]), sys.argv[2], sys.argv[3], sys.argv[4]

user32 = ctypes.WinDLL("user32", use_last_error=True)
gdi32 = ctypes.WinDLL("gdi32")
shell32 = ctypes.WinDLL("shell32")
user32.SetProcessDpiAwarenessContext.argtypes = [ctypes.c_void_p]
user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))  # per-monitor v2
for fn, res, args in (
    ("GetWindowDC", W.HDC, [W.HWND]),
    ("ReleaseDC", ctypes.c_int, [W.HWND, W.HDC]),
    ("PrintWindow", W.BOOL, [W.HWND, W.HDC, W.UINT]),
    ("PostMessageW", W.BOOL, [W.HWND, W.UINT, W.WPARAM, W.LPARAM]),
    ("GetDpiForWindow", W.UINT, [W.HWND]),
    ("GetWindowTextW", ctypes.c_int, [W.HWND, W.LPWSTR, ctypes.c_int]),
    ("GetWindowLongW", W.LONG, [W.HWND, ctypes.c_int]),
    ("GetWindowDpiAwarenessContext", ctypes.c_void_p, [W.HWND]),
    ("GetAwarenessFromDpiAwarenessContext", ctypes.c_int, [ctypes.c_void_p]),
):
    getattr(user32, fn).restype = res
    getattr(user32, fn).argtypes = args
gdi32.CreateCompatibleDC.restype = W.HDC
gdi32.CreateCompatibleDC.argtypes = [W.HDC]
gdi32.CreateCompatibleBitmap.restype = W.HBITMAP
gdi32.CreateCompatibleBitmap.argtypes = [W.HDC, ctypes.c_int, ctypes.c_int]
gdi32.SelectObject.restype = W.HGDIOBJ
gdi32.SelectObject.argtypes = [W.HDC, W.HGDIOBJ]
gdi32.DeleteObject.argtypes = [W.HGDIOBJ]
gdi32.DeleteDC.argtypes = [W.HDC]
gdi32.GetDIBits.argtypes = [W.HDC, W.HBITMAP, W.UINT, W.UINT, ctypes.c_void_p, ctypes.c_void_p, W.UINT]

WM_KEYDOWN, WM_CHAR, WM_MOUSEMOVE, WM_LBUTTONDOWN, WM_LBUTTONUP, WM_RBUTTONUP = 0x100, 0x102, 0x200, 0x201, 0x202, 0x205
WM_TRAYMOUSE = 0x400 + 1024  # Avalonia 11 TrayIconImpl callback message
WS_CAPTION, WS_EX_TOPMOST = 0x00C00000, 0x00000008


def record(name, ok, detail, skip=False):
    row = {"name": name, "pass": bool(ok), "detail": ("SKIPPED — " if skip else "") + detail}
    if skip:
        row["skip"] = True
    with open(CHECKS, "a", encoding="utf-8") as f:
        f.write(json.dumps(row, ensure_ascii=False) + "\n")


def windows(visible_only=True):
    found = []

    @ctypes.WINFUNCTYPE(W.BOOL, W.HWND, W.LPARAM)
    def cb(hwnd, _):
        owner = W.DWORD()
        user32.GetWindowThreadProcessId(W.HWND(hwnd), ctypes.byref(owner))
        if owner.value == PID and (not visible_only or user32.IsWindowVisible(W.HWND(hwnd))):
            found.append(hwnd)
        return True

    user32.EnumWindows(cb, 0)
    return found


def rect(hwnd):
    r = W.RECT()
    user32.GetWindowRect(W.HWND(hwnd), ctypes.byref(r))
    return r.left, r.top, r.right - r.left, r.bottom - r.top


def scale(hwnd):
    return user32.GetDpiForWindow(hwnd) / 96.0


def wait(predicate, seconds=6.0):
    end = time.time() + seconds
    while True:
        value = predicate()
        if value or time.time() > end:
            return value
        time.sleep(0.25)


def capture(hwnd, name):
    """PrintWindow(PW_RENDERFULLCONTENT) of one own window → PNG. Returns 'WxH' or None."""
    _, _, w, h = rect(hwnd)
    if w <= 0 or h <= 0:
        return None
    wdc = user32.GetWindowDC(hwnd)
    mdc = gdi32.CreateCompatibleDC(wdc)
    bmp = gdi32.CreateCompatibleBitmap(wdc, w, h)
    old = gdi32.SelectObject(mdc, bmp)
    ok = user32.PrintWindow(hwnd, mdc, 2)
    gdi32.SelectObject(mdc, old)
    header = (ctypes.c_uint32 * 11)(40, w, ctypes.c_uint32(-h).value, 1 | (32 << 16), 0, 0, 0, 0, 0, 0, 0)
    pixels = ctypes.create_string_buffer(w * h * 4)
    lines = gdi32.GetDIBits(mdc, bmp, 0, h, pixels, header, 0)
    gdi32.DeleteObject(bmp)
    gdi32.DeleteDC(mdc)
    user32.ReleaseDC(hwnd, wdc)
    if not ok or lines != h:
        return None
    image = Image.frombuffer("RGB", (w, h), pixels, "raw", "BGRX", 0, 1)
    if image.getextrema() == ((0, 0), (0, 0), (0, 0)):
        return None  # all black = nothing was rendered
    image.save(os.path.join(OUT, name))
    return f"{w}x{h}"


def shot_check(check, hwnd, name, detail):
    dims = capture(hwnd, name)
    record(check, dims, f"{detail} ({dims}) → {name}" if dims else f"PrintWindow produced no image for {name}")


def click(hwnd, dip_x, dip_y):
    s = scale(hwnd)
    lp = (int(dip_y * s) << 16) | int(dip_x * s)
    for msg, wp in ((WM_MOUSEMOVE, 0), (WM_LBUTTONDOWN, 1), (WM_LBUTTONUP, 0)):
        user32.PostMessageW(hwnd, msg, wp, lp)
        time.sleep(0.08)
    time.sleep(0.3)


def api(path, body=None):
    req = urllib.request.Request(BASE + path, data=None if body is None else json.dumps(body).encode(),
                                 headers={"Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(req, timeout=10) as res:
            return json.loads(res.read() or b"{}")
    except OSError:
        return {}


def toggle(check, hwnd, point, state, shot, detail, force_off):
    """Click a chip on, capture, click it off — never leaves the toggle armed."""
    armed = False
    for _ in range(3):
        click(hwnd, *point)
        if wait(lambda: state() is True, 4):
            armed = True
            break
    if not armed:
        record(check, False, f"click at {point} DIP did not arm the toggle")
        return False
    time.sleep(1.8)  # state poller + render
    dims = capture(hwnd, shot)
    click(hwnd, *point)
    off = wait(lambda: state() is False, 10)
    if not off:
        force_off()
    record(check, dims and off, f"{detail} ({dims}) → {shot}; second click disarmed={bool(off)}")
    return True


def main_widget():
    candidates = [h for h in windows() if rect(h)[2] >= 150]
    return max(candidates, key=lambda h: rect(h)[2] * rect(h)[3], default=None)


hwnd = wait(main_widget, 15)
if not hwnd:
    record("widget-window-visible", False, f"no visible window for shell pid {PID}")
    sys.exit(0)

x, y, w, h = rect(hwnd)
s = scale(hwnd)
record("widget-window-visible", True, f"widget window visible {w}x{h} at {x},{y}")
frameless = user32.GetWindowLongW(hwnd, -16) & WS_CAPTION != WS_CAPTION
topmost = bool(user32.GetWindowLongW(hwnd, -20) & WS_EX_TOPMOST)
record("widget-frameless-topmost", frameless and topmost, f"frameless={frameless} always-on-top={topmost}")
awareness = user32.GetAwarenessFromDpiAwarenessContext(user32.GetWindowDpiAwarenessContext(hwnd))
# §5.1 Wave 9: default window 400×280 (min 380×240).
sized = abs(w - 400 * s) <= 2 and abs(h - 280 * s) <= 2
record("widget-dpi", awareness == 2 and sized,
       f"DPI awareness={awareness} (2=per-monitor), scale={s:.2f}, size {w}x{h} vs expected {400 * s:.0f}x{280 * s:.0f}")
time.sleep(1.5)
shot_check("widget-screenshot", hwnd, "widget-screenshot.png", "widget captured")

# -- flyout (§5.1) — Wave-9 geometry (STALE for the rest of this file, see header) ----
click(hwnd, 200, 141)  # prompt text area centre (400×280 layout)
for ch in "flyout probe":
    user32.PostMessageW(hwnd, WM_CHAR, ord(ch), 1)
    time.sleep(0.03)
time.sleep(0.4)
click(hwnd, 345, 51)  # ▷ quick-chat (right 2×2 grid, top-left cell)


def flyout_window():
    return next((o for o in windows() if o != hwnd and rect(o)[2] >= 150 and rect(o)[3] >= 150), None)


flyout = wait(flyout_window, 8)
if flyout:
    fx, fy, fw, fh = rect(flyout)
    record("widget-flyout", True, f"flyout appeared ({fw}x{fh} at {fx},{fy}), widget at {x},{y}")
    time.sleep(2)
    shot_check("flyout-screenshot", flyout, "flyout-screenshot.png", "flyout captured")
    click(flyout, fw / scale(flyout) - 25, 21)  # ✕
else:
    record("widget-flyout", False, "no flyout window after prompt + Send")
    record("flyout-screenshot", False, "no flyout window")

# -- Talk (§5.2, fake capture: the real microphone is never opened) -----------------
talking = lambda: api("/api/voice/state").get("recording")
for _ in range(3):
    click(hwnd, 296, 93)
    if wait(lambda: talking() is True, 4):
        break
if talking() is True:
    time.sleep(1.8)
    shot_check("widget-talk-recording", hwnd, "widget-recording-screenshot.png", "recording state")
    click(hwnd, 296, 93)
    if wait(lambda: talking() is False, 10):
        time.sleep(1.8)
        shot_check("widget-talk-transcript", hwnd, "widget-transcribed-screenshot.png", "transcript in prompt")
    else:
        api("/api/voice/record/stop", {})
        record("widget-talk-transcript", False, "second click did not stop the recording")
else:
    record("widget-talk-recording", False, "Talk chip click did not arm recording")
    record("widget-talk-transcript", False, "recording never armed")

# -- Screen attachment (§5.2): the harness backend returns a SYNTHETIC image (capture:e2e) ----
def affinity(window):
    value = W.DWORD()
    user32.GetWindowDisplayAffinity(W.HWND(window), ctypes.byref(value))
    return value.value


def log_count():
    with open(os.path.join(OUT, "runtime", "app.log"), encoding="utf-8", errors="replace") as f:
        return f.read().count("Screenshot attachment captured")


before = log_count()
s_now = scale(hwnd)
lp = (int(85 * s_now) << 16) | int(127 * s_now)
for msg, wp in ((WM_MOUSEMOVE, 0), (WM_LBUTTONDOWN, 1), (WM_LBUTTONUP, 0)):
    user32.PostMessageW(hwnd, msg, wp, lp)
    time.sleep(0.02)
seen = set()
end = time.time() + 3
while time.time() < end:
    seen.add(affinity(hwnd))
    time.sleep(0.005)
captured = wait(lambda: log_count() > before, 6)
time.sleep(1)
dims = capture(hwnd, "widget-screen-attached-screenshot.png")
restored = affinity(hwnd) == 0
record("widget-screen-attach", captured and 0x11 in seen and restored and dims,
       f"Screen chip → backend capture={bool(captured)}, widget excluded from capture during it={0x11 in seen}, "
       f"restored={restored} ({dims}) → widget-screen-attached-screenshot.png")
click(hwnd, 127, 85)  # detach

# -- Partial screenshot (§5.2): the shell runs with a SOLID overlay backdrop, so overlay
# captures contain no user content; the backend crops the SYNTHETIC image (capture:e2e).
def title(window):
    buffer = ctypes.create_unicode_buffer(64)
    user32.GetWindowTextW(W.HWND(window), buffer, 64)
    return buffer.value


def overlays():
    return [h for h in windows() if title(h) == "Eva region select"]


def post(window, msg, wp, px=0, py=0):
    user32.PostMessageW(window, msg, wp, (py << 16) | px)
    time.sleep(0.1)


def open_overlay():
    click(hwnd, 45, 85)
    wait(lambda: len(overlays()) == user32.GetSystemMetrics(80), 5)
    time.sleep(0.8)
    return next((h for h in overlays() if rect(h)[:2] == (0, 0)), None)


def closed():
    return bool(wait(lambda: not overlays() and user32.IsWindowVisible(W.HWND(hwnd)), 5))


try:
    before = log_count()
    primary = open_overlay()
    if not primary:
        record("widget-partial-overlay", False, "clicking ✂ Partial opened no overlay on the primary monitor")
    else:
        count, monitors = len(overlays()), user32.GetSystemMetrics(80)
        size = rect(primary)[2:]
        screen = (user32.GetSystemMetrics(0), user32.GetSystemMetrics(1))
        hidden = not user32.IsWindowVisible(W.HWND(hwnd))
        post(primary, WM_KEYDOWN, 0x1B)
        esc = closed()
        primary = open_overlay()
        if primary:
            post(primary, 0x204, 2, 100, 100)  # WM_RBUTTONDOWN
            post(primary, WM_RBUTTONUP, 0, 100, 100)
        right = bool(primary) and closed()
        record("widget-partial-overlay", count == monitors and size == screen and hidden and esc and right
               and log_count() == before,
               f"{count}/{monitors} overlays, primary {size} vs screen {screen}, widget hidden={hidden}, "
               f"Esc cancels={esc}, right-click cancels={right}, nothing captured={log_count() == before}")

        primary = open_overlay()
        dims = None
        if primary:
            post(primary, WM_MOUSEMOVE, 0, 200, 200)
            post(primary, WM_LBUTTONDOWN, 1, 200, 200)
            post(primary, WM_MOUSEMOVE, 1, 500, 400)
            time.sleep(0.5)
            dims = capture(primary, "region-overlay-screenshot.png")
            post(primary, WM_LBUTTONUP, 0, 500, 400)
        gone = closed()
        captured = wait(lambda: log_count() > before, 6)
        time.sleep(1)
        chip = capture(hwnd, "widget-partial-attached-screenshot.png")
        with open(os.path.join(OUT, "runtime", "app.log"), encoding="utf-8", errors="replace") as f:
            line = next((l for l in reversed(f.read().splitlines()) if "Screenshot attachment captured" in l), "")
        record("widget-partial-attach", gone and captured and "(300x200" in line and dims and chip,
               f"300x200 px drag → overlay closed={gone}, backend crop logged={'(300x200' in line}, "
               f"overlay {dims} → region-overlay-screenshot.png, chip → widget-partial-attached-screenshot.png")
        click(hwnd, 45, 85)  # detach
finally:  # never leave an overlay covering the screen
    for leftover in overlays():
        user32.PostMessageW(leftover, 0x10, 0, 0)  # WM_CLOSE

toggle("widget-rec-toggle", hwnd, (51, 219),
       lambda: api("/api/state").get("recording", {}).get("screenRecording"),
       "widget-rec-screenshot.png", "Rec chip armed (red dot + hint)",
       lambda: api("/api/state/recording/screen", {"on": False}))
toggle("widget-audio-toggle", hwnd, (154, 219),
       lambda: api("/api/state").get("audioTodo", {}).get("enabled"),
       "widget-audio-screenshot.png", "Audio→TODO chip armed (live dot, Talk disabled)",
       lambda: api("/api/voice/todo-listen", {"enabled": False}))

# -- Maximized → default browser (§5.1) ----------------------------------------------
if os.environ.get("EVA_QA_OPEN_BROWSER") == "1":
    port = BASE.rsplit(":", 1)[1]
    query = (f"Get-NetTCPConnection -RemotePort {port} -State Established -ErrorAction SilentlyContinue | "
             "ForEach-Object { (Get-Process -Id $_.OwningProcess).ProcessName + ':' + $_.LocalPort }")

    def clients():
        out = subprocess.run(["powershell", "-NoProfile", "-Command", query], capture_output=True, text=True)
        own = {"dotnet", "python", "Eva.Shell", "Idle"}
        # per connection, not per process: a tab left over from an earlier run reconnects
        return {c for c in out.stdout.split() if c.split(":")[0] not in own}

    before = clients()
    click(hwnd, 270, 219)
    after = wait(lambda: clients() - before, 15)
    record("widget-maximized-browser", after,
           f"Maximized click → {sorted(after)} connected to the maximized view" if after
           else "no browser process connected to the backend within 15 s")
else:
    record("widget-maximized-browser", True,
           "opens a tab in the real default browser; set EVA_QA_OPEN_BROWSER=1", skip=True)


# -- window controls + tray (§5.1) ---------------------------------------------------
class NOTIFYICONIDENTIFIER(ctypes.Structure):
    _fields_ = [("cbSize", W.DWORD), ("hWnd", W.HWND), ("uID", W.UINT), ("guidItem", ctypes.c_byte * 16)]


def tray_icon():
    for owner in windows(visible_only=False):
        for uid in range(4):
            nid = NOTIFYICONIDENTIFIER(ctypes.sizeof(NOTIFYICONIDENTIFIER), owner, uid)
            if shell32.Shell_NotifyIconGetRect(ctypes.byref(nid), ctypes.byref(W.RECT())) == 0:
                return owner, uid
    return None


click(hwnd, 315, 32)  # ─  (STALE: no minimize button since Wave 4 §5.1 — ✕ hides to
                      #     tray; see the header note. Kept so the check still runs
                      #     and fails loudly until the Windows rewrite.)
minimized = wait(lambda: user32.IsIconic(W.HWND(hwnd)), 4)
user32.ShowWindow(W.HWND(hwnd), 9)  # SW_RESTORE
record("widget-minimize", minimized, f"minimize button → minimized={bool(minimized)}")
time.sleep(1)

icon = tray_icon()
record("tray-icon-registered", icon, "notification-area icon registered by the shell" if icon
       else "Shell_NotifyIconGetRect found no icon owned by the shell")

click(hwnd, 353, 19)  # ✕ (Wave-9 geometry: row 0, right of ◎)
hidden = wait(lambda: not user32.IsWindowVisible(W.HWND(hwnd)), 4)
record("widget-close-to-tray", hidden, f"close button → window hidden={bool(hidden)}, process alive={bool(windows(False))}")

if icon:
    owner, uid = icon
    user32.PostMessageW(owner, WM_TRAYMOUSE, uid, WM_LBUTTONUP)
    shown = wait(lambda: user32.IsWindowVisible(W.HWND(hwnd)), 5)
    record("tray-click-restores", shown, f"tray icon click → widget visible={bool(shown)}")

    before = set(windows())
    user32.PostMessageW(owner, WM_TRAYMOUSE, uid, WM_RBUTTONUP)
    menu = wait(lambda: next((m for m in windows() if m not in before and rect(m)[2] > 50), None), 5)
    if menu:
        time.sleep(1)
        shot_check("tray-menu", menu, "tray-menu-screenshot.png", "tray context menu opened")
        _, _, mw, mh = rect(menu)
        # last item = Quit (menu ends the process; nothing else runs after this)
        ms = scale(menu)
        click(menu, mw / ms / 2, mh / ms - 18)
        gone = wait(lambda: not windows(False), 8)
        record("tray-quit", gone, f"tray Quit → shell exited={bool(gone)}")
    else:
        record("tray-menu", False, "right-click opened no menu window")
        record("tray-quit", False, "no tray menu")
else:
    for name in ("tray-click-restores", "tray-menu", "tray-quit"):
        record(name, False, "no tray icon")

record("tray-listening-indicator", True,
       "the red-dot tray icon swap is only visible in the notification area (no desktop grabs); "
       "covered by the in-widget live dot", skip=True)
