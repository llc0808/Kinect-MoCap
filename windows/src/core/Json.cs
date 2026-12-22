using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace KinectMoCap
{
    /// 小而严格的 JSON 读写。对象读成 Dictionary&lt;string, object&gt;，数组读成 List&lt;object&gt;，数字读成 double，另有 string、bool、null。
    /// 不合规矩的文字一律抛出 FormatException，不去猜。
    static class Json
    {
        public static object Parse(string text)
        {
            var r = new Reader(text); r.Space();
            object v = r.Value(); r.Space();
            if (r.At < text.Length) throw r.Bad("后面还有多余的内容");
            return v;
        }

        // ───────────── 取值 ─────────────

        public static Dictionary<string, object> Obj(object o) => o as Dictionary<string, object>;
        public static List<object> Arr(object o) => o as List<object>;
        /// 对象里的一项；不是对象或没有这一项时为 null
        public static object Get(object o, string key) { var d = o as Dictionary<string, object>; object v; return d != null && d.TryGetValue(key, out v) ? v : null; }
        /// 数字；null 或不是数字时给 fallback
        public static double Num(object o, double fallback = double.NaN) => o is double ? (double)o : fallback;
        public static float F(object o) => (float)Num(o);
        public static string Str(object o) => o as string;

        sealed class Reader
        {
            readonly string s; public int At;
            public Reader(string s) { this.s = s; }
            public FormatException Bad(string why) => new FormatException("JSON 格式不对（第 " + At + " 个字符）：" + why);

            public void Space() { while (At < s.Length) { char c = s[At]; if (c == ' ' || c == '\n' || c == '\r' || c == '\t') At++; else break; } }

            public object Value()
            {
                if (At >= s.Length) throw Bad("意外结束");
                char c = s[At];
                switch (c)
                {
                    case '{': return Object();
                    case '[': return Array();
                    case '"': return Text();
                    case 't': Word("true"); return true;
                    case 'f': Word("false"); return false;
                    case 'n': Word("null"); return null;
                    default: if (c == '-' || (c >= '0' && c <= '9')) return Number(); throw Bad("不认识的字符");
                }
            }

            void Word(string w) { if (string.CompareOrdinal(s, At, w, 0, w.Length) != 0) throw Bad("应当是 " + w); At += w.Length; }

            Dictionary<string, object> Object()
            {
                var d = new Dictionary<string, object>(); At++; Space();
                if (At < s.Length && s[At] == '}') { At++; return d; }
                for (;;)
                {
                    Space(); if (At >= s.Length || s[At] != '"') throw Bad("应当是带引号的名字");
                    string k = Text(); Space();
                    if (At >= s.Length || s[At] != ':') throw Bad("缺少冒号");
                    At++; Space(); d[k] = Value(); Space();
                    if (At >= s.Length) throw Bad("意外结束");
                    if (s[At] == ',') { At++; continue; }
                    if (s[At] == '}') { At++; return d; }
                    throw Bad("应当是逗号或 }");
                }
            }

            List<object> Array()
            {
                var a = new List<object>(); At++; Space();
                if (At < s.Length && s[At] == ']') { At++; return a; }
                for (;;)
                {
                    Space(); a.Add(Value()); Space();
                    if (At >= s.Length) throw Bad("意外结束");
                    if (s[At] == ',') { At++; continue; }
                    if (s[At] == ']') { At++; return a; }
                    throw Bad("应当是逗号或 ]");
                }
            }

            string Text()
            {
                int start = ++At;
                while (At < s.Length) { char c = s[At]; if (c == '"') return s.Substring(start, At++ - start); if (c == '\\' || c < ' ') break; At++; }
                var b = new StringBuilder(); b.Append(s, start, At - start);
                for (;;)
                {
                    if (At >= s.Length) throw Bad("字符串没有结束");
                    char c = s[At++];
                    if (c == '"') return b.ToString();
                    if (c < ' ') throw Bad("字符串里有控制字符");
                    if (c != '\\') { b.Append(c); continue; }
                    if (At >= s.Length) throw Bad("字符串没有结束");
                    switch (s[At++])
                    {
                        case '"': b.Append('"'); break;
                        case '\\': b.Append('\\'); break;
                        case '/': b.Append('/'); break;
                        case 'b': b.Append('\b'); break;
                        case 'f': b.Append('\f'); break;
                        case 'n': b.Append('\n'); break;
                        case 'r': b.Append('\r'); break;
                        case 't': b.Append('\t'); break;
                        case 'u':
                            if (At + 4 > s.Length) throw Bad("\\u 后面不够四位");
                            int u = 0;
                            for (int k = 0; k < 4; k++) { int h = Hex(s[At++]); if (h < 0) throw Bad("\\u 后面不是十六进制"); u = u * 16 + h; }
                            b.Append((char)u); break;
                        default: throw Bad("不认识的转义");
                    }
                }
            }
            static int Hex(char c) => c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1;

            static readonly double[] tens = { 1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11, 1e12, 1e13, 1e14, 1e15, 1e16, 1e17, 1e18, 1e19, 1e20, 1e21, 1e22 };

            /// 有效数字不多时直接算（两个精确的数相乘除，结果就是正确舍入的），否则交给 double.Parse
            object Number()
            {
                int start = At; bool neg = false; ulong m = 0; int digits = 0, scale = 0; bool exact = true;
                if (s[At] == '-') { neg = true; At++; }
                if (At >= s.Length) throw Bad("数字不完整");
                if (s[At] == '0') At++;
                else if (s[At] >= '1' && s[At] <= '9') while (At < s.Length && s[At] >= '0' && s[At] <= '9') Digit(ref m, ref digits, ref exact, 0, ref scale);
                else throw Bad("数字不完整");
                if (At < s.Length && s[At] == '.')
                {
                    At++; if (At >= s.Length || s[At] < '0' || s[At] > '9') throw Bad("小数点后没有数字");
                    while (At < s.Length && s[At] >= '0' && s[At] <= '9') Digit(ref m, ref digits, ref exact, -1, ref scale);
                }
                if (At < s.Length && (s[At] == 'e' || s[At] == 'E'))
                {
                    At++; bool eneg = false; if (At < s.Length && (s[At] == '+' || s[At] == '-')) eneg = s[At++] == '-';
                    if (At >= s.Length || s[At] < '0' || s[At] > '9') throw Bad("指数没有数字");
                    int e = 0; while (At < s.Length && s[At] >= '0' && s[At] <= '9') { if (e < 100000) e = e * 10 + (s[At] - '0'); At++; }
                    scale += eneg ? -e : e;
                }
                if (!exact || m >= 1UL << 53 || scale < -22 || scale > 22) return double.Parse(s.Substring(start, At - start), NumberStyles.Float, CultureInfo.InvariantCulture);
                double v = scale >= 0 ? m * tens[scale] : m / tens[-scale];
                return neg ? -v : v;
            }
            void Digit(ref ulong m, ref int digits, ref bool exact, int step, ref int scale)
            {
                int d = s[At++] - '0';
                if (m == 0 && d == 0) { scale += step; return; }          // 前导零不算有效数字
                if (digits < 19) { m = m * 10 + (ulong)d; digits++; scale += step; }
                else { exact = false; if (step == 0) scale++; }
            }
        }

        // ───────────── 写 ─────────────

        /// 排好序、缩进两格，和 Mac 版写 session.json 的样子一样。对象用 SortedDictionary（StringComparer.Ordinal）或 Dictionary（写时排序）
        public static string Pretty(object v) { var b = new StringBuilder(); Write(b, v, 0); return b.Append('\n').ToString(); }

        static void Write(StringBuilder b, object v, int depth)
        {
            var inv = CultureInfo.InvariantCulture;
            if (v == null) b.Append("null");
            else if (v is string) Quote(b, (string)v);
            else if (v is bool) b.Append((bool)v ? "true" : "false");
            else if (v is int || v is long || v is uint) b.Append(Convert.ToString(v, inv));
            else if (v is float) { float f = (float)v; b.Append(Util.Finite(f) ? f.ToString("R", inv) : "null"); }
            else if (v is double) { double d = (double)v; b.Append(double.IsNaN(d) || double.IsInfinity(d) ? "null" : d.ToString("R", inv)); }
            else if (v is IDictionary<string, object>)
            {
                var keys = new List<string>(((IDictionary<string, object>)v).Keys); keys.Sort(StringComparer.Ordinal);
                if (keys.Count == 0) { b.Append("{\n\n").Append(' ', depth * 2).Append('}'); return; }
                b.Append("{\n");
                for (int i = 0; i < keys.Count; i++)
                {
                    b.Append(' ', depth * 2 + 2); Quote(b, keys[i]); b.Append(" : ");
                    Write(b, ((IDictionary<string, object>)v)[keys[i]], depth + 1);
                    b.Append(i + 1 < keys.Count ? ",\n" : "\n");
                }
                b.Append(' ', depth * 2).Append('}');
            }
            else if (v is System.Collections.IEnumerable)
            {
                var items = new List<object>(); foreach (object o in (System.Collections.IEnumerable)v) items.Add(o);
                if (items.Count == 0) { b.Append("[\n\n").Append(' ', depth * 2).Append(']'); return; }
                b.Append("[\n");
                for (int i = 0; i < items.Count; i++) { b.Append(' ', depth * 2 + 2); Write(b, items[i], depth + 1); b.Append(i + 1 < items.Count ? ",\n" : "\n"); }
                b.Append(' ', depth * 2).Append(']');
            }
            else throw new ArgumentException("JSON 里不能放 " + v.GetType().Name);
        }

        public static void Quote(StringBuilder b, string s)
        {
            b.Append('"');
            foreach (char c in s)
            {
                if (c == '"') b.Append("\\\"");
                else if (c == '\\') b.Append("\\\\");
                else if (c == '\n') b.Append("\\n");
                else if (c == '\r') b.Append("\\r");
                else if (c == '\t') b.Append("\\t");
                else if (c < ' ') b.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                else b.Append(c);
            }
            b.Append('"');
        }
    }
}
