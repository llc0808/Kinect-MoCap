using System;
using System.Collections.Generic;
using System.Numerics;

namespace KinectMoCap
{
    /// 一帧里的全部 avatar，相机空间，单位米。发给 TouchDesigner、写进录制、画在三维视图里的是同一份。
    sealed class Avatars
    {
        public Ratio Ratio = Ratio.TwoToThree;
        public readonly Body[] Own = new Body[2];              // 两位舞者各自的 avatar
        public Body Shared;                                    // 共同 avatar
        public int Upper = 0, Lower = 1;                       // 共同 avatar 的上、下半身由哪位舞者控制
        public Vector4? Floor;
        public readonly Vector2[] Shift = { new Vector2(Stage.Home[0], -2.5f), new Vector2(Stage.Home[1], -2.5f), new Vector2(Stage.Home[2], -2.5f) };      // 每个 avatar 放到舞台上要平移多少：地面放平以后的 x、z
    }

    /// 三个火柴人在屏幕上怎么摆：左右是两位舞者，中间是共同 avatar，各占一格。单位米。
    /// 平移量由这里算好发给 TouchDesigner，所以程序里和 TouchDesigner 里看到的站位一样。
    struct Stage
    {
        public static readonly float[] Home = { -1.55f, 1.55f, 0 };                                                              // 一号、二号、共同 avatar 那一格的中间
        public static readonly Vector2[] Free = { new Vector2(0.20f, 0.4f), new Vector2(0.20f, 0.4f), new Vector2(0.10f, 0.4f) }; // 离中间多远以内随便走（左右、前后）
        public static readonly Vector2[] Most = { new Vector2(0.50f, 0.9f), new Vector2(0.50f, 0.9f), new Vector2(0.30f, 0.9f) }; // 最远能走到哪里
        public const float Camera = 7, Eye = 1.0f, Width = 44;                                                                  // 观众离舞台多远、眼睛多高，横向视角多少度
        public const float Bone = 0.032f, Head = 0.115f;                                                                        // 骨头的半径、头的半径

        readonly Vector3 x, y, z; readonly float h;
        /// 把地面放平：传感器稍微朝下装时，人也是站直的。不知道地面在哪里时，当作传感器端正地放在 1 米高
        public Stage(Vector4? floor)
        {
            var f = floor ?? new Vector4(0, 1, 0, 1); var n = new Vector3(f.X, f.Y, f.Z); float m = Math.Max(1e-6f, n.Length());
            y = n / m; h = f.W / m;
            x = Vector3.Normalize(new Vector3(1, 0, 0) - y * y.X); z = Vector3.Cross(x, y);
        }
        /// 相机空间 → x 向画面右、y 离地多高、z 离传感器多远
        public Vector3 Level(Vector3 p) => new Vector3(Vector3.Dot(p, x), Vector3.Dot(p, y) + h, Vector3.Dot(p, z));
    }

    /// 由两位舞者的骨架做出每一帧的 avatar。全部在三维空间里做，所以朝向、远近、大小都是对的。
    sealed class AvatarMaker
    {
        struct Spot { public Vector2 Shift, At; public Vector3 FootL, FootR; public double Time; public long Id; }
        int pairA = -1, pairB = -1; double last; float size = 1;
        float gap, twist;                                      // 两人朝向相差多少、共同 avatar 的腰实际扭了多少（弧度）
        readonly Body[] held = new Body[2]; readonly double[] heldAt = new double[2]; bool liveA = true, liveB = true;      // 两位舞者最近一次的骨架；这一帧是不是真的看到了
        int leadWho, leadChoice = -1; double leadAt = -10;     // 1:2 里由谁控制、界面上选的是谁、最后一次看到选定的那位是什么时候
        Vector3 offset;                                        // 共同 avatar 的骨盆比出下半身的舞者偏多少（水平方向）
        Vector3? ankleL, ankleR; float slow;                   // 出下半身那位的两只脚踝；较慢那只脚的速度（米/秒）
        Body shown; readonly Vector3[] carry = new Vector3[K2.Joints];
        readonly Spot?[] spots = new Spot?[3];

        public float Twist => twist;                           // 测试用

        public void Reset() { pairA = pairB = -1; held[0] = held[1] = null; shown = null; spots[0] = spots[1] = spots[2] = null; leadChoice = -1; }

        static float Part(Vector2 v, int c) => c == 0 ? v.X : v.Y;

        /// 这个 avatar 放到舞台上要平移多少。刚出现时站在自己那一格的中间，之后照真人的走动走；
        /// 快走出这一格时，只抵消继续往外走的那部分，而且只在脚正在迈步时抵消。所以三个人不会撞在一起，站着时脚也不会滑。
        Vector2 Place(int i, Body b, long id, Stage stage, double now)
        {
            var home = new Vector2(Stage.Home[i], 0);
            if (b == null || !b.Has(J.SpineBase)) return spots[i] != null ? spots[i].Value.Shift : new Vector2(home.X, -2.5f);
            var q = stage.Level(b[J.SpineBase].Position); var p = new Vector2(q.X, q.Z);
            var s = new Spot { Shift = home - p, At = p, FootL = b[J.AnkleLeft].Position, FootR = b[J.AnkleRight].Position, Time = now, Id = id };
            // 暂停很久再继续时，同一个人留在原地；走出了自己那一格才回到中间
            if (spots[i] != null)
            {
                Spot l = spots[i].Value;
                if (now >= l.Time && (now - l.Time < 2 || (l.Id == id && Math.Abs(p.X + l.Shift.X - home.X) < Stage.Most[i].X && Math.Abs(p.Y + l.Shift.Y) < Stage.Most[i].Y)))
                {
                    if (l.Id != id) s.Shift = l.At + l.Shift - p;              // 换了人：站到原来那个人的位置
                    else
                    {
                        s.Shift = l.Shift;
                        Vector2 step = p - l.At, off = p + l.Shift - home;
                        float walk = Util.Smooth01(0.1f, 0.4f, Math.Max((s.FootL - l.FootL).Length(), (s.FootR - l.FootR).Length()) / (float)Math.Max(0.01, now - l.Time));
                        float dx = step.X * off.X > 0 ? walk * step.X * Util.Smooth01(Stage.Free[i].X, Stage.Most[i].X, Math.Abs(off.X)) : 0;
                        float dy = step.Y * off.Y > 0 ? walk * step.Y * Util.Smooth01(Stage.Free[i].Y, Stage.Most[i].Y, Math.Abs(off.Y)) : 0;
                        s.Shift -= new Vector2(dx, dy);
                    }
                }
            }
            spots[i] = s;
            return s.Shift;
        }

        /// 这位舞者的骨架。被挡住、没认出来不到 0.8 秒时，用最后看到的那一份顶上，共同 avatar 不会一闪一闪。
        Body Recent(int i, TrackedFrame f, out bool live)
        {
            double now = f.Sensor.Time; Body b = f.Slot(i); live = b != null;
            if (b != null) { held[i] = b; heldAt[i] = now; return b; }
            return held[i] != null && now >= heldAt[i] && now - heldAt[i] < 0.8 ? held[i] : null;
        }

        /// 1:2 里由谁控制：选定的那位。他离开 0.8 秒以上才换成另一位，被挡住一瞬间时不来回换。
        int Leader(int first, TrackedFrame f)
        {
            double now = f.Sensor.Time;
            if (f.Slot(first) != null || leadChoice != first || now < leadAt) { leadWho = f.Slot(first) != null ? first : 1 - first; leadChoice = first; leadAt = now; }
            else if (!(now - leadAt < 0.8) && f.Slot(1 - first) != null) leadWho = 1 - first;      // 和 Recent 同一条界线，中间不空一帧
            return leadWho;
        }

        public Avatars Make(TrackedFrame f, RenderOptions o, CalibrationMaps maps)
        {
            var r = new Avatars(); double now = f.Sensor.Time; float dt = (float)(now - last);
            last = now; if (!(dt >= 0 && dt < 0.5f)) dt = 1f / 30;             // 0 = 暂停时把同一帧重画一遍，什么都不该动
            int first = o.UpperIsFirst ? 0 : 1; bool la, lb;
            r.Ratio = o.Ratio;
            switch (o.Ratio)
            {
                case Ratio.OneToOne: r.Own[0] = f.Slot(0); r.Own[1] = f.Slot(1); break;
                case Ratio.OneToTwo:
                    {
                        int i = Leader(first, f);
                        r.Upper = r.Lower = i; r.Own[i] = f.Slot(i);
                        Body a = Recent(i, f, out la);
                        if (a != null && a.Has(J.SpineBase)) r.Shared = Move(a, new Vector3(1, 0, 0), maps);
                        break;
                    }
                default:
                    {
                        r.Own[0] = f.Slot(0); r.Own[1] = f.Slot(1); r.Upper = first; r.Lower = 1 - first;
                        lb = false; Body a = Recent(first, f, out la), b = a == null ? null : Recent(1 - first, f, out lb);
                        if (a != null && b != null && (la || lb)) r.Shared = Join(a, b, f, maps, dt, la, lb);
                        break;
                    }
            }
            if (o.Ratio != Ratio.TwoToThree || r.Shared == null) shown = null;
            var stage = new Stage(f.Floor);
            r.Floor = f.Floor;
            for (int i = 0; i < 2; i++) r.Shift[i] = Place(i, r.Own[i], r.Own[i] == null ? 0 : r.Own[i].TrackingId, stage, now);
            long u = f.Slot(r.Upper) != null ? f.Slot(r.Upper).TrackingId : pairA, w = f.Slot(r.Lower) != null ? f.Slot(r.Lower).TrackingId : pairB;
            r.Shift[2] = Place(2, r.Shared, (u << 32) + (w << 1) + r.Upper, stage, now);
            return r;
        }

        /// 平移到新位置，重新算画面坐标和关节朝向
        static Body Move(Body b, Vector3 shift, CalibrationMaps maps)
        {
            Body r = b.Copy();
            r.TrackingId = 0; r.Slot = -1; r.Index = 0; r.ClippedEdges = 0;
            for (int i = 0; i < K2.Joints; i++)
            {
                if (r.Joints[i].State == Seen.None) continue;
                r.Joints[i].Position += shift;
                r.Joints[i].Color = maps == null ? Util.Nowhere : maps.CameraToColor(r.Joints[i].Position);
                r.Joints[i].Depth = maps == null ? Util.Nowhere : maps.CameraToDepth(r.Joints[i].Position);
            }
            Orientation.Apply(r);
            return r;
        }

        static readonly J[] needUpper = { J.SpineBase, J.SpineMid, J.SpineShoulder, J.ShoulderLeft, J.ShoulderRight }, needLower = { J.SpineBase, J.HipLeft, J.HipRight, J.KneeLeft, J.KneeRight, J.AnkleLeft, J.AnkleRight };

        Body Join(Body a, Body b, TrackedFrame f, CalibrationMaps maps, float dt, bool nowA, bool nowB)
        {
            foreach (J k in needUpper) if (!a.Has(k)) return null;
            foreach (J k in needLower) if (!b.Has(k)) return null;
            float Len(Body x, J p, J q) => (x[p].Position - x[q].Position).Length();
            bool fresh = pairA != a.TrackingId || pairB != b.TrackingId || shown == null;
            pairA = a.TrackingId; pairB = b.TrackingId;

            // 大小：高个子的上身配矮个子的腿时，按正常身材比例把上身调整一部分
            float torso = Len(a, J.SpineBase, J.SpineMid) + Len(a, J.SpineMid, J.SpineShoulder);
            float leg = (Len(b, J.HipLeft, J.KneeLeft) + Len(b, J.KneeLeft, J.AnkleLeft) + Len(b, J.HipRight, J.KneeRight) + Len(b, J.KneeRight, J.AnkleRight)) / 2;
            if (!(torso > 0.1f && leg > 0.2f)) return null;
            float want = Util.Clamp((float)Math.Pow(leg * 0.60f / torso, 0.6f), 0.80f, 1.25f);
            size = fresh ? want : size + (want - size) * (1 - Util.Exp(-dt));

            // 朝向：上身跟着控制它的舞者转，但腰不能无限扭。真人录制里，肩和胯的夹角 95% 的时间在 35° 以内，99% 在 50° 以内；
            // 所以两人朝向相差 35° 以内完全照搬，再多就逐渐停在 52° 左右
            Vector3 n = f.Floor != null ? Vector3.Normalize(new Vector3(f.Floor.Value.X, f.Floor.Value.Y, f.Floor.Value.Z)) : new Vector3(0, 1, 0);
            Vector3 e1 = Vector3.Normalize(Vector3.Cross(n, new Vector3(0, 0, 1))), e2 = Vector3.Cross(n, e1);
            float? Heading(Vector3 v)
            {
                float hx = Vector3.Dot(v, e1), hy = Vector3.Dot(v, e2);
                return hx * hx + hy * hy > 0.12f * v.LengthSquared() ? Util.Atan2(hy, hx) : (float?)null;                         // 身体横躺时没有朝向可言
            }
            float? h = Heading(a[J.ShoulderRight].Position - a[J.ShoulderLeft].Position), g = Heading(b[J.HipRight].Position - b[J.HipLeft].Position);
            const float turn = 2 * (float)Math.PI;
            if (h != null && g != null)
            {
                float d = Util.Remainder(h.Value - g.Value, turn);
                // 背对背附近来回抖动时不要让腰左右来回甩
                if (!fresh) { if (gap > 2 && d < 0 && d + turn < 3.6f) d += turn; else if (gap < -2 && d > 0 && d - turn > -3.6f) d -= turn; }
                gap = d;
            }
            else if (fresh) gap = 0;
            float x1 = Math.Abs(gap); const float free = 0.61f, more = 0.30f;
            float goal = (x1 <= free ? x1 : free + more * (1 - Util.Exp(-(x1 - free) / more))) * (gap < 0 ? -1 : 1);
            twist = fresh ? goal : twist + Util.Clamp(goal - twist, -6 * dt, 6 * dt);
            Quaternion spin = Quaternion.CreateFromAxisAngle(n, twist - gap);

            Body r = b.Copy();
            Vector3 pa = a[J.SpineBase].Position, pb = b[J.SpineBase].Position;
            for (int k = 0; k < K2.Joints; k++)
            {
                if (Skeleton.Lower(k)) continue;
                r.Joints[k] = a.Joints[k];
                r.Joints[k].Position = pb + Vector3.Transform(a.Joints[k].Position - pa, spin) * size;
            }
            r.HandLeft = a.HandLeft; r.HandRight = a.HandRight; r.HandLeftConfidence = a.HandLeftConfidence; r.HandRightConfidence = a.HandRightConfidence;
            r.Lean = a.Lean; r.Confidence = Math.Min(a.Confidence, b.Confidence);
            // 站在两人中间，脚的高低不变。走动只跟出下半身的那位：他站着，这里也站着，脚不会在地上滑。
            // 偏离正中间以后，趁他两只脚都在动时慢慢挪回来；他站着时每秒最多挪 1.5 厘米，看不出来
            Vector3 fl = b[J.AnkleLeft].Position, fr = b[J.AnkleRight].Position;
            if (dt == 0) { }
            else if (ankleL != null && !fresh && nowB && liveB) slow += (Math.Min((fl - ankleL.Value).Length(), (fr - ankleR.Value).Length()) / dt - slow) * (1 - Util.Exp(-dt / 0.1f));
            else slow = 0;
            ankleL = fl; ankleR = fr;
            Vector3 middle = (pa - pb) * 0.5f;
            middle -= n * Vector3.Dot(middle, n);
            Vector3 way = middle - offset; float m = way.Length(), stepMost = (0.015f + 0.5f * Math.Max(0, slow - 0.1f)) * dt;
            offset = fresh || m <= stepMost ? middle : offset + way * (stepMost / m);
            offset -= n * Vector3.Dot(offset, n);
            Body s = Move(r, offset, maps);

            // 没看到的那位重新出现时，姿势在 0.2 秒左右接上，不会突然跳
            bool back = (nowA && !liveA) || (nowB && !liveB);
            liveA = nowA; liveB = nowB;
            if (fresh) Array.Clear(carry, 0, carry.Length);
            else if (back && shown != null)
                for (int i = 0; i < K2.Joints; i++) carry[i] = s.Joints[i].State != Seen.None && shown.Joints[i].State != Seen.None ? shown.Joints[i].Position - s.Joints[i].Position : Vector3.Zero;
            bool any = false; foreach (var c in carry) any |= c.LengthSquared() > 1e-8f;
            if (any)
            {
                float fade = Util.Exp(-dt / 0.08f);
                for (int i = 0; i < K2.Joints; i++) { carry[i] *= fade; s.Joints[i].Position += carry[i]; }
                s = Move(s, Vector3.Zero, maps);
            }
            shown = s;
            return s;
        }
    }

    /// 关节朝向。约定同 SDK：骨骼（父关节 → 本关节）沿局部 Y 轴，Z 朝身体正面，X 朝人的左侧。
    static class Orientation
    {
        static Quaternion FromAxes(Vector3 x, Vector3 y, Vector3 z) => Quaternion.CreateFromRotationMatrix(new Matrix4x4(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, 0, 0, 0, 1));
        /// 标准站姿（面向传感器、双臂平举）时每个关节的朝向
        static readonly Quaternion[] rest = MakeRest();
        static Quaternion[] MakeRest()
        {
            var r = new Quaternion[K2.Joints]; Vector3 l = new Vector3(-1, 0, 0), u = new Vector3(0, 1, 0), f = new Vector3(0, 0, -1);
            for (int i = 0; i < r.Length; i++)
            {
                Vector3 y, z = f;
                switch ((J)i)
                {
                    case J.SpineBase: case J.SpineMid: case J.SpineShoulder: case J.Neck: case J.Head: y = u; break;
                    case J.ShoulderLeft: case J.ElbowLeft: case J.WristLeft: case J.HandLeft: case J.HandTipLeft: case J.HipLeft: y = l; break;
                    case J.ShoulderRight: case J.ElbowRight: case J.WristRight: case J.HandRight: case J.HandTipRight: case J.HipRight: y = -l; break;
                    case J.KneeLeft: case J.AnkleLeft: case J.KneeRight: case J.AnkleRight: y = -u; break;
                    default: y = f; z = u; break;                                   // 脚、拇指
                }
                r[i] = FromAxes(Vector3.Cross(y, z), y, z);
            }
            return r;
        }
        static readonly J[] order = { J.Neck, J.Head, J.ShoulderLeft, J.ElbowLeft, J.WristLeft, J.HandLeft, J.HandTipLeft, J.ThumbLeft, J.ShoulderRight, J.ElbowRight, J.WristRight, J.HandRight, J.HandTipRight, J.ThumbRight,
                                      J.HipLeft, J.KneeLeft, J.AnkleLeft, J.FootLeft, J.HipRight, J.KneeRight, J.AnkleRight, J.FootRight };

        static Vector3? Bone(Body b, J k)
        {
            int p = Skeleton.Parent[(int)k];
            if (p < 0 || !b.Has(k) || b.Joints[p].State == Seen.None) return null;
            Vector3 v = b[k].Position - b.Joints[p].Position; float m = v.Length();
            return m > 1e-3f ? v / m : (Vector3?)null;
        }
        static Quaternion? Axes(Body b, Vector3? up, J l, J r)
        {
            if (up == null || !b.Has(l) || !b.Has(r)) return null;
            Vector3 y = up.Value, x = b[l].Position - b[r].Position; x -= y * Vector3.Dot(x, y);
            if (!(x.Length() > 0.02f)) return null;
            x = Vector3.Normalize(x);
            return FromAxes(x, y, Vector3.Cross(x, y));
        }
        /// 从一个方向转到另一个方向的最短旋转
        static Quaternion Between(Vector3 a, Vector3 b) { var c = Vector3.Cross(a, b); return Quaternion.Normalize(new Quaternion(c, 1 + Vector3.Dot(a, b))); }
        static Quaternion Align(Quaternion q, Vector3 d)
        {
            Vector3 y = Vector3.Transform(Vector3.UnitY, q);
            return (Vector3.Dot(y, d) < -0.9999f ? Quaternion.CreateFromAxisAngle(Vector3.Transform(Vector3.UnitX, q), (float)Math.PI) : Between(y, d)) * q;
        }
        static Quaternion Roll(Quaternion q, Vector3? toward, float from, float to, float sign = 1)
        {
            if (toward == null) return q;
            Vector3 v = toward.Value, y = Vector3.Transform(Vector3.UnitY, q), z = Vector3.Transform(Vector3.UnitZ, q), t = (v - y * Vector3.Dot(v, y)) * sign;
            float w = Util.Smooth01(from, to, t.Length());
            return w > 0 ? Quaternion.CreateFromAxisAngle(y, Util.Atan2(Vector3.Dot(Vector3.Cross(z, t), y), Vector3.Dot(z, t)) * w) * q : q;
        }

        /// 计算全部关节的朝向。绕骨骼自身的转角从父骨骼传下来，再用肘、膝的弯曲方向和脚尖、拇指修正，所以手臂前伸、上举时不会突然翻转。
        public static void Apply(Body b)
        {
            for (int i = 0; i < K2.Joints; i++) b.Joints[i].Orientation = new Quaternion(0, 0, 0, 0);
            Vector3? low = Bone(b, J.SpineMid), high = Bone(b, J.SpineShoulder) ?? low;
            Quaternion? chest = Axes(b, high, J.ShoulderLeft, J.ShoulderRight) ?? Axes(b, low, J.HipLeft, J.HipRight);
            if (chest == null) return;
            Quaternion c = chest.Value, pelvis = Axes(b, low, J.HipLeft, J.HipRight) ?? c;
            b[J.SpineBase].Orientation = pelvis;
            b[J.SpineMid].Orientation = Align(Quaternion.Slerp(pelvis, c, 0.5f), low ?? Vector3.Transform(Vector3.UnitY, c));
            b[J.SpineShoulder].Orientation = c;
            foreach (J k in order)
            {
                int p = Skeleton.Parent[(int)k]; Vector3? d = Bone(b, k);
                if (d == null || !(b.Joints[p].Orientation.Length() > 0.5f)) continue;
                Quaternion q = Align(b.Joints[p].Orientation * Quaternion.Inverse(rest[p]) * rest[(int)k], d.Value);
                switch (k)
                {
                    case J.ElbowLeft: q = Roll(q, Bone(b, J.WristLeft), 0.25f, 0.7f); break;
                    case J.ElbowRight: q = Roll(q, Bone(b, J.WristRight), 0.25f, 0.7f); break;
                    case J.HandLeft: if (b[J.ThumbLeft].State == Seen.Tracked) q = Roll(q, Bone(b, J.ThumbLeft), 0.2f, 0.6f); break;
                    case J.HandRight: if (b[J.ThumbRight].State == Seen.Tracked) q = Roll(q, Bone(b, J.ThumbRight), 0.2f, 0.6f); break;
                    case J.KneeLeft: q = Roll(Roll(q, Bone(b, J.FootLeft), 0.3f, 0.8f), Bone(b, J.AnkleLeft), 0.25f, 0.7f, -1); break;
                    case J.KneeRight: q = Roll(Roll(q, Bone(b, J.FootRight), 0.3f, 0.8f), Bone(b, J.AnkleRight), 0.25f, 0.7f, -1); break;
                    case J.AnkleLeft: q = Roll(q, Bone(b, J.FootLeft), 0.3f, 0.8f); break;
                    case J.AnkleRight: q = Roll(q, Bone(b, J.FootRight), 0.3f, 0.8f); break;
                }
                b[k].Orientation = Quaternion.Normalize(q);
            }
        }
    }
}
