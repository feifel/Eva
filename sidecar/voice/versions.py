"""Pinned model revisions & capabilities for the Eva voice sidecar.

SPECS.md §15 risk 5: Libra-TTS is young — pin the exact revision.
SPECS.md §15 risk 6: faster-whisper turbo on CPU — latency measured, see README.

Update this file (and requirements.txt) whenever a dependency is bumped; the
resolved commit hashes are recorded here so a rebuild is reproducible.
"""

from __future__ import annotations

# --- STT: faster-whisper (SPECS.md §6.5, §8: turbo int8 on CPU) ---------------

WHISPER_MODEL_SIZE = "large-v3-turbo"
# Repo faster-whisper 1.2.1 resolves "large-v3-turbo" to (faster_whisper/utils.py).
WHISPER_HF_REPO = "mobiuslabsgmbh/faster-whisper-large-v3-turbo"
# Exact HF revision resolved at pin time (2026-12-21 via huggingface_hub
# model_info().sha); passed to WhisperModel(revision=...) so downloads are
# reproducible.
WHISPER_HF_REVISION = "0a363e9161cbc7ed1431c9597a8ceaf0c4f78fcf"
WHISPER_LANGUAGE_DEFAULT = "en"

# --- STT device seam (SPECS.md §6.5 GPU support, CR 2026-12-25) ----------------
#
# The backend passes the configured device via the EVA_STT_DEVICE env var
# (voice:stt:device in the .NET config; see VoiceSttOptions.cs) — the sidecar
# contract's config channel is the child-process environment, so a future
# replacement keeps the same seam. Values:
#   auto (default) — probe CUDA (deviceprobe.cuda_available): ≥1 GPU AND free
#       VRAM ≥ STT_MIN_CUDA_FREE_VRAM_MIB → cuda, else cpu. The Linux dev box
#       keeps cpu here because its GPU belongs to Strata (§8: ~15.8/16 GB used).
#   cuda — always cuda; a failed model load surfaces as an error (NO silent
#       fallback — the operator asked for the GPU explicitly).
#   cpu  — always cpu.
# EVA_STT_COMPUTE_TYPE overrides the per-device default (cpu → int8, §8/§15
# risk 6; cuda → float16).
STT_DEVICES = ("auto", "cuda", "cpu")
STT_DEFAULT_DEVICE = "auto"
ENV_STT_DEVICE = "EVA_STT_DEVICE"
ENV_STT_COMPUTE_TYPE = "EVA_STT_COMPUTE_TYPE"
STT_DEFAULT_COMPUTE_TYPES = {"cpu": "int8", "cuda": "float16"}
# "auto" needs headroom, not just a visible GPU: large-v3-turbo (int8) wants
# ~2.5–3.5 GB VRAM (weights + KV cache + activations + CUDA context). A GPU
# below this free-VRAM floor is treated as unusable → cpu (that is what keeps
# the Strata-occupied dev box on cpu, §6.5/§8).
STT_MIN_CUDA_FREE_VRAM_MIB = 3072
# Languages accepted by the sidecar contract (SPECS.md §10: EN default, DE
# selectable). "auto" (Wave 1) asks the engine to DETECT the language — the
# Nemotron engine does this natively (language-ID prompt + <xx-XX> tag); the
# response then reports the detected code instead of "auto". Extend here if
# more are ever required.
SUPPORTED_STT_LANGUAGES = ("en", "de", "auto")

# --- STT engine selection (Wave 1, 2026-12-25: Nemotron ASR default) ----------
#
# `voice:stt:engine` in the .NET config (VoiceSttOptions.Engine) is forwarded
# to the sidecar as EVA_STT_ENGINE (child-process environment — the same
# config channel as EVA_STT_DEVICE, §6.5). Default since 2026-12-31 (user
# decision): tinyasr — CPU-only, ~46 MB RAM, RTF ~0.02, live streaming with
# partial/commit events. nemotron (Wave 1 default) and faster-whisper stay
# selectable as fallbacks (batch only — no live streaming).
STT_ENGINES = ("tinyasr", "nemotron", "whisper")
STT_DEFAULT_ENGINE = "tinyasr"
ENV_STT_ENGINE = "EVA_STT_ENGINE"

# --- STT: TinyASR (2026-12-31; third-party Python bindings by yshalsager) -----
#
# PyPI `tinyasr` 0.3.0 (cp312-abi3 wheels, win_amd64 / linux x86-64 / macOS
# arm64; Python >= 3.12). Licensing — FLAGGED decision (SPECS §16): the PyPI
# WRAPPER is GPL-3.0-or-later while the engine (dkaraush/tinyasr) and its
# models are Apache-2.0. Eva uses it as a pip dependency of the SEPARATE
# sidecar process that talks HTTP/WebSocket only — no linking into the .NET
# core; the sidecar stays replaceable (§6.5). Lead decision, user informed.
#
# ONE language per recognition (no auto-guess), so the language selects a
# model PACK. Packs are ~32-37 MB gz each (model + shared silero VAD), loaded
# lazily per language and cached (~46 MB RAM per loaded pack, no VRAM).
# en -> "en-es-it-pt" (32.2 MB) rather than "en-ru-uk" (33.4 MB): smaller and
# measured equal on the WER sanity check (see sidecar README).
TINYASR_VERSION = "0.3.0"
TINYASR_PACKS = {
    "de": "fr-de",
    "fr": "fr-de",
    "en": "en-es-it-pt",
    "es": "en-es-it-pt",
    "it": "en-es-it-pt",
    "pt": "en-es-it-pt",
    "ru": "en-ru-uk",
    "uk": "en-ru-uk",
}
TINYASR_MODEL_LABEL = "tinyasr"
# Optional model-cache override (default: platformdirs user cache `tinyasr`).
ENV_STT_CACHE_DIR = "EVA_STT_CACHE_DIR"
# Set to 1/true to forbid downloads (models must already be cached).
ENV_STT_OFFLINE = "EVA_STT_OFFLINE"
# Engine limit: 5 min of audio per streaming session; Eva caps Talk at 120 s.
TINYASR_STREAM_LIMIT_S = 300

# --- STT: Nemotron 3.5 ASR streaming 0.6B — community ONNX export (Wave 1) ----
#
# HF repo: fp16 ONNX export of nvidia/nemotron-3.5-asr-streaming-0.6b
# (FastConformer-RNNT, cache-aware streaming, 40 locales, built-in language
# ID). WER 0.0137 vs the PyTorch reference, ~3.8x realtime on CPU. Weights:
# NVIDIA OpenMDW-1.1; engine code (vendored in nemotron_onnx_streaming.py):
# Apache-2.0 @ github.com/codavidgarcia/nemotron-3.5-asr-streaming-onnx
# commit fe19096c852a957af1362c8facb2957b8f606c57 — see
# vendor/nemotron-onnx-streaming/ATTRIBUTION.md.
NEMOTRON_HF_REPO = "codavidgarcia/nemotron-3.5-asr-streaming-0.6b-onnx"
# Exact HF revision (main @ pin time 2026-12-25) — snapshot_download(revision=)
# keeps the weight set reproducible, same discipline as the Whisper pin above.
NEMOTRON_HF_REVISION = "ae46ba711456c2d71f17d1c6d6f5ac2ba65077aa"
# Only these files are downloaded (~2.5 GB): the fp16 320 ms encoder pair
# (first + steady), decoder, joiner, vocabulary + metadata, and the two
# license/attribution files OpenMDW-1.1 requires alongside the weights. Demo
# assets (gifs/pngs/README) are deliberately excluded.
NEMOTRON_HF_ALLOW_PATTERNS = (
    "encoder_320ms_first_fp16.onnx",
    "encoder_320ms_first_fp16.onnx.data",
    "encoder_320ms_fp16.onnx",
    "encoder_320ms_fp16.onnx.data",
    "decoder.onnx",
    "joiner.onnx",
    "tokens.txt",
    "nemotron_onnx_config.json",
    "LICENSE-OpenMDW-1.1",
    "NOTICE",
)
# 320 ms is the latency/accuracy sweet spot of the export (RTF 0.26 fp32 vs
# 0.65 at 80 ms — model card). The engine accepts 80/160/320/560/1120.
NEMOTRON_CHUNK_MS = 320
# fp16: near-lossless (WER 0.0137), halves download/RAM vs fp32; on CPU it
# does not accelerate vs fp32 (model card) — the win would be GPU-only, which
# Eva never uses (§8).
NEMOTRON_PRECISION = "fp16"
# Label reported by /health + /v1/models (engine `model` attribute).
NEMOTRON_MODEL_LABEL = "nemotron-3.5-asr-streaming-0.6b-onnx"

# --- TTS: Libra-TTS (SPECS.md §6.5; §15 risk 5: pin the revision) ------------

LIBRA_TTS_VERSION = "0.1.2"
LIBRA_TTS_COMMIT = "700cd13010f71a99f0ae8e84910351fcafff9fe7"  # main @ 2026-12-13
LIBRA_TTS_HF_REPO = "Ekam/Libra-TTS"
LIBRA_TTS_BACKEND = "onnx"  # CPU path (Linux dev box; no GPU for Eva)
LIBRA_TTS_SAMPLE_RATE = 24000  # §6.5: 24 kHz mono output
LIBRA_TTS_DEFAULT_VOICE = "nina"
# §6.5: German selectable with a matching voice.
TTS_VOICES = {
    "nina": {"language": "en", "default": True, "note": "female, warm (default)"},
    "sofia": {"language": "en", "default": False, "note": "female, gentle"},
    "aliya": {"language": "en", "default": False, "note": "female, rich"},
    "maya": {"language": "en", "default": False, "note": "female, cozy"},
    "omar": {"language": "de", "default": False, "note": "male, deep (German)"},
    "jon": {"language": "en", "default": False, "note": "male, clear"},
    "bob": {"language": "en", "default": False, "note": "male, storyteller"},
    "sam": {"language": "en", "default": False, "note": "male"},
}
TTS_DEFAULT_LANGUAGE = "en"
# 2026-12-31: the default voice is `nina` whatever the language; the user may pick
# any voice (e.g. omar, the German one) in the widget settings (`voiceName`).
SUPPORTED_TTS_LANGUAGES = ("en", "de")  # contract subset; Libra supports 16

# --- TTS thread pinning (Wave 2, 2026-12-25) -----------------------------------
#
# The backend forwards `voice:sidecar:ttsThreads` (VoiceSidecarOptions.
# TtsThreads) as EVA_TTS_THREADS (child-process environment — the same config
# channel as EVA_STT_DEVICE/ENGINE). Default 8: on the shared Ryzen dev box
# this measured the most stable Libra-TTS throughput (RTF ≈ 0.91, σ ≈ 0.003)
# while leaving cores free for the rest of the system; the ORT default of 16
# oversubscribes a desktop. Junk/non-positive values fall back to the default
# with a warning — the sidecar never crashes on a bad config value.
ENV_TTS_THREADS = "EVA_TTS_THREADS"
TTS_DEFAULT_THREADS = 8

# --- TTS backend selection (2026-12-30: GPU via Libra's PyTorch CUDA backend) ---
#
# `voice:sidecar:ttsBackend` (VoiceSidecarOptions.TtsBackend) is forwarded as
# EVA_TTS_BACKEND. Values:
#   auto (default) — cuda when torch (CUDA build) imports, a CUDA device exists
#       AND free VRAM >= TTS_MIN_CUDA_FREE_VRAM_MIB, else onnx (CPU) with the
#       reason logged. A cuda LOAD failure (missing safetensors, OOM) also falls
#       back to onnx — the sidecar never crashes on backend choice.
#   cuda — same attempt, but the VRAM floor is not enforced (operator insists);
#       load failure still falls back to onnx (logged WARNING).
#   onnx — always the ONNX Runtime CPU path (Linux default behavior: the
#       default requirements.txt does not install torch).
# Measured (RTX PRO 2000 Blackwell 8 GB, Win11): cuda RTF 0.19-0.2, load 6-8 s,
# ~1.6 GB VRAM (1.7 GB reserved) vs onnx/CPU RTF 1.7. The floor leaves headroom
# for the CUDA context + graphs.
TTS_BACKENDS = ("auto", "cuda", "onnx")
TTS_DEFAULT_BACKEND = "auto"
ENV_TTS_BACKEND = "EVA_TTS_BACKEND"
TTS_MIN_CUDA_FREE_VRAM_MIB = 2048

SIDECAR_VERSION = "0.1.0"