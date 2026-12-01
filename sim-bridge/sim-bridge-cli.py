#!/usr/bin/env python3
"""Local file-queue CLI for talking to sim-bridge.py without requiring network permissions."""

from __future__ import annotations

import argparse
import json
import os
import secrets
import time
from pathlib import Path


def resolve_home_dir(cli_home: str | None = None) -> Path:
    raw = cli_home or os.environ.get("SIM_BRIDGE_HOME") or "~/.gemini-sim-bridge"
    return Path(raw).expanduser().resolve()


def main() -> int:
    parser = argparse.ArgumentParser(description="Submit and poll jobs on sim-bridge.py via local file queue")
    parser.add_argument("--home", default=None, help="Bridge state directory (default: $SIM_BRIDGE_HOME or ~/.gemini-sim-bridge)")
    sub = parser.add_subparsers(dest="cmd", required=True)

    sub.add_parser("health", help="Print current bridge state.json")

    p_status = sub.add_parser("status", help="Inspect a job's status and log tail")
    p_status.add_argument("job_id")
    p_status.add_argument("--tail", type=int, default=80)

    p_cancel = sub.add_parser("cancel", help="Cancel a running job")
    p_cancel.add_argument("job_id")

    p_run = sub.add_parser("run", help="Enqueue an allowlisted tool or script")
    p_run.add_argument("--cwd", default=None, help="Working directory (must be inside allowed_cwd_roots)")
    p_run.add_argument("--timeout", type=int, default=1200, help="Job timeout in seconds (10..3600)")
    p_run.add_argument("tool", help="Allowlisted tool or script name (e.g. simctl, adb, or a configured script)")
    p_run.add_argument("args", nargs=argparse.REMAINDER, help="Arguments passed to the tool (prefix with --)")

    ns = parser.parse_args()
    home_dir = resolve_home_dir(ns.home)
    state_file = home_dir / "state.json"
    inbox_dir = home_dir / "inbox"
    jobs_dir = home_dir / "jobs"

    if ns.cmd == "health":
        if not state_file.is_file():
            raise SystemExit(f"sim-bridge state file not found: {state_file}")
        print(state_file.read_text(encoding="utf-8"))
        return 0

    if ns.cmd == "status":
        meta_path = jobs_dir / f"{ns.job_id}.json"
        log_path = jobs_dir / f"{ns.job_id}.log"
        if not meta_path.is_file():
            raise SystemExit(f"job not found: {ns.job_id}")
        data = json.loads(meta_path.read_text(encoding="utf-8"))
        if log_path.is_file():
            lines = log_path.read_text(encoding="utf-8", errors="replace").splitlines()
            data["log_tail"] = "\n".join(lines[-ns.tail :] if ns.tail > 0 else lines)
        print(json.dumps(data, indent=2, ensure_ascii=False))
        return 0

    if ns.cmd == "cancel":
        inbox_dir.mkdir(parents=True, exist_ok=True)
        req_id = f"cancel-{secrets.token_hex(4)}"
        tmp = inbox_dir / f"{req_id}.tmp"
        tmp.write_text(json.dumps({"action": "cancel", "target_job_id": ns.job_id}), encoding="utf-8")
        tmp.replace(inbox_dir / f"{req_id}.json")
        print(json.dumps({"cancelled": ns.job_id}))
        return 0

    if ns.cmd == "run":
        inbox_dir.mkdir(parents=True, exist_ok=True)
        raw_args = ns.args[1:] if ns.args[:1] == ["--"] else ns.args
        job_id = f"{time.strftime('%Y%m%d-%H%M%S')}-{secrets.token_hex(4)}"
        payload = {
            "job_id": job_id,
            "action": "run",
            "tool": ns.tool,
            "args": raw_args,
            "cwd": ns.cwd,
            "timeout": ns.timeout,
        }
        tmp = inbox_dir / f"{job_id}.tmp"
        tmp.write_text(json.dumps(payload, indent=2, ensure_ascii=False), encoding="utf-8")
        tmp.replace(inbox_dir / f"{job_id}.json")
        meta_path = jobs_dir / f"{job_id}.json"
        for _ in range(15):
            if meta_path.is_file():
                print(meta_path.read_text(encoding="utf-8"))
                return 0
            time.sleep(0.2)
        print(json.dumps({"job_id": job_id, "status": "queued"}, indent=2))
        return 0

    return 1


if __name__ == "__main__":
    raise SystemExit(main())
