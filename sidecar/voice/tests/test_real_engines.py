"""OPT-IN real-engine smoke tests (SPECS.md §15 risk 6 measurement aid).

Skipped by default (pytest.ini: `-m "not real"`). Run manually with:

    .venv/bin/pytest -m real -v

These download (~1.6 GB Whisper + ~1 GB Libra) and load the real models on
first use — they are the same code path the sidecar serves in production.

NOTE: the STT timing here uses a synthetic tone, which VAD removes (near-zero
inference). For meaningful transcription latency, transcribe TTS output — the
README "Latency" section documents the measured numbers and curl repro.
"""

from __future__ import annotations

import io
import time
import wave

import numpy as np
import pytest

from conftest import make_wav  # noqa: F401  (pytest collects this module too)

pytestmark = pytest.mark.real


@pytest.fixture(scope="module")
def real_client():
    from fastapi.testclient import TestClient

    from app import create_app
    from stt import WhisperSttEngine
    from tts import LibraTtsEngine

    # Wave 1 (2026-12-25): nemotron became the DEFAULT engine — pin whisper
    # explicitly so this fixture keeps testing the fallback engine it always did.
    with TestClient(create_app(stt=WhisperSttEngine(),
                               tts=LibraTtsEngine())) as client:
        yield client


@pytest.fixture(scope="module")
def nemotron_client():
    """Wave 1 default engine: Nemotron 3.5 ASR streaming 0.6B (ONNX, CPU-only)."""
    from fastapi.testclient import TestClient

    from app import create_app
    from stt import NemotronSttEngine
    from tts import LibraTtsEngine

    with TestClient(create_app(stt=NemotronSttEngine(),
                               tts=LibraTtsEngine())) as client:
        yield client


def test_real_nemotron_transcription_shape(nemotron_client):
    t0 = time.perf_counter()
    r = nemotron_client.post("/v1/audio/transcriptions",
                             files={"file": ("tone.wav", make_wav(seconds=2.0),
                                             "audio/wav")})
    cold = time.perf_counter() - t0
    assert r.status_code == 200, r.text
    body = r.json()
    assert set(body) == {"text", "language", "duration_s"}
    assert body["language"] == "en"  # explicit request → echoed
    assert 1.8 <= body["duration_s"] <= 2.2
    print(f"nemotron STT cold (2s tone, includes model load): {cold:.2f}s")


def test_real_nemotron_auto_detects_language(nemotron_client):
    """Wave 1 DoD: TTS-generated EN + DE audio transcribed with language=auto
    comes back with the DETECTED language code (not "auto") and plausible text.

    Utterance choice is measured, not arbitrary (2026-12-25): the model emits
    its <xx-XX> language tag only sporadically on SHORT utterances (short DE
    phrases frequently produce no tag — see the detection probe in the Wave-1
    proof, /tmp/opencode/nemotron-proof/). Utterances long enough (≥2 sentences,
    ~8–20 s) detect reliably. Whisper's native auto-detection has no such
    sparsity — use the whisper engine when reliable detection is required.
    """
    # Real TTS speech (not a synthetic tone): EN via nina, DE via omar.
    en_r = nemotron_client.post("/v1/audio/speech",
                                json={"input": "Hello, this is a test of the "
                                               "automatic speech recognition "
                                               "system. The weather today is "
                                               "quite pleasant, and the team "
                                               "is ready to ship.",
                                      "voice": "nina", "language": "en"})
    de_r = nemotron_client.post("/v1/audio/speech",
                                json={"input": "Guten Tag, dies ist eine "
                                               "laengere Testaufnahme fuer die "
                                               "automatische Spracherkennung. "
                                               "Wir testen, ob das Sprachmodell "
                                               "laengere Aeusserungen korrekt "
                                               "erkennt und ob es die Sprache "
                                               "identifizieren kann. Dies ist "
                                               "der zweite Satz einer laengeren "
                                               "Aeusserung.",
                                      "voice": "omar", "language": "de"})
    assert en_r.status_code == 200 and de_r.status_code == 200

    for label, wav, expected in (("en", en_r.content, "en"),
                                 ("de", de_r.content, "de")):
        t0 = time.perf_counter()
        r = nemotron_client.post("/v1/audio/transcriptions",
                                 files={"file": (f"{label}.wav", wav, "audio/wav")},
                                 data={"language": "auto"})
        elapsed = time.perf_counter() - t0
        assert r.status_code == 200, r.text
        body = r.json()
        assert body["language"] == expected, (
            f"{label}: expected detected language '{expected}', "
            f"got '{body['language']}' (text={body['text']!r})")
        assert body["text"].strip(), f"{label}: empty transcript"
        print(f"nemotron auto {label}: {elapsed:.2f}s → "
              f"{body['text'][:80]!r}")


def test_real_transcription_shape(real_client):
    t0 = time.perf_counter()
    r = real_client.post("/v1/audio/transcriptions",
                         files={"file": ("tone.wav", make_wav(seconds=2.0),
                                         "audio/wav")})
    cold = time.perf_counter() - t0
    assert r.status_code == 200, r.text
    body = r.json()
    assert set(body) == {"text", "language", "duration_s"}
    assert body["language"] == "en"
    assert 1.8 <= body["duration_s"] <= 2.2
    # warm call
    t0 = time.perf_counter()
    r2 = real_client.post("/v1/audio/transcriptions",
                          files={"file": ("tone.wav", make_wav(seconds=2.0),
                                          "audio/wav")})
    warm = time.perf_counter() - t0
    assert r2.status_code == 200
    print(f"\nSTT cold={cold:.2f}s warm={warm:.2f}s")


def test_real_speech_roundtrip(real_client):
    text = "Hello, this is Eva reading a sentence aloud."
    t0 = time.perf_counter()
    r = real_client.post("/v1/audio/speech", json={"input": text, "voice": "nina"})
    cold = time.perf_counter() - t0
    assert r.status_code == 200, r.text
    with wave.open(io.BytesIO(r.content), "rb") as wf:
        assert wf.getframerate() == 24000
        assert wf.getnchannels() == 1
        assert wf.getnframes() > 0
    t0 = time.perf_counter()
    r2 = real_client.post("/v1/audio/speech", json={"input": text})
    warm = time.perf_counter() - t0
    assert r2.status_code == 200
    print(f"\nTTS cold={cold:.2f}s warm={warm:.2f}s")


def test_real_german(real_client):
    r = real_client.post("/v1/audio/speech",
                         json={"input": "Guten Tag, ich bin Eva.",
                               "voice": "omar", "language": "de"})
    assert r.status_code == 200, r.text
    assert len(r.content) > 44  # non-trivial WAV

# --- TTS backend comparison (2026-12-30): cuda vs onnx RTF ----------------------

def _rtf(backend: str, text: str, voice: str, lang: str):
    import time
    from tts import LibraTtsEngine
    eng = LibraTtsEngine(threads=8, backend=backend)
    t0 = time.perf_counter()
    eng.load()
    load_s = time.perf_counter() - t0
    eng.synthesize("Warm up.", voice, lang, None)
    t0 = time.perf_counter()
    audio = eng.synthesize(text, voice, lang, None)
    synth_s = time.perf_counter() - t0
    t0 = time.perf_counter()
    first = next(eng.stream(text, voice, lang, None))
    ttfa = time.perf_counter() - t0
    active = eng.active_backend
    eng.release()
    return active, load_s, synth_s / (audio.size / 24000), ttfa, audio.size, first.size


def test_real_tts_cuda_vs_onnx_rtf(capsys):
    """Prints RTF/TTFA per backend; asserts only plausibility. Needs the CUDA
    deps (requirements-cuda.txt) + a GPU, else the cuda leg is skipped."""
    text = ("Kannst du Deutsch sprechen? Ich möchte testen, wie schnell die "
            "Sprachausgabe auf diesem Computer wirklich ist.")
    rows = []
    for backend in ("cuda", "onnx"):
        active, load_s, rtf, ttfa, n, nfirst = _rtf(backend, text, "omar", "de")
        if backend == "cuda" and active != "cuda":
            pytest.skip("cuda backend unavailable here (fell back to onnx)")
        assert n > 24000 and nfirst > 0
        rows.append((backend, active, load_s, rtf, ttfa))
    with capsys.disabled():
        for r in rows:
            print("TTS %s(active=%s): load %.1fs RTF %.2f TTFA %.2fs" % r)


@pytest.mark.parametrize("backend", ["cuda", "onnx"])
def test_real_stream_matches_synthesize(backend):
    """Review M2: concatenated stream() == synthesize() for a single utterance
    (length within 3 %, RMS within 5 %, correlation > 0.99) - guards the private
    libra_tts internals libra_stream re-drives."""
    from tts import LibraTtsEngine
    eng = LibraTtsEngine(threads=8, backend=backend)
    text = "Kannst du Deutsch sprechen und wie schnell ist die Sprachausgabe?"
    try:
        eng.load()
        if backend == "cuda" and eng.active_backend != "cuda":
            pytest.skip("cuda backend unavailable here")
        full = eng.synthesize(text, "omar", "de", None).astype(np.float64)
        streamed = np.concatenate(list(eng.stream(text, "omar", "de", None))).astype(np.float64)
    finally:
        eng.release()
    assert abs(len(streamed) - len(full)) <= 0.03 * len(full)
    n = min(len(streamed), len(full))
    assert 0.95 <= streamed[:n].std() / full[:n].std() <= 1.05
    assert np.corrcoef(streamed[:n], full[:n])[0, 1] > 0.99
