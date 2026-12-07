// PopJson.cs
// Small JSON reader/writer for the generation pipeline (no package needed).
// Parse() returns Dictionary<string, object>, List<object>, string, double, bool or null.
// Serialize() writes dictionaries, lists, strings, numbers, bools and null.
// JsonUtility cannot read the shape programs (optional fields, "rep" as object OR list), hence this.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public static class PopJson
{
    // ------------------------------------------------------------ reading

    public static object Parse(string json)
    {
        if (json == null) throw new FormatException("JSON text is null");
        int i = 0;
        object v = ReadValue(json, ref i);
        SkipWs(json, ref i);
        if (i != json.Length) throw new FormatException("extra characters after JSON at " + i);
        return v;
    }

    static void SkipWs(string s, ref int i)
    {
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
    }

    static object ReadValue(string s, ref int i)
    {
        SkipWs(s, ref i);
        if (i >= s.Length) throw new FormatException("unexpected end of JSON");
        char c = s[i];
        if (c == '{') return ReadObject(s, ref i);
        if (c == '[') return ReadArray(s, ref i);
        if (c == '"') return ReadString(s, ref i);
        if (c == 't' && string.CompareOrdinal(s, i, "true", 0, 4) == 0) { i += 4; return true; }
        if (c == 'f' && string.CompareOrdinal(s, i, "false", 0, 5) == 0) { i += 5; return false; }
        if (c == 'n' && string.CompareOrdinal(s, i, "null", 0, 4) == 0) { i += 4; return null; }
        return ReadNumber(s, ref i);
    }

    static Dictionary<string, object> ReadObject(string s, ref int i)
    {
        var d = new Dictionary<string, object>();
        i++; // {
        SkipWs(s, ref i);
        if (i < s.Length && s[i] == '}') { i++; return d; }
        while (true)
        {
            SkipWs(s, ref i);
            if (i >= s.Length || s[i] != '"') throw new FormatException("expected a key at " + i);
            string key = ReadString(s, ref i);
            SkipWs(s, ref i);
            if (i >= s.Length || s[i] != ':') throw new FormatException("expected ':' at " + i);
            i++;
            d[key] = ReadValue(s, ref i);
            SkipWs(s, ref i);
            if (i < s.Length && s[i] == ',') { i++; continue; }
            if (i < s.Length && s[i] == '}') { i++; return d; }
            throw new FormatException("expected ',' or '}' at " + i);
        }
    }

    static List<object> ReadArray(string s, ref int i)
    {
        var list = new List<object>();
        i++; // [
        SkipWs(s, ref i);
        if (i < s.Length && s[i] == ']') { i++; return list; }
        while (true)
        {
            list.Add(ReadValue(s, ref i));
            SkipWs(s, ref i);
            if (i < s.Length && s[i] == ',') { i++; continue; }
            if (i < s.Length && s[i] == ']') { i++; return list; }
            throw new FormatException("expected ',' or ']' at " + i);
        }
    }

    static string ReadString(string s, ref int i)
    {
        var sb = new StringBuilder();
        i++; // opening quote
        while (i < s.Length)
        {
            char c = s[i++];
            if (c == '"') return sb.ToString();
            if (c != '\\') { sb.Append(c); continue; }
            if (i >= s.Length) break;
            char e = s[i++];
            switch (e)
            {
                case '"': sb.Append('"'); break;
                case '\\': sb.Append('\\'); break;
                case '/': sb.Append('/'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'u':
                    if (i + 4 > s.Length) throw new FormatException("bad \\u escape");
                    sb.Append((char)int.Parse(s.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                    i += 4;
                    break;
                default: throw new FormatException("bad escape \\" + e);
            }
        }
        throw new FormatException("unterminated string");
    }

    static object ReadNumber(string s, ref int i)
    {
        int start = i;
        while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
        if (start == i) throw new FormatException("unexpected character '" + s[i] + "' at " + i);
        return double.Parse(s.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    // ------------------------------------------------------------ writing

    public static string Serialize(object value)
    {
        var sb = new StringBuilder();
        Write(sb, value);
        return sb.ToString();
    }

    static void Write(StringBuilder sb, object v)
    {
        if (v == null) { sb.Append("null"); return; }
        if (v is string) { WriteString(sb, (string)v); return; }
        if (v is bool) { sb.Append((bool)v ? "true" : "false"); return; }
        if (v is IDictionary)
        {
            sb.Append('{');
            bool first = true;
            foreach (DictionaryEntry kv in (IDictionary)v)
            {
                if (!first) sb.Append(',');
                first = false;
                WriteString(sb, kv.Key.ToString());
                sb.Append(':');
                Write(sb, kv.Value);
            }
            sb.Append('}');
            return;
        }
        if (v is IEnumerable)
        {
            sb.Append('[');
            bool first = true;
            foreach (object item in (IEnumerable)v)
            {
                if (!first) sb.Append(',');
                first = false;
                Write(sb, item);
            }
            sb.Append(']');
            return;
        }
        if (v is float)
        {
            float f = (float)v;
            sb.Append(float.IsNaN(f) || float.IsInfinity(f) ? "0" : f.ToString("R", CultureInfo.InvariantCulture));
            return;
        }
        if (v is double || v is decimal)
        {
            double d = Convert.ToDouble(v, CultureInfo.InvariantCulture);
            sb.Append(double.IsNaN(d) || double.IsInfinity(d) ? "0" : d.ToString("R", CultureInfo.InvariantCulture));
            return;
        }
        if (v is IConvertible) { sb.Append(Convert.ToString(v, CultureInfo.InvariantCulture)); return; }
        WriteString(sb, v.ToString());
    }

    static void WriteString(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    // ------------------------------------------------------------ helpers for reading parsed data

    public static Dictionary<string, object> Obj(object o, string key)
    {
        var d = o as Dictionary<string, object>;
        object v;
        return d != null && d.TryGetValue(key, out v) ? v as Dictionary<string, object> : null;
    }

    public static List<object> List(object o, string key)
    {
        var d = o as Dictionary<string, object>;
        object v;
        return d != null && d.TryGetValue(key, out v) ? v as List<object> : null;
    }

    public static string Str(object o, string key, string fallback = null)
    {
        var d = o as Dictionary<string, object>;
        object v;
        if (d == null || !d.TryGetValue(key, out v) || v == null) return fallback;
        return v as string ?? Convert.ToString(v, CultureInfo.InvariantCulture);
    }

    public static double Num(object o, string key, double fallback = 0)
    {
        var d = o as Dictionary<string, object>;
        object v;
        if (d == null || !d.TryGetValue(key, out v) || v == null) return fallback;
        if (v is double) return (double)v;
        if (v is bool) return (bool)v ? 1 : 0;
        double r;
        return double.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Float,
            CultureInfo.InvariantCulture, out r) ? r : fallback;
    }

    public static bool Has(object o, string key)
    {
        var d = o as Dictionary<string, object>;
        return d != null && d.ContainsKey(key) && d[key] != null;
    }
}
