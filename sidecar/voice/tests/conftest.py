"""Shared fixtures: the sidecar runs against FAKE engines here — no model
downloads, no network (SPECS.md §13 MockProvider discipline)."""

from __future__ import annotations

import io
import pathlib
import sys
import wave

import numpy as np
import pytest
from fastapi.testclient import TestClient

# Make `sidecar/voice/` importable regardless of pytest's rootdir.
sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))

from app import create_app  # noqa: E402
from stt import FakeSttEngine  # noqa: E402
from tts import FakeTtsEngine  # noqa: E402


@pytest.fixture
def engines():
    stt, tts = FakeSttEngine(), FakeTtsEngine()
    return stt, tts


@pytest.fixture
def client(engines):
    stt, tts = engines
    with TestClient(create_app(stt=stt, tts=tts)) as test_client:
        yield test_client


def make_wav(seconds: float = 0.5, rate: int = 16000, freq: float = 440.0,
             amplitude: float = 0.3) -> bytes:
    """Tiny synthetic speech-like WAV (a tone) for contract tests. Not real
    speech — enough to exercise the decode/normalize path."""
    t = np.arange(int(rate * seconds)) / rate
    samples = (amplitude * np.sin(2.0 * np.pi * freq * t)).astype(np.float32)
    buf = io.BytesIO()
    with wave.open(buf, "wb") as wf:
        wf.setnchannels(1)
        wf.setsampwidth(2)
        wf.setframerate(rate)
        wf.writeframes((samples * 32767).astype("<i2").tobytes())
    return buf.getvalue()