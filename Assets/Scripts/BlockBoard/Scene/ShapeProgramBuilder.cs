// ShapeProgramBuilder.cs
// Turns a blockstage shape program (python/blockstage/SHAPE_SPEC.md) into Unity meshes.
//
// Shape program frame (as written by the generator): origin = centre of the block's footprint on the floor,
// x = width, y = depth (the object's front faces -y), z = up, metres.
// Unity: y is up. So a spec point (x, y, z) becomes Unity (x, z, y): spec -y (front) = Unity -Z = toward the
// user (the R1 side of the board), which is where the board's front is.
//
// Parts: box (p, s), cyl (p, r, h, r2, axis), sph (p, r, s), tor (p, R, r, arc), plus c (colour),
// m (matte / metal / glass / emit), rot ([rx, ry, rz] degrees, X then Y then Z, about the part centre)
// and rep ({"n", "d"} or a list of two for a grid). Same rules as python/blockstage/shapes.py.

using System;
using System.Collections.Generic;
using UnityEngine;

public static class ShapeProgramBuilder
{
    static Mesh cubeMesh, sphereMesh;
    static readonly Dictionary<string, Mesh> meshCache = new Dictionary<string, Mesh>();
    static readonly Dictionary<string, Material> materialCache = new Dictionary<string, Material>();
    static Shader litShader;

    /// <summary>
    /// Builds the object as a new GameObject (children = parts). The root is at the footprint centre on the floor,
    /// scaled so that the spec's metres times <paramref name="scale"/> become Unity units.
    /// </summary>
    public static GameObject Build(ConceptObject obj, float scale, string name)
    {
        var root = new GameObject(name);
        root.transform.localScale = Vector3.one * scale;
        int built = 0;
        if (obj != null && obj.parts != null)
        {
            foreach (var p in Expand(obj.parts))
            {
                try { if (BuildPart(p, root.transform)) built++; }
                catch (Exception e) { Debug.LogWarning("[ShapeProgram] skipped a part of " + name + ": " + e.Message); }
            }
        }
        if (built == 0) BuildPlaceholder(root.transform, "#9a9a9a");
        return root;
    }

    /// <summary>Plain block for unknown ids or objects without parts.</summary>
    public static void BuildPlaceholder(Transform parent, string color)
    {
        var d = new Dictionary<string, object>
        {
            { "t", "box" }, { "p", new List<object> { 0.0, 0.0, 0.15 } },
            { "s", new List<object> { 0.42, 0.42, 0.3 } }, { "c", color },
        };
        BuildPart(d, parent);
    }

    // ------------------------------------------------------------ rep

    public static List<Dictionary<string, object>> Expand(List<object> parts)
    {
        var outList = new List<Dictionary<string, object>>();
        foreach (var o in parts)
        {
            var part = MiniJson.Obj(o);
            if (part == null) continue;
            object repObj = MiniJson.Get(part, "rep");
            var reps = new List<Dictionary<string, object>>();
            if (repObj is Dictionary<string, object>) reps.Add((Dictionary<string, object>)repObj);
            else if (repObj is List<object>) foreach (var r in (List<object>)repObj) { var rd = MiniJson.Obj(r); if (rd != null) reps.Add(rd); }
            if (reps.Count == 0) { outList.Add(part); continue; }

            float[] p0 = MiniJson.Floats(MiniJson.Get(part, "p")) ?? new float[3];
            var counts = new int[reps.Count];
            var steps = new float[reps.Count][];
            for (int k = 0; k < reps.Count; k++)
            {
                counts[k] = Mathf.Clamp(Mathf.RoundToInt(MiniJson.Num(reps[k], "n", 1)), 0, 64);
                steps[k] = MiniJson.Floats(MiniJson.Get(reps[k], "d")) ?? new float[3];
            }
            var idx = new int[reps.Count];
            while (true)
            {
                bool any = true;
                for (int k = 0; k < counts.Length; k++) if (counts[k] == 0) any = false;
                if (!any) break;
                var q = new Dictionary<string, object>(part);
                q.Remove("rep");
                var p = new List<object>();
                for (int a = 0; a < 3; a++)
                {
                    double v = a < p0.Length ? p0[a] : 0;
                    for (int k = 0; k < reps.Count; k++) v += idx[k] * (a < steps[k].Length ? steps[k][a] : 0);
                    p.Add(v);
                }
                q["p"] = p;
                outList.Add(q);
                int j = reps.Count - 1;   // next index combination
                while (j >= 0) { idx[j]++; if (idx[j] < counts[j]) break; idx[j] = 0; j--; }
                if (j < 0) break;
            }
        }
        return outList;
    }

    // ------------------------------------------------------------ one part

    static bool BuildPart(Dictionary<string, object> part, Transform parent)
    {
        string t = MiniJson.Str(part, "t");
        float[] p = MiniJson.Floats(MiniJson.Get(part, "p")) ?? new float[3];
        Vector3 pos = SpecToUnity(At(p, 0), At(p, 1), At(p, 2));

        Mesh mesh;
        Vector3 scale;
        string axis = "z";
        switch (t)
        {
            case "box":
            {
                float[] s = MiniJson.Floats(MiniJson.Get(part, "s")) ?? new float[] { 0.1f, 0.1f, 0.1f };
                mesh = Cube();
                scale = new Vector3(At(s, 0), At(s, 2), At(s, 1));
                break;
            }
            case "cyl":
            {
                float r = MiniJson.Num(part, "r", 0.05f);
                float h = MiniJson.Num(part, "h", 0.1f);
                float r2 = MiniJson.Num(part, "r2", r);
                float k = r > 1e-5f ? Mathf.Clamp(r2 / r, 0f, 8f) : 1f;
                axis = MiniJson.Str(part, "axis", "z");
                mesh = Frustum(k);
                scale = new Vector3(2f * r, h, 2f * r);
                break;
            }
            case "sph":
            {
                float r = MiniJson.Num(part, "r", 0.05f);
                float[] s = MiniJson.Floats(MiniJson.Get(part, "s")) ?? new float[] { 1f, 1f, 1f };
                mesh = Sphere();
                scale = new Vector3(2f * r * At(s, 0, 1f), 2f * r * At(s, 2, 1f), 2f * r * At(s, 1, 1f));
                break;
            }
            case "tor":
            {
                float R = MiniJson.Num(part, "R", 0.1f);
                float r = MiniJson.Num(part, "r", 0.02f);
                float arc = MiniJson.Num(part, "arc", 360f);
                mesh = Torus(R, r, arc);
                scale = Vector3.one;
                break;
            }
            default:
                return false;
        }

        var go = new GameObject(t);
        go.transform.SetParent(parent, false);
        go.transform.localPosition = pos;
        float[] rot = MiniJson.Floats(MiniJson.Get(part, "rot"));
        go.transform.localRotation = SpecRotation(rot, axis);
        go.transform.localScale = scale;
        go.AddComponent<MeshFilter>().sharedMesh = mesh;
        var mr = go.AddComponent<MeshRenderer>();
        string kind = MiniJson.Str(part, "m", "matte");
        mr.sharedMaterial = MaterialFor(MiniJson.Str(part, "c", "#bbbbbb"), kind);
        if (kind == "glass") mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        return true;
    }

    static float At(float[] a, int i, float fallback = 0f) { return a != null && i < a.Length ? a[i] : fallback; }

    public static Vector3 SpecToUnity(float x, float y, float z) { return new Vector3(x, z, y); }

    /// <summary>
    /// Spec rotation (right-handed, z up): R = Rz·Ry·Rx · A, where A turns the cylinder's default z axis to "x" or "y".
    /// The Unity object's forward (+Z) is the spec's local +y and its up (+Y) is the spec's local +z.
    /// </summary>
    public static Quaternion SpecRotation(float[] rotDeg, string axis)
    {
        double[,] m = Identity();
        if (axis == "x") m = RotY(90);
        else if (axis == "y") m = RotX(-90);
        if (rotDeg != null && rotDeg.Length >= 3 && (rotDeg[0] != 0 || rotDeg[1] != 0 || rotDeg[2] != 0))
            m = Mul(Mul(Mul(RotZ(rotDeg[2]), RotY(rotDeg[1])), RotX(rotDeg[0])), m);
        Vector3 fwd = SpecToUnity((float)m[0, 1], (float)m[1, 1], (float)m[2, 1]);
        Vector3 up = SpecToUnity((float)m[0, 2], (float)m[1, 2], (float)m[2, 2]);
        return Quaternion.LookRotation(fwd, up);
    }

    static double[,] Identity() { return new double[,] { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } }; }
    static double[,] RotX(double deg) { double a = deg * Math.PI / 180, c = Math.Cos(a), s = Math.Sin(a); return new double[,] { { 1, 0, 0 }, { 0, c, -s }, { 0, s, c } }; }
    static double[,] RotY(double deg) { double a = deg * Math.PI / 180, c = Math.Cos(a), s = Math.Sin(a); return new double[,] { { c, 0, s }, { 0, 1, 0 }, { -s, 0, c } }; }
    static double[,] RotZ(double deg) { double a = deg * Math.PI / 180, c = Math.Cos(a), s = Math.Sin(a); return new double[,] { { c, -s, 0 }, { s, c, 0 }, { 0, 0, 1 } }; }

    static double[,] Mul(double[,] a, double[,] b)
    {
        var r = new double[3, 3];
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                r[i, j] = a[i, 0] * b[0, j] + a[i, 1] * b[1, j] + a[i, 2] * b[2, j];
        return r;
    }

    // ------------------------------------------------------------ meshes

    static Mesh Cube()
    {
        if (cubeMesh == null) cubeMesh = GrabPrimitive(PrimitiveType.Cube);
        return cubeMesh;
    }

    static Mesh Sphere()
    {
        if (sphereMesh == null) sphereMesh = GrabPrimitive(PrimitiveType.Sphere);
        return sphereMesh;
    }

    static Mesh GrabPrimitive(PrimitiveType type)
    {
        var tmp = GameObject.CreatePrimitive(type);
        var mesh = tmp.GetComponent<MeshFilter>().sharedMesh;
        UnityEngine.Object.Destroy(tmp);
        return mesh;
    }

    /// <summary>Cylinder / cone along +Y from -0.5 to +0.5, radius 0.5 at the bottom and 0.5·k at the top.</summary>
    static Mesh Frustum(float k)
    {
        k = Mathf.Round(k * 50f) / 50f;
        string key = "frustum" + k;
        Mesh m;
        if (meshCache.TryGetValue(key, out m)) return m;

        const int seg = 28;
        float rb = 0.5f, rt = 0.5f * k;
        var v = new List<Vector3>();
        var n = new List<Vector3>();
        var tris = new List<int>();
        float slope = rb - rt;   // height is 1
        for (int i = 0; i <= seg; i++)
        {
            float a = i * Mathf.PI * 2f / seg;
            float c = Mathf.Cos(a), s = Mathf.Sin(a);
            Vector3 normal = new Vector3(c, slope, s).normalized;
            v.Add(new Vector3(c * rb, -0.5f, s * rb)); n.Add(normal);
            v.Add(new Vector3(c * rt, 0.5f, s * rt)); n.Add(normal);
        }
        for (int i = 0; i < seg; i++)
        {
            int a = i * 2, b = a + 1, c = a + 2, d = a + 3;
            tris.AddRange(new[] { a, b, c, c, b, d });
        }
        Cap(v, n, tris, -0.5f, rb, seg, Vector3.down);
        if (rt > 0.001f) Cap(v, n, tris, 0.5f, rt, seg, Vector3.up);
        m = MakeMesh(key, v, n, tris);
        meshCache[key] = m;
        return m;
    }

    static void Cap(List<Vector3> v, List<Vector3> n, List<int> tris, float y, float r, int seg, Vector3 normal)
    {
        int center = v.Count;
        v.Add(new Vector3(0, y, 0)); n.Add(normal);
        for (int i = 0; i <= seg; i++)
        {
            float a = i * Mathf.PI * 2f / seg;
            v.Add(new Vector3(Mathf.Cos(a) * r, y, Mathf.Sin(a) * r)); n.Add(normal);
        }
        for (int i = 0; i < seg; i++) tris.AddRange(new[] { center, center + 1 + i, center + 2 + i });
    }

    /// <summary>Torus lying in the spec's XY plane (Unity XZ); the arc starts at +x and runs toward spec +y (Unity +Z).</summary>
    static Mesh Torus(float R, float r, float arcDeg)
    {
        arcDeg = Mathf.Clamp(arcDeg, 1f, 360f);
        string key = "torus" + Mathf.Round(R * 1000) + "_" + Mathf.Round(r * 1000) + "_" + Mathf.Round(arcDeg);
        Mesh m;
        if (meshCache.TryGetValue(key, out m)) return m;

        int segU = Mathf.Max(6, Mathf.RoundToInt(48 * arcDeg / 360f)), segV = 12;
        float arc = arcDeg * Mathf.Deg2Rad;
        var v = new List<Vector3>();
        var n = new List<Vector3>();
        var tris = new List<int>();
        for (int i = 0; i <= segU; i++)
        {
            float u = arc * i / segU;
            var radial = new Vector3(Mathf.Cos(u), 0f, Mathf.Sin(u));
            for (int j = 0; j <= segV; j++)
            {
                float w = Mathf.PI * 2f * j / segV;
                Vector3 normal = radial * Mathf.Cos(w) + Vector3.up * Mathf.Sin(w);
                v.Add(radial * R + normal * r);
                n.Add(normal);
            }
        }
        for (int i = 0; i < segU; i++)
            for (int j = 0; j < segV; j++)
            {
                int a = i * (segV + 1) + j, b = a + segV + 1, c = a + 1, d = b + 1;
                tris.AddRange(new[] { a, b, c, c, b, d });
            }
        m = MakeMesh(key, v, n, tris);
        meshCache[key] = m;
        return m;
    }

    static Mesh MakeMesh(string name, List<Vector3> v, List<Vector3> n, List<int> tris)
    {
        // Make every triangle face along its vertex normal (Unity draws clockwise front faces)
        for (int i = 0; i < tris.Count; i += 3)
        {
            Vector3 a = v[tris[i]], b = v[tris[i + 1]], c = v[tris[i + 2]];
            Vector3 face = Vector3.Cross(b - a, c - a);
            Vector3 normal = n[tris[i]] + n[tris[i + 1]] + n[tris[i + 2]];
            if (Vector3.Dot(face, normal) < 0f) { int t = tris[i + 1]; tris[i + 1] = tris[i + 2]; tris[i + 2] = t; }
        }
        var mesh = new Mesh { name = name };
        mesh.SetVertices(v);
        mesh.SetNormals(n);
        mesh.SetTriangles(tris, 0);
        mesh.RecalculateBounds();
        return mesh;
    }

    // ------------------------------------------------------------ materials

    public static Color ParseColor(string hex, Color fallback)
    {
        Color c;
        if (!string.IsNullOrEmpty(hex) && ColorUtility.TryParseHtmlString(hex.Trim(), out c)) return c;
        return fallback;
    }

    public static Material MaterialFor(string hex, string kind)
    {
        string key = (hex ?? "") + "|" + (kind ?? "");
        Material m;
        if (materialCache.TryGetValue(key, out m) && m != null) return m;

        if (litShader == null) litShader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
        m = new Material(litShader) { name = key };
        Color c = ParseColor(hex, new Color(0.73f, 0.73f, 0.73f));
        bool urp = litShader.name.StartsWith("Universal");
        SetFloat(m, "_Smoothness", 0.25f);
        SetFloat(m, "_Glossiness", 0.25f);
        switch (kind)
        {
            case "metal":
                SetFloat(m, "_Metallic", 0.75f);
                SetFloat(m, "_Smoothness", 0.65f);
                SetFloat(m, "_Glossiness", 0.65f);
                break;
            case "emit":
                m.EnableKeyword("_EMISSION");
                if (m.HasProperty("_EmissionColor")) m.SetColor("_EmissionColor", c * 1.4f);
                m.globalIlluminationFlags = MaterialGlobalIlluminationFlags.RealtimeEmissive;
                break;
            case "glass":
                c.a = 0.35f;
                SetFloat(m, "_Smoothness", 0.95f);
                SetFloat(m, "_Glossiness", 0.95f);
                if (urp)
                {
                    SetFloat(m, "_Surface", 1f);
                    SetFloat(m, "_Blend", 0f);
                    SetFloat(m, "_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
                    SetFloat(m, "_DstBlend", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                    SetFloat(m, "_ZWrite", 0f);
                    m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                    m.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
                }
                break;
        }
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        if (m.HasProperty("_Color")) m.SetColor("_Color", c);
        materialCache[key] = m;
        return m;
    }

    static void SetFloat(Material m, string prop, float v)
    {
        if (m.HasProperty(prop)) m.SetFloat(prop, v);
    }
}
