using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace KinectMoCap
{
    struct OscTarget : IEquatable<OscTarget>
    {
        public string Host; public int Port;
        public OscTarget(string host, int port) { Host = host; Port = port; }
        public bool Equals(OscTarget o) => Host == o.Host && Port == o.Port;
        public override bool Equals(object o) => o is OscTarget t && Equals(t);
        public override int GetHashCode() => (Host ?? "").GetHashCode() * 31 + Port;
    }

    /// 把三副骨架按 OSC（UDP）实时发出去。TouchDesigner 里放一个 OSC In CHOP、端口填一样的数字就能收到。
    /// 通道名仿照 TouchDesigner 的 Kinect 节点：p1/head:tx。p1、p2 是两位舞者，p3 是共同 avatar。
    /// 位置单位是米，坐标轴同 Kinect SDK；角度单位是度，旋转次序是 TouchDesigner 默认的 Rx Ry Rz。和 Mac 版发出的包逐字节相同。
    sealed class OscSender
    {
        public static readonly string[] Names = { "hip_c", "spine", "neck", "head", "shoulder_l", "elbow_l", "wrist_l", "hand_l", "shoulder_r", "elbow_r", "wrist_r", "hand_r",
            "hip_l", "knee_l", "ankle_l", "foot_l", "hip_r", "knee_r", "ankle_r", "foot_r", "shoulder_c", "handtip_l", "thumb_l", "handtip_r", "thumb_r" };
        public static readonly string[] Parts = { "tx", "ty", "tz", "rx", "ry", "rz", "len", "tracked" };
        public static readonly string[] General = { "frame", "time", "ratio/dancers", "ratio/avatars", "p1/active", "p2/active", "p3/active", "p1/id", "p2/id", "p3/upper", "p3/lower",
            "floor/x", "floor/y", "floor/z", "floor/w", "p1/stage:tx", "p1/stage:tz", "p2/stage:tx", "p2/stage:tz", "p3/stage:tx", "p3/stage:tz" };
        public static readonly string[] Hands = { "hand_l:state", "hand_r:state" };

        [StructLayout(LayoutKind.Explicit)] struct Bits { [FieldOffset(0)] public float F; [FieldOffset(0)] public uint U; }

        /// 一组固定的通道。包的内容只有数值会变，其余事先排好；每个包不超过 1400 字节，走网线、无线都不用拆开。
        sealed class Block
        {
            public readonly byte[][] Packets; readonly int[] packet, offset;
            public Block(IList<string> names)
            {
                var list = new List<List<byte>>(); packet = new int[names.Count]; offset = new int[names.Count];
                for (int k = 0; k < names.Count; k++)
                {
                    var m = new List<byte>(System.Text.Encoding.UTF8.GetBytes("/" + names[k])) { 0 };
                    while (m.Count % 4 != 0) m.Add(0);
                    m.AddRange(new byte[] { 0x2C, 0x66, 0, 0, 0, 0, 0, 0 });              // ",f" 和 4 字节数值
                    if (list.Count == 0 || list[list.Count - 1].Count + 4 + m.Count > 1400)
                        list.Add(new List<byte>(System.Text.Encoding.ASCII.GetBytes("#bundle")) { 0, 0, 0, 0, 0, 0, 0, 0, 1 });      // 时间标签 1 = 立即生效
                    var p = list[list.Count - 1];
                    p.AddRange(new byte[] { 0, 0, (byte)(m.Count >> 8), (byte)(m.Count & 255) }); p.AddRange(m);
                    packet[k] = list.Count - 1; offset[k] = p.Count - 4;
                }
                Packets = list.ConvertAll(p => p.ToArray()).ToArray();
            }
            public void Set(int i, float v)
            {
                uint b = new Bits { F = Util.Finite(v) ? v : 0 }.U; byte[] p = Packets[packet[i]]; int o = offset[i];
                unchecked { p[o] = (byte)(b >> 24); p[o + 1] = (byte)(b >> 16); p[o + 2] = (byte)(b >> 8); p[o + 3] = (byte)b; }
            }
        }

        readonly object gate = new object();
        bool on;                                                           // 查到过地址、正在发送（Mac 版的 fd >= 0）
        Socket socket; IPEndPoint address; double tried = -10;             // socket 对准 address；还没有或者出过错时为 null，发送时再建
        OscTarget? target, looking; string problem; int sentCount;
        readonly Block head = new Block(General);
        readonly Block[] bodies = new Block[3];
        readonly Vector3?[] euler = new Vector3?[75];
        readonly double[] seen = { -10, -10, -10 }; readonly Body[] all = new Body[3];
        int frame; double idle, quiet; double? start; Ratio whoRatio = Ratio.TwoToThree; int whoUpper;

        public OscSender()
        {
            for (int p = 0; p < 3; p++)
            {
                var n = new List<string>();
                foreach (string j in Names) foreach (string c in Parts) n.Add("p" + (p + 1) + "/" + j + ":" + c);
                foreach (string h in Hands) n.Add("p" + (p + 1) + "/" + h);
                bodies[p] = new Block(n);
            }
        }

        static bool Same(OscTarget? a, OscTarget? b) => a.HasValue == b.HasValue && (!a.HasValue || a.Value.Equals(b.Value));

        /// 正在发往哪里；null = 没有发送
        public OscTarget? Current { get { lock (gate) return target; } }
        /// 最近一次发送的问题（中文）；null = 正常
        public string Trouble { get { lock (gate) return problem; } }
        /// 已发出的包数
        public int Sent { get { lock (gate) return sentCount; } }

        /// 设置接收方，null = 停止发送
        public void Aim(OscTarget? t)
        {
            lock (gate)
            {
                if (on) { Farewell(); Drop(); on = false; }
                target = t; problem = null;
            }
            LookUp();
        }

        void Drop() { if (socket != null) try { socket.Close(); } catch (Exception) { } socket = null; }

        /// 查接收方的地址。开始发送时查一次，之后每隔几秒再查：那台电脑可能还没开机，重新联网后地址也可能变。
        /// 查找主机名可能要几秒，所以放在后台，不耽误发送。
        public void LookUp()
        {
            OscTarget want;
            lock (gate) { if (target == null || Same(target, looking)) return; want = target.Value; looking = want; }
            Task.Run(() =>
            {
                IPAddress found = null;
                try { foreach (IPAddress a in Dns.GetHostAddresses(want.Host)) if (a.AddressFamily == AddressFamily.InterNetwork) { found = a; break; } }      // 只用 IPv4，同 Mac 版
                catch (Exception) { }
                lock (gate)
                {
                    if (Same(looking, want)) looking = null;
                    if (!Same(target, want)) return;
                    byte[] b = found == null ? null : found.GetAddressBytes();
                    // 开着代理软件时，不存在的名字也会得到一个 198.18 开头的假地址
                    if (b == null || (b[0] == 198 && (b[1] & 0xFE) == 18)) { if (!on) problem = "找不到“" + want.Host + "”，请改填那台电脑的 IP 地址"; return; }      // 已经在发送就继续用原来的地址
                    if (want.Port < 1 || want.Port > IPEndPoint.MaxPort) { problem = "端口要在 1 到 65535 之间"; return; }
                    var next = new IPEndPoint(found, want.Port);
                    if (!next.Equals(address)) { address = next; Drop(); tried = -10; }
                    if (on) return;
                    tried = -10; Link();
                    if (socket != null) { on = true; problem = null; }
                }
            });
        }

        /// 新建一个 socket 对准接收方。对准以后发送时不用每次换算地址，出错也只给错误码、不抛异常。
        /// 出过错就换一个新的：网络断开又连上、本机地址变了以后，旧的可能一直发不出去。每秒最多试一次
        void Link()
        {
            if (socket != null || address == null || Clock.Now - tried < 1) return;
            tried = Clock.Now; Socket s = null;
            try
            {
                s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true, SendBufferSize = 1 << 18, Blocking = false };
                // Windows 上对方端口没开（TouchDesigner 还没打开）时，系统会让之后的发送都报“连接被重置”，要先关掉这个
                if (Environment.OSVersion.Platform == PlatformID.Win32NT) try { s.IOControl(-1744830452, new byte[4], null); } catch (Exception) { }
                s.Connect(address); socket = s;
            }
            catch (Exception e)
            {
                if (s != null) s.Close();
                var n = e as SocketException; problem = n != null ? Explain(n.SocketErrorCode) : "发不出去，请检查网络";
            }
        }

        static string Explain(SocketError e)
        {
            switch (e)
            {
                case SocketError.HostUnreachable: case SocketError.NetworkUnreachable: case SocketError.NetworkDown: case SocketError.HostDown: case SocketError.AccessDenied:
                    return "网络不通，或者被防火墙挡住了";
                default: return "发不出去（系统错误 " + (int)e + "）";
            }
        }

        /// 没有新画面时（断线、正在连接）由界面定时调用：告诉接收端现在没有人，否则那边的 avatar 会一直僵在最后一个姿势。
        public void Rest()
        {
            lock (gate)
            {
                if (!on || !(Clock.Now - quiet > 1)) return;
                quiet = Clock.Now; Farewell();
            }
        }
        /// 暂停回放时由界面定时调用：姿势停住，同时让接收端知道这边还连着，不要当成断线。
        public void Hold()
        {
            lock (gate)
            {
                if (!on || start == null) return;
                frame++; quiet = Clock.Now - 0.5; head.Set(0, frame % 16000000);
                foreach (Block b in bodies) Post(b);                     // 接收端可能是暂停以后才打开的
                Post(head);
            }
        }
        void Farewell() { for (int i = 4; i <= 10; i++) head.Set(i, 0); Post(head); }      // 三个 active 和后面的编号都归零

        /// 发一帧。在处理线程上调用，只花几十微秒。
        public void Send(Avatars a, double time)
        {
            lock (gate)
            {
                if (!on || a == null) return;
                frame++; quiet = Clock.Now - 0.5;                        // 停止来画面半秒后才算没人
                if (start == null || time < start.Value) { start = time; idle = 0; seen[0] = seen[1] = seen[2] = -10; }
                int upper = a.Ratio == Ratio.OneToTwo ? a.Upper : 0;
                if (whoRatio != a.Ratio || whoUpper != upper) { whoRatio = a.Ratio; whoUpper = upper; seen[0] = seen[1] = seen[2] = -10; }     // 换了比例，或者 1:2 里换了舞者：不再控制的 avatar 立刻停
                all[0] = a.Own[0]; all[1] = a.Own[1]; all[2] = a.Shared;
                bool everything = Math.Abs(time - idle) > 1;
                if (everything) idle = time;
                for (int i = 0; i < 3; i++)
                {
                    if (all[i] != null) { seen[i] = time; Fill(i, all[i]); Post(bodies[i]); }
                    else if (everything) Post(bodies[i]);                // 没有人时每秒补发一次，接收端随时打开都能看到全部通道
                }
                bool three = Alive(2, time) > 0;
                head.Set(0, frame % 16000000); head.Set(1, (float)(time - start.Value)); head.Set(2, a.Ratio.Dancers()); head.Set(3, a.Ratio.Avatars());
                for (int i = 0; i < 3; i++) head.Set(4 + i, Alive(i, time));
                head.Set(7, all[0] != null ? all[0].TrackingId : 0); head.Set(8, all[1] != null ? all[1].TrackingId : 0);
                head.Set(9, three ? a.Upper + 1 : 0); head.Set(10, three ? a.Lower + 1 : 0);
                Vector4 g = a.Floor ?? Vector4.Zero;                     // 四个 0 = 还不知道地面在哪里
                head.Set(11, g.X); head.Set(12, g.Y); head.Set(13, g.Z); head.Set(14, g.W);
                for (int i = 0; i < 3; i++) { head.Set(15 + i * 2, a.Shift[i].X); head.Set(16 + i * 2, a.Shift[i].Y); }
                Post(head);
                all[0] = all[1] = all[2] = null;
            }
        }
        float Alive(int i, double time) => all[i] != null || time - seen[i] < 0.5 ? 1 : 0;      // 被挡住不到半秒：姿势停住，不闪没

        void Fill(int i, Body b)
        {
            int n = Parts.Length; Block k = bodies[i];
            for (int j = 0; j < K2.Joints; j++)
            {
                Joint s = b.Joints[j]; int o = j * n;
                k.Set(o + 7, (float)(int)s.State / 2);                    // 1 = 看得见，0.5 = 推断，0 = 没有
                if (s.State == Seen.None) continue;                       // 没有数据时保留上一次的位置
                k.Set(o, s.Position.X); k.Set(o + 1, s.Position.Y); k.Set(o + 2, s.Position.Z);
                if (s.Orientation.Length() > 0.5f)
                {
                    Vector3 r = Degrees(s.Orientation, euler[i * 25 + j]);
                    euler[i * 25 + j] = r;
                    k.Set(o + 3, r.X); k.Set(o + 4, r.Y); k.Set(o + 5, r.Z);
                }
                int p = Skeleton.Parent[j];
                k.Set(o + 6, p < 0 || b.Joints[p].State == Seen.None ? 0 : Length(s.Position - b.Joints[p].Position));
            }
            k.Set(25 * n, (int)b.HandLeft); k.Set(25 * n + 1, (int)b.HandRight);
        }

        void Post(Block b)
        {
            Link();
            foreach (byte[] p in b.Packets)
            {
                if (socket == null) return;
                SocketError e; int r;
                try { r = socket.Send(p, 0, p.Length, SocketFlags.None, out e); } catch (Exception) { r = -1; e = SocketError.SocketError; }
                if (r == p.Length) { problem = null; sentCount++; }
                // 缓冲区满了就丢掉这一包；对方端口还没打开不算问题，同 Mac 版
                else if (e != SocketError.WouldBlock && e != SocketError.NoBufferSpaceAvailable && e != SocketError.ConnectionRefused && e != SocketError.ConnectionReset) { problem = Explain(e); Drop(); }
            }
        }

        // 下面的算法和 Mac 版逐步相同，同样的单精度运算次序：Mac 版里 a*b+c 是一步算完的（只舍入一次），归一化用的是 ARM 芯片的倒数平方根近似值再迭代两次，
        // Swift 的 π 是往小里舍入的，苹果的 asinf(±1)、atan2f(0, 负数) 也给往小里舍入的 π/2、π。这些地方正好是 ±90°、±180°，差一点就会多转一圈，所以要一样。
        // 其余角度约有 6% 和 Mac 版差最后一位（苹果的 asinf、atan2f 不总是最接近的那个数），不到十万分之一度。
        const float Pi = 3.1415925f;
        static float Length(Vector3 v) => (float)Math.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z);
        static float Asin(float x) => x == 1 ? Pi / 2 : x == -1 ? -Pi / 2 : (float)Math.Asin(x);
        static float Atan2(float y, float x) => y == 0 && x < 0 ? (1 / y < 0 ? -Pi : Pi) : (float)Math.Atan2(y, x);
        static float Fma(float a, float b, float c) => (float)((double)a * b + c);
        static readonly ushort[] estimate = MakeEstimate();
        /// ARM 的 FRSQRTE：按指数的奇偶和尾数最高 8 位查表，8 位精度
        static ushort[] MakeEstimate()
        {
            var t = new ushort[512];
            for (int i = 0; i < 512; i++)
            {
                int a = (i & 256) == 0 ? 256 + (i & 255) : 128 + ((i & 255) >> 1);
                a = a < 256 ? a * 2 + 1 : ((a >> 1) << 1) * 2 + 2;
                int b = 512; while ((long)a * (b + 1) * (b + 1) < 1L << 28) b++;
                t[i] = (ushort)((b + 1) / 2);
            }
            return t;
        }
        static float Rsqrt(float x)
        {
            uint u = new Bits { F = x }.U; int e = (int)(u >> 23 & 255);
            float r = new Bits { U = (uint)((380 - e) / 2) << 23 | (uint)(estimate[(e & 1) << 8 | (int)(u >> 15 & 255)] & 255) << 15 }.F;
            for (int k = 0; k < 2; k++) r *= (float)((3 - (double)x * (r * r)) / 2);                // FRSQRTS：3 - x·r² 一步算完
            return r;
        }

        /// 四元数 → 先绕 X、再绕 Y、再绕 Z 的角度。同一个姿势有多种写法，取离上一帧最近的，角度不会在 ±180° 之间乱跳。
        public static Vector3 Degrees(Quaternion q, Vector3? near)
        {
            float x = q.X, y = q.Y, z = q.Z, w = q.W, s = (x * x + z * z) + (y * y + w * w);
            if (s == 0) { x = y = z = 0; w = 1; } else { float r = Rsqrt(s); x *= r; y *= r; z *= r; w *= r; }
            float m0x = Fma(w, w, Fma(-z, z, Fma(x, x, -(y * y)))), m0y = 2 * Fma(x, y, z * w), m0z = 2 * Fma(x, z, -(y * w));
            float m1x = 2 * Fma(x, y, -(z * w)), m1y = Fma(-x, x, Fma(w, w, Fma(y, y, -(z * z)))), m1z = 2 * Fma(y, z, x * w), m2z = Fma(-y, y, Fma(-x, x, Fma(z, z, w * w)));
            const float d = 180 / Pi;
            float ay = Asin(Util.Clamp(-m0z, -1, 1));
            Vector3 a;
            if (Math.Abs(m0z) > 0.99999f)
            {
                // 正好抬到 ±90° 时 X、Z 分不开，沿用上一帧的 Z
                float lz = (near.HasValue ? near.Value.Z : 0) / d;
                a = new Vector3((m0z < 0 ? Atan2(m1x, m1y) + lz : Atan2(-m1x, m1y) - lz) * d, ay * d, lz * d);
            }
            else a = new Vector3(Atan2(m1z, m2z) * d, ay * d, Atan2(m0y, m0x) * d);
            var b = new Vector3(a.X + 180, 180 - a.Y, a.Z + 180);
            if (!near.HasValue)
            {
                Vector3 p0 = Wrap(a, Vector3.Zero, false), r0 = Wrap(b, Vector3.Zero, false);
                return Math.Abs(p0.X) + Math.Abs(p0.Z) <= Math.Abs(r0.X) + Math.Abs(r0.Z) ? p0 : r0;
            }
            Vector3 l = near.Value, p = Wrap(a, l, true), o = Wrap(b, l, true), dp = p - l, dr = o - l;
            return dp.X * dp.X + dp.Y * dp.Y + dp.Z * dp.Z <= dr.X * dr.X + dr.Y * dr.Y + dr.Z * dr.Z ? p : o;
        }
        static Vector3 Wrap(Vector3 v, Vector3 l, bool around) => around
            ? new Vector3(l.X + Util.Remainder(v.X - l.X, 360), l.Y + Util.Remainder(v.Y - l.Y, 360), l.Z + Util.Remainder(v.Z - l.Z, 360))
            : new Vector3(Util.Remainder(v.X, 360), Util.Remainder(v.Y, 360), Util.Remainder(v.Z, 360));
    }
}
