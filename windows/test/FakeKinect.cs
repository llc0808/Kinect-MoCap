using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using KinectMoCap;

/// 假的 Kinect 驱动，只用于在 Mac 上测试 ui/KinectSource.cs。名字和参数与微软的 Microsoft.Kinect.dll 相同（正式构建时用真的那份编译，写错了会编译不过），
/// 数据来自一段录制。规则也照微软的：同一帧不还回去就拿不到下一帧；传感器没有送出画面以前镜头参数全是 0。
namespace Microsoft.Kinect
{
    [Flags] public enum FrameSourceTypes : uint { None = 0, Color = 1, Infrared = 2, LongExposureInfrared = 4, Depth = 8, BodyIndex = 16, Body = 32, Audio = 64 }
    public enum ColorImageFormat { None = 0, Rgba = 1, Yuv = 2, Bgra = 3, Bayer = 4, Yuy2 = 5 }
    public enum JointType { SpineBase, SpineMid, Neck, Head, ShoulderLeft, ElbowLeft, WristLeft, HandLeft, ShoulderRight, ElbowRight, WristRight, HandRight, HipLeft, KneeLeft, AnkleLeft, FootLeft, HipRight, KneeRight, AnkleRight, FootRight, SpineShoulder, HandTipLeft, ThumbLeft, HandTipRight, ThumbRight }
    public enum TrackingState { NotTracked, Inferred, Tracked }
    public enum HandState { Unknown, NotTracked, Open, Closed, Lasso }
    public enum TrackingConfidence { Low, High }
    [Flags] public enum FrameEdges : uint { None = 0, Right = 1, Left = 2, Top = 4, Bottom = 8 }
    public struct CameraSpacePoint { public float X, Y, Z; }
    public struct ColorSpacePoint { public float X, Y; }
    public struct PointF { public float X { get; set; } public float Y { get; set; } }
    public struct Vector4 { public float X { get; set; } public float Y { get; set; } public float Z { get; set; } public float W { get; set; } }
    public struct CameraIntrinsics { public float FocalLengthX, FocalLengthY, PrincipalPointX, PrincipalPointY, RadialDistortionSecondOrder, RadialDistortionFourthOrder, RadialDistortionSixthOrder; }
    public struct Joint { public JointType JointType; public CameraSpacePoint Position; public TrackingState TrackingState; }
    public struct JointOrientation { public JointType JointType; public Vector4 Orientation; }
    public sealed class IsAvailableChangedEventArgs : EventArgs { public bool IsAvailable { get; internal set; } }

    /// 测试用的开关
    static class Fake
    {
        public static Playback Data; public static CalibrationMaps Maps; public static float[] Lens;       // Lens：fx fy cx cy k2 k4 k6
        public static volatile bool Plugged = true, NoDriver, Throw, Mute; public static double Began = -1; public static int Opened, Closed, Held;
        /// 现在该是第几帧；-1 = 还没有画面（传感器插上后要等一会儿）
        public static int Now { get { double t = KinectMoCap.Clock.Now - Began; return !Plugged || Began < 0 || t < 0.5 ? -1 : (int)((t - 0.5) * 30); } }
        public static void Plug(bool on) { Plugged = on; Began = on ? KinectMoCap.Clock.Now : -1; }
        /// 用一段录制当数据，镜头参数取自它的 sdk_calibration.json
        public static void Load(string dir)
        {
            Data = new Playback(dir, new TestJpeg()); Maps = new CalibrationMaps(Data.Calibration);
            string cal = System.IO.File.ReadAllText(System.IO.Path.Combine(dir, "sdk_calibration.json"));
            Lens = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Select(new[] { "fx", "fy", "cx", "cy", "k2", "k4", "k6" }, n => float.Parse(System.Text.RegularExpressions.Regex.Match(cal, "\"" + n + "\": ([^,}]+)").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)));
        }
        public static Frame Read(int n) { lock (Data) return Data.Read(n % Data.Count); }
    }

    public sealed class KinectSensor
    {
        static readonly KinectSensor only = new KinectSensor();
        public static KinectSensor GetDefault() { if (Fake.NoDriver) throw new System.IO.FileNotFoundException("Kinect20.dll"); return only; }
        public void Open() { Fake.Opened++; if (Fake.Plugged) Fake.Began = KinectMoCap.Clock.Now; IsOpen = true; }
        public void Close() { Fake.Closed++; IsOpen = false; }
        public bool IsOpen { get; private set; }
        public bool IsAvailable => IsOpen && Fake.Now >= 0;
        public string UniqueKinectId => IsAvailable ? "TEST-0001" : "";
        public event EventHandler<IsAvailableChangedEventArgs> IsAvailableChanged { add { } remove { } }
        public CoordinateMapper CoordinateMapper { get; } = new CoordinateMapper();
        public ColorFrameSource ColorFrameSource { get; } = new ColorFrameSource();
        public BodyFrameSource BodyFrameSource { get; } = new BodyFrameSource();
        public MultiSourceFrameReader OpenMultiSourceFrameReader(FrameSourceTypes t) => new MultiSourceFrameReader();
    }
    public sealed class BodyFrameSource { public int BodyCount => 6; }
    public sealed class CoordinateMapper
    {
        public CameraIntrinsics GetDepthCameraIntrinsics()
        {
            var k = new CameraIntrinsics(); if (Fake.Now < 5) return k; float[] f = Fake.Lens;
            k.FocalLengthX = f[0]; k.FocalLengthY = f[1]; k.PrincipalPointX = f[2]; k.PrincipalPointY = f[3]; k.RadialDistortionSecondOrder = f[4]; k.RadialDistortionFourthOrder = f[5]; k.RadialDistortionSixthOrder = f[6]; return k;
        }
        public ColorSpacePoint MapCameraPointToColorSpace(CameraSpacePoint p)
        {
            if (Fake.Now < 5 || !(p.Z > 0)) return new ColorSpacePoint { X = float.NegativeInfinity, Y = float.NegativeInfinity };
            Vector2 v = Fake.Maps.CameraToColor(new Vector3(p.X, p.Y, p.Z)); return new ColorSpacePoint { X = v.X, Y = v.Y };
        }
    }
    public sealed class ColorFrameSource { public ColorFrameReader OpenReader() => new ColorFrameReader(); }
    public sealed class ColorFrameReader : IDisposable
    {
        int seen = -1; public bool IsPaused { get; set; }
        public ColorFrame AcquireLatestFrame() { if (Fake.Throw) throw new InvalidOperationException("模拟的驱动错误"); int n = Fake.Now; if (n < 0 || Fake.Mute) { seen = -1; return null; } n &= ~1; if (n == seen) return null; seen = n; return new ColorFrame(Fake.Read(n)); }     // 光线暗时 15 帧/秒
        public void Dispose() { }
    }
    public sealed class ColorCameraSettings { public TimeSpan ExposureTime { get; internal set; } public TimeSpan FrameInterval { get; internal set; } public float Gain { get; internal set; } public float Gamma { get; internal set; } }
    public sealed class ColorFrame : IDisposable
    {
        readonly Frame f; internal ColorFrame(Frame f) { this.f = f; }
        public TimeSpan RelativeTime => TimeSpan.FromTicks(f.ColorTicks * 1250L);
        public ColorCameraSettings ColorCameraSettings => new ColorCameraSettings { ExposureTime = TimeSpan.FromMilliseconds(f.Exposure), FrameInterval = TimeSpan.FromTicks(666667), Gain = f.Gain, Gamma = f.Gamma };
        public void CopyConvertedFrameDataToArray(byte[] b, ColorImageFormat k) { if (k != ColorImageFormat.Bgra || b.Length != 1920 * 1080 * 4) throw new ArgumentException(); if (f.Color != null) Buffer.BlockCopy(f.Color.Pixels, 0, b, 0, b.Length); }
        public void Dispose() { f.Dispose(); }
    }
    public sealed class MultiSourceFrameReader : IDisposable
    {
        int seen = -1; public bool IsPaused { get; set; }
        public MultiSourceFrame AcquireLatestFrame() { if (Fake.Throw) throw new InvalidOperationException("模拟的驱动错误"); int n = Fake.Now; if (n < 0 || n == seen || Fake.Mute) return null; seen = n; return new MultiSourceFrame(n); }
        public void Dispose() { }
    }
    public sealed class MultiSourceFrame
    {
        internal readonly Frame f; readonly int n; internal MultiSourceFrame(int n) { this.n = n; f = Fake.Read(n); if (f.Color != null) f.Dispose(); }
        // 偶尔有一路数据已经过期，微软的接口会返回 null
        public Reference<DepthFrame> DepthFrameReference => new Reference<DepthFrame>(() => n % 50 == 7 ? null : new DepthFrame(f));
        public Reference<InfraredFrame> InfraredFrameReference => new Reference<InfraredFrame>(() => n % 50 == 17 || f.Infrared == null ? null : new InfraredFrame(f));
        public Reference<BodyIndexFrame> BodyIndexFrameReference => new Reference<BodyIndexFrame>(() => n % 50 == 27 || f.BodyIndex == null ? null : new BodyIndexFrame(f));
        public Reference<BodyFrame> BodyFrameReference => new Reference<BodyFrame>(() => n % 50 == 37 ? null : new BodyFrame(f));
    }
    public sealed class Reference<T> where T : class { readonly Func<T> make; internal Reference(Func<T> m) { make = m; } public T AcquireFrame() => make(); }
    /// 借出去的帧要还。Held 记着现在有几帧没还
    public abstract class Lent : IDisposable { internal readonly Frame f; int back; internal Lent(Frame f) { this.f = f; Interlocked.Increment(ref Fake.Held); } public TimeSpan RelativeTime => TimeSpan.FromTicks(f.DepthTicks * 1250L); public void Dispose() { if (Interlocked.Exchange(ref back, 1) == 0) Interlocked.Decrement(ref Fake.Held); } }
    public sealed class DepthFrame : Lent { internal DepthFrame(Frame f) : base(f) { } public void CopyFrameDataToArray(ushort[] a) { if (a.Length != f.Depth.Length) throw new ArgumentException(); f.Depth.CopyTo(a, 0); } }
    public sealed class InfraredFrame : Lent { internal InfraredFrame(Frame f) : base(f) { } public void CopyFrameDataToArray(ushort[] a) { if (a.Length != f.Infrared.Length) throw new ArgumentException(); f.Infrared.CopyTo(a, 0); } }
    public sealed class BodyIndexFrame : Lent { internal BodyIndexFrame(Frame f) : base(f) { } public void CopyFrameDataToArray(byte[] a) { if (a.Length != f.BodyIndex.Length) throw new ArgumentException(); f.BodyIndex.CopyTo(a, 0); } }
    public sealed class BodyFrame : Lent
    {
        internal BodyFrame(Frame f) : base(f) { }
        public int BodyCount => 6;
        public Vector4 FloorClipPlane { get { var v = f.Floor ?? default(System.Numerics.Vector4); return new Vector4 { X = v.X, Y = v.Y, Z = v.Z, W = v.W }; } }
        public void GetAndRefreshBodyData(IList<Body> list) { for (int i = 0; i < list.Count; i++) { if (list[i] == null) list[i] = new Body(); list[i].Fill(f.Bodies.Find(b => b.Seat == i)); } }
    }
    public sealed class Body
    {
        public static int JointCount => 25;
        public ulong TrackingId { get; private set; } public bool IsTracked { get; private set; }
        public IReadOnlyDictionary<JointType, Joint> Joints { get; private set; } public IReadOnlyDictionary<JointType, JointOrientation> JointOrientations { get; private set; }
        public HandState HandLeftState { get; private set; } public HandState HandRightState { get; private set; }
        public TrackingConfidence HandLeftConfidence { get; private set; } public TrackingConfidence HandRightConfidence { get; private set; }
        public PointF Lean { get; private set; } public FrameEdges ClippedEdges { get; private set; }
        internal void Fill(RawBody r)
        {
            IsTracked = r != null; TrackingId = r == null ? 0 : r.Id; if (r == null) return;
            var j = new Dictionary<JointType, Joint>(); var o = new Dictionary<JointType, JointOrientation>();
            for (int i = 0; i < 25; i++)
            {
                Vector3 p = r.Position[i]; Quaternion q = r.Orientation[i]; var t = (JointType)i;
                j[t] = new Joint { JointType = t, Position = new CameraSpacePoint { X = p.X, Y = p.Y, Z = p.Z }, TrackingState = (TrackingState)(int)r.State[i] };
                o[t] = new JointOrientation { JointType = t, Orientation = new Vector4 { X = q.X, Y = q.Y, Z = q.Z, W = q.W } };
            }
            Joints = j; JointOrientations = o; HandLeftState = (HandState)(int)r.HandLeft; HandRightState = (HandState)(int)r.HandRight;
            HandLeftConfidence = (TrackingConfidence)r.HandLeftConfidence; HandRightConfidence = (TrackingConfidence)r.HandRightConfidence;
            Lean = new PointF { X = r.Lean.X, Y = r.Lean.Y }; ClippedEdges = (FrameEdges)(uint)r.ClippedEdges;
        }
    }
}

namespace KinectMoCap
{
    /// 代替 ui/App.cs 里的出错记录
    static class App { public static void Log(Exception e) { Console.WriteLine("       （记进出错记录：" + e.Message + "）"); } }
}
