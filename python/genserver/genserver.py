#!/usr/bin/env python3
"""PopBlocks generation server: Unity -> HTTP -> AI models -> object files -> Unity.

  python genserver.py --gpu 0            # GPU machine: "photoreal" (FLUX.2 klein + TRELLIS, Claude art direction)
  python genserver.py --gpu 2            # the same on GPU 2 (numbers as in nvidia-smi; --list-gpus shows them)
  python genserver.py                    # no GPU: "claude" shape programs and the mock modes
  python genserver.py --mock             # every request uses the mock generator (no key, no GPU)
  python genserver.py --host 0.0.0.0     # reachable from other devices (no login: prefer an SSH tunnel)

Claude API key: set the ANTHROPIC_API_KEY environment variable (or --api-key-file key.txt).
Standard library only (Python 3.8+). See docs/PIPELINE.md for the protocol.

Endpoints (JSON):
  GET  /health          server info and which modes work on this machine
  POST /jobs            start a generation job          -> {"job_id": "j0001", "reply": "genserver got the prompt ...", ...}
  GET  /jobs/<id>       job status + one entry per object (poll this about once a second)
  GET  /jobs            the 20 most recent jobs
  GET  /files/<name>    a generated file (.json shape program, .glb mesh, .png image)
"""
import argparse
import importlib.util
import itertools
import json
import os
import queue
import re
import shutil
import subprocess
import sys
import threading
import time
import traceback
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import pipeline
from claude_api import DEFAULT_MODEL, ClaudeClient

HERE = os.path.dirname(os.path.abspath(__file__))
CONTENT_TYPES = {".json": "application/json", ".glb": "model/gltf-binary", ".png": "image/png",
                 ".obj": "text/plain", ".mtl": "text/plain", ".log": "text/plain"}


def log(*a):
    print(time.strftime("%H:%M:%S"), *a, flush=True)


# ---------------------------------------------------------------------------- jobs

GPU_PACKAGES = ("torch", "diffusers", "transformers", "trimesh", "spconv")


def missing_gpu_packages(python):
    """FLUX / TRELLIS packages the given Python cannot find: [] = all there, None = the Python does not run."""
    if not os.path.isfile(python):
        return None
    code = "import importlib.util as u; print(','.join(m for m in %r if u.find_spec(m) is None))" % (GPU_PACKAGES,)
    try:
        r = subprocess.run([python, "-c", code], capture_output=True, text=True, timeout=60)
    except (OSError, subprocess.SubprocessError):
        return None
    if r.returncode != 0:
        return None
    return [m for m in r.stdout.strip().split(",") if m]


def gpu_list():
    """GPUs as nvidia-smi numbers them: [{"index", "name", "used", "total", "uuid"}] (memory in MiB), or None when
    nvidia-smi is missing or fails."""
    try:
        r = subprocess.run(["nvidia-smi", "--query-gpu=index,name,memory.used,memory.total,uuid",
                            "--format=csv,noheader,nounits"], capture_output=True, text=True, timeout=30)
    except (OSError, subprocess.SubprocessError):
        return None
    if r.returncode != 0:
        return None
    gpus = []
    for line in r.stdout.strip().splitlines():
        p = [x.strip() for x in line.split(",")]
        if len(p) >= 5:
            gpus.append({"index": p[0], "name": p[1], "used": p[2], "total": p[3], "uuid": p[4]})
    return gpus


def pick_gpu(value, gpus):
    """--gpu value -> (CUDA_VISIBLE_DEVICES value, nvidia-smi entry or None, error or None).
    Takes the number nvidia-smi shows ("1", also "cuda:1") or a GPU UUID. Without nvidia-smi the value is used as is."""
    v = (value or "").strip()
    if v.lower().startswith("cuda:"):
        v = v[5:]
    if "," in v:
        return None, None, f"--gpu {value}: give one GPU (FLUX and TRELLIS run one after the other on it)"
    if gpus is None:
        return v, None, None
    for g in gpus:
        if v in (g["index"], g["uuid"]):
            return v, g, None
    shown = "; ".join(f'{g["index"]} = {g["name"]}' for g in gpus) or "none"
    return None, None, f"--gpu {value}: nvidia-smi has no such GPU (it shows: {shown})"


def visible_gpus(python, gpu):
    """How many CUDA GPUs torch sees with CUDA_VISIBLE_DEVICES=gpu (None if it cannot tell)."""
    env = dict(os.environ, CUDA_VISIBLE_DEVICES=str(gpu), CUDA_DEVICE_ORDER="PCI_BUS_ID")
    try:
        r = subprocess.run([python, "-c", "import torch; print(torch.cuda.device_count())"], capture_output=True,
                           text=True, timeout=120, env=env)
        return int(r.stdout.strip().splitlines()[-1])
    except (OSError, subprocess.SubprocessError, ValueError, IndexError):
        return None


def find_fbx_converter(path):
    """
    The .glb -> .fbx tool: ("blender", path) for a Blender program, ("python", path) for a Python with bpy,
    ("assimp", path) for the assimp command line tool, or None.
    Without --blender: blender on PATH, else this Python if it has bpy. assimp is used only when named with --blender,
    because its .fbx files lose the link between material and texture (tested with assimp 5.3.1 and a TRELLIS-style .glb).
    """
    if path:
        path = os.path.expanduser(path)
        exe = shutil.which(path) or path
        if not os.path.isfile(exe):
            log(f"  --blender {path}: not found")
            return None
        if os.path.basename(exe).lower().startswith("blender"):
            return ("blender", exe)
        if os.path.basename(exe).lower().startswith("assimp"):
            log("  warning: assimp .fbx files lose the texture link (objects show plain colours in Unity); "
                "prefer Blender or --no-fbx (.glb with glTFast)")
            return ("assimp", exe)
        r = subprocess.run([exe, "-c", "import bpy"], capture_output=True, text=True, timeout=120)
        if r.returncode != 0:
            log(f"  --blender {path}: this Python has no bpy module ({(r.stderr or '').strip().splitlines()[-1:]})")
            return None
        return ("python", exe)
    exe = shutil.which("blender")
    if exe:
        return ("blender", exe)
    if importlib.util.find_spec("bpy") is not None:
        return ("python", sys.executable)
    return None


class Job:
    def __init__(self, job_id, req, types):
        self.id, self.req, self.types = job_id, req, types
        self.lock = threading.Lock()
        self.status, self.message, self.error = "queued", "waiting for the worker", None
        self.cancelled, self.proc = False, None   # POST /cancel; the FLUX / TRELLIS process running for it
        self.title, self.env = None, None
        self.created, self.started, self.finished = time.time(), None, None
        self.usage = None
        self.notes = []
        self.scene_files = {}
        self.objects = {t["id"]: {"id": t["id"], "role": t.get("role") or "", "cells": [pipeline.cell_name(*rc) for rc in t["cells"]],
                                  "status": "pending", "kind": None, "label": "", "prompt": "", "image_prompt": "",
                                  "height_m": None, "files": {}, "stage": None, "error": None, "warnings": [],
                                  "seconds": None, "cached": False}
                        for t in types}

    def obj(self, tid):
        with self.lock:
            return dict(self.objects[tid])

    def update_obj(self, tid, **kw):
        with self.lock:
            o = self.objects[tid]
            files = kw.pop("files", None)
            if files:
                o["files"] = {**o["files"], **files}
            o.update(kw)
        if kw.get("status") in ("done", "error"):
            log(f"[{self.id}] {tid}: {kw['status']}" + (f" ({kw.get('error')})" if kw.get("error") else
                                                       f" {o.get('label', '')}" + (" [cache]" if o.get("cached") else "")))

    def set_message(self, msg):
        with self.lock:
            self.message = msg
        log(f"[{self.id}] {msg}")

    def set_scene(self, plan):
        with self.lock:
            self.title = plan.get("title")
            self.env = plan.get("env")
            self.scene_description = plan.get("scene_description")

    def set_env(self, env):
        """Floor / wall colours measured in the layout mode's scene photo (they replace the planned ones)."""
        with self.lock:
            self.env = {**(self.env or {}), **{k: v for k, v in (env or {}).items() if v}}

    def set_scene_file(self, kind, name):
        with self.lock:
            self.scene_files[kind] = name

    def note(self, text):
        with self.lock:
            self.notes.append(text)
        log(f"[{self.id}] note: {text}")

    def cancel(self):
        """Stops this job: a queued one is never started; a running one has its FLUX / TRELLIS process ended and stops
        at its next step (pipeline.Cancelled). Objects not made yet become 'cancelled'."""
        self.cancelled = True
        p = self.proc
        if p is not None and p.poll() is None:
            p.terminate()
            threading.Timer(5.0, lambda: p.poll() is None and p.kill()).start()
        if self.status == "queued":
            self.end_cancelled()

    def end_cancelled(self):
        with self.lock:
            self.status, self.error = "cancelled", "cancelled by the client"
            for o in self.objects.values():
                if o["status"] not in ("done", "error"):
                    o["status"], o["stage"], o["error"] = "cancelled", None, "cancelled by the client"
            self.finished = time.time()
        self.set_message("cancelled" + (f" after {self.finished - self.started:.0f} s" if self.started else " before it started"))

    def to_dict(self, base_url=""):
        with self.lock:
            objs = []
            for t in self.types:
                o = dict(self.objects[t["id"]])
                o["urls"] = {k: base_url + "/files/" + v for k, v in o["files"].items()}
                objs.append(o)
            done = sum(o["status"] in ("done", "error", "cancelled") for o in objs)
            end = self.finished or time.time()
            return {"job_id": self.id, "request_id": self.req.get("request_id"), "run": self.req.get("run_name"),
                    "status": self.status, "engine": self.req.get("engine"),
                    "mode": self.req["mode"], "prompt": self.req["prompt"],
                    "title": self.title, "env": self.env, "scene_description": getattr(self, "scene_description", None),
                    "cell_size": self.req["cell_size"], "max_height": self.req["max_height"],
                    "scene_files": dict(self.scene_files),
                    "scene_urls": {k: base_url + "/files/" + v for k, v in self.scene_files.items()},
                    "notes": list(self.notes), "message": self.message, "error": self.error,
                    "progress": {"done": done, "total": len(objs)}, "objects": objs, "usage": self.usage,
                    "elapsed_s": round(end - (self.started or self.created), 1) if self.started else 0.0}


class Server:
    """Shared state: config, cache, job list and the single worker thread."""

    def __init__(self, a):
        self.a = a
        self.out_dir = os.path.abspath(a.out)
        self.files_dir = os.path.join(self.out_dir, "files")
        self.plans_dir = os.path.join(self.out_dir, "plans")
        self.logs_dir = os.path.join(self.out_dir, "logs")
        # One folder per prompt + board layout: <out>/runs/<prompt>__<n>blocks-<layout code>/, holding the pictures
        # (layout drawing, scene photo, crops, object pictures) and the 3D files (.glb, .fbx), all named <message id>_...
        # Only the 3D files (.fbx, or .glb / .json without Blender) are sent to Unity.
        self.runs_dir = os.path.abspath(a.runs_out) if a.runs_out else os.path.join(self.out_dir, "runs")
        os.makedirs(self.runs_dir, exist_ok=True)
        self.fbx = None if a.no_fbx else find_fbx_converter(a.blender)   # ("blender" | "python", path) or None
        self.fbx_script = os.path.join(HERE, "glb_to_fbx.py")
        for d in (self.files_dir, self.plans_dir, self.logs_dir):
            os.makedirs(d, exist_ok=True)
        self.blockstage_dir = os.path.abspath(a.blockstage)
        models = os.path.join(self.blockstage_dir, "models")
        # FLUX / TRELLIS python: --trellis-python, else models/.venv if it exists, else the Python running this
        # server (setup_trellis.sh installs the packages straight into the current Python, e.g. in a Docker container)
        venv_python = os.path.join(models, ".venv", "bin", "python")
        self.trellis_python = a.trellis_python or (venv_python if os.path.isfile(venv_python) else sys.executable)
        self.trellis_missing = missing_gpu_packages(self.trellis_python) if a.gpu else []
        # checked once at start: torch must see the GPU (a container can lose it, or --gpu can name a missing one)
        self.gpu_count = visible_gpus(self.trellis_python, a.gpu) if a.gpu and self.trellis_missing == [] else None
        # absolute: the scripts run with their own folder as the working directory, so a relative path given on the
        # command line (--trellis-script ../blockstage/models/run_trellis2.py) would point to the wrong place there
        self.trellis_script = os.path.abspath(a.trellis_script) if a.trellis_script else os.path.join(models, "run_trellis.py")
        self.flux_script = os.path.abspath(a.flux_script) if a.flux_script else os.path.join(HERE, "flux_image.py")
        self.gpu = a.gpu
        self.gpu_name = (a.gpu_info or {}).get("name", "")
        self.parallel = a.parallel
        self.mock_delay = a.mock_delay
        self.check_images = not a.no_check_images
        self.client = ClaudeClient(backend=a.claude_backend, model=a.model, effort=a.effort,
                                   api_key=self._read_key(a.api_key_file), api_base=a.api_base,
                                   max_tokens=a.max_tokens, cwd=self.blockstage_dir, log=log)
        self.gen = self.shapes = None
        self.jobs, self.order = {}, []
        self.jobs_lock = threading.Lock()
        self.counter = itertools.count(1)
        self.queue = queue.Queue()
        self.cancel_early = set()   # message ids cancelled before their request arrived
        threading.Thread(target=self._worker, daemon=True).start()

    @staticmethod
    def _read_key(path):
        if not path:
            return None
        with open(path, encoding="utf-8") as f:
            return f.read().strip()

    # -------- cache / files
    def cache_get(self, key):
        meta = self.load_json(os.path.join(self.files_dir, key + ".meta.json"))
        if meta and all(os.path.isfile(os.path.join(self.files_dir, f)) for f in meta.get("files", {}).values()):
            return meta
        return None

    def cache_put(self, key, meta):
        self.save_json(os.path.join(self.files_dir, key + ".meta.json"), meta)

    @staticmethod
    def load_json(path):
        try:
            with open(path, encoding="utf-8") as f:
                return json.load(f)
        except (OSError, ValueError):
            return None

    @staticmethod
    def save_json(path, data):
        tmp = path + ".tmp"
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump(data, f, ensure_ascii=False, indent=1)
        os.replace(tmp, path)

    def style_of(self, job_id):
        """Plan of an earlier job (title, env, palette, objects) to keep a scene's style."""
        if not job_id:
            return None
        job = self.jobs.get(job_id)
        if job is None:
            return None
        return self.load_json(os.path.join(self.plans_dir, pipeline.plan_key(job.req["prompt"], job.req) + ".json"))

    def engine(self, mode):
        """What makes the 3D objects in this mode, as Unity labels the scene."""
        if mode in ("photoreal", "layout"):
            return "TRELLIS.2" if os.path.basename(self.trellis_script) == "run_trellis2.py" else "TRELLIS"
        return {"claude": "Claude shapes", "mock": "mock", "mock_glb": "mock"}.get(mode, mode)

    # -------- modes
    def modes(self):
        ok, why = self.client.available()
        if not self.gpu:
            gpu_ok, gpu_why = False, "start with --gpu 0 on the GPU machine"
        elif self.trellis_missing is None:
            gpu_ok, gpu_why = False, f"cannot run {self.trellis_python} (see blockstage/models/setup_trellis.sh)"
        elif self.gpu_count == 0:
            gpu_ok, gpu_why = False, (f"torch sees no CUDA GPU with CUDA_VISIBLE_DEVICES={self.gpu} "
                                      f"(check nvidia-smi in the container, and --gpu)")
        elif self.trellis_missing:
            gpu_ok, gpu_why = False, (f"{self.trellis_python} has no {', '.join(self.trellis_missing)} "
                                      f"(run blockstage/models/setup_trellis.sh with this Python)")
        else:
            name = f" ({self.gpu_name})" if self.gpu_name else ""
            gpu_ok, gpu_why = True, f"GPU {self.gpu}{name}, {self.trellis_python}, {os.path.basename(self.trellis_script)}"
        return {"photoreal": {"ok": gpu_ok, "info": gpu_why + ("" if ok else "; prompts from templates (no Claude)")},
                "layout": {"ok": gpu_ok, "info": "scene photo from the board layout; " + gpu_why +
                           ("" if ok else ("; object list from a template list (no Claude)" if self.a.plan == "list" else "; labels from the block roles (no Claude)"))},
                "claude": {"ok": ok, "info": why},
                "mock": {"ok": True, "info": "fake shape programs, no AI"},
                "mock_glb": {"ok": True, "info": "fake GLB files, no AI"}}

    # -------- jobs
    def submit(self, body):
        req = normalise_request(body, self.a)
        if req["mode"] == "layout":   # how blocks are drawn for FLUX: flat squares (default) or cubes
            req["layout_marker"] = str(body.get("layout_marker") or self.a.layout_marker)
        req["plan_mode"] = self.a.plan   # list (object list from the prompt first) or roles (from the blocks' roles)
        req["engine"] = self.engine(req["mode"])   # shown in Unity next to the scene: TRELLIS / TRELLIS.2 / ...
        req["list_model"] = self.a.list_model or None   # Claude model for the object list
        types = derive_types(req)
        if not types:
            raise ValueError("nothing to generate: no block types in 'types' or 'blocks'")
        job_id = "j%04d" % next(self.counter)
        if not req.get("request_id"):
            req["request_id"] = job_id   # clients that send no message id
        req["run_name"] = pipeline.run_name(req)
        os.makedirs(os.path.join(self.runs_dir, req["run_name"]), exist_ok=True)
        job = Job(job_id, req, types)
        with self.jobs_lock:
            self.jobs[job_id] = job
            self.order.append(job_id)
            early = req["request_id"] in self.cancel_early   # cancelled before this request arrived
            self.cancel_early.discard(req["request_id"])
        if early:
            job.cancel()
            log(f"[{job_id}] message {req['request_id']} was cancelled before it arrived: not started")
            return job
        self.queue.put(job)
        log(f"[{job_id}] queued: message {req['request_id']}, mode={req['mode']} prompt={req['prompt']!r} "
            f"types={[t['id'] for t in types]}")
        return job

    def cancel(self, request_id=None, job_id=None):
        """POST /cancel: the jobs of a message (and its follow-ups, <message id>-1 ...) or one job id. A message with no
        job yet is remembered, so its request is not started when it arrives. Returns the job ids found."""
        found = []
        with self.jobs_lock:
            for jid in self.order:
                job = self.jobs[jid]
                rid = job.req.get("request_id") or ""
                if (job_id and jid == job_id) or (request_id and (rid == request_id or rid.startswith(request_id + "-"))):
                    found.append(job)
            if not found and request_id:
                self.cancel_early.add(request_id)
                if len(self.cancel_early) > 200:
                    self.cancel_early.pop()
        for job in found:
            if job.status in ("queued", "running"):
                job.cancel()
        return [j.id for j in found]

    def _worker(self):
        while True:
            job = self.queue.get()
            if job.cancelled:   # cancelled while it waited
                continue
            job.status, job.started = "running", time.time()
            before = dict(self.client.usage)
            try:
                pipeline.run_job(self, job)
                if job.cancelled:   # cancelled after its last step
                    raise pipeline.Cancelled()
                failed = [o for o in job.objects.values() if o["status"] == "error"]
                job.status = "error" if failed and len(failed) == len(job.objects) else "done"
                if job.status == "error":
                    job.error = failed[0]["error"]
                took = f" in {time.time() - job.started:.0f} s"
                job.set_message(("finished" if job.status == "done" else "failed") + took)
            except pipeline.Cancelled:
                job.end_cancelled()
            except Exception as e:
                if job.cancelled:   # an error caused by stopping its process
                    job.end_cancelled()
                    job.usage = {k: self.client.usage[k] - before.get(k, 0) for k in self.client.usage}
                    continue
                traceback.print_exc()
                job.status, job.error = "error", f"{type(e).__name__}: {e}"
                for o in job.objects.values():
                    if o["status"] not in ("done", "error"):
                        o["status"], o["error"] = "error", job.error
                job.set_message("failed: " + job.error)
            job.usage = {k: self.client.usage[k] - before.get(k, 0) for k in self.client.usage}
            job.finished = time.time()


def clean_id(value, limit=48):
    """A message id from the client (Unity), safe for file names: letters, digits, - and _ only. None if empty."""
    text = re.sub(r"[^A-Za-z0-9_\-]", "", str(value or ""))[:limit]
    return text or None


def normalise_request(body, a):
    if not isinstance(body, dict):
        raise ValueError("body must be a JSON object")
    prompt = str(body.get("prompt") or "").strip()
    if not prompt:
        raise ValueError("'prompt' is required")
    mode = "mock" if a.mock and body.get("mode") != "mock_glb" else (body.get("mode") or a.default_mode)
    mode = pipeline.MODE_ALIASES.get(mode, mode)
    if mode not in pipeline.MODES:
        raise ValueError(f"unknown mode {mode!r}; use one of {', '.join(pipeline.MODES)}")
    req = {"prompt": prompt, "mode": mode,
           "rows": int(body.get("rows") or 6), "cols": int(body.get("cols") or 4),
           "cell_size": float(body.get("cell_size") or 0.6), "max_height": float(body.get("max_height") or 1.8),
           "blocks": [], "types": body.get("types") or [], "model": body.get("model") or None,
           "seed": int(body.get("seed") or 0), "no_cache": bool(body.get("no_cache")),
           "style_of": body.get("style_of") or None,
           "request_id": clean_id(body.get("request_id"))}
    for b in body.get("blocks") or []:
        bid = str(b.get("id") or "")
        if bid and bid != "?":
            req["blocks"].append({"row": int(b["row"]), "col": int(b["col"]), "id": bid})
    if not (0.05 <= req["cell_size"] <= 10 and 0.05 <= req["max_height"] <= 20):
        raise ValueError("cell_size / max_height out of range")
    return req


def derive_types(req):
    """One entry per block type: from 'types' if given, else the distinct ids on the board."""
    cells = {}
    for b in req["blocks"]:
        cells.setdefault(b["id"], []).append((b["row"], b["col"]))
    out, seen = [], set()
    src = req["types"] or [{"id": i} for i in cells]
    for t in src:
        tid = str(t.get("id") or "").strip()
        if not tid or tid == "?" or tid in seen or not re.match(r"^[A-Za-z0-9_.\-]{1,32}$", tid):
            continue
        seen.add(tid)
        out.append({"id": tid, "role": str(t.get("role") or "").strip(), "prompt": str(t.get("prompt") or "").strip(),
                    "cells": sorted(cells.get(tid, []))})
    return out


# ---------------------------------------------------------------------------- HTTP

class Handler(BaseHTTPRequestHandler):
    server_version = "PopBlocksGen/1"
    srv = None  # set in main

    def log_message(self, fmt, *args):  # quieter than the default; polling would flood the log
        if self.srv.a.verbose:
            log("http", fmt % args)

    def _send(self, code, data, ctype="application/json"):
        body = data if isinstance(data, bytes) else json.dumps(data, ensure_ascii=False).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", ctype + ("; charset=utf-8" if ctype.startswith(("application/json", "text/")) else ""))
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Access-Control-Allow-Origin", "*")
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(body)

    def _arrived(self, extra=""):
        """Prints each request as it arrives, so this window shows that Unity reached the server.
        Job polls (about once a second) are printed once per job, file downloads only with --verbose."""
        path = self.path.split("?", 1)[0]
        who = self.client_address[0]
        m = re.match(r"^/jobs/(j\d+)$", path)
        if m and self.command == "GET":
            polled = self.srv.__dict__.setdefault("polled", set())
            if m.group(1) not in polled:
                polled.add(m.group(1))
                log(f"<- {who} is checking job {m.group(1)} (polls about once a second; not printed again)")
            elif self.srv.a.verbose:
                log(f"<- GET {path} from {who}")
            return
        if path.startswith("/files/") and not self.srv.a.verbose:
            return
        log(f"<- {self.command} {path} from {who}{extra}")

    def _base(self):
        host = self.headers.get("Host") or f"127.0.0.1:{self.srv.a.port}"
        return "http://" + host

    def do_OPTIONS(self):
        self.send_response(204)
        self.send_header("Access-Control-Allow-Origin", "*")
        self.send_header("Access-Control-Allow-Methods", "GET, POST, OPTIONS")
        self.send_header("Access-Control-Allow-Headers", "Content-Type")
        self.end_headers()

    def do_GET(self):
        self._arrived()
        path = self.path.split("?", 1)[0]
        s = self.srv
        if path in ("/", "/health"):
            return self._send(200, {"ok": True, "server": "PopBlocks genserver", "protocol": 1,
                                    "default_mode": "mock" if s.a.mock else s.a.default_mode,
                                    "modes": s.modes(), "model": s.client.model,
                                    "claude_backend": s.client.backend, "queue": s.queue.qsize(),
                                    "engine": s.engine("layout"), "cancel": True})
        if path == "/jobs":
            with s.jobs_lock:
                ids = s.order[-20:][::-1]
            return self._send(200, {"jobs": [s.jobs[i].to_dict(self._base()) for i in ids]})
        m = re.match(r"^/jobs/(j\d+)$", path)
        if m:
            job = s.jobs.get(m.group(1))
            return self._send(200, job.to_dict(self._base())) if job else self._send(404, {"error": "no such job"})
        m = re.match(r"^/files/([A-Za-z0-9_.\-]+)$", path)
        if m and ".." not in m.group(1):
            fp = os.path.join(s.files_dir, m.group(1))
            if os.path.isfile(fp):
                with open(fp, "rb") as f:
                    return self._send(200, f.read(), CONTENT_TYPES.get(os.path.splitext(fp)[1], "application/octet-stream"))
        return self._send(404, {"error": "not found"})

    def do_POST(self):
        path = self.path.split("?", 1)[0]
        m = re.match(r"^/jobs/(j\d+)/cancel$", path)
        if path == "/cancel" or m:
            return self._cancel(m.group(1) if m else None)
        if path != "/jobs":
            return self._send(404, {"error": "not found"})
        try:
            n = int(self.headers.get("Content-Length") or 0)
            self._arrived(f" ({n} bytes)")
            body = json.loads(self.rfile.read(n).decode("utf-8")) if n else {}
            if isinstance(body, dict):
                log(f"   prompt {body.get('prompt')!r}, mode {body.get('mode')}, "
                    f"{len(body.get('blocks') or [])} block(s) on the board, {len(body.get('types') or [])} type(s) asked")
            job = self.srv.submit(body)
            d = job.to_dict(self._base())
            # A readable answer that Unity prints in its Console, so the link can be checked (e.g. with --mock)
            ids = [t["id"] for t in job.types]
            d["reply"] = (f"genserver got message {job.req['request_id']} with the prompt {job.req['prompt']!r}: "
                          f"job {job.id}, mode {job.req['mode']}, "
                          f"{len(ids)} object type(s): {', '.join(ids)}"
                          + (" (mock: fake objects, no AI)" if job.req["mode"] in ("mock", "mock_glb") else "")
                          + f". Files: out/runs/{job.req['run_name']}/")
            log(f"[{job.id}] reply to {self.client_address[0]}: {d['reply']}")
            return self._send(200, d)
        except (ValueError, KeyError, TypeError) as e:
            log(f"   rejected: {e}")
            return self._send(400, {"error": str(e)})


    def _cancel(self, job_id):
        """POST /cancel {"request_id": "<message id>"} (or {"job_id": ...}), or POST /jobs/<job id>/cancel."""
        try:
            n = int(self.headers.get("Content-Length") or 0)
            self._arrived(f" ({n} bytes)")
            body = json.loads(self.rfile.read(n).decode("utf-8")) if n else {}
            if not isinstance(body, dict):
                raise ValueError("send a JSON object")
            rid = clean_id(body.get("request_id")) if body.get("request_id") else None
            job_id = job_id or body.get("job_id")
            if not rid and not job_id:
                raise ValueError("cancel needs request_id or job_id")
            ids = self.srv.cancel(rid, job_id)
            log(f"   cancel {rid or job_id} from {self.client_address[0]}: " +
                (", ".join(ids) if ids else "no job yet (it is not started when it arrives)"))
            return self._send(200, {"ok": True, "request_id": rid, "jobs": ids})
        except (ValueError, TypeError) as e:
            return self._send(400, {"error": str(e)})


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--host", default="127.0.0.1", help="0.0.0.0 = reachable from other devices on the network")
    ap.add_argument("--port", type=int, default=8765)
    ap.add_argument("--out", default=os.path.join(HERE, "out"), help="where files, plans and logs go")
    ap.add_argument("--plan", choices=["list", "roles"], default="list",
                    help="list (default): Claude first lists as many objects as there are block types from the prompt "
                         "alone, and each item goes on a block by where it stands; roles: one object per block type "
                         "from its role hint (the older plan)")
    ap.add_argument("--layout-marker", choices=["flat", "cube"], default="flat",
                    help="layout mode: draw each block as a flat square on the floor (default) or as a cube")
    ap.add_argument("--runs-out", default=None, help="one folder per prompt + layout with pictures and 3D files (default: <out>/runs)")
    ap.add_argument("--blender", default=None,
                    help="for .glb -> .fbx: a Blender program (blender), a Python with the bpy module, or assimp (textures get lost) "
                         "(default: blender on PATH, else this Python if it has bpy)")
    ap.add_argument("--no-fbx", action="store_true", help="send .glb / .json to Unity instead of .fbx")
    ap.add_argument("--default-mode", default=None, choices=pipeline.MODES,
                    help="mode when a request names none (default: photoreal with --gpu, else claude)")
    ap.add_argument("--mock", action="store_true", help="answer every request with the mock generator")
    ap.add_argument("--claude-backend", default="api", choices=("api", "cli"),
                    help="api = Claude API with ANTHROPIC_API_KEY (default); cli = logged-in `claude` command")
    ap.add_argument("--model", default=DEFAULT_MODEL,
                    help=f"Claude model for planning and the other calls (default {DEFAULT_MODEL}; with --claude-backend "
                         "cli the CLI's own default unless set). Short names work: sonnet, opus, haiku")
    ap.add_argument("--list-model", default="sonnet",
                    help="Claude model for the object list (step 1, a light call): default sonnet; '' = the same as "
                         "--model (or the model a request names)")
    ap.add_argument("--effort", default="medium", help="low / medium / high ('' = model default)")
    ap.add_argument("--max-tokens", type=int, default=16000)
    ap.add_argument("--api-key-file", default=None, help="file with the API key (instead of ANTHROPIC_API_KEY)")
    ap.add_argument("--api-base", default="https://api.anthropic.com")
    ap.add_argument("--parallel", type=int, default=4, help="objects modelled at the same time (Claude calls)")
    ap.add_argument("--blockstage", default=os.path.join(HERE, "..", "blockstage"))
    ap.add_argument("--gpu", default=os.environ.get("CUDA_VISIBLE_DEVICES", ""),
                    help="which GPU runs FLUX / TRELLIS (photoreal, layout): its number in nvidia-smi, e.g. --gpu 2, "
                         "or its UUID (default: $CUDA_VISIBLE_DEVICES; none = no GPU modes)")
    ap.add_argument("--list-gpus", action="store_true", help="print the GPUs (numbers as --gpu takes them) and exit")
    ap.add_argument("--trellis-python", default=None,
                    help="Python with FLUX / TRELLIS installed (default: blockstage/models/.venv/bin/python "
                         "if it exists, else the Python running genserver)")
    ap.add_argument("--trellis-script", default=None,
                    help="image->3D script, default blockstage/models/run_trellis.py (TRELLIS v1); "
                         "blockstage/models/run_trellis2.py for TRELLIS.2 (see setup_trellis2.sh)")
    ap.add_argument("--flux-script", default=None, help="default: genserver/flux_image.py")
    ap.add_argument("--mock-delay", type=float, default=1.0, help="seconds per mock object (to see progress)")
    ap.add_argument("--no-check-images", action="store_true", help="photoreal: skip Claude's check of the object photos")
    ap.add_argument("--verbose", action="store_true")
    a = ap.parse_args()
    a.gpu_info = None
    if a.list_gpus or a.gpu:
        gpus = gpu_list()
        if a.list_gpus:
            if gpus is None:
                print("nvidia-smi is missing or failed: no GPU list")
            for g in gpus or []:
                print(f'--gpu {g["index"]}   {g["name"]}   {g["used"]} / {g["total"]} MiB in use   {g["uuid"]}')
            return
        a.gpu, a.gpu_info, err = pick_gpu(a.gpu, gpus)
        if err:
            log("error: " + err)
            sys.exit(2)
    if a.default_mode is None:
        a.default_mode = "photoreal" if a.gpu else "claude"

    srv = Server(a)
    Handler.srv = srv
    httpd = ThreadingHTTPServer((a.host, a.port), Handler)
    httpd.daemon_threads = True
    log(f"PopBlocks genserver on http://{a.host}:{a.port}   (out: {srv.out_dir})")
    if a.gpu_info:
        g = a.gpu_info
        log(f"  GPU {g['index']}: {g['name']}, {g['used']} / {g['total']} MiB in use (numbered as in nvidia-smi)")
        try:
            if float(g["used"]) > 0.5 * float(g["total"]):
                log("  warning: more than half of this GPU's memory is in use by other processes; FLUX / TRELLIS may "
                    "run out of memory (pick another one with --gpu, see --list-gpus)")
        except ValueError:
            pass
    elif a.gpu:
        log(f"  GPU {a.gpu} (nvidia-smi not found, so not checked)")
    for name, m in srv.modes().items():
        log(f"  mode {name:<13} {'OK ' if m['ok'] else 'off'}  {m['info']}")
    if a.mock:
        log("  --mock: every request is answered by the mock generator")
    log("  objects: " + ("object list from the prompt first, one item per block type, placed by where the blocks stand"
                         f" (list model: {srv.client.resolve_model(a.list_model) or 'same as --model'})"
                         if a.plan == "list" else "one per block type from its role hint (--plan roles)"))
    log(f"  pictures and 3D files, one folder per prompt + layout: {srv.runs_dir}")
    if srv.fbx:
        log(f"  FBX: {srv.fbx[0]} {srv.fbx[1]}  (3D files go to Unity as .fbx)")
    else:
        log("  FBX: off (" + ("--no-fbx" if a.no_fbx else "no Blender found: pass --blender <blender | python with bpy>")
            + "); 3D files go to Unity as .glb / .json")
    log("  waiting for requests; each one is printed here as  <- METHOD /path from <address>")
    try:
        httpd.serve_forever()
    except KeyboardInterrupt:
        log("bye")


if __name__ == "__main__":
    main()
