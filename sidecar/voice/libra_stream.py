"""Frame-level streaming for Libra-TTS (ONNX/CPU and PyTorch/CUDA) — CR 2026-12-25.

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
      tail_s 0.35) — mirrored online in `_OnlineTrim`.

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

CUDA backend (torch_backend.TorchBackend, 2026-12-30): `generate()` there runs
a whole (batched) utterance, so streaming re-drives its pieces for ONE
utterance: `_frame_state(1, S, s)` (CUDA-graph frame step), the n=1 prefill
copied from `generate()`, one graph replay per frame (codes read back each
frame — same sync as generate), and the codec's `_decode_step` with carried
stream state per 4-frame block (chunk-invariant by construction, so 4 frames ==
its native 48-frame chunks). The trim/yield logic is shared with the ONNX path.
torch work runs in short `torch.inference_mode()` scopes per call — never
across a `yield`, because next() runs on changing threadpool threads. Pinned
internals used: TorchBackend .talker/.device/.dtype/.text_embed/.codec_emb/
._frame_state/._step/.decoder (CodecDecoder .params/.c/.initial_state()/
.aux(start, n)), torch_backend._decode_step and ._rms.
"""

from __future__ import annotations

import logging
from typing import Iterator

import numpy as np

from versions import LIBRA_TTS_VERSION

logger = logging.getLogger(__name__)

_pin_checked = False


def _check_pin() -> None:
    """Log (once) the installed libra-tts next to the internals we rely on; warn
    when it is not the pinned release - these private APIs are only verified
    against versions.LIBRA_TTS_COMMIT."""
    global _pin_checked
    if _pin_checked:
        return
    _pin_checked = True
    try:
        from importlib.metadata import version
        installed = version("libra-tts")
    except Exception:  # noqa: BLE001
        installed = "unknown"
    if installed == LIBRA_TTS_VERSION:
        logger.info("libra_stream: libra-tts %s (pinned) - private internals verified", installed)
    else:
        logger.warning("libra_stream: libra-tts %s != pinned %s - private internals "
                       "(torch_backend/onnx_backend) are NOT verified", installed, LIBRA_TTS_VERSION)


_CUDA_BACKEND_ATTRS = ("talker", "device", "dtype", "text_embed", "codec_emb",
                       "_frame_state", "_step", "decoder")
_CUDA_DECODER_ATTRS = ("params", "c", "initial_state", "aux")


def check_cuda_internals(be) -> None:
    """Raise RuntimeError when the TorchBackend lacks what the CUDA streaming
    path drives (private API drift), so callers fall back instead of dying
    with an AttributeError mid-utterance."""
    missing = [a for a in _CUDA_BACKEND_ATTRS if not hasattr(be, a)]
    missing += [f"decoder.{a}" for a in _CUDA_DECODER_ATTRS
                if not hasattr(getattr(be, "decoder", None), a)]
    try:
        from libra_tts import torch_backend as tb
        missing += [f"torch_backend.{a}" for a in ("_decode_step", "_rms")
                    if not callable(getattr(tb, a, None))]
    except ImportError as exc:
        missing.append(f"torch_backend ({exc})")
    if missing:
        raise RuntimeError("libra_tts TorchBackend internals changed, missing: " + ", ".join(missing))


def warm_up_cuda(tts) -> None:
    """Load-time self-test of the CUDA streaming path: guard + one real block of
    "Hi" (creates the frame state / KV cache / CUDA graph, decodes one block)."""
    _check_pin()
    check_cuda_internals(tts.backend)
    gen = stream_utterance(tts, "Hi", None, "en")
    try:
        if next(gen, None) is None:
            raise RuntimeError("CUDA warm-up produced no audio")
    finally:
        gen.close()


class _OnlineTrim:
    """Online variant of api.end_run_on() (see module docs)."""

    def __init__(self, cfg, est: float) -> None:
        self.n = int(round(cfg.sample_rate / cfg.frame_rate))  # 1920 samples / frame
        self.floor = 10 ** (-50.0 / 10)                        # silence_db
        self.need = max(1, int(round(3.5 * cfg.frame_rate)))   # silent_s
        self.tail = int(round(0.35 * cfg.sample_rate))         # tail_s
        self.est = est
        self.held: list = []   # decoded near-silent frames after speech
        self.out: list = []    # frames ready to go out in the next block
        self.voiced, self.run = False, 0

    def feed(self, wave, start: int) -> bool:
        """Feed decoded audio; `start` = frames decoded so far (incl. this
        block). Return True when end_run_on would cut."""
        n, out, held = self.n, self.out, self.held
        frame_index = start - len(wave) // n  # first frame of this block
        for j in range(len(wave) // n):
            fr = wave[j * n:(j + 1) * n]
            if np.square(fr.astype(np.float64)).mean() > self.floor:
                self.voiced, self.run = True, 0
                out.extend(held)
                held.clear()
                out.append(fr)
            elif self.voiced:
                self.run += 1
                # end_run_on always keeps the first tail_s of silence: those
                # frames go out at once; only silence beyond tail_s is held
                # until speech resumes or the run-on cut.
                if self.run * n <= self.tail:
                    out.append(fr)
                else:
                    held.append(fr)
                if self.run >= self.need and frame_index + j + 1 >= 0.3 * self.est:
                    if held:
                        out.append(np.concatenate(held)[:self.tail - self.tail // n * n])
                    held.clear()
                    return True
            else:
                out.append(fr)
        rest = wave[(len(wave) // n) * n:]
        if rest.size:
            (held if held else out).append(rest)
        return False

    def take(self):
        if not self.out:
            return None
        block = np.concatenate(self.out).astype(np.float32)
        self.out.clear()
        return block


def stream_utterance(tts, text: str, voice: str | None, lang: str,
                     frames_per_block: int = 4, seed: int = 0) -> Iterator[np.ndarray]:
    """Yield float32 24 kHz blocks of ~frames_per_block frames for `text`."""
    backend_name = getattr(tts, "backend_name", "onnx")
    if backend_name not in ("onnx", "cuda"):
        raise RuntimeError("libra_stream supports the onnx and cuda backends only")
    from libra_tts import sampling as S
    from libra_tts.prompt import build_prompt

    _check_pin()
    if backend_name == "cuda":
        check_cuda_internals(tts.backend)
    frames_per_block = max(4, int(frames_per_block))  # CR: blocks ≥ 320 ms
    cfg, front, backend = tts.cfg, tts.front, tts.backend
    voice = voice or cfg.default_voice
    s = cfg.sampling

    for i, utt in enumerate(front.utterances(text, lang)):
        prompt = build_prompt(cfg, front.encode(utt, lang), voice, lang, None)
        est = len(utt) / cfg.language(lang)["chars_per_second"] * cfg.frame_rate
        cap = min(cfg.max_frames, int(est * 2.5) + 75)
        sd = (seed * 1000003 + 7919 * i) & 0x7FFFFFFF
        trim = _OnlineTrim(cfg, est)
        if backend_name == "cuda":
            frames = _cuda_frames(backend, prompt, sd, cap, s)
            decoder = _CudaBlockDecoder(backend)
        else:
            frames = _onnx_frames(backend, prompt, sd, cap, s, cfg, S)
            decoder = _OnnxBlockDecoder(backend, cfg)

        pending: list = []  # generated codes not yet decoded
        done = False
        for codes in frames:
            pending.append(codes)
            if len(pending) == frames_per_block:
                done = trim.feed(decoder.decode(pending), decoder.start)
                pending = []
                block = trim.take()
                if block is not None:
                    yield block
                if done:
                    break
        if not done:
            if pending:
                trim.feed(decoder.decode(pending), decoder.start)
            # end of utterance: held silence is part of the full array in
            # api.py unless end_run_on cut — emit it (it was not a run-on)
            trim.out.extend(trim.held)
        block = trim.take()
        if block is not None:
            yield block


# --- ONNX ----------------------------------------------------------------------

def _onnx_frames(backend, prompt, sd, cap, s, cfg, S) -> Iterator[np.ndarray]:
    """Per-frame codes; copied 1:1 from the pinned OnnxBackend.generate() loop."""
    z = np.zeros(backend.kv_talker, np.float32)
    h, lg, k, v = backend._talker(prompt, None, z, z)
    seen = np.zeros(lg.shape[-1], bool)
    for f in range(cap):
        c0 = S.sample(S.first_code(lg[0], seen, f, s, backend.eos, cfg.suppressed), sd, f, 0)
        if c0 == backend.eos:
            break
        seen[c0] = True
        codes = backend._residuals(h, c0, sd, f, s)
        yield codes
        if f + 1 < cap:
            h, lg, k, v = backend._talker(None, np.array([codes]), k, v)


class _OnnxBlockDecoder:
    def __init__(self, backend, cfg) -> None:
        self.backend, self.cfg = backend, cfg
        self.names = ["wave"] + ["new_" + name for name, _ in backend.dec_state]
        self.state = {name: np.zeros(shape, np.float32) for name, shape in backend.dec_state}
        self.start = 0  # decoder frame offset (carried like the state)

    def decode(self, codes):
        c = np.clip(np.asarray(codes, np.int64), 0, None).reshape(-1, self.cfg.num_groups)
        r = self.backend.decoder.run(self.names, {"codes": c[None],
                                                  "start": np.array([self.start], np.int64), **self.state})
        self.state = dict(zip((name for name, _ in self.backend.dec_state), r[1:]))
        self.start += c.shape[0]
        return r[0][0]


# --- CUDA (PyTorch) ------------------------------------------------------------

def _cuda_frames(be, prompt, sd, cap, s) -> Iterator[np.ndarray]:
    """Per-frame codes for ONE utterance on the TorchBackend (n=1 copy of
    TorchBackend.generate(): prefill, then one CUDA-graph replay per frame)."""
    import torch

    from libra_tts.torch_backend import _rms

    P = len(prompt)
    S = int(((P + cap + 1 + 255) // 256) * 256)  # coarse sizes: same graph reuse as generate()

    @torch.inference_mode()
    def prefill():
        T, dev, dt = be.talker, be.device, be.dtype
        st = be._frame_state(1, S, s)
        t = lambda a: torch.from_numpy(np.asarray(a)).to(dev)  # noqa: E731
        ti, tm = np.asarray(prompt.text_ids, np.int64)[None], np.asarray(prompt.text_mask, bool)[None]
        ci, cm = np.asarray(prompt.codec_ids, np.int64)[None], np.asarray(prompt.codec_mask, bool)[None]
        x = be.text_embed(t(ti)) * t(tm)[..., None].to(dt) + be.codec_emb(t(ci)) * t(cm)[..., None].to(dt)
        mask = torch.tril(torch.ones(P, P, dtype=torch.bool, device=dev))[None, None] | \
            torch.eye(P, dtype=torch.bool, device=dev)

        def kv_pre(i, k, v):
            st.K[i][:, :, :P] = k
            st.V[i][:, :, :P] = v
            return k, v

        cs = T.rope(torch.arange(P, device=dev)[None])
        for i in range(len(T.layers)):
            x = T.layer(i, x, cs, kv_pre, mask)
        st.h.copy_(_rms(x, T.norm, T.eps)[:, P - 1])
        st.seen.zero_()
        st.seed.fill_(sd & 0xFFFFFFFF)
        return st

    @torch.inference_mode()
    def step(st, frame):
        st.frame.fill_(frame)
        st.pos.fill_(P + frame)
        if st.graph is not None:
            st.graph.replay()
        else:
            be._step(st, s)
        return st.codes[0].cpu().numpy().astype(np.int16), bool(st.eos[0].item())

    st = prefill()
    for frame in range(cap):
        codes, eos = step(st, frame)
        if eos:
            break
        yield codes


class _CudaBlockDecoder:
    def __init__(self, be) -> None:
        import torch

        self.dec = be.decoder
        with torch.inference_mode():
            self.state = self.dec.initial_state()
        self.start = 0

    def decode(self, codes):
        import torch

        from libra_tts.torch_backend import _decode_step

        dec = self.dec
        with torch.inference_mode():
            c = torch.from_numpy(np.clip(np.asarray(codes, np.int64), 0, None)).to(dec.device)
            # Process-global flag, toggled per block exactly like CodecDecoder.decode
            # does per call: safe because decoding only runs under the engine
            # lock (single synthesis at a time) and is restored in `finally`.
            tf32 = torch.backends.cudnn.allow_tf32
            torch.backends.cudnn.allow_tf32 = False  # exact fp32 in the codec head
            try:
                y, self.state = _decode_step(dec.params, self.state, c[None],
                                             *dec.aux(self.start, c.shape[0]), dec.c)
            finally:
                torch.backends.cudnn.allow_tf32 = tf32
            self.start += c.shape[0]
            return y[0].float().cpu().numpy()
