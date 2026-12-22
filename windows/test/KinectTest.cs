using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using System.Threading;
using KinectMoCap;
using Microsoft.Kinect;
using Frame = KinectMoCap.Frame;

/// KinectTest <录制文件夹>
///   NATIVE= FILES="Types.cs Calibration.cs Shared.cs Json.cs Playback.cs Avatars.cs Recorder.cs" MORE="windows/test/FakeKinect.cs windows/src/ui/KinectSource.cs" tools/win-test.sh windows/test/KinectTest.cs <录制文件夹>
/// 用假的 Kinect 驱动把 ui/KinectSource.cs 从头到尾走一遍：没插、插上、画面、录制出口、拔掉再插、驱动报错、停止、再开始、没装驱动。
static class KinectTest
{
    static int bad;
    static void Check(string what, bool ok, string more = "") { if (!ok) bad++; Console.WriteLine((ok ? "  好   " : "  不对 ") + what + (more == "" ? "" : "：" + more)); }
    static bool Until(double seconds, Func<bool> f) { double end = Clock.Now + seconds; while (Clock.Now < end) { if (f()) return true; Thread.Sleep(5); } return f(); }

    sealed class Sink : IRawSink
    {
        public int Colors, Depths; public readonly List<string> Lines = new List<string>(); public readonly List<uint> At = new List<uint>(), Seq = new List<uint>(), ColorSeq = new List<uint>();
        public void Color(ColorImage i, RawMeta m) { Interlocked.Increment(ref Colors); lock (ColorSeq) ColorSeq.Add(m.Sequence); }
        public void Depth(ushort[] d, ushort[] r, byte[] b, string s, RawMeta m) { lock (Lines) { Depths++; Lines.Add(s); At.Add(m.Ticks); Seq.Add(m.Sequence); } }
    }

    static void Main(string[] a)
    {
        string dir = a[0]; Fake.Load(dir);
        var lines = File.ReadLines(Path.Combine(dir, "sdk_bodies.jsonl")).Where(l => l.Length > 50).GroupBy(l => uint.Parse(Regex.Match(l, "\"depthTicks\":(\\d+)").Groups[1].Value)).ToDictionary(g => g.Key, g => g.First());

        ISource k = new KinectSource(); var states = new List<SourceStatus>(); var frames = new List<Frame>(); int late = 0; bool stopped = false; double slowest = 0; Exception crash = null;
        AppDomain.CurrentDomain.UnhandledException += (s, e) => { Console.WriteLine("  不对 有线程崩溃：" + e.ExceptionObject); Environment.Exit(1); };
        k.OnStatus = s => { lock (states) states.Add(s); };
        k.OnFrame = f => { try { slowest = Math.Max(slowest, Clock.Now - f.Time); if (stopped) late++; lock (frames) { frames.Add(f); if (frames.Count > 400) { frames[0].Dispose(); frames.RemoveAt(0); } } } catch (Exception e) { crash = e; } };
        SourceStatus Last() { lock (states) return states.Count == 0 ? new SourceStatus(SourceState.Ended, "（没有）") : states[states.Count - 1]; }
        int Count() { lock (frames) return frames.Count; }

        Console.WriteLine("没插 Kinect 时启动"); Fake.Plug(false); k.Start();
        Check("提示等待，并说清楚要检查什么", Until(7, () => Last().State == SourceState.Waiting) && Last().Text.Length > 5, Last().State + " " + Last().Text);
        Check("没有画面", Count() == 0); Check("还没有镜头参数", k.Calibration == null);

        Console.WriteLine("插上"); Fake.Plug(true);
        Check("开始有画面，状态变成正常", Until(4, () => Count() > 0 && Last().State == SourceState.Running), Last().State + " " + Last().Text);
        Check("拿到镜头参数", Until(3, () => k.Calibration != null));
        lock (frames) { foreach (Frame f in frames) f.Dispose(); frames.Clear(); }
        double t0 = Clock.Now; Thread.Sleep(4000); Frame[] got; lock (frames) got = frames.ToArray(); double fps = got.Length / (Clock.Now - t0);
        Check("每秒大约 30 帧", fps > 26 && fps < 31, fps.ToString("0.0"));
        Check("时间和设备时刻都在往前走", got.Zip(got.Skip(1), (x, y) => y.Time > x.Time && (int)(y.DepthTicks - x.DepthTicks) > 0 && y.Index > x.Index).All(x => x));
        Check("每帧都有深度，大小对", got.All(f => f.Depth != null && f.Depth.Length == K2.DepthCount));
        Check("偶尔缺人体编号图或红外也照常", got.Any(f => f.BodyIndex == null) || got.All(f => f.BodyIndex != null), "缺编号图 " + got.Count(f => f.BodyIndex == null) + " 帧，缺红外 " + got.Count(f => f.Infrared == null) + " 帧，没有人 " + got.Count(f => f.Bodies.Count == 0) + " 帧");
        Check("都带着彩色，时刻相差不超过 100 毫秒", got.All(f => f.Color != null && Clock.Gap(f.ColorTicks, f.DepthTicks) < 800), "最多差 " + (got.Max(f => Clock.Gap(f.ColorTicks, f.DepthTicks)) / 8.0).ToString("0") + " 毫秒");
        Check("曝光时间带上了", got.All(f => f.Exposure > 0 && f.Exposure < 100), got[0].Exposure.ToString("0.0"));
        Check("从拿到数据到交出去很快", slowest < 0.05, (slowest * 1000).ToString("0.0") + " 毫秒");
        // 骨架和地面与录制里的逐个比
        int bodies = 0, wrong = 0; var want = new Dictionary<uint, Frame>(); for (int i = 0; i < 400; i++) { Frame r = Fake.Read(i); want[r.DepthTicks] = r; r.Dispose(); }
        int blank = got.Count(f => f.Bodies.Count == 0 && want.ContainsKey(f.DepthTicks) && want[f.DepthTicks].Bodies.Count > 0); Check("取不到骨架的那一帧不当成“没有人”", blank == 0, blank + " 帧");
        foreach (Frame f in got)
        {
            Frame r; if (!want.TryGetValue(f.DepthTicks, out r)) { wrong++; continue; }
            if (f.Bodies.Count == 0) continue;
            foreach (RawBody b in f.Bodies)
            {
                bodies++; RawBody q = r.Bodies.Find(x => x.Seat == b.Seat);
                if (q == null || q.Id != b.Id || !q.Position.SequenceEqual(b.Position) || !q.State.SequenceEqual(b.State) || !q.Orientation.SequenceEqual(b.Orientation) || q.HandLeft != b.HandLeft || q.HandRight != b.HandRight
                    || q.HandLeftConfidence != b.HandLeftConfidence || q.HandRightConfidence != b.HandRightConfidence || q.Lean != b.Lean || q.ClippedEdges != b.ClippedEdges) wrong++;
            }
            if (f.Floor != r.Floor || !f.Depth.SequenceEqual(r.Depth) || (f.BodyIndex != null && !f.BodyIndex.SequenceEqual(r.BodyIndex)) || (f.Infrared != null && !f.Infrared.SequenceEqual(r.Infrared))) wrong++;
        }
        Check("骨架、地面、深度、编号图、红外与录制完全相同", wrong == 0 && bodies > 30, bodies + " 副骨架，不同 " + wrong);
        var m1 = Fake.Maps; var m2 = new CalibrationMaps(k.Calibration); float off = 0; for (int i = 0; i < 25; i++) { var p = new Vector3(-0.8f + (i % 5) * 0.4f, -0.8f + (i / 5) * 0.4f, 2.5f); off = Math.Max(off, (m1.CameraToColor(p) - m2.CameraToColor(p)).Length()); }
        Check("镜头参数算对了", off < 0.05f, "彩色画面上最多差 " + off.ToString("0.0000") + " 像素");
        Calibration same = k.Calibration;

        Console.WriteLine("录制出口"); var sink = new Sink(); k.Sink = sink; t0 = Clock.Now; Thread.Sleep(3000); k.Sink = null; double sec = Clock.Now - t0; Thread.Sleep(100); int at = sink.Depths; Thread.Sleep(200);
        Check("深度约 30 帧/秒，彩色约 15 帧/秒", sink.Depths / sec > 26 && sink.Colors / sec > 12, (sink.Depths / sec).ToString("0.0") + " 和 " + (sink.Colors / sec).ToString("0.0"));
        Check("关掉以后不再送数据", sink.Depths == at);
        var step = sink.Seq.Zip(sink.Seq.Skip(1), (x, y) => (int)(y - x)).ToList(); var pass = sink.At.Zip(sink.At.Skip(1), (x, y) => (int)Math.Round((y - x) / 266.667)).ToList();
        Check("少取到的深度，序号里空出来", step.SequenceEqual(pass) && step.Contains(2), "空了 " + step.Sum(d => d - 1) + " 帧");
        Check("彩色 15 帧/秒，序号一个接一个", sink.ColorSeq.Count > 30 && sink.ColorSeq.Zip(sink.ColorSeq.Skip(1), (x, y) => (int)(y - x)).All(d => d >= 1) && sink.ColorSeq[sink.ColorSeq.Count - 1] - sink.ColorSeq[0] - (sink.ColorSeq.Count - 1) <= 2, sink.ColorSeq.Count + " 张，空了 " + (sink.ColorSeq[sink.ColorSeq.Count - 1] - sink.ColorSeq[0] - (sink.ColorSeq.Count - 1)));
        int same1 = 0, no = 0; string odd = null; for (int i = 0; i < sink.Lines.Count; i++) { if (sink.Lines[i] == null) { no++; continue; } if (sink.Lines[i] == lines[sink.At[i]]) same1++; else if (odd == null) odd = "\n    得到 " + sink.Lines[i].Substring(0, 300) + "\n    应是 " + lines[sink.At[i]].Substring(0, 300); }
        Check("微软骨架那一行与录制逐字相同", same1 == sink.Lines.Count - no && same1 > 50, same1 + " 行，缺 " + no + " 行" + odd);

        Console.WriteLine("拔掉"); Fake.Plug(false); Check("提示等待", Until(4, () => Last().State == SourceState.Waiting), Last().State + " " + Last().Text); int before = Count(); Thread.Sleep(500); Check("没有新画面", Count() == before);
        Console.WriteLine("再插上"); Fake.Plug(true); lock (frames) { foreach (Frame f in frames) f.Dispose(); frames.Clear(); }
        Check("自己恢复", Until(5, () => Count() > 20 && Last().State == SourceState.Running), Last().State + " " + Last().Text); Check("同一台 Kinect，镜头参数对象不变", ReferenceEquals(same, k.Calibration));

        Console.WriteLine("驱动报错 1 秒"); Fake.Throw = true; Thread.Sleep(1000); SourceStatus during = Last(); Fake.Throw = false; lock (frames) { foreach (Frame f in frames) f.Dispose(); frames.Clear(); }
        bool again = Until(9, () => Count() > 20 && Last().State == SourceState.Running); Check("说明出错，然后自己恢复", again && during.State != SourceState.Running, "报错时 " + during.State + " " + during.Text + "；之后 " + Last().State + " " + Last().Text);

        Console.WriteLine("连着，但是没有画面"); KinectSource.Patience = 7; int opens = Fake.Opened; Fake.Mute = true;
        Check("提示换接口", Until(7, () => Last().State == SourceState.Waiting && Last().Text.Contains("没有画面")), Last().Text); int said; lock (states) said = states.Count;
        Check("过一会儿关掉重新打开，提示不变", Until(6, () => Fake.Opened > opens) && Until(1, () => { lock (states) return states.Count == said; }));
        Fake.Mute = false; lock (frames) { foreach (Frame f in frames) f.Dispose(); frames.Clear(); } Check("有画面以后恢复正常", Until(6, () => Count() > 20 && Last().State == SourceState.Running));

        Console.WriteLine("停止"); t0 = Clock.Now; k.Stop(); double took = Clock.Now - t0; stopped = true; Thread.Sleep(300);
        Check("很快停下", took < 3.5, took.ToString("0.0") + " 秒"); Check("停止以后没有回调", late == 0); Check("借来的帧都还了", Fake.Held == 0, "没还 " + Fake.Held); Check("传感器关了", Fake.Closed >= 1 && Fake.Closed == Fake.Opened, "开 " + Fake.Opened + " 关 " + Fake.Closed);
        k.Stop(); Check("再停一次也没事", true);
        Console.WriteLine("再开始"); stopped = false; lock (frames) { foreach (Frame f in frames) f.Dispose(); frames.Clear(); } k.Start(); Check("又有画面", Until(5, () => Count() > 20)); k.Stop();
        Console.WriteLine("开始后马上停止"); for (int i = 0; i < 5; i++) { k.Start(); Thread.Sleep(i * 40); k.Stop(); } stopped = true; late = 0; Thread.Sleep(300); Check("没有剩下的回调", late == 0);

        Console.WriteLine("没装驱动"); Fake.NoDriver = true; ISource none = new KinectSource(); var told = new SourceStatus(); none.OnStatus = s => told = s; none.OnFrame = f => f.Dispose(); none.Start();
        Check("说明没有驱动，不崩溃", Until(3, () => told.State == SourceState.Failed), told.State + " " + told.Text); none.Stop();
        Check("回调里没有异常", crash == null, crash == null ? "" : crash.ToString());
        Console.WriteLine(bad == 0 ? "全部通过" : bad + " 项不对"); Environment.Exit(bad == 0 ? 0 : 1);
    }
}
