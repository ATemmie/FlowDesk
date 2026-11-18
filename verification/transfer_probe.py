"""Measure delivered HTTP payloads on a controlled route using real TCP connections.

Run without an external service: python transfer_probe.py run --runners python curl
Test an explicit proxy:         python transfer_probe.py run --proxy 127.0.0.1:8111
For a LAN test, replace <server-ip> with the test server's LAN address:
    python transfer_probe.py serve --bind <server-ip> --port 8050
    python transfer_probe.py run --origin http://<server-ip>:8050
"""

import argparse
import concurrent.futures
import hashlib
import http.client
import json
import os
import shutil
import subprocess
import sys
import threading
import time
from contextlib import contextmanager
from functools import lru_cache
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import urlsplit


BLOCK = bytes(range(256)) * 256
MAX_BYTES = 64 * 1024 * 1024


def blocks(size):
    while size:
        count = min(len(BLOCK), size)
        yield BLOCK if count == len(BLOCK) else BLOCK[:count]
        size -= count


@lru_cache(16)
def expected_hash(size):
    result = hashlib.sha256()
    for part in blocks(size):
        result.update(part)
    return result.hexdigest()


class Origin(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def reply(self, data):
        self.send_response(200)
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        if not self.path.startswith("/bytes/"):
            self.send_error(404)
            return
        count = self.path.removeprefix("/bytes/")
        if not count.isdigit() or not 1 <= int(count) <= MAX_BYTES:
            self.send_error(400)
            return
        size = int(count)
        self.send_response(200)
        self.send_header("Content-Length", str(size))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        for part in blocks(size):
            self.wfile.write(part)

    def do_POST(self):
        length = self.headers.get("Content-Length", "")
        if self.path != "/upload" or not length.isdigit() or not 1 <= int(length) <= MAX_BYTES:
            self.send_error(400)
            return
        remaining = int(length)
        received = hashlib.sha256()
        while remaining:
            data = self.rfile.read(min(len(BLOCK), remaining))
            if not data:
                self.send_error(400, "Incomplete upload")
                return
            remaining -= len(data)
            received.update(data)
        self.reply(received.hexdigest().encode("ascii"))


class ProbeServer(ThreadingHTTPServer):
    request_queue_size = 32


@contextmanager
def origin_url(url):
    if url:
        yield url.rstrip("/")
        return
    with ProbeServer(("127.0.0.1", 0), Origin) as server:
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        try:
            yield f"http://127.0.0.1:{server.server_port}"
        finally:
            server.shutdown()
            thread.join()


def endpoint(url):
    parts = urlsplit(url if "://" in url else "http://" + url)
    if parts.scheme != "http" or not parts.hostname or parts.username or parts.path not in ("", "/") or parts.query or parts.fragment:
        raise ValueError("Enter an HTTP host and port without credentials or a path")
    return parts.hostname, parts.port or 80


def transfer_python(url, proxy, direction, size, timeout):
    address = endpoint(url)
    conn = http.client.HTTPConnection(*(endpoint(proxy) if proxy else address), timeout=timeout)
    try:
        if proxy:
            conn.set_tunnel(*address)
        if direction == "download":
            conn.request("GET", f"/bytes/{size}")
        else:
            conn.request("POST", "/upload", body=blocks(size), headers={"Content-Length": str(size)})
        response = conn.getresponse()
        if response.status != 200:
            raise ValueError(f"HTTP {response.status} {response.reason}")
        if direction == "upload":
            digest = response.read(65).decode("ascii")
        else:
            sha = hashlib.sha256()
            total = 0
            while chunk := response.read(len(BLOCK)):
                total += len(chunk)
                sha.update(chunk)
            if total != size:
                raise ValueError(f"Expected {size} bytes, received {total}")
            digest = sha.hexdigest()
        if digest != expected_hash(size):
            raise ValueError("Payload SHA-256 mismatch")
    finally:
        conn.close()


def transfer_curl(url, proxy, direction, size, timeout, binary=None):
    binary = binary or shutil.which("curl.exe" if os.name == "nt" else "curl")
    if not binary:
        raise ValueError("curl executable unavailable")
    args = [binary, "-q", "--silent", "--show-error", "--fail", "--max-time", str(timeout),
            "--noproxy", "" if proxy else "*"]
    if proxy:
        args.extend(["--proxy", proxy, "--proxytunnel"])
    body = None
    if direction == "download":
        args.append(f"{url}/bytes/{size}")
    else:
        args.extend(["--header", "Expect:", "--data-binary", "@-", f"{url}/upload"])
        body = b"".join(blocks(size))
    result = subprocess.run(args, input=body, capture_output=True, timeout=timeout + 5)
    if result.returncode:
        raise ValueError(f"curl exit {result.returncode}: {result.stderr.decode(errors='replace')}")
    digest = hashlib.sha256(result.stdout).hexdigest() if direction == "download" else result.stdout.decode("ascii")
    if digest != expected_hash(size):
        raise ValueError("Payload SHA-256 mismatch")


def measure(runner, url, proxy, direction, size, workers, timeout):
    operation = {"python": transfer_python, "curl": transfer_curl}[runner]
    gate = threading.Barrier(workers + 1)

    def once():
        gate.wait(timeout=20)
        start = time.perf_counter()
        operation(url, proxy, direction, size, timeout)
        return time.perf_counter() - start

    expected_hash(size)
    with concurrent.futures.ThreadPoolExecutor(max_workers=workers) as pool:
        jobs = [pool.submit(once) for _ in range(workers)]
        start = time.perf_counter()
        gate.wait(timeout=20)
        elapsed = [job.result() for job in jobs]
        duration = time.perf_counter() - start
    return {"runner": runner, "direction": direction, "connections": workers,
            "confirmed_bytes": size * workers, "seconds": round(duration, 4),
            "aggregate_KiB_s": round(size * workers / 1024 / duration, 2),
            "connection_KiB_s": [round(size / 1024 / x, 2) for x in elapsed]}


def measure_runners(opts, url, proxy, direction):
    jobs = [(runner, url, proxy, direction, opts.kib * 1024, opts.connections, opts.timeout)
            for runner in opts.runners]
    if not opts.parallel_runners:
        return [measure(*job) for job in jobs]
    with concurrent.futures.ThreadPoolExecutor(max_workers=len(jobs)) as pool:
        active = [pool.submit(measure, *job) for job in jobs]
        return [future.result() for future in active]


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    modes = parser.add_subparsers(required=True, dest="mode")
    server = modes.add_parser("serve")
    server.add_argument("--bind", default="127.0.0.1")
    server.add_argument("--port", type=int, default=8050)
    run = modes.add_parser("run")
    run.add_argument("--origin", help="HTTP address of a separately started probe server")
    run.add_argument("--proxy", help="Explicit HTTP CONNECT proxy on host:port")
    run.add_argument("--runners", choices=("python", "curl"), nargs="+", default=["curl"])
    run.add_argument("--parallel-runners", action="store_true", help="Run the selected applications concurrently")
    run.add_argument("--directions", choices=("download", "upload"), nargs="+", default=["download", "upload"])
    run.add_argument("--connections", type=int, default=1)
    run.add_argument("--kib", type=int, default=1024, help="KiB in each verified transfer")
    run.add_argument("--timeout", type=int, default=120)
    run.add_argument("--save", type=Path)
    run.add_argument("--compare", type=Path, help="Baseline JSON from a direct run using matching options")
    opts = parser.parse_args()
    if opts.mode == "serve":
        with ProbeServer((opts.bind, opts.port), Origin) as listener:
            print(f"http://{opts.bind}:{listener.server_port}", flush=True)
            listener.serve_forever()
        return
    if not 1 <= opts.connections <= 16 or not 1 <= opts.kib <= MAX_BYTES // 1024 or opts.timeout < 1:
        parser.error("connections must be 1..16, size 1..65536 KiB, timeout positive")
    phases = [("direct", None)]
    if opts.proxy:
        phases.append(("proxy", opts.proxy))
    historical = []
    if opts.compare:
        historical = json.loads(opts.compare.read_text(encoding="utf-8-sig"))["measurements"]
    rows = []
    with origin_url(opts.origin) as url:
        endpoint(url)
        for phase, proxy in phases:
            for direction in opts.directions:
                for row in measure_runners(opts, url, proxy, direction):
                    row["route"] = phase
                    row["runners_in_parallel"] = opts.parallel_runners
                    row["executable"] = str(Path(sys.executable).resolve()) if row["runner"] == "python" else shutil.which("curl.exe" if os.name == "nt" else "curl")
                    pool = rows if phase == "proxy" else historical
                    baseline = next((r for r in pool if r["route"] == "direct" and
                                     bool(r.get("runners_in_parallel")) == row["runners_in_parallel"] and
                                     all(r[key] == row[key] for key in ("runner", "direction", "connections", "confirmed_bytes", "executable"))), None)
                    if baseline is not None:
                        row["baseline_KiB_s"] = baseline["aggregate_KiB_s"]
                        row["speed_fraction"] = round(row["aggregate_KiB_s"] / baseline["aggregate_KiB_s"], 5)
                    rows.append(row)
    report = json.dumps({"origin": opts.origin or "auto-loopback", "proxy": opts.proxy,
                         "client_pid": os.getpid(), "measurements": rows}, indent=2)
    if opts.save:
        opts.save.write_text(report + "\n", encoding="utf-8")
    print(report)


if __name__ == "__main__":
    main()
