// BoardConcept.cs
// A generated pop-up interior for one prompt and one board layout. The board is the room floor (entrance on the R1
// side, walls behind R6 and along C1); every occupied cell gets its own piece of furniture, designed together with
// its neighbours (counters side by side become one long counter, shelves line the walls, seating faces its table ...).
// Shape programs use the blockstage format (python/blockstage/SHAPE_SPEC.md).
//
// {
//   "title": "Cozy book corner", "prompt": "cozy warm book popup", "generator": "offline",
//   "layout": "R6: R100k . . . | ...",                     // the board the scene was generated for
//   "env":   { "floor": "#rrggbb", "wall": "#rrggbb", "sky": "#rrggbb", "light": "#rrggbb" },
//   "block": { "w": 0.8, "d": 0.8, "h": 2.4 },             // cell footprint and max height the parts were written for
//   "cells": {
//     "R1C2": { "id": "R22k", "label": "book table", "prompt": "...", "yaw": 90, "parts": [ ... ] },
//     "R1C3": { "id": "R22k", "copy": "R1C2", "yaw": 0 }    // same parts as R1C2 (saves output), own yaw
//   }
// }
// yaw: degrees about the vertical axis, counter-clockwise seen from above; 0 = the object's front faces R1 (the user).

using System;
using System.Collections.Generic;

public class ConceptObject
{
    public string id = "";
    public string label = "";
    public string prompt = "";
    public float yaw;
    public bool hasYaw;           // the answer gave a yaw (fix requests keep the old one otherwise)
    public List<object> parts = new List<object>();
}

public class BoardConcept
{
    public string name = "";
    public string title = "";
    public string prompt = "";
    public string generator = "";
    public string layout = "";
    public string floor = "#c9b48f";
    public string wall = "#e9e3d3";
    public string sky = "";
    public string light = "";
    /// <summary>Cell frame of the shape programs (as python/blockstage: a unit block is 0.8 m, objects up to 2.4 m).</summary>
    public const float CellFrame = 0.8f, MaxFrameHeight = 2.4f;

    public float blockW = CellFrame;
    public float blockD = CellFrame;
    public float maxHeight = MaxFrameHeight;
    /// <summary>Cell label ("R1C2") → object for that cell.</summary>
    public readonly Dictionary<string, ConceptObject> cells = new Dictionary<string, ConceptObject>();

    public ConceptObject Get(string cell)
    {
        ConceptObject o;
        return cell != null && cells.TryGetValue(cell, out o) ? o : null;
    }

    public static BoardConcept FromJson(string json)
    {
        var root = MiniJson.Obj(MiniJson.Parse(json));
        if (root == null) throw new FormatException("A concept must be a JSON object");
        var c = new BoardConcept();
        c.name = MiniJson.Str(root, "name");
        c.title = MiniJson.Str(root, "title");
        c.prompt = MiniJson.Str(root, "prompt");
        c.generator = MiniJson.Str(root, "generator");
        c.layout = MiniJson.Str(root, "layout");

        var env = MiniJson.Obj(MiniJson.Get(root, "env"));
        if (env != null)
        {
            c.floor = MiniJson.Str(env, "floor", c.floor);
            c.wall = MiniJson.Str(env, "wall", c.wall);
            c.sky = MiniJson.Str(env, "sky", "");
            c.light = MiniJson.Str(env, "light", "");
        }
        var block = MiniJson.Obj(MiniJson.Get(root, "block"));
        if (block != null)
        {
            c.blockW = MiniJson.Num(block, "w", c.blockW);
            c.blockD = MiniJson.Num(block, "d", c.blockD);
            c.maxHeight = MiniJson.Num(block, "h", c.maxHeight);
        }

        var cellMap = MiniJson.Obj(MiniJson.Get(root, "cells"));
        if (cellMap == null) throw new FormatException("A concept needs a \"cells\" map");
        var copies = new Dictionary<string, string>();
        foreach (var kv in cellMap)
        {
            var o = MiniJson.Obj(kv.Value);
            if (o == null) continue;
            string cell = kv.Key.Trim().ToUpperInvariant();
            c.cells[cell] = new ConceptObject
            {
                id = MiniJson.Str(o, "id"),
                label = MiniJson.Str(o, "label"),
                prompt = MiniJson.Str(o, "prompt"),
                yaw = MiniJson.Num(o, "yaw", 0f),
                hasYaw = MiniJson.Get(o, "yaw") != null,
                parts = MiniJson.List(MiniJson.Get(o, "parts")) ?? new List<object>(),
            };
            string copy = MiniJson.Str(o, "copy");
            if (!string.IsNullOrEmpty(copy)) copies[cell] = copy.Trim().ToUpperInvariant();
        }
        // "copy": take the parts (and label, if missing) of another cell; repeated so chains (A copies B copies C) resolve
        for (int pass = 0; pass < 4; pass++)
            foreach (var kv in copies)
            {
                var src = c.Get(kv.Value);
                var dst = c.cells[kv.Key];
                if (src == null || dst.parts.Count > 0 || src.parts.Count == 0) continue;
                dst.parts = src.parts;
                if (string.IsNullOrEmpty(dst.label)) dst.label = src.label;
                if (string.IsNullOrEmpty(dst.prompt)) dst.prompt = src.prompt;
            }
        return c;
    }

    public string ToJson()
    {
        var map = new Dictionary<string, object>();
        foreach (var kv in cells)
            map[kv.Key] = new Dictionary<string, object>
            {
                { "id", kv.Value.id }, { "label", kv.Value.label }, { "prompt", kv.Value.prompt },
                { "yaw", kv.Value.yaw }, { "parts", kv.Value.parts },
            };
        var env = new Dictionary<string, object> { { "floor", floor }, { "wall", wall } };
        if (!string.IsNullOrEmpty(sky)) env["sky"] = sky;
        if (!string.IsNullOrEmpty(light)) env["light"] = light;
        var root = new Dictionary<string, object>
        {
            { "name", name }, { "title", title }, { "prompt", prompt }, { "generator", generator }, { "layout", layout },
            { "env", env },
            { "block", new Dictionary<string, object> { { "w", blockW }, { "d", blockD }, { "h", maxHeight } } },
            { "cells", map },
        };
        return MiniJson.Serialize(root, true);
    }
}

/// <summary>The block ids in the firmware table and what each one stands for (editable on BoardSceneDirector).</summary>
public static class BoardBlockIds
{
    public static readonly string[] Ids = { "R1k", "R2k2", "R3k3", "R4k7", "R10k", "R22k", "R47k", "R100k" };
    public static readonly string[] DefaultRoles = { "counter", "plant", "lamp", "shelf", "display figure", "display table", "seating", "photo spot" };
    static readonly Dictionary<string, string> roles = new Dictionary<string, string>();

    /// <summary>What a block id stands for: the team's setting if one is given, else the placeholder meaning.</summary>
    public static string Role(string id)
    {
        if (id == "?") return "unknown block";
        string r;
        if (id != null && roles.TryGetValue(id, out r) && !string.IsNullOrEmpty(r)) return r;
        int i = Array.IndexOf(Ids, id);
        return i >= 0 ? DefaultRoles[i] : id;
    }

    public static void SetRole(string id, string role)
    {
        if (!string.IsNullOrEmpty(id)) roles[id] = role ?? "";
    }

    /// <summary>Colour of a plain block, from its id.</summary>
    public static string ColorHex(string id)
    {
        if (id == "?") return "#808080";
        int h = 0;
        foreach (char ch in id ?? "") h = h * 31 + ch;
        return "#" + UnityEngine.ColorUtility.ToHtmlStringRGB(UnityEngine.Color.HSVToRGB((Math.Abs(h) % 360) / 360f, 0.55f, 0.9f));
    }

    /// <summary>Furniture kinds the offline generator can build, in the order of DefaultRoles.</summary>
    public static readonly string[] Kinds = { "counter", "plant", "lamp", "shelf", "figure", "table", "seating", "photo" };

    /// <summary>The furniture kind (counter, plant, ...) a role text is closest to; the offline generator uses it.</summary>
    public static string Kind(string id)
    {
        string role = Role(id).ToLowerInvariant();
        // more specific words first ("display figure" before "display", "bookshelf" before "book")
        string[][] words =
        {
            new[] { "figure", "mannequin", "character", "person", "staff", "visitor", "statue", "doll" },
            new[] { "table", "desk", "plinth", "podium", "stand", "island" },
            new[] { "seat", "sofa", "bench", "chair", "stool", "couch", "lounge", "armchair" },
            new[] { "photo", "sign", "backdrop", "arch", "frame", "screen", "mirror", "logo" },
            new[] { "counter", "checkout", "cashier", "bar", "reception", "kiosk", "booth" },
            new[] { "plant", "tree", "flower", "green", "pot", "palm", "bush" },
            new[] { "lamp", "light", "lantern", "chandelier", "candle" },
            new[] { "shelf", "shelves", "book", "rack", "cabinet", "display", "wardrobe", "case" },
        };
        string[] kinds = { "figure", "table", "seating", "photo", "counter", "plant", "lamp", "shelf" };
        for (int k = 0; k < words.Length; k++)
            foreach (var w in words[k])
                if (role.Contains(w)) return kinds[k];
        int i = Array.IndexOf(Ids, id);
        return i >= 0 ? Kinds[i] : "unknown";
    }
}
