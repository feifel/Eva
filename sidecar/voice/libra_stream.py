"""Frame-level streaming for Libra-TTS (ONNX/CPU) — CR 2026-12-25.

`LibraTTS.synthesize()` generates a whole utterance before decoding it, so the
first byte of a sentence costs that sentence's FULL synthesis time. This module
re-runs the same loop but yields audio every `frames_per_block` frames
(4 frames = 320 ms @ 12.5 frames/s, 24 kHz) while the remaining frames are
still being generated. No fork: it uses the pinned package's internals.

Libra-TTS internals used (pinned: versions.LIBRA_TTS_COMMIT 700cd13; re-check
on every bump):
  api.LibraTTS: .cfg, .tok (unused), .front, .backend, .backend_name
  frontend.FrontEnd.utterances(text, lang), .encode(utt, lang)
  prompt.build_prompt(cfg, ids, voice, lang, style_ids)
  config.Config: .sampling, .frame_rate, .max_frames, .sample_rate,
      .default_voice, .suppressed, .language(lang)["chars_per_second"]
  onnx_backend.OnnxBackend: ._talker(prompt, codes, k, v), ._residuals(h, c0,
      seed, frame, s), .kv_talker, .eos, .decoder (ort session), .dec_state
  sampling: sample(), first_code()
  api.end_run_on() defaults (silence_db −50, silent_s 3.5, min_fraction 0.3,
      tail_s 0.35) — mirrored online below.

Deliberate equivalences with api.synthesize() (lang is always explicit here):
  * prompt / est / cap / seed per utterance computed exactly as in api.py;
  * the generate() loop is copied 1:1 (incl. the `f + 1 < max_frames` guard);
  * decoder state AND the `start` input (a FRAME offset in this commit, not a
    sample offset) are carried across blocks — onnx_backend.CHUNK documents
    that the carried state makes any chunking equal to one pass, so 4-frame
    blocks replace its 8-frame chunks without a seam;
  * end_run_on() is the only end-of-utterance trim in this commit (there is no
    trim_end_blip). Online variant: voiced frames and the first tail_s of
    silence after speech go out at the next block; only silence BEYOND tail_s
    is held back (until speech resumes or the run-on cut).
    Silence that reaches `silent_s` ends the utterance and keeps `tail_s`.
  * The 0.3 s `gap` between utterances is dropped (CR: no artificial pause).
"""

from __future__ import annotations

from typing import Iterator

import numpy as np


def stream_utterance(tts, text: str, voice: str | None, lang: str,
                     frames_per_block: int = 4, seed: int = 0) -> Iterator[np.ndarray]:
    """Yield float32 24 kHz blocks of ~frames_per_block frames for `text`."""
    from libra_tts import sampling as S
    from libra_tts.prompt import build_prompt

    if getattr(tts, "backend_name", "onnx") != "onnx":
        raise RuntimeError("libra_stream supports the onnx backend only")
    frames_per_block = max(4, int(frames_per_block))  # CR: blocks ≥ 320 ms
    cfg, front, backend = tts.cfg, tts.front, tts.backend
    voice = voice or cfg.default_voice
    s = cfg.sampling
    n = int(round(cfg.sample_rate / cfg.frame_rate))  # 1920 samples / frame
    floor = 10 ** (-50.0 / 10)                        # end_run_on silence_db
    need = max(1, int(round(3.5 * cfg.frame_rate)))   # silent_s
    tail = int(round(0.35 * cfg.sample_rate))         # tail_s
    names = ["wave"] + ["new_" + name for name, _ in backend.dec_state]

    for i, utt in enumerate(front.utterances(text, lang)):
        prompt = build_prompt(cfg, front.encode(utt, lang), voice, lang, None)
        est = len(utt) / cfg.language(lang)["chars_per_second"] * cfg.frame_rate
        cap = min(cfg.max_frames, int(est * 2.5) + 75)
        sd = (seed * 1000003 + 7919 * i) & 0x7FFFFFFF

        state = {name: np.zeros(shape, np.float32) for name, shape in backend.dec_state}
        start = 0          # decoder frame offset (carried like the state)
        pending: list = []  # generated codes not yet decoded
        held: list = []     # decoded near-silent frames after speech (end_run_on)
        out: list = []      # frames ready to go out in the next block
        voiced, run = False, 0

        def decode(codes):
            nonlocal state, start
            c = np.clip(np.asarray(codes, np.int64), 0, None).reshape(-1, cfg.num_groups)
            r = backend.decoder.run(names, {"codes": c[None], "start": np.array([start], np.int64), **state})
            state = dict(zip((name for name, _ in backend.dec_state), r[1:]))
            start += c.shape[0]
            return r[0][0]

        def online_trim(wave) -> bool:
            """Feed decoded frames; return True when end_run_on would cut."""
            nonlocal voiced, run
            frame_index = start - len(wave) // n  # first frame of this block
            for j in range(len(wave) // n):
                fr = wave[j * n:(j + 1) * n]
                if np.square(fr.astype(np.float64)).mean() > floor:
                    voiced, run = True, 0
                    out.extend(held)
                    held.clear()
                    out.append(fr)
                elif voiced:
                    run += 1
                    # end_run_on always keeps the first tail_s of silence:
                    # those frames go out at once; only silence beyond tail_s
                    # is held until speech resumes or the run-on cut.
                    if run * n <= tail:
                        out.append(fr)
                    else:
                        held.append(fr)
                    if run >= need and frame_index + j + 1 >= 0.3 * est:
                        if held:
                            out.append(np.concatenate(held)[:tail - tail // n * n])
                        held.clear()
                        return True
                else:
                    out.append(fr)
            rest = wave[(len(wave) // n) * n:]
            if rest.size:
                (held if held else out).append(rest)
            return False

        z = np.zeros(backend.kv_talker, np.float32)
        h, lg, k, v = backend._talker(prompt, None, z, z)
        seen = np.zeros(lg.shape[-1], bool)
        done = False
        for f in range(cap):
            c0 = S.sample(S.first_code(lg[0], seen, f, s, backend.eos, cfg.suppressed), sd, f, 0)
            if c0 == backend.eos:
                break
            seen[c0] = True
            codes = backend._residuals(h, c0, sd, f, s)
            pending.append(codes)
            if len(pending) == frames_per_block:
                done = online_trim(decode(pending))
                pending = []
                if out:
                    yield np.concatenate(out).astype(np.float32)
                    out.clear()
                if done:
                    break
            if f + 1 < cap:
                h, lg, k, v = backend._talker(None, np.array([codes]), k, v)
        if not done:
            if pending:
                online_trim(decode(pending))
            # end of utterance: held silence is part of the full array in
            # api.py unless end_run_on cut — emit it (it was not a run-on)
            out.extend(held)
        if out:
            yield np.concatenate(out).astype(np.float32)
