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
WHISPER_COMPUTE_TYPE = "int8"
WHISPER_DEVICE = "cpu"
WHISPER_LANGUAGE_DEFAULT = "en"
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