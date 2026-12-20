#!/usr/bin/env python3
"""Phase 0 spike — VisionPsy2 vision path measurement (throwaway).

Proves the stage-1 worklog path before any product code (SPECS.md §6.1):
screenshot file -> downscale to <=1024 px long edge -> llama-server
(VisionPsy2) -> worklog JSON -> parse + validate -> latency stats.

Usage:
  # single image (format verification, prompt iteration)
  python3 spike.py --server http://127.0.0.1:8123 --api-key KEY \
      --image fixtures/golden/01.png

  # golden-file run (SPECS.md §13)
  python3 spike.py --server http://127.0.0.1:8123 --api-key KEY \
      --golden fixtures/golden --labels fixtures/golden.json \
      --report out/report.json

Image passing: `--image-mode base64` (default, OpenAI-style data URL) or
`--image-mode file` (file:// URL — llama.cpp specific; Appendix B asks us to
verify which format works).
"""
from __future__ import annotations

import argparse
import base64
import io
import json
import statistics
import sys
import tempfile
import time
from pathlib import Path

import requests
from PIL import Image

MAX_LONG_EDGE = 1024  # SPECS.md §6.1 stage 1
SCHEMA_KEYS = {"project", "task", "activity", "confidence", "summary"}
ACTIVITIES = {"coding", "meeting", "writing", "email", "browsing", "design", "other"}

PROMPT = """You are a worklog classifier for a desktop activity tracker. Look at the screenshot and decide what work is happening on this screen.

Return ONLY a JSON object with exactly these keys:
{
  "project": string or null,
  "task": string or null,
  "activity": "coding" | "meeting" | "writing" | "email" | "browsing" | "design" | "other",
  "confidence": number between 0.0 and 1.0,
  "summary": string
}

Rules:
- Base the answer only on what is visible in the image.
- "project": software project or product visible (inferred from UI, code, file names, window titles); null if not inferable.
- "task": the current task or topic as a short phrase; null if not inferable.
- "activity": exactly one of the seven values above.
- "summary": one short sentence in English describing what is on screen.
- If nothing work-related is visible, use "other" with project/task null and low confidence.
- Never invent content that is not visible."""


def downscale(path: Path, max_edge: int = MAX_LONG_EDGE) -> Image.Image:
    img = Image.open(path).convert("RGB")
    w, h = img.size
    scale = min(1.0, max_edge / max(w, h))
    if scale < 1.0:
        img = img.resize((round(w * scale), round(h * scale)), Image.LANCZOS)
    return img


def image_payload(img: Image.Image, image_mode: str, src_path: Path | None) -> str:
    if image_mode == "file":
        # llama.cpp-specific path; verified REJECTED (400) on b13558 — kept for
        # reproducibility of that finding. The *downscaled* image goes into a
        # temp file so the <=1024 px claim (SPECS.md §6.1) also holds here.
        tmp = tempfile.NamedTemporaryFile(suffix=".png", delete=False)
        img.save(tmp.name, format="PNG")
        tmp.close()
        return Path(tmp.name).resolve().as_uri()
    buf = io.BytesIO()
    img.save(buf, format="PNG")
    return "data:image/png;base64," + base64.b64encode(buf.getvalue()).decode()


def classify(server: str, api_key: str | None, image_source: Path,
             image_mode: str, prompt: str, model: str,
             max_tokens: int, timeout: float) -> dict:
    img = downscale(image_source)
    url = image_payload(img, image_mode, image_source)
    payload = {
        "model": model,
        "messages": [{
            "role": "user",
            "content": [
                {"type": "image_url", "image_url": {"url": url}},
                {"type": "text", "text": prompt},
            ],
        }],
        "response_format": {"type": "json_object"},
        "temperature": 0,
        "max_tokens": max_tokens,
        "stream": False,
    }
    headers = {"Authorization": f"Bearer {api_key}"} if api_key else {}
    t0 = time.perf_counter()
    resp = requests.post(f"{server}/v1/chat/completions", json=payload,
                         headers=headers, timeout=timeout)
    wall_ms = (time.perf_counter() - t0) * 1000
    resp.raise_for_status()
    data = resp.json()
    return {
        "wall_ms": wall_ms,
        "content": data["choices"][0]["message"]["content"],
        "timings": data.get("timings") or {},
        "usage": data.get("usage") or {},
        "finish_reason": data["choices"][0].get("finish_reason"),
    }


def parse_result(content: str) -> tuple[dict | None, str | None]:
    """Validate the §6.1 worklog schema. Returns (obj, error)."""
    text = content.strip()
    if text.startswith("```"):  # models sometimes wrap JSON despite instructions
        text = text.strip("`").lstrip()
        if text[:4].lower() == "json":
            text = text[4:]
    try:
        obj = json.loads(text)
    except json.JSONDecodeError as exc:
        return None, f"invalid JSON: {exc}"
    if not isinstance(obj, dict):
        return None, "top level is not a JSON object"
    missing = SCHEMA_KEYS - obj.keys()
    if missing:
        return None, f"missing keys: {sorted(missing)}"
    extra = obj.keys() - SCHEMA_KEYS
    if extra:
        return None, f"unexpected keys: {sorted(extra)}"
    if obj["activity"] not in ACTIVITIES:
        return None, f"invalid activity: {obj['activity']!r}"
    conf = obj["confidence"]
    if not isinstance(conf, (int, float)) or isinstance(conf, bool) or not 0.0 <= conf <= 1.0:
        return None, f"invalid confidence: {conf!r}"
    for key in ("project", "task", "summary"):
        if obj[key] is not None and not isinstance(obj[key], str):
            return None, f"{key} is neither string nor null"
    return obj, None


def percentile(values: list[float], pct: float) -> float:
    if not values:
        return float("nan")
    ordered = sorted(values)
    idx = min(len(ordered) - 1, max(0, round(pct / 100 * len(ordered)) - 1))
    return ordered[idx]


def run_single(args) -> int:
    result = classify(args.server, args.api_key, Path(args.image),
                      args.image_mode, args.prompt_file and Path(args.prompt_file).read_text() or PROMPT,
                      args.model, args.max_tokens, args.timeout)
    obj, error = parse_result(result["content"])
    print(f"wall: {result['wall_ms']:.0f} ms")
    print(f"timings: {json.dumps(result['timings'])}")
    print(f"finish_reason: {result['finish_reason']}")
    print(f"raw: {result['content']}")
    if error:
        print(f"SCHEMA-FAIL: {error}")
        return 1
    print(f"OK: {json.dumps(obj, ensure_ascii=False)}")
    return 0


def run_golden(args) -> int:
    prompt = Path(args.prompt_file).read_text() if args.prompt_file else PROMPT
    labels: dict = {}
    if args.labels and Path(args.labels).exists():
        labels = json.loads(Path(args.labels).read_text())
    images = sorted(p for p in Path(args.golden).glob("*.png"))
    if not images:
        print(f"no PNGs in {args.golden}", file=sys.stderr)
        return 2

    results = []
    for path in images:
        entry: dict = {"image": path.name}
        try:
            res = classify(args.server, args.api_key, path, args.image_mode,
                           prompt, args.model, args.max_tokens, args.timeout)
            obj, error = parse_result(res["content"])
            entry.update({
                "wall_ms": round(res["wall_ms"], 1),
                "prompt_ms": res["timings"].get("prompt_ms"),
                "predicted_ms": res["timings"].get("predicted_ms"),
                "prompt_n": res["timings"].get("prompt_n"),
                "predicted_n": res["timings"].get("predicted_n"),
                "parsed": obj,
                "error": error,
                "raw": None if obj else res["content"],
            })
            expected = labels.get(path.name, {}).get("activity")
            if expected:
                entry["expected_activity"] = expected
                entry["activity_match"] = obj is not None and obj["activity"] == expected
        except Exception as exc:  # keep going; a broken image must not kill the run
            entry.update({"error": f"{type(exc).__name__}: {exc}"})
        results.append(entry)
        status = "OK " if entry.get("parsed") and not entry.get("error") else "FAIL"
        print(f"[{status}] {path.name}: {entry.get('wall_ms', '?')} ms"
              + (f" -> {entry['parsed']['activity']}" if entry.get("parsed") else f" ({entry.get('error')})"),
              flush=True)

    ok = [r for r in results if r.get("parsed") and not r.get("error")]
    walls = [r["wall_ms"] for r in ok]
    labeled = [r for r in results if "activity_match" in r]
    summary = {
        "server": args.server,
        "image_mode": args.image_mode,
        "model": args.model,
        "images": len(results),
        "schema_valid": len(ok),
        "schema_success_rate": round(len(ok) / len(results), 3),
        "activity_labeled": len(labeled),
        "activity_matches": sum(1 for r in labeled if r["activity_match"]),
        "activity_match_rate": round(sum(1 for r in labeled if r["activity_match"]) / len(labeled), 3) if labeled else None,
        "wall_ms": {
            "p50": round(percentile(walls, 50), 1),
            "p95": round(percentile(walls, 95), 1),
            "min": round(min(walls), 1) if walls else None,
            "max": round(max(walls), 1) if walls else None,
            "mean": round(statistics.mean(walls), 1) if walls else None,
        },
        "results": results,
    }
    if args.report:
        out = Path(args.report)
        out.parent.mkdir(parents=True, exist_ok=True)
        out.write_text(json.dumps(summary, indent=1, ensure_ascii=False))
        print(f"\nreport: {out}")
    print(f"\nschema success: {summary['schema_valid']}/{summary['images']} "
          f"({summary['schema_success_rate']:.0%})")
    if labeled:
        print(f"activity match: {summary['activity_matches']}/{summary['activity_labeled']} "
              f"({summary['activity_match_rate']:.0%})")
    print(f"wall p50/p95: {summary['wall_ms']['p50']:.0f} / {summary['wall_ms']['p95']:.0f} ms")
    return 0 if summary["schema_success_rate"] > 0.9 else 1


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--server", default="http://127.0.0.1:8123")
    ap.add_argument("--api-key", default=None)
    ap.add_argument("--model", default="visionpsy2")
    ap.add_argument("--image-mode", choices=["base64", "file"], default="base64")
    ap.add_argument("--prompt-file", default=None)
    ap.add_argument("--max-tokens", type=int, default=512)
    ap.add_argument("--timeout", type=float, default=300)
    sub = ap.add_mutually_exclusive_group(required=True)
    sub.add_argument("--image", help="single image path")
    sub.add_argument("--golden", help="directory of golden PNGs")
    ap.add_argument("--labels", default=None, help="golden.json with expected activities")
    ap.add_argument("--report", default=None, help="write JSON report here")
    args = ap.parse_args()
    return run_single(args) if args.image else run_golden(args)


if __name__ == "__main__":
    sys.exit(main())