"""TTS backend selection/fallback (2026-12-30): auto|cuda|onnx, torch + VRAM
mocked — hermetic, no torch, no GPU, no models."""

from __future__ import annotations

import sys
import types

import pytest

import app as app_mod
import tts as tts_mod
from tts import LibraTtsEngine, normalize_tts_backend, select_tts_backend


def probe_ok(_=None):
    return True, "Fake GPU"


def probe_no(msg="torch is not installed"):
    return lambda: (False, msg)


@pytest.mark.parametrize("raw,expected", [
    (None, "auto"), ("", "auto"), (" CUDA ", "cuda"), ("onnx", "onnx"),
    ("auto", "auto"), ("directml", "auto"),
])
def test_normalize(raw, expected):
    assert normalize_tts_backend(raw) == expected


def test_onnx_never_probes():
    def boom():
        raise AssertionError("must not probe")
    assert select_tts_backend("onnx", torch_probe=boom)[0] == "onnx"


def test_auto_picks_cuda_with_enough_vram():
    name, why = select_tts_backend("auto", torch_probe=probe_ok, free_vram=lambda: [2700], platform="win32")
    assert name == "cuda" and "Fake GPU" in why


def test_auto_falls_back_on_low_vram():
    name, why = select_tts_backend("auto", torch_probe=probe_ok, free_vram=lambda: [1500], platform="win32")
    assert name == "onnx" and "free VRAM on GPU 0 1500" in why


def test_auto_falls_back_without_nvml_gpu():
    name, why = select_tts_backend("auto", torch_probe=probe_ok, free_vram=lambda: [], platform="win32")
    assert name == "onnx" and "NVML" in why


def test_auto_falls_back_without_torch():
    name, why = select_tts_backend("auto", torch_probe=probe_no(), free_vram=lambda: [9000], platform="win32")
    assert name == "onnx" and "torch is not installed" in why


def test_explicit_cuda_ignores_vram_floor():
    name, _ = select_tts_backend("cuda", torch_probe=probe_ok, free_vram=lambda: [100])
    assert name == "cuda"


def test_probe_exception_never_propagates():
    def boom():
        raise RuntimeError("driver exploded")
    name, why = select_tts_backend("auto", torch_probe=boom)
    assert name == "onnx" and "driver exploded" in why


def test_env_resolution(monkeypatch):
    monkeypatch.setenv("EVA_TTS_BACKEND", "onnx")
    assert app_mod.resolve_tts_backend_setting() == "onnx"
    assert app_mod.resolve_tts_backend_setting("cuda") == "cuda"
    monkeypatch.setenv("EVA_TTS_BACKEND", "bogus")
    assert app_mod.resolve_tts_backend_setting() == "auto"
    monkeypatch.delenv("EVA_TTS_BACKEND")
    assert app_mod.resolve_tts_backend_setting() == "auto"


class _FakeLibra:
    """Stands in for libra_tts.LibraTTS."""
    calls: list = []
    fail_cuda = False
    voices = ["nina"]

    def __init__(self, **kw):
        type(self).calls.append(kw)
        if kw.get("backend") == "cuda" and type(self).fail_cuda:
            raise RuntimeError("CUDA out of memory")
        self.backend_name = kw.get("backend")
        self.backend = types.SimpleNamespace(device="cuda", dtype="torch.bfloat16")


@pytest.fixture
def fake_libra(monkeypatch):
    _FakeLibra.calls, _FakeLibra.fail_cuda = [], False
    mod = types.ModuleType("libra_tts")
    mod.LibraTTS = _FakeLibra
    monkeypatch.setitem(sys.modules, "libra_tts", mod)
    monkeypatch.setattr(tts_mod, "_compile_flag", lambda: False)
    return _FakeLibra


def test_engine_loads_cuda_and_reports(fake_libra, monkeypatch):
    import libra_stream
    monkeypatch.setattr(libra_stream, "warm_up_cuda", lambda tts: None)
    eng = LibraTtsEngine(threads=4, backend="auto",
                         selector=lambda r: ("cuda", "auto: Fake GPU"))
    eng.load()
    assert fake_libra.calls == [{"backend": "cuda", "compile": False}]
    assert (eng.active_backend, eng.active_dtype) == ("cuda", "bfloat16")
    assert eng.requested_backend == "auto"
    eng.release()
    assert eng.active_backend is None and not eng.loaded


def test_engine_cuda_load_failure_falls_back_to_onnx(fake_libra):
    fake_libra.fail_cuda = True
    eng = LibraTtsEngine(threads=4, selector=lambda r: ("cuda", "x"))
    eng.load()  # must not raise
    assert fake_libra.calls[-1] == {"backend": "onnx", "threads": 4}
    assert eng.active_backend == "onnx" and eng.active_device == "cpu"
    assert "out of memory" in eng.backend_reason


def test_engine_onnx_keeps_threads(fake_libra):
    eng = LibraTtsEngine(threads=6, backend="onnx")
    eng.load()
    assert fake_libra.calls == [{"backend": "onnx", "threads": 6}]


def test_health_and_models_expose_backend(client):
    h = client.get("/health").json()["models"]["tts"]
    assert {"backend", "device", "requested_backend"} <= h.keys()
    m = client.get("/v1/models").json()["tts"]
    assert {"backend", "device", "requested_backend"} <= m.keys()


# --- review fixes (2026-12-30) --------------------------------------------------

def test_auto_is_windows_only_but_explicit_cuda_is_not():
    def boom():
        raise AssertionError("auto on linux must not even probe")
    name, why = select_tts_backend("auto", torch_probe=boom, platform="linux")
    assert name == "onnx" and "Windows only" in why
    assert select_tts_backend("cuda", torch_probe=probe_ok, platform="linux")[0] == "cuda"


def test_vram_floor_uses_gpu0_not_max():
    # GPU 0 (what torch loads on) is full, GPU 1 is empty -> must NOT pick cuda
    name, _ = select_tts_backend("auto", torch_probe=probe_ok,
                                 free_vram=lambda: [500, 8000], platform="win32")
    assert name == "onnx"


def test_explicit_cuda_without_torch_falls_back_with_reason():
    name, why = select_tts_backend("cuda", torch_probe=probe_no("torch is not installed"))
    assert name == "onnx" and "torch is not installed" in why


def test_warmup_failure_falls_back_to_onnx(fake_libra, monkeypatch):
    import libra_stream

    def bad(_tts):
        raise RuntimeError("CUDA out of memory (graph capture)")
    monkeypatch.setattr(libra_stream, "warm_up_cuda", bad)
    eng = LibraTtsEngine(threads=2, selector=lambda r: ("cuda", "x"))
    eng.load()
    assert eng.active_backend == "onnx" and "warm-up failed" in eng.backend_reason
    assert fake_libra.calls[-1] == {"backend": "onnx", "threads": 2}


def test_internals_guard_detects_drift():
    import libra_stream
    be = types.SimpleNamespace(device="cuda")  # nearly everything missing
    with pytest.raises(RuntimeError, match="internals changed"):
        libra_stream.check_cuda_internals(be)


class _CudaEngine:
    """Engine pre-loaded as 'cuda' with a model whose synthesize fails."""

    @staticmethod
    def make(fake_libra, monkeypatch, fail_exc):
        import libra_stream
        monkeypatch.setattr(libra_stream, "warm_up_cuda", lambda tts: None)
        eng = LibraTtsEngine(threads=3, selector=lambda r: ("cuda", "x"))
        eng.load()
        assert eng.active_backend == "cuda"

        def boom(*a, **k):
            raise fail_exc
        eng._tts.synthesize = boom
        return eng


def test_synthesize_runtime_cuda_failure_downgrades_and_retries(fake_libra, monkeypatch):
    import numpy as np
    eng = _CudaEngine.make(fake_libra, monkeypatch, RuntimeError("CUDA out of memory"))
    # onnx fallback model's synthesize
    _FakeLibra.synthesize = lambda self, text, voice=None, lang=None: np.ones(240, np.float32)
    audio = eng.synthesize("hi", "nina", "en", None)
    assert audio.size == 240
    assert eng.active_backend == "onnx"
    assert "downgraded to onnx" in eng.backend_reason and "out of memory" in eng.backend_reason
    # one-way: a later reload (e.g. after release) stays on onnx
    eng.release()
    eng.load()
    assert eng.active_backend == "onnx"


def test_non_cuda_errors_are_not_swallowed(fake_libra, monkeypatch):
    eng = _CudaEngine.make(fake_libra, monkeypatch, ValueError("bad voice"))
    with pytest.raises(ValueError):
        eng.synthesize("hi", "nina", "en", None)
    assert eng.active_backend == "cuda"


def _patch_stream(monkeypatch, plans):
    """plans: list of per-call lists of items (np arrays or Exceptions)."""
    import libra_stream
    import numpy as np
    calls = iter(plans)

    def fake(tts, text, voice, lang, **kw):
        for item in next(calls):
            if isinstance(item, Exception):
                raise item
            yield item
    monkeypatch.setattr(libra_stream, "stream_utterance", fake)


def test_stream_failure_before_first_block_downgrades_and_retries(fake_libra, monkeypatch):
    import numpy as np
    eng = _CudaEngine.make(fake_libra, monkeypatch, RuntimeError("x"))
    blk = np.zeros(10, np.float32)
    _patch_stream(monkeypatch, [[RuntimeError("CUDA out of memory")], [blk, blk]])
    out = list(eng.stream("hi", "nina", "en", None))
    assert len(out) == 2 and eng.active_backend == "onnx"
    assert not eng._lock.locked()


def test_stream_failure_mid_stream_aborts_and_marks_downgrade(fake_libra, monkeypatch):
    import numpy as np
    eng = _CudaEngine.make(fake_libra, monkeypatch, RuntimeError("x"))
    blk = np.zeros(10, np.float32)
    _patch_stream(monkeypatch, [[blk, RuntimeError("CUDA error: illegal access")], [blk]])
    got = []
    with pytest.raises(RuntimeError):
        for b in eng.stream("hi", "nina", "en", None):
            got.append(b)
    assert len(got) == 1 and eng.active_backend == "cuda"   # honest abort, audio already left
    assert eng._pending_downgrade
    assert not eng._lock.locked()
    # next call downgrades first, then streams
    assert len(list(eng.stream("hi", "nina", "en", None))) == 1
    assert eng.active_backend == "onnx"


def test_health_and_models_do_not_import_torch():
    import subprocess
    code = (
        "import sys; sys.path.insert(0, '.');"
        "from fastapi.testclient import TestClient;"
        "from app import create_app; from stt import FakeSttEngine; from tts import FakeTtsEngine;"
        "c = TestClient(create_app(stt=FakeSttEngine(), tts=FakeTtsEngine()));"
        "assert c.get('/health').status_code == 200; assert c.get('/v1/models').status_code == 200;"
        "print('TORCH' if 'torch' in sys.modules else 'CLEAN')"
    )
    root = __import__("pathlib").Path(__file__).resolve().parents[1]
    out = subprocess.run([sys.executable, "-c", code], cwd=root, capture_output=True, text=True, timeout=120)
    assert out.stdout.strip().endswith("CLEAN"), out.stdout + out.stderr
