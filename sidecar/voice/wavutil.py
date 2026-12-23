"""Small WAV helpers (stdlib + numpy only — no ffmpeg needed for the common
16-bit PCM path; ffmpeg is used as a fallback for exotic formats).

SPECS.md §6.5: STT input is WAV from the .NET capture layer, TTS output is
24 kHz mono WAV.
"""

from __future__ import annotations

import io
import subprocess
import wave

import numpy as np

STT_SAMPLE_RATE = 16000  # faster-whisper expects 16 kHz mono float32


def _to_float32(data: bytes, sampwidth: int) -> np.ndarray:
    if sampwidth == 1:  # 8-bit unsigned
        return (np.frombuffer(data, dtype=np.uint8).astype(np.float32) - 128.0) / 128.0
    if sampwidth == 2:
        return np.frombuffer(data, dtype="<i2").astype(np.float32) / 32768.0
    if sampwidth == 3:  # 24-bit packed (little-endian, sign-extended)
        raw = np.frombuffer(data, dtype=np.uint8).reshape(-1, 3).astype(np.int32)
        vals = raw[:, 0] | (raw[:, 1] << 8) | (raw[:, 2] << 16)
        vals = np.where(vals & 0x800000, vals - 0x1000000, vals)
        return (vals / 8388608.0).astype(np.float32)
    if sampwidth == 4:
        return np.frombuffer(data, dtype="<i4").astype(np.float32) / 2147483648.0
    raise ValueError(f"unsupported WAV sample width: {sampwidth} bytes")


def decode_wav(data: bytes) -> tuple[np.ndarray, int]:
    """Decode WAV bytes to (float32 mono samples, sample_rate).

    Multi-channel input is mixed down to mono. Raises ValueError on anything
    that is not a readable PCM WAV.
    """
    try:
        with wave.open(io.BytesIO(data), "rb") as wf:
            n_channels = wf.getnchannels()
            sampwidth = wf.getsampwidth()
            rate = wf.getframerate()
            n_frames = wf.getnframes()
            raw = wf.readframes(n_frames)
    except wave.Error as exc:
        # Last resort: let ffmpeg normalize (covers 32-bit float WAV etc.)
        audio, rate = _ffmpeg_decode(data)
        return audio, rate
    samples = _to_float32(raw, sampwidth)
    if n_channels > 1:
        frames = samples.reshape(-1, n_channels)
        samples = frames.mean(axis=1)
    return samples.astype(np.float32), rate


def _ffmpeg_decode(data: bytes) -> tuple[np.ndarray, int]:
    """Fallback decode/normalize via ffmpeg to 16-bit mono PCM at 16 kHz."""
    try:
        proc = subprocess.run(
            ["ffmpeg", "-hide_banner", "-loglevel", "error", "-i", "pipe:0",
             "-f", "wav", "-acodec", "pcm_s16le", "-ac", "1", "-ar", str(STT_SAMPLE_RATE), "pipe:1"],
            input=data, capture_output=True, timeout=120,
        )
    except FileNotFoundError as exc:  # ffmpeg is optional
        raise ValueError("could not decode audio (not 16-bit PCM WAV, and ffmpeg is not installed)") from exc
    if proc.returncode != 0:
        raise ValueError("could not decode audio (not a supported WAV/PCM file)")
    return decode_wav(proc.stdout)[0], STT_SAMPLE_RATE


def resample_linear(samples: np.ndarray, src_rate: int, dst_rate: int) -> np.ndarray:
    """Cheap linear resampling — fine for STT input, keeps the sidecar
    dependency-light (no librosa/scipy)."""
    if src_rate == dst_rate or len(samples) == 0:
        return samples.astype(np.float32)
    n_out = max(1, int(round(len(samples) * dst_rate / src_rate)))
    x_src = np.linspace(0.0, len(samples) - 1, num=len(samples), dtype=np.float64)
    x_dst = np.linspace(0.0, len(samples) - 1, num=n_out, dtype=np.float64)
    return np.interp(x_dst, x_src, samples).astype(np.float32)


def to_stt_input(samples: np.ndarray, sample_rate: int) -> tuple[np.ndarray, int]:
    """Normalize decoded audio to faster-whisper input: 16 kHz mono float32."""
    if sample_rate != STT_SAMPLE_RATE:
        samples = resample_linear(samples, sample_rate, STT_SAMPLE_RATE)
    return samples.astype(np.float32), STT_SAMPLE_RATE


def duration_s(samples: np.ndarray, sample_rate: int) -> float:
    return round(len(samples) / sample_rate, 3) if sample_rate else 0.0


def encode_wav_16bit_mono(samples: np.ndarray, sample_rate: int) -> bytes:
    """Encode float32 mono samples as 16-bit PCM WAV bytes (clamped)."""
    clipped = np.clip(samples, -1.0, 1.0)
    pcm = (clipped * 32767.0).astype("<i2")
    buf = io.BytesIO()
    with wave.open(buf, "wb") as wf:
        wf.setnchannels(1)
        wf.setsampwidth(2)
        wf.setframerate(sample_rate)
        wf.writeframes(pcm.tobytes())
    return buf.getvalue()