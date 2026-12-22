using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Reflection;

namespace KinectMoCap
{
    // Picture 的测试：
    //   PictureTest.cs <Mac 画面文件夹> <输出文件夹> [样本,…]   与 Mac 版 ViewRenderer 逐像素比较，并把 Windows 版的画面存成 .bgra
    //   PictureTest.cs bench <Mac 画面文件夹> <样本>             每种画面多线程、单线程各要多久，每帧产生多少垃圾
    //   PictureTest.cs rules <Mac 画面文件夹> <样本>             深度缺帧、舞者被挡、暂停重画、没有彩色画面、没有标题
    // Mac 画面由 picture_dump_main.swift 生成：<样本>.frame 和 <样本>_<画面>.bgra
    static class PictureTest
    {
        struct Sample { public TrackedFrame Frame; public Avatars[] Avatars; public CalibrationMaps Maps; }
        struct View { public string Name; public ViewMode Mode; public Ratio Ratio; public bool Flip; public bool Compare; }
        static readonly View[] views = {
            V("trio23", ViewMode.Trio, Ratio.TwoToThree), V("trio12", ViewMode.Trio, Ratio.OneToTwo), V("trio11", ViewMode.Trio, Ratio.OneToOne), V("trioflip", ViewMode.Trio, Ratio.TwoToThree, true),
            V("color", ViewMode.Color), V("colorflip", ViewMode.Color, flip: true), V("depth", ViewMode.Depth), V("depthflip", ViewMode.Depth, flip: true),
            V("infrared", ViewMode.Infrared), V("index", ViewMode.Index), V("cloud", ViewMode.Cloud), V("cloudflip", ViewMode.Cloud, flip: true),
            V("overview", ViewMode.Overview, compare: false), V("sticks", ViewMode.Sticks, compare: false) };
        static View V(string n, ViewMode m, Ratio r = Ratio.TwoToThree, bool flip = false, bool compare = true) => new View { Name = n, Mode = m, Ratio = r, Flip = flip, Compare = compare };

        static int Main(string[] args)
        {
            if (args[0] == "bench") return Bench(args[1], args[2]);
            if (args[0] == "rules") return Rules(args[1], args[2]);
            string mac = args[0], outDir = args[1]; Directory.CreateDirectory(outDir);
            var names = new List<string>();
            if (args.Length > 2) names.AddRange(args[2].Split(','));
            else foreach (string f in Directory.GetFiles(mac, "*.frame")) if (!Path.GetFileName(f).StartsWith("._")) names.Add(Path.GetFileNameWithoutExtension(f));
            names.Sort();
            var p = new Picture { Label = s => TestMac.Text(s, 19, false) };
            int bad = 0;
            Console.WriteLine("样本        画面        平均差(/255)  差>24 的像素   目标");
            foreach (string n in names)
            {
                Sample s = Load(Path.Combine(mac, n + ".frame"));
                foreach (View v in views)
                {
                    p.Reset();
                    ColorImage img = p.Draw(s.Frame, s.Avatars[(int)v.Ratio], s.Maps, Options(v));
                    File.WriteAllBytes(Path.Combine(outDir, n + "_" + v.Name + ".bgra"), img.Pixels);
                    if (v.Compare)
                    {
                        byte[] m = File.ReadAllBytes(Path.Combine(mac, n + "_" + v.Name + ".bgra"));
                        double mean; double share = Diff(m, img.Pixels, out mean);
                        double goal = v.Mode == ViewMode.Cloud ? 4 : 1.5; bool ok = mean < goal; if (!ok) bad++;
                        Console.WriteLine("{0,-11} {1,-11} {2,8:0.000}    {3,8:0.0000}%    < {4}  {5}", n, v.Name, mean, share * 100, goal, ok ? "" : "超出");
                    }
                    img.Release();
                }
            }
            Console.WriteLine(bad == 0 ? "全部达标" : bad + " 项超出目标");
            return bad == 0 ? 0 : 1;
        }

        static RenderOptions Options(View v) { var o = RenderOptions.Default; o.Mode = v.Mode; o.Ratio = v.Ratio; o.Flip = v.Flip; return o; }

        /// 返回差别超过 24/255 的像素占多少；mean = 每个颜色通道平均差多少（/255）
        static double Diff(byte[] a, byte[] b, out double mean)
        {
            long sum = 0, far = 0;
            for (int i = 0; i < a.Length; i += 4)
            {
                int d0 = Math.Abs(a[i] - b[i]), d1 = Math.Abs(a[i + 1] - b[i + 1]), d2 = Math.Abs(a[i + 2] - b[i + 2]);
                sum += d0 + d1 + d2; if (Math.Max(d0, Math.Max(d1, d2)) > 24) far++;
            }
            mean = sum / (a.Length / 4 * 3.0); return far / (a.Length / 4.0);
        }

        // ───────────── 读 Mac 导出的一帧 ─────────────

        static Sample Load(string path)
        {
            using (var r = new BinaryReader(File.OpenRead(path)))
            {
                var fr = new Frame { Time = r.ReadDouble() };
                Vector4? floor = V4(r);
                var c = new Calibration { Fx = r.ReadSingle(), Fy = r.ReadSingle(), Cx = r.ReadSingle(), Cy = r.ReadSingle(), K1 = r.ReadSingle(), K2_ = r.ReadSingle(), K3 = r.ReadSingle(), P1 = r.ReadSingle(), P2 = r.ReadSingle(),
                                          CFx = r.ReadSingle(), CFy = r.ReadSingle(), CCx = r.ReadSingle(), CCy = r.ReadSingle(), ShiftD = r.ReadSingle(), ShiftM = r.ReadSingle() };
                for (int i = 0; i < 10; i++) c.Mx[i] = r.ReadSingle();
                for (int i = 0; i < 10; i++) c.My[i] = r.ReadSingle();
                if (r.ReadInt32() != 0) fr.Depth = U16(r);
                if (r.ReadInt32() != 0) fr.Infrared = U16(r);
                var t = new TrackedFrame(fr) { BodyIndex = r.ReadBytes(r.ReadInt32()), Floor = floor };
                if (r.ReadInt32() != 0) { fr.Color = ColorImage.Rent(); r.Read(fr.Color.Pixels, 0, fr.Color.Pixels.Length); }
                int n = r.ReadInt32();
                for (int i = 0; i < n; i++) t.Bodies.Add(ReadBody(r));
                var av = new Avatars[3];
                for (int k = 0; k < 3; k++)
                {
                    var a = new Avatars { Ratio = (Ratio)r.ReadInt32(), Upper = r.ReadInt32(), Lower = r.ReadInt32() };
                    a.Own[0] = ReadBody(r); a.Own[1] = ReadBody(r); a.Shared = ReadBody(r);
                    for (int i = 0; i < 3; i++) a.Shift[i] = new Vector2(r.ReadSingle(), r.ReadSingle());
                    a.Floor = V4(r); av[(int)a.Ratio] = a;
                }
                return new Sample { Frame = t, Avatars = av, Maps = new CalibrationMaps(c) };
            }
        }
        static Vector4? V4(BinaryReader r) { bool has = r.ReadInt32() != 0; var v = new Vector4(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()); return has ? v : (Vector4?)null; }
        static ushort[] U16(BinaryReader r) { var b = r.ReadBytes(K2.DepthCount * 2); var u = new ushort[K2.DepthCount]; Buffer.BlockCopy(b, 0, u, 0, b.Length); return u; }
        static Body ReadBody(BinaryReader r)
        {
            if (r.ReadInt32() == 0) return null;
            var b = new Body { TrackingId = r.ReadInt32(), Slot = r.ReadInt32(), Index = r.ReadInt32(), HandLeft = (Hand)r.ReadInt32(), HandRight = (Hand)r.ReadInt32(),
                               HandLeftConfidence = r.ReadSingle(), HandRightConfidence = r.ReadSingle(), Confidence = r.ReadSingle() };
            for (int k = 0; k < K2.Joints; k++)
                b.Joints[k] = new Joint { Position = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()), Color = new Vector2(r.ReadSingle(), r.ReadSingle()), Depth = new Vector2(r.ReadSingle(), r.ReadSingle()),
                                          Orientation = new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()), State = (Seen)r.ReadInt32(), Confidence = r.ReadSingle() };
            return b;
        }

        // ───────────── 速度 ─────────────

        static readonly MethodInfo allocated = typeof(GC).GetMethod("GetTotalAllocatedBytes", new[] { typeof(bool) });
        static long Allocated() => (long)allocated.Invoke(null, new object[] { true });

        static int Bench(string mac, string name)
        {
            Sample s = Load(Path.Combine(mac, name + ".frame"));
            var p = new Picture { Label = t => TestMac.Text(t, 19, false) };
            Console.WriteLine("画面        多线程中位/最慢 ms   单线程中位 ms   每帧垃圾 KB   （{0} 核）", Environment.ProcessorCount);
            foreach (View v in views)
            {
                if (v.Name.EndsWith("flip") || v.Name == "trio12" || v.Name == "trio11") continue;
                RenderOptions o = Options(v); Avatars a = s.Avatars[(int)v.Ratio];
                double[] many = Times(p, s, a, o, 40, Environment.ProcessorCount);
                long before = Allocated(); for (int i = 0; i < 20; i++) Draw(p, s, a, o, i); long garbage = (Allocated() - before) / 20;
                double[] one = Times(p, s, a, o, 8, 1);
                Console.WriteLine("{0,-11} {1,8:0.00} / {2,5:0.00}   {3,12:0.00}   {4,10:0.0}", v.Name, many[many.Length / 2], many[many.Length - 1], one[one.Length / 2], garbage / 1024.0);
            }
            return 0;
        }
        /// 每次换一个时间，免得被当成同一帧重画
        static void Draw(Picture p, Sample s, Avatars a, RenderOptions o, int i)
        {
            var f = new Frame { Time = s.Frame.Sensor.Time + i * 0.001, Color = s.Frame.Sensor.Color, Depth = s.Frame.Sensor.Depth, Infrared = s.Frame.Sensor.Infrared };
            var t = new TrackedFrame(f) { BodyIndex = s.Frame.BodyIndex, Floor = s.Frame.Floor }; t.Bodies.AddRange(s.Frame.Bodies);
            p.Draw(t, a, s.Maps, o).Release();
        }
        static double[] Times(Picture p, Sample s, Avatars a, RenderOptions o, int n, int threads)
        {
            p.Threads = threads; for (int i = 0; i < 3; i++) Draw(p, s, a, o, i);
            var t = new double[n]; for (int i = 0; i < n; i++) { Draw(p, s, a, o, i); t[i] = p.Milliseconds; }
            Array.Sort(t); return t;
        }

        // ───────────── 规则 ─────────────

        static int fails;
        static void Check(bool ok, string what) { Console.WriteLine((ok ? "通过  " : "失败  ") + what); if (!ok) fails++; }
        static TrackedFrame At(Sample s, double time, bool depth = true, bool color = true, bool sameBodies = true)
        {
            Frame g = s.Frame.Sensor;
            var f = new Frame { Time = time, Color = color ? g.Color : null, Depth = depth ? g.Depth : null, Infrared = depth ? g.Infrared : null };
            var t = new TrackedFrame(f) { BodyIndex = depth ? s.Frame.BodyIndex : null, Floor = s.Frame.Floor }; if (sameBodies) t.Bodies.AddRange(s.Frame.Bodies);
            return t;
        }
        static byte[] Shot(Picture p, TrackedFrame t, Avatars a, CalibrationMaps m, RenderOptions o) { ColorImage i = p.Draw(t, a, m, o); var b = (byte[])i.Pixels.Clone(); i.Release(); return b; }
        static bool Same(byte[] a, byte[] b) { for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false; return true; }
        static bool Blank(byte[] a) { for (int i = 0; i < a.Length; i += 4) if (a[i] != 9 || a[i + 1] != 8 || a[i + 2] != 8 || a[i + 3] != 255) return false; return true; }
        static int Lit(byte[] a, int x0, int x1) { int n = 0; for (int y = 0; y < K2.ColorH; y++) for (int x = x0; x < x1; x++) { int i = (y * K2.ColorW + x) * 4; if (a[i] + a[i + 1] + a[i + 2] > 120) n++; } return n; }

        static int Rules(string mac, string name)
        {
            Sample s = Load(Path.Combine(mac, name + ".frame")); double t0 = s.Frame.Sensor.Time; Avatars a = s.Avatars[2];
            var p = new Picture { Label = x => TestMac.Text(x, 19, false) };
            RenderOptions o = RenderOptions.Default;

            foreach (ViewMode m in new[] { ViewMode.Depth, ViewMode.Infrared, ViewMode.Index, ViewMode.Cloud })
            {
                o.Mode = m; p.Reset();
                byte[] a0 = Shot(p, At(s, t0), a, s.Maps, o), a1 = Shot(p, At(s, t0 + 0.2, false), a, s.Maps, o), a2 = Shot(p, At(s, t0 + 0.4, false, sameBodies: false), a, s.Maps, o);
                Check(Same(a0, a1) && Blank(a2) && !Blank(a0), m.Title() + "：缺深度 0.2 秒沿用上一张，0.4 秒后变空");
            }

            o.Mode = ViewMode.Infrared; p.Reset();
            TrackedFrame still = At(s, t0); byte[] b0 = Shot(p, still, a, s.Maps, o), b1 = Shot(p, still, a, s.Maps, o), b2 = Shot(p, At(s, t0 + 0.033), a, s.Maps, o);
            Check(Same(b0, b1) && !Same(b0, b2), "红外：暂停时同一帧重画完全一样，下一帧白点继续调整");
            foreach (ViewMode m in new[] { ViewMode.Overview, ViewMode.Trio, ViewMode.Cloud })
            {
                o.Mode = m; p.Reset(); b0 = Shot(p, still, a, s.Maps, o); b1 = Shot(p, still, a, s.Maps, o);
                Check(Same(b0, b1), m.Title() + "：暂停时同一帧重画完全一样");
            }

            // 舞者被挡住：0.3 秒内还在，0.6 秒后不见；换比例立刻不见
            o.Mode = ViewMode.Trio; p.Reset();
            var gone = new Avatars { Ratio = a.Ratio, Upper = a.Upper, Lower = a.Lower, Shared = null }; gone.Own[1] = a.Own[1]; Array.Copy(a.Shift, gone.Shift, 3);
            int x0 = 0, x1 = 640;                                            // 人物一那一格
            byte[] c0 = Shot(p, At(s, t0), a, s.Maps, o), c1 = Shot(p, At(s, t0 + 0.3), gone, s.Maps, o), c2 = Shot(p, At(s, t0 + 0.6), gone, s.Maps, o);
            Check(Lit(c0, x0, x1) > 2000 && Lit(c1, x0, x1) == Lit(c0, x0, x1) && Lit(c2, x0, x1) == 0, "三个火柴人：人物一被挡住 0.3 秒时姿势停住，0.6 秒后退场");
            p.Reset(); Shot(p, At(s, t0), a, s.Maps, o);
            var other = new Avatars { Ratio = Ratio.OneToOne }; other.Own[1] = a.Own[1]; Array.Copy(a.Shift, other.Shift, 3);
            c1 = Shot(p, At(s, t0 + 0.1), other, s.Maps, o);
            Check(Lit(c1, x0, x1) == 0, "三个火柴人：换了比例，被挡住的那位立刻退场");

            // 没有彩色画面：暗底加骨架
            o.Mode = ViewMode.Color; p.Reset();
            byte[] d0 = Shot(p, At(s, t0, color: false), a, s.Maps, o); int bright = Lit(d0, 0, K2.ColorW), dark = 0;
            for (int i = 0; i < d0.Length; i += 4) if (d0[i] == 9 && d0[i + 1] == 8 && d0[i + 2] == 8) dark++;
            Check(bright > 2000 && dark > d0.Length / 4 * 9 / 10, "彩色：没有彩色画面时是暗底加骨架（亮像素 " + bright + "）");
            o.Mode = ViewMode.Overview; p.Reset(); Shot(p, At(s, t0, color: false), a, s.Maps, o);
            Check(true, "总览：没有彩色画面时照常画");

            // 没有标题
            var bare = new Picture(); o.Mode = ViewMode.Overview;
            byte[] e0 = Shot(bare, At(s, t0), a, s.Maps, o), e1 = Shot(p, At(s, t0 + 1), a, s.Maps, o);
            Check(!Same(e0, e1), "总览：Label 为空时不画标题，照常出图");
            bare.Label = x => null; Shot(bare, At(s, t0 + 2), a, s.Maps, o);
            Check(true, "总览：Label 返回空时照常出图");
            // 没有 avatar、没有标定
            foreach (ViewMode m in new[] { ViewMode.Trio, ViewMode.Cloud, ViewMode.Sticks, ViewMode.Overview }) { o.Mode = m; Shot(p, At(s, t0 + 3), null, null, o); }
            Check(true, "没有 avatar、没有标定时各种画面照常出图");
            Console.WriteLine(fails == 0 ? "规则全部通过" : fails + " 条失败");
            return fails == 0 ? 0 : 1;
        }
    }
}
