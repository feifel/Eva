# Eva voice sidecar (`sidecar/voice/`)

Stateless Python (FastAPI) STT/TTS sidecar per **SPECS.md §6.5**. The .NET
backend starts it as a managed child process (dynamic loopback port, optional
Bearer key — see `ManagedProcessHost`), sends WAV audio over HTTP, and SIGTERMs
it after idle. It is **replaceable by any implementation of this HTTP
contract** without core changes (§6.5); microphone capture never lives here
(it stays in the .NET core behind `IAudioCaptureProvider`).

| Endpoint | Form | Purpose |
|---|---|---|
| `GET /health` | JSON | liveness + which models are loaded |
| `GET /v1/models` | JSON | available voices / capabilities (+ active STT engine) |
| `POST /v1/audio/transcriptions` | multipart: `file` (WAV), `language` (default `en`, `de` or `auto` selectable) | STT → `{"text", "language", "duration_s"}` — `auto` → the engine detects the language and the response reports the DETECTED code |
| `POST /v1/audio/speech` | JSON: `{"input", "voice", "language", "speed"}` | TTS → 24 kHz mono WAV stream; with `X-Eva-Stream: 1` → **chunked, one WAV per sentence** (§6.5 streaming TTS) |

Error responses use a uniform shape: `{"error": {"message": ..., "type": ...}}`
(4xx for bad input, 503 if a model fails to load).

## Layout

```
sidecar/voice/
├── app.py              FastAPI app factory + CLI entry (binds 127.0.0.1 only)
├── stt.py              SttEngine seam: NemotronSttEngine (default, Wave 1) +
│                       WhisperSttEngine (fallback) + FakeSttEngine
├── nemotron_onnx_streaming.py  VENDORED streaming engine (Apache-2.0; pinned
│                       upstream commit — vendor/nemotron-onnx-streaming/)
├── tts.py              TtsEngine seam: LibraTtsEngine (ONNX/CPU) + FakeTtsEngine
├── wavutil.py          WAV decode/encode helpers (stdlib+numpy; ffmpeg fallback)
├── versions.py         pinned model revisions & capability lists
├── vendor/             third-party attribution (nemotron-onnx-streaming/)
├── requirements.txt    pinned runtime deps (incl. Libra-TTS commit + SHA256)
├── requirements-dev.txt  pytest + httpx (TestClient)
├── pytest.ini          `-m "not real"` by default; `real` marker opts in
└── tests/              hermetic contract tests + opt-in real-engine smoke
```

## Setup (Linux, Python 3.12)

System pip is PEP-668-locked, so the sidecar gets its own venv:

```bash
cd sidecar/voice
python3 -m venv .venv
.venv/bin/pip install -r requirements-dev.txt   # runtime + test deps
```

`.venv/` is git-ignored (`.git/info/exclude`); never commit it.

## First run (model weights — do this once)

The REAL engines download their weights from Hugging Face on **first use**:
Nemotron 3.5 ASR streaming 0.6B fp16 ONNX (~1.3 GB, HF
`codavidgarcia/nemotron-3.5-asr-streaming-0.6b-onnx` @ the pinned revision in
`versions.py` — Wave 1 default engine), faster-whisper `large-v3-turbo` int8
(~1.6 GB, HF `mobiuslabsgmbh/faster-whisper-large-v3-turbo` @ the pinned revision
in `versions.py` — fallback engine) and Libra-TTS ONNX (~1 GB, HF
`Ekam/Libra-TTS`). Until they are cached, the first Talk / Read-aloud call
pays a one-time download (measured cold start on the dev box: ~142 s STT,
~90 s TTS — see "Latency" below); afterwards the models load from the local
cache in ~2–6 s.

To keep the first real Talk responsive, pre-download the weights before
demos/qa:

```bash
cd sidecar/voice
.venv/bin/pytest -m real   # opt-in real-engine smoke — pulls BOTH weight sets once
```

(Use `--download-root <dir>` on `app.py`/pytest if you want the weights
somewhere other than the default Hugging Face cache. The fake engines —
`--engines fake`, the default for `pytest` and for all hermetic tests —
never touch the network or these weights.)

## Running manually

```bash
# real engines (downloads ~1.3 GB Nemotron + ~1.6 GB Whisper + ~1 GB
# Libra-TTS on first use; --stt-engine picks which STT runs)
.venv/bin/python app.py --port 5095                      # nemotron (default)
.venv/bin/python app.py --port 5095 --stt-engine whisper # fallback engine

# fake engines — exercises the full HTTP contract without any model download
.venv/bin/python app.py --port 5095 --engines fake

curl -s http://127.0.0.1:5095/health
curl -s -X POST http://127.0.0.1:5095/v1/audio/transcriptions \
     -F "file=@clip.wav" -F "language=en"
curl -s -X POST http://127.0.0.1:5095/v1/audio/speech \
     -H "Content-Type: application/json" \
     -d '{"input":"Hello from Eva.","voice":"nina","language":"en"}' -o out.wav
```

Flags: `--port` (default 5095; the .NET host passes a dynamic one),
`--threads` (CPU inference threads; default = ctranslate2/ONNX default, i.e.
all cores — 16 on the dev box), `--engines real|fake`, `--stt-engine
nemotron|whisper` (default; overrides `EVA_STT_ENGINE`), `--download-root`.

## Configuration (environment variables)

The .NET backend passes sidecar configuration through the **child-process
environment** (`ManagedProcessOptions.EnvironmentVariables` — the established
config channel for the spawned sidecar; CLI flags stay for process-level
concerns). These come from the `voice:stt` config section (`VoiceSttOptions`):

| Env var | Config key | Values | Default |
|---|---|---|---|
| `EVA_STT_ENGINE` | `voice:stt:engine` | `tinyasr`, `nemotron`, `whisper` | `tinyasr` (2026-12-31) |
| `EVA_STT_DEVICE` | `voice:stt:device` | `auto` \| `cuda` \| `cpu` | `auto` |
| `EVA_STT_COMPUTE_TYPE` | `voice:stt:computeType` | any ctranslate2 compute type (`int8`, `float16`, …) | per device: `int8` (cpu), `float16` (cuda) |

**Engine note (Wave 1):** `EVA_STT_ENGINE` selects the STT engine at startup — `nemotron` (Nemotron 3.5 ASR streaming 0.6B, community fp16 ONNX export; **CPU-only by design** — the sidecar always forces `CPUExecutionProvider` because the dev box GPU belongs to Strata, §8) or `whisper` (faster-whisper large-v3-turbo, the fallback). `EVA_STT_DEVICE`/`EVA_STT_COMPUTE_TYPE` apply to the whisper path; the Nemotron path is cpu/fp16 by construction. `/v1/models` reports the active engine.

**STT default language (Wave 1 addendum):** the sidecar takes the language PER REQUEST (`en` | `de` | `auto`, default `en` in the contract). Which one the backend sends when the user picked nothing is a BACKEND setting — `voice:stt:defaultLanguage` = `auto` (default) | `en` | `de` (`VoiceSttOptions`): with `auto` the engine detects the language and the response reports the DETECTED code (kept `auto` when no tag was emitted — honest, never invented). TTS is unaffected (concrete languages only). Measured caveat: Nemotron's `<xx-XX>` tag is sparse on SHORT utterances (probe: 2/7; ≥2-sentence utterances detect reliably; whisper's native detection is reliable for EN+DE) — transcript quality is unaffected either way.

Device resolution happens at model-load time (§6.5):

* `cpu` — always cpu.
* `cuda` — always cuda; a failed model load **fails with an error** (no silent
  fallback — the operator asked for the GPU).
* `auto` — probe: NVML (via ctypes, no new dependency) must report ≥1 GPU with
  **free VRAM ≥ 3 GiB** (`versions.STT_MIN_CUDA_FREE_VRAM_MIB`), and the model
  must then actually load on cuda; any failure → cpu, logged honestly.

**The Linux dev box stays on cpu under `auto`**: its GPU belongs to the
user-managed Strata server (~15.8 of 16 GB VRAM used, §8) — far below the
free-VRAM floor. Real cuda runs are verified on the Windows work machine
(§14.1 Wave 1; never benchmark on the dev GPU).

## TTS backend: GPU (CUDA) with ONNX fallback (2026-12-30)

`EVA_TTS_BACKEND` (backend config `voice:sidecar:ttsBackend`, or `--tts-backend`)
= `auto` (default) | `cuda` | `onnx`.

* `auto` (**Windows only** — Linux stays CPU/ONNX, SPECS §8): Libra's PyTorch CUDA
  backend when CUDA-enabled `torch` + `safetensors` import, a CUDA device exists
  **and** free VRAM on GPU 0 (the device torch loads on) >= 2 GiB
  (`versions.TTS_MIN_CUDA_FREE_VRAM_MIB`); otherwise ONNX/CPU with the reason
  logged. Explicit `cuda` works on any platform and skips the VRAM floor; without
  CUDA torch it falls back to ONNX with the reason logged (never an error).
* Failure handling: load is followed by a **warm-up** (one block of "Hi": builds the
  frame state/KV cache/CUDA graph and exercises the private-internals guard), so
  OOM/API drift at load time takes the ONNX fallback. A CUDA error at runtime
  **before the first block** downgrades one-way to ONNX and retries once (WARNING +
  `backend_reason` in `/health`); an error mid-stream aborts and downgrades on the
  next call. Missing weights fall back to ONNX as well.
* VRAM: the per-(batch, cache-length) frame-state cache is capped at 2 entries
  (`torch_backend.GRAPHS`); measured plateau after short/mid/long texts: 1.26 GB
  allocated / 1.33 GB reserved (model 1.18 GB + a 768-frame state) — no growth.
* `compile=False` on Windows / without Triton (CUDA-graph frame step is used either way).
* Active backend is logged (`tts backend=cuda device=... bfloat16`) and reported in
  `/health` (`models.tts.{backend,device,dtype,requested_backend,backend_reason}`;
  null until the first request loads the model) and `/v1/models`.
* Frame-level streaming (4 frames = 320 ms) works on **both** backends
  (`libra_stream.py` re-drives the TorchBackend per utterance; output matches the
  non-streaming path, corr 0.9999996).
* Memory: lazy load; `release()` (shutdown / backend idle-stop) drops the model, `gc`,
  `torch.cuda.empty_cache()`. Whole process footprint ~2.3 GB VRAM incl. CUDA context.
* Install the optional deps (CAVEAT: default PyPI torch is CPU-only on Windows) — see
  `requirements-cuda.txt` (`--index-url https://download.pytorch.org/whl/cu130
  --extra-index-url https://pypi.org/simple -c <freeze of the venv>`). Weights must be
  in the local HF cache (corporate network blocks Python downloads).
* Measured (RTX PRO 2000 Blackwell 8 GB, DE `omar`, 7 s audio, via HTTP): cuda RTF 0.18-0.19
  (stream ~0.25), first block 0.10-0.13 s, load 4-9 s; ONNX/CPU RTF 1.7-2.6, first block ~0.9 s.
  Compare yourself: `pytest -m real -k cuda_vs_onnx -s`.

## Streaming TTS protocol (§6.5, CR 2026-12-25)

`POST /v1/audio/speech` with header `X-Eva-Stream: 1`:

* The input is split into sentences (language-aware EN/DE: `. ! ? ; :` +
  newline; `:` between digits does not split — `10:30` stays intact; whitespace
  collapsed; empties dropped — `tts.split_sentences`).
* Sentences are synthesized **sequentially** (Libra-TTS is single-instance —
  no parallel synthesis) and each sentence's **complete 24 kHz mono WAV** is
  yielded as a chunk of a `Transfer-Encoding: chunked` response as soon as it
  is ready. Clients start playing chunk N while chunk N+1 is being converted.
* Response headers: `Content-Type: audio/wav`, `X-Sample-Rate`, `X-Voice`,
  `X-Language`, `X-Eva-Stream: 1`.
* The FIRST sentence is synthesized before the response starts, so load or
  first-synthesis failures still answer a clean `503 {"error": …}`. A failure
  mid-stream cannot rewrite the 200 — it is logged and the generator aborts
  (the client detects the truncated connection).
* Without the header, the original contract is unchanged: one full-text WAV.

**Security (§9):** binds `127.0.0.1` only (hard-coded), no telemetry, no
outbound calls except the initial Hugging Face model download, models are
released on shutdown (graceful SIGTERM via uvicorn lifespan).

## Models & pins (reproducibility — §15 risk 5/6)

| Component | Version / revision |
|---|---|
| faster-whisper | 1.2.1 (ctranslate2 4.9.4), model `large-v3-turbo`, device per §6.5 seam (`auto`/`cuda`/`cpu`; **cpu/int8 on the dev box**) |
| Whisper weights | HF `mobiuslabsgmbh/faster-whisper-large-v3-turbo` @ `0a363e9161cbc7ed1431c9597a8ceaf0c4f78fcf` (passed as `revision=` to `WhisperModel`) |
| Nemotron 3.5 ASR (Wave 1 default) | community fp16 ONNX export of `nvidia/nemotron-3.5-asr-streaming-0.6b`; engine code vendored from github.com/codavidgarcia/nemotron-3.5-asr-streaming-onnx @ commit `fe19096c852a957af1362c8facb2957b8f606c57` (Apache-2.0 — see `vendor/nemotron-onnx-streaming/`) |
| Nemotron weights | HF `codavidgarcia/nemotron-3.5-asr-streaming-0.6b-onnx` @ `ae46ba711456c2d71f17d1c6d6f5ac2ba65077aa` (OpenMDW-1.1; ~1.3 GB, downloaded at the pinned revision; CPU-only `CPUExecutionProvider`) |
| Libra-TTS | 0.1.2 @ GitHub commit `700cd13010f71a99f0ae8e84910351fcafff9fe7` (archive SHA256 `a5beead3…be2` in requirements.txt), ONNX backend |
| Python | 3.12 (dev box), numpy 2.5.5, onnxruntime 1.32.0 |

Voices (Libra-TTS, 8): `nina` (default, EN), `sofia`, `aliya`, `maya`,
`omar` (German), `jon`, `bob`, `sam`. Contract languages: `en` (default) and
`de` (§10); the language is always passed explicitly to Libra (`lang=`),
because its auto-detect reads Latin script as English.

## Tests

```bash
cd sidecar/voice
.venv/bin/pytest            # contract tests, FAKE engines — hermetic, no network
.venv/bin/pytest -m real    # opt-in real-engine smoke (downloads models, slow)
```

Contract tests cover: `/health` lazy-state transitions (+ active STT device/
compute type), `/v1/models` voices & capabilities, transcription shape/
default language/`duration_s`, STT error handling (missing file, garbage
bytes, empty file, unsupported language), speech roundtrip (text → 24 kHz mono
WAV → non-empty), voice/language passthrough, 4xx on bad voice/language/
speed/body, sentence splitting (EN/DE punctuation, `10:30` guard, empties,
whitespace collapse) and the streaming endpoint shape (chunked per-sentence
WAVs, non-streaming default unchanged). Real-engine tests are marked `real`
and deselected by default (`pytest.ini`).

Wave 1 coverage: `tests/test_nemotron_stt.py` (hermetic — the vendored engine and `snapshot_download` are stubbed: pinned-revision download, CPU-only provider enforcement, per-request prompt selection, `<xx-XX>` tag normalization, never-logs-audio diagnostics) plus `auto`-language contract tests; `tests/test_real_engines.py` gains a Nemotron fixture (auto-detection on real TTS audio, EN + DE).

## Latency (dev box: 16-core CPU, idle load — measured 2026-12-21)

Input for the STT timing is a **2 s synthetic 300 Hz tone** (not real speech —
it exercises the full decode→resample→infer path; VAD may drop it, which is
why the transcript can be empty). Times are end-to-end HTTP from `curl`.

Measured via `curl` against the running sidecar; box was otherwise idle.

| Measurement | Time | Notes |
|---|---|---|
| STT cold — first request ever | **141.7 s** | one-time: ~1.6 GB HF download + model load + inference |
| STT cold — model load from disk cache | **5.80 s** | ≈ 2.3 s load + inference; use this for the §15 risk-6 decision |
| STT warm — 3.36 s real speech (TTS-generated, fed back) | **3.50–3.72 s** | ≈ 1.0× realtime; transcript 100 % accurate |
| STT warm — 2 s pure tone | 3.69 s | VAD removes the tone (empty text) but the full path runs |
| TTS cold — first request ever | **89.7 s** | one-time: ~1 GB download + ONNX load + synthesis |
| TTS cold — model load from disk cache | **5.67 s** | ≈ 2.2 s load + synthesis |
| TTS warm — one English sentence (3.36 s audio) | **3.46–3.51 s** | ≈ 1.0× realtime on CPU (ONNX) |
| TTS warm — German sentence, voice `omar` | 4.03 s | 3.92 s audio out |
| Sidecar RSS with both models resident | ≈ 3.3 GB | matches SPECS §8 budget (3–4 GB) |

Verdict for §15 risk 6: **turbo int8 on CPU is viable** — ~2–3 s model load
and ~1× realtime transcription with accurate transcripts on a 16-core CPU.
The cold-start (download) is a one-time cost absorbed at first voice use;
residency (the §6.5 option) avoids even the 2–3 s load. Note these are dev-box
numbers; re-measure on the Windows target in Phase 7/8.

Reproduce:

```bash
.venv/bin/python app.py --port 5095
ffmpeg -f lavfi -i "sine=frequency=300:duration=2" -ac 1 -ar 16000 tone.wav
time curl -s -X POST http://127.0.0.1:5095/v1/audio/transcriptions -F file=@tone.wav   # cold: includes model load
time curl -s -X POST http://127.0.0.1:5095/v1/audio/transcriptions -F file=@tone.wav   # warm
time curl -s -X POST http://127.0.0.1:5095/v1/audio/speech -H 'Content-Type: application/json' \
     -d '{"input":"Hello, this is Eva reading a sentence aloud.","voice":"nina"}' -o out.wav  # cold/warm
```

## Limitations / open questions

- **`speed` is validated (0.5–2.0) but not applied** by the Libra engine:
  Libra-TTS has no rate parameter (its `pace` requires forcing a style, which
  would change timbre). Accepted for contract compatibility; see §16.
- **German quality unverified** (§15 risk 5): run the own-ears test
  (`pytest -m real` includes one German synthesis) before shipping `de` to
  users; Piper is the designated fallback engine.
- Front-mic jack detection on this dev box returns digital zeros — STT is
  tested with synthetic WAVs; real-mic verification happens on Windows
  (Phase 7/8, `IAudioCaptureProvider`).
- `beam_size=1` (greedy) is used for STT: turbo is trained for it and it is
  materially faster on CPU. Revisit if transcript quality demands beams.

## Notes for Unit B2 (.NET client)

- The host should pass `--port <dynamic>`; health-gate on `GET /health`
  (returns 200 immediately, models load lazily on first real request).
- Optional per-run API key can be enforced later by checking an
  `Authorization: Bearer` header in `app.py` (not required by the §6.5
  contract; `ManagedProcessHost` already supports sending it).
- Transcriptions response: `{"text", "language", "duration_s"}` — duration is
  the *uploaded* audio duration, independent of engine load state.
- Speech response: `audio/wav` body, `X-Sample-Rate: 24000`, `X-Voice`,
  `X-Language` headers.

## TinyASR + live streaming (2026-12-31)

`EVA_STT_ENGINE=tinyasr` is the default (`nemotron`, `whisper` stay selectable). PyPI `tinyasr==0.3.0`
(third-party bindings, **GPL-3.0-or-later wrapper**, engine/models Apache-2.0 - flagged in SPECS §16).
Install with `pip install --only-binary=:all: -r requirements.txt` (Python >= 3.12). One language per
recognition: `de` -> `fr-de`, `en` -> `en-es-it-pt` (`versions.TINYASR_PACKS`); `auto` -> 400.
Cache dir `EVA_STT_CACHE_DIR`, offline `EVA_STT_OFFLINE=1`, threads `--threads` (default min(4, cpus)).

Live endpoint `WS /v1/audio/transcriptions/stream`: send `{"type":"start","language":"de","sample_rate":16000}`,
binary s16le PCM frames, `{"type":"finish"}`; receive `ready`, `partial{committed,draft}`,
`commit{committed}`, `final{text,language,duration_s}`, `error{code,message}`.

Measured (Windows, CPU, 9.92 s German TTS sample, real sidecar): batch engine time 0.18-0.19 s
(RTF 0.019; HTTP incl. curl 0.32 s warm, 0.9 s first call). Streaming at real-time pace (160 ms
blocks): first non-empty partial 0.71 s after first push, partials arrive median 70 ms (max 117 ms)
after the block that produced them, first commit at 5.07 s (after the sentence pause), finish->final
0.28 s. As fast as possible: 2.05 s total (RTF 0.2 - the live decoder is ~10x costlier than batch).
Tests: `tests/test_tinyasr_stt.py` (hermetic) + `-m real` German roundtrip.

Shared voice language (backend, 2026-12-31): the sidecar stays stateless - the backend sends the language
per request. `voice:language` defaults to `en` (Deutsch selectable in the widget settings); the TTS voice
is the separate setting `voiceName` (default `nina`; `omar` is the German voice) - explicit voice setting
wins, else `nina`, never derived from the language.
