import json
import os
import shutil
import socket
import subprocess
import sys
import threading
import time
from collections import deque
from contextlib import contextmanager, suppress
from dataclasses import dataclass, field
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

import httpx
import pytest

ROOT = Path(__file__).resolve().parents[1]
CANDIDATE = ROOT / "src/InterSim.Ml/bin/Debug/net10.0/InterSim.Ml.dll"


@dataclass
class Reply:
    body: dict
    status: int = 200
    headers: dict = field(default_factory=dict)
    hold: threading.Event | None = None


class ProviderHttpServer(ThreadingHTTPServer):
    # The fixture must accept a burst of connections without hitting the TCPServer default backlog.
    request_queue_size = 64


class Provider:
    def __init__(self, replies):
        self.replies = deque(replies)
        self.calls = []
        self.unexpected_calls = []
        self.lock = threading.Lock()
        owner = self

        class Handler(BaseHTTPRequestHandler):
            protocol_version = "HTTP/1.1"

            def log_message(self, *_):
                pass

            def do_POST(self):  # noqa: N802
                length = int(self.headers["Content-Length"])
                body = self.rfile.read(length)
                with owner.lock:
                    owner.calls.append(
                        (
                            self.path,
                            self.headers["Content-Type"],
                            self.headers["Authorization"],
                            body,
                        )
                    )
                    if owner.replies:
                        reply = owner.replies.popleft()
                    else:
                        owner.unexpected_calls.append(self.path)
                        reply = Reply({"error": {"code": 500}}, 500)
                if reply.hold is not None:
                    reply.hold.wait(60)
                payload = json.dumps(reply.body).encode()
                self.send_response(reply.status)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(payload)))
                for key, value in reply.headers.items():
                    self.send_header(key, value)
                self.end_headers()
                with suppress(BrokenPipeError, ConnectionResetError):
                    self.wfile.write(payload)

        self.server = ProviderHttpServer(("127.0.0.1", 0), Handler)
        self.thread = threading.Thread(
            target=self.server.serve_forever, kwargs={"poll_interval": 0.02}
        )
        self.thread.start()

    @property
    def url(self):
        return f"http://127.0.0.1:{self.server.server_port}"

    def wait_calls(self, count):
        deadline = time.monotonic() + 25
        while time.monotonic() < deadline:
            if len(self.calls) >= count:
                return
            time.sleep(0.01)
        raise AssertionError(f"Expected {count} provider calls, got {len(self.calls)}")

    def close(self):
        self.server.shutdown()
        self.server.server_close()
        self.thread.join()
        assert not self.unexpected_calls


def free_port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


def provider_env(provider, state, overrides):
    # Provider keys from a developer's shell or env file never enter a test process.
    env = {
        key: value
        for key, value in os.environ.items()
        if not key.startswith(
            (
                "OPENAI_",
                "OPENROUTER_",
                "ASR_",
                "QUESTIONGEN_",
                "LLM_",
                "ML_",
                "ASPNETCORE_",
                "HTTP_PROXY",
                "HTTPS_PROXY",
            )
        )
    }
    env.update(
        OPENAI_API_KEY="fixture-interview",
        OPENAI_BASE_URL=provider.url + "/api/v1",
        ASR_GROQ_API_KEY="fixture-groq",
        ASR_GROQ_BASE_URL=provider.url + "/openai/v1",
        QUESTIONGEN_API_KEY="fixture-questiongen",
        QUESTIONGEN_STATE_DIR=str(state),
        ML_FIXTURE_PROVIDER=provider.url,
        ML_SHUTDOWN_TIMEOUT_SECONDS="3",
        ML_LOG_LEVEL="Warning",
        Logging__LogLevel__Default="Warning",
        PYTHONPATH=str(ROOT),
        DOTNET_CLI_TELEMETRY_OPTOUT="1",
    )
    env.update(overrides)
    return env


class RunningHost:
    def __init__(self, process, url, logs, port, docker_name=None):
        self.process = process
        self.url = url
        self.logs = logs
        self.port = port
        self.docker_name = docker_name

    def request(self, method, path, **kwargs):
        return httpx.request(
            method, self.url + path, timeout=timeout_for(path), trust_env=False, **kwargs
        )

    def post(self, path, **kwargs):
        return self.request("POST", path, **kwargs)

    def wait_ready(self):
        with httpx.Client(timeout=1, trust_env=False) as http:
            deadline = time.monotonic() + 30
            while time.monotonic() < deadline:
                if self.process.poll() is not None:
                    break
                try:
                    if http.get(self.url + "/health/live").status_code == 200:
                        return
                except httpx.RequestError:
                    pass
                time.sleep(0.02)
        raise AssertionError(self.logs.read_text(errors="replace"))

    def stop(self, kill=False):
        if self.docker_name:
            action = ["kill"] if kill else ["stop", "--time", "5"]
            subprocess.run(
                ["docker", *action, self.docker_name],
                check=False,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                timeout=15,
            )
        elif self.process.poll() is None:
            if kill:
                self.process.kill()
            else:
                self.process.terminate()
        try:
            self.process.wait(timeout=12)
        except subprocess.TimeoutExpired:
            self.process.kill()
            self.process.wait()
        finally:
            if self.docker_name:
                subprocess.run(
                    ["docker", "rm", "-f", self.docker_name],
                    check=False,
                    stdout=subprocess.DEVNULL,
                    stderr=subprocess.DEVNULL,
                    timeout=15,
                )


def timeout_for(path):
    return 40 if path.endswith("transcriptions") else 65


@pytest.fixture
def provider():
    instances = []

    def start(replies=()):
        instance = Provider(replies)
        instances.append(instance)
        return instance

    yield start
    for instance in instances:
        instance.close()


@pytest.fixture
def host(tmp_path):
    started = 0

    @contextmanager
    def run(kind, provider, state=None, **overrides):
        nonlocal started
        started += 1
        port = free_port()
        state = state or tmp_path / f"state-{started}"
        logs = tmp_path / f"{kind}-{started}.log"
        clean_cwd = tmp_path / "cwd"
        clean_cwd.mkdir(exist_ok=True)
        env = provider_env(provider, state, overrides)
        docker = os.environ.get("ML_TEST_IMAGE") if kind == "csharp" else None
        name = None
        if docker:
            # Mounted state remains owned by the same UID as the Linux Docker image.
            state.mkdir(exist_ok=True, mode=0o700)
            name = f"intersim-compat-{os.getpid()}-{port}"
            command = [
                "docker",
                "run",
                "--rm",
                "--name",
                name,
                "--network",
                "host",
                "--read-only",
                "--no-healthcheck",
                "--tmpfs",
                "/tmp:size=128m,mode=1777",
                "--memory",
                "512m",
                "--cpus",
                "1",
                "--user",
                f"{os.getuid()}:{os.getgid()}",
                "--mount",
                f"type=bind,src={state},dst={state}",
                *[
                    part
                    for key in env
                    if key.startswith(
                        ("OPENAI_", "ASR_", "QUESTIONGEN_", "LLM_", "ML_", "Logging__")
                    )
                    for part in ("-e", key)
                ],
                "-e",
                f"ASPNETCORE_URLS=http://127.0.0.1:{port}",
                docker,
            ]
        elif kind == "csharp":
            dotnet = os.environ.get("ML_TEST_DOTNET") or shutil.which("dotnet")
            dll = Path(os.environ.get("ML_TEST_DLL", CANDIDATE))
            assert dotnet and dll.exists(), "Build the .NET service before running parity tests"
            command = [dotnet, str(dll.resolve()), "--urls", f"http://127.0.0.1:{port}"]
        else:
            env["ML_FIXTURE_PORT"] = str(port)
            command = [sys.executable, str(ROOT / "compat_tests/reference_host.py")]
        with logs.open("wb") as stream:
            process = subprocess.Popen(
                command, env=env, cwd=clean_cwd, stdout=stream, stderr=subprocess.STDOUT
            )
        instance = RunningHost(process, f"http://127.0.0.1:{port}", logs, port, name)
        try:
            instance.wait_ready()
            yield instance
        finally:
            instance.stop()

    return run
