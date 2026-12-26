# Eva QA harness

Der `qa`-Agent-Vertrag hängt an diesem Harness: er startet Eva.Backend mit
MockProvider **und** Eva.Shell (das Avalonia-Widget), prüft die REST/SSE-API und
macht Screenshots der Blazor-UI (Playwright) **sowie** des nativen Widgets
(X11/spectacle).

## Aufruf

```bash
bash qa/run.sh <label>          # z. B. bash qa/run.sh shell-check
```

- Port: standardmäßig **5080**, überschreibbar via `EVA_QA_PORT=<port> bash qa/run.sh <label>`
  (der Port muss frei sein — der Harness verweigert den Start, wenn nicht).
- Artefakte landen unter `qa/out/<label>/`:
  - `report.json` — `{ label, timestamp, checks: [{name, pass, detail}], screenshots: [...] }`
  - `screenshot.png` — Playwright-Screenshot von `http://127.0.0.1:<port>/` (Blazor)
  - `chat-screenshot.png` — Chat-Tab mit aktiver Konversation (`/?chat=<id>`-Deep-Link)
  - `widget-screenshot.png` — Screenshot des Avalonia-Widgets (X11/spectacle)
  - `flyout-screenshot.png` — Screenshot des Antwort-Flyouts (§5.1, XTEST-getriggert)
  - `e2e.json` — Ergebnis der Chat-API-Checks aus `qa/run.mjs` (`{checks, shots, conversationId}`)
  - `runtime/` — isolierte EVA_*-Verzeichnisse (config/data/vault), `app.log`,
    `shell.log`, `build.log`, `e2e.log`, `backend.pid`, `shell.pid`, `find-widget`-Ausgabe
- Exit-Code: **0** wenn alle Checks pass, **1** sonst.

## Windows (Git Bash, Phase 7)

`bash qa/run.sh <label>` runs unchanged. Differences:

- The widget checks come from `qa/widget_windows.py` (ctypes + Pillow): `PrintWindow`
  of the shell's own windows only, input posted to those windows (mouse, focus,
  clipboard and microphone are not touched). Extra checks: frameless/always-on-top, DPI,
  minimize, close-to-tray, tray click/menu/Quit, no leftover processes.
- Coordinates are DIPs, so any display scale works.
- Linux-only features are reported as `SKIP` with the reason (audio playback, real
  foreground-window capture); the tray red-dot swap is skipped as well.
- `EVA_QA_OPEN_BROWSER=1` additionally verifies the Maximized button; it opens a tab in
  the default browser which the harness cannot close.
- Prerequisites: Python 3 with Pillow (`python`), Node + `npm install` +
  `npx playwright install chromium`, and a sidecar venv — `sidecar/voice/.venv`, or set
  `EVA_QA_SIDECAR_PYTHON` to any python.exe with fastapi, uvicorn, python-multipart,
  pydantic and numpy (enough for the fake engines).

## Phase 8 (capture)

The backend runs with `capture:e2e` (synthetic screenshot), so the harness never captures the
desktop. `capture-screen-attachment` covers the Screen attachment flow on every platform.
Windows only (SKIP on Linux): `wgc-fixture-window` (real Windows.Graphics.Capture of a test-owned
window, via `dotnet test`), `worklog-windows-platform` (production wiring on the second, seam-free
backend) and `widget-screen-attach` (Screen chip click; widget excluded from capture and restored).

`capture-region` covers the Partial crop API everywhere. Windows only: `widget-partial-overlay`
(one overlay per monitor, Esc / right-click cancel) and `widget-partial-attach` (posted drag).
The shell runs with `EVA_SHELL_OVERLAY_BACKDROP=synthetic` (opaque overlay, so its screenshot
holds no user content); the overlays briefly cover the screen during these two checks.

## Audio (Phase 8c)

The harness exports `Audio__Provider=fake` (and on Windows `Audio__Playback=silent`): it never
opens the microphone or system audio. `audio-system-setting` covers the opt-in. Real WASAPI
capture and playback are manual checks.

## Checks

| Check | Was geprüft wird |
|---|---|
| port-free | Port frei (kein fremder Prozess wird gekillt) |
| build | `dotnet build` der **Runtime-Projekte** (Eva.Backend + Eva.Shell) |
| health | `GET /api/health` → `status=ok` |
| vault-own-repo | Vault-Verzeichnis owns sein eigenes `.git` (keine Parent-Repo-Kommits) |
| state | `GET /api/state` → Counter 3/7/2/4, 8 Templates, Recording aus |
| templates-crud | `POST /api/templates` → 201, `DELETE` → 204 |
| sse-events | `GET /api/events` liefert initialen `connected`-Frame |
| cross-origin-guard | `Origin: http://evil.example` → 403 (§9) |
| shell-process-up | Eva.Shell-Prozess lebt nach dem Start |
| chat-stream | `POST /api/chat/stream`: `chat-conversation` zuerst, ≥1 `chat-token`, `chat-done` zuletzt, kein `chat-error` |
| chat-persist | Konversation in `/api/conversations` (+ provider `mock`), Thread user+assistant, Attachments-Metadaten kind/mimeType/sizeBytes, **keine** Base64-Bildbytes im Vault-File (§6.1) |
| chat-search | `/api/search/messages?q=<token>` findet den Turn mit `conversationTitle`; leeres `q` → `[]` |
| chat-cancel | Client-Abbruch mitten im Stream persistiert KEINE Assistant-Nachricht (Message-Count unverändert) |
| blazor-screenshot | Blazor-Page rendert "Eva — Maximized View" + 4 Tab-Platzhalter |
| chat-screenshot | Chat-Tab mit aktiver Konversation gerendert (Bubbles + Sidebar-Eintrag) |
| widget-window-visible | Widget-Fenster per `_NET_WM_PID` gefunden, `IsViewable`, Geometrie > 0 |
| widget-screenshot | `spectacle`-Aktivfenster-Grab des Widgets erfolgreich (nicht-leere Datei) |
| widget-flyout | XTEST-Klick in den Widget-Prompt + Send öffnet das Antwort-Flyout als zweites Fenster (§5.1). Schlägt fehl, wenn der Session-Lock aktiv ist (Greeter frisst XTEST-Input) — dann Display entsperren und erneut ausführen |
| flyout-screenshot | `spectacle`-Grab des Flyouts erfolgreich |
| voice-sidecar-venv | Sidecar-venv-python existiert; `EVA_VOICE_SIDECAR_PYTHON` zeigt auf einen `--engines fake`-Wrapper (deterministische STT/TTS ohne Modell-Downloads) |
| voice-health | `GET /api/voice/state` bei Boot erreichbar; **kein** Sidecar-Prozess vor erster Nutzung (lazy §6.5) |
| voice-transcribe | generierte Tone-WAV-Upload → 200 `{text=fake-Transkript, language=en, duration_s≈0.5}`; Sidecar lazy gestartet |
| voice-speak | `play=false` → 200 `audio/wav` + `X-Sample-Rate=24000`/`X-Voice`/`X-Language`, RIFF-PCM-mono-16-bit-Body; `play=true` → getrackter Player, danach **keine** orphan pw-play/paplay |
| voice-talk-flow | `record/start` (Cap 120 s) → State recording=true → `record/stop` → `{fake-Transkript, ~2 s}` → recording=false (§5.2) |
| vision-disabled | `vision:useLocalVisionOnly=false` → Bild-Anhang fällt auf den LLM-Pfad zurück (token+done, kein error); kein llama-server gespawnt (§6.3/§13) |
| vision-smoke | **opt-in** (`EVA_QA_VISION_SMOKE=1`): Golden-Fixture-Klassifikation durch echtes VisionPsy2 (CPU-only, dynamischer Port, nie :8080), Latenz im Detail; Server danach weg |
| widget-talk-recording | XTEST-Klick auf die 🎤-Chip → Recording-State (rotes ● + Backend-Elapsed) als `widget-recording-screenshot.png` |
| widget-talk-transcript | zweiter Klick stoppt → Transript im Prompt editierbar (§5.2) als `widget-transcribed-screenshot.png` |

## Phase-3: Voice & Vision

Der Harness startet das Backend mit `EVA_VOICE_SIDECAR_PYTHON` → Wrapper-Skript, das das
**echte** Sidecar-venv-python mit `--engines fake` ausführt (Stubb-STT/TTS: deterministischer
Transkript-Text, Sinus-Speech — keine Modell-Downloads, §13). Die echten Engines bleiben über
das opt-in Sidecar-pytest (`-m real`) und den opt-in Vision-Smoke abgedeckt:

```bash
EVA_QA_VISION_SMOKE=1 bash qa/run.sh <label>   # zusätzlich: echte VisionPsy2-Klassifikation
```

Prozess-Scans (Sidecar/llama-server/Player-Orphans) nutzen den `[x]`-Klammern-Trick, damit
das Muster sich nie selbst matcht (AGENTS.md). Der Talk-State-Check klickt per XTEST auf die
🎤-Chip (Row 1, 4. Chip) — der Recording-State des Widgets wird nur durch den eigenen Klick
getrieben (der State-Poller spiegelt nur Elapsed/Stop, solange der Chip lokal live ist).

## Build-Scope

Der Harness baut bewusst nur die **Runtime-Projekte**, die er startet
(`Eva.Backend` — zieht `Eva.Web` via ProjectReference — und `Eva.Shell`), **nicht**
das Test-Projekt. Tests laufen separat via `dotnet test`. Das entkoppelt den Harness
von temporärem Test-seitigem Churn (z. B. einem parallelen Backend-Refactoring), und
ein Runtime-Harness braucht ohnehin nur die lauffähigen Binaries.

## Widget-Screenshot (Linux-Quirks)

Auf dieser NVIDIA/KWin-Box sind `XGetImage`/`xwd` kaputt und `xdotool`/`scrot` fehlen
(siehe `spike/REPORT.md`). Das funktionierende Muster (aus `spike/tools/capture-all.sh`):

1. `qa/find-widget.py` (läuft aus `/tmp/opencode/venv/bin/python`, das python-Xlib
   bringt) walked den X11-Window-Tree, matcht `_NET_WM_PID` gegen die Shell-PID und
   wählt das größte `IsViewable`-Fenster (mit Titel-Fallback "Eva").
2. Xlib fokussiert das Fenster (`raise_window` + `set_input_focus`, kein Focus-Stealing
   fremder Fenster) und lässt den WM 1.2 s settlen.
3. `spectacle -b -n -a -e -o <file>` grabbt das **Aktivfenster** (Hintergrundmodus,
   keine Notification, ohne Dekorationen).

## Prozess-Hygiene

Backend **und** Shell werden als direkte Kindprozesse gestartet (`exec dotnet <dll>`),
ihre PIDs landen in `runtime/backend.pid` bzw. `runtime/shell.pid` und werden über
`trap EXIT/INT/TERM` sauber beendet (kill, dann bis zu 12 s Warten — das Graceful-Dispose
des Backends braucht länger als das alte 5-s-Fenster, weil der Sidecar-Host allein 8 s
GracefulStopTimeout hat — dann kill -9; Shell zuerst, dann Backend). **Nie `pkill -f`
verwenden** — Self-Match-Gefahr laut AGENTS.md. Nach dem Lauf darf `pgrep -f Eva.Shell`
bzw. `pgrep -f Eva.Backend` leer sein.

Zusätzlich sweep't `sweep_orphans` (beim Start und am Ende von `cleanup`) verwaiste
Sidecar-/llama-server-Prozesse **per PID** weg: Parent tot, Zombie oder kein
`Eva.Backend`-Parent (zu systemd/init reparented). Sidecars einer *lebenden* fremden
Eva-Instanz (Parent = deren Backend) bleiben unangetastet; Player (pw-play/paplay)
werden bewusst NICHT gesweept (User-Audio darf überleben, Eva-Player enden in Sekunden).
Ohne den Sweep überlebten Sidecars früherer Läufe als Orphans und ließen den
`voice-health`-Check (lazy start) fälschlich fehlschlagen.

## Voraussetzungen

- .NET SDK 10, `git`, `curl`, `python3`, `spectacle`, `xwininfo`, `xprop`
- Playwright + Chromium im Repo-`node_modules` (`npx playwright install chromium`,
  falls der Browser fehlt)
- python-Xlib im venv `/tmp/opencode/venv` (`/tmp/opencode/venv/bin/pip install Xlib`)
- Eine laufende X-Session (`DISPLAY` gesetzt) für den Widget-Screenshot; ohne
  `DISPLAY` schlagen `widget-window-visible`/`widget-screenshot` fehl, der Rest läuft.
