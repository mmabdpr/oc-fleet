#!/usr/bin/env python3
"""Measure the published native prototype inside the disposable VM runner."""

import argparse
import json
import os
import pathlib
import platform
import statistics
import subprocess
import sys
import tempfile
import time

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent))
import isolation_guard  # noqa: E402


def wait_ready(path: pathlib.Path, process: subprocess.Popen, timeout: float = 15.0) -> dict:
    deadline = time.perf_counter() + timeout
    while time.perf_counter() < deadline:
        if path.exists() and path.stat().st_size > 0:
            try:
                return json.loads(path.read_text())
            except json.JSONDecodeError:
                pass
        if process.poll() is not None:
            stderr = process.stderr.read() if process.stderr else ""
            raise RuntimeError(f"native host exited before ready (status {process.returncode}): {stderr}")
        time.sleep(0.002)
    process.kill()
    raise RuntimeError("native host did not signal ready within timeout")


def parse_cpu_time(value: str) -> float:
    parts = [float(part) for part in value.strip().split(":")]
    seconds = 0.0
    for part in parts:
        seconds = seconds * 60.0 + part
    return seconds


def sample_process(pid: int) -> dict:
    output = subprocess.check_output(
        ["ps", "-o", "rss=,%cpu=,time=", "-p", str(pid)],
        text=True,
    ).strip()
    if not output:
        raise RuntimeError(f"process {pid} is no longer available for sampling")
    parts = output.split()
    if len(parts) < 3:
        raise RuntimeError(f"unexpected ps output: {output!r}")
    return {
        "rss_kb": float(parts[0]),
        "ps_cpu_percent": float(parts[1]),
        "cpu_seconds": parse_cpu_time(" ".join(parts[2:])),
    }


def measure_startup(app: pathlib.Path, root: pathlib.Path, temp: pathlib.Path, runs: int) -> dict:
    samples = []
    for index in range(runs):
        ready = temp / f"startup-{index}.json"
        if ready.exists():
            ready.unlink()
        started = time.perf_counter()
        process = subprocess.Popen(
            [
                str(app),
                "--root", str(root),
                "--ready-file", str(ready),
                "--exit-after-ms", "1000",
            ],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.PIPE,
            text=True,
        )
        payload = wait_ready(ready, process)
        elapsed_ms = (time.perf_counter() - started) * 1000.0
        status = process.wait(timeout=15)
        if status != 0:
            raise RuntimeError(f"startup run {index} exited with status {status}")
        if payload.get("cards") != 10 or payload.get("columns") != 6:
            raise RuntimeError(f"unexpected ready payload: {payload}")
        samples.append(round(elapsed_ms, 1))
    return {
        "runs": runs,
        "samplesMs": samples,
        "medianMs": round(statistics.median(samples), 1),
        "minMs": min(samples),
        "maxMs": max(samples),
    }


def measure_scenario(
    app: pathlib.Path,
    root: pathlib.Path,
    temp: pathlib.Path,
    name: str,
    extra_args: list[str],
    settle_seconds: float = 0.7,
    sample_seconds: float = 3.0,
    sample_interval: float = 0.2,
) -> dict:
    ready = temp / f"{name}.json"
    if ready.exists():
        ready.unlink()
    started = time.perf_counter()
    process = subprocess.Popen(
        [
            str(app),
            "--root", str(root),
            "--ready-file", str(ready),
            "--exit-after-ms", "5600",
            *extra_args,
        ],
        stdout=subprocess.DEVNULL,
        stderr=subprocess.PIPE,
        text=True,
    )
    wait_ready(ready, process)
    ready_ms = (time.perf_counter() - started) * 1000.0
    time.sleep(settle_seconds)

    first = sample_process(process.pid)
    first_time = time.perf_counter()
    samples = []
    deadline = first_time + sample_seconds
    while time.perf_counter() < deadline:
        samples.append(sample_process(process.pid))
        time.sleep(sample_interval)
    last = samples[-1] if samples else sample_process(process.pid)
    last_time = time.perf_counter()

    status = process.wait(timeout=15)
    if status != 0:
        stderr = process.stderr.read() if process.stderr else ""
        raise RuntimeError(f"{name} scenario exited with status {status}: {stderr}")

    rss_mib = [sample["rss_kb"] / 1024.0 for sample in samples]
    ps_cpu = [sample["ps_cpu_percent"] for sample in samples]
    elapsed = max(last_time - first_time, 1e-6)
    cpu_seconds = max(last["cpu_seconds"] - first["cpu_seconds"], 0.0)
    return {
        "readyAtMs": round(ready_ms, 1),
        "samples": len(samples),
        "rssMedianMiB": round(statistics.median(rss_mib), 1),
        "rssPeakMiB": round(max(rss_mib), 1),
        "rssMinMiB": round(min(rss_mib), 1),
        "cpuAveragePercent": round(cpu_seconds / elapsed * 100.0, 2),
        "cpuPsMedianPercent": round(statistics.median(ps_cpu), 2),
        "cpuPsPeakPercent": round(max(ps_cpu), 2),
    }


def directory_summary(path: pathlib.Path, top: int = 8) -> dict:
    total = 0
    count = 0
    files = []
    for directory, _, names in os.walk(path):
        for name in names:
            file_path = pathlib.Path(directory) / name
            try:
                size = file_path.stat().st_size
            except OSError:
                continue
            total += size
            count += 1
            files.append((str(file_path.relative_to(path)), size))
    largest = sorted(files, key=lambda item: item[1], reverse=True)[:top]
    return {
        "totalMiB": round(total / (1024.0 * 1024.0), 1),
        "fileCount": count,
        "largestFiles": [
            {"name": name, "sizeMiB": round(size / (1024.0 * 1024.0), 2)}
            for name, size in largest
        ],
    }


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--app", required=True)
    parser.add_argument("--root", required=True)
    parser.add_argument("--publish-dir", required=True)
    parser.add_argument("--self-contained-dir", required=True)
    parser.add_argument("--output", required=True)
    parser.add_argument("--startup-runs", type=int, default=5)
    args = parser.parse_args()

    if isolation_guard.main(["--surface", "measure.py"]) != 0:
        return isolation_guard.EXIT_REFUSED

    app = pathlib.Path(args.app)
    root = pathlib.Path(args.root)
    publish_dir = pathlib.Path(args.publish_dir)
    self_contained_dir = pathlib.Path(args.self_contained_dir)

    with tempfile.TemporaryDirectory(prefix="board-prototype-samples-") as temp_name:
        temp = pathlib.Path(temp_name)
        startup = measure_startup(app, root, temp, args.startup_runs)
        idle = measure_scenario(app, root, temp, "idle", ["--refresh-ms", "3000"])
        idle["refreshMs"] = 3000
        active = measure_scenario(app, root, temp, "active", ["--refresh-ms", "1000"])
        active["refreshMs"] = 1000

    measurements = {
        "environment": {
            "platform": platform.system(),
            "machine": platform.machine(),
            "release": platform.release(),
        },
        "configuration": "Release, framework-dependent native host",
        "fixture": {"tasks": 10, "columns": 6},
        "startup": startup,
        "idle": idle,
        "activeRefresh": active,
        "footprint": {
            "frameworkDependent": directory_summary(publish_dir),
            "selfContained": directory_summary(self_contained_dir),
        },
    }

    output = pathlib.Path(args.output)
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(measurements, indent=2) + "\n")
    print(json.dumps(measurements, indent=2))
    return 0


if __name__ == "__main__":
    sys.exit(main())
