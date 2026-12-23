using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using KinectMoCap;

/// TrackerTest <录制文件夹> <输出.jsonl> [每隔几帧取一次彩色，0 = 不要彩色]
/// 用录制里的微软骨架和深度走一遍 Tracker，写成 tools/compare 能打分的格式，同时检查人物一、人物二有没有换来换去。
/// 环境变量 SCENE 可以改动录制，检查认人：leave = 一个人离开 6 秒再回来；both = 两个人同时离开 6 秒、回来时座位对调；renew = 微软突然给两个人都换了编号；blink = 两人都闪断 0.3 秒；
/// cross = 两个人一起离开，回来时已经左右换了位，只能靠衣服认。
/// TrackerTest newcomer：不用录制。旁边走出来一个新人，或者一个人跟丢后带着新编号回来，都不能顶替微软还认得的那个人。
static class TrackerTest
{
    static readonly CultureInfo inv = CultureInfo.InvariantCulture;
    static string[][] Rows(string f) => File.ReadAllLines(f).Skip(1).Select(l => l.Split(',')).ToArray();
    static float[] Nums(string s) => s.Split(',').Select(x => x == "null" ? float.NaN : float.Parse(x, inv)).ToArray();

    static int From = 1300, Gone;
    /// 把录制改成要测的情形。真人用微软原来的编号记着，改动后的编号都是新的
    static readonly Dictionary<ulong, ulong> real = new Dictionary<ulong, ulong>();
    static void Edit(Frame f, int n, string scene)
    {
        foreach (RawBody b in f.Bodies) real[b.Id] = b.Id;
        if (scene == null || n < From) return;
        for (int i = f.Bodies.Count - 1; i >= 0; i--)
        {
            RawBody b = f.Bodies[i]; if (scene == "leave" && b.Id % 2 == 0) continue;
            if (n < From + Gone) { for (int k = 0; k < f.BodyIndex.Length; k++) if (f.BodyIndex[k] == b.Seat) f.BodyIndex[k] = 255; f.Bodies.RemoveAt(i); continue; }
            ulong id = b.Id + 5000; real[id] = b.Id; b.Id = id;
        }
        if (scene != "both" || n < From + Gone) return;
        for (int k = 0; k < f.BodyIndex.Length; k++) if (f.BodyIndex[k] != 255) f.BodyIndex[k] = (byte)(9 - f.BodyIndex[k]);       // 4 和 5 对调
        foreach (RawBody b in f.Bodies) b.Seat = 9 - b.Seat;
    }

    static RawBody Person(ulong id, int seat, float x, float z)
    {
        var r = new RawBody { Id = id, Seat = seat };
        for (int j = 0; j < K2.Joints; j++) { r.State[j] = Seen.Tracked; r.Position[j] = new Vector3(x + (j % 5 - 2) * 0.05f, -0.9f + j * 0.06f, z); r.Orientation[j] = Quaternion.Identity; }
        r.Position[(int)J.SpineBase] = new Vector3(x, 0, z); return r;
    }
    static int Newcomer()
    {
        int bad = 0;
        for (int low = 0; low < 2; low++)                                   // 新编号排在前面和排在后面都试
        {
            int fresh = low == 0 ? 0 : 5; Tracker tr = null; int n = 0; TrackedFrame o = null;
            void Step(params RawBody[] people) { var f = new Frame { Index = n, Time = 100 + n / 30.0, DepthTicks = (uint)(n * 267 + 1) }; f.Bodies.AddRange(people.OrderBy(p => p.Seat)); n++; o = tr.Process(f, null); }
            void Look(string what, int seat, int slot) { Body b = o.Bodies.Find(x => x.Index == seat); bool ok = slot < 0 ? b == null || b.Slot < 0 : b != null && b.Slot == slot; if (!ok) bad++; Console.WriteLine((ok ? "  好   " : "  不对 ") + what + "：座位 " + seat + " 是" + (b == null ? "空的" : b.Slot < 0 ? "旁人" : "人物 " + (b.Slot + 1))); }
            tr = new Tracker(); for (int i = 0; i < 90; i++) Step(Person(1, 3, -0.6f, 2.5f), Person(2, 4, 0.6f, 2.5f));
            for (int i = 0; i < 60; i++) Step(Person(5, fresh, -0.35f + i * 0.01f, 2.65f), Person(1, 3, -0.6f, 2.5f), Person(2, 4, 0.6f, 2.5f));
            Look("身后走出一个新人，左边还是原来的人", 3, 0); Look("右边还是原来的人", 4, 1); Look("新来的是旁人", fresh, -1);
            tr = new Tracker(); n = 0; for (int i = 0; i < 90; i++) Step(Person(1, 3, 0, 2.5f), Person(2, 4, 0.6f, 2.5f));
            for (int i = 0; i < 15; i++) Step(Person(1, 3, 0, 2.5f));
            for (int i = 0; i < 30; i++) Step(Person(1, 3, 0, 2.5f), Person(9, fresh, 0.1f, 2.5f));
            Look("一个人跟丢半秒，换了编号回来，左边还是原来的人", 3, 0); Look("回来的还是人物 2", fresh, 1);
        }
        Console.WriteLine(bad == 0 ? "全部通过" : bad + " 项不对"); return bad == 0 ? 0 : 1;
    }

    /// 把 x 跟着小臂从方向 a 转到方向 b
    static Vector3 Turn(Vector3 a, Vector3 b, Vector3 x)
    {
        Vector3 k = Vector3.Cross(a, b); float s = k.Length(), c = Vector3.Dot(a, b); if (s < 1e-6f) return x;
        k /= s; return x * c + Vector3.Cross(k, x) * s + k * (Vector3.Dot(k, x) * (1 - c));
    }

    static void Main(string[] a)
    {
        if (a[0] == "newcomer") Environment.Exit(Newcomer());
        string scene = Environment.GetEnvironmentVariable("SCENE"); var home = new Dictionary<ulong, int>(); var came = new HashSet<ulong>(); int wrong = 0, back = -1; if (scene == "") scene = null;
        if (scene == "cross") From = 1950; Gone = scene == "renew" ? 0 : scene == "blink" ? 9 : scene == "cross" ? 160 : 180;
        string dir = a[0]; int every = a.Length > 2 ? int.Parse(a[2]) : 1;
        string cal = File.ReadAllText(Path.Combine(dir, "sdk_calibration.json"));
        float K(string n) => float.Parse(Regex.Match(cal, "\"" + n + "\": ([^,}]+)").Groups[1].Value, inv);
        var samples = Regex.Matches(cal.Substring(cal.IndexOf("cameraToColor")), @"\[([-0-9.e]+,[-0-9.e]+,[-0-9.e]+,[-0-9.e]+,[-0-9.e]+)\]").Cast<Match>().Select(m => Nums(m.Groups[1].Value)).ToList();
        var c = Calibration.FromSdk(K("fx"), K("fy"), K("cx"), K("cy"), K("k2"), K("k4"), K("k6"), samples, "test"); var maps = new CalibrationMaps(c);

        var at = Rows(Path.Combine(dir, "depth_index.csv")).Select((r, i) => new { t = uint.Parse(r[1]), i }).ToDictionary(x => x.t, x => x.i);
        var ixAt = Rows(Path.Combine(dir, "bodyindex_index.csv")).ToDictionary(r => uint.Parse(r[1]), r => new[] { long.Parse(r[2]), long.Parse(r[3]) });
        var col = Rows(Path.Combine(dir, "color_index.csv")).Select(r => new { t = uint.Parse(r[1]), off = long.Parse(r[4]), n = int.Parse(r[5]), e = float.Parse(r[6], inv) }).ToArray();
        FileStream d = File.OpenRead(Path.Combine(dir, "depth.u16")), z = File.OpenRead(Path.Combine(dir, "bodyindex.z")), j = File.OpenRead(Path.Combine(dir, "color.mjpg"));
        var tracker = new Tracker(); var jpeg = new TestJpeg(); var raw = new byte[K2.DepthCount * 2]; ColorImage image = null; int shown = -1, frame = 0, swaps = 0; var ms = new List<double>();
        var who = new Dictionary<int, int>(); var log = new StringBuilder(); var output = new StreamWriter(a[1]);
        var arms = new Dictionary<int, Tuple<Vector3, Vector3, int>>(); float longest = 0; int thumbs = 0, leaps = 0; var apart = new List<float>();         // 拇指离手腕多远、有没有突然跳出去、和微软给的差多少
        foreach (string line in File.ReadLines(Path.Combine(dir, "sdk_bodies.jsonl")))
        {
            uint t = uint.Parse(Regex.Match(line, "\"depthTicks\":(\\d+)").Groups[1].Value); int n; long[] w;
            if (!at.TryGetValue(t, out n) || !ixAt.TryGetValue(t, out w)) continue;
            var f = new Frame { Index = frame, Time = t * 0.000125, DepthTicks = t, Depth = new ushort[K2.DepthCount], BodyIndex = new byte[K2.DepthCount] };
            d.Position = (long)n * raw.Length; d.Read(raw, 0, raw.Length); Buffer.BlockCopy(raw, 0, f.Depth, 0, raw.Length);
            z.Position = w[0]; var part = new byte[w[1]]; z.Read(part, 0, part.Length);
            using (var q = new DeflateStream(new MemoryStream(part), CompressionMode.Decompress)) { int k = 0, g; while ((g = q.Read(f.BodyIndex, k, f.BodyIndex.Length - k)) > 0) k += g; }
            float[] fl = Nums(Regex.Match(line, "\"floor\":\\[([^\\]]+)").Groups[1].Value); f.Floor = new Vector4(fl[0], fl[1], fl[2], fl[3]);
            foreach (string b in line.Split(new[] { "{\"trackingId\":\"" }, StringSplitOptions.None).Skip(1))
            {
                var r = new RawBody { Id = ulong.Parse(b.Substring(0, b.IndexOf('"'))), Seat = int.Parse(Regex.Match(b, "\"bodyIndex\":(\\d)").Groups[1].Value) }; int i = 0;
                foreach (Match m in Regex.Matches(b, "\"s\":(\\d),\"p\":\\[([^\\]]+)\\]")) { float[] p = Nums(m.Groups[2].Value); r.State[i] = (Seen)int.Parse(m.Groups[1].Value); r.Position[i++] = new Vector3(p[0], p[1], p[2]); }
                f.Bodies.Add(r);
            }
            if (every > 0 && frame % every == 0)
            {
                int best = shown < 0 ? 0 : shown; while (best + 1 < col.Length && Clock.Gap(col[best + 1].t, t) <= Clock.Gap(col[best].t, t)) best++;
                if (best != shown) { shown = best; var buf = new byte[col[best].n]; j.Position = col[best].off; j.Read(buf, 0, buf.Length); if (image != null) image.Release(); image = ColorImage.Rent(); jpeg.Decode(buf, image); }
            }
            if (image != null) { f.Color = image.Keep(); f.ColorTicks = col[shown].t; f.Exposure = col[shown].e; }
            if (scene != null && frame > 2200) break;
            Edit(f, frame, scene);
            TrackedFrame o = tracker.Process(f, maps); if (frame > 30) ms.Add(o.SolveMs);
            if (scene != null && frame > 300)
                foreach (Body b in o.Bodies)
                {
                    RawBody r = f.Bodies.Find(x => x.Seat == b.Index); if (r == null) continue; ulong who1 = real[r.Id]; int was;
                    if (frame < From) home[who1] = b.Slot; else if (home.TryGetValue(who1, out was) && b.Slot != was) { if (b.Slot >= 0) wrong++; } else if (r.Id != who1 && came.Add(who1)) back = frame;                      // 最后一个人认回来的那一帧
                }
            var parts = new List<string>();
            foreach (Body b in o.Bodies)
                for (int h = 0; h < 2; h++)
                {
                    int th = h == 0 ? 22 : 24, wi = h == 0 ? 6 : 10; Vector3 wr = b.Joints[wi].Position, v = b.Joints[th].Position - wr, arm = Vector3.Normalize(wr - b.Joints[wi - 1].Position);
                    if (b.Joints[th].State == Seen.None) continue;
                    longest = Math.Max(longest, v.Length()); thumbs++; int key = b.TrackingId * 2 + h; Tuple<Vector3, Vector3, int> was;
                    if (arms.TryGetValue(key, out was) && was.Item3 == frame - 1 && Vector3.Dot(was.Item1, arm) > 0.5f && (Turn(was.Item1, arm, was.Item2) - v).Length() > 0.06f) leaps++;      // 上一帧的拇指先跟着小臂转过来再比
                    arms[key] = Tuple.Create(arm, v, frame);
                    RawBody r = f.Bodies.Find(x => x.Seat == b.Index); if (r == null || r.State[th] != Seen.Tracked || r.State[wi] != Seen.Tracked) continue;
                    Vector3 theirs = r.Position[th] - r.Position[wi]; if (theirs.Length() < 0.2f) apart.Add((v - theirs).Length());
                }
            foreach (Body b in o.Bodies)
            {
                int was; if (!who.TryGetValue(b.TrackingId, out was) || was != b.Slot) { if (who.ContainsKey(b.TrackingId)) swaps++; who[b.TrackingId] = b.Slot; log.AppendLine($"  第 {frame} 帧：编号 {b.TrackingId} → 人物 {b.Slot + 1}，x = {b[J.SpineBase].Position.X:0.00}"); }
                parts.Add("{\"trackingId\":\"" + b.TrackingId + "\",\"joints\":[" + string.Join(",", b.Joints.Select((k, i) => $"{{\"j\":{i},\"s\":{(int)k.State},\"p\":[{k.Position.X.ToString("0.0000", inv)},{k.Position.Y.ToString("0.0000", inv)},{k.Position.Z.ToString("0.0000", inv)}]}}")) + "]}");
                foreach (Joint k in b.Joints) if (k.State != Seen.None && (float.IsNaN(k.Position.X) || !k.Color.Valid() || !k.Depth.Valid())) throw new Exception("关节里有坏数 第 " + frame + " 帧");
            }
            output.WriteLine("{\"t\":" + f.Time.ToString("0.000000", inv) + ",\"depthTicks\":" + t + ",\"bodies\":[" + string.Join(",", parts) + "]}");
            f.Dispose(); frame++;
        }
        output.Close(); ms.Sort();
        Console.WriteLine($"{frame} 帧；每帧毫秒 中位 {ms[ms.Count / 2]:0.0} 95% {ms[ms.Count * 95 / 100]:0.0} 99% {ms[ms.Count * 99 / 100]:0.0}；人物分配变动 {swaps} 次\n{log}");
        apart.Sort(); float near = apart.Count == 0 ? 0 : apart[apart.Count / 2]; bool calm = longest < 0.2525f && leaps < 0.005 * thumbs && near < 0.03f;      // 小臂再长，拇指最远也只到 0.72 × 35 厘米
        Console.WriteLine($"{(calm ? "通过  " : "不对  ")}拇指：最远离手腕 {longest * 100:0.0} 厘米，{thumbs} 个里突然跳动 {leaps} 次；离微软看清楚的 {apart.Count} 个，中位数 {near * 100:0.0} 厘米");
        if (!calm) Environment.Exit(1);
        if (scene == null) return;
        int left = real.Where(k => k.Key != k.Value).Select(k => k.Value).Distinct().Count(), late = back - From - Gone; bool ok = left > 0 && came.Count == left && late <= 30 && wrong == 0 && swaps == 0;
        Console.WriteLine($"{(ok ? "通过  " : "不对  ")}{scene}：离开的 {left} 人里 {came.Count} 人认回了原来的位置，最慢 {(back < 0 ? "——" : (late / 30.0).ToString("0.00"))} 秒，站错位置 {wrong} 帧，分配变动 {swaps} 次");
        if (!ok) Environment.Exit(1);
    }
}
