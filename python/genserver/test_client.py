#!/usr/bin/env python3
"""Send one generation request to genserver.py the way Unity does, print progress, download results.

  python test_client.py "cozy warm book popup"                      # main mode of the server
  python test_client.py "spooky forest popup" --mode mock
  python test_client.py "summer seaside popup" --mode flux_trellis --download out_test
  python test_client.py "cozy warm book popup" --blocks R1k@R1C1 R2k2@R3C2 R3k3@R2C4

Without --blocks a 10-block demo layout is used, with the
placeholder roles (R1k house, R2k2 tree, R3k3 lamp, ...).
"""
import argparse
import json
import os
import re
import sys
import time
import urllib.error
import urllib.request

ROLES = {"R1k": "house", "R2k2": "tree", "R3k3": "lamp", "R4k7": "bookshelf", "R10k": "character",
         "R22k": "path", "R47k": "water", "R100k": "rock"}
DEMO = ["R4k7@R1C2", "R1k@R3C2", "R2k2@R3C1", "R2k2@R4C3", "R22k@R2C2", "R3k3@R2C4",
        "R10k@R4C2", "R47k@R5C3", "R100k@R6C1", "R2k2@R6C4"]


def call(url, body=None):
    data = json.dumps(body).encode("utf-8") if body is not None else None
    req = urllib.request.Request(url, data=data, headers={"Content-Type": "application/json"},
                                 method="POST" if data else "GET")
    try:
        with urllib.request.urlopen(req, timeout=30) as r:
            return json.loads(r.read().decode("utf-8"))
    except urllib.error.HTTPError as e:
        sys.exit(f"HTTP {e.code}: {e.read().decode('utf-8', 'replace')}")
    except urllib.error.URLError as e:
        sys.exit(f"cannot reach the server ({e.reason}); is genserver.py running?")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("prompt")
    ap.add_argument("--server", default="http://127.0.0.1:8765")
    ap.add_argument("--mode", default=None, help="claude / flux_trellis / mock / mock_glb (default: server's)")
    ap.add_argument("--blocks", nargs="*", default=None, help="ID@RrCc, e.g. R1k@R1C1")
    ap.add_argument("--cell-size", type=float, default=0.6)
    ap.add_argument("--max-height", type=float, default=1.8)
    ap.add_argument("--no-cache", action="store_true")
    ap.add_argument("--download", default=None, help="folder to save the result files in")
    a = ap.parse_args()
    s = a.server.rstrip("/")

    health = call(s + "/health")
    print("server:", ", ".join(f"{k}={'on' if v['ok'] else 'off'}" for k, v in health["modes"].items()))
    blocks = []
    for item in (a.blocks if a.blocks is not None else DEMO):
        m = re.match(r"^([^@]+)@R(\d+)C(\d+)$", item)
        if not m:
            sys.exit(f"bad block {item!r}; use ID@RrCc like R1k@R1C1")
        blocks.append({"id": m.group(1), "row": int(m.group(2)) - 1, "col": int(m.group(3)) - 1})
    ids = list(dict.fromkeys(b["id"] for b in blocks))
    body = {"prompt": a.prompt, "rows": 6, "cols": 4, "cell_size": a.cell_size, "max_height": a.max_height,
            "blocks": blocks, "types": [{"id": i, "role": ROLES.get(i, "")} for i in ids], "no_cache": a.no_cache}
    if a.mode:
        body["mode"] = a.mode
    job = call(s + "/jobs", body)
    print(f"job {job['job_id']} ({job['mode']}): {len(job['objects'])} object(s)")
    shown = {}
    while True:
        job = call(f"{s}/jobs/{job['job_id']}")
        for o in job["objects"]:
            state = (o["status"], o.get("stage"))
            if shown.get(o["id"]) != state:
                shown[o["id"]] = state
                extra = o.get("error") or (o.get("label") or "")
                print(f"  {o['id']:<6} {o['status']:<8}{' ' + o['stage'] if o.get('stage') else ''}  {extra}"
                      + ("  [cache]" if o.get("cached") else ""))
        if job["status"] in ("done", "error"):
            break
        time.sleep(1)
    print(f"{job['status']} in {job['elapsed_s']} s  title={job.get('title')!r}  env={job.get('env')}  usage={job.get('usage')}")
    if job.get("error"):
        print("error:", job["error"])
    if a.download:
        os.makedirs(a.download, exist_ok=True)
        for o in job["objects"]:
            for kind, url in o.get("urls", {}).items():
                path = os.path.join(a.download, f"{o['id']}.{kind}")
                with urllib.request.urlopen(url, timeout=60) as r, open(path, "wb") as f:
                    f.write(r.read())
                print("  saved", path)
    return 0 if job["status"] == "done" else 1


if __name__ == "__main__":
    sys.exit(main())
