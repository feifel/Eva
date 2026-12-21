#!/usr/bin/env python3
"""Find the Eva widget window for a given process.

Uses Xlib directly (system pip is PEP-668-locked; this runs from the venv at
/tmp/opencode/venv/bin/python, which carries python-Xlib — see spike/REPORT.md).

Strategy: walk the X11 window tree, match _NET_WM_PID against the shell PID, and
pick the largest IsViewable window (the frameless widget). Prints either

    <hex-wid> <x> <y> <width> <height> <map-state>

(x/y root-absolute — XTEST fake input clicks need them) for the best match, or
exits 1 with no output when nothing matches. A title
fallback ("Eva") is used when no window carries the PID (defensive: some WMs /
Avalonia builds may not stamp _NET_WM_PID).
"""
import sys
from Xlib import display, X

MATCH_PID = int(sys.argv[1]) if len(sys.argv) > 1 else -1
TITLE_FALLBACK = sys.argv[2] if len(sys.argv) > 2 else "Eva"

d = display.Display()
root = d.screen().root
wm_name = d.intern_atom("_NET_WM_NAME")
utf8 = d.intern_atom("UTF8_STRING")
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


def title_of(window):
    try:
        p = window.get_full_property(wm_name, X.AnyPropertyType)
        if p and p.value:
            return p.value.decode("utf-8", "replace")
    except Exception:
        pass
    return ""


best = None
best_area = -1
fallback = None
fallback_area = -1

for w in walk(root):
    try:
        geom = w.get_geometry()
        attrs = w.get_attributes()
    except Exception:
        continue
    if geom.width <= 0 or geom.height <= 0:
        continue
    area = geom.width * geom.height
    is_viewable = attrs.map_state == X.IsViewable

    pid = prop_int(w, wm_pid)
    if pid is not None and pid == MATCH_PID and is_viewable:
        if area > best_area:
            best_area, best = area, w
        continue

    # Title fallback only for viewable windows titled exactly the widget title.
    if is_viewable and title_of(w).strip() == TITLE_FALLBACK and area > fallback_area:
        fallback_area, fallback = area, w

chosen = best if best is not None else fallback
if chosen is None:
    sys.exit(1)

g = chosen.get_geometry()
try:
    ms = chosen.get_attributes().map_state
    # X11 map states: IsUnmapped=0, IsViewable=2 (plus Iconic/Withdrawn variants).
    state = "IsViewable" if ms == X.IsViewable else ("Unmapped" if ms == X.IsUnmapped else f"state-{ms}")
except Exception:
    state = "unknown"

# Root-absolute position by summing geometries up the parent chain. XTranslateCoords
# (python-Xlib translate_coords) returns garbage on this box — the summed chain is
# authoritative (cross-checked against xwininfo's "Absolute upper-left").
x = y = 0
cur = chosen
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
print(f"0x{chosen.id:08x} {x} {y} {g.width} {g.height} {state}")
