#!/usr/bin/env bash
# Phase 0 spike: capture the 20 golden screenshots into fixtures/golden/.
#
# Reproducible fixture pipeline (throwaway spike tooling):
#  - browser pages: Playwright headless via tools/shoot.js (locale-selectable,
#    consent dialogs dismissed)
#  - app windows: launch a SELF-ONLY instance, focus it (Xlib, no focus stealing
#    of pre-existing windows), grab the active window with `spectacle -a`.
#    XGetImage/xwd are broken on this NVIDIA/KWin box, so no per-window pixmap
#    capture; ImageGrab bbox (capture.py) only works when topmost.
#  - window matching: _NET_WM_PID for konsole/kate (client pid), unique folder
#    name for dolphin (single-instance app: --new-window still shares the
#    server process), binary-name match for kcalc/ksystemlog/kolourpaint.
#  - privacy: only self-launched windows with neutral sample content are
#    captured; nothing pre-existing is ever in frame.
#
# Usage: bash tools/capture-all.sh   (from the spike/ directory)
set -u
cd "$(dirname "$0")/.."
G=fixtures/golden
VENV=/tmp/opencode/venv/bin/python   # venv with python-Xlib (system pip is PEP-668)
mkdir -p "$G" /tmp/opencode/eva-spike-dolphin /tmp/opencode/eva-spike-dolphin-de
fail=0
log(){ echo "[capture] $*"; }

printf 'Notizen — neutrale Beispieldatei fuer den Eva Phase-0 Spike.\n' \
  > /tmp/opencode/eva-spike-dolphin/notizen.txt
printf '# Projektbeispieldatei\n\nNeutrale Inhalte, keine persönlichen Daten.\n' \
  > /tmp/opencode/eva-spike-dolphin/projekt.md

# Focus a window (Xlib, raises + sets input focus; does NOT touch other windows).
focus() { # <wid>
  $VENV - "$1" <<'EOF'
import sys, time
from Xlib import display, X
d = display.Display()
w = d.create_resource_object('window', int(sys.argv[1], 16))
w.raise_window()
w.set_input_focus(X.InputFocus, X.CurrentTime)
d.sync()
time.sleep(1.2)
EOF
}

shoot_wid() { # <wid> <outname>
  if [ -z "$1" ]; then log "FAIL: $2 (no window)"; fail=$((fail+1)); return 1; fi
  focus "$1"
  if spectacle -b -n -a -e -o "$G/$2"; then log "shot $2"; else log "FAIL $2"; fail=$((fail+1)); fi
}

find_by_title() { # <fixed-string>
  xwininfo -root -tree 2>/dev/null | grep -F "$1" | head -1 | awk '{print $1}'
}

find_by_pid() { # <pid>
  local id pid
  for id in $(xwininfo -root -tree 2>/dev/null | awk '{print $1}' | grep '^0x'); do
    pid=$(xprop -id "$id" _NET_WM_PID 2>/dev/null | awk '{print $3}')
    [ "$pid" = "$1" ] && { echo "$id"; return 0; }
  done
  return 1
}

app_window() { # <match: pid|title> <key> <outname> <wait> -- <launch-cmd...>
  local match="$1" key="$2" out="$3" wait="$4"; shift 4
  [ "${1:-}" = "--" ] && shift
  "$@" >/dev/null 2>&1 &
  local lp=$!
  sleep "$wait"
  local wid
  if [ "$match" = pid ]; then wid=$(find_by_pid "$lp" || true); else wid=$(find_by_title "$key"); fi
  shoot_wid "$wid" "$out"
}

shoot_url() { # <url> <locale> <outname>
  if node tools/shoot.js "$1" "$2" "$G/$3"; then log "shot $3"; else log "FAIL $3"; fail=$((fail+1)); fi
}

echo "== browser pages (EN) =="
shoot_url "https://en.wikipedia.org/wiki/Artificial_intelligence"        en-US 01-wiki-ai-en.png
shoot_url "https://github.com/ggml-org/llama.cpp"                        en-US 02-github-llama.png
shoot_url "https://news.ycombinator.com"                                 en-US 03-hackernews.png
shoot_url "https://developer.mozilla.org/en-US/docs/Web/HTTP/Overview"   en-US 04-mdn-http.png
shoot_url "https://www.heise.de/"                                        en-US 05-heise.png
shoot_url "https://de.wikipedia.org/wiki/K%C3%BCnstliche_Intelligenz"    en-US 06-wiki-ki-de.png
shoot_url "https://stackoverflow.com/questions/tagged/c%23"              en-US 07-stackoverflow-csharp.png
shoot_url "https://en.wikipedia.org/wiki/Visual_Studio_Code"             en-US 08-wiki-vsc.png

echo "== browser pages (DE chrome) =="
shoot_url "https://de.wikipedia.org/wiki/Freie_Software" de-CH 09-de-chrome-freie-software.png
shoot_url "https://www.tagesschau.de/"                   de-CH 10-tagesschau-de.png

echo "== Kate (own instances via -n) =="
app_window pid "" 11-kate-code.png   6 -- kate -n fixtures/sample-code.cs
app_window pid "" 12-kate-prose-de.png 6 -- kate -n fixtures/sample-prose-de.txt
app_window pid "" 13-kate-notes.png  6 -- kate -n fixtures/sample-notes.md

echo "== Konsole (sequential: fresh window grabs focus) =="
konsole -e bash -c 'cd /home/roman/Projects/Eva && git log --oneline | head -12; sleep 900' >/dev/null 2>&1 &
KP=$!; sleep 5; shoot_wid "$(find_by_pid $KP)" 14-konsole-gitlog.png; kill $KP 2>/dev/null; sleep 2
konsole -e bash -c 'cd /home/roman/Projects/Eva && git log --oneline --stat | head -8; sleep 900' >/dev/null 2>&1 &
KP=$!; sleep 5; shoot_wid "$(find_by_pid $KP)" 15-konsole-de.png; kill $KP 2>/dev/null; sleep 2

echo "== native apps =="
# Dolphin is single-instance: --new-window still shares the server process, so
# match by the unique folder name instead of pid.
app_window title "eva-spike-dolphin —" 16-dolphin.png 5 -- dolphin --new-window /tmp/opencode/eva-spike-dolphin
app_window title "KCalc"      17-kcalc.png      4 -- kcalc
app_window title "KSystemLog" 18-ksystemlog.png 6 -- ksystemlog
app_window title "KolourPaint" 19-kolourpaint.png 6 -- kolourpaint
LANG=de_CH.UTF-8 LC_ALL=de_CH.UTF-8 app_window title "eva-spike-dolphin-de" 20-dolphin-de.png 5 -- \
  dolphin --new-window /tmp/opencode/eva-spike-dolphin-de

echo "== cleanup =="
for p in kcalc ksystemlog kolourpaint; do pkill -x "$p" 2>/dev/null; done
pkill -f "dolphin --new-window /tmp/opencode/eva-spike-dolphin" 2>/dev/null
pkill -f "dolphin --new-window /tmp/opencode/eva-spike-dolphin-de" 2>/dev/null
sleep 1
log "DONE: $(ls "$G"/*.png 2>/dev/null | wc -l) fixtures, $fail failures"
