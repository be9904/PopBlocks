// GeneratedLook.cs
// Makes AI meshes (TRELLIS .glb / .fbx) look right under the scene's lights. GenerationClient applies it once to each
// object template; the copies on the cells share the result.
//
//  1) Metallic: TRELLIS v1 writes no metallic value, and glTF's default is 1 (bare metal). Metal has no diffuse
//     colour, so the objects looked dark and the spot lights barely lit them. Materials without a metallic texture get
//     metallic 0. (TRELLIS.2 writes a metallic / roughness texture; those keep it.)
//  2) Brightness: TRELLIS bakes the light of the picture into the colour texture, so objects cut out of a dark photo
//     (night, neon) come out dark. Colour textures whose bright parts are dark get their base colour raised, at most
//     Max Brighten times.
//  3) Emission: off by default. Any emission the file has is turned off, so objects show their plain colours.
//     Optional (Glow From Texture): bright, saturated pixels that stand out from their surroundings (neon tubes,
//     screens, signs) become an emission map, so Bloom makes them glow. It can also catch parts that should not glow
//     (a chair's bright fabric), which is why it is off by default.
//  4) Glow lights (only with Glow From Texture): a small shadowless point light in the average glow colour.
//
// The material copies and textures made here are returned so the caller can destroy them with the template.

using System;
using System.Collections.Generic;
using UnityEngine;
using Object = UnityEngine.Object;

[Serializable]
public class GeneratedLookSettings
{
    [Tooltip("Metallic 0 for materials without a metallic texture (TRELLIS v1 objects otherwise render as dark metal)")]
    public bool fixMetallic = true;

    [Tooltip("Raise the base colour of dark textures so their bright parts reach Target Brightness")]
    public bool brighten = true;
    [Tooltip("Brightness (0..1) the brightest 10% of the colour texture should reach")]
    [Range(0.2f, 1f)] public float targetBrightness = 0.6f;
    [Tooltip("At most this many times brighter")]
    [Range(1f, 4f)] public float maxBrighten = 2f;

    [Tooltip("Turn off any emission the object's file has, so it shows plain colours (unless Glow From Texture is on)")]
    public bool clearEmission = true;
    [Tooltip("Make bright, saturated details of the colour texture glow (emission + Bloom). Off by default: it can " +
             "also light up parts that should not glow.")]
    public bool glowFromTexture = false;
    [Tooltip("Emission strength in linear units (the scene's Bloom starts at about 1.1)")]
    public float glowIntensity = 3f;
    [Tooltip("Pixels darker than this never glow (0..1)")]
    [Range(0f, 1f)] public float glowMinBrightness = 0.45f;
    [Tooltip("Pixels less saturated than this never glow (0..1); white never glows")]
    [Range(0f, 1f)] public float glowMinSaturation = 0.45f;
    [Tooltip("How much brighter than its surroundings a pixel must be to glow (0..1)")]
    [Range(0f, 1f)] public float glowMinContrast = 0.18f;
    [Tooltip("No glow when less than this part of the texture would glow (avoids a few stray pixels)")]
    [Range(0f, 0.1f)] public float glowMinCoverage = 0.003f;

    [Tooltip("Add a small point light in the glow colour to glowing objects (Glow From Texture)")]
    public bool glowLights = false;
    public float glowLightIntensity = 1.5f;
    [Tooltip("Range of the glow light (m)")]
    public float glowLightRange = 2.5f;
}

public static class GeneratedLook
{
    static readonly string[] BaseMaps = { "baseColorTexture", "_BaseMap", "_MainTex" };
    static readonly string[] BaseColors = { "baseColorFactor", "_BaseColor", "_Color" };
    static readonly string[] Metallics = { "metallicFactor", "_Metallic" };
    static readonly string[] MetalMaps = { "metallicRoughnessTexture", "_MetallicGlossMap" };
    static readonly string[] EmissionMaps = { "emissiveTexture", "_EmissionMap" };
    static readonly string[] EmissionColors = { "emissiveFactor", "_EmissionColor" };
    const int MaxReadSize = 1024;

    /// <summary>Applies the look to every material of root (as copies). Returns the made materials and textures;
    /// summary says what changed (for the log).</summary>
    public static List<Object> Apply(GameObject root, GeneratedLookSettings s, out string summary)
    {
        var made = new List<Object>();
        summary = "";
        if (root == null || s == null) return made;
        var copies = new Dictionary<Material, Material>();
        int metal = 0, brightened = 0, glowing = 0, unlit = 0;
        Color glowSum = Color.black;
        float glowCoverage = 0f;
        float maxGain = 1f;
        foreach (var r in root.GetComponentsInChildren<Renderer>(true))
        {
            Material[] mats = r.sharedMaterials;
            bool changed = false;
            for (int i = 0; i < mats.Length; i++)
            {
                Material src = mats[i];
                if (src == null) continue;
                Material m;
                if (!copies.TryGetValue(src, out m))
                {
                    m = new Material(src) { name = src.name + " (look)" };
                    made.Add(m);
                    copies[src] = m;

                    if (s.fixMetallic && !HasTexture(m, MetalMaps) && SetFloat(m, Metallics, 0f)) metal++;
                    if (s.clearEmission && !s.glowFromTexture && ClearEmission(m)) unlit++;

                    Texture baseMap = GetTexture(m, BaseMaps);
                    if (baseMap != null && (s.brighten || s.glowFromTexture))
                    {
                        Color32[] px;
                        int w, h;
                        if (ReadTexture(baseMap, out px, out w, out h))
                        {
                            if (s.brighten)
                            {
                                float gain = Mathf.Clamp(s.targetBrightness / Mathf.Max(0.02f, Percentile90(px)), 1f, s.maxBrighten);
                                if (gain > 1.02f && ScaleColor(m, BaseColors, gain)) { brightened++; maxGain = Mathf.Max(maxGain, gain); }
                            }
                            if (s.glowFromTexture)
                            {
                                Texture2D glow;
                                float coverage;
                                Color avg;
                                if (GlowMap(px, w, h, s, out glow, out coverage, out avg))
                                {
                                    glow.name = baseMap.name + "_glow";
                                    glow.wrapMode = baseMap.wrapMode;
                                    made.Add(glow);
                                    if (SetEmission(m, glow, s.glowIntensity))
                                    {
                                        glowing++;
                                        glowSum += avg * coverage;
                                        glowCoverage += coverage;
                                    }
                                }
                            }
                        }
                    }
                }
                if (m != src) { mats[i] = m; changed = true; }
            }
            if (changed) r.sharedMaterials = mats;
        }

        var notes = new List<string>();
        if (metal > 0) notes.Add("metallic 0 on " + metal + " material(s)");
        if (brightened > 0) notes.Add("colour raised up to x" + maxGain.ToString("0.0"));
        if (glowing > 0) notes.Add("neon glow on " + (glowCoverage * 100f).ToString("0.0") + "% of the texture");
        if (unlit > 0) notes.Add("emission off on " + unlit + " material(s)");
        if (glowing > 0 && s.glowLights && glowCoverage > 0f)
        {
            Light light = AddGlowLight(root, glowSum / glowCoverage, glowCoverage, s);   // part of the template
            if (light != null) notes.Add("glow light " + ColorUtility.ToHtmlStringRGB(light.color));
        }
        summary = notes.Count > 0 ? string.Join(", ", notes.ToArray()) : "no change";
        return made;
    }

    // ------------------------------------------------------------ texture analysis

    // The texture's pixels (sRGB bytes, as stored), at most MaxReadSize on the long side. Works for textures that are
    // not readable from scripts (copies them through a render texture).
    static bool ReadTexture(Texture tex, out Color32[] px, out int w, out int h)
    {
        px = null;
        w = h = 0;
        if (tex.width <= 0 || tex.height <= 0) return false;
        float k = Mathf.Min(1f, (float)MaxReadSize / Mathf.Max(tex.width, tex.height));
        w = Mathf.Max(1, Mathf.RoundToInt(tex.width * k));
        h = Mathf.Max(1, Mathf.RoundToInt(tex.height * k));
        RenderTexture rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
        RenderTexture previous = RenderTexture.active;
        Texture2D read = null;
        try
        {
            Graphics.Blit(tex, rt);
            RenderTexture.active = rt;
            read = new Texture2D(w, h, TextureFormat.RGBA32, false, false);
            read.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
            read.Apply(false);
            px = read.GetPixels32();
        }
        catch (Exception e)
        {
            Debug.LogWarning("[GeneratedLook] could not read texture " + tex.name + ": " + e.Message);
            px = null;
        }
        finally
        {
            RenderTexture.active = previous;
            RenderTexture.ReleaseTemporary(rt);
            if (read != null) Object.Destroy(read);
        }
        return px != null && px.Length == w * h;
    }

    static float Percentile90(Color32[] px)
    {
        var hist = new int[256];
        foreach (var c in px) hist[(int)(0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b)]++;
        int need = (int)(px.Length * 0.9f), sum = 0;
        for (int i = 0; i < 256; i++)
        {
            sum += hist[i];
            if (sum >= need) return i / 255f;
        }
        return 1f;
    }

    // Glow weight per pixel = bright enough x saturated x brighter than its neighbourhood. White is left out: white
    // trim or labels next to dark parts would glow too.
    // Neighbourhood = mean brightness in a square of about 1/20 of the texture (summed-area table).
    internal static bool GlowMap(Color32[] px, int w, int h, GeneratedLookSettings s, out Texture2D map,
                                 out float coverage, out Color avg)
    {
        map = null;
        coverage = 0f;
        avg = Color.black;
        int n = w * h;
        var v = new float[n];
        var sat = new double[(w + 1) * (h + 1)];
        for (int y = 0; y < h; y++)
        {
            double row = 0;
            for (int x = 0; x < w; x++)
            {
                Color32 c = px[y * w + x];
                float b = Mathf.Max(c.r, Mathf.Max(c.g, c.b)) / 255f;
                v[y * w + x] = b;
                row += b;
                sat[(y + 1) * (w + 1) + x + 1] = sat[y * (w + 1) + x + 1] + row;
            }
        }
        int radius = Mathf.Max(2, Mathf.Max(w, h) / 40);
        var outPx = new Color32[n];
        double sumW = 0, sr = 0, sg = 0, sb = 0;
        for (int y = 0; y < h; y++)
        {
            int y0 = Mathf.Max(0, y - radius), y1 = Mathf.Min(h, y + radius + 1);
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                float b = v[i];
                if (b < s.glowMinBrightness) continue;
                int x0 = Mathf.Max(0, x - radius), x1 = Mathf.Min(w, x + radius + 1);
                double area = (double)(x1 - x0) * (y1 - y0);
                double mean = (sat[y1 * (w + 1) + x1] - sat[y0 * (w + 1) + x1] - sat[y1 * (w + 1) + x0] + sat[y0 * (w + 1) + x0]) / area;
                Color32 c = px[i];
                float mn = Mathf.Min(c.r, Mathf.Min(c.g, c.b)) / 255f;
                float saturation = b > 0f ? (b - mn) / b : 0f;
                float wBright = Smooth(s.glowMinBrightness, s.glowMinBrightness + 0.2f, b);
                float wColor = Smooth(s.glowMinSaturation, s.glowMinSaturation + 0.2f, saturation);
                float wStand = Smooth(s.glowMinContrast, s.glowMinContrast + 0.2f, b - (float)mean);
                float wt = wBright * wColor * wStand;
                if (wt <= 0.01f) continue;
                outPx[i] = new Color32((byte)(c.r * wt), (byte)(c.g * wt), (byte)(c.b * wt), 255);
                sumW += wt;
                sr += c.r * wt; sg += c.g * wt; sb += c.b * wt;
            }
        }
        coverage = (float)(sumW / n);
        if (coverage < s.glowMinCoverage || sumW <= 0) return false;
        avg = new Color((float)(sr / sumW / 255.0), (float)(sg / sumW / 255.0), (float)(sb / sumW / 255.0), 1f);
        map = new Texture2D(w, h, TextureFormat.RGBA32, true, false);
        map.SetPixels32(outPx);
        map.Apply(true, true);
        return true;
    }

    static float Smooth(float a, float b, float x)
    {
        float t = Mathf.Clamp01((x - a) / Mathf.Max(1e-4f, b - a));
        return t * t * (3f - 2f * t);
    }

    // ------------------------------------------------------------ material properties (glTFast and URP Lit names)

    static bool HasTexture(Material m, string[] names)
    {
        foreach (var n in names) if (m.HasProperty(n) && m.GetTexture(n) != null) return true;
        return false;
    }

    static Texture GetTexture(Material m, string[] names)
    {
        foreach (var n in names) if (m.HasProperty(n) && m.GetTexture(n) != null) return m.GetTexture(n);
        return null;
    }

    static bool SetFloat(Material m, string[] names, float value)
    {
        bool any = false;
        foreach (var n in names) if (m.HasProperty(n)) { m.SetFloat(n, value); any = true; }
        return any;
    }

    static bool ScaleColor(Material m, string[] names, float gain)
    {
        foreach (var n in names)
        {
            if (!m.HasProperty(n)) continue;
            Color c = m.GetColor(n);
            m.SetColor(n, new Color(c.r * gain, c.g * gain, c.b * gain, c.a));
            return true;
        }
        return false;
    }

    // true when the material had emission (a map, or a colour that is not black)
    static bool ClearEmission(Material m)
    {
        bool had = false;
        foreach (var n in EmissionMaps)
            if (m.HasProperty(n) && m.GetTexture(n) != null) { m.SetTexture(n, null); had = true; }
        foreach (var n in EmissionColors)
        {
            if (!m.HasProperty(n)) continue;
            Color c = m.GetColor(n);
            if (c.r > 0.001f || c.g > 0.001f || c.b > 0.001f) had = true;
            m.SetColor(n, Color.black);
        }
        m.DisableKeyword("_EMISSIVE");
        m.DisableKeyword("_EMISSION");
        m.globalIlluminationFlags |= MaterialGlobalIlluminationFlags.EmissiveIsBlack;
        return had;
    }

    static bool SetEmission(Material m, Texture2D map, float intensity)
    {
        bool any = false;
        foreach (var n in EmissionMaps)
        {
            if (!m.HasProperty(n)) continue;
            m.SetTexture(n, map);
            string st = n + "_ST";
            if (m.HasProperty(st) && m.GetVector(st) == Vector4.zero) m.SetVector(st, new Vector4(1f, 1f, 0f, 0f));
            any = true;
        }
        if (!any) return false;
        // colours are set in gamma space and turned linear by Unity in a linear-space project
        float k = QualitySettings.activeColorSpace == ColorSpace.Linear ? Mathf.LinearToGammaSpace(intensity) : intensity;
        foreach (var n in EmissionColors) if (m.HasProperty(n)) m.SetColor(n, new Color(k, k, k, 1f));
        m.EnableKeyword("_EMISSIVE");   // glTFast shader graphs
        m.EnableKeyword("_EMISSION");   // URP Lit
        m.globalIlluminationFlags &= ~MaterialGlobalIlluminationFlags.EmissiveIsBlack;
        return true;
    }

    // ------------------------------------------------------------ glow light

    static Light AddGlowLight(GameObject root, Color avg, float coverage, GeneratedLookSettings s)
    {
        Bounds b;
        if (!LocalBounds(root.transform, out b)) return null;
        float peak = Mathf.Max(avg.r, Mathf.Max(avg.g, avg.b));
        if (peak <= 0.01f) return null;
        var go = new GameObject("GlowLight");
        go.transform.SetParent(root.transform, false);
        go.transform.localPosition = b.center;
        Light light = go.AddComponent<Light>();
        light.type = LightType.Point;
        light.color = new Color(avg.r / peak, avg.g / peak, avg.b / peak, 1f);
        light.intensity = s.glowLightIntensity * Mathf.Clamp01(coverage * 15f);
        light.range = Mathf.Max(0.5f, s.glowLightRange);
        light.shadows = LightShadows.None;
        return light;
    }

    // Box around all meshes in root's space (works while the template is inactive, unlike Renderer.bounds).
    static bool LocalBounds(Transform root, out Bounds result)
    {
        result = new Bounds();
        bool has = false;
        Matrix4x4 toRoot = root.worldToLocalMatrix;
        foreach (var mf in root.GetComponentsInChildren<MeshFilter>(true))
            if (mf.sharedMesh != null) Grow(ref result, ref has, toRoot * mf.transform.localToWorldMatrix, mf.sharedMesh.bounds);
        foreach (var sk in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            if (sk.sharedMesh != null) Grow(ref result, ref has, toRoot * sk.transform.localToWorldMatrix, sk.sharedMesh.bounds);
        return has;
    }

    static void Grow(ref Bounds result, ref bool has, Matrix4x4 m, Bounds b)
    {
        Vector3 mn = b.min, mx = b.max;
        for (int k = 0; k < 8; k++)
        {
            Vector3 p = m.MultiplyPoint3x4(new Vector3((k & 1) == 0 ? mn.x : mx.x, (k & 2) == 0 ? mn.y : mx.y,
                                                       (k & 4) == 0 ? mn.z : mx.z));
            if (!has) { result = new Bounds(p, Vector3.zero); has = true; }
            else result.Encapsulate(p);
        }
    }
}
