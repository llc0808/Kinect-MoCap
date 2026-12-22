using System;
using System.Collections.Generic;

namespace KinectMoCap
{
    /// 第一次打开程序时出现的教程：一页一页点“下一步”，走完一遍以后不再自动出现，以后从菜单“帮助”里打开。对应 Mac 版 Tutorial.swift。
    /// 说明卡片固定在控制条上方同一个位置，高度按最长的一页定，所以“下一步”一直在同一个地方；讲到哪个按钮，就在控制条上把它圈出来。
    sealed class Tutorial
    {
        public sealed class Page
        {
            public string Title, Text;
            public string Target;                                  // 圈出哪个控件（Control.Name）
            public bool TryIt;                                     // 圈出来的控件现在就可以点
            public bool Picture;                                   // 画出 Kinect 怎么摆
            public Action Enter;                                   // 翻到这一页时把画面切成什么样
        }

        readonly Page[] pages; readonly Action<bool> finish;
        public int Index { get; private set; }
        public readonly Control Next = new Control("下一步") { Primary = true, Wide = 118, High = 36, Size = 15 }, Back = new Control("上一步") { Text = "上一步", Wide = 88, High = 32, Size = 15 },
            Skip = new Control("跳过教程") { Text = "跳过教程", Plain = true, Size = 13 };
        public Control[] Controls => new[] { Back, Next, Skip };
        /// 卡片、圈出来的控件（像素）；从窗口底边到卡片上方要让出多高
        public Box Card { get; private set; }
        public Box? Ring { get; private set; }
        public float Reach { get; private set; }
        /// 有没有字放不下（自检用）
        public bool Clipped { get; private set; }

        Box bar; float textW, lineH; List<string> lines = new List<string>(); Painter painter;
        static readonly uint blue = Ink.Blue, orange = Ink.Orange;

        /// finish：走完（false）或跳过（true）
        public Tutorial(Page[] pages, Action<bool> finish)
        {
            this.pages = pages; this.finish = finish;
            Next.Click = Forward; Back.Click = Backward; Skip.Click = Stop;
            Show(0);
        }
        public Page Current => pages[Index];
        public int Count => pages.Length;

        void Show(int i)
        {
            Index = i; bool last = i == pages.Length - 1;
            Next.Text = last ? "开始使用" : "下一步"; Back.Visible = i > 0; Skip.Visible = !last;
            var enter = pages[i].Enter; if (enter != null) enter();
        }
        public void Forward() { if (Index + 1 < pages.Length) Show(Index + 1); else finish(false); }
        public void Backward() { if (Index > 0) Show(Index - 1); }
        public void Stop() => finish(true);
        /// 键盘：回车、空格、→ 下一步，← 上一步，Esc 跳过
        public bool Key(KeyPress k)
        {
            switch (k.Name)
            {
                case KeyName.Enter: case KeyName.Space: case KeyName.Right: Forward(); return true;
                case KeyName.Left: Backward(); return true;
                case KeyName.Escape: Stop(); return true;
                default: return false;
            }
        }

        const float titleSize = 20, textSize = 15, countSize = 13;

        /// 排版，单位像素。strip：窗口模式下控制条占的高度，全屏时是 0；locate：按名字找控件，看不见时返回 null
        public void Place(Painter p, float w, float h, float strip, Func<string, Box?> locate)
        {
            painter = p;
            float cw = Math.Min(p.U(1000), w - p.U(32)); textW = cw - p.U(290); lineH = p.LineHeight(textSize, false) + p.U(3);
            float top = p.U(18) + p.LineHeight(titleSize, true) + p.U(8), most = 0;
            foreach (var g in pages) most = Math.Max(most, p.Wrap(g.Text, textSize, false, textW).Count);
            float ch = Math.Max(p.U(148), (float)Math.Ceiling(top + most * lineH + p.U(18)));
            float bottom = p.U((strip > 0 ? strip / p.Scale : 62) + 14);
            Card = Painter.Snap(new Box((w - cw) / 2, h - bottom - ch, cw, ch));
            Reach = (float)Math.Ceiling(bottom + ch + p.U(14));
            bar = new Box(0, h - (strip > 0 ? strip : p.U(66)), w, strip > 0 ? strip : p.U(66));
            Next.Place(p, Card.Right - p.U(22) - Next.Measure(p), Card.MidY - p.U(10) - Next.Height(p) / 2);
            Back.Place(p, Next.Box.X - p.U(10) - Back.Measure(p), Next.Box.MidY - Back.Height(p) / 2);
            Skip.Place(p, Next.Box.MidX - Skip.Measure(p) / 2, Next.Box.Bottom + p.U(6));
            lines = p.Wrap(Current.Text, textSize, false, textW);
            Box? t = Current.Target == null ? null : locate(Current.Target);
            Ring = t.HasValue ? new Box(t.Value.X - p.U(5), t.Value.Y - p.U(4), t.Value.W + p.U(10), t.Value.H + p.U(8)) : (Box?)null;
            bool wide = false; foreach (string l in lines) wide |= p.Width(l, textSize, false) > textW;
            Clipped = wide || Card.Y + top + lines.Count * lineH > Card.Bottom - p.U(8) || Card.X < 0 || Card.Y < 0 || Back.Box.X < Card.X + p.U(24) + textW;
        }

        /// 卡片上的按钮照常能点；圈出来、说明可以试的控件也能点；其余地方点了没反应，免得误碰
        public bool Passes(float x, float y) => Current.TryIt && Ring.HasValue && Ring.Value.Contains(x, y);
        public bool OnCard(float x, float y) => Card.Contains(x, y);

        public void Draw(Painter p, Func<Control, int> hover, Func<Control, int> press)
        {
            float r9 = p.U(9);
            p.Dim(bar, Ring, r9, Ink.Black(0.62f));
            if (Current.Picture)
            {
                p.Dim(new Box(0, 0, bar.W, bar.Y), null, 0, Ink.Black(0.72f));
                float room = Card.Y - p.U(40) - p.U(12), k = Math.Min(p.Scale, Math.Min(room / 330, (bar.W - p.U(24)) / 760));
                Setup(p, Painter.Snap(new Box(bar.W / 2 - 380 * k, Card.Y - p.U(40) - 330 * k, 760 * k, 330 * k)), k);
            }
            if (Ring.HasValue)
            {
                Box h = Ring.Value; float lw = p.U(2.5f);
                p.Border(new Box(h.X - lw / 2, h.Y - lw / 2, h.W + lw, h.H + lw), r9 + lw / 2, lw, blue);
                float x = Util.Clamp(h.MidX, Card.X + p.U(26), Card.Right - p.U(26)), y = Card.Bottom;      // 从卡片指向控件的小箭头
                p.Poly(Ink.Card, x - p.U(9), y - p.U(1), x + p.U(9), y - p.U(1), x, y + p.U(9));
            }
            p.Fill(Card, p.U(14), Ink.Card); p.Border(Card, p.U(14), Math.Max(1, p.U(1)), Ink.White(0.16f));
            float tx = Card.X + p.U(24), ty = Card.Y + p.U(18);
            var title = p.Label(Current.Title, titleSize, true); p.Write(title, tx, ty, Ink.White(1));
            var count = p.Label((Index + 1) + " / " + pages.Length, countSize, false);
            p.Write(count, tx + title.W + p.U(12), ty + title.H - count.H - p.U(1.5f), Ink.White(0.6f));
            float ly = ty + title.H + p.U(8);
            p.ClipTo(Card);
            foreach (string l in lines) { p.Write(l, textSize, false, tx, ly, Ink.White(0.86f)); ly += lineH; }
            p.NoClip();
            foreach (var c in Controls) c.Draw(p, hover(c), press(c));
        }

        /// 侧面图：Kinect 放多高、人站多远。尺寸照 Mac 版，k = 每个单位多少像素
        void Setup(Painter p, Box r, float k)
        {
            p.Fill(r, 16 * k, Ink.Rgb(0.07f, 0.075f, 0.09f)); p.Border(r, 16 * k, Math.Max(1, k), Ink.White(0.14f));
            p.ClipTo(r);
            float ground = 62, m = 136, x0 = 112, eyeY = ground + m;
            float X(float x) => r.X + x * k; float Y(float y) => r.Bottom - y * k;       // 图里的坐标：x 从左边算，y 从底边往上算
            void L(float ax, float ay, float bx, float by, uint c, float w) => p.Line(X(ax), Y(ay), X(bx), Y(by), w * k, c);
            void T(string s, float x, float y, uint c, float size) { var t = p.Label(s, size * k / p.Scale, true); p.Write(t, X(x) - t.W / 2f, Y(y) - t.H / 2f, c); }
            uint grey = Ink.White(0.35f);
            // 看得到的范围
            p.Poly(Ink.Rgb(0.40f, 0.76f, 1, 0.10f), X(x0), Y(eyeY), X(760), Y(ground + 2.02f * m), X(760), Y(ground), X(x0 + 1.55f * m), Y(ground));
            L(26, ground, 734, ground, grey, 2);
            // 架子和 Kinect（稍微朝下）
            L(x0, ground, x0, eyeY - 10, grey, 5);
            float turn = 8 * (float)Math.PI / 180;
            p.Turned(X(x0), Y(eyeY), 34 * k, 20 * k, 5 * k, turn, Ink.White(0.9f));
            p.Circle(X(x0) + 13 * k * Util.Cos(turn), Y(eyeY) + 13 * k * Util.Sin(turn), 6 * k, Ink.White(0.1f));
            T("Kinect", x0, eyeY + 28, Ink.White(1), 15); T("约 1 米高", x0 - 56, ground + 0.48f * m, Ink.White(1), 14); T("稍微朝下", x0 + 68, eyeY + 2, Ink.White(0.75f), 13);
            // 两位舞者
            foreach (var (d, c) in new[] { (2.65f, blue), (3.35f, orange) })
            {
                float x = x0 + d * m, hip = ground + 0.92f * m, neck = ground + 1.42f * m;
                L(x, hip, x, neck, c, 6);
                for (int s = -1; s <= 1; s += 2) { L(x, hip, x + s * 14, ground + 4, c, 6); L(x, neck - 6, x + s * 26, neck - 62, c, 5); }
                p.Circle(X(x), Y(neck + 19), 14 * k, c);
            }
            // 距离
            float y = ground - 22;
            L(x0 + 2.5f * m, y, x0 + 3.5f * m, y, Ink.White(1), 2);
            foreach (float d in new[] { 2.5f, 3.5f }) L(x0 + d * m, y - 5, x0 + d * m, y + 5, Ink.White(1), 2);
            p.Dashed(X(x0), Y(y), X(x0 + 2.5f * m), Y(y), 2 * k, 5 * k, 6 * k + 2 * k, grey);
            T("站在 2.5 到 3.5 米之间", x0 + 3 * m, y - 18, Ink.White(1), 14);
            p.NoClip();
        }
    }
}
