"""§6.5 streaming TTS (CR 2026-12-25): sentence splitting + the chunked
`X-Eva-Stream: 1` endpoint shape — fake engines, hermetic."""

from __future__ import annotations

import io
import wave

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
    """Split a concatenated per-sentence WAV stream by RIFF framing."""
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


def test_streaming_returns_chunked_wav_per_sentence(client):
    r = client.post("/v1/audio/speech",
                    json={"input": "Hello there. How are you? Fine!"},
                    headers=STREAM_HEADERS)
    assert r.status_code == 200
    assert r.headers["x-eva-stream"] == "1"
    assert r.headers["content-type"].startswith("audio/wav")
    chunks = _frame_wavs(r.content)
    assert len(chunks) == 3
    for chunk in chunks:
        with wave.open(io.BytesIO(chunk), "rb") as wf:
            assert wf.getframerate() == 24000
            assert wf.getnchannels() == 1
            assert wf.getsampwidth() == 2
            assert wf.getnframes() > 0


def test_streaming_synizes_each_sentence_sequentially(client, engines):
    _, tts = engines
    r = client.post("/v1/audio/speech",
                    json={"input": "One. Two. Three."},
                    headers=STREAM_HEADERS)
    assert r.status_code == 200
    # one engine call per sentence, in order — no parallel synthesis
    assert [call[0] for call in tts.calls] == ["One.", "Two.", "Three."]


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
