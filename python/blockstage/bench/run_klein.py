"""Benchmark: FLUX.2 klein 4B (Apache-2.0).
  1) text -> single-object image for every benchmark prompt (input for image-to-3D)
  2) gray-box render + concept text -> styled scene image (the 2D scene route)
Run: CUDA_VISIBLE_DEVICES=0 ../models/.venv/bin/python run_klein.py
"""
import json, os, time
import torch
from diffusers import Flux2KleinPipeline
from PIL import Image

HERE = os.path.dirname(os.path.abspath(__file__)); ROOT = os.path.dirname(HERE)
OUT = os.path.join(HERE, "out"); os.makedirs(os.path.join(OUT, "klein_img"), exist_ok=True)
P = json.load(open(os.path.join(HERE, "prompts.json")))
res = {}

t0 = time.time()
pipe = Flux2KleinPipeline.from_pretrained("black-forest-labs/FLUX.2-klein-4B", torch_dtype=torch.bfloat16).to("cuda")
res["load_s"] = round(time.time() - t0, 1)
g = lambda s: torch.Generator("cuda").manual_seed(s)

def run(**kw):
    torch.cuda.synchronize(); t = time.time()
    im = pipe(guidance_scale=1.0, num_inference_steps=4, **kw).images[0]
    torch.cuda.synchronize()
    return im, round(time.time() - t, 2)

run(prompt="warm up", height=512, width=512, generator=g(0))  # exclude first-call overhead from timings
for style, sdesc in P["styles"].items():
    for oid, odesc in P["objects"].items():
        prompt = (f"{odesc}, {sdesc}. A single piece of furniture, whole object fully visible, three-quarter front view "
                  "from slightly above, product render on a plain white background, soft even studio lighting, no people, no room.")
        im, dt = run(prompt=prompt, height=1024, width=1024, generator=g(0))
        im.save(os.path.join(OUT, "klein_img", f"{style}_{oid}.png"))
        res[f"{style}_{oid}"] = dt; print(style, oid, dt, flush=True)

for view in ("persp", "top"):
    gray = Image.open(os.path.join(ROOT, "inputs", f"{view}_graybox.png")).convert("RGB")
    for style, sdesc in P["styles"].items():
        prompt = ("Turn this gray-box massing model into a photorealistic interior render of a pop-up store. Keep the camera, "
                  "the floor outline and the exact position and footprint of every white block; replace each block with one piece "
                  f"of furniture or display fixture that stands exactly where the block is. Style: {sdesc}.")
        im, dt = run(prompt=prompt, image=gray, height=960, width=1280, generator=g(0))
        im.save(os.path.join(OUT, f"klein_scene_{view}_{style}.png"))
        res[f"scene_{view}_{style}"] = dt; print("scene", view, style, dt, flush=True)

res["peak_vram_gb"] = round(torch.cuda.max_memory_allocated() / 1e9, 1)
json.dump(res, open(os.path.join(OUT, "times_klein.json"), "w"), indent=1)
print(res)
