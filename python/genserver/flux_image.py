"""Text -> image with FLUX.2 klein 4B: scene concept photos and single-object product shots.

Run with the Python that blockstage/models/setup_trellis.sh installed into (torch + diffusers),
for example python3 inside the Docker container, or ../blockstage/models/.venv/bin/python if you made a venv:

  CUDA_VISIBLE_DEVICES=0 python3 flux_image.py --jobs jobs.json
      jobs.json = [{"prompt": "...", "out": "a.png", "seed": 0,
                    "kind": "object" | "scene",          (default "object")
                    "width": 1024, "height": 1024,       (optional)
                    "preview": "a.jpg"}, ...]            (optional: small JPEG copy, e.g. for Claude)

kind "object": a single object on a plain white background (input for TRELLIS image->3D).
kind "scene":  a photorealistic photo of the whole space (the style reference for the objects).

One JSON line per job on stdout: {"index", "ok", "out", "gen_s", "load_s", "error"?}.
Everything else goes to stderr. genserver.py calls this for the "photoreal" mode.
"""
import argparse
import json
import os
import sys
import time

# Same framing as blockstage/bench/run_klein.py, but "object" instead of "piece of furniture"
# because PopBlocks blocks can be counters, plants, lamps, figures ...
OBJECT_SUFFIX = ("A single object, whole object fully visible, three-quarter front view from slightly above, "
                 "product photo on a plain white background, soft even studio lighting, realistic materials and "
                 "textures, no people, no text, no room.")
SCENE_SUFFIX = ("Photorealistic interior design photograph, wide-angle view from the entrance, natural light and "
                "warm practical lights, realistic materials and textures, high detail, no people, no text.")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--jobs", required=True)
    ap.add_argument("--steps", type=int, default=4)
    a = ap.parse_args()
    if not os.environ.get("CUDA_VISIBLE_DEVICES"):
        sys.exit("refusing to run: set CUDA_VISIBLE_DEVICES (e.g. CUDA_VISIBLE_DEVICES=0)")
    with open(a.jobs, encoding="utf-8") as f:
        jobs = json.load(f)

    json_out = os.fdopen(os.dup(sys.stdout.fileno()), "w")
    os.dup2(sys.stderr.fileno(), sys.stdout.fileno())
    sys.stdout = sys.stderr

    import torch
    from diffusers import Flux2KleinPipeline

    t0 = time.time()
    load_err = None
    try:
        pipe = Flux2KleinPipeline.from_pretrained("black-forest-labs/FLUX.2-klein-4B",
                                                  torch_dtype=torch.bfloat16).to("cuda")
    except Exception as e:  # report the failure for every job
        pipe, load_err = None, f"{type(e).__name__}: {e}"
    load_s = round(time.time() - t0, 1)

    failed = 0
    for i, job in enumerate(jobs):
        rec = {"index": i, "ok": False, "out": job["out"], "load_s": load_s if i == 0 else 0.0}
        if pipe is None:
            rec["error"] = "pipeline load failed: " + load_err
        else:
            try:
                scene = job.get("kind") == "scene"
                w = int(job.get("width") or (1280 if scene else 1024))
                h = int(job.get("height") or (768 if scene else 1024))
                torch.cuda.synchronize()
                t = time.time()
                g = torch.Generator("cuda").manual_seed(int(job.get("seed", 0)))
                prompt = job["prompt"].rstrip(". ") + ". " + (SCENE_SUFFIX if scene else OBJECT_SUFFIX)
                im = pipe(prompt=prompt, height=h, width=w, guidance_scale=1.0,
                          num_inference_steps=a.steps, generator=g).images[0]
                torch.cuda.synchronize()
                os.makedirs(os.path.dirname(os.path.abspath(job["out"])), exist_ok=True)
                im.save(job["out"])
                if job.get("preview"):
                    small = im.convert("RGB")
                    small.thumbnail((768, 768))
                    small.save(job["preview"], quality=85)
                rec.update(ok=True, gen_s=round(time.time() - t, 2))
            except Exception as e:
                rec["error"] = f"{type(e).__name__}: {e}"
        failed += not rec["ok"]
        json_out.write(json.dumps(rec) + "\n")
        json_out.flush()
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
