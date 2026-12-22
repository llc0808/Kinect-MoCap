using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace KinectMoCap
{
    /// 把一帧的所有数据画到 1920x1080 画布上。屏幕显示和录制视频用的是同一张画布。对应 Mac 版的 ViewRenderer。
    /// 这里排好一串绘制步骤，逐像素的部分在原生库里分成几段行同时画（native/Picture.cpp）。只在处理线程上调用。
    sealed class Picture
    {
        /// 人物一、人物二、其他人的颜色（RGB，0–1）
        public static readonly Vector3[] Palette = { new Vector3(0.25f, 0.76f, 1.00f), new Vector3(1.00f, 0.62f, 0.22f), new Vector3(0.45f, 0.88f, 0.50f),
                                                     new Vector3(0.86f, 0.48f, 0.96f), new Vector3(1.00f, 0.45f, 0.60f), new Vector3(0.93f, 0.90f, 0.36f) };
        /// 总览里小画面的标题：给一段文字，返回画好的小图；为空就不画标题
        public Func<string, LabelImage> Label;
        /// 上一帧画了多久
        public double Milliseconds { get; private set; }
        /// 这种画面用不用得到彩色照片（三维里的点用它上色）
        public static bool UsesColor(ViewMode m) => m == ViewMode.Overview || m == ViewMode.Color || m == ViewMode.Cloud;
        /// 最多同时用几个线程画
        public int Threads { get { return options.MaxDegreeOfParallelism; } set { options.MaxDegreeOfParallelism = Math.Max(1, value); } }

        const int W = K2.ColorW, H = K2.ColorH, Bands = 27;
        enum Kind { Fill = 0, ColorQuad, DepthQuad, IrQuad, IndexQuad, Sticks, Label, Cloud }

        // 以下三个结构与 Picture.cpp 一一对应
        [StructLayout(LayoutKind.Sequential)]
        struct Op
        {
            public Kind Kind; public int X0, Y0, X1, Y1, First, Count, Flip;      // 只画 X0 ≤ x < X1、Y0 ≤ y < Y1 的像素；线段范围；左右翻转
            public float R0, R1, R2, R3, P0, P1, P2, P3;                          // 画面在画布上的矩形；参数
            public IntPtr Src; public int SW, SH;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct Stick { public Vector2 A, B; public float R, Ring; public Vector4 Color; }
        [StructLayout(LayoutKind.Sequential)]
        struct Res { public IntPtr Canvas, Color, Depth, Ir, Index, Curve, Palette, Zbuf, Points, Bins, List; public int Count, Bands; }
        [StructLayout(LayoutKind.Sequential)]
        struct CloudView { public Vector3 Right, Up, Fwd, Eye; public float Focal, MX, MY, Size, Flip, CFx, CCx, Shift; public int Colored, Pad; }

        [DllImport(Core.Dll)] static extern void pc_draw(ref Res r, Op[] ops, int count, Stick[] sticks, int band);
        [DllImport(Core.Dll)] static extern void pc_project(ref Res r, ref CloudView c, float[] rays, float[] mapX, float[] mapY, int chunk);
        [DllImport(Core.Dll)] static extern int pc_bins(ref Res r);
        [DllImport(Core.Dll)] static extern void pc_fill(ref Res r, int chunk);

        struct Rect { public float X, Y, W, H; public Rect(float x, float y, float w, float h) { X = x; Y = y; W = w; H = h; } }
        sealed class Pill { public byte[] Pixels; public int W, H; public GCHandle Pin; }

        /// 关节画到哪里
        struct Proj
        {
            public int Kind;                                   // 0 彩色画面上 1 深度画面上 2 舞台（三个火柴人） 3 三维视图
            public bool Flip; public float X, Y, K, CW;        // 画面左上角、缩放、原图宽
            public Stage Stage; public Vector2 Shift, Mid; public float Focal;
            public Vector3 Right, Up, Fwd, Eye;
        }

        static readonly byte[] curve = MakeCurve();            // 红外亮度曲线，0–1 分成 65536 级
        static byte[] MakeCurve() { var c = new byte[65536]; for (int i = 0; i < c.Length; i++) c[i] = (byte)(Math.Pow(i / 65535.0, 0.55) * 255 + 0.5); return c; }
        static readonly float[] palette = MakePalette();
        static float[] MakePalette() { var p = new float[18]; for (int i = 0; i < 6; i++) { p[i * 3] = Palette[i].X; p[i * 3 + 1] = Palette[i].Y; p[i * 3 + 2] = Palette[i].Z; } return p; }

        readonly ushort[] depth = new ushort[K2.DepthCount], ir = new ushort[K2.DepthCount], irSamples = new ushort[(K2.DepthCount + 130) / 131];
        readonly byte[] index = new byte[K2.DepthCount]; readonly int[] seatColor = new int[256];
        float[] zbuf; byte[] points; int[] bins, list; GCHandle listPin;      // 三维视图第一次用到时才分配
        Res res; CloudView view; CalibrationMaps cloudMaps;
        Op[] ops = new Op[32]; int opCount; Stick[] sticks = new Stick[512]; int stickCount;
        readonly ParallelOptions options = new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount };
        readonly Action<int> drawBand, projectBand, fillBand;
        readonly Dictionary<string, Pill> labels = new Dictionary<string, Pill>();

        float irWhite = 4000; double depthAt = -10; bool hasDepth; Frame drawn;
        // 三个火柴人：舞者被挡住不到半秒时姿势停住
        readonly Body[] held = { new Body(), new Body() }; readonly double[] heldAt = new double[2]; readonly bool[] holding = new bool[2];
        Ratio heldRatio = Ratio.TwoToThree; int heldUpper;

        public Picture()
        {
            res.Depth = Pin(depth); res.Ir = Pin(ir); res.Index = Pin(index); res.Curve = Pin(curve); res.Palette = Pin(palette); res.Bands = Bands;
            drawBand = b => pc_draw(ref res, ops, opCount, sticks, b);
            projectBand = b => pc_project(ref res, ref view, cloudMaps.Rays, cloudMaps.MapX, cloudMaps.MapY, b);
            fillBand = b => pc_fill(ref res, b);
        }
        /// 原生库直接读写的缓冲区一直钉在原处，和 Picture 一样一直用到程序退出
        static IntPtr Pin(Array a) => GCHandle.Alloc(a, GCHandleType.Pinned).AddrOfPinnedObject();

        /// 换了数据来源：之前的画面、亮度和停住的姿势都不要了
        public void Reset()
        {
            irWhite = 4000; depthAt = -10; hasDepth = false; drawn = null;
            holding[0] = holding[1] = false; heldRatio = Ratio.TwoToThree; heldUpper = 0;
        }

        /// 画一帧，1920x1080。返回的图已经算一次使用，用完由调用者 Release
        public ColorImage Draw(TrackedFrame f, Avatars a, CalibrationMaps maps, RenderOptions o)
        {
            long start = Stopwatch.GetTimestamp();
            ColorImage image = ColorImage.Rent();
            Upload(f);
            opCount = stickCount = 0; cloudMaps = null;
            Add(new Op { Kind = Kind.Fill, X1 = W, Y1 = H, P0 = 8, P1 = 8, P2 = 9 });       // 底色 (0.03, 0.03, 0.035)
            if (o.Mode == ViewMode.Overview)
            {
                Panel(ViewMode.Trio, new Rect(0, 0, 1440, 810), f, a, maps, o, true);
                Panel(ViewMode.Color, new Rect(1440, 0, 480, 270), f, a, maps, o, true);
                Panel(ViewMode.Depth, new Rect(1440, 270, 480, 270), f, a, maps, o, true);
                Panel(ViewMode.Infrared, new Rect(1440, 540, 480, 270), f, a, maps, o, true);
                Panel(ViewMode.Sticks, new Rect(0, 810, 480, 270), f, a, maps, o, true);
                Panel(ViewMode.Index, new Rect(480, 810, 480, 270), f, a, maps, o, true);
                Panel(ViewMode.Cloud, new Rect(960, 810, 960, 270), f, a, maps, o, true);
            }
            else Panel(o.Mode, new Rect(0, 0, W, H), f, a, maps, o, false);

            ColorImage color = f.Sensor.Color;
            GCHandle canvas = GCHandle.Alloc(image.Pixels, GCHandleType.Pinned), source = color != null ? GCHandle.Alloc(color.Pixels, GCHandleType.Pinned) : default(GCHandle);
            try
            {
                res.Canvas = canvas.AddrOfPinnedObject(); res.Color = color != null ? source.AddrOfPinnedObject() : IntPtr.Zero;
                if (cloudMaps != null)
                {
                    Parallel.For(0, Bands, options, projectBand);
                    int n = pc_bins(ref res);
                    if (n > list.Length) { listPin.Free(); list = new int[n * 5 / 4]; listPin = GCHandle.Alloc(list, GCHandleType.Pinned); res.List = listPin.AddrOfPinnedObject(); }
                    Parallel.For(0, Bands, options, fillBand);
                }
                Parallel.For(0, Bands, options, drawBand);
            }
            finally { canvas.Free(); if (source.IsAllocated) source.Free(); res.Canvas = res.Color = IntPtr.Zero; }
            Milliseconds = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            return image;
        }

        void Upload(TrackedFrame f)
        {
            Frame s = f.Sensor; double now = s.Time; bool again = ReferenceEquals(s, drawn);   // again = 画面停住，同一帧重画
            drawn = s;
            if (s.Depth != null) { depthAt = now; Buffer.BlockCopy(s.Depth, 0, depth, 0, K2.DepthCount * 2); }
            hasDepth = now >= depthAt && now - depthAt < 0.3;                               // 偶尔缺一帧时沿用上一帧，深度和三维画面不闪黑
            if (s.Infrared != null)
            {
                Buffer.BlockCopy(s.Infrared, 0, ir, 0, K2.DepthCount * 2);
                if (!again)                                                                 // 白点慢慢跟上画面的亮度
                {
                    for (int i = 0; i < irSamples.Length; i++) irSamples[i] = ir[i * 131];
                    Array.Sort(irSamples);
                    irWhite += (Math.Max(300f, irSamples[irSamples.Length * 96 / 100]) * 1.15f - irWhite) * 0.1f;
                }
            }
            byte[] b = f.BodyIndex;
            if (b != null && b.Length == K2.DepthCount)
            {
                // 分割图里存的是 0–5 的座位号，显示时换成与火柴人一致的颜色编号
                for (int i = 0; i < seatColor.Length; i++) seatColor[i] = 255;
                for (int i = 0; i < f.Bodies.Count; i++) { int seat = f.Bodies[i].Index; if (seat >= 0 && seat < 255) seatColor[seat] = ColorOf(f.Bodies, i); }
                for (int i = 0; i < b.Length; i++) index[i] = (byte)seatColor[b[i]];
            }
            else if (!hasDepth) for (int i = 0; i < index.Length; i++) index[i] = 255;
        }

        /// 第 i 个人用哪个颜色：人物一、人物二用自己的，其他人依次往后排
        static int ColorOf(List<Body> bodies, int i)
        {
            if (bodies[i].Slot >= 0) return bodies[i].Slot;
            int other = 2; for (int k = 0; k < i; k++) if (bodies[k].Slot < 0) other++;
            return Math.Min(5, other);
        }

        void Add(Op op)
        {
            if (opCount == ops.Length) Array.Resize(ref ops, ops.Length * 2);
            ops[opCount++] = op;
        }

        // ───────────── 画面 ─────────────

        void Panel(ViewMode m, Rect r, TrackedFrame f, Avatars a, CalibrationMaps maps, RenderOptions o, bool label)
        {
            bool small = r.H < 600, depthSpace = m == ViewMode.Depth || m == ViewMode.Infrared || m == ViewMode.Index;
            float cw = depthSpace ? K2.DepthW : W, ch = depthSpace ? K2.DepthH : H, k = Math.Min(r.W / cw, r.H / ch);
            // 三维视图没有原图比例的限制，铺满整格
            Rect box = m == ViewMode.Cloud ? r : new Rect(r.X + (r.W - cw * k) / 2, r.Y + (r.H - ch * k) / 2, cw * k, ch * k);
            int sx = (int)box.X, sy = (int)box.Y, sx1 = sx + (int)box.W, sy1 = sy + (int)box.H;                    // 同 GPU 的裁剪框（取整）
            float thick = small ? 2.6f : 7;
            var place = new Proj { Kind = depthSpace ? 1 : 0, Flip = o.Flip, X = box.X, Y = box.Y, K = k, CW = cw };
            int first = stickCount; List<Body> people = f.Bodies;

            switch (m)
            {
                case ViewMode.Trio: Trio(box, f, a, o); break;
                case ViewMode.Color:
                    if (f.Sensor.Color != null) Quad(Kind.ColorQuad, box, sx, sy, sx1, sy1, o.Flip, 0, 0);
                    if (o.Skeleton) for (int i = 0; i < people.Count; i++) { int c = ColorOf(people, i); Figure(people[i], c, c, thick, false, false, ref place); }
                    break;
                case ViewMode.Sticks:
                    for (int i = 0; i < people.Count; i++) { int c = ColorOf(people, i); Figure(people[i], c, c, thick * 1.25f, true, false, ref place); }
                    // 共同 avatar 在彩色画面上的位置由 AvatarMaker 算好了
                    if (a != null && a.Shared != null) Figure(a.Shared, a.Upper, a.Lower, thick * 1.25f, true, false, ref place);
                    break;
                case ViewMode.Depth: case ViewMode.Infrared: case ViewMode.Index:
                    if (!hasDepth) break;
                    if (m == ViewMode.Infrared) Quad(Kind.IrQuad, box, sx, sy, sx1, sy1, o.Flip, irWhite, 0);
                    else Quad(m == ViewMode.Depth ? Kind.DepthQuad : Kind.IndexQuad, box, sx, sy, sx1, sy1, o.Flip, 700, 5200);
                    if (o.Skeleton) for (int i = 0; i < people.Count; i++) { int c = ColorOf(people, i); Figure(people[i], c, c, thick, false, false, ref place); }
                    break;
                case ViewMode.Cloud:
                    if (maps != null && hasDepth) Cloud(box, sx, sy, sx1, sy1, f, a, maps, o, thick);
                    break;
            }
            if (stickCount > first) Add(new Op { Kind = Kind.Sticks, X0 = sx, Y0 = sy, X1 = sx1, Y1 = sy1, First = first, Count = stickCount - first });
            Pill p = label ? Title(m.Title()) : null;
            if (p != null)
                Add(new Op { Kind = Kind.Label, X0 = (int)r.X, Y0 = (int)r.Y, X1 = (int)(r.X + r.W), Y1 = (int)(r.Y + r.H), R0 = r.X + 10, R1 = r.Y + 8, Src = p.Pin.AddrOfPinnedObject(), SW = p.W, SH = p.H });
        }

        /// 一张图铺在 box 里：只画像素中心落在 box 里的（同 GPU），再受裁剪框限制
        void Quad(Kind kind, Rect box, int sx, int sy, int sx1, int sy1, bool flip, float p0, float p1)
        {
            int x0 = Math.Max(sx, (int)Math.Ceiling(box.X - 0.5f)), y0 = Math.Max(sy, (int)Math.Ceiling(box.Y - 0.5f));
            int x1 = Math.Min(sx1, (int)Math.Ceiling(box.X + box.W - 0.5f)), y1 = Math.Min(sy1, (int)Math.Ceiling(box.Y + box.H - 0.5f));
            Add(new Op { Kind = kind, X0 = x0, Y0 = y0, X1 = x1, Y1 = y1, Flip = flip ? 1 : 0, R0 = box.X, R1 = box.Y, R2 = box.X + box.W, R3 = box.Y + box.H, P0 = p0, P1 = p1 });
        }

        static Vector2 At(ref Proj p, ref Joint j)
        {
            switch (p.Kind)
            {
                case 0: case 1:
                    Vector2 q = p.Kind == 0 ? j.Color : j.Depth;
                    return new Vector2(p.X + (p.Flip ? p.CW - q.X : q.X) * p.K, p.Y + q.Y * p.K);
                case 2: return Project(ref p, Place(ref p, j.Position));
                default: return Project(ref p, j.Position);
            }
        }
        /// 舞台上的位置：地面放平，再平移到这个 avatar 的那一格
        static Vector3 Place(ref Proj p, Vector3 v) => p.Stage.Level(v) + new Vector3(p.Shift.X, 0, p.Shift.Y);
        static Vector2 Project(ref Proj p, Vector3 v)
        {
            if (p.Kind == 2) return v.Z > 0.5f ? p.Mid + new Vector2(v.X * (p.Flip ? -1 : 1), Stage.Eye - v.Y) * p.Focal / v.Z : Util.Nowhere;
            Vector3 d = v - p.Eye; float z = Vector3.Dot(d, p.Fwd);
            return z > 0.15f ? p.Mid + new Vector2(Vector3.Dot(d, p.Right) * (p.Flip ? -1 : 1), -Vector3.Dot(d, p.Up)) * p.Focal / z : Util.Nowhere;
        }

        void Stroke(Vector2 a, Vector2 c, float r, Vector3 color, float alpha, float ring = 0)
        {
            if (!a.Valid() || !c.Valid() || Math.Abs(a.X) >= 9000 || Math.Abs(c.X) >= 9000 || Math.Abs(a.Y) >= 9000 || Math.Abs(c.Y) >= 9000) return;
            if (stickCount == sticks.Length) Array.Resize(ref sticks, sticks.Length * 2);
            sticks[stickCount++] = new Stick { A = a, B = c, R = r, Ring = ring, Color = new Vector4(color, alpha) };
        }

        static bool Tip(int k) => k >= (int)J.HandTipLeft;                     // 指尖和拇指
        static bool Low(int k) => k >= (int)J.HipLeft && k <= (int)J.FootRight;
        static readonly Vector3 white = new Vector3(1, 1, 1), open = new Vector3(0.25f, 0.95f, 0.40f), closed = new Vector3(1.0f, 0.25f, 0.22f);

        /// 画一个火柴人。上半身与下半身可以用不同颜色（共同 avatar）。看不见、靠推断的关节画得细而淡。
        void Figure(Body b, int upper, int lower, float w, bool solid, bool avatar, ref Proj p)
        {
            Joint[] j = b.Joints; int[] parent = Skeleton.Parent;
            Vector2 neck = At(ref p, ref j[(int)J.Neck]), head = At(ref p, ref j[(int)J.Head]);
            Vector3 up = Palette[upper], down = Palette[lower];
            if (avatar)                                         // avatar 不分看得见、看不见，每根骨头一样粗；头是实心的
            {
                for (int k = 0; k < K2.Joints; k++)
                {
                    int q = parent[k];
                    if (k == (int)J.Head || q < 0 || j[k].State == Seen.None || j[q].State == Seen.None) continue;
                    Stroke(At(ref p, ref j[q]), At(ref p, ref j[k]), w * (Tip(k) ? 0.55f : 1), Low(k) ? down : up, 1);
                }
                if (j[(int)J.Head].State != Seen.None && j[(int)J.Neck].State != Seen.None) { Stroke(neck, head, w, up, 1); Stroke(head, head, w * Stage.Head / Stage.Bone, up, 1); }
                return;
            }
            float radius = w * 1.6f, span = (head - neck).Length() * 0.78f;
            if (span > radius) radius = span;                   // 头或脖子不知道在哪时 span 是 NaN，用默认大小
            for (int pass = solid ? 1 : 0; pass < 2; pass++)    // 先画深色描边，再画本色，亮背景上也看得清
            {
                float edge = pass == 0 ? w * 0.30f : 0;
                for (int k = 0; k < K2.Joints; k++)
                {
                    int q = parent[k];
                    if (q < 0 || j[k].State == Seen.None || j[q].State == Seen.None) continue;
                    bool thin = j[k].State == Seen.Inferred || j[q].State == Seen.Inferred, hand = Tip(k);
                    Vector2 c = At(ref p, ref j[k]);
                    if (k == (int)J.Head)
                    {
                        if (!(neck.Valid() && head.Valid() && (head - neck).Length() > radius)) continue;
                        c = head + Vector2.Normalize(neck - head) * radius;
                    }
                    Stroke(At(ref p, ref j[q]), c, w * (hand ? 0.32f : (thin ? 0.34f : 0.55f)) + edge, pass == 0 ? Vector3.Zero : (Low(k) ? down : up), pass == 0 ? 0.45f : (thin && !hand ? 0.72f : 1));
                }
                if (j[(int)J.Head].State != Seen.None) Stroke(head, head, radius + w * 0.3f + edge, pass == 0 ? Vector3.Zero : up, pass == 0 ? 0.45f : 1, w * 0.85f + edge * 2);
            }
            for (int k = 0; k < K2.Joints; k++)
                if (k != (int)J.Head && !Tip(k) && j[k].State == Seen.Tracked) { Vector2 c = At(ref p, ref j[k]); Stroke(c, c, w * 0.62f, white, 0.95f); }
            // 手势：张开 = 绿圈，握拳 = 红圈（与 SDK 示例一致）
            for (int s = 0; s < 2; s++)
            {
                Hand h = s == 0 ? b.HandLeft : b.HandRight; int k = s == 0 ? (int)J.HandLeft : (int)J.HandRight;
                if ((h == Hand.Open || h == Hand.Closed) && j[k].State != Seen.None) { Vector2 c = At(ref p, ref j[k]); Stroke(c, c, w * 3.4f, h == Hand.Open ? open : closed, 0.9f, w * 0.5f); }
            }
        }

        /// 三个火柴人并排，和 TouchDesigner 里看到的一样
        void Trio(Rect box, TrackedFrame f, Avatars a, RenderOptions o)
        {
            if (a == null) return;
            var p = new Proj { Kind = 2, Flip = o.Flip, Stage = new Stage(f.Floor), Focal = box.W / 2 / (float)Math.Tan(Stage.Width / 2 * Math.PI / 180), Mid = new Vector2(box.X + box.W / 2, box.Y + box.H / 2) };
            // 舞者被挡住不到半秒时姿势停住，不闪没（发给 TouchDesigner 的也是这样）。换了比例，或者 1:2 里换了舞者：不再控制的那个立刻退场
            int upper = a.Ratio == Ratio.OneToTwo ? a.Upper : 0;
            if (a.Ratio != heldRatio || upper != heldUpper) { heldRatio = a.Ratio; heldUpper = upper; holding[0] = holding[1] = false; }
            double now = f.Sensor.Time;
            for (int seat = 0; seat < 3; seat++)
            {
                Body b = seat < 2 ? a.Own[seat] : a.Shared;
                if (seat < 2)
                {
                    if (b != null) { Array.Copy(b.Joints, held[seat].Joints, K2.Joints); heldAt[seat] = now; holding[seat] = true; }
                    else if (holding[seat] && now >= heldAt[seat] && now - heldAt[seat] < 0.5) b = held[seat];
                }
                if (b == null || !(b[J.SpineShoulder].Position.Z > 0.3f)) continue;
                p.Shift = new Vector2(a.Shift[seat].X, a.Shift[seat].Y + Stage.Camera);
                Vector3 c = Place(ref p, b[J.SpineBase].Position); float r = Stage.Bone * p.Focal / Math.Max(0.5f, c.Z);
                // 脚下的影子
                Stroke(Project(ref p, new Vector3(c.X - 0.2f, 0, c.Z)), Project(ref p, new Vector3(c.X + 0.2f, 0, c.Z)), r * 1.1f, white, 0.07f);
                Figure(b, seat < 2 ? seat : a.Upper, seat < 2 ? seat : a.Lower, r, false, true, ref p);
            }
        }

        /// 三维视图：深度点云加上骨架，可以转着看
        void Cloud(Rect box, int sx, int sy, int sx1, int sy1, TrackedFrame f, Avatars a, CalibrationMaps maps, RenderOptions o, float thick)
        {
            float yaw = o.Orbit.Yaw, pitch = o.Orbit.Pitch;
            Vector3 fwd = new Vector3(Util.Sin(yaw) * Util.Cos(pitch), -Util.Sin(pitch), Util.Cos(yaw) * Util.Cos(pitch)), right = new Vector3(Util.Cos(yaw), 0, -Util.Sin(yaw));
            var p = new Proj { Kind = 3, Flip = o.Flip, Fwd = fwd, Right = right, Up = Vector3.Cross(fwd, right), Eye = o.Orbit.Target - fwd * o.Orbit.Distance, Focal = box.H * 1.05f, Mid = new Vector2(box.X + box.W / 2, box.Y + box.H / 2) };
            // 地面网格：帮助判断远近
            if (f.Floor != null && f.Floor.Value.Y > 0.5f)
            {
                Vector4 g = f.Floor.Value;
                for (int i = 0; i <= 8; i++)
                {
                    float u = i * 0.5f - 2, v = i * 0.5f + 0.8f;
                    Stroke(Project(ref p, Ground(g, u, 0.8f)), Project(ref p, Ground(g, u, 4.8f)), Math.Max(0.6f, thick * 0.12f), new Vector3(0.55f, 0.60f, 0.70f), 0.35f);
                    Stroke(Project(ref p, Ground(g, -2, v)), Project(ref p, Ground(g, 2, v)), Math.Max(0.6f, thick * 0.12f), new Vector3(0.55f, 0.60f, 0.70f), 0.35f);
                }
            }
            if (zbuf == null)
            {
                zbuf = new float[W * H]; points = new byte[K2.DepthCount * 20]; bins = new int[Bands * Bands + 1]; list = new int[K2.DepthCount * 5 / 4];
                res.Zbuf = Pin(zbuf); res.Points = Pin(points); res.Bins = Pin(bins); listPin = GCHandle.Alloc(list, GCHandleType.Pinned); res.List = listPin.AddrOfPinnedObject(); res.Count = K2.DepthCount;
            }
            Calibration c = maps.Cal; cloudMaps = maps;
            view = new CloudView { Right = p.Right, Up = p.Up, Fwd = p.Fwd, Eye = p.Eye, Focal = p.Focal, MX = p.Mid.X, MY = p.Mid.Y, Size = p.Focal / c.Fx * 1.25f, Flip = o.Flip ? 1 : 0,
                                   CFx = c.CFx, CCx = c.CCx, Shift = c.ShiftM, Colored = 1 };
            Add(new Op { Kind = Kind.Cloud, X0 = sx, Y0 = sy, X1 = sx1, Y1 = sy1 });
            List<Body> people = f.Bodies;
            for (int i = 0; i < people.Count; i++)
                if (people[i][J.SpineShoulder].Position.Z > 0.3f) { int k = ColorOf(people, i); Figure(people[i], k, k, thick, false, false, ref p); }
            // 三维视图画的共同 avatar 就是发给 TouchDesigner 的那一份
            if (a != null && a.Shared != null) Figure(a.Shared, a.Upper, a.Lower, thick, false, false, ref p);
        }
        static Vector3 Ground(Vector4 g, float x, float z) => new Vector3(x, -(g.W + g.X * x + g.Z * z) / g.Y, z);

        /// 小画面的标题：文字放在半透明深色圆角底上，直通 alpha
        Pill Title(string s)
        {
            Pill p;
            if (labels.TryGetValue(s, out p) || Label == null) return p;
            LabelImage t = Label(s);
            if (t != null && t.W > 0 && t.H > 0)
            {
                int w = t.W + 20, h = Math.Max(32, t.H + 10), ox = 10, oy = (h - t.H) / 2;
                p = new Pill { W = w, H = h, Pixels = new byte[w * h * 4] };
                for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)
                {
                    int tx = x - ox, ty = y - oy, i = (y * w + x) * 4;
                    float a = tx >= 0 && ty >= 0 && tx < t.W && ty < t.H ? t.Pixels[(ty * t.W + tx) * 4 + 3] / 255f : 0;
                    float dx = Math.Max(0, Math.Max(7 - x, x - (w - 8))), dy = Math.Max(0, Math.Max(7 - y, y - (h - 8)));
                    float bg = Util.Clamp(7.5f - (float)Math.Sqrt(dx * dx + dy * dy), 0, 1) * 0.55f, o = a + bg * (1 - a);
                    byte v = o > 0 ? (byte)Util.Clamp(a / o * 255, 0, 255) : (byte)0;
                    p.Pixels[i] = p.Pixels[i + 1] = p.Pixels[i + 2] = v; p.Pixels[i + 3] = (byte)(o * 255);
                }
                p.Pin = GCHandle.Alloc(p.Pixels, GCHandleType.Pinned);
            }
            labels[s] = p;
            return p;
        }
    }
}
