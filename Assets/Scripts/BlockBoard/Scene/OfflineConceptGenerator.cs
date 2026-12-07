// OfflineConceptGenerator.cs
// Makes a pop-up interior from a prompt without any network. The board is the room floor: entrance on the R1 side,
// walls behind R6 and along C1 (as python/blockstage: back and left walls, entrance at -y). A theme comes from words
// in the prompt (cozy, spooky, seaside, winter, neon, garden, or a colour scheme hashed from the prompt), and every
// block becomes a piece of furniture that knows its neighbours:
//   - pieces against a wall back onto it and face into the room
//   - counters, shelves, seating and tables side by side join into one long piece
//   - seating faces the table / counter / photo spot next to it; lamps stand at the edge next to what they light
// Shape programs use the blockstage cell frame: a 0.8 x 0.8 m footprint, objects up to 2.4 m tall.
// Same output format as the Claude generator, so the scene code cannot tell them apart.

using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

public static class OfflineConceptGenerator
{
    const float H = 0.4f;   // half a cell (frame 0.8 m)

    class Theme
    {
        public string key, title;
        public string[] words;
        public string floor, wall, sky, light;
        public string body, wood, dark, leaf, glow, accent, cloth, metal, skin;
        public string[] goods;
    }

    static readonly Theme[] Themes =
    {
        new Theme { key = "cozy", title = "Cozy book corner", words = new[] { "cozy", "cosy", "warm", "book", "reading", "cafe", "café", "autumn", "home", "library", "tea", "story" },
            floor = "#9b7653", wall = "#efe3c8", sky = "#f3d7a7", light = "#ffe2b0",
            body = "#e8d3a9", wood = "#7a4e2d", dark = "#4a2f1c", leaf = "#5f8a4a", glow = "#ffc65c", accent = "#a4442f", cloth = "#8e3b46", metal = "#3a3633", skin = "#f0c9a0",
            goods = new[] { "#8e3b46", "#3f6b4f", "#d9a441", "#3c4f7a" } },
        new Theme { key = "spooky", title = "Haunted pop-up", words = new[] { "spooky", "haunted", "ghost", "halloween", "moon", "moonlit", "night", "dark", "horror", "witch", "creepy", "forest" },
            floor = "#2f2c2a", wall = "#262a3b", sky = "#151a2c", light = "#9fb3ff",
            body = "#4a4552", wood = "#3d2f27", dark = "#1e1a17", leaf = "#3a4a32", glow = "#ff9a2e", accent = "#7d3cff", cloth = "#3a1f4c", metal = "#2a2a2e", skin = "#cfd6c4",
            goods = new[] { "#4b2a5c", "#2e4a3a", "#6b2a2a", "#a08a3c" } },
        new Theme { key = "seaside", title = "Summer beach shop", words = new[] { "sea", "seaside", "beach", "summer", "ocean", "island", "surf", "tropical", "coast", "sunny", "bright", "sand" },
            floor = "#e6d3a3", wall = "#d8f0f7", sky = "#9fd8f0", light = "#fff4d6",
            body = "#ffffff", wood = "#c49a6c", dark = "#8a6440", leaf = "#3fa35a", glow = "#ffd34d", accent = "#2f8fc4", cloth = "#ff6f59", metal = "#c8ccd0", skin = "#f2c39b",
            goods = new[] { "#ff6f59", "#2f8fc4", "#ffd34d", "#3fa35a" } },
        new Theme { key = "winter", title = "Winter market", words = new[] { "snow", "snowy", "winter", "christmas", "xmas", "ice", "frozen", "cold", "holiday" },
            floor = "#b9a48e", wall = "#eef3f7", sky = "#b9c9d8", light = "#e8f0ff",
            body = "#f7f9fb", wood = "#6e4a33", dark = "#3d2a1d", leaf = "#2f5d4a", glow = "#ffd88a", accent = "#b3283a", cloth = "#b3283a", metal = "#8d949b", skin = "#f1cfb4",
            goods = new[] { "#b3283a", "#2f5d4a", "#d9b24a", "#f7f9fb" } },
        new Theme { key = "neon", title = "Neon drop store", words = new[] { "neon", "cyber", "cyberpunk", "future", "futuristic", "sci-fi", "scifi", "tech", "synth", "arcade", "sneaker" },
            floor = "#1b1d24", wall = "#15171e", sky = "#0b0d14", light = "#b8a9ff",
            body = "#2a2d38", wood = "#30333e", dark = "#101116", leaf = "#19e3c5", glow = "#ff2bd6", accent = "#19e3c5", cloth = "#3a1f5c", metal = "#8a90a0", skin = "#d9c2b0",
            goods = new[] { "#ff2bd6", "#19e3c5", "#ffe14a", "#1b6cff" } },
        new Theme { key = "garden", title = "Flower pop-up", words = new[] { "garden", "spring", "flower", "flowers", "florist", "park", "picnic", "green", "botanical", "fairy" },
            floor = "#c9b597", wall = "#eef5e4", sky = "#cfe9f5", light = "#fff8e0",
            body = "#f6efe0", wood = "#8a5a3b", dark = "#5a3a25", leaf = "#4f9a3f", glow = "#ffe27a", accent = "#e6669a", cloth = "#5a7bd6", metal = "#6b6f72", skin = "#f2cda8",
            goods = new[] { "#e6669a", "#5a7bd6", "#f2c14e", "#f7f3ea" } },
    };

    /// <summary>
    /// A room for the board <paramref name="grid"/> ([row, col] = block id, "" = empty).
    /// onlyCells = null: every occupied cell; otherwise only those cell labels (the rest of the grid is still
    /// used as neighbours, so new pieces join the existing room).
    /// </summary>
    public static BoardConcept Generate(string prompt, string[,] grid, ICollection<string> onlyCells = null)
    {
        Theme th = Pick(prompt ?? "");
        var c = new BoardConcept
        {
            name = Slug(prompt),
            title = th.title,
            prompt = prompt ?? "",
            generator = "offline (" + th.key + " theme)",
            floor = th.floor, wall = th.wall, sky = th.sky, light = th.light,
            blockW = BoardConcept.CellFrame, blockD = BoardConcept.CellFrame, maxHeight = BoardConcept.MaxFrameHeight,
        };
        if (grid == null) return c;
        c.layout = LayoutText(grid);
        for (int r = 0; r < grid.GetLength(0); r++)
            for (int col = 0; col < grid.GetLength(1); col++)
            {
                string id = grid[r, col];
                if (string.IsNullOrEmpty(id)) continue;
                string cell = BoardCoordinates.CellLabel(r, col);
                if (onlyCells != null && !onlyCells.Contains(cell)) continue;
                var o = ForCell(new Ctx(th, grid, r, col, prompt ?? ""));
                o.id = id;
                c.cells[cell] = o;
            }
        return c;
    }

    /// <summary>The board as text, back row first (also sent to Claude).</summary>
    public static string LayoutText(string[,] grid)
    {
        var sb = new System.Text.StringBuilder();
        int rows = grid.GetLength(0), cols = grid.GetLength(1);
        for (int r = rows - 1; r >= 0; r--)
        {
            sb.Append("R").Append(r + 1).Append(":");
            for (int c = 0; c < cols; c++) sb.Append("  ").Append(string.IsNullOrEmpty(grid[r, c]) ? "." : grid[r, c]);
            sb.AppendLine();
        }
        sb.Append("(C1 .. C").Append(cols).Append(" left to right; R1 is the front row at the entrance, nearest the viewer)");
        return sb.ToString();
    }

    static Theme Pick(string prompt)
    {
        string p = prompt.ToLowerInvariant();
        Theme best = null;
        int bestScore = 0;
        foreach (var t in Themes)
        {
            int score = 0;
            foreach (var w in t.words) if (p.Contains(w)) score++;
            if (score > bestScore) { best = t; bestScore = score; }
        }
        return best ?? Hashed(prompt);
    }

    /// <summary>No keyword matched: a colour scheme from the prompt's hash, so different prompts still look different.</summary>
    static Theme Hashed(string prompt)
    {
        int h = 17;
        foreach (char ch in prompt) h = h * 31 + ch;
        float hue = (Mathf.Abs(h) % 360) / 360f;
        float sat = string.IsNullOrEmpty(prompt) ? 0f : 1f;
        Func<float, float, float, string> hsv = (dh, s, v) => "#" + ColorUtility.ToHtmlStringRGB(Color.HSVToRGB(Mathf.Repeat(hue + dh, 1f), s * sat, v));
        var t = new Theme
        {
            key = "custom", title = string.IsNullOrEmpty(prompt) ? "Plain room" : Capitalize(prompt),
            floor = hsv(0.05f, 0.25f, 0.6f), wall = hsv(0f, 0.1f, 0.93f), sky = hsv(0.02f, 0.2f, 0.9f), light = "#fff6e8",
            body = hsv(0.08f, 0.15f, 0.95f), wood = hsv(0.05f, 0.45f, 0.5f), dark = hsv(0.05f, 0.5f, 0.3f), leaf = hsv(0.33f, 0.5f, 0.6f),
            glow = hsv(0.12f, 0.6f, 1f), accent = hsv(0f, 0.6f, 0.7f), cloth = hsv(0.6f, 0.5f, 0.6f), metal = "#55585c", skin = "#f0c9a0",
        };
        t.goods = new[] { t.accent, t.cloth, t.glow, hsv(0.5f, 0.5f, 0.7f) };
        return t;
    }

    // ------------------------------------------------------------ neighbours and walls

    class Ctx
    {
        public readonly Theme t;
        public readonly string[,] g;
        public readonly int r, c, rows, cols;
        public readonly System.Random rng;

        public Ctx(Theme t, string[,] g, int r, int c, string prompt)
        {
            this.t = t; this.g = g; this.r = r; this.c = c;
            rows = g.GetLength(0); cols = g.GetLength(1);
            int h = 17;
            foreach (char ch in prompt + BoardCoordinates.CellLabel(r, c)) h = h * 31 + ch;
            rng = new System.Random(h);
        }

        public string Kind { get { return BoardBlockIds.Kind(g[r, c]); } }
        public bool BackWall { get { return r == rows - 1; } }   // wall behind R6
        public bool LeftWall { get { return c == 0; } }          // wall along C1

        /// <summary>Kind of the block at an offset (dx = columns to the right, dy = rows to the back), "" if none.</summary>
        public string At(int dx, int dy)
        {
            int rr = r + dy, cc = c + dx;
            if (rr < 0 || cc < 0 || rr >= rows || cc >= cols || string.IsNullOrEmpty(g[rr, cc])) return "";
            return BoardBlockIds.Kind(g[rr, cc]);
        }

        public static readonly int[][] Sides = { new[] { 0, -1 }, new[] { 1, 0 }, new[] { -1, 0 }, new[] { 0, 1 } };   // front, right, left, back

        public int Count(string kind)
        {
            int n = 0;
            foreach (var s in Sides) if (At(s[0], s[1]) == kind) n++;
            return n;
        }

        /// <summary>Direction to the nearest block of one of these kinds within maxDist cells (side neighbours first).</summary>
        public bool Nearest(out int dx, out int dy, int maxDist, params string[] kinds)
        {
            dx = dy = 0;
            int best = int.MaxValue;
            for (int rr = 0; rr < rows; rr++)
                for (int cc = 0; cc < cols; cc++)
                {
                    if ((rr == r && cc == c) || string.IsNullOrEmpty(g[rr, cc])) continue;
                    if (Array.IndexOf(kinds, BoardBlockIds.Kind(g[rr, cc])) < 0) continue;
                    int d = Math.Abs(rr - r) + Math.Abs(cc - c);
                    int score = d * 10 + (rr != r && cc != c ? 5 : 0);
                    if (d <= maxDist && score < best) { best = score; dx = cc - c; dy = rr - r; }
                }
            return best != int.MaxValue;
        }

        /// <summary>Yaw for a piece that stands against a wall: its back to the wall, facing into the room. 0 if no wall.</summary>
        public float WallYaw { get { return BackWall ? 0f : LeftWall ? 90f : 0f; } }

        /// <summary>Does a neighbour of this kind sit on the piece's own left / right (after yaw)? (for joining)</summary>
        public void LocalJoin(string kind, float yaw, out bool left, out bool right)
        {
            left = right = false;
            foreach (var s in Sides)
            {
                if (At(s[0], s[1]) != kind) continue;
                Vector2 d = ToLocal(s[0], s[1], yaw);
                if (d.x > 0.5f) right = true;
                else if (d.x < -0.5f) left = true;
            }
        }
    }

    /// <summary>Yaw (degrees, counter-clockwise from above) that turns the object's front (-y) toward (dx, dy).</summary>
    static float YawToward(int dx, int dy)
    {
        if (dx == 0 && dy == 0) return 0f;
        return Mathf.Atan2(dx, -dy) * Mathf.Rad2Deg;
    }

    /// <summary>A board direction in the object's own frame after it is turned by yaw.</summary>
    static Vector2 ToLocal(int dx, int dy, float yaw)
    {
        float a = -yaw * Mathf.Deg2Rad;
        return new Vector2(dx * Mathf.Cos(a) - dy * Mathf.Sin(a), dx * Mathf.Sin(a) + dy * Mathf.Cos(a));
    }

    static ConceptObject ForCell(Ctx x)
    {
        switch (x.Kind)
        {
            case "counter": return Counter(x);
            case "shelf": return Shelf(x);
            case "table": return Table(x);
            case "seating": return Seating(x);
            case "plant": return Plant(x);
            case "lamp": return Lamp(x);
            case "figure": return Figure(x);
            case "photo": return PhotoSpot(x);
            default:
                return Obj("mystery crate", "a block that is not in the table yet", new List<object>
                {
                    Box(0, 0, 0.22f, 0.44f, 0.44f, 0.44f, x.t.wood),
                    Box(0, -0.225f, 0.28f, 0.08f, 0.01f, 0.16f, x.t.glow, "emit"),
                    Box(0, -0.225f, 0.11f, 0.08f, 0.01f, 0.06f, x.t.glow, "emit"),
                });
        }
    }

    // ------------------------------------------------------------ furniture (frame: x width, y depth, z up; footprint ±0.4 m, height ≤ 2.4 m)

    /// <summary>Counter: faces the entrance (or into the room from a wall); counters side by side become one long counter.</summary>
    static ConceptObject Counter(Ctx x)
    {
        Theme t = x.t;
        float yaw = x.WallYaw;
        bool left, right;
        x.LocalJoin("counter", yaw, out left, out right);
        float x0 = left ? -H : -0.36f, x1 = right ? H : 0.36f, w = x1 - x0, cx = (x0 + x1) / 2;
        var p = new List<object>
        {
            Box(cx, 0.02f, 0.47f, w, 0.5f, 0.94f, t.body),                         // body
            Box(cx, -0.235f, 0.47f, w, 0.02f, 0.9f, t.accent),                     // front panel
            Box(cx, 0.0f, 0.965f, w + (left ? 0f : 0.02f) + (right ? 0f : 0.02f), 0.6f, 0.05f, t.wood),             // top
            Box(cx, -0.25f, 0.05f, w, 0.02f, 0.1f, t.dark),                        // kick plate
        };
        if (!left && !right || x.rng.Next(2) == 0)
        {
            p.Add(Box(cx + 0.12f, 0.1f, 1.04f, 0.18f, 0.14f, 0.1f, t.metal, "metal"));      // register
            p.Add(Box(cx + 0.12f, 0.06f, 1.16f, 0.16f, 0.02f, 0.12f, t.glow, "emit"));      // screen
        }
        else p.Add(Cyl(cx - 0.1f, 0.05f, 1.06f, 0.06f, 0.14f, t.goods[x.rng.Next(t.goods.Length)]));  // jar
        if (t.key == "neon") p.Add(Box(cx, -0.25f, 0.92f, w, 0.01f, 0.02f, t.glow, "emit"));
        string label = left || right ? "long counter" : "counter";
        return Obj(label, "a " + label + " facing the room", p, yaw);
    }

    /// <summary>Shelving: backs onto a wall; shelves side by side become one shelving wall.</summary>
    static ConceptObject Shelf(Ctx x)
    {
        Theme t = x.t;
        int dx, dy;
        float yaw = x.WallYaw;
        if (!x.BackWall && !x.LeftWall && x.Nearest(out dx, out dy, 2, "seating", "table", "counter")) yaw = YawToward(dx, dy);
        bool left, right;
        x.LocalJoin("shelf", yaw, out left, out right);
        float x0 = left ? -H : -0.38f, x1 = right ? H : 0.38f, w = x1 - x0, cx = (x0 + x1) / 2;
        var p = new List<object> { Box(cx, 0.36f, 1.0f, w, 0.04f, 2.0f, t.wood) };   // back panel
        if (!left) p.Add(Box(-0.37f, 0.2f, 1.0f, 0.03f, 0.36f, 2.0f, t.wood));
        if (!right) p.Add(Box(0.37f, 0.2f, 1.0f, 0.03f, 0.36f, 2.0f, t.wood));
        for (int i = 0; i < 5; i++) p.Add(Box(cx, 0.2f, 0.06f + i * 0.46f, w, 0.34f, 0.03f, t.wood));
        for (int row = 0; row < 4; row++)
        {
            float z = 0.08f + row * 0.46f;
            int n = 5;
            for (int b = 0; b < n; b++)
            {
                string col = t.goods[(b + row + x.c) % t.goods.Length];
                float bx = x0 + 0.08f + b * (w - 0.16f) / (n - 1);
                float bh = 0.22f + 0.06f * ((b + row) % 3);
                if (t.key == "spooky" && (b + row) % 4 == 0) p.Add(Sph(bx, 0.18f, z + 0.08f, 0.07f, "#e8e2d0"));
                else p.Add(Box(bx, 0.2f, z + bh / 2, 0.08f, 0.22f, bh, col, t.key == "neon" ? "emit" : null));
            }
        }
        if (t.key == "neon") p.Add(Box(cx, 0.03f, 2.02f, w, 0.02f, 0.02f, t.accent, "emit"));
        string label = left || right ? "shelving wall" : "shelf";
        return Obj(label, "a " + label + " backing onto the wall", p, yaw);
    }

    /// <summary>Display table: tables side by side join into one long table; goods on top.</summary>
    static ConceptObject Table(Ctx x)
    {
        Theme t = x.t;
        bool f = x.At(0, -1) == "table", r = x.At(1, 0) == "table", l = x.At(-1, 0) == "table", b = x.At(0, 1) == "table";
        float x0 = l ? -H : -0.34f, x1 = r ? H : 0.34f, y0 = f ? -H : -0.3f, y1 = b ? H : 0.3f;
        var p = new List<object> { Box((x0 + x1) / 2, (y0 + y1) / 2, 0.76f, x1 - x0, y1 - y0, 0.05f, t.wood) };
        foreach (var lx in new[] { -0.3f, 0.3f })
            foreach (var ly in new[] { -0.26f, 0.26f })
            {
                bool inner = (lx < 0 ? l : r) || (ly < 0 ? f : b);
                if (!inner) p.Add(Box(lx, ly, 0.37f, 0.05f, 0.05f, 0.74f, t.dark));
            }
        // goods: stacks on top
        for (int i = 0; i < 3; i++)
        {
            float gx = -0.2f + i * 0.2f, gy = (float)(x.rng.NextDouble() - 0.5) * 0.25f;
            string col = t.goods[(i + x.r) % t.goods.Length];
            int stack = 1 + x.rng.Next(3);
            p.Add(Box(gx, gy, 0.785f + 0.035f * stack, 0.14f, 0.2f, 0.07f * stack, col, t.key == "neon" ? "emit" : null));
        }
        if (t.key == "garden") p.Add(Cyl(0.22f, 0.15f, 0.88f, 0.05f, 0.2f, t.body, 0.07f));
        string label = f || r || l || b ? "long display table" : "display table";
        return Obj(label, "a " + label + " with goods on top", p);
    }

    /// <summary>Seating: faces the table / counter / photo spot next to it; seats side by side become one sofa.</summary>
    static ConceptObject Seating(Ctx x)
    {
        Theme t = x.t;
        int dx, dy;
        float yaw = x.WallYaw;
        if (x.Nearest(out dx, out dy, 2, "table", "counter", "photo", "figure")) yaw = YawToward(dx, dy);
        bool left, right;
        x.LocalJoin("seating", yaw, out left, out right);
        float x0 = left ? -H : -0.36f, x1 = right ? H : 0.36f, w = x1 - x0, cx = (x0 + x1) / 2;
        var p = new List<object>
        {
            Box(cx, 0.02f, 0.2f, w, 0.6f, 0.4f, t.cloth),            // base
            Box(cx, -0.03f, 0.44f, w, 0.5f, 0.1f, t.cloth),          // cushion
            Box(cx, 0.28f, 0.66f, w, 0.16f, 0.5f, t.cloth),          // backrest
        };
        if (!left) p.Add(Box(-0.33f, 0.02f, 0.5f, 0.08f, 0.6f, 0.22f, t.cloth));
        if (!right) p.Add(Box(0.33f, 0.02f, 0.5f, 0.08f, 0.6f, 0.22f, t.cloth));
        p.Add(Box(cx + 0.1f, 0.18f, 0.62f, 0.22f, 0.08f, 0.2f, t.goods[x.c % t.goods.Length]));   // pillow
        string label = left || right ? "sofa" : "armchair";
        return Obj(label, "an " + label + " facing what is next to it", p, yaw);
    }

    /// <summary>Plant: one tall plant, or a planter row when plants stand side by side.</summary>
    static ConceptObject Plant(Ctx x)
    {
        Theme t = x.t;
        var p = new List<object>();
        string label;
        if (x.Count("plant") > 0)
        {
            bool f = x.At(0, -1) == "plant", r = x.At(1, 0) == "plant", l = x.At(-1, 0) == "plant", b = x.At(0, 1) == "plant";
            float x0 = l ? -H : -0.3f, x1 = r ? H : 0.3f, y0 = f ? -H : -0.3f, y1 = b ? H : 0.3f;
            p.Add(Box((x0 + x1) / 2, (y0 + y1) / 2, 0.22f, x1 - x0, y1 - y0, 0.44f, t.wood));
            p.Add(Box((x0 + x1) / 2, (y0 + y1) / 2, 0.45f, x1 - x0 - 0.04f, y1 - y0 - 0.04f, 0.02f, t.dark));
            for (int i = 0; i < 3; i++)
            {
                float px = -0.18f + i * 0.18f, py = (float)(x.rng.NextDouble() - 0.5) * 0.2f;
                float h = 0.5f + (float)x.rng.NextDouble() * 0.5f;
                p.Add(Cyl(px, py, 0.45f + h / 2, 0.012f, h, t.dark));
                p.Add(Sph(px, py, 0.45f + h, 0.13f, t.leaf, new[] { 1f, 1f, 1.3f }));
            }
            label = "planter row";
        }
        else
        {
            p.Add(Cyl(0, 0, 0.2f, 0.17f, 0.4f, t.body, 0.2f));
            p.Add(Cyl(0, 0, 0.405f, 0.19f, 0.01f, t.dark));
            if (t.key == "winter")
            {
                p.Add(Cyl(0, 0, 0.75f, 0.3f, 0.6f, t.leaf, 0f));
                p.Add(Cyl(0, 0, 1.15f, 0.22f, 0.5f, t.leaf, 0f));
                p.Add(Sph(0, 0, 1.42f, 0.05f, t.glow, null, "emit"));
                label = "small fir";
            }
            else if (t.key == "seaside")
            {
                p.Add(Cyl(0, 0, 0.9f, 0.03f, 1.0f, t.wood, 0.025f));
                for (int i = 0; i < 6; i++)
                {
                    float a = i * 60f, rad = a * Mathf.Deg2Rad;
                    p.Add(Box(Mathf.Cos(rad) * 0.17f, Mathf.Sin(rad) * 0.17f, 1.4f, 0.36f, 0.08f, 0.02f, t.leaf, null, new[] { 0f, 20f, a }));
                }
                label = "potted palm";
            }
            else
            {
                p.Add(Cyl(0, 0, 0.75f, 0.02f, 0.7f, t.dark));
                p.Add(Sph(0, 0, 1.15f, 0.28f, t.leaf, new[] { 1f, 1f, 1.2f }));
                p.Add(Sph(0.14f, 0.08f, 1.38f, 0.16f, t.leaf));
                if (t.key == "garden") p.Add(Sph(-0.15f, -0.1f, 1.3f, 0.07f, t.accent));
                label = "potted plant";
            }
        }
        return Obj(label, "a " + label, p, (float)x.rng.NextDouble() * 360f);
    }

    /// <summary>Floor lamp at the edge next to the seating / table / counter it lights.</summary>
    static ConceptObject Lamp(Ctx x)
    {
        Theme t = x.t;
        var p = new List<object>();
        string label;
        if (t.key == "spooky")
        {
            label = "candelabra";
            p.Add(Cyl(0, 0, 0.03f, 0.14f, 0.06f, t.metal, -1f, "metal"));
            p.Add(Cyl(0, 0, 0.7f, 0.025f, 1.3f, t.metal, -1f, "metal"));
            p.Add(Box(0, 0, 1.36f, 0.4f, 0.04f, 0.04f, t.metal, "metal"));
            foreach (var cx in new[] { -0.18f, 0f, 0.18f })
            {
                p.Add(Cyl(cx, 0, 1.45f, 0.025f, 0.14f, "#efe6cf"));
                p.Add(Sph(cx, 0, 1.55f, 0.025f, t.glow, new[] { 1f, 1f, 1.6f }, "emit"));
            }
        }
        else if (t.key == "neon")
        {
            label = "light column";
            p.Add(Box(0, 0, 0.03f, 0.24f, 0.24f, 0.06f, t.metal, "metal"));
            p.Add(Box(0, 0, 1.0f, 0.08f, 0.08f, 1.9f, t.glow, "emit"));
            p.Add(Box(0, 0, 1.0f, 0.12f, 0.12f, 1.92f, t.accent, "glass"));
        }
        else
        {
            label = "floor lamp";
            p.Add(Cyl(0, 0, 0.02f, 0.15f, 0.04f, t.metal, -1f, "metal"));
            p.Add(Cyl(0, 0, 0.82f, 0.018f, 1.56f, t.metal, -1f, "metal"));
            p.Add(Cyl(0, 0, 1.7f, 0.2f, 0.28f, t.body, 0.12f));
            p.Add(Sph(0, 0, 1.62f, 0.07f, t.glow, null, "emit"));
        }
        int dx, dy;
        if (x.Nearest(out dx, out dy, 1, "seating", "table", "counter", "shelf"))
            p = Moved(p, 1f, Mathf.Sign(dx) * 0.2f, Mathf.Sign(dy) * 0.2f);
        return Obj(label, "a " + label + " beside what it lights", p);
    }

    /// <summary>Display figure (mannequin) facing the entrance, or into the room from a wall.</summary>
    static ConceptObject Figure(Ctx x)
    {
        Theme t = x.t;
        int dx, dy;
        float yaw = x.WallYaw;
        if (!x.BackWall && !x.LeftWall && x.Nearest(out dx, out dy, 1, "shelf", "table")) yaw = YawToward(-dx, -dy);   // in front of the display, facing visitors
        var p = new List<object>
        {
            Cyl(0, 0, 0.02f, 0.2f, 0.04f, t.metal, -1f, "metal"),
            Cyl(0, 0, 0.5f, 0.02f, 0.92f, t.metal, -1f, "metal"),
            Cyl(0, 0, 1.12f, 0.15f, 0.4f, t.cloth, 0.2f),          // skirt / coat
            Sph(0, 0, 1.42f, 0.17f, t.cloth, new[] { 1.1f, 0.7f, 1.1f }),
            Cyl(0, 0, 1.62f, 0.035f, 0.08f, t.skin),
            Sph(0, 0, 1.76f, 0.1f, t.skin, new[] { 0.9f, 0.9f, 1.15f }),
        };
        if (t.key == "spooky") p.Add(Cyl(0, 0, 1.98f, 0.06f, 0.26f, t.dark, 0f));
        else if (t.key == "seaside") { p.Add(Cyl(0, 0, 1.87f, 0.17f, 0.012f, t.glow)); p.Add(Cyl(0, 0, 1.9f, 0.08f, 0.07f, t.glow)); }
        else if (t.key == "winter") p.Add(Tor(0, 0, 1.6f, 0.08f, 0.03f, t.accent));
        else if (t.key == "neon") p.Add(Box(0, -0.09f, 1.78f, 0.18f, 0.03f, 0.04f, t.glow, "emit"));
        else p.Add(Box(0.13f, -0.06f, 1.2f, 0.08f, 0.14f, 0.2f, t.accent));   // bag
        return Obj("display figure", "a mannequin showing the theme's look", p, yaw);
    }

    /// <summary>Photo spot: a backdrop with an arch and a glowing sign, backing onto a wall; side by side = one wide backdrop.</summary>
    static ConceptObject PhotoSpot(Ctx x)
    {
        Theme t = x.t;
        float yaw = x.WallYaw;
        bool left, right;
        x.LocalJoin("photo", yaw, out left, out right);
        float x0 = left ? -H : -0.38f, x1 = right ? H : 0.38f, w = x1 - x0, cx = (x0 + x1) / 2;
        var p = new List<object>
        {
            Box(cx, 0.36f, 1.05f, w, 0.06f, 2.1f, t.accent),                          // backdrop
            Tor(0, 0.3f, 1.2f, 0.32f, 0.04f, t.glow, 180f, new[] { 90f, 0f, 0f }),       // arch top
            Cyl(-0.32f, 0.3f, 0.6f, 0.04f, 1.2f, t.glow),                                // arch legs
            Cyl(0.32f, 0.3f, 0.6f, 0.04f, 1.2f, t.glow),
            Box(0, 0.32f, 1.95f, 0.5f, 0.03f, 0.14f, t.glow, "emit"),                   // sign
            Box(0, -0.05f, 0.01f, 0.6f, 0.6f, 0.02f, t.body),                           // floor mat
        };
        p.Add(Cyl(-0.3f, 0.12f, 0.37f, 0.035f, 0.74f, t.goods[0]));
        p.Add(Sph(-0.3f, 0.12f, 0.82f, 0.08f, t.goods[1]));
        p.Add(Sph(0.3f, 0.12f, 0.09f, 0.09f, t.goods[2]));
        string label = left || right ? "photo wall" : "photo spot";
        return Obj(label, "a " + label + " with an arch and a sign", p, yaw);
    }

    // ------------------------------------------------------------ part helpers

    static ConceptObject Obj(string label, string prompt, List<object> parts, float yaw = 0f)
    {
        return new ConceptObject { label = label, prompt = prompt, parts = parts, yaw = yaw, hasYaw = true };
    }

    static List<object> V(float a, float b, float c) { return new List<object> { (double)a, (double)b, (double)c }; }

    static Dictionary<string, object> Box(float x, float y, float z, float sx, float sy, float sz, string c, string m = null, float[] rot = null)
    {
        var d = new Dictionary<string, object> { { "t", "box" }, { "p", V(x, y, z) }, { "s", V(sx, sy, sz) }, { "c", c } };
        Common(d, m, rot);
        return d;
    }

    static Dictionary<string, object> Cyl(float x, float y, float z, float r, float h, string c, float r2 = -1f, string m = null, float[] rot = null, string axis = null)
    {
        var d = new Dictionary<string, object> { { "t", "cyl" }, { "p", V(x, y, z) }, { "r", (double)r }, { "h", (double)h }, { "c", c } };
        if (r2 >= 0f) d["r2"] = (double)r2;
        if (!string.IsNullOrEmpty(axis)) d["axis"] = axis;
        Common(d, m, rot);
        return d;
    }

    static Dictionary<string, object> Sph(float x, float y, float z, float r, string c, float[] s = null, string m = null)
    {
        var d = new Dictionary<string, object> { { "t", "sph" }, { "p", V(x, y, z) }, { "r", (double)r }, { "c", c } };
        if (s != null) d["s"] = V(s[0], s[1], s[2]);
        Common(d, m, null);
        return d;
    }

    static Dictionary<string, object> Tor(float x, float y, float z, float R, float r, string c, float arc = 360f, float[] rot = null)
    {
        var d = new Dictionary<string, object> { { "t", "tor" }, { "p", V(x, y, z) }, { "R", (double)R }, { "r", (double)r }, { "c", c } };
        if (arc < 360f) d["arc"] = (double)arc;
        Common(d, null, rot);
        return d;
    }

    static void Common(Dictionary<string, object> d, string m, float[] rot)
    {
        if (!string.IsNullOrEmpty(m)) d["m"] = m;
        if (rot != null) d["rot"] = V(rot[0], rot[1], rot[2]);
    }

    /// <summary>Copy of parts scaled about the cell centre and shifted (dx, dy) in the cell frame.</summary>
    static List<object> Moved(List<object> parts, float s, float dx, float dy)
    {
        var outList = new List<object>();
        foreach (var o in parts)
        {
            var p = MiniJson.Obj(o);
            if (p == null) continue;
            var q = new Dictionary<string, object>(p);
            var pos = MiniJson.Floats(MiniJson.Get(p, "p")) ?? new float[3];
            q["p"] = V(pos[0] * s + dx, pos[1] * s + dy, pos[2] * s);
            foreach (var key in new[] { "r", "r2", "h", "R" })
                if (q.ContainsKey(key)) q[key] = (double)(MiniJson.Num(p, key) * s);
            var size = MiniJson.Floats(MiniJson.Get(p, "s"));
            if (size != null && MiniJson.Str(p, "t") == "box") q["s"] = V(size[0] * s, size[1] * s, size[2] * s);
            outList.Add(q);
        }
        return outList;
    }

    // ------------------------------------------------------------ text helpers

    public static string Slug(string prompt)
    {
        var sb = new System.Text.StringBuilder();
        foreach (char ch in (prompt ?? "").ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch)) sb.Append(ch);
            else if (sb.Length > 0 && sb[sb.Length - 1] != '_') sb.Append('_');
            if (sb.Length >= 40) break;
        }
        return sb.ToString().Trim('_');
    }

    static string Capitalize(string s)
    {
        s = s.Trim();
        return s.Length == 0 ? s : char.ToUpper(s[0], CultureInfo.InvariantCulture) + s.Substring(1);
    }
}
