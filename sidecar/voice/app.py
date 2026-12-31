"""Eva voice sidecar — stateless FastAPI app (SPECS.md §6.5).

Endpoints:
  GET  /health                     liveness + loaded/unloaded model state
                                   (+ active STT device/compute, §6.5)
  GET  /v1/models                  available voices / capabilities
  POST /v1/audio/transcriptions    multipart (file=WAV, language=en|de|auto) →
                                   STT (engine per EVA_STT_ENGINE: nemotron
                                   default since Wave 1, whisper fallback;
                                   "auto" = engine language detection)
  POST /v1/audio/speech            JSON {input, voice, language, speed} → WAV;
                                   with header `X-Eva-Stream: 1` the response
                                   is CHUNKED (§6.5 streaming TTS: one
                                   complete WAV chunk per ≥ 320 ms audio
                                   block, sent as soon as it is ready)

Design rules:
  * Stateless, HTTP-only — replaceable by a future .NET implementation
    without core changes (§6.5). No mic capture here (that lives in the .NET
    core behind IAudioCaptureProvider).
  * Binds 127.0.0.1 only; no telemetry, no outbound calls except the initial
    model download from Hugging Face (§9).
  * Models load lazily on first request (§6.5) and are released on shutdown.
  * STT/TTS sit behind small engine seams (stt.SttEngine / tts.TtsEngine) so
    pytest runs hermetically against fake engines (§13 MockProvider discipline).

The app is importable without side effects: `create_app()` builds it, and
`main()` (the CLI entry point) is what binds the socket.
"""

from __future__ import annotations

import argparse
import asyncio
import json
import logging
import os
import sys
from contextlib import asynccontextmanager
from typing import Optional

import anyio
import numpy as np
from fastapi import (FastAPI, File, Form, HTTPException, Request, UploadFile, WebSocket,
                     WebSocketDisconnect)
from fastapi.exceptions import RequestValidationError
from fastapi.responses import JSONResponse, Response, StreamingResponse
from pydantic import BaseModel, Field
from starlette.concurrency import run_in_threadpool
from starlette.exceptions import HTTPException as StarletteHTTPException
from starlette.formparsers import MultiPartParser

import wavutil
from stt import (FakeSttEngine, NemotronSttEngine, SttEngine, TinyAsrSttEngine,
                 UnsupportedLanguageError, WhisperSttEngine, append_committed)
from tts import (FakeTtsEngine, LibraTtsEngine, TtsEngine, normalize_tts_backend,
                 split_sentences)
from versions import (
    ENV_STT_ENGINE,
    ENV_TTS_BACKEND,
    ENV_TTS_THREADS,
    TTS_BACKENDS,
    LIBRA_TTS_SAMPLE_RATE,
    SIDECAR_VERSION,
    STT_DEFAULT_ENGINE,
    STT_ENGINES,
    SUPPORTED_STT_LANGUAGES,
    SUPPORTED_TTS_LANGUAGES,
    TTS_DEFAULT_LANGUAGE,
    TTS_DEFAULT_THREADS,
    TTS_VOICES,
    WHISPER_MODEL_SIZE,
)

logger = logging.getLogger("eva.voice")

DEFAULT_STT_LANGUAGE = "en"
# Live STT socket limits (tinyasr: <= 5 min of audio per session).
WS_IDLE_TIMEOUT_S = 150.0
WS_MAX_SESSION_BYTES = 300 * 32000
MAX_UPLOAD_BYTES = 64 * 1024 * 1024  # 30 s of 16-bit 48 kHz stereo ≈ 5.5 MB

# §6.1 (RAM-only audio): Starlette's MultiPartParser spools file parts past a
# 1 MB default into a REAL temp file — which would write mic audio to disk for
# every chunk >1 MB (Audio→TODO chunks up to 300 s, Talk recordings up to 120 s).
# Pin the spool to the endpoint's own cap so large uploads stay in RAM up to the
# 413 threshold; the endpoint reads at most MAX_UPLOAD_BYTES + 1 regardless.
MultiPartParser.spool_max_size = MAX_UPLOAD_BYTES


def _error(message: str, err_type: str = "invalid_request_error",
           status_code: int = 400) -> HTTPException:
    return HTTPException(status_code=status_code, detail={
        "error": {"message": message, "type": err_type},
    })


def _resolve_stt_engine_name(value: str | None) -> str:
    """STT engine selection (Wave 1): arg > EVA_STT_ENGINE env > default.

    The .NET backend forwards ``voice:stt:engine`` (VoiceSttOptions.Engine) as
    EVA_STT_ENGINE — the child-process environment is the sidecar's config
    channel (§6.5, same as EVA_STT_DEVICE). Default: tinyasr (user decision
    2026-12-31); nemotron and faster-whisper stay selectable fallbacks.
    """
    raw = (value if value is not None
           else os.environ.get(ENV_STT_ENGINE, STT_DEFAULT_ENGINE)).strip().lower()
    if not raw:
        raw = STT_DEFAULT_ENGINE
    if raw not in STT_ENGINES:
        raise ValueError(
            f"invalid STT engine '{raw}' ({ENV_STT_ENGINE}); "
            f"supported: {', '.join(STT_ENGINES)}")
    return raw


def _default_stt_engine() -> SttEngine:
    """Build the production STT engine from the resolved setting."""
    return _build_stt_engine(_resolve_stt_engine_name(None))


def _build_stt_engine(name: str, threads: int | None = None,
                      download_root: str | None = None) -> SttEngine:
    if name == "whisper":
        return WhisperSttEngine(cpu_threads=threads, download_root=download_root)
    if name == "nemotron":
        return NemotronSttEngine(cpu_threads=threads, download_root=download_root)
    return TinyAsrSttEngine(cpu_threads=threads)


def _clamp_tts_threads(threads: int) -> int:
    """n2 (Wave-2 review): never hand ONNX Runtime more threads than the
    machine has cores — a stale/large pin must not oversubscribe a small box.
    Clamping is logged (diagnostic, rare in practice)."""
    cpus = os.cpu_count()
    if cpus is None or threads <= cpus:
        return threads
    logger.warning("clamping TTS threads %d -> %d (os.cpu_count)", threads, cpus)
    return cpus


def resolve_tts_threads(cli_threads: Optional[int] = None) -> int:
    """TTS synthesis thread pinning (Wave 2, §6.5).

    Precedence: ``--threads`` CLI flag > ``EVA_TTS_THREADS`` env (forwarded by
    the .NET backend from ``voice:sidecar:ttsThreads`` — the same config
    channel as EVA_STT_DEVICE/ENGINE) > default 8. Junk, non-numeric or
    non-positive values fall back to the default WITH a warning — a bad config
    value must never crash the sidecar (the backend pins 8, so this is a
    hand-run/legacy-config safety net). Valid values are additionally clamped
    to ``os.cpu_count()`` (n2).
    """
    if cli_threads is not None:
        if cli_threads > 0:
            return _clamp_tts_threads(cli_threads)
        logger.warning("invalid --threads %r (must be > 0); ignoring the flag",
                       cli_threads)
    raw = os.environ.get(ENV_TTS_THREADS)
    if raw is None or not raw.strip():
        return TTS_DEFAULT_THREADS
    try:
        threads = int(raw.strip())
    except ValueError:
        logger.warning("invalid %s %r (not an integer); using default %d",
                       ENV_TTS_THREADS, raw, TTS_DEFAULT_THREADS)
        return TTS_DEFAULT_THREADS
    if threads <= 0:
        logger.warning("invalid %s %r (must be > 0); using default %d",
                       ENV_TTS_THREADS, raw, TTS_DEFAULT_THREADS)
        return TTS_DEFAULT_THREADS
    return _clamp_tts_threads(threads)


def _default_tts_engine() -> LibraTtsEngine:
    """Build the production TTS engine with the resolved thread pin (Wave 2).
    Logs the resolved value at startup so an operator can confirm the pin."""
    threads = resolve_tts_threads()
    logger.info("TTS engine: libra-tts, synthesis threads=%d (source: %s)",
                threads,
                "default" if os.environ.get(ENV_TTS_THREADS) is None
                else ENV_TTS_THREADS)
    return LibraTtsEngine(threads=threads, backend=resolve_tts_backend_setting())


def resolve_tts_backend_setting(cli_value: Optional[str] = None) -> str:
    """TTS backend config (2026-12-30): ``--tts-backend`` > EVA_TTS_BACKEND >
    auto. Junk values fall back to auto with a warning (never crash)."""
    return normalize_tts_backend(cli_value if cli_value else os.environ.get(ENV_TTS_BACKEND))


class SpeechRequest(BaseModel):
    """POST /v1/audio/speech body (§6.5)."""

    input: str = Field(..., min_length=1, description="Text to synthesize")
    voice: str = Field(default="nina", description="Voice name (see /v1/models)")
    language: str = Field(default=TTS_DEFAULT_LANGUAGE, description="ISO language code")
    speed: float = Field(default=1.0, ge=0.5, le=2.0,
                        description="Speech rate (accepted; see README limitations)")


def create_app(stt: Optional[SttEngine] = None, tts: Optional[TtsEngine] = None) -> FastAPI:
    """Build the sidecar app. Engines default to the real ones (lazy); tests
    inject fakes. Importing this module has no side effects."""

    engines = {
        # Wave 1: default engine = Nemotron ASR (EVA_STT_ENGINE / --stt-engine
        # select; faster-whisper is the fallback). Tests inject fakes.
        "stt": stt if stt is not None else _default_stt_engine(),
        # Wave 2: TTS threads pinned via EVA_TTS_THREADS (default 8 — Wave 1/2
        # measured RTF ≈ 0.91 stable on the shared dev box; the ORT default of
        # 16 oversubscribes a desktop). The engine stays lazy: no model load
        # here, just the recorded pin.
        "tts": tts if tts is not None else _default_tts_engine(),
    }

    @asynccontextmanager
    async def lifespan(_app: FastAPI):
        try:
            yield
        finally:
            # Graceful shutdown: release models so memory is returned before
            # the process exits (the .NET host SIGTERMs us after idle, §6.6).
            for engine in engines.values():
                release = getattr(engine, "release", None)
                if callable(release):
                    try:
                        release()
                    except Exception:  # noqa: BLE001 — shutdown must not raise
                        logger.exception("error releasing engine")

    app = FastAPI(
        title="Eva voice sidecar",
        version=SIDECAR_VERSION,
        description="Stateless STT/TTS HTTP sidecar (SPECS.md §6.5). "
                    "Replaceable by any implementation of this contract.",
        lifespan=lifespan,
    )

    @app.exception_handler(RequestValidationError)
    async def validation_handler(_request: Request, exc: RequestValidationError):
        # Uniform error shape for malformed bodies (4xx, clear message).
        first = exc.errors()[0] if exc.errors() else {}
        loc = "/".join(str(p) for p in first.get("loc", ()))
        return JSONResponse(status_code=422, content={
            "error": {
                "message": f"invalid request body at '{loc}': {first.get('msg', 'invalid')}",
                "type": "invalid_request_error",
            },
        })

    @app.exception_handler(StarletteHTTPException)
    async def http_exception_handler(_request: Request,
                                     exc: StarletteHTTPException):
        # Unwrap our HTTPException details into {"error": {...}} instead of
        # FastAPI's default {"detail": ...} wrapper — one error shape for all
        # 4xx/5xx responses (OpenAI-compatible style).
        if isinstance(exc.detail, dict) and "error" in exc.detail:
            return JSONResponse(status_code=exc.status_code, content=exc.detail)
        return JSONResponse(status_code=exc.status_code, content={
            "error": {"message": str(exc.detail), "type": "http_error"},
        })

    def _ensure_loaded(key: str) -> None:
        engine = engines[key]
        if not engine.loaded:
            try:
                engine.load()
            except Exception as exc:  # noqa: BLE001 — surface as 503, not a crash
                logger.exception("%s engine failed to load", key)
                raise _error(f"{key} engine failed to load: {exc}",
                             "service_unavailable_error", 503) from exc

    # --- GET /health ---------------------------------------------------------

    @app.get("/health")
    def health() -> dict:
        # §6.5 GPU seam: report the ACTIVE STT device + compute type (additive
        # to the pre-existing shape). Before load this is the planned device
        # (explicit setting, or the auto-probe verdict); after load it is the
        # device the model actually runs on (auto may have fallen back to cpu).
        stt = engines["stt"]
        return {
            "status": "ok",
            "version": SIDECAR_VERSION,
            "models": {
                "stt": {
                    "name": stt.name,
                    "loaded": stt.loaded,
                    "device": getattr(stt, "active_device", None),
                    "compute_type": getattr(stt, "active_compute_type", None),
                    # 2026-12-31: live streaming STT available on this engine?
                    "streaming": bool(getattr(stt, "supports_streaming", False)),
                },
                # Wave 2: the configured synthesis thread pin (EVA_TTS_THREADS,
                # default 8) — lets an operator confirm the backend's pin took
                # effect. Engines without the attribute (fakes) report null.
                "tts": {
                    "name": engines["tts"].name,
                    "loaded": engines["tts"].loaded,
                    "threads": getattr(engines["tts"], "threads", None),
                    # 2026-12-30: ACTIVE backend/device after load (null before:
                    # resolving it imports torch, too slow for a polled endpoint).
                    "backend": getattr(engines["tts"], "active_backend", None),
                    "device": getattr(engines["tts"], "active_device", None),
                    "dtype": getattr(engines["tts"], "active_dtype", None),
                    "requested_backend": getattr(engines["tts"], "requested_backend", None),
                    "backend_reason": getattr(engines["tts"], "backend_reason", None),
                },
            },
        }

    # --- GET /v1/models ------------------------------------------------------

    @app.get("/v1/models")
    def models() -> dict:
        voices = [
            {"id": name, **meta} for name, meta in TTS_VOICES.items()
        ]
        stt = engines["stt"]
        return {
            "object": "list",
            "data": [{"id": name} for name in TTS_VOICES],
            "stt": {
                # Wave 1: engine-dependent model label (Nemotron default,
                # faster-whisper fallback) — reported generically via the
                # engine's `model` attribute.
                "model": getattr(stt, "model", WHISPER_MODEL_SIZE),
                "compute_type": getattr(stt, "active_compute_type", None),
                "device": getattr(stt, "active_device", None),
                "languages": list(SUPPORTED_STT_LANGUAGES),
                "default_language": DEFAULT_STT_LANGUAGE,
                "loaded": stt.loaded,
                "engine": stt.name,
                # 2026-12-31: WebSocket live STT (partial/commit events) at
                # /v1/audio/transcriptions/stream - only engines that support it.
                "streaming": bool(getattr(stt, "supports_streaming", False)),
            },
            "tts": {
                "model": "libra-tts",
                "voices": voices,
                "default_voice": "nina",
                "languages": list(SUPPORTED_TTS_LANGUAGES),
                "default_language": TTS_DEFAULT_LANGUAGE,
                "sample_rate": LIBRA_TTS_SAMPLE_RATE,
                # §6.5 streaming TTS: X-Eva-Stream: 1 → chunked WAV blocks
                # (one complete WAV chunk per ≥ 320 ms audio block).
                "streaming": True,
                "loaded": engines["tts"].loaded,
                "backend": getattr(engines["tts"], "active_backend", None),
                "device": getattr(engines["tts"], "active_device", None),
                "requested_backend": getattr(engines["tts"], "requested_backend", None),
            },
        }

    # --- POST /v1/audio/transcriptions ---------------------------------------

    @app.post("/v1/audio/transcriptions")
    def transcribe(file: Optional[UploadFile] = File(None),
                   language: str = Form(DEFAULT_STT_LANGUAGE)) -> dict:
        if file is None:
            raise _error("missing required multipart field 'file' (WAV audio)")
        if language not in SUPPORTED_STT_LANGUAGES:
            raise _error(f"unsupported language '{language}'; "
                         f"supported: {', '.join(SUPPORTED_STT_LANGUAGES)}")
        data = file.file.read(MAX_UPLOAD_BYTES + 1)
        if not data:
            raise _error("empty audio file")
        if len(data) > MAX_UPLOAD_BYTES:
            raise _error("audio file too large (max 64 MB)", status_code=413)
        try:
            samples, sample_rate = wavutil.decode_wav(data)
        except ValueError as exc:
            raise _error(str(exc)) from exc
        if len(samples) == 0:
            raise _error("audio file contains no samples")
        duration = wavutil.duration_s(samples, sample_rate)
        # Diagnostics (2026-12-25 live-report round): one line per request with
        # the DECODED audio parameters — never any audio bytes. The engine adds
        # the VAD-pass outcome lines (stt.WhisperSttEngine.transcribe).
        logger.info(
            "transcription request: %d samples @ %d Hz (%.2fs), language=%s",
            len(samples), sample_rate, duration, language)
        stt_audio, stt_rate = wavutil.to_stt_input(samples, sample_rate)
        stt_engine = engines["stt"]
        # M1 review fix: detection is PER REQUEST (SttResult) — never read it
        # back off the engine; a concurrent transcribe() could have clobbered
        # any shared attribute between the call and the read.
        try:
            if not isinstance(stt_engine, TinyAsrSttEngine):
                _ensure_loaded("stt")
            # tinyasr loads the pack of THIS request's language (lazy, per pack).
            result = stt_engine.transcribe(stt_audio, stt_rate, language)
        except UnsupportedLanguageError as exc:
            raise _error(str(exc)) from exc
        except RuntimeError as exc:
            if not isinstance(stt_engine, TinyAsrSttEngine):
                raise
            raise _error(str(exc), "service_unavailable_error", 503) from exc
        # Wave 1 ("auto"): report the DETECTED language instead of echoing
        # "auto" (Nemotron: <xx-XX> tag; faster-whisper: info.language).
        # Engines that detected nothing, or an explicit en/de request, keep
        # the requested value.
        reported_language = language
        if language == "auto" and result.detected_language:
            reported_language = result.detected_language
        logger.info("transcription result: %d chars, language=%s",
                    len(result.text), reported_language)
        return {"text": result.text, "language": reported_language,
                "duration_s": duration}

    # --- POST /v1/audio/speech -------------------------------------------------

    @app.post("/v1/audio/speech")
    def speech(req: SpeechRequest, request: Request) -> Response:
        if req.voice not in TTS_VOICES:
            raise _error(f"unsupported voice '{req.voice}'; "
                         f"supported: {', '.join(sorted(TTS_VOICES))}")
        if req.language not in SUPPORTED_TTS_LANGUAGES:
            raise _error(f"unsupported language '{req.language}'; "
                         f"supported: {', '.join(SUPPORTED_TTS_LANGUAGES)}")

        # §6.5 streaming TTS (CR 2026-12-25): `X-Eva-Stream: 1` opts into a
        # chunked response — one COMPLETE WAV chunk per ≥ 320 ms frame block,
        # sent as soon as it is ready (clients start playing block N while N+1
        # is still being generated). Protocol decision: chunked transfer-encoding of
        # whole WAV chunks rather than multipart/x-mixed-replace — every chunk
        # is independently decodable (tests + clients frame by the RIFF header),
        # and .NET's HttpContent has no built-in multipart-RESPONSE reader, so
        # chunked WAV needs zero framing code on the client beyond reading.
        # Default (no header) stays the original contract: one full-text WAV.
        if request.headers.get("x-eva-stream", "").strip().lower() not in ("1", "true", "yes"):
            _ensure_loaded("tts")
            audio = engines["tts"].synthesize(req.input, req.voice, req.language, req.speed)
            audio = np.asarray(audio, dtype=np.float32).reshape(-1)
            if audio.size == 0:
                raise _error("synthesis produced no audio", "service_unavailable_error", 503)
            wav_bytes = wavutil.encode_wav_16bit_mono(audio, LIBRA_TTS_SAMPLE_RATE)
            return Response(content=wav_bytes, media_type="audio/wav", headers={
                "X-Sample-Rate": str(LIBRA_TTS_SAMPLE_RATE),
                "X-Voice": req.voice,
                "X-Language": req.language,
            })

        if not split_sentences(req.input):
            raise _error("input contains no synthesizable sentences")

        # CR 2026-12-25 frame-level streaming: blocks of ≥ 320 ms come from
        # engine.stream() while later frames are still being generated — no
        # per-sentence wait. Each block is still ONE COMPLETE WAV chunk (the
        # client frames by the RIFF header and feeds the PCM into one
        # continuous player — VoiceService.SpeakStreamAsync). Synthesis stays
        # strictly sequential: the engine holds its lock for the generator's
        # whole lifetime (§6.5, Libra-TTS is single-instance).
        tts_engine = engines["tts"]
        stream_fn = getattr(tts_engine, "stream", None)
        if not callable(stream_fn):  # engines without stream(): one block per sentence
            def stream_fn(text, voice, language, speed):
                for sentence in split_sentences(text):
                    yield tts_engine.synthesize(sentence, voice, language, speed)

        def next_block(iterator) -> np.ndarray | None:
            for audio in iterator:
                audio = np.asarray(audio, dtype=np.float32).reshape(-1)
                if audio.size:
                    return audio
            return None

        # The FIRST block is fetched eagerly (this endpoint runs in a
        # threadpool), so a load/synthesis failure still answers a clean 503
        # before any response byte went out.
        _ensure_loaded("tts")
        blocks = None
        try:
            blocks = stream_fn(req.input, req.voice, req.language, req.speed)
            first = next_block(blocks)
            if first is None:
                raise ValueError("synthesis produced no audio")
            first_wav = wavutil.encode_wav_16bit_mono(first, LIBRA_TTS_SAMPLE_RATE)
        except Exception as exc:  # noqa: BLE001 — surface as 503, not a crash
            close = getattr(blocks, "close", None)
            if callable(close):
                close()  # frees the engine lock
            logger.exception("streaming TTS failed on the first block")
            raise _error(f"speech synthesis failed: {exc}",
                         "service_unavailable_error", 503) from exc

        async def chunks():
            position = 1
            try:
                yield first_wav
                while True:
                    position += 1
                    try:
                        audio = await run_in_threadpool(next_block, blocks)
                    except Exception:  # noqa: BLE001 — abort honestly, logged
                        # Headers (200) are already out; we cannot rewrite the
                        # status. Aborting the generator drops the connection, which
                        # the client detects as a truncated stream — better than
                        # silently pretending the missing audio was spoken.
                        logger.exception("streaming TTS failed mid-stream at block %d",
                                         position)
                        raise
                    if audio is None:
                        return
                    yield wavutil.encode_wav_16bit_mono(audio, LIBRA_TTS_SAMPLE_RATE)
            finally:
                # Client disconnect / error: close the engine generator so its
                # lock is released (a no-op once it is exhausted).
                # Review M1 (CR 2026-12-25): on client disconnect the response
                # scope is CANCELLED — an unshielded `await` in here is killed
                # at its first checkpoint, so close() would never run and the
                # engine lock would only be freed implicitly when CPython GC
                # collects the generator (fragile: one retained traceback
                # reference would hold the lock forever). The shield makes the
                # cleanup cancellation-proof; it is safe because anyio's
                # run_in_threadpool lets the worker thread finish before the
                # cancellation takes effect — the generator is suspended at a
                # yield, so close() can never hit "generator already executing".
                close = getattr(blocks, "close", None)
                if callable(close):
                    with anyio.CancelScope(shield=True):
                        await run_in_threadpool(close)

        return StreamingResponse(chunks(), media_type="audio/wav", headers={
            "X-Sample-Rate": str(LIBRA_TTS_SAMPLE_RATE),
            "X-Voice": req.voice,
            "X-Language": req.language,
            "X-Eva-Stream": "1",
        })

    # --- WS /v1/audio/transcriptions/stream (2026-12-31 live STT) -------------------
    #
    # Contract (SPECS.md §6.5): the client opens a WebSocket, sends
    #   text  {"type":"start","language":"de","sample_rate":16000}
    #   binary frames of raw 16 kHz mono s16le PCM (any size; ~160-320 ms is
    #         the intended cadence, the server slices at 1 s for the engine)
    #   text  {"type":"finish"}                      (end of audio)
    # and receives JSON text messages, one per event:
    #   {"type":"ready","engine":"tinyasr","language":"de"}
    #   {"type":"partial","committed":"...","draft":"..."}  draft REPLACES the old one
    #   {"type":"commit","committed":"<all final text>","draft":""}
    #   {"type":"final","text":"...","language":"de","duration_s":6.5}
    #   {"type":"error","code":"...","message":"..."}       then the socket closes
    # Engines without streaming answer error code "streaming_unsupported" - the
    # client falls back to the batch endpoint. Audio stays in RAM (§6.1); the
    # session is per-connection state only, nothing persists after close.
    @app.websocket("/v1/audio/transcriptions/stream")
    async def transcribe_stream(ws: WebSocket) -> None:
        # §9: a browser page must not be able to open this socket.
        if ws.headers.get("origin"):
            await ws.close(code=1008)
            return
        await ws.accept()
        stt_engine = engines["stt"]
        session = None

        async def fail(code: str, message: str) -> None:
            try:
                await ws.send_json({"type": "error", "code": code, "message": message})
                await ws.close()
            except Exception:  # noqa: BLE001 - socket already gone
                pass

        try:
            first_message = await asyncio.wait_for(ws.receive(), WS_IDLE_TIMEOUT_S)
            try:
                first = json.loads(first_message.get("text") or "")
            except ValueError:
                first = None  # binary / non-JSON first frame
            if not isinstance(first, dict) or first.get("type") != "start":
                await fail("invalid_request", "first message must be a 'start' text object")
                return
            language = str(first.get("language") or DEFAULT_STT_LANGUAGE)
            try:
                sample_rate = int(first.get("sample_rate") or 16000)
            except (TypeError, ValueError):
                await fail("invalid_request", "sample_rate must be an integer (16000)")
                return
            if language not in SUPPORTED_STT_LANGUAGES:
                await fail("unsupported_language",
                           f"unsupported language '{language}'; "
                           f"supported: {', '.join(SUPPORTED_STT_LANGUAGES)}")
                return
            if sample_rate != 16000:
                await fail("invalid_request", "sample_rate must be 16000 (s16le mono)")
                return
            if not getattr(stt_engine, "supports_streaming", False):
                await fail("streaming_unsupported",
                           f"STT engine '{stt_engine.name}' has no live streaming; "
                           "use POST /v1/audio/transcriptions")
                return
            try:
                session = await run_in_threadpool(stt_engine.open_stream, language)
            except UnsupportedLanguageError as exc:
                await fail("unsupported_language", str(exc))
                return
            except Exception as exc:  # noqa: BLE001 - model load/download failure
                logger.exception("streaming STT failed to open")
                await fail("engine_unavailable", f"stt engine failed to load: {exc}")
                return
            await ws.send_json({"type": "ready", "engine": stt_engine.name,
                                "language": language})

            committed = ""
            total_bytes = 0

            async def emit(events) -> None:
                nonlocal committed
                for event in events:
                    if event.kind == "commit":
                        committed = append_committed(committed, event.text, event.join)
                        await ws.send_json({"type": "commit", "committed": committed,
                                            "draft": ""})
                    else:
                        await ws.send_json({"type": "partial", "committed": committed,
                                            "draft": event.text})

            slice_bytes = 16000 * 2  # <= 1 s per engine push
            while True:
                try:
                    message = await asyncio.wait_for(ws.receive(), WS_IDLE_TIMEOUT_S)
                except asyncio.TimeoutError:
                    await fail("idle_timeout",
                               f"no audio for {WS_IDLE_TIMEOUT_S:.0f}s - closing the session")
                    return
                if message["type"] == "websocket.disconnect":
                    return
                if message.get("bytes") is not None:
                    pcm = message["bytes"]
                    if len(pcm) % 2:
                        pcm = pcm[:-1]  # drop a torn sample
                    total_bytes += len(pcm)
                    if total_bytes > WS_MAX_SESSION_BYTES:
                        await fail("stream_limit",
                                   "live STT session exceeds the 5 minute engine limit")
                        return
                    for offset in range(0, len(pcm), slice_bytes):
                        events = await run_in_threadpool(
                            session.push, pcm[offset:offset + slice_bytes])
                        await emit(events)
                elif message.get("text") is not None:
                    try:
                        control = json.loads(message["text"])
                    except ValueError:
                        control = {}
                    if control.get("type") == "finish":
                        await emit(await run_in_threadpool(session.finish))
                        await ws.send_json({
                            "type": "final", "text": committed, "language": language,
                            "duration_s": total_bytes / 32000.0})
                        await ws.close()
                        session = None
                        return
        except WebSocketDisconnect:
            return
        except Exception as exc:  # noqa: BLE001 - engine error mid-stream
            logger.exception("streaming STT failed")
            await fail("engine_error", str(exc))
        finally:
            if session is not None:
                # Shielded: a cancelled handler (client gone) must still free the
                # engine session — same cancellation-proof cleanup as streaming TTS.
                with anyio.CancelScope(shield=True):
                    try:
                        await run_in_threadpool(session.close)
                    except Exception:  # noqa: BLE001
                        pass

    app.state.engines = engines
    return app


def main(argv: Optional[list[str]] = None) -> None:
    logging.basicConfig(level=logging.INFO,
                        format="%(asctime)s %(levelname)s %(name)s: %(message)s")
    parser = argparse.ArgumentParser(description="Eva voice sidecar (§6.5)")
    parser.add_argument("--port", type=int, default=5095,
                        help="loopback port to bind (the .NET host passes a dynamic one)")
    parser.add_argument("--threads", type=int, default=None,
                        help="CPU threads for inference (STT + TTS). TTS: "
                             "overrides the EVA_TTS_THREADS pin (default 8)")
    parser.add_argument("--tts-backend", choices=TTS_BACKENDS, default=None,
                        help="TTS backend: auto (cuda if usable, else onnx), cuda, onnx; "
                             f"overrides {ENV_TTS_BACKEND}")
    parser.add_argument("--engines", choices=("real", "fake"), default="real",
                        help="'fake' runs the HTTP contract with stub engines (smoke)")
    parser.add_argument("--stt-engine", choices=STT_ENGINES, default=None,
                        help="STT engine for --engines real: tinyasr (default, "
                             "2026-12-31), nemotron or whisper (fallbacks); overrides "
                             f"{ENV_STT_ENGINE}")
    parser.add_argument("--download-root", default=None,
                        help="model cache directory (default: library default)")
    args = parser.parse_args(argv)

    if args.engines == "fake":
        app = create_app(stt=FakeSttEngine(), tts=FakeTtsEngine())
    else:
        stt_engine: SttEngine = _build_stt_engine(
            _resolve_stt_engine_name(args.stt_engine), args.threads, args.download_root)
        # Wave 2: TTS threads = --threads flag > EVA_TTS_THREADS (backend pin,
        # default 8) — the previous None meant the ORT default of 16.
        app = create_app(stt=stt_engine,
                         tts=LibraTtsEngine(threads=resolve_tts_threads(args.threads),
                                            backend=resolve_tts_backend_setting(args.tts_backend)))

    import uvicorn

    # §9: bind to 127.0.0.1 only — never 0.0.0.0.
    uvicorn.run(app, host="127.0.0.1", port=args.port, log_level="info")


if __name__ == "__main__":
    main(sys.argv[1:])