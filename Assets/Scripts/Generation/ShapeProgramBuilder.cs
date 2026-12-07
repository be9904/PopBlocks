// ShapeProgramBuilder.cs
// Builds a Unity GameObject from a blockstage shape program (python/blockstage/SHAPE_SPEC.md):
// a JSON list of primitive parts (box, cyl, sph, tor) with colour, material hint, rotation and repeats.
// One Mesh per object, one submesh per (colour, material hint). Same tessellation as
// python/genserver/meshing.py, so the runtime object and the exported .glb/.obj look the same.
//
// Frames
//   shape program : x right, y back (away from the person), z up, origin = footprint centre on the floor,
//                   the object's front faces -y
//   Unity         : (x, y, z) -> (x, z, y). So the pivot is the footprint centre on the floor and the
//                   front faces -Z, i.e. towards the person standing in front of row R1.
//   The swap of y and z mirrors the mesh, so the triangle winding is flipped while building.

using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.Rendering;

public static class ShapeProgramBuilder
{
    public const int CylSeg = 24, SphU = 24, SphV = 12, TorSeg = 32, TorTube = 12;

    /// <summary>Returns the material for a part (hint = matte / metal / glass / emit).</summary>
    public delegate Material MaterialProvider(string hint, Color color);

    /// <summary>Shape program JSON ({"label","prompt","parts":[...]} or just the parts list) → GameObject.</summary>
    public static GameObject Build(string json, string name, MaterialProvider materials, List<string> warnings = null)
    {
        object root = PopJson.Parse(json);
        List<object> parts = root as List<object> ?? PopJson.List(root, "parts");
        if (parts == null) throw new FormatException("no \"parts\" list in the shape program");
        return BuildFromParts(parts, name, materials, warnings);
    }

    public static GameObject BuildFromParts(List<object> parts, string name, MaterialProvider materials, List<string> warnings = null)
    {
        var groupKeys = new List<string>();
        var groups = new Dictionary<string, List<int>>();
        var verts = new List<Vector3>();
        var partVerts = new List<Vector3>();
        var partTris = new List<int>();
        int index = 0;
        foreach (var part in Expand(parts, warnings))
        {
            partVerts.Clear();
            partTris.Clear();
            try
            {
                PartMesh(part, partVerts, partTris);
            }
            catch (Exception e)
            {
                if (warnings != null) warnings.Add("part " + index + " skipped: " + e.Message);
                index++;
                continue;
            }
            index++;
            string key = MaterialKey(part);
            List<int> tris;
            if (!groups.TryGetValue(key, out tris))
            {
                tris = new List<int>();
                groups[key] = tris;
                groupKeys.Add(key);
            }
            int baseIndex = verts.Count;
            verts.AddRange(partVerts);
            foreach (int t in partTris) tris.Add(t + baseIndex);
        }

        var go = new GameObject(string.IsNullOrEmpty(name) ? "ShapeProgram" : name);
        if (verts.Count == 0)
        {
            if (warnings != null) warnings.Add("no valid parts");
            return go;
        }
        var mesh = new Mesh();
        mesh.name = go.name;
        if (verts.Count > 65000) mesh.indexFormat = IndexFormat.UInt32;
        mesh.SetVertices(verts);
        mesh.subMeshCount = groupKeys.Count;
        var mats = new Material[groupKeys.Count];
        for (int i = 0; i < groupKeys.Count; i++)
        {
            mesh.SetTriangles(groups[groupKeys[i]], i);
            string[] kv = groupKeys[i].Split('|');
            mats[i] = materials != null ? materials(kv[1], ParseColor(kv[0])) : null;
        }
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();
        go.AddComponent<MeshFilter>().sharedMesh = mesh;
        go.AddComponent<MeshRenderer>().sharedMaterials = mats;
        return go;
    }

    // ------------------------------------------------------------ parts

    /// <summary>Resolve "rep" ({"n","d"} or a list of them for a grid) into single parts.</summary>
    public static List<Dictionary<string, object>> Expand(List<object> parts, List<string> warnings = null)
    {
        var outList = new List<Dictionary<string, object>>();
        foreach (object o in parts)
        {
            var part = o as Dictionary<string, object>;
            if (part == null) continue;
            object repObj;
            part.TryGetValue("rep", out repObj);
            var reps = new List<Dictionary<string, object>>();
            if (repObj is Dictionary<string, object>) reps.Add((Dictionary<string, object>)repObj);
            else if (repObj is List<object>)
                foreach (object r in (List<object>)repObj)
                    if (r is Dictionary<string, object>) reps.Add((Dictionary<string, object>)r);
            if (reps.Count == 0) { outList.Add(part); continue; }

            double[] p0 = Vec(part, "p", null);
            if (p0 == null) { if (warnings != null) warnings.Add("rep part without p skipped"); continue; }
            var counts = new int[reps.Count];
            var steps = new double[reps.Count][];
            int total = 1;
            for (int k = 0; k < reps.Count; k++)
            {
                counts[k] = Math.Max(0, (int)PopJson.Num(reps[k], "n", 1));
                steps[k] = Vec(reps[k], "d", new double[3]);
                total *= counts[k];
            }
            if (total > 2000) { if (warnings != null) warnings.Add("rep too large, capped"); total = 0; }
            var idx = new int[reps.Count];
            for (int n = 0; n < total; n++)
            {
                int rest = n;
                for (int k = reps.Count - 1; k >= 0; k--) { idx[k] = rest % counts[k]; rest /= counts[k]; }
                var p = new List<object> { p0[0], p0[1], p0[2] };
                for (int k = 0; k < reps.Count; k++)
                    for (int a = 0; a < 3; a++) p[a] = (double)p[a] + idx[k] * steps[k][a];
                var q = new Dictionary<string, object>(part);
                q.Remove("rep");
                q["p"] = p;
                outList.Add(q);
            }
        }
        return outList;
    }

    static string MaterialKey(Dictionary<string, object> part)
    {
        string m = PopJson.Str(part, "m", "matte");
        if (m != "metal" && m != "glass" && m != "emit") m = "matte";
        return PopJson.Str(part, "c", "#bbbbbb").ToLowerInvariant() + "|" + m;
    }

    /// <summary>One part → vertices (Unity frame) and triangles appended to the lists.</summary>
    public static void PartMesh(Dictionary<string, object> part, List<Vector3> outVerts, List<int> outTris)
    {
        string t = PopJson.Str(part, "t", "");
        var v = new List<double[]>();
        var tris = new List<int>();
        double[] S = { 1, 1, 1 };
        double[,] A = Identity();
        if (t == "box")
        {
            Box(v, tris);
            S = Vec(part, "s", null) ?? throw new FormatException("box needs s");
        }
        else if (t == "cyl")
        {
            double r = Need(part, "r");
            Frustum(v, tris, r, PopJson.Num(part, "r2", r), Need(part, "h"));
            string axis = PopJson.Str(part, "axis", "z");
            if (axis == "y") A = new double[,] { { 1, 0, 0 }, { 0, 0, 1 }, { 0, -1, 0 } };      // Rx(-90): z -> +y
            else if (axis == "x") A = new double[,] { { 0, 0, 1 }, { 0, 1, 0 }, { -1, 0, 0 } }; // Ry(+90): z -> +x
        }
        else if (t == "sph")
        {
            Sphere(v, tris, Need(part, "r"));
            S = Vec(part, "s", new double[] { 1, 1, 1 });
        }
        else if (t == "tor")
        {
            Torus(v, tris, Need(part, "R"), Need(part, "r"), PopJson.Num(part, "arc", 360));
        }
        else throw new FormatException("unknown part type '" + t + "'");

        double[] p = Vec(part, "p", null) ?? throw new FormatException(t + " needs p");
        double[,] M = Mul(RotMatrix(Vec(part, "rot", new double[3])), A);
        int baseIndex = outVerts.Count;
        foreach (var x in v)
        {
            double sx = x[0] * S[0], sy = x[1] * S[1], sz = x[2] * S[2];
            double qx = M[0, 0] * sx + M[0, 1] * sy + M[0, 2] * sz + p[0];
            double qy = M[1, 0] * sx + M[1, 1] * sy + M[1, 2] * sz + p[1];
            double qz = M[2, 0] * sx + M[2, 1] * sy + M[2, 2] * sz + p[2];
            outVerts.Add(new Vector3((float)qx, (float)qz, (float)qy));   // shape (x, y, z) -> Unity (x, z, y)
        }
        for (int i = 0; i < tris.Count; i += 3)
        {   // mirrored frame: flip the winding so the faces still point outwards
            outTris.Add(tris[i] + baseIndex);
            outTris.Add(tris[i + 2] + baseIndex);
            outTris.Add(tris[i + 1] + baseIndex);
        }
    }

    // ------------------------------------------------------------ canonical primitives (shape frame, outward winding)

    static void Box(List<double[]> v, List<int> t)
    {
        int[][] faces =
        {
            new[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 }, new[] { -1, 0, 0, 0, 0, 1, 0, 1, 0 },
            new[] { 0, 1, 0, 0, 0, 1, 1, 0, 0 }, new[] { 0, -1, 0, 1, 0, 0, 0, 0, 1 },
            new[] { 0, 0, 1, 1, 0, 0, 0, 1, 0 }, new[] { 0, 0, -1, 0, 1, 0, 1, 0, 0 },
        };
        int[] su = { -1, 1, 1, -1 }, sw = { -1, -1, 1, 1 };
        foreach (var f in faces)
        {
            int b = v.Count;
            for (int k = 0; k < 4; k++)
                v.Add(new double[]
                {
                    0.5 * f[0] + 0.5 * su[k] * f[3] + 0.5 * sw[k] * f[6],
                    0.5 * f[1] + 0.5 * su[k] * f[4] + 0.5 * sw[k] * f[7],
                    0.5 * f[2] + 0.5 * su[k] * f[5] + 0.5 * sw[k] * f[8],
                });
            t.AddRange(new[] { b, b + 1, b + 2, b, b + 2, b + 3 });
        }
    }

    static void Frustum(List<double[]> v, List<int> t, double r1, double r2, double h)
    {
        int n = CylSeg;
        int b0 = v.Count;
        for (int i = 0; i < n; i++) v.Add(Ring(r1, i, n, -h / 2));
        int t0 = v.Count;
        for (int i = 0; i < n; i++) v.Add(Ring(r2, i, n, h / 2));
        for (int i = 0; i < n; i++)
        {
            int j = (i + 1) % n;
            if (r1 > 1e-9) t.AddRange(new[] { b0 + i, b0 + j, t0 + j });
            if (r2 > 1e-9) t.AddRange(new[] { b0 + i, t0 + j, t0 + i });
        }
        if (r1 > 1e-9)
        {
            int c = v.Count;
            v.Add(new double[] { 0, 0, -h / 2 });
            for (int i = 0; i < n; i++) v.Add(Ring(r1, i, n, -h / 2));
            for (int i = 0; i < n; i++) t.AddRange(new[] { c, c + 1 + (i + 1) % n, c + 1 + i });
        }
        if (r2 > 1e-9)
        {
            int c = v.Count;
            v.Add(new double[] { 0, 0, h / 2 });
            for (int i = 0; i < n; i++) v.Add(Ring(r2, i, n, h / 2));
            for (int i = 0; i < n; i++) t.AddRange(new[] { c, c + 1 + i, c + 1 + (i + 1) % n });
        }
    }

    static double[] Ring(double r, int i, int n, double z)
    {
        double a = 2 * Math.PI * i / n;
        return new[] { r * Math.Cos(a), r * Math.Sin(a), z };
    }

    static void Sphere(List<double[]> v, List<int> t, double r)
    {
        int nu = SphU, nv = SphV;
        int b = v.Count;
        v.Add(new double[] { 0, 0, -r });
        for (int j = 1; j < nv; j++)
        {
            double phi = -Math.PI / 2 + Math.PI * j / nv;
            for (int i = 0; i < nu; i++)
            {
                double a = 2 * Math.PI * i / nu;
                v.Add(new[] { r * Math.Cos(phi) * Math.Cos(a), r * Math.Cos(phi) * Math.Sin(a), r * Math.Sin(phi) });
            }
        }
        v.Add(new double[] { 0, 0, r });
        int top = v.Count - 1;
        Func<int, int, int> ring = (j, i) => b + 1 + (j - 1) * nu + (i % nu);
        for (int i = 0; i < nu; i++) t.AddRange(new[] { b, ring(1, i + 1), ring(1, i) });
        for (int j = 1; j < nv - 1; j++)
            for (int i = 0; i < nu; i++)
            {
                int p0 = ring(j, i), p1 = ring(j, i + 1), p2 = ring(j + 1, i + 1), p3 = ring(j + 1, i);
                t.AddRange(new[] { p0, p1, p2, p0, p2, p3 });
            }
        for (int i = 0; i < nu; i++) t.AddRange(new[] { ring(nv - 1, i), ring(nv - 1, i + 1), top });
    }

    static void Torus(List<double[]> v, List<int> t, double R, double r, double arcDeg)
    {
        bool full = arcDeg >= 359.9;
        int seg = full ? TorSeg : Math.Max(2, (int)Math.Ceiling(TorSeg * arcDeg / 360.0));
        int nu = full ? seg : seg + 1;
        double arc = (full ? 360.0 : arcDeg) * Math.PI / 180.0;
        int tube = TorTube;
        int b = v.Count;
        for (int i = 0; i < nu; i++)
        {
            double u = arc * i / seg;
            for (int j = 0; j < tube; j++) v.Add(TorusPoint(R, r, u, 2 * Math.PI * j / tube));
        }
        for (int i = 0; i < seg; i++)
        {
            int i2 = (i + 1) % nu;
            for (int j = 0; j < tube; j++)
            {
                int j2 = (j + 1) % tube;
                int a = b + i * tube + j, bb = b + i2 * tube + j, c = b + i2 * tube + j2, d = b + i * tube + j2;
                t.AddRange(new[] { a, bb, c, a, c, d });
            }
        }
        if (full) return;
        for (int end = 0; end < 2; end++)
        {
            double u = end == 0 ? 0 : arc;
            int c = v.Count;
            v.Add(new[] { R * Math.Cos(u), R * Math.Sin(u), 0 });
            for (int j = 0; j < tube; j++) v.Add(TorusPoint(R, r, u, 2 * Math.PI * j / tube));
            for (int j = 0; j < tube; j++)
            {
                int a = c + 1 + j, bb = c + 1 + (j + 1) % tube;
                if (end == 0) t.AddRange(new[] { c, a, bb });
                else t.AddRange(new[] { c, bb, a });
            }
        }
    }

    static double[] TorusPoint(double R, double r, double u, double w)
    {
        return new[] { (R + r * Math.Cos(w)) * Math.Cos(u), (R + r * Math.Cos(w)) * Math.Sin(u), r * Math.Sin(w) };
    }

    // ------------------------------------------------------------ math helpers

    /// <summary>Euler degrees applied X, then Y, then Z (R = Rz·Ry·Rx), as in blockstage/shapes.py.</summary>
    public static double[,] RotMatrix(double[] rotDeg)
    {
        double rx = rotDeg[0] * Math.PI / 180, ry = rotDeg[1] * Math.PI / 180, rz = rotDeg[2] * Math.PI / 180;
        double cx = Math.Cos(rx), sx = Math.Sin(rx), cy = Math.Cos(ry), sy = Math.Sin(ry), cz = Math.Cos(rz), sz = Math.Sin(rz);
        return new[,]
        {
            { cz * cy, cz * sy * sx - sz * cx, cz * sy * cx + sz * sx },
            { sz * cy, sz * sy * sx + cz * cx, sz * sy * cx - cz * sx },
            { -sy, cy * sx, cy * cx },
        };
    }

    static double[,] Identity() { return new double[,] { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } }; }

    static double[,] Mul(double[,] a, double[,] b)
    {
        var m = new double[3, 3];
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                m[i, j] = a[i, 0] * b[0, j] + a[i, 1] * b[1, j] + a[i, 2] * b[2, j];
        return m;
    }

    static double Need(Dictionary<string, object> part, string key)
    {
        if (!PopJson.Has(part, key)) throw new FormatException(PopJson.Str(part, "t", "?") + " needs " + key);
        return PopJson.Num(part, key);
    }

    static double[] Vec(Dictionary<string, object> d, string key, double[] fallback)
    {
        var list = PopJson.List(d, key);
        if (list == null || list.Count < 3) return fallback;
        var r = new double[3];
        for (int i = 0; i < 3; i++) r[i] = list[i] is double ? (double)list[i] : Convert.ToDouble(list[i], CultureInfo.InvariantCulture);
        return r;
    }

    public static Color ParseColor(string hex)
    {
        Color c;
        if (!string.IsNullOrEmpty(hex) && ColorUtility.TryParseHtmlString(hex.StartsWith("#") ? hex : "#" + hex, out c)) return c;
        return new Color(0.73f, 0.73f, 0.73f, 1f);
    }
}

/// <summary>
/// Materials for shape programs: one material per (hint, colour), cloned from the template materials
/// you assign (recommended: URP Lit materials; make the glass one Transparent), or created from the
/// URP Lit shader when a template is missing.
/// </summary>
public class ShapeMaterials
{
    public Material matte, metal, glass, emit;
    readonly Dictionary<string, Material> cache = new Dictionary<string, Material>();

    public Material Get(string hint, Color color)
    {
        string key = hint + "|" + ColorUtility.ToHtmlStringRGB(color);
        Material m;
        if (cache.TryGetValue(key, out m) && m != null) return m;
        Material template = hint == "metal" ? metal : hint == "glass" ? glass : hint == "emit" ? emit : matte;
        if (template == null) template = matte;
        if (template != null)
        {
            m = new Material(template);
        }
        else
        {
            Shader sh = Shader.Find("Universal Render Pipeline/Lit");
            if (sh == null) sh = Shader.Find("Standard");
            m = new Material(sh);
            if (hint == "glass") MakeTransparent(m);
        }
        m.name = "Gen_" + hint + "_" + ColorUtility.ToHtmlStringRGB(color);
        if (hint == "glass") color.a = 0.35f;
        SetColor(m, "_BaseColor", color);
        SetColor(m, "_Color", color);
        if (hint == "metal")
        {
            SetFloat(m, "_Metallic", 0.9f);
            SetFloat(m, "_Smoothness", 0.7f);
            SetFloat(m, "_Glossiness", 0.7f);
        }
        else if (hint != "glass")
        {
            SetFloat(m, "_Smoothness", 0.25f);
            SetFloat(m, "_Glossiness", 0.25f);
        }
        if (hint == "emit")
        {
            m.EnableKeyword("_EMISSION");
            SetColor(m, "_EmissionColor", color * 1.5f);
            m.globalIlluminationFlags = MaterialGlobalIlluminationFlags.RealtimeEmissive;
        }
        cache[key] = m;
        return m;
    }

    public void Clear()
    {
        foreach (var m in cache.Values)
            if (m != null) UnityEngine.Object.Destroy(m);
        cache.Clear();
    }

    static void SetColor(Material m, string prop, Color c) { if (m.HasProperty(prop)) m.SetColor(prop, c); }
    static void SetFloat(Material m, string prop, float f) { if (m.HasProperty(prop)) m.SetFloat(prop, f); }

    // URP Lit switched to Transparent from code. Not verified on every URP version: if glass looks
    // opaque, assign a Transparent URP Lit material to the "glass" slot instead.
    static void MakeTransparent(Material m)
    {
        SetFloat(m, "_Surface", 1f);
        SetFloat(m, "_Blend", 0f);
        SetFloat(m, "_SrcBlend", (float)BlendMode.SrcAlpha);
        SetFloat(m, "_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
        SetFloat(m, "_ZWrite", 0f);
        m.SetOverrideTag("RenderType", "Transparent");
        m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
        m.renderQueue = (int)RenderQueue.Transparent;
    }
}
