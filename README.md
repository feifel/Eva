# Eva

Persönliche Arbeits-Agent-App: Worklog-Pipeline, TODOs, Chat (LLM), Wiki —
ein .NET-10-Prozess (Backend + Blazor-UI), eine Avalonia-Shell als Thin Client,
ein Python-Voice-Sidecar. Quelle der Wahrheit: [`SPECS.md`](SPECS.md).

**Aktueller Stand: Phase 1 — Skeleton** (Backend-Host, Blazor-Platzhalter-UI,
Git-Vault-Fundament, SQLite-Cache, MockProvider). Phasen 2–11 siehe SPECS §14.

## Repo-Struktur (SPECS §12)

```
Eva.slnx
src/
  Eva.Backend/   ← Generic Host + Kestrel (127.0.0.1), REST/SSE-API, Storage, Mocks
  Eva.Web/       ← Blazor RCL: Maximized View (4 Tabs, Phase-1-Platzhalter)
tests/
  Eva.Tests/     ← xUnit (in-memory/temp SQLite, temp Vaults, WebApplicationFactory)
qa/              ← QA-Harness (bash qa/run.sh <label>) — siehe qa/README.md
sidecar/         ← Python-Voice-Sidecar (Phase 3+)
spike/           ← Phase-0-Vision-Spike (abgeschlossen)
```

`Eva.Shell` (Avalonia) kommt in einem Folgeschritt — bewusst noch nicht angelegt.

## Build / Run / Test

```bash
dotnet build Eva.slnx        # bauen
dotnet test Eva.slnx         # xUnit-Suite (39 Tests, MockProvider-basiert, keine Cloud/Modelle)
```

Backend starten (MockProvider, kein llama-server, kein Sidecar):

```bash
dotnet run --project src/Eva.Backend
# → http://127.0.0.1:5080  (Blazor-UI)  +  /api/*  (REST/SSE)
```

QA-Harness (API-Checks + Screenshot, isolierte Runtime-Verzeichnisse):

```bash
bash qa/run.sh dev-check     # → qa/out/dev-check/report.json
```

## Konfiguration & Pfade (SPECS §6.9, cross-platform)

| Was | Pfad (Linux) | Override |
|---|---|---|
| User-Config | `~/.config/Eva/config.json` | `EVA_CONFIG_DIR` |
| Daten (Logs, Cache-DB) | `~/.local/share/Eva/` (`eva-cache.db`, `logs/`) | `EVA_DATA_DIR` |
| Git-Vault (Dauerdaten) | `~/Eva-Data` (wird bei Bedarf `git init`-iert) | `EVA_VAULT_DIR` (höchste Priorität), sonst Key `vaultPath` in config.json (`~` wird expandiert) |
| Port | 5080 | `EVA_PORT` (höchste Priorität), sonst Key `port` in config.json |

Defaults liegen in `src/Eva.Backend/appsettings.json`. Precedence (höchste zuerst):
**Env (`EVA_PORT`) > user config.json > appsettings.json**. Das generische `PORT`-Env
wird bewusst NICHT ausgewertet. Settings zur Laufzeit: `GET/PUT /api/settings` —
persistiert in der Tabelle `settings`, Mirror runtime-fähiger Keys in `config.json`
**und** durable in den Vault (`settings/settings.json`). Nutzer-Templates liegen als
`templates/<id>.json` im Vault (Save = Commit); die SQLite-Tabellen sind stets
rebuildbar. Secrets gehören in den Platform-Credential-Store, nie in Config oder Vault (§9).

### Jira unter Windows einrichten

1. **Anmeldeinformationsverwaltung → Windows-Anmeldeinformationen → Generische Anmeldeinformationen hinzufügen**: Als Adresse `Eva/jira/pat` eintragen, als Benutzername `eva` und als Kennwort den Jira-PAT.
2. In `%APPDATA%\Eva\config.json` auf oberster Ebene den Abschnitt `jira` ergänzen. Für eine Jira-Data-Center-Instanz mit PAT sieht er so aus:

   ```json
   "jira": {
     "baseUrl": "https://jira.bottomline.tech",
     "authMode": "server",
     "defaultProject": "MP"
   }
   ```

   Für Jira Cloud `authMode` auf `cloud` setzen, die Cloud-Site als `baseUrl` eintragen und den Atlassian-API-Token unter `Eva/jira/pat` speichern. Die Konto-E-Mail kommt als Kennwort in eine zweite generische Anmeldeinformation `Eva/jira/email` (Benutzername ebenfalls `eva`).
3. Eva neu starten. Die Jira-Ansichten und ihre JQL-Abfragen liegen im Vault in `requests/JiraTickets/config.json` und `requests/RoadmapReady/config.json`.

Die Tempo-Arbeitszeitübermittlung unterstützt derzeit nur Jira Cloud und benötigt einen separaten Tempo-Token unter `Eva/tempo/apiToken`.

## Microsoft 365: temporärer Testmodus (nur Windows)

`m365:enabled=true` + `m365:testTokenMode=true` (Standard: aus): Das Widget fragt nach einem
Graph-Explorer-Access-Token; er bleibt nur im Arbeitsspeicher. Nicht produktionstauglich:
kurzlebig, kein Refresh, noch kein lokaler API-Token (§9) — ein anderer lokaler Prozess
könnte einen Token setzen. Details: SPECS.md §16.

## Sicherheit (SPECS §9)

- Bindung **ausschließlich 127.0.0.1**.
- Cross-Origin-Guard: Anfragen mit fremdem `Origin`-Header → 403.
- Keine Telemetrie, keine externen Calls außer konfigurierten Providern.
- Screenshots existieren nur in RAM (§6.1) — Phase 1 macht gar keine Captures.

## API-Überblick (Phase 1)

| Endpoint | Zweck |
|---|---|
| `GET /api/health` | `{status, version, port}` |
| `GET /api/state` | Snapshot: Counter (3/7/2/4 Mock), 8 Templates, Recording-Status |
| `GET/PUT /api/settings` | Settings-Persistenz |
| `GET /api/templates`, `POST /api/templates`, `GET/PUT/DELETE /api/templates/{id}` | Template-CRUD (§5.3) |
| `GET /api/events` | SSE: `connected`-Frame, Heartbeats (15 s), `state-changed` |
