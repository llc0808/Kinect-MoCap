using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using KinectMoCap;

/// AvatarTest <文件.bin>…：文件由 Mac 版生成（avdump_main.swift），里面是骨架追踪的结果、送进 Mac 版 AvatarMaker 时的选项和它做出的 Avatars。
/// 同样的骨架送进 C# 的 AvatarMaker，比较位置、状态、朝向（不计四元数正负号）、平移量和画面坐标；另外把每副骨架单独算一遍关节朝向，和 Mac 版的 orient() 比较。
static class AvatarTest
{
    const float MaxMm = 0.1f, MaxDeg = 0.01f, MaxPx = 0.01f;

    sealed class Tally
    {
        public string Name; public int Makes, Shared, Presence, States, Meta, Shown, Bodies, OrientPresence, Flat; public double Mm, Deg, Color, Depth, Shift, Twist, Ms;
        public void Say(string s) { if (Shown++ < 12) Console.WriteLine("    " + s); }
        public bool Good => Presence == 0 && States == 0 && Meta == 0 && OrientPresence == 0 && Mm <= MaxMm && Deg <= MaxDeg && Color <= MaxPx && Depth <= MaxPx && Shift <= MaxMm;
    }

    static Body ReadBody(BinaryReader r, out bool flat)
    {
        flat = false;
        if (r.ReadByte() == 0) return null;
        var b = new Body { TrackingId = r.ReadInt32(), Slot = r.ReadInt32(), Index = r.ReadInt32() }; flat = r.ReadByte() != 0;
        for (int k = 0; k < K2.Joints; k++)
        {
            float[] v = new float[12]; for (int i = 0; i < 12; i++) v[i] = r.ReadSingle();
            b.Joints[k] = new Joint { Position = new Vector3(v[0], v[1], v[2]), Color = new Vector2(v[3], v[4]), Depth = new Vector2(v[5], v[6]), Orientation = new Quaternion(v[7], v[8], v[9], v[10]), Confidence = v[11], State = (Seen)r.ReadInt32() };
        }
        b.HandLeft = (Hand)r.ReadInt32(); b.HandRight = (Hand)r.ReadInt32(); b.HandLeftConfidence = r.ReadSingle(); b.HandRightConfidence = r.ReadSingle();
        b.Lean = new Vector2(r.ReadSingle(), r.ReadSingle()); b.ClippedEdges = r.ReadInt32(); b.Confidence = r.ReadSingle();
        return b;
    }
    static Body ReadBody(BinaryReader r) { bool f; return ReadBody(r, out f); }
    static Vector4? ReadFloor(BinaryReader r) { bool has = r.ReadByte() != 0; var f = new Vector4(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()); return has ? f : (Vector4?)null; }

    /// 两个朝向差多少度，不计正负号；全 0（没有朝向）算作不同于任何朝向
    static double Angle(Quaternion a, Quaternion b)
    {
        double m = 0, p = 0;
        double[] x = { a.X, a.Y, a.Z, a.W }, y = { b.X, b.Y, b.Z, b.W };
        for (int i = 0; i < 4; i++) { m += (x[i] - y[i]) * (x[i] - y[i]); p += (x[i] + y[i]) * (x[i] + y[i]); }
        return 4 * Math.Asin(Math.Min(1, Math.Sqrt(Math.Min(m, p)) / 2)) * 180 / Math.PI;
    }
    static bool None(Quaternion q) => q.X == 0 && q.Y == 0 && q.Z == 0 && q.W == 0;
    static double Px(Vector2 a, Vector2 b) => a.Valid() != b.Valid() ? double.PositiveInfinity : a.Valid() ? (a - b).Length() : 0;

    static void Compare(Tally t, string where, Body want, Body got)
    {
        if ((want == null) != (got == null)) { t.Presence++; t.Say($"{where}：Mac {(want == null ? "没有" : "有")}，这里{(got == null ? "没有" : "有")}"); return; }
        if (want == null) return;
        if (want.TrackingId != got.TrackingId || want.Slot != got.Slot || want.Index != got.Index || want.HandLeft != got.HandLeft || want.HandRight != got.HandRight || want.ClippedEdges != got.ClippedEdges
            || want.HandLeftConfidence != got.HandLeftConfidence || want.HandRightConfidence != got.HandRightConfidence || want.Lean != got.Lean || Math.Abs(want.Confidence - got.Confidence) > 1e-6f)
        { t.Meta++; t.Say($"{where}：编号、手或置信度不同（Mac id {want.TrackingId} 槽 {want.Slot}，这里 id {got.TrackingId} 槽 {got.Slot}）"); }
        for (int k = 0; k < K2.Joints; k++)
        {
            Joint w = want.Joints[k], g = got.Joints[k]; string j = Skeleton.Names[k];
            if (w.State != g.State) { t.States++; t.Say($"{where} {j}：状态 Mac {w.State}，这里 {g.State}"); continue; }
            double mm = (w.Position - g.Position).Length() * 1000;
            if (mm > t.Mm) { t.Mm = mm; if (mm > MaxMm) t.Say($"{where} {j}：位置差 {mm:0.000} mm"); }
            if (None(w.Orientation) != None(g.Orientation)) { t.OrientPresence++; t.Say($"{where} {j}：Mac {(None(w.Orientation) ? "没有" : "有")}朝向，这里{(None(g.Orientation) ? "没有" : "有")}"); }
            else if (!None(w.Orientation)) { double d = Angle(w.Orientation, g.Orientation); if (d > t.Deg) { t.Deg = d; if (d > MaxDeg) t.Say($"{where} {j}：朝向差 {d:0.0000}°"); } }
            double c = Px(w.Color, g.Color), e = Px(w.Depth, g.Depth);
            if (c > t.Color) { t.Color = c; if (c > MaxPx) t.Say($"{where} {j}：彩色画面位置差 {c:0.0000} 像素（Mac {w.Color}，这里 {g.Color}）"); }
            if (e > t.Depth) { t.Depth = e; if (e > MaxPx) t.Say($"{where} {j}：深度画面位置差 {e:0.0000} 像素"); }
        }
    }

    static void Run(string path, List<Tally> all)
    {
        var r = new BinaryReader(File.OpenRead(path)); CalibrationMaps maps = null; AvatarMaker mk = null; Tally t = null; int scenario = 0, step = 0;
        string[] names = { "2:3", "1:2", "1:1", "比例切换", "两位先后离开" };
        var orient = new Tally { Name = Path.GetFileNameWithoutExtension(path) + " 关节朝向（每副骨架单独算）" };
        while (r.BaseStream.Position < r.BaseStream.Length)
        {
            char op = (char)r.ReadByte();
            if (op == 'C')
            {
                var c = new Calibration { Fx = r.ReadSingle(), Fy = r.ReadSingle(), Cx = r.ReadSingle(), Cy = r.ReadSingle(), K1 = r.ReadSingle(), K2_ = r.ReadSingle(), K3 = r.ReadSingle(), P1 = r.ReadSingle(), P2 = r.ReadSingle(),
                    CFx = r.ReadSingle(), CFy = r.ReadSingle(), CCx = r.ReadSingle(), CCy = r.ReadSingle(), ShiftD = r.ReadSingle(), ShiftM = r.ReadSingle() };
                for (int i = 0; i < 10; i++) c.Mx[i] = r.ReadSingle();
                for (int i = 0; i < 10; i++) c.My[i] = r.ReadSingle();
                maps = new CalibrationMaps(c); continue;
            }
            if (op == 'S') { mk = new AvatarMaker(); t = new Tally { Name = Path.GetFileNameWithoutExtension(path) + " " + names[scenario++] }; all.Add(t); step = 0; continue; }
            if (op != 'M') throw new Exception("文件格式不对");
            var o = RenderOptions.Default; o.Ratio = (Ratio)r.ReadInt32(); o.UpperIsFirst = r.ReadByte() != 0;
            var f = new Frame { Time = r.ReadDouble() }; var tf = new TrackedFrame(f) { Floor = ReadFloor(r) };
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                bool flat; Body b = ReadBody(r, out flat); tf.Bodies.Add(b);
                if (scenario == 1) { orient.Bodies++; if (flat) orient.Flat++; Body c = b.Copy(); Orientation.Apply(c); Compare(orient, $"第 {step} 帧 槽 {b.Slot}", b, c); }
            }
            var want = new Avatars { Ratio = (Ratio)r.ReadInt32(), Upper = r.ReadInt32(), Lower = r.ReadInt32(), Floor = ReadFloor(r) };
            for (int i = 0; i < 3; i++) want.Shift[i] = new Vector2(r.ReadSingle(), r.ReadSingle());
            want.Own[0] = ReadBody(r); want.Own[1] = ReadBody(r); want.Shared = ReadBody(r); float twist = r.ReadSingle();

            long c0 = System.Diagnostics.Stopwatch.GetTimestamp(); Avatars got = mk.Make(tf, o, maps); t.Ms += (System.Diagnostics.Stopwatch.GetTimestamp() - c0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            t.Makes++; if (want.Shared != null) t.Shared++;
            string at = $"第 {step} 次（{f.Time:0.000} s）";
            if (got.Ratio != want.Ratio || got.Upper != want.Upper || got.Lower != want.Lower || !Nullable.Equals(got.Floor, want.Floor)) { t.Meta++; t.Say($"{at}：比例或上下身不同（Mac {want.Upper}/{want.Lower}，这里 {got.Upper}/{got.Lower}）"); }
            for (int i = 0; i < 3; i++) { double s = (want.Shift[i] - got.Shift[i]).Length() * 1000; if (s > t.Shift) { t.Shift = s; if (s > MaxMm) t.Say($"{at} 第 {i + 1} 个 avatar 的平移差 {s:0.000} mm（Mac {want.Shift[i]}，这里 {got.Shift[i]}）"); } }
            Compare(t, at + " 人物一", want.Own[0], got.Own[0]); Compare(t, at + " 人物二", want.Own[1], got.Own[1]); Compare(t, at + " 共同", want.Shared, got.Shared);
            if (want.Shared != null && got.Shared != null) t.Twist = Math.Max(t.Twist, Math.Abs(twist - mk.Twist) * 180 / Math.PI);
            step++;
        }
        all.Add(orient);
    }

    static void Main(string[] args)
    {
        var all = new List<Tally>();
        foreach (string a in args) Run(a, all);
        Console.WriteLine();
        foreach (var t in all)
        {
            if (t.Makes > 0) Console.WriteLine($"{(t.Good ? "通过" : "不对")}  {t.Name}：{t.Makes} 次，有共同 avatar {t.Shared} 次；位置最多差 {t.Mm:0.0000} mm，朝向 {t.Deg:0.0000}°，彩色 {t.Color:0.0000} 像素，深度 {t.Depth:0.0000} 像素，平移 {t.Shift:0.0000} mm，腰的扭转 {t.Twist:0.0000}°，每次 {t.Ms / t.Makes * 1000:0} 微秒；有没有不一致 {t.Presence}，状态不同 {t.States}，其他不同 {t.Meta}，朝向有无不同 {t.OrientPresence}");
            else Console.WriteLine($"{(t.Good ? "通过" : "不对")}  {t.Name}：{t.Bodies} 副骨架（其中没有三维的 {t.Flat}），朝向最多差 {t.Deg:0.0000}°，朝向有无不同 {t.OrientPresence}");
        }
        int bad = 0; foreach (var t in all) if (!t.Good) bad++;
        Console.WriteLine(bad == 0 ? "全部通过" : bad + " 项不对");
    }
}
