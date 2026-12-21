"""TTS engine seam (SPECS.md §13 MockProvider discipline; §6.5 contract).

`TtsEngine` is the interface the FastAPI app talks to; `LibraTtsEngine`
wraps Libra-TTS (ONNX/CPU path, 24 kHz mono output — §6.5, §15 risk 5) and
`FakeTtsEngine` gives hermetic pytest coverage without model downloads.

Libra-TTS is pinned to an exact GitHub commit (versions.LIBRA_TTS_COMMIT,
requirements.txt) because the project is young (§15 risk 5).
"""

from __future__ import annotations

import logging
import threading
from typing import Protocol, runtime_checkable

import numpy as np

from versions import (
    LIBRA_TTS_BACKEND,
    LIBRA_TTS_DEFAULT_VOICE,
    LIBRA_TTS_SAMPLE_RATE,
)

logger = logging.getLogger(__name__)


@runtime_checkable
class TtsEngine(Protocol):
    """Minimal TTS surface used by the app."""

    name: str
    loaded: bool

    def load(self) -> None:
        """Load the model (idempotent; called on first request)."""
        ...

    def synthesize(self, text: str, voice: str, language: str,
                   speed: float | None) -> np.ndarray:
        """Return float32 mono samples at 24 kHz."""
        ...


class LibraTtsEngine:
    """Libra-TTS on ONNX Runtime (CPU). Lazy: weights (~1 GB) load on first
    request — the sidecar's only other permitted outbound call (§9)."""

    name = "libra-tts"

    def __init__(self, threads: int | None = None) -> None:
        self._tts = None
        self._lock = threading.Lock()
        self._threads = threads

    @property
    def loaded(self) -> bool:
        return self._tts is not None

    def load(self) -> None:
        if self.loaded:
            return
        with self._lock:
            if self._tts is not None:
                return
            from libra_tts import LibraTTS  # lazy: keeps import cheap

            logger.info("loading Libra-TTS (%s backend) …", LIBRA_TTS_BACKEND)
            kwargs: dict = {"backend": LIBRA_TTS_BACKEND}
            if self._threads:
                kwargs["threads"] = self._threads
            self._tts = LibraTTS(**kwargs)
            logger.info("Libra-TTS loaded (voices: %s)", ", ".join(self._tts.voices))

    def synthesize(self, text: str, voice: str, language: str,
                   speed: float | None) -> np.ndarray:
        self.load()
        assert self._tts is not None
        # §15 risk 5 / §10: Latin-script text is auto-read as English, so the
        # request language is always passed explicitly (lang=), never "auto".
        # NOTE: Libra-TTS has no rate parameter; `speed` is validated by the
        # app layer but not applied here (documented limitation — pace would
        # require forcing a style). See README "Limitations".
        audio = self._tts.synthesize(text, voice=voice, lang=language)
        return np.asarray(audio, dtype=np.float32).reshape(-1)

    @property
    def sample_rate(self) -> int:
        return LIBRA_TTS_SAMPLE_RATE

    def release(self) -> None:
        with self._lock:
            self._tts = None


class FakeTtsEngine:
    """Deterministic stand-in for tests: a short sine burst whose length
    scales with the input text, so TTS roundtrip tests are meaningful."""

    name = "fake-tts"

    def __init__(self) -> None:
        self._loaded = False
        self.calls: list[tuple[str, str, str]] = []  # (text, voice, language)

    @property
    def loaded(self) -> bool:
        return self._loaded

    def load(self) -> None:
        self._loaded = True

    def synthesize(self, text: str, voice: str, language: str,
                   speed: float | None) -> np.ndarray:
        self.load()
        self.calls.append((text, voice, language))
        duration = max(0.1, min(2.0, 0.05 * len(text)))
        t = np.arange(int(LIBRA_TTS_SAMPLE_RATE * duration)) / LIBRA_TTS_SAMPLE_RATE
        # deterministic tone; distinct frequency per voice so tests can tell
        freq = 220.0 + 40.0 * sum(ord(c) for c in voice) % 200
        return (0.3 * np.sin(2.0 * np.pi * freq * t)).astype(np.float32)

    def release(self) -> None:
        self._loaded = False


DEFAULT_VOICE = LIBRA_TTS_DEFAULT_VOICE