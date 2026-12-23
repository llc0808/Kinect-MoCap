using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace KinectMoCap
{
    /// 骨架求解器和人体编号图的清理：app/Core 里的 C++，Mac 和 Windows 用的是同一份
    static unsafe class Solver
    {
        [StructLayout(LayoutKind.Sequential)] public struct Ray { public Vector3 Origin, Dir; public float Sigma, Z; }
        [StructLayout(LayoutKind.Sequential)] public struct Scene { public ushort* Depth; public float* Rays; public byte* Index; public int Body; public Vector4 Floor; public float Face, Lag; }
        [StructLayout(LayoutKind.Sequential)]
        public struct Result
        {
            public fixed float Position[75], Velocity[75], Sigma[25]; public fixed byte State[25];
            public fixed float Length[12], Girth[6]; public float Surface; public int Points, Flipped;
        }
        [StructLayout(LayoutKind.Sequential)] public struct Person { public int Seat; public float Expect; public int Whole, Vague; public float* Near; }
        [DllImport(Core.Dll)] public static extern IntPtr sf_create();
        [DllImport(Core.Dll)] public static extern void sf_destroy(IntPtr b);
        [DllImport(Core.Dll)] public static extern void sf_reset(IntPtr b);
        [DllImport(Core.Dll)] public static extern int sf_solve(IntPtr b, Scene* scene, Ray* rays, double time, Result* result);
        [DllImport(Core.Dll)] public static extern IntPtr sm_create();
        [DllImport(Core.Dll)] public static extern void sm_reset(IntPtr m);
        [DllImport(Core.Dll)] public static extern void sm_forget(IntPtr m);
        [DllImport(Core.Dll)] public static extern int sm_floor(IntPtr m, ushort* depth, float* ray, byte* index, float* floor);
        [DllImport(Core.Dll)] public static extern void sm_clean(IntPtr m, ushort* depth, float* ray, float* floor, byte* index, Person* people, int n);
    }

    /// 微软的骨架 + 我们自己的求解器。微软的关节只当作“关节大概在这个方向”的线索，再用深度画面里的身体表面、
    /// 固定的骨长和上一刻的动作算出最后的骨架。人物一、人物二的分配和 Mac 版相同。
    sealed unsafe class Tracker
    {
        /// 微软每个关节的横向误差（米），0 = 不用。用真人录制里标注过的关节调出来的：
        /// 没参与调整的 30 张画面上，误差中位 3.2 厘米，微软原来的是 3.8 厘米。
        static readonly float[] blur = {
            0.045f, 0, 0, 0.028f,                       // 骨盆 脊柱 颈 头
            0.0544f, 0.048f, 0.0572f, 0, 0.0544f, 0.048f, 0.0572f, 0,                    // 肩 肘 腕 手，左右
            0.045f, 0.034f, 0.066f, 0, 0.045f, 0.034f, 0.066f, 0,                        // 髋 膝 踝 脚，左右
            0.045f, 0.045f, 0, 0.045f, 0 };             // 肩中点 指尖 拇指
        const float Guess = 1.5f;                       // 微软自己标成“推断”的关节，误差放大这么多

        /// 拇指单独处理。微软给的拇指抖得厉害，偶尔会跳到半米以外。
        /// 它长在手上：小臂转到哪里，先跟到哪里；再慢慢靠向微软给的位置，那个位置不可信时靠向平常的位置（由真人录制里看清楚的 929 次定出来）。
        /// 相对小臂每秒最多动 1.2 米，所以不会突然跳出去。和 Mac 版的做法相同
        struct Thumb
        {
            Vector3 at, arm;                 // 上一刻：拇指相对手腕的位置，小臂的方向
            /// seen：微软给的拇指，相对手腕（米）；forearm：肘到腕；inward：从这只手指向身体另一侧的方向；front：身体正前方。sure：这一次给的能不能信
            public Vector3 Follow(Vector3 seen, Vector3 forearm, Vector3 inward, Vector3 front, float dt, out bool sure)
            {
                float n = forearm.Length(), l = Util.Clamp(n, 0.12f, 0.35f); bool first = arm == Vector3.Zero; Vector3 dir = n > 1e-3f ? forearm / n : first ? new Vector3(0, -1, 0) : arm;
                // 平常在小臂旁边，朝身体内侧、略微向前。手臂向两侧平举时，内侧和小臂在一条线上，就靠“向前”
                Vector3 side = inward + front * 0.5f; side -= dir * Vector3.Dot(side, dir);
                Vector3 usual = forearm * 0.54f + side * (0.22f * l / Math.Max(side.Length(), 0.2f));
                sure = seen.Length() < 0.85f * l;
                if (first || Vector3.Dot(arm, dir) <= -0.99f) at = usual; else at = Turn(arm, dir, at);      // 一下子掉了个头，就不知道该往哪边转，直接回到平常的位置
                Vector3 step = ((sure ? seen : usual) - at) * (1 - (float)Math.Exp(-dt / (sure ? 0.06f : 0.25f)));
                step *= Math.Min(1, 1.2f * dt / Math.Max(step.Length(), 1e-6f));
                at += step; at *= Math.Min(1, 0.72f * l / Math.Max(at.Length(), 1e-6f)); arm = dir;
                return at;
            }
            /// 把 x 跟着小臂从方向 a 转到方向 b。a 和 b 不能正好相反
            static Vector3 Turn(Vector3 a, Vector3 b, Vector3 x)
            {
                Vector3 k = Vector3.Cross(a, b); float c = Vector3.Dot(a, b);
                return x * c + Vector3.Cross(k, x) + k * (Vector3.Dot(k, x) / (1 + c));
            }
        }
        sealed class Track
        {
            public ulong Sdk; public int Id, Seat, Hits, Solid;           // Hits：见过几帧；Solid：有几帧在深度画面里确实有一具身体
            public double LastSeen, FitAt = -10; public IntPtr Fitter = Solver.sf_create();
            public RawBody Raw; public Body Body; public float[] Look; public Solver.Result Fit;
            public readonly Thumb[] Thumbs = new Thumb[2];
            public bool Known => Hits >= 3 && Solid >= 3;
            ~Track() { Solver.sf_destroy(Fitter); }
        }
        struct Slot { public int Track; public float[] Look; public double LastSeen; }

        readonly List<Track> tracks = new List<Track>(); readonly Slot[] slots = new Slot[2];
        readonly IntPtr scene = Solver.sm_create();     // 背景和地面，由深度画面学出来。整个程序只有一份，不释放
        int nextId = 1, frameNo; Vector4? floor, seen; double solver, lastTime; uint lastTicks;
        bool settled; double arrived, crossed, stillSince; Vector3[] still;      // 一号、二号的左右次序定下来了没有

        public Tracker() { ResetSlots(); }
        /// 重新选人
        public void ResetSlots()
        {
            tracks.Clear(); for (int i = 0; i < 2; i++) slots[i] = new Slot { Track = -1, LastSeen = -100 };
            settled = false; crossed = 0; still = null; Solver.sm_forget(scene);
        }
        /// 换了数据来源：人和地面都重新认
        public void ResetSource() { ResetSlots(); floor = seen = null; Solver.sm_reset(scene); solver = lastTime = 0; lastTicks = 0; frameNo = 0; }

        // ───────────── 一帧 ─────────────

        public TrackedFrame Process(Frame s, CalibrationMaps maps)
        {
            double t0 = Clock.Now, now = s.Time; var o = new TrackedFrame(s); frameNo++;
            // 设备时钟最稳；重新连接、回放跳转时它会乱跳，那时改用电脑时钟
            double device = unchecked((int)(s.DepthTicks - lastTicks)) * 0.000125, host = Math.Min(Math.Max(now - lastTime, 1.0 / 120), 1);
            solver += device > 0 && device < 1 ? device : host; lastTicks = s.DepthTicks; lastTime = now;

            foreach (RawBody r in s.Bodies)
            {
                if (r.State[(int)J.SpineBase] == Seen.None && r.State[(int)J.SpineShoulder] == Seen.None) continue;        // Mac 录制里偶尔有只在画面上、没有三维位置的人
                Track t = tracks.Find(x => x.Sdk == r.Id) ?? Adopt(r, now, s.Bodies);
                if (t == null) { t = new Track { Id = nextId++ }; tracks.Add(t); }
                if (t.Sdk != r.Id && t.Raw != null) Solver.sf_reset(t.Fitter);       // 微软重新认出来的骨架和刚才的接不上，身材也重新估，比沿用旧的准
                t.Sdk = r.Id; t.Raw = r; t.Seat = r.Seat; t.LastSeen = now; t.Hits++;
            }
            List<Track> live = tracks.FindAll(t => t.LastSeen == now);
            if (maps != null && s.Depth != null && s.BodyIndex != null) Separate(o, maps, live);
            else { FollowFloor(s.Floor); foreach (Track t in live) t.Solid++; }
            o.Floor = floor;

            var solved = new bool[live.Count];
            if (o.BodyIndex != null)
            {
                Vector4 f = floor ?? default(Vector4);
                Parallel.For(0, live.Count, i => solved[i] = Fit(live[i], o, maps, f));
            }
            for (int i = 0; i < live.Count; i++)
            {
                Track t = live[i]; if (solved[i]) t.FitAt = now;
                t.Body = Build(t, solved[i], now, maps, Lag(s), (float)Math.Min(host, 0.2));
                if (o.BodyIndex != null && s.Color != null) Remember(t, o, maps);
            }
            tracks.RemoveAll(t => now - t.LastSeen > (t.Known ? 1.5 : 0.1));
            UpdateSlots(now);
            foreach (Track t in live)
            {
                if (!t.Known) continue;
                t.Body.TrackingId = t.Id; t.Body.Index = t.Seat; t.Body.Slot = slots[0].Track == t.Id ? 0 : slots[1].Track == t.Id ? 1 : -1;
                o.Bodies.Add(t.Body);
            }
            o.Bodies.Sort((a, b) => a.Slot == b.Slot ? a.TrackingId.CompareTo(b.TrackingId) : (a.Slot < 0 ? 9 : a.Slot).CompareTo(b.Slot < 0 ? 9 : b.Slot));
            o.SolveMs = (Clock.Now - t0) * 1000;
            return o;
        }

        /// 彩色画面里的动作比深度画面里的晚多少秒。时间戳记的是曝光结束，画面平均是半个曝光时间以前的样子
        static float Lag(Frame s) => s.Color == null || s.ColorTicks == 0 ? 0
            : Util.Clamp(unchecked((int)(s.ColorTicks - s.DepthTicks)) * 0.000125f, -0.1f, 0.1f) - Util.Clamp(s.Exposure, 0, 70) * 0.0005f;

        /// 微软跟丢一下再认出来时会换一个编号。位置和衣着都对得上的，就还是刚才那个人
        Track Adopt(RawBody r, double now, List<RawBody> all)
        {
            Track best = null; float near = 0; Vector3 p = r.Position[(int)J.SpineBase];
            foreach (Track t in tracks)
            {
                if (t.LastSeen >= now || t.Body == null || r.State[(int)J.SpineBase] == Seen.None || all.Exists(x => x.Id == t.Sdk)) continue;     // 这一帧里微软还认得的人，不会被走到旁边的新人顶替
                float age = (float)(now - t.LastSeen), d = (t.Body[J.SpineBase].Position - p).Length() / (0.35f + age);
                if (d < 1 && (best == null || d < near)) { best = t; near = d; }
            }
            return best;
        }

        /// 清理微软的人体编号图，更新地面，再看每个人在深度画面里有没有真的身体
        void Separate(TrackedFrame o, CalibrationMaps maps, List<Track> live)
        {
            Frame s = o.Sensor; var ix = (byte[])s.BodyIndex.Clone(); o.BodyIndex = ix;
            var people = stackalloc Solver.Person[K2.MaxBodies]; int n = 0; float* g = stackalloc float[4];
            foreach (Track t in live) if (n < K2.MaxBodies) people[n++] = new Solver.Person { Seat = t.Seat };
            fixed (ushort* d = s.Depth) fixed (float* r = maps.Rays) fixed (byte* x = ix)
            {
                if (s.Floor != null) FollowFloor(s.Floor);
                else if ((floor == null || frameNo % 8 == 0) && Solver.sm_floor(scene, d, r, x, g) != 0) floor = new Vector4(g[0], g[1], g[2], g[3]);    // 微软没认出地面时自己找
                Vector4 f = floor ?? default(Vector4); g[0] = f.X; g[1] = f.Y; g[2] = f.Z; g[3] = f.W;
                Solver.sm_clean(scene, d, r, g, x, people, n);
                // 正面面积（平方米）：站着的人约 0.5，只露出头和肩也有 0.1
                float* area = stackalloc float[256]; float k = 1e-6f / (maps.Cal.Fx * maps.Cal.Fy); for (int i = 0; i < 256; i++) area[i] = 0;
                for (int i = 0; i < K2.DepthCount; i++) if (x[i] != 255) area[x[i]] += (float)d[i] * d[i] * k;
                foreach (Track t in live) if (area[t.Seat] > 0.08f) t.Solid++;
            }
        }

        /// 微软的地面平时一动不动，重新估计时会跳一下。跳得不多就慢慢靠过去，avatar 不会突然上下一窜；差得多就是挪了 Kinect，马上换
        void FollowFloor(Vector4? now)
        {
            if (now == null) return;
            Vector4 f = now.Value; bool steady = seen != null && (seen.Value - f).Length() < 0.02f; seen = f;
            if (floor == null) { floor = f; return; }
            Vector4 d = f - floor.Value; float far = Math.Abs(d.W) + 3 * new Vector3(d.X, d.Y, d.Z).Length();
            if (far > 0.15f) { if (steady) floor = f; } else floor = floor.Value + d * 0.1f;
        }

        // ───────────── 骨架 ─────────────

        bool Fit(Track t, TrackedFrame o, CalibrationMaps maps, Vector4 f)
        {
            var rays = stackalloc Solver.Ray[K2.Joints]; RawBody r = t.Raw;
            for (int j = 0; j < K2.Joints; j++)
            {
                rays[j] = default(Solver.Ray); Vector3 p = r.Position[j];
                if (blur[j] <= 0 || r.State[j] == Seen.None || !(p.Z > 0.3f)) continue;
                rays[j].Dir = Vector3.Normalize(p); rays[j].Z = p.Z; rays[j].Sigma = blur[j] * (r.State[j] == Seen.Tracked ? 1 : Guess);
            }
            Solver.Result q;
            fixed (ushort* d = o.Sensor.Depth) fixed (float* m = maps.Rays) fixed (byte* x = o.BodyIndex)
            {
                // Face = 9：微软不会把左右认反，求解器不用去猜
                var s = new Solver.Scene { Depth = d, Rays = m, Index = x, Body = t.Seat, Floor = f, Face = 9 };
                if (Solver.sf_solve(t.Fitter, &s, rays, solver, &q) == 0) return false;
            }
            t.Fit = q; return true;
        }

        Body Build(Track t, bool solved, double now, CalibrationMaps maps, float lag, float dt)
        {
            var b = new Body(); RawBody r = t.Raw; float ahead = (float)(now - t.FitAt);
            bool use = solved || ahead < 0.3f;         // 这一帧没算出来：顺着刚才的动作往前推一点，全部标成“推断”；超过 0.3 秒改用微软的骨架
            if (solved) ahead = 0; else ahead = Math.Min(ahead, 0.1f);
            fixed (Solver.Result* q = &t.Fit)
                for (int j = 0; j < K2.Joints; j++)
                {
                    ref Joint k = ref b.Joints[j]; Vector3 v = Vector3.Zero;
                    bool thumb = j == (int)J.ThumbLeft || j == (int)J.ThumbRight;       // 求解器不管拇指
                    if (use && !thumb && q->State[j] != 0)
                    {
                        v = new Vector3(q->Velocity[j * 3], q->Velocity[j * 3 + 1], q->Velocity[j * 3 + 2]);
                        k.Position = new Vector3(q->Position[j * 3], q->Position[j * 3 + 1], q->Position[j * 3 + 2]) + v * ahead;
                        k.State = solved ? (Seen)q->State[j] : Seen.Inferred;
                    }
                    else if (r.State[j] != Seen.None)
                    {
                        int w = Skeleton.Parent[j]; bool hang = use && w >= 0 && q->State[w] != 0 && r.State[w] != Seen.None;
                        k.Position = r.Position[j]; k.State = r.State[j];
                        if (thumb && b.Joints[w].State != Seen.None && b.Joints[w - 1].State != Seen.None && r.State[w] != Seen.None)      // w 是手腕，w - 1 是手肘
                        {
                            Vector3 wrist = b.Joints[w].Position, across = b[J.ShoulderRight].Position - b[J.ShoulderLeft].Position; bool sure;
                            Vector3 front = Vector3.Cross(b[J.SpineShoulder].Position - b[J.SpineBase].Position, across);           // 正前方：上 × 右
                            front = front.Length() > 1e-5f ? Vector3.Normalize(front) : new Vector3(0, 0, -1);
                            k.Position = wrist + t.Thumbs[j == (int)J.ThumbLeft ? 0 : 1].Follow(r.Position[j] - r.Position[w], wrist - b.Joints[w - 1].Position,
                                across * ((j == (int)J.ThumbLeft ? 1 : -1) / Math.Max(across.Length(), 1e-3f)), front, dt, out sure);
                            if (!sure) k.State = Seen.Inferred;
                        }
                        else if (thumb && !(r.State[w] != Seen.None && (r.Position[j] - r.Position[w]).Length() < 0.25f)) { k = default(Joint); continue; }      // 没有手腕可以依靠，又离得太远：不要
                        else if (hang) k.Position += new Vector3(q->Position[w * 3], q->Position[w * 3 + 1], q->Position[w * 3 + 2]) - r.Position[w];
                        if (use && w >= 0 && q->State[w] != 0) v = new Vector3(q->Velocity[w * 3], q->Velocity[w * 3 + 1], q->Velocity[w * 3 + 2]);      // 彩色画面比深度画面晚一点，跟着手腕一起补
                    }
                    if (k.State == Seen.None) continue;
                    k.Confidence = k.State == Seen.Tracked ? 1 : 0.5f; b.Confidence += k.Confidence / K2.Joints;
                    if (maps != null) { k.Color = maps.CameraToColor(k.Position + v * lag); k.Depth = maps.CameraToDepth(k.Position); }
                }
            Orientation.Apply(b);
            if (b.Has(J.SpineBase) && b.Has(J.SpineShoulder))
            {
                Vector3 l = b[J.SpineShoulder].Position - b[J.SpineBase].Position; const float quarter = (float)Math.PI / 4;
                if (l.Y > 0.01f) b.Lean = new Vector2(Util.Clamp(Util.Atan2(l.X, l.Y) / quarter, -1, 1), Util.Clamp(Util.Atan2(-l.Z, l.Y) / quarter, -1, 1));
            }
            b.HandLeft = r.HandLeft; b.HandRight = r.HandRight; b.HandLeftConfidence = r.HandLeftConfidence; b.HandRightConfidence = r.HandRightConfidence; b.ClippedEdges = r.ClippedEdges;
            return b;
        }

        // ───────────── 谁是人物一、谁是人物二 ─────────────

        static readonly J[][] cloth = { new[] { J.ShoulderLeft, J.ShoulderRight, J.HipLeft, J.HipRight }, new[] { J.HipLeft, J.HipRight, J.KneeLeft, J.KneeRight } };

        /// 上衣和裤子的颜色直方图：离开画面再回来时靠它认回原来的位置
        void Remember(Track t, TrackedFrame o, CalibrationMaps maps)
        {
            var h = new float[72]; Frame s = o.Sensor; byte[] px = s.Color.Pixels; int got = 0, asked = 0;
            for (int part = 0; part < 2; part++)
            {
                J[] q = cloth[part]; float n = 0; bool ok = true;
                foreach (J k in q) ok &= t.Body.Has(k) && t.Body[k].Depth.Valid();
                if (!ok) continue;
                Vector2 a = t.Body[q[0]].Depth, b = t.Body[q[1]].Depth, c = t.Body[q[2]].Depth, d = t.Body[q[3]].Depth;
                for (int i = 1; i < 12; i++) for (int j = 1; j < 12; j++)
                {
                    asked++;
                    Vector2 p = Vector2.Lerp(Vector2.Lerp(a, b, i / 12f), Vector2.Lerp(c, d, i / 12f), j / 12f);
                    if (!(p.X >= 0 && p.Y >= 0 && p.X < K2.DepthW && p.Y < K2.DepthH)) continue;        // 先比再取整：太大的数在 Windows 上取整会变成负数
                    int at = (int)p.Y * K2.DepthW + (int)p.X; if (o.BodyIndex[at] != t.Seat || s.Depth[at] == 0) continue;
                    Vector2 e = maps.DepthToColor(at, s.Depth[at]);
                    if (!(e.X >= 0 && e.Y >= 0 && e.X < K2.ColorW && e.Y < K2.ColorH)) continue;
                    int z = ((int)e.Y * K2.ColorW + (int)e.X) * 4; float B = px[z], G = px[z + 1], R = px[z + 2], hi = Math.Max(R, Math.Max(G, B)), lo = Math.Min(R, Math.Min(G, B)), sat = hi > 0 ? (hi - lo) / hi : 0;
                    int bin;
                    if (sat < 0.18f || hi < 30) bin = 32 + Math.Min(3, (int)(hi / 64));
                    else
                    {
                        float hue = hi == R ? (G - B) / (hi - lo) : hi == G ? 2 + (B - R) / (hi - lo) : 4 + (R - G) / (hi - lo); if (hue < 0) hue += 6;
                        bin = Math.Min(15, (int)(hue / 6 * 16)) * 2 + (hi > 110 ? 1 : 0);
                    }
                    h[part * 36 + bin]++; n++; got++;
                }
                if (n > 0) for (int k = 0; k < 36; k++) h[part * 36 + k] /= n;
            }
            if (got <= 20 || got < asked * 0.6f) return;        // 被别人挡着的时候取到的颜色不可靠
            if (t.Look == null) t.Look = h; else for (int k = 0; k < 72; k++) t.Look[k] = t.Look[k] * 0.95f + h[k] * 0.05f;
        }

        static float LookDistance(float[] a, float[] b)
        {
            if (a == null || b == null) return 0.5f;
            float d = 0, w = 0;
            for (int part = 0; part < 2; part++)
            {
                float o = 0, sa = 0, sb = 0; for (int k = part * 36; k < part * 36 + 36; k++) { o += (float)Math.Sqrt(a[k] * b[k]); sa += a[k]; sb += b[k]; }
                if (sa > 0 && sb > 0) { d += 1 - o; w++; }
            }
            return w > 0 ? d / w : 0.5f;
        }

        Track Holder(int slot) => slots[slot].Track < 0 ? null : tracks.Find(t => t.Id == slots[slot].Track);
        static float Side(Track t) { Vector3 p = t.Body[J.SpineBase].Position; return p.X / Math.Max(0.3f, p.Z); }

        void UpdateSlots(double now)
        {
            for (int i = 0; i < 2; i++)
            {
                Track t = Holder(i);
                if (t == null) { slots[i].Track = -1; continue; }
                if (t.Look != null) slots[i].Look = (float[])t.Look.Clone();
                if (t.LastSeen == now) slots[i].LastSeen = now;
            }
            var free = tracks.FindAll(t => t.LastSeen == now && t.Known && slots[0].Track != t.Id && slots[1].Track != t.Id);
            // 离开又回来的人优先回到原来的位置
            for (int i = 0; i < 2; i++)
            {
                if (slots[i].Track >= 0 || slots[i].Look == null || now - slots[i].LastSeen >= 60 || free.Count == 0) continue;
                Track best = free[0]; foreach (Track t in free) if (LookDistance(t.Look, slots[i].Look) < LookDistance(best.Look, slots[i].Look)) best = t;
                if (LookDistance(best.Look, slots[i].Look) < 0.22f) { slots[i].Track = best.Id; slots[i].LastSeen = now; free.Remove(best); }
            }
            // 其余的按画面里从左到右补位；空位要先空出 1 秒，防止闪一下就换人
            int open = 0; foreach (Slot s in slots) if (s.Track < 0 && now - s.LastSeen > 1) open++;
            free.Sort((a, b) => b.Body.Confidence.CompareTo(a.Body.Confidence));
            if (free.Count > open) free.RemoveRange(open, free.Count - open);
            free.Sort((a, b) => Side(a).CompareTo(Side(b)));
            for (int i = 0; i < 2 && free.Count > 0; i++)
            {
                if (slots[i].Track >= 0 || now - slots[i].LastSeen <= 1) continue;
                slots[i] = new Slot { Track = free[0].Id, LastSeen = now }; free.RemoveAt(0);
                settled = false; arrived = crossed = now; still = null;
            }
            Settle(now);
        }

        /// 一号总是画面左边那位。两个人先后走进来时，先来的会先当一号，所以两人到齐后再按左右排一次；
        /// 两个人都站定一秒，或者到齐五秒以后，次序就固定下来，之后跳舞时换位也不变
        void Settle(double now)
        {
            if (settled) return;
            Track a = Holder(0), b = Holder(1);
            if (a == null || b == null || a.LastSeen != now || b.LastSeen != now || !a.Body.Has(J.SpineBase) || !b.Body.Has(J.SpineBase)) { arrived = crossed = now; still = null; return; }
            Vector3 p = a.Body[J.SpineBase].Position, q = b.Body[J.SpineBase].Position; float gap = q.X - p.X;       // 大于 0：一号在左边
            if (gap > -0.15f) crossed = now;
            else if (now - crossed > 0.3) { Slot s = slots[0]; slots[0] = slots[1]; slots[1] = s; crossed = now; still = null; return; }
            if (still == null || gap < 0.15f || (p - still[0]).Length() > 0.25f || (q - still[1]).Length() > 0.25f) { still = new[] { p, q }; stillSince = now; }
            settled = now - stillSince > 1 || (now - arrived > 5 && gap > 0.15f);
        }
    }
}
