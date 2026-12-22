using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using System.Threading;
using KinectMoCap;

/// OscTest <剧本.bin> <角度.bin> <端口>：剧本和角度样本由 Mac 版的 OSCSender 生成（oscseq_main.swift）。
/// 同样的输入送进 C# 的 OscSender，发出的包逐字节对照；再测耗时、出错时的表现和多线程。
static class OscTest
{
    static int failures;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "  通过  " : "  不对  ") + what); if (!ok) failures++; }

    static Socket Listen(int port)
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveBufferSize = 1 << 22 };
        s.Bind(new IPEndPoint(IPAddress.Loopback, port)); s.Blocking = false; return s;
    }
    static readonly byte[] buf = new byte[65536];
    static List<byte[]> Drain(Socket s)
    {
        var r = new List<byte[]>(); int miss = 0;
        while (miss < 3)
        {
            SocketError e; int n = s.Available > 0 ? s.Receive(buf, 0, buf.Length, SocketFlags.None, out e) : 0;
            if (n > 0) { var p = new byte[n]; Array.Copy(buf, p, n); r.Add(p); miss = 0; } else { miss++; Thread.Sleep(1); }
        }
        return r;
    }

    /// 拆开一个包：每条消息的地址和数值；格式不对返回 null
    static List<KeyValuePair<string, float>> Parse(byte[] p)
    {
        var r = new List<KeyValuePair<string, float>>();
        if (p.Length < 16 || Encoding.ASCII.GetString(p, 0, 8) != "#bundle\0" || p[15] != 1) return null;
        int o = 16;
        while (o < p.Length)
        {
            if (o + 4 > p.Length) return null;
            int n = p[o] << 24 | p[o + 1] << 16 | p[o + 2] << 8 | p[o + 3]; o += 4;
            if (n <= 0 || o + n > p.Length || p[o] != '/') return null;
            int e = Array.IndexOf(p, (byte)0, o); string a = Encoding.UTF8.GetString(p, o, e - o);
            int t = o + ((e - o) / 4 + 1) * 4;
            if (p[t] != ',' || p[t + 1] != 'f' || t + 8 != o + n) return null;
            r.Add(new KeyValuePair<string, float>(a, BitConverter.ToSingle(new[] { p[t + 7], p[t + 6], p[t + 5], p[t + 4] }, 0)));
            o += n;
        }
        return r;
    }

    static Body ReadBody(BinaryReader r)
    {
        if (r.ReadByte() == 0) return null;
        var b = new Body { TrackingId = r.ReadInt32(), HandLeft = (Hand)r.ReadInt32(), HandRight = (Hand)r.ReadInt32() };
        for (int k = 0; k < K2.Joints; k++)
        {
            b.Joints[k].Position = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            b.Joints[k].Orientation = new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            b.Joints[k].State = (Seen)r.ReadInt32();
        }
        return b;
    }
    static Avatars ReadAvatars(BinaryReader r, out double time)
    {
        time = r.ReadDouble(); var a = new Avatars { Ratio = (Ratio)r.ReadInt32(), Upper = r.ReadInt32(), Lower = r.ReadInt32() };
        bool floor = r.ReadByte() != 0; var f = new Vector4(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()); a.Floor = floor ? f : (Vector4?)null;
        for (int i = 0; i < 3; i++) a.Shift[i] = new Vector2(r.ReadSingle(), r.ReadSingle());
        a.Own[0] = ReadBody(r); a.Own[1] = ReadBody(r); a.Shared = ReadBody(r);
        return a;
    }

    static uint Bits(float v) => BitConverter.ToUInt32(BitConverter.GetBytes(v), 0);
    static long Ulps(float a, float b) { int x = (int)Bits(a), y = (int)Bits(b); if (x < 0) x = int.MinValue - x; if (y < 0) y = int.MinValue - y; return Math.Abs((long)x - y); }

    static void Main(string[] args)
    {
        Angles(args[1]);
        Script(args[0], int.Parse(args[2]));
        Speed(int.Parse(args[2]) + 1);
        Trouble(int.Parse(args[2]) + 2);
        Threads(int.Parse(args[2]) + 3);
        Console.WriteLine(failures == 0 ? "全部通过" : failures + " 项不对");
    }

    // ───── 角度换算：和 Mac 版的 OSCSender.degrees 逐位比较 ─────
    static void Angles(string path)
    {
        Console.WriteLine("角度换算（Mac 版随机生成的四元数）");
        var r = new BinaryReader(File.OpenRead(path)); int n = r.ReadInt32(), bad = 0, badEuler = 0; long worstUlp = 0; float worstDeg = 0;
        for (int k = 0; k < n; k++)
        {
            var q = new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()); bool has = r.ReadByte() != 0;
            var l = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()); var e = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            for (int i = 0; i < 11; i++) r.ReadSingle();
            Vector3 c = q.Length() > 0.5f ? OscSender.Degrees(q, has ? l : (Vector3?)null) : Vector3.Zero;
            bool same = Bits(c.X) == Bits(e.X) && Bits(c.Y) == Bits(e.Y) && Bits(c.Z) == Bits(e.Z);
            if (!same)
            {
                badEuler++; float dd = Math.Max(Math.Abs(c.X - e.X), Math.Max(Math.Abs(c.Y - e.Y), Math.Abs(c.Z - e.Z)));
                worstDeg = Math.Max(worstDeg, dd); worstUlp = Math.Max(worstUlp, Math.Max(Ulps(c.X, e.X), Math.Max(Ulps(c.Y, e.Y), Ulps(c.Z, e.Z))));
                if (dd > 0.001f && bad++ < 5) Console.WriteLine($"    第 {k} 个：Mac {e}，这里 {c}");
            }
        }
        Console.WriteLine($"  {n} 个样本，{badEuler} 个不是逐位相同（{100.0 * badEuler / n:0.000}%），最多差 {worstDeg:0.000000}°，{worstUlp} 个最小单位");
        Check(bad == 0, "角度最多差 0.001°");
    }

    // ───── 剧本：每一步发出的包逐字节比较 ─────
    static void Script(string path, int port)
    {
        Console.WriteLine("剧本对照");
        var rx = Listen(port); var osc = new OscSender(); var r = new BinaryReader(File.OpenRead(path));
        int steps = 0, packets = 0, same = 0, nearly = 0, countBad = 0, shown = 0; float worst = 0; var sw = new List<double>(); var odd = new Dictionary<string, int>();
        while (r.BaseStream.Position < r.BaseStream.Length)
        {
            char op = (char)r.ReadByte();
            switch (op)
            {
                case 'A': bool on = r.ReadByte() != 0; osc.Aim(on ? new OscTarget("127.0.0.1", port) : (OscTarget?)null); Thread.Sleep(300); break;
                case 'H': osc.Hold(); break;
                case 'R': osc.Rest(); break;
                case 'L': osc.LookUp(); Thread.Sleep(200); break;
                case 'W': Thread.Sleep(r.ReadInt32()); continue;
                case 'F': { double t; Avatars a = ReadAvatars(r, out t); long c0 = Stopwatch.GetTimestamp(); osc.Send(a, t); sw.Add((Stopwatch.GetTimestamp() - c0) * 1e6 / Stopwatch.Frequency); break; }
                default: throw new Exception("剧本格式不对 " + op);
            }
            steps++;
            int m = r.ReadInt32(); var want = new List<byte[]>(); for (int i = 0; i < m; i++) want.Add(r.ReadBytes(r.ReadInt32()));
            List<byte[]> got = Drain(rx);
            if (got.Count != want.Count) { countBad++; if (shown++ < 8) Console.WriteLine($"    第 {steps} 步（{op}）：Mac 发了 {want.Count} 包，这里 {got.Count} 包"); continue; }
            for (int i = 0; i < m; i++)
            {
                packets++;
                if (StructuralEq(want[i], got[i])) { same++; continue; }
                var pw = Parse(want[i]); var pg = Parse(got[i]);
                if (pg == null || pw == null || pw.Count != pg.Count) { if (shown++ < 8) Console.WriteLine($"    第 {steps} 步第 {i} 包：结构不同"); continue; }
                bool close = true;
                for (int j = 0; j < pw.Count; j++)
                    if (pw[j].Key != pg[j].Key || Bits(pw[j].Value) != Bits(pg[j].Value))
                    {
                        string key = pw[j].Key.Substring(pw[j].Key.IndexOf(':') + 1); odd[key] = (odd.ContainsKey(key) ? odd[key] : 0) + 1;
                        float dv = Math.Abs(pw[j].Value - pg[j].Value); worst = Math.Max(worst, dv);
                        bool angle = pw[j].Key == pg[j].Key && (key == "rx" || key == "ry" || key == "rz") && dv <= 0.001f;
                        close &= angle;
                        if (!angle && shown++ < 8) Console.WriteLine($"    第 {steps} 步（{op}）{pw[j].Key}：Mac {pw[j].Value:R}，这里 {pg[j].Key} {pg[j].Value:R}");
                    }
                if (close) nearly++;
            }
        }
        rx.Close(); osc.Aim(null);
        var keys = new List<string>(); foreach (var kv in odd) keys.Add(kv.Key + " " + kv.Value + " 次");
        Console.WriteLine($"  {steps} 步，{packets} 个包，{same} 个逐字节相同，{nearly} 个只有角度差最后一位（最多差 {worst:0.0000000}°）；包数对不上的步 {countBad}；不同的数值：{(keys.Count == 0 ? "无" : string.Join("，", keys))}");
        sw.Sort(); Console.WriteLine($"  剧本里每次 Send 中位 {sw[sw.Count / 2]:0.0} 微秒，最慢 {sw[sw.Count - 1]:0.0} 微秒（第一次含 JIT）");
        Check(countBad == 0 && same + nearly == packets, "和 Mac 版逐字节相同（角度允许差 Mac 的 asinf、atan2f 舍入造成的最后一位）");
    }
    static bool StructuralEq(byte[] a, byte[] b) { if (a.Length != b.Length) return false; for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false; return true; }

    static Avatars Full(int i)
    {
        var a = new Avatars { Floor = new Vector4(0, 1, 0, 1) };
        for (int s = 0; s < 3; s++)
        {
            var b = new Body { TrackingId = s + 1 };
            for (int k = 0; k < K2.Joints; k++)
                b.Joints[k] = new Joint { Position = new Vector3(s + 0.01f * k, 1 + 0.001f * i, 2.5f), Orientation = Quaternion.Normalize(new Quaternion(0.1f * k, 0.01f * i, 0.3f, 1)), State = Seen.Tracked };
            if (s < 2) a.Own[s] = b; else a.Shared = b;
        }
        return a;
    }

    static Func<long> allocated = MakeCounter();
    static Func<long> MakeCounter()
    {
        var m = typeof(GC).GetMethod("GetAllocatedBytesForCurrentThread");
        return m == null ? (Func<long>)(() => 0) : () => (long)m.Invoke(null, null);
    }

    // ───── 速度和内存 ─────
    static void Speed(int port)
    {
        Console.WriteLine("速度");
        var rx = Listen(port); var osc = new OscSender(); osc.Aim(new OscTarget("127.0.0.1", port)); Thread.Sleep(300);
        var frames = new Avatars[300]; for (int i = 0; i < frames.Length; i++) frames[i] = Full(i);
        for (int i = 0; i < 300; i++) osc.Send(frames[i], i / 30.0);
        Drain(rx);
        var t = new List<double>(3000); int sentBefore = osc.Sent; long before = allocated();
        for (int i = 0; i < 3000; i++)
        {
            long c0 = Stopwatch.GetTimestamp(); osc.Send(frames[i % 300], 10 + i / 30.0); t.Add((Stopwatch.GetTimestamp() - c0) * 1e6 / Stopwatch.Frequency);
            SocketError e; while (rx.Available > 0) rx.Receive(buf, 0, buf.Length, SocketFlags.None, out e);       // 收下扔掉，不分配内存
        }
        long bytes = allocated() - before; int sent = osc.Sent - sentBefore;
        t.Sort(); Console.WriteLine($"  三个 avatar 都在：每次 Send 中位 {t[t.Count / 2]:0.0} 微秒，p99 {t[t.Count * 99 / 100]:0.0} 微秒，最慢 {t[t.Count - 1]:0.0} 微秒；每帧 {sent / 3000.0:0.0} 包；每帧分配 {bytes / 3000.0:0} 字节");
        Check(t[t.Count / 2] < 300, "每帧 300 微秒以内");
        Check(bytes / 3000.0 < 256, "每帧分配不到 256 字节");
        osc.Aim(null); rx.Close();
    }

    static string WaitTrouble(OscSender o) { for (int i = 0; i < 60 && o.Trouble == null; i++) Thread.Sleep(50); return o.Trouble; }

    // ───── 出错时 ─────
    static void Trouble(int port)
    {
        Console.WriteLine("出错时");
        var osc = new OscSender();
        osc.Aim(new OscTarget(new string('x', 300), port)); string a = WaitTrouble(osc);
        Console.WriteLine("    主机名不合法：" + a); Check(a != null && a.StartsWith("找不到"), "主机名查不到时提示改填 IP 地址");
        osc.Aim(new OscTarget("198.18.0.7", port)); string b = WaitTrouble(osc);
        Check(b != null && b.StartsWith("找不到"), "代理软件给的 198.18 假地址当作查不到");
        osc.Send(Full(0), 0); osc.Hold(); osc.Rest(); Check(osc.Sent == 0, "查不到地址时什么都不发");

        var rx = Listen(port);
        osc.Aim(new OscTarget("localhost", port)); Thread.Sleep(400); osc.Send(Full(0), 0);
        var got = Drain(rx); Check(got.Count > 0 && osc.Trouble == null, "localhost 走 IPv4（收到 " + got.Count + " 包）");
        rx.Close();

        // 端口没有人接收（TouchDesigner 还没打开）：不报错、不抛异常，打开后马上能收到
        int thrown = 0; osc.Aim(new OscTarget("127.0.0.1", port)); Thread.Sleep(300);
        for (int i = 0; i < 300; i++) try { osc.Send(Full(i), 1 + i / 30.0); if (i % 30 == 0) { osc.Hold(); osc.Rest(); } Thread.Sleep(1); } catch (Exception) { thrown++; }
        Console.WriteLine($"    端口没开：已发 {osc.Sent} 包，问题：{osc.Trouble ?? "无"}");
        Check(thrown == 0 && osc.Trouble == null, "端口没开时不报错");
        rx = Listen(port); Thread.Sleep(50);
        osc.Send(Full(1), 20); osc.Send(Full(2), 20.04);
        got = Drain(rx); Check(got.Count > 0, "接收端后来打开也能收到（" + got.Count + " 包）");
        rx.Close(); osc.Aim(null);
        Check(osc.Current == null, "停止发送后 Current 为 null");
    }

    // ───── 多线程 ─────
    static void Threads(int port)
    {
        Console.WriteLine("多线程");
        var rx = Listen(port); var osc = new OscSender(); var target = new OscTarget("127.0.0.1", port); osc.Aim(target); Thread.Sleep(300);
        int errors = 0, malformed = 0, received = 0; bool stop = false; var frames = new Avatars[60]; for (int i = 0; i < 60; i++) frames[i] = Full(i);
        var sender = new Thread(() => { int i = 0; while (!Volatile.Read(ref stop)) { try { osc.Send(frames[i % 60], i / 30.0); } catch (Exception) { Interlocked.Increment(ref errors); } i++; Thread.SpinWait(2000); } });
        var ui = new Thread(() =>
        {
            int k = 0;
            while (!Volatile.Read(ref stop))
            {
                try
                {
                    switch (k++ % 7) { case 0: osc.Aim(null); break; case 1: osc.Aim(target); break; case 2: osc.Hold(); break; case 3: osc.Rest(); break; case 4: osc.LookUp(); break; default: var c = osc.Current; var t = osc.Trouble; int s = osc.Sent; break; }
                }
                catch (Exception) { Interlocked.Increment(ref errors); }
                Thread.Sleep(3);
            }
        });
        var listen = new Thread(() => { while (!Volatile.Read(ref stop)) { foreach (var p in Drain(rx)) { received++; if (Parse(p) == null) malformed++; } } });
        sender.Start(); ui.Start(); listen.Start(); Thread.Sleep(3000); Volatile.Write(ref stop, true); sender.Join(); ui.Join(); listen.Join();
        Console.WriteLine($"    3 秒：收到 {received} 包，格式不对 {malformed} 包，异常 {errors} 次");
        Check(errors == 0 && malformed == 0 && received > 100, "发送线程和界面线程同时用（中途反复停止、重新开始）");
        osc.Aim(null); rx.Close();
    }
}
