"""Compare the same controlled page when routed directly, via the existing relay, or via FlowDesk."""
import argparse
import http.client
import json
import socket
import subprocess
import threading
from pathlib import Path
from urllib.parse import urlsplit

from edge_integration import BrowserOrigin
from transfer_probe import ProbeServer


def fetch(endpoint, page, absolute):
    c = http.client.HTTPConnection(endpoint, timeout=10)
    try:
        c.request("GET", page if absolute else "/page")
        r = c.getresponse()
        body = r.read()
        return {"status":r.status,"size":len(body),"server":r.getheader("Server"),"length":r.getheader("Content-Length")}
    finally:
        c.close()

def upstream_fin(endpoint,page):
    parts=urlsplit("http://"+endpoint)
    peer=urlsplit(page)
    with socket.create_connection((parts.hostname,parts.port),timeout=10) as sock:
        sock.sendall(f"GET {page} HTTP/1.1\r\nHost: {peer.netloc}\r\nConnection: close\r\n\r\n".encode("ascii"))
        sock.shutdown(socket.SHUT_WR)
        with http.client.HTTPResponse(sock) as response:
            response.begin()
            return {"status":response.status,"size":len(response.read())}


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("host", type=Path)
    p.add_argument("upstream", help="Existing HTTP proxy address on localhost")
    args = p.parse_args()
    if urlsplit("http://" + args.upstream).hostname not in ("localhost","127.0.0.1","::1"):
        raise ValueError("This comparison is confined to a local upstream.")
    host = subprocess.Popen(["dotnet", str(args.host), "--windows-upstream"], stdin=subprocess.PIPE,
        stdout=subprocess.PIPE, text=True,bufsize=1)
    try:
        ready = json.loads(host.stdout.readline())
        result = []
        for _ in range(3):
            with ProbeServer(("127.0.0.1",0),BrowserOrigin) as server:
                t = threading.Thread(target=server.serve_forever,daemon=True)
                t.start()
                try:
                    origin = f"127.0.0.1:{server.server_port}"
                    page = "http://"+origin+"/page"
                    row = {"direct":fetch(origin,page,False),"viaExisting":fetch(args.upstream,page,True),
                           "viaExistingWithPrematureFin":upstream_fin(args.upstream,page),
                           "viaProductWithSystemUpstream":fetch("127.0.0.1:"+str(ready["port"]),page,True)}
                    result.append(row)
                    print(json.dumps(row))
                finally:
                    server.shutdown()
                    t.join()
        Path(__file__).with_name("upstream_loopback_results.json").write_text(json.dumps(result,indent=2),encoding="utf-8")
    finally:
        host.stdin.close()
        host.wait(timeout=10)
