using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Threading;
using KinectMoCap;

/// 录制和回放的测试。只读用户的录制，写的东西都放在给定的文件夹里。
///   joints  <录制> <输出.txt>              随机 100 帧的骨架写出来，交给 record_joints.py 和 python 的 json 对比
///   record  <录制> <放新录制的文件夹>        从回放数据喂给录制 5 秒，再用回放打开，逐帧比较
///   text    <输出文件夹>                    随机骨架写成 bodies.jsonl / bodies.csv，交给 Swift 的 Recorder.text 对比
///   full    <小磁盘上的文件夹>              写到磁盘满
///   gone    <可以拔掉的磁盘上的文件夹>        录制中磁盘被拔掉（由外面的脚本拔）
///   vanish  <文件夹>                        录制中文件夹被删掉
///   slow    <文件夹>                        JPEG 很慢、写盘跟不上
///   stopload <文件夹>                       很忙的时候停止
///   seek    <录制>                          跳转、单步、暂停乱按 10 秒
///   broken  <一次录制> <文件夹>              录到一半断电：文件被截断、没有最后的 session.json；中途设备时钟重新开始
///   mac     <Mac 录的文件夹> <输出.txt>      打开 Mac 版录的文件夹，骨架交给 python 对比
///   big     <录制> <文件夹>                 做一个 10 分钟、每帧 6 个人的假录制（大文件是稀疏的），看打开要多久
static class RecordTest
{
    static readonly CultureInfo inv = CultureInfo.InvariantCulture;
    static readonly IJpeg jpeg = new TestJpeg();
    static int failures;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "  通过  " : "  不对  ") + what); if (!ok) failures++; }
    static string Bits(float v) => BitConverter.ToUInt32(BitConverter.GetBytes(v), 0).ToString("x8", inv);
    static string Bits(double v) => BitConverter.ToUInt64(BitConverter.GetBytes(v), 0).ToString("x16", inv);

    static int Main(string[] a)
    {
        switch (a[0])
        {
            case "joints": Joints(a[1], a[2]); break;
            case "record": Record(a[1], a[2]); break;
            case "text": TextCase(a[1]); break;
            case "full": case "gone": case "vanish": Trouble(a[0], a[1]); break;
            case "slow": Slow(a[1]); break;
            case "fat": Fat(a[1]); break;
            case "stopload": StopLoad(a[1]); break;
            case "seek": Seek(a[1], a.Length > 2 ? int.Parse(a[2]) : 5); break;
            case "big": Big(a[1], a[2]); break;
            case "broken": Broken(a[1], a[2]); break;
            case "mac": Mac(a[1], a[2]); break;
            default: Console.WriteLine("不认识 " + a[0]); return 2;
        }
        Console.WriteLine(failures == 0 ? "全部通过" : failures + " 项不对");
        return failures == 0 ? 0 : 1;
    }

    // ───────────── 读骨架 ─────────────

    static void Dump(StringBuilder o, int i, Frame f)
    {
        o.Append("F ").Append(i).Append(' ').Append(f.DepthTicks).Append(' ').Append(f.Floor.HasValue ? string.Join(",", new[] { f.Floor.Value.X, f.Floor.Value.Y, f.Floor.Value.Z, f.Floor.Value.W }.Select(Bits)) : "-").Append(' ').Append(f.Bodies.Count).Append('\n');
        foreach (RawBody b in f.Bodies)
        {
            o.Append("B ").Append(b.Id).Append(' ').Append(b.Seat).Append(' ').Append((int)b.HandLeft).Append(' ').Append(b.HandLeftConfidence).Append(' ').Append((int)b.HandRight).Append(' ').Append(b.HandRightConfidence)
             .Append(' ').Append(Bits(b.Lean.X)).Append(' ').Append(Bits(b.Lean.Y)).Append(' ').Append(b.ClippedEdges).Append('\n');
            for (int k = 0; k < K2.Joints; k++)
            {
                Vector3 p = b.Position[k]; Quaternion q = b.Orientation[k];
                o.Append("J ").Append(k).Append(' ').Append((int)b.State[k]).Append(' ').Append(string.Join(" ", new[] { p.X, p.Y, p.Z, q.X, q.Y, q.Z, q.W }.Select(Bits))).Append('\n');
            }
        }
    }

    static void Joints(string rec, string output)
    {
        var w = System.Diagnostics.Stopwatch.StartNew(); var p = new Playback(rec, jpeg); double open = w.Elapsed.TotalMilliseconds;
        Console.WriteLine($"打开 {open:0} ms，{p.Count} 个深度帧，{p.Duration:0.00} 秒，标定 {(p.Calibration == null ? "没有" : p.Calibration.Serial + " " + p.Calibration.Firmware)}");
        Check(open < 1000, "打开不到 1 秒");
        var r = new Random(7); var o = new StringBuilder(); var times = new List<double>(); int people = 0;
        for (int n = 0; n < 100; n++)
        {
            int i = r.Next(p.Count); w.Restart(); Frame f = p.Read(i); times.Add(w.Elapsed.TotalMilliseconds);
            Dump(o, i, f); people += f.Bodies.Count;
            if (n == 0) Check(f.Depth != null && f.Infrared != null && f.BodyIndex != null && f.Color != null, "第一帧有深度、红外、人体分割、彩色");
            f.Dispose();
        }
        File.WriteAllText(output, o.ToString());
        times.Sort();
        Console.WriteLine($"随机读一帧（含解码彩色）：中位 {times[50]:0.0} ms，最慢 {times[99]:0.0} ms；100 帧里共 {people} 人");
    }

    // ───────────── 录制再回放 ─────────────

    static Body ToBody(RawBody r, int slot)
    {
        var b = new Body { TrackingId = (int)(r.Id & 0x7FFFFFFF), Slot = slot, Index = r.Seat, HandLeft = r.HandLeft, HandRight = r.HandRight, HandLeftConfidence = r.HandLeftConfidence,
            HandRightConfidence = r.HandRightConfidence, Lean = r.Lean, ClippedEdges = r.ClippedEdges, Confidence = 1 };
        for (int k = 0; k < K2.Joints; k++)
        {
            Vector3 p = r.Position[k]; b.Joints[k].Position = p; b.Joints[k].State = r.State[k]; b.Joints[k].Orientation = r.Orientation[k];
            b.Joints[k].Color = new Vector2(960 + 1050 * p.X / p.Z, 540 - 1050 * p.Y / p.Z); b.Joints[k].Depth = new Vector2(256 + 366 * p.X / p.Z, 212 - 366 * p.Y / p.Z);
            b.Joints[k].Confidence = r.State[k] == Seen.Tracked ? 0.97f : 0.4f;
        }
        return b;
    }

    /// 像 Kinect 来源一样把一帧交给录制：彩色有新的才给，深度每帧都给，再给处理结果
    sealed class Feeder
    {
        readonly Recorder rec; uint lastColor, colorSeq; public int Colors;
        public Feeder(Recorder r) { rec = r; }
        public void Feed(Frame f, uint seq)
        {
            double now = Clock.Now;
            if (f.Color != null && f.ColorTicks != lastColor) { rec.Color(f.Color, new RawMeta { Ticks = f.ColorTicks, Sequence = colorSeq++, Time = now, Exposure = f.Exposure, Gain = f.Gain, Gamma = f.Gamma }); lastColor = f.ColorTicks; Colors++; }
            rec.Depth(f.Depth, f.Infrared, f.BodyIndex, SdkBodies.Line(f.DepthTicks, f.DepthTicks, f.Floor, f.Bodies), new RawMeta { Ticks = f.DepthTicks, Sequence = seq, Time = now });
            f.Time = now; var t = new TrackedFrame(f) { Floor = f.Floor };
            for (int k = 0; k < f.Bodies.Count; k++) t.Bodies.Add(ToBody(f.Bodies[k], k < 2 ? k : -1));
            var av = new Avatars { Ratio = Ratio.TwoToThree, Shared = t.Bodies.Count > 0 ? t.Bodies[0].Copy() : null, Upper = 0, Lower = 1 };
            ColorImage canvas = f.Color != null ? f.Color.Keep() : ColorImage.Rent();
            rec.Tracked(t, av, canvas); canvas.Release();
        }
    }

    static bool Same(ushort[] a, ushort[] b) => a == null ? b == null : b != null && a.SequenceEqual(b);
    static bool Same(byte[] a, byte[] b) => a == null ? b == null : b != null && a.SequenceEqual(b);
    static bool Same(RawBody a, RawBody b)
    {
        bool ok = a.Id == b.Id && a.Seat == b.Seat && a.HandLeft == b.HandLeft && a.HandRight == b.HandRight && a.HandLeftConfidence == b.HandLeftConfidence && a.HandRightConfidence == b.HandRightConfidence
            && Bits(a.Lean.X) == Bits(b.Lean.X) && Bits(a.Lean.Y) == Bits(b.Lean.Y) && a.ClippedEdges == b.ClippedEdges;
        for (int k = 0; k < K2.Joints && ok; k++)
            ok = a.State[k] == b.State[k] && Bits(a.Position[k].X) == Bits(b.Position[k].X) && Bits(a.Position[k].Y) == Bits(b.Position[k].Y) && Bits(a.Position[k].Z) == Bits(b.Position[k].Z)
                && Bits(a.Orientation[k].X) == Bits(b.Orientation[k].X) && Bits(a.Orientation[k].Y) == Bits(b.Orientation[k].Y) && Bits(a.Orientation[k].Z) == Bits(b.Orientation[k].Z) && Bits(a.Orientation[k].W) == Bits(b.Orientation[k].W);
        return ok;
    }
    static double PixelDiff(ColorImage a, ColorImage b)
    {
        long sum = 0; byte[] x = a.Pixels, y = b.Pixels;
        for (int i = 0; i < x.Length; i += 4) sum += Math.Abs(x[i] - y[i]) + Math.Abs(x[i + 1] - y[i + 1]) + Math.Abs(x[i + 2] - y[i + 2]);
        return sum / (x.Length / 4 * 3.0);
    }

    static void Record(string rec, string root)
    {
        Directory.CreateDirectory(root);
        var src = new Playback(rec, jpeg); const int first = 1200, n = 150; TestVideo video = null;
        var r = new Recorder(root, src.Calibration, src.Title, RecordScope.Everything, jpeg, path => video = new TestVideo(path));
        var feed = new Feeder(r); double t0 = Clock.Now, slowest = 0;
        for (int k = 0; k < n; k++)
        {
            while (Clock.Now < t0 + k / 30.0) Thread.Sleep(1);
            Frame f = src.Read(first + k); double began = Clock.Now; feed.Feed(f, (uint)k); slowest = Math.Max(slowest, Clock.Now - began); f.Dispose();
            if (k == 60)
            {
                // 每秒至少写进磁盘一次：两秒时，一秒以前的骨架行应该已经在文件里了（缓冲有 1 MB，不主动写的话一行都看不到）
                long sdk = new FileInfo(Path.Combine(r.Folder, RecFile.SdkBodies)).Length, one = File.ReadAllLines(Path.Combine(rec, RecFile.SdkBodies)).Skip(first).First().Length;
                Check(sdk >= one * 25, $"两秒时 sdk_bodies.jsonl 已经有 {sdk / one} 行在磁盘上");
            }
            if (k == 75) { var w = System.Diagnostics.Stopwatch.StartNew(); for (int i = 0; i < 1000; i++) { RecordStats st = r.Status; } Console.WriteLine($"读 1000 次状态 {w.Elapsed.TotalMilliseconds:0.0} ms"); }
        }
        double before = Clock.Now; RecordStats done = r.Stop(); double stopping = Clock.Now - before;
        Console.WriteLine($"新录制 {r.Folder}：{done.Seconds:0.00} 秒，彩色 {done.ColorFrames}，深度 {done.DepthFrames}，骨架 {done.BodyFrames}，视频 {done.VideoFrames}，丢 {done.Dropped}，缺 {done.Gaps}，{done.Bytes / 1e6:0.0} MB；喂一帧最慢 {slowest * 1000:0.0} ms，停止等了 {stopping * 1000:0} ms");
        Check(done.Error == null && done.VideoError == null, "没有出错");
        Check(done.ColorFrames == feed.Colors && done.DepthFrames == n && done.BodyFrames == n && done.Dropped == 0 && done.Gaps == 0, "每一帧都写进去了");
        Check(video != null && video.Closed && video.Count == n, "视频收到每一帧并且收了尾");
        RecordStats again = r.Stop(); Check(again.ColorFrames == done.ColorFrames && again.Seconds == done.Seconds, "再停一次没关系");

        // session.json
        object s = Json.Parse(File.ReadAllText(Path.Combine(r.Folder, RecFile.Session)));
        Check(Json.Get(s, "complete") is bool && (bool)Json.Get(s, "complete") && Json.Str(Json.Get(s, "scope")) == "everything" && Json.Num(Json.Get(Json.Get(s, "stats"), "depthFrames")) == n, "session.json 写完整了");
        Calibration c0 = src.Calibration, c1 = CalibrationFile.Load(Json.Get(s, "calibration"));
        bool cal = c1 != null && c0.Fx == c1.Fx && c0.Fy == c1.Fy && c0.Cx == c1.Cx && c0.Cy == c1.Cy && c0.K1 == c1.K1 && c0.K2_ == c1.K2_ && c0.K3 == c1.K3 && c0.P1 == c1.P1 && c0.P2 == c1.P2
            && c0.CFx == c1.CFx && c0.CFy == c1.CFy && c0.CCx == c1.CCx && c0.CCy == c1.CCy && c0.ShiftD == c1.ShiftD && c0.ShiftM == c1.ShiftM && c0.Mx.SequenceEqual(c1.Mx) && c0.My.SequenceEqual(c1.My)
            && c0.Serial == c1.Serial && c0.Firmware == c1.Firmware && c0.Mirrored == c1.Mirrored;
        Check(cal, "标定原样存进 session.json 又读出来");
        byte[] raw = File.ReadAllBytes(Path.Combine(r.Folder, RecFile.Session)); string text = Encoding.UTF8.GetString(raw);
        Check(raw[0] == '{' && !text.Contains("\r") && !File.Exists(Path.Combine(r.Folder, RecFile.Session + ".tmp")), "UTF-8 无 BOM、只用 \\n、没有留下临时文件");
        foreach (string name in new[] { RecFile.ColorIndex, RecFile.DepthIndex, RecFile.IndexIndex, RecFile.BodiesCsv, RecFile.Bodies, RecFile.SdkBodies })
        {
            byte[] b = File.ReadAllBytes(Path.Combine(r.Folder, name));
            Check(b.Length > 0 && b[0] != 0xEF && Array.IndexOf(b, (byte)'\r') < 0 && b[b.Length - 1] == '\n', name + " 是 UTF-8 无 BOM，以 \\n 结尾");
        }

        // 用回放打开，逐帧比较
        var back = new Playback(r.Folder, jpeg);
        Check(back.Count == n, $"回放有 {back.Count} 帧");
        int depthOk = 0, irOk = 0, indexOk = 0, bodyOk = 0, floorOk = 0, colorOk = 0; double worst = 0;
        for (int k = 0; k < Math.Min(n, back.Count); k++)
        {
            Frame f = src.Read(first + k), g = back.Read(k);
            if (Same(f.Depth, g.Depth) && f.DepthTicks == g.DepthTicks) depthOk++;
            if (Same(f.Infrared, g.Infrared)) irOk++;
            if (Same(f.BodyIndex, g.BodyIndex)) indexOk++;
            if (f.Bodies.Count == g.Bodies.Count && f.Bodies.Zip(g.Bodies, Same).All(x => x)) bodyOk++;
            if (f.Floor.Equals(g.Floor)) floorOk++;
            if (f.Color != null && g.Color != null && f.ColorTicks == g.ColorTicks) { double d = PixelDiff(f.Color, g.Color); worst = Math.Max(worst, d); if (d < 3) colorOk++; }
            f.Dispose(); g.Dispose();
        }
        Check(depthOk == n && irOk == n && indexOk == n, $"深度 {depthOk}、红外 {irOk}、人体分割 {indexOk} 帧完全相同");
        Check(bodyOk == n && floorOk == n, $"微软骨架 {bodyOk} 帧、地面 {floorOk} 帧完全相同");
        Check(colorOk == n, $"彩色 {colorOk} 帧相近（每个颜色平均差最多 {worst:0.00} / 255）");
        // 微软骨架那一行的文字：除了 bodyTicks（这里没有）以外应该和原来的一字不差
        var original = File.ReadAllLines(Path.Combine(rec, RecFile.SdkBodies)).ToDictionary(l => Field(l, "depthTicks"), l => l.Substring(l.IndexOf(",\"depthTicks\"", StringComparison.Ordinal)));
        int sameText = 0, lines = 0;
        foreach (string l in File.ReadAllLines(Path.Combine(r.Folder, RecFile.SdkBodies))) { lines++; string o; if (original.TryGetValue(Field(l, "depthTicks"), out o) && o == l.Substring(l.IndexOf(",\"depthTicks\"", StringComparison.Ordinal))) sameText++; }
        Check(sameText == lines && lines == n, $"sdk_bodies.jsonl {sameText}/{lines} 行文字和原来相同");
        string[] csv = File.ReadAllLines(Path.Combine(r.Folder, RecFile.BodiesCsv));
        Check(csv[0] == Recorder.Columns && csv.Skip(1).All(l => l.Split(',').Length == 14 + 25 * 12), "bodies.csv 表头和列数对");

        // 只录骨骼的不能回放
        var sk = new Recorder(root, src.Calibration, src.Title, RecordScope.Skeleton, jpeg, null); var fs = new Feeder(sk);
        for (int k = 0; k < 10; k++) { Frame f = src.Read(first + k); fs.Feed(f, (uint)k); f.Dispose(); }
        RecordStats ss = sk.Stop();
        string why = null; try { new Playback(sk.Folder, jpeg); } catch (Exception e) { why = e.Message; }
        Check(ss.BodyFrames == 10 && ss.DepthFrames == 0 && !File.Exists(Path.Combine(sk.Folder, RecFile.Depth)) && File.ReadAllLines(Path.Combine(sk.Folder, RecFile.SdkBodies)).Length == 10, "只录骨骼：有骨骼两种文件，没有原始数据");
        Check(why != null && why.StartsWith("这次录制只存了骨骼和画面"), "只录骨骼的回放时说：" + why);
        why = null; try { new Playback(root, jpeg); } catch (Exception e) { why = e.Message; }
        Check(why.StartsWith("这个文件夹不是一次录制。"), "不是录制的文件夹：" + why);
        File.WriteAllText(Path.Combine(root, "last.txt"), r.Folder + "\n" + sk.Folder + "\n");
    }
    static string Field(string line, string key) { int i = line.IndexOf("\"" + key + "\":", StringComparison.Ordinal) + key.Length + 3, e = line.IndexOfAny(new[] { ',', '}' }, i); return line.Substring(i, e - i); }

    // ───────────── 骨架的文字，和 Swift 对比 ─────────────

    static void TextCase(string dir)
    {
        Directory.CreateDirectory(dir); var r = new Random(3); var input = new StringBuilder(); var json = new StringBuilder(); var rows = new StringBuilder();
        float[] tricky = { 0, -0f, 0.00005f, -0.00005f, 0.00015f, 1.00005f, -0.00001f, 0.49995f, 2.5e-5f, 123.45675f, -1e-9f, 0.125f, 0.0625f, 1919.95f, -0.05f, 0.005f, 0.015f, 0.025f, 1e7f, 3.4e9f };
        Func<float> any = () =>
        {
            int k = r.Next(20);
            if (k == 0) return float.NaN;
            if (k == 1) return float.PositiveInfinity;
            if (k < 6) return tricky[r.Next(tricky.Length)];
            if (k < 9) return (float)Math.Round((r.NextDouble() * 2 - 1) * 3, r.Next(2, 7));
            return (float)((r.NextDouble() * 2 - 1) * Math.Pow(10, r.Next(-6, 4)));
        };
        Action<Body> describe = b =>
        {
            input.Append("B ").Append(b.TrackingId).Append(' ').Append(b.Slot).Append(' ').Append(b.Index).Append(' ').Append((int)b.HandLeft).Append(' ').Append((int)b.HandRight).Append(' ').Append(Bits(b.HandLeftConfidence))
                .Append(' ').Append(Bits(b.HandRightConfidence)).Append(' ').Append(Bits(b.Lean.X)).Append(' ').Append(Bits(b.Lean.Y)).Append(' ').Append(b.ClippedEdges);
            foreach (Joint j in b.Joints) foreach (string v in new[] { Bits(j.Position.X), Bits(j.Position.Y), Bits(j.Position.Z), Bits(j.Orientation.X), Bits(j.Orientation.Y), Bits(j.Orientation.Z), Bits(j.Orientation.W),
                Bits(j.Color.X), Bits(j.Color.Y), Bits(j.Depth.X), Bits(j.Depth.Y), Bits(j.Confidence), ((int)j.State).ToString(inv) }) input.Append(' ').Append(v);
            input.Append('\n');
        };
        Func<int, Body> body = slot =>
        {
            var b = new Body { TrackingId = r.Next(1, 1 << 30), Slot = slot, Index = r.Next(6), HandLeft = (Hand)r.Next(5), HandRight = (Hand)r.Next(5), HandLeftConfidence = any(), HandRightConfidence = any(), Lean = new Vector2(any(), any()), ClippedEdges = r.Next(16) };
            for (int k = 0; k < K2.Joints; k++)
            {
                b.Joints[k].Position = new Vector3(any(), any(), any()); b.Joints[k].Orientation = new Quaternion(any(), any(), any(), any());
                b.Joints[k].Color = new Vector2(any() * 500, any() * 500); b.Joints[k].Depth = new Vector2(any(), any()); b.Joints[k].Confidence = any(); b.Joints[k].State = (Seen)r.Next(3);
            }
            return b;
        };
        for (int frame = 0; frame < 400; frame++)
        {
            double t = frame % 7 == 0 ? Math.Round(r.NextDouble() * 100, 6) + (r.Next(2) == 0 ? 5e-7 : 0) : r.NextDouble() * 1000;
            var note = new Recorder.Note { T = t, ColorTicks = (uint)r.Next(), DepthTicks = r.Next(4) == 0 ? (uint?)null : (uint)r.Next(), Floor = r.Next(3) == 0 ? (Vector4?)null : new Vector4(any(), any(), any(), any()) };
            var people = new List<Body>(); int count = r.Next(4);
            for (int k = 0; k < count; k++) people.Add(body(r.Next(3) - 1));
            var a = new Avatars { Ratio = (Ratio)r.Next(3), Upper = r.Next(2), Lower = r.Next(2) };
            if (r.Next(2) == 0) a.Shared = body(-1);
            input.Append("N ").Append(frame).Append(' ').Append(Bits(t)).Append(' ').Append(note.ColorTicks).Append(' ').Append(note.DepthTicks.HasValue ? note.DepthTicks.Value.ToString(inv) : "-").Append(' ')
                .Append(note.Floor.HasValue ? string.Join(",", new[] { note.Floor.Value.X, note.Floor.Value.Y, note.Floor.Value.Z, note.Floor.Value.W }.Select(Bits)) : "-")
                .Append(' ').Append((int)a.Ratio).Append(' ').Append(a.Upper).Append(' ').Append(a.Lower).Append(' ').Append(a.Shared == null ? 0 : 1).Append(' ').Append(count).Append('\n');
            foreach (Body b in people) describe(b);
            if (a.Shared != null) describe(a.Shared);
            var line = new StringBuilder(); Recorder.Text(line, rows, note, people, a, frame); json.Append(line).Append('\n');
        }
        File.WriteAllText(Path.Combine(dir, "in.txt"), input.ToString());
        File.WriteAllText(Path.Combine(dir, "cs.jsonl"), json.ToString()); File.WriteAllText(Path.Combine(dir, "cs.csv"), Recorder.Columns + "\n" + rows);
        Console.WriteLine("写好 400 帧");
    }

    // ───────────── 出错 ─────────────

    /// 一张假的彩色画面和一帧假的深度，不断往里喂
    static ColorImage Fake(int seed) { ColorImage c = ColorImage.Rent(); var r = new Random(seed); r.NextBytes(c.Pixels); return c; }

    static void Trouble(string kind, string root)
    {
        Directory.CreateDirectory(root);
        var r = new Recorder(root, Calibration.Standard, "测试", RecordScope.Everything, jpeg, path => new TestVideo(path));
        var depth = new ushort[K2.DepthCount]; var map = new byte[K2.DepthCount]; for (int i = 0; i < depth.Length; i++) { depth[i] = (ushort)(500 + i % 4000); map[i] = (byte)(i % 7 == 0 ? 1 : 255); }
        ColorImage image = Fake(1); double t0 = Clock.Now, slowest = 0, failedAt = -1; uint seq = 0; string line = "{\"bodyTicks\":1,\"depthTicks\":1,\"floor\":[0,0,0,0],\"bodies\":[]}";
        Console.WriteLine("录制到 " + r.Folder);
        if (kind == "gone") Console.WriteLine("READY");
        while (Clock.Now - t0 < 20)
        {
            double s = Clock.Now;
            r.Color(image, new RawMeta { Ticks = seq * 266, Sequence = seq, Time = s });
            r.Depth(depth, depth, map, line, new RawMeta { Ticks = seq * 266, Sequence = seq, Time = s });
            slowest = Math.Max(slowest, Clock.Now - s); seq++;
            if (kind == "vanish" && Clock.Now - t0 > 1 && Directory.Exists(r.Folder)) Directory.Delete(r.Folder, true);
            if (r.Status.Error != null && failedAt < 0) { failedAt = Clock.Now - t0; if (kind != "vanish") break; }
            if (kind == "vanish" && Clock.Now - t0 > 3) break;
            Thread.Sleep(kind == "full" ? 0 : 33);
        }
        // 出错以后再喂也不会卡住
        double after = Clock.Now; for (int k = 0; k < 100; k++) { r.Color(image, new RawMeta { Sequence = seq }); r.Depth(depth, depth, map, line, new RawMeta { Sequence = seq++ }); }
        double fed = (Clock.Now - after) * 1000;
        double b = Clock.Now; RecordStats st = r.Stop(); double stop = Clock.Now - b;
        Console.WriteLine($"{seq} 帧，{(failedAt < 0 ? "没有出错" : $"{failedAt:0.0} 秒时出错")}；错误：{st.Error}；彩色 {st.ColorFrames}，深度 {st.DepthFrames}，丢 {st.Dropped}；喂一帧最慢 {slowest * 1000:0.0} ms，出错后喂 100 帧共 {fed:0.0} ms，停止 {stop * 1000:0} ms");
        if (kind == "full") Check(st.Error == "磁盘已经满了", "磁盘满时说“磁盘已经满了”");
        else Check(st.Error != null && st.Error.StartsWith("硬盘可能断开了（"), "说“硬盘可能断开了（…）”");
        Check(slowest < 0.05 && fed < 50 && stop < 10, "相机那边从来不用等");
        image.Release();
        Check(Users(image) == 0, "彩色画面都还回去了");
        if (kind == "full")
        {
            object s = null; try { s = Json.Parse(File.ReadAllText(Path.Combine(r.Folder, RecFile.Session))); } catch (Exception e) { Console.WriteLine("  session.json 读不出来：" + e.Message); }
            Console.WriteLine("  session.json：complete=" + Json.Get(s, "complete") + " error=" + Json.Get(s, "error"));
            Check(s != null, "磁盘满时 session.json 仍是完整的 JSON");
        }
    }
    /// fat <FAT32 格式的盘上的文件夹>：一个文件到 4 GB 时要说清楚原因
    static void Fat(string root)
    {
        var r = new Recorder(root, Calibration.Standard, "测试", RecordScope.Everything, jpeg, null); var depth = new ushort[K2.DepthCount]; uint n = 0;
        typeof(Recorder).GetField("fat", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(r, true);      // Windows 上由盘的格式决定，Mac 上查不到
        // 先把深度文件的位置挪到离 4 GB 只差 3 MB 的地方，省得真的写那么多
        object a = typeof(Recorder).GetField("depth", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(r); var f = (FileStream)a.GetType().GetField("f", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(a);
        long at = uint.MaxValue - (3L << 20); f.SetLength(at); f.Position = at; a.GetType().GetField("Offset").SetValue(a, at);
        double t0 = Clock.Now; while (r.Status.Error == null && Clock.Now - t0 < 60) { r.Depth(depth, depth, null, null, new RawMeta { Ticks = n * 266, Sequence = n++, Time = Clock.Now }); Thread.Sleep(20); }
        RecordStats s = r.Stop(); Console.WriteLine("  " + n + " 帧后停下：" + s.Error); Check(s.Error != null && s.Error.StartsWith("这个盘是 FAT32 格式"), "说清楚是 FAT32 的 4 GB 上限");
    }
    static int Users(ColorImage c) => (int)typeof(ColorImage).GetField("users", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(c);

    sealed class SlowJpeg : IJpeg
    {
        public int Ms; public SlowJpeg(int ms) { Ms = ms; }
        public byte[] Encode(ColorImage image) { Thread.Sleep(Ms); return jpeg.Encode(image); }
        public bool Decode(byte[] data, ColorImage into) => jpeg.Decode(data, into);
    }

    static void Slow(string root)
    {
        Directory.CreateDirectory(root);
        // JPEG 每张要 300 ms：三个线程一秒只能压 10 张，彩色 30 张/秒进来
        var r = new Recorder(root, null, "测试", RecordScope.Everything, new SlowJpeg(300), null);
        // 像相机一样每张都从池里借一张新的，录制留着的那些就是实实在在的 8 MB
        var depth = new ushort[K2.DepthCount]; var images = new List<ColorImage>(); double t0 = Clock.Now, slowest = 0; long peak = 0; uint seq = 0;
        while (Clock.Now - t0 < 6)
        {
            ColorImage c = ColorImage.Rent(); c.Pixels[seq % 1000] = (byte)seq; if (!images.Contains(c)) images.Add(c);
            double s = Clock.Now;
            r.Color(c, new RawMeta { Ticks = seq, Sequence = seq, Time = s }); r.Depth(depth, depth, null, null, new RawMeta { Ticks = seq, Sequence = seq, Time = s });
            slowest = Math.Max(slowest, Clock.Now - s); seq++; c.Release();
            peak = Math.Max(peak, GC.GetTotalMemory(false));
            Thread.Sleep(33);
        }
        double b = Clock.Now; RecordStats st = r.Stop(); double stop = Clock.Now - b;
        Console.WriteLine($"JPEG 慢：{seq} 张进来，写下 {st.ColorFrames}，丢 {st.Dropped}；喂一帧最慢 {slowest * 1000:0.0} ms，托管内存最多 {peak >> 20} MB，停止等了 {stop:0.0} 秒");
        Check(st.Dropped > 0 && st.ColorFrames + st.Dropped == seq && slowest < 0.02, "压不过来就丢掉并计数，不让相机等");
        Check(peak < 900L << 20, $"内存有上限（用到 {images.Count} 张不同的画面）");
        Check(images.All(c => Users(c) == 0), "彩色画面都还回去了");

        // 写盘跟不上：一下子塞进 2000 个深度帧（1.7 GB）
        r = new Recorder(root, null, "测试", RecordScope.Everything, jpeg, null); slowest = 0; peak = 0;
        var ir = new ushort[K2.DepthCount]; var map = new byte[K2.DepthCount]; var line = new string('x', 6000);
        for (uint k = 0; k < 2000; k++)
        {
            double s = Clock.Now; r.Depth(depth, ir, map, line, new RawMeta { Ticks = k, Sequence = k, Time = s }); slowest = Math.Max(slowest, Clock.Now - s);
            if (k % 100 == 0) peak = Math.Max(peak, GC.GetTotalMemory(false));
        }
        b = Clock.Now; st = r.Stop(); stop = Clock.Now - b;
        Console.WriteLine($"写盘跟不上：2000 帧，写下 {st.DepthFrames}，丢 {st.Dropped}；喂一帧最慢 {slowest * 1000:0.00} ms，停止等了 {stop:0.0} 秒");
        Check(st.Dropped > 0 && st.DepthFrames + st.Dropped == 2000 && slowest < 0.02, "写不过来就丢掉并计数");
        var back = new Playback(r.Folder, jpeg);
        Check(back.Count == st.DepthFrames, "写下的深度帧都能回放");
    }

    static void StopLoad(string root)
    {
        Directory.CreateDirectory(root);
        var r = new Recorder(root, null, "测试", RecordScope.Everything, jpeg, path => new TestVideo(path));
        var images = Enumerable.Range(0, 6).Select(Fake).ToArray(); var depth = new ushort[K2.DepthCount]; var map = new byte[K2.DepthCount]; bool quit = false; int calls = 0;
        var feeders = new List<Thread>();
        feeders.Add(new Thread(() => { uint s = 0; while (!Volatile.Read(ref quit)) { r.Color(images[s % 6], new RawMeta { Ticks = s, Sequence = s, Time = Clock.Now }); s++; Interlocked.Increment(ref calls); Thread.Sleep(5); } }));
        feeders.Add(new Thread(() => { uint s = 0; while (!Volatile.Read(ref quit)) { r.Depth(depth, depth, map, "{}", new RawMeta { Ticks = s, Sequence = s, Time = Clock.Now }); s++; Interlocked.Increment(ref calls); Thread.Sleep(2); } }));
        feeders.Add(new Thread(() =>
        {
            var f = new Frame { Depth = depth, Time = Clock.Now }; int k = 0;
            while (!Volatile.Read(ref quit)) { f.Time = Clock.Now; var t = new TrackedFrame(f); t.Bodies.Add(new Body()); r.Tracked(t, new Avatars(), images[k++ % 6]); Interlocked.Increment(ref calls); Thread.Sleep(10); }
        }));
        foreach (Thread t in feeders) t.Start();
        Thread.Sleep(1500);
        RecordStats one = default(RecordStats), two = default(RecordStats); double took = 0;
        var a = new Thread(() => { double s = Clock.Now; one = r.Stop(); took = Clock.Now - s; }); var b = new Thread(() => { Thread.Sleep(5); two = r.Stop(); });
        a.Start(); b.Start(); a.Join(); b.Join();
        RecordStats now = r.Status; Thread.Sleep(500); RecordStats later = r.Status;
        Volatile.Write(ref quit, true); foreach (Thread t in feeders) t.Join();
        Console.WriteLine($"喂了 {calls} 次；停止等了 {took * 1000:0} ms；彩色 {one.ColorFrames}，深度 {one.DepthFrames}，骨架 {one.BodyFrames}，视频 {one.VideoFrames}，丢 {one.Dropped}");
        Check(one.ColorFrames == two.ColorFrames && one.DepthFrames == two.DepthFrames && one.Seconds == two.Seconds && one.Error == null, "两个线程同时停止，结果一样");
        Check(now.ColorFrames == later.ColorFrames && now.DepthFrames == later.DepthFrames && now.BodyFrames == later.BodyFrames && now.Seconds == later.Seconds, "停止以后再喂什么都不做");
        var back = new Playback(r.Folder, jpeg); Frame g = back.Read(back.Count - 1);
        Check(back.Count == one.DepthFrames && g != null && g.BodyIndex != null, "停止前写下的都能回放");
        g.Dispose();
        foreach (ColorImage c in images) c.Release();
        Check(images.All(c => Users(c) == 0), "彩色画面都还回去了");
        object s2 = Json.Parse(File.ReadAllText(Path.Combine(r.Folder, RecFile.Session)));
        Check(Json.Get(s2, "complete") is bool && (bool)Json.Get(s2, "complete") && (int)Json.Num(Json.Get(Json.Get(s2, "stats"), "colorFrames")) == one.ColorFrames, "session.json 里的统计和返回的一样");
    }

    // ───────────── 跳转、单步、暂停 ─────────────

    sealed class Seen1 { public double At; public int I, Index; public bool Cut; public uint Depth, Color; }

    static void Seek(string rec, int seed)
    {
        var p = new Playback(rec, jpeg);
        // 每个深度帧的电脑时间和设备时间，自己从索引读，不靠被测的代码
        var rows = File.ReadAllLines(Path.Combine(rec, RecFile.DepthIndex)).Skip(1).Select(l => l.Split(',')).ToArray();
        var at = new Dictionary<double, int>(); double t0 = double.Parse(rows[0][3], inv);
        for (int i = 0; i < rows.Length; i++) at[double.Parse(rows[i][3], inv) - t0] = i;
        var jpegs = new Dictionary<uint, long[]>();
        foreach (string[] c in File.ReadAllLines(Path.Combine(rec, RecFile.ColorIndex)).Skip(1).Select(l => l.Split(','))) jpegs[uint.Parse(c[1], inv)] = new[] { long.Parse(c[4], inv), long.Parse(c[5], inv) };
        var log = new List<Seen1>(); var gate = new object(); double position = -1; var check = new Queue<Frame>(); int checkedColors = 0, wrongColors = 0, skippedChecks = 0;
        p.OnPosition = s => position = s;
        p.OnFrame = f =>
        {
            int i; if (!at.TryGetValue(position, out i)) i = -1;
            lock (gate)
            {
                log.Add(new Seen1 { At = Clock.Now, I = i, Index = f.Index, Cut = f.Cut, Depth = f.DepthTicks, Color = f.ColorTicks });
                if (check.Count < 8) { check.Enqueue(f); Monitor.PulseAll(gate); } else { skippedChecks++; f.Dispose(); }
            }
        };
        // 另一个线程核对彩色画面确实是 ColorTicks 那一张
        bool done = false;
        var checker = new Thread(() =>
        {
            ColorImage refImage = ColorImage.Rent(); var file = File.OpenRead(Path.Combine(rec, RecFile.Color)); var sample = new Random(1);
            for (;;)
            {
                Frame f; lock (gate) { while (check.Count == 0 && !done) Monitor.Wait(gate); if (check.Count == 0) break; f = check.Dequeue(); }
                long[] j; if (f.Color != null && jpegs.TryGetValue(f.ColorTicks, out j))
                {
                    var data = new byte[j[1]]; file.Position = j[0]; file.Read(data, 0, data.Length); jpeg.Decode(data, refImage); bool same = true;
                    for (int k = 0; k < 4000 && same; k++) { int x = sample.Next(refImage.Pixels.Length); same = refImage.Pixels[x] == f.Color.Pixels[x]; }
                    lock (gate) { checkedColors++; if (!same) wrongColors++; }
                }
                f.Dispose();
            }
            refImage.Release(); file.Dispose();
        });
        checker.Start();
        var statuses = new List<SourceState>(); p.OnStatus = s => { lock (gate) statuses.Add(s.State); };
        int Count() { lock (gate) return log.Count; }
        List<Seen1> Since(int k) { lock (gate) return log.Skip(k).ToList(); }

        p.Start(); Thread.Sleep(2000);
        var first = Since(0);
        double rate = (first.Count - 1) / (first.Last().At - first[0].At), drift = (first.Last().At - first[0].At) - (double.Parse(rows[first.Last().I][3], inv) - double.Parse(rows[first[0].I][3], inv));
        Check(first.Count > 50 && rate > 28 && rate < 32 && Math.Abs(drift) < 0.05, $"正常播放 {rate:0.0} 帧/秒，比录制时快慢差 {drift * 1000:0} ms");
        Check(first[0].Cut && first.Skip(1).All(x => !x.Cut), "只有第一帧标了断开");

        var r = new Random(seed); int ops = 0, bad = 0; double end = Clock.Now + 10;
        while (Clock.Now < end)
        {
            int op = r.Next(10), mark = Count(); bool wasPaused = p.IsPaused; int expect = -1, copies = 0;
            if (op < 3) { double s = r.NextDouble() * p.Duration; p.Seek(s); expect = rows.Select((x, i) => i).First(i => double.Parse(rows[i][3], inv) - t0 >= s - 1e-9 || i == rows.Length - 1); }
            else if (op < 7 && wasPaused)
            {
                int n = r.Next(2) == 0 ? r.Next(-3, 4) : r.Next(-40, 41); List<Seen1> before = Since(0); int from = before.Count > 0 ? before.Last().I : 0;
                p.Step(n); expect = Math.Min(Math.Max(0, from + n), rows.Length - 1); copies = Math.Abs(expect - from) > 15 ? 6 : 1;
            }
            else if (op < 7) { p.Step(0); }
            else p.TogglePause();
            ops++;
            Thread.Sleep(copies == 6 ? 450 : r.Next(60, 400));
            List<Seen1> got = Since(mark);
            if (got.Any(x => x.I < 0 || x.Depth != uint.Parse(rows[x.I][1], inv))) { bad++; Console.WriteLine("  位置和深度帧对不上"); }
            if (expect >= 0 && wasPaused)
            {
                // 暂停时：只送这一帧（远跳时送 6 次）；最多夹着一帧是按下之前就在路上的
                var mine = got.Where(x => x.I == expect).ToList();
                if (got.Count - mine.Count > 1 || mine.Count == 0 || (copies > 0 && mine.Count != copies && op >= 3)) { bad++; Console.WriteLine($"  暂停时第 {ops} 下：要 {expect}（{copies} 次），收到 {string.Join(",", got.Select(x => x.I))}"); }
            }
            else if (expect >= 0 && got.Count > 2)
            {
                // 播放时跳转：之后的帧从目标开始往后走
                var after = got.Skip(1).ToList();
                if (after[0].I < expect || after[0].I > expect + 15 || !after[0].Cut && Math.Abs(after[0].I - got[0].I) > 15) { bad++; Console.WriteLine($"  播放时跳到 {expect}，收到 {string.Join(",", got.Take(6).Select(x => x.I))}"); }
            }
        }
        var all = Since(0); int cutWrong = 0;
        for (int k = 1; k < all.Count; k++) if (all[k].Cut != (all[k].I < all[k - 1].I - 3 || all[k].I > all[k - 1].I + 15)) cutWrong++;
        Check(bad == 0, $"乱按 {ops} 下，送出的帧都在该在的位置（{all.Count} 帧）");
        Check(cutWrong == 0, "断开标记只出现在跳过去的地方");
        Check(all.Select((x, k) => x.Index == all[0].Index + k).All(x => x), "帧编号连续");

        // 播到结尾：循环时回到开头并标断开；不循环时停下并报告结束
        if (p.IsPaused) p.TogglePause();
        int m0 = Count(); p.Seek(p.Duration - 0.5); Thread.Sleep(1200);
        var loop = Since(m0); int back = loop.FindIndex(x => x.I < 30);
        Check(back > 0 && loop[back].Cut, "循环播放：播完回到开头");
        p.Loop = false; m0 = Count(); p.Seek(p.Duration - 0.5); Thread.Sleep(1200);
        var tail = Since(m0);
        Check(p.IsPaused && tail.Count > 0 && tail.Last().I == rows.Length - 1 && statuses.Contains(SourceState.Ended), "不循环：播到最后一帧停下，报告结束");
        p.Stop(); int stopped = Count(); Thread.Sleep(300);
        Check(Count() == stopped, "停止以后不再送帧");
        lock (gate) { done = true; Monitor.PulseAll(gate); }
        checker.Join();
        Check(checkedColors > 100 && wrongColors == 0, $"核对了 {checkedColors} 张彩色画面，{wrongColors} 张不是该有的那张（{skippedChecks} 张来不及核对）");
        p.Stop();
    }

    // ───────────── 中断的录制、设备时钟重新开始 ─────────────

    static void CopyFile(string from, string to, long length)
    {
        using (var i = File.OpenRead(from)) using (var o = File.Create(to)) { var b = new byte[1 << 20]; long left = Math.Min(length, i.Length); int n; while (left > 0 && (n = i.Read(b, 0, (int)Math.Min(b.Length, left))) > 0) { o.Write(b, 0, n); left -= n; } }
    }

    static void Broken(string folder, string root)
    {
        var whole = new Playback(folder, jpeg); int n = whole.Count;
        // 断电：每个数据文件都少了一截，索引比数据长，session.json 还是开头那份
        string cut = Path.Combine(root, "截断"); Directory.CreateDirectory(cut);
        foreach (string f in Directory.GetFiles(folder))
        {
            string name = Path.GetFileName(f); long size = new FileInfo(f).Length, keep = size;
            if (name.StartsWith("._")) continue;
            if (name == RecFile.Depth) keep = (long)(n - 20) * K2.DepthCount * 2 + 1000;
            else if (name == RecFile.Ir) keep = (long)(n - 30) * K2.DepthCount * 2;
            else if (name == RecFile.Color || name == RecFile.Index) keep = size * 2 / 3 + 77;
            else if (name == RecFile.SdkBodies || name == RecFile.Bodies) keep = size * 3 / 4 + 13;
            CopyFile(f, Path.Combine(cut, name), keep);
        }
        string session = File.ReadAllText(Path.Combine(folder, RecFile.Session)); object s = Json.Parse(session); var d = Json.Obj(s);
        d.Remove("stats"); d["complete"] = false; File.WriteAllText(Path.Combine(cut, RecFile.Session), Json.Pretty(d));
        var p = new Playback(cut, jpeg); int withColor = 0, withIndex = 0, withBodies = 0, withIr = 0; bool all = true;
        for (int i = 0; i < p.Count; i++) { Frame f = p.Read(i); if (f == null) { all = false; continue; } if (f.Color != null) withColor++; if (f.BodyIndex != null) withIndex++; if (f.Bodies.Count > 0) withBodies++; if (f.Infrared != null) withIr++; f.Dispose(); }
        Console.WriteLine($"截断后：{p.Count} 帧（原来 {n}），有彩色 {withColor}，有人体分割 {withIndex}，有骨架 {withBodies}，有红外 {withIr}");
        Check(p.Count == n - 20 && all && withIr == n - 30 && withColor < n * 0.75 && withColor > n * 0.6 && withIndex < n * 0.75, "只用完整的部分，每一帧都读得出来");
        p.Start(); Thread.Sleep(300); p.Seek(p.Duration - 0.2); Thread.Sleep(500); p.Stop();
        Check(true, "截断的录制可以播放到结尾");

        // 设备时钟在一半处重新开始：后一半的设备时间都减去一个大数（绕回零附近）
        string reset = Path.Combine(root, "时钟重来"); Directory.CreateDirectory(reset);
        var depthRows = File.ReadAllLines(Path.Combine(folder, RecFile.DepthIndex)); double half = double.Parse(depthRows[depthRows.Length / 2].Split(',')[3], inv);
        uint shift = uint.Parse(depthRows[depthRows.Length / 2].Split(',')[1], inv) - 1000;
        Func<string, uint> moved = t => { uint v = uint.Parse(t, inv); return v - shift; };
        foreach (string name in new[] { RecFile.DepthIndex, RecFile.ColorIndex, RecFile.IndexIndex })
        {
            var lines = File.ReadAllLines(Path.Combine(folder, name)); int tc = 1, hc = name == RecFile.IndexIndex ? -1 : 3; var o = new StringBuilder(lines[0] + "\n");
            for (int i = 1; i < lines.Length; i++)
            {
                var f = lines[i].Split(',');
                bool late = hc >= 0 ? double.Parse(f[hc], inv) >= half : i - 1 >= depthRows.Length / 2 - 1;
                if (late) f[tc] = moved(f[tc]).ToString(inv);
                o.Append(string.Join(",", f)).Append('\n');
            }
            File.WriteAllText(Path.Combine(reset, name), o.ToString());
        }
        var sdk = new StringBuilder(); int line = 0, halfLine = -1;
        var depthTicks = depthRows.Skip(1).Select(l => l.Split(',')[1]).ToList(); var lateTicks = new HashSet<string>(depthTicks.Skip(depthTicks.Count / 2));
        foreach (string l in File.ReadAllLines(Path.Combine(folder, RecFile.SdkBodies)))
        {
            string t = Field(l, "depthTicks");
            if (lateTicks.Contains(t)) { if (halfLine < 0) halfLine = line; sdk.Append(l.Replace("\"depthTicks\":" + t, "\"depthTicks\":" + moved(t))).Append('\n'); } else sdk.Append(l).Append('\n');
            line++;
        }
        File.WriteAllText(Path.Combine(reset, RecFile.SdkBodies), sdk.ToString());
        foreach (string name in new[] { RecFile.Session, RecFile.Color, RecFile.Depth, RecFile.Ir, RecFile.Index }) CopyFile(Path.Combine(folder, name), Path.Combine(reset, name), long.MaxValue);
        if (File.Exists(Path.Combine(folder, "sdk_calibration.json"))) CopyFile(Path.Combine(folder, "sdk_calibration.json"), Path.Combine(reset, "sdk_calibration.json"), long.MaxValue);
        var q = new Playback(reset, jpeg); int same = 0, checkedFrames = 0;
        for (int i = 0; i < q.Count; i += 7)
        {
            Frame a = whole.Read(i), b = q.Read(i); checkedFrames++;
            bool colorSame = a.Color == null ? b.Color == null : b.Color != null && PixelDiff(a.Color, b.Color) == 0;
            if (Same(a.Depth, b.Depth) && Same(a.BodyIndex, b.BodyIndex) && a.Bodies.Count == b.Bodies.Count && a.Bodies.Zip(b.Bodies, Same).All(x => x) && colorSame) same++;
            a.Dispose(); b.Dispose();
        }
        Check(q.Count == n && same == checkedFrames, $"设备时钟中途重来：{same}/{checkedFrames} 帧的彩色、人体分割、骨架和原来配得一样");
    }

    static void Big(string rec, string dir)
    {
        Directory.CreateDirectory(dir); const int n = 18000; string six = null;
        foreach (string l in File.ReadLines(Path.Combine(rec, RecFile.SdkBodies))) if (six == null || l.Length > six.Length) six = l;
        // 最长的一行里的人重复到 6 个
        int b0 = six.IndexOf("\"bodies\":[", StringComparison.Ordinal) + 10; string people = six.Substring(b0, six.Length - b0 - 2), one = people.Substring(0, people.IndexOf("]}]}", StringComparison.Ordinal) + 4);
        string bodies = string.Join(",", Enumerable.Repeat(one, 6));
        using (var w = new StreamWriter(Path.Combine(dir, RecFile.SdkBodies), false, new UTF8Encoding(false)))
        using (var d = new StreamWriter(Path.Combine(dir, RecFile.DepthIndex), false, new UTF8Encoding(false)))
        using (var c = new StreamWriter(Path.Combine(dir, RecFile.ColorIndex), false, new UTF8Encoding(false)))
        using (var x = new StreamWriter(Path.Combine(dir, RecFile.IndexIndex), false, new UTF8Encoding(false)))
        {
            w.NewLine = d.NewLine = c.NewLine = x.NewLine = "\n";
            d.WriteLine("frame,device_ticks,sequence,host_seconds,has_ir"); c.WriteLine("frame,device_ticks,sequence,host_seconds,offset,bytes,exposure_ms,gain,gamma"); x.WriteLine("frame,depth_ticks,offset,bytes");
            for (int i = 0; i < n; i++)
            {
                uint t = 1000000 + (uint)i * 267; string h = (i / 30.0).ToString("F6", inv);
                w.WriteLine("{\"bodyTicks\":" + t + ",\"depthTicks\":" + t + ",\"floor\":[0,1,0,0.8],\"bodies\":[" + bodies + "]}");
                d.WriteLine(i + "," + t + "," + i + "," + h + ",1"); c.WriteLine(i + "," + (t + 20) + "," + i + "," + h + "," + (long)i * 360000 + ",360000,50,6,2.2"); x.WriteLine(i + "," + t + "," + (long)i * 4000 + ",4000");
            }
        }
        foreach (string name in new[] { RecFile.Depth, RecFile.Ir }) using (var f = File.Create(Path.Combine(dir, name))) f.SetLength((long)n * K2.DepthCount * 2);
        using (var f = File.Create(Path.Combine(dir, RecFile.Color))) f.SetLength((long)n * 360000);
        using (var f = File.Create(Path.Combine(dir, RecFile.Index))) f.SetLength((long)n * 4000);
        File.WriteAllText(Path.Combine(dir, RecFile.Session), "{\"format\":\"Kinect-MoCap\",\"version\":1,\"scope\":\"everything\"}");
        Console.WriteLine($"骨架文件 {new FileInfo(Path.Combine(dir, RecFile.SdkBodies)).Length / 1e6:0} MB");
        for (int k = 0; k < 2; k++)
        {
            var w = System.Diagnostics.Stopwatch.StartNew(); var p = new Playback(dir, jpeg); double ms = w.Elapsed.TotalMilliseconds;
            w.Restart(); int people6 = 0; for (int i = 0; i < 200; i++) { Frame f = p.Read(i * 89); people6 += f.Bodies.Count; f.Dispose(); }
            Console.WriteLine($"第 {k + 1} 次打开 10 分钟的录制 {ms:0} ms，{p.Count} 帧；读一帧（6 个人的骨架、深度、红外、分割）平均 {w.Elapsed.TotalMilliseconds / 200:0.0} ms");
            Check(p.Count == n && ms < 3000 && people6 == 1200, "打开不到 3 秒，每帧 6 个人");
        }
    }

    // ───────────── Mac 录的文件夹 ─────────────

    static void Mac(string folder, string output)
    {
        var p = new Playback(folder, jpeg); var o = new StringBuilder(); int people = 0, colors = 0;
        Console.WriteLine($"Mac 录制：{p.Count} 个深度帧，{p.Duration:0.00} 秒，标定 {(p.Calibration == null ? "没有" : p.Calibration.Serial)}");
        for (int i = 0; i < p.Count; i++) { Frame f = p.Read(i); Dump(o, i, f); people += f.Bodies.Count; if (f.Color != null) colors++; f.Dispose(); }
        File.WriteAllText(output, o.ToString());
        Check(p.Calibration != null && colors == p.Count && people > 0, $"有标定，每帧有彩色，共 {people} 人次");
        p.Start(); Thread.Sleep(500); p.Stop();
    }
}
