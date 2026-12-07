// MiniJson.cs
// Small JSON reader/writer for data JsonUtility cannot handle (dictionaries keyed by block id,
// fields that are either an object or a list, like "rep" in shape programs).
// Parse gives Dictionary<string, object>, List<object>, double, string, bool or null.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public static class MiniJson
{
    public static object Parse(string json)
    {
        if (json == null) throw new FormatException("null JSON");
        int i = 0;
        object v = ReadValue(json, ref i);
        SkipWs(json, ref i);
        if (i < json.Length) throw new FormatException("Unexpected text after JSON at " + i);
        return v;
    }

    /// <summary>The first {...} block in a text (model answers sometimes add prose or a ``` fence).</summary>
    public static string ExtractObject(string text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        int start = text.IndexOf('{');
        int end = text.LastIndexOf('}');
        return start >= 0 && end > start ? text.Substring(start, end - start + 1) : null;
    }

    public static string Serialize(object value, bool pretty = false)
    {
        var sb = new StringBuilder();
        Write(sb, value, pretty, 0);
        return sb.ToString();
    }

    // ------------------------------------------------------------ helpers for reading parsed data

    public static Dictionary<string, object> Obj(object o) { return o as Dictionary<string, object>; }
    public static List<object> List(object o) { return o as List<object>; }

    public static object Get(Dictionary<string, object> d, string key)
    {
        object v;
        return d != null && d.TryGetValue(key, out v) ? v : null;
    }

    public static string Str(Dictionary<string, object> d, string key, string fallback = "")
    {
        object v = Get(d, key);
        return v == null ? fallback : Convert.ToString(v, CultureInfo.InvariantCulture);
    }

    public static float Num(Dictionary<string, object> d, string key, float fallback = 0f)
    {
        object v = Get(d, key);
        if (v is double) return (float)(double)v;
        if (v is bool) return (bool)v ? 1f : 0f;
        float f;
        if (v is string && float.TryParse((string)v, NumberStyles.Float, CultureInfo.InvariantCulture, out f)) return f;
        return fallback;
    }

    public static float[] Floats(object o)
    {
        var l = o as List<object>;
        if (l == null) return null;
        var a = new float[l.Count];
        for (int i = 0; i < l.Count; i++) a[i] = l[i] is double ? (float)(double)l[i] : 0f;
        return a;
    }

    // ------------------------------------------------------------ reader

    static void SkipWs(string s, ref int i)
    {
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
    }

    static object ReadValue(string s, ref int i)
    {
        SkipWs(s, ref i);
        if (i >= s.Length) throw new FormatException("Unexpected end of JSON");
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
        i++;   // {
        SkipWs(s, ref i);
        if (i < s.Length && s[i] == '}') { i++; return d; }
        while (true)
        {
            SkipWs(s, ref i);
            if (i >= s.Length || s[i] != '"') throw new FormatException("Expected a key at " + i);
            string key = ReadString(s, ref i);
            SkipWs(s, ref i);
            if (i >= s.Length || s[i] != ':') throw new FormatException("Expected ':' at " + i);
            i++;
            d[key] = ReadValue(s, ref i);
            SkipWs(s, ref i);
            if (i >= s.Length) throw new FormatException("Unexpected end of object");
            if (s[i] == ',') { i++; continue; }
            if (s[i] == '}') { i++; return d; }
            throw new FormatException("Expected ',' or '}' at " + i);
        }
    }

    static List<object> ReadArray(string s, ref int i)
    {
        var l = new List<object>();
        i++;   // [
        SkipWs(s, ref i);
        if (i < s.Length && s[i] == ']') { i++; return l; }
        while (true)
        {
            l.Add(ReadValue(s, ref i));
            SkipWs(s, ref i);
            if (i >= s.Length) throw new FormatException("Unexpected end of array");
            if (s[i] == ',') { i++; continue; }
            if (s[i] == ']') { i++; return l; }
            throw new FormatException("Expected ',' or ']' at " + i);
        }
    }

    static string ReadString(string s, ref int i)
    {
        var sb = new StringBuilder();
        i++;   // opening quote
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
                    if (i + 4 > s.Length) throw new FormatException("Bad \\u escape");
                    sb.Append((char)Convert.ToInt32(s.Substring(i, 4), 16));
                    i += 4;
                    break;
                default: sb.Append(e); break;
            }
        }
        throw new FormatException("Unterminated string");
    }

    static object ReadNumber(string s, ref int i)
    {
        int start = i;
        while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
        if (i == start) throw new FormatException("Unexpected character '" + s[i] + "' at " + i);
        double d;
        if (!double.TryParse(s.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out d))
            throw new FormatException("Bad number at " + start);
        return d;
    }

    // ------------------------------------------------------------ writer

    static void Write(StringBuilder sb, object v, bool pretty, int depth)
    {
        if (v == null) { sb.Append("null"); return; }
        if (v is string) { WriteString(sb, (string)v); return; }
        if (v is bool) { sb.Append((bool)v ? "true" : "false"); return; }
        if (v is double || v is float || v is int || v is long)
        {
            double d = Convert.ToDouble(v, CultureInfo.InvariantCulture);
            sb.Append(Math.Round(d, 4).ToString("R", CultureInfo.InvariantCulture));
            return;
        }
        var dict = v as IDictionary<string, object>;
        if (dict != null)
        {
            sb.Append('{');
            bool first = true;
            foreach (var kv in dict)
            {
                if (!first) sb.Append(',');
                first = false;
                if (pretty) { sb.Append('\n').Append(' ', (depth + 1) * 2); }
                WriteString(sb, kv.Key);
                sb.Append(pretty ? ": " : ":");
                Write(sb, kv.Value, pretty, depth + 1);
            }
            if (pretty && dict.Count > 0) { sb.Append('\n').Append(' ', depth * 2); }
            sb.Append('}');
            return;
        }
        var list = v as System.Collections.IEnumerable;
        if (list != null)
        {
            sb.Append('[');
            bool first = true;
            bool simple = true;
            foreach (var item in list) if (item is IDictionary<string, object> || item is List<object>) { simple = false; break; }
            foreach (var item in list)
            {
                if (!first) sb.Append(',');
                first = false;
                if (pretty && !simple) { sb.Append('\n').Append(' ', (depth + 1) * 2); }
                Write(sb, item, pretty, depth + 1);
            }
            if (pretty && !simple && !first) { sb.Append('\n').Append(' ', depth * 2); }
            sb.Append(']');
            return;
        }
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
}
