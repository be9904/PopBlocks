# Shape program spec (what the LLM writes for each block)

Every block is the same cube ("unit") or two cubes joined side by side ("double").
The block only fixes the object's **footprint** `w x d`; the object may be any height
up to `max_object_height` (a bench is low, a shelf is tall). A shape program is a JSON
list of primitive **parts** that replaces the block. Local frame of the block:

- origin = centre of the block's footprint, on the floor
- `x` along width (−w/2 … +w/2), `y` along depth (−d/2 … +d/2), `z` up (0 … max height)
- the **front** of the object faces local `−y`
- every part must stay inside the footprint and below the max height (a few cm tolerance)

## Parts

| `t`   | fields | meaning |
|-------|--------|---------|
| `box` | `p` centre, `s` [sx,sy,sz] full sizes | cuboid |
| `cyl` | `p` centre, `r` radius, `h` length, optional `r2` (radius at the +axis end; 0 = cone), optional `axis` `"x"`/`"y"`/`"z"` (default `"z"`) | cylinder / cone / tapered leg |
| `sph` | `p` centre, `r` radius, optional `s` [sx,sy,sz] scale → ellipsoid | sphere |
| `tor` | `p` centre, `R` ring radius, `r` tube radius, optional `arc` degrees (default 360) | torus lying in the local XY plane, arc starts at +x and runs counter-clockwise. `"rot":[90,0,0]` stands it up in the XZ plane, so `arc:180` becomes an arch |

Common optional fields on every part:

- `c` — colour `"#rrggbb"` (required in practice)
- `m` — material hint: `"matte"` (default), `"metal"`, `"glass"`, `"emit"` (self-lit: signs, lamps, neon)
- `rot` — `[rx, ry, rz]` Euler degrees, applied X then Y then Z about the part centre (after `axis`)
- `rep` — repeat: `{"n": 5, "d": [dx,dy,dz]}` makes n copies, copy i shifted by `i*d`.
  A list of two such objects makes a grid.

## Concept file (`concepts/<name>.json`)

```json
{
  "name": "tea_house",
  "prompt": "the text concept this was generated from",
  "env": { "floor": "#rrggbb", "wall": "#rrggbb" },
  "objects": {
    "B01": { "label": "short name", "prompt": "what this block should become", "parts": [ ... ] }
  }
}
```
