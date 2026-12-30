"""§6.5 STT device seam (CR 2026-12-25): auto/cuda/cpu resolution, the
cuda→cpu fallback for auto, the no-fallback rule for explicit cuda, and the
/health + /v1/models reporting. Hermetic: the NVML probe and the
faster_whisper.WhisperModel constructor are both stubbed — no model is ever
loaded on a GPU (§8: the dev box's GPU belongs to Strata). The two
real-NVML integration tests at the bottom only QUERY memory info — the probe
itself — never a model load or benchmark (review M1 verification)."""

from __future__ import annotations

import ctypes

import pytest

import deviceprobe
import stt
from stt import WhisperSttEngine


@pytest.fixture(autouse=True)
def _clean_env(monkeypatch):
    """Isolate the engine from ambient EVA_STT_* variables."""
    monkeypatch.delenv("EVA_STT_DEVICE", raising=False)
    monkeypatch.delenv("EVA_STT_COMPUTE_TYPE", raising=False)


@pytest.fixture
def probe(monkeypatch):
    """Stub deviceprobe.cuda_available; returns a setter."""
    state = {"cuda": False, "calls": 0}

    def fake_cuda_available(min_free_vram_mib=0):
        state["calls"] += 1
        return state["cuda"]

    monkeypatch.setattr(deviceprobe, "cuda_available", fake_cuda_available)
    return state


class RecordingWhisperModel:
    """Stand-in for faster_whisper.WhisperModel — records every construction."""

    instances: list[dict] = []
    fail_on: set[str] = set()  # devices whose construction raises

    def __init__(self, model_size, **kwargs):
        RecordingWhisperModel.instances.append({"model_size": model_size, **kwargs})
        device = kwargs.get("device")
        if device in self.fail_on:
            raise RuntimeError(f"simulated cuda failure on {device}")


@pytest.fixture
def whisper_model(monkeypatch):
    import faster_whisper

    RecordingWhisperModel.instances = []
    RecordingWhisperModel.fail_on = set()
    monkeypatch.setattr(faster_whisper, "WhisperModel", RecordingWhisperModel)
    return RecordingWhisperModel


# --- planning (construction time; no model involved) ------------------------------

def test_auto_without_cuda_plans_cpu(probe):
    probe["cuda"] = False
    engine = WhisperSttEngine()
    assert engine.active_device == "cpu"
    assert engine.active_compute_type == "int8"  # §8/§15 risk 6 default
    assert not engine.loaded


def test_auto_with_cuda_plans_cuda_float16(probe):
    probe["cuda"] = True
    engine = WhisperSttEngine()
    assert engine.active_device == "cuda"
    assert engine.active_compute_type == "float16"


def test_explicit_cpu_ignores_the_probe(probe):
    probe["cuda"] = True
    engine = WhisperSttEngine(device="cpu")
    assert engine.active_device == "cpu"
    assert probe["calls"] == 0  # no probe needed for an explicit device


def test_explicit_cuda_skips_the_probe(probe):
    probe["cuda"] = False
    engine = WhisperSttEngine(device="cuda")
    assert engine.active_device == "cuda"
    assert engine.active_compute_type == "float16"


def test_env_var_selects_device(probe, monkeypatch):
    probe["cuda"] = False
    monkeypatch.setenv("EVA_STT_DEVICE", "cuda")
    engine = WhisperSttEngine()
    assert engine.active_device == "cuda"


def test_env_var_compute_type_overrides_default(probe, monkeypatch):
    probe["cuda"] = False
    monkeypatch.setenv("EVA_STT_COMPUTE_TYPE", "int8_float16")
    engine = WhisperSttEngine()
    assert engine.active_compute_type == "int8_float16"


def test_invalid_device_raises_value_error(probe):
    with pytest.raises(ValueError, match="auto.*cuda.*cpu|supported"):
        WhisperSttEngine(device="metal")


def test_invalid_env_device_raises_value_error(probe, monkeypatch):
    monkeypatch.setenv("EVA_STT_DEVICE", "gpu")
    with pytest.raises(ValueError):
        WhisperSttEngine()


# --- resolution at load time -------------------------------------------------------

def test_auto_load_uses_cpu_when_probe_says_no(probe, whisper_model):
    probe["cuda"] = False
    engine = WhisperSttEngine()
    engine.load()
    assert engine.loaded
    assert engine.active_device == "cpu"
    assert engine.active_compute_type == "int8"
    assert [inst["device"] for inst in whisper_model.instances] == ["cpu"]


def test_auto_load_uses_cuda_when_probe_says_yes(probe, whisper_model):
    probe["cuda"] = True
    engine = WhisperSttEngine()
    engine.load()
    assert engine.active_device == "cuda"
    assert engine.active_compute_type == "float16"
    assert [inst["device"] for inst in whisper_model.instances] == ["cuda"]


def test_auto_cuda_load_failure_falls_back_to_cpu(probe, whisper_model):
    """auto is best-effort: a cuda load failure retries on cpu, honestly logged."""
    probe["cuda"] = True
    whisper_model.fail_on = {"cuda"}
    engine = WhisperSttEngine()
    engine.load()  # must NOT raise
    assert engine.loaded
    assert engine.active_device == "cpu"          # the fallback is what runs
    assert engine.active_compute_type == "int8"
    devices = [inst["device"] for inst in whisper_model.instances]
    assert devices == ["cuda", "cpu"]             # tried cuda, then cpu


def test_explicit_cuda_load_failure_raises_no_silent_fallback(probe, whisper_model):
    """§6.5: explicit cuda must never silently fall back to cpu."""
    whisper_model.fail_on = {"cuda", "cpu"}
    engine = WhisperSttEngine(device="cuda")
    with pytest.raises(RuntimeError, match="simulated cuda failure"):
        engine.load()
    assert not engine.loaded
    devices = [inst["device"] for inst in whisper_model.instances]
    assert devices == ["cuda"]  # exactly one attempt — no cpu retry


def test_explicit_cpu_never_touches_cuda(probe, whisper_model):
    probe["cuda"] = True  # even with a usable GPU present
    engine = WhisperSttEngine(device="cpu")
    engine.load()
    assert [inst["device"] for inst in whisper_model.instances] == ["cpu"]


# --- health / models reporting ------------------------------------------------------

def test_health_reports_active_device(client):
    r = client.get("/health")
    assert r.status_code == 200
    stt_info = r.json()["models"]["stt"]
    assert stt_info["device"] == "cpu"        # fake engine reports cpu/int8
    assert stt_info["compute_type"] == "int8"


def test_v1_models_reports_device_and_compute(client):
    r = client.get("/v1/models")
    body = r.json()["stt"]
    assert body["device"] == "cpu"
    assert body["compute_type"] == "int8"
    assert r.json()["tts"]["streaming"] is True


def test_deviceprobe_never_raises_on_missing_nvml(monkeypatch):
    """A broken/absent NVML must degrade to 'no cuda' — never crash the sidecar."""
    def boom(*args, **kwargs):
        raise OSError("no libnvidia-ml here")

    monkeypatch.setattr(deviceprobe, "_load_nvml", boom)
    assert deviceprobe.cuda_available() is False
    assert deviceprobe.free_vram_mib() == []


# --- deviceprobe NVML layout + v2→v1 fallback (review M1, 2026-12-25) ---------------

def test_nvml_memory_v2_struct_layout():
    """The v2 struct is 40 bytes: version u32 + 4×u64 — the exact layout the
    driver validates. Review M1: passing the 24-byte v1 struct to
    nvmlDeviceGetMemoryInfo_v2 made every modern driver reject the call
    (rc=13), and because the old fallback only triggered on a MISSING symbol,
    cuda_available() was always False — auto could never select cuda."""
    assert ctypes.sizeof(deviceprobe._NvmlMemoryV2) == 40
    offsets = {name: getattr(deviceprobe._NvmlMemoryV2, name).offset
               for name in ("version", "total", "reserved", "free", "used")}
    assert offsets == {"version": 0, "total": 8, "reserved": 16,
                       "free": 24, "used": 32}
    # NVML_STRUCT_VERSION(Memory, 2) = sizeof | (version << 24) = 0x02000028
    assert deviceprobe.NVML_MEMORY_STRUCT_VERSION_V2 == 40 | (2 << 24)
    assert deviceprobe.NVML_MEMORY_STRUCT_VERSION_V2 == 0x02000028
    assert ctypes.sizeof(deviceprobe._NvmlMemoryV1) == 24


class _ScriptedNvml:
    """ctypes.CDLL stand-in with scripted return codes — records which
    memory-info call actually ran, so the v2→v1 fallback is asserted without
    a GPU (hermetic)."""

    def __init__(self, *, has_v2: bool = True, v2_rc: int = 0, v1_rc: int = 0,
                 free_mib: int = 4096):
        self.v2_rc = v2_rc
        self.v1_rc = v1_rc
        self.free_mib = free_mib
        self.calls: list[str] = []
        self.v2_version_seen: int | None = None
        if has_v2:
            # Instance attribute → getattr(..., None) finds it; when absent the
            # probe must fall through to v1.
            self.nvmlDeviceGetMemoryInfo_v2 = self._memory_info_v2

    def nvmlInit_v2(self) -> int:
        self.calls.append("init")
        return 0

    def nvmlDeviceGetCount_v2(self, count_ref) -> int:
        self.calls.append("count")
        ctypes.cast(count_ref, ctypes.POINTER(ctypes.c_uint))[0] = 1
        return 0

    def nvmlDeviceGetHandleByIndex_v2(self, index, handle_ref) -> int:
        self.calls.append("handle")
        ctypes.cast(handle_ref, ctypes.POINTER(ctypes.c_void_p))[0] = 42
        return 0

    def _fill(self, mem, mib: int) -> None:
        mem.total = mib * deviceprobe._MIB
        mem.free = mib * deviceprobe._MIB
        mem.used = 0

    def _memory_info_v2(self, handle, mem_ref) -> int:
        self.calls.append("v2")
        mem = ctypes.cast(mem_ref, ctypes.POINTER(deviceprobe._NvmlMemoryV2))[0]
        self.v2_version_seen = mem.version  # the driver-visible version field
        if self.v2_rc != 0:
            return self.v2_rc
        self._fill(mem, self.free_mib)
        return 0

    def nvmlDeviceGetMemoryInfo(self, handle, mem_ref) -> int:
        self.calls.append("v1")
        mem = ctypes.cast(mem_ref, ctypes.POINTER(deviceprobe._NvmlMemoryV1))[0]
        if self.v1_rc != 0:
            return self.v1_rc
        self._fill(mem, self.free_mib)
        return 0

    def nvmlShutdown(self) -> int:
        self.calls.append("shutdown")
        return 0


def test_probe_v2_success_uses_v2_with_version_field_and_never_calls_v1(monkeypatch):
    nvml = _ScriptedNvml(has_v2=True, v2_rc=0, free_mib=4096)
    monkeypatch.setattr(deviceprobe, "_load_nvml", lambda: nvml)
    assert deviceprobe.free_vram_mib() == [4096]
    assert "v2" in nvml.calls and "v1" not in nvml.calls
    # the struct's version field must carry NVML_STRUCT_VERSION(Memory, 2)
    assert nvml.v2_version_seen == deviceprobe.NVML_MEMORY_STRUCT_VERSION_V2


def test_probe_v2_error_rc_falls_back_to_v1(monkeypatch):
    """Review M1 core: a driver that REJECTS the v2 call (error rc — not a
    missing symbol) must still reach the v1 query; otherwise auto could never
    select cuda on any modern driver."""
    nvml = _ScriptedNvml(has_v2=True, v2_rc=13, v1_rc=0, free_mib=5120)
    monkeypatch.setattr(deviceprobe, "_load_nvml", lambda: nvml)
    assert deviceprobe.free_vram_mib() == [5120]
    assert nvml.calls.index("v2") < nvml.calls.index("v1")


def test_probe_v2_symbol_missing_falls_back_to_v1(monkeypatch):
    nvml = _ScriptedNvml(has_v2=False, v1_rc=0, free_mib=2048)
    monkeypatch.setattr(deviceprobe, "_load_nvml", lambda: nvml)
    assert deviceprobe.free_vram_mib() == [2048]
    assert "v2" not in nvml.calls and "v1" in nvml.calls


def test_probe_v2_and_v1_both_error_device_is_unavailable(monkeypatch):
    nvml = _ScriptedNvml(has_v2=True, v2_rc=13, v1_rc=13)
    monkeypatch.setattr(deviceprobe, "_load_nvml", lambda: nvml)
    assert deviceprobe.free_vram_mib() == []
    assert deviceprobe.cuda_available() is False


def test_probe_cuda_gate_respects_free_vram_floor(monkeypatch):
    """usable ⟺ max free ≥ STT_MIN_CUDA_FREE_VRAM_MIB (the §8 Strata guard)."""
    floor = deviceprobe.STT_MIN_CUDA_FREE_VRAM_MIB
    nvml = _ScriptedNvml(free_mib=floor)
    monkeypatch.setattr(deviceprobe, "_load_nvml", lambda: nvml)
    assert deviceprobe.cuda_available() is True
    nvml.free_mib = floor - 1
    assert deviceprobe.cuda_available() is False


# --- real-NVML integration (review M1 verification; memory-info query ONLY) ----------

def test_real_nvml_v2_struct_roundtrip():
    """On THIS driver, nvmlDeviceGetMemoryInfo_v2 with the correct 40-byte
    struct + version field returns rc=0 (the old 24-byte v1 struct made it
    fail with rc=13). Skipped when NVML/driver/GPU is absent. No model load,
    no benchmark (§8) — a pure memory-info query."""
    nvml = deviceprobe._load_nvml()
    if nvml is None:
        pytest.skip("NVML absent")
    try:
        assert nvml.nvmlInit_v2() == 0
        try:
            count = ctypes.c_uint()
            assert nvml.nvmlDeviceGetCount_v2(ctypes.byref(count)) == 0
            if count.value == 0:
                pytest.skip("no GPU visible through NVML")
            handle = ctypes.c_void_p()
            assert nvml.nvmlDeviceGetHandleByIndex_v2(0, ctypes.byref(handle)) == 0
            memory = deviceprobe._NvmlMemoryV2()
            memory.version = deviceprobe.NVML_MEMORY_STRUCT_VERSION_V2
            assert nvml.nvmlDeviceGetMemoryInfo_v2(handle, ctypes.byref(memory)) == 0
            assert memory.free > 0
        finally:
            nvml.nvmlShutdown()
    except OSError:
        pytest.skip("NVML driver unusable")


def test_real_probe_dev_box_verdict_is_cpu_under_strata_pressure():
    """End-to-end verdict on the Eva Linux dev box (§8): Strata holds
    ~15.8/16 GB VRAM → free is below the 3 GiB floor → cuda_available()
    False → auto resolves cpu — the §8-correct outcome. Skipped when the
    probe sees no GPU at all."""
    if deviceprobe._load_nvml() is None:
        pytest.skip("NVML absent")
    frees = deviceprobe.free_vram_mib()
    if not frees:
        pytest.skip("no GPU visible through NVML")
    # Portable invariant first: the verdict always matches the floor.
    assert deviceprobe.cuda_available() == (
        max(frees) >= deviceprobe.STT_MIN_CUDA_FREE_VRAM_MIB)
    # Dev-box expectation (§8): only when Strata really fills the GPU (below the
    # floor) must the verdict be cpu; on a box with free VRAM the invariant above is enough.
    if max(frees) < deviceprobe.STT_MIN_CUDA_FREE_VRAM_MIB:
        assert deviceprobe.cuda_available() is False
