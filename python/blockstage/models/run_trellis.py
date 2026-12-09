#!/usr/bin/env python
"""
Minimal CLI for Microsoft TRELLIS v1 (text-to-3D and image-to-3D) -> textured GLB.

  (python3 = the Python setup_trellis.sh installed into, or .venv/bin/python if you made a venv)
  CUDA_VISIBLE_DEVICES=0 python3 run_trellis.py --text "a wooden counter" --out out/x.glb [--seed 0]
  CUDA_VISIBLE_DEVICES=0 python3 run_trellis.py --image in.png --out out/y.glb
  CUDA_VISIBLE_DEVICES=0 python3 run_trellis.py --jobs jobs.json
      jobs.json = [{"text": "...", "out": "a.glb"}, {"image": "in.png", "out": "b.glb", "seed": 3}, ...]

One JSON line per job is printed on stdout (everything else goes to stderr):
  {"index", "mode", "input", "out", "seed", "ok",
   "load_s"   : pipeline load time (paid once per pipeline; 0.0 for later jobs of the same mode),
   "gen_s"    : conditioning + sampling + decoding to gaussians/mesh,
   "export_s" : mesh simplification + texture baking + GLB write,
   "peak_vram_gb": torch.cuda.max_memory_allocated() for this job (GiB),
   "vertices", "faces", "textured"}

In --jobs mode all text jobs run first, then all image jobs, so each pipeline is loaded once and
only one flow-model pair sits in VRAM at a time; "index" refers to the position in jobs.json.
"""
import argparse
import json
import os
import sys
import time
import traceback

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.join(HERE, "TRELLIS")
TEXT_MODEL = "microsoft/TRELLIS-text-xlarge"
IMAGE_MODEL = "microsoft/TRELLIS-image-large"


def parse_args():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--text", help="text prompt (text-to-3D)")
    p.add_argument("--image", help="input image path (image-to-3D)")
    p.add_argument("--out", help="output .glb path")
    p.add_argument("--jobs", help='JSON file: list of {"text"|"image": ..., "out": ..., ["seed": int]}')
    p.add_argument("--seed", type=int, default=0, help="default seed (a job's own 'seed' wins)")
    p.add_argument("--simplify", type=float, default=0.95, help="fraction of triangles removed before baking")
    p.add_argument("--texture-size", type=int, default=1024)
    p.add_argument("--verbose", action="store_true", help="show TRELLIS progress bars on stderr")
    a = p.parse_args()
    if a.jobs:
        if a.text or a.image or a.out:
            p.error("--jobs cannot be combined with --text/--image/--out")
        with open(a.jobs) as f:
            jobs = json.load(f)
    else:
        if bool(a.text) == bool(a.image) or not a.out:
            p.error("need exactly one of --text / --image, plus --out (or use --jobs)")
        jobs = [{"text": a.text, "out": a.out} if a.text else {"image": a.image, "out": a.out}]
    for i, j in enumerate(jobs):
        if not isinstance(j, dict) or ("text" in j) == ("image" in j) or "out" not in j:
            p.error(f'job {i}: needs exactly one of "text"/"image" and an "out"')
    return a, jobs


def main():
    args, jobs = parse_args()
    if not os.environ.get("CUDA_VISIBLE_DEVICES"):
        sys.exit("refusing to run: set CUDA_VISIBLE_DEVICES (e.g. CUDA_VISIBLE_DEVICES=0) so only your GPU is used")

    # Backends that work on RTX 50xx + torch 2.11 without xformers / flash-attn.
    os.environ.setdefault("ATTN_BACKEND", "sdpa")
    os.environ.setdefault("SPARSE_ATTN_BACKEND", "sdpa")
    os.environ.setdefault("SPCONV_ALGO", "native")
    # DINOv2 (the image encoder, loaded through torch.hub) calls xformers whenever xformers can be imported, in
    # float32. xformers has no float32 kernel for RTX 50xx (compute capability 12.0): "No operator found for
    # memory_efficient_attention_forward". This turns it off in DINOv2 (a Python that has xformers, e.g. a Docker image).
    os.environ.setdefault("XFORMERS_DISABLED", "1")
    print("attention: ATTN_BACKEND=%s SPARSE_ATTN_BACKEND=%s XFORMERS_DISABLED=%s" % (
        os.environ["ATTN_BACKEND"], os.environ["SPARSE_ATTN_BACKEND"], os.environ["XFORMERS_DISABLED"]), file=sys.stderr)
    sys.path.insert(0, os.path.join(REPO, "extlib"))   # nvdiffrast + diff_gaussian_rasterization built for cu128
    sys.path.insert(0, REPO)

    # Keep stdout clean for the JSON lines: library chatter goes to stderr.
    json_out = os.fdopen(os.dup(sys.stdout.fileno()), "w")
    os.dup2(sys.stderr.fileno(), sys.stdout.fileno())
    sys.stdout = sys.stderr

    import warnings
    warnings.filterwarnings("ignore", category=FutureWarning)
    import torch
    import torch.nn as nn
    import trimesh
    from PIL import Image
    import trellis.models as trellis_models
    from trellis.pipelines import TrellisTextTo3DPipeline, TrellisImageTo3DPipeline
    from trellis.utils import postprocessing_utils

    # --- model loading tweaks -------------------------------------------------------------------
    # * the text pipeline's config points at "JeffreyXiang/TRELLIS-image-large" for the decoders:
    #   remap to "microsoft/TRELLIS-image-large" so the files are shared with the image pipeline
    #   in the HF cache instead of being downloaded twice;
    # * the radiance-field decoder is never used here -> not downloaded / loaded;
    # * decoders are cached so a mixed --jobs run loads them once.
    _orig_from_pretrained = trellis_models.from_pretrained
    _shared = {}

    def _from_pretrained(path, **kw):
        if "slat_dec_rf" in path:
            return nn.Identity()
        key = "JeffreyXiang/TRELLIS-image-large/"
        if key in path:
            path = "microsoft/TRELLIS-image-large/" + path.split(key, 1)[1]
        if "_dec_" in path and not kw:
            if path not in _shared:
                _shared[path] = _orig_from_pretrained(path)
            return _shared[path]
        return _orig_from_pretrained(path, **kw)

    trellis_models.from_pretrained = _from_pretrained

    def load(mode):
        torch.cuda.synchronize()
        t0 = time.perf_counter()
        if mode == "text":
            pipe = TrellisTextTo3DPipeline.from_pretrained(TEXT_MODEL)
        else:
            pipe = TrellisImageTo3DPipeline.from_pretrained(IMAGE_MODEL)
        pipe.cuda()
        no_xformers_in_dinov2()
        torch.cuda.synchronize()
        return pipe, time.perf_counter() - t0

    def no_xformers_in_dinov2():
        """Second guard: an older DINOv2 copy in the torch.hub cache ignores XFORMERS_DISABLED.
        Its attention checks the module flag XFORMERS_AVAILABLE on every call, so clearing it is enough."""
        for name, mod in list(sys.modules.items()):
            if name.startswith("dinov2.layers") and getattr(mod, "XFORMERS_AVAILABLE", False):
                mod.XFORMERS_AVAILABLE = False
                print(f"xformers turned off in {name}", file=sys.stderr)

    def run_job(pipe, mode, job, seed):
        formats = ["mesh", "gaussian"]
        t0 = time.perf_counter()
        if mode == "text":
            outputs = pipe.run(job["text"], seed=seed, formats=formats)
        else:
            outputs = pipe.run(Image.open(job["image"]), seed=seed, formats=formats)
        torch.cuda.synchronize()
        t1 = time.perf_counter()
        glb = postprocessing_utils.to_glb(
            outputs["gaussian"][0], outputs["mesh"][0],
            simplify=args.simplify, texture_size=args.texture_size, verbose=args.verbose,
        )
        # TRELLIS writes no metallic value, and glTF's default is 1 (bare metal): the objects render dark in Unity and
        # other viewers. They are not metal, so write 0. (Unity's GeneratedLook.cs also fixes older files.)
        material = getattr(glb.visual, "material", None)
        if material is not None and hasattr(material, "metallicFactor"):
            material.metallicFactor = 0.0
        out = job["out"]
        os.makedirs(os.path.dirname(os.path.abspath(out)), exist_ok=True)
        glb.export(out)
        torch.cuda.synchronize()
        t2 = time.perf_counter()
        textured = isinstance(glb.visual, trimesh.visual.TextureVisuals) and \
            getattr(glb.visual.material, "baseColorTexture", None) is not None
        return {
            "gen_s": round(t1 - t0, 3), "export_s": round(t2 - t1, 3),
            "vertices": int(len(glb.vertices)), "faces": int(len(glb.faces)), "textured": bool(textured),
        }

    failed = 0
    for mode in ("text", "image"):
        todo = [(i, j) for i, j in enumerate(jobs) if mode in j]
        if not todo:
            continue
        pipe, load_s, load_err = None, 0.0, None
        torch.cuda.reset_peak_memory_stats()
        try:
            pipe, load_s = load(mode)
        except Exception:
            load_err = traceback.format_exc()
            print(load_err, file=sys.stderr)
        first = True
        for i, job in todo:
            seed = int(job.get("seed", args.seed))
            rec = {"index": i, "mode": mode, "input": job[mode], "out": job["out"], "seed": seed,
                   "ok": False, "load_s": round(load_s, 3) if first else 0.0}
            if not first:
                torch.cuda.reset_peak_memory_stats()
            first = False
            if pipe is None:
                rec["error"] = "pipeline load failed: " + load_err.strip().splitlines()[-1]
            else:
                try:
                    rec.update(run_job(pipe, mode, job, seed))
                    rec["ok"] = True
                except Exception as e:
                    traceback.print_exc(file=sys.stderr)
                    rec["error"] = f"{type(e).__name__}: {e}"
            rec["peak_vram_gb"] = round(torch.cuda.max_memory_allocated() / 2 ** 30, 3)
            failed += not rec["ok"]
            json_out.write(json.dumps(rec) + "\n")
            json_out.flush()
            torch.cuda.empty_cache()
        del pipe
        import gc
        gc.collect()
        torch.cuda.empty_cache()

    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
