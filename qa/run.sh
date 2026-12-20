#!/usr/bin/env bash
# Eva QA harness — starts Eva.Backend (MockProvider) AND Eva.Shell (the Avalonia
# widget) on isolated runtime dirs, checks the REST API, screenshots BOTH the
# Blazor maximized view (Playwright) and the native widget (X11/spectacle), and
# writes qa/out/<label>/report.json.
#
# Usage:  bash qa/run.sh <label>          e.g.  bash qa/run.sh shell-check
# Exit:   0 = all checks passed, 1 = at least one check failed
#
# Process hygiene: backend AND shell are started as direct child processes; their
# PIDs are tracked in runtime/backend.pid + runtime/shell.pid and killed on
# EXIT/INT/TERM (no pkill -f — that self-matches the calling shell, AGENTS.md).
#
# Build scope: the harness builds the RUNTIME projects it launches (Eva.Backend —
# which pulls in Eva.Web — and Eva.Shell), NOT the test project. Tests are run
# separately via `dotnet test`; keeping them out of the harness build decouples it
# from transient test-side churn (e.g. a parallel backend refactor mid-flight).
set -u

LABEL="${1:-dev-check}"
REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
OUT_DIR="$REPO_ROOT/qa/out/$LABEL"
RUNTIME_DIR="$OUT_DIR/runtime"
PORT="${EVA_QA_PORT:-5080}"
REPORT="$OUT_DIR/report.json"
CHECKS="$RUNTIME_DIR/checks.ndjson"
BACKEND_DLL="$REPO_ROOT/src/Eva.Backend/bin/Debug/net10.0/Eva.Backend.dll"
SHELL_DLL="$REPO_ROOT/src/Eva.Shell/bin/Debug/net10.0/Eva.Shell.dll"
VENV_PY=/tmp/opencode/venv/bin/python   # python-Xlib (system pip is PEP-668-locked)
BASE_URL="http://127.0.0.1:$PORT"
WIDGET_SHOT="$OUT_DIR/widget-screenshot.png"

mkdir -p "$RUNTIME_DIR"
rm -f "$REPORT" "$CHECKS"
# C1: stale screenshots from a previous run must not be listed by a re-run whose
# widget check failed this time — delete them up front, together with the report.
rm -f "$OUT_DIR/screenshot.png" "$WIDGET_SHOT"

BACKEND_PID=""
SHELL_PID=""

cleanup() {
    # Kill the shell first (it polls the backend), then the backend. PID-based only.
    local pid
    for pid in "$SHELL_PID" "$BACKEND_PID"; do
        if [[ -n "$pid" ]] && kill -0 "$pid" 2>/dev/null; then
            kill "$pid" 2>/dev/null || true
            for _ in $(seq 1 25); do
                kill -0 "$pid" 2>/dev/null || break
                sleep 0.2
            done
            kill -9 "$pid" 2>/dev/null || true
        fi
    done
}
# C2: INT/TERM get their OWN handlers that exit with the conventional status —
# sharing one trap with EXIT lets bash fall through and write a misleading report.
trap cleanup EXIT
trap 'cleanup; exit 130' INT
trap 'cleanup; exit 143' TERM

add_check() { # <name> <pass:true|false> <detail>
    python3 - "$CHECKS" "$1" "$2" "$3" <<'PY'
import json, sys
path, name, ok, detail = sys.argv[1], sys.argv[2], sys.argv[3] == "true", sys.argv[4]
with open(path, "a", encoding="utf-8") as f:
    f.write(json.dumps({"name": name, "pass": ok, "detail": detail}, ensure_ascii=False) + "\n")
PY
}

fail_early() { # <name> <detail> — records a failed check and exits 1
    add_check "$1" "false" "$2"
    write_report
    echo "QA FAILED: $1 — $2" >&2
    exit 1
}

write_report() {
    python3 - "$CHECKS" "$REPORT" "$LABEL" "$OUT_DIR" <<'PY'
import json, sys, datetime, os
checks_path, report_path, label, out_dir = sys.argv[1], sys.argv[2], sys.argv[3], sys.argv[4]
checks = []
try:
    with open(checks_path, encoding="utf-8") as f:
        for line in f:
            line = line.strip()
            if line:
                checks.append(json.loads(line))
except FileNotFoundError:
    pass
# List every screenshot artifact actually produced (Blazor + widget).
shots = []
for name in ("screenshot.png", "widget-screenshot.png"):
    p = os.path.join(out_dir, name)
    if os.path.exists(p):
        shots.append(f"qa/out/{label}/{name}")
report = {
    "label": label,
    "timestamp": datetime.datetime.now(datetime.timezone.utc).isoformat(),
    "checks": checks,
    "screenshots": shots,
}
with open(report_path, "w", encoding="utf-8") as f:
    json.dump(report, f, indent=2, ensure_ascii=False)
PY
}

echo "== Eva QA harness — label: $LABEL, port: $PORT"

# -- 0. Port must be free (never fight another process for it) ----------------------
if ss -ltnH "sport = :$PORT" 2>/dev/null | grep -q .; then
    fail_early "port-free" "port $PORT is already in use — refuse to start"
fi
add_check "port-free" "true" "port $PORT available"

# -- 1. Build the runtime projects the harness launches ------------------------------
# Backend (pulls in Eva.Web) + Shell. Deliberately NOT the test project — see header.
echo "== building runtime projects (Eva.Backend + Eva.Shell)"
build_ok="true"
for proj in "$REPO_ROOT/src/Eva.Backend/Eva.Backend.csproj" "$REPO_ROOT/src/Eva.Shell/Eva.Shell.csproj"; do
    if ! dotnet build "$proj" --nologo -v q >> "$RUNTIME_DIR/build.log" 2>&1; then
        build_ok="false"
        echo "build failed: $proj" >> "$RUNTIME_DIR/build.log"
    fi
done
if [[ "$build_ok" == "true" ]]; then
    add_check "build" "true" "dotnet build runtime (Eva.Backend + Eva.Shell) succeeded"
else
    tail -20 "$RUNTIME_DIR/build.log" >&2
    fail_early "build" "dotnet build failed (see runtime/build.log)"
fi

if [[ ! -f "$BACKEND_DLL" ]]; then
    fail_early "build" "expected binary not found: $BACKEND_DLL"
fi
if [[ ! -f "$SHELL_DLL" ]]; then
    fail_early "build" "expected binary not found: $SHELL_DLL"
fi

# -- 2. Start backend with MockProvider on isolated runtime dirs ---------------------
echo "== starting backend (pid tracked)"
(
    cd "$REPO_ROOT/src/Eva.Backend/bin/Debug/net10.0" &&
    EVA_CONFIG_DIR="$RUNTIME_DIR/config" \
    EVA_DATA_DIR="$RUNTIME_DIR/data" \
    EVA_VAULT_DIR="$RUNTIME_DIR/vault" \
    EVA_PORT="$PORT" \
    exec dotnet "$BACKEND_DLL"
) > "$RUNTIME_DIR/app.log" 2>&1 &
BACKEND_PID=$!
echo "$BACKEND_PID" > "$RUNTIME_DIR/backend.pid"

# -- 3. Start the Avalonia shell (widget) — it polls the backend for state -----------
# Started now (before the API/screenshot checks) so it has maximum time to map its
# window and land its first /api/state poll before we capture it.
echo "== starting shell/widget (pid tracked)"
(
    cd "$REPO_ROOT/src/Eva.Shell/bin/Debug/net10.0" &&
    EVA_CONFIG_DIR="$RUNTIME_DIR/config" \
    EVA_DATA_DIR="$RUNTIME_DIR/data" \
    EVA_VAULT_DIR="$RUNTIME_DIR/vault" \
    EVA_PORT="$PORT" \
    exec dotnet "$SHELL_DLL"
) > "$RUNTIME_DIR/shell.log" 2>&1 &
SHELL_PID=$!
echo "$SHELL_PID" > "$RUNTIME_DIR/shell.pid"

# -- 4. Wait for backend health ------------------------------------------------------
echo "== waiting for $BASE_URL/api/health"
health_ok="false"
for _ in $(seq 1 60); do
    if curl -sf "$BASE_URL/api/health" > "$RUNTIME_DIR/health.json" 2>/dev/null; then
        health_ok="true"
        break
    fi
    sleep 0.5
done

if [[ "$health_ok" != "true" ]]; then
    tail -30 "$RUNTIME_DIR/app.log" >&2
    fail_early "health" "backend did not become healthy within 30s (see runtime/app.log)"
fi

# Vault must own its git repo (regression guard: a vault inside a parent worktree
# must never commit into the parent — see GitVaultClient.IsRepositoryAsync).
# The startup reconciliation runs in a background task — give it a moment.
vault_repo_ok="false"
for _ in $(seq 1 20); do
    if [[ -d "$RUNTIME_DIR/vault/.git" ]]; then
        vault_repo_ok="true"
        break
    fi
    sleep 0.5
done
if [[ "$vault_repo_ok" == "true" ]]; then
    add_check "vault-own-repo" "true" "vault directory owns its .git"
else
    add_check "vault-own-repo" "false" "vault directory has no own .git (would commit into a parent repo!)"
fi

# -- 5. API checks --------------------------------------------------------------------
status=$(python3 -c 'import json;print(json.load(open("'"$RUNTIME_DIR"'/health.json"))["status"])' 2>/dev/null || echo "?")
if [[ "$status" == "ok" ]]; then
    add_check "health" "true" "GET /api/health → status=ok"
else
    add_check "health" "false" "GET /api/health → unexpected status '$status'"
fi

curl -sf "$BASE_URL/api/state" > "$RUNTIME_DIR/state.json" 2>/dev/null || true
state_result=$(python3 - "$RUNTIME_DIR/state.json" <<'PY'
import json, sys
try:
    s = json.load(open(sys.argv[1], encoding="utf-8"))
except Exception as e:
    print(f"state-unreadable:{e}"); raise SystemExit
values = {c["id"]: c["value"] for c in s.get("counters", [])}
expected = {"mail": 3, "teams": 7, "jira_new": 2, "roadmap_ready": 4}
problems = [f"{k}={values.get(k)}!={v}" for k, v in expected.items() if values.get(k) != v]
if len(s.get("templates", [])) != 8:
    problems.append(f"templates={len(s.get('templates', []))}!=8")
rec = s.get("Recording", s.get("recording", {}))
if rec.get("screenRecording", rec.get("ScreenRecording", True)) or \
   rec.get("audioRecording", rec.get("AudioRecording", True)):
    problems.append("recording-not-off")
print("ok" if not problems else ";".join(problems))
PY
)
if [[ "$state_result" == "ok" ]]; then
    add_check "state" "true" "GET /api/state → counters 3/7/2/4, 8 templates, recording off"
else
    add_check "state" "false" "GET /api/state → $state_result"
fi

# Template CRUD (create → delete)
created=$(curl -sf -X POST "$BASE_URL/api/templates" -H 'Content-Type: application/json' \
    -d '{"name":"QA harness temp","body":"temp {text}"}')
created_id=$(python3 -c 'import json,sys;print(json.load(sys.stdin).get("id",""))' <<< "$created" 2>/dev/null || echo "")
if [[ -n "$created_id" ]]; then
    del_code=$(curl -s -o /dev/null -w "%{http_code}" -X DELETE "$BASE_URL/api/templates/$created_id")
    if [[ "$del_code" == "204" ]]; then
        add_check "templates-crud" "true" "POST /api/templates → 201, DELETE → 204"
    else
        add_check "templates-crud" "false" "DELETE returned $del_code"
    fi
else
    add_check "templates-crud" "false" "POST /api/templates failed"
fi

# SSE stream: initial 'connected' frame must arrive
sse_out=$(curl -sN --max-time 3 "$BASE_URL/api/events" 2>/dev/null | head -c 300 || true)
if grep -q "connected" <<< "$sse_out"; then
    add_check "sse-events" "true" "GET /api/events → connected frame received"
else
    add_check "sse-events" "false" "GET /api/events → no connected frame (got: ${sse_out:0:80})"
fi

# Cross-origin guard (§9): foreign Origin must be rejected
origin_code=$(curl -s -o /dev/null -w "%{http_code}" -H "Origin: http://evil.example" "$BASE_URL/api/state")
if [[ "$origin_code" == "403" ]]; then
    add_check "cross-origin-guard" "true" "Origin: http://evil.example → 403"
else
    add_check "cross-origin-guard" "false" "expected 403, got $origin_code"
fi

# -- 6. Shell process up --------------------------------------------------------------
echo "== checking shell process"
shell_alive="false"
for _ in $(seq 1 20); do
    if kill -0 "$SHELL_PID" 2>/dev/null; then
        shell_alive="true"
        break
    fi
    sleep 0.5
done
if [[ "$shell_alive" == "true" ]]; then
    add_check "shell-process-up" "true" "Eva.Shell process alive (pid $SHELL_PID)"
else
    tail -30 "$RUNTIME_DIR/shell.log" >&2
    add_check "shell-process-up" "false" "Eva.Shell process not alive within 10s (see runtime/shell.log)"
fi

# -- 7. Blazor UI screenshot (maximized view) -----------------------------------------
echo "== screenshotting $BASE_URL/"
if node "$REPO_ROOT/qa/run.mjs" "$OUT_DIR" "$PORT" > "$RUNTIME_DIR/screenshot.log" 2>&1; then
    add_check "blazor-screenshot" "true" "screenshot of $BASE_URL/ captured"
else
    tail -10 "$RUNTIME_DIR/screenshot.log" >&2
    add_check "blazor-screenshot" "false" "playwright screenshot failed (see runtime/screenshot.log)"
fi

# -- 8. Widget window + screenshot (native Avalonia widget via X11/spectacle) ---------
# The working capture pattern on this NVIDIA/KWin box (XGetImage/xwd broken, no
# xdotool/scrot): find the window by _NET_WM_PID, focus it with Xlib (raise + input
# focus, no focus-stealing of pre-existing windows), grab the ACTIVE window with
# `spectacle -b -n -a -e` (background, no-notify, active-window, no-decoration).
# See spike/tools/capture-all.sh + spike/REPORT.md.
echo "== locating widget window (pid $SHELL_PID)"
WIDGET_INFO=""
if [[ "$shell_alive" == "true" ]] && [[ -n "$DISPLAY" ]]; then
    WIDGET_INFO=$("$VENV_PY" "$REPO_ROOT/qa/find-widget.py" "$SHELL_PID" "Eva" 2>>"$RUNTIME_DIR/shell.log" || true)
fi

if [[ -z "$WIDGET_INFO" ]]; then
    add_check "widget-window-visible" "false" "no widget window found for shell pid (see runtime/shell.log)"
    add_check "widget-screenshot" "false" "widget screenshot skipped — no window"
else
    read -r WID WW HH MAPSTATE <<< "$WIDGET_INFO"
    if [[ "$MAPSTATE" == "IsViewable" ]] && [[ "$WW" -gt 0 ]] && [[ "$HH" -gt 0 ]]; then
        add_check "widget-window-visible" "true" "widget window $WID viewable ${WW}x${HH}"

        # Focus (raise + input focus) so spectacle -a grabs the widget, then capture.
        "$VENV_PY" - "$WID" <<'PY' >> "$RUNTIME_DIR/shell.log" 2>&1 || true
import sys, time
from Xlib import display, X
d = display.Display()
w = d.create_resource_object('window', int(sys.argv[1], 16))
w.raise_window()
w.set_input_focus(X.InputFocus, X.CurrentTime)
d.sync()
time.sleep(1.2)   # let the WM settle before the active-window grab
PY
        rm -f "$WIDGET_SHOT"
        if spectacle -b -n -a -e -o "$WIDGET_SHOT" >> "$RUNTIME_DIR/shell.log" 2>&1 && [[ -s "$WIDGET_SHOT" ]]; then
            dims=$(python3 -c "from PIL import Image;im=Image.open('$WIDGET_SHOT');print(f'{im.width}x{im.height}')" 2>/dev/null || echo "?")
            add_check "widget-screenshot" "true" "widget captured ($dims) → qa/out/$LABEL/widget-screenshot.png"
        else
            tail -10 "$RUNTIME_DIR/shell.log" >&2
            add_check "widget-screenshot" "false" "spectacle capture failed or produced no file (see runtime/shell.log)"
        fi
    else
        add_check "widget-window-visible" "false" "widget window $WID not viewable (map-state=$MAPSTATE, ${WW}x${HH})"
        add_check "widget-screenshot" "false" "widget screenshot skipped — window not viewable"
    fi
fi

# -- 9. Report + exit code --------------------------------------------------------------
write_report
if python3 -c 'import json,sys; sys.exit(0 if all(c["pass"] for c in json.load(open(sys.argv[1]))["checks"]) else 1)' "$REPORT"; then
    echo "== QA PASS — report: qa/out/$LABEL/report.json"
    exit 0
else
    echo "== QA FAIL — report: qa/out/$LABEL/report.json" >&2
    exit 1
fi
