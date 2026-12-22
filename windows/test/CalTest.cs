using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Numerics;
using KinectMoCap;
static class CalTest
{
    /// CalTest <录制文件夹>：微软的标定换算成通用格式以后，和微软自己给的视线、彩色位置差多少
    static void Main(string[] a)
    {
        string text = File.ReadAllText(Path.Combine(a[0], "sdk_calibration.json")); var inv = CultureInfo.InvariantCulture;
        float K(string n) { int i = text.IndexOf("\"" + n + "\":") + n.Length + 3, e = text.IndexOfAny(new[] { ',', '}' }, i); return float.Parse(text.Substring(i, e - i), inv); }
        var samples = new List<float[]>(); int p = text.IndexOf("cameraToColor");
        foreach (string s in text.Substring(text.IndexOf("[[", p) + 2).Split(new[] { "],[" }, StringSplitOptions.None)) { string t = s; int e = t.IndexOf(']'); if (e >= 0) t = t.Substring(0, e); samples.Add(Array.ConvertAll(t.Split(','), x => float.Parse(x, inv))); }
        var c = Calibration.FromSdk(K("fx"), K("fy"), K("cx"), K("cy"), K("k2"), K("k4"), K("k6"), samples, "x"); var m = new CalibrationMaps(c);
        float big = 0, ray = 0; foreach (var s in samples) big = Math.Max(big, (m.CameraToColor(new Vector3(s[0], s[1], s[2])) - new Vector2(s[3], s[4])).Length());
        var r = new BinaryReader(File.OpenRead(Path.Combine(a[0], "sdk_rays.f32"))); for (int i = 0; i < K2.DepthCount; i++) { float x = r.ReadSingle(), y = r.ReadSingle(); ray = Math.Max(ray, (new Vector2(m.Rays[i * 2], -m.Rays[i * 2 + 1]) - new Vector2(x, y)).Length()); }
        float round = 0; for (int i = 0; i < K2.DepthCount; i += 97) { Vector2 q = m.CameraToDepth(m.DepthToCamera(i, 2500)); round = Math.Max(round, (q - new Vector2(i % 512, i / 512)).Length()); Vector2 u = m.CameraToColor(m.DepthToCamera(i, 2500)) - m.DepthToColor(i, 2500); round = Math.Max(round, u.Length()); }
        Console.WriteLine($"彩色位置最大差 {big:0.0000} 像素；视线最大差 {ray:0.000000}；来回换算最大差 {round:0.0000} 像素；左右视差 {c.ShiftM:0.000} mm");
        Console.WriteLine(big < 0.05 && ray < 0.0005 && round < 0.05 ? "通过" : "不对");
    }
}
