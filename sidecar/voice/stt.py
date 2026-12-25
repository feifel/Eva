"""STT engine seam (SPECS.md §13 MockProvider discipline; §6.5 contract).

`SttEngine` is the interface the FastAPI app talks to. Two real engines sit
behind it (Wave 1, 2026-12-25):

* `NemotronSttEngine` — Nemotron 3.5 ASR streaming 0.6B, community fp16 ONNX
  export (DEFAULT since Wave 1; ``voice:stt:engine=nemotron``). CPU-only,
  built-in language detection ("auto" → <xx-XX> tag → contract code).
* `WhisperSttEngine` — faster-whisper large-v3-turbo (fallback engine;
  ``voice:stt:engine=whisper``), device/compute per the §6.5 GPU seam.

`FakeSttEngine` gives hermetic pytest coverage without multi-GB downloads.

All engines are constructed cheaply and load their model lazily on first
use (§6.5: "loads models lazily on first request").

Device seam (§6.5, CR 2026-12-25): `device` is one of `auto | cuda | cpu`
(constructor arg > `EVA_STT_DEVICE` env > "auto"), `compute_type` one of
ctranslate2's types (arg > `EVA_STT_COMPUTE_TYPE` env > per-device default:
cpu → int8, cuda → float16). Resolution happens at LOAD time:

  * cpu   → cpu, always.
  * cuda  → cuda, always; a failed load raises (NO silent fallback — the
    operator asked for the GPU explicitly).
  * auto  → cuda only when deviceprobe says a GPU with usable free VRAM
    exists, else cpu; if the model then fails to load on cuda (VRAM taken
    between probe and load, driver hiccup, …) it is RETRIED on cpu with an
    honest warning — auto is a best-effort mode, never a hard requirement.

The Linux dev box resolves to cpu in practice: its GPU belongs to the
user-managed Strata server (~15.8/16 GB VRAM used, §8), far below the free-VRAM
floor in versions.STT_MIN_CUDA_FREE_VRAM_MIB.

NOTE: the device/compute seam applies to WHISPER only. The Nemotron engine is
CPU-only BY DESIGN (§8 — Eva never touches the GPU) and ignores it.
"""

from __future__ import annotations

import logging
import os
import threading
import time
from dataclasses import dataclass
from typing import Protocol, runtime_checkable

import numpy as np

import deviceprobe
from versions import (
    ENV_STT_COMPUTE_TYPE,
    ENV_STT_DEVICE,
    NEMOTRON_CHUNK_MS,
    NEMOTRON_HF_ALLOW_PATTERNS,
    NEMOTRON_HF_REPO,
    NEMOTRON_HF_REVISION,
    NEMOTRON_MODEL_LABEL,
    NEMOTRON_PRECISION,
    STT_DEFAULT_COMPUTE_TYPES,
    STT_DEFAULT_DEVICE,
    STT_DEVICES,
    WHISPER_HF_REPO,
    WHISPER_HF_REVISION,
    WHISPER_MODEL_SIZE,
)

logger = logging.getLogger(__name__)


@dataclass(frozen=True)
class SttResult:
    """Per-request STT outcome (M1 review fix, 2026-12-25).

    The detected language travels WITH the result instead of living in
    shared engine state (``last_detected_language``) that a concurrent
    ``transcribe()`` call could clobber between inference and the caller's
    read. Every engine returns this record; the app never reads detection
    from the engine object.
    """

    text: str
    detected_language: str | None = None


@runtime_checkable
class SttEngine(Protocol):
    """Minimal STT surface used by the app."""

    name: str
    loaded: bool
    active_device: str
    active_compute_type: str

    def load(self) -> None:
        """Load the model (idempotent; called on first request)."""
        ...

    def transcribe(self, audio: np.ndarray, sample_rate: int,
                   language: str) -> SttResult:
        """Transcribe 16 kHz-ready mono float32 audio.

        Returns a PER-REQUEST result record (text + detected language);
        detection is never published through shared engine state.
        """
        ...


def _resolve_device_setting(value: str | None, env_name: str, default: str) -> str:
    raw = (value if value is not None else os.environ.get(env_name, default)).strip().lower()
    if raw not in STT_DEVICES:
        raise ValueError(
            f"invalid STT device '{raw}' ({env_name}); supported: {', '.join(STT_DEVICES)}")
    return raw


def _resolve_compute_setting(value: str | None, env_name: str) -> str | None:
    raw = value if value is not None else os.environ.get(env_name)
    if raw is None:
        return None
    raw = raw.strip()
    if not raw:
        return None
    return raw


class WhisperSttEngine:
    """faster-whisper large-v3-turbo (§6.5, §8, §15 risk 6).

    The model is downloaded from Hugging Face on first load (the sidecar's
    only permitted outbound call, §9) and cached under ``download_root``.
    Device/compute follow the §6.5 seam described in the module docstring.
    """

    name = "faster-whisper"
    # Label reported by /v1/models (the engine seam exposes it generically).
    model = WHISPER_MODEL_SIZE

    def __init__(self, cpu_threads: int | None = None,
                 download_root: str | None = None,
                 device: str | None = None,
                 compute_type: str | None = None) -> None:
        self._model = None
        self._lock = threading.Lock()
        self._cpu_threads = cpu_threads
        self._download_root = download_root
        # Wave 1 ("auto"): the detected language is returned PER REQUEST via
        # SttResult.detected_language (M1 review fix, 2026-12-25) — there is
        # deliberately NO shared "last detected language" attribute any more:
        # two concurrent transcribe() calls must never clobber each other's
        # detection (the app reports it in the response instead of echoing
        # "auto"). None for explicit en/de requests / before load.
        self._requested_device = _resolve_device_setting(device, ENV_STT_DEVICE,
                                                          STT_DEFAULT_DEVICE)
        self._requested_compute = _resolve_compute_setting(compute_type, ENV_STT_COMPUTE_TYPE)
        # What /health reports BEFORE the model loads: the explicit setting, or
        # (auto) the probe's verdict at construction time. load() re-probes and
        # records the authoritative value in _resolved_device.
        self._planned_device = (self._requested_device
                                if self._requested_device != "auto"
                                else ("cuda" if deviceprobe.cuda_available() else "cpu"))
        self._resolved_device: str | None = None
        self._resolved_compute_type: str | None = None
        if self._requested_device == "auto":
            logger.info("STT device 'auto' → plan '%s' (cuda probe: %s)", self._planned_device,
                        "gpu with usable VRAM" if self._planned_device == "cuda"
                        else "no usable cuda gpu")

    @property
    def loaded(self) -> bool:
        return self._model is not None

    @property
    def active_device(self) -> str:
        """Device in use (loaded) or planned (not yet loaded) — §6.5 /health."""
        return self._resolved_device or self._planned_device

    @property
    def active_compute_type(self) -> str:
        return self._resolved_compute_type or self._default_compute_for(self.active_device)

    def _default_compute_for(self, device: str) -> str:
        return self._requested_compute or STT_DEFAULT_COMPUTE_TYPES.get(device, "int8")

    def _build_kwargs(self, device: str, compute_type: str) -> dict:
        kwargs: dict = {
            "device": device,
            "compute_type": compute_type,
        }
        if WHISPER_HF_REVISION and WHISPER_HF_REVISION != "REPLACE_ME":
            kwargs["revision"] = WHISPER_HF_REVISION
        if self._download_root:
            kwargs["download_root"] = self._download_root
        if self._cpu_threads:
            kwargs["cpu_threads"] = self._cpu_threads
        return kwargs

    def _resolve_for_load(self) -> tuple[str, str]:
        device = self._requested_device
        if device == "auto":
            # Re-probe at load time: VRAM occupancy changes (the dev box's GPU
            # is shared with Strata, §8) — the construction-time verdict may
            # be stale.
            device = "cuda" if deviceprobe.cuda_available() else "cpu"
        return device, self._default_compute_for(device)

    def load(self) -> None:
        if self.loaded:
            return
        with self._lock:
            if self._model is not None:
                return
            from faster_whisper import WhisperModel  # lazy: keeps import cheap

            device, compute_type = self._resolve_for_load()
            logger.info("loading %s (%s, %s) …", WHISPER_MODEL_SIZE, compute_type, device)
            kwargs = self._build_kwargs(device, compute_type)
            try:
                self._model = WhisperModel(WHISPER_MODEL_SIZE, **kwargs)
            except Exception as exc:
                if device != "cuda" or self._requested_device != "auto":
                    raise
                # auto only: the GPU was usable at probe time but the model does
                # not fit (or the driver refuses) — fall back honestly. Explicit
                # "cuda" never falls back (§6.5): the operator asked for the GPU;
                # an auto-resolved cpu failure is a plain cpu failure — no retry.
                # n7: the fallback DELIBERATELY hardcodes int8, discarding an
                # explicit EVA_STT_COMPUTE_TYPE such as float16 — float16 on CPU
                # is slow (no fp16 hardware to exploit it), int8 is the cpu
                # default (§8/§15 risk 6). An operator who wants float16 sets
                # device=cpu explicitly, which honours the compute type and
                # never falls back — no silent surprise on either path.
                logger.warning("cuda model load failed (%s) — falling back to cpu/int8", exc)
                device, compute_type = "cpu", "int8"
                self._model = WhisperModel(WHISPER_MODEL_SIZE,
                                           **self._build_kwargs(device, compute_type))
            self._resolved_device = device
            self._resolved_compute_type = compute_type
            logger.info("%s loaded (%s, %s, %s)", WHISPER_HF_REPO, WHISPER_MODEL_SIZE,
                        device, compute_type)

    def transcribe(self, audio: np.ndarray, sample_rate: int,
                   language: str) -> SttResult:
        """Two-pass transcription (2026-12-25 live-report fix).

        Pass 1 runs faster-whisper's VAD filter with the library's defaults
        (faster-whisper 1.2.1: Silero threshold 0.5, min_speech_duration_ms 0,
        min_silence_duration_ms 160, speech_pad_ms 400). Silero's 0.5 threshold
        is documented to reject quiet and low-SNR speech shapes that Whisper
        itself can still transcribe — such a pass returns zero segments → an
        EMPTY transcript even though the audio is clearly audible (the
        user-visible symptom: "No speech detected" on recordings that contain
        speech).

        Honesty note (2026-12-25 dev-box repro rounds with the REAL engines):
        the exact user shape could not be reproduced synthetically — attenuated
        clean TTS speech passed the default VAD at SNR 0…+20 dB down to
        −45 dBFS, and at SNR ≈ −12 dB the VAD was empty but the speech was too
        buried for the no-VAD pass to recover cleanly (it hallucinated). This
        fallback is therefore DEFENSIVE, not a confirmed repro: it catches the
        quiet/low-SNR shapes Silero rejects while Whisper could still solve.

        Pass 2 (only when pass 1 came back empty) re-runs WITHOUT the VAD so
        Whisper itself judges the audio. Tuning decision: a full no-VAD retry
        instead of merely lowering `min_speech_duration_ms` — any loosened
        threshold still risks re-swallowing the same quiet speech, and the
        fallback only fires on audio the VAD already rejected, so the extra
        cost is bounded to the pathological case. The backend's silence gate
        (WavSilence, −50 dBFS) filters true digital silence BEFORE STT in the
        production paths, so the no-VAD pass never runs on silence there.

        "No speech detected" therefore now only means Whisper genuinely found
        nothing even without VAD — but the flip side the honesty note above
        records: on gate-passing-but-buried audio (SNR ≈ −12 dB in the repro
        rounds) the no-VAD pass can HALLUCINATE text that is not really there,
        so a VAD-empty pass that recovers on pass 2 is a signal to re-check the
        recording, not a fidelity guarantee. Both attempts are logged (duration,
        pass used, result length — no audio bytes) so the next report pinpoints
        the cause.
        """
        self.load()
        assert self._model is not None
        duration_s = len(audio) / sample_rate if sample_rate else 0.0
        n_samples = len(audio)
        # Wave 1 ("auto"): detection is PER REQUEST (M1 review fix) — carried
        # out in the returned SttResult, never published through shared state.
        detected: str | None = None

        text, info = self._run_pass(audio, language, vad=True)
        logger.info(
            "STT pass=vad: %d samples @ %d Hz (%.2fs, %s) → %d chars",
            n_samples, sample_rate, duration_s, language, len(text))
        if language == "auto":
            detected = self._detect_from_info(info)
        if text:
            return SttResult(text=text, detected_language=detected)

        logger.warning(
            "STT pass=vad found no speech in %d samples @ %d Hz (%.2fs, %s) — "
            "retrying WITHOUT the VAD filter (quiet-speech fallback)",
            n_samples, sample_rate, duration_s, language)
        text, info = self._run_pass(audio, language, vad=False)
        logger.info(
            "STT pass=full (no VAD): %d samples @ %d Hz (%.2fs, %s) → %d chars",
            n_samples, sample_rate, duration_s, language, len(text))
        if language == "auto":
            detected = self._detect_from_info(info)
        return SttResult(text=text, detected_language=detected)

    def _run_pass(self, audio: np.ndarray, language: str,
                  *, vad: bool) -> tuple[str, object]:
        assert self._model is not None
        segments, info = self._model.transcribe(
            audio,
            # "auto" (Wave 1): faster-whisper's native language detection —
            # language=None makes the model detect and report via info.language.
            language=None if language == "auto" else language,
            beam_size=1,  # greedy: turbo is trained for it, ~2x faster on CPU
            vad_filter=vad,
        )
        text = " ".join(seg.text.strip() for seg in segments).strip()
        return text, info

    @staticmethod
    def _detect_from_info(info: object) -> str | None:
        """faster-whisper detection → contract code (Wave 1 "auto").

        ``info.language`` is an ISO-style code ("en", "de", …); reported
        verbatim (lowercased). Anything outside the contract codes still gets
        reported — the user asked for auto, the model heard something else.
        Pure function: the result is returned to the caller, never stored on
        the engine (M1 review fix).
        """
        detected = getattr(info, "language", None)
        if detected:
            return str(detected).strip().lower() or None
        return None

    def release(self) -> None:
        """Drop the model (graceful shutdown / eviction)."""
        with self._lock:
            self._model = None


class NemotronSttEngine:
    """Nemotron 3.5 ASR streaming 0.6B — community fp16 ONNX export (Wave 1).

    Second STT engine behind the same SttEngine protocol; selected by
    ``voice:stt:engine`` (EVA_STT_ENGINE env) and DEFAULT since Wave 1 —
    faster-whisper (WhisperSttEngine) stays the fallback engine.

    * Weights: HF ``codavidgarcia/nemotron-3.5-asr-streaming-0.6b-onnx``
      (fp16 ONNX of nvidia/nemotron-3.5-asr-streaming-0.6b; NVIDIA
      OpenMDW-1.1 weights, ~2.5 GB) — downloaded on first load at the
      revision pinned in versions.py and cached (same discipline as the
      Whisper pin; allow-listed files only).
    * Engine code: vendored ``nemotron_onnx_streaming.py`` (Apache-2.0;
      upstream commit pinned in vendor/nemotron-onnx-streaming/ATTRIBUTION.md).
    * CPU ONLY (§8): the vendored engine's default provider list would pick
      CUDAExecutionProvider when available — this engine always passes
      ``providers=["CPUExecutionProvider"]``. Eva never touches the GPU (the
      dev box GPU belongs to Strata).
    * Language: "auto" → the model's language-ID prompt; the detected locale
      arrives as an ``<xx-XX>`` tag and is normalized to a contract code
      ("de"/"en"/…) returned in ``SttResult.detected_language`` (M1 review
      fix — per request, never shared engine state). Explicit "en"/"de" map
      through the engine's prompt dictionary.
    * Speed: ~3.8x realtime on CPU per the model card (320 ms chunks are the
      latency/accuracy sweet spot); this is a STREAMING engine used offline
      (reset → feed the whole utterance → flush) — one accept + one flush
      per request.
    """

    name = "nemotron-asr-onnx"
    # Label reported by /v1/models.
    model = NEMOTRON_MODEL_LABEL

    def __init__(self, cpu_threads: int | None = None,
                 download_root: str | None = None,
                 chunk_ms: int = NEMOTRON_CHUNK_MS,
                 precision: str = NEMOTRON_PRECISION) -> None:
        self._engine = None
        self._load_lock = threading.Lock()
        # The streaming engine carries mutable cache/hypothesis state — two
        # concurrent transcribes would corrupt it. Serialize inference (the
        # app runs endpoints in a threadpool; production has one mic, but be
        # robust regardless).
        self._infer_lock = threading.Lock()
        self._cpu_threads = cpu_threads
        self._download_root = download_root
        self._chunk_ms = chunk_ms
        self._precision = precision
        # M1 review fix: detection is returned per request in SttResult — no
        # shared "last detected language" attribute (concurrent transcribes
        # must never clobber each other's detection).

    @property
    def loaded(self) -> bool:
        return self._engine is not None

    @property
    def active_device(self) -> str:
        # CPU by design (§8) — no device seam here; the GPU belongs to Strata
        # and Eva never uses it.
        return "cpu"

    @property
    def active_compute_type(self) -> str:
        return self._precision  # fp16 graphs on the onnxruntime CPU EP

    def load(self) -> None:
        if self.loaded:
            return
        with self._load_lock:
            if self._engine is not None:
                return
            from huggingface_hub import snapshot_download  # lazy: keeps import cheap
            from nemotron_onnx_streaming import NemotronOnnxStreaming

            logger.info("loading %s (%s, cpu, %d ms chunks) …", NEMOTRON_MODEL_LABEL,
                        self._precision, self._chunk_ms)
            model_dir = snapshot_download(
                NEMOTRON_HF_REPO,
                revision=NEMOTRON_HF_REVISION,
                allow_patterns=list(NEMOTRON_HF_ALLOW_PATTERNS),
                cache_dir=self._download_root,
            )
            kwargs = {
                # The per-request language is set via prompt_id in transcribe();
                # construct with the engine's default ("auto").
                "language": "auto",
                "chunk_ms": self._chunk_ms,
                "strip_lang_tags": True,
                "precision": self._precision,
                # CPU ONLY — never the GPU (§8). Upstream's default provider
                # list picks CUDA when available; we override explicitly.
                "providers": ["CPUExecutionProvider"],
            }
            if self._cpu_threads:
                kwargs["num_threads"] = self._cpu_threads
            self._engine = NemotronOnnxStreaming(model_dir, **kwargs)
            logger.info("%s loaded (cpu, %s, %d ms chunks)", NEMOTRON_MODEL_LABEL,
                        self._precision, self._chunk_ms)

    def transcribe(self, audio: np.ndarray, sample_rate: int,
                   language: str) -> SttResult:
        """One utterance through the streaming engine (offline use of a
        streaming model: reset → feed everything → flush).

        Per-request diagnostics follow the whisper path: durations, language,
        result length and wall RTF — never audio bytes (§6.1/§9).

        M1 review fix: the detected language is READ INSIDE the infer lock and
        returned in the SttResult — it is never stored on the engine, so two
        concurrent transcribes can never clobber each other's detection.
        """
        self.load()
        engine = self._engine
        assert engine is not None
        duration_s = len(audio) / sample_rate if sample_rate else 0.0
        n_samples = len(audio)

        detected: str | None = None
        detected_tag: str | None = None
        with self._infer_lock:
            engine.reset()
            engine.prompt_id = self._prompt_id(language)
            t0 = time.perf_counter()
            engine.accept_waveform(np.asarray(audio, dtype=np.float32))
            text = engine.get_final()
            elapsed = time.perf_counter() - t0

            if language == "auto":
                detected_tag = engine.detected_language
                detected = self._normalize_detected(detected_tag)

        rtf = (elapsed / duration_s) if duration_s > 0 else 0.0
        detected_note = ""
        if language == "auto":
            detected_note = (f", detected={detected or 'none'}"
                             f" (tag {detected_tag or '-'})")
        logger.info(
            "STT nemotron: %d samples @ %d Hz (%.2fs, %s) → %d chars in %.2fs "
            "(wall RTF %.2f)%s",
            n_samples, sample_rate, duration_s, language, len(text), elapsed, rtf,
            detected_note)
        return SttResult(text=text, detected_language=detected)

    def _prompt_id(self, language: str) -> int:
        assert self._engine is not None
        prompt_dictionary = self._engine.prompt_dictionary
        if language not in prompt_dictionary:
            raise ValueError(
                f"language '{language}' is not a Nemotron prompt "
                f"(contract: en, de, auto)")
        return prompt_dictionary[language]

    @staticmethod
    def _normalize_detected(tag: str | None) -> str | None:
        """``<de-DE>`` → ``de`` (contract code); None/empty stays None."""
        if not tag:
            return None
        code = tag.strip().strip("<>").split("-")[0].strip().lower()
        return code or None

    def release(self) -> None:
        """Drop the model (graceful shutdown / eviction)."""
        with self._load_lock:
            self._engine = None


class FakeSttEngine:
    """Deterministic stand-in for tests — returns fixed text per language.

    Reports a stable cpu/int8 device so /health and /v1/models keep their
    shape (§6.5) in hermetic tests. Wave 1 ("auto"): tests script
    ``detected_language``; on an "auto" request the engine returns it in
    ``SttResult.detected_language`` so the app's detected-language reporting
    path is covered hermetically (default None = "nothing detected"). M1
    review fix: detection travels in the per-request result, never through a
    shared engine attribute.
    """

    name = "fake-stt"
    model = "fake-stt"

    def __init__(self) -> None:
        self._loaded = False
        self.active_device = "cpu"
        self.active_compute_type = "int8"
        self.calls: list[tuple[int, str]] = []  # (n_samples, language)
        self.detected_language: str | None = None  # scripted (test-side)

    @property
    def loaded(self) -> bool:
        return self._loaded

    def load(self) -> None:
        self._loaded = True

    def transcribe(self, audio: np.ndarray, sample_rate: int,
                   language: str) -> SttResult:
        self.load()
        self.calls.append((len(audio), language))
        detected = self.detected_language if language == "auto" else None
        if language == "de":
            return SttResult(text="Dies ist ein deterministischer Testtext.",
                             detected_language=detected)
        return SttResult(text="This is a deterministic test transcript.",
                         detected_language=detected)

    def release(self) -> None:
        self._loaded = False
