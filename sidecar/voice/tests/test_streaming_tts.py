"""§6.5 streaming TTS (CR 2026-12-25): sentence splitting + the chunked
`X-Eva-Stream: 1` endpoint shape — fake engines, hermetic; plus the engine
lock contract (review M2/M4) and one opt-in real-model equivalence test."""

from __future__ import annotations

import io
import threading
import wave

import numpy as np
import pytest

from tts import split_sentences

STREAM_HEADERS = {"X-Eva-Stream": "1"}


# --- sentence splitting (tts.split_sentences) -----------------------------------

def test_split_english_sentences():
    assert split_sentences("Hello world. How are you? I am fine!") == [
        "Hello world.", "How are you?", "I am fine!",
    ]


def test_split_german_sentences():
    assert split_sentences("Guten Tag. Wie geht's? Mir geht es gut, danke!") == [
        "Guten Tag.", "Wie geht's?", "Mir geht es gut, danke!",
    ]


def test_split_colon_and_semicolon_are_boundaries():
    assert split_sentences("First; Second: Third.") == [
        "First;", "Second:", "Third.",
    ]


def test_split_newline_is_a_boundary():
    assert split_sentences("Line one.\nLine two.\n\nLine three.") == [
        "Line one.", "Line two.", "Line three.",
    ]


def test_split_colon_between_digits_does_not_split():
    # times/measurements stay intact ("10:30", "3:2")
    assert split_sentences("We meet at 10:30 Uhr. Ratio 3:2. Done.") == [
        "We meet at 10:30 Uhr.", "Ratio 3:2.", "Done.",
    ]


def test_split_no_trailing_punctuation_keeps_tail():
    assert split_sentences("No punctuation at the end") == ["No punctuation at the end"]


def test_split_empty_and_whitespace_input():
    assert split_sentences("") == []
    assert split_sentences("   \n\t  ") == []


def test_split_collapses_whitespace_and_drops_empties():
    assert split_sentences("Hello    world.\n\n\nNext   one.\n") == [
        "Hello world.", "Next one.",
    ]
    # repeated terminators produce no empty sentences
    assert split_sentences("Wait... Really!! Ok.") == ["Wait.", "Really!", "Ok."]


def test_split_keeps_terminator_on_the_sentence():
    # the delimiter stays attached — TTS prosody keeps its cue
    assert split_sentences("A.B.C.") == ["A.", "B.", "C."]
    # a tail without punctuation is kept as-is (no terminator invented)
    assert split_sentences("A.B.C") == ["A.", "B.", "C"]


# --- streaming endpoint shape ----------------------------------------------------

def _frame_wavs(body: bytes) -> list[bytes]:
    """Split a concatenated streaming WAV stream (frame blocks) by RIFF framing."""
    chunks: list[bytes] = []
    offset = 0
    while offset < len(body):
        assert body[offset:offset + 4] == b"RIFF", "stream is not RIFF-framed"
        riff_size = int.from_bytes(body[offset + 4:offset + 8], "little")
        total = riff_size + 8
        assert offset + total <= len(body), "truncated WAV chunk"
        chunks.append(body[offset:offset + total])
        offset += total
    return chunks


def test_streaming_returns_chunked_wav_blocks(client):
    r = client.post("/v1/audio/speech",
                    json={"input": "Hello there. How are you? Fine!"},
                    headers=STREAM_HEADERS)
    assert r.status_code == 200
    assert r.headers["x-eva-stream"] == "1"
    assert r.headers["content-type"].startswith("audio/wav")
    chunks = _frame_wavs(r.content)
    # CR 2026-12-25: 320 ms blocks, not one chunk per sentence (31 chars →
    # 1.55 s fake tone → 5 blocks)
    assert len(chunks) == 5
    for chunk in chunks:
        with wave.open(io.BytesIO(chunk), "rb") as wf:
            assert wf.getframerate() == 24000
            assert wf.getnchannels() == 1
            assert wf.getsampwidth() == 2
            assert wf.getnframes() > 0


def test_streaming_passes_full_text_to_engine_stream(client, engines):
    _, tts = engines
    r = client.post("/v1/audio/speech",
                    json={"input": "One. Two. Three."},
                    headers=STREAM_HEADERS)
    assert r.status_code == 200
    # CR 2026-12-25: ONE engine.stream() call over the whole input (the
    # engine streams frame blocks; no per-sentence loop in the app)
    assert [call[0] for call in tts.calls] == ["One. Two. Three."]


def test_fake_stream_yields_multiple_blocks_matching_synthesize():
    from tts import FakeTtsEngine

    tts = FakeTtsEngine()
    blocks = list(tts.stream("Hello there, how are you?", "nina", "en", 1.0))
    full = tts.synthesize("Hello there, how are you?", "nina", "en", 1.0)
    assert len(blocks) > 1
    assert all(b.size <= int(24000 * 0.32) for b in blocks)
    assert sum(b.size for b in blocks) == full.size
    assert (np.concatenate(blocks) == full).all()


def test_streaming_error_in_second_block_aborts_connection():
    """A failure after the first block must break the stream (truncation the
    client detects), never end it cleanly."""
    from fastapi.testclient import TestClient

    from app import create_app
    from stt import FakeSttEngine
    from tts import FakeTtsEngine

    class FailingSecondBlock(FakeTtsEngine):
        closed = False

        def stream(self, text, voice, language, speed):
            try:
                yield np.zeros(7680, np.float32)
                raise RuntimeError("engine exploded mid-stream")
            finally:
                FailingSecondBlock.closed = True

    with TestClient(create_app(stt=FakeSttEngine(), tts=FailingSecondBlock())) as c:
        with pytest.raises(RuntimeError, match="mid-stream"):
            c.post("/v1/audio/speech", json={"input": "Hello. World."},
                   headers=STREAM_HEADERS)
    assert FailingSecondBlock.closed


def test_streaming_first_block_failure_closes_generator_and_is_503():
    from fastapi.testclient import TestClient

    from app import create_app
    from stt import FakeSttEngine
    from tts import FakeTtsEngine

    class FailingFirst(FakeTtsEngine):
        closed = False

        def stream(self, text, voice, language, speed):
            try:
                raise RuntimeError("boom")
                yield  # pragma: no cover
            finally:
                FailingFirst.closed = True

    with TestClient(create_app(stt=FakeSttEngine(), tts=FailingFirst())) as c:
        r = c.post("/v1/audio/speech", json={"input": "Hello."}, headers=STREAM_HEADERS)
    assert r.status_code == 503
    assert FailingFirst.closed


def test_streaming_honors_voice_and_language(client, engines):
    _, tts = engines
    r = client.post("/v1/audio/speech",
                    json={"input": "Guten Tag. Alles klar?", "voice": "omar", "language": "de"},
                    headers=STREAM_HEADERS)
    assert r.status_code == 200
    assert r.headers["x-voice"] == "omar"
    assert r.headers["x-language"] == "de"
    assert all(call[1] == "omar" and call[2] == "de" for call in tts.calls)


def test_streaming_without_header_is_the_original_full_text_contract(client, engines):
    _, tts = engines
    r = client.post("/v1/audio/speech", json={"input": "One. Two."})
    assert r.status_code == 200
    assert "x-eva-stream" not in r.headers
    # the FULL text goes to the engine in one call — existing callers unchanged
    assert tts.calls == [("One. Two.", "nina", "en")]
    with wave.open(io.BytesIO(r.content), "rb") as wf:
        assert wf.getnframes() > 0


def test_streaming_unsupported_voice_is_400(client):
    r = client.post("/v1/audio/speech",
                    json={"input": "hi", "voice": "nope"},
                    headers=STREAM_HEADERS)
    assert r.status_code == 400
    assert "nope" in r.json()["error"]["message"]


def test_streaming_empty_sentences_is_4xx(client, engines):
    _, tts = engines
    r = client.post("/v1/audio/speech", json={"input": "   "},
                    headers=STREAM_HEADERS)
    assert 400 <= r.status_code < 500
    assert "error" in r.json()
    assert tts.calls == []  # nothing was synthesized


def test_streaming_first_synthesize_failure_is_503(client):
    """First-sentence synthesis failure still answers a clean 503 (the first
    chunk is synthesized before the response starts)."""
    from fastapi.testclient import TestClient

    from app import create_app
    from stt import FakeSttEngine
    from tts import FakeTtsEngine

    class BrokenTts(FakeTtsEngine):
        def synthesize(self, text, voice, language, speed):
            raise RuntimeError("engine exploded")

        def stream(self, text, voice, language, speed):
            raise RuntimeError("engine exploded")

    with TestClient(create_app(stt=FakeSttEngine(), tts=BrokenTts())) as broken_client:
        r = broken_client.post("/v1/audio/speech",
                               json={"input": "Hello."},
                               headers=STREAM_HEADERS)
        assert r.status_code == 503
        assert "error" in r.json()


def test_streaming_flag_values(client):
    # "true"/"yes" also opt in; anything else stays non-streaming
    r = client.post("/v1/audio/speech", json={"input": "Hi."},
                    headers={"X-Eva-Stream": "true"})
    assert r.headers.get("x-eva-stream") == "1"
    r = client.post("/v1/audio/speech", json={"input": "Hi."},
                    headers={"X-Eva-Stream": "0"})
    assert "x-eva-stream" not in r.headers


def test_online_trim_matches_end_run_on_randomized(monkeypatch):
    """stream_utterance() concatenated == api.end_run_on(full wave) sample-exactly."""
    pytest.importorskip("libra_tts")
    import types
    import numpy as np
    from libra_tts import api, sampling, prompt
    import libra_stream

    N, V, EOS, G = 1920, 4000, 3999, 2
    st = {}
    monkeypatch.setattr(sampling, "first_code",
                        lambda lg, seen, f, s, eos, sup: f if f < st["F"] else eos)
    monkeypatch.setattr(sampling, "sample", lambda x, sd, f, i: x)
    monkeypatch.setattr(prompt, "build_prompt", lambda *a, **k: None)

    class Dec:
        def run(self, names, feed):
            s0, k = int(feed["start"][0]), feed["codes"].shape[1]
            return [st["W"][s0 * N:(s0 + k) * N][None], feed["s"]]

    backend = types.SimpleNamespace(
        dec_state=[("s", (1,))], kv_talker=(1,), eos=EOS, decoder=Dec(),
        _talker=lambda p, c, k, v: (None, np.zeros((1, V)), k, v),
        _residuals=lambda h, c0, sd, f, s: np.full(G, c0, np.int64))
    cfg = types.SimpleNamespace(
        sampling=None, frame_rate=12.5, sample_rate=24000, max_frames=5000,
        default_voice="v", suppressed=None, num_groups=G,
        language=lambda lang: {"chars_per_second": 12.5})  # est == len(utt)
    tts = types.SimpleNamespace(backend_name="onnx", cfg=cfg, backend=backend,
                                front=types.SimpleNamespace(
                                    utterances=lambda t, l: [t], encode=lambda u, l: None))

    rng = np.random.default_rng(1234)
    pauses = [4, 5, 43, 44, 45, 60]
    cut = 0
    for case in range(300):
        frames = [False] * int(rng.integers(0, 3))
        while len(frames) < 40 or (len(frames) < 600 and rng.random() < 0.7):
            frames += [True] * int(rng.integers(1, 12))
            p = int(rng.choice(pauses)) if rng.random() < 0.6 else int(rng.integers(1, 70))
            frames += [False] * p
        if rng.random() < 0.5:
            frames += [True] * int(rng.integers(1, 6))
        F = len(frames)
        est = int(rng.integers(1, F + 40))
        W = np.zeros(F * N, np.float32)
        for i, v in enumerate(frames):
            if v:
                W[i * N:(i + 1) * N] = rng.uniform(-0.3, 0.3, N)
            else:  # near-silent but not exactly zero
                W[i * N:(i + 1) * N] = rng.uniform(-1e-4, 1e-4, N)
        st.update(F=F, W=W)
        cap = min(cfg.max_frames, int(est * 2.5) + 75)
        full = W[:min(F, cap) * N]
        ref = api.end_run_on(full, est, 24000, 12.5)
        fpb = int(rng.choice([4, 4, 5, 8]))
        blocks = list(libra_stream.stream_utterance(tts, "x" * est, None, "de", fpb))
        got = np.concatenate(blocks) if blocks else np.zeros(0, np.float32)
        assert got.size == ref.size, (case, got.size, ref.size)
        assert np.array_equal(got, np.asarray(ref, np.float32)), case
        cut += ref.size < full.size
    assert cut >= 10, cut


# --- engine lock contract (review M2/M4a): stream() and synthesize() serialize ----
# Hermetic: no model, no ONNX — `engine._tts` is a stub (so `load()` is a
# no-op) and `libra_stream.stream_utterance` is monkeypatched (tts.stream()
# imports it at CALL time, so the patch applies).


class _StubBackend:
    """Stands in for the loaded Libra-TTS model; records synthesize calls."""

    def __init__(self):
        self.synthesize_calls: list[tuple] = []

    def synthesize(self, text, voice=None, lang=None):
        self.synthesize_calls.append((text, voice, lang))
        return np.zeros(1920, np.float32)  # one frame of silence


def _locked_engine(monkeypatch, stream_factory):
    """LibraTtsEngine with the model stubbed and stream_utterance replaced by
    `stream_factory(tts, text, voice, lang) -> Iterator[np.ndarray]`."""
    import libra_stream

    from tts import LibraTtsEngine

    engine = LibraTtsEngine()
    engine._tts = _StubBackend()
    monkeypatch.setattr(libra_stream, "stream_utterance", stream_factory)
    return engine


def test_stream_lock_held_across_iteration_released_on_exhaustion(monkeypatch):
    blocks = [np.ones(1920, np.float32) for _ in range(3)]
    engine = _locked_engine(monkeypatch, lambda t, x, v, l: iter(blocks))

    assert not engine._lock.locked()
    gen = engine.stream("Hello.", "nina", "en", None)
    assert not engine._lock.locked()  # generator body has not run yet

    assert next(gen).size == 1920
    assert engine._lock.locked()      # held from the first block onwards
    for _block in gen:
        assert engine._lock.locked()  # still held while the consumer iterates
    assert not engine._lock.locked()  # released on exhaustion


def test_stream_lock_released_on_error(monkeypatch):
    def exploding(t, x, v, l):
        yield np.ones(1920, np.float32)
        raise RuntimeError("engine exploded")

    engine = _locked_engine(monkeypatch, exploding)
    gen = engine.stream("Hello.", "nina", "en", None)
    assert next(gen).size == 1920
    assert engine._lock.locked()
    with pytest.raises(RuntimeError, match="exploded"):
        next(gen)
    assert not engine._lock.locked()  # the finally released it


def test_stream_lock_released_on_close(monkeypatch):
    """The disconnect path: the app closes a suspended generator (shielded
    from cancellation, review M1) — close() must release the lock."""
    engine = _locked_engine(
        monkeypatch,
        lambda t, x, v, l: iter([np.ones(1920, np.float32)]))
    gen = engine.stream("Hello.", "nina", "en", None)
    next(gen)
    assert engine._lock.locked()
    gen.close()
    assert not engine._lock.locked()


def test_second_stream_waits_while_first_holds_lock(monkeypatch):
    second_started = threading.Event()

    def stream_factory(t, x, v, l):
        def gen():
            if x == "Second.":
                second_started.set()
            for _ in range(2):
                yield np.ones(1920, np.float32)
        return gen()

    engine = _locked_engine(monkeypatch, stream_factory)
    first = engine.stream("First.", "nina", "en", None)
    next(first)  # first stream holds the lock from here on
    assert engine._lock.locked()

    finished = threading.Event()

    def run_second():
        for _block in engine.stream("Second.", "nina", "en", None):
            pass
        finished.set()

    worker = threading.Thread(target=run_second, daemon=True)
    worker.start()
    assert not finished.wait(0.3), "second stream must block while the first holds the lock"
    assert not second_started.is_set(), "second stream has not started generating"

    first.close()  # release the lock
    assert finished.wait(5), "second stream must complete once the first is closed"
    worker.join(5)
    assert not engine._lock.locked()


def test_synthesize_holds_the_lock_during_synthesis(monkeypatch):
    """Review M2: synthesize() takes the SAME lock stream() holds."""
    engine = _locked_engine(monkeypatch, lambda t, x, v, l: iter([]))
    lock = engine._lock
    observed: list[bool] = []
    original = engine._tts.synthesize

    def spy(text, voice=None, lang=None):
        observed.append(lock.locked())
        return original(text, voice=voice, lang=lang)

    engine._tts.synthesize = spy
    engine.synthesize("Hi.", "nina", "en", None)
    assert observed == [True]   # the lock is held during the synthesis call
    assert not lock.locked()    # …and released afterwards


def test_synthesize_waits_while_stream_holds_lock(monkeypatch):
    """Review M2: a non-streaming request QUEUES behind an in-flight stream
    (§6.5 strictly sequential) instead of running ORT concurrently."""
    engine = _locked_engine(
        monkeypatch,
        lambda t, x, v, l: iter([np.ones(1920, np.float32)]))
    stream = engine.stream("Long text.", "nina", "en", None)
    next(stream)
    assert engine._lock.locked()

    done = threading.Event()

    def run_synthesize():
        engine.synthesize("Short.", "nina", "en", None)
        done.set()

    worker = threading.Thread(target=run_synthesize, daemon=True)
    worker.start()
    assert not done.wait(0.3), "synthesize must queue behind the in-flight stream"
    assert engine._tts.synthesize_calls == []  # nothing synthesized yet

    stream.close()
    assert done.wait(5), "synthesize must complete once the stream releases the lock"
    worker.join(5)
    assert engine._tts.synthesize_calls == [("Short.", "nina", "en")]
    assert not engine._lock.locked()


# --- real-model equivalence (review M4b; opt-in via `-m real`) --------------------

@pytest.mark.real
def test_real_stream_blocks_equal_synthesize_single_utterance():
    """End-to-end equivalence on the real model for a SINGLE-utterance text.

    Multi-utterance text is NOT comparable by design — stream() drops the
    0.3 s inter-utterance gap that api.synthesize() inserts (libra_stream
    module docstring).

    The comparison is numerically — not bit-wise — exact, and that is a
    property of the production decoder chunking, not drift: libra_stream
    decodes in 4-frame blocks (320 ms) while api.synthesize() decodes in
    OnnxBackend.CHUNK = 8 frames; the carried decoder state makes any
    chunking mathematically equivalent, but float32 GEMMs on different
    batch shapes differ by ~1e-6 (measured 2026-12-25: max |diff| 1.16e-06
    at signal RMS 0.18, correlation 1.000000000; with frames_per_block=8
    == CHUNK the outputs are bit-identical). The exact trim replica is
    pinned by test_online_trim_matches_end_run_on_randomized. rtol=1e-3/
    atol=1e-5 keeps a ~25x margin over the measured noise, while any real
    regression (trim mismatch, dropped/duplicated block, wrong seed) would
    show at signal amplitude."""
    pytest.importorskip("libra_tts")
    from tts import LibraTtsEngine

    text = "Guten Tag, dies ist ein einzelner Satz zum Vergleich."
    engine = LibraTtsEngine()
    stream_audio = np.concatenate(list(engine.stream(text, "omar", "de", None)))
    full = engine.synthesize(text, "omar", "de", None)

    assert stream_audio.size > 0
    assert stream_audio.size == full.size, (stream_audio.size, full.size)
    assert np.allclose(stream_audio, full, rtol=1e-3, atol=1e-5)
