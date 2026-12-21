"""STT engine seam (SPECS.md §13 MockProvider discipline; §6.5 contract).

`SttEngine` is the interface the FastAPI app talks to; `WhisperSttEngine`
wraps faster-whisper (large-v3-turbo, int8, CPU — §8 Linux-dev note), and
`FakeSttEngine` gives hermetic pytest coverage without multi-GB downloads.

Both engines are constructed cheaply and load their model lazily on first
use (§6.5: "loads models lazily on first request").
"""

from __future__ import annotations

import logging
import threading
from typing import Protocol, runtime_checkable

import numpy as np

from versions import (
    WHISPER_COMPUTE_TYPE,
    WHISPER_DEVICE,
    WHISPER_HF_REPO,
    WHISPER_HF_REVISION,
    WHISPER_MODEL_SIZE,
)

logger = logging.getLogger(__name__)


@runtime_checkable
class SttEngine(Protocol):
    """Minimal STT surface used by the app."""

    name: str
    loaded: bool

    def load(self) -> None:
        """Load the model (idempotent; called on first request)."""
        ...

    def transcribe(self, audio: np.ndarray, sample_rate: int, language: str) -> str:
        """Transcribe 16 kHz-ready mono float32 audio; returns plain text."""
        ...


class WhisperSttEngine:
    """faster-whisper large-v3-turbo, int8 on CPU (§6.5, §8, §15 risk 6).

    The model is downloaded from Hugging Face on first load (the sidecar's
    only permitted outbound call, §9) and cached under ``download_root``.
    """

    name = "faster-whisper"

    def __init__(self, cpu_threads: int | None = None,
                 download_root: str | None = None) -> None:
        self._model = None
        self._lock = threading.Lock()
        self._cpu_threads = cpu_threads
        self._download_root = download_root

    @property
    def loaded(self) -> bool:
        return self._model is not None

    def load(self) -> None:
        if self.loaded:
            return
        with self._lock:
            if self._model is not None:
                return
            from faster_whisper import WhisperModel  # lazy: keeps import cheap

            logger.info("loading %s (%s, %s) …", WHISPER_MODEL_SIZE,
                        WHISPER_COMPUTE_TYPE, WHISPER_DEVICE)
            kwargs: dict = {
                "device": WHISPER_DEVICE,
                "compute_type": WHISPER_COMPUTE_TYPE,
            }
            if WHISPER_HF_REVISION and WHISPER_HF_REVISION != "REPLACE_ME":
                kwargs["revision"] = WHISPER_HF_REVISION
            if self._download_root:
                kwargs["download_root"] = self._download_root
            if self._cpu_threads:
                kwargs["cpu_threads"] = self._cpu_threads
            self._model = WhisperModel(WHISPER_MODEL_SIZE, **kwargs)
            logger.info("%s loaded (%s)", WHISPER_HF_REPO, WHISPER_MODEL_SIZE)

    def transcribe(self, audio: np.ndarray, sample_rate: int, language: str) -> str:
        self.load()
        assert self._model is not None
        segments, _info = self._model.transcribe(
            audio,
            language=language,
            beam_size=1,  # greedy: turbo is trained for it, ~2x faster on CPU
            vad_filter=True,
        )
        return " ".join(seg.text.strip() for seg in segments).strip()

    def release(self) -> None:
        """Drop the model (graceful shutdown / eviction)."""
        with self._lock:
            self._model = None


class FakeSttEngine:
    """Deterministic stand-in for tests — returns fixed text per language."""

    name = "fake-stt"

    def __init__(self) -> None:
        self._loaded = False
        self.calls: list[tuple[int, str]] = []  # (n_samples, language)

    @property
    def loaded(self) -> bool:
        return self._loaded

    def load(self) -> None:
        self._loaded = True

    def transcribe(self, audio: np.ndarray, sample_rate: int, language: str) -> str:
        self.load()
        self.calls.append((len(audio), language))
        if language == "de":
            return "Dies ist ein deterministischer Testtext."
        return "This is a deterministic test transcript."

    def release(self) -> None:
        self._loaded = False