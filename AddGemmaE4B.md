# AddGemmaE4B

Auftrag für einen KI-Agenten: Gemma 4 E4B-it (Text + Vision) als zusätzliches Modell hinter der bereits genutzten OpenAI-kompatiblen Base-URL `http://127.0.0.1:8080/v1` bereitstellen, ohne die bestehende LLM-Anbindung der Applikation zu brechen. Arbeite die Abschnitte in dieser Reihenfolge ab, triff keine Annahmen über Punkte aus Abschnitt 10 und melde Messwerte statt Vermutungen.

## 1. Ausgangslage

- Windows, NVIDIA RTX PRO 2000 (Blackwell, sm_120), 8 GB VRAM, 64 GB RAM. Treiber R580+, CUDA 13, Visual C++ Redistributable. llama.cpp-Build mit cu130 (Blackwell braucht ein aktuelles Build).
- Die Applikation spricht bereits mit einer LLM über `http://127.0.0.1:8080/v1` (OpenAI-kompatibel). Welcher Server, welches Modell und welcher Modellname, ist unbekannt und muss in Schritt 0 ermittelt werden.
- Neu dazukommen soll Gemma 4 E4B-it: 4,5 Mrd. effektive Parameter (8 Mrd. inkl. Per-Layer-Embeddings), Text + Bild + Audio, 128K Kontext, Apache 2.0.

## 2. Harte Randbedingung: 8 GB VRAM

Es passt immer nur ein Modell gleichzeitig in den VRAM (Q4_K_M ca. 5 GB plus Projektor ca. 1 GB plus KV-Cache plus Compute-Buffer). "Zweiter Server auf anderem Port, beide laufen parallel" ist daher keine Option. Jede Lösung muss Modelle laden, entladen oder umschalten. Ein stiller Fallback in den RAM ist zu vermeiden und im Log zu prüfen.

## 3. Schritt 0: Ist-Zustand ermitteln (nicht überspringen)

1. Wer antwortet auf Port 8080? Prozess und Binary ermitteln (Tasklist, Startbefehl, Dienst, geplanter Task), Version prüfen. Wenn es `llama-server` ist: `llama-server --help` muss `--models-preset` und `--models-max` kennen, sonst ist der Build zu alt für den Router-Modus.
2. `GET http://127.0.0.1:8080/v1/models` aufrufen und den Modellnamen notieren, den die App heute sendet. Auch prüfen, ob ein API-Key verlangt wird.
3. App-Konfiguration lesen: Wo stehen Base-URL, API-Key und Modellname? Gibt es Timeouts, Streaming, Tool-Calls, `response_format`, Bild-Input? Wird der Modellname pro Request gesetzt oder global?
4. Freien VRAM messen: `nvidia-smi --query-gpu=memory.used,memory.total --format=csv`. Bei laufendem Bestandsmodell ist der Wert die Obergrenze für alles Weitere.
5. Ergebnis dokumentieren, dann erst die Architektur wählen.

## 4. Zielarchitektur

### Variante A (bevorzugt): ein `llama-server` im Router-Modus auf Port 8080

Voraussetzung: der Bestandsserver ist `llama-server` und der Agent darf dessen Startkonfiguration ändern.

- Der Einzelmodell-Server wird durch einen Router ersetzt: `llama-server` ohne `-m`, mit `--models-preset` und `--models-max 1`.
- Das bestehende Modell bekommt ein eigenes Preset mit unverändertem Alias, damit die App ohne jede Änderung weiterläuft.
- Gemma kommt als weitere Presets dazu. Das Feld `model` im Request wählt, welches Modell geladen wird; mit `--models-max 1` liegt immer nur eine Instanz im VRAM.

### Variante B: Umschalten zwischen zwei Servern

Wenn der Bestandsserver nicht `llama-server` ist oder nicht ersetzt werden darf: Gemma-Server auf Port 8081, die App bekommt zwei Profile (bestehendes Modell, Gemma). Umschalten heißt hier Server stoppen und den anderen starten, nie parallel. Optional ein kleiner Reverse-Proxy auf 8080, der anhand des `model`-Felds an 8081 oder den Bestandsserver verteilt und jeweils nur einen Server laufen lässt.

Entscheidungsregel: Variante A, wenn der Bestandsserver `llama-server` ist und die Startkonfiguration geändert werden darf. Sonst Variante B. Der Agent begründet die Wahl in einem Satz und mischt die Varianten nicht.

## 5. Modell und Dateien

Verifizierte Bezugsquellen (Stand 2026-12-26):

- Offiziell: `ggml-org/gemma-4-E4B-it-GGUF` (Text-GGUF plus multimodaler Projektor).
- Offizielle QAT-Gewichte in 4 Bit: `google/gemma-4-E4B-it-qat-q4_0-gguf` (Quantisierung im Training simuliert; laut Gemma-Doku die bevorzugte 4-Bit-Variante). Dateigröße vor dem Download prüfen.
- Community: `unsloth/gemma-4-E4B-it-GGUF` mit Q4_K_M 4,98 GB, Q5_K_M 5,48 GB, Q8_0 8,19 GB und `mmproj-F16.gguf` 0,99 GB. Q4_K_M ist der Startpunkt; Q8_0 passt nicht in 8 GB.

Regeln für den Projektor:

- Bei E4B enthält die `mmproj`-Datei Vision- und Audio-Encoder zusammen (ca. 0,95 bis 0,99 GB, BF16/F16). Sie muss zum Text-GGUF derselben Modellversion passen, sonst bricht das Laden mit einem `n_embd`-Mismatch ab.
- Ein vision-only-Projektor ohne Audio-Encoder kursiert als Community-Umbau. Er ist ungeprüft; nur verwenden, wenn die Datei und ihre Kompatibilität verifiziert sind, sonst den offiziellen Projektor nehmen.
- Alle Dateien eines multimodalen Modells in ein gemeinsames Unterverzeichnis legen, zum Beispiel `models/gemma-4-e4b/`. Im Router-Modus wird eine `mmproj`-Datei im selben Unterverzeichnis automatisch als Projektor erkannt.

Download: entweder `llama-server -hf ggml-org/gemma-4-E4B-it-GGUF:Q4_K_M` (lädt Text-GGUF und Projektor in den llama.cpp-Cache) oder manuell mit `hf download` in das Verzeichnis, das als `--models-dir` bzw. in den Presets referenziert wird.

## 6. Serverkonfiguration

`models.ini` (Beispiel, Pfade und Werte an den Ist-Zustand anpassen):

```ini
version = 1

[*]
jinja = on
flash-attn = on
cache-type-k = q8_0
cache-type-v = q8_0
ctx-size = 16384
; n-gpu-layers hier bewusst NICHT setzen: sonst ist die automatische
; VRAM-Einpassung (--fit) deaktiviert und ein knappes Modell bricht mit OOM ab.

[bestehendes-modell]
model = C:\Modelle\bestehendes-modell.gguf
ctx-size = 16384
alias = <exakter Modellname, den die App heute sendet>

[gemma-4-e4b]
model = C:\Modelle\gemma-4-e4b\gemma-4-E4B-it-Q4_K_M.gguf
ctx-size = 16384
temp = 1.0
top-p = 0.95
top-k = 64

[gemma-4-e4b-vision]
model = C:\Modelle\gemma-4-e4b\gemma-4-E4B-it-Q4_K_M.gguf
mmproj = C:\Modelle\gemma-4-e4b\mmproj-gemma-4-E4B-it-F16.gguf
ctx-size = 16384
image-max-tokens = 280
alias = gemma-vision
```

Start (PowerShell):

```powershell
llama-server --host 127.0.0.1 --port 8080 `
  --models-preset C:\Modelle\models.ini `
  --models-max 1 `
  --sleep-idle-seconds 300
```

Bedeutung der Einstellungen, damit der Agent nicht versehentlich das Gegenteil konfiguriert:

| Einstellung | Zweck |
| --- | --- |
| `--models-preset` | INI-Datei mit einem Abschnitt pro Modell. Schlüssel sind `llama-server`-Optionen ohne führende Bindestriche. |
| `--models-max 1` | Maximal eine Modellinstanz gleichzeitig. Der Router zählt Instanzen, nicht Speicher; er prüft nicht, ob zwei Modelle in den VRAM passen. |
| `--sleep-idle-seconds 300` | Gibt den Speicher einer ungenutzten Instanz nach 300 Sekunden frei. |
| `jinja = on` | Chat-Template und Tool-Calling. In aktuellen Builds ist Jinja Standard, in älteren nicht; deshalb explizit setzen. |
| `cache-type-k/v = q8_0` | KV-Cache in 8 Bit statt f16, spart VRAM. |
| `flash-attn = on` | Flash Attention; in aktuellen Builds `on`, `off` oder `auto`. |
| `ctx-size` | Kontext pro Instanz. Auf 8 GB mit 16384 beginnen, nicht mit 32768. `ctx-size = 0` bedeutet Trainingskontext und ist in `[*]` verboten. |
| `image-max-tokens` | Obergrenze der Bild-Tokens bei dynamischer Auflösung. Niedrige Werte sparen VRAM und Kontext, hohe Werte sind für OCR nötig. |
| `mmproj` | Multimodaler Projektor für Bild- und Audio-Input. Ohne ihn ist die Instanz text-only. |

Zwei Presets auf dieselbe GGUF-Datei (text-only und vision) sind Absicht: Die App wählt die Vision-Instanz nur, wenn ein Bild mitgeschickt wird, und spart sonst den Projektor-Speicher.

## 7. App-Integration

- Base-URL bleibt `http://127.0.0.1:8080/v1`. Ohne `--api-key` akzeptiert `llama-server` jeden Key, auch einen leeren; die App darf also keinen Key erzwingen müssen. Falls der Bestandsserver einen Key verlangt, muss der Router ihn ebenfalls setzen.
- Modellwahl erfolgt ausschließlich über das Feld `model` (Preset-Name oder Alias). Sonst ändert sich am Request nichts.
- Text: normaler Chat-Request. Sampling laut Modellkarte `temperature=1.0`, `top_p=0.95`, `top_k=64`.
- Vision: Content-Parts mit `image_url`, base64-Data-URI oder HTTP-URL, gegen die Instanz mit Projektor. Beispiel:

```json
{
  "model": "gemma-4-e4b-vision",
  "messages": [{
    "role": "user",
    "content": [
      {"type": "image_url", "image_url": {"url": "data:image/jpeg;base64,..."}},
      {"type": "text", "text": "Was zeigt dieses Bild?"}
    ]
  }],
  "max_tokens": 512
}
```

- Thinking: über das Token `<|think|>` im System-Prompt einschalten. Die Gedankengänge erscheinen in `reasoning_content`, nicht in `content`. `chat_template_kwargs` (zum Beispiel `{"enable_thinking": false}`) und `reasoning_format` sind Build-abhängig und vor Produktivnutzung zu testen.
- Tools: setzt `--jinja` voraus; Antwort mit `tool_calls` und `finish_reason: tool_calls`.
- Streaming: SSE wie bisher. Der erste Request nach einem Modellwechsel lädt das Modell und dauert deutlich länger als normale Requests; HTTP-Timeouts der App prüfen oder das Modell vorher laden:

```powershell
curl.exe -X POST http://127.0.0.1:8080/models/load  -H "Content-Type: application/json" -d "{\"model\":\"gemma-4-e4b-vision\"}"
curl.exe -X POST http://127.0.0.1:8080/models/unload -H "Content-Type: application/json" -d "{\"model\":\"gemma-4-e4b\"}"
```

## 8. Abnahmekriterien (ausführen und protokollieren)

1. `GET /v1/models` listet das Bestandsmodell und beide Gemma-Presets; Status der Instanzen ist erkennbar.
2. Der bisherige Modellname liefert unverändert Antworten; ein Selbsttest der App läuft durch.
3. Text-Chat gegen `gemma-4-e4b`, auf Deutsch, mit sinnvoller Antwort.
4. Vision-Chat gegen `gemma-4-e4b-vision` mit einem Testbild, das drei blaue Quadrate enthält; die Zählung muss stimmen. Zweiter Test mit einem Screenshot und OCR-Frage.
5. VRAM nach jedem Schritt messen. Kein OOM, kein stiller RAM-Fallback: im Server-Log prüfen, ob alle Schichten auf der GPU liegen.
6. Modellwechsel Bestand -> Gemma -> Bestand: Ladezeit messen, kein OOM, keine zwei gleichzeitig geladenen Instanzen. Falls der Router bei knappem VRAM nicht von selbst entlädt, vor dem Wechsel explizit `/models/unload` aufrufen.
7. Streaming-Smoke-Test und Tool-Call-Smoke-Test gegen Gemma.
8. Bild mit hohem Tokenbudget: Verhalten bei OOM dokumentieren und Step-down-Reihenfolge festhalten (`image-max-tokens` 280 -> 140 -> 70, `ctx-size` 16384 -> 8192).

## 9. Typische Fehlerbilder

| Symptom | Ursache und Gegenmaßnahme |
| --- | --- |
| `n_embd`-Mismatch beim Start | Projektor passt nicht zum Text-GGUF. Projektor aus derselben Quelle und Version nehmen. |
| Bild wird ignoriert, Modell antwortet auf Text | Projektor nicht geladen. In `/v1/models` und im Log prüfen, ob die Instanz multimodal ist. |
| `cudaMalloc failed: out of memory` beim ersten Bild | Bildbudget oder Kontext zu hoch. `image-max-tokens` und `ctx-size` senken. |
| Ausgabe zerfällt, Template wirkt nicht | Jinja fehlt. `jinja = on` setzen. |
| Modell nicht gefunden (404) | `model`-Feld muss Preset-Name oder Alias treffen. Namen aus `/v1/models` übernehmen. |
| Preset-Werte scheinen ignoriert | Konflikte mit Router-CLI-Argumenten. Modellspezifische Werte in den Modellabschnitt, nicht in die Router-Kommandozeile. |
| Zwei Modelle gleichzeitig im VRAM | `--models-max` zu hoch oder zweite Instanz manuell geladen. Auf 1 setzen. |
| Erste Anfrage nach Wechsel bricht ab | Ladezeit über dem App-Timeout. Timeout erhöhen oder `/models/load` vorwärmen. |

## 10. Nicht verifiziert (prüfen, nicht annehmen)

- VRAM-Verbrauch pro Token KV-Cache für E4B auf dieser Karte. 16384 ist ein Startwert, 32768 ist auf 8 GB nicht garantiert.
- Router-Modus unter Windows: dokumentiert ist, dass Kindprozesse auf `127.0.0.1` lauschen; Windows ist nicht Teil der Doku, die dem Agenten vorliegt.
- Priorität zwischen Router-Kommandozeile, Modellabschnitt und `[*]`: Die Quellen widersprechen sich. Prüfbar über `/v1/models`, das die Preset-Konfiguration mit ausgibt.
- Ob der Router ein Modell entlädt, bevor er das nächste lädt.
- Ob die Schlüssel `model` und `mmproj` im Preset vom Router als Steuerargumente überschrieben werden. Im Zweifel `--models-dir` mit Unterverzeichnis-Layout verwenden, dort wird der Projektor automatisch zugeordnet.
- Größe der offiziellen QAT-4-Bit-Datei.
- Herkunft und Kompatibilität des vision-only-Projektors.
- Ob es für Gemma 4 ein Äquivalent zu `--ple-io ram` gibt, um Embedding-Tabellen im RAM zu halten. Nicht ungeprüft portieren.

## 11. Zu liefernde Artefakte

- `models.ini` und das Startskript (bzw. der angepasste Startbefehl des Bestandsservers).
- Diff der App-Konfiguration: Modellname für Gemma, optional Profil für den Wechsel.
- Ein kurzer Report mit Messwerten: VRAM je Konfiguration, Ladezeiten beim Modellwechsel, Tokens pro Sekunde, Ergebnis der Abnahmekriterien, sowie eine Liste aller geänderten Dateien.

## 12. Quellen (geprüft am 2026-12-26)

- llama.cpp Router-Modus und Modellverwaltung: https://huggingface.co/blog/ggml-org/model-management-in-llamacpp
- Presets pro Modell (PR 17859): https://github.com/ggml-org/llama.cpp/pull/17859
- Server-README (OpenAI-API, Multimodal, Flags): https://github.com/ggml-org/llama.cpp/blob/master/tools/server/README.md
- Gemma-Doku zu llama.cpp (Repos, QAT, Projektor): https://gemma.ai/deployment/llamacpp/
- Dateigrößen und Projektor: https://huggingface.co/unsloth/gemma-4-E4B-it-GGUF
- Praxisbericht zu Router, Presets und VRAM-Grenzen: https://yetano.app/yaais/docs/llamacpp-models/
