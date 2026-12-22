using System;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KinectMoCap
{
    /// JPEG 用 WPF 自带的编解码器，几个线程可以同时用。
    /// WPF 的对象属于创建它的线程，第一次用时会给这个线程建一个 Dispatcher（每条线程只建一次，不往里放任何事情，所以不会越积越多）；
    /// 这里的对象每次新建、用完就丢，要跨线程的冻结起来。
    sealed class WpfJpeg : IJpeg
    {
        [ThreadStatic] static MemoryStream output;                         // 每条线程一个，反复使用

        public byte[] Encode(ColorImage image)
        {
            BitmapSource src = BitmapSource.Create(K2.ColorW, K2.ColorH, 96, 96, PixelFormats.Bgr32, null, image.Pixels, K2.ColorW * 4);
            src.Freeze();
            var enc = new JpegBitmapEncoder { QualityLevel = 88 };
            enc.Frames.Add(BitmapFrame.Create(src));
            MemoryStream ms = output ?? (output = new MemoryStream(1 << 20));
            ms.SetLength(0);
            enc.Save(ms);
            return ms.ToArray();
        }

        public bool Decode(byte[] data, ColorImage into)
        {
            try
            {
                using (var ms = new MemoryStream(data, false))
                {
                    // 不缓存：解码时直接写进 into，不另占一份 8 MB
                    var dec = new JpegBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
                    BitmapSource f = dec.Frames[0];
                    if (f.PixelWidth != K2.ColorW || f.PixelHeight != K2.ColorH) return false;
                    new FormatConvertedBitmap(f, PixelFormats.Bgra32, null, 0).CopyPixels(into.Pixels, K2.ColorW * 4, 0);
                    return true;
                }
            }
            catch (Exception) { return false; }                             // 数据坏了时 WPF 会抛出各种异常
        }
    }
}
