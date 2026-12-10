#!/usr/bin/env python
"""
Minimal CLI for Microsoft TRELLIS.2-4B (image-to-3D) -> textured GLB.
Separate from run_trellis.py (TRELLIS v1): its own repository (models/TRELLIS.2, from setup_trellis2.sh) and its own
settings, with the same command line and the same JSON lines, so genserver can use either one:

  python3 genserver.py --gpu 0 --host 0.0.0.0 --no-fbx --trellis-script ../blockstage/models/run_trellis2.py

  CUDA_VISIBLE_DEVICES=0 python3 run_trellis2.py --image in.png --out out/y.glb [--seed 0]
  CUDA_VISIBLE_DEVICES=0 python3 run_trellis2.py --jobs jobs.json
      jobs.json = [{"image": "in.png", "out": "b.glb", "seed": 3}, ...]
  TRELLIS.2 has no text-to-3D: a {"text": ...} job is answered with ok=false.

Settings: a flag, or else an environment variable (genserver passes its environment on, so
"TRELLIS2_PIPELINE=512 python3 genserver.py ..." changes the setting for the server's runs):
  --pipeline      TRELLIS2_PIPELINE   512 | 1024 | 1024_cascade (default, the model's own default) | 1536_cascade
  --decimate      TRELLIS2_DECIMATE   decimation_target of o_voxel.postprocess.to_glb (default 200000)
  --texture-size  TRELLIS2_TEXTURE    baked texture size (default 2048)
  --attn          TRELLIS2_ATTN       auto (default: flash-attn if it runs on this GPU, else PyTorch SDPA) |
                                      flash_attn | xformers | sdpa
  --rembg         TRELLIS2_REMBG      background removal for pictures without alpha: auto (default: RMBG-2.0 as the
                                      model asks, rembg u2net if RMBG-2.0 cannot load) | rmbg2 | u2net
  --low-vram      TRELLIS2_LOW_VRAM   auto (default: 1 on GPUs with less than 40 GB) | 0 (all models stay on the GPU)
                                      | 1 (TRELLIS.2's low-VRAM mode: each model is on the GPU only while it runs; costs
                                      a few seconds of copying). On a 32 GB RTX 5090, 1024_cascade with all models on the
                                      GPU ran out of memory after sampling (measured), hence auto. On "out of memory" a
                                      job is retried by itself: in low-VRAM mode if it was off, else with the 512
                                      pipeline (smaller mesh, less detail; "fallback_pipeline" in its JSON line).
  --model         TRELLIS2_MODEL      Hugging Face repo or local folder (default microsoft/TRELLIS.2-4B)
  TRELLIS2_REPO: the TRELLIS.2 checkout (default: TRELLIS.2 next to this file)
  --weights       TRELLIS2_WEIGHTS    a folder with the weights downloaded as plain folders (hf download ... --local-dir),
                                      used instead of the Hugging Face cache where they are there:
                                        <weights>/TRELLIS.2-4B/                   microsoft/TRELLIS.2-4B
                                        <weights>/TRELLIS-image-large/ckpts/...   microsoft/TRELLIS-image-large (decoder)
                                        <weights>/dinov3-vitl16-pretrain-lvd1689m/  facebook/dinov3-vitl16-pretrain-lvd1689m
                                        <weights>/RMBG-2.0/                       briaai/RMBG-2.0
                                      (the folder name is the repo name without its owner). Missing ones come from the
                                      Hugging Face cache as usual; the log says which is which.

One JSON line per job is printed on stdout (everything else goes to stderr), with the fields of run_trellis.py:
  {"index", "mode", "input", "out", "seed", "ok", "load_s", "gen_s", "export_s", "peak_vram_gb",
   "vertices", "faces", "textured"}  plus  "pipeline", "attn", "rembg", "low_vram" (and "fallback_pipeline",
   "oom_peak_gb" after running out of GPU memory).

GPU memory: CuMesh (mesh simplification and remeshing in the export) allocates GPU memory with cudaMalloc itself,
outside PyTorch's memory cache. PyTorch keeps the memory it used for sampling reserved, so before this script gave it
back (torch.cuda.empty_cache) between sampling and export, a large object failed with "[CuMesh] CUDA error ... out of
memory" although the GPU had room. That failed cudaMalloc also stayed behind as CUDA's last error, which PyTorch then
reported at its first step of the NEXT object ("AcceleratorError: CUDA error: out of memory"), so one big object cost
two. After a failure the script now clears that error (cuda_ok) before the next object.
  gen_s    = background removal + conditioning + sampling + decoding (pipeline.run)
  export_s = mesh simplification, remeshing, UV unwrapping, texture baking and the GLB write
"""
import argparse
import contextlib
import gc
import importlib
import importlib.machinery
import json
import os
import sys
import time
import traceback
import types

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.environ.get("TRELLIS2_REPO") or os.path.join(HERE, "TRELLIS.2")
PIPELINES = ("512", "1024", "1024_cascade", "1536_cascade")
ATTNS = ("auto", "flash_attn", "xformers", "sdpa")
REMBGS = ("auto", "rmbg2", "u2net")


def env(name, default):
    return os.environ.get(name) or default


def parse_args():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--image", help="input image path")
    p.add_argument("--out", help="output .glb path")
    p.add_argument("--jobs", help='JSON file: list of {"image": ..., "out": ..., ["seed": int]}')
    p.add_argument("--text", help=argparse.SUPPRESS)
    p.add_argument("--seed", type=int, default=0, help="default seed (a job's own 'seed' wins)")
    p.add_argument("--pipeline", default=env("TRELLIS2_PIPELINE", "1024_cascade"))
    p.add_argument("--decimate", type=int, default=int(env("TRELLIS2_DECIMATE", "200000")))
    p.add_argument("--texture-size", type=int, default=int(env("TRELLIS2_TEXTURE", "2048")))
    p.add_argument("--attn", default=env("TRELLIS2_ATTN", "auto"))
    p.add_argument("--rembg", default=env("TRELLIS2_REMBG", "auto"))
    p.add_argument("--low-vram", choices=("auto", "0", "1"), default=env("TRELLIS2_LOW_VRAM", "auto"))
    p.add_argument("--model", default=env("TRELLIS2_MODEL", "microsoft/TRELLIS.2-4B"))
    p.add_argument("--weights", default=env("TRELLIS2_WEIGHTS", ""),
                   help="folder with the weights as plain folders (see the top of this file)")
    p.add_argument("--verbose", action="store_true", help="show TRELLIS.2 progress output on stderr")
    a = p.parse_args()
    for name, value, allowed in (("--pipeline", a.pipeline, PIPELINES), ("--attn", a.attn, ATTNS),
                                 ("--rembg", a.rembg, REMBGS)):
        if value not in allowed:
            p.error(f"{name} {value!r}: use one of {', '.join(allowed)}")
    if a.text:
        p.error("TRELLIS.2 has no text-to-3D (use run_trellis.py for --text)")
    if a.jobs:
        if a.image or a.out:
            p.error("--jobs cannot be combined with --image/--out")
        with open(a.jobs) as f:
            jobs = json.load(f)
    else:
        if not a.image or not a.out:
            p.error("need --image and --out (or use --jobs)")
        jobs = [{"image": a.image, "out": a.out}]
    for i, j in enumerate(jobs):
        if not isinstance(j, dict) or ("text" in j) == ("image" in j) or "out" not in j:
            p.error(f'job {i}: needs exactly one of "text"/"image" and an "out"')
    return a, jobs


# ------------------------------------------------------------------------------------------ attention

class SdpaVarlen:
    """The three flash-attn "varlen" functions TRELLIS.2's sparse attention calls, made with PyTorch SDPA.

    TRELLIS.2's dense attention has an SDPA backend, its sparse attention only flash-attn / xformers. flash-attn has
    to be compiled for the GPU (slow, and RTX 50xx support depends on the version) and xformers has no float32 kernels
    for RTX 50xx, so this stands in for flash-attn when it is missing. q/k/v rows are packed sequences
    [total, heads, channels] with cumulative lengths cu_seqlens; equal-length sequences are batched directly,
    others are padded and masked.
    """

    @staticmethod
    def _attend(q, k, v, cu_q, cu_k):
        import torch
        import torch.nn.functional as F
        lq = (cu_q[1:] - cu_q[:-1]).tolist()
        lk = (cu_k[1:] - cu_k[:-1]).tolist()
        n, heads = len(lq), q.shape[1]
        if n == 1 or (len(set(lq)) == 1 and len(set(lk)) == 1):
            Q = q.reshape(n, lq[0], heads, -1).transpose(1, 2)
            K = k.reshape(n, lk[0], heads, -1).transpose(1, 2)
            V = v.reshape(n, lk[0], heads, -1).transpose(1, 2)
            out = F.scaled_dot_product_attention(Q, K, V)                       # [n, H, L, Cv]
            return out.transpose(1, 2).reshape(q.shape[0], heads, -1)
        dev = q.device
        tq = torch.tensor(lq, device=dev)
        tk = torch.tensor(lk, device=dev)
        sq = torch.repeat_interleave(torch.arange(n, device=dev), tq)              # sequence of each row
        sk = torch.repeat_interleave(torch.arange(n, device=dev), tk)
        pq = torch.arange(q.shape[0], device=dev) - (torch.cumsum(tq, 0) - tq)[sq]  # position inside it
        pk = torch.arange(k.shape[0], device=dev) - (torch.cumsum(tk, 0) - tk)[sk]
        Q = q.new_zeros(n, max(lq), heads, q.shape[2])
        K = k.new_zeros(n, max(lk), heads, k.shape[2])
        V = v.new_zeros(n, max(lk), heads, v.shape[2])
        Q[sq, pq], K[sk, pk], V[sk, pk] = q, k, v
        keep = torch.arange(max(lk), device=dev)[None, :] < tk[:, None]             # [n, Lk] real keys
        out = F.scaled_dot_product_attention(Q.transpose(1, 2), K.transpose(1, 2), V.transpose(1, 2),
                                             attn_mask=keep[:, None, None, :])
        return out.transpose(1, 2)[sq, pq]

    @classmethod
    def flash_attn_varlen_qkvpacked_func(cls, qkv, cu_seqlens, max_seqlen=None, **_):
        q, k, v = qkv.unbind(dim=1)
        return cls._attend(q, k, v, cu_seqlens, cu_seqlens)

    @classmethod
    def flash_attn_varlen_kvpacked_func(cls, q, kv, cu_seqlens_q, cu_seqlens_k, max_seqlen_q=None,
                                        max_seqlen_k=None, **_):
        k, v = kv.unbind(dim=1)
        return cls._attend(q, k, v, cu_seqlens_q, cu_seqlens_k)

    @classmethod
    def flash_attn_varlen_func(cls, q, k, v, cu_seqlens_q, cu_seqlens_k, max_seqlen_q=None, max_seqlen_k=None, **_):
        return cls._attend(q, k, v, cu_seqlens_q, cu_seqlens_k)


@contextlib.contextmanager
def flash_attn_from_sdpa(enabled):
    """While TRELLIS.2 runs, "import flash_attn" gives SdpaVarlen's functions.

    The sparse attention functions run "import flash_attn" inside the function (only when the name is not a module
    global, and the import makes it a local name, so setting a global does not work). The stand-in is put into
    sys.modules only during pipeline.run, so other libraries never see a flash-attn that is not really there.
    """
    if not enabled:
        yield
        return
    shim = types.ModuleType("flash_attn")
    shim.__spec__ = importlib.machinery.ModuleSpec("flash_attn", None)
    for name in ("flash_attn_varlen_qkvpacked_func", "flash_attn_varlen_kvpacked_func", "flash_attn_varlen_func"):
        setattr(shim, name, getattr(SdpaVarlen, name))
    saved = sys.modules.get("flash_attn")
    sys.modules["flash_attn"] = shim
    try:
        yield
    finally:
        if saved is None:
            sys.modules.pop("flash_attn", None)
        else:
            sys.modules["flash_attn"] = saved


def flash_attn_runs():
    try:
        import flash_attn
    except Exception:
        print("flash-attn is not installed: using PyTorch SDPA", file=sys.stderr)
        return False
    try:
        import torch
        x = torch.randn(1, 8, 2, 64, device="cuda", dtype=torch.float16)
        flash_attn.flash_attn_func(x, x, x)
        torch.cuda.synchronize()
        return True
    except Exception as e:
        print(f"flash-attn does not run here ({type(e).__name__}: {e}): using PyTorch SDPA", file=sys.stderr)
        return False


def choose_attention(choice):
    """Set TRELLIS.2's attention environment variables (read when trellis2 is imported). Returns the backend."""
    if choice == "auto":
        choice = "flash_attn" if flash_attn_runs() else "sdpa"
    if choice == "sdpa":
        os.environ["ATTN_BACKEND"] = "sdpa"                 # dense attention: TRELLIS.2's own SDPA path
        os.environ["SPARSE_ATTN_BACKEND"] = "flash_attn"    # sparse attention: SdpaVarlen (flash_attn_from_sdpa)
    else:
        os.environ["ATTN_BACKEND"] = choice
        os.environ["SPARSE_ATTN_BACKEND"] = choice
    return choice


# ------------------------------------------------------------------------------------------ local weight folders

def local_weights(root, name, log=True):
    """'owner/repo[/sub/path]' -> <root>/repo[/sub/path] when that folder (or checkpoint <path>.json) exists."""
    if not root or not isinstance(name, str) or os.path.isabs(name) or os.path.exists(name) or name.count("/") < 1:
        return name
    parts = name.split("/")
    cand = os.path.join(root, *parts[1:])
    found = os.path.isdir(cand) or os.path.exists(cand + ".json")
    if log:
        print(f"weights: {name} -> " + (cand if found else f"not in {root}, from the Hugging Face cache"), file=sys.stderr)
    return cand if found else name


def use_local_weights(root):
    """Makes TRELLIS.2 load the models its pipeline.json names from root (see local_weights)."""
    models_mod = importlib.import_module("trellis2.models")
    original_load = models_mod.from_pretrained

    def load(path, **kw):   # checkpoints named by repo, e.g. the TRELLIS-image-large decoder
        return original_load(local_weights(root, path, log=not os.path.isabs(path)), **kw)

    models_mod.from_pretrained = load


def fix_dinov3(root=None):
    """TRELLIS.2's DINOv3 image encoder, made to work with this transformers version (and the local weight folder).

    TRELLIS.2 runs the encoder layers itself through model.layer, which is where transformers 4.x keeps them.
    transformers 5 keeps them in model.model.layer ("'DINOv3ViTModel' object has no attribute 'layer'"); the weights
    load the same either way. This uses whichever is there, with the same steps as TRELLIS.2's extract_features.
    """
    import torch.nn.functional as F
    try:
        features = importlib.import_module("trellis2.modules.image_feature_extractor")
    except ImportError:
        return
    dino = getattr(features, "DinoV3FeatureExtractor", None)
    if dino is None:
        return

    class DinoV3FeatureExtractor(dino):
        def __init__(self, model_name, *a, **kw):
            dino.__init__(self, local_weights(root, model_name) if root else model_name, *a, **kw)

        def extract_features(self, image):
            m = self.model
            layers = m.layer if hasattr(m, "layer") else m.model.layer
            image = image.to(m.embeddings.patch_embeddings.weight.dtype)
            hidden_states = m.embeddings(image, bool_masked_pos=None)
            position_embeddings = m.rope_embeddings(image)
            for layer_module in layers:
                hidden_states = layer_module(hidden_states, position_embeddings=position_embeddings)
            return F.layer_norm(hidden_states, hidden_states.shape[-1:])

    features.DinoV3FeatureExtractor = DinoV3FeatureExtractor


# ------------------------------------------------------------------------------------------ background removal

class U2NetRembg:
    """Background removal with the rembg package (u2net, the model TRELLIS v1 uses), in TRELLIS.2's BiRefNet shape."""

    def __init__(self, **_):
        from rembg import new_session
        self.session = new_session("u2net")

    def to(self, device):
        pass

    def cuda(self):
        pass

    def cpu(self):
        pass

    def __call__(self, image):
        from rembg import remove
        return remove(image.convert("RGB"), session=self.session).convert("RGBA")


def choose_rembg(choice, used, root=None):
    """Replace the BiRefNet class that TRELLIS.2's pipeline.json names, so RMBG-2.0 can fall back to u2net
    (and load from the local weight folder when there is one)."""
    rembg_mod = importlib.import_module("trellis2.pipelines.rembg")
    original = rembg_mod.BiRefNet

    def make(**kw):
        if root and kw.get("model_name") and choice != "u2net":
            kw = dict(kw, model_name=local_weights(root, kw["model_name"]))
        if choice == "u2net":
            used["rembg"] = "u2net"
            return U2NetRembg()
        try:
            model = original(**kw)
            used["rembg"] = "rmbg2"
            return model
        except Exception as e:
            if choice == "rmbg2":
                raise
            print(f"background removal: {kw.get('model_name', 'RMBG-2.0')} could not load ({type(e).__name__}: {e});"
                  f" using rembg u2net instead", file=sys.stderr)
            used["rembg"] = "u2net"
            return U2NetRembg()

    rembg_mod.BiRefNet = make


# ------------------------------------------------------------------------------------------ main

def hint(err):
    """A hint for the usual first-run failures, added to the job error."""
    low = err.lower()
    if "dinov3" in low and any(s in low for s in ("gated", "401", "403", "access", "restricted", "token")):
        return (" (DINOv3 is gated on Hugging Face: accept its licence at "
                "https://huggingface.co/facebook/dinov3-vitl16-pretrain-lvd1689m, then set HF_TOKEN or run hf auth login)")
    if "no module named 'trellis2'" in low:
        return f" (no TRELLIS.2 at {REPO}: run setup_trellis2.sh)"
    if "no module named" in low:
        return " (run setup_trellis2.sh with this Python)"
    return ""


def main():
    args, jobs = parse_args()
    if not os.environ.get("CUDA_VISIBLE_DEVICES"):
        sys.exit("refusing to run: set CUDA_VISIBLE_DEVICES (e.g. CUDA_VISIBLE_DEVICES=0) so only your GPU is used")
    os.environ.setdefault("PYTORCH_CUDA_ALLOC_CONF", "expandable_segments:True")   # TRELLIS.2's example: saves memory

    # Keep stdout clean for the JSON lines: library chatter goes to stderr.
    json_out = os.fdopen(os.dup(sys.stdout.fileno()), "w")
    os.dup2(sys.stderr.fileno(), sys.stdout.fileno())
    sys.stdout = sys.stderr

    def emit(rec):
        json_out.write(json.dumps(rec) + "\n")
        json_out.flush()

    failed = 0
    for i, job in enumerate(jobs):
        if "text" in job:
            emit({"index": i, "mode": "text", "input": job["text"], "out": job["out"],
                  "seed": int(job.get("seed", args.seed)), "ok": False, "load_s": 0.0,
                  "error": "TRELLIS.2 has no text-to-3D (use run_trellis.py)"})
            failed += 1
    todo = [(i, j) for i, j in enumerate(jobs) if "image" in j]
    if not todo:
        sys.exit(1 if failed else 0)

    import warnings
    warnings.filterwarnings("ignore", category=FutureWarning)
    import torch
    OOM = getattr(torch, "OutOfMemoryError", torch.cuda.OutOfMemoryError)

    attn = choose_attention(args.attn)
    used = {"rembg": args.rembg}
    sys.path.insert(0, REPO)
    pipe, load_s, load_err = None, 0.0, None
    torch.cuda.reset_peak_memory_stats()
    try:
        import trimesh
        from PIL import Image
        from trellis2.pipelines import Trellis2ImageTo3DPipeline
        import o_voxel
        root = os.path.abspath(os.path.expanduser(args.weights)) if args.weights else None
        if root:
            if not os.path.isdir(root):
                print(f"weights: {root} does not exist; using the Hugging Face cache", file=sys.stderr)
                root = None
            else:
                args.model = local_weights(root, args.model)
                use_local_weights(root)
        fix_dinov3(root)
        choose_rembg(args.rembg, used, root)
        gpu_gb = torch.cuda.get_device_properties(0).total_memory / 2 ** 30
        low_vram = args.low_vram == "1" or (args.low_vram == "auto" and gpu_gb < 40)
        print(f"TRELLIS.2: {args.model}, pipeline {args.pipeline}, attention {attn}, "
              f"low_vram {int(low_vram)} ({args.low_vram}, GPU {gpu_gb:.1f} GB), "
              f"decimate {args.decimate}, texture {args.texture_size}", file=sys.stderr)
        torch.cuda.synchronize()
        t0 = time.perf_counter()
        pipe = Trellis2ImageTo3DPipeline.from_pretrained(args.model)
        pipe.low_vram = low_vram
        pipe.cuda()
        torch.cuda.synchronize()
        load_s = time.perf_counter() - t0
    except Exception:
        load_err = traceback.format_exc()
        print(load_err, file=sys.stderr)

    def to_low_vram():
        """TRELLIS.2's low-VRAM mode after an out-of-memory error: models wait on the CPU between stages."""
        pipe.low_vram = True
        for m in pipe.models.values():
            m.cpu()
        for m in (getattr(pipe, "image_cond_model", None), getattr(pipe, "rembg_model", None)):
            if m is not None and hasattr(m, "cpu"):
                m.cpu()
        gc.collect()
        torch.cuda.empty_cache()

    def free_gpu():
        """PyTorch's cached GPU memory back to the driver, for CuMesh's own cudaMalloc (see the top of this file)."""
        gc.collect()
        torch.cuda.empty_cache()

    def cuda_ok():
        """Clears the CUDA error a failed object left behind and checks the GPU works. PyTorch raises a pending error
        at its next kernel launch and clears it by reading it; False when the GPU keeps failing (the CUDA context is
        broken: only a new process helps)."""
        for _ in range(3):
            try:
                torch.zeros(1, device="cuda").add_(1)
                torch.cuda.synchronize()
                return True
            except Exception as e:
                print(f"clearing a CUDA error: {type(e).__name__}: {str(e).strip().splitlines()[0][:200]}", file=sys.stderr)
        return False

    def is_oom(e):
        # torch.OutOfMemoryError (PyTorch's allocator), RuntimeError "[CuMesh] CUDA error ... out of memory",
        # AcceleratorError "CUDA error: out of memory"
        return isinstance(e, OOM) or "out of memory" in str(e).lower()

    def run_job(job, seed, pipeline):
        image = Image.open(job["image"])
        image.load()
        t0 = time.perf_counter()
        with flash_attn_from_sdpa(attn == "sdpa"):
            mesh = pipe.run(image, seed=seed, pipeline_type=pipeline)[0]
        torch.cuda.synchronize()
        t1 = time.perf_counter()
        free_gpu()   # before CuMesh: the memory PyTorch reserved while sampling, for CuMesh's own allocations
        mesh.simplify(16777216)   # nvdiffrast limit (TRELLIS.2's example)
        free_gpu()
        glb = o_voxel.postprocess.to_glb(
            vertices=mesh.vertices, faces=mesh.faces, attr_volume=mesh.attrs, coords=mesh.coords,
            attr_layout=mesh.layout, voxel_size=mesh.voxel_size, aabb=[[-0.5, -0.5, -0.5], [0.5, 0.5, 0.5]],
            decimation_target=args.decimate, texture_size=args.texture_size,
            remesh=True, remesh_band=1, remesh_project=0, verbose=args.verbose,
        )
        out = job["out"]
        os.makedirs(os.path.dirname(os.path.abspath(out)), exist_ok=True)
        glb.export(out)   # PNG textures: TRELLIS.2's example uses WebP (extension_webp=True), which glTFast may not read
        torch.cuda.synchronize()
        t2 = time.perf_counter()
        textured = isinstance(glb.visual, trimesh.visual.TextureVisuals) and \
            getattr(glb.visual.material, "baseColorTexture", None) is not None
        del mesh
        return {"gen_s": round(t1 - t0, 3), "export_s": round(t2 - t1, 3),
                "vertices": int(len(glb.vertices)), "faces": int(len(glb.faces)), "textured": bool(textured)}

    first = True
    broken = None   # set when the GPU did not recover from an error: the rest is left for a new process
    for i, job in todo:
        seed = int(job.get("seed", args.seed))
        rec = {"index": i, "mode": "image", "input": job["image"], "out": job["out"], "seed": seed, "ok": False,
               "load_s": round(load_s, 3) if first else 0.0, "pipeline": args.pipeline, "attn": attn}
        if not first and not broken:
            torch.cuda.reset_peak_memory_stats()
        first = False
        if pipe is None:
            last = load_err.strip().splitlines()[-1]
            rec["error"] = "pipeline load failed: " + last + hint(load_err)
        elif broken:
            rec["error"] = "not run: CUDA error on an earlier object (" + broken + ")"
        else:
            pipeline = args.pipeline
            while True:
                oom, msg = False, None
                try:
                    rec.update(run_job(job, seed, pipeline))
                    rec["ok"] = True
                except Exception as e:   # only text is kept, so the failed attempt's tensors can be freed
                    traceback.print_exc(file=sys.stderr)
                    oom, msg = is_oom(e), (f"{type(e).__name__}: " + str(e).strip()).replace("\n", " ") + hint(str(e))
                if rec["ok"]:
                    break
                recovered = cuda_ok()
                free_gpu()
                if not recovered:
                    broken = msg[:200]
                    rec["error"] = msg + " (the GPU did not recover; the rest of this batch needs a new process)"
                    break
                if not oom:
                    rec["error"] = msg
                    break
                rec.setdefault("oom_peak_gb", round(torch.cuda.max_memory_allocated() / 2 ** 30, 3))
                if not pipe.low_vram:
                    print(f"out of GPU memory (peak {rec['oom_peak_gb']} GB allocated): switching to TRELLIS.2's "
                          f"low-VRAM mode and trying again", file=sys.stderr)
                    to_low_vram()
                elif pipeline != "512":
                    print(f"out of GPU memory with the {pipeline} pipeline in low-VRAM mode: trying again with the 512 "
                          f"pipeline (smaller mesh, less detail)", file=sys.stderr)
                    pipeline = rec["fallback_pipeline"] = "512"
                else:
                    rec["error"] = "out of GPU memory, also in low-VRAM mode with the 512 pipeline: " + msg
                    break
                torch.cuda.reset_peak_memory_stats()   # peak_vram_gb is then the retry's own
            rec["pipeline"] = pipeline
        rec["rembg"] = used["rembg"]
        rec["low_vram"] = bool(pipe.low_vram) if pipe is not None else args.low_vram == "1"
        if not broken:
            rec["peak_vram_gb"] = round(torch.cuda.max_memory_allocated() / 2 ** 30, 3)
        failed += not rec["ok"]
        emit(rec)
        if not broken:
            free_gpu()

    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
