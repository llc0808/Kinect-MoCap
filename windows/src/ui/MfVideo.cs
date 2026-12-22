using System;
using System.IO;
using System.Runtime.InteropServices;

namespace KinectMoCap
{
    /// 把画面写成 MP4（H.264，约 12 Mbit/s），由 KinectVideo.dll 调用 Windows 的 Media Foundation。只在一个线程里用
    sealed class MfVideo : IVideo
    {
        [DllImport(Core.VideoDll, CharSet = CharSet.Unicode)] static extern int mv_open(string path, int w, int h, int bitrate, out IntPtr handle);
        [DllImport(Core.VideoDll)] static extern int mv_add(IntPtr handle, byte[] bgra, double seconds);
        [DllImport(Core.VideoDll)] static extern int mv_close(IntPtr handle);

        const string NoMedia = "这台电脑的 Windows 没有媒体功能（常见于 N 版 Windows），所以不录画面视频，其他数据照常录。想录的话：打开 Windows 的“设置”，搜“可选功能”，添加“媒体功能包”，再重启电脑。";
        const string NoFile = "程序文件夹里缺了 KinectVideo.dll（可能被杀毒软件删掉了），所以不录画面视频，其他数据照常录。想录的话，请把整个 KinectMoCap 文件夹重新拷一份。";
        IntPtr handle; string error;

        /// 打不开时抛出异常，Message 是给用户看的中文
        public MfVideo(string path)
        {
            int hr;
            try { hr = mv_open(path, K2.ColorW, K2.ColorH, 12000000, out handle); }
            catch (DllNotFoundException) { throw new IOException(File.Exists(Path.Combine(App.Home, Core.VideoDll + ".dll")) ? NoMedia : NoFile); }      // 文件在却打不开：系统的媒体组件缺了
            catch (BadImageFormatException) { throw new IOException(NoMedia); }
            if (hr < 0) { handle = IntPtr.Zero; throw new IOException(Explain(hr)); }
        }

        public bool Add(ColorImage image, double seconds)
        {
            if (handle == IntPtr.Zero || error != null) return false;
            int hr = mv_add(handle, image.Pixels, seconds);               // 1：和上一张的时间差不到 0.1 微秒，跳过，不算出错
            if (hr < 0) error = Explain(hr);
            return hr >= 0;
        }

        public string Close()
        {
            if (handle == IntPtr.Zero) return error;
            int hr = mv_close(handle);
            handle = IntPtr.Zero;
            if (hr < 0 && error == null) error = Explain(hr);
            return error;
        }

        static string Explain(int hr)
        {
            switch (unchecked((uint)hr))
            {
                case 0x80070005: return "没有权限在这个文件夹里写视频。";
                case 0x80070070: case 0x80070027: return "硬盘满了，视频写不下了。";
                case 0x80070002: case 0x80070003: return "放视频的文件夹找不到了。";
                case 0x80070020: case 0x80070021: return "视频文件正被别的程序占用。";
                case 0x8007000E: return "内存不够，视频写不下去了。";
                case 0xC00D5212: case 0xC00D36B4: return "这台电脑上没有能用的 H.264 视频编码器，所以不录画面视频，其他数据照常录。";
                case 0xC00D4A44: return "一张画面都没有写进视频。";
            }
            return "视频写不进去（错误代码 0x" + hr.ToString("X8") + "）。";
        }
    }
}
