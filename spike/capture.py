#!/usr/bin/env python3
"""Throwaway spike tool: capture one X11 window by title substring to PNG.

Finds the LAST window whose title contains the substring (newest = the one we
launched), resolves its absolute geometry via xwininfo, and grabs exactly that
region with PIL — no focus changes, no interference with other windows.

Usage:
  python3 capture.py --title "Kate" --out fixtures/golden/09-kate-code.png
  python3 capture.py --id 0x5000004 --out out/test.png
"""
from __future__ import annotations

import argparse
import re
import subprocess
import sys

from PIL import ImageGrab


def tree() -> str:
    return subprocess.run(["xwininfo", "-root", "-tree"],
                          capture_output=True, text=True, check=True).stdout


def find_by_title(substr: str) -> tuple[str, str] | None:
    matches = []
    for line in tree().splitlines():
        m = re.match(r"\s*(0x[0-9a-f]+)\s+\"(.*?)\":", line)
        if m and substr.lower() in m.group(2).lower():
            matches.append((m.group(1), m.group(2)))
    if not matches:
        return None
    return matches[-1]  # newest mapped window with that title


def geometry(wid: str) -> tuple[int, int, int, int]:
    out = subprocess.run(["xwininfo", "-id", wid],
                         capture_output=True, text=True, check=True).stdout

    def num(key: str) -> int:
        m = re.search(key + r":\s*(-?\d+)", out)
        if not m:
            raise RuntimeError(f"could not parse {key} for {wid}")
        return int(m.group(1))

    x = num("Absolute upper-left X")
    y = num("Absolute upper-left Y")
    w = num("Width")
    h = num("Height")
    return x, y, w, h


def raise_window(wid: str) -> None:
    """Stack the window on top (Xlib) so a screen-region grab sees its pixels.
    Focus is NOT changed. XGetImage/xwd are broken on this NVIDIA/KWin box."""
    import time
    from Xlib import display

    d = display.Display()
    d.create_resource_object("window", int(wid, 16)).raise_window()
    d.sync()
    time.sleep(0.7)


def capture(wid: str, out_path: str, do_raise: bool = False) -> None:
    if do_raise:
        raise_window(wid)
    x, y, w, h = geometry(wid)
    if w <= 1 or h <= 1:
        raise RuntimeError(f"window {wid} has degenerate geometry {w}x{h}")
    ImageGrab.grab(bbox=(x, y, x + w, y + h)).save(out_path)
    print(f"captured {wid} {w}x{h}+{x}+{y} -> {out_path}")


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--title", help="window title substring (last match wins)")
    ap.add_argument("--id", help="window id (0x...)")
    ap.add_argument("--raise", action="store_true", dest="do_raise",
                    help="stack window on top before grabbing (no focus change)")
    ap.add_argument("--out", required=True)
    args = ap.parse_args()
    if args.id:
        capture(args.id, args.out, args.do_raise)
    elif args.title:
        found = find_by_title(args.title)
        if not found:
            print(f"no window matching {args.title!r}", file=sys.stderr)
            return 1
        print(f"matched: {found[1]!r} ({found[0]})")
        capture(found[0], args.out, args.do_raise)
    else:
        ap.error("give --title or --id")
    return 0


if __name__ == "__main__":
    sys.exit(main())