using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;

namespace KinectMoCap
{
    // 演示来源的测试：和 Mac 版对照关节、深度，量速度和帧率，存几张图看。
    //   DemoTest.cs <Mac 版导出的文件夹> <输出文件夹>
    // Mac 版导出：joints.f32（1800 帧 x 2 人 x 25 关节 x xyz），depth_N.u16 / ir_N.u16（第 N 帧）
    static class DemoTest
    {
        static readonly int[] frames = { 0, 95, 300, 517, 900, 1333, 1799 };
        static int failures;
        static void Check(bool ok, string what) { Console.WriteLine((ok ? "  通过  " : "  不通过 ") + what); if (!ok) failures++; }
        static double Pct(List<double> v, double p) { if (v.Count == 0) return double.NaN; v.Sort(); return v[Math.Min(v.Count - 1, (int)(p * v.Count))]; }

        static int Main(string[] args)
        {
            string swift = args[0], outDir = args[1]; Directory.CreateDirectory(outDir);
            var cal = Calibration.Standard;

            Console.WriteLine("== 关节与 Mac 版对照（60 秒，1800 帧）");
            var raw = File.ReadAllBytes(Path.Combine(swift, "joints.f32")); var js = new float[raw.Length / 4]; Buffer.BlockCopy(raw, 0, js, 0, raw.Length);
            double worst = 0; int at = 0;
            for (int n = 0; n < 1800; n++) for (int p = 0; p < 2; p++)
            {
                var j = DemoSource.Pose(p, n / 30f);
                for (int k = 0; k < 25; k++)
                {
                    int i = ((n * 2 + p) * 25 + k) * 3; double d = (j[k] - new Vector3(js[i], js[i + 1], js[i + 2])).Length();
                    if (d > worst) { worst = d; at = n; }
                }
            }
            Console.WriteLine($"  最大差 {worst * 1000:0.0000} 毫米（第 {at} 帧）"); Check(worst < 0.001, "关节最大差 < 1 毫米");

            var demo = new DemoSource();
            Console.WriteLine("== 深度与 Mac 版对照");
            var inBody = new List<double>(); var inRoom = new List<double>(); var fitMine = new List<double>(); var fitSwift = new List<double>(); var fitDiff = new List<double>();
            int onlyMine = 0, onlySwift = 0, both = 0;
            foreach (int n in frames)
            {
                var sd = Read16(Path.Combine(swift, $"depth_{n}.u16")); var si = Read16(Path.Combine(swift, $"ir_{n}.u16"));
                var f = demo.Make(n);
                var pb = new List<double>(); var pr = new List<double>();
                for (int i = 0; i < K2.DepthCount; i++)
                {
                    bool sBody = sd[i] > 0 && si[i] * Math.Max(0.3, sd[i] * sd[i] * 1e-6) / 9000 > 0.85, mBody = f.BodyIndex[i] != 255;
                    if (sd[i] == 0 || f.Depth[i] == 0) continue;
                    double d = Math.Abs(f.Depth[i] - sd[i]);
                    if (sBody && mBody) { both++; inBody.Add(d); pb.Add(d); } else if (sBody) onlySwift++; else if (mBody) onlyMine++; else { inRoom.Add(d); pr.Add(d); }
                }
                // 深度表面贴着关节：每个关节投到深度画面上，表面比关节近多少
                for (int p = 0; p < 2; p++) foreach (var q in DemoSource.Pose(p, n / 30f))
                {
                    int x = (int)Math.Round(cal.Fx * q.X / q.Z + cal.Cx), y = (int)Math.Round(cal.Cy - cal.Fy * q.Y / q.Z), i = y * K2.DepthW + x;
                    if (f.Depth[i] == 0 || sd[i] == 0) continue;
                    double a = q.Z * 1000 - f.Depth[i], b = q.Z * 1000 - sd[i];
                    fitMine.Add(a); fitSwift.Add(b); fitDiff.Add(Math.Abs(a - b));
                }
                Console.WriteLine($"  第 {n} 帧：人身上 {pb.Count} 点，差的中位数 {Pct(pb, 0.5):0.0} 毫米，95% {Pct(pb, 0.95):0.0} 毫米；房间 95% {Pct(pr, 0.95):0.0} 毫米");
                if (n == 517) { SaveDepth(Path.Combine(outDir, "depth_517.png"), f.Depth); SaveDiff(Path.Combine(outDir, "depthdiff_517.png"), f.Depth, sd); SaveIr(Path.Combine(outDir, "ir_517.png"), f.Infrared); SaveIndex(Path.Combine(outDir, "index_517.png"), f.BodyIndex); }
                if (n == 0 || n == 517) TestMac.Png(Path.Combine(outDir, $"color_{n}.png"), f.Color.Pixels, K2.ColorW, K2.ColorH);
                f.Dispose();
            }
            Console.WriteLine($"  人身上（两边都是人）：中位数 {Pct(inBody, 0.5):0.0} 毫米，95% {Pct(inBody, 0.95):0.0} 毫米，99% {Pct(inBody, 0.99):0.0} 毫米");
            Console.WriteLine($"  房间（两边都不是人）：中位数 {Pct(inRoom, 0.5):0.0} 毫米，95% {Pct(inRoom, 0.95):0.0} 毫米");
            Console.WriteLine($"  轮廓：两边都是人 {both}，只有这边是人 {onlyMine}，只有 Mac 版是人 {onlySwift}");
            Console.WriteLine($"  关节到表面：这边中位数 {Pct(fitMine, 0.5):0.0} 毫米，Mac 版 {Pct(fitSwift, 0.5):0.0} 毫米；两边之差中位数 {Pct(fitDiff, 0.5):0.0}，90% {Pct(fitDiff, 0.9):0.0} 毫米（{fitDiff.Count} 个关节）");
            Check(Pct(inBody, 0.5) < 5 && Pct(inBody, 0.95) < 20, "人身上的深度与 Mac 版一致（中位数 < 5 毫米，95% < 20 毫米）");
            Check(onlyMine + onlySwift < 0.05 * both, "轮廓相差不到 5%");

            Console.WriteLine("== 每帧用时（彩色 + 深度 + 红外 + 人体编号 + 骨架）");
            foreach (int threads in new[] { 0, 1 })
            {
                var ms = new List<double>();
                for (int n = 0; n < 40; n++) { var w = Stopwatch.StartNew(); var f = demo.Make(600 + n, threads); ms.Add(w.Elapsed.TotalMilliseconds); f.Dispose(); }
                ms.RemoveRange(0, 5);
                Console.WriteLine($"  {(threads == 0 ? "多线程（" + Environment.ProcessorCount + " 核）" : "单线程")}：中位数 {Pct(ms, 0.5):0.0} 毫米秒，最慢 {Pct(ms, 1):0.0} 毫秒".Replace("毫米秒", "毫秒"));
                if (threads == 0) Check(Pct(ms, 0.5) <= 12, "多线程每帧 <= 12 毫秒");
            }

            Console.WriteLine("== 用不到彩色照片的时候");
            {
                var ms = new List<double>();
                for (int n = 0; n < 40; n++) { var w = Stopwatch.StartNew(); demo.Make(600 + n, 0, false).Dispose(); ms.Add(w.Elapsed.TotalMilliseconds); }
                Console.WriteLine($"  不画彩色，每帧中位数 {Pct(ms, 0.5):0.0} 毫秒");
                Frame a = demo.Make(610, 0, false), b = demo.Make(610);
                Check(a.Color == null && b.Color != null && a.Depth.SequenceEqual(b.Depth) && a.Infrared.SequenceEqual(b.Infrared) && a.BodyIndex.SequenceEqual(b.BodyIndex), "少的只是彩色，深度、红外、人体编号一点不差");
                a.Dispose(); b.Dispose();
                bool show = false; var lazy = new DemoSource { NeedsColor = () => Volatile.Read(ref show) }; var seen = new List<bool>();
                lazy.OnFrame = f => { lock (seen) seen.Add(f.Color != null); f.Dispose(); };
                bool[] Take(int wait) { lock (seen) seen.Clear(); Thread.Sleep(wait); lock (seen) return seen.ToArray(); }
                lazy.Start(); bool[] idle = Take(1000);
                Volatile.Write(ref show, true); bool[] shown = Take(500);
                Volatile.Write(ref show, false); Take(100); var quiet = new CountSink(); lazy.Sink = quiet; bool[] taped = Take(500); lazy.Stop();
                Check(idle.Length > 25 && idle.Count(c => c) >= idle.Length / 6 - 1 && idle.Count(c => c) <= idle.Length / 6 + 2, $"用不到时每 6 张画一张（{idle.Count(c => c)}/{idle.Length}）");
                Check(shown.Length > 12 && shown.Skip(2).All(c => c), $"一要显示，马上每张都有（{shown.Count(c => c)}/{shown.Length}）");
                Check(taped.Length > 12 && taped.Skip(2).All(c => c) && quiet.Colors == quiet.Depths && quiet.Colors >= taped.Length - 2, $"一开始录制，每张都有彩色（{quiet.Colors}/{quiet.Depths}）");
            }

            Console.WriteLine("== 播放 5 秒");
            var src = new DemoSource(); var sink = new CountSink(); src.Sink = sink;
            var got = new List<Frame>(); var arrive = new List<double>(); var states = new List<SourceStatus>(); int after = 0; bool stopped = false;
            src.OnStatus = s => { lock (states) states.Add(s); };
            src.OnFrame = f => { if (Volatile.Read(ref stopped)) Interlocked.Increment(ref after); lock (got) { got.Add(f); arrive.Add(Clock.Now); } f.Color.Release(); f.Color = null; };
            src.Start(); src.Start();
            Thread.Sleep(5000);
            src.Stop(); Volatile.Write(ref stopped, true); int count = got.Count; Thread.Sleep(300);
            var gaps = new List<double>(); for (int i = 1; i < arrive.Count; i++) gaps.Add((arrive[i] - arrive[i - 1]) * 1000);
            double fps = (arrive.Count - 1) / (arrive[arrive.Count - 1] - arrive[0]);
            Console.WriteLine($"  {count} 帧，{fps:0.00} 帧/秒，间隔中位数 {Pct(gaps, 0.5):0.0} 毫秒，最短 {Pct(gaps, 0):0.0}，最长 {Pct(gaps, 1):0.0}；编号 {got[0].Index}–{got[got.Count - 1].Index}");
            Check(fps > 29.5 && fps < 30.5, "约每秒 30 帧");
            Check(after == 0 && got.Count == count, "Stop 返回后没有回调");
            Check(states.Count == 1 && states[0].State == SourceState.Running, "状态报一次“运行中”");
            Check(sink.Colors == count && sink.Depths == count && sink.Line.StartsWith("{\"bodyTicks\":"), $"录制出口每帧都收到彩色和深度（{sink.Colors}/{sink.Depths}）");
            Check(got.All(f => f.Depth != null && f.Infrared != null && f.BodyIndex != null) && got.Select(f => f.Depth).Distinct().Count() == got.Count, "每帧都是新的深度数组");
            int last = got[got.Count - 1].Index; got.Clear(); arrive.Clear(); Volatile.Write(ref stopped, false);
            src.Start(); Thread.Sleep(1000); src.Stop();
            Check(got.Count >= 25 && got[0].Index >= last + 1 && got[0].Index <= last + 3, $"停止后再启动，接着往下走（{got.Count} 帧，从第 {got[0].Index} 帧开始）");

            Console.WriteLine("== 骨架（微软 SDK 的样子）");
            var errs = new List<double>(); int inferred = 0, joints = 0, closed = 0, open = 0, hands = 0; double worstQ = 0; bool idsOk = true;
            for (int n = 0; n < 1800; n += 6)
            {
                var f = demo.Make(n);
                for (int p = 0; p < 2; p++)
                {
                    var b = f.Bodies[p]; var truth = DemoSource.Pose(p, n / 30f);
                    idsOk &= b.Id == DemoSource.FirstId + (ulong)p && b.Seat == p && b.ClippedEdges == 0;
                    for (int k = 0; k < 25; k++)
                    {
                        errs.Add((b.Position[k] - truth[k]).Length() * 1000); joints++; if (b.State[k] == Seen.Inferred) inferred++;
                        var q = b.Orientation[k]; int par = Skeleton.Parent[k];
                        if (q.LengthSquared() > 0) { var bone = Vector3.Normalize(par < 0 ? truth[1] - truth[0] : truth[k] - truth[par]); worstQ = Math.Max(worstQ, (Vector3.Transform(Vector3.UnitY, q) - bone).Length()); }
                    }
                    foreach (var h in new[] { b.HandLeft, b.HandRight }) { hands++; if (h == Hand.Closed) closed++; if (h == Hand.Open) open++; }
                }
                if (n == 0) Console.WriteLine("  " + SdkBodies.Line(f.DepthTicks, f.DepthTicks, f.Floor, f.Bodies).Substring(0, 300) + "…");
                f.Dispose();
            }
            double rms = Math.Sqrt(errs.Sum(e => e * e) / errs.Count);
            Console.WriteLine($"  误差 均方根 {rms:0.0} 毫米，最大 {Pct(errs, 1):0.0} 毫米；推测的关节 {inferred}/{joints}；手 张 {open} 握 {closed} 不知道 {hands - open - closed}；朝向 Y 轴与骨头最大偏差 {worstQ:0.0000}");
            Check(idsOk, "编号固定、座位 0 和 1");
            Check(rms > 5 && rms < 11, "误差约 8 毫米");
            Check(inferred > 0 && inferred < joints / 20, "偶尔有被挡住的手");
            Check(closed > 0 && open > closed, "手时张时握");
            Check(worstQ < 1e-3, "朝向的 Y 轴沿着骨头");
            Console.WriteLine(failures == 0 ? "全部通过" : failures + " 项不通过");
            return failures == 0 ? 0 : 1;
        }

        sealed class CountSink : IRawSink
        {
            public int Colors, Depths; public string Line = "";
            public void Color(ColorImage image, RawMeta m) { Interlocked.Increment(ref Colors); }
            public void Depth(ushort[] depth, ushort[] infrared, byte[] bodyIndex, string sdkBodies, RawMeta m) { Interlocked.Increment(ref Depths); Line = sdkBodies; }
        }

        static ushort[] Read16(string path) { var b = File.ReadAllBytes(path); var v = new ushort[b.Length / 2]; Buffer.BlockCopy(b, 0, v, 0, b.Length); return v; }
        static void Save(string path, int w, int h, Func<int, (byte, byte, byte)> px)
        {
            var b = new byte[w * h * 4];
            for (int i = 0; i < w * h; i++) { var (r, g, bl) = px(i); b[i * 4] = bl; b[i * 4 + 1] = g; b[i * 4 + 2] = r; b[i * 4 + 3] = 255; }
            TestMac.Png(path, b, w, h);
        }
        static void SaveDepth(string path, ushort[] d) => Save(path, K2.DepthW, K2.DepthH, i => { if (d[i] == 0) return (255, 0, 255); byte v = (byte)Math.Max(0, Math.Min(255, 255 - (d[i] - 1500) / 12)); return (v, v, v); });
        static void SaveIr(string path, ushort[] ir) => Save(path, K2.DepthW, K2.DepthH, i => { byte v = (byte)Math.Min(255, ir[i] / 6); return (v, v, v); });
        static void SaveIndex(string path, byte[] x) => Save(path, K2.DepthW, K2.DepthH, i => x[i] == 0 ? ((byte)230, (byte)80, (byte)60) : x[i] == 1 ? ((byte)60, (byte)140, (byte)230) : ((byte)30, (byte)30, (byte)30));
        // 红：这边更远；蓝：这边更近；满色 = 20 毫米
        static void SaveDiff(string path, ushort[] a, ushort[] b) => Save(path, K2.DepthW, K2.DepthH, i =>
        {
            if (a[i] == 0 || b[i] == 0) return (0, 0, 0);
            int d = a[i] - b[i]; byte v = (byte)Math.Min(255, Math.Abs(d) * 255 / 20);
            return d > 0 ? (v, (byte)0, (byte)0) : ((byte)0, (byte)0, v);
        });
    }
}
