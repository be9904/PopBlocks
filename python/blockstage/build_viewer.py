"""Inline scene.json + concepts/*.json into viewer/template.html → viewer/blockstage.html."""
import json
import os

import shapes

HERE = os.path.dirname(os.path.abspath(__file__))
scene = shapes.load_scene(os.path.join(HERE, "scene.json"))
cdir = os.path.join(HERE, "concepts")
concepts = [shapes.load(os.path.join(cdir, f)) for f in sorted(os.listdir(cdir), reverse=True) if f.endswith(".json")]
data = json.dumps({"scene": scene, "concepts": concepts}, ensure_ascii=False).replace("</", "<\\/")
html = open(os.path.join(HERE, "viewer", "template.html"), encoding="utf-8").read()
out = os.path.join(HERE, "viewer", "blockstage.html")
with open(out, "w", encoding="utf-8") as f:
    f.write(html.replace("/*__DATA__*/null", data))
print("wrote", os.path.relpath(out, HERE), f"({len(concepts)} concepts)")
