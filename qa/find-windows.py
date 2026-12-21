#!/usr/bin/env python3
"""List every mapped X11 window of a process, with ROOT-ABSOLUTE geometry.

Companion to find-widget.py for the Phase-2 harness checks: the widget's response
flyout (§5.1) is a SECOND top-level window of the same Avalonia process, so a single
"largest window" match is not enough. Prints one line per viewable window:

    <hex-wid> <x> <y> <width> <height> IsViewable

Coordinates are translated to root-window space (XTEST fake input and the WM both
work in absolute screen coordinates, and KWin may reparent top-levels). Exit 0 with
no output when the process owns no viewable window.
"""
import sys
from Xlib import display, X

MATCH_PID = int(sys.argv[1]) if len(sys.argv) > 1 else -1

d = display.Display()
root = d.screen().root
wm_pid = d.intern_atom("_NET_WM_PID")


def walk(window):
    """Yield every window in the tree (depth-first)."""
    try:
        children = window.query_tree().children
    except Exception:
        return
    for child in children:
        yield child
        yield from walk(child)


def prop_int(window, atom):
    try:
        p = window.get_full_property(atom, X.AnyPropertyType)
    except Exception:
        return None
    if p and p.value:
        try:
            return int(p.value[0])
        except Exception:
            return None
    return None


for w in walk(root):
    try:
        geom = w.get_geometry()
        attrs = w.get_attributes()
    except Exception:
        continue
    if geom.width <= 0 or geom.height <= 0:
        continue
    if attrs.map_state != X.IsViewable:
        continue
    if prop_int(w, wm_pid) != MATCH_PID:
        continue

    # Root-absolute position by summing geometries up the parent chain (XTranslateCoords
    # returns garbage on this box — see find-widget.py).
    x = y = 0
    cur = w
    while cur is not None:
        try:
            cg = cur.get_geometry()
        except Exception:
            break
        x += cg.x
        y += cg.y
        try:
            parent = cur.query_tree().parent
        except Exception:
            break
        if parent.id == root.id:
            break
        cur = parent

    print(f"0x{w.id:08x} {x} {y} {geom.width} {geom.height} IsViewable")
