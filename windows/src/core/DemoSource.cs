using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace KinectMoCap
{
    /// 两个虚拟舞者。没有 Kinect 也能试，教程里也用它示范。
    /// Mac 版 SynthSource 的移植：动作逐个关节相同；画面由原生库（Demo.cpp）直接求光线与身体的交点画出；
    /// 骨架像微软 SDK 给的那样，在真实关节上加一点缓慢变化的误差。
    sealed class DemoSource : ISource
    {
        [DllImport(Core.Dll)] static extern int dm_scene_size();
        [DllImport(Core.Dll)] static extern void dm_scene(byte[] scene, float[] cam, float[] prims, int count, float[] bound, int people, float[] colors, float floorY, float wallZ, float seed);
        [DllImport(Core.Dll)] static extern void dm_room(byte[] scene, int y0, int y1, byte[] bgra);
        [DllImport(Core.Dll)] static extern void dm_room_depth(byte[] scene, float[] z);
        [DllImport(Core.Dll)] static extern void dm_body(byte[] scene, int j0, int j1, byte[] half);
        [DllImport(Core.Dll)] static extern void dm_color(byte[] scene, int y0, int y1, byte[] room, byte[] half, byte[] bgra);
        [DllImport(Core.Dll)] static extern void dm_depth(byte[] scene, int y0, int y1, float[] roomZ, ushort[] depth, ushort[] ir, byte[] index);

        /// 地面的高度（相机空间 y，米）
        public const float FloorY = -0.95f;
        /// 微软 SDK 给人的编号从这里开始
        public const ulong FirstId = 72057594037927937;
        const float WallZ = 4.4f, Exposure = 16, Gain = 1.5f, Gamma = 2.2f;         // 后墙；明亮房间里彩色相机的曝光（毫秒）、增益、伽马

        struct Look
        {
            public float Height, Shoulder, Hip, Girth; public bool LongHair, LongTop, LongSleeve;
            public float[] Colors;                                 // 皮肤 上衣 裤子 鞋 头发 五官，各 RGB
        }
        static readonly Look[] looks =
        {
            new Look { Height = 1.80f, Shoulder = 0.205f, Hip = 0.095f, Girth = 1.06f, LongTop = true, LongSleeve = true,
                Colors = new[] { 0.80f, 0.60f, 0.48f, 0.62f, 0.16f, 0.15f, 0.16f, 0.19f, 0.27f, 0.86f, 0.86f, 0.84f, 0.09f, 0.07f, 0.06f, 0.25f, 0.12f, 0.10f } },
            new Look { Height = 1.64f, Shoulder = 0.172f, Hip = 0.098f, Girth = 0.90f, LongHair = true,
                Colors = new[] { 0.90f, 0.71f, 0.60f, 0.90f, 0.89f, 0.84f, 0.42f, 0.45f, 0.33f, 0.18f, 0.15f, 0.14f, 0.24f, 0.14f, 0.09f, 0.55f, 0.20f, 0.18f } },
        };

        readonly Calibration cal = Calibration.Standard;
        readonly object gate = new object(), drawing = new object();
        Run run; Thread last;                                      // 正在跑的那一轮；最近启动的线程
        int next;                                                  // 下一帧的编号，只在播放线程上改
        // 画图用的缓冲，反复使用
        byte[] scene, room, half; float[] roomZ, cam;
        readonly float[] prims = new float[160 * 16], bound = new float[8], colors = new float[48];
        int count;

        sealed class Run { public readonly ManualResetEventSlim Halt = new ManualResetEventSlim(); public Thread Thread; }

        public DemoSource() { }
        public Calibration Calibration => cal;
        public string Title => "演示模式（虚拟人物）";
        public Action<Frame> OnFrame { get; set; }
        public Action<SourceStatus> OnStatus { get; set; }
        public IRawSink Sink { get; set; }
        /// 现在要不要显示彩色照片。用不到、也没有在录制时，每 6 张才画一张（认衣服颜色够用了），慢的电脑上演示能快一倍
        public Func<bool> NeedsColor = () => true;

        /// 每秒 30 帧。停止后可以再启动，动作接着上次的往下走
        public void Start()
        {
            lock (gate)
            {
                if (run != null) return;
                var r = new Run(); Thread before = last;
                r.Thread = new Thread(() => Loop(r, before)) { IsBackground = true, Name = "demo" };
                run = r; last = r.Thread; r.Thread.Start();
            }
        }

        /// 返回时播放线程已经结束，不会再有回调
        public void Stop()
        {
            Run r; Thread t;
            lock (gate) { r = run; run = null; t = last; }
            if (r != null) r.Halt.Set();
            if (t != null && t != Thread.CurrentThread) t.Join();
        }

        void Loop(Run r, Thread before)
        {
            if (before != null) before.Join();                     // 上一轮还没完全停下时，不能同时画
            double origin = Clock.Now - next / 30.0; bool told = false;
            while (!r.Halt.IsSet)
            {
                double wait = origin + next / 30.0 - Clock.Now;
                if (wait > 0) { if (r.Halt.Wait(TimeSpan.FromSeconds(wait))) break; }
                else if (wait < -1 / 30.0) next = (int)((Clock.Now - origin) * 30);    // 落后一帧以上：跳过来不及的，不追赶
                Frame f = null;
                try
                {
                    int n = next++; f = Make(n, 0, Sink != null || NeedsColor() || n % 6 == 0);
                    if (!told) { told = true; Tell(new SourceStatus(SourceState.Running)); }
                    var sink = Sink;
                    if (sink != null && f.Color != null)                 // 没有彩色的这一张是开始录制以前画的，从下一张录起
                    {
                        var m = new RawMeta { Ticks = f.ColorTicks, Sequence = (uint)f.Index, Time = f.Time, Exposure = f.Exposure, Gain = f.Gain, Gamma = f.Gamma };
                        sink.Color(f.Color, m);
                        m.Ticks = f.DepthTicks;
                        sink.Depth(f.Depth, f.Infrared, f.BodyIndex, SdkBodies.Line(f.DepthTicks, f.DepthTicks, f.Floor, f.Bodies), m);
                    }
                    var take = OnFrame; Frame given = f; f = null;
                    if (take != null) take(given); else given.Dispose();
                }
                catch (Exception e)
                {
                    if (f != null) f.Dispose();
                    Tell(new SourceStatus(SourceState.Failed, "演示画面出错了：" + e.Message));
                    lock (gate) if (run == r) run = null;
                    return;
                }
            }
        }

        void Tell(SourceStatus s) { var tell = OnStatus; if (tell != null) tell(s); }

        /// 第 n 帧（时刻 n/30 秒）。threads：用几个线程画，0 = 能用多少用多少。播放线程以外调用时（测试、教程截图）不要同时 Start
        public Frame Make(int n, int threads = 0, bool color = true)
        {
            float t = n / 30f;
            var joints = new[] { Pose(0, t), Pose(1, t) };
            var f = new Frame
            {
                Index = n, Exposure = Exposure, Gain = Gain, Gamma = Gamma, Floor = new Vector4(0, 1, 0, -FloorY),
                Depth = new ushort[K2.DepthCount], Infrared = new ushort[K2.DepthCount], BodyIndex = new byte[K2.DepthCount],
            };
            // 设备时钟从一分钟开始走；彩色的时间戳记在曝光结束，比画面的瞬间晚半个曝光
            f.DepthTicks = (uint)(480000 + (long)n * 800 / 3); f.ColorTicks = f.DepthTicks + (uint)(Exposure * 4);
            lock (drawing)
            {
                Prepare(joints, t);
                var po = new ParallelOptions { MaxDegreeOfParallelism = threads > 0 ? threads : -1 };
                Parallel.For(color ? 0 : 36, 36 + 8, po, k =>
                {
                    if (k < 36) dm_body(scene, k * 15, k * 15 + 15, half);
                    else dm_depth(scene, (k - 36) * 53, (k - 35) * 53, roomZ, f.Depth, f.Infrared, f.BodyIndex);
                });
                if (color) f.Color = ColorImage.Rent();
                if (color) Parallel.For(0, 18, po, k => dm_color(scene, k * 60, k * 60 + 60, room, half, f.Color.Pixels));
            }
            for (int k = 0; k < 2; k++) f.Bodies.Add(Sdk(k, joints[k], t, f.Depth));
            f.Time = Clock.Now;
            return f;
        }

        void Prepare(Vector3[][] joints, float t)
        {
            if (scene == null)
            {
                scene = new byte[dm_scene_size()]; half = new byte[960 * 540 * 4]; roomZ = new float[K2.DepthCount]; room = new byte[K2.ColorW * K2.ColorH * 4];
                cam = new[] { cal.CFx, cal.CFy, cal.CCx, cal.CCy, -cal.ShiftM * 0.001f, cal.Fx, cal.Fy, cal.Cx, cal.Cy };
                for (int k = 0; k < 2; k++) Array.Copy(looks[k].Colors, 0, colors, k * 24, 18);
                dm_scene(scene, cam, prims, 0, bound, 0, colors, FloorY, WallZ, 0);
                dm_room_depth(scene, roomZ);
                Parallel.For(0, 27, k => dm_room(scene, k * 40, k * 40 + 40, room));
            }
            count = 0;
            for (int k = 0; k < 2; k++)
            {
                int first = count; Primitives(k, joints[k]);
                // 包围球（地面影子的位置），同 Mac 版
                Vector3 lo = joints[k][0], hi = lo;
                for (int i = first; i < count; i++)
                {
                    var a = new Vector3(prims[i * 16], prims[i * 16 + 1], prims[i * 16 + 2]); var b = new Vector3(prims[i * 16 + 4], prims[i * 16 + 5], prims[i * 16 + 6]);
                    lo = Vector3.Min(lo, Vector3.Min(a, b)); hi = Vector3.Max(hi, Vector3.Max(a, b));
                }
                Vector3 c = (lo + hi) * 0.5f; bound[k * 4] = c.X; bound[k * 4 + 1] = c.Y; bound[k * 4 + 2] = c.Z; bound[k * 4 + 3] = (hi - lo).Length() * 0.5f + 0.14f;
            }
            dm_scene(scene, cam, prims, count, bound, 2, colors, FloorY, WallZ, t % 97f);
        }

        // ───────────── 动作（与 Mac 版 SynthRenderer.pose 逐句对应） ─────────────

        static Vector3 V(float x, float y, float z) => new Vector3(x, y, z);
        static Vector3 Mix(Vector3 a, Vector3 b, float t) => a + (b - a) * t;
        static float Sin(float x) => (float)Math.Sin(x);
        static float Cos(float x) => (float)Math.Cos(x);

        /// 人物 person（0 或 1）在 t 秒时的 25 个关节，相机空间米。画面是镜像的，所以人物的左侧在画面左边
        public static Vector3[] Pose(int person, float t)
        {
            int who = person % 2; Look L = looks[person]; float s = L.Height / 1.75f;
            float ph = t + person * 1.7f;
            float x = who == 0 ? -0.62f : 0.66f, z = who == 0 ? 2.75f : 2.95f;
            x += 0.07f * Sin(ph * 0.5f); z += 0.10f * Sin(ph * 0.37f);
            float yaw = 0.32f * Sin(ph * 0.43f) + (who == 0 ? 0.12f : -0.10f);
            Vector3 right = V(Cos(yaw), 0, Sin(yaw)), up = V(0, 1, 0), front = V(Sin(yaw), 0, -Cos(yaw));
            float step = who == 1 ? 0.5f + 0.5f * Sin(ph * 0.9f) : 0.3f + 0.3f * Sin(ph * 0.7f);
            float squat = 0.05f * s * (0.5f + 0.5f * Sin(ph * 0.8f));
            float thigh = 0.43f * s, shin = 0.42f * s, ankleH = 0.085f * s;
            float lean = 0.10f * Sin(ph * 0.55f), bend = 0.05f + 0.05f * Sin(ph * 0.4f);

            var j = new Vector3[K2.Joints];
            float hipY = FloorY + ankleH + thigh + shin - squat;
            Vector3 b = V(x, hipY, z), sp = Vector3.Normalize(up + right * lean + front * bend);
            j[(int)J.SpineBase] = b + up * (0.03f * s);
            j[(int)J.SpineMid] = b + sp * (0.27f * s);
            j[(int)J.SpineShoulder] = b + sp * (0.50f * s);
            j[(int)J.Neck] = b + sp * ((0.50f + 0.07f) * s);
            Vector3 headTilt = Vector3.Normalize(sp + right * (0.08f * Sin(ph * 0.9f)));
            j[(int)J.Head] = j[(int)J.Neck] + headTilt * (0.155f * s);
            for (int side = 0; side < 2; side++)
            {
                float sg = side == 0 ? -1 : 1;
                Vector3 sh = b + sp * ((0.50f - 0.025f) * s) + right * (sg * L.Shoulder);
                // 手臂：A 挥手 / 叉腰，B 自然摆动 / 抬手
                Vector3 upper = V(sg * 0.18f, -1, 0), fore = V(sg * 0.10f, -1, 0.25f);
                float a = who == 0 ? Sin(ph * 0.6f) : Sin(ph * 0.5f + 1);
                if ((side == 0) == (who == 0))
                {
                    float k = Util.Smooth01(-0.2f, 0.7f, a);
                    upper = Mix(upper, V(sg * 0.95f, 0.10f, 0.1f), k);
                    fore = Mix(fore, V(sg * (0.25f + 0.35f * Sin(t * 3.1f)), 1, 0.15f), k);
                }
                else { upper.Z = 0.22f * Sin(ph * 1.1f); fore.Z = 0.35f + 0.25f * Sin(ph * 1.1f); }
                Vector3 W(Vector3 v) => Vector3.Normalize(right * v.X + sp * v.Y + front * v.Z);
                Vector3 el = sh + W(upper) * (0.29f * s), wr = el + W(fore) * (0.255f * s);
                Vector3 hd = wr + W(fore) * (0.075f * s), tip = hd + W(fore) * (0.085f * s);
                Vector3 th = wr + W(fore) * (0.06f * s) + Vector3.Normalize(right * -sg + front * 0.4f) * (0.045f * s);
                Vector3 hp = b + right * (sg * L.Hip * s);
                // 腿：重心转移与小踏步，两骨 IK 保证脚贴地
                float lift = Math.Max(0, Sin(ph * 1.3f + side * (float)Math.PI)) * step * 0.10f;
                Vector3 foot = V(x, FloorY + ankleH + lift, z) + right * (sg * (0.115f * s + 0.03f)) + front * (lift * 0.9f);
                Vector3 v0 = foot - hp, dir = Vector3.Normalize(v0); float d = Math.Min(v0.Length(), thigh + shin - 0.002f);
                float c = (thigh * thigh + d * d - shin * shin) / (2 * thigh * d);
                Vector3 o = front + right * (sg * 0.12f), kneeOut = Vector3.Normalize(o - dir * Vector3.Dot(o, dir));
                Vector3 kn = hp + dir * (thigh * c) + kneeOut * (thigh * (float)Math.Sqrt(Math.Max(0, 1 - c * c)));
                Vector3 an = hp + dir * d;
                Vector3 ft = an + Vector3.Normalize(front + right * (sg * 0.22f)) * (0.13f * s) - up * (0.055f * s);
                J[] ks = side == 0 ? new[] { J.ShoulderLeft, J.ElbowLeft, J.WristLeft, J.HandLeft, J.HandTipLeft, J.ThumbLeft, J.HipLeft, J.KneeLeft, J.AnkleLeft, J.FootLeft }
                                   : new[] { J.ShoulderRight, J.ElbowRight, J.WristRight, J.HandRight, J.HandTipRight, J.ThumbRight, J.HipRight, J.KneeRight, J.AnkleRight, J.FootRight };
                Vector3[] vs = { sh, el, wr, hd, tip, th, hp, kn, an, ft };
                for (int i = 0; i < ks.Length; i++) j[(int)ks[i]] = vs[i];
            }
            return j;
        }

        // ───────────── 身体的图元（与 Mac 版 SynthRenderer.primitives 逐句对应） ─────────────

        void Primitives(int who, Vector3[] j)
        {
            Look L = looks[who]; float s = L.Height / 1.75f, q = L.Girth;
            Vector3 G(J k) => j[(int)k];
            Vector3 right = Vector3.Normalize(G(J.ShoulderRight) - G(J.ShoulderLeft)), sp = Vector3.Normalize(G(J.Neck) - G(J.SpineBase));
            Vector3 fr = Vector3.Normalize(Vector3.Cross(sp, right));
            // 材质：0 皮肤 1 上衣 2 裤子 3 鞋 4 头发 5 五官；组：同组之间平滑连接
            void Add(Vector3 a, float ra, Vector3 b, float rb, int mat, int grp, float flat = 1)
            {
                if (count * 16 >= prims.Length) return;
                float[] p = prims; int i = count++ * 16;
                p[i] = a.X; p[i + 1] = a.Y; p[i + 2] = a.Z; p[i + 3] = ra * s; p[i + 4] = b.X; p[i + 5] = b.Y; p[i + 6] = b.Z; p[i + 7] = rb * s;
                p[i + 8] = fr.X; p[i + 9] = fr.Y; p[i + 10] = fr.Z; p[i + 11] = flat; p[i + 12] = mat; p[i + 13] = who; p[i + 14] = grp; p[i + 15] = 0;
            }
            Vector3 sb = G(J.SpineBase), sm = G(J.SpineMid), ss = G(J.SpineShoulder), nk = G(J.Neck), hd = G(J.Head);
            // 躯干（上衣，组 1）
            Add(ss - sp * (0.05f * s), 0.150f * q, sm, 0.135f * q, 1, 1, 1.45f);
            Add(sm, 0.135f * q, sb + sp * 0.03f, 0.140f * q, 1, 1, 1.42f);
            Add(G(J.ShoulderLeft) + right * 0.03f, 0.062f * q, G(J.ShoulderRight) - right * 0.03f, 0.062f * q, 1, 1);
            // 平下摆：比胯宽一圈
            float hemY = L.LongTop ? -0.075f : 0.035f;
            Add(G(J.HipLeft) + right * 0.012f + sp * (hemY * s), 0.132f * q, G(J.HipRight) - right * 0.012f + sp * (hemY * s), 0.132f * q, 1, 1, 1.0f);
            Add(sb + sp * (0.12f * s), 0.140f * q, sb + sp * (hemY * s), 0.150f * q, 1, 1, 1.35f);
            // 骨盆与腿（裤子，组 2）
            Add(G(J.HipLeft) + right * 0.02f, 0.098f * q, G(J.HipRight) - right * 0.02f, 0.098f * q, 2, 2, 1.12f);
            for (int side = 0; side < 2; side++)
            {
                bool l = side == 0;
                Vector3 hp = G(l ? J.HipLeft : J.HipRight), kn = G(l ? J.KneeLeft : J.KneeRight), an = G(l ? J.AnkleLeft : J.AnkleRight), ft = G(l ? J.FootLeft : J.FootRight);
                Add(hp, 0.088f * q, kn, 0.060f * q, 2, 2); Add(kn, 0.061f * q, an + (kn - an) * 0.06f, 0.046f * q, 2, 2);
                Add(an - Vector3.Normalize(ft - an) * 0.03f, 0.043f, ft, 0.036f, 3, 3);
                Vector3 sh = G(l ? J.ShoulderLeft : J.ShoulderRight), el = G(l ? J.ElbowLeft : J.ElbowRight), wr = G(l ? J.WristLeft : J.WristRight);
                Vector3 ha = G(l ? J.HandLeft : J.HandRight), tip = G(l ? J.HandTipLeft : J.HandTipRight), th = G(l ? J.ThumbLeft : J.ThumbRight);
                if (L.LongSleeve) { Add(sh, 0.058f * q, el, 0.047f * q, 1, 1); Add(el, 0.047f * q, wr + (el - wr) * 0.08f, 0.036f * q, 1, 1); }
                else
                {
                    Add(sh, 0.060f * q, Mix(sh, el, 0.55f), 0.058f * q, 1, 1);
                    Add(sh, 0.046f * q, el, 0.039f * q, 0, 0); Add(el, 0.039f * q, wr, 0.028f * q, 0, 0);
                }
                Add(wr, 0.027f, ha, 0.036f, 0, 0); Add(ha, 0.034f, tip, 0.017f, 0, 0); Add(wr + (ha - wr) * 0.4f, 0.016f, th, 0.012f, 0, 0);
            }
            // 颈和头（皮肤，组 0）
            Add(nk - sp * (0.05f * s), 0.056f, hd - sp * (0.05f * s), 0.052f, 0, 0);
            Add(hd - sp * (0.030f * s) + fr * 0.012f, 0.066f, hd + sp * (0.040f * s), 0.082f, 0, 0);
            Add(hd - sp * (0.075f * s) + fr * 0.028f, 0.040f, hd - sp * (0.03f * s) + fr * 0.02f, 0.060f, 0, 0);
            Add(hd + fr * 0.085f - sp * 0.012f, 0.011f, hd + fr * 0.094f - sp * 0.028f, 0.013f, 0, 0);                    // 鼻
            for (float e = -1; e <= 1; e += 2)
            {
                Add(hd + fr * 0.078f + right * (e * 0.031f) + sp * 0.012f, 0.010f, hd + fr * 0.078f + right * (e * 0.034f) + sp * 0.012f, 0.010f, 4, 3);   // 眼
                Add(hd + fr * 0.080f + right * (e * 0.022f) + sp * 0.034f, 0.005f, hd + fr * 0.076f + right * (e * 0.044f) + sp * 0.034f, 0.004f, 4, 3);   // 眉
                Add(hd + right * (e * 0.083f) - sp * 0.004f, 0.014f, hd + right * (e * 0.083f) + sp * 0.016f, 0.016f, 0, 0);                             // 耳
            }
            Add(hd + fr * 0.076f - right * 0.018f - sp * 0.055f, 0.006f, hd + fr * 0.076f + right * 0.018f - sp * 0.055f, 0.006f, 5, 3);                   // 嘴
            Add(hd + sp * (0.050f * s) - fr * 0.022f, 0.088f, hd + sp * (0.052f * s) + fr * 0.018f, 0.078f, 4, 3);
            Add(hd + sp * 0.01f - fr * 0.045f, 0.074f, hd - sp * (0.05f * s) - fr * 0.045f, L.LongHair ? 0.072f : 0.045f, 4, 3);
            if (L.LongHair)
            {
                for (float e = -1; e <= 1; e += 2) Add(hd + right * (e * 0.062f) + sp * 0.03f - fr * 0.02f, 0.042f, hd + right * (e * 0.085f) - sp * (0.21f * s) - fr * 0.02f, 0.030f, 4, 3);
                Add(hd - fr * 0.05f, 0.075f, hd - sp * (0.24f * s) - fr * 0.055f, 0.060f, 4, 3);
            }
        }

        // ───────────── 微软 SDK 式的骨架 ─────────────

        static float Hash(int a, int b) { unchecked { uint h = (uint)(a * 73856093) ^ (uint)(b * 19349663); h ^= h >> 13; h *= 0x5bd1e995; h ^= h >> 15; return (h & 0xffffff) / 16777216f; } }

        /// 真实关节加上 SDK 那样的误差：每个关节每个方向两条慢正弦，合起来约 8 毫米。手被身体挡住时标为推测
        RawBody Sdk(int person, Vector3[] j, float t, ushort[] depth)
        {
            var b = new RawBody { Id = FirstId + (ulong)person, Seat = person, HandLeftConfidence = 1, HandRightConfidence = 1 };
            float E(int key) => 0.0046f * (Sin(t * (0.7f + 0.9f * Hash(key, 1)) + 6.283f * Hash(key, 2)) + Sin(t * (1.9f + 1.3f * Hash(key, 3)) + 6.283f * Hash(key, 4)));
            for (int k = 0; k < K2.Joints; k++)
            {
                int key = (person * 25 + k) * 3;
                b.Position[k] = j[k] + new Vector3(E(key), E(key + 1), E(key + 2));
                b.State[k] = Seen.Tracked;
            }
            foreach (J k in new[] { J.WristLeft, J.HandLeft, J.HandTipLeft, J.ThumbLeft, J.WristRight, J.HandRight, J.HandTipRight, J.ThumbRight })
                if (Hidden(j[(int)k], depth)) b.State[(int)k] = Seen.Inferred;
            // 手时张时握
            b.HandLeft = Sin(t * 0.45f + person * 2.3f) > 0.55f ? Hand.Closed : Hand.Open;
            b.HandRight = Sin(t * 0.38f + person * 2.3f + 1.1f) > 0.55f ? Hand.Closed : Hand.Open;
            if (b.State[(int)J.HandLeft] != Seen.Tracked) { b.HandLeft = Hand.Unknown; b.HandLeftConfidence = 0; }
            if (b.State[(int)J.HandRight] != Seen.Tracked) { b.HandRight = Hand.Unknown; b.HandRightConfidence = 0; }
            // 身体倾斜：脊柱方向在人的右方和前方上的分量
            Vector3 right = j[(int)J.ShoulderRight] - j[(int)J.ShoulderLeft]; right.Y = 0; right = Vector3.Normalize(right);
            Vector3 front = Vector3.Cross(Vector3.UnitY, right), sp = Vector3.Normalize(j[(int)J.SpineShoulder] - j[(int)J.SpineBase]);
            b.Lean = new Vector2(Vector3.Dot(sp, right), Vector3.Dot(sp, front));
            Orient(b, j, right, front);
            return b;
        }

        /// 从深度相机看过去，这个关节前面 8 厘米以外还有东西（手的半径只有 3 厘米多）
        bool Hidden(Vector3 p, ushort[] depth)
        {
            if (p.Z < 0.1f) return false;
            int x = (int)Math.Round(cal.Fx * p.X / p.Z + cal.Cx), y = (int)Math.Round(cal.Cy - cal.Fy * p.Y / p.Z);
            if (x < 0 || y < 0 || x >= K2.DepthW || y >= K2.DepthH) return false;
            int d = depth[y * K2.DepthW + x];
            return d > 0 && d < p.Z * 1000 - 80;
        }

        /// 骨骼朝向，同 SDK 的约定：Y 轴从父关节指向本关节；Z 轴躯干、手臂朝前，小腿大腿朝外；末端关节没有朝向（全 0）
        static void Orient(RawBody b, Vector3[] j, Vector3 right, Vector3 front)
        {
            for (int k = 0; k < K2.Joints; k++)
            {
                var jk = (J)k;
                if (jk == J.Head || jk == J.FootLeft || jk == J.FootRight || jk >= J.HandTipLeft) { b.Orientation[k] = new Quaternion(0, 0, 0, 0); continue; }
                int p = Skeleton.Parent[k];
                Vector3 y = Vector3.Normalize(p < 0 ? j[(int)J.SpineMid] - j[k] : j[k] - j[p]);
                Vector3 r = jk == J.KneeLeft || jk == J.AnkleLeft ? -right : jk == J.KneeRight || jk == J.AnkleRight ? right : front;
                Vector3 z = r - y * Vector3.Dot(r, y);
                if (z.LengthSquared() < 1e-6f) { r = Vector3.UnitY; z = r - y * Vector3.Dot(r, y); }
                z = Vector3.Normalize(z); Vector3 x = Vector3.Cross(y, z);
                var m = new Matrix4x4(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, 0, 0, 0, 1);
                b.Orientation[k] = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(m));
            }
        }
    }
}
