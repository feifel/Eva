# Phase 0 Spike — VisionPsy2 vision path (throwaway)

Proves the stage-1 worklog path **before any product code** (SPECS.md §6.1, §14 phase 0).
Product structure starts in Phase 1 — this directory is disposable.

## Pinned versions (SPECS.md §15 risk 2)

- **llama.cpp:** `b13558` (ubuntu-x64 CPU build, commit f8437be4f) — whole
  release tree extracted to `bin/llama/` (not committed; the binary needs the
  sibling `.so` files, so set `LD_LIBRARY_PATH=bin/llama`)
- **Model:** `qvac/VisionPsy2-850M-GGUF` → `VisionPsy2-850M-q4_k_m-imat.gguf`
  + `mmproj-VisionPsy2-850M-q8.gguf` in `models/` (not committed)
- **Platform note:** Linux dev box — GPU is occupied by the user-managed Strata
  server, so the spike runs **CPU-only** (`-ngl 0`, SPECS.md §8 Linux-dev note).

## Setup

```bash
# binaries + models live here (gitignored)
mkdir -p bin models
# llama-server: tar -xzf llama-b13558-bin-ubuntu-x64.tar.gz → bin/llama/
# models: https://huggingface.co/qvac/VisionPsy2-850M-GGUF/resolve/main/
#   VisionPsy2-850M-q4_k_m-imat.gguf  → models/
#   mmproj-VisionPsy2-850M-q8.gguf    → models/
```

## Start the server (CPU-only, port 8123 per Appendix B)

```bash
KEY=$(openssl rand -hex 16)
export LD_LIBRARY_PATH=$PWD/bin/llama
bin/llama/llama-server \
  -m models/VisionPsy2-850M-q4_k_m-imat.gguf \
  --mmproj models/mmproj-VisionPsy2-850M-q8.gguf \
  --host 127.0.0.1 --port 8123 -c 8192 -ngl 0 --api-key "$KEY"
```

Wait for `server is listening` + model load in the log, then:

## Measure

```bash
# single image — verifies image-passing format + prompt behaviour
python3 spike.py --api-key "$KEY" --image fixtures/golden/01.png

# golden-file run (SPECS.md §13): success rate + latency p50/p95
python3 spike.py --api-key "$KEY" \
  --golden fixtures/golden --labels fixtures/golden.json \
  --report out/report.json
```

`spike.py` downscales to ≤1024 px long edge, sends the §6.1 worklog JSON schema
prompt, validates the response (keys, activity enum, confidence range) and
compares `activity` against the expected labels.

- `--image-mode base64` (default) sends an OpenAI-style data URL — **verified
  working** on b13558.
- `--image-mode file` sends a `file://` URL (llama.cpp-specific; the downscaled
  image is written to a temp file first) — **verified rejected** (400 Bad
  Request) on b13558. Use base64.
- Fixture tooling (tracked): browser pages with `tools/shoot.js` (Playwright
  headless, locale-selectable, consent dialogs dismissed); app-window fixtures
  with `tools/capture-all.sh` — launch your own app instance, focus it via a
  small Xlib helper, then grab the active window with `spectacle -a`
  (XGetImage/xwd are broken on this NVIDIA/KWin box, and snap-chromium cannot
  do TLS here). `capture.py` is the earlier ImageGrab attempt; it only works
  when the target window is already topmost.

## Files

- `spike.py` — measurement script (stdlib + requests + Pillow)
- `fixtures/golden/*.png` — 20 golden screenshots (EN + DE, varied apps)
- `fixtures/golden.json` — expected `activity` per fixture
- `out/` — run reports (gitignored)