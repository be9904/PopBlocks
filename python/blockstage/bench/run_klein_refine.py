"""Hybrid scene route: Claude's low-poly concept render -> FLUX.2 klein -> photoreal concept image.
Run: CUDA_VISIBLE_DEVICES=0 ../models/.venv/bin/python run_klein_refine.py
"""
import json, os, time
import torch
from diffusers import Flux2KleinPipeline
from PIL import Image

HERE = os.path.dirname(os.path.abspath(__file__)); ROOT = os.path.dirname(HERE); OUT = os.path.join(HERE, "out")
P = json.load(open(os.path.join(HERE, "prompts.json")))
pipe = Flux2KleinPipeline.from_pretrained("black-forest-labs/FLUX.2-klein-4B", torch_dtype=torch.bfloat16).to("cuda")
pipe(prompt="warm up", height=512, width=512, guidance_scale=1.0, num_inference_steps=4)
tp = os.path.join(OUT, "times_klein.json"); times = json.load(open(tp))
for style, concept in (("tea", "tea_house"), ("neon", "neon_drop")):
    src = Image.open(os.path.join(ROOT, "renders", f"persp_{concept}.png")).convert("RGB")
    prompt = ("Turn this simple low-poly 3D mock-up into a photorealistic interior design photograph of a pop-up store. Keep the "
              "camera angle and keep every piece of furniture exactly where it is, with the same shape, size and colours; add "
              f"realistic materials, textures, product details and lighting. Style: {P['styles'][style]}.")
    torch.cuda.synchronize(); t = time.time()
    im = pipe(prompt=prompt, image=src, height=960, width=1280, guidance_scale=1.0, num_inference_steps=4,
              generator=torch.Generator("cuda").manual_seed(0)).images[0]
    torch.cuda.synchronize(); times[f"refine_persp_{style}"] = round(time.time() - t, 2)
    im.save(os.path.join(OUT, f"klein_refine_persp_{style}.png")); print(style, times[f"refine_persp_{style}"])
json.dump(times, open(tp, "w"), indent=1)
