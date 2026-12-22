using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace KinectMoCap
{
    /// 颜色：直通 alpha 的 0xAARRGGBB
    static class Ink
    {
        static uint B(float v) => (uint)(Util.Clamp(v, 0, 1) * 255 + 0.5f);
        public static uint Rgb(float r, float g, float b, float a = 1) => B(a) << 24 | B(r) << 16 | B(g) << 8 | B(b);
        public static uint White(float a) => Rgb(1, 1, 1, a);
        public static uint Black(float a) => Rgb(0, 0, 0, a);
        public static readonly uint Blue = Rgb(0.40f, 0.76f, 1), Orange = Rgb(1, 0.66f, 0.32f), Red = Rgb(1, 0.27f, 0.23f), Green = Rgb(0.20f, 0.80f, 0.35f),
            Yellow = Rgb(1, 0.80f, 0.04f), Amber = Rgb(1, 0.58f, 0), Accent = Rgb(0.04f, 0.50f, 0.96f), Plate = Rgb(0.115f, 0.115f, 0.125f, 0.92f), Card = Rgb(0.11f, 0.115f, 0.13f, 0.97f);
    }

    /// 在界面层上画图。坐标一律是像素；Scale = 屏幕缩放，界面尺寸写成“单位”，乘以 Scale 才是像素。
    /// 文字由外壳画成白色小图，这里按字号缓存，叠上去时再上色。
    sealed class Painter
    {
        [DllImport(Core.Dll)] static extern void pt_rect(byte[] px, int w, int h, int[] clip, float cx, float cy, float hx, float hy, float r, float angle, float stroke, uint color);
        [DllImport(Core.Dll)] static extern void pt_dim(byte[] px, int w, int h, int[] clip, float l, float t, float r, float b, float cx, float cy, float hx, float hy, float hr, uint color);
        [DllImport(Core.Dll)] static extern void pt_line(byte[] px, int w, int h, int[] clip, float x0, float y0, float x1, float y1, float width, uint color);
        [DllImport(Core.Dll)] static extern void pt_arc(byte[] px, int w, int h, int[] clip, float cx, float cy, float radius, float a0, float a1, float width, uint color);
        [DllImport(Core.Dll)] static extern void pt_poly(byte[] px, int w, int h, int[] clip, float[] xy, int n, uint color);
        [DllImport(Core.Dll)] static extern void pt_text(byte[] px, int w, int h, int[] clip, byte[] img, int iw, int ih, int x, int y, uint color);

        readonly Func<string, float, bool, LabelImage> text;
        readonly Dictionary<string, LabelImage> labels = new Dictionary<string, LabelImage>();
        readonly Dictionary<string, float> glyphs = new Dictionary<string, float>();
        readonly Dictionary<string, List<string>> wrapped = new Dictionary<string, List<string>>();
        static readonly LabelImage none = new LabelImage { W = 0, H = 0, Pixels = new byte[0] };
        readonly int[] clip = new int[4];
        Layer layer;
        public float Scale = 1;

        public Painter(Func<string, float, bool, LabelImage> text) { this.text = text; }
        public float U(float units) => units * Scale;

        public void Begin(Layer l) { layer = l; Array.Clear(l.Pixels, 0, l.Pixels.Length); NoClip(); }
        public void NoClip() { clip[0] = clip[1] = 0; clip[2] = clip[3] = int.MaxValue; }
        public void ClipTo(Box b) { clip[0] = (int)Math.Floor(b.X); clip[1] = (int)Math.Floor(b.Y); clip[2] = (int)Math.Ceiling(b.Right); clip[3] = (int)Math.Ceiling(b.Bottom); }

        /// 边对齐到整数像素，缩放 1.25、1.5 时也不发虚
        public static Box Snap(Box b) { float x = R(b.X), y = R(b.Y); return new Box(x, y, R(b.Right) - x, R(b.Bottom) - y); }
        static float R(float v) => (float)Math.Floor(v + 0.5f);

        public void Fill(Box b, float r, uint c) { if (b.W > 0 && b.H > 0) pt_rect(layer.Pixels, layer.W, layer.H, clip, b.MidX, b.MidY, b.W / 2, b.H / 2, r, 0, 0, c); }
        /// 边框画在 b 里面
        public void Border(Box b, float r, float width, uint c) { if (b.W > 0 && b.H > 0) pt_rect(layer.Pixels, layer.W, layer.H, clip, b.MidX, b.MidY, b.W / 2, b.H / 2, r, 0, width, c); }
        public void Turned(float cx, float cy, float w, float h, float r, float angle, uint c) => pt_rect(layer.Pixels, layer.W, layer.H, clip, cx, cy, w / 2, h / 2, r, angle, 0, c);
        public void Circle(float cx, float cy, float r, uint c) => pt_rect(layer.Pixels, layer.W, layer.H, clip, cx, cy, r, r, r, 0, 0, c);
        public void Ring(float cx, float cy, float r, float width, uint c) => pt_rect(layer.Pixels, layer.W, layer.H, clip, cx, cy, r + width / 2, r + width / 2, r + width / 2, 0, width, c);
        public void Line(float x0, float y0, float x1, float y1, float width, uint c) => pt_line(layer.Pixels, layer.W, layer.H, clip, x0, y0, x1, y1, width, c);
        public void Arc(float cx, float cy, float r, float a0, float a1, float width, uint c) => pt_arc(layer.Pixels, layer.W, layer.H, clip, cx, cy, r, a0, a1, width, c);
        public void Poly(uint c, params float[] xy) => pt_poly(layer.Pixels, layer.W, layer.H, clip, xy, xy.Length / 2, c);
        /// 虚线：dash 实、gap 空，单位像素
        public void Dashed(float x0, float y0, float x1, float y1, float width, float dash, float gap, uint c)
        {
            float len = (float)Math.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0)); if (len < 1e-3f) return;
            float ux = (x1 - x0) / len, uy = (y1 - y0) / len;
            for (float t = 0; t < len; t += dash + gap) { float e = Math.Min(len, t + dash); Line(x0 + ux * t, y0 + uy * t, x0 + ux * e, y0 + uy * e, width, c); }
        }
        /// 压暗 area，留出 hole（圆角 r）不压
        public void Dim(Box area, Box? hole, float r, uint c)
        {
            Box h = hole ?? new Box(0, 0, 0, 0);
            pt_dim(layer.Pixels, layer.W, layer.H, clip, area.X, area.Y, area.Right, area.Bottom, h.MidX, h.MidY, h.W / 2, h.H / 2, r, c);
        }

        // ───────────── 文字 ─────────────

        /// size：字号，单位
        public LabelImage Label(string s, float size, bool bold)
        {
            if (string.IsNullOrEmpty(s)) return none;
            float px = (float)Math.Round(U(size) * 4) / 4; string key = (bold ? "b" : "r") + px.ToString("0.##") + "|" + s;
            LabelImage t;
            if (labels.TryGetValue(key, out t)) return t;
            if (labels.Count > 600) labels.Clear();                 // 状态文字一直在变，不能无限攒下去
            t = text(s, px, bold) ?? none; labels[key] = t; return t;
        }
        public float Width(string s, float size, bool bold) => Label(s, size, bold).W;
        /// 一行字的高度（像素）
        public float LineHeight(float size, bool bold) => Label("国Ag", size, bold).H;

        public void Write(LabelImage t, float x, float y, uint c)
        {
            if (t.W > 0) pt_text(layer.Pixels, layer.W, layer.H, clip, t.Pixels, t.W, t.H, (int)Math.Round(x), (int)Math.Round(y), c);
        }
        public void Write(string s, float size, bool bold, float x, float y, uint c) => Write(Label(s, size, bold), x, y, c);
        /// 在 b 里居中
        public void Center(string s, float size, bool bold, Box b, uint c) { var t = Label(s, size, bold); Write(t, b.MidX - t.W / 2f, b.MidY - t.H / 2f, c); }

        float Glyph(char ch, float size, bool bold)
        {
            string key = (bold ? "b" : "r") + Math.Round(U(size), 2) + ch; float w;
            if (!glyphs.TryGetValue(key, out w)) { var t = text(ch.ToString(), U(size), bold); w = t == null ? 0 : t.W; if (ch == ' ') w = U(size) * 0.3f; glyphs[key] = w; }
            return w;
        }
        static bool Word(char c) => c < 128 && c != ' ';
        const string noStart = "，。、；：！？）”’》」』,.;:!?)", noEnd = "（“‘《「『(";

        /// 按宽度（像素）折行。中文哪里都能断，英文单词和路径尽量整个放到下一行，标点不放在行首，左括号和左引号不放在行尾
        public List<string> Wrap(string s, float size, bool bold, float width)
        {
            string key = (bold ? "b" : "r") + U(size) + "|" + width + "|" + s; List<string> lines;
            if (wrapped.TryGetValue(key, out lines)) return lines;
            if (wrapped.Count > 200) wrapped.Clear();
            lines = new List<string>();
            foreach (string para in s.Split('\n'))
            {
                if (para.Length == 0) { lines.Add(""); continue; }
                int start = 0;
                while (start < para.Length)
                {
                    float sum = 0; int end = start;
                    while (end < para.Length) { float g = Glyph(para[end], size, bold); if (sum + g > width && end > start) break; sum += g; end++; }
                    if (end < para.Length)
                    {
                        if (Word(para[end]) && Word(para[end - 1]))
                        {
                            int k = end; while (k > start && Word(para[k - 1])) k--;
                            if (k > start) end = k;
                            else { int cut = para.LastIndexOfAny(new[] { '\\', '/' }, end - 1, end - start); if (cut > start) end = cut + 1; }      // 一整行都放不下的路径：在斜杠后面断开
                        }
                        while (end > start + 1 && (noStart.IndexOf(para[end]) >= 0 || noEnd.IndexOf(para[end - 1]) >= 0)) end--;
                    }
                    string line = para.Substring(start, end - start).TrimEnd();
                    while (end > start + 1 && Width(line, size, bold) > width) { end--; line = para.Substring(start, end - start).TrimEnd(); }
                    lines.Add(line); start = end;
                    while (start < para.Length && para[start] == ' ') start++;
                }
            }
            wrapped[key] = lines; return lines;
        }
    }

    enum Icon { None, Record, Stop, Swap, Sticks, Flip, Open, Live, Full, Unfull, Play, Pause }

    /// 控制条和教程卡片上的一个按钮，或一组分段选择（Segments 不为空时）
    sealed class Control
    {
        public readonly string Name;                               // 自检和教程用来找它
        public string Text = "", Tip; public Icon Icon; public uint Fill;   // Fill：不是 0 时代替平常的底色
        public string[] Segments, Tips; public int Selected = -1;
        public bool Visible = true, Enabled = true, On, Primary, Plain;     // On：开关处于打开；Primary：蓝色主按钮；Plain：没有底色
        public float Size = 14, Wide, High = 28;   // Wide：固定宽度（单位），0 = 按内容；High：高度（单位）
        public Box Box; public Box[] Parts = new Box[0];
        public Action Click; public Action<int> Pick;
        public Control(string name) { Name = name; }

        const float pad = 11, icon = 16, gap = 5;
        public float Height(Painter p) => p.U(High);
        /// 需要多宽（像素）
        public float Measure(Painter p)
        {
            if (Wide > 0) return p.U(Wide);
            if (Segments != null) { float m = 0; foreach (string s in Segments) m = Math.Max(m, p.Width(s, Size, false)); return Segments.Length * (float)Math.Round(m + p.U(2 * pad)); }
            if (Text.Length == 0) return p.U(36);
            return (float)Math.Round(p.Width(Text, Size, false) + p.U(2 * pad) + (Icon != Icon.None ? p.U(icon + gap) : 0));
        }
        public void Place(Painter p, float x, float y)
        {
            Box = Painter.Snap(new Box(x, y, Measure(p), Height(p)));
            if (Segments == null) return;
            Parts = new Box[Segments.Length]; float w = Box.W / Segments.Length;
            for (int i = 0; i < Parts.Length; i++) Parts[i] = Painter.Snap(new Box(Box.X + i * w, Box.Y, w, Box.H));
        }
        /// 点在哪一段上；按钮只有第 0 段；没点中 = -1
        public int Hit(float x, float y)
        {
            if (!Visible || !Box.Contains(x, y)) return -1;
            if (Segments == null) return 0;
            for (int i = 0; i < Parts.Length; i++) if (Parts[i].Contains(x, y)) return i;
            return -1;
        }
        public string TipFor(int part) => Segments != null ? (Tips != null && part >= 0 && part < Tips.Length ? Tips[part] : null) : Tip;

        /// hover、press：鼠标停在、按在哪一段上（-1 = 没有）
        public void Draw(Painter p, int hover, int press)
        {
            if (!Visible) return;
            float r = p.U(6);
            if (Segments != null)
            {
                p.Fill(Box, p.U(7), Ink.White(0.08f));
                for (int i = 0; i < Parts.Length; i++)
                {
                    Box b = Parts[i]; bool sel = i == Selected;
                    Box inner = Painter.Snap(new Box(b.X + p.U(2), b.Y + p.U(2), b.W - p.U(4), b.H - p.U(4)));
                    if (sel) p.Fill(inner, p.U(5), Ink.White(press == i ? 0.36f : 0.27f));
                    else if (press == i) p.Fill(inner, p.U(5), Ink.White(0.17f));
                    else if (hover == i) p.Fill(inner, p.U(5), Ink.White(0.09f));
                    if (i > 0 && !sel && i - 1 != Selected && hover != i && hover != i - 1 && press != i && press != i - 1)
                        p.Fill(Painter.Snap(new Box(b.X - p.U(0.5f), b.MidY - p.U(7), Math.Max(1, p.U(1)), p.U(14))), 0, Ink.White(0.14f));
                    p.Center(Segments[i], Size, sel, b, Ink.White(sel ? 1 : Enabled ? 0.82f : 0.35f));
                }
                return;
            }
            uint bg = Fill != 0 ? Fill : Primary ? Ink.Accent : Plain ? 0 : Ink.White(On ? 0.25f : 0.10f);
            if (bg != 0) p.Fill(Box, r, bg);
            if (Enabled && press == 0) p.Fill(Box, r, Primary ? Ink.Black(0.18f) : Ink.White(0.16f));
            else if (Enabled && hover == 0) p.Fill(Box, r, Ink.White(Primary ? 0.12f : 0.07f));
            uint ink = Ink.White(!Enabled ? 0.32f : Plain && hover != 0 ? 0.62f : On || Primary ? 1 : 0.90f);
            float iconX = Text.Length == 0 ? Box.MidX : Box.X + p.U(pad + icon / 2);
            if (Icon != Icon.None) Icons.Draw(p, Icon, iconX, Box.MidY, ink, Enabled);
            if (Text.Length > 0)
            {
                var t = p.Label(Text, Size, Primary);
                float x = Icon != Icon.None ? Box.X + p.U(pad + icon + gap) : Box.MidX - t.W / 2f;
                p.Write(t, x, Box.MidY - t.H / 2f, ink);
            }
        }
    }

    /// 控制条上的小图标，都画在 16 单位见方的格子里
    static class Icons
    {
        public static void Draw(Painter p, Icon i, float cx, float cy, uint c, bool enabled)
        {
            float u = p.Scale, w = 1.6f * u;
            float X(float x) => cx + x * u; float Y(float y) => cy + y * u;
            void L(float x0, float y0, float x1, float y1) => p.Line(X(x0), Y(y0), X(x1), Y(y1), w, c);
            switch (i)
            {
                case Icon.Record: p.Ring(cx, cy, 6.6f * u, 1.5f * u, c); p.Circle(cx, cy, 3.6f * u, enabled ? Ink.Red : c); break;
                case Icon.Stop: p.Circle(cx, cy, 7.4f * u, Ink.White(0.95f)); p.Fill(new Box(X(-3), Y(-3), 6 * u, 6 * u), 1.2f * u, Ink.Red); break;
                case Icon.Swap:
                    L(-3.5f, 6.5f, -3.5f, -6); L(-7, -2.5f, -3.5f, -6); L(0, -2.5f, -3.5f, -6);
                    L(3.5f, -6.5f, 3.5f, 6); L(0, 2.5f, 3.5f, 6); L(7, 2.5f, 3.5f, 6); break;
                case Icon.Sticks:
                    p.Circle(X(0), Y(-5.6f), 2.3f * u, c); L(0, -2.2f, 0, 2.6f); L(-4.8f, -0.4f, 0, -1.6f); L(4.8f, -0.4f, 0, -1.6f);
                    L(0, 2.6f, -3.2f, 7.2f); L(0, 2.6f, 3.2f, 7.2f); break;
                case Icon.Flip:
                    L(-7, 0, 7, 0); L(-7, 0, -3.8f, -3.2f); L(-7, 0, -3.8f, 3.2f); L(7, 0, 3.8f, -3.2f); L(7, 0, 3.8f, 3.2f);
                    p.Line(X(0), Y(-7), X(0), Y(7), 1.1f * u, c); break;
                case Icon.Open:
                    p.Border(new Box(X(-7.5f), Y(-6), 15 * u, 12 * u), 2.4f * u, 1.5f * u, c);
                    p.Poly(c, X(-2), Y(-3.2f), X(3.6f), Y(0), X(-2), Y(3.2f)); break;
                case Icon.Live:
                    p.Circle(cx, cy, 2 * u, c);
                    p.Arc(cx, cy, 4.6f * u, -0.75f, 0.75f, 1.4f * u, c); p.Arc(cx, cy, 4.6f * u, (float)Math.PI - 0.75f, (float)Math.PI + 0.75f, 1.4f * u, c);
                    p.Arc(cx, cy, 7.4f * u, -0.7f, 0.7f, 1.4f * u, c); p.Arc(cx, cy, 7.4f * u, (float)Math.PI - 0.7f, (float)Math.PI + 0.7f, 1.4f * u, c); break;
                case Icon.Full:
                    L(-6.5f, -6.5f, -1.5f, -1.5f); L(-6.5f, -6.5f, -6.5f, -2.5f); L(-6.5f, -6.5f, -2.5f, -6.5f);
                    L(6.5f, 6.5f, 1.5f, 1.5f); L(6.5f, 6.5f, 6.5f, 2.5f); L(6.5f, 6.5f, 2.5f, 6.5f); break;
                case Icon.Unfull:
                    L(-6.5f, -6.5f, -1.5f, -1.5f); L(-1.5f, -1.5f, -1.5f, -5.5f); L(-1.5f, -1.5f, -5.5f, -1.5f);
                    L(6.5f, 6.5f, 1.5f, 1.5f); L(1.5f, 1.5f, 1.5f, 5.5f); L(1.5f, 1.5f, 5.5f, 1.5f); break;
                case Icon.Play: p.Poly(c, X(-4.5f), Y(-6.5f), X(6.5f), Y(0), X(-4.5f), Y(6.5f)); break;
                case Icon.Pause: p.Fill(new Box(X(-5.5f), Y(-6.5f), 3.8f * u, 13 * u), 1 * u, c); p.Fill(new Box(X(1.7f), Y(-6.5f), 3.8f * u, 13 * u), 1 * u, c); break;
            }
        }
    }
}
