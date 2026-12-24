#!/usr/bin/env python3
"""TEMPORARY M365 test-token mode: popup states with a fake token and a fake Graph.

Starts its own loopback fake Graph, backend and widget shell, drives the token dialog by
posting messages to that shell's windows only (PrintWindow screenshots, no desktop grab),
then stops everything. One JSON line per check is appended to <checks>.

Usage: tokenmode_windows.py <backend-dll> <shell-dll> <port> <out-dir> <checks.ndjson>
"""
import ctypes
import json
import os
import subprocess
import sys
import threading
import time
import urllib.request
from ctypes import wintypes as W
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

from PIL import Image

BACKEND, SHELL, PORT, OUT, CHECKS = sys.argv[1], sys.argv[2], int(sys.argv[3]), sys.argv[4], sys.argv[5]
BASE = f"http://127.0.0.1:{PORT}"
GOOD, BAD = "fake-good-token-qa", "fake-bad-token-qa"

user32 = ctypes.WinDLL("user32", use_last_error=True)
gdi32 = ctypes.WinDLL("gdi32")
user32.SetProcessDpiAwarenessContext.argtypes = [ctypes.c_void_p]
user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
user32.GetWindowDC.restype = W.HDC
user32.GetWindowDC.argtypes = [W.HWND]
user32.ReleaseDC.argtypes = [W.HWND, W.HDC]
user32.PrintWindow.argtypes = [W.HWND, W.HDC, W.UINT]
user32.PostMessageW.argtypes = [W.HWND, W.UINT, W.WPARAM, W.LPARAM]
gdi32.CreateCompatibleDC.restype = W.HDC
gdi32.CreateCompatibleDC.argtypes = [W.HDC]
gdi32.CreateCompatibleBitmap.restype = W.HBITMAP
gdi32.CreateCompatibleBitmap.argtypes = [W.HDC, ctypes.c_int, ctypes.c_int]
gdi32.SelectObject.restype = W.HGDIOBJ
gdi32.SelectObject.argtypes = [W.HDC, W.HGDIOBJ]
gdi32.DeleteObject.argtypes = [W.HGDIOBJ]
gdi32.DeleteDC.argtypes = [W.HDC]
gdi32.GetDIBits.argtypes = [W.HDC, W.HBITMAP, W.UINT, W.UINT, ctypes.c_void_p, ctypes.c_void_p, W.UINT]


def record(name, ok, detail):
    with open(CHECKS, "a", encoding="utf-8") as f:
        f.write(json.dumps({"name": name, "pass": bool(ok), "detail": detail}, ensure_ascii=False) + "\n")


class FakeGraph(BaseHTTPRequestHandler):
    def do_GET(self):
        ok = self.headers.get("Authorization") == f"Bearer {GOOD}"
        body = b'{"id":"qa","unreadItemCount":3,"value":[]}' if ok else b'{"error":{"code":"InvalidAuthenticationToken"}}'
        self.send_response(200 if ok else 401)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *_):
        pass


def api(path, body=None):
    req = urllib.request.Request(BASE + path, data=None if body is None else json.dumps(body).encode(),
                                 headers={"Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(req, timeout=10) as res:
            return json.loads(res.read() or b"{}")
    except (OSError, ValueError):
        return {}


def wait(predicate, seconds=20.0):
    end = time.time() + seconds
    while True:
        value = predicate()
        if value or time.time() > end:
            return value
        time.sleep(0.25)


def dialogs(pid):
    found = []

    @ctypes.WINFUNCTYPE(W.BOOL, W.HWND, W.LPARAM)
    def cb(hwnd, _):
        owner = W.DWORD()
        user32.GetWindowThreadProcessId(W.HWND(hwnd), ctypes.byref(owner))
        title = ctypes.create_unicode_buffer(200)
        user32.GetWindowTextW(W.HWND(hwnd), title, 200)
        if owner.value == pid and user32.IsWindowVisible(W.HWND(hwnd)) and "Microsoft" in title.value:
            found.append(hwnd)
        return True

    user32.EnumWindows(cb, 0)
    return found


def capture(hwnd, name):
    r = W.RECT()
    user32.GetWindowRect(W.HWND(hwnd), ctypes.byref(r))
    w, h = r.right - r.left, r.bottom - r.top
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
    Image.frombuffer("RGB", (w, h), pixels.raw, "raw", "BGRX", 0, 1).save(os.path.join(OUT, name))
    return f"{w}x{h}"


def key(hwnd, vk):
    user32.PostMessageW(hwnd, 0x100, vk, 1)
    time.sleep(0.05)
    user32.PostMessageW(hwnd, 0x101, vk, 0xC0000001)


def submit(hwnd, text):
    for ch in text:  # the input has focus when the dialog opens
        user32.PostMessageW(hwnd, 0x102, ord(ch), 1)
        time.sleep(0.02)
    time.sleep(0.4)
    key(hwnd, 0x0D)


def state():
    return (api("/api/state").get("m365Token") or {}).get("state")


def run(shell):
    one = lambda: (lambda found: found[0] if len(found) == 1 else None)(dialogs(shell.pid))
    none = lambda: not dialogs(shell.pid)

    dialog = wait(one, 30)
    if not dialog:
        record("tokenmode-popup-missing", False, f"no token dialog (state={state()})")
        return
    time.sleep(1.5)
    dims = capture(dialog, "tokenmode-popup.png")
    record("tokenmode-popup-missing", dims and state() == "missing", f"one dialog at start ({dims}) → tokenmode-popup.png")

    submit(dialog, BAD)
    rejected = wait(lambda: state() == "rejected", 10)
    time.sleep(3.5)  # poll + SSE: still exactly one dialog
    dialog = one()
    dims = dialog and capture(dialog, "tokenmode-popup-rejected.png")
    record("tokenmode-popup-rejected", rejected and dims, f"401 keeps one dialog open ({dims}) → tokenmode-popup-rejected.png")
    if not dialog:
        return

    key(dialog, 0x1B)
    closed = wait(none, 5)
    time.sleep(4)
    record("tokenmode-popup-cancel", closed and none(), "Esc closes it and polling does not reopen it")

    api("/api/m365/signin", {})
    dialog = wait(one, 10)
    record("tokenmode-popup-reopen", dialog, "the M365 status action reopens one dialog")
    if not dialog:
        return
    time.sleep(1)
    submit(dialog, GOOD)
    ok = wait(lambda: state() == "ok", 10) and wait(none, 5)
    status = json.dumps([api("/api/m365/status"), api("/api/state")])
    record("tokenmode-popup-accepted", ok and '"tokenState": "ok"' in status and GOOD not in status,
           "valid fake token closes the dialog; status says ok and holds no token")


def main():
    graph = ThreadingHTTPServer(("127.0.0.1", 0), FakeGraph)
    threading.Thread(target=graph.serve_forever, daemon=True).start()
    root = os.path.join(OUT, "runtime", "tokenmode")
    env = dict(os.environ, EVA_CONFIG_DIR=os.path.join(root, "config"), EVA_DATA_DIR=os.path.join(root, "data"),
               EVA_VAULT_DIR=os.path.join(root, "vault"), EVA_PORT=str(PORT), EVA_LANGUAGE="en")
    env.pop("EVA_M365_ACCESS_TOKEN", None)
    backend_env = dict(env, M365__Enabled="true", M365__TestTokenMode="true", M365__BackgroundPolling="true",
                       M365__E2e__GraphBaseUrl=f"http://127.0.0.1:{graph.server_address[1]}/")
    os.makedirs(root, exist_ok=True)
    processes, logs = [], []

    def start(dll, environment, name):
        logs.append(open(os.path.join(root, name), "w", encoding="utf-8"))
        processes.append(subprocess.Popen(["dotnet", dll], cwd=os.path.dirname(dll), env=environment,
                                          stdout=logs[-1], stderr=subprocess.STDOUT))
        return processes[-1]

    try:
        start(BACKEND, backend_env, "app.log")
        if not wait(lambda: api("/api/health"), 40):
            record("tokenmode-backend", False, "token-mode backend did not start")
            return
        run(start(SHELL, env, "shell.log"))
    finally:
        for process in reversed(processes):
            process.kill()
            process.wait(10)
        for log in logs:
            log.close()
        graph.shutdown()
        # Nothing under this run's directory (logs, cache, vault) may contain a token.
        leaks = []
        for folder, _, files in os.walk(root):
            for name in files:
                with open(os.path.join(folder, name), "rb") as f:
                    data = f.read()
                if GOOD.encode() in data or BAD.encode() in data:
                    leaks.append(name)
        record("tokenmode-no-token-on-disk", not leaks, f"files containing a fake token: {leaks or 'none'}")


main()
