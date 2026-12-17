using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace AIBuilder
{
    public sealed class JsonObject : Dictionary<string, object>
    {
        public string GetString(string key, string fallback)
        {
            object val;
            if (TryGetValue(key, out val) && val != null)
            {
                return Convert.ToString(val, CultureInfo.InvariantCulture);
            }
            return fallback;
        }

        public double GetDouble(string key, double fallback)
        {
            object val;
            if (TryGetValue(key, out val) && val != null)
            {
                try { return Convert.ToDouble(val, CultureInfo.InvariantCulture); }
                catch { return fallback; }
            }
            return fallback;
        }

        public float GetFloat(string key, float fallback)
        {
            return (float)GetDouble(key, fallback);
        }

        public int GetInt(string key, int fallback)
        {
            return (int)Math.Round(GetDouble(key, fallback));
        }

        public bool GetBool(string key, bool fallback)
        {
            object val;
            if (TryGetValue(key, out val) && val != null)
            {
                if (val is bool) return (bool)val;
                bool b;
                if (bool.TryParse(val.ToString(), out b)) return b;
            }
            return fallback;
        }

        public JsonArray GetArray(string key)
        {
            object val;
            if (TryGetValue(key, out val))
            {
                return val as JsonArray;
            }
            return null;
        }

        public JsonObject GetObject(string key)
        {
            object val;
            if (TryGetValue(key, out val))
            {
                return val as JsonObject;
            }
            return null;
        }
    }

    public sealed class JsonArray : List<object>
    {
        public float GetFloat(int index, float fallback)
        {
            if (index < 0 || index >= Count || this[index] == null) return fallback;
            try { return Convert.ToSingle(this[index], CultureInfo.InvariantCulture); }
            catch { return fallback; }
        }
    }

    /// <summary>
    /// Minimal RFC-8259 JSON parser and serializer with zero external dependencies (C# 5 / Mono 2.0 compatible).
    /// </summary>
    public static class SimpleJson
    {
        public static object Parse(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            int idx = 0;
            return ParseValue(json, ref idx);
        }

        public static JsonObject ParseObject(string json)
        {
            return Parse(json) as JsonObject;
        }

        public static string Serialize(object value)
        {
            StringBuilder sb = new StringBuilder();
            WriteValue(sb, value);
            return sb.ToString();
        }

        private static void SkipWhitespace(string s, ref int idx)
        {
            while (idx < s.Length && char.IsWhiteSpace(s[idx])) idx++;
        }

        private static object ParseValue(string s, ref int idx)
        {
            SkipWhitespace(s, ref idx);
            if (idx >= s.Length) return null;

            char c = s[idx];
            if (c == '{') return ParseObject(s, ref idx);
            if (c == '[') return ParseArray(s, ref idx);
            if (c == '"') return ParseString(s, ref idx);
            if (c == 't' && s.IndexOf("true", idx, StringComparison.Ordinal) == idx) { idx += 4; return true; }
            if (c == 'f' && s.IndexOf("false", idx, StringComparison.Ordinal) == idx) { idx += 5; return false; }
            if (c == 'n' && s.IndexOf("null", idx, StringComparison.Ordinal) == idx) { idx += 4; return null; }
            return ParseNumber(s, ref idx);
        }

        private static JsonObject ParseObject(string s, ref int idx)
        {
            JsonObject obj = new JsonObject();
            idx++; // '{'
            while (idx < s.Length)
            {
                SkipWhitespace(s, ref idx);
                if (idx >= s.Length) break;
                if (s[idx] == '}') { idx++; return obj; }
                string key = ParseString(s, ref idx);
                SkipWhitespace(s, ref idx);
                if (idx < s.Length && s[idx] == ':') idx++;
                object val = ParseValue(s, ref idx);
                obj[key] = val;
                SkipWhitespace(s, ref idx);
                if (idx < s.Length && s[idx] == ',') idx++;
            }
            return obj;
        }

        private static JsonArray ParseArray(string s, ref int idx)
        {
            JsonArray arr = new JsonArray();
            idx++; // '['
            while (idx < s.Length)
            {
                SkipWhitespace(s, ref idx);
                if (idx >= s.Length) break;
                if (s[idx] == ']') { idx++; return arr; }
                arr.Add(ParseValue(s, ref idx));
                SkipWhitespace(s, ref idx);
                if (idx < s.Length && s[idx] == ',') idx++;
            }
            return arr;
        }

        private static string ParseString(string s, ref int idx)
        {
            if (idx >= s.Length || s[idx] != '"') return string.Empty;
            idx++;
            StringBuilder sb = new StringBuilder();
            while (idx < s.Length)
            {
                char c = s[idx++];
                if (c == '"') return sb.ToString();
                if (c == '\\' && idx < s.Length)
                {
                    char esc = s[idx++];
                    switch (esc)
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
                            if (idx + 4 <= s.Length)
                            {
                                string hex = s.Substring(idx, 4);
                                int code;
                                if (int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code))
                                {
                                    sb.Append((char)code);
                                }
                                idx += 4;
                            }
                            break;
                        default: sb.Append(esc); break;
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }

        private static double ParseNumber(string s, ref int idx)
        {
            int start = idx;
            while (idx < s.Length)
            {
                char c = s[idx];
                if ((c >= '0' && c <= '9') || c == '-' || c == '+' || c == '.' || c == 'e' || c == 'E')
                {
                    idx++;
                }
                else
                {
                    break;
                }
            }
            string numStr = s.Substring(start, idx - start);
            double res;
            if (double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out res))
            {
                return res;
            }
            return 0.0;
        }

        private static void WriteValue(StringBuilder sb, object val)
        {
            if (val == null)
            {
                sb.Append("null");
            }
            else if (val is bool)
            {
                sb.Append(((bool)val) ? "true" : "false");
            }
            else if (val is string)
            {
                WriteString(sb, (string)val);
            }
            else if (val is IDictionary)
            {
                sb.Append('{');
                bool first = true;
                IDictionary dict = (IDictionary)val;
                foreach (DictionaryEntry entry in dict)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    WriteString(sb, Convert.ToString(entry.Key, CultureInfo.InvariantCulture));
                    sb.Append(':');
                    WriteValue(sb, entry.Value);
                }
                sb.Append('}');
            }
            else if (val is IEnumerable)
            {
                sb.Append('[');
                bool first = true;
                foreach (object item in (IEnumerable)val)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    WriteValue(sb, item);
                }
                sb.Append(']');
            }
            else if (val is float)
            {
                float f = (float)val;
                if (float.IsNaN(f) || float.IsInfinity(f)) sb.Append("0");
                else sb.Append(f.ToString("0.###", CultureInfo.InvariantCulture));
            }
            else if (val is double)
            {
                double d = (double)val;
                if (double.IsNaN(d) || double.IsInfinity(d)) sb.Append("0");
                else sb.Append(d.ToString("0.###", CultureInfo.InvariantCulture));
            }
            else if (val is int || val is long || val is uint || val is ushort || val is byte || val is short)
            {
                sb.Append(Convert.ToString(val, CultureInfo.InvariantCulture));
            }
            else
            {
                WriteString(sb, Convert.ToString(val, CultureInfo.InvariantCulture));
            }
        }

        private static void WriteString(StringBuilder sb, string str)
        {
            sb.Append('"');
            for (int i = 0; i < str.Length; i++)
            {
                char c = str[i];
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
                        if (c < ' ')
                        {
                            sb.Append("\\u");
                            sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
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
    }
}
