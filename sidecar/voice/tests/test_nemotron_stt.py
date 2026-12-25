"""Hermetic tests for the Wave-1 STT engine work (SPECS.md §13 MockProvider
discipline): stt.NemotronSttEngine + the "auto" language handling of both real
engines. The vendored ONNX engine class and the Hugging Face download are BOTH
stubbed — no network, no model load, no multi-GB weights, no GPU (§8: the dev
box GPU belongs to Strata; the CPU-provider assertion below pins that)."""

from __future__ import annotations

import threading
from types import SimpleNamespace

import numpy as np
import pytest

from stt import NemotronSttEngine, WhisperSttEngine
from versions import (
    NEMOTRON_CHUNK_MS,
    NEMOTRON_HF_ALLOW_PATTERNS,
    NEMOTRON_HF_REPO,
    NEMOTRON_HF_REVISION,
    NEMOTRON_MODEL_LABEL,
    NEMOTRON_PRECISION,
)


@pytest.fixture(autouse=True)
def _clean_env(monkeypatch):
    for name in ("EVA_STT_DEVICE", "EVA_STT_COMPUTE_TYPE", "EVA_STT_ENGINE"):
        monkeypatch.delenv(name, raising=False)


class StubNemotronEngine:
    """Stand-in for nemotron_onnx_streaming.NemotronOnnxStreaming — records
    every construction keyword and call; deterministic transcript + language
    tag (the real engine emits <de-DE> for German audio in auto mode)."""

    instances: list[dict] = []   # construction kwargs per construction
    engines: list["StubNemotronEngine"] = []  # live instances
    # Language-tag script for the detected_language property. The M1 race
    # test scripts TWO alternating tags to prove detection is per request.
    lang_tags: tuple[str, ...] = ("<de-DE>",)

    def __init__(self, model_dir, **kwargs):
        StubNemotronEngine.instances.append({"model_dir": model_dir, **kwargs})
        StubNemotronEngine.engines.append(self)
        self.model_dir = model_dir
        self.kwargs = kwargs
        # Mirror the real engine's prompt dictionary (subset of the 40 locales).
        self.prompt_dictionary = {"auto": 101, "en": 0, "en-US": 0,
                                  "de": 9, "de-DE": 9}
        self.prompt_id = self.prompt_dictionary[kwargs.get("language", "auto")]
        self.reset_count = 0
        self.feed_count = 0  # NOT cleared by reset() — counts all accept_waveform calls
        self.accepted: list[np.ndarray] = []
        self.finalized = 0

    @property
    def detected_language(self):
        """Tag of the most recent finalized call (mirrors the real engine)."""
        if not self.finalized:
            return StubNemotronEngine.lang_tags[0]
        return StubNemotronEngine.lang_tags[
            (self.finalized - 1) % len(StubNemotronEngine.lang_tags)]

    def reset(self):
        self.reset_count += 1
        self.accepted = []

    def accept_waveform(self, pcm):
        self.feed_count += 1
        self.accepted.append(np.asarray(pcm))

    def get_partial(self):
        return "Guten"

    def get_final(self):
        self.finalized += 1
        return "Guten Tag, Eva."


@pytest.fixture
def stub_nemotron(monkeypatch):
    import nemotron_onnx_streaming

    StubNemotronEngine.instances = []
    StubNemotronEngine.engines = []
    StubNemotronEngine.lang_tags = ("<de-DE>",)
    monkeypatch.setattr(nemotron_onnx_streaming, "NemotronOnnxStreaming",
                        StubNemotronEngine)
    return StubNemotronEngine


@pytest.fixture
def stub_download(monkeypatch, tmp_path):
    """huggingface_hub.snapshot_download stand-in — records the pin arguments."""
    import huggingface_hub

    calls: list[dict] = []

    def fake_snapshot_download(repo_id, revision=None, allow_patterns=None,
                               cache_dir=None, **kwargs):
        calls.append({"repo_id": repo_id, "revision": revision,
                      "allow_patterns": allow_patterns, "cache_dir": cache_dir,
                      "kwargs": kwargs})
        return str(tmp_path / "models")

    monkeypatch.setattr(huggingface_hub, "snapshot_download",
                        fake_snapshot_download)
    return calls


def _audio(seconds: float = 1.0, rate: int = 16000) -> np.ndarray:
    return np.full(int(rate * seconds), 0.25, dtype=np.float32)


# -- load(): pin, allow-list, CPU-only (§8) --------------------------------------

def test_load_uses_pinned_revision_allowlist_and_cpu_providers(
        stub_nemotron, stub_download):
    engine = NemotronSttEngine()
    engine.load()
    assert engine.loaded
    assert engine.active_device == "cpu"          # CPU-only by design
    assert engine.active_compute_type == NEMOTRON_PRECISION

    call = stub_download[0]
    assert call["repo_id"] == NEMOTRON_HF_REPO
    assert call["revision"] == NEMOTRON_HF_REVISION
    assert set(call["allow_patterns"]) == set(NEMOTRON_HF_ALLOW_PATTERNS)

    inst = stub_nemotron.instances[0]
    # §8: the vendored engine's default provider list would pick CUDA when
    # available — the engine MUST override it to CPU-only.
    assert inst["providers"] == ["CPUExecutionProvider"]
    assert inst["precision"] == NEMOTRON_PRECISION
    assert inst["chunk_ms"] == NEMOTRON_CHUNK_MS
    assert inst["strip_lang_tags"] is True
    assert inst["language"] == "auto"  # per-request prompt_id set in transcribe()


def test_load_is_idempotent_and_release_drops(stub_nemotron, stub_download):
    engine = NemotronSttEngine()
    engine.load()
    engine.load()  # second call must not download/construct again
    assert len(stub_nemotron.instances) == 1
    assert len(stub_download) == 1
    engine.release()
    assert not engine.loaded


def test_cpu_threads_forwarded_only_when_set(stub_nemotron, stub_download):
    NemotronSttEngine().load()
    assert "num_threads" not in stub_nemotron.instances[0]
    NemotronSttEngine(cpu_threads=8).load()
    assert stub_nemotron.instances[1]["num_threads"] == 8


# -- transcribe(): per-request prompt, state reset, detection ---------------------

def test_transcribe_maps_contract_languages_to_prompt_ids(
        stub_nemotron, stub_download):
    engine = NemotronSttEngine()
    engine.transcribe(_audio(), 16000, "en")
    engine.transcribe(_audio(), 16000, "de")
    engine.transcribe(_audio(), 16000, "auto")
    # one engine instance for the whole session; the prompt id is re-selected
    # PER REQUEST (the streaming caches are reset between requests)
    engine_inst = stub_nemotron.engines[0]
    assert engine_inst.prompt_id == 101  # last call wins ("auto")
    assert engine_inst.feed_count == 3   # every request fed the engine once
    assert len(engine_inst.accepted) == 1  # reset() isolates state per request
    assert engine_inst.reset_count == 3


def test_transcribe_reports_detected_language_only_for_auto(
        stub_nemotron, stub_download):
    engine = NemotronSttEngine()
    r_de = engine.transcribe(_audio(), 16000, "de")
    assert r_de.detected_language is None  # explicit → nothing reported
    r_auto = engine.transcribe(_audio(), 16000, "auto")
    assert r_auto.detected_language == "de"  # <de-DE> → contract code
    assert stub_nemotron.engines[0].finalized == 2  # get_final flushed twice


def test_detection_is_per_request_under_concurrency(stub_nemotron, stub_download):
    """M1 review fix: overlapping transcribe() calls must each see THEIR OWN
    detection. The stub alternates <de-DE>/<en-US> per finalized call, so a
    shared "last detected language" attribute would hand both callers the
    same (clobbered) code — the per-request SttResult cannot."""
    stub_nemotron.lang_tags = ("<de-DE>", "<en-US>")
    engine = NemotronSttEngine()

    results: dict[str, object] = {}
    barrier = threading.Barrier(2)

    def call(tag: str) -> None:
        barrier.wait()  # maximize overlap before the (serialized) inference
        results[tag] = engine.transcribe(_audio(), 16000, "auto")

    threads = [threading.Thread(target=call, args=(tag,)) for tag in ("a", "b")]
    for t in threads:
        t.start()
    for t in threads:
        t.join(timeout=30)
        assert not t.is_alive()

    codes = {results["a"].detected_language, results["b"].detected_language}
    assert codes == {"de", "en"}  # each caller got its OWN detection


def test_transcribe_rejects_unknown_language(stub_nemotron, stub_download):
    engine = NemotronSttEngine()
    with pytest.raises(ValueError):
        engine.transcribe(_audio(), 16000, "fr")  # not in the prompt dictionary


def test_normalize_detected_tags():
    assert NemotronSttEngine._normalize_detected("<de-DE>") == "de"
    assert NemotronSttEngine._normalize_detected("<en-US>") == "en"
    assert NemotronSttEngine._normalize_detected(None) is None
    assert NemotronSttEngine._normalize_detected("") is None


# -- diagnostics: parameters only, never audio bytes (§6.1/§9) ---------------------

def test_diagnostics_log_params_not_audio_bytes(stub_nemotron, stub_download,
                                                caplog):
    engine = NemotronSttEngine()
    audio = _audio(2.0)
    with caplog.at_level("INFO", logger="stt"):
        engine.transcribe(audio, 16000, "auto")
    lines = [r.getMessage() for r in caplog.records if "STT nemotron" in r.getMessage()]
    assert lines, "expected a per-request diagnostics line"
    for line in lines:
        assert "array(" not in line          # no numpy dumps
        assert "0.25" not in line            # no sample values
        assert len(line) < 400               # one compact line
        assert "16000" in line and "auto" in line and "de" in line


# -- WhisperSttEngine "auto" (native faster-whisper detection) ---------------------

class _StubWhisperModel:
    last: dict = {}

    def __init__(self, model_size, **kwargs):
        _StubWhisperModel.last = {"init": kwargs, "calls": []}

    def transcribe(self, audio, language=None, **kwargs):
        _StubWhisperModel.last["calls"].append(language)
        info = SimpleNamespace(language="de")
        return iter([]), info  # empty segments + detected language "de"


def test_whisper_auto_passes_language_none_and_reports_detection(monkeypatch):
    import faster_whisper

    monkeypatch.setattr(faster_whisper, "WhisperModel", _StubWhisperModel)
    engine = WhisperSttEngine()
    result = engine.transcribe(_audio(), 16000, "auto")
    # both passes (VAD + no-VAD fallback) must run with language=None — the
    # model detects natively instead of being forced to a language
    assert _StubWhisperModel.last["calls"] == [None, None]
    assert result.detected_language == "de"  # per-request SttResult (M1 fix)


def test_whisper_explicit_language_forwards_verbatim(monkeypatch):
    import faster_whisper

    monkeypatch.setattr(faster_whisper, "WhisperModel", _StubWhisperModel)
    engine = WhisperSttEngine()
    result = engine.transcribe(_audio(), 16000, "de")
    assert _StubWhisperModel.last["calls"] == ["de", "de"]
    assert result.detected_language is None  # explicit → nothing reported


def test_engine_names_and_model_labels():
    nemotron = NemotronSttEngine()
    whisper = WhisperSttEngine()
    assert nemotron.name == "nemotron-asr-onnx"
    assert nemotron.model == NEMOTRON_MODEL_LABEL
    assert whisper.model == "large-v3-turbo"