"""Probe only a disposable copy of Windows curl, with full NetLimiter rule-ID snapshots."""
import argparse
import ctypes
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
import traceback
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
from transfer_probe import origin_url, transfer_curl, blocks


def snapshot():
    exe = Path(os.environ["WINDIR"]) / "System32/WindowsPowerShell/v1.0/powershell.exe"
    cmd = [str(exe), "-NoLogo", "-NoProfile", "-NonInteractive", "-File", str(HERE / "snapshot.ps1")]
    r = subprocess.run(cmd, capture_output=True, timeout=35)
    if r.returncode:
        raise RuntimeError(r.stderr.decode("gb18030", errors="replace"))
    return json.loads(r.stdout)


def test(args):
    output = HERE / ("native-" + args.route + ".json")
    evidence = {}

    def record(key, value):
        evidence[key] = value
        output.write_text(json.dumps(evidence, indent=2, ensure_ascii=False), encoding="utf-8")
        print(key, value, flush=True)

    def request(h, cmd):
        h.stdin.write(cmd + "\n")
        h.stdin.flush()
        data = json.loads(h.stdout.readline())
        if data["state"] == "ERROR":
            raise RuntimeError(data["message"])
        return data

    def run_transfer(binary, origin, direction):
        size = 1536 * 1024
        clock = time.perf_counter()
        if args.route == "local":
            transfer_curl(origin, None, direction, size, 50, str(binary))
        else:
            cmd = [str(binary), "-q", "--silent", "--show-error", "--fail", "--max-time", "45"]
            payload = None
            if direction == "download":
                cmd += [f"https://speed.cloudflare.com/__down?bytes={size}&r={time.time_ns()}"]
            else:
                cmd += ["--header", "Expect:", "--data-binary", "@-", "https://speed.cloudflare.com/__up"]
                payload = b"".join(blocks(size))
            r = subprocess.run(cmd, input=payload, capture_output=True, timeout=55)
            if r.returncode:
                raise RuntimeError(f"curl {r.returncode}: " + r.stderr.decode(errors="replace"))
            if direction == "download" and len(r.stdout) != size:
                raise RuntimeError(f"Requested {size} bytes but received {len(r.stdout)}")
        elapsed = time.perf_counter() - clock
        return {"bytes": size, "seconds": round(elapsed, 4), "KiB_s": round(size / 1024 / elapsed, 2)}

    try:
        elevated = ctypes.windll.shell32.IsUserAnAdmin() != 0
        record("admin", elevated)
        journal = Path(os.environ["LOCALAPPDATA"]) / "FlowDesk/owned-service-filters-v1.json"
        if journal.exists() and json.loads(journal.read_text(encoding="utf-8-sig")):
            raise RuntimeError("An existing FlowDesk session owns rules; leaving it undisturbed.")
        before = snapshot()
        record("baselineService", {"enabled": before["enabled"], "state": before["state"],
                                   "filterCount": len(before["filters"]), "ruleCount": len(before["rules"])})
        if not before["enabled"]:
            raise RuntimeError("The existing NetLimiter global limiter is disabled. No settings were changed.")
        with tempfile.TemporaryDirectory(dir=HERE, prefix="dedicated-transfer-") as tmp, origin_url(None) as origin:
            binary = Path(tmp) / "FlowDeskQaTransfer.exe"
            shutil.copyfile(Path(os.environ["WINDIR"]) / "System32/curl.exe", binary)
            record("isolatedExecutable", str(binary))
            h = subprocess.Popen([str(args.host.resolve()), str(binary)], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                 stderr=None, text=True, encoding="utf-8", bufsize=1)
            active_filters, active_rules = set(), set()
            try:
                handshake = json.loads(h.stdout.readline())
                if handshake["state"] != "READY" or not handshake["available"]:
                    raise RuntimeError(str(handshake))
                for direction in ("download", "upload"):
                    record("baseline_" + direction, run_transfer(binary, origin, direction))
                record("apply", request(h, "SET"))
                during = snapshot()
                active_filters = set(during["filters"]) - set(before["filters"])
                active_rules = set(during["rules"]) - set(before["rules"])
                record("newFilterCount", len(active_filters))
                record("newRuleCount", len(active_rules))
                for direction in ("download", "upload"):
                    record("limited_" + direction, run_transfer(binary, origin, direction))
                record("clear", request(h, "CLEAR"))
                for direction in ("download", "upload"):
                    record("restored_" + direction, run_transfer(binary, origin, direction))
                # Apply once more before a natural helper exit, to independently exercise disposal.
                record("reapply_before_dispose", request(h, "SET"))
            finally:
                if h.poll() is None:
                    h.stdin.close()
                    h.wait(timeout=95)
                after = snapshot()
                record("baselineFilterIdsUnchanged", set(before["filters"]) <= set(after["filters"]))
                record("baselineRuleIdsUnchanged", set(before["rules"]) <= set(after["rules"]))
                record("noExtraRulesAfterExit", set(after["rules"]) == set(before["rules"]))
                record("noExtraFiltersAfterExit", set(after["filters"]) == set(before["filters"]))
                record("serviceStillEnabled", after["enabled"])
            assert active_rules and active_filters, "Native rules were not visible through the independent API reader"
            assert evidence["noExtraFiltersAfterExit"] and evidence["noExtraRulesAfterExit"]
            for direction, goal in [("download", 384), ("upload", 192)]:
                measured = evidence["limited_" + direction]["KiB_s"]
                assert goal * .70 <= measured <= goal * 1.32, (direction, measured, goal)
                assert evidence["baseline_" + direction]["KiB_s"] > goal * 1.45
                assert evidence["restored_" + direction]["KiB_s"] > goal * 1.45
            record("passed", True)
            return 0
    except Exception as ex:
        record("error", str(ex))
        traceback.print_exc()
        return 1


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("host", type=Path)
    parser.add_argument("--route", choices=("local", "cloudflare"), default="local")
    raise SystemExit(test(parser.parse_args()))
