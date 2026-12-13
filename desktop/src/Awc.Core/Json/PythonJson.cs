using System.Globalization;
using System.Text;

namespace Awc.Core.Json;

/// <summary>
/// A Python <c>int</c> serialized by <see cref="PythonJson"/>: digits, never a <c>.0</c>.
/// Needed where Python mixed ints and floats in one list (score piece signatures).
/// </summary>
public readonly record struct PyInt(long Value);

/// <summary>
/// Serializes values exactly like Python's <c>json.dumps(..., sort_keys=True, ensure_ascii=False)</c>
/// (default separators <c>", "</c> / <c>": "</c>, Python <c>repr()</c> float formatting, Python string
/// escapes). Used for the pack <c>sig</c> fingerprint so a pack written by this exporter compares as
/// <c>"current"</c> against one written by <c>radio/awc_android.py</c> and vice versa.
/// </summary>
public static class PythonJson
{
    public static string Dump(object? value)
    {
        var sb = new StringBuilder(1024);
        Write(sb, value, sortKeys: true, compact: false);
        return sb.ToString();
    }

    /// <summary>
    /// Serializes like Python's <c>json.dumps(..., ensure_ascii=False, separators=(",", ":"))</c>:
    /// compact, dictionary insertion order (no key sorting) — the format <c>PackWriter.finish</c>
    /// uses for the manifest inside the pack file.
    /// </summary>
    public static string DumpCompact(object? value)
    {
        var sb = new StringBuilder(1024);
        Write(sb, value, sortKeys: false, compact: true);
        return sb.ToString();
    }

    private static void Write(StringBuilder sb, object? value, bool sortKeys, bool compact)
    {
        string itemSep = compact ? "," : ", ";
        string keySep = compact ? ":" : ": ";
        switch (value)
        {
            case null:
                sb.Append("null");
                break;
            case bool b:
                sb.Append(b ? "true" : "false");
                break;
            case string s:
                WriteString(sb, s);
                break;
            case double d:
                AppendDouble(sb, d);
                break;
            case float f:
                AppendDouble(sb, f);
                break;
            case decimal m:
                AppendDouble(sb, (double)m);
                break;
            case PyInt pi:
                sb.Append(pi.Value.ToString(CultureInfo.InvariantCulture));
                break;
            case int i:
                sb.Append(i.ToString(CultureInfo.InvariantCulture));
                break;
            case long l:
                sb.Append(l.ToString(CultureInfo.InvariantCulture));
                break;
            case uint u:
                sb.Append(u.ToString(CultureInfo.InvariantCulture));
                break;
            case short sh:
                sb.Append(sh.ToString(CultureInfo.InvariantCulture));
                break;
            case byte by:
                sb.Append(by.ToString(CultureInfo.InvariantCulture));
                break;
            case System.Collections.IDictionary dict:
            {
                sb.Append('{');
                bool first = true;
                IEnumerable<object> keys = dict.Keys.Cast<object>();
                if (sortKeys)
                {
                    keys = keys.Select(k => k?.ToString() ?? string.Empty).OrderBy(k => k, StringComparer.Ordinal).Cast<object>();
                }

                foreach (var rawKey in keys)
                {
                    if (!first) sb.Append(itemSep);
                    first = false;
                    WriteString(sb, rawKey?.ToString() ?? string.Empty);
                    sb.Append(keySep);
                    Write(sb, dict[rawKey!], sortKeys, compact);
                }
                sb.Append('}');
                break;
            }
            case System.Collections.IEnumerable list:
            {
                sb.Append('[');
                bool first = true;
                foreach (var item in list)
                {
                    if (!first) sb.Append(itemSep);
                    first = false;
                    Write(sb, item, sortKeys, compact);
                }
                sb.Append(']');
                break;
            }
            default:
                WriteString(sb, Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
                break;
        }
    }

    private static void WriteString(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20)
                    {
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(c);
                    }
                    break;
            }
        }
        sb.Append('"');
    }

    /// <summary>
    /// Appends a float exactly as Python's <c>json.dumps</c> writes it: <c>repr(float)</c> for values,
    /// but ints (<c>int</c> / <c>long</c> in Python) are promoted to float and keep their <c>.0</c>.
    /// </summary>
    private static void AppendDouble(StringBuilder sb, double d)
    {
        // Python writes NaN/Infinity, but the cache is read back with System.Text.Json, which rejects them.
        // A non-finite value is bad data; write 0.0 so the catalog stays readable.
        if (!double.IsFinite(d)) { sb.Append("0.0"); return; }

        // Python json writes repr(float) here; int input was promoted with float(value) already
        // (json: float.__new__(int) keeps "1.0"), so an integral double keeps its ".0".
        sb.Append(Repr(d));
    }

    /// <summary>Python <c>repr(float)</c>: shortest round-trip digits, integral values keep a <c>.0</c>.</summary>
    private static string Repr(double d)
    {
        string s = d.ToString("R", CultureInfo.InvariantCulture);
        if (s.IndexOf('.') < 0 && s.IndexOf('E') < 0 && s.IndexOf('e') < 0)
        {
            return s + ".0";
        }
        // Python writes the exponent as e+20 / e-05 (lower case 'e', sign always, two-digit minimum)
        int e = s.IndexOf('E');
        if (e >= 0)
        {
            string mantissa = s[..e];
            string exp = s[(e + 1)..];
            bool negExp = exp.StartsWith('-');
            string digits = exp.TrimStart('+', '-');
            digits = digits.PadLeft(2, '0');
            return mantissa + "e" + (negExp ? "-" : "+") + digits;
        }
        return s;
    }
}
