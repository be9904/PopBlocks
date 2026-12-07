// ShapeValidator.cs
// Port of python/blockstage/shapes.py validate(): checks that every part of a shape program stays inside the
// block's footprint and below its max height (with a small tolerance). The Claude generator uses the problem
// list to ask for a fix, like gen.py's validated() / fix_block().

using System;
using System.Collections.Generic;
using System.Globalization;

public static class ShapeValidator
{
    static readonly HashSet<string> Types = new HashSet<string> { "box", "cyl", "sph", "tor" };

    /// <summary>Problems with the parts (empty list = OK). Footprint w x d centred on the origin, height 0..h.</summary>
    public static List<string> Validate(List<object> parts, double w, double d, double h, double tol = 0.06)
    {
        var problems = new List<string>();
        if (parts == null || parts.Count == 0) { problems.Add("parts must be a non-empty list"); return problems; }
        double[] lo = { -w / 2 - tol, -d / 2 - tol, -tol };
        double[] hi = { w / 2 + tol, d / 2 + tol, h + tol };
        List<Dictionary<string, object>> flat;
        try { flat = ShapeProgramBuilder.Expand(parts); }
        catch (Exception e) { problems.Add("cannot expand parts: " + e.Message); return problems; }

        for (int i = 0; i < flat.Count; i++)
        {
            var part = flat[i];
            string t = MiniJson.Str(part, "t");
            if (!Types.Contains(t)) { problems.Add("part " + i + ": unknown type '" + t + "'"); continue; }
            try
            {
                double[] he = HalfExtent(part, t);
                float[] p = MiniJson.Floats(MiniJson.Get(part, "p"));
                if (p == null || p.Length < 3) throw new Exception("p must be [x, y, z]");
                for (int k = 0; k < 3; k++)
                {
                    if (p[k] - he[k] < lo[k] || p[k] + he[k] > hi[k])
                    {
                        problems.Add(string.Format(CultureInfo.InvariantCulture,
                            "part {0} ({1}) leaves the block on {2}: [{3:0.00},{4:0.00}] vs [{5:0.00},{6:0.00}]",
                            i, t, "xyz"[k], p[k] - he[k], p[k] + he[k], lo[k] + tol, hi[k] - tol));
                        break;
                    }
                }
            }
            catch (Exception e)
            {
                problems.Add("part " + i + " (" + t + "): bad fields (" + e.Message + ")");
            }
        }
        return problems;
    }

    /// <summary>Axis-aligned half extent of a part's (rotated) bounding box, as in shapes.py _half_extent.</summary>
    static double[] HalfExtent(Dictionary<string, object> part, string t)
    {
        double[] he;
        if (t == "box")
        {
            float[] s = MiniJson.Floats(MiniJson.Get(part, "s"));
            if (s == null || s.Length < 3) throw new Exception("box needs s [sx, sy, sz]");
            he = new double[] { s[0] / 2.0, s[1] / 2.0, s[2] / 2.0 };
        }
        else if (t == "cyl")
        {
            double r = Need(part, "r");
            double rr = Math.Max(r, MiniJson.Num(part, "r2", (float)r));
            int ax = "xyz".IndexOf(MiniJson.Str(part, "axis", "z"));
            if (ax < 0) ax = 2;
            he = new double[] { rr, rr, rr };
            he[ax] = Need(part, "h") / 2.0;
        }
        else if (t == "sph")
        {
            double r = Need(part, "r");
            float[] s = MiniJson.Floats(MiniJson.Get(part, "s")) ?? new float[] { 1, 1, 1 };
            he = new double[] { r * s[0], r * s[1], r * s[2] };
        }
        else
        {
            double o = Need(part, "R") + Need(part, "r");
            he = new double[] { o, o, Need(part, "r") };
        }

        float[] rot = MiniJson.Floats(MiniJson.Get(part, "rot"));
        if (rot != null && rot.Length >= 3 && (rot[0] != 0 || rot[1] != 0 || rot[2] != 0))
        {
            double[,] R = RotMatrix(rot);
            var n = new double[3];
            for (int i = 0; i < 3; i++) for (int k = 0; k < 3; k++) n[i] += Math.Abs(R[i, k]) * he[k];
            he = n;
        }
        return he;
    }

    static double Need(Dictionary<string, object> part, string key)
    {
        if (!(MiniJson.Get(part, key) is double)) throw new Exception("missing " + key);
        return (double)MiniJson.Get(part, key);
    }

    /// <summary>R = Rz·Ry·Rx for Euler degrees applied X, then Y, then Z.</summary>
    static double[,] RotMatrix(float[] deg)
    {
        double rx = deg[0] * Math.PI / 180, ry = deg[1] * Math.PI / 180, rz = deg[2] * Math.PI / 180;
        double cx = Math.Cos(rx), sx = Math.Sin(rx), cy = Math.Cos(ry), sy = Math.Sin(ry), cz = Math.Cos(rz), sz = Math.Sin(rz);
        return new double[,]
        {
            { cz * cy, cz * sy * sx - sz * cx, cz * sy * cx + sz * sx },
            { sz * cy, sz * sy * sx + cz * cx, sz * sy * cx - cz * sx },
            { -sy, cy * sx, cy * cx },
        };
    }
}
