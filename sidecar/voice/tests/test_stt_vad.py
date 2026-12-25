"""Two-pass VAD fallback coverage (2026-12-25 live-report fix).

The user-visible bug: quiet headset/room-mic speech passes the backend silence
gate (RMS > −50 dBFS — "audible") yet faster-whisper's DEFAULT Silero VAD
(1.2.1 VadOptions: threshold 0.5, min_speech_duration_ms 0, speech_pad_ms 400;
the transcribe path overrides min_silence_duration_ms to 160) rejects it →
zero segments → an EMPTY transcript ("No speech detected"). These tests pin
the fix in `WhisperSttEngine.transcribe`:

  * pass 1 = VAD-filtered; non-empty result → returned immediately (one call),
  * pass 1 empty → pass 2 WITHOUT the VAD; its text is returned,
  * both empty → genuinely empty (the honest "no speech" case).

Hermetic: the faster_whisper.WhisperModel constructor is stubbed with a
scripted fake — no model load, no inference (§13 MockProvider discipline).
"""

from __future__ import annotations

from types import SimpleNamespace

import numpy as np
import pytest

import faster_whisper
from stt import WhisperSttEngine


class ScriptedWhisperModel:
    """Stand-in for faster_whisper.WhisperModel.

    `script` maps vad_filter → list of segment texts; `transcribe` records
    every call (pass used, language, sample count, beam) and yields the
    scripted segments — the same (segments, info) shape the real library
    returns.
    """

    def __init__(self, model_size: str, **kwargs):
        self.script: dict[bool, list[str]] = {}
        self.calls: list[dict] = []

    def transcribe(self, audio, language=None, beam_size=None, vad_filter=False,
                   **_kwargs):
        self.calls.append({
            "vad_filter": vad_filter,
            "language": language,
            "n_samples": len(audio),
            "beam_size": beam_size,
        })
        segments = [SimpleNamespace(text=t) for t in self.script.get(vad_filter, [])]
        return iter(segments), SimpleNamespace(language=language)


@pytest.fixture
def scripted_model(monkeypatch):
    model = ScriptedWhisperModel("large-v3-turbo")
    monkeypatch.setattr(faster_whisper, "WhisperModel",
                        lambda *a, **kw: model)
    return model


def make_engine() -> WhisperSttEngine:
    # explicit cpu → no device probe, deterministic resolution
    return WhisperSttEngine(device="cpu", compute_type="int8")


AUDIO = np.full(16_000, 0.01, dtype=np.float32)  # 1 s @ 16 kHz, quiet-ish


# --- pass 1 (VAD) succeeds → no fallback ------------------------------------

def test_vad_pass_text_returned_single_call(scripted_model):
    scripted_model.script = {True: [" hello", " world "]}
    engine = make_engine()
    result = engine.transcribe(AUDIO, 16_000, "en")

    assert result.text == "hello world"  # segments joined + stripped
    assert len(scripted_model.calls) == 1
    assert scripted_model.calls[0]["vad_filter"] is True


# --- pass 1 empty → pass 2 (no VAD) recovers --------------------------------

def test_empty_vad_pass_falls_back_to_no_vad(scripted_model):
    scripted_model.script = {True: [], False: ["recovered quiet speech"]}
    engine = make_engine()
    result = engine.transcribe(AUDIO, 16_000, "en")

    assert result.text == "recovered quiet speech"
    assert [c["vad_filter"] for c in scripted_model.calls] == [True, False]
    # both passes see the SAME audio and language
    assert {c["n_samples"] for c in scripted_model.calls} == {16_000}
    assert {c["language"] for c in scripted_model.calls} == {"en"}


def test_fallback_passes_keep_beam_size_greedy(scripted_model):
    scripted_model.script = {True: [], False: ["x"]}
    engine = make_engine()
    engine.transcribe(AUDIO, 16_000, "de")

    assert {c["beam_size"] for c in scripted_model.calls} == {1}
    assert scripted_model.calls[-1]["language"] == "de"


# --- both passes empty → honest empty ----------------------------------------

def test_genuinely_empty_both_passes_returns_empty(scripted_model):
    scripted_model.script = {True: [], False: []}
    engine = make_engine()
    result = engine.transcribe(AUDIO, 16_000, "en")

    assert result.text == ""
    assert [c["vad_filter"] for c in scripted_model.calls] == [True, False]


def test_vad_only_whitespace_counts_as_empty_and_falls_back(scripted_model):
    # Whisper can return punctuation-only filler on VAD-rejected audio; a
    # whitespace/stripped-empty result must NOT mask as success.
    scripted_model.script = {True: ["", "  "], False: ["real text"]}
    engine = make_engine()
    result = engine.transcribe(AUDIO, 16_000, "en")

    assert result.text == "real text"
    assert [c["vad_filter"] for c in scripted_model.calls] == [True, False]
