# Vendored component: Nemotron 3.5 ASR ONNX streaming engine

| | |
|---|---|
| Component | `nemotron_onnx_streaming.py` (module `nemotron_onnx_streaming`) |
| Upstream repo | https://github.com/codavidgarcia/nemotron-3.5-asr-streaming-onnx |
| Upstream file | `engine/nemotron_onnx_streaming.py` |
| Upstream commit | `fe19096c852a957af1362c8facb2957b8f606c57` |
| Vendored | 2026-12-25 (Eva Wave 1 — second STT engine) |
| Code license | Apache-2.0 — full text in `LICENSE` |
| Weights license | OpenMDW-1.1 (NVIDIA) — https://openmdw.ai/license/1-1/ ; the weights repo's `LICENSE-OpenMDW-1.1` + `NOTICE` are downloaded alongside the ONNX graphs by `stt.NemotronSttEngine.load()` (allow-listed in `versions.NEMOTRON_HF_ALLOW_PATTERNS`) |
| Weights repo | HF `codavidgarcia/nemotron-3.5-asr-streaming-0.6b-onnx` @ revision pinned in `versions.NEMOTRON_HF_REVISION` (community fp16 ONNX export of `nvidia/nemotron-3.5-asr-streaming-0.6b`) |

The vendored file is upstream verbatim apart from the attribution banner at
the top (shebang kept on line 1). Eva's usage rule — CPU-only
(`providers=["CPUExecutionProvider"]`) — is enforced by the caller
(`stt.NemotronSttEngine`), not by the vendored module.

Bump procedure: re-download the upstream file at the new commit, refresh the
banner's commit hash + sha256, update `versions.py`, re-run the hermetic
pytest suite and the real-engine proof.