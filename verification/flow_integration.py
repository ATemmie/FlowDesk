"""Exercise Flow.Core through Flow.ProbeHost, using independent clients and a real TCP origin."""

import argparse
import concurrent.futures
import hashlib
import http.client
import json
import queue
import shutil
import socket
import ssl
import subprocess
import sys
import tempfile
import threading
import time
from contextlib import contextmanager
from pathlib import Path

from transfer_probe import BLOCK, Origin, ProbeServer, blocks, endpoint, expected_hash, measure, origin_url


KIB = 1024
MIB = 1024 * KIB
OUTPUT = Path(__file__).with_name("flow_integration_results.json")


class Host:
    def __init__(self, dll, *host_args):
        self.process = subprocess.Popen(["dotnet", str(dll), *host_args], stdin=subprocess.PIPE,
                                        stdout=subprocess.PIPE, stderr=None, text=True, bufsize=1)
        self.queue = queue.Queue()
        def read():
            try:
                for line in self.process.stdout:
                    self.queue.put(line)
            finally:
                self.queue.put(None)
        threading.Thread(target=read, daemon=True).start()
        ready = self.read()
        assert ready["state"] == "READY" and ready["running"]
        self.port = ready["port"]
        assert self.port > 0
        self.proxy = f"127.0.0.1:{self.port}"

    def read(self):
        try:
            line = self.queue.get(timeout=12)
        except queue.Empty as ex:
            raise TimeoutError("No response from Flow.ProbeHost") from ex
        if not line:
            raise RuntimeError(f"Host exited: {self.process.poll()}")
        return json.loads(line)

    def command(self, action, **params):
        self.process.stdin.write(json.dumps({"action": action, **params}) + "\n")
        self.process.stdin.flush()
        reply = self.read()
        if reply["state"] not in ("OK", "STOPPED"):
            raise RuntimeError(f"{action} failed: {reply}")
        return reply

    def rules(self, executable, down, up):
        self.command("rules", rules=[{"path": executable, "download": down * KIB, "upload": up * KIB}])

    def close(self):
        try:
            if self.process.poll() is None:
                self.process.stdin.close()
                self.process.wait(timeout=10)
        finally:
            if self.process.poll() is None:
                self.process.kill()
                self.process.wait(timeout=5)


def forward_http(proxy, url, direction, size, tls_context=None):
    conn = (http.client.HTTPSConnection(*endpoint(proxy), timeout=25, context=tls_context)
            if tls_context else http.client.HTTPConnection(*endpoint(proxy), timeout=25))
    if tls_context:
        conn.set_tunnel(*endpoint(url))
    path = f"/bytes/{size}" if direction == "download" else "/upload"
    target = path if tls_context else url + path
    start = time.perf_counter()
    try:
        if direction == "download":
            conn.request("GET", target, headers={"Host": url.split("//")[1]})
        else:
            conn.request("POST", target, body=blocks(size),
                         headers={"Host": url.split("//")[1], "Content-Length": str(size)})
        res = conn.getresponse()
        assert res.status == 200, res.status
        if direction == "upload":
            digest = res.read(65).decode("ascii")
        else:
            sha = hashlib.sha256()
            total = 0
            while chunk := res.read(len(BLOCK)):
                sha.update(chunk)
                total += len(chunk)
            assert total == size, (total, size)
            digest = sha.hexdigest()
        assert digest == expected_hash(size), "Payload SHA mismatch"
        seconds = time.perf_counter() - start
        return {"confirmed_bytes": size, "seconds": round(seconds, 4),
                "aggregate_KiB_s": round(size / KIB / seconds, 2)}
    finally:
        conn.close()


@contextmanager
def tls_origin():
    with tempfile.TemporaryDirectory(dir=Path(__file__).parent) as folder:
        root = Path(folder)
        cert, key = root / "origin.crt", root / "origin.key"
        subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                        "-subj", "/CN=Probe", "-addext", "subjectAltName=IP:127.0.0.1",
                        "-keyout", str(key), "-out", str(cert)], check=True, capture_output=True)
        server_ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        server_ctx.load_cert_chain(str(cert), str(key))
        client_ctx = ssl.create_default_context(cafile=str(cert))
        with ProbeServer(("127.0.0.1", 0), Origin) as server:
            server.socket = server_ctx.wrap_socket(server.socket, server_side=True)
            thread = threading.Thread(target=server.serve_forever, daemon=True)
            thread.start()
            try:
                yield f"http://127.0.0.1:{server.server_port}", client_ctx
            finally:
                server.shutdown()
                thread.join()


def test_all(dll, output):
    curl = shutil.which("curl.exe")
    assert curl, "Windows curl.exe is required"
    evidence = {}
    def record(name, value):
        evidence[name] = value
        output.write_text(json.dumps(evidence, indent=2), encoding="utf-8")
        print(name, json.dumps(value), flush=True)

    def expect_rate(row, target):
        assert target * 0.75 < row["aggregate_KiB_s"] < target * 1.20, (row, target)

    with origin_url(None) as url:
        h = Host(dll)
        try:
            for direction in ("download", "upload"):
                record("direct_" + direction, measure("curl", url, None, direction, 4 * MIB, 2, 30))
                record("unlimited_" + direction, measure("curl", url, h.proxy, direction, 4 * MIB, 2, 30))
                assert evidence["unlimited_" + direction]["aggregate_KiB_s"] > 3000

            h.rules(curl, 512, 256)
            for direction, target in (("download", 512), ("upload", 256)):
                with concurrent.futures.ThreadPoolExecutor(max_workers=2) as pool:
                    app1 = pool.submit(measure, "curl", url, h.proxy, direction, 1 * MIB, 2, 45)
                    app2 = pool.submit(measure, "python", url, h.proxy, direction, 4 * MIB, 2, 45)
                    capped, control = app1.result(), app2.result()
                record("limited_" + direction, capped)
                record("control_" + direction, control)
                expect_rate(capped, target)
                assert control["aggregate_KiB_s"] > 2000

            h.rules(curl, 32, 32)
            with concurrent.futures.ThreadPoolExecutor(max_workers=1) as pool:
                active = pool.submit(measure, "curl", url, h.proxy, "download", 2 * MIB, 1, 30)
                deadline = time.monotonic() + 4
                while h.command("status")["connections"] == 0:
                    assert time.monotonic() < deadline, "No active transfer observed"
                    time.sleep(.025)
                time.sleep(.25)
                assert not active.done()
                assert h.command("pause")["paused"]
                result = active.result(timeout=4)
            record("paused_in_flight", result)
            assert result["seconds"] < 4, result
            assert not h.command("resume")["paused"]
            prior_rate = measure("curl", url, h.proxy, "download", 128 * KIB, 1, 15)
            record("resume_restores_original_32", prior_rate)
            expect_rate(prior_rate, 32)
            h.rules(curl, 512, 0)
            resumed = measure("curl", url, h.proxy, "download", MIB, 1, 15)
            record("resumed", resumed)
            expect_rate(resumed, 512)
            uncapped = measure("curl", url, h.proxy, "upload", MIB, 1, 15)
            record("zero_upload_unlimited", uncapped)
            assert uncapped["aggregate_KiB_s"] > 2000
            h.rules(curl, 32, 0)
            with concurrent.futures.ThreadPoolExecutor(max_workers=1) as pool:
                active = pool.submit(measure, "curl", url, h.proxy, "download", MIB, 1, 30)
                deadline = time.monotonic() + 4
                while h.command("status")["connections"] == 0:
                    assert time.monotonic() < deadline
                    time.sleep(.025)
                time.sleep(.25)
                assert not active.done()
                h.rules(curl, 1024, 0)
                updated = active.result(timeout=5)
            record("rule_update_in_flight", updated)
            assert 0.65 < updated["seconds"] < 3, updated

            h.rules(str(Path(sys.executable).resolve()), 768, 512)
            for direction, target in (("download", 768), ("upload", 512)):
                via_http = forward_http(h.proxy, url, direction, 2 * MIB)
                record("http_" + direction, via_http)
                expect_rate(via_http, target)

            h.command("rules", rules=[])
            with tls_origin() as (upstream, context):
                for direction in ("download", "upload"):
                    row = forward_http(h.proxy, upstream, direction, 16 * MIB, tls_context=context)
                    record("tls_16MiB_" + direction, row)

            idle = http.client.HTTPConnection(*endpoint(h.proxy), timeout=5)
            try:
                idle.set_tunnel(*endpoint(url))
                idle.connect()
                assert h.command("status")["connections"] >= 1
                stopped = h.command("stop")
                assert not stopped["running"] and stopped["connections"] == 0
                try:
                    assert idle.sock.recv(1) == b""
                except ConnectionResetError:
                    pass
            finally:
                idle.close()
            h.process.wait(timeout=8)
            assert h.process.returncode == 0
            with socket.socket() as listen_again:
                listen_again.bind(("127.0.0.1", h.port))
                listen_again.listen(1)
            record("stop_releases_idle_and_listener", True)
            record("all_passed", True)
        finally:
            h.close()


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("dll", type=Path)
    parser.add_argument("--output", type=Path, default=OUTPUT)
    args = parser.parse_args()
    test_all(args.dll, args.output)
