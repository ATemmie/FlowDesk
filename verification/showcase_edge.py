"""Drive genuine Edge fetches through the already-running GUI's explicit proxy."""
import argparse
import http.client
import json
import threading
from pathlib import Path
from types import SimpleNamespace

from edge_integration import BrowserOrigin, EDGE, run_browser
from transfer_probe import ProbeServer

parser = argparse.ArgumentParser()
parser.add_argument("proxy")
parser.add_argument("--edge", type=Path, default=EDGE)
args = parser.parse_args()
with ProbeServer(("127.0.0.1", 0), BrowserOrigin) as server:
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        url = f"http://127.0.0.1:{server.server_port}/page"
        proxy = args.proxy.removeprefix("http://")
        connection = http.client.HTTPConnection(proxy, timeout=15)
        try:
            connection.request("GET", url)
            response = connection.getresponse()
            data = response.read()
            if response.status != 200:
                raise RuntimeError(f"Controlled HTTP origin through displayed proxy returned {response.status}: {data[:220]!r}")
        finally:
            connection.close()
        result = run_browser(args.edge, SimpleNamespace(proxy=proxy), url)
        print(json.dumps(result))
    finally:
        server.shutdown()
        thread.join()
