#!/usr/bin/env python3
"""Host-side bridge for running iOS Simulator & Android Emulator commands outside macOS sandbox-exec.

Start or restart cleanly in background from a normal macOS terminal:
    python3 sim-bridge.py --daemon

Configuration (optional):
    ~/.gemini-sim-bridge/config.json  (or override base dir via SIM_BRIDGE_HOME / --home)
"""

from __future__ import annotations

import argparse
import errno
import json
import os
import secrets
import shutil
import signal
import subprocess
import sys
import threading
import time
import urllib.parse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any


def ensure_valid_stdio() -> None:
    """Ensure fd 0/1/2 are valid open descriptors when started in background."""
    for fd, flags in ((0, os.O_RDONLY), (1, os.O_WRONLY), (2, os.O_WRONLY)):
        try:
            os.fstat(fd)
        except OSError:
            devnull_fd = os.open(os.devnull, flags)
            if devnull_fd != fd:
                os.dup2(devnull_fd, fd)
                os.close(devnull_fd)


ensure_valid_stdio()

SCRIPT_PATH = Path(__file__).resolve()
INITIAL_MTIME = SCRIPT_PATH.stat().st_mtime
VERSION = "1.0"

JOBS_LOCK = threading.Lock()
JOBS: dict[str, dict[str, Any]] = {}
JOB_PROCS: dict[str, subprocess.Popen[bytes]] = {}
AUTH_TOKEN = ""


def resolve_home_dir(cli_home: str | None = None) -> Path:
    raw = cli_home or os.environ.get("SIM_BRIDGE_HOME") or "~/.gemini-sim-bridge"
    return Path(raw).expanduser().resolve()


def detect_adb() -> str | None:
    found = shutil.which("adb")
    if found:
        return found
    for env_key in ("ANDROID_HOME", "ANDROID_SDK_ROOT"):
        sdk = os.environ.get(env_key)
        if sdk:
            cand = Path(sdk).expanduser() / "platform-tools" / "adb"
            if cand.is_file():
                return str(cand)
    default_mac = Path.home() / "Library" / "Android" / "sdk" / "platform-tools" / "adb"
    if default_mac.is_file():
        return str(default_mac)
    return None


def load_config(home_dir: Path) -> dict[str, Any]:
    cfg_path = home_dir / "config.json"
    user_cfg: dict[str, Any] = {}
    if cfg_path.is_file():
        user_cfg = json.loads(cfg_path.read_text(encoding="utf-8"))

    allowed_cwd_roots = [
        Path(p).expanduser().resolve()
        for p in user_cfg.get("allowed_cwd_roots", [str(Path.home())])
    ]
    scripts_dir_raw = user_cfg.get("allowed_scripts_dir")
    scripts_dir = Path(scripts_dir_raw).expanduser().resolve() if scripts_dir_raw else None
    allowed_scripts = set(user_cfg.get("allowed_scripts", []))

    default_binaries: dict[str, list[str]] = {
        "simctl": ["/usr/bin/xcrun", "simctl"],
    }
    adb_path = detect_adb()
    if adb_path:
        default_binaries["adb"] = [adb_path]

    custom_binaries = user_cfg.get("allowed_binaries", {})
    if isinstance(custom_binaries, dict):
        for name, cmd in custom_binaries.items():
            if isinstance(name, str) and isinstance(cmd, list) and all(isinstance(x, str) for x in cmd) and cmd:
                default_binaries[name] = [str(Path(cmd[0]).expanduser()) if cmd[0].startswith("~") else cmd[0], *cmd[1:]]

    return {
        "port": int(user_cfg.get("port", 18765)),
        "allowed_cwd_roots": allowed_cwd_roots,
        "allowed_scripts_dir": scripts_dir,
        "allowed_scripts": allowed_scripts,
        "allowed_binaries": default_binaries,
        "env": user_cfg.get("env", {}),
        "extra_path": [str(Path(p).expanduser()) for p in user_cfg.get("extra_path", [])],
        "allowed_env_keys": set(
            user_cfg.get(
                "allowed_env_keys",
                [
                    "ANDROID_SERIAL",
                    "ANDROID_HOME",
                    "ANDROID_SDK_ROOT",
                    "DEVELOPER_DIR",
                    "JAVA_HOME",
                ],
            )
        ),
    }


def persist_job(jobs_dir: Path, job: dict[str, Any]) -> None:
    meta_path = jobs_dir / f"{job['job_id']}.json"
    tmp_path = meta_path.with_suffix(".json.tmp")
    tmp_path.write_text(json.dumps(job, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    tmp_path.replace(meta_path)


def unlink_own_state(state_file: Path) -> None:
    try:
        if state_file.is_file():
            data = json.loads(state_file.read_text(encoding="utf-8"))
            if data.get("pid") == os.getpid():
                state_file.unlink(missing_ok=True)
    except Exception:
        pass


def build_env(cfg: dict[str, Any], extra_env: dict[str, str] | None = None) -> dict[str, str]:
    env = os.environ.copy()
    for k, v in cfg.get("env", {}).items():
        if isinstance(k, str) and isinstance(v, str):
            env[k] = str(Path(v).expanduser()) if v.startswith("~") else v

    extra_path = list(cfg.get("extra_path", []))
    for candidate in ("/opt/homebrew/bin", "/usr/local/bin"):
        if candidate not in extra_path and Path(candidate).is_dir():
            extra_path.append(candidate)
    current_path = env.get("PATH", "/usr/bin:/bin:/usr/sbin:/sbin")
    env["PATH"] = ":".join(extra_path + [current_path])

    if extra_env:
        allowed_keys = cfg["allowed_env_keys"]
        for k, v in extra_env.items():
            if k in allowed_keys and isinstance(v, str):
                env[k] = v
    return env


def validate_cwd(cfg: dict[str, Any], cwd_str: str | None) -> Path:
    roots: list[Path] = cfg["allowed_cwd_roots"]
    default_cwd = roots[0] if roots else Path.home()
    cwd = Path(cwd_str).expanduser().resolve() if cwd_str else default_cwd
    if not cwd.is_dir():
        raise ValueError(f"cwd does not exist: {cwd}")
    if not any(cwd == root or root in cwd.parents for root in roots):
        raise ValueError(f"cwd not in allowed_cwd_roots: {cwd}")
    return cwd


def resolve_nested_command(cfg: dict[str, Any], tokens: list[str]) -> list[str]:
    if not tokens:
        return []
    head, rest = tokens[0], tokens[1:]
    scripts_dir: Path | None = cfg["allowed_scripts_dir"]
    if scripts_dir and head in cfg["allowed_scripts"]:
        return [sys.executable, str((scripts_dir / head).resolve()), *rest]
    if head in cfg["allowed_binaries"]:
        return [*cfg["allowed_binaries"][head], *rest]
    return tokens


def build_command(cfg: dict[str, Any], tool: str, args: list[str]) -> list[str]:
    if not isinstance(args, list) or not all(isinstance(a, str) for a in args):
        raise ValueError("args must be a list of strings")

    expanded_args = list(args)
    if "--" in expanded_args:
        sep_idx = expanded_args.index("--")
        expanded_args = expanded_args[: sep_idx + 1] + resolve_nested_command(cfg, expanded_args[sep_idx + 1 :])

    scripts_dir: Path | None = cfg["allowed_scripts_dir"]
    if scripts_dir and tool in cfg["allowed_scripts"]:
        script_path = (scripts_dir / tool).resolve()
        if not script_path.is_file() or (scripts_dir not in script_path.parents and script_path != scripts_dir):
            raise ValueError(f"script not found or outside allowed_scripts_dir: {tool}")
        return [sys.executable, str(script_path), *expanded_args]

    if tool in cfg["allowed_binaries"]:
        base_cmd = cfg["allowed_binaries"][tool]
        if not Path(base_cmd[0]).is_file():
            raise ValueError(f"binary not found: {base_cmd[0]}")
        return [*base_cmd, *expanded_args]

    raise ValueError(f"tool not in allowlist: {tool}")


def read_tail_lines(path: Path, max_lines: int) -> str:
    if not path.is_file():
        return ""
    try:
        text = path.read_text(encoding="utf-8", errors="replace")
    except OSError:
        return ""
    lines = text.splitlines()
    if max_lines > 0 and len(lines) > max_lines:
        return "\n".join(lines[-max_lines:])
    return text


def run_job_worker(
    jobs_dir: Path,
    job_id: str,
    cmd: list[str],
    cwd: Path,
    env: dict[str, str],
    timeout: int,
) -> None:
    log_path = jobs_dir / f"{job_id}.log"
    with log_path.open("wb") as log_file:
        try:
            proc = subprocess.Popen(
                cmd,
                cwd=str(cwd),
                env=env,
                stdin=subprocess.DEVNULL,
                stdout=log_file,
                stderr=subprocess.STDOUT,
                start_new_session=True,
            )
        except Exception as exc:
            with JOBS_LOCK:
                job = JOBS[job_id]
                job["status"] = "failed"
                job["error"] = str(exc)
                job["ended_at"] = time.time()
                persist_job(jobs_dir, dict(job))
            return

        with JOBS_LOCK:
            JOB_PROCS[job_id] = proc
            JOBS[job_id]["pid"] = proc.pid
            persist_job(jobs_dir, dict(JOBS[job_id]))

        timed_out = False
        try:
            exit_code = proc.wait(timeout=timeout)
        except subprocess.TimeoutExpired:
            timed_out = True
            try:
                os.killpg(proc.pid, signal.SIGTERM)
                exit_code = proc.wait(timeout=5)
            except Exception:
                try:
                    os.killpg(proc.pid, signal.SIGKILL)
                except Exception:
                    pass
                exit_code = -9

        with JOBS_LOCK:
            JOB_PROCS.pop(job_id, None)
            job = JOBS[job_id]
            job["exit_code"] = exit_code
            job["ended_at"] = time.time()
            if job.get("status") == "cancelled":
                pass
            elif timed_out:
                job["status"] = "timeout"
            elif exit_code == 0:
                job["status"] = "succeeded"
            else:
                job["status"] = "failed"
            persist_job(jobs_dir, dict(job))


def enqueue_job(
    cfg: dict[str, Any],
    jobs_dir: Path,
    body: dict[str, Any],
    forced_job_id: str | None = None,
) -> dict[str, Any]:
    tool = body["tool"]
    args = body.get("args", [])
    cwd = validate_cwd(cfg, body.get("cwd"))
    timeout = max(10, min(int(body.get("timeout", 1200)), 3600))
    extra_env = body.get("env")
    cmd = build_command(cfg, tool, args)

    job_id = forced_job_id or f"{time.strftime('%Y%m%d-%H%M%S')}-{secrets.token_hex(4)}"
    log_path = jobs_dir / f"{job_id}.log"
    job = {
        "job_id": job_id,
        "tool": tool,
        "args": args,
        "cmd": cmd,
        "cwd": str(cwd),
        "status": "running",
        "pid": None,
        "exit_code": None,
        "started_at": time.time(),
        "ended_at": None,
        "log_path": str(log_path),
    }
    with JOBS_LOCK:
        JOBS[job_id] = job
        persist_job(jobs_dir, dict(job))

    env = build_env(cfg, extra_env if isinstance(extra_env, dict) else None)
    thread = threading.Thread(
        target=run_job_worker,
        args=(jobs_dir, job_id, cmd, cwd, env, timeout),
        daemon=True,
    )
    thread.start()
    return job


def inbox_watcher_loop(
    server: ThreadingHTTPServer,
    home_dir: Path,
    inbox_dir: Path,
    jobs_dir: Path,
    port: int,
) -> None:
    while True:
        try:
            for req_file in sorted(inbox_dir.glob("*.json")):
                try:
                    raw = json.loads(req_file.read_text(encoding="utf-8"))
                except Exception as exc:
                    err_id = req_file.stem
                    persist_job(jobs_dir, {"job_id": err_id, "status": "failed", "error": f"invalid json: {exc}"})
                    req_file.unlink(missing_ok=True)
                    continue

                req_id = raw.get("job_id") or req_file.stem
                req_file.unlink(missing_ok=True)

                action = raw.get("action", "run")
                if action == "cancel":
                    target_id = raw.get("target_job_id", "")
                    with JOBS_LOCK:
                        proc = JOB_PROCS.get(target_id)
                        if target_id in JOBS:
                            JOBS[target_id]["status"] = "cancelled"
                            persist_job(jobs_dir, dict(JOBS[target_id]))
                    if proc is not None:
                        try:
                            os.killpg(proc.pid, signal.SIGTERM)
                        except Exception:
                            pass
                    continue

                try:
                    cfg = load_config(home_dir)
                    enqueue_job(cfg, jobs_dir, raw, forced_job_id=req_id)
                except Exception as exc:
                    persist_job(
                        jobs_dir,
                        {
                            "job_id": req_id,
                            "status": "failed",
                            "error": str(exc),
                            "started_at": time.time(),
                            "ended_at": time.time(),
                        },
                    )

            if SCRIPT_PATH.is_file() and SCRIPT_PATH.stat().st_mtime > INITIAL_MTIME:
                with JOBS_LOCK:
                    busy = bool(JOB_PROCS)
                if not busy:
                    sys.stderr.write("Detected updated sim-bridge.py, hot-reloading...\n")
                    server.server_close()
                    os.execv(
                        sys.executable,
                        [sys.executable, str(SCRIPT_PATH), "--home", str(home_dir), "--port", str(port)],
                    )
        except Exception as exc:
            sys.stderr.write(f"[inbox-watcher] error: {exc}\n")
        time.sleep(0.5)


class ReusableThreadingHTTPServer(ThreadingHTTPServer):
    allow_reuse_address = True


def make_handler(home_dir: Path, jobs_dir: Path) -> type[BaseHTTPRequestHandler]:
    class SimBridgeHandler(BaseHTTPRequestHandler):
        server_version = f"GeminiSimBridge/{VERSION}"

        def log_message(self, fmt: str, *args: Any) -> None:
            ts = time.strftime("%H:%M:%S")
            sys.stderr.write(f"[{ts}] {self.address_string()} {fmt % args}\n")

        def _send_json(self, code: int, payload: dict[str, Any]) -> None:
            raw = json.dumps(payload, ensure_ascii=False, indent=2).encode("utf-8")
            self.send_response(code)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(raw)))
            self.end_headers()
            self.wfile.write(raw)

        def _check_auth(self) -> bool:
            if self.headers.get("Authorization", "") == f"Bearer {AUTH_TOKEN}":
                return True
            self._send_json(401, {"error": "unauthorized"})
            return False

        def do_GET(self) -> None:
            parsed = urllib.parse.urlparse(self.path)
            path = parsed.path.rstrip("/") or "/"

            if path == "/health":
                cfg = load_config(home_dir)
                allowlist = sorted(set(cfg["allowed_scripts"]) | set(cfg["allowed_binaries"].keys()))
                self._send_json(200, {"ok": True, "version": VERSION, "pid": os.getpid(), "allowlist": allowlist})
                return

            if not self._check_auth():
                return

            if path == "/jobs":
                with JOBS_LOCK:
                    items = list(JOBS.values())
                items.sort(key=lambda x: x["started_at"], reverse=True)
                self._send_json(200, {"jobs": items[:50]})
                return

            if path.startswith("/jobs/"):
                job_id = path.split("/", 2)[2]
                qs = urllib.parse.parse_qs(parsed.query)
                tail = int(qs.get("tail", ["200"])[0])
                with JOBS_LOCK:
                    job = JOBS.get(job_id)
                    if job is None:
                        self._send_json(404, {"error": "job not found"})
                        return
                    data = dict(job)
                data["log_tail"] = read_tail_lines(Path(data["log_path"]), tail)
                self._send_json(200, data)
                return

            self._send_json(404, {"error": "not found"})

        def do_POST(self) -> None:
            parsed = urllib.parse.urlparse(self.path)
            path = parsed.path.rstrip("/") or "/"

            if not self._check_auth():
                return

            if path == "/jobs":
                length = int(self.headers.get("Content-Length", "0"))
                body_raw = self.rfile.read(length) if length > 0 else b"{}"
                try:
                    body = json.loads(body_raw.decode("utf-8"))
                    cfg = load_config(home_dir)
                    job = enqueue_job(cfg, jobs_dir, body)
                except Exception as exc:
                    self._send_json(400, {"error": str(exc)})
                    return
                self._send_json(202, job)
                return

            if path.startswith("/jobs/") and path.endswith("/cancel"):
                job_id = path.split("/")[2]
                with JOBS_LOCK:
                    proc = JOB_PROCS.get(job_id)
                    job = JOBS.get(job_id)
                    if job is None:
                        self._send_json(404, {"error": "job not found"})
                        return
                    job["status"] = "cancelled"
                    persist_job(jobs_dir, dict(job))
                if proc is not None:
                    try:
                        os.killpg(proc.pid, signal.SIGTERM)
                    except Exception:
                        try:
                            proc.terminate()
                        except Exception:
                            pass
                self._send_json(200, {"job_id": job_id, "status": "cancelled"})
                return

            self._send_json(404, {"error": "not found"})

    return SimBridgeHandler


def write_state(
    state_file: Path,
    inbox_dir: Path,
    jobs_dir: Path,
    host: str,
    port: int,
    token: str,
) -> None:
    state_file.parent.mkdir(parents=True, exist_ok=True)
    inbox_dir.mkdir(parents=True, exist_ok=True)
    jobs_dir.mkdir(parents=True, exist_ok=True)
    os.chmod(inbox_dir, 0o700)
    os.chmod(jobs_dir, 0o700)
    payload = {
        "version": VERSION,
        "host": host,
        "port": port,
        "token": token,
        "pid": os.getpid(),
        "inbox_dir": str(inbox_dir),
        "jobs_dir": str(jobs_dir),
        "started_at": time.time(),
    }
    tmp_path = state_file.with_suffix(".tmp")
    tmp_path.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")
    os.chmod(tmp_path, 0o600)
    tmp_path.replace(state_file)


def stop_existing_if_running(state_file: Path) -> None:
    if not state_file.is_file():
        return
    try:
        old_pid = int(json.loads(state_file.read_text(encoding="utf-8")).get("pid", 0))
    except Exception:
        old_pid = 0
    if old_pid > 0 and old_pid != os.getpid():
        try:
            os.kill(old_pid, signal.SIGTERM)
            for _ in range(30):
                try:
                    os.kill(old_pid, 0)
                    time.sleep(0.1)
                except ProcessLookupError:
                    break
        except (ProcessLookupError, PermissionError):
            pass


def start_daemon(home_dir: Path, port: int) -> int:
    state_file = home_dir / "state.json"
    daemon_log = home_dir / "bridge.log"
    home_dir.mkdir(parents=True, exist_ok=True)
    stop_existing_if_running(state_file)
    state_file.unlink(missing_ok=True)
    with daemon_log.open("ab") as log_out:
        proc = subprocess.Popen(
            [sys.executable, str(SCRIPT_PATH), "--home", str(home_dir), "--port", str(port)],
            stdin=subprocess.DEVNULL,
            stdout=log_out,
            stderr=subprocess.STDOUT,
            start_new_session=True,
        )
    for _ in range(40):
        if state_file.is_file():
            try:
                st = json.loads(state_file.read_text(encoding="utf-8"))
                if st.get("pid") == proc.pid:
                    print(f"Sim Bridge v{VERSION} running in background (pid={proc.pid}, port={port}, home={home_dir})")
                    return 0
            except Exception:
                pass
        if proc.poll() is not None:
            break
        time.sleep(0.15)
    print(f"Failed to start daemon (exit={proc.poll()}). Check {daemon_log}", file=sys.stderr)
    return 1


def bind_server_with_retry(host: str, port: int, handler: type[BaseHTTPRequestHandler]) -> ReusableThreadingHTTPServer:
    last_exc: OSError | None = None
    for _ in range(40):
        try:
            return ReusableThreadingHTTPServer((host, port), handler)
        except OSError as exc:
            last_exc = exc
            if exc.errno == errno.EADDRINUSE:
                time.sleep(0.25)
                continue
            raise
    assert last_exc is not None
    raise last_exc


def main() -> int:
    global AUTH_TOKEN
    parser = argparse.ArgumentParser(description="Host-side simulator & emulator bridge for macOS sandboxed agents")
    parser.add_argument("--home", default=None, help="Bridge state directory (default: $SIM_BRIDGE_HOME or ~/.gemini-sim-bridge)")
    parser.add_argument("--port", type=int, default=None, help="Loopback port (default: config.json port or 18765)")
    parser.add_argument("--daemon", action="store_true", help="Stop any old instance and start cleanly in background")
    parser.add_argument("--stop", action="store_true", help="Stop the running background bridge")
    args = parser.parse_args()

    home_dir = resolve_home_dir(args.home)
    cfg = load_config(home_dir)
    port = args.port if args.port is not None else cfg["port"]
    state_file = home_dir / "state.json"
    inbox_dir = home_dir / "inbox"
    jobs_dir = home_dir / "jobs"

    if args.stop:
        stop_existing_if_running(state_file)
        state_file.unlink(missing_ok=True)
        print("Sim Bridge stopped.")
        return 0

    if args.daemon:
        return start_daemon(home_dir, port)

    host = "127.0.0.1"
    AUTH_TOKEN = secrets.token_hex(32)

    server = bind_server_with_retry(host, port, make_handler(home_dir, jobs_dir))
    write_state(state_file, inbox_dir, jobs_dir, host, port, AUTH_TOKEN)

    watcher = threading.Thread(
        target=inbox_watcher_loop,
        args=(server, home_dir, inbox_dir, jobs_dir, port),
        daemon=True,
    )
    watcher.start()

    def handle_signal(_signum: int, _frame: Any) -> None:
        sys.stderr.write("\nShutting down Sim Bridge...\n")
        unlink_own_state(state_file)
        threading.Thread(target=server.shutdown, daemon=True).start()

    signal.signal(signal.SIGINT, handle_signal)
    signal.signal(signal.SIGTERM, handle_signal)

    print(f"Sim Bridge v{VERSION} listening on http://{host}:{port} (pid={os.getpid()})")
    print(f"Home dir:   {home_dir}")
    print(f"State file: {state_file}")
    print(f"Inbox dir:  {inbox_dir}")
    print("Press Ctrl+C to stop.")
    sys.stdout.flush()

    try:
        server.serve_forever()
    finally:
        server.server_close()
        unlink_own_state(state_file)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
