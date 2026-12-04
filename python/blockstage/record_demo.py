"""Record a side-by-side demo video from the real viewer (viewer/blockstage.html) in headless Chromium.

Left: the block layout (input). Right: the generated scene. Both are rendered by the viewer's own three.js
scene with the same camera; a scripted timeline moves/rotates blocks and the generated objects follow.

  .venv/bin/python record_demo.py            # -> demo/blockstage_demo.mp4 (1920x1080, 30 fps)
  .venv/bin/python record_demo.py --still 3  # one preview frame at t=3 s -> demo/still.png
"""
import argparse, base64, io, json, math, os, subprocess
from PIL import Image, ImageDraw, ImageFont
from playwright.sync_api import sync_playwright

HERE = os.path.dirname(os.path.abspath(__file__))
OUT = os.path.join(HERE, "demo"); os.makedirs(OUT, exist_ok=True)
FPS, VW, VH = 30, 1920, 1080
PW, PH, PX, PY, GAP = 936, 830, 16, 150, 16          # panel size / origin / gap
FONT = "/usr/share/fonts/opentype/noto/NotoSansCJK-{}.ttc"
font = lambda size, w="Regular": ImageFont.truetype(FONT.format(w), size, index=1)   # index 1 = KR
BG, FG, MUTED, ACCENT = "#f3f4f5", "#161b1f", "#5d666d", "#d9480f"

# ---- timeline: (kind, seconds, ...) -------------------------------------------------------------
STEPS = [
    ("hold", 1.5),
    ("move", 2.5, "B02", (0.6, -0.9), None),
    ("move", 1.3, "B02", None, -30),
    ("move", 2.2, "B10", (-0.7, 0.9), None),
    ("move", 2.2, "B12", (-2.9, -0.9), None),
    ("move", 3.0, "B06", (3.2, -0.9), -90),
    ("hold", 0.8),
    ("concept", 1.2, "neon_drop"),
    ("hold", 1.2),
    ("move", 2.6, "B11", (1.5, -2.3), None),
    ("move", 2.6, "B07", (-1.3, -0.6), None),
    ("orbit", 4.5, 55),
    ("concept", 1.2, "tea_house"),
    ("hold", 2.5),
]
PAUSE = 0.7   # cursor travel time before each move

JS_SETUP = """
([W, H]) => {
  renderer.setPixelRatio(1); renderer.setSize(W, H, false);
  camera.aspect = W / H; camera.updateProjectionMatrix();
  const R = { groups: {} };
  for (const c of concepts) {
    R.groups[c.name] = {};
    for (const b of blocks) {
      const g = new THREE.Group(), obj = c.objects[b.id];
      if (obj) for (const p of expand(obj.parts)) { const m = buildPart(p); if (m) g.add(m); }
      g.visible = false; nodes[b.id].group.add(g); R.groups[c.name][b.id] = g;
    }
  }
  for (const b of blocks) nodes[b.id].shape.clear();
  controls.target.set(0, 0.1, 1.15);
  const base = camera.position.clone().sub(controls.target);
  const v = new THREE.Vector3();
  R.frame = (st) => {
    for (const b of blocks) { const s = st.blocks[b.id]; b.pos = [s[0], s[1]]; b.yaw = s[2]; place(b); }
    const off = base.clone().multiplyScalar(st.zoom).applyAxisAngle(new THREE.Vector3(0, 0, 1), st.orbit * Math.PI / 180);
    camera.position.copy(controls.target).add(off); camera.lookAt(controls.target); camera.updateMatrixWorld();
    const shot = (name) => {
      const c = concepts.find(x => x.name === name);
      floorMat.color.set(c ? c.env.floor : css("--board")); wallMat.color.set(c ? c.env.wall : "#ffffff");
      if (!c) floorMat.color.set("#f4f5f6");
      blockMat.color.set("#c3ccd3");
      walls.visible = !!c; grid.visible = !c;
      for (const b of blocks) {
        const n = nodes[b.id];
        n.box.visible = !c; n.label.visible = !c;
        n.outline.visible = !c || b.id === st.active;
        n.outline.material = b.id === st.active ? selMat : outlineMat;
        for (const k in R.groups) R.groups[k][b.id].visible = k === name;
      }
      renderer.render(scene, camera);
      return renderer.domElement.toDataURL("image/jpeg", 0.96);
    };
    const out = { imgs: [shot(null)].concat(st.concepts.map(shot)), px: {} };
    for (const b of blocks) { v.set(b.pos[0], b.pos[1], b.size[2]).project(camera); out.px[b.id] = [(v.x + 1) / 2 * W, (1 - v.y) / 2 * H]; }
    return out;
  };
  window.__rec = R;
}
"""

ease = lambda u: u * u * (3 - 2 * u)
lerp = lambda a, b, u: a + (b - a) * u


def build_timeline(scene, labels):
    """Expand STEPS into one state dict per frame."""
    cur = {b["id"]: [b["pos"][0], b["pos"][1], b["yaw"]] for b in scene["blocks"]}
    concept, orbit, last, frames = "tea_house", 0.0, None, []

    def emit(n, active=None, cursor=None, caption="", mix=None, fn=None):
        nonlocal orbit
        for i in range(n):
            u = ease((i + 1) / n)
            if fn: fn(u)
            frames.append({"blocks": {k: list(v) for k, v in cur.items()}, "active": active, "orbit": orbit, "zoom": 1.06,
                           "concepts": [concept] if mix is None else [concept, mix[0]], "mix": 0 if mix is None else mix[1](u),
                           "cursor": cursor(u) if cursor else None, "caption": caption, "concept": concept})

    for step in STEPS:
        kind, n = step[0], round(step[1] * FPS)
        if kind == "hold":
            emit(n, caption="같은 블록 배치 · 왼쪽은 입력, 오른쪽은 생성 결과")
        elif kind == "move":
            _, _, bid, pos, yaw = step
            a = list(cur[bid]); b = [*(pos or a[:2]), a[2] if yaw is None else yaw]
            what = "이동" if yaw is None else ("회전" if pos is None else "이동 + 회전")
            cap = f"{bid} {what}  →  ‘{labels[concept][bid]}’도 같이 움직임"
            prev = last
            emit(round(PAUSE * FPS), cursor=lambda u: ("travel", prev, bid, u), caption=cap)
            def fn(u, a=a, b=b, bid=bid): cur[bid] = [lerp(a[i], b[i], u) for i in range(3)]
            emit(n, active=bid, cursor=lambda u: ("drag", bid), caption=cap, fn=fn)
            emit(round(0.35 * FPS), cursor=lambda u: ("rest", bid), caption=cap)
            last = bid
        elif kind == "concept":
            new = step[2]
            emit(n, mix=(new, lambda u: u), caption=f"배치는 그대로, 컨셉 문장만 교체  →  {TITLES[new]}")
            concept = new
        elif kind == "orbit":
            o0 = orbit
            def fn(u, o0=o0, d=step[2]):
                nonlocal orbit
                orbit = o0 + d * math.sin(u * math.pi)      # swing out and back
            emit(n, caption="옮긴 뒤에도 다시 생성할 필요 없음 (형상은 블록 기준 좌표로 저장)", fn=fn)
    return frames


def cursor_icon(d, x, y, down):
    pts = [(0, 0), (0, 30), (8, 23), (14, 36), (19, 34), (13, 21), (23, 21)]
    d.polygon([(x + px, y + py) for px, py in pts], fill="#ffffff" if not down else ACCENT, outline="#111111", width=2)


def compose(res, st, cur_xy):
    img = Image.new("RGB", (VW, VH), BG); d = ImageDraw.Draw(img)
    dec = lambda s: Image.open(io.BytesIO(base64.b64decode(s.split(",", 1)[1]))).convert("RGB")
    left, right = dec(res["imgs"][0]), dec(res["imgs"][1])
    if len(res["imgs"]) > 2 and st["mix"] > 0:
        right = Image.blend(right, dec(res["imgs"][2]), st["mix"])
    img.paste(left, (PX, PY)); img.paste(right, (PX + PW + GAP, PY))
    for x in (PX, PX + PW + GAP):
        d.rectangle([x, PY, x + PW - 1, PY + PH - 1], outline="#c9ced2", width=2)
    d.text((PX + 4, 22), "Blockstage", font=font(44, "Bold"), fill=FG)
    d.text((PX + 280, 38), "블록을 옮기면 블록마다 텍스트로 생성한 3D 형상이 함께 움직입니다", font=font(26), fill=MUTED)
    d.text((PX + 4, 104), "입력 · 판 위의 블록 (ID + 위치 + 방향)", font=font(28, "Bold"), fill=FG)
    title = TITLES[st["concept"]] if st["mix"] < 0.5 or len(st["concepts"]) < 2 else TITLES[st["concepts"][1]]
    d.text((PX + PW + GAP + 4, 104), "생성 결과 · " + title, font=font(28, "Bold"), fill=FG)
    d.text((PX + 4, PY + PH + 26), st["caption"], font=font(32, "Bold"), fill=ACCENT if st["active"] else FG)
    if cur_xy:
        cursor_icon(d, PX + cur_xy[0], PY + cur_xy[1], bool(st["active"]))
    return img


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--still", type=float, default=None)
    ap.add_argument("--out", default=os.path.join(OUT, "blockstage_demo.mp4"))
    a = ap.parse_args()
    scene = json.load(open(os.path.join(HERE, "scene.json")))
    global TITLES
    labels, TITLES = {}, {}
    for n in ("tea_house", "neon_drop"):
        c = json.load(open(os.path.join(HERE, "concepts", n + ".json")))
        labels[n] = {k: v["label"] for k, v in c["objects"].items()}; TITLES[n] = f'“{c["title"]}” 컨셉'
    frames = build_timeline(scene, labels)
    if a.still is not None:
        frames = [frames[min(int(a.still * FPS), len(frames) - 1)]]
    print(len(frames), "frames,", round(len(frames) / FPS, 1), "s")

    with sync_playwright() as p:
        br = p.chromium.launch(args=["--use-angle=swiftshader", "--enable-unsafe-swiftshader", "--ignore-gpu-blocklist"])
        page = br.new_page(viewport={"width": 1400, "height": 900})
        page.on("pageerror", lambda e: print("page error:", e))
        page.goto("file://" + os.path.join(HERE, "viewer", "blockstage.html"))
        page.wait_for_function("typeof THREE !== 'undefined' && typeof nodes !== 'undefined'")
        page.evaluate(JS_SETUP, [PW, PH])
        ff = None
        if a.still is None:
            ff = subprocess.Popen(["ffmpeg", "-y", "-loglevel", "error", "-f", "rawvideo", "-pix_fmt", "rgb24", "-s", f"{VW}x{VH}",
                                   "-r", str(FPS), "-i", "-", "-c:v", "libx264", "-crf", "17", "-preset", "slow",
                                   "-pix_fmt", "yuv420p", "-movflags", "+faststart", a.out], stdin=subprocess.PIPE)
        cur_xy = None
        for i, st in enumerate(frames):
            res = page.evaluate("st => window.__rec.frame(st)", {k: st[k] for k in ("blocks", "active", "orbit", "zoom", "concepts")})
            c = st["cursor"]
            if c:
                tgt = res["px"][c[-2] if c[0] == "travel" else c[1]]
                if c[0] == "travel":
                    src = res["px"][c[1]] if c[1] else [PW * 0.5, PH * 0.93]
                    cur_xy = [lerp(src[k], tgt[k], c[3]) for k in (0, 1)]
                else:
                    cur_xy = tgt
            elif st["orbit"] or st["mix"]:
                cur_xy = None
            img = compose(res, st, cur_xy)
            if ff: ff.stdin.write(img.tobytes())
            else: img.save(os.path.join(OUT, "still.png"))
            if i % 150 == 0: print("frame", i, flush=True)
        br.close()
        if ff:
            ff.stdin.close(); ff.wait(); print("wrote", a.out)


if __name__ == "__main__":
    main()
