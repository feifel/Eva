"""TTS engine seam (SPECS.md §13 MockProvider discipline; §6.5 contract).

`TtsEngine` is the interface the FastAPI app talks to; `LibraTtsEngine`
wraps Libra-TTS (ONNX/CPU path, 24 kHz mono output — §6.5, §15 risk 5) and
`FakeTtsEngine` gives hermetic pytest coverage without model downloads.

Libra-TTS is pinned to an exact GitHub commit (versions.LIBRA_TTS_COMMIT,
requirements.txt) because the project is young (§15 risk 5).

Streaming TTS (§6.5, CR 2026-12-25): `LibraTtsEngine.stream()` yields audio as
one complete frame block per ≥ 320 ms of speech — the client starts playing
block N while block N+1 is still being generated (Libra-TTS is single-instance:
strictly sequential synthesis, so `synthesize()` queues behind an in-flight
stream on the same lock). `split_sentences()` (EN/DE aware) is still used for
input validation and by engines without `stream()` as a one-chunk-per-sentence
fallback.
"""

from __future__ import annotations

import logging
import threading
import time
from typing import Iterator, Protocol, runtime_checkable

import numpy as np

from versions import (
    LIBRA_TTS_BACKEND,
    LIBRA_TTS_DEFAULT_VOICE,
    LIBRA_TTS_SAMPLE_RATE,
)

logger = logging.getLogger(__name__)

# §6.5 sentence boundaries: EN+DE punctuation plus newline. `.` also covers
# German abbreviations ("z.B.", "Dr.") and decimal points inside numbers are
# NOT protected — acceptable for TTS pacing (a short pause); the `:` guard
# below keeps times/measurements ("10:30", "3:2") intact.
_SENTENCE_TERMINATORS = ".!?;:\n"


def split_sentences(text: str) -> list[str]:
    """Split text into TTS sentences (§6.5 streaming; EN+DE aware).

    Rules: split after any of ``. ! ? ; :`` or a newline; a ``:`` between
    digits does NOT split (times like ``10:30``); whitespace inside a sentence
    is collapsed; fragments without any word character (from ``!!``, ``...``,
    leading/trailing whitespace) are dropped. Deterministic, pure — no engine
    involved.
    """
    sentences: list[str] = []
    buf: list[str] = []

    def flush() -> None:
        raw = "".join(buf)
        buf.clear()
        sentence = " ".join(raw.split())
        if any(ch.isalnum() for ch in sentence):
            sentences.append(sentence)

    for index, char in enumerate(text):
        buf.append(char)
        if char in _SENTENCE_TERMINATORS:
            if char == ":" and index >= 1 and text[index - 1].isdigit():
                continue  # "10:30" — not a sentence boundary
            flush()
    flush()
    return sentences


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

    # Optional (CR 2026-12-25 frame-level streaming): engines MAY provide
    # `stream(text, voice, language, speed) -> Iterator[np.ndarray]` yielding
    # float32 24 kHz blocks (≥ 320 ms) whose concatenation is the utterance
    # audio. Not part of the runtime_checkable surface so older engines stay
    # valid; the app checks with getattr().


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

    @property
    def threads(self) -> int | None:
        """Configured CPU thread count for synthesis (Wave 2, §6.5). ``None``
        means the ONNX Runtime library default applies. Reported by /health so
        operators can confirm the backend's EVA_TTS_THREADS pin took effect."""
        return self._threads

    def load(self) -> None:
        if self.loaded:
            return
        with self._lock:
            if self._tts is not None:
                return
            from libra_tts import LibraTTS  # lazy: keeps import cheap

            logger.info("loading Libra-TTS (%s backend, threads=%s) …",
                        LIBRA_TTS_BACKEND,
                        self._threads if self._threads else "lib-default")
            kwargs: dict = {"backend": LIBRA_TTS_BACKEND}
            if self._threads:
                kwargs["threads"] = self._threads
            started = time.perf_counter()
            self._tts = LibraTTS(**kwargs)
            # CR 2026-12-25 step 1: timing diagnostics (load / per call / TTFA).
            logger.info("Libra-TTS loaded in %.2fs (voices: %s)",
                        time.perf_counter() - started, ", ".join(self._tts.voices))

    def synthesize(self, text: str, voice: str, language: str,
                   speed: float | None) -> np.ndarray:
        """Synthesize the full text in one call (24 kHz mono float32).

        Review M2 (CR 2026-12-25): takes the SAME lock `stream()` holds, so a
        non-streaming request queues behind an in-flight stream instead of
        running ORT concurrently — §6.5's "strictly sequential" discipline
        (the engine is single-instance; without the lock, stream() and
        synthesize() could overlap on the backend)."""
        self.load()
        assert self._tts is not None
        # §15 risk 5 / §10: Latin-script text is auto-read as English, so the
        # request language is always passed explicitly (lang=), never "auto".
        # NOTE: Libra-TTS has no rate parameter; `speed` is validated by the
        # app layer but not applied here (documented limitation — pace would
        # require forcing a style). See README "Limitations".
        started = time.perf_counter()
        with self._lock:
            audio = self._tts.synthesize(text, voice=voice, lang=language)
        audio = np.asarray(audio, dtype=np.float32).reshape(-1)
        elapsed = time.perf_counter() - started
        seconds = audio.size / LIBRA_TTS_SAMPLE_RATE
        logger.info("tts synthesize: %d chars -> %.2fs audio in %.2fs (RTF %.2f)",
                    len(text), seconds, elapsed, elapsed / seconds if seconds else 0.0)
        return audio

    def stream(self, text: str, voice: str, language: str,
               speed: float | None) -> Iterator[np.ndarray]:
        """Frame-level streaming (CR 2026-12-25, libra_stream): yields
        float32 blocks of 4 frames (320 ms) while later frames are still being
        generated. `speed` is ignored exactly like in synthesize().

        The engine lock is held for the WHOLE generator lifetime and released
        in `finally` — on exhaustion, on error, and on close() (the app
        endpoint shields that close from cancellation on client disconnect,
        review M1 — no GC dependence). `synthesize()` takes the same lock
        (review M2), so a non-streaming call QUEUES behind an in-flight stream
        instead of sharing the backend sessions mid-stream. threading.Lock is
        not owner-bound, so the release is valid even though next() runs on
        changing threadpool threads. release() blocks on the same lock, so it
        never frees the model under a running stream."""
        self.load()
        from libra_stream import stream_utterance

        self._lock.acquire()
        started = time.perf_counter()
        last, produced, blocks = started, 0, 0
        try:
            assert self._tts is not None
            for block in stream_utterance(self._tts, text, voice, language):
                now = time.perf_counter()
                blocks += 1
                produced += block.size
                if blocks == 1:
                    logger.info("tts stream: first block after %.2fs", now - started)
                else:
                    logger.debug("tts stream: block %d after +%.3fs", blocks, now - last)
                last = now
                yield block
        finally:
            self._lock.release()
            elapsed = time.perf_counter() - started
            seconds = produced / LIBRA_TTS_SAMPLE_RATE
            logger.info("tts stream: %d blocks, %.2fs audio in %.2fs wall (incl. consumer time)",
                        blocks, seconds, elapsed)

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

    def stream(self, text: str, voice: str, language: str,
               speed: float | None) -> Iterator[np.ndarray]:
        """The synthesize() tone cut into 320 ms blocks (CR 2026-12-25)."""
        audio = self.synthesize(text, voice, language, speed)
        block = int(LIBRA_TTS_SAMPLE_RATE * 0.32)
        for offset in range(0, audio.size, block):
            yield audio[offset:offset + block]

    def release(self) -> None:
        self._loaded = False


DEFAULT_VOICE = LIBRA_TTS_DEFAULT_VOICE