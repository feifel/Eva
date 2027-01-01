#!/usr/bin/env python3
"""Windows counterpart of run.sh's Xlib/spectacle widget section (ctypes + Pillow).

Only windows owned by the shell process are touched: screenshots use PrintWindow
(never a desktop grab) and input is posted to the window (the user's mouse, keyboard,
focus and clipboard stay untouched). One JSON line per check is appended to <checks>.

Usage: widget_windows.py <shell-windows-pid> <out-dir> <base-url> <checks.ndjson>

EVA_QA_OPEN_BROWSER=1 also clicks "Maximized", which opens a tab in the default
browser — opt-in because the harness cannot close that tab again.

WAVE-10 GEOMETRY (2027-01-01 rewrite, derived from WidgetView.axaml and
cross-checked against the PrintWindow render at 150 %): default 400×156
(content-hugging, SPECS §16 line 1158), min 380×156:
  ● (22,50) · 📷 (54,50) · 📎 (22,82) · + (54,82)   [capture 2×2]
  ▷ (346,50) · ▾ (378,50) · 🎤 (346,82) · ⚙ (378,82) [right controls 2×2]
  prompt centre (200,80) · window buttons row 0: ◎ (328,18) ✕ (354,18) □ (380,18)
  (no minimize button — ✕ hides to tray; □ opens the maximized view)
RETIRED SURFACES (CR 2026-12-25, SPECS §5.2 line 210 / §16 line 1139): the old
⏺ Rec 60s and 🎙 Audio→TODO chips and their toggle endpoints are GONE — ● records
an audio-only clip into the RAM attachment list (widget-rec-toggle arms via
/api/recordings/state and cleans the clip up via the API); widget-audio-toggle and
widget-minimize are kept as explicit retirement SKIPs. The + menu is an owner-child
WidgetPopupView window (Wave 11b): its "✂ Partial screenshot" item is the 2nd row →
centre (popupW/2, 63) DIP (ring padding 10 + title ~17 + spacing 1 + item 23).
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
# §5.1 Wave 10: default window 400×156 (content-hugging; min 380×156 —
# WidgetView.axaml Width/Height + SPECS §16 line 1158).
sized = abs(w - 400 * s) <= 2 and abs(h - 156 * s) <= 2
record("widget-dpi", awareness == 2 and sized,
       f"DPI awareness={awareness} (2=per-monitor), scale={s:.2f}, size {w}x{h} vs expected {400 * s:.0f}x{156 * s:.0f}")
time.sleep(1.5)
shot_check("widget-screenshot", hwnd, "widget-screenshot.png", "widget captured")

# -- flyout (§5.1) — Wave-10 geometry (derivation in the header) -----------------
click(hwnd, 200, 80)  # prompt text area centre (400×156 layout)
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
    click(flyout, fw / scale(flyout) - 25, 21)  # ✕ window-btn (FlyoutView top-right)
    time.sleep(0.5)
    if user32.IsWindowVisible(W.HWND(flyout)):
        user32.PostMessageW(W.HWND(flyout), 0x10, 0, 0)  # WM_CLOSE — never leak the flyout into later popup detection
else:
    record("widget-flyout", False, "no flyout window after prompt + Send")
    record("flyout-screenshot", False, "no flyout window")

# -- Talk (§5.2, fake capture: the real microphone is never opened) -----------------
talking = lambda: api("/api/voice/state").get("recording")
for _ in range(3):
    click(hwnd, 346, 82)  # 🎤 Talk (right 2×2 grid, bottom-left cell)
    if wait(lambda: talking() is True, 4):
        break
if talking() is True:
    time.sleep(1.8)
    shot_check("widget-talk-recording", hwnd, "widget-recording-screenshot.png", "recording state")
    click(hwnd, 346, 82)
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
def log_count():
    with open(os.path.join(OUT, "runtime", "app.log"), encoding="utf-8", errors="replace") as f:
        text = f.read()
    # The widget paths log "…attachment filed" (AttachmentEndpoints.cs); only the
    # API-only /api/capture/screen path logs "…attachment captured"
    # (CaptureEndpoints.cs) — count BOTH so the checks follow the product's real log
    # lines (the old single needle never saw widget captures: harness-fixes run).
    return text.count("attachment captured") + text.count("attachment filed")


def attachment_ids():
    try:
        return [a.get("id") for a in api("/api/attachments") if a.get("id")]
    except Exception:
        return []


def cleanup_attachments():
    """📎-list cleanup via the API — the Wave-4 detach chip is gone (CR 2026-12-25)."""
    for aid in set(attachment_ids()):
        try:
            urllib.request.urlopen(
                urllib.request.Request(BASE + f"/api/attachments/{aid}", method="DELETE"), timeout=5)
        except OSError:
            pass


before = log_count()
att_before = set(attachment_ids())
s_now = scale(hwnd)
lp = (int(54 * s_now) << 16) | int(50 * s_now)  # 📷 capture column, top-right cell
for msg, wp in ((WM_MOUSEMOVE, 0), (WM_LBUTTONDOWN, 1), (WM_LBUTTONUP, 0)):
    user32.PostMessageW(hwnd, msg, wp, lp)
    time.sleep(0.02)
captured = wait(lambda: log_count() > before, 6)
time.sleep(1)
dims = capture(hwnd, "widget-screen-attached-screenshot.png")
# The old WDA_EXCLUDEFROMCAPTURE affinity probe asserted display-affinity exclusion
# the product REMOVED (the hide/restore discipline applies only to the ✂ region flow
# — TakeScreenshot neither hides nor excludes). The remaining contract: the clip
# lands in the RAM attachment list.
att_added = [a for a in attachment_ids() if a not in att_before]
record("widget-screen-attach", captured and bool(att_added) and dims,
       f"Screen chip → backend capture={bool(captured)}, clip filed into the attachment list={bool(att_added)} "
       f"({dims}) → widget-screen-attached-screenshot.png (the WDA affinity exclusion was removed from the "
       "product — ✂ region hides windows instead, 📷 does no exclusion)")
cleanup_attachments()  # the clip is in the RAM list — remove it via the API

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


def popup_window():
    """The + menu is an owner-child WidgetPopupView window (Wave 11b) — the newest
    visible shell window that is not the widget, an overlay or the closed flyout."""
    return next((p for p in windows() if p != hwnd and rect(p)[2] >= 50 and rect(p)[3] >= 50
                 and title(p) != "Eva region select"), None)


def dump_windows():
    """Diagnostic: every shell window the driver can see — #hwnd 'title' x,y WxH vis."""
    rows = []
    for w in windows():
        r = rect(w)
        rows.append(f"#{w} '{title(w)}' {r[0]},{r[1]} {r[2]}x{r[3]} "
                    f"vis={bool(user32.IsWindowVisible(W.HWND(w)))}")
    return "; ".join(rows) or "(no shell windows)"


def open_overlay():
    """Open the region overlay via the + menu → ✂ Partial; returns the primary overlay
    handle (the (0,0) one, else the largest) or None.

    Run-3 failure mode this replaces: the FIRST open worked, the two re-opens after an
    Esc-cancel cycle produced no overlay at all (dual-monitor box — the widget sat on
    the secondary screen at -600,1294) with NO backend trace, i.e. the flow died before
    the capture POST. The old code clicked + blindly (Wave-11 toggle semantics: a stale
    OPEN menu would CLOSE on the next + click) and gave up after a single 5 s wait.
    Now: reuse any visible popup instead of blind-toggling, retry up to 3×, dismiss
    stray popups (Escape) between attempts, accept ANY overlay position."""
    for _attempt in range(3):
        popup = wait(popup_window, 5)
        if popup is None:
            click(hwnd, 54, 82)  # + add menu (capture 2×2, bottom-right cell)
            popup = wait(popup_window, 5)
        if popup:
            time.sleep(0.3)  # let a re-shown popup lay out before measuring
            popup = next((p for p in windows()
                          if p != hwnd and rect(p)[2] >= 50 and rect(p)[3] >= 50
                          and title(p) != "Eva region select"), popup)
            click(popup, rect(popup)[2] / scale(popup) / 2, 63)  # 2nd row: ✂ Partial screenshot
        if wait(lambda: len(overlays()) >= 1, 6):
            time.sleep(0.8)
            found = overlays()
            return next((h for h in found if rect(h)[:2] == (0, 0)),
                        max(found, key=lambda h: rect(h)[2] * rect(h)[3]))
        # no overlay — dismiss any stray popup (Escape) so the next + click opens cleanly
        for stray in [w for w in windows() if w != hwnd and w not in overlays()]:
            user32.PostMessageW(W.HWND(stray), WM_KEYDOWN, 0x1B, 0)
        time.sleep(0.4)
    return None


def closed():
    return bool(wait(lambda: not overlays() and user32.IsWindowVisible(W.HWND(hwnd)), 5))


try:
    before = log_count()
    # Scope for the crop-line search below: lines written from here on only.
    with open(os.path.join(OUT, "runtime", "app.log"), encoding="utf-8", errors="replace") as f:
        before_lines = len(f.read().splitlines())
    primary = open_overlay()
    if not primary:
        dump = dump_windows()
        record("widget-partial-overlay", False, f"clicking ✂ Partial (via the + menu) opened no overlay after 3 tries — windows: {dump}")
        record("widget-partial-attach", False, f"no overlay opened — the + menu Partial item never produced the region overlay (was silently dropped before this fix) — windows: {dump}")
    else:
        wait(lambda: len(overlays()) == user32.GetSystemMetrics(80), 3)  # let the last overlay map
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
        # Scope the crop-line search to lines written AFTER this check started: a
        # whole-log scan also matched the capture-region API check's own "(300x200)"
        # line — run 3 reported "crop logged=True" for a flow that never reached the
        # backend (zero /api/capture/screenshot-region POSTs in the whole run).
        with open(os.path.join(OUT, "runtime", "app.log"), encoding="utf-8", errors="replace") as f:
            tail = f.read().splitlines()[before_lines:]
        line = next((l for l in reversed(tail)
                     if ("attachment captured" in l or "attachment filed" in l) and "(300x200" in l), "")
        record("widget-partial-attach", gone and captured and bool(line) and dims and chip,
               f"300x200 px drag → overlay closed={gone}, backend crop POST={bool(captured)}, "
               f"crop logged={bool(line)}, overlay {dims} → region-overlay-screenshot.png, "
               f"chip → widget-partial-attached-screenshot.png")
        cleanup_attachments()  # remove the partial clip via the API
finally:  # never leave an overlay covering the screen
    for leftover in overlays():
        user32.PostMessageW(leftover, 0x10, 0, 0)  # WM_CLOSE

# -- ● record (CR 2026-12-25 §5.2: audio-only clip → RAM attachment list; the old
# screenRecording toggle endpoint is retired). Arm → /api/recordings/state, disarm →
# the clip lands in /api/attachments; clean the clip up via the API afterwards.
rec_state = lambda: api("/api/recordings/state").get("recording")
rec_before = set(attachment_ids())
rec_armed = False
for _ in range(3):
    click(hwnd, 22, 50)  # ● capture column, top-left cell
    if wait(lambda: rec_state() is True, 4):
        rec_armed = True
        break
if not rec_armed:
    record("widget-rec-toggle", False, "click at (22, 50) DIP did not arm the recording")
else:
    time.sleep(1.8)
    rec_dims = capture(hwnd, "widget-rec-screenshot.png")
    click(hwnd, 22, 50)
    rec_off = wait(lambda: rec_state() is False, 10)
    if not rec_off:
        api("/api/recordings/stop", {})
    rec_added = [a for a in attachment_ids() if a not in rec_before]
    cleanup_attachments()
    record("widget-rec-toggle", bool(rec_dims and rec_off),
           f"● armed (elapsed red state) then disarmed={bool(rec_off)} ({rec_dims}) → widget-rec-screenshot.png; "
           f"stop filed {len(rec_added)} audio clip(s) to the attachment list (cleaned up via the API)")

# -- phantom-recording-probe (the MAJOR of the harness-fixes round, made explicit +
# reproducible): an external start+stop while the widget's 5 s state poll samples the
# LIVE window makes Apply() adopt it; the 1.5 s poll then sees Recording=false and runs
# the shared stop path. Pre-fix that attempt got a deterministic 409 which the generic
# catch re-armed → a stop-POST storm every 1.5 s (run-1/2 evidence: ~160 pairs in 4 min).
# With the 409 branch (record.ended, stay idle) the event must cost the external stop
# plus ONE widget recovery attempt and then go silent. Adoption is detected from the
# log itself: GET /api/recordings/state only exists once the 1.5 s poll is armed.
def log_n(needle):
    with open(os.path.join(OUT, "runtime", "app.log"), encoding="utf-8", errors="replace") as f:
        return sum(1 for l in f.read().splitlines()
                   if "Request starting" in l and needle in l)


STOP_N, STATE_N = "/api/recordings/stop", "/api/recordings/state"
try:
    b0 = log_n(STOP_N)
    started = api("/api/recordings/start", {})
    if started.get("recording") is not True:
        record("phantom-recording-probe", False,
               f"external start did not arm (recording={started.get('recording')}) — mic owner busy?")
    else:
        adopted, end_wait = False, time.time() + 20
        while time.time() < end_wait:
            g0 = log_n(STATE_N)
            time.sleep(4)
            if log_n(STATE_N) - g0 >= 2:
                adopted = True
                break
        if not adopted:
            api("/api/recordings/stop", {})
            record("phantom-recording-probe", False,
                   "widget never adopted the external recording (no GET /api/recordings/state "
                   "rate rise within 20 s) — the adoption path was not exercised")
        else:
            capture(hwnd, "phantom-recording-adopted-screenshot.png")  # red ● chip = adoption proof
            api("/api/recordings/stop", {})  # external stop #1
            time.sleep(6)
            s1 = log_n(STOP_N)
            time.sleep(6)
            s2 = log_n(STOP_N)
            live = api("/api/recordings/state").get("recording")
            cleanup_attachments()  # the external stop filed its clip into the RAM list
            shot = capture(hwnd, "phantom-recording-probe-screenshot.png")
            d1, d2 = s1 - b0, s2 - s1
            record("phantom-recording-probe",
                   bool(d1 <= 2 and d2 == 0 and live is False and shot),
                   f"external start → widget adopted (1.5 s state-poll rate rise) → external stop: "
                   f"stop-POSTs={d1} (honest bound 2 = external stop + ONE widget 409 recovery attempt), "
                   f"growth over the next 6 s={d2} (pre-fix: a POST every 1.5 s), backend recording={live} "
                   f"→ phantom-recording-adopted-screenshot.png + phantom-recording-probe-screenshot.png")
except Exception as ex:
    try:
        api("/api/recordings/stop", {})
    except Exception:
        pass
    record("phantom-recording-probe", False, f"probe error: {ex}")
# -- 🎙 Audio→TODO: REMOVED by the 2026-12-25 CR (SPECS §5.2 line 210 / §16 line
# 1139 — ● records audio-only clips instead; AudioTodoService dormant, E2E-only
# arming covered by xUnit). No widget or menu surface remains to click — kept as
# an explicit retirement record so the check name never disappears silently.
record("widget-audio-toggle", True,
       "the 🎙 Audio→TODO chip was REMOVED by the 2026-12-25 CR (SPECS §5.2 line 210 / §16 "
       "line 1139); AudioTodoService is dormant with E2E-only arming (xUnit coverage) — no "
       "widget or menu surface remains; explicit retirement record", skip=True)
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
    click(hwnd, 380, 18)  # □ maximized view (window buttons row 0, third cell)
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


# No minimize affordance BY DESIGN (§5.1 frameless window: ◎ bullseye · ✕ hide-to-
# tray · □ maximized; the Wave-9 driver kept a failing placeholder until now). The
# hide→tray→restore round trip is covered by widget-close-to-tray + tray-click-
# restores. Kept as an explicit retirement record.
record("widget-minimize", True,
       "no minimize button exists by design (§5.1: ✕ hides to tray, □ maximizes, ◎ "
       "bullseye); the hide→tray→restore round trip is covered by widget-close-to-tray "
       "+ tray-click-restores", skip=True)
time.sleep(1)

icon = tray_icon()
record("tray-icon-registered", icon, "notification-area icon registered by the shell" if icon
       else "Shell_NotifyIconGetRect found no icon owned by the shell")

click(hwnd, 354, 18)  # ✕ hide-to-tray (window buttons row 0, middle cell)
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
