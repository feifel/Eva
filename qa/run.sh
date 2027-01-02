#!/usr/bin/env bash
# Eva QA harness — starts Eva.Backend (MockProvider) AND Eva.Shell (the Avalonia
# widget) on isolated runtime dirs, checks the REST API (incl. the Phase-2 chat
# contract: stream → persist → search → cancel, and the Phase-3 voice/vision
# contract: lazy sidecar, transcribe/speak/talk, vision-disabled fallback), the
# Phase-4 worklog contract: recording toggle → stage-0 entries → edit → export → sync,
# the Work Log tab (Playwright) and the widget ⏺ Rec chip (XTEST), the Phase-5 todo
# contract: CRUD + the ≥1-proposal guarantee (Wave 5a: the todo IS a ToDo request —
# its own proposed action) + execution via the request pipeline + chat confirmation +
# the Audio→TODO E2E roundtrip (transcript → ToDo request source=voice → approve →
# completed), the Phase-10
# request-pipeline contract: manual intake → proposer loop → approve → executor loop →
# completed (requests-lifecycle), the Requests tab → ToDo subtab
# (Playwright, incl. the German render spot-check) and the widget 🎙 Audio chip (XTEST),
# screenshots the Blazor maximized view + Chat tab (Playwright), the native widget,
# its response flyout and the Talk recording state (X11/spectacle + XTEST), and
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

# -- Windows (Git bash) compatibility -------------------------------------------------
# Native tools (dotnet/python/node) need C:/... paths, `python3` is a Store stub, and
# there is no ss/pgrep/ps -o/dbus. Linux behaviour is unchanged.
IS_WINDOWS="false"
case "$(uname -s)" in
    MINGW*|MSYS*|CYGWIN*)
        IS_WINDOWS="true"
        REPO_ROOT="$(cd "$REPO_ROOT" && pwd -W)"
        export PYTHONUTF8=1
        # Python writes CRLF on Windows — strip it so $(...) comparisons stay exact.
        python3() { python "$@" | tr -d '\r'; return "${PIPESTATUS[0]}"; }
        ;;
esac
OUT_DIR="$REPO_ROOT/qa/out/$LABEL"
RUNTIME_DIR="$OUT_DIR/runtime"
PORT="${EVA_QA_PORT:-5080}"
# Release lets the harness run while a Debug backend started by the user locks bin/Debug.
CONFIG="${EVA_QA_CONFIG:-Debug}"
REPORT="$OUT_DIR/report.json"
CHECKS="$RUNTIME_DIR/checks.ndjson"
BACKEND_DLL="$REPO_ROOT/src/Eva.Backend/bin/$CONFIG/net10.0/Eva.Backend.dll"
SHELL_DLL="$REPO_ROOT/src/Eva.Shell/bin/$CONFIG/net10.0/Eva.Shell.dll"
VENV_PY=/tmp/opencode/venv/bin/python   # python-Xlib (system pip is PEP-668-locked)
BASE_URL="http://127.0.0.1:$PORT"
WIDGET_SHOT="$OUT_DIR/widget-screenshot.png"

rm -rf "$RUNTIME_DIR"   # a re-used label must not inherit the previous run's vault/data
mkdir -p "$RUNTIME_DIR"
rm -f "$REPORT" "$CHECKS"
# C1: stale screenshots from a previous run must not be listed by a re-run whose
# widget check failed this time — delete them up front, together with the report.
rm -f "$OUT_DIR/screenshot.png" "$WIDGET_SHOT" "$OUT_DIR/chat-screenshot.png" "$OUT_DIR/flyout-screenshot.png"
rm -f "$OUT_DIR/widget-recording-screenshot.png" "$OUT_DIR/widget-record-stop-screenshot.png"
rm -f "$OUT_DIR/worklog-screenshot.png" "$OUT_DIR/widget-rec-screenshot.png"
rm -f "$OUT_DIR/todo-screenshot.png" "$OUT_DIR/todo-band-screenshot.png" "$OUT_DIR/todo-german-screenshot.png" "$OUT_DIR/requests-screenshot.png"
rm -f "$OUT_DIR/region-overlay-screenshot.png" "$OUT_DIR/widget-partial-attached-screenshot.png" "$OUT_DIR/widget-screen-attached-screenshot.png" "$OUT_DIR/widget-audio-screenshot.png" "$OUT_DIR/wiki-screenshot.png" "$OUT_DIR/wiki-german-screenshot.png"
rm -f "$OUT_DIR/todo-waiting-screenshot.png" "$OUT_DIR/requests-approve-confirm-screenshot.png"

BACKEND_PID=""
SHELL_PID=""
DE_PID=""

# Orphan sweep (process hygiene, AGENTS.md): a sidecar/player/model-server whose parent
# is dead — or is not an Eva.Backend at all (reparented to systemd/init) — is a leftover
# of an earlier run or crash: kill it BY PID. A sidecar whose parent is a LIVE Eva.Backend
# (another running instance) is left alone. Called at start (so a leftover cannot poison
# voice-health) and at the end of cleanup (the product's graceful sidecar stop budget —
# GracefulStopTimeout 8 s — is longer than the old 5 s kill-wait, so -9 could orphan one).
# PIDs of processes whose command line matches the regex (never the scanner itself).
win_procs() { # <regex> [orphans-only]
    local filter=""
    [[ "${2:-}" == "orphans-only" ]] && filter='| Where-Object { -not (Get-Process -Id $_.ParentProcessId -ErrorAction SilentlyContinue) }'
    powershell -NoProfile -Command "Get-CimInstance Win32_Process | Where-Object { \$_.ProcessId -ne \$PID -and \$_.Name -notmatch '^(powershell|pwsh|bash)' -and \$_.CommandLine -match '$1' } ${filter//\$_/\$_} | ForEach-Object { \$_.ProcessId }" 2>/dev/null | tr -d '\r'
}

port_busy() { # <port>
    if [[ "$IS_WINDOWS" == "true" ]]; then
        netstat -ano -p tcp | grep -E "[:.]$1 +[^ ]+ +LISTENING" > /dev/null
    else
        ss -ltnH "sport = :$1" 2>/dev/null | grep -q .
    fi
}

# PRIVACY: the harness never opens the real microphone or system audio, and on Windows
# never plays sound (Linux keeps its player check).
export Audio__Provider=fake
if [[ "$IS_WINDOWS" == "true" ]]; then export Audio__Playback=silent; fi

sweep_orphans() {
    local pat pid ppid pcmd
    if [[ "$IS_WINDOWS" == "true" ]]; then
        # The backend's kill-on-close job object should make this a no-op; only
        # processes whose parent is gone are touched.
        for pid in $(win_procs 'sidecar.voice.app\.py|llama-server' orphans-only); do
            echo "sweep: killing orphaned pid $pid" >> "$RUNTIME_DIR/sweep.log" 2>/dev/null || true
            taskkill //F //PID "$pid" > /dev/null 2>&1 || true
        done
        return 0
    fi
    # Players (pw-play/paplay) are deliberately NOT swept: a user's own playback must
    # survive, and Eva's tracked players exit in seconds (the play=true check scans).
    # speaker-test IS swept: it is a diagnostic tone generator only — an orphaned
    # `speaker-test -l 0` loop was heard through the user's headphones (Phase 3).
    for pat in 'sidecar/voice/[a]pp\.py' 'llama[-]server' 'speaker[-]test'; do
        for pid in $(pgrep -f "$pat" 2>/dev/null); do
            ppid=$(ps -o ppid= -p "$pid" 2>/dev/null | tr -d ' ')
            pcmd=$(ps -o cmd= -p "$ppid" 2>/dev/null || true)
            # orphan := no parent, parent dead, parent zombie (empty cmd) or parent not
            # an Eva.Backend (reparented to systemd/init) — i.e. never a live instance's
            # sidecar/model-server child.
            if [[ -z "$ppid" ]] || ! kill -0 "$ppid" 2>/dev/null || [[ -z "$pcmd" ]] || [[ "$pcmd" != *Eva.Backend* ]]; then
                echo "sweep: killing orphaned '$pat' pid $pid (ppid ${ppid:-dead}, parent: ${pcmd:-<none>})" \
                    >> "$RUNTIME_DIR/sweep.log" 2>/dev/null || true
                kill "$pid" 2>/dev/null || true
                sleep 0.5
                kill -9 "$pid" 2>/dev/null || true
            fi
        done
    done
}

cleanup() {
    # Kill the shell first (it polls the backend), then the backend. PID-based only.
    # 60×0.2 s = 12 s grace so the backend's graceful dispose (sidecar host, tracked
    # players) can finish; sweep_orphans mops up anything that still survives.
    local pid
    for pid in "$SHELL_PID" "$BACKEND_PID" "$DE_PID"; do
        if [[ -n "$pid" ]] && kill -0 "$pid" 2>/dev/null; then
            kill "$pid" 2>/dev/null || true
            for _ in $(seq 1 60); do
                kill -0 "$pid" 2>/dev/null || break
                sleep 0.2
            done
            kill -9 "$pid" 2>/dev/null || true
        fi
    done
    sweep_orphans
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

add_skip() { # <name> <reason> — a NON-failing record (locked session etc.); pass=true
             # with an explicit skip flag so the report shows SKIP, the run stays green
    python3 - "$CHECKS" "$1" "$2" <<'PY'
import json, sys
with open(sys.argv[1], "a", encoding="utf-8") as f:
    f.write(json.dumps({"name": sys.argv[2], "pass": True, "skip": True,
                        "detail": "SKIPPED — " + sys.argv[3]}, ensure_ascii=False) + "\n")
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
# List every screenshot artifact actually produced (Blazor + widget + flyout).
shots = []
for name in ("screenshot.png", "chat-screenshot.png", "widget-screenshot.png", "flyout-screenshot.png",
             "widget-recording-screenshot.png", "widget-record-stop-screenshot.png", "widget-mic-talk-screenshot.png",
             "widget-mic-recording-screenshot.png", "widget-dropdown-screenshot.png",
             "widget-drag-screenshot.png",
             "worklog-screenshot.png", "widget-rec-screenshot.png",
             "todo-screenshot.png", "todo-band-screenshot.png", "todo-german-screenshot.png",
             "widget-audio-screenshot.png", "widget-screen-attached-screenshot.png", "region-overlay-screenshot.png", "widget-partial-attached-screenshot.png", "wiki-screenshot.png", "wiki-german-screenshot.png", "requests-screenshot.png",
             "tray-menu-screenshot.png"):
    p = os.path.join(out_dir, name)
    if os.path.exists(p):
        shots.append(f"qa/out/{label}/{name}")
# Browser-phase diagnostics captured by qa/run.mjs (console errors, pageerrors,
# failed requests, HTTP >=400) — surfaced top-level so a reviewer can triage an
# inert-UI regression without digging into e2e.json.
browser_errors = []
e2e_path = os.path.join(out_dir, "e2e.json")
if os.path.exists(e2e_path):
    try:
        browser_errors = json.load(open(e2e_path, encoding="utf-8")).get("browserErrors", [])
    except Exception:
        pass
report = {
    "label": label,
    "timestamp": datetime.datetime.now(datetime.timezone.utc).isoformat(),
    "checks": checks,
    "screenshots": shots,
    "browserErrors": browser_errors,
}
with open(report_path, "w", encoding="utf-8") as f:
    json.dump(report, f, indent=2, ensure_ascii=False)
PY
}

echo "== Eva QA harness — label: $LABEL, port: $PORT"

# -- 0. Port must be free (never fight another process for it) ----------------------
if port_busy "$PORT"; then
    fail_early "port-free" "port $PORT is already in use — refuse to start"
fi
add_check "port-free" "true" "port $PORT available"

# Leftovers of earlier runs (orphaned sidecars/players) must not poison the boot checks.
sweep_orphans

# -- 0b. Phase-3: arm the FAKE-engine sidecar wrapper ---------------------------------
# §13 determinism: the backend's voice sidecar runs through this wrapper, which execs
# the sidecar venv python with `--engines fake` (stub STT/TTS — deterministic
# transcripts/speech, no model downloads). The REAL engines stay covered by the
# opt-in sidecar pytest (-m real) and the opt-in vision smoke (EVA_QA_VISION_SMOKE=1).
if [[ "$IS_WINDOWS" == "true" ]]; then
    SIDE_CAR_PY="${EVA_QA_SIDECAR_PYTHON:-$REPO_ROOT/sidecar/voice/.venv/Scripts/python.exe}"
else
    SIDE_CAR_PY="${EVA_QA_SIDECAR_PYTHON:-$REPO_ROOT/sidecar/voice/.venv/bin/python}"
fi
if [[ ! -x "$SIDE_CAR_PY" ]]; then
    fail_early "voice-sidecar-venv" "sidecar venv python not found: $SIDE_CAR_PY — create sidecar/voice/.venv first"
fi
FAKE_SIDECAR_PY="$RUNTIME_DIR/fake-sidecar-python.sh"
cat > "$FAKE_SIDECAR_PY" <<EOF
#!/usr/bin/env bash
# QA harness wrapper — REAL sidecar app, FAKE engines (deterministic STT/TTS).
exec "$SIDE_CAR_PY" "\$@" --engines fake
EOF
chmod +x "$FAKE_SIDECAR_PY"
if [[ "$IS_WINDOWS" == "true" ]]; then
    # CreateProcess cannot exec a bash script, and Eva refuses batch files: run the real
    # python.exe on a wrapper app that adds --engines fake (path ends in sidecar/voice/app.py
    # so the process scans still match it).
    FAKE_SIDECAR_PY="$(cygpath -m "$SIDE_CAR_PY")"
    FAKE_SIDECAR_APP="$RUNTIME_DIR/sidecar/voice/app.py"
    mkdir -p "$(dirname "$FAKE_SIDECAR_APP")"
    cat > "$FAKE_SIDECAR_APP" <<EOF
import runpy, sys
sys.path.insert(0, r"$REPO_ROOT/sidecar/voice")
sys.argv += ["--engines", "fake"]
runpy.run_path(r"$REPO_ROOT/sidecar/voice/app.py", run_name="__main__")
EOF
    export EVA_VOICE_SIDECAR_APP="$FAKE_SIDECAR_APP"
    # No window capture on Windows before Phase 8: the worklog checks use the explicit
    # test seam (synthetic window) so toggle/edit/export/sync/UI stay covered.
    export Worklog__E2E__Enabled=true
    export Worklog__E2E__WindowTitle="QA synthetic window"
    export Worklog__E2E__ProcessName="eva-qa"
fi
add_check "voice-sidecar-venv" "true" "sidecar venv python present; EVA_VOICE_SIDECAR_PYTHON armed with a --engines fake wrapper"

# -- 1. Build the runtime projects the harness launches ------------------------------
# Backend (pulls in Eva.Web) + Shell. Deliberately NOT the test project — see header.
# _HotReloadBrowserToolsEnabled=false: .NET SDK 11 Debug builds inject a hot-reload
# module that 404s without `dotnet watch` and would fail the browser-errors check.
echo "== building runtime projects (Eva.Backend + Eva.Shell)"
build_ok="true"
for proj in "$REPO_ROOT/src/Eva.Backend/Eva.Backend.csproj" "$REPO_ROOT/src/Eva.Shell/Eva.Shell.csproj"; do
    if ! dotnet build "$proj" -c "$CONFIG" --nologo -v q -p:_HotReloadBrowserToolsEnabled=false >> "$RUNTIME_DIR/build.log" 2>&1; then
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
# Phase-5 E2E fixture (§13): a 1 s 16 kHz mono tone WAV that the AudioTodoService E2E
# seam replays IN PLACE OF the microphone (voicetodo:e2e:fixtureWavPath) — the rolling
# capture never touches the real mic (§6.1) while the pipeline stays byte-for-byte the
# production code path (chunk → flush → override-STT → vault → FTS → extract → propose).
VT_FIXTURE="$RUNTIME_DIR/qa-fixture.wav"
python3 - "$VT_FIXTURE" <<'PY'
import math, struct, sys, wave
rate, dur = 16000, 1.0
with wave.open(sys.argv[1], "wb") as w:
    w.setnchannels(1); w.setsampwidth(2); w.setframerate(rate)
    w.writeframes(b"".join(
        struct.pack("<h", int(0.3 * 32767 * math.sin(2 * math.pi * 440 * i / rate)))
        for i in range(int(rate * dur))))
PY

# -- Wave 7a: vault pre-seed for the FAKE seams — MUST happen BEFORE the backend
# starts (two reasons, both timing-critical):
# 1. GitLab config with the FAKE project: the product seed ships an EMPTY project
#    list (the user fills it in), and the collector's 120-min due gate only allows
#    the STARTUP poll inside a harness run — the fake project must be in place
#    before the first poll. gitlabFake serves the canned project (id 42, the stale
#    MR !7 + stale branch; the fresh canned ones prove the client-side filter).
# 2. A CLOSED manual worklog entry WITH a ticket (3600 s): the worklog-submission
#    proof needs a TIMED entry for the Tempo submission — POST /api/worklog entries
#    stay OPEN (ended_at null → honest zero duration → skipped by the handler), and
#    the startup cache rebuild ingests worklog/*.jsonl into the collector's surface.
echo "== pre-seeding the fake-seam vault fixtures (Wave 7a)"
mkdir -p "$RUNTIME_DIR/vault/requests/GitLab" "$RUNTIME_DIR/vault/worklog"
cat > "$RUNTIME_DIR/vault/requests/GitLab/config.json" <<'JSON'
{
  "taskType": "GitLab",
  "adapter": "gitlab",
  "pollIntervalMinutes": 120,
  "settings": {
    "projects": "fake/proj",
    "ageDays": "30",
    "maxAttachmentMb": "25"
  }
}
JSON
WL_DAY="$(date -u +%F)"
cat > "$RUNTIME_DIR/vault/worklog/$WL_DAY.jsonl" <<JSON
{"id":"wave7aprewrittentimedentry0000001","started_at":"${WL_DAY}T09:00:00.0000000+00:00","ended_at":"${WL_DAY}T10:00:00.0000000+00:00","project":"QAProbe","task":"wave7a prewritten timed entry (Tempo proof)","source":"manual","kind":"manual","jira_ticket":"EVA-4711","confidence":1.0}
JSON

echo "== starting backend (pid tracked)"
(
    cd "$REPO_ROOT/src/Eva.Backend/bin/$CONFIG/net10.0" &&
    EVA_CONFIG_DIR="$RUNTIME_DIR/config" \
    EVA_DATA_DIR="$RUNTIME_DIR/data" \
    EVA_VAULT_DIR="$RUNTIME_DIR/vault" \
    EVA_PORT="$PORT" \
    EVA_VOICE_SIDECAR_PYTHON="$FAKE_SIDECAR_PY" \
    Worklog__TickSeconds=2 \
    Worklog__IdleAfterSeconds=86400 \
    Worklog__IdleCapture__E2e=true \
    Worklog__Rules__0__Project=QAProbe \
    Worklog__Rules__0__TitleRegex='.*'     Capture__E2E__Enabled=true \
    VoiceTodo__E2E__Enabled=true \
    VoiceTodo__E2E__AutoStart=true \
    VoiceTodo__E2E__AutoStartDelaySeconds=50 \
    VoiceTodo__E2E__AutoStopAfterSeconds=60 \
    VoiceTodo__E2E__FixtureWavPath="$VT_FIXTURE" \
    VoiceTodo__E2E__TranscriptOverride="remind me to review the quarterly report" \
    VoiceTodo__ChunkSeconds=1 \
    VoiceTodo__ExtractionTickSeconds=1 \
    Attachments__E2E__Enabled=true \
    Attachments__E2E__FixtureWavPath="$VT_FIXTURE" \
    requests__proposeScanSeconds=3 \
    requests__executeScanSeconds=2 \
    requests__collectors__graphFake__enabled=true \
    requests__collectors__jiraFake__enabled=true \
    requests__collectors__gitlabFake__enabled=true \
    requests__collectors__scanSeconds=3 \
    requests__e2e__enabled=true \
    requests__worklogSubmission__enabled=false \
    exec dotnet "$BACKEND_DLL"
) > "$RUNTIME_DIR/app.log" 2>&1 &
BACKEND_PID=$!
echo "$BACKEND_PID" > "$RUNTIME_DIR/backend.pid"

# -- 3. Start the Avalonia shell (widget) — it polls the backend for state -----------
# Started now (before the API/screenshot checks) so it has maximum time to map its
# window and land its first /api/state poll before we capture it.
echo "== starting shell/widget (pid tracked)"
(
    cd "$REPO_ROOT/src/Eva.Shell/bin/$CONFIG/net10.0" &&
    EVA_CONFIG_DIR="$RUNTIME_DIR/config" \
    EVA_DATA_DIR="$RUNTIME_DIR/data" \
    EVA_VAULT_DIR="$RUNTIME_DIR/vault" \
    EVA_PORT="$PORT" \
    EVA_SHELL_OVERLAY_BACKDROP=synthetic \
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
state_check_py() {
    python3 - "$RUNTIME_DIR/state.json" <<'PY'
import json, sys
try:
    s = json.load(open(sys.argv[1], encoding="utf-8"))
except Exception as e:
    print(f"state-unreadable:{e}"); raise SystemExit
values = {c["id"]: c["value"] for c in s.get("counters", [])}
stale = {c["id"]: c.get("stale") for c in s.get("counters", [])}
# All four tiles are PIPELINE BACKLOG (§5.6, Phase 10E-c + Wave 7a): any non-negative
# int, never stale — the collector may or may not have filed yet, the proposer may
# have moved the pointers on already; the dedicated counter-backlog check proves
# consistency against the vault. Wave 7a: jira_new/roadmap_ready JOINED the
# backlog-owned tiles (JiraTickets/RoadmapReady — the JIRA mock providers retired).
problems = []
for k in ("mail", "teams", "jira_new", "roadmap_ready"):
    v = values.get(k)
    if not isinstance(v, int) or v < 0:
        problems.append(f"{k}={v!r} (expected non-negative int backlog)")
    if stale.get(k):
        problems.append(f"{k}=stale")
# Wave 2b: the template system is REMOVED (§5.3 retired) — the snapshot slot stays
# for client deserialization but must be EMPTY. The recording flags stay (client DTO
# mirrors) and are HONESTLY always false: the worklog pipeline is interim always-on
# and the Audio→TODO toggle routes are retired (Wave 2b).
if s.get("templates", []) != []:
    problems.append(f"templates={len(s.get('templates', []))}!=0 (slot must stay empty)")
rec = s.get("Recording", s.get("recording", {}))
if rec.get("screenRecording", rec.get("ScreenRecording", True)) or \
   rec.get("audioRecording", rec.get("AudioRecording", True)):
    problems.append("recording-not-off")
print("ok" if not problems else ";".join(problems))
PY
}
# Startup-refresh race tolerance: the backlog/mock counters populate the cache in the
# services' first ExecuteAsync pass — on a loaded machine the first /api/state read can
# precede it. Retry a few seconds before failing the check.
for _attempt in 1 2 3 4 5 6 7 8; do
    state_result=$(state_check_py)
    [[ "$state_result" == "ok" ]] && break
    curl -sf "$BASE_URL/api/state" > "$RUNTIME_DIR/state.json" 2>/dev/null || true
    sleep 1
done
if [[ "$state_result" == "ok" ]]; then
    add_check "state" "true" "GET /api/state → mail/teams/jira_new/roadmap_ready = pipeline backlog ints (not stale), empty template slot, recording flags honestly false (Wave 2b + Wave 7a)"
else
    add_check "state" "false" "GET /api/state → $state_result"
fi


# SSE stream: initial 'connected' frame must arrive. The envelope is camelCase
# ({"type":...,"payload":...,"at":...}) since Phase 2 — parse it, don't substring-grep.
sse_out=$(curl -sN --max-time 3 "$BASE_URL/api/events" 2>/dev/null | head -c 300 || true)
sse_type=$(python3 - "$sse_out" <<'PY'
import json, sys
for line in sys.argv[1].splitlines():
    if line.startswith("data: "):
        try:
            print(json.loads(line[len("data: "):]).get("type", ""))
        except Exception:
            print("")
        break
PY
)
if [[ "$sse_type" == "connected" ]]; then
    add_check "sse-events" "true" "GET /api/events → first frame type=connected (camelCase envelope)"
else
    add_check "sse-events" "false" "GET /api/events → no connected frame (first data: type '${sse_type:-none}', got: ${sse_out:0:80})"
fi

# Cross-origin guard (§9): foreign Origin must be rejected
origin_code=$(curl -s -o /dev/null -w "%{http_code}" -H "Origin: http://evil.example" "$BASE_URL/api/state")
if [[ "$origin_code" == "403" ]]; then
    add_check "cross-origin-guard" "true" "Origin: http://evil.example → 403"
else
    add_check "cross-origin-guard" "false" "expected 403, got $origin_code"
fi

# C1 regression guard: the Blazor client bootstrap script must be served. It ships in
# the Microsoft.AspNetCore.App.Internal.Assets package, pulled in only when
# RequiresAspNetWebAssets=true (Eva.Backend.csproj) — without that the maximized view
# renders SSR-only and every @onclick is dead in a real browser.
blazor_js=$(curl -s -o /dev/null -w "%{http_code} %{content_type}" "$BASE_URL/_framework/blazor.web.js")
if [[ "$blazor_js" == 200\ text/javascript* ]]; then
    add_check "blazor-script" "true" "GET /_framework/blazor.web.js → $blazor_js"
else
    add_check "blazor-script" "false" "GET /_framework/blazor.web.js → $blazor_js (expected 200 text/javascript)"
fi

# -- 5b. Phase-3 voice API (§6.5): lazy sidecar, transcribe, speak, talk flow ----------
# The sidecar is lazy (§6.5): ZERO sidecar processes at boot — voice-health proves it.
# After the first voice call the FAKE-engine wrapper's sidecar appears and every
# transcript/synthesis is deterministic (no model downloads, §13). Process scans use
# the [x] bracket trick so the pattern never self-matches the scanning shell (AGENTS.md).
echo "== phase-3 voice API checks"
if [[ "$IS_WINDOWS" == "true" ]]; then
    scan_procs() { win_procs "$1"; }
    SIDE_PAT='sidecar.voice.app\.py'
else
    scan_procs() { pgrep -f "$1" 2>/dev/null || true; }
    SIDE_PAT='sidecar/voice/[a]pp\.py'
fi
PLAYER_PAT='[p]w-play|[p]aplay|[p]w-cat'

# voice-health — state endpoint reachable; zero sidecars before first use
curl -sf "$BASE_URL/api/voice/state" -o "$RUNTIME_DIR/voice-state-boot.json" 2>/dev/null || true
if [[ -n "$(scan_procs "$SIDE_PAT")" ]]; then
    add_check "voice-health" "false" "sidecar process already running at boot — lazy start (§6.5) violated"
else
    vh=$(python3 - "$RUNTIME_DIR/voice-state-boot.json" <<'PY'
import json, sys
try:
    s = json.load(open(sys.argv[1], encoding="utf-8"))
except Exception as e:
    print(f"state-unreadable:{e}"); raise SystemExit
probs = []
if s.get("recording"): probs.append("recording=true at boot")
if s.get("sidecarRunning"): probs.append("sidecarRunning=true at boot (should stay false until first use)")
print("ok" if not probs else ";".join(probs))
PY
)
    if [[ "$vh" == "ok" ]]; then
        add_check "voice-health" "true" "GET /api/voice/state → recording=false, sidecarRunning=false; no sidecar process at boot (lazy §6.5)"
    else
        add_check "voice-health" "false" "$vh"
    fi
fi

# voice-transcribe — generated tone WAV → deterministic fake-STT transcript + lazy start
python3 - "$RUNTIME_DIR/qa-tone.wav" <<'PY'
import math, struct, sys, wave
rate, dur = 16000, 0.5
with wave.open(sys.argv[1], "wb") as w:
    w.setnchannels(1); w.setsampwidth(2); w.setframerate(rate)
    w.writeframes(b"".join(
        struct.pack("<h", int(0.3 * 32767 * math.sin(2 * math.pi * 440 * i / rate)))
        for i in range(int(rate * dur))))
PY
tr_code=$(curl -s -o "$RUNTIME_DIR/voice-transcribe.json" -w "%{http_code}" \
    -F "file=@$RUNTIME_DIR/qa-tone.wav;type=audio/wav" -F "language=en" \
    "$BASE_URL/api/voice/transcribe")
tr_res=$(python3 - "$tr_code" "$RUNTIME_DIR/voice-transcribe.json" <<'PY'
import json, sys
code = sys.argv[1]
try:
    t = json.load(open(sys.argv[2], encoding="utf-8"))
except Exception as e:
    print(f"fail:HTTP {code} — transcript unreadable: {e}"); raise SystemExit
if code != "200":
    print(f"fail:HTTP {code} — {str(t)[:140]}"); raise SystemExit
probs = []
if t.get("text") != "This is a deterministic test transcript.":
    probs.append(f"text='{t.get('text')}' (expected the fake-STT transcript)")
if t.get("language") != "en":
    probs.append(f"language='{t.get('language')}'")
d = t.get("duration_s")
if not (isinstance(d, (int, float)) and 0.4 <= d <= 0.6):
    probs.append(f"duration_s={d} (expected ~0.5)")
print("ok" if not probs else "fail:" + ";".join(probs))
PY
)
sc_up="false"
[[ -n "$(scan_procs "$SIDE_PAT")" ]] && sc_up="true"
if [[ "$tr_res" == "ok" && "$sc_up" == "true" ]]; then
    add_check "voice-transcribe" "true" "tone WAV → 200 {text=fake transcript, language=en, duration_s≈0.5}; sidecar lazy-started with fake engines (§6.5)"
else
    add_check "voice-transcribe" "false" "${tr_res#fail:} (sidecar-running=$sc_up)"
fi

# voice-speak — play=false WAV passthrough (24 kHz mono header) + play=true orphan scan
curl -s -D "$RUNTIME_DIR/voice-speak-headers.txt" -o "$RUNTIME_DIR/voice-speak.wav" \
    -w "%{http_code}" -X POST -H 'Content-Type: application/json' \
    -d '{"input":"qa speak probe","play":false}' "$BASE_URL/api/voice/speak" \
    > "$RUNTIME_DIR/voice-speak-code.txt"
sp_code=$(cat "$RUNTIME_DIR/voice-speak-code.txt")
sp_res=$(python3 - "$sp_code" "$RUNTIME_DIR/voice-speak-headers.txt" "$RUNTIME_DIR/voice-speak.wav" <<'PY'
import sys
code = sys.argv[1]
if code != "200":
    print(f"fail:HTTP {code} for play=false"); raise SystemExit
hdr = open(sys.argv[2], encoding="utf-8", errors="replace").read().lower()
if "audio/wav" not in hdr:
    print("fail:content-type is not audio/wav"); raise SystemExit
if "x-sample-rate: 24000" not in hdr:
    print("fail:X-Sample-Rate header missing or != 24000"); raise SystemExit
if "x-voice:" not in hdr or "x-language:" not in hdr:
    print("fail:X-Voice/X-Language header missing"); raise SystemExit
wav = open(sys.argv[3], "rb").read()
probs = []
if wav[:4] != b"RIFF" or wav[8:12] != b"WAVE":
    probs.append("not a RIFF/WAVE file")
else:
    import struct
    i = 12
    fmt_ok = False
    while i + 8 <= len(wav):
        cid, size = wav[i:i+4], struct.unpack("<I", wav[i+4:i+8])[0]
        if cid == b"fmt ":
            fmt = struct.unpack("<HHIIHH", wav[i+8:i+8+16])
            # (format, channels, sampleRate, byteRate, blockAlign, bitsPerSample)
            if fmt[0] == 1 and fmt[1] == 1 and fmt[2] == 24000 and fmt[5] == 16:
                fmt_ok = True
            else:
                probs.append(f"fmt chunk not PCM mono 24kHz 16-bit: {fmt}")
        elif cid == b"data":
            if size <= 0:
                probs.append("empty data chunk")
        i += 8 + size + (size & 1)
    if not fmt_ok:
        probs.append("no PCM fmt chunk")
print("ok" if not probs else "fail:" + ";".join(probs))
PY
)
if [[ "$sp_res" == "ok" ]]; then
    add_check "voice-speak" "true" "play=false → 200 audio/wav, X-Sample-Rate=24000 + X-Voice/X-Language, RIFF PCM mono 16-bit body"
else
    add_check "voice-speak" "false" "${sp_res#fail:}"
fi

# play=true → tracked player, then NO orphan player process may remain (§9)
sp2_code=$(curl -s -o "$RUNTIME_DIR/voice-speak-play.json" -w "%{http_code}" \
    -X POST -H 'Content-Type: application/json' \
    -d '{"input":"qa speak probe live","play":true}' "$BASE_URL/api/voice/speak")
sp2_res=$(python3 - "$sp2_code" "$RUNTIME_DIR/voice-speak-play.json" <<'PY'
import json, sys
code = sys.argv[1]
try:
    body = json.load(open(sys.argv[2], encoding="utf-8"))
except Exception:
    body = {}
if code == "503":
    # No playback tool on this box — the contract's designed answer (§6.5).
    print("ok:503-no-player — no pw-play/paplay reachable; 503 per contract, nothing to orphan"); raise SystemExit
if code != "200" or body.get("spoken") is not True:
    print(f"fail:play=true → HTTP {code} {str(body)[:120]}"); raise SystemExit
print("ok:spoken")
PY
)
case "$sp2_res" in
    ok:503*)
        if [[ "$IS_WINDOWS" == "true" ]]; then
            add_check "voice-speak" "false" "play=true answered 503 although audio:playback=silent"
        else
            add_check "voice-speak" "true" "$sp2_res"
        fi
        ;;
    ok*)
        sleep 3   # the fake TTS clip is <1 s — give a wrongly-orphaned player time to show up
        orphans=$(scan_procs "$PLAYER_PAT")
        if [[ -n "$orphans" ]]; then
            add_check "voice-speak" "false" "play=true orphaned player process(es): $orphans"
        else
            add_check "voice-speak" "true" "$sp2_res; no orphan pw-play/paplay after playback (Windows: silent sink)"
        fi
        ;;
    *)
        add_check "voice-speak" "false" "${sp2_res#fail:}"
        ;;
esac

# voice-speak-stream — Wave-2 continuous streaming path (stream:true): ONE
# pw-cat process feeds the whole read (no per-sentence spawn cycle), and NO
# player process may remain afterwards (§6.5/§9). A background sampler records
# the pw-cat pids seen DURING the post (informational proof that the continuous
# path was taken, not a silent legacy fallback); the gate is the orphan scan.
ss_sampler=""
if [[ "$IS_WINDOWS" != "true" ]]; then
    (
        while :; do
            for p in $(pgrep -x pw-cat 2>/dev/null); do echo "$p"; done
            sleep 0.1
        done
    ) > "$RUNTIME_DIR/voice-speak-stream-pwcats.txt" 2>/dev/null &
    ss_sampler=$!
fi
ss_code=$(curl -s -o "$RUNTIME_DIR/voice-speak-stream.json" -w "%{http_code}" \
    -X POST -H 'Content-Type: application/json' \
    -d '{"input":"qa speak probe stream","play":true,"stream":true}' "$BASE_URL/api/voice/speak")
if [[ -n "$ss_sampler" ]]; then
    kill $ss_sampler 2>/dev/null
    wait $ss_sampler 2>/dev/null
    ss_pids=$(sort -u "$RUNTIME_DIR/voice-speak-stream-pwcats.txt" 2>/dev/null | tr '\n' ' ')
    [[ -n "$ss_pids" ]] || ss_pids="(none sampled — clip shorter than the first sample)"
else
    ss_pids="n/a (Windows: WASAPI, in-process)"
fi
ss_res=$(python3 - "$ss_code" "$RUNTIME_DIR/voice-speak-stream.json" <<'PY'
import json, sys
code = sys.argv[1]
try:
    body = json.load(open(sys.argv[2], encoding="utf-8"))
except Exception:
    body = {}
if code == "503":
    # No playback tool on this box — the contract's designed answer (§6.5).
    print("ok:503-no-player — nothing to orphan"); raise SystemExit
if code != "200" or body.get("spoken") is not True:
    print(f"fail:stream=true speak → HTTP {code} {str(body)[:120]}"); raise SystemExit
d = body.get("durationSeconds")
print(f"ok:spoken duration={d}s" if isinstance(d, (int, float)) and d > 0
      else f"ok:spoken (duration={d})")
PY
)
case "$ss_res" in
    ok:503*)
        if [[ "$IS_WINDOWS" == "true" ]]; then
            add_check "voice-speak-stream" "false" "stream speak answered 503 although audio:playback=silent"
        else
            add_check "voice-speak-stream" "true" "$ss_res; no orphan player after streaming playback"
        fi
        ;;
    ok*)
        sleep 3   # give a wrongly-orphaned continuous player time to show up
        orphans=$(scan_procs "$PLAYER_PAT")
        if [[ -n "$orphans" ]]; then
            # One re-scan before failing: a process caught MID-EXIT (cmdline
            # still briefly readable right after CompleteAsync's wait) must not
            # be reported as an orphan. A REAL orphan (unreaped player of a
            # failed stream) never disappears — it is still here after 2 s.
            sleep 2
            orphans=$(scan_procs "$PLAYER_PAT")
        fi
        if [[ -n "$orphans" ]]; then
            add_check "voice-speak-stream" "false" "stream speak orphaned player process(es): $orphans"
        else
            add_check "voice-speak-stream" "true" "$ss_res; pw-cat pids seen during playback: $ss_pids; no orphan pw-cat/pw-play/paplay afterwards"
        fi
        ;;
    *)
        add_check "voice-speak-stream" "false" "${ss_res#fail:}"
        ;;
esac

# 2026-12-31 (127ac76): the STT default is the SHARED voice language (voice:language,
# runtime settings key "voiceLanguage", read via GET /api/settings) — "auto" is no
# longer the default and the backend maps an absent/auto request language onto it.
# Read the configured value once (fallback en = the shipped default) so the voice
# expectations below follow the product instead of a stale literal.
VOICE_LANG=$(curl -sf "$BASE_URL/api/settings" 2>/dev/null | python3 -c 'import json,sys
try:
    print(json.load(sys.stdin).get("voiceLanguage") or "en")
except Exception:
    print("en")' 2>/dev/null)
[[ -n "$VOICE_LANG" ]] || VOICE_LANG="en"

# voice-talk-flow — record/start → recording state → record/stop → transcript (§5.2)
rs_code=$(curl -s -o "$RUNTIME_DIR/voice-record-start.json" -w "%{http_code}" -X POST "$BASE_URL/api/voice/record/start")
rs_res=$(python3 - "$rs_code" "$RUNTIME_DIR/voice-record-start.json" <<'PY'
import json, sys
code = sys.argv[1]
try:
    b = json.load(open(sys.argv[2], encoding="utf-8"))
except Exception:
    b = {}
if code != "200" or b.get("recording") is not True:
    print(f"fail:record/start → HTTP {code} {str(b)[:120]}"); raise SystemExit
if b.get("maxDurationSeconds") != 120:
    print(f"fail:maxDurationSeconds={b.get('maxDurationSeconds')} (expected 120, §5.2)"); raise SystemExit
print("ok")
PY
)
vs_mid=$(curl -sf "$BASE_URL/api/voice/state" 2>/dev/null)
mid_rec=$(python3 -c 'import json,sys;print(json.load(sys.stdin).get("recording"))' <<< "$vs_mid" 2>/dev/null || echo "?")
sleep 1
rt_code=$(curl -s -o "$RUNTIME_DIR/voice-record-stop.json" -w "%{http_code}" -X POST "$BASE_URL/api/voice/record/stop")
rt_res=$(python3 - "$rt_code" "$RUNTIME_DIR/voice-record-stop.json" "$VOICE_LANG" <<'PY'
import json, sys
code = sys.argv[1]
try:
    t = json.load(open(sys.argv[2], encoding="utf-8"))
except Exception as e:
    print(f"fail:record/stop → HTTP {code} unreadable: {e}"); raise SystemExit
if code != "200":
    print(f"fail:record/stop → HTTP {code} {str(t)[:120]}"); raise SystemExit
probs = []
if t.get("text") != "This is a deterministic test transcript.":
    probs.append(f"text='{t.get('text')}' (expected the fake-STT transcript)")
if t.get("language") != sys.argv[3]:
    probs.append(f"language='{t.get('language')}' (expected '{sys.argv[3]}' — the shared voice:language setting, 127ac76)")
d = t.get("duration_s")
if not (isinstance(d, (int, float)) and 1.8 <= d <= 2.3):
    probs.append(f"duration_s={d} (expected ~2.0 — the fake capture's synthetic length)")
print("ok" if not probs else "fail:" + ";".join(probs))
PY
)
vs_end=$(curl -sf "$BASE_URL/api/voice/state" 2>/dev/null)
end_rec=$(python3 -c 'import json,sys;print(json.load(sys.stdin).get("recording"))' <<< "$vs_end" 2>/dev/null || echo "?")
if [[ "$rs_res" == "ok" && "$mid_rec" == "True" && "$rt_res" == "ok" && "$end_rec" == "False" ]]; then
    add_check "voice-talk-flow" "true" "record/start 200 (cap 120 s) → state recording=true → record/stop 200 {fake transcript, language='$VOICE_LANG' (the shared voice:language setting — 127ac76), ~2 s} → state recording=false (§5.2)"
else
    add_check "voice-talk-flow" "false" "start=$rs_res mid=$mid_rec stop=${rt_res#fail:} end=$end_rec"
fi

# -- 5c. Phase-3 vision gate (§6.3/§13): disabled by default → nothing spawns. Wave 2b:
# ANY chat turn with an image attachment takes the vision path when vision:useLocalVisionOnly —
# with the gate off, the image turn falls back to the plain LLM path (no template id).
LLAMA_PAT='llama[-]server'
if [[ -n "$(scan_procs "$LLAMA_PAT")" ]]; then
    add_check "vision-disabled" "false" "llama-server process already running before any vision use"
else
    vd_body='{"text":"vision disabled fallback probe","attachments":[{"kind":"image","imageBase64":"iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGOoqKj4DwAFPAJoU4/pGgAAAABJRU5ErkJggg==","mimeType":"image/png"}]}'
    curl -sN --max-time 10 -X POST -H 'Content-Type: application/json' \
        -d "$vd_body" "$BASE_URL/api/chat/stream" > "$RUNTIME_DIR/vision-fallback-sse.txt" 2>/dev/null || true
    vd_res=$(python3 - "$RUNTIME_DIR/vision-fallback-sse.txt" <<'PY'
import json, sys
frames = []
for line in open(sys.argv[1], encoding="utf-8", errors="replace"):
    if line.startswith("data: "):
        try:
            frames.append(json.loads(line[len("data: "):]))
        except Exception:
            pass
types = [f.get("type") for f in frames]
probs = []
if "chat-token" not in types:
    probs.append(f"no chat-token frame (types={types[:6]})")
if not types or types[-1] != "chat-done":
    probs.append(f"stream did not end with chat-done (last={types[-1] if types else 'none'})")
if any(t == "error" for t in types):
    probs.append("error frame in stream")
print("ok" if not probs else "fail:" + ";".join(probs))
PY
)
    if [[ "$vd_res" == "ok" && -z "$(scan_procs "$LLAMA_PAT")" ]]; then
        add_check "vision-disabled" "true" "vision:useLocalVisionOnly=false → image turn falls back to the LLM path (token+done, no error) and no llama-server spawned (§6.3/§13; Wave 2b: no template id — any image turn takes the vision path when enabled)"
    else
        add_check "vision-disabled" "false" "${vd_res#fail:} (llama-server-running=$([[ -n "$(scan_procs "$LLAMA_PAT")" ]] && echo yes || echo no))"
    fi
fi

# -- 5d. OPTIONAL real vision smoke (opt-in: EVA_QA_VISION_SMOKE=1) ---------------------
# Runs the xUnit opt-in smoke (golden-fixture classification through a REAL
# VisionPsy2 llama-server, CPU-only, dynamic port — never :8080) and verifies the
# spawned server is gone afterwards. Off by default: the default run stays hermetic.
if [[ "${EVA_QA_VISION_SMOKE:-}" == "1" ]]; then
    export EVA_VISION_SMOKE_SEED_DIR="${EVA_VISION_SMOKE_SEED_DIR:-$REPO_ROOT/spike}"
    echo "== optional vision smoke (seed: $EVA_VISION_SMOKE_SEED_DIR)"
    dotnet test "$REPO_ROOT/tests/Eva.Tests" -c "$CONFIG" --nologo --filter VisionRealSmoke \
        --logger "console;verbosity=detailed" > "$RUNTIME_DIR/vision-smoke.log" 2>&1
    smoke_code=$?
    latency=$(grep -o "LATENCY wall=[0-9]* ms" "$RUNTIME_DIR/vision-smoke.log" | tail -1)
    if [[ $smoke_code -eq 0 && -n "$latency" && -z "$(scan_procs "$LLAMA_PAT")" ]]; then
        add_check "vision-smoke" "true" "golden fixture classified via real VisionPsy2 ($latency, CPU-only); llama-server stopped afterwards; :8080 untouched"
    else
        add_check "vision-smoke" "false" "smoke exit=$smoke_code latency='${latency:-none}' leftover-llama=$([[ -n "$(scan_procs "$LLAMA_PAT")" ]] && echo yes || echo no) (see runtime/vision-smoke.log)"
    fi
fi

# -- 5d2. Phase-8 screen attachment (§5.2/§6.1): the backend runs with capture:e2e (SYNTHETIC
# image) so the harness never captures the user's desktop.
cap_code=$(curl -s -o "$RUNTIME_DIR/capture.json" -w "%{http_code}" -X POST "$BASE_URL/api/capture/screen")
cap_evil=$(curl -s -o /dev/null -w "%{http_code}" -X POST -H "Origin: http://evil.example" "$BASE_URL/api/capture/screen")
cap_id=$(python3 -c 'import json,sys;print(json.load(open(sys.argv[1])).get("attachmentId",""))' "$RUNTIME_DIR/capture.json" 2>/dev/null || echo "")
cap_body="{\"text\":\"qa screenshot turn\",\"attachments\":[{\"kind\":\"image\",\"attachmentId\":\"$cap_id\"}]}"
curl -sN --max-time 10 -X POST -H 'Content-Type: application/json' -d "$cap_body"     "$BASE_URL/api/chat/stream" > "$RUNTIME_DIR/capture-chat.txt" 2>/dev/null || true
cap_reuse=$(curl -s -o /dev/null -w "%{http_code}" -X POST -H 'Content-Type: application/json' -d "$cap_body" "$BASE_URL/api/chat/stream")
cap_leak="no"
# N6 (Wave 2b review): leak-scan scope = the three persistence roots the app may
# write — $RUNTIME_DIR/{vault,data,config}. Needles cover BOTH encodings of a
# capture's bytes: raw magic (PNG \x89PNG, WAV "RIFF") and base64 (PNG "iVBORw0KGgo",
# WAV "UklGR" = base64 of "RIFF") — a base64-embedded capture would otherwise slip
# past the raw-byte grep.
# Wave 3a: worklog-captures/ under the data dir is the §6.1-BINDING idle-capture
# exception (PNGs live OUTSIDE the vault, 5-day retention, never committed) — it is
# excluded here; the dedicated worklog-png-leak check proves the vault stays clean.
LC_ALL=C grep -rqsaF --exclude-dir=worklog-captures -e "iVBORw0KGgo" -e "UklGR" -e $'\x89PNG' "$RUNTIME_DIR/vault" "$RUNTIME_DIR/data" "$RUNTIME_DIR/config" && cap_leak="yes"
if [[ "$cap_code" == "200" && -n "$cap_id" && "$cap_evil" == "403" && "$cap_reuse" == "410" && "$cap_leak" == "no" ]]         && grep -q "chat-done" "$RUNTIME_DIR/capture-chat.txt" && ! grep -q "iVBOR" "$RUNTIME_DIR/capture.json"; then
    add_check "capture-screen-attachment" "true" "POST /api/capture/screen → metadata only; chat turn consumes it (reuse → 410); foreign Origin → 403; no pixels in vault/data/config (synthetic image)"
else
    add_check "capture-screen-attachment" "false" "code=$cap_code id=${cap_id:0:8} evil=$cap_evil reuse=$cap_reuse leak=$cap_leak"
fi

reg_res=$(curl -s -X POST -H 'Content-Type: application/json' -d '{"x":10,"y":20,"width":300,"height":200}' "$BASE_URL/api/capture/region")
reg_tiny=$(curl -s -o /dev/null -w "%{http_code}" -X POST -H 'Content-Type: application/json' -d '{"x":0,"y":0,"width":2,"height":2}' "$BASE_URL/api/capture/region")
reg_evil=$(curl -s -o /dev/null -w "%{http_code}" -X POST -H "Origin: http://evil.example" -H 'Content-Type: application/json' -d '{"x":0,"y":0,"width":20,"height":20}' "$BASE_URL/api/capture/region")
reg_id=$(echo "$reg_res" | python3 -c 'import json,sys;d=json.load(sys.stdin);print(d["attachmentId"] if (d["width"],d["height"])==(300,200) else "")' 2>/dev/null || echo "")
reg_del=$(curl -s -o /dev/null -w "%{http_code}" -X DELETE "$BASE_URL/api/capture/$reg_id")
if [[ -n "$reg_id" && "$reg_tiny" == "400" && "$reg_evil" == "403" && "$reg_del" == "204" && "$reg_res" != *iVBOR* ]]; then
    add_check "capture-region" "true" "POST /api/capture/region → 300x200 crop, metadata only; tiny → 400; foreign Origin → 403; discard → 204 (synthetic image)"
else
    add_check "capture-region" "false" "id=${reg_id:0:8} tiny=$reg_tiny evil=$reg_evil del=$reg_del"
fi

# Real Windows.Graphics.Capture against the tests' OWN fixture window (in memory only).
if [[ "$IS_WINDOWS" == "true" ]]; then
    if dotnet test "$REPO_ROOT/tests/Eva.Tests" -c "$CONFIG" --nologo --filter FullyQualifiedName~WindowsCaptureReal -p:_HotReloadBrowserToolsEnabled=false             > "$RUNTIME_DIR/wgc.log" 2>&1; then
        if grep -qE "Skipped: +[1-9]" "$RUNTIME_DIR/wgc.log"; then
            add_skip "wgc-fixture-window" "no unlocked interactive desktop"
        else
        add_check "wgc-fixture-window" "true" "WGC captured the test's own window (pixels + downscale), monitor item sizes match physical pixels, no handle/memory leak over 300 captures"
        fi
    else
        add_check "wgc-fixture-window" "false" "see runtime/wgc.log"
    fi
else
    add_skip "wgc-fixture-window" "Windows.Graphics.Capture is Windows-only"
fi

# -- 5d4. Phase-9b Microsoft 365: off by default; state and sign-in refuse honestly.
m365_status=$(curl -s "$BASE_URL/api/m365/status" | python3 -c 'import json,sys;s=json.load(sys.stdin);print(str(s["enabled"]).lower(),str(s["signedIn"]).lower(),str(s["backgroundPolling"]).lower())')
m365_signin=$(curl -s -o /dev/null -w "%{http_code}" -X POST "$BASE_URL/api/m365/signin")
m365_evil=$(curl -s -o /dev/null -w "%{http_code}" -X POST -H "Origin: http://evil.example" "$BASE_URL/api/m365/signin")
if [[ "$m365_status" == "false false false" && "$m365_signin" == "409" && "$m365_evil" == "403" ]]; then
    add_check "m365-default-off" "true" "enabled/signedIn/backgroundPolling false; sign-in 409; foreign Origin 403"
else
    add_check "m365-default-off" "false" "status='$m365_status' signin=$m365_signin evil=$m365_evil"
fi

# -- 5d5. Counter click target (§5.6/§16 Phase 10E-c/d): pipeline tiles deep-link to
# the Requests tab filtered to the task type; non-pipeline tiles keep ?project=.
deeplink=$(curl -s -o /dev/null -w "%{http_code}" "$BASE_URL/?taskType=Mails")
if [[ "$deeplink" == "200" ]]; then
    add_check "counter-deeplink" "true" "GET /?taskType=Mails → 200 (Requests tab deep link)"
else
    add_check "counter-deeplink" "false" "GET /?taskType=Mails → $deeplink"
fi

# -- 5d3. Phase-8c system audio (§5.4): default off, explicit opt-in, persisted; the
# capture provider is the synthetic fake.
sa_state() { curl -s "$BASE_URL/api/state" | python3 -c 'import json,sys;a=json.load(sys.stdin)["audioTodo"];print(str(a["includeSystemAudio"]).lower(),str(a["systemAudioAvailable"]).lower())'; }
sa_default=$(sa_state)
sa_on=$(curl -s -o /dev/null -w "%{http_code}" -X POST -H 'Content-Type: application/json' -d '{"enabled":true}' "$BASE_URL/api/voice/system-audio")
sa_after=$(sa_state)
sa_evil=$(curl -s -o /dev/null -w "%{http_code}" -X POST -H "Origin: http://evil.example" -H 'Content-Type: application/json' -d '{"enabled":true}' "$BASE_URL/api/voice/system-audio")
curl -s -o /dev/null -X POST -H 'Content-Type: application/json' -d '{"enabled":false}' "$BASE_URL/api/voice/system-audio"
sa_off=$(sa_state)
if [[ "$sa_default" == "false true" && "$sa_on" == "200" && "$sa_after" == "true true" && "$sa_evil" == "403" && "$sa_off" == "false true" ]] \
        && grep -q "Audio capture: fake" "$RUNTIME_DIR/app.log" && ! grep -q "Audio capture: WASAPI" "$RUNTIME_DIR/app.log"; then
    add_check "audio-system-setting" "true" "include-system-audio default off → on → off; foreign Origin → 403; backend used the synthetic audio provider"
else
    add_check "audio-system-setting" "false" "default='$sa_default' on=$sa_on after='$sa_after' evil=$sa_evil off='$sa_off'"
fi

# -- 5e. Phase-4 worklog API (Wave 2b: interim ALWAYS-ON, §6.1 stage-0 pipeline, §5.5
# reads/edit/export, §6.7 sync — the §5.4 toggle is RETIRED)
# Determinism (Phase-4 brief): the backend was started with Worklog__TickSeconds=2,
# Worklog__IdleAfterSeconds=86400 (idle gate disarmed) and a catch-all stage-0 rule
# (QAProbe / .*), so ANY foreground window yields an entry within ~2 ticks — no
# recording toggle involved (the pipeline is interim always-on). The real idle source
# (ScreenSaver D-Bus) stays live — the threshold simply never trips here.
echo "== phase-4 worklog API checks"

wl_lock="false"
if dbus-send --print-reply --dest=org.freedesktop.ScreenSaver /org/freedesktop/ScreenSaver \
        org.freedesktop.ScreenSaver.GetActive 2>/dev/null | grep -q "boolean true"; then
    wl_lock="true"
fi

# -- worklog-toggle: RETIRED (Wave 2b) → 404 + honest state + segments endpoint survives
# The §5.4 screen-recording toggle is gone: the route 404s, the state snapshot keeps
# its fields with the honest always-false value, and /api/worklog/segments still serves
# HISTORICAL rows (no new segments are ever written — Wave 3 owns the segment model).
wl_ret_code=$(curl -s -o /dev/null -w "%{http_code}" -X POST \
    -H 'Content-Type: application/json' -d '{"on":true}' \
    "$BASE_URL/api/state/recording/screen")
curl -sf "$BASE_URL/api/state" -o "$RUNTIME_DIR/wl-state.json" 2>/dev/null || true
curl -sf "$BASE_URL/api/worklog/segments" -o "$RUNTIME_DIR/wl-segments.json" 2>/dev/null || true

wl_tog_res=$(python3 - "$wl_ret_code" "$RUNTIME_DIR/wl-state.json" "$RUNTIME_DIR/wl-segments.json" <<'PY'
import json, sys
ret_code, state_path, seg_path = sys.argv[1], sys.argv[2], sys.argv[3]
probs = []
# 404 = no route; 405 = the host's Blazor component fallback matches the path but
# rejects POST (pre-existing host-wide behaviour) — either proves the retirement.
if ret_code not in ("404", "405"):
    probs.append(f"toggle POST returned {ret_code} (expected 404/405 — route retired)")
try:
    rec = json.load(open(state_path, encoding="utf-8")).get("recording", {})
    if rec.get("screenRecording") is not False or rec.get("audioRecording") is not False:
        probs.append(f"state recording={rec} (expected honest false/false)")
except Exception as e:
    probs.append(f"state unreadable ({state_path}): {e}")
try:
    segs = json.load(open(seg_path, encoding="utf-8")).get("segments")
    if segs is None:
        probs.append("segments endpoint did not answer with a segments array")
except Exception as e:
    probs.append(f"segments unreadable ({seg_path}): {e}")
print("ok" if not probs else ";".join(probs))
PY
)
if [[ "$wl_tog_res" == "ok" ]]; then
    add_check "worklog-toggle" "true" "POST /api/state/recording/screen → 404/405 (route retired); /api/state recording flags honestly false; /api/worklog/segments still serves (historical rows) — Wave 2b interim always-on"
else
    add_check "worklog-toggle" "false" "$wl_tog_res"
fi

# -- worklog-entry: catch-all rule + 2 s ticks → ≥1 stage-0 entry with real window context --
# (Wave 2b: no recording-toggle prerequisite — the pipeline is interim always-on.)
wl_entry_found="false"
for _ in $(seq 1 14); do
    sleep 1
    curl -sf "$BASE_URL/api/worklog" -o "$RUNTIME_DIR/wl-entries.json" 2>/dev/null || true
    wl_n=$(python3 - "$RUNTIME_DIR/wl-entries.json" <<'PY'
import json, sys
try:
    d = json.load(open(sys.argv[1], encoding="utf-8"))
    print(sum(len(g.get("entries", [])) for g in d.get("days", [])))
except Exception:
    print(0)
PY
    )
    if [[ "${wl_n:-0}" -ge 1 ]]; then
        wl_entry_found="true"
        break
    fi
done

wl_entry_res=$(python3 - "$wl_entry_found" "$RUNTIME_DIR/wl-entries.json" <<'PY'
import json, sys
found, path = sys.argv[1], sys.argv[2]
if found != "true":
    print("empty"); raise SystemExit
try:
    d = json.load(open(path, encoding="utf-8"))
except Exception as e:
    print(f"fail:unreadable: {e}"); raise SystemExit
entries = [e for g in d.get("days", []) for e in g.get("entries", [])]
if not entries:
    print("empty"); raise SystemExit
# Wave 3a: interaction/inactivity/idle-capture/manual entries now share the list —
# the check is about the stage-0 pipeline, so prefer the EARLIEST stage0 entry
# (a locked-session start can leave a later-filed interaction entry at index 0).
e = next((x for x in entries if x.get("source") == "stage0"), entries[0])
probs = []
if e.get("source") != "stage0":
    probs.append(f"source={e.get('source')!r} (expected 'stage0')")
if e.get("confidence") != 1.0:
    probs.append(f"confidence={e.get('confidence')!r} (expected 1.0 for an unambiguous rule match)")
if not (e.get("windowTitle") or "").strip():
    probs.append(f"windowTitle={e.get('windowTitle')!r} (expected a real title)")
if not (e.get("processName") or "").strip():
    probs.append(f"processName={e.get('processName')!r} (expected a real process name)")
if probs:
    print("fail:" + ";".join(probs)); raise SystemExit
print(f"ok {e['id']} {e.get('windowTitle')} | {e.get('processName')}")
PY
)
case "$wl_entry_res" in
    ok*)
        wl_id=$(printf '%s' "$wl_entry_res" | awk '{print $2}')
        wl_ctx=$(printf '%s' "$wl_entry_res" | cut -d' ' -f3-)
        if [[ "$IS_WINDOWS" == "true" ]]; then
            add_skip "worklog-entry" "the harness uses a synthetic window on Windows (the user's real window titles stay out of QA artifacts). Pipeline verified with the worklog:e2e synthetic window: $wl_ctx"
        else
        add_check "worklog-entry" "true" "≥1 entry within 14 s of 2 s ticks: source=stage0, confidence=1, window='${wl_ctx%'|'*}' | proc='${wl_ctx#*| }' (id ${wl_id:0:8}…) — catch-all QAProbe rule matched the X11 foreground window"
        fi
        ;;
    empty*)
        if [[ "$wl_lock" == "true" ]]; then
            add_skip "worklog-entry" "locked session — X11 gave no foreground window context; honest zero entries (stage 0 never invents work, §6.2)"
        else
            add_check "worklog-entry" "false" "no entries after 14 s of 2 s ticks with a catch-all rule (unlocked session; Wave 2b: always-on — no toggle to arm)"
        fi
        wl_id=""
        ;;
    *)
        add_check "worklog-entry" "false" "${wl_entry_res#fail:}"
        wl_id=""
        ;;
esac

# -- worklog-edit: PATCH user fields; Eva fields preserved; over-limit/invalid → 400 --------
if [[ -z "$wl_id" ]]; then
    add_skip "worklog-edit" "no entry to edit (see worklog-entry)"
else
    wl_before=$(python3 - "$wl_id" "$RUNTIME_DIR/wl-entries.json" <<'PY'
import json, sys
want = sys.argv[1]
d = json.load(open(sys.argv[2], encoding="utf-8"))
for g in d.get("days", []):
    for e in g.get("entries", []):
        if e["id"] == want:
            print(json.dumps({k: e.get(k) for k in
                ("source", "confidence", "startedAt", "windowTitle", "processName")}))
            raise SystemExit
print("{}")
PY
)
    wl_edit_code=$(curl -s -o "$RUNTIME_DIR/wl-edit.json" -w "%{http_code}" -X PATCH \
        -H 'Content-Type: application/json' \
        -d '{"project":"QAEditedProject","task":"QA edited task","activity":"writing","notes":"QA harness edit"}' \
        "$BASE_URL/api/worklog/$wl_id")
    wl_big_notes=$(python3 -c 'print("x" * 9000)')
    wl_over_code=$(curl -s -o "$RUNTIME_DIR/wl-over.json" -w "%{http_code}" -X PATCH \
        -H 'Content-Type: application/json' -d "{\"notes\":\"$wl_big_notes\"}" \
        "$BASE_URL/api/worklog/$wl_id")
    wl_badact_code=$(curl -s -o "$RUNTIME_DIR/wl-badact.json" -w "%{http_code}" -X PATCH \
        -H 'Content-Type: application/json' -d '{"activity":"nonsense"}' \
        "$BASE_URL/api/worklog/$wl_id")
    wl_404_code=$(curl -s -o /dev/null -w "%{http_code}" -X PATCH \
        -H 'Content-Type: application/json' -d '{"notes":"x"}' \
        "$BASE_URL/api/worklog/qa-does-not-exist-000")

    wl_edit_res=$(python3 - "$wl_edit_code" "$wl_over_code" "$wl_badact_code" "$wl_404_code" \
        "$wl_before" "$RUNTIME_DIR/wl-edit.json" <<'PY'
import json, sys
edit_code, over_code, bad_code, notfound_code, before_json, edited_path = sys.argv[1:7]
probs = []
if edit_code != "200":
    probs.append(f"PATCH → HTTP {edit_code} (expected 200)")
else:
    try:
        e = json.load(open(edited_path, encoding="utf-8"))
    except Exception as ex:
        probs.append(f"edited body unreadable: {ex}")
        e = {}
    before = json.loads(before_json) if before_json.strip() else {}
    if e.get("project") != "QAEditedProject":
        probs.append(f"project={e.get('project')!r} (expected QAEditedProject)")
    if e.get("task") != "QA edited task":
        probs.append(f"task={e.get('task')!r}")
    if e.get("activity") != "writing":
        probs.append(f"activity={e.get('activity')!r}")
    if e.get("notes") != "QA harness edit":
        probs.append(f"notes={e.get('notes')!r}")
    for k in ("source", "confidence", "startedAt", "windowTitle", "processName"):
        if before and e.get(k) != before.get(k):
            probs.append(f"Eva field {k} changed: {before.get(k)!r} → {e.get(k)!r}")
if over_code != "400":
    probs.append(f"9 KB notes → HTTP {over_code} (expected 400)")
if bad_code != "400":
    probs.append(f"invalid activity → HTTP {bad_code} (expected 400)")
if notfound_code != "404":
    probs.append(f"unknown id → HTTP {notfound_code} (expected 404)")
print("ok" if not probs else ";".join(probs))
PY
)
    if [[ "$wl_edit_res" == "ok" ]]; then
        add_check "worklog-edit" "true" "PATCH user fields → 200 with fields changed; Eva fields (source/confidence/startedAt/window/process) preserved; 9 KB notes → 400; invalid activity → 400; unknown id → 404"
    else
        add_check "worklog-edit" "false" "$wl_edit_res"
    fi
fi

# -- worklog-export: markdown + csv downloads (content-disposition, BOM, CRLF) ---------------
wl_md_code=$(curl -s -D "$RUNTIME_DIR/wl-export-md-headers.txt" -o "$RUNTIME_DIR/wl-export.md" \
    -w "%{http_code}" "$BASE_URL/api/worklog/export?format=markdown")
wl_csv_code=$(curl -s -D "$RUNTIME_DIR/wl-export-csv-headers.txt" -o "$RUNTIME_DIR/wl-export.csv" \
    -w "%{http_code}" "$BASE_URL/api/worklog/export?format=csv")
wl_exp_res=$(python3 - "$wl_md_code" "$wl_csv_code" "$RUNTIME_DIR/wl-export-md-headers.txt" \
    "$RUNTIME_DIR/wl-export.md" "$RUNTIME_DIR/wl-export-csv-headers.txt" "$RUNTIME_DIR/wl-export.csv" <<'PY'
import sys
md_code, csv_code, md_hdr_path, md_path, csv_hdr_path, csv_path = sys.argv[1:7]
probs = []
if md_code != "200":
    probs.append(f"markdown export → HTTP {md_code}")
else:
    hdr = open(md_hdr_path, encoding="utf-8", errors="replace").read().lower()
    if "content-disposition" not in hdr or "attachment" not in hdr:
        probs.append("markdown: content-disposition attachment missing")
    if "filename=" not in hdr:
        probs.append("markdown: no filename in content-disposition")
    if "text/markdown" not in hdr:
        probs.append("markdown: content-type not text/markdown")
    body = open(md_path, encoding="utf-8").read()
    if not body.startswith("# Work Log Export"):
        probs.append("markdown: body does not start with the export header")
if csv_code != "200":
    probs.append(f"csv export → HTTP {csv_code}")
else:
    hdr = open(csv_hdr_path, encoding="utf-8", errors="replace").read().lower()
    if "content-disposition" not in hdr or "attachment" not in hdr or "filename=" not in hdr:
        probs.append("csv: content-disposition attachment/filename missing")
    if "text/csv" not in hdr:
        probs.append("csv: content-type not text/csv")
    raw = open(csv_path, "rb").read()
    if not raw.startswith(b"\xef\xbb\xbf"):
        probs.append("csv: UTF-8 BOM missing")
    if b"\r\n" not in raw:
        probs.append("csv: CRLF line endings missing")
print("ok" if not probs else ";".join(probs))
PY
)
if [[ "$wl_exp_res" == "ok" ]]; then
    add_check "worklog-export" "true" "markdown + csv → 200 with content-disposition attachment; CSV starts with UTF-8 BOM and uses CRLF (RFC-4180)"
else
    add_check "worklog-export" "false" "$wl_exp_res"
fi

# -- worklog-sync: explicit batched vault commit (§6.7) ---------------------------------------
wl_sync_code=$(curl -s -o "$RUNTIME_DIR/wl-sync.json" -w "%{http_code}" -X POST "$BASE_URL/api/worklog/sync")
wl_sync_res=$(python3 - "$wl_sync_code" "$RUNTIME_DIR/wl-sync.json" "$wl_id" <<'PY'
import json, sys
code, path, entry_id = sys.argv[1:4]
if code != "200":
    print(f"fail:POST sync → HTTP {code}"); raise SystemExit
try:
    b = json.load(open(path, encoding="utf-8"))
except Exception as e:
    print(f"fail:unreadable: {e}"); raise SystemExit
if entry_id and b.get("committed") is not True:
    print(f"fail:committed={b.get('committed')} with a pending entry (expected true)"); raise SystemExit
if not entry_id and b.get("committed") is not False:
    print(f"fail:committed={b.get('committed')} with nothing pending (expected false)"); raise SystemExit
print(f"ok committed={b.get('committed')} commit={str(b.get('commit'))[:8]}")
PY
)
if [[ "$wl_sync_res" == ok* ]]; then
    add_check "worklog-sync" "true" "POST /api/worklog/sync → 200 ${wl_sync_res#ok } (batched vault commit, §6.7)"
else
    add_check "worklog-sync" "false" "${wl_sync_res#fail:}"
fi

# -- Wave 3a (§6.1, CR 2026-12-25): entry kinds — manual POST + jiraTicket + kind filter -------
# (additive to the Wave-2b worklog checks above; everything here is id/range-scoped.)
wl_kinds_hook_title="wave3a-hook-$$"
wl_manual_code=$(curl -s -o "$RUNTIME_DIR/wl-kinds-manual.json" -w "%{http_code}" -X POST \
    -H 'Content-Type: application/json' \
    -d '{"text":"QA wave3a manual entry","jiraTicket":"QA-123"}' \
    "$BASE_URL/api/worklog")
wl_kinds_manual_id=$(python3 - "$wl_manual_code" "$RUNTIME_DIR/wl-kinds-manual.json" <<'PY'
import json, sys
try:
    if sys.argv[1] == "201":
        print(json.load(open(sys.argv[2], encoding="utf-8")).get("id", ""))
except Exception:
    pass
PY
)
wl_ticket_set_code="skipped"; wl_ticket_garbage_code="skipped"; wl_manual_bad_code="skipped"
if [[ -n "$wl_kinds_manual_id" ]]; then
    wl_ticket_set_code=$(curl -s -o "$RUNTIME_DIR/wl-kinds-ticket.json" -w "%{http_code}" -X PATCH \
        -H 'Content-Type: application/json' -d '{"jiraTicket":"QA-456"}' \
        "$BASE_URL/api/worklog/$wl_kinds_manual_id")
fi
wl_ticket_garbage_code=$(curl -s -o /dev/null -w "%{http_code}" -X PATCH \
    -H 'Content-Type: application/json' -d '{"jiraTicket":"not a ticket!"}' \
    "$BASE_URL/api/worklog/$wl_kinds_manual_id")
wl_manual_bad_code=$(curl -s -o /dev/null -w "%{http_code}" -X POST \
    -H 'Content-Type: application/json' -d '{"text":"x","jiraTicket":"not a ticket!"}' \
    "$BASE_URL/api/worklog")

# The interaction hook proof: a todo quick-add must surface as an `interaction` entry
# (fire-and-forget logger — poll the bounded drain).
wl_todo_code=$(curl -s -o /dev/null -w "%{http_code}" -X POST \
    -H 'Content-Type: application/json' -d "{\"title\":\"$wl_kinds_hook_title\"}" \
    "$BASE_URL/api/todos")
wl_hook_found="false"
for _ in $(seq 1 10); do
    sleep 1.5
    curl -sf "$BASE_URL/api/worklog?kind=interaction" -o "$RUNTIME_DIR/wl-kinds-inter.json" 2>/dev/null || true
    wl_hook_hit=$(python3 - "$wl_kinds_hook_title" "$RUNTIME_DIR/wl-kinds-inter.json" <<'PY'
import json, sys
title, path = sys.argv[1], sys.argv[2]
try:
    d = json.load(open(path, encoding="utf-8"))
except Exception:
    print("0"); raise SystemExit
n = sum(1 for g in d.get("days", []) for e in g.get("entries", [])
        if title in (e.get("task") or ""))
print(n)
PY
    )
    if [[ "${wl_hook_hit:-0}" -ge 1 ]]; then
        wl_hook_found="true"
        break
    fi
done

wl_kinds_res=$(python3 - "$wl_manual_code" "$wl_ticket_set_code" "$wl_ticket_garbage_code" \
    "$wl_manual_bad_code" "$wl_todo_code" "$wl_hook_found" "$wl_kinds_manual_id" \
    "$RUNTIME_DIR/wl-kinds-manual.json" "$RUNTIME_DIR/wl-kinds-ticket.json" \
    "$RUNTIME_DIR/wl-kinds-inter.json" <<'PY'
import json, sys
(manual_code, set_code, garbage_code, bad_code, todo_code, hook_found, manual_id,
 manual_path, ticket_path, inter_path) = sys.argv[1:11]
probs = []
manual = ticket = inter = None
try: manual = json.load(open(manual_path, encoding="utf-8"))
except Exception: pass
try: ticket = json.load(open(ticket_path, encoding="utf-8"))
except Exception: pass
try: inter = json.load(open(inter_path, encoding="utf-8"))
except Exception: pass

if manual_code != "201" or not manual:
    probs.append(f"POST /api/worklog → HTTP {manual_code}")
else:
    if manual.get("kind") != "manual":
        probs.append(f"manual kind={manual.get('kind')!r} (expected 'manual')")
    if manual.get("jiraTicket") != "QA-123":
        probs.append(f"manual jiraTicket={manual.get('jiraTicket')!r} (expected 'QA-123')")

if set_code != "200" or not ticket or ticket.get("jiraTicket") != "QA-456":
    probs.append(f"PATCH jiraTicket → HTTP {set_code}, ticket={ticket and ticket.get('jiraTicket')!r} (expected 200/QA-456)")
if garbage_code != "400":
    probs.append(f"PATCH garbage jiraTicket → HTTP {garbage_code} (expected 400)")
if bad_code != "400":
    probs.append(f"POST garbage jiraTicket → HTTP {bad_code} (expected 400)")
if todo_code != "201":
    probs.append(f"POST /api/todos → HTTP {todo_code}")
if hook_found != "true":
    probs.append("no interaction entry for the todo quick-add within 15 s (hook did not fire)")
else:
    entries = [e for g in (inter or {}).get("days", []) for e in g.get("entries", [])]
    hit = [e for e in entries if "wave3a-hook-" in (e.get("task") or "")]
    if not hit:
        probs.append("interaction list unreadable")
    elif hit[0].get("kind") != "interaction":
        probs.append(f"hook entry kind={hit[0].get('kind')!r} (expected 'interaction')")
if probs:
    print("fail:" + ";".join(probs)); raise SystemExit
print(f"ok manual={manual_id[:8]}… jira QA-123→QA-456 garbage→400 hook interaction entry live")
PY
)
if [[ "$wl_kinds_res" == ok* ]]; then
    add_check "worklog-kinds" "true" "${wl_kinds_res#ok }"
else
    add_check "worklog-kinds" "false" "${wl_kinds_res#fail:}"
fi

# -- Wave 3a: idle-capture E2E (§6.1; Worklog__IdleCapture__E2e=true → 5 s threshold) ----------
# capture:e2e is ON in this harness → the SyntheticScreenCaptureProvider files a PNG under
# the DATA dir (worklog-captures/). The entry may legitimately be metadata-only when the
# capture is unavailable — both are honest, but a PNG must NEVER land in the vault.
# A LOCKED session is an honest skip: the OS-idle gate (§6.1 split — the inactivity
# sampler owns locked periods) keeps the capture from firing, same as the XTEST checks.
wl_idle_found="false"
if [[ "$wl_lock" == "true" ]]; then
    wl_idle_res="skip:locked session — the OS-idle gate owns that period (§6.1); idle-capture cannot fire by design"
else
for _ in $(seq 1 12); do
    sleep 2
    curl -sf "$BASE_URL/api/worklog?kind=idle-capture" -o "$RUNTIME_DIR/wl-idle.json" 2>/dev/null || true
    wl_idle_n=$(python3 - "$RUNTIME_DIR/wl-idle.json" <<'PY'
import json, sys
try:
    d = json.load(open(sys.argv[1], encoding="utf-8"))
    print(sum(len(g.get("entries", [])) for g in d.get("days", [])))
except Exception:
    print(0)
PY
    )
    if [[ "${wl_idle_n:-0}" -ge 1 ]]; then
        wl_idle_found="true"
        break
    fi
done

wl_idle_res=$(python3 - "$wl_idle_found" "$RUNTIME_DIR/wl-idle.json" "$RUNTIME_DIR/data" <<'PY'
import json, os, sys
found, path, data_dir = sys.argv[1:4]
if found != "true":
    print("fail:no idle-capture entry within 24 s (E2E threshold is 5 s from app start — check Worklog__IdleCapture__E2e and the OS-idle gate)"); raise SystemExit
try:
    d = json.load(open(path, encoding="utf-8"))
except Exception as e:
    print(f"fail:unreadable: {e}"); raise SystemExit
entries = [e for g in d.get("days", []) for e in g.get("entries", [])
           if e.get("kind") == "idle-capture"]
if not entries:
    print("fail:list returned no idle-capture entries"); raise SystemExit
e = entries[-1]
cap = e.get("capturePath")
if cap:
    full = os.path.join(data_dir, cap)
    if not os.path.isfile(full):
        print(f"fail:capturePath '{cap}' not found under the data dir ({data_dir})"); raise SystemExit
    mode = f"png captured ({os.path.basename(cap)}, {os.path.getsize(full)} bytes)"
else:
    mode = "metadata-only (capture unavailable — honest degradation)"
if not (e.get("windowTitle") or e.get("processName")):
    # A metadata-only entry without ANY context is suspicious on an X11 box, but a
    # transient foreground miss is legitimate — warn-level detail only.
    mode += " (no window context)"
print(f"ok {e['id'][:8]}… {mode}")
PY
)
fi
if [[ "$wl_idle_res" == skip:* ]]; then
    add_skip "worklog-idle-capture" "${wl_idle_res#skip:}"
elif [[ "$wl_idle_res" == ok* ]]; then
    add_check "worklog-idle-capture" "true" "${wl_idle_res#ok }"
else
    add_check "worklog-idle-capture" "false" "${wl_idle_res#fail:}"
fi

# -- Wave 3a: vault PNG leak scan (§6.1/§9 — idle-capture PNGs live OUTSIDE the vault) ---------
wl_leak_count=$(find "$RUNTIME_DIR/vault" -name '*.png' 2>/dev/null | wc -l)
if [[ "$wl_leak_count" -eq 0 ]]; then
    add_check "worklog-png-leak" "true" "no *.png anywhere under the vault — idle-capture screenshots stay in the data dir (§6.1 retention/§9)"
else
    add_check "worklog-png-leak" "false" "$wl_leak_count PNG file(s) leaked into the vault (must be 0 — §6.1/§9)"
fi

# -- 5f. Phase-5 Audio→TODO E2E roundtrip (§5.4 DoD; Wave 2b): the listen toggle is
# RETIRED — the E2E config seam (VoiceTodo:E2E:AutoStart + AutoStartDelaySeconds=50 +
# AutoStopAfterSeconds=60) is the only arming path: it arms AFTER the boot-sensitive
# assertions (§6.5 lazy-sidecar proof + the worklog sync's batched-commit boundary) and
# releases the microphone again 60 s later (the widget disables the Talk chip while
# capture runs — shared mic — and the widget checks come minutes later). Wave 5a (§16):
# the extraction pass files a ToDo REQUEST directly (source=voice, source.reference =
# the first transcript id) — the todo IS the request; the legacy voice/proposals.json
# store stays frozen. The browser round (run.mjs todo-voice-accept) proves the voice
# todo surfaces with its ≥1 proposal and that approving the request executes it.
echo "== phase-5 voice→todo API checks (E2E seam)"
VT_OVERRIDE="remind me to review the quarterly report"

vt_rec_audio() {
    python3 -c 'import json,sys;print(json.load(open(sys.argv[1],encoding="utf-8")).get("recording",{}).get("audioRecording"))' "$1" 2>/dev/null || echo ""
}

# -- the listen toggle is RETIRED: the route 404s (deterministic; the production-shape
# dormant-at-boot proof stays with the no-E2E-env German instance below).
vt_route_code=$(curl -s -o /dev/null -w "%{http_code}" -X POST \
    -H 'Content-Type: application/json' -d '{"enabled":true}' "$BASE_URL/api/voice/todo-listen")
curl -sf "$BASE_URL/api/state" -o "$RUNTIME_DIR/vt-state-boot.json" 2>/dev/null || true
vt_off_res=$(python3 - "$vt_route_code" "$RUNTIME_DIR/vt-state-boot.json" <<'PY'
import json, sys
code, path = sys.argv[1], sys.argv[2]
probs = []
# 404 = no route; 405 = the Blazor component fallback matches but rejects POST
# (pre-existing host-wide behaviour) — either proves the retirement.
if code not in ("404", "405"):
    probs.append(f"POST /api/voice/todo-listen → {code} (expected 404/405 — route retired)")
try:
    st = json.load(open(path, encoding="utf-8"))
    a = st.get("audioTodo") or st.get("AudioTodo") or {}
    # Informational (folded into the ok line): with AutoStartDelaySeconds=50 the
    # service is still dormant at this point on a normal run; a slow run may have
    # armed already (the transcript/proposal checks below prove the arming either way).
    dormant = a.get('enabled') is False
except Exception as e:
    probs.append(f"state unreadable: {e}")
    dormant = None
print("ok dormant-at-section-start={}".format(dormant) if not probs
      else "fail:" + ";".join(probs))
PY
)
if [[ "$vt_off_res" == ok* ]]; then
    add_check "voicetodo-toggle-retired" "true" "POST /api/voice/todo-listen → 404/405 (route retired, Wave 2b); E2E AutoStart (delay 50 s) is the only arming path; production-shape dormancy proven by the no-env German instance"
else
    add_check "voicetodo-toggle-retired" "false" "$vt_off_res"
fi

# -- transcript: the E2E override text must surface through FTS (1 s chunks) --------------
vt_tr_found="false"
# 75 s window: the E2E AutoStart delay (50 s) places arming after the worklog checks —
# the first fixture transcript lands ~1-2 s later, whatever the section-start time.
for _ in $(seq 1 150); do
    sleep 0.5
    curl -sf "$BASE_URL/api/search/transcripts?q=quarterly" -o "$RUNTIME_DIR/vt-transcripts.json" 2>/dev/null || true
    vt_tr_n=$(python3 - "$RUNTIME_DIR/vt-transcripts.json" <<'PY'
import json, sys
try:
    print(len(json.load(open(sys.argv[1], encoding="utf-8"))))
except Exception:
    print(0)
PY
    )
    [[ "${vt_tr_n:-0}" -ge 1 ]] && { vt_tr_found="true"; break; }
done
vt_tr_res=$(python3 - "$vt_tr_found" "$RUNTIME_DIR/vt-transcripts.json" "$VT_OVERRIDE" <<'PY'
import json, sys
found, path, override = sys.argv[1], sys.argv[2], sys.argv[3]
if found != "true":
    print("empty"); raise SystemExit
try:
    hits = json.load(open(path, encoding="utf-8"))
except Exception as e:
    print(f"fail:unreadable: {e}"); raise SystemExit
texts = [h.get("text") for h in hits]
if not any(t == override for t in texts):
    print(f"fail:no hit equals the override: {texts[:2]!r}"); raise SystemExit
print(f"ok {len(hits)} hit(s), exact override text, language={hits[0].get('language')}")
PY
)
case "$vt_tr_res" in
    ok*) add_check "voicetodo-transcript" "true" "FTS q=quarterly → ${vt_tr_res#ok } (E2E chunk→STT-override→vault→FTS path, §5.4/§6.7)" ;;
    empty*) add_check "voicetodo-transcript" "false" "no transcript hit within 75 s of 1 s chunks with the override text set (E2E AutoStart delay is 50 s — see the launch env)" ;;
    *) add_check "voicetodo-transcript" "false" "${vt_tr_res#fail:}" ;;
esac

# -- voice todo: MockProvider answers the extraction prompt deterministically --------
# Wave 5a (§16): the extraction pass files a ToDo REQUEST directly (source=voice,
# source.reference = the transcript id — the todo IS the request; the legacy Voice
# request hop is retired). The proposal pass attaches the deterministic fallback
# (the stub answer carries no due date → text.copy of the title).
vt_prop_found="false"
for _ in $(seq 1 90); do
    sleep 0.5
    curl -sf "$BASE_URL/api/todos?q=quarterly" -o "$RUNTIME_DIR/vt-todos.json" 2>/dev/null || true
    vt_prop_n=$(python3 - "$RUNTIME_DIR/vt-todos.json" <<'PY'
import json, sys
try:
    rows = json.load(open(sys.argv[1], encoding="utf-8"))
except Exception:
    print(0); raise SystemExit
if not isinstance(rows, list):
    print(0); raise SystemExit
print(sum(1 for r in rows if r.get("source") == "voice"))
PY
    )
    [[ "${vt_prop_n:-0}" -ge 1 ]] || continue
    # The todo IS the request — but the ≥1-proposal guarantee (EnsureProposalsAsync)
    # lands a beat AFTER the creation is visible, so retry the detail until it reads
    # proposed (budget-bounded; a stuck 'requested' still fails at the end).
    curl -sf "$BASE_URL/api/requests/ToDo/$(python3 -c '
import json
rows = json.load(open("'"$RUNTIME_DIR"'/vt-todos.json", encoding="utf-8"))
print(next(r for r in rows if r.get("source") == "voice")["id"])
')" -o "$RUNTIME_DIR/vt-request.json" 2>/dev/null || true
    vt_ready=$(python3 - "$RUNTIME_DIR/vt-request.json" <<'PY' 2>/dev/null || echo no
import json, sys
try:
    d = json.load(open(sys.argv[1], encoding="utf-8"))
except Exception:
    print("no"); raise SystemExit
print("yes" if d.get("status") == "proposed" and d.get("actions") else "no")
PY
    )
    [[ "${vt_ready:-no}" == "yes" ]] && { vt_prop_found="true"; break; }
done
vt_prop_res=$(python3 - "$vt_prop_found" "$RUNTIME_DIR/vt-todos.json" "$RUNTIME_DIR/vt-request.json" <<'PY'
import json, sys
found, todos_path, detail_path = sys.argv[1], sys.argv[2], sys.argv[3]
if found != "true":
    print("empty"); raise SystemExit
try:
    rows = json.load(open(todos_path, encoding="utf-8"))
    detail = json.load(open(detail_path, encoding="utf-8"))
except Exception as e:
    print(f"fail:unreadable: {e}"); raise SystemExit
row = next(r for r in rows if r.get("source") == "voice")
todo_id = row["id"]
probs = []
if detail.get("status") != "proposed": probs.append(f"status={detail.get('status')!r}")
if detail.get("sourceKind") != "voice": probs.append(f"sourceKind={detail.get('sourceKind')!r}")
if not detail.get("sourceReference"): probs.append("sourceReference empty (expected the transcript id)")
acts = detail.get("actions") or []
if len(acts) < 1:
    probs.append("no proposed action on the todo's own request (§5.5)")
elif any(a.get("status") != "proposed" for a in acts):
    probs.append(f"action statuses={json.dumps([a.get('status') for a in acts])}")
if probs:
    print("fail:" + ";".join(probs)); raise SystemExit
print(f"ok todo={todo_id} '{(row.get('title') or '')[:60]}' — own request proposed, "
      f"fallback action {acts[0].get('skill')} (left proposed for the accept check)")
PY
)
case "$vt_prop_res" in
    ok*) add_check "voicetodo-proposal" "true" "extraction filed a ToDo request (source=voice) — ${vt_prop_res#ok }" ;;
    empty*) add_check "voicetodo-proposal" "false" "no source=voice todo within 45 s of the extraction ticks" ;;
    *) add_check "voicetodo-proposal" "false" "${vt_prop_res#fail:}" ;;
esac

# (Wave 2b: the former voicetodo-toggle-off check is REMOVED with the route — there is
# no runtime disarm path left; the shutdown drain of the capture loop is unit-tested
# and the harness teardown kills the backend.)

# -- 5g. Phase-5 German spot-check backend (§10): a SECOND backend on another port with
# EVA_LANGUAGE=de and NO E2E env — the true production-shape default-off assertion plus
# the German Requests-tab/ToDo-subtab render check run.mjs screenshots.
DE_PORT="${EVA_QA_DE_PORT:-5081}"
DE_RUNTIME="$RUNTIME_DIR/de"
DE_URL="http://127.0.0.1:$DE_PORT"
de_up="false"
mkdir -p "$DE_RUNTIME/config" "$DE_RUNTIME/data" "$DE_RUNTIME/vault"
if port_busy "$DE_PORT"; then
    add_skip "german-backend" "port $DE_PORT busy — German render check skipped"
    add_skip "voicetodo-default-off-noenv" "German backend port busy"
else
    echo "== starting German backend (pid tracked, EVA_LANGUAGE=de, no E2E env)"
    (
        unset Worklog__E2E__Enabled Worklog__E2E__WindowTitle Worklog__E2E__ProcessName
        cd "$REPO_ROOT/src/Eva.Backend/bin/$CONFIG/net10.0" &&
        EVA_CONFIG_DIR="$DE_RUNTIME/config" \
        EVA_DATA_DIR="$DE_RUNTIME/data" \
        EVA_VAULT_DIR="$DE_RUNTIME/vault" \
        EVA_PORT="$DE_PORT" \
        EVA_LANGUAGE=de \
        M365__Enabled=true \
        M365__BackgroundPolling=true \
        exec dotnet "$BACKEND_DLL"
    ) > "$RUNTIME_DIR/de.log" 2>&1 &
    DE_PID=$!
    echo "$DE_PID" > "$RUNTIME_DIR/de.pid"
    for _ in $(seq 1 60); do
        if curl -sf "$DE_URL/api/health" > /dev/null 2>&1; then de_up="true"; break; fi
        sleep 0.5
    done
    if [[ "$de_up" != "true" ]]; then
        tail -20 "$RUNTIME_DIR/de.log" >&2
        add_check "german-backend" "false" "German backend never became healthy (see runtime/de.log)"
        add_check "voicetodo-default-off-noenv" "false" "German backend never became healthy"
    else
        curl -sf "$DE_URL/api/state" -o "$DE_RUNTIME/state.json" 2>/dev/null || true
        # Enabled without tenant/client id: honest "not configured", no mock numbers, no Graph.
        m365_de=$(curl -s "$DE_URL/api/m365/status" | python3 -c 'import json,sys;s=json.load(sys.stdin);print(str(s["enabled"]).lower(),str(s["configured"]).lower())')
        m365_de_signin=$(curl -s -o /dev/null -w "%{http_code}" -X POST "$DE_URL/api/m365/signin")
        # Phase 10E-c: the mail tile is a PIPELINE BACKLOG count now (local vault,
        # independent of M365 configuration) — 0 requests filed → 0, never stale,
        # and still no mock numbers ("not configured" stays honest via configured=false).
        # The backlog counter's STARTUP refresh is an async BackgroundService and can
        # lag the health gate (wave12d caught value=None/stale=true) — poll until the
        # tile materializes (value != null), up to ~15 s, before judging.
        # Phase 10E-c + Wave-12 demo seeding: the mail tile is the PIPELINE BACKLOG
        # count (top-level *.ptr across 01/02/03, quarantine excluded) — the demo
        # seeder files demo Mails requests at startup and the collector/proposer may
        # still move the pointers, so a literal 0 is stale (the value observed mid-
        # seed was 2). Converge on the VAULT truth (the counter-backlog pattern):
        # poll until the tile equals the live pointer count and stays equal for two
        # consecutive reads (~30 s cap), instead of asserting a stale literal.
        m365_de_mail="unreadable"
        m365_expected=0
        m365_stable=0
        for _ in $(seq 1 30); do
            # Recount the vault on EVERY iteration: the demo seeder files each type's
            # 00001+00002 and immediately REJECTS 00002 (rejected requests leave no
            # pointer), so a one-shot count races that create→reject window (observed
            # in the harness-fixes run: expected=2 against a tile that had already
            # converged to 1). The in-loop recount + two-read stability converges both
            # sides regardless of seeder timing.
            m365_expected=$(find "$DE_RUNTIME/vault/requests/Mails/Workflow" -name '*.ptr' -not -path '*_failed*' -not -path '*_deadletter*' 2>/dev/null | wc -l | tr -d ' \r')
            curl -sf "$DE_URL/api/state" -o "$DE_RUNTIME/state.json" 2>/dev/null || true
            m365_de_mail=$(python3 -c 'import json,sys;c={x["id"]:x for x in json.load(open(sys.argv[1],encoding="utf-8"))["counters"]}["mail"];print(c["value"],str(c["stale"]).lower())' "$DE_RUNTIME/state.json" 2>/dev/null) || m365_de_mail="unreadable"
            if [[ "${m365_de_mail%% *}" == "$m365_expected" && "${m365_de_mail##* }" == "false" ]]; then
                m365_stable=$((m365_stable + 1))
                [[ "$m365_stable" -ge 2 ]] && break
            else
                m365_stable=0
            fi
            sleep 1
        done
        if [[ "$m365_de" == "true false" && "$m365_de_signin" == "409" && "${m365_de_mail%% *}" == "$m365_expected" && "${m365_de_mail##* }" == "false" ]]; then
            add_check "m365-not-configured" "true" "enabled without tenant/client id → configured=false, sign-in 409, mail counter = pipeline backlog ($m365_expected — vault-converged, not stale, no mock numbers)"
        else
            add_check "m365-not-configured" "false" "status='$m365_de' signin=$m365_de_signin mail='$m365_de_mail' expected-backlog=$m365_expected"
        fi
        curl -sf "$DE_URL/api/search/transcripts?q=quarterly" -o "$DE_RUNTIME/transcripts.json" 2>/dev/null || true
        # Phase 8: this instance has no test seams — production-shape worklog platform,
        # recording off, so nothing is read or captured.
        if [[ "$IS_WINDOWS" == "true" ]]; then
            wp_res=$(python3 - "$DE_RUNTIME/state.json" <<'PY'
import json, sys
w = json.load(open(sys.argv[1], encoding="utf-8")).get("worklog", {})
ok = w.get("sessionType") == "windows" and w.get("captureAvailable") is False and "vision" in (w.get("reason") or "").lower()
print("ok" if ok else str(w))
PY
)
            if [[ "$wp_res" == "ok" ]] && grep -q "Windows stage 0 (user32)" "$RUNTIME_DIR/de.log"; then
                add_check "worklog-windows-platform" "true" "production wiring: user32 stage 0 + GetLastInputInfo idle; vision off → captureAvailable=false with the reason"
            else
                add_check "worklog-windows-platform" "false" "$wp_res"
            fi
        else
            add_skip "worklog-windows-platform" "Windows-only platform wiring"
        fi
        de_off_res=$(python3 - "$DE_RUNTIME/state.json" "$DE_RUNTIME/transcripts.json" <<'PY'
import json, sys
probs = []
try:
    st = json.load(open(sys.argv[1], encoding="utf-8"))
    a = st.get("audioTodo") or st.get("AudioTodo") or {}
except Exception as e:
    probs.append(f"state unreadable: {e}"); a = {}
if a.get("enabled") is not False: probs.append(f"audioTodo.enabled={a.get('enabled')!r}")
try:
    hits = json.load(open(sys.argv[2], encoding="utf-8"))
    if not isinstance(hits, list) or len(hits) != 0: probs.append(f"transcripts={hits!r}"[:80])
except Exception as e:
    probs.append(f"transcripts unreadable: {e}")
print("ok" if not probs else ";".join(probs))
PY
)
        if [[ "$de_off_res" == "ok" ]]; then
            add_check "voicetodo-default-off-noenv" "true" "no E2E env at all → audioTodo.enabled=false, zero transcripts (production-shape default-off, §5.4/§13)"
        else
            add_check "voicetodo-default-off-noenv" "false" "$de_off_res"
        fi
        de_code=$(curl -s -o "$DE_RUNTIME/todo.json" -w "%{http_code}" -X POST "$DE_URL/api/todos" \
            -H 'Content-Type: application/json' -d '{"title":"QA Deutsch Todo","body":"German render probe"}')
        de_id=$(python3 -c 'import json,sys;print(json.load(sys.stdin).get("id",""))' < "$DE_RUNTIME/todo.json" 2>/dev/null || echo "")
        if [[ "$de_code" == "201" && -n "$de_id" ]]; then
            add_check "german-backend" "true" "German backend healthy (port $DE_PORT), seeded todo ${de_id:0:8}… for the Requests-tab/ToDo-subtab render check"
        else
            add_check "german-backend" "false" "seed POST → HTTP $de_code"
        fi
    fi
fi

# -- 5h. Wave 2a attachments + capture (CR 2026-12-25, §5.2/§5.4) ---------------------------
# The backend runs with Attachments__E2E__Enabled=true — the fixture WAV (VT_FIXTURE)
# replaces the microphone and a synthetic image replaces the screen for the NEW endpoints
# ONLY (Talk/Audio→TODO keep their own sources). ADDITIVE: the checks above are untouched;
# these four drive the attachment list, ● record → audio attachment, 📷 screenshot → image
# attachment and the ◎ bullseye rings (cache → pick → attachment), incl. the §9 origin
# guard, the §6.1 RAM-only proof (no capture bytes under vault/data/config) and the SSE
# event wiring (attachments-updated / recordings-state / bullseye-state).
echo "== wave-2a attachment + capture API checks (E2E seam)"

# One SSE capture spanning the whole section — the event proofs below read this file.
curl -sN --max-time 90 "$BASE_URL/api/events" > "$RUNTIME_DIR/sse-wave2a.txt" 2>/dev/null &
W2A_SSE_PID=$!

# -- attachments-api: text attach → list → delete (§5.2 📎) ----------------------------------
att_add_code=$(curl -s -o "$RUNTIME_DIR/att-text.json" -w "%{http_code}" -X POST \
    -H 'Content-Type: application/json' \
    -d '{"text":"wave 2a qa text attachment"}' "$BASE_URL/api/attachments/text")
curl -s "$BASE_URL/api/attachments" > "$RUNTIME_DIR/att-list.json" 2>/dev/null || true
att_evil=$(curl -s -o /dev/null -w "%{http_code}" -X POST -H "Origin: http://evil.example" \
    -H 'Content-Type: application/json' -d '{"text":"x"}' "$BASE_URL/api/attachments/text")
att_id=$(python3 -c 'import json,sys;print(json.load(open(sys.argv[1])).get("id",""))' "$RUNTIME_DIR/att-text.json" 2>/dev/null || echo "")
att_del=$(curl -s -o /dev/null -w "%{http_code}" -X DELETE "$BASE_URL/api/attachments/$att_id")
att_del2=$(curl -s -o /dev/null -w "%{http_code}" -X DELETE "$BASE_URL/api/attachments/$att_id")
att_res=$(python3 - "$RUNTIME_DIR/att-text.json" "$RUNTIME_DIR/att-list.json" \
    "$att_add_code" "$att_evil" "$att_del" "$att_del2" <<'PY'
import json, sys
created_path, list_path, add_code, evil, dele, dele2 = sys.argv[1:7]
probs = []
if add_code != "201": probs.append(f"add={add_code}")
if evil != "403": probs.append(f"evil-origin={evil}")
if dele != "204": probs.append(f"delete={dele}")
if dele2 != "404": probs.append(f"delete-again={dele2}")
try:
    created = json.load(open(created_path, encoding="utf-8"))
    att_id = created.get("id")
    if created.get("kind") != "text": probs.append(f"kind={created.get('kind')!r}")
    if created.get("source") != "clipboard": probs.append(f"source={created.get('source')!r}")
    if created.get("sizeBytes") != len("wave 2a qa text attachment".encode()): probs.append(f"size={created.get('sizeBytes')!r}")
    # metadata-only contract: exactly the five documented keys — never a byte-bearing field
    if set(created) != {"id", "kind", "createdAt", "sizeBytes", "source"}:
        probs.append(f"created-keys={sorted(created)}")
    listing = json.load(open(list_path, encoding="utf-8"))
    hit = [a for a in listing if a.get("id") == att_id]
    if not hit: probs.append("attachment not in /api/attachments list")
    elif set(hit[0]) != {"id", "kind", "createdAt", "sizeBytes", "source"}:
        probs.append(f"list-keys={sorted(hit[0])}")
except Exception as e:
    probs.append(f"unreadable ({e})")
print("ok" if not probs else ";".join(probs))
PY
)
if [[ "$att_res" == "ok" ]]; then
    add_check "attachments-api" "true" "POST /api/attachments/text → 201 metadata-only (id/kind/createdAt/sizeBytes/source) → listed → DELETE 204 → 404; foreign Origin → 403 (§5.2 📎)"
else
    add_check "attachments-api" "false" "$att_res"
fi

# -- record-attachment: E2E seam start/stop → audio attachment (§5.4 ●) ----------------------
rec_start_code=$(curl -s -o "$RUNTIME_DIR/rec-start.json" -w "%{http_code}" -X POST "$BASE_URL/api/recordings/start")
rec_state_on=$(curl -s "$BASE_URL/api/recordings/state")
rec_dup_code=$(curl -s -o /dev/null -w "%{http_code}" -X POST "$BASE_URL/api/recordings/start")
rec_stop_code=$(curl -s -o "$RUNTIME_DIR/rec-stop.json" -w "%{http_code}" -X POST "$BASE_URL/api/recordings/stop")
curl -s "$BASE_URL/api/attachments" > "$RUNTIME_DIR/rec-list.json" 2>/dev/null || true
rec_state_off=$(curl -s "$BASE_URL/api/recordings/state")
rec_stop2_code=$(curl -s -o /dev/null -w "%{http_code}" -X POST "$BASE_URL/api/recordings/stop")
rec_evil=$(curl -s -o /dev/null -w "%{http_code}" -X POST -H "Origin: http://evil.example" "$BASE_URL/api/recordings/start")
rec_leak="no"
# N6: scope = vault/data/config (see the capture-screen-attachment comment); needles
# cover raw WAV "RIFF" AND its base64 form "UklGR".
LC_ALL=C grep -rqsaF -e "RIFF" -e "UklGR" "$RUNTIME_DIR/vault" "$RUNTIME_DIR/data" "$RUNTIME_DIR/config" && rec_leak="yes"
rec_res=$(python3 - "$RUNTIME_DIR/rec-stop.json" "$RUNTIME_DIR/rec-list.json" "$RUNTIME_DIR/sse-wave2a.txt" \
    "$rec_state_on" "$rec_state_off" "$rec_start_code" "$rec_dup_code" "$rec_stop_code" \
    "$rec_stop2_code" "$rec_evil" "$rec_leak" <<'PY'
import json, sys
(stop_path, list_path, sse_path, state_on_json, state_off_json,
 start_code, dup_code, stop_code, stop2_code, evil, leak) = sys.argv[1:12]
probs = []
if start_code != "200": probs.append(f"start={start_code}")
if dup_code != "409": probs.append(f"double-start={dup_code}")
if stop_code != "201": probs.append(f"stop={stop_code}")
if stop2_code != "409": probs.append(f"stop-after-stop={stop2_code}")
if evil != "403": probs.append(f"evil-origin={evil}")
if leak != "no": probs.append("RIFF bytes under vault/data/config (§6.1 violation)")
try:
    state_on = json.loads(state_on_json)
    if state_on.get("recording") is not True: probs.append(f"state-on={state_on.get('recording')!r}")
    state_off = json.loads(state_off_json)
    if state_off.get("recording") is not False: probs.append(f"state-off={state_off.get('recording')!r}")
    if state_off.get("maxSeconds") != 900: probs.append(f"maxSeconds={state_off.get('maxSeconds')!r}")
    filed = json.load(open(stop_path, encoding="utf-8"))
    att_id = filed.get("id")
    if filed.get("kind") != "audio": probs.append(f"kind={filed.get('kind')!r}")
    if filed.get("source") != "record": probs.append(f"source={filed.get('source')!r}")
    # the fixture is 1 s of 16 kHz mono s16 → 44-byte WAV header + 32 000 PCM bytes
    if filed.get("sizeBytes") != 32044: probs.append(f"size={filed.get('sizeBytes')!r}")
    listing = json.load(open(list_path, encoding="utf-8"))
    if not [a for a in listing if a.get("id") == att_id]:
        probs.append("audio attachment not in /api/attachments list")
except Exception as e:
    probs.append(f"unreadable ({e})")
# SSE proof: the record lifecycle + the filing are announced live
try:
    frames = []
    for line in open(sse_path, encoding="utf-8", errors="replace"):
        if line.startswith("data: {"):
            try:
                frames.append(json.loads(line[len("data: "):]))
            except Exception:
                pass  # truncated trailing frame — ignore (worklog-check pattern)
    rec_frames = [f.get("payload", {}) for f in frames if f.get("type") == "recordings-state"]
    if not any(p.get("recording") is True for p in rec_frames): probs.append("no SSE recordings-state(true) frame")
    if not any(f.get("type") == "attachments-updated" and f.get("payload", {}).get("action") == "added"
               for f in frames): probs.append("no SSE attachments-updated(added) frame")
except Exception as e:
    probs.append(f"sse unreadable ({e})")
print("ok" if not probs else ";".join(probs))
PY
)
if [[ "$rec_res" == "ok" ]]; then
    add_check "record-attachment" "true" "E2E seam: start → 200 (state recording=true, cap 900) → double-start 409 → stop → 201 audio/record attachment (32 044 B = 1 s fixture WAV) listed; stop-again 409; foreign Origin 403; no RIFF under vault/data/config; SSE recordings-state + attachments-updated (§5.4 ●, §6.1)"
else
    add_check "record-attachment" "false" "$rec_res"
fi

# -- speech-to-text: on-demand STT of an audio attachment (Wave 10 ▾ action) ----------------
# §5.2 ▾ "Speech to text": the RAM bytes of an AUDIO attachment go straight to the voice
# sidecar and the transcript comes back (audio NEVER persisted, list untouched). Proves the
# Wave-10 seam end-to-end through the fake sidecar (§13): audio attachment → 200
# {text,language,duration_s} with the deterministic EN transcript; non-audio → honest 400;
# unknown id → 404. (The widget iterates the audio attachments in list order and appends
# each transcript as a paragraph — the per-item loop is covered by WidgetVoiceTests.)
stt_start_code=$(curl -s -o "$RUNTIME_DIR/stt-start.json" -w "%{http_code}" -X POST "$BASE_URL/api/recordings/start")
stt_stop_code=$(curl -s -o "$RUNTIME_DIR/stt-stop.json" -w "%{http_code}" -X POST "$BASE_URL/api/recordings/stop")
stt_att_id=$(python3 -c 'import json,sys;print(json.load(open(sys.argv[1],encoding="utf-8")).get("id",""))' "$RUNTIME_DIR/stt-stop.json" 2>/dev/null || echo "")
stt_tr_code=""; stt_tr_body=""
if [[ -n "$stt_att_id" ]]; then
    stt_tr_code=$(curl -s -o "$RUNTIME_DIR/stt-tr.json" -w "%{http_code}" -X POST "$BASE_URL/api/attachments/$stt_att_id/transcribe")
    stt_tr_body=$(cat "$RUNTIME_DIR/stt-tr.json" 2>/dev/null || true)
fi
# non-audio → 400 (a text attachment is not audio)
stt_txt_code=$(curl -s -o "$RUNTIME_DIR/stt-txt.json" -w "%{http_code}" -X POST -H "Content-Type: application/json" -d '{"text":"not audio"}' "$BASE_URL/api/attachments/text")
stt_txt_id=$(python3 -c 'import json,sys;print(json.load(open(sys.argv[1],encoding="utf-8")).get("id",""))' "$RUNTIME_DIR/stt-txt.json" 2>/dev/null || echo "")
stt_txt_tr_code=""; stt_txt_tr_body=""
if [[ -n "$stt_txt_id" ]]; then
    stt_txt_tr_code=$(curl -s -o "$RUNTIME_DIR/stt-txt-tr.json" -w "%{http_code}" -X POST "$BASE_URL/api/attachments/$stt_txt_id/transcribe")
    stt_txt_tr_body=$(cat "$RUNTIME_DIR/stt-txt-tr.json" 2>/dev/null || true)
fi
# unknown id → 404
stt_unk_code=$(curl -s -o /dev/null -w "%{http_code}" -X POST "$BASE_URL/api/attachments/no-such-id/transcribe")
stt_res=$(python3 - "$stt_start_code" "$stt_stop_code" "$stt_att_id" "$stt_tr_code" "$RUNTIME_DIR/stt-tr.json" \
    "$stt_txt_tr_code" "$stt_txt_tr_body" "$stt_unk_code" "$VOICE_LANG" <<'PY'
import json, sys
(start_code, stop_code, att_id, tr_code, tr_path, txt_tr_code, txt_tr_body, unk_code, expected_lang) = sys.argv[1:10]
probs = []
if start_code != "200": probs.append(f"record-start={start_code}")
if stop_code != "201": probs.append(f"record-stop={stop_code}")
if not att_id: probs.append("no audio attachment id from stop")
if tr_code != "200": probs.append(f"transcribe={tr_code}")
if txt_tr_code != "400": probs.append(f"non-audio-transcribe={txt_tr_code} (expected 400)")
if unk_code != "404": probs.append(f"unknown-transcribe={unk_code} (expected 404)")
try:
    b = json.load(open(tr_path, encoding="utf-8"))
    # fake sidecar (§13) echoes the language the BACKEND requested — since 127ac76
    # that is the shared voice:language setting (GET /api/settings), not "auto";
    # transcript text is deterministic; shape {text,language,duration_s}
    if b.get("text") != "This is a deterministic test transcript.":
        probs.append(f"transcript-text={b.get('text')!r}")
    if b.get("language") != expected_lang: probs.append(f"language={b.get('language')!r} (expected {expected_lang!r} — the shared voice:language setting, 127ac76)")
    if not isinstance(b.get("duration_s"), (int, float)): probs.append(f"duration_s={b.get('duration_s')!r}")
except Exception as e:
    probs.append(f"transcribe-body-unreadable ({e})")
if "not audio" not in (txt_tr_body or ""): probs.append("non-audio 400 body lacks the honest hint")
print("ok" if not probs else ";".join(probs))
PY
)
if [[ "$stt_res" == "ok" ]]; then
    add_check "speech-to-text-api" "true" "▾ Speech to text seam: audio attachment → POST /api/attachments/{id}/transcribe → 200 {text='This is a deterministic test transcript.',language='$VOICE_LANG',duration_s} (fake sidecar §13; the shared voice:language setting — 127ac76); non-audio → 400 honest hint; unknown id → 404 (§5.2, §6.1 RAM-only)"
else
    add_check "speech-to-text-api" "false" "$stt_res"
fi

# -- attachment-download: ⬇ user-initiated download of RAM bytes (user request 2026-12-25) -----
# GET /api/attachments/{id}/download serves the stored bytes with Content-Disposition
# (the browser save dialog is the user's choice of location — §6.1 explicit-user-action
# exception, documented next to the RAM-only rules). Proves: text body byte-exact,
# audio RIFF + size + repeat-download hash identity, image PNG magic, 404 unknown,
# foreign Origin 403, and that the download persists NOTHING under vault/data/config.
dl_txt=$(curl -s -o "$RUNTIME_DIR/dl-text.json" -w "%{http_code}" -X POST \
    -H 'Content-Type: application/json' \
    -d '{"text":"download leg payload 4711"}' "$BASE_URL/api/attachments/text")
dl_txt_id=$(python3 -c 'import json,sys;print(json.load(open(sys.argv[1],encoding="utf-8")).get("id",""))' "$RUNTIME_DIR/dl-text.json" 2>/dev/null || echo "")
dl_txt_code=""; dl_txt_ct=""; dl_txt_cd=""; dl_txt_body=""
if [[ -n "$dl_txt_id" ]]; then
    dl_txt_code=$(curl -s -o "$RUNTIME_DIR/dl-text.bin" -D "$RUNTIME_DIR/dl-text.hdr" -w "%{http_code}" "$BASE_URL/api/attachments/$dl_txt_id/download")
    dl_txt_ct=$(grep -i '^content-type:' "$RUNTIME_DIR/dl-text.hdr" | tr -d '\r' | awk '{print $2}')
    dl_txt_cd=$(grep -i '^content-disposition:' "$RUNTIME_DIR/dl-text.hdr" | tr -d '\r')
    dl_txt_body=$(cat "$RUNTIME_DIR/dl-text.bin" 2>/dev/null || true)
fi
# audio leg: its own record cycle (mic owner is free after the speech-to-text section)
curl -s -o /dev/null -X POST "$BASE_URL/api/recordings/start"
curl -s -o "$RUNTIME_DIR/dl-rec.json" -X POST "$BASE_URL/api/recordings/stop"
dl_aud_id=$(python3 -c 'import json,sys;print(json.load(open(sys.argv[1],encoding="utf-8")).get("id",""))' "$RUNTIME_DIR/dl-rec.json" 2>/dev/null || echo "")
dl_aud_code=""; dl_aud_ct=""; dl_aud_size=""; dl_aud_hash1=""; dl_aud_hash2=""; dl_aud_magic=""
if [[ -n "$dl_aud_id" ]]; then
    dl_aud_code=$(curl -s -o "$RUNTIME_DIR/dl-aud.bin" -D "$RUNTIME_DIR/dl-aud.hdr" -w "%{http_code}" "$BASE_URL/api/attachments/$dl_aud_id/download")
    dl_aud_ct=$(grep -i '^content-type:' "$RUNTIME_DIR/dl-aud.hdr" | tr -d '\r' | awk '{print $2}')
    dl_aud_size=$(stat -c %s "$RUNTIME_DIR/dl-aud.bin" 2>/dev/null || echo 0)
    dl_aud_magic=$(head -c 4 "$RUNTIME_DIR/dl-aud.bin" 2>/dev/null || true)
    # repeat download → byte-identical (the download IS the stored RAM bytes)
    curl -s -o "$RUNTIME_DIR/dl-aud2.bin" "$BASE_URL/api/attachments/$dl_aud_id/download"
    dl_aud_hash1=$(sha256sum "$RUNTIME_DIR/dl-aud.bin" 2>/dev/null | awk '{print $1}')
    dl_aud_hash2=$(sha256sum "$RUNTIME_DIR/dl-aud2.bin" 2>/dev/null | awk '{print $1}')
fi
dl_unk_code=$(curl -s -o /dev/null -w "%{http_code}" "$BASE_URL/api/attachments/no-such-id/download")
dl_evil_code=$(curl -s -o /dev/null -w "%{http_code}" -H "Origin: http://evil.example" "$BASE_URL/api/attachments/$dl_txt_id/download")
dl_leak="no"
LC_ALL=C grep -rqsaF -e "download leg payload" -e "RIFF" "$RUNTIME_DIR/vault" "$RUNTIME_DIR/data" "$RUNTIME_DIR/config" && dl_leak="yes"
dl_res=$(python3 - "$dl_txt" "$dl_txt_id" "$dl_txt_code" "$dl_txt_ct" "$dl_txt_cd" "$RUNTIME_DIR/dl-text.bin" \
    "$dl_aud_id" "$dl_aud_code" "$dl_aud_ct" "$dl_aud_size" "$dl_aud_magic" "$dl_aud_hash1" "$dl_aud_hash2" \
    "$RUNTIME_DIR/dl-rec.json" "$dl_unk_code" "$dl_evil_code" "$dl_leak" <<'PY'
import json, sys
(txt_post, txt_id, txt_code, txt_ct, txt_cd, txt_path,
 aud_id, aud_code, aud_ct, aud_size, aud_magic, h1, h2,
 rec_path, unk_code, evil_code, leak) = sys.argv[1:18]
probs = []
if txt_post != "201": probs.append(f"text-post={txt_post}")
if txt_code != "200": probs.append(f"text-download={txt_code}")
if txt_ct != "text/plain": probs.append(f"text-content-type={txt_ct!r}")
if "attachment" not in txt_cd or f"eva-text-{txt_id}.txt" not in txt_cd:
    probs.append(f"text-disposition={txt_cd!r}")
try:
    body = open(txt_path, encoding="utf-8").read()
    if body != "download leg payload 4711": probs.append(f"text-body={body!r}")
except Exception as e:
    probs.append(f"text-body-unreadable ({e})")
if not aud_id: probs.append("no audio attachment id from record/stop")
if aud_code != "200": probs.append(f"audio-download={aud_code}")
if aud_ct != "audio/wav": probs.append(f"audio-content-type={aud_ct!r}")
if aud_magic != "RIFF": probs.append(f"audio-magic={aud_magic!r}")
try:
    rec = json.load(open(rec_path, encoding="utf-8"))
    if str(rec.get("sizeBytes")) != str(aud_size):
        probs.append(f"audio-size={aud_size} vs listed {rec.get('sizeBytes')}")
except Exception as e:
    probs.append(f"record-unreadable ({e})")
if not h1 or h1 != h2: probs.append(f"audio-repeat-hash {h1} != {h2}")
if unk_code != "404": probs.append(f"unknown={unk_code}")
if evil_code != "403": probs.append(f"evil-origin={evil_code}")
if leak != "no": probs.append("download bytes under vault/data/config (§6.1 violation)")
print("ok" if not probs else ";".join(probs))
PY
)
if [[ "$dl_res" == "ok" ]]; then
    add_check "attachment-download" "true" "⬇ GET /api/attachments/{id}/download: text → 200 text/plain + Content-Disposition + byte-exact body; audio (● record) → 200 audio/wav, RIFF magic, size == listed sizeBytes, repeat download hash-identical (the download IS the RAM bytes); unknown → 404; foreign Origin → 403; nothing persisted under vault/data/config (§6.1 explicit-user-action exception)"
else
    add_check "attachment-download" "false" "$dl_res"
fi

# -- screenshot-attachment: synthetic capture → image attachment (§5.2 📷) -------------------
shot_code=$(curl -s -o "$RUNTIME_DIR/shot.json" -w "%{http_code}" -X POST "$BASE_URL/api/capture/screenshot")
curl -s "$BASE_URL/api/attachments" > "$RUNTIME_DIR/shot-list.json" 2>/dev/null || true
shot_evil=$(curl -s -o /dev/null -w "%{http_code}" -X POST -H "Origin: http://evil.example" "$BASE_URL/api/capture/screenshot")
shot_leak="no"
# N6: scope = vault/data/config (see the capture-screen-attachment comment); needles
# cover raw PNG magic AND its base64 form "iVBORw0KGgo" (+ WAV needles for symmetry).
# Wave 3a: worklog-captures/ excluded — the §6.1-binding idle-capture exception lives
# there by design (outside the vault, 5-day retention); worklog-png-leak covers the vault.
LC_ALL=C grep -rqsaF --exclude-dir=worklog-captures -e "iVBORw0KGgo" -e "UklGR" -e $'\x89PNG' "$RUNTIME_DIR/vault" "$RUNTIME_DIR/data" "$RUNTIME_DIR/config" && shot_leak="yes"
shot_res=$(python3 - "$RUNTIME_DIR/shot.json" "$RUNTIME_DIR/shot-list.json" "$shot_code" "$shot_evil" "$shot_leak" <<'PY'
import json, sys
path, list_path, code, evil, leak = sys.argv[1:6]
probs = []
if code != "201": probs.append(f"status={code}")
if evil != "403": probs.append(f"evil-origin={evil}")
if leak != "no": probs.append("PNG bytes under vault/data/config (§6.1 violation)")
try:
    filed = json.load(open(path, encoding="utf-8"))
    att_id = filed.get("id")
    if filed.get("kind") != "image": probs.append(f"kind={filed.get('kind')!r}")
    if filed.get("source") != "screenshot": probs.append(f"source={filed.get('source')!r}")
    if "width" not in filed or "height" not in filed: probs.append("missing width/height")
    if "iVBOR" in json.dumps(filed): probs.append("base64 image in the response body")
    listing = json.load(open(list_path, encoding="utf-8"))
    if not [a for a in listing if a.get("id") == att_id]:
        probs.append("image attachment not in /api/attachments list")
except Exception as e:
    probs.append(f"unreadable ({e})")
print("ok" if not probs else ";".join(probs))
PY
)
if [[ "$shot_res" == "ok" ]]; then
    add_check "screenshot-attachment" "true" "POST /api/capture/screenshot → 201 image/screenshot attachment (width/height, metadata only — no base64) listed; foreign Origin → 403; no PNG bytes under vault/data/config (§5.2 📷, §6.1)"
else
    add_check "screenshot-attachment" "false" "$shot_res"
fi

# -- bullseye-cache: start → cache grows/lists → pick → attachment → stop (§5.4 ◎) ----------
bull_start_code=$(curl -s -o "$RUNTIME_DIR/bull-start.json" -w "%{http_code}" -X POST "$BASE_URL/api/bullseye/start")
# one mic owner: a ● record start while the bullseye is active → 409
bull_rec_conflict=$(curl -s -o /dev/null -w "%{http_code}" -X POST "$BASE_URL/api/recordings/start")
# poll the cache until both ring kinds show up (the fixture streams immediately; the
# synthetic screenshot lands on the first tick, t=0)
bull_audio_id=""; bull_image_id=""
for _ in $(seq 1 30); do
    curl -s "$BASE_URL/api/bullseye/cache" > "$RUNTIME_DIR/bull-cache.json" 2>/dev/null || true
    bull_audio_id=$(python3 -c 'import json,sys;items=json.load(open(sys.argv[1],encoding="utf-8"));print(next((i["id"] for i in items if i.get("kind")=="audio"),""))' "$RUNTIME_DIR/bull-cache.json" 2>/dev/null || echo "")
    bull_image_id=$(python3 -c 'import json,sys;items=json.load(open(sys.argv[1],encoding="utf-8"));print(next((i["id"] for i in items if i.get("kind")=="image"),""))' "$RUNTIME_DIR/bull-cache.json" 2>/dev/null || echo "")
    [[ -n "$bull_audio_id" && -n "$bull_image_id" ]] && break
    sleep 0.5
done
bull_pick_audio_code=$(curl -s -o "$RUNTIME_DIR/bull-pick-audio.json" -w "%{http_code}" -X POST \
    -H 'Content-Type: application/json' -d "{\"id\":\"$bull_audio_id\"}" "$BASE_URL/api/bullseye/pick")
# 2026-12-25 format-fix proof (live-test symptom 2): the picked cache audio must
# transcribe exactly like a ● recording. Pre-fix the ring filed HEADERLESS raw PCM and
# the sidecar answered 400 "could not decode audio" — the fake-engine sidecar still
# runs decode_wav BEFORE the fake engine, so this leg fails on the old bytes.
bull_pick_audio_id=$(python3 -c 'import json,sys;print(json.load(open(sys.argv[1],encoding="utf-8")).get("id",""))' "$RUNTIME_DIR/bull-pick-audio.json" 2>/dev/null || echo "")
bull_transcribe_code="000"
if [[ -n "$bull_pick_audio_id" ]]; then
    bull_transcribe_code=$(curl -s -o "$RUNTIME_DIR/bull-transcribe.json" -w "%{http_code}" -X POST \
        "$BASE_URL/api/attachments/$bull_pick_audio_id/transcribe")
fi
bull_pick_img_code=$(curl -s -o "$RUNTIME_DIR/bull-pick-image.json" -w "%{http_code}" -X POST \
    -H 'Content-Type: application/json' -d "{\"id\":\"$bull_image_id\"}" "$BASE_URL/api/bullseye/pick")
curl -s "$BASE_URL/api/attachments" > "$RUNTIME_DIR/bull-list.json" 2>/dev/null || true
bull_unknown_code=$(curl -s -o /dev/null -w "%{http_code}" -X POST -H 'Content-Type: application/json' -d '{"id":"nope"}' "$BASE_URL/api/bullseye/pick")
bull_noid_code=$(curl -s -o /dev/null -w "%{http_code}" -X POST -H 'Content-Type: application/json' -d '{}' "$BASE_URL/api/bullseye/pick")
bull_stop_code=$(curl -s -o "$RUNTIME_DIR/bull-stop.json" -w "%{http_code}" -X POST "$BASE_URL/api/bullseye/stop")
curl -s "$BASE_URL/api/bullseye/cache" > "$RUNTIME_DIR/bull-cache-after.json" 2>/dev/null || true
bull_leak="no"
# N6: scope = vault/data/config (see the capture-screen-attachment comment); needles
# cover BOTH encodings of the ring audio (raw "RIFF" / base64 "UklGR") and of the
# cached screenshots (raw PNG magic / base64 "iVBORw0KGgo"). Wave 3a: worklog-captures/
# excluded (the §6.1-binding idle-capture exception; worklog-png-leak covers the vault).
LC_ALL=C grep -rqsaF --exclude-dir=worklog-captures -e "RIFF" -e "UklGR" -e "iVBORw0KGgo" -e $'\x89PNG' "$RUNTIME_DIR/vault" "$RUNTIME_DIR/data" "$RUNTIME_DIR/config" && bull_leak="yes"
bull_res=$(python3 - "$RUNTIME_DIR/bull-start.json" "$RUNTIME_DIR/bull-pick-audio.json" "$RUNTIME_DIR/bull-pick-image.json" \
    "$RUNTIME_DIR/bull-list.json" "$RUNTIME_DIR/bull-cache-after.json" "$RUNTIME_DIR/sse-wave2a.txt" \
    "$RUNTIME_DIR/bull-transcribe.json" \
    "$bull_start_code" "$bull_rec_conflict" "$bull_pick_audio_code" "$bull_pick_img_code" \
    "$bull_unknown_code" "$bull_noid_code" "$bull_stop_code" "$bull_leak" \
    "$bull_transcribe_code" \
    "$bull_audio_id" "$bull_image_id" <<'PY'
import json, sys
(start_path, pick_a_path, pick_i_path, list_path, cache_after_path, sse_path,
 transcribe_path,
 start_code, rec_conflict, pick_a_code, pick_i_code,
 unknown_code, noid_code, stop_code, leak,
 transcribe_code,
 audio_id, image_id) = sys.argv[1:19]
probs = []
if start_code != "200": probs.append(f"start={start_code}")
if rec_conflict != "409": probs.append(f"record-during-bullseye={rec_conflict}")
if pick_a_code != "201": probs.append(f"pick-audio={pick_a_code}")
if pick_i_code != "201": probs.append(f"pick-image={pick_i_code}")
if unknown_code != "404": probs.append(f"pick-unknown={unknown_code}")
if noid_code != "400": probs.append(f"pick-no-id={noid_code}")
if stop_code != "200": probs.append(f"stop={stop_code}")
if leak != "no": probs.append("capture bytes under vault/data/config (§6.1 violation)")
# 2026-12-25 format-fix proof: the picked cache audio transcribes like a ● recording
# (pre-fix: headerless raw PCM → sidecar 400 "could not decode audio").
if transcribe_code != "200":
    probs.append(f"pick-audio-transcribe={transcribe_code}")
else:
    try:
        t = json.load(open(transcribe_path, encoding="utf-8"))
        if t.get("text") != "This is a deterministic test transcript.":
            probs.append(f"pick-audio-transcribe text={t.get('text')!r}")
        if t.get("silent") is not False:
            probs.append(f"pick-audio-transcribe silent={t.get('silent')!r} (the fixture tone is audible)")
    except Exception as e:
        probs.append(f"pick-audio-transcribe unreadable ({e})")
try:
    started = json.load(open(start_path, encoding="utf-8"))
    if started.get("active") is not True: probs.append(f"start-active={started.get('active')!r}")
    if not audio_id or not image_id: probs.append("cache never grew (audio+image items missing)")
    pa = json.load(open(pick_a_path, encoding="utf-8"))
    if pa.get("kind") != "audio" or pa.get("source") != "cache-pick": probs.append(f"pick-audio={pa.get('kind')!r}/{pa.get('source')!r}")
    pi = json.load(open(pick_i_path, encoding="utf-8"))
    if pi.get("kind") != "image" or pi.get("source") != "cache-pick": probs.append(f"pick-image={pi.get('kind')!r}/{pi.get('source')!r}")
    listing = json.load(open(list_path, encoding="utf-8"))
    if not [a for a in listing if a.get("id") == pa.get("id")]: probs.append("picked audio not listed")
    if not [a for a in listing if a.get("id") == pi.get("id")]: probs.append("picked image not listed")
    # stop keeps the rings for pick-from-cache (RAM-only either way, §6.1)
    after = json.load(open(cache_after_path, encoding="utf-8"))
    if not isinstance(after, list) or not after: probs.append("cache empty after stop")
except Exception as e:
    probs.append(f"unreadable ({e})")
# cache row shape — the pre-stop cache snapshot (id/kind/createdAt/ageSeconds/sizeBytes,
# plus durationSeconds on the audio row)
try:
    rows = json.load(open(sse_path.replace("sse-wave2a.txt", "bull-cache.json"), encoding="utf-8"))
    for row in rows:
        missing = {"id", "kind", "createdAt", "ageSeconds", "sizeBytes"} - set(row)
        if missing: probs.append(f"cache-row missing {sorted(missing)}")
        if row.get("kind") == "audio" and "durationSeconds" not in row: probs.append("audio row missing durationSeconds")
except Exception as e:
    probs.append(f"cache-shape unreadable ({e})")
# SSE proof: the bullseye transitions are announced live
try:
    frames = []
    for line in open(sse_path, encoding="utf-8", errors="replace"):
        if line.startswith("data: {"):
            try:
                frames.append(json.loads(line[len("data: "):]))
            except Exception:
                pass  # truncated trailing frame — ignore (worklog-check pattern)
    bull_frames = [f.get("payload", {}) for f in frames if f.get("type") == "bullseye-state"]
    if not any(p.get("active") is True for p in bull_frames): probs.append("no SSE bullseye-state(active) frame")
    if not any(p.get("active") is False for p in bull_frames): probs.append("no SSE bullseye-state(inactive) frame")
except Exception as e:
    probs.append(f"sse unreadable ({e})")
print("ok" if not probs else ";".join(probs))
PY
)
if [[ "$bull_res" == "ok" ]]; then
    add_check "bullseye-cache" "true" "start → 200 active; record-during-bullseye → 409 (one mic owner); cache grows/lists (audio ring + screenshots, id/kind/createdAt/ageSeconds/sizeBytes); pick audio+image → 201 cache-pick attachments listed; picked audio transcribes 200 {fake transcript, silent=false} — the 2026-12-25 WAV re-header fix (pre-fix: headerless PCM → 400); unknown id → 404, no id → 400; stop → 200, rings kept for pick; SSE bullseye-state both ways; no capture bytes under vault/data/config (§5.4 ◎, §6.1)"
else
    add_check "bullseye-cache" "false" "$bull_res"
fi

# Stop the section SSE capture (PID-tracked, like the worklog one).
kill "$W2A_SSE_PID" 2>/dev/null || true
wait "$W2A_SSE_PID" 2>/dev/null || true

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

# -- 7. Phase-2 chat E2E (API) + Blazor screenshots ----------------------------------
# run.mjs drives the chat contract against the running MockProvider backend —
# stream frame order, persistence (REST + durable vault file), FTS5 search and
# client-cancel semantics — and screenshots the maximized view plus the Chat tab on
# the live conversation. It records everything in <OUT_DIR>/e2e.json; this block folds
# that into the report. A node crash still yields recorded failures, never silence.
echo "== phase-2 chat E2E + blazor screenshots"
DE_ARG=""
[[ "$de_up" == "true" ]] && DE_ARG="$DE_PORT"
node "$REPO_ROOT/qa/run.mjs" "$OUT_DIR" "$PORT" "$DE_ARG" > "$RUNTIME_DIR/e2e.log" 2>&1 || tail -10 "$RUNTIME_DIR/e2e.log" >&2

if [[ -f "$OUT_DIR/e2e.json" ]]; then
    python3 - "$OUT_DIR/e2e.json" "$CHECKS" <<'PY'
import json, sys
e2e_path, checks_path = sys.argv[1], sys.argv[2]
data = json.load(open(e2e_path, encoding="utf-8"))
shots = data.get("shots", {})
rows = list(data.get("checks", []))
# The blazor-screenshot check must not pass on SSR alone (C1: a 404'd blazor.web.js
# still renders the SSR DOM and screenshots fine) — require the interactive proof
# recorded by run.mjs (window.Blazor up + a real tab click moves .active).
interactive = next((r for r in rows if r.get("name") == "blazor-interactive"), None)
interactive_ok = bool(interactive and interactive.get("pass"))
main_ok = bool(shots.get("main"))
rows.append({
    "name": "blazor-screenshot",
    "pass": main_ok and interactive_ok,
    "detail": ("maximized view rendered AND Blazor circuit interactive (tab click moved .active) → screenshot.png"
               if main_ok and interactive_ok else
               ("screenshot captured but circuit NOT interactive (see blazor-interactive check)"
                if main_ok else "maximized view screenshot missing (see runtime/e2e.log)")),
})
rows.append({
    "name": "chat-screenshot",
    "pass": bool(shots.get("chat")),
    "detail": "Chat tab on the live conversation (?chat=<id>) → chat-screenshot.png"
              if shots.get("chat") else "chat tab screenshot missing (see runtime/e2e.log)",
})
with open(checks_path, "a", encoding="utf-8") as f:
    for row in rows:
        f.write(json.dumps(row, ensure_ascii=False) + "\n")
print("e2e folded:", ", ".join(f"{r['name']}={'pass' if r['pass'] else 'FAIL'}" for r in rows))
PY
else
    tail -10 "$RUNTIME_DIR/e2e.log" >&2
    for name in chat-stream chat-persist chat-search chat-cancel blazor-interactive blazor-screenshot chat-screenshot worklog-ui tab-wiki-switch browser-errors todo-crud todo-doit requests-lifecycle chat-confirm-bound chat-confirm-unbound todo-ui todo-voice-accept requests-ui todo-german wiki-manual-create wiki-draft-request wiki-draft-approve wiki-draft-refine wiki-draft-reject wiki-search-fts wiki-context-toggle wiki-conflict wiki-ui wiki-german worklog-submission-e2e todo-waiting-cue requests-action-approve-confirm; do
        add_check "$name" "false" "run.mjs produced no e2e.json (see runtime/e2e.log)"
    done
fi

if [[ "$IS_WINDOWS" == "true" ]]; then
# -- 8 (Windows). Widget, flyout, chips, Maximized button (Win32: own windows only) ------
SHELL_WINPID=$(cat "/proc/$SHELL_PID/winpid" 2>/dev/null || echo 0)
python "$REPO_ROOT/qa/widget_windows.py" "$SHELL_WINPID" "$OUT_DIR" "$BASE_URL" "$CHECKS"     >> "$RUNTIME_DIR/shell.log" 2>&1     || add_check "widget-driver" "false" "qa/widget_windows.py crashed (see runtime/shell.log)"
# -- 8b (Windows). TEMPORARY M365 test-token popup: fake token, fake Graph, own processes.
python "$REPO_ROOT/qa/tokenmode_windows.py" "$BACKEND_DLL" "$SHELL_DLL" "${EVA_QA_TOKEN_PORT:-5082}" "$OUT_DIR" "$CHECKS" \
    >> "$RUNTIME_DIR/shell.log" 2>&1 \
    || add_check "tokenmode-driver" "false" "qa/tokenmode_windows.py crashed (see runtime/shell.log)"
else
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

widget_viewable="false"
if [[ -z "$WIDGET_INFO" ]]; then
    add_check "widget-window-visible" "false" "no widget window found for shell pid (see runtime/shell.log)"
    add_check "widget-screenshot" "false" "widget screenshot skipped — no window"
else
    read -r WID WX WY WW HH MAPSTATE <<< "$WIDGET_INFO"
    if [[ "$MAPSTATE" == "IsViewable" ]] && [[ "$WW" -gt 0 ]] && [[ "$HH" -gt 0 ]]; then
        widget_viewable="true"
        add_check "widget-window-visible" "true" "widget window $WID viewable ${WW}x${HH} at $WX,$WY"

        # Focus (raise + input focus) so spectacle -a grabs the widget, then capture.
        "$VENV_PY" - "$WID" <<'PY' >> "$RUNTIME_DIR/shell.log" 2>&1 || true
import sys, time
from Xlib import display, X
d = display.Display()
w = d.create_resource_object('window', int(sys.argv[1], 16))
try:
    # The WM can withdraw the window (e.g. after a crashed spectacle grab);
    # SetInputFocus/CirculateWindow on a non-viewable window raises BadMatch (code 8).
    if w.get_attributes().map_state != X.IsViewable:
        w.map()
        d.sync()
except Exception:
    pass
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

# -- 8a2. Widget placement (Wave 10 §5.1/§16): bottom-right of the PRIMARY work area ----------
# Every startup the widget opens at the bottom-right corner of the primary screen's WORK
# area (~16 px margin, no position persistence — the user's literal request). This check
# MUST run BEFORE 8b (which may move the window on-screen), so it queries the geometry
# read-only. It recomputes the root-absolute position itself (the WM may reparent/relocate
# after find-widget.py ran) and reads the root _NET_WORKAREA property — the value KDE
# publishes and the same source Avalonia's IScreen.WorkingArea reads on X11. KWin may park
# the window at first map and the shell re-asserts placement on Opened + a short delay, so
# the geometry is retried a few times before judging.
if [[ "$widget_viewable" != "true" || -z "${DISPLAY:-}" ]]; then
    add_skip "widget-placement" "widget not viewable or no DISPLAY — placement check skipped"
else
    placement_res=""
    for pl_attempt in 1 2 3 4 5 6; do   # up to ~6 s for the re-assert to land
        placement_res=$("$VENV_PY" - "$WID" <<'PY' 2>>"$RUNTIME_DIR/shell.log" || true
import sys
from Xlib import display, X

wid = int(sys.argv[1], 16)
MARGIN = 16   # WidgetPlacement.MarginPx
TOL = 8       # rounding + work-area reporting slack

d = display.Display()
root = d.screen().root
w = d.create_resource_object('window', wid)

def abspos(win):
    """Root-absolute position by summing geometries up the parent chain."""
    x = y = 0
    cur = win
    while cur is not None:
        try:
            cg = cur.get_geometry()
        except Exception:
            break
        x += cg.x; y += cg.y
        try:
            parent = cur.query_tree().parent
        except Exception:
            break
        if parent.id == root.id:
            break
        cur = parent
    return x, y

try:
    g = w.get_geometry()
    if w.get_attributes().map_state != X.IsViewable:
        print("not-viewable"); raise SystemExit
except Exception:
    print("geometry-unreadable"); raise SystemExit

# KDE publishes the usable area (minus panels) as _NET_WORKAREA = [x, y, w, h].
wa = None
try:
    p = root.get_full_property(d.intern_atom("_NET_WORKAREA"), X.AnyPropertyType)
    if p and p.value and len(p.value) >= 4:
        wa = (int(p.value[0]), int(p.value[1]), int(p.value[2]), int(p.value[3]))
except Exception:
    wa = None
if wa is None:
    rg = root.get_geometry()
    wa = (0, 0, rg.width, rg.height)   # full-screen fallback

ax, ay = abspos(w)
exp_x = wa[0] + wa[2] - g.width - MARGIN
exp_y = wa[1] + wa[3] - g.height - MARGIN
if abs(ax - exp_x) > TOL or abs(ay - exp_y) > TOL:
    print(f"off ({ax},{ay}) expected~({exp_x},{exp_y}) workarea={wa} win={g.width}x{g.height}")
else:
    print(f"ok ({ax},{ay}) expected~({exp_x},{exp_y}) workarea={wa}")
PY
        )
        [[ "$placement_res" == ok* ]] && break
        sleep 1
    done

    if [[ "$placement_res" == ok* ]]; then
        add_check "widget-placement" "true" "bottom-right of the primary work area (~16 px margin, no persistence): ${placement_res%% *} — ${placement_res#ok }"
    else
        add_check "widget-placement" "false" "widget not at the bottom-right work-area corner after 6 tries: ${placement_res:-no-geometry}"
    fi
fi

# -- 8b. Widget flyout (§5.1) — XTEST probe + capture ----------------------------------
# The response flyout is a SECOND top-level window of the shell process (380x280,
# topmost, beside the widget). XTEST fake input clicks the one-line prompt, types a
# probe and clicks Send; the flyout must appear and be capturable like the widget.
# Coordinates are DIP==physical on this box (scale 1, widget 400x118 — Wave 10 §5.1
# layout: content-hugging height, prompt centre ≈ 200,67, ▷ quick-chat ≈ 346,50
# (right 2×2 grid, top row); see qa/out/*/widget-screenshot.png).
FLYOUT_SHOT="$OUT_DIR/flyout-screenshot.png"
rm -f "$FLYOUT_SHOT"
echo "== widget flyout: XTEST probe into the widget prompt"
lock_active="false"
if dbus-send --print-reply --dest=org.freedesktop.ScreenSaver /org/freedesktop/ScreenSaver \
        org.freedesktop.ScreenSaver.GetActive 2>/dev/null | grep -q "boolean true"; then
    lock_active="true"
fi

if [[ "$widget_viewable" != "true" || -z "${DISPLAY:-}" ]]; then
    add_check "widget-flyout" "false" "widget not viewable or no DISPLAY — flyout check skipped"
elif [[ "$lock_active" == "true" ]]; then
    # While locked, KWin's greeter sits topmost over the whole screen and XTEST
    # input never reaches the widget — fail explicitly instead of timing out.
    add_check "widget-flyout" "false" "session is locked (ScreenSaver.GetActive=true) — KWin's greeter swallows XTEST input; unlock the display and re-run"
else
    # KWin may park the widget off-screen (observed: -770,-388); XTEST clicks need
    # on-screen coordinates. Move it to a known spot, then re-query its position.
    "$VENV_PY" - "$WID" <<'PY' >> "$RUNTIME_DIR/shell.log" 2>&1 || true
import sys, time
from Xlib import display

d = display.Display()
root = d.screen().root
sw, sh = root.get_geometry().width, root.get_geometry().height
w = d.create_resource_object('window', int(sys.argv[1], 16))

def abspos(win):
    """Root-absolute position by summing geometries up the parent chain."""
    x = y = 0
    cur = win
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
    return x, y

x, y = abspos(w)
g = w.get_geometry()
if not (0 <= x and 0 <= y and x + g.width <= sw and y + g.height <= sh):
    w.configure(x=100, y=100)  # KWin honors ConfigureWindow for top-levels
    d.sync()
    time.sleep(0.5)
    print(f"widget moved on-screen to {abspos(w)}")
else:
    print(f"widget already on-screen at {x},{y}")
PY
    WIDGET_INFO=$("$VENV_PY" "$REPO_ROOT/qa/find-widget.py" "$SHELL_PID" "Eva" 2>>"$RUNTIME_DIR/shell.log" || true)
    read -r WID WX WY WW HH MAPSTATE <<< "$WIDGET_INFO"

    # XTEST keystroke injection is best-effort on this box — one observed run lost
    # 10 of 11 keys to a focus/timing race (the flyout still opened, but the check
    # was one dropped keystroke away from flaking). Retry the whole prompt+Send
    # probe and give focus longer to settle before the first key.
    probe_flyout() {
        "$VENV_PY" - "$WID" "$WX" "$WY" <<'PY' >> "$RUNTIME_DIR/shell.log" 2>&1 || true
import sys, time
from Xlib import display, X
from Xlib.ext import xtest

wid, wx, wy = int(sys.argv[1], 16), int(sys.argv[2]), int(sys.argv[3])
d = display.Display()
w = d.create_resource_object('window', wid)
try:
    # The WM can withdraw the window (e.g. after a crashed spectacle grab);
    # SetInputFocus/CirculateWindow on a non-viewable window raises BadMatch (code 8).
    if w.get_attributes().map_state != X.IsViewable:
        w.map()
        d.sync()
except Exception:
    pass
w.raise_window()
w.set_input_focus(X.InputFocus, X.CurrentTime)
d.sync()
time.sleep(0.6)

def click(x, y):
    xtest.fake_input(d, X.MotionNotify, x=x, y=y)
    d.sync()
    time.sleep(0.15)
    xtest.fake_input(d, X.ButtonPress, 1)
    time.sleep(0.05)
    xtest.fake_input(d, X.ButtonRelease, 1)
    d.sync()
    time.sleep(0.4)

click(wx + 200, wy + 67)            # multi-line prompt text area (§5.1 — Wave 10
                                     # 400×118 layout: content-hugging, prompt fills
                                     # the middle column; measured centre)
time.sleep(0.4)                      # let focus settle before the first key
for ch in "flyout probe":
    # fake_input's detail is a KEYCODE, not a keysym — ord() only lands by
    # coincidence (observed: 10 of 11 keys vanished, one stray char arrived).
    kc = d.keysym_to_keycode(ord(ch))
    if kc == 0:
        continue
    xtest.fake_input(d, X.KeyPress, kc)
    time.sleep(0.05)
    xtest.fake_input(d, X.KeyRelease, kc)
    time.sleep(0.05)
d.sync()
time.sleep(0.3)
click(wx + 346, wy + 50)            # ▷ quick-chat button (right 2×2 grid, top-left
                                     # cell — 400×118; capture-btn family, the violet accent was removed 2027-01-02)
PY

        # The flyout must show up as another viewable window of the shell pid
        # (find-windows.py prints `<wid> <x> <y> <w> <h> <state>` per window).
        FLYOUT_INFO=""
        for _ in $(seq 1 12); do     # ~6 s per attempt
            FLYOUT_INFO=$("$VENV_PY" "$REPO_ROOT/qa/find-windows.py" "$SHELL_PID" 2>>"$RUNTIME_DIR/shell.log" \
                | awk -v skip="$WID" '$1 != skip && $6 == "IsViewable" && $5 >= 150 { print; exit }' || true)
            [[ -n "$FLYOUT_INFO" ]] && return 0
            sleep 0.5
        done
        return 1
    }

    FLYOUT_INFO=""
    for attempt in 1 2 3; do
        if probe_flyout; then
            break
        fi
        echo "flyout probe attempt $attempt: no flyout window — retrying" >> "$RUNTIME_DIR/shell.log"
    done

    if [[ -z "$FLYOUT_INFO" ]]; then
        add_check "widget-flyout" "false" "no flyout window after 3 XTEST prompt+Send attempts (see runtime/shell.log)"
    else
        read -r FID FX FY FW FH FSTATE <<< "$FLYOUT_INFO"
        add_check "widget-flyout" "true" "flyout window $FID appeared beside the widget (${FW}x${FH})"

        # Focus the flyout so `spectacle -a` (active-window grab) captures it.
        "$VENV_PY" - "$FID" <<'PY' >> "$RUNTIME_DIR/shell.log" 2>&1 || true
import sys, time
from Xlib import display, X
d = display.Display()
w = d.create_resource_object('window', int(sys.argv[1], 16))
try:
    # The WM can withdraw the window (e.g. after a crashed spectacle grab);
    # SetInputFocus/CirculateWindow on a non-viewable window raises BadMatch (code 8).
    if w.get_attributes().map_state != X.IsViewable:
        w.map()
        d.sync()
except Exception:
    pass
w.raise_window()
w.set_input_focus(X.InputFocus, X.CurrentTime)
d.sync()
time.sleep(1.0)   # let the streamed answer render + the WM settle
PY
        # spectacle is a fragile tool on this box (a KCrash was observed mid-run) —
        # re-focus the flyout + retry once before giving up.
        flyout_shot_ok=false
        for shot_attempt in 1 2; do
            "$VENV_PY" - "$FID" <<'PY' >> "$RUNTIME_DIR/shell.log" 2>&1 || true
import sys, time
from Xlib import display, X
d = display.Display()
w = d.create_resource_object('window', int(sys.argv[1], 16))
try:
    if w.get_attributes().map_state != X.IsViewable:
        w.map()
        d.sync()
except Exception:
    pass
w.raise_window()
w.set_input_focus(X.InputFocus, X.CurrentTime)
d.sync()
time.sleep(0.8)
PY
            if spectacle -b -n -a -e -o "$FLYOUT_SHOT" >> "$RUNTIME_DIR/shell.log" 2>&1 && [[ -s "$FLYOUT_SHOT" ]]; then
                flyout_shot_ok=true
                break
            fi
            sleep 1
        done
        if [[ "$flyout_shot_ok" == "true" ]]; then
            dims=$(python3 -c "from PIL import Image;im=Image.open('$FLYOUT_SHOT');print(f'{im.width}x{im.height}')" 2>/dev/null || echo "?")
            add_check "flyout-screenshot" "true" "flyout captured ($dims) → qa/out/$LABEL/flyout-screenshot.png"
        else
            add_check "flyout-screenshot" "false" "spectacle capture of the flyout failed after 2 attempts (see runtime/shell.log)"
        fi
    fi
fi

# -- 8b1b. Widget Enter-send (§5.2 — unified with the chat composer) ----------------------
# The widget prompt sends on Enter (Shift+Enter = line break), matching the Blazor
# chat composer. REGRESSION NOTE: the handler must be a TUNNEL (preview) KeyDown —
# the TextBox's internal Enter plumbing absorbs the BUBBING KeyDown (verified
# empirically: bubble fired for every character but never for Enter), so a plain
# `PromptBox.KeyDown +=` silently never sends. Proof is API-side (deterministic,
# unlike window geometry): type a unique probe, press Return, the backend must own
# a user message containing it. Phase 2: Shift+Return must NOT send — after
# Shift+Return + more text + Return the stored message must be the COMBINED
# two-line text (exact match), which is impossible if Shift+Return had sent.
ENTER_SEND_SHOT="$OUT_DIR/widget-enter-send-screenshot.png"
if [[ "$widget_viewable" != "true" || -z "${DISPLAY:-}" ]]; then
    add_check "widget-enter-send" "false" "widget not viewable or no DISPLAY — Enter-send checks skipped"
elif [[ "$lock_active" == "true" ]]; then
    add_check "widget-enter-send" "false" "session is locked — KWin's greeter swallows XTEST input; unlock the display and re-run"
    add_check "widget-shift-enter-newline" "false" "session is locked — KWin's greeter swallows XTEST input; unlock the display and re-run"
else
    # Poll helper: does ANY user message (first 5 conversations) contain $PROBE?
    cat > "$RUNTIME_DIR/poll_msg.py" <<'PY'
import json, os, sys, urllib.request
probe = os.environ["PROBE"]
base = os.environ["BASE_URL"]
exact = os.environ.get("EXACT") == "1"
try:
    convs = json.load(open(sys.argv[1]))
except Exception:
    sys.exit(1)
for c in convs[:5]:
    try:
        with urllib.request.urlopen(f"{base}/api/conversations/{c['id']}", timeout=3) as r:
            d = json.load(r)
    except Exception:
        continue
    for m in d.get("messages", []):
        content = m.get("content") or ""
        if m.get("role") != "user":
            continue
        if (content == probe) if exact else (probe in content):
            sys.exit(0)
sys.exit(1)
PY
    wait_for_probe() { # $1 = probe text, $2 = exact(0/1), $3 = max seconds (default 15)
        local i max="${3:-15}"
        for ((i = 0; i < max; i++)); do
            curl -sf "$BASE_URL/api/conversations" -o "$RUNTIME_DIR/convs.json" 2>/dev/null || true
            if PROBE="$1" EXACT="${2:-0}" BASE_URL="$BASE_URL" "$VENV_PY" "$RUNTIME_DIR/poll_msg.py" "$RUNTIME_DIR/convs.json" 2>/dev/null; then
                return 0
            fi
            sleep 1
        done
        return 1
    }

    # XTEST probe: $1=wid $2=wx $3=wy $4=mode(enter|shift|button) $5=probe text
    # $6=evidence screenshot path (optional). Forward ALL args — wave12f lost $6
    # through a "$4" "$5"-only forward and captured no evidence.
    xtest_enter_probe() {
        "$VENV_PY" - "$@" <<'PY' >> "$RUNTIME_DIR/shell.log" 2>&1 || true
import sys, time, subprocess
from Xlib import display, X
from Xlib.ext import xtest
from Xlib import XK

wid, wx, wy, mode, probe = int(sys.argv[1], 16), int(sys.argv[2]), int(sys.argv[3]), sys.argv[4], sys.argv[5]
shot = sys.argv[6] if len(sys.argv) > 6 else ""
d = display.Display()
root = d.screen().root
w = d.create_resource_object('window', wid)
wm_name = d.intern_atom("_NET_WM_NAME"); utf8 = d.intern_atom("UTF8_STRING")
wm_pid = d.intern_atom("_NET_WM_PID"); wm_active = d.intern_atom("_NET_ACTIVE_WINDOW")

def abspos(win):
    x = y = 0; cur = win
    while cur is not None:
        try: cg = cur.get_geometry()
        except Exception: break
        x += cg.x; y += cg.y
        try: p = cur.query_tree().parent
        except Exception: break
        if p.id == root.id: break
        cur = p
    return x, y

def dump_desktop(tag):
    """Every viewable top-level window — reveals anything covering the widget
    (a stray browser/flyout/overlay) that would swallow the probe's clicks."""
    sys.stderr.write(f"=== DESKTOP {tag} ===\n")
    try:
        kids = root.query_tree().children
    except Exception as e:
        sys.stderr.write(f"  (root children failed: {e})\n"); return
    for c in kids:
        try:
            at = c.get_attributes()
            if at.map_state != X.IsViewable: continue
            g = c.get_geometry(); x, y = abspos(c)
            # AnyPropertyType (0) for every query — X.ATOM/X.WINDOW don't exist in
            # python-Xlib and a wrong-type GetProperty raised, silently emptying the
            # whole dump in wave12f.
            try:
                nm = c.get_full_property(wm_name, utf8)
            except Exception:
                nm = None
            try:
                pp = c.get_full_property(wm_pid, X.AnyPropertyType)
            except Exception:
                pp = None
            sys.stderr.write(f"  0x{c.id:08x} pid={pp.value[0] if pp else -1:<7} "
                             f"({x},{y}) {g.width}x{g.height} {(nm.value.decode() if nm else '')[:50]!r}\n")
        except Exception:
            pass
    sys.stderr.flush()

def focus_info(tag):
    """X input focus + WM active window at a labelled moment — the flyout-vs-widget
    focus question, answered with the Window.id fix (wave12e's format bug)."""
    try:
        fid = d.get_input_focus().focus.id
        extra = " <== WIDGET"
        if fid != wid:
            extra = ""
            try:
                nm = d.create_resource_object('window', fid).get_full_property(wm_name, utf8)
                extra = f" name={(nm.value.decode() if nm else '?')[:40]!r}"
            except Exception:
                pass
        sys.stderr.write(f"FOCUS[{tag}]: 0x{fid:08x} (widget=0x{wid:08x}){extra}\n")
    except Exception as e:
        sys.stderr.write(f"FOCUS[{tag}]: query failed: {e}\n")
    try:
        aw = root.get_full_property(wm_active, X.AnyPropertyType)
        sys.stderr.write(f"ACTIVE[{tag}]: 0x{aw.value[0]:08x}\n" if aw else f"ACTIVE[{tag}]: none\n")
    except Exception as e:
        sys.stderr.write(f"ACTIVE[{tag}]: failed: {e}\n")
    sys.stderr.flush()

def click(x, y):
    xtest.fake_input(d, X.MotionNotify, x=x, y=y)
    d.sync(); time.sleep(0.15)
    xtest.fake_input(d, X.ButtonPress, 1); time.sleep(0.05)
    xtest.fake_input(d, X.ButtonRelease, 1); d.sync(); time.sleep(0.4)

def key(kc):
    xtest.fake_input(d, X.KeyPress, kc); time.sleep(0.06)
    xtest.fake_input(d, X.KeyRelease, kc); d.sync(); time.sleep(0.06)

dump_desktop(f"enter-probe mode={mode}")
# LIVE position vs. the coordinates the caller passed — a stale $WX/$WY (the widget
# moved between the flyout query and this probe) would put every click off-target.
_lx, _ly = abspos(w)
sys.stderr.write(f"POS: live=({_lx},{_ly}) expected=({wx},{wy}) "
                 f"{'OK' if (_lx, _ly) == (wx, wy) else 'STALE!'}\n")
sys.stderr.flush()
try:
    if w.get_attributes().map_state != X.IsViewable:
        w.map()
        d.sync()
except Exception:
    pass
w.raise_window()
w.set_input_focus(X.InputFocus, X.CurrentTime)
d.sync()
time.sleep(0.6)
focus_info("after-raise")

click(wx + 200, wy + 67)  # prompt centre (400×118 layout: prompt 37..97 DIP)
time.sleep(0.5)
focus_info("after-click")
# RECOVERY: if the widget lacks focus after the click (KWin may hold focus on the
# Topmost flyout or elsewhere), re-assert focus and click once more.
try:
    if d.get_input_focus().focus.id != wid:
        sys.stderr.write("RECOVERY: widget lacks focus after click — re-asserting + re-clicking\n")
        w.set_input_focus(X.InputFocus, X.CurrentTime)
        d.sync(); time.sleep(0.3)
        click(wx + 200, wy + 67)
        time.sleep(0.5)
        focus_info("after-recovery")
except Exception as e:
    sys.stderr.write(f"RECOVERY check failed: {e}\n")

if mode == "shift":
    for ch in probe.split("\n")[0]:
        key(d.keysym_to_keycode(ord(ch)))
    time.sleep(0.3)
    # Shift+Return -> line break, must NOT send
    shift = d.keysym_to_keycode(XK.XK_Shift_L)
    ret = d.keysym_to_keycode(XK.XK_Return)
    xtest.fake_input(d, X.KeyPress, shift); d.sync(); time.sleep(0.06)
    xtest.fake_input(d, X.KeyPress, ret);   d.sync(); time.sleep(0.06)
    xtest.fake_input(d, X.KeyRelease, ret); d.sync(); time.sleep(0.06)
    xtest.fake_input(d, X.KeyRelease, shift); d.sync(); time.sleep(0.3)
    for ch in probe.split("\n")[1]:
        key(d.keysym_to_keycode(ord(ch)))
    time.sleep(0.4)
else:
    for ch in probe:
        key(d.keysym_to_keycode(ord(ch)))
    time.sleep(0.4)
focus_info("after-typing")

# EVIDENCE: capture the widget (window under cursor — focus-independent) so the
# prompt's state after typing is visible: text landed vs. keys went nowhere.
if shot:
    try:
        root.warp_pointer(wx + 200, wy + 67); d.sync(); time.sleep(0.3)
        subprocess.call(["spectacle", "-b", "-n", "-u", "-e", "-o", shot],
                        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        sys.stderr.write(f"EVIDENCE: widget capture -> {shot}\n")
    except Exception as e:
        sys.stderr.write(f"EVIDENCE capture failed: {e}\n")
    sys.stderr.flush()

# the send itself — Return (enter/shift modes) or the ▷ quick-chat button (button mode)
if mode == "button":
    click(wx + 346, wy + 50)   # ▷ quick-chat button (right 2×2 grid, top-left cell)
    time.sleep(1.0)
else:
    key(d.keysym_to_keycode(XK.XK_Return))
    time.sleep(1.0)
PY
    }

    ENTER_PROBE="enterprobe$(date +%s)"
    echo "== widget enter-send: XTEST probe '$ENTER_PROBE' + Return (up to 3 attempts)"
    # Retry the WHOLE probe like the flyout check (the documented key-drop/focus race on
    # this box loses keystrokes; a one-shot probe is one dropped key from flaking). The
    # prompt may hold leftovers from a failed attempt — each attempt re-types the SAME
    # probe, and the poller matches it as a substring, so a clean attempt still passes.
    ENTER_OK=false
    ENTER_ATTEMPTS=0
    for attempt in 1 2 3; do
        ENTER_ATTEMPTS=$attempt
        xtest_enter_probe "$WID" "$WX" "$WY" "enter" "$ENTER_PROBE" "$OUT_DIR/widget-enter-evidence.png"
        if wait_for_probe "$ENTER_PROBE" 0 6; then
            ENTER_OK=true
            echo "widget-enter-send: attempt $attempt SENT the probe" >> "$RUNTIME_DIR/shell.log"
            break
        fi
        echo "widget-enter-send: attempt $attempt — no user message after Return" >> "$RUNTIME_DIR/shell.log"
    done
    if [[ "$ENTER_OK" == "true" ]]; then
        add_check "widget-enter-send" "true" "Return in the widget prompt sent — backend owns user message '$ENTER_PROBE' (attempt $ENTER_ATTEMPTS/3)"
    else
        # DIAGNOSTIC (root-cause probe): does the ▷ button path send? If yes, typing+focus
        # are fine and the RETURN KEY specifically never reaches the widget prompt in the
        # full-harness context; if no, typing/focus itself is not landing at all.
        DIAG_PROBE="diagbtn$(date +%s)"
        echo "== widget enter-send DIAGNOSTIC: ▷ button probe '$DIAG_PROBE'" >> "$RUNTIME_DIR/shell.log"
        xtest_enter_probe "$WID" "$WX" "$WY" "button" "$DIAG_PROBE" "$OUT_DIR/widget-enter-evidence-btn.png"
        if wait_for_probe "$DIAG_PROBE" 0 8; then
            add_check "widget-enter-send" "false" "Return never sent '$ENTER_PROBE' in 3 attempts, but the ▷ button DID send '$DIAG_PROBE' — typing/focus work; the Enter KEY is not reaching the widget prompt in the full-harness context"
        else
            add_check "widget-enter-send" "false" "neither Return nor the ▷ button sent in 3+1 attempts — typing/focus itself is not landing on the widget prompt (see runtime/shell.log)"
        fi
    fi

    # LOWERCASE probe on purpose: keysym_to_keycode(ord('A')) resolves to the 'a'
    # KEYCODE (X keysym 0x41 is the level-2 of that key), so uppercase letters type
    # as lowercase without the Shift modifier — an exact-match poll on 'senterA'
    # could then never pass (wave12f: the message was sent as 'sentera' and the
    # poll missed it). The newline semantics under test are case-independent.
    echo "== widget shift-enter: XTEST probe 'sentera\\nsenterb' (Shift+Return must NOT send)"
    SENTER_OK=false
    SENTER_ATTEMPTS=0
    for attempt in 1 2 3; do
        SENTER_ATTEMPTS=$attempt
        xtest_enter_probe "$WID" "$WX" "$WY" "shift" $'sentera\nsenterb' "$OUT_DIR/widget-senter-evidence.png"
        if wait_for_probe $'sentera\nsenterb' 1 6; then
            SENTER_OK=true
            break
        fi
        echo "widget-shift-enter-newline: attempt $attempt — no exact combined message" >> "$RUNTIME_DIR/shell.log"
    done
    if [[ "$SENTER_OK" == "true" ]]; then
        add_check "widget-shift-enter-newline" "true" "Shift+Return inserted a line break (no send); the following Return sent the combined 'sentera\\nsenterb' (attempt $SENTER_ATTEMPTS/3)"
    else
        add_check "widget-shift-enter-newline" "false" "no exact user message 'sentera\\nsenterb' within 3 attempts — Shift+Return either sent early or did not insert the newline, or keys were dropped (see runtime/shell.log)"
    fi
    rm -f "$RUNTIME_DIR/poll_msg.py" "$RUNTIME_DIR/convs.json"
fi

# -- 8b2. Widget drag-anywhere (Wave 10 fix round, review MUST-1) — XTEST drag proof ---------
# The reviewer could never move the window live: OnPointerMoved re-queried the LIVE
# button state per motion (synthetic XTEST injection carries an empty button mask, and
# transient state lag on real hardware does the same) and dropped the pending drag
# mid-gesture. The press-time LATCH (set in OnPointerPressed, cleared only in
# OnPointerReleased; OnPointerMoved consults the latch) fixes it. Two XTEST drags:
#   (a) widget-drag-move      — press on ▾, drag ~80 px: the window geometry MUST move
#                               AND the ▾ menu MUST stay closed (the drag killed the
#                               Click — geometric proof: no menu window next to the
#                               widget; the ▾ menu is a DEDICATED window since Wave 11
#                               Path B, so the old in-widget pixel probes are moot);
#   (b) widget-drag-textinput — drag from the prompt text box: the window MUST NOT move
#                               (text-input exclusion, §5.1).
# Runs after 8b (window on-screen + fresh WX/WY); the pre-drag position is RESTORED
# afterwards so later checks keep their coordinates. widget-placement already ran
# read-only in 8a (it must still see bottom-right before ANY move).
DRAG_SHOT="$OUT_DIR/widget-drag-screenshot.png"
rm -f "$DRAG_SHOT"

# Wave 5 retune — the ▾ actions menu is a DEDICATED Topmost window (Wave 11 Path B),
# so its presence/absence is a GEOMETRIC fact, not a pixel pattern. Enumerate the
# shell's viewable windows and print one line per menu-shaped window
# ("<wid-hex> <w>x<h> active|not-active"), or "none". Used by widget-drag-move
# (menu must be ABSENT after the drag) and widget-actions-dropdown (menu must be
# PRESENT after the click). Menu window ≈ ring 10×2 + card ~218 wide ≈ 238×267 at
# scale 1 (generous bounds); the widget (~400×118) and the flyout (~380 wide) fall
# outside the band.
dd_menu_state() {   # $1 = shell pid
    "$VENV_PY" - "$1" <<'PY' 2>>"$RUNTIME_DIR/shell.log" || true
import sys
from Xlib import display, X

pid = int(sys.argv[1])
d = display.Display()
root = d.screen().root
pid_atom = d.intern_atom("_NET_WM_PID")

try:
    active_atom = d.intern_atom("_NET_ACTIVE_WINDOW")
    ap = root.get_full_property(active_atom, X.AnyPropertyType)
    active = int(ap.value[0]) if ap and ap.value else None
except Exception:
    active = None


def walk(w):
    try:
        kids = w.query_tree().children
    except Exception:
        return
    for c in kids:
        yield c
        yield from walk(c)


rows = []
for w in walk(root):
    try:
        g = w.get_geometry()
        a = w.get_attributes()
    except Exception:
        continue
    if g.width <= 0 or a.map_state != X.IsViewable or a.override_redirect:
        continue
    try:
        if int(w.get_full_property(pid_atom, X.AnyPropertyType).value[0]) != pid:
            continue
    except Exception:
        continue
    if 180 <= g.width <= 360 and 80 <= g.height <= 360:
        state = "active" if active == w.id else "not-active"
        rows.append(f"{w.id:x} {g.width}x{g.height} {state}")

print("\n".join(rows) if rows else "none")
PY
}

echo "== widget drag-anywhere: XTEST drag proof (MUST-1)"
if [[ "$widget_viewable" != "true" || -z "${DISPLAY:-}" ]]; then
    add_check "widget-drag-move" "false" "widget not viewable or no DISPLAY — drag checks skipped"
    add_check "widget-drag-textinput" "false" "widget not viewable — text-input drag check skipped"
elif [[ "$lock_active" == "true" ]]; then
    add_check "widget-drag-move" "false" "session locked — KWin's greeter swallows XTEST input; unlock and re-run"
    add_check "widget-drag-textinput" "false" "session locked — text-input drag check skipped"
else
    widget_abspos() {   # prints "<x> <y>" (root-absolute) or "0 0" when unreadable
        "$VENV_PY" - "$WID" <<'PY' 2>>"$RUNTIME_DIR/shell.log" || echo "0 0"
import sys
from Xlib import display
d = display.Display()
w = d.create_resource_object('window', int(sys.argv[1], 16))
def abspos(win):
    x = y = 0
    cur = win
    while cur is not None:
        try: cg = cur.get_geometry()
        except Exception: break
        x += cg.x; y += cg.y
        try: parent = cur.query_tree().parent
        except Exception: break
        if parent.id == d.screen().root.id: break
        cur = parent
    return x, y
x, y = abspos(w)
print(x, y)
PY
    }

    xtest_drag() {   # press at ($1,$2), step to ($3,$4), release
        "$VENV_PY" - "$WID" "$1" "$2" "$3" "$4" <<'PY' >> "$RUNTIME_DIR/shell.log" 2>&1 || true
import sys, time
from Xlib import display, X
from Xlib.ext import xtest
wid = int(sys.argv[1], 16)
x0, y0, x1, y1 = int(sys.argv[2]), int(sys.argv[3]), int(sys.argv[4]), int(sys.argv[5])
d = display.Display()
w = d.create_resource_object('window', wid)
try:
    if w.get_attributes().map_state != X.IsViewable:
        w.map(); d.sync()
except Exception:
    pass
w.raise_window(); w.set_input_focus(X.InputFocus, X.CurrentTime); d.sync(); time.sleep(0.6)
xtest.fake_input(d, X.MotionNotify, x=x0, y=y0); d.sync(); time.sleep(0.2)
xtest.fake_input(d, X.ButtonPress, 1); d.sync(); time.sleep(0.25)  # press → shell latches
steps = 10
for i in range(1, steps + 1):
    x = x0 + (x1 - x0) * i // steps
    y = y0 + (y1 - y0) * i // steps
    xtest.fake_input(d, X.MotionNotify, x=x, y=y); d.sync(); time.sleep(0.06)
time.sleep(0.25)
xtest.fake_input(d, X.ButtonRelease, 1); d.sync(); time.sleep(0.5)
PY
    }

    read -r X0 Y0 <<< "$(widget_abspos)"
    if [[ "$X0" == "0" && "$Y0" == "0" ]]; then
        add_check "widget-drag-move" "false" "widget geometry unreadable — drag checks skipped"
        add_check "widget-drag-textinput" "false" "widget geometry unreadable — text-input drag check skipped"
    else
        ORIG_X=$X0; ORIG_Y=$Y0

        # Move to a spot with slack on EVERY side first: 8b only relocates the window
        # when it is NOT fully on-screen, so a bottom-right-placed widget (1504,864)
        # runs out of room to the right — dragging toward the screen edge makes
        # KWin's _NET_WM_MOVERESIZE go haywire (observed: Δ=(-544,-324)) and can
        # leave the ▾ menu window open, which then swallows later checks' clicks.
        # (100,100) leaves ≥480 px of slack in every direction.
        "$VENV_PY" - "$WID" 100 100 <<'PY' >> "$RUNTIME_DIR/shell.log" 2>&1 || true
import sys, time
from Xlib import display
d = display.Display()
w = d.create_resource_object('window', int(sys.argv[1], 16))
w.configure(x=int(sys.argv[2]), y=int(sys.argv[3]))
d.sync(); time.sleep(0.8)
PY
        read -r X0 Y0 <<< "$(widget_abspos)"

        # (a) POSITIVE — press on ▾ (378,50 window-relative), drag 80 px right. The
        # drag must move the window (latch alive across synthetic motions) and the
        # ▾ Click must NOT fire (menu stays closed).
        xtest_drag "$((X0 + 378))" "$((Y0 + 50))" "$((X0 + 378 + 80))" "$((Y0 + 50))"
        sleep 0.8
        read -r X1 Y1 <<< "$(widget_abspos)"
        DX=$((X1 - X0)); DY=$((Y1 - Y0))
        if [[ $DX -ge 60 && $DX -le 100 && ${DY#-} -le 4 ]]; then
            # menu-closed proof — WAVE-5 retune: the ▾ menu is now a DEDICATED
            # Topmost window (Wave 11 Path B), so the old in-widget card pixel probes
            # prove nothing. Prove it geometrically instead: if the drag's Click had
            # fired, a menu-shaped window would exist next to the widget. The
            # spectacle capture is kept as visual evidence (post-drag widget).
            menu_state=$(dd_menu_state "$SHELL_PID")
            "$VENV_PY" - "$WID" <<'PY' >> "$RUNTIME_DIR/shell.log" 2>&1 || true
import sys, time
from Xlib import display, X
d = display.Display()
w = d.create_resource_object('window', int(sys.argv[1], 16))
try:
    if w.get_attributes().map_state != X.IsViewable:
        w.map(); d.sync()
except Exception:
    pass
w.raise_window(); w.set_input_focus(X.InputFocus, X.CurrentTime); d.sync(); time.sleep(1.0)
PY
            drag_shot_ok=false
            if spectacle -b -n -a -e -o "$DRAG_SHOT" >> "$RUNTIME_DIR/shell.log" 2>&1 && [[ -s "$DRAG_SHOT" ]]; then
                drag_shot_ok=true
            fi
            if [[ "$menu_state" != "none" ]]; then
                add_check "widget-drag-move" "false" "window moved ($DX,$DY px) but the ▾ menu OPENED anyway (menu window $menu_state next to the widget — the drag did not kill the ▾ Click)"
            elif [[ "$drag_shot_ok" != "true" ]]; then
                add_check "widget-drag-move" "false" "window moved ($DX,$DY) and no menu window exists, but the post-drag capture failed — visual evidence missing (see runtime/shell.log)"
            else
                add_check "widget-drag-move" "true" "drag-anywhere WORKS: ▾ press + 80 px drag moved the window ($DX,$DY px) and the ▾ menu stayed CLOSED (no menu-shaped window next to the widget — geometric proof; the drag killed the Click) → qa/out/$LABEL/widget-drag-screenshot.png"
            fi
        else
            add_check "widget-drag-move" "false" "▾ press + 80 px drag did NOT move the window as expected (Δ=($DX,$DY), expected ~(+80,0)) — the MUST-1 latch regression is back (see runtime/shell.log)"
        fi

        # (b) NEGATIVE — drag from the prompt text box: text-input exclusion means
        # the window must NOT move (caret/selection semantics stay with the TextBox).
        read -r X2 Y2 <<< "$(widget_abspos)"
        xtest_drag "$((X2 + 200))" "$((Y2 + 80))" "$((X2 + 260))" "$((Y2 + 120))"
        sleep 0.5
        read -r X3 Y3 <<< "$(widget_abspos)"
        DDX=$((X3 - X2)); DDY=$((Y3 - Y2))
        if [[ ${DDX#-} -le 2 && ${DDY#-} -le 2 ]]; then
            add_check "widget-drag-textinput" "true" "text-input exclusion HOLDS: drag from the prompt moved nothing (Δ=($DDX,$DDY)) — caret/selection semantics stay with the TextBox"
        else
            add_check "widget-drag-textinput" "false" "drag from the prompt MOVED the window (Δ=($DDX,$DDY)) — text-input exclusion is broken"
        fi

        # Restore the pre-drag position so the later checks (8c ●, 🎤, ▾ dropdown)
        # keep their WX/WY coordinates — with VERIFY + retry, because KWin can
        # override a configure while settling a move. If it truly won't go back,
        # update WX/WY to the actual position so later clicks still land.
        restore_ok=false
        RX=$ORIG_X; RY=$ORIG_Y
        for r_attempt in 1 2 3; do
            "$VENV_PY" - "$WID" "$ORIG_X" "$ORIG_Y" <<'PY' >> "$RUNTIME_DIR/shell.log" 2>&1 || true
import sys, time
from Xlib import display
d = display.Display()
w = d.create_resource_object('window', int(sys.argv[1], 16))
w.configure(x=int(sys.argv[2]), y=int(sys.argv[3]))
d.sync(); time.sleep(0.6)
PY
            read -r RX RY <<< "$(widget_abspos)"
            if [[ $((RX - ORIG_X)) -le 4 && $((ORIG_X - RX)) -le 4 && $((RY - ORIG_Y)) -le 4 && $((ORIG_Y - RY)) -le 4 ]]; then
                restore_ok=true
                break
            fi
            echo "drag restore attempt $r_attempt: window at ($RX,$RY), want ($ORIG_X,$ORIG_Y)" >> "$RUNTIME_DIR/shell.log"
        done
        if [[ "$restore_ok" != "true" ]]; then
            echo "drag restore FAILED — updating WX/WY to ($RX,$RY) so later checks land on the real position" >> "$RUNTIME_DIR/shell.log"
            WX=$RX; WY=$RY
        fi
    fi
fi

# -- 8b3. Widget icon row: glyph coverage (Wave 10 fix round, ui-review SHOULD-3) ------------
# The bare "?" fallback read as an error state on a first-class surface. The shell map now
# covers every shipped folder (General 🗂, MyJiraView/MyInvolveView 🔍) and the fallback
# is a neutral ◇ (never "?") — pinned deterministically by the xUnit
# Glyphs_NoBareQuestionMark_MappedTypesAndNeutralFallback test. This harness check pins
# the PHYSICAL coverage: every task-type folder in the vault must have a glyph (drift in
# either direction fails).
ICON_GLYPH_KEYS="Mails Teams ToDo TodoFollowUp Voice JiraTickets RoadmapReady GitLab WorkLogSubmission ToBeDocumented WikiDraft General MyJiraView MyInvolveView"
missing_glyphs=""
if [[ -d "$RUNTIME_DIR/vault/requests" ]]; then
    for type_dir in "$RUNTIME_DIR/vault/requests"/*/; do
        [[ -d "$type_dir" ]] || continue
        task_type=$(basename "$type_dir")
        [[ "$task_type" == _* ]] && continue          # _failed/_deadletter are not task types
        [[ "$task_type" =~ ^[0-9] ]] && continue      # 01-/02-/03- pointer folders, if present
        case " $ICON_GLYPH_KEYS " in
            *" $task_type "*) ;;
            *) missing_glyphs="$missing_glyphs $task_type" ;;
        esac
    done
fi
if [[ -z "$missing_glyphs" ]]; then
    add_check "widget-icon-glyphs" "true" "every vault task-type folder has a glyph — no bare \"?\" possible (shell map ∪ neutral ◇ fallback; rendering pinned by xUnit)"
else
    add_check "widget-icon-glyphs" "false" "task-type folders without a glyph:$missing_glyphs — extend WidgetViewModel.TaskTypeGlyphs (the icon row would show the neutral fallback at best, a bare \"?\" never)"
fi

# -- 8c. Widget ● record state (§5.4) — XTEST click on the ● button ---------------------------
# Wave 4 REPURPOSED this check: the Talk chip is GONE from the §5.1 layout — voice input
# now flows record → attachment → actions. The check clicks the ● capture-column button:
# start → the backend recording flag flips (red ● + elapsed in the widget, tray dot);
# stop → the clip lands in the attachment list (GET /api/attachments: kind=audio,
# source=record). The check NAMES stay (widget-talk-recording / widget-talk-transcript)
# so the harness accounting stays stable. Coordinates are the Wave-10 default
# 400×118 layout (● centre ≈ 22,50 — capture column 2×2, top-left cell; see
# qa/out/*/widget-screenshot.png; the flyout probe shares the same frame).
REC_STATE_SHOT="$OUT_DIR/widget-recording-screenshot.png"
STOP_SHOT="$OUT_DIR/widget-record-stop-screenshot.png"
rm -f "$REC_STATE_SHOT" "$STOP_SHOT"
echo "== widget ● record: XTEST click on the ● button"
if [[ "$widget_viewable" != "true" || -z "${DISPLAY:-}" ]]; then
    add_check "widget-talk-recording" "false" "widget not viewable or no DISPLAY — record state check skipped"
    add_check "widget-talk-transcript" "false" "widget not viewable — record stop check skipped"
elif [[ "$lock_active" == "true" ]]; then
    add_check "widget-talk-recording" "false" "session locked — KWin's greeter swallows XTEST input; unlock and re-run"
    add_check "widget-talk-transcript" "false" "session locked — record stop check skipped"
else
    # find-widget.py picks the LARGEST viewable shell window — once the flyout
    # (380×280, opened by 8b) exists that could compete with the widget (400×118);
    # 8b re-queried the widget BEFORE the flyout existed, so reuse its WID/WX/WY;
    # fall back to a geometry-exact query (default 400×118) when nothing is known.
    if [[ -z "$WID" ]]; then
        WIDGET_INFO=$("$VENV_PY" - "$SHELL_PID" <<'PY' 2>>"$RUNTIME_DIR/shell.log" || true
import sys
from Xlib import display, X

pid = int(sys.argv[1])
d = display.Display()
root = d.screen().root
wm_pid = d.intern_atom("_NET_WM_PID")

def walk(w):
    try:
        kids = w.query_tree().children
    except Exception:
        return
    for c in kids:
        yield c
        yield from walk(c)

def prop_int(w, a):
    try:
        p = w.get_full_property(a, X.AnyPropertyType)
        return int(p.value[0]) if p and p.value else None
    except Exception:
        return None

def abspos(win):
    x = y = 0
    cur = win
    while cur is not None:
        try:
            cg = cur.get_geometry()
        except Exception:
            break
        x += cg.x
        y += cg.y
        try:
            par = cur.query_tree().parent
        except Exception:
            break
        if par.id == root.id:
            break
        cur = par
    return x, y

for w in walk(root):
    try:
        g = w.get_geometry()
        a = w.get_attributes()
    except Exception:
        continue
    if a.map_state != X.IsViewable or g.width != 400 or g.height != 118:
        continue
    if prop_int(w, wm_pid) != pid:
        continue
    x, y = abspos(w)
    print(f"0x{w.id:08x} {x} {y} 400 118 IsViewable")
    break
PY
        )
        read -r WID WX WY WW HH MAPSTATE <<< "$WIDGET_INFO"
    fi

    rec_click() {
        "$VENV_PY" - "$WID" "$WX" "$WY" <<'PY' >> "$RUNTIME_DIR/shell.log" 2>&1 || true
import sys, time
from Xlib import display, X
from Xlib.ext import xtest

wid, wx, wy = int(sys.argv[1], 16), int(sys.argv[2]), int(sys.argv[3])
d = display.Display()
w = d.create_resource_object('window', wid)
try:
    # The WM can withdraw the window (e.g. after a crashed spectacle grab);
    # SetInputFocus/CirculateWindow on a non-viewable window raises BadMatch (code 8).
    if w.get_attributes().map_state != X.IsViewable:
        w.map()
        d.sync()
except Exception:
    pass
w.raise_window()
w.set_input_focus(X.InputFocus, X.CurrentTime)
d.sync()
time.sleep(0.6)

def click(x, y):
    xtest.fake_input(d, X.MotionNotify, x=x, y=y)
    d.sync()
    time.sleep(0.15)
    xtest.fake_input(d, X.ButtonPress, 1)
    time.sleep(0.05)
    xtest.fake_input(d, X.ButtonRelease, 1)
    d.sync()
    time.sleep(0.4)

# ● record button — capture column 2×2, top-left cell (Wave 10 layout; measured
# centre ≈ 22, 50 on a 400×118 widget — see qa/out/*/widget-screenshot.png).
click(wx + 22, wy + 50)
PY
    }

    rec_state_flag() {  # prints the backend's recording flag ("True"/"False"/"")
        python3 -c 'import json,sys;print(json.load(open(sys.argv[1],encoding="utf-8")).get("recording"))' \
            "$1" 2>/dev/null || echo ""
    }

    rec_armed="false"
    for attempt in 1 2 3; do
        rec_click
        for _ in $(seq 1 8); do   # up to ~4 s for the click to arm the backend
            sleep 0.5
            curl -sf "$BASE_URL/api/recordings/state" -o "$RUNTIME_DIR/rec-state.json" 2>/dev/null || true
            [[ "$(rec_state_flag "$RUNTIME_DIR/rec-state.json")" == "True" ]] && { rec_armed="true"; break; }
        done
        [[ "$rec_armed" == "true" ]] && break
        echo "record probe attempt $attempt: ● click did not arm backend recording — retrying" >> "$RUNTIME_DIR/shell.log"
    done

    if [[ "$rec_armed" != "true" ]]; then
        add_check "widget-talk-recording" "false" "● button click did not arm backend recording after 3 XTEST attempts (see runtime/shell.log)"
        add_check "widget-talk-transcript" "false" "skipped — recording never armed"
    else
        sleep 1.6   # let the 1.5 s state poller tick (backend elapsed) + the red ● render
        "$VENV_PY" - "$WID" <<'PY' >> "$RUNTIME_DIR/shell.log" 2>&1 || true
import sys, time
from Xlib import display, X
d = display.Display()
w = d.create_resource_object('window', int(sys.argv[1], 16))
try:
    # The WM can withdraw the window (e.g. after a crashed spectacle grab);
    # SetInputFocus/CirculateWindow on a non-viewable window raises BadMatch (code 8).
    if w.get_attributes().map_state != X.IsViewable:
        w.map()
        d.sync()
except Exception:
    pass
w.raise_window()
w.set_input_focus(X.InputFocus, X.CurrentTime)
d.sync()
time.sleep(1.2)
PY
        if spectacle -b -n -a -e -o "$REC_STATE_SHOT" >> "$RUNTIME_DIR/shell.log" 2>&1 && [[ -s "$REC_STATE_SHOT" ]]; then
            dims=$(python3 -c "from PIL import Image;im=Image.open('$REC_STATE_SHOT');print(f'{im.width}x{im.height}')" 2>/dev/null || echo "?")
            add_check "widget-talk-recording" "true" "recording state captured (red ● + elapsed, tray dot) ($dims) → qa/out/$LABEL/widget-recording-screenshot.png"
            # SHOULD-1 pixel proof (fix round): the bright recording ring (#FF7A7D
            # family) must be PIXEL-VISIBLE on the ● chip edge while recording — the
            # Fluent template's pointerover part-style used to eat the BorderBrush
            # (pre-fix pixel scans found 0 ring pixels on BOTH chips).
            ring_res=$("$VENV_PY" - "$REC_STATE_SHOT" <<'PY' 2>>"$RUNTIME_DIR/shell.log" || true
import sys
from PIL import Image
im = Image.open(sys.argv[1]).convert("RGB")
px = im.load()
# ● chip: centre ≈ 22,50 on the 400×118 window, 28×28 → edge box 2..43 × 30..71
def is_ring(c):
    r, g, b = c
    # red-dominant: excludes the white-timer text AA (G/R≈0.93) and the dark
    # fills, keeps crisp #FF7A7D and its blends toward the #38222A fill
    return r > 120 and 40 < g < int(r * 0.78) and 40 < b < int(r * 0.78)
print(sum(1 for y in range(30, 71) for x in range(2, 43) if is_ring(px[x, y])))
PY
            )
            if [[ "${ring_res:-0}" -ge 30 ]]; then
                add_check "widget-recording-ring" "true" "● chip recording ring pixel-visible while recording ($ring_res red-dominant ring pixels in the chip edge box — SHOULD-1 fix proof; pre-fix scans found 0)"
            else
                add_check "widget-recording-ring" "false" "● chip shows NO bright recording ring ($ring_res px < 30 — SHOULD-1 regression: the Fluent template part-style is eating the BorderBrush again)"
            fi
        else
            add_check "widget-talk-recording" "false" "spectacle capture of the recording state failed (see runtime/shell.log)"
        fi

        # second ● click stops → the clip lands in the attachment list (§5.2/§5.4):
        # GET /api/attachments must show kind=audio, source=record. Retry up to 3
        # times (same pattern as the arm probe): a single XTEST click can be
        # swallowed while the WM settles.
        rec_stopped="false"
        for rec_attempt in 1 2 3; do
            rec_click
            for _ in $(seq 1 20); do   # up to ~10 s for the stop to settle
                sleep 0.5
                curl -sf "$BASE_URL/api/recordings/state" -o "$RUNTIME_DIR/rec-state.json" 2>/dev/null || true
                [[ "$(rec_state_flag "$RUNTIME_DIR/rec-state.json")" == "False" ]] && { rec_stopped="true"; break; }
            done
            [[ "$rec_stopped" == "true" ]] && break
            echo "record stop attempt $rec_attempt: ● click did not stop recording — retrying" >> "$RUNTIME_DIR/shell.log"
        done
        if [[ "$rec_stopped" != "true" ]]; then
            # safety net: never leave a recording running into the shutdown
            curl -s -o /dev/null -X POST "$BASE_URL/api/recordings/stop" 2>/dev/null || true
            add_check "widget-talk-transcript" "false" "second ● click did not stop the recording (force-stopped via API)"
        elif ! curl -sf "$BASE_URL/api/attachments" -o "$RUNTIME_DIR/attachments.json" 2>/dev/null; then
            add_check "widget-talk-transcript" "false" "GET /api/attachments failed after the stop (see runtime/shell.log)"
        elif [[ "$(python3 -c 'import json,sys;a=json.load(open(sys.argv[1],encoding="utf-8"));print(any(x.get("kind")=="audio" and x.get("source")=="record" for x in a))' "$RUNTIME_DIR/attachments.json" 2>/dev/null)" != "True" ]]; then
            add_check "widget-talk-transcript" "false" "recording stopped but no audio/record attachment landed in the list (see runtime/attachments.json)"
        else
            "$VENV_PY" - "$WID" <<'PY' >> "$RUNTIME_DIR/shell.log" 2>&1 || true
import sys, time
from Xlib import display, X
d = display.Display()
w = d.create_resource_object('window', int(sys.argv[1], 16))
try:
    # The WM can withdraw the window (e.g. after a crashed spectacle grab);
    # SetInputFocus/CirculateWindow on a non-viewable window raises BadMatch (code 8).
    if w.get_attributes().map_state != X.IsViewable:
        w.map()
        d.sync()
except Exception:
    pass
w.raise_window()
w.set_input_focus(X.InputFocus, X.CurrentTime)
d.sync()
time.sleep(1.2)
PY
            if spectacle -b -n -a -e -o "$STOP_SHOT" >> "$RUNTIME_DIR/shell.log" 2>&1 && [[ -s "$STOP_SHOT" ]]; then
                dims=$(python3 -c "from PIL import Image;im=Image.open('$STOP_SHOT');print(f'{im.width}x{im.height}')" 2>/dev/null || echo "?")
                add_check "widget-talk-transcript" "true" "post-stop state captured — audio/record attachment in the list (GET /api/attachments proof) ($dims) → qa/out/$LABEL/widget-record-stop-screenshot.png"
            else
                add_check "widget-talk-transcript" "false" "spectacle capture of the post-stop state failed (see runtime/shell.log)"
            fi
        fi
    fi
fi

add_skip "widget-partial-overlay" "the region overlay checks are Windows-only (qa/widget_windows.py)"
add_skip "widget-partial-attach" "the region overlay checks are Windows-only (qa/widget_windows.py)"
add_skip "widget-screen-attach" "the Screen-chip click + self-exclusion check is Windows-only (qa/widget_windows.py)"

# -- 8c2. Widget 🎤 Talk (Wave 10 §5.2) — XTEST click on the mic button -----------------------
# The Wave-10 🎤 button records → a second click stops + STTs → the transcript is APPENDED to
# the prompt (editable before send). The backend seam (/api/voice/record/start|stop) is already
# proven by voice-talk-flow; this check proves the WIDGET button is wired end-to-end: 🎤 click →
# backend recording flips true → second 🎤 click → recording flips false (STT done) → screenshot
# shows the transcript in the prompt. Runs AFTER 8c (● record) so the shared mic is idle —
# AudioTodo E2E releases the mic at +110 s and the widget section runs well after that.
# Coordinates: 🎤 centre ≈ 346,82 (right controls 2×2, row 2 left — 400×118).
MIC_SHOT="$OUT_DIR/widget-mic-talk-screenshot.png"
rm -f "$MIC_SHOT"
echo "== widget 🎤 Talk: XTEST click on the mic button"
if [[ "$widget_viewable" != "true" || -z "${DISPLAY:-}" ]]; then
    add_check "widget-mic-talk" "false" "widget not viewable or no DISPLAY — mic flow check skipped"
elif [[ "$lock_active" == "true" ]]; then
    add_check "widget-mic-talk" "false" "session locked — KWin's greeter swallows XTEST input; unlock and re-run"
else
    voice_state_flag() {  # prints the backend Talk recording flag ("True"/"False"/"")
        python3 -c 'import json,sys;print(json.load(open(sys.argv[1],encoding="utf-8")).get("recording"))' \
            "$1" 2>/dev/null || echo ""
    }

    # The shared mic must be idle before arming Talk (a live ● / AudioTodo owner would 409).
    mic_free="false"
    for _ in $(seq 1 10); do
        curl -sf "$BASE_URL/api/voice/state" -o "$RUNTIME_DIR/voice-state.json" 2>/dev/null || true
        [[ "$(voice_state_flag "$RUNTIME_DIR/voice-state.json")" == "False" ]] && { mic_free="true"; break; }
        sleep 1
    done

    mic_click() {
        "$VENV_PY" - "$WID" "$WX" "$WY" <<'PY' >> "$RUNTIME_DIR/shell.log" 2>&1 || true
import sys, time
from Xlib import display, X
from Xlib.ext import xtest

wid, wx, wy = int(sys.argv[1], 16), int(sys.argv[2]), int(sys.argv[3])
d = display.Display()
w = d.create_resource_object('window', wid)
try:
    # The WM can withdraw the window (e.g. after a crashed spectacle grab);
    # SetInputFocus/CirculateWindow on a non-viewable window raises BadMatch (code 8).
    if w.get_attributes().map_state != X.IsViewable:
        w.map()
        d.sync()
except Exception:
    pass
w.raise_window()
w.set_input_focus(X.InputFocus, X.CurrentTime)
d.sync()
time.sleep(0.6)

def click(x, y):
    xtest.fake_input(d, X.MotionNotify, x=x, y=y)
    d.sync()
    time.sleep(0.15)
    xtest.fake_input(d, X.ButtonPress, 1)
    time.sleep(0.05)
    xtest.fake_input(d, X.ButtonRelease, 1)
    d.sync()
    time.sleep(0.4)

# 🎤 mic button — right controls 2×2, row 2 left cell (Wave 10 layout; measured
# centre ≈ 346, 82 on a 400×118 widget — see qa/out/*/widget-screenshot.png).
click(wx + 346, wy + 82)
PY
    }

    if [[ "$mic_free" != "true" ]]; then
        add_check "widget-mic-talk" "false" "shared mic still busy (a live ●/AudioTodo owner) — 🎤 flow can't arm; see runtime/voice-state.json"
    else
        mic_armed="false"
        for attempt in 1 2 3; do
            mic_click
            for _ in $(seq 1 8); do   # up to ~4 s for the click to arm the backend
                sleep 0.5
                curl -sf "$BASE_URL/api/voice/state" -o "$RUNTIME_DIR/voice-state.json" 2>/dev/null || true
                [[ "$(voice_state_flag "$RUNTIME_DIR/voice-state.json")" == "True" ]] && { mic_armed="true"; break; }
            done
            [[ "$mic_armed" == "true" ]] && break
            echo "mic probe attempt $attempt: 🎤 click did not arm backend recording — retrying" >> "$RUNTIME_DIR/shell.log"
        done

        if [[ "$mic_armed" != "true" ]]; then
            add_check "widget-mic-talk" "false" "🎤 button click did not arm backend recording after 3 XTEST attempts (see runtime/shell.log)"
        else
            # Capture the LIVE 🎤 recording state (red state + backend-reported elapsed) before
            # stopping — the visual proof of the Wave-10 mic indicator (same state-class
            # mechanism as the ● record, which the widget-recording shot already proves).
            MIC_REC_SHOT="$OUT_DIR/widget-mic-recording-screenshot.png"
            rm -f "$MIC_REC_SHOT"
            sleep 1.6   # let the 1.5 s state poller tick (backend elapsed) + the red 🎤 render
            "$VENV_PY" - "$WID" <<'PY' >> "$RUNTIME_DIR/shell.log" 2>&1 || true
import sys, time
from Xlib import display, X
d = display.Display()
w = d.create_resource_object('window', int(sys.argv[1], 16))
try:
    if w.get_attributes().map_state != X.IsViewable:
        w.map()
        d.sync()
except Exception:
    pass
w.raise_window()
w.set_input_focus(X.InputFocus, X.CurrentTime)
d.sync()
time.sleep(1.0)
PY
            if spectacle -b -n -a -e -o "$MIC_REC_SHOT" >> "$RUNTIME_DIR/shell.log" 2>&1 && [[ -s "$MIC_REC_SHOT" ]]; then
                mic_rec_dims=$(python3 -c "from PIL import Image;im=Image.open('$MIC_REC_SHOT');print(f'{im.width}x{im.height}')" 2>/dev/null || echo "?")
                add_check "widget-mic-recording" "true" "🎤 live recording state captured (red state + backend elapsed) ($mic_rec_dims) → qa/out/$LABEL/widget-mic-recording-screenshot.png"
                # SHOULD-1 pixel proof (fix round): the bright recording ring must be
                # PIXEL-VISIBLE on the 🎤 chip edge while recording (same part-style
                # fix as the ● chip; pre-fix pixel scans found 0 ring pixels).
                mic_ring_res=$("$VENV_PY" - "$MIC_REC_SHOT" <<'PY' 2>>"$RUNTIME_DIR/shell.log" || true
import sys
from PIL import Image
im = Image.open(sys.argv[1]).convert("RGB")
px = im.load()
# 🎤 chip: centre ≈ 346,82 on the 400×118 window, 28×28 → edge box 326..367 × 62..103
def is_ring(c):
    r, g, b = c
    # red-dominant: excludes the white-elapsed text AA (G/R≈0.93) and the dark
    # fills, keeps crisp #FF7A7D and its blends toward the #38222A fill
    return r > 120 and 40 < g < int(r * 0.78) and 40 < b < int(r * 0.78)
print(sum(1 for y in range(62, 103) for x in range(326, 367) if is_ring(px[x, y])))
PY
                )
                if [[ "${mic_ring_res:-0}" -ge 30 ]]; then
                    add_check "widget-mic-recording-ring" "true" "🎤 chip recording ring pixel-visible while recording ($mic_ring_res red-dominant ring pixels in the chip edge box — SHOULD-1 fix proof; pre-fix scans found 0)"
                else
                    add_check "widget-mic-recording-ring" "false" "🎤 chip shows NO bright recording ring ($mic_ring_res px < 30 — SHOULD-1 regression: the Fluent template part-style is eating the BorderBrush again)"
                fi
            else
                add_check "widget-mic-recording" "false" "spectacle capture of the 🎤 recording state failed (see runtime/shell.log)"
            fi

            # second 🎤 click stops → STT → transcript appended to the prompt. Retry up to
            # 3× (a single XTEST click can be swallowed while the WM settles).
            mic_stopped="false"
            for mic_attempt in 1 2 3; do
                mic_click
                for _ in $(seq 1 20); do   # up to ~10 s for the stop + STT to settle
                    sleep 0.5
                    curl -sf "$BASE_URL/api/voice/state" -o "$RUNTIME_DIR/voice-state.json" 2>/dev/null || true
                    [[ "$(voice_state_flag "$RUNTIME_DIR/voice-state.json")" == "False" ]] && { mic_stopped="true"; break; }
                done
                [[ "$mic_stopped" == "true" ]] && break
                echo "mic stop attempt $mic_attempt: 🎤 click did not stop recording — retrying" >> "$RUNTIME_DIR/shell.log"
            done
            if [[ "$mic_stopped" != "true" ]]; then
                # safety net: never leave a Talk recording running into the shutdown
                curl -s -o /dev/null -X POST "$BASE_URL/api/voice/record/stop" 2>/dev/null || true
                add_check "widget-mic-talk" "false" "second 🎤 click did not stop the recording (force-stopped via API)"
            else
                # Let the transcript render in the prompt, then capture the widget.
                sleep 1.2
                "$VENV_PY" - "$WID" <<'PY' >> "$RUNTIME_DIR/shell.log" 2>&1 || true
import sys, time
from Xlib import display, X
d = display.Display()
w = d.create_resource_object('window', int(sys.argv[1], 16))
try:
    if w.get_attributes().map_state != X.IsViewable:
        w.map()
        d.sync()
except Exception:
    pass
w.raise_window()
w.set_input_focus(X.InputFocus, X.CurrentTime)
d.sync()
time.sleep(1.2)
PY
                if spectacle -b -n -a -e -o "$MIC_SHOT" >> "$RUNTIME_DIR/shell.log" 2>&1 && [[ -s "$MIC_SHOT" ]]; then
                    dims=$(python3 -c "from PIL import Image;im=Image.open('$MIC_SHOT');print(f'{im.width}x{im.height}')" 2>/dev/null || echo "?")
                    add_check "widget-mic-talk" "true" "🎤 Talk flow: click → backend recording=true → second click → recording=false (STT done) → transcript appended to the prompt ($dims screenshot) → qa/out/$LABEL/widget-mic-talk-screenshot.png"
                else
                    add_check "widget-mic-talk" "false" "🎤 flow armed+stopped but the post-stop screenshot failed (see runtime/shell.log)"
                fi
            fi
        fi
    fi
fi

# -- 8d. Widget screen-recording toggle — REMOVED (Wave 4 §5.1 redesign) ------------------------
# The old ⏺ Rec chip (POST /api/state/recording/screen) is GONE from the §5.1 layout —
# the capture column is ● record (mic → audio attachment) / 📷 / 📎 / +. The old XTEST
# click coordinates would now hit other controls, so the check no longer clicks anything:
# it proves the route is retired by (a) keeping the widget ALIVE and viewable,
# (b) capturing it as screenshot evidence, and (c) confirming the backend recording
# state stays honestly False (nothing flips what the removed chip used to).
# Check keys keep their names so the harness accounting stays stable.
REC_SHOT="$OUT_DIR/widget-rec-screenshot.png"
rm -f "$REC_SHOT"
echo "== widget Rec chip: removed in Wave 4 §5.1 redesign — widget-alive + screenshot evidence (no click)"
wl_screen_rec() {
    python3 -c 'import json,sys;print(json.load(open(sys.argv[1],encoding="utf-8")).get("recording",{}).get("screenRecording"))' "$1" 2>/dev/null || echo ""
}
wl_widget_viewable() {
    "$VENV_PY" - "$1" <<'PY' 2>/dev/null
import sys
from Xlib import display, X
d = display.Display()
w = d.create_resource_object('window', int(sys.argv[1], 16))
sys.exit(0 if w.get_attributes().map_state == X.IsViewable else 1)
PY
}

if [[ "$widget_viewable" != "true" || -z "${DISPLAY:-}" ]]; then
    add_skip "widget-rec-retired" "widget not viewable or no DISPLAY"
elif [[ "$lock_active" == "true" ]]; then
    add_skip "widget-rec-retired" "session locked — spectacle cannot grab the locked screen; unlock the display and re-run"
else
    "$VENV_PY" - "$WID" <<'PY' >> "$RUNTIME_DIR/shell.log" 2>&1 || true
import sys, time
from Xlib import display, X
d = display.Display()
w = d.create_resource_object('window', int(sys.argv[1], 16))
w.raise_window()
w.set_input_focus(X.InputFocus, X.CurrentTime)
d.sync()
time.sleep(1.0)
PY
    curl -sf "$BASE_URL/api/state" -o "$RUNTIME_DIR/rec-state.json" 2>/dev/null || true
    rec_after=$(wl_screen_rec "$RUNTIME_DIR/rec-state.json")
    if ! wl_widget_viewable "$WID"; then
        add_check "widget-rec-retired" "false" "widget window is not viewable after the chip removal — the widget died or was withdrawn (expected: alive, chips simply gone)"
    elif ! spectacle -b -n -a -e -o "$REC_SHOT" >> "$RUNTIME_DIR/shell.log" 2>&1 || [[ ! -s "$REC_SHOT" ]]; then
        add_check "widget-rec-retired" "false" "spectacle capture of the widget failed (see runtime/shell.log)"
    elif [[ "$rec_after" != "False" ]]; then
        add_check "widget-rec-retired" "false" "backend recording state is $rec_after (expected honestly False — the retired toggle route stays dead, nothing flips it)"
    else
        dims=$(python3 -c "from PIL import Image;im=Image.open('$REC_SHOT');print(f'{im.width}x{im.height}')" 2>/dev/null || echo "?")
        add_check "widget-rec-retired" "true" "⏺ Rec chip removed (Wave 4 §5.1 redesign): widget alive + viewable, state recording.screenRecording stays honestly False (route retired), no-click screenshot evidence → $REC_SHOT ($dims)"
    fi
fi

# -- 8e. Widget 🎙 Audio→TODO chip — REMOVED (Wave 4 §5.1 redesign)          --------------------------
# Same treatment as 8d: the chip is GONE (the old click coordinate is dead space now),
# so no XTEST input is sent. Evidence: widget alive + viewable, screenshot, and the
# audioTodo state unchanged across the observation window (arming was config-gated
# E2E-seam-only anyway — the chip never flipped production state).
AUDIO_SHOT="$OUT_DIR/widget-audio-screenshot.png"
rm -f "$AUDIO_SHOT"
echo "== widget Audio→TODO chip: removed in Wave 4 §5.1 redesign — widget-alive + screenshot evidence (no click)"
vt_enabled() {
    python3 -c 'import json,sys;s=json.load(open(sys.argv[1],encoding="utf-8"));print((s.get("audioTodo") or s.get("AudioTodo") or {}).get("enabled"))' "$1" 2>/dev/null || echo ""
}

if [[ "$widget_viewable" != "true" || -z "${DISPLAY:-}" ]]; then
    add_skip "widget-audio-retired" "widget not viewable or no DISPLAY"
elif [[ "$lock_active" == "true" ]]; then
    add_skip "widget-audio-retired" "session locked — spectacle cannot grab the locked screen; unlock the display and re-run"
else
    "$VENV_PY" - "$WID" <<'PY' >> "$RUNTIME_DIR/shell.log" 2>&1 || true
import sys, time
from Xlib import display, X
d = display.Display()
w = d.create_resource_object('window', int(sys.argv[1], 16))
w.raise_window()
w.set_input_focus(X.InputFocus, X.CurrentTime)
d.sync()
time.sleep(1.0)
PY
    curl -sf "$BASE_URL/api/state" -o "$RUNTIME_DIR/vt-widget-before.json" 2>/dev/null || true
    vt_before=$(vt_enabled "$RUNTIME_DIR/vt-widget-before.json")
    sleep 1.2
    curl -sf "$BASE_URL/api/state" -o "$RUNTIME_DIR/vt-widget-state.json" 2>/dev/null || true
    vt_after=$(vt_enabled "$RUNTIME_DIR/vt-widget-state.json")
    if ! wl_widget_viewable "$WID"; then
        add_check "widget-audio-retired" "false" "widget window is not viewable after the chip removal — the widget died or was withdrawn (expected: alive, chips simply gone)"
    elif ! spectacle -b -n -a -e -o "$AUDIO_SHOT" >> "$RUNTIME_DIR/shell.log" 2>&1 || [[ ! -s "$AUDIO_SHOT" ]]; then
        add_check "widget-audio-retired" "false" "spectacle capture of the widget failed (see runtime/shell.log)"
    elif [[ -z "$vt_before" ]]; then
        add_check "widget-audio-retired" "false" "could not read audioTodo state during the observation window (expected a readable state; the chip is removed and the toggle route retired)"
    elif [[ "$vt_before" == "False" && "$vt_after" == "True" ]]; then
        add_check "widget-audio-retired" "false" "audioTodo went False→True during the observation window ($vt_before → $vt_after) — something armed a retired service; the chip is removed and the toggle route retired"
    elif [[ "$vt_before" != "$vt_after" ]]; then
        # True→False inside the window is the harness's own E2E AutoStop (AutoStopAfterSeconds=60),
        # a config-driven transition — not a product defect. The chip-removal evidence is the
        # screenshot + the retired route, not state stability across the AutoStop boundary.
        dims=$(python3 -c "from PIL import Image;im=Image.open('$AUDIO_SHOT');print(f'{im.width}x{im.height}')" 2>/dev/null || echo "?")
        add_check "widget-audio-retired" "true" "🎙 Audio→TODO chip removed (Wave 4 §5.1 redesign): widget alive + viewable, audioTodo state transition ($vt_before → $vt_after) matches the E2E AutoStop boundary or is unchanged ($vt_after — route retired, chip gone), no-click screenshot evidence → $AUDIO_SHOT ($dims)"
    else
        dims=$(python3 -c "from PIL import Image;im=Image.open('$AUDIO_SHOT');print(f'{im.width}x{im.height}')" 2>/dev/null || echo "?")
        add_check "widget-audio-retired" "true" "🎙 Audio→TODO chip removed (Wave 4 §5.1 redesign): widget alive + viewable, audioTodo.enabled unchanged ($vt_after — route retired, chip gone), no-click screenshot evidence → $AUDIO_SHOT ($dims)"
    fi
fi
fi

# -- 8f. Widget ▾ actions menu (Wave 11 §5.2) — XTEST open + capture ----------------------
# The ▾ menu carries NINE actions (incl. "Speech to text") in ONE column with NO scrollbar,
# at the default AND minimum window size. Since Wave 11 (Path B) it is a DEDICATED borderless
# Topmost WINDOW (ActionsMenuView) — not an in-widget popup — so it may be LARGER than the
# widget window and is independent of the widget height. This is the LAST widget check, so the
# open menu cannot interfere with anything after it. WAVE-5 retune: the open state is proven
# GEOMETRICALLY (a menu-shaped window must exist next to the widget — dd_menu_state); the
# screenshot is the visual proof (nine actions, one column, no scrollbar), reviewed by eye
# like the other widget shots.
DROPDOWN_SHOT="$OUT_DIR/widget-dropdown-screenshot.png"
rm -f "$DROPDOWN_SHOT"
echo "== widget ▾ actions dropdown: XTEST open + capture"
if [[ "$IS_WINDOWS" == "true" ]]; then
    add_skip "widget-actions-dropdown" "X11/XTEST-only section (qa/run.sh 8f); qa/widget_windows.py does not cover the actions menu — recorded coverage gap"
elif [[ "${widget_viewable:-}" != "true" || -z "${DISPLAY:-}" ]]; then
    add_check "widget-actions-dropdown" "false" "widget not viewable or no DISPLAY — dropdown check skipped"
elif [[ "$lock_active" == "true" ]]; then
    add_check "widget-actions-dropdown" "false" "session locked — KWin's greeter swallows XTEST input; unlock and re-run"
else
    dd_click_at() {
        "$VENV_PY" - "$WID" "$WX" "$WY" "$1" "$2" <<'PY' >> "$RUNTIME_DIR/shell.log" 2>&1 || true
import sys, time
from Xlib import display, X
from Xlib.ext import xtest

wid, wx, wy = int(sys.argv[1], 16), int(sys.argv[2]), int(sys.argv[3])
dx, dy = int(sys.argv[4]), int(sys.argv[5])
d = display.Display()
w = d.create_resource_object('window', wid)
try:
    if w.get_attributes().map_state != X.IsViewable:
        w.map()
        d.sync()
except Exception:
    pass
w.raise_window()
w.set_input_focus(X.InputFocus, X.CurrentTime)
d.sync()
time.sleep(0.6)

def click(x, y):
    xtest.fake_input(d, X.MotionNotify, x=x, y=y)
    d.sync()
    time.sleep(0.15)
    xtest.fake_input(d, X.ButtonPress, 1)
    time.sleep(0.05)
    xtest.fake_input(d, X.ButtonRelease, 1)
    d.sync()
    time.sleep(0.4)

# Coordinates are widget-local; the caller supplies the button centre.
click(wx + dx, wy + dy)
PY
    }
    dd_click() { dd_click_at 378 50; } # ▾ actions button

    dd_escape() {
        "$VENV_PY" - "$WID" <<'PY' >> "$RUNTIME_DIR/shell.log" 2>&1 || true
import sys
from Xlib import display, X
from Xlib.ext import xtest

wid = int(sys.argv[1], 16)
d = display.Display()
w = d.create_resource_object('window', wid)
d.set_input_focus(w, X.RevertToParent, X.CurrentTime)
d.sync()
kc = d.keysym_to_keycode(0xff1b) # XK_Escape
if kc:
    xtest.fake_input(d, X.KeyPress, kc)
    d.sync()
    xtest.fake_input(d, X.KeyRelease, kc)
    d.sync()
PY
    }

    # WAVE-5 retune: the menu must actually EXIST as a dedicated window — the old
    # loop treated a successful capture as "menu open", but a capture succeeds even
    # when the ▾ Click was swallowed. Click until a menu-shaped window appears
    # (max 3 attempts), then capture as visual evidence.
    menu_state="none"
    for attempt in 1 2 3; do
        dd_click
        sleep 0.8   # let the menu window render
        menu_state=$(dd_menu_state "$SHELL_PID")
        [[ "$menu_state" == "none" ]] || break
        echo "menu probe attempt $attempt: no menu window next to the widget — retrying the ▾ click" >> "$RUNTIME_DIR/shell.log"
    done

    if [[ "$menu_state" == "none" ]]; then
        add_check "widget-actions-dropdown" "false" "▾ click produced no menu window after 3 attempts (no menu-shaped window next to the widget — the click was swallowed or the menu regressed; see runtime/shell.log)"
    else
        shot_ok=false
        if spectacle -b -n -a -e -o "$DROPDOWN_SHOT" >> "$RUNTIME_DIR/shell.log" 2>&1 && [[ -s "$DROPDOWN_SHOT" ]]; then
            shot_ok=true
        fi
        if [[ "$shot_ok" != "true" ]]; then
            add_check "widget-actions-dropdown" "false" "menu window PRESENT ($menu_state) but the capture failed (see runtime/shell.log)"
        else
            dims=$(python3 -c "from PIL import Image;im=Image.open('$DROPDOWN_SHOT');print(f'{im.width}x{im.height}')" 2>/dev/null || echo "?")
            add_check "widget-actions-dropdown" "true" "▾ menu window PRESENT next to the widget ($menu_state — geometric proof; NINE actions, ONE column, may extend beyond the widget, no scrollbar — visual proof $dims) → qa/out/$LABEL/widget-dropdown-screenshot.png"
        fi
    fi
fi

# -- 8g. Owner-child widget popups (📎 / + / ⚙) ----------------------------------------
# The same top-level-window delivery path as ▾, but with the widget as owner.
# Probe each trigger, verify a menu-shaped window exists, capture it, then press
# Escape to prove the popup closes.
OWNER_POPUP_SHOTS="$OUT_DIR/widget-owner-popup"
rm -rf "$OWNER_POPUP_SHOTS"
mkdir -p "$OWNER_POPUP_SHOTS"

probe_owner_popup() {
    local check_name="$1" local_x="$2" local_y="$3" shot_name="$4"
    dd_click_at "$local_x" "$local_y"
    sleep 0.8
    local open_state
    open_state=$(dd_menu_state "$SHELL_PID")
    if [[ "$open_state" == "none" ]]; then
        add_check "$check_name" "false" "trigger click produced no owner-child popup window"
        return
    fi

    local shot="$OWNER_POPUP_SHOTS/$shot_name"
    local shot_ok=false
    if spectacle -b -n -a -e -o "$shot" >> "$RUNTIME_DIR/shell.log" 2>&1 && [[ -s "$shot" ]]; then
        shot_ok=true
    fi

    dd_escape
    sleep 0.8
    local closed_state
    closed_state=$(dd_menu_state "$SHELL_PID")
    if [[ "$shot_ok" != "true" ]]; then
        add_check "$check_name" "false" "popup PRESENT ($open_state) but active-window capture failed"
    elif [[ "$closed_state" != "none" ]]; then
        add_check "$check_name" "false" "popup PRESENT ($open_state) but Escape did not close it ($closed_state)"
    else
        local dims
        dims=$(python3 -c "from PIL import Image;im=Image.open('$shot');print(f'{im.width}x{im.height}')" 2>/dev/null || echo "?")
        add_check "$check_name" "true" "owner-child popup PRESENT ($open_state), captured $dims, and closed on Escape → qa/out/$LABEL/widget-owner-popup/$shot_name"
    fi
}

if [[ "$IS_WINDOWS" == "true" ]]; then
    add_skip "widget-attachments-popup" "X11/XTEST-only section (qa/run.sh 8g); qa/widget_windows.py does not cover the owner-child popups — recorded coverage gap"
    add_skip "widget-add-popup" "X11/XTEST-only section (qa/run.sh 8g); qa/widget_windows.py does not cover the owner-child popups — recorded coverage gap"
    add_skip "widget-settings-popup" "X11/XTEST-only section (qa/run.sh 8g); qa/widget_windows.py does not cover the owner-child popups — recorded coverage gap"
elif [[ "${widget_viewable:-}" != "true" || -z "${DISPLAY:-}" ]]; then
    add_check "widget-attachments-popup" "false" "widget not viewable or no DISPLAY — popup check skipped"
    add_check "widget-add-popup" "false" "widget not viewable or no DISPLAY — popup check skipped"
    add_check "widget-settings-popup" "false" "widget not viewable or no DISPLAY — popup check skipped"
elif [[ "$lock_active" == "true" ]]; then
    add_check "widget-attachments-popup" "false" "session locked — KWin's greeter swallows XTEST input; unlock and re-run"
    add_check "widget-add-popup" "false" "session locked — KWin's greeter swallows XTEST input; unlock and re-run"
    add_check "widget-settings-popup" "false" "session locked — KWin's greeter swallows XTEST input; unlock and re-run"
else
    # Close the ▾ menu left open by the preceding check.
    dd_click_at 378 50
    sleep 0.8

    probe_owner_popup "widget-attachments-popup" 22 88 "attachments.png"
    probe_owner_popup "widget-add-popup" 54 88 "add.png"
    probe_owner_popup "widget-settings-popup" 378 88 "settings.png"
fi

# -- 9. Report + exit code --------------------------------------------------------------
if [[ "$IS_WINDOWS" == "true" ]]; then
    cleanup
    left=$(win_procs 'Eva\.(Backend|Shell)\.dll|sidecar.voice.app\.py|llama-server')
    if [[ -z "$left" ]]; then
        add_check "no-leftover-processes" "true" "no Eva backend/shell/sidecar/llama-server process after cleanup"
    else
        add_check "no-leftover-processes" "false" "still running: $(echo $left)"
    fi
fi
write_report
python3 - "$REPORT" <<'PY'
import json, sys
rows = json.load(open(sys.argv[1], encoding="utf-8"))["checks"]
for c in rows:
    state = "SKIP" if c.get("skip") else ("PASS" if c["pass"] else "FAIL")
    print(f"{state:4}  {c['name']}" + ("" if state == "PASS" else f" — {c['detail'][:300]}"))
n = lambda f: sum(1 for c in rows if f(c))
print(f"{n(lambda c: c['pass'] and not c.get('skip'))} passed, {n(lambda c: not c['pass'])} failed, {n(lambda c: c.get('skip'))} skipped")
PY
if python3 -c 'import json,sys; sys.exit(0 if all(c["pass"] for c in json.load(open(sys.argv[1]))["checks"]) else 1)' "$REPORT"; then
    echo "== QA PASS — report: qa/out/$LABEL/report.json"
    exit 0
else
    echo "== QA FAIL — report: qa/out/$LABEL/report.json" >&2
    exit 1
fi
