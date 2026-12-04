"""Benchmark A: Claude shape programs, one call per object (same English prompts as the other models)."""
import json, os, subprocess, sys, time
HERE = os.path.dirname(os.path.abspath(__file__)); ROOT = os.path.dirname(HERE)
P = json.load(open(os.path.join(HERE, "prompts.json")))
env = {"tea": {"floor": "#d9cdb8", "wall": "#efe8da"}, "neon": {"floor": "#2a2a2e", "wall": "#1c1c20"}}
times = {}
for style, sdesc in P["styles"].items():
    name = "bench_" + style
    path = os.path.join(ROOT, "concepts", name + ".json")
    json.dump({"name": name, "title": name, "prompt": sdesc, "env": env[style], "objects": {}}, open(path, "w"), ensure_ascii=False)
    for oid, odesc in P["objects"].items():
        t0 = time.time()
        r = subprocess.run([sys.executable, os.path.join(ROOT, "gen.py"), "block", oid, f"{odesc}, {sdesc}",
                            "--concept", name, "--scene", os.path.join(HERE, "scene_bench.json")], capture_output=True, text=True)
        times[f"{style}_{oid}"] = round(time.time() - t0, 1)
        print(style, oid, times[f"{style}_{oid}"], r.stdout.strip().splitlines()[-2:], flush=True)
os.makedirs(os.path.join(HERE, "out"), exist_ok=True)
json.dump(times, open(os.path.join(HERE, "out", "times_claude.json"), "w"), indent=1)
