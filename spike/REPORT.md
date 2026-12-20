# Phase 0 — Vision Spike Report

Spike: llama-server (llama.cpp **b13558**, commit f8437be4f) + **VisionPsy2-850M**
(q4_k_m-imat) + mmproj (q8) → worklog JSON per SPECS.md §6.1.
Throwaway code in `spike/`; product code starts in Phase 1.

## Setup

- **Platform:** Linux dev box (X11/KDE), CPU-only (`-ngl 0`) — the GPU is occupied
  by the user-managed Strata server (SPECS.md §8 Linux-dev note). Latency values
  below are CPU-only; the < 6 s p95 gate is the Windows/GPU target (Phase 7/8).
- **Server:** `llama-server -m VisionPsy2-850M-q4_k_m-imat.gguf
  --mmproj mmproj-VisionPsy2-850M-q8.gguf -c 8192 -ngl 0 --port 8123`
  (n_threads=8, 28 threads total; API key, 127.0.0.1 binding only — §9).
- **Image path:** screenshot → downscale ≤ 1024 px long edge (LANCZOS) →
  OpenAI-style base64 data URL → `/v1/chat/completions`
  (`response_format: json_object`, temperature 0, max_tokens 512).

## Image format verification (Appendix B)

- **base64 data URL: works** — the path used for all measurements.
- **`file://` URL: rejected** — HTTP 400 Bad Request on b13558. Use base64.

## Golden set

20 screenshots (`fixtures/golden/`, labels `fixtures/golden.json`):
8× EN browser pages, 2× DE-chrome browser pages (de-CH locale), 3× Kate
(code / German prose / markdown notes), 2× Konsole (git log, git log --stat),
Dolphin EN, KCalc, KSystemLog, KolourPaint, Dolphin DE (de_CH locale UI).
Browser pages rendered headless (Playwright, `tools/shoot.js`, consent dialogs
dismissed); app windows: self-launched instance, Xlib focus, active-window grab
with `spectacle -a` (`tools/capture-all.sh`; XGetImage/xwd are broken on this
NVIDIA/KWin box). Only self-launched windows with neutral sample content appear
in fixtures — no pre-existing user windows or files (§6.1 privacy); reviewed
and re-captured after a first pass leaked pre-existing Dolphin tabs.

## Results (final run, prompt v3 — `out/report-final.json`, gitignored)

| Metric | Value | Gate |
|---|---|---|
| Schema success (§6.1 JSON) | **20/20 (100 %)** | > 90 % ✓ |
| Activity match vs golden labels | **18/20 (90 %)** | — (quality signal) |
| Wall p50 (warm server) | **1 188 ms** | < 6 s (GPU target) |
| Wall p95 (warm server) | **3 321 ms** | < 6 s (GPU target) |

Run-to-run variance matters more than the single run: p50 ranged 1.2–3.4 s and
p95 3.3–4.0 s across four golden runs (cold server, background load, first
sight of a new image all add latency; a brand-new screenshot pays ~2 s extra
for the mmproj encode). Treat CPU-only p95 as **~3–4 s**; the < 6 s p95 gate is
the Windows/GPU target — re-measure in Phase 7 (`-ngl <auto>`).

The two remaining misses (both `other` expected):

- `16-dolphin.png` → **writing** (clean re-capture; a file manager showing
  neutral .md/.txt files reads as "writing"). First-pass variant of this miss
  was "browsing" — the model has no reliable notion of file managers.
- `17-kcalc.png` → **coding** (0.0): the model correctly describes a calculator
  in its summary yet emits `coding` with zero confidence. A model quirk; note
  that confidence 0.0 is a usable low-confidence review signal for the
  product pipeline (§6.1 carries confidence per entry).

## Memory footprint (CPU/RAM)

- Idle after model load: **RSS 1.37 GB** (28 threads)
- Active during vision inference: **RSS ~2.78 GB**, ~54 % CPU (8 threads)
- VRAM: n/a on this dev box (CPU-only); measure on the Windows target (Phase 7/8).

## Prompt that worked (v3)

Lives in `spike/prompts/prompt-v3.txt` (tracked); embedded here so the report
is self-contained. Iteration history: v1 = plain schema + rules →
14/20; v2 added a per-activity guide (file managers/calculators/system tools →
`other`, prose editors → `writing`) → 16/20; v3 added explicit negative
constraints (calculator ≠ coding, file manager ≠ browsing, notes file ≠ coding)
→ 18/20.

```text
You are a worklog classifier for a desktop activity tracker. Look at the screenshot and decide what work is happening on this screen.

Return ONLY a JSON object with exactly these keys:
{
  "project": string or null,
  "task": string or null,
  "activity": "coding" | "meeting" | "writing" | "email" | "browsing" | "design" | "other",
  "confidence": number between 0.0 and 1.0,
  "summary": string
}

Activity guide:
- coding: source code in an editor/IDE, a terminal showing code or git output, or code hosting sites (GitHub etc.).
- writing: prose, notes, articles, or documents (.md/.txt/office) in an editor — no source code.
- browsing: a web browser showing news, articles, reference docs, wikis, search results, or Q&A sites.
- design: image editing or drawing tools (KolourPaint, GIMP, paint apps).
- meeting: a video/voice call UI.
- email: an email client.
- other: everything else — file managers, calculators, system monitors/log viewers, settings dialogs — or nothing work-related.

Important negatives:
- A calculator app is "other" — never coding.
- A file manager (Dolphin, Nautilus, Windows Explorer) is "other" — never browsing or coding.
- A notes or markdown file in an editor is "writing" — not coding, even with syntax highlighting or a dark theme.

Rules:
- Base the answer only on what is visible in the image.
- "project": software project or product visible (inferred from UI, code, file names, window titles); null if not inferable.
- "task": the current task or topic as a short phrase; null if not inferable.
- "activity": exactly one of the seven values above.
- "summary": one short sentence in English describing what is on screen.
- Never invent content that is not visible.
```

## DoD status (SPECS.md §14 / prompts/phase-00-spike.md)

- [x] JSON success > 90 % on 20 golden screenshots — 100 % schema-valid
- [x] Latency recorded (CPU-only here): p50 3.4 s / p95 4.0 s; the < 6 s p95
      gate is the Windows/GPU target — re-measure in Phase 7 (`-ngl <auto>`)
- [x] Memory footprint documented (above)

## Remaining risks

1. **§15 risk 2 (German quality):** all 7 DE fixtures classified correctly
   (05, 06, 09, 10, 12, 15, 20) — encouraging, but the DE set is small;
   keep EN as the default and re-validate DE in later phases.
2. **850M ceiling on utility apps:** file manager / calculator confusion (2/20)
   is the current failure mode; a larger VLM or a stage-1.5 text pass over
   window titles/processes (§6.1 primary privacy-friendly source) should fix it.
3. **Confidence calibration is odd** (0.0 on a wrong answer, 0.8–0.9 on correct
   ones) — do not trust absolute values yet; calibrate in Phase 2+.
4. **Synthetic fixtures:** public pages + sample files; real-world diversity
   (office apps, PDFs, videos, multi-window) untested.
5. **Taxonomy edge cases** (e.g. programming Q&A in a browser: labelled
   `browsing` — see golden.json note on 07) need a product decision in Phase 2.
