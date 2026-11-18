"""Validate the probe itself against an independent, fixed-destination loopback pacer."""

import asyncio
import json
import sys
import threading
import time
from pathlib import Path

from transfer_probe import Origin, ProbeServer


async def selftest():
    rate = 256 * 1024
    with ProbeServer(("127.0.0.1", 0), Origin) as origin:
        thread = threading.Thread(target=origin.serve_forever, daemon=True)
        thread.start()
        destination = f"127.0.0.1:{origin.server_port}"

        async def copy(source, sink):
            target = time.perf_counter()
            while data := await source.read(8192):
                now = time.perf_counter()
                target = max(target, now - 0.1) + len(data) / rate
                await asyncio.sleep(max(0, target - now))
                sink.write(data)
                await sink.drain()
            if sink.can_write_eof():
                sink.write_eof()

        async def connected(reader, writer):
            peer = None
            try:
                headers = await asyncio.wait_for(reader.readuntil(b"\r\n\r\n"), 10)
                first = headers.decode("iso-8859-1").splitlines()[0].split()
                if first[:2] != ["CONNECT", destination]:
                    writer.write(b"HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n")
                    await writer.drain()
                    return
                upstream, peer = await asyncio.open_connection("127.0.0.1", origin.server_port)
                writer.write(b"HTTP/1.1 200 Connection Established\r\n\r\n")
                await writer.drain()
                await asyncio.gather(copy(reader, peer), copy(upstream, writer))
            finally:
                writer.close()
                if peer:
                    peer.close()

        proxy = await asyncio.start_server(connected, "127.0.0.1", 0)
        try:
            proxy_port = proxy.sockets[0].getsockname()[1]
            script = Path(__file__).with_name("transfer_probe.py")
            child = await asyncio.create_subprocess_exec(
                sys.executable, str(script), "run", "--origin", "http://" + destination,
                "--proxy", f"127.0.0.1:{proxy_port}", "--runners", "python", "curl",
                "--kib", "512", stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.PIPE)
            stdout, stderr = await child.communicate()
            if child.returncode:
                raise RuntimeError(stderr.decode(errors="replace"))
            rows = json.loads(stdout)["measurements"]
            assert len(rows) == 8
            for row in rows:
                if row["route"] == "proxy":
                    assert row["speed_fraction"] < 0.10, row
                    assert 180 < row["aggregate_KiB_s"] < 275, row
                    print(row["runner"], row["direction"], row["aggregate_KiB_s"], "KiB/s")
        finally:
            proxy.close()
            await proxy.wait_closed()
            origin.shutdown()
            thread.join()


if __name__ == "__main__":
    asyncio.run(selftest())
