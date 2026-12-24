"""CUDA availability probe for the STT device seam (SPECS.md §6.5, CR 2026-12-25).

``auto`` device resolution needs to answer "is a GPU *usable* for faster-whisper
right now?" — dependency-light and robust:

  * NVML (the NVIDIA Management Library) is loaded via ``ctypes`` — no new
    Python dependency, no subprocess. NVML ships with every NVIDIA driver on
    both Windows (``nvml.dll``) and Linux (``libnvidia-ml.so.1``).
  * A GPU counts as usable only when there is ≥ ``min_free_vram_mib`` of FREE
    video memory on it (``versions.STT_MIN_CUDA_FREE_VRAM_MIB``). A visible GPU
    that is already full (e.g. the Strata server on the Linux dev box, §8) is
    correctly reported as unusable → cpu.
  * Anything that fails — no NVML, no driver, no GPU, a query error — returns
    ``False`` (→ cpu). The probe never raises: a broken probe must not take the
    sidecar down.

The probe is a *hint*: ``load()`` in stt.py still requires the model to actually
load on cuda, and falls back to cpu with an honest log line when it cannot.

NVML note (review M1, 2026-12-25): memory info is queried with
``nvmlDeviceGetMemoryInfo_v2`` — a 40-byte struct
``{version u32, total u64, reserved u64, free u64, used u64}`` whose ``version``
field MUST be ``NVML_STRUCT_VERSION(Memory, 2) = 40 | (2 << 24)`` before the
call. Drivers reject the v2 call both when the export is missing AND with an
error rc for malformed input, so the v1 fallback (``nvmlDeviceGetMemoryInfo``,
24-byte ``{total, free, used}`` layout) triggers on ANY v2 failure; a v1 error
marks the device unavailable.
"""

from __future__ import annotations

import ctypes
import logging
import sys

from versions import STT_MIN_CUDA_FREE_VRAM_MIB

logger = logging.getLogger(__name__)

_MIB = 1024 * 1024

#: NVML_STRUCT_VERSION(component=Memory, version=2) — the v2 struct's version
#: field: sizeof(struct) in the low 24 bits, the struct version in the high
#: bits → 40 | (2 << 24) = 0x02000028. The driver validates it and rejects the
#: call without it (rc=13, empirically on NVML 13.x / driver 5xx).
NVML_MEMORY_STRUCT_VERSION_V2 = 40 | (2 << 24)


class _NvmlMemoryV2(ctypes.Structure):
    """nvmlMemory_v2_t — 40 bytes; ``version`` MUST be set before the call."""

    _fields_ = [
        ("version", ctypes.c_uint),
        ("total", ctypes.c_ulonglong),
        ("reserved", ctypes.c_ulonglong),
        ("free", ctypes.c_ulonglong),
        ("used", ctypes.c_ulonglong),
    ]


class _NvmlMemoryV1(ctypes.Structure):
    """nvmlMemory_t (v1) — 24 bytes, no version field."""

    _fields_ = [
        ("total", ctypes.c_ulonglong),
        ("free", ctypes.c_ulonglong),
        ("used", ctypes.c_ulonglong),
    ]


def _query_free_bytes_v2(nvml: ctypes.CDLL, handle: ctypes.c_void_p) -> int | None:
    """Free bytes via nvmlDeviceGetMemoryInfo_v2, or ``None`` when v2 is unusable.

    Unusable = the export is missing OR the call returns ANY error rc (review
    M1: the fallback must not be limited to a missing symbol — a driver that
    rejects the v2 call, e.g. due to a malformed struct, must still reach v1).
    """
    symbol = getattr(nvml, "nvmlDeviceGetMemoryInfo_v2", None)
    if symbol is None:
        return None
    memory = _NvmlMemoryV2()
    memory.version = NVML_MEMORY_STRUCT_VERSION_V2
    rc = symbol(handle, ctypes.byref(memory))
    if rc != 0:
        logger.debug("nvmlDeviceGetMemoryInfo_v2 rc=%s — falling back to v1", rc)
        return None
    return memory.free


def _load_nvml() -> ctypes.CDLL | None:
    lib = "nvml.dll" if sys.platform == "win32" else "libnvidia-ml.so.1"
    try:
        return ctypes.CDLL(lib)
    except OSError:
        return None


def free_vram_mib() -> list[int]:
    """Free VRAM per GPU in MiB (empty list when NVML/driver/GPU is absent).

    Never raises — every failure path yields ``[]`` (→ caller treats it as
    "no usable GPU").
    """
    try:
        nvml = _load_nvml()
        if nvml is None:
            return []
        if nvml.nvmlInit_v2() != 0:
            return []
        try:
            count = ctypes.c_uint()
            if nvml.nvmlDeviceGetCount_v2(ctypes.byref(count)) != 0:
                return []
            frees: list[int] = []
            for index in range(count.value):
                handle = ctypes.c_void_p()
                if nvml.nvmlDeviceGetHandleByIndex_v2(index, ctypes.byref(handle)) != 0:
                    continue
                free_bytes = _query_free_bytes_v2(nvml, handle)
                if free_bytes is None:
                    # v2 missing or errored → v1 fallback; a v1 error marks the
                    # device unavailable (skip it — never guess).
                    memory = _NvmlMemoryV1()
                    rc = nvml.nvmlDeviceGetMemoryInfo(handle, ctypes.byref(memory))
                    if rc != 0:
                        logger.debug("nvmlDeviceGetMemoryInfo v1 rc=%s — device %s skipped",
                                     rc, index)
                        continue
                    free_bytes = memory.free
                frees.append(free_bytes // _MIB)
            return frees
        finally:
            nvml.nvmlShutdown()
    except Exception:  # noqa: BLE001 — a broken probe must never crash the sidecar
        logger.debug("NVML probe failed", exc_info=True)
        return []


def cuda_available(min_free_vram_mib: int = STT_MIN_CUDA_FREE_VRAM_MIB) -> bool:
    """True when a GPU is present AND has ≥ ``min_free_vram_mib`` free VRAM.

    Single-GPU assumption: the max free-VRAM across devices is used (ctranslate2
    picks one device; a failed cuda load falls back to cpu anyway, logged).
    """
    frees = free_vram_mib()
    if not frees:
        return False
    return max(frees) >= min_free_vram_mib
