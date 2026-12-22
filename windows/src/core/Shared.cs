using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace KinectMoCap
{
    // 录制、回放、画图和界面之间的约定。JPEG 和视频编码由系统提供：Windows 上用 WPF 和 Media Foundation，测试时换成别的。

    /// JPEG 编解码，可以在几个线程里同时调用
    interface IJpeg
    {
        byte[] Encode(ColorImage image);
        /// 解到 into；数据损坏时返回 false
        bool Decode(byte[] data, ColorImage into);
    }

    /// 把屏幕画面写成一个视频文件。只在一个线程里用
    interface IVideo
    {
        /// seconds：这一张从录制开始算起的时间，必须越来越大。写不进去时返回 false
        bool Add(ColorImage image, double seconds);
        /// 收尾。返回 null 表示成功，否则是出错原因
        string Close();
    }

    /// 总览里每个小画面左上角的文字：直通 alpha 的 BGRA 小图，由界面画好
    sealed class LabelImage { public int W, H; public byte[] Pixels; }

    static class Core
    {
        /// 原生库的名字。Windows 上是 KinectCore.dll，Mac 上测试时是 libKinectCore.dylib
        public const string Dll = "KinectCore";
        /// 写视频的部分单独一个文件：有的 Windows 没有装媒体功能，那时只是不录视频，别的照常
        public const string VideoDll = "KinectVideo";
    }

    /// 微软算出的骨架写成一行 JSON，原样保存，以后可以拿来重算和比较
    static class SdkBodies
    {
        static string N(float v) => Util.Finite(v) ? v.ToString("0.#####", CultureInfo.InvariantCulture) : "null";
        public static string Line(uint bodyTicks, uint depthTicks, Vector4? floor, List<RawBody> bodies)
        {
            var inv = CultureInfo.InvariantCulture; var s = new StringBuilder(6000); Vector4 f = floor ?? default(Vector4); bool first = true;
            s.Append("{\"bodyTicks\":").Append(bodyTicks.ToString(inv)).Append(",\"depthTicks\":").Append(depthTicks.ToString(inv));
            s.Append(",\"floor\":[").Append(N(f.X)).Append(',').Append(N(f.Y)).Append(',').Append(N(f.Z)).Append(',').Append(N(f.W)).Append("],\"bodies\":[");
            foreach (RawBody b in bodies)
            {
                if (!first) s.Append(','); first = false;
                s.Append("{\"trackingId\":\"").Append(b.Id.ToString(inv)).Append("\",\"bodyIndex\":").Append(b.Seat);
                s.Append(",\"handLeft\":").Append((int)b.HandLeft).Append(",\"handLeftConfidence\":").Append(b.HandLeftConfidence);
                s.Append(",\"handRight\":").Append((int)b.HandRight).Append(",\"handRightConfidence\":").Append(b.HandRightConfidence);
                s.Append(",\"lean\":[").Append(N(b.Lean.X)).Append(',').Append(N(b.Lean.Y)).Append("],\"clippedEdges\":").Append(b.ClippedEdges).Append(",\"joints\":[");
                for (int k = 0; k < K2.Joints; k++)
                {
                    Vector3 p = b.Position[k]; Quaternion q = b.Orientation[k];
                    if (k > 0) s.Append(',');
                    s.Append("{\"j\":").Append(k).Append(",\"s\":").Append((int)b.State[k]).Append(",\"p\":[").Append(N(p.X)).Append(',').Append(N(p.Y)).Append(',').Append(N(p.Z));
                    s.Append("],\"q\":[").Append(N(q.X)).Append(',').Append(N(q.Y)).Append(',').Append(N(q.Z)).Append(',').Append(N(q.W)).Append("]}");
                }
                s.Append("]}");
            }
            return s.Append("]}").ToString();
        }
    }
}
