using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
namespace KinectMoCap
{
    // 只在 Mac 上测试时用：代替 Windows 自带的 JPEG、视频和文字
    sealed class TestJpeg : IJpeg
    {
        [DllImport(Core.Dll)] static extern int tj_decode(byte[] data, int length, byte[] bgra);
        [DllImport(Core.Dll)] static extern int tj_encode(byte[] bgra, byte[] output, int room);
        public byte[] Encode(ColorImage image) { var b = new byte[8 << 20]; int n = tj_encode(image.Pixels, b, b.Length); if (n <= 0) throw new Exception("jpeg"); Array.Resize(ref b, n); return b; }
        public bool Decode(byte[] data, ColorImage into) => tj_decode(data, data.Length, into.Pixels) != 0;
    }
    /// 不真的写视频，只数一数；文件里写一行字，代表视频文件存在
    sealed class TestVideo : IVideo
    {
        public int Count; public double Last = -1; public bool Closed; readonly string path;
        public TestVideo(string path = null) { this.path = path; if (path != null) File.WriteAllText(path, "test video\n"); }
        public bool Add(ColorImage image, double seconds) { if (seconds <= Last) return false; Last = seconds; Count++; return true; }
        public string Close() { Closed = true; return null; }
    }
    static class TestMac
    {
        [DllImport(Core.Dll)] static extern int tm_text(byte[] utf8, float size, int bold, byte[] output, int room, out int w, out int h);
        [DllImport(Core.Dll)] static extern int tm_png(byte[] path, byte[] bgra, int w, int h, int opaque);
        static byte[] Z(string s) => Encoding.UTF8.GetBytes(s + "\0");
        public static LabelImage Text(string s, float size, bool bold)
        {
            int w, h; var b = new byte[1 << 20]; int n = tm_text(Z(s), size, bold ? 1 : 0, b, b.Length, out w, out h);
            if (n == 0) { b = new byte[w * h * 4]; n = tm_text(Z(s), size, bold ? 1 : 0, b, b.Length, out w, out h); }
            Array.Resize(ref b, n); return new LabelImage { W = w, H = h, Pixels = b };
        }
        public static void Png(string path, byte[] bgra, int w, int h, bool opaque = true) { if (tm_png(Z(path), bgra, w, h, opaque ? 1 : 0) == 0) throw new IOException(path); }
    }
}
