"""§6.5 endpoint contract tests — run against FAKE engines (hermetic, no
model downloads, no network). Covers: /health, /v1/models, STT + TTS shapes,
language defaults, and error handling."""

from __future__ import annotations

import io
import wave

import numpy as np

from conftest import make_wav

JSON_HEADERS = {"Content-Type": "application/json"}


# --- GET /health --------------------------------------------------------------

def test_health_shape_before_any_request(client):
    r = client.get("/health")
    assert r.status_code == 200
    body = r.json()
    assert body["status"] == "ok"
    assert set(body["models"]) == {"stt", "tts"}
    # lazy loading: nothing loaded before first request (§6.5)
    assert body["models"]["stt"]["loaded"] is False
    assert body["models"]["tts"]["loaded"] is False


def test_health_reports_loaded_after_use(client):
    client.post("/v1/audio/transcriptions",
                files={"file": ("t.wav", make_wav(), "audio/wav")})
    client.post("/v1/audio/speech", json={"input": "hi"})
    body = client.get("/health").json()
    assert body["models"]["stt"]["loaded"] is True
    assert body["models"]["tts"]["loaded"] is True


# --- GET /v1/models -------------------------------------------------------------

def test_v1_models_lists_voices_and_capabilities(client):
    r = client.get("/v1/models")
    assert r.status_code == 200
    body = r.json()
    assert body["object"] == "list"
    stt = body["stt"]
    assert stt["model"] == "large-v3-turbo"
    assert stt["compute_type"] == "int8"
    assert "en" in stt["languages"] and "de" in stt["languages"]
    tts = body["tts"]
    voice_ids = {v["id"] for v in tts["voices"]}
    assert {"nina", "omar"} <= voice_ids  # §6.5: EN default + German voice
    assert tts["sample_rate"] == 24000
    assert tts["default_voice"] == "nina"


# --- POST /v1/audio/transcriptions ----------------------------------------------

def test_transcription_returns_contract_shape(client):
    r = client.post("/v1/audio/transcriptions",
                    files={"file": ("t.wav", make_wav(seconds=0.5), "audio/wav")})
    assert r.status_code == 200
    body = r.json()
    assert set(body) == {"text", "language", "duration_s"}
    assert isinstance(body["text"], str) and body["text"]
    assert body["language"] == "en"  # default per §6.5 / §10
    assert 0.4 <= body["duration_s"] <= 0.6  # reflects the uploaded audio


def test_transcription_language_de(client):
    r = client.post("/v1/audio/transcriptions",
                    files={"file": ("t.wav", make_wav(), "audio/wav")},
                    data={"language": "de"})
    assert r.status_code == 200
    body = r.json()
    assert body["language"] == "de"
    assert "Testtext" in body["text"]  # fake engine honors the language


def test_transcription_missing_file_is_4xx(client):
    r = client.post("/v1/audio/transcriptions")
    assert 400 <= r.status_code < 500
    assert "error" in r.json()


def test_transcription_garbage_is_400(client):
    r = client.post("/v1/audio/transcriptions",
                    files={"file": ("t.wav", b"this is not audio at all", "audio/wav")})
    assert r.status_code == 400
    assert isinstance(r.json()["error"]["message"], str)


def test_transcription_empty_file_is_4xx(client):
    r = client.post("/v1/audio/transcriptions",
                    files={"file": ("t.wav", b"", "audio/wav")})
    assert 400 <= r.status_code < 500


def test_transcription_unsupported_language_is_400(client):
    r = client.post("/v1/audio/transcriptions",
                    files={"file": ("t.wav", make_wav(), "audio/wav")},
                    data={"language": "fr"})
    assert r.status_code == 400
    assert "fr" in r.json()["error"]["message"]


def test_transcription_stereo_wav_is_accepted(client):
    # 2-channel WAV must be downmixed, not rejected
    buf = io.BytesIO()
    with wave.open(buf, "wb") as wf:
        wf.setnchannels(2)
        wf.setsampwidth(2)
        wf.setframerate(16000)
        frames = (np.zeros(8000, dtype="<i2")).reshape(-1, 2)
        wf.writeframes(frames.tobytes())
    r = client.post("/v1/audio/transcriptions",
                    files={"file": ("stereo.wav", buf.getvalue(), "audio/wav")})
    assert r.status_code == 200


# --- POST /v1/audio/speech --------------------------------------------------------

def test_speech_roundtrip_returns_24khz_mono_wav(client):
    """§13: TTS roundtrip — text → WAV → non-empty, 24 kHz mono."""
    r = client.post("/v1/audio/speech",
                    json={"input": "Hello from the Eva voice sidecar."})
    assert r.status_code == 200
    assert r.headers["content-type"].startswith("audio/wav")
    with wave.open(io.BytesIO(r.content), "rb") as wf:
        assert wf.getframerate() == 24000
        assert wf.getnchannels() == 1
        assert wf.getsampwidth() == 2
        assert wf.getnframes() > 0
        pcm = np.frombuffer(wf.readframes(wf.getnframes()), dtype="<i2")
        assert pcm.size > 0 and np.abs(pcm).max() > 0  # non-empty audio


def test_speech_defaults_and_language_passthrough(client, engines):
    _, tts = engines
    r = client.post("/v1/audio/speech", json={"input": "Guten Tag."})
    assert r.status_code == 200
    text, voice, language = tts.calls[-1]
    assert text == "Guten Tag."
    assert voice == "nina"        # §6.5 default voice
    assert language == "en"       # §10 default; passed explicitly to the engine


def test_speech_german_voice(client, engines):
    _, tts = engines
    r = client.post("/v1/audio/speech",
                    json={"input": "Guten Tag, Eva.", "voice": "omar", "language": "de"})
    assert r.status_code == 200
    assert tts.calls[-1] == ("Guten Tag, Eva.", "omar", "de")


def test_speech_unsupported_voice_is_400(client):
    r = client.post("/v1/audio/speech", json={"input": "hi", "voice": "nope"})
    assert r.status_code == 400
    assert "nope" in r.json()["error"]["message"]


def test_speech_unsupported_language_is_400(client):
    r = client.post("/v1/audio/speech",
                    json={"input": "bonjour", "language": "fr"})
    assert r.status_code == 400


def test_speech_empty_input_is_4xx(client):
    r = client.post("/v1/audio/speech", json={"input": ""})
    assert 400 <= r.status_code < 500


def test_speech_malformed_body_is_4xx(client):
    r = client.post("/v1/audio/speech", data=b"{not json",
                    headers=JSON_HEADERS)
    assert 400 <= r.status_code < 500
    assert "error" in r.json()


def test_speech_speed_out_of_range_is_4xx(client):
    r = client.post("/v1/audio/speech", json={"input": "hi", "speed": 99.0})
    assert 400 <= r.status_code < 500