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

import gc
import importlib.util
import logging
import sys
import threading
import time
from typing import Iterator, Protocol, runtime_checkable

import numpy as np

from versions import (
    TTS_BACKENDS,
    TTS_DEFAULT_BACKEND,
    TTS_MIN_CUDA_FREE_VRAM_MIB,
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


def normalize_tts_backend(value: str | None) -> str:
    """Config value -> one of TTS_BACKENDS; junk/empty -> default with a warning."""
    if value is None or not value.strip():
        return TTS_DEFAULT_BACKEND
    v = value.strip().lower()
    if v in TTS_BACKENDS:
        return v
    logger.warning("invalid TTS backend %r (expected %s); using %s",
                   value, "|".join(TTS_BACKENDS), TTS_DEFAULT_BACKEND)
    return TTS_DEFAULT_BACKEND


def _probe_torch_cuda() -> tuple[bool, str]:
    """(usable, detail) — is a CUDA-enabled torch + safetensors importable and a
    device present? Imports torch (seconds) — call at load time only."""
    if importlib.util.find_spec("torch") is None:
        return False, "torch is not installed (see requirements-cuda.txt)"
    if importlib.util.find_spec("safetensors") is None:
        return False, "safetensors is not installed (see requirements-cuda.txt)"
    try:
        import torch
    except Exception as exc:  # noqa: BLE001
        return False, f"torch import failed: {exc}"
    if not torch.cuda.is_available():
        return False, "torch has no CUDA support/device (CPU-only wheel or no NVIDIA driver)"
    return True, torch.cuda.get_device_name(0)


def _free_vram_mib() -> list[int]:
    from deviceprobe import free_vram_mib
    return free_vram_mib()


def select_tts_backend(requested: str, *, torch_probe=_probe_torch_cuda,
                       free_vram=_free_vram_mib,
                       min_free_mib: int = TTS_MIN_CUDA_FREE_VRAM_MIB,
                       platform: str = sys.platform) -> tuple[str, str]:
    """Resolve the configured backend to ("cuda"|"onnx", human-readable reason).
    Pure and injectable (tests mock torch/VRAM/platform); never raises.

    `auto` is Windows-only (SPECS §8: Linux stays CPU/ONNX — the Linux dev GPU
    belongs to another server); an explicit `cuda` is honoured on any platform.
    The VRAM floor checks GPU 0 — the device torch loads on (cuda:0)."""
    if requested == "onnx":
        return "onnx", "configured: onnx"
    if requested == "auto" and platform != "win32":
        return "onnx", f"auto uses cuda on Windows only (platform={platform}); set ttsBackend=cuda to force"
    try:
        ok, detail = torch_probe()
        if not ok:
            return "onnx", f"cuda unavailable: {detail}"
        if requested == "auto":
            frees = free_vram()
            if not frees:
                return "onnx", "cuda unavailable: NVML reports no usable GPU"
            if frees[0] < min_free_mib:
                return "onnx", (f"cuda skipped: free VRAM on GPU 0 {frees[0]} MiB < "
                                f"{min_free_mib} MiB needed")
        return "cuda", f"{requested}: {detail}"
    except Exception as exc:  # noqa: BLE001 — selection must never crash the sidecar
        return "onnx", f"cuda probe failed: {exc}"


# Runtime CUDA failures that trigger the one-way onnx downgrade: torch OOM is a
# RuntimeError subclass; AttributeError/ImportError = libra_tts internals drifted.
_CUDA_FAILURES = (RuntimeError, AttributeError, MemoryError, ImportError)


def _compile_flag() -> bool | None:
    """compile=False on Windows and whenever Triton is missing (the CUDA-graph
    frame step still applies); None = library default (on with Triton)."""
    if sys.platform == "win32":
        return False
    try:
        from torch.utils._triton import has_triton
        return None if has_triton() else False
    except Exception:  # noqa: BLE001
        return False


class LibraTtsEngine:
    """Libra-TTS on ONNX Runtime (CPU). Lazy: weights (~1 GB) load on first
    request — the sidecar's only other permitted outbound call (§9)."""

    name = "libra-tts"

    def __init__(self, threads: int | None = None, backend: str = TTS_DEFAULT_BACKEND,
                 selector=None) -> None:
        self._tts = None
        self.requested_backend = normalize_tts_backend(backend)
        self._selector = selector  # None -> module-level select_tts_backend (patchable)
        self.active_backend: str | None = None   # set by load(): "cuda" | "onnx"
        self.active_device: str | None = None
        self.active_dtype: str | None = None
        self.backend_reason: str | None = None
        self._force_onnx = ""          # reason string once downgraded (one-way)
        self._pending_downgrade = ""   # set by a mid-stream CUDA failure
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
            self._ensure_ready_locked()

    # --- lifecycle (all *_locked methods require self._lock) --------------------

    def _ensure_ready_locked(self) -> None:
        """Model loaded (selection + load + CUDA warm-up) and any pending
        downgrade applied."""
        if self._tts is None:
            self._load_locked()
        if self._pending_downgrade and self.active_backend == "cuda":
            self._downgrade_locked(self._pending_downgrade)

    def _load_locked(self) -> None:
        from libra_tts import LibraTTS  # lazy: keeps import cheap

        if self._force_onnx:
            backend, reason = "onnx", self._force_onnx
        else:
            backend, reason = (self._selector or select_tts_backend)(self.requested_backend)
        started = time.perf_counter()
        tts = None
        if backend == "cuda":
            failure = None
            try:
                tts = LibraTTS(backend="cuda", compile=_compile_flag())
                # Review M1/M2: frame state, KV cache and CUDA-graph capture are
                # created lazily on the first utterance, and libra_stream relies
                # on private torch_backend internals - exercise both NOW (one
                # block of "Hi") so any failure takes the onnx fallback instead
                # of surfacing as 503s on the first real request.
                from libra_stream import warm_up_cuda
                warm_up_cuda(tts)
            except Exception as exc:  # noqa: BLE001 - never crash on backend choice
                failure = f"{type(exc).__name__}: {exc}"
            if failure is not None:
                reason = f"cuda load/warm-up failed ({failure}); fell back to onnx"
                logger.warning("tts backend: %s", reason)
                tts = None  # m3: no live reference to the half-built model ...
                self._free_cuda()  # ... and the except block (traceback) is gone
                backend = "onnx"
        if tts is None:
            logger.info("loading Libra-TTS (onnx backend, threads=%s) - %s",
                        self._threads if self._threads else "lib-default", reason)
            kwargs: dict = {"backend": LIBRA_TTS_BACKEND}
            if self._threads:
                kwargs["threads"] = self._threads
            tts = LibraTTS(**kwargs)
            device, dtype = "cpu", None
        else:
            be = tts.backend
            device = str(getattr(be, "device", "cuda"))
            try:
                import torch
                if device.startswith("cuda"):
                    device = f"{device} ({torch.cuda.get_device_name(0)})"
            except Exception:  # noqa: BLE001
                pass
            dtype = str(getattr(be, "dtype", "")).replace("torch.", "") or None
        self._tts = tts
        self.active_backend, self.active_device = backend, device
        self.active_dtype, self.backend_reason = dtype, reason
        # CR 2026-12-25 step 1: timing diagnostics (load / per call / TTFA).
        logger.info("tts backend=%s device=%s%s (%s); loaded in %.2fs (voices: %s)",
                    backend, device, f" {dtype}" if dtype else "", reason,
                    time.perf_counter() - started, ", ".join(tts.voices))

    def _drop_locked(self) -> None:
        was_cuda = self.active_backend == "cuda"
        self._tts = None
        self.active_backend = self.active_device = self.active_dtype = None
        self.backend_reason = None
        if was_cuda:
            self._free_cuda()  # del model, gc, torch.cuda.empty_cache()

    def _downgrade_locked(self, why: str) -> None:
        """One-way CUDA -> onnx for the rest of this engine's life (until the
        process restarts): free VRAM, reload as onnx, record why in /health."""
        reason = f"cuda failed at runtime ({why}); downgraded to onnx"
        logger.warning("tts backend: %s", reason)
        self._pending_downgrade = ""
        self._force_onnx = reason
        self._drop_locked()
        self._load_locked()

    @staticmethod
    def _free_cuda() -> None:
        """Return CUDA memory: callers must have dropped the model refs first."""
        gc.collect()
        if "torch" in sys.modules:
            try:
                import torch
                if torch.cuda.is_available():
                    torch.cuda.empty_cache()
            except Exception:  # noqa: BLE001
                logger.debug("cuda cache release failed", exc_info=True)

    def _cuda_failure(self, exc: BaseException) -> bool:
        return self.active_backend == "cuda" and isinstance(exc, _CUDA_FAILURES)

    def synthesize(self, text: str, voice: str, language: str,
                   speed: float | None) -> np.ndarray:
        """Synthesize the full text in one call (24 kHz mono float32).

        Review M2 (CR 2026-12-25): takes the SAME lock `stream()` holds, so a
        non-streaming request queues behind an in-flight stream instead of
        running ORT concurrently - section 6.5's "strictly sequential" discipline
        (the engine is single-instance; without the lock, stream() and
        synthesize() could overlap on the backend). load() runs INSIDE the
        lock (review NIT). A CUDA failure downgrades to onnx and retries once."""
        # §15 risk 5 / §10: Latin-script text is auto-read as English, so the
        # request language is always passed explicitly (lang=), never "auto".
        # NOTE: Libra-TTS has no rate parameter; `speed` is validated by the
        # app layer but not applied here (documented limitation - pace would
        # require forcing a style). See README "Limitations".
        started = time.perf_counter()
        with self._lock:
            self._ensure_ready_locked()
            assert self._tts is not None
            try:
                audio = self._tts.synthesize(text, voice=voice, lang=language)
            except Exception as exc:  # noqa: BLE001
                if not self._cuda_failure(exc):
                    raise
                self._downgrade_locked(f"{type(exc).__name__}: {exc}")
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
        in `finally` - on exhaustion, on error, and on close() (the app
        endpoint shields that close from cancellation on client disconnect,
        review M1 - no GC dependence). `synthesize()` takes the same lock
        (review M2), so a non-streaming call QUEUES behind an in-flight stream
        instead of sharing the backend sessions mid-stream. threading.Lock is
        not owner-bound, so the release is valid even though next() runs on
        changing threadpool threads. release() blocks on the same lock, so it
        never frees the model under a running stream.

        CUDA failure policy (2026-12-30 review M1): an error BEFORE the first
        block downgrades to onnx and retries once; an error mid-stream aborts
        honestly (audio already left) and marks the engine to downgrade on the
        next call."""
        from libra_stream import stream_utterance

        self._lock.acquire()
        started = time.perf_counter()
        last, produced, blocks = started, 0, 0
        try:
            self._ensure_ready_locked()
            assert self._tts is not None
            gen = stream_utterance(self._tts, text, voice, language)
            retried = False
            while True:
                try:
                    block = next(gen)
                except StopIteration:
                    break
                except Exception as exc:  # noqa: BLE001
                    if self._cuda_failure(exc):
                        why = f"{type(exc).__name__}: {exc}"
                        if blocks == 0 and not retried:
                            retried = True
                            gen = None  # drop the failed generator's frames first
                            self._downgrade_locked(why)
                            gen = stream_utterance(self._tts, text, voice, language)
                            continue
                        self._pending_downgrade = why  # mid-stream: next call downgrades
                    raise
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
            was_cuda = self.active_backend == "cuda"
            self._drop_locked()
            self._pending_downgrade = ""
            if was_cuda:
                logger.info("tts: CUDA model released")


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