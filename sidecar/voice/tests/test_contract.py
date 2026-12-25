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

def test_v1_models_lists_voices_and_capabilities(client, engines):
    r = client.get("/v1/models")
    assert r.status_code == 200
    body = r.json()
    assert body["object"] == "list"
    stt = body["stt"]
    # Wave 1: the model label reflects the ACTIVE engine (this fixture injects
    # the fake) — no hardcoded whisper default anymore.
    stt_engine, _ = engines
    assert stt["model"] == stt_engine.model
    assert stt["compute_type"] == "int8"
    # Wave 1: "auto" (engine language detection) joined the contract languages.
    assert {"en", "de", "auto"} <= set(stt["languages"])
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
    assert "Testtext" in body["text"]


def test_transcription_auto_echoes_engine_detection(client, engines):
    # Wave 1: language="auto" is accepted; when the engine reports a detected
    # language, the response carries it instead of "auto".
    stt_engine, _ = engines
    stt_engine.detected_language = "de"
    r = client.post("/v1/audio/transcriptions",
                    files={"file": ("t.wav", make_wav(), "audio/wav")},
                    data={"language": "auto"})
    assert r.status_code == 200
    body = r.json()
    assert body["language"] == "de"
    assert stt_engine.calls[-1] == (stt_engine.calls[-1][0], "auto")


def test_transcription_auto_without_detection_keeps_auto(client, engines):
    # Honesty: an engine that detected nothing must not invent a language —
    # the response keeps "auto".
    stt_engine, _ = engines
    stt_engine.detected_language = None
    r = client.post("/v1/audio/transcriptions",
                    files={"file": ("t.wav", make_wav(), "audio/wav")},
                    data={"language": "auto"})
    assert r.status_code == 200
    assert r.json()["language"] == "auto"


def test_transcription_explicit_language_never_reports_detection(client, engines):
    # A detected language is reported ONLY for "auto" requests — an explicit
    # en/de must come back verbatim even when the engine "heard" something.
    stt_engine, _ = engines
    stt_engine.detected_language = "de"
    r = client.post("/v1/audio/transcriptions",
                    files={"file": ("t.wav", make_wav(), "audio/wav")},
                    data={"language": "en"})
    assert r.status_code == 200
    assert r.json()["language"] == "en"  # fake engine honors the language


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


def test_transcription_raw_pcm_is_400(client):
    # Live-test regression (2026-12-25, symptom 2): headerless raw PCM — the shape the
    # ◎ bullseye ring accidentally filed before its Pick re-headers — must be rejected
    # with a clean 4xx naming the decode problem (never a 5xx). The sidecar stays the
    # FORMAT AUTHORITY: the producer must send WAVs.
    pcm = (np.zeros(16000, dtype="<i2")).tobytes()  # 1 s of s16, NO RIFF header
    r = client.post("/v1/audio/transcriptions",
                    files={"file": ("raw.pcm", pcm, "application/octet-stream")})
    assert r.status_code == 400
    assert "decode" in r.json()["error"]["message"]


def test_transcription_48khz_stereo_s32_is_accepted(client):
    # Format-chain coverage: the capture devices' native shape (48 kHz, 2ch, 32-bit
    # integer) must decode + downmix + resample, not just 16-bit/16-kHz WAVs.
    buf = io.BytesIO()
    with wave.open(buf, "wb") as wf:
        wf.setnchannels(2)
        wf.setsampwidth(4)
        wf.setframerate(48000)
        t = np.arange(48000) / 48000.0
        mono = (0.3 * np.sin(2.0 * np.pi * 440.0 * t) * 2.0 ** 30).astype("<i4")
        wf.writeframes(np.repeat(mono.reshape(-1, 1), 2, axis=1).tobytes())
    r = client.post("/v1/audio/transcriptions",
                    files={"file": ("f48.wav", buf.getvalue(), "audio/wav")})
    assert r.status_code == 200
    assert 0.8 <= r.json()["duration_s"] <= 1.2  # 1 s of audio, resampled honestly


def test_transcription_truncated_wav_degrades_never_5xx(client):
    # A valid header with a data payload cut mid-stream: python's wave module returns
    # the AVAILABLE frames without raising, so the decode chain degrades gracefully to
    # the shorter audio instead of crashing (never a 5xx — live-test robustness check).
    full = make_wav(seconds=1.0)
    r = client.post("/v1/audio/transcriptions",
                    files={"file": ("trunc.wav", full[: len(full) // 2], "audio/wav")})
    assert r.status_code == 200
    assert 0.3 <= r.json()["duration_s"] <= 0.7  # ~half a second survived the cut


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