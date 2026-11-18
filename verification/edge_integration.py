"""Run a real, headless Edge with a disposable profile against Flow.Core and a local origin."""

import argparse
import hashlib
import html
import json
import re
import subprocess
import tempfile
import threading
import zlib
from pathlib import Path

from flow_integration import Host
from transfer_probe import Origin, ProbeServer, blocks, expected_hash


HERE = Path(__file__).resolve().parent
EDGE = Path(r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe")
SIZE = 4 * 1024 * 1024
# Synchronous requests are intentional: --dump-dom exits as soon as the page
# finishes loading. Timing surrounds only the request, not parsing or hashing.
PAGE = b"""<!DOCTYPE html><meta charset=utf-8><pre id=measurement></pre><script>
const pre=document.querySelector("pre");
try {
  const get=new XMLHttpRequest();
  get.open("GET","/bytes/4194304",false);
  get.overrideMimeType("text/plain; charset=x-user-defined");
  const start=performance.now(); get.send(); const downMs=performance.now()-start;
  if(get.status!==200) throw Error("GET "+get.status);
  const text=get.responseText, bytes=new Uint8Array(text.length);
  const table=Uint32Array.from({length:256},(_,i)=>{
    for(let bit=0;bit<8;bit++)i=(i&1)?(0xedb88320^(i>>>1)):(i>>>1);
    return i>>>0;
  });
  let crc=0xffffffff;
  for(let i=0;i<bytes.length;i++){
    bytes[i]=text.charCodeAt(i)&255;
    crc=(table[(crc^bytes[i])&255]^(crc>>>8))>>>0;
  }
  const post=new XMLHttpRequest();
  post.open("POST","/upload",false);
  const startUp=performance.now(); post.send(bytes); const upMs=performance.now()-startUp;
  if(post.status!==200) throw Error("POST "+post.status);
  pre.textContent=JSON.stringify({bytes:bytes.length,downloadMs:downMs,uploadMs:upMs,
    crc32:(crc^0xffffffff)>>>0,confirmedUploadSha256:post.responseText,
    userAgent:navigator.userAgent});
} catch(e) { pre.textContent=JSON.stringify({error:String(e)}); }
</script>"""


class BrowserOrigin(Origin):
    def do_GET(self):
        if self.path == "/page":
            self.send_response(200)
            self.send_header("Content-Type", "text/html; charset=UTF-8")
            self.send_header("Content-Length", str(len(PAGE)))
            self.send_header("Cache-Control", "no-store")
            self.end_headers()
            self.wfile.write(PAGE)
            return
        super().do_GET()


def run_browser(edge, host, url):
    with tempfile.TemporaryDirectory(dir=HERE, prefix="edge-test-", ignore_cleanup_errors=True) as profile:
        cmd = [str(edge), "--headless=new", "--dump-dom", "--no-first-run", "--no-default-browser-check",
               "--disable-background-networking", "--disable-component-update", "--disable-sync",
               f"--user-data-dir={profile}", f"--proxy-server=http://{host.proxy}",
               "--proxy-bypass-list=<-loopback>", url]
        netlog = Path(profile) / "qa-net.json"
        cmd.insert(1, "--log-net-log=" + str(netlog))
        process = subprocess.run(cmd, capture_output=True, timeout=90)
        document = process.stdout.decode("utf-8", errors="replace")
        found = re.search(r'<pre id="measurement">([^<]+)</pre>', document)
        if process.returncode or not found:
            clues = []
            if netlog.exists():
                log = json.loads(netlog.read_text(encoding="utf-8"))
                types = {num:name for name,num in log["constants"]["logEventTypes"].items()}
                own_sources = {e["source"]["id"] for e in log["events"] if url in e.get("params",{}).get("line","")}
                for event in log["events"]:
                    if event["source"]["id"] not in own_sources:
                        continue
                    name = types.get(event["type"], "")
                    p = event.get("params", {})
                    if "HTTP_TRANSACTION" in name and ("SEND_REQUEST_HEADERS" in name or "READ_RESPONSE_HEADERS" in name):
                        clues.append((name, p.get("line",""), p.get("headers",[])))
            raise RuntimeError(f"Edge exit={process.returncode}; output={document[:600]}; stderr="
                               + process.stderr.decode("utf-8", errors="replace")[-1400:] + "; trace=" + repr(clues[-10:]))
        result = json.loads(html.unescape(found[1]))
        assert "error" not in result and result["bytes"] == SIZE, result
        crc = 0
        for data in blocks(SIZE):
            crc = zlib.crc32(data, crc)
        assert result["crc32"] == crc and result["confirmedUploadSha256"] == expected_hash(SIZE)
        for direction in ("download", "upload"):
            result[direction + "KiB_s"] = round(SIZE / 1024 / (result[direction + "Ms"] / 1000), 2)
        return result


def verify(dll, edge, windows_upstream=False):
    with ProbeServer(("127.0.0.1", 0), BrowserOrigin) as origin:
        thread = threading.Thread(target=origin.serve_forever, daemon=True)
        thread.start()
        try:
            h = Host(dll, *(["--windows-upstream"] if windows_upstream else []))
            try:
                url = f"http://127.0.0.1:{origin.server_port}/page"
                before = run_browser(edge, h, url)
                print("unlimited", json.dumps(before), flush=True)
                h.rules(str(edge), 1024, 512)
                after = run_browser(edge, h, url)
                print("limited", json.dumps(after), flush=True)
                assert before["downloadKiB_s"] > 2700 and before["uploadKiB_s"] > 2000
                assert 800 < after["downloadKiB_s"] < 1250 and 400 < after["uploadKiB_s"] < 610
                traffic = h.command("traffic")["counters"]
                own = next(row for row in traffic if Path(row["path"]) == edge)
                assert own["download"] >= SIZE * 2 and own["upload"] >= SIZE * 2, own
                evidence = {"executable": str(edge), "directProfileShared": False, "endpoint": "loopback HTTP origin",
                            "rulesKiB_s": {"download": 1024, "upload": 512},
                            "unlimitedProxy": before, "limitedProxy": after, "appCounters": own, "passed": True}
                evidence["usesConfiguredWindowsUpstream"] = windows_upstream
                result_file = "edge_windows_upstream_results.json" if windows_upstream else "edge_integration_results.json"
                (HERE / result_file).write_text(json.dumps(evidence, indent=2), encoding="utf-8")
                print("edge_owner", json.dumps(own), flush=True)
                h.command("stop")
            finally:
                h.close()
        finally:
            origin.shutdown()
            thread.join()


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("dll", type=Path)
    parser.add_argument("--edge", type=Path, default=EDGE)
    parser.add_argument("--windows-upstream", action="store_true")
    args = parser.parse_args()
    verify(args.dll, args.edge,args.windows_upstream)
