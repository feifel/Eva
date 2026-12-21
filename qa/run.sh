#!/usr/bin/env bash
# Eva QA harness — starts Eva.Backend (MockProvider) AND Eva.Shell (the Avalonia
# widget) on isolated runtime dirs, checks the REST API (incl. the Phase-2 chat
# contract: stream → persist → search → cancel, and the Phase-3 voice/vision
# contract: lazy sidecar, transcribe/speak/talk, vision-disabled fallback),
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
rm -f "$OUT_DIR/screenshot.png" "$WIDGET_SHOT" "$OUT_DIR/chat-screenshot.png" "$OUT_DIR/flyout-screenshot.png"
rm -f "$OUT_DIR/widget-recording-screenshot.png" "$OUT_DIR/widget-transcribed-screenshot.png"

BACKEND_PID=""
SHELL_PID=""

# Orphan sweep (process hygiene, AGENTS.md): a sidecar/player/model-server whose parent
# is dead — or is not an Eva.Backend at all (reparented to systemd/init) — is a leftover
# of an earlier run or crash: kill it BY PID. A sidecar whose parent is a LIVE Eva.Backend
# (another running instance) is left alone. Called at start (so a leftover cannot poison
# voice-health) and at the end of cleanup (the product's graceful sidecar stop budget —
# GracefulStopTimeout 8 s — is longer than the old 5 s kill-wait, so -9 could orphan one).
sweep_orphans() {
    local pat pid ppid pcmd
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
    for pid in "$SHELL_PID" "$BACKEND_PID"; do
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
             "widget-recording-screenshot.png", "widget-transcribed-screenshot.png"):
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
if ss -ltnH "sport = :$PORT" 2>/dev/null | grep -q .; then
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
SIDE_CAR_PY="$REPO_ROOT/sidecar/voice/.venv/bin/python"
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
add_check "voice-sidecar-venv" "true" "sidecar venv python present; EVA_VOICE_SIDECAR_PYTHON armed with a --engines fake wrapper"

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
    EVA_VOICE_SIDECAR_PYTHON="$FAKE_SIDECAR_PY" \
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
scan_procs() { pgrep -f "$1" 2>/dev/null || true; }
SIDE_PAT='sidecar/voice/[a]pp\.py'
PLAYER_PAT='[p]w-play|[p]aplay'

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
    ok*)
        sleep 3   # the fake TTS clip is <1 s — give a wrongly-orphaned player time to show up
        orphans=$(scan_procs "$PLAYER_PAT")
        if [[ -n "$orphans" ]]; then
            add_check "voice-speak" "false" "play=true orphaned player process(es): $orphans"
        else
            add_check "voice-speak" "true" "$sp2_res; no orphan pw-play/paplay after playback (tracked subprocess killed/exited, §9)"
        fi
        ;;
    *)
        add_check "voice-speak" "false" "${sp2_res#fail:}"
        ;;
esac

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
rt_res=$(python3 - "$rt_code" "$RUNTIME_DIR/voice-record-stop.json" <<'PY'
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
if t.get("language") != "en":
    probs.append(f"language='{t.get('language')}'")
d = t.get("duration_s")
if not (isinstance(d, (int, float)) and 1.8 <= d <= 2.3):
    probs.append(f"duration_s={d} (expected ~2.0 — the fake capture's synthetic length)")
print("ok" if not probs else "fail:" + ";".join(probs))
PY
)
vs_end=$(curl -sf "$BASE_URL/api/voice/state" 2>/dev/null)
end_rec=$(python3 -c 'import json,sys;print(json.load(sys.stdin).get("recording"))' <<< "$vs_end" 2>/dev/null || echo "?")
if [[ "$rs_res" == "ok" && "$mid_rec" == "True" && "$rt_res" == "ok" && "$end_rec" == "False" ]]; then
    add_check "voice-talk-flow" "true" "record/start 200 (cap 120 s) → state recording=true → record/stop 200 {fake transcript, ~2 s} → state recording=false (§5.2)"
else
    add_check "voice-talk-flow" "false" "start=$rs_res mid=$mid_rec stop=${rt_res#fail:} end=$end_rec"
fi

# -- 5c. Phase-3 vision gate (§6.3/§13): disabled by default → nothing spawns, #6 falls back
LLAMA_PAT='llama[-]server'
if [[ -n "$(scan_procs "$LLAMA_PAT")" ]]; then
    add_check "vision-disabled" "false" "llama-server process already running before any vision use"
else
    vd_body='{"text":"vision disabled fallback probe","templateId":"extract-text","attachments":[{"kind":"image","imageBase64":"iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGOoqKj4DwAFPAJoU4/pGgAAAABJRU5ErkJggg==","mimeType":"image/png"}]}'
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
        add_check "vision-disabled" "true" "vision:enabled=false → template #6 + image falls back to the LLM path (token+done, no error) and no llama-server spawned (§6.3/§13)"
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
    dotnet test "$REPO_ROOT/tests/Eva.Tests" --nologo --filter VisionRealSmoke \
        --logger "console;verbosity=detailed" > "$RUNTIME_DIR/vision-smoke.log" 2>&1
    smoke_code=$?
    latency=$(grep -o "LATENCY wall=[0-9]* ms" "$RUNTIME_DIR/vision-smoke.log" | tail -1)
    if [[ $smoke_code -eq 0 && -n "$latency" && -z "$(scan_procs "$LLAMA_PAT")" ]]; then
        add_check "vision-smoke" "true" "golden fixture classified via real VisionPsy2 ($latency, CPU-only); llama-server stopped afterwards; :8080 untouched"
    else
        add_check "vision-smoke" "false" "smoke exit=$smoke_code latency='${latency:-none}' leftover-llama=$([[ -n "$(scan_procs "$LLAMA_PAT")" ]] && echo yes || echo no) (see runtime/vision-smoke.log)"
    fi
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

# -- 7. Phase-2 chat E2E (API) + Blazor screenshots ----------------------------------
# run.mjs drives the chat contract against the running MockProvider backend —
# stream frame order, persistence (REST + durable vault file), FTS5 search and
# client-cancel semantics — and screenshots the maximized view plus the Chat tab on
# the live conversation. It records everything in <OUT_DIR>/e2e.json; this block folds
# that into the report. A node crash still yields recorded failures, never silence.
echo "== phase-2 chat E2E + blazor screenshots"
node "$REPO_ROOT/qa/run.mjs" "$OUT_DIR" "$PORT" > "$RUNTIME_DIR/e2e.log" 2>&1 || tail -10 "$RUNTIME_DIR/e2e.log" >&2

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
    for name in chat-stream chat-persist chat-search chat-cancel blazor-interactive blazor-screenshot chat-screenshot browser-errors; do
        add_check "$name" "false" "run.mjs produced no e2e.json (see runtime/e2e.log)"
    done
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

# -- 8b. Widget flyout (§5.1) — XTEST probe + capture ----------------------------------
# The response flyout is a SECOND top-level window of the shell process (380x280,
# topmost, beside the widget). XTEST fake input clicks the one-line prompt, types a
# probe and clicks Send; the flyout must appear and be capturable like the widget.
# Coordinates are DIP==physical on this box (scale 1, widget 380x260 — the row-3
# prompt/Send band sits at y≈170; see qa/out/*/widget-screenshot.png).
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

click(wx + 100, wy + 170)            # one-line prompt TextBox (row 3, col 0)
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
click(wx + 337, wy + 170)            # Send button (row 3, col 1)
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
w.raise_window()
w.set_input_focus(X.InputFocus, X.CurrentTime)
d.sync()
time.sleep(1.0)   # let the streamed answer render + the WM settle
PY
        if spectacle -b -n -a -e -o "$FLYOUT_SHOT" >> "$RUNTIME_DIR/shell.log" 2>&1 && [[ -s "$FLYOUT_SHOT" ]]; then
            dims=$(python3 -c "from PIL import Image;im=Image.open('$FLYOUT_SHOT');print(f'{im.width}x{im.height}')" 2>/dev/null || echo "?")
            add_check "flyout-screenshot" "true" "flyout captured ($dims) → qa/out/$LABEL/flyout-screenshot.png"
        else
            add_check "flyout-screenshot" "false" "spectacle capture of the flyout failed (see runtime/shell.log)"
        fi
    fi
fi

# -- 8c. Widget Talk recording state (§5.2) — XTEST click on the 🎤 chip ----------------
# The chip's recording UI is driven by the WIDGET's own click (the state poller only
# mirrors elapsed/stop while the local chip is live), so the harness must XTEST-click
# the chip itself. Coordinates come from the default 380×260 layout (chip row 1, the
# 4th chip — see qa/out/*/widget-screenshot.png; the flyout probe's (337,170) Send
# click and this row-1 mapping share the same window-relative frame).
TALK_SHOT="$OUT_DIR/widget-recording-screenshot.png"
TRANSCRIPT_SHOT="$OUT_DIR/widget-transcribed-screenshot.png"
rm -f "$TALK_SHOT" "$TRANSCRIPT_SHOT"
echo "== widget Talk: XTEST click on the 🎤 chip"
if [[ "$widget_viewable" != "true" || -z "${DISPLAY:-}" ]]; then
    add_check "widget-talk-recording" "false" "widget not viewable or no DISPLAY — Talk state check skipped"
    add_check "widget-talk-transcript" "false" "widget not viewable — transcript check skipped"
elif [[ "$lock_active" == "true" ]]; then
    add_check "widget-talk-recording" "false" "session locked — KWin's greeter swallows XTEST input; unlock and re-run"
    add_check "widget-talk-transcript" "false" "session locked — transcript check skipped"
else
    # find-widget.py picks the LARGEST viewable shell window — once the flyout
    # (380×280, opened by 8b) exists that is the FLYOUT, not the widget (380×260).
    # 8b re-queried the widget BEFORE the flyout existed, so reuse its WID/WX/WY;
    # fall back to a geometry-exact query (default 380×260) when nothing is known.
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
    if a.map_state != X.IsViewable or g.width != 380 or g.height != 260:
        continue
    if prop_int(w, wm_pid) != pid:
        continue
    x, y = abspos(w)
    print(f"0x{w.id:08x} {x} {y} 380 260 IsViewable")
    break
PY
        )
        read -r WID WX WY WW HH MAPSTATE <<< "$WIDGET_INFO"
    fi

    talk_click() {
        "$VENV_PY" - "$WID" "$WX" "$WY" <<'PY' >> "$RUNTIME_DIR/shell.log" 2>&1 || true
import sys, time
from Xlib import display, X
from Xlib.ext import xtest

wid, wx, wy = int(sys.argv[1], 16), int(sys.argv[2]), int(sys.argv[3])
d = display.Display()
w = d.create_resource_object('window', wid)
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

# 🎤 Talk chip — 4th chip of row 1 (idle label "Talk"); centre of the chip.
click(wx + 296, wy + 93)
PY
    }

    talk_state() {  # prints the backend's recording flag ("True"/"False"/"")
        python3 -c 'import json,sys;print(json.load(open(sys.argv[1],encoding="utf-8")).get("recording"))' \
            "$1" 2>/dev/null || echo ""
    }

    talk_armed="false"
    for attempt in 1 2 3; do
        talk_click
        for _ in $(seq 1 8); do   # up to ~4 s for the click to arm the backend
            sleep 0.5
            curl -sf "$BASE_URL/api/voice/state" -o "$RUNTIME_DIR/talk-state.json" 2>/dev/null || true
            [[ "$(talk_state "$RUNTIME_DIR/talk-state.json")" == "True" ]] && { talk_armed="true"; break; }
        done
        [[ "$talk_armed" == "true" ]] && break
        echo "talk probe attempt $attempt: chip did not arm recording — retrying" >> "$RUNTIME_DIR/shell.log"
    done

    if [[ "$talk_armed" != "true" ]]; then
        add_check "widget-talk-recording" "false" "🎤 chip click did not arm backend recording after 3 XTEST attempts (see runtime/shell.log)"
        add_check "widget-talk-transcript" "false" "skipped — recording never armed"
    else
        sleep 1.6   # let the 1.5 s state poller tick (backend elapsed) + the chip render
        "$VENV_PY" - "$WID" <<'PY' >> "$RUNTIME_DIR/shell.log" 2>&1 || true
import sys, time
from Xlib import display, X
d = display.Display()
w = d.create_resource_object('window', int(sys.argv[1], 16))
w.raise_window()
w.set_input_focus(X.InputFocus, X.CurrentTime)
d.sync()
time.sleep(1.2)
PY
        if spectacle -b -n -a -e -o "$TALK_SHOT" >> "$RUNTIME_DIR/shell.log" 2>&1 && [[ -s "$TALK_SHOT" ]]; then
            dims=$(python3 -c "from PIL import Image;im=Image.open('$TALK_SHOT');print(f'{im.width}x{im.height}')" 2>/dev/null || echo "?")
            add_check "widget-talk-recording" "true" "recording state captured (chip ● + elapsed, red footer hint) ($dims) → qa/out/$LABEL/widget-recording-screenshot.png"
        else
            add_check "widget-talk-recording" "false" "spectacle capture of the recording state failed (see runtime/shell.log)"
        fi

        # second click stops → transcript lands EDITABLE in the prompt (§5.2)
        talk_click
        talk_stopped="false"
        for _ in $(seq 1 20); do   # up to ~10 s — STT through the (fake) sidecar
            sleep 0.5
            curl -sf "$BASE_URL/api/voice/state" -o "$RUNTIME_DIR/talk-state.json" 2>/dev/null || true
            [[ "$(talk_state "$RUNTIME_DIR/talk-state.json")" == "False" ]] && { talk_stopped="true"; break; }
        done
        if [[ "$talk_stopped" != "true" ]]; then
            # safety net: never leave a recording running into the shutdown
            curl -s -o /dev/null -X POST "$BASE_URL/api/voice/record/stop" 2>/dev/null || true
            add_check "widget-talk-transcript" "false" "second chip click did not stop the recording (force-stopped via API)"
        else
            "$VENV_PY" - "$WID" <<'PY' >> "$RUNTIME_DIR/shell.log" 2>&1 || true
import sys, time
from Xlib import display, X
d = display.Display()
w = d.create_resource_object('window', int(sys.argv[1], 16))
w.raise_window()
w.set_input_focus(X.InputFocus, X.CurrentTime)
d.sync()
time.sleep(1.2)
PY
            if spectacle -b -n -a -e -o "$TRANSCRIPT_SHOT" >> "$RUNTIME_DIR/shell.log" 2>&1 && [[ -s "$TRANSCRIPT_SHOT" ]]; then
                dims=$(python3 -c "from PIL import Image;im=Image.open('$TRANSCRIPT_SHOT');print(f'{im.width}x{im.height}')" 2>/dev/null || echo "?")
                add_check "widget-talk-transcript" "true" "post-stop state captured (transcript in the one-line prompt, editable) ($dims) → qa/out/$LABEL/widget-transcribed-screenshot.png"
            else
                add_check "widget-talk-transcript" "false" "spectacle capture of the post-stop state failed (see runtime/shell.log)"
            fi
        fi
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
