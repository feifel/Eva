"""Wave 2 TTS thread pinning (§6.5, 2026-12-25): EVA_TTS_THREADS resolution,
the engine wiring (the pin must reach the LibraTTS constructor), the
create_app default-engine path and the /health report. Hermetic — the
libra_tts module is stubbed, no model is ever loaded."""

from __future__ import annotations

import logging
import os
import sys
import types

import pytest
from fastapi.testclient import TestClient

from app import create_app, resolve_tts_threads
from stt import FakeSttEngine
from tts import FakeTtsEngine, LibraTtsEngine
from versions import ENV_TTS_THREADS, TTS_DEFAULT_THREADS

APP_LOGGER = "eva.voice"


@pytest.fixture(autouse=True)
def _clean_env(monkeypatch):
    """Isolate the pin from ambient EVA_TTS_THREADS values."""
    monkeypatch.delenv(ENV_TTS_THREADS, raising=False)


# --- resolution ---------------------------------------------------------------

def test_default_is_eight():
    assert TTS_DEFAULT_THREADS == 8
    assert resolve_tts_threads() == 8


def test_env_var_pins_threads(monkeypatch):
    monkeypatch.setenv(ENV_TTS_THREADS, "6")
    assert resolve_tts_threads() == 6


def test_env_var_accepts_surrounding_whitespace(monkeypatch):
    monkeypatch.setenv(ENV_TTS_THREADS, " 12 ")
    assert resolve_tts_threads() == 12


def test_cli_flag_beats_env(monkeypatch):
    monkeypatch.setenv(ENV_TTS_THREADS, "6")
    assert resolve_tts_threads(cli_threads=4) == 4


@pytest.mark.parametrize("junk", ["eight", "", "   ", "3.5", "8 threads"])
def test_junk_env_falls_back_to_default_with_warning(monkeypatch, caplog, junk):
    monkeypatch.setenv(ENV_TTS_THREADS, junk)
    with caplog.at_level(logging.WARNING, logger=APP_LOGGER):
        assert resolve_tts_threads() == TTS_DEFAULT_THREADS
    # a blank value is "unset" (no warning); anything non-blank+non-numeric warns
    if junk.strip():
        assert ENV_TTS_THREADS in caplog.text


@pytest.mark.parametrize("value", ["0", "-4"])
def test_non_positive_env_falls_back_to_default(monkeypatch, caplog, value):
    monkeypatch.setenv(ENV_TTS_THREADS, value)
    with caplog.at_level(logging.WARNING, logger=APP_LOGGER):
        assert resolve_tts_threads() == TTS_DEFAULT_THREADS
    assert ENV_TTS_THREADS in caplog.text


def test_invalid_cli_flag_falls_through_to_env(monkeypatch):
    monkeypatch.setenv(ENV_TTS_THREADS, "6")
    assert resolve_tts_threads(cli_threads=-1) == 6


# --- n2: clamp to the machine's core count ------------------------------------

def test_env_pin_is_clamped_to_cpu_count(monkeypatch, caplog):
    cpus = os.cpu_count()
    if cpus is None:
        pytest.skip("os.cpu_count() unavailable")
    monkeypatch.setenv(ENV_TTS_THREADS, str(cpus * 4 + 2))
    with caplog.at_level(logging.WARNING, logger=APP_LOGGER):
        assert resolve_tts_threads() == cpus
    assert "clamping" in caplog.text


def test_env_pin_at_cpu_count_boundary_is_untouched(monkeypatch):
    cpus = os.cpu_count()
    if cpus is None:
        pytest.skip("os.cpu_count() unavailable")
    monkeypatch.setenv(ENV_TTS_THREADS, str(cpus))
    assert resolve_tts_threads() == cpus  # boundary: no clamp, no warning


def test_cli_pin_is_clamped_too(monkeypatch, caplog):
    cpus = os.cpu_count()
    if cpus is None:
        pytest.skip("os.cpu_count() unavailable")
    with caplog.at_level(logging.WARNING, logger=APP_LOGGER):
        assert resolve_tts_threads(cli_threads=cpus * 3) == cpus
    assert "clamping" in caplog.text


# --- engine wiring (the pin must reach the library) -----------------------------

class _FakeLibraTTS:
    """Stand-in for libra_tts.LibraTTS — records every construction."""

    instances: list[dict] = []

    def __init__(self, **kwargs):
        _FakeLibraTTS.instances.append(kwargs)
        self.voices = ["nina"]

    def synthesize(self, text, voice=None, lang=None):
        import numpy as np
        return np.zeros(240, dtype="float32")


@pytest.fixture
def fake_libra(monkeypatch):
    _FakeLibraTTS.instances = []
    module = types.ModuleType("libra_tts")
    module.LibraTTS = _FakeLibraTTS
    monkeypatch.setitem(sys.modules, "libra_tts", module)
    return _FakeLibraTTS


def test_engine_forwards_thread_pin_to_library(fake_libra):
    LibraTtsEngine(threads=8).load()
    assert fake_libra.instances == [{"backend": "onnx", "threads": 8}]


def test_engine_without_pin_lets_library_default_apply(fake_libra):
    """threads=None keeps the old behaviour: no key → ORT default (16)."""
    LibraTtsEngine().load()
    assert fake_libra.instances == [{"backend": "onnx"}]


def test_threads_property_reports_the_pin():
    assert LibraTtsEngine(threads=8).threads == 8
    assert LibraTtsEngine().threads is None


def test_create_app_default_engine_uses_env_pin(monkeypatch):
    """The production default path (tests normally inject fakes): the env pin
    must land on the constructed engine. Engines stay lazy — nothing loads."""
    monkeypatch.setenv(ENV_TTS_THREADS, "6")
    app = create_app()  # default real engines (lazy constructors)
    assert app.state.engines["tts"].threads == 6


# --- /health reporting ----------------------------------------------------------

class _PinnedTts(FakeTtsEngine):
    threads = 8


def test_health_reports_thread_pin():
    with TestClient(create_app(stt=FakeSttEngine(), tts=_PinnedTts())) as client:
        body = client.get("/health").json()
    assert body["models"]["tts"]["threads"] == 8


def test_health_reports_null_without_a_pin():
    """Fake/legacy engines without the attribute report null — never a crash."""
    with TestClient(create_app(stt=FakeSttEngine(), tts=FakeTtsEngine())) as client:
        body = client.get("/health").json()
    assert body["models"]["tts"]["threads"] is None
