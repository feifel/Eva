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
  - `widget-screenshot.png` — Screenshot des Avalonia-Widgets (X11/spectacle)
  - `runtime/` — isolierte EVA_*-Verzeichnisse (config/data/vault), `app.log`,
    `shell.log`, `build.log`, `backend.pid`, `shell.pid`, `find-widget`-Ausgabe
- Exit-Code: **0** wenn alle Checks pass, **1** sonst.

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
| blazor-screenshot | Blazor-Page rendert "Eva — Maximized View" + 4 Tab-Platzhalter |
| widget-window-visible | Widget-Fenster per `_NET_WM_PID` gefunden, `IsViewable`, Geometrie > 0 |
| widget-screenshot | `spectacle`-Aktivfenster-Grab des Widgets erfolgreich (nicht-leere Datei) |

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
`trap EXIT/INT/TERM` sauber beendet (kill, dann Warten, dann kill -9; Shell zuerst,
dann Backend). **Nie `pkill -f` verwenden** — Self-Match-Gefahr laut AGENTS.md. Nach
dem Lauf darf `pgrep -f Eva.Shell` bzw. `pgrep -f Eva.Backend` leer sein.

## Voraussetzungen

- .NET SDK 10, `git`, `curl`, `python3`, `spectacle`, `xwininfo`, `xprop`
- Playwright + Chromium im Repo-`node_modules` (`npx playwright install chromium`,
  falls der Browser fehlt)
- python-Xlib im venv `/tmp/opencode/venv` (`/tmp/opencode/venv/bin/pip install Xlib`)
- Eine laufende X-Session (`DISPLAY` gesetzt) für den Widget-Screenshot; ohne
  `DISPLAY` schlagen `widget-window-visible`/`widget-screenshot` fehl, der Rest läuft.
