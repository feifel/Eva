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
# selectable). Extend here if more are ever required.
SUPPORTED_STT_LANGUAGES = ("en", "de")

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
SUPPORTED_TTS_LANGUAGES = ("en", "de")  # contract subset; Libra supports 16

SIDECAR_VERSION = "0.1.0"