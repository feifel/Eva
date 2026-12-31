"""TinyASR engine + live-streaming STT contract (2026-12-31). Hermetic: fake
engines, no models. The `real` tests at the bottom are opt-in (-m real)."""

from __future__ import annotations

import json
import types

import numpy as np
import pytest
from fastapi.testclient import TestClient

import app as app_module
import stt as stt_module
from app import create_app
from stt import (FakeSttEngine, NemotronSttEngine, SttStreamEvent, TinyAsrSttEngine,
                 UnsupportedLanguageError, WhisperSttEngine, append_committed, words_text)
from tts import FakeTtsEngine
from versions import STT_DEFAULT_ENGINE, STT_ENGINES, TINYASR_PACKS

PCM_160MS = (np.zeros(2560, dtype="<i2")).tobytes()  # 160 ms @ 16 kHz


# --- engine selection ---------------------------------------------------------

def test_tinyasr_is_default_and_listed():
    assert STT_DEFAULT_ENGINE == "tinyasr"
    assert STT_ENGINES == ("tinyasr", "nemotron", "whisper")


def test_engine_name_resolution(monkeypatch):
    monkeypatch.delenv("EVA_STT_ENGINE", raising=False)
    assert app_module._resolve_stt_engine_name(None) == "tinyasr"
    monkeypatch.setenv("EVA_STT_ENGINE", "WHISPER")
    assert app_module._resolve_stt_engine_name(None) == "whisper"
    with pytest.raises(ValueError):
        app_module._resolve_stt_engine_name("vosk")


def test_build_engine_types():
    assert isinstance(app_module._build_stt_engine("tinyasr"), TinyAsrSttEngine)
    assert isinstance(app_module._build_stt_engine("nemotron"), NemotronSttEngine)
    assert isinstance(app_module._build_stt_engine("whisper"), WhisperSttEngine)


# --- pack selection / honest errors ------------------------------------------

def test_pack_for_languages():
    assert TinyAsrSttEngine.pack_for("de") == "fr-de"
    assert TinyAsrSttEngine.pack_for("en") == "en-es-it-pt"
    assert set(TINYASR_PACKS) >= {"de", "en"}


@pytest.mark.parametrize("language", ["auto", "xx", "ja"])
def test_unsupported_language_is_honest_error(language):
    with pytest.raises(UnsupportedLanguageError):
        TinyAsrSttEngine.pack_for(language)
    with pytest.raises(UnsupportedLanguageError):
        TinyAsrSttEngine().transcribe(np.zeros(16000, dtype=np.float32), 16000, language)


def test_batch_endpoint_maps_unsupported_language_to_400():
    class Rejecting(TinyAsrSttEngine):
        def open_stream(self, language):  # never loads a model
            return TinyAsrSttEngine.pack_for(language) and None

    client = TestClient(create_app(stt=Rejecting(), tts=FakeTtsEngine()))
    from conftest import make_wav
    r = client.post("/v1/audio/transcriptions",
                    files={"file": ("a.wav", make_wav(), "audio/wav")},
                    data={"language": "auto"})
    assert r.status_code == 400
    assert "auto" in r.json()["error"]["message"]


def test_download_failure_is_503_with_clear_message(monkeypatch):
    engine = TinyAsrSttEngine()

    def boom(*a, **k):
        raise OSError("size or SHA-256 mismatch")

    fake_module = types.SimpleNamespace(Model=boom)
    monkeypatch.setitem(__import__("sys").modules, "tinyasr", fake_module)
    client = TestClient(create_app(stt=engine, tts=FakeTtsEngine()))
    from conftest import make_wav
    r = client.post("/v1/audio/transcriptions",
                    files={"file": ("a.wav", make_wav(), "audio/wav")},
                    data={"language": "de"})
    assert r.status_code == 503
    assert "fr-de" in r.json()["error"]["message"]
    assert "download" in r.json()["error"]["message"]


def test_offline_flag_and_cache_env(monkeypatch, tmp_path):
    monkeypatch.setenv("EVA_STT_OFFLINE", "1")
    monkeypatch.setenv("EVA_STT_CACHE_DIR", str(tmp_path))
    engine = TinyAsrSttEngine()
    assert engine._offline is True
    assert engine._cache_dir == str(tmp_path)


def test_words_text_and_append_committed():
    W = lambda t, j=False: types.SimpleNamespace(text=t, join=j)  # noqa: E731
    assert words_text([W("Hallo"), W("Welt"), W("!", True)]) == "Hallo Welt!"
    assert append_committed("", "Hallo") == "Hallo"
    assert append_committed("Hallo", "Welt") == "Hallo Welt"
    assert append_committed("Hallo", "!", join=True) == "Hallo!"


# --- reporting ------------------------------------------------------------------

def test_health_and_models_report_streaming(client):
    assert client.get("/health").json()["models"]["stt"]["streaming"] is True
    stt = client.get("/v1/models").json()["stt"]
    assert stt["streaming"] is True and stt["engine"] == "fake-stt"


def test_non_streaming_engine_reports_false():
    class Batch:
        name, loaded, model = "batch", True, "batch"
        active_device = active_compute_type = "cpu"

        def load(self): ...
        def transcribe(self, *a): ...

    c = TestClient(create_app(stt=Batch(), tts=FakeTtsEngine()))
    assert c.get("/health").json()["models"]["stt"]["streaming"] is False
    with c.websocket_connect("/v1/audio/transcriptions/stream") as ws:
        ws.send_json({"type": "start", "language": "de", "sample_rate": 16000})
        err = ws.receive_json()
    assert err["type"] == "error" and err["code"] == "streaming_unsupported"


# --- streaming contract (fake engine) -------------------------------------------

def _run_stream(client, language="de", blocks=7):
    events = []
    with client.websocket_connect("/v1/audio/transcriptions/stream") as ws:
        ws.send_json({"type": "start", "language": language, "sample_rate": 16000})
        events.append(ws.receive_json())  # ready
        for _ in range(blocks):
            ws.send_bytes(PCM_160MS)
        ws.send_text(json.dumps({"type": "finish"}))
        while True:
            message = ws.receive_json()
            events.append(message)
            if message["type"] in ("final", "error"):
                break
    return events


def test_stream_event_order_and_partial_replaced_by_commit(client, engines):
    events = _run_stream(client, "de", blocks=7)
    stt, _ = engines
    assert events[0] == {"type": "ready", "engine": "fake-stt", "language": "de"}
    assert stt.stream_languages == ["de"]
    kinds = [e["type"] for e in events]
    assert kinds[-1] == "final" and "partial" in kinds and "commit" in kinds
    # committed text only ever grows, and a commit clears the draft.
    previous = ""
    for e in events[1:-1]:
        assert e["committed"].startswith(previous)
        previous = e["committed"]
        if e["type"] == "commit":
            assert e["draft"] == ""
    final = events[-1]
    assert final["text"] == "Dies ist ein deterministischer Testtext."
    assert final["language"] == "de"
    assert final["duration_s"] == pytest.approx(7 * 0.16)
    # the first partial is a draft that the later commit consumed
    first_partial = next(e for e in events if e["type"] == "partial")
    assert first_partial["draft"] and first_partial["committed"] == ""


def test_stream_english_text(client):
    final = _run_stream(client, "en", blocks=2)[-1]
    assert final["text"] == "This is a deterministic test transcript."


def test_stream_oversized_frame_is_sliced(client):
    big = (np.zeros(16000 * 3, dtype="<i2")).tobytes()  # 3 s in one frame
    with client.websocket_connect("/v1/audio/transcriptions/stream") as ws:
        ws.send_json({"type": "start", "language": "en", "sample_rate": 16000})
        ws.receive_json()
        ws.send_bytes(big)
        ws.send_text(json.dumps({"type": "finish"}))
        final = None
        while final is None:
            m = ws.receive_json()
            if m["type"] == "final":
                final = m
    assert final["duration_s"] == pytest.approx(3.0)


@pytest.mark.parametrize("start,code", [
    ({"type": "start", "language": "xx"}, "unsupported_language"),
    ({"type": "start", "language": "auto"}, "unsupported_language"),
    ({"type": "start", "language": "de", "sample_rate": 8000}, "invalid_request"),
    ({"type": "hello"}, "invalid_request"),
])
def test_stream_start_errors(client, start, code):
    with client.websocket_connect("/v1/audio/transcriptions/stream") as ws:
        ws.send_json(start)
        err = ws.receive_json()
    assert err["type"] == "error" and err["code"] == code


def test_stream_rejects_browser_origin(client):
    from starlette.websockets import WebSocketDisconnect
    with pytest.raises(WebSocketDisconnect):
        with client.websocket_connect("/v1/audio/transcriptions/stream",
                                      headers={"Origin": "http://evil.example"}):
            pass


def test_stream_client_disconnect_closes_session(client, engines):
    stt, _ = engines
    created = []
    original = stt.open_stream

    def spy(language):
        session = original(language)
        created.append(session)
        return session

    stt.open_stream = spy
    with client.websocket_connect("/v1/audio/transcriptions/stream") as ws:
        ws.send_json({"type": "start", "language": "de", "sample_rate": 16000})
        ws.receive_json()
        ws.send_bytes(PCM_160MS)
    import time
    deadline = time.time() + 3
    while time.time() < deadline and not (created and created[0].closed):
        time.sleep(0.02)  # the server-side cleanup runs after the client exits
    assert created and created[0].closed is True


# --- REAL engine (opt-in: -m real; downloads ~33 MB packs) -----------------------

GERMAN_SENTENCE = "Dies ist ein kurzer Test der Spracherkennung."


def _german_wav_samples():
    """German sentence synthesized by the REAL Libra-TTS engine (24 kHz) ->
    16 kHz float32. Skips when the TTS model is unavailable."""
    import wavutil
    from tts import LibraTtsEngine

    try:
        engine = LibraTtsEngine()
        engine.load()
        audio = engine.synthesize(GERMAN_SENTENCE, "omar", "de", 1.0)
    except Exception as exc:  # noqa: BLE001
        pytest.skip(f"Libra-TTS unavailable: {exc}")
    return wavutil.to_stt_input(np.asarray(audio, dtype=np.float32), 24000)[0]


@pytest.mark.real
def test_real_tinyasr_german_batch_and_streaming_order():
    samples = _german_wav_samples()
    engine = TinyAsrSttEngine()
    result = engine.transcribe(samples, 16000, "de")
    text = result.text.lower()
    for word in ("kurzer", "test", "spracherkennung"):
        assert word in text, result.text

    pcm = (np.clip(samples, -1, 1) * 32767).astype("<i2").tobytes()
    session = engine.open_stream("de")
    events: list[SttStreamEvent] = []
    block = 2560 * 2
    for offset in range(0, len(pcm), block):
        events += session.push(pcm[offset:offset + block])
    events += session.finish()
    kinds = [e.kind for e in events]
    assert "partial" in kinds and "commit" in kinds
    # finish() flushes ONE commit (replacing the last draft) and then clears
    # the draft with an empty trailing partial.
    last_commit = max(i for i, k in enumerate(kinds) if k == "commit")
    assert events[last_commit].text
    assert all(e.text == "" for e in events[last_commit + 1:])
    committed = ""
    for e in events:
        if e.kind == "commit":
            committed = append_committed(committed, e.text, e.join)
    assert "test" in committed.lower()


# --- review fixes (2026-12-31) ---------------------------------------------------

def test_pinned_tinyasr_exposes_native_batch_path():
    tinyasr = pytest.importorskip("tinyasr")
    import inspect
    assert tinyasr.__file__
    assert hasattr(tinyasr.Model, "transcribe")
    # the private offline decoder our fast batch path relies on (pinned ==0.3.0)
    from tinyasr import _native
    assert hasattr(_native.NativeModel, "transcribe")


def test_offline_path_failure_of_any_kind_falls_back_to_stream(monkeypatch):
    engine = TinyAsrSttEngine()

    class Native:
        def transcribe(self, *a):
            raise RuntimeError("signature drift")

    class Model:
        _native = Native()

    monkeypatch.setattr(engine, "_model_for", lambda language: Model())
    monkeypatch.setattr(engine, "_transcribe_via_stream", lambda s, l: "fallback text")
    result = engine.transcribe(np.zeros(16000, dtype=np.float32), 16000, "de")
    assert result.text == "fallback text"


def test_native_word_tuple_length_is_checked():
    with pytest.raises(ValueError):
        stt_module._NativeWords([("a", 0.0, 1.0)])


def test_stream_binary_first_frame_and_bad_sample_rate_are_invalid_request(client):
    with client.websocket_connect("/v1/audio/transcriptions/stream") as ws:
        ws.send_bytes(PCM_160MS)
        assert ws.receive_json()["code"] == "invalid_request"
    with client.websocket_connect("/v1/audio/transcriptions/stream") as ws:
        ws.send_json({"type": "start", "language": "de", "sample_rate": "fast"})
        assert ws.receive_json()["code"] == "invalid_request"


def test_stream_total_byte_cap(client, monkeypatch):
    monkeypatch.setattr(app_module, "WS_MAX_SESSION_BYTES", 10_000)
    with client.websocket_connect("/v1/audio/transcriptions/stream") as ws:
        ws.send_json({"type": "start", "language": "de", "sample_rate": 16000})
        ws.receive_json()
        for _ in range(4):
            ws.send_bytes(PCM_160MS)
        codes = []
        while True:
            m = ws.receive_json()
            codes.append(m.get("code"))
            if m["type"] == "error":
                break
    assert codes[-1] == "stream_limit"


def test_stream_idle_timeout(client, monkeypatch):
    monkeypatch.setattr(app_module, "WS_IDLE_TIMEOUT_S", 0.3)
    with client.websocket_connect("/v1/audio/transcriptions/stream") as ws:
        ws.send_json({"type": "start", "language": "de", "sample_rate": 16000})
        ws.receive_json()
        m = ws.receive_json()
    assert m["type"] == "error" and m["code"] == "idle_timeout"
