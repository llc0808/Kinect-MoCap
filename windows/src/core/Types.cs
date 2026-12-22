using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Threading;

// core 目录：不碰界面和 Kinect 驱动的部分，在 Mac 上也能编译测试。与 app/Sources 里的 Swift 代码一一对应。
namespace KinectMoCap
{
    // 传感器固定规格（Kinect v2）
    static class K2
    {
        public const int ColorW = 1920, ColorH = 1080, DepthW = 512, DepthH = 424, DepthCount = DepthW * DepthH, MaxBodies = 6, Joints = 25;
    }

    /// 与微软 Kinect SDK 2.0 的 JointType 顺序、命名完全一致。
    enum J
    {
        SpineBase = 0, SpineMid, Neck, Head,
        ShoulderLeft, ElbowLeft, WristLeft, HandLeft, ShoulderRight, ElbowRight, WristRight, HandRight,
        HipLeft, KneeLeft, AnkleLeft, FootLeft, HipRight, KneeRight, AnkleRight, FootRight,
        SpineShoulder, HandTipLeft, ThumbLeft, HandTipRight, ThumbRight
    }

    static class Skeleton
    {
        /// 骨架层级（父关节），SpineBase 为根，用 -1 表示没有
        public static readonly int[] Parent = { -1, 0, 20, 2, 20, 4, 5, 6, 20, 8, 9, 10, 0, 12, 13, 14, 0, 16, 17, 18, 1, 7, 6, 11, 10 };
        public static readonly string[] Names = Enum.GetNames(typeof(J));
        /// 归出下半身那位舞者控制的关节
        public static bool Lower(int j) => j == 0 || (j >= 12 && j <= 19);
    }

    /// 与 SDK 的 TrackingState 数值一致
    enum Seen { None = 0, Inferred = 1, Tracked = 2 }
    /// 与 SDK 的 HandState 数值一致
    enum Hand { Unknown = 0, NotTracked = 1, Open = 2, Closed = 3, Lasso = 4 }

    struct Joint
    {
        public Vector3 Position;                                   // 相机空间，米。x 向画面右、y 向上、z 远离传感器
        public Vector2 Color, Depth;                               // 在彩色画面、深度画面里的像素；NaN = 不知道
        public Quaternion Orientation;                             // 全 0 = 没有朝向
        public Seen State;
        public float Confidence;
        public static readonly Joint Empty = new Joint { Color = Util.Nowhere, Depth = Util.Nowhere, Orientation = new Quaternion(0, 0, 0, 0) };
    }

    sealed class Body
    {
        public int TrackingId, Slot = -1, Index;                   // Slot：0 = 人物一，1 = 人物二，-1 = 其他人；Index：0–5，同 SDK 的 BodyIndex
        public readonly Joint[] Joints = new Joint[K2.Joints];
        public Hand HandLeft, HandRight;
        public float HandLeftConfidence, HandRightConfidence, Confidence;
        public Vector2 Lean;
        public int ClippedEdges;                                   // 1 右 2 左 4 上 8 下，同 SDK FrameEdges
        public Body() { for (int i = 0; i < Joints.Length; i++) Joints[i] = Joint.Empty; }
        public ref Joint this[J j] => ref Joints[(int)j];
        public bool Has(J j) => Joints[(int)j].State != Seen.None;
        public Body Copy()
        {
            var b = new Body { TrackingId = TrackingId, Slot = Slot, Index = Index, HandLeft = HandLeft, HandRight = HandRight, HandLeftConfidence = HandLeftConfidence,
                HandRightConfidence = HandRightConfidence, Confidence = Confidence, Lean = Lean, ClippedEdges = ClippedEdges };
            Array.Copy(Joints, b.Joints, Joints.Length);
            return b;
        }
    }

    /// 微软 SDK 给出的一个人，原样
    sealed class RawBody
    {
        public ulong Id; public int Seat;                          // SDK 的 TrackingId 和 BodyIndex
        public readonly Vector3[] Position = new Vector3[K2.Joints];
        public readonly Seen[] State = new Seen[K2.Joints];
        public readonly Quaternion[] Orientation = new Quaternion[K2.Joints];
        public Hand HandLeft, HandRight; public int HandLeftConfidence, HandRightConfidence;      // 0 低 1 高
        public Vector2 Lean; public int ClippedEdges;
    }

    /// 一张彩色画面，1920x1080 BGRA。8 MB 一张，所以反复使用同一批内存：拿到时已经算一次使用，谁还要留着就 Keep，用完 Release。
    sealed class ColorImage
    {
        static readonly Stack<ColorImage> spare = new Stack<ColorImage>();
        public readonly byte[] Pixels = new byte[K2.ColorW * K2.ColorH * 4];
        int users;
        ColorImage() { }
        public static ColorImage Rent()
        {
            ColorImage c = null;
            lock (spare) if (spare.Count > 0) c = spare.Pop();
            if (c == null) c = new ColorImage();
            c.users = 1; return c;
        }
        public ColorImage Keep() { Interlocked.Increment(ref users); return this; }
        public void Release() { if (Interlocked.Decrement(ref users) == 0) lock (spare) if (spare.Count < 12) spare.Push(this); }
    }

    /// 一次采集。深度必有；彩色是离它最近的一张，可能没有。
    sealed class Frame
    {
        public int Index;
        public double Time;                                        // 秒，本机单调时钟（Clock.Now）
        public ColorImage Color;                                   // 由 Frame 持有一次使用，Dispose 时归还
        public uint ColorTicks, DepthTicks;                        // 设备时钟，0.125 ms
        public float Exposure, Gain, Gamma;
        public ushort[] Depth, Infrared;                           // 毫米，0 = 无效
        public byte[] BodyIndex;                                   // 0–5 = 哪个人，255 = 没有人
        public List<RawBody> Bodies = new List<RawBody>();
        public Vector4? Floor;                                     // SDK 的地面方程；没有认出来时为空
        public bool Cut;                                           // 时间线在这一帧断开（回放跳转、循环回到开头）
        int done;
        public void Dispose() { if (Interlocked.Exchange(ref done, 1) == 0 && Color != null) Color.Release(); }
    }

    /// 一帧的追踪结果，供显示、发送和录制共用
    sealed class TrackedFrame
    {
        public readonly Frame Sensor;
        public readonly List<Body> Bodies = new List<Body>();
        public byte[] BodyIndex;                                   // 清理过的人体编号图
        public Vector4? Floor;
        public double SolveMs;
        public TrackedFrame(Frame f) { Sensor = f; }
        public Body Slot(int i) { foreach (var b in Bodies) if (b.Slot == i) return b; return null; }
    }

    /// 传感器逐帧元数据
    struct RawMeta { public uint Ticks, Sequence; public double Time; public float Exposure, Gain, Gamma; }

    /// 录制用的原始数据出口。与显示处理完全分开，处理再忙也不影响录制完整性。可能同时从两个线程调用。
    interface IRawSink
    {
        /// 要留着图就自己 Keep / Release
        void Color(ColorImage image, RawMeta m);
        /// 数组交给录制后不再改动。sdkBodies：微软骨架的一行 JSON，没有就给 null
        void Depth(ushort[] depth, ushort[] infrared, byte[] bodyIndex, string sdkBodies, RawMeta m);
    }

    enum SourceState { Connecting, Running, Waiting, Failed, Ended }
    struct SourceStatus
    {
        public SourceState State; public string Text;
        public SourceStatus(SourceState s, string t = "") { State = s; Text = t; }
    }

    interface ISource
    {
        Calibration Calibration { get; }
        string Title { get; }
        /// 在任意线程回调；接收方拿走这一帧（负责 Dispose），并且立刻返回
        Action<Frame> OnFrame { get; set; }
        Action<SourceStatus> OnStatus { get; set; }
        IRawSink Sink { get; set; }
        void Start();
        void Stop();
    }

    /// 对照实验模式：舞者数 : avatar 数
    enum Ratio { OneToOne = 0, OneToTwo, TwoToThree }
    static class Ratios
    {
        public static int Dancers(this Ratio r) => r == Ratio.TwoToThree ? 2 : 1;
        public static int Avatars(this Ratio r) => (int)r + 1;
        public static string Title(this Ratio r) => r.Dancers() + ":" + r.Avatars();
        static readonly string[] hints = { "每位舞者只控制自己的 avatar", "一位舞者控制自己的 avatar，同时控制共同 avatar", "两位舞者各控制自己的 avatar，再一起控制共同 avatar" };
        public static string Hint(this Ratio r) => hints[(int)r];
    }

    enum ViewMode { Trio = 0, Overview, Sticks, Color, Depth, Infrared, Index, Cloud }
    static class ViewModes
    {
        public const int Count = 8;
        static readonly string[] titles = { "三个火柴人", "总览", "骨骼", "彩色", "深度", "红外", "人体分割", "三维" }, brief = { "三人", "总览", "骨骼", "彩色", "深度", "红外", "分割", "三维" };
        public static string Title(this ViewMode m) => titles[(int)m];
        public static string Short(this ViewMode m) => brief[(int)m];
    }

    /// 三维视图的观察角度，鼠标拖动改变
    struct Orbit
    {
        public float Yaw, Pitch, Distance; public Vector3 Target;
        public static readonly Orbit Default = new Orbit { Yaw = 0.42f, Pitch = 0.20f, Distance = 3.4f, Target = new Vector3(0, -0.15f, 2.7f) };
    }

    struct RenderOptions
    {
        public ViewMode Mode;
        public bool Skeleton, Flip, UpperIsFirst;                  // 在画面上叠加骨骼；左右翻转；共同 avatar 的上半身由人物一控制
        public Orbit Orbit;
        public Ratio Ratio;
        public static readonly RenderOptions Default = new RenderOptions { Mode = ViewMode.Trio, Skeleton = true, UpperIsFirst = true, Orbit = Orbit.Default, Ratio = Ratio.TwoToThree };
    }

    static class Clock
    {
        static readonly double unit = 1.0 / Stopwatch.Frequency;
        public static double Now => Stopwatch.GetTimestamp() * unit;
        /// 两个设备时刻相差多少，单位 0.125 ms。计数器会绕回零，不能直接相减
        public static int Gap(uint a, uint b) => Math.Abs((int)Math.Max(int.MinValue + 1, unchecked((int)(a - b))));
    }

    static class Util
    {
        public static readonly Vector2 Nowhere = new Vector2(float.NaN, float.NaN);
        public static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
        public static bool Valid(this Vector2 v) => Finite(v.X) && Finite(v.Y);
        public static float Mix(float a, float b, float t) => a + (b - a) * t;
        public static float Clamp(float v, float a, float b) => Math.Min(Math.Max(v, a), b);
        public static float Smooth01(float a, float b, float x) { float t = Clamp((x - a) / (b - a), 0, 1); return t * t * (3 - 2 * t); }
        public static float Sin(float x) => (float)Math.Sin(x);
        public static float Cos(float x) => (float)Math.Cos(x);
        public static float Exp(float x) => (float)Math.Exp(x);
        public static float Atan2(float y, float x) => (float)Math.Atan2(y, x);
        /// 同 C 的 remainderf：结果在 ±y/2 之间
        public static float Remainder(float x, float y) => (float)Math.IEEERemainder(x, y);
    }
}
