using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using K = Microsoft.Kinect;

namespace KinectMoCap
{
    /// 打开 Kinect。没装驱动的电脑也要能用演示和回放，所以确认驱动在了才去碰用到 Microsoft.Kinect 的 KinectSource
    static class KinectDriver
    {
        public const string Missing = "这台电脑没有装 Kinect 驱动（Kinect for Windows SDK 2.0），所以连不上 Kinect。下载地址在菜单“帮助 → Kinect 驱动在哪里下载”，装好后重启电脑。没有 Kinect 也能用：点菜单“文件 → 演示模式”，或者点“回放”看以前的录制。";

        public static ISource Open()
        {
            try { Assembly.Load("Microsoft.Kinect, Version=2.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35"); }
            catch (Exception) { return new NoKinect(Missing); }
            try { return Real(); }
            catch (Exception e) { App.Log(e); return new NoKinect(Missing); }
        }

        /// 单独一个方法：只有调用它时才会加载 Microsoft.Kinect
        [MethodImpl(MethodImplOptions.NoInlining)]
        static ISource Real() => new KinectSource();
    }

    /// 连不上 Kinect 时的来源：启动后只报告原因
    sealed class NoKinect : ISource
    {
        readonly string why;
        public NoKinect(string why) { this.why = why; }
        public Calibration Calibration => null;
        public string Title => "Kinect";
        public Action<Frame> OnFrame { get; set; }
        public Action<SourceStatus> OnStatus { get; set; }
        public IRawSink Sink { get; set; }
        public void Start() { var tell = OnStatus; if (tell != null) tell(new SourceStatus(SourceState.Failed, why)); }
        public void Stop() { }
    }

    /// 真的 Kinect（微软 SDK 2.0）。彩色、深度各一条线程，每张深度配上最新的一张彩色组成一帧；另一条线程看连接状态
    sealed class KinectSource : ISource
    {
        const string Connecting = "正在连接 Kinect…",
            NotFound = "没有找到 Kinect。请检查：Kinect 的电源适配器插上了电；USB 线插在电脑的 USB 3.0 接口上（蓝色的，或旁边印着 SS；只有椭圆形的小口时，加一个写着 USB 3.0 的转接头）；线都插紧了。第一次插上，Windows 要一两分钟才能装好。接好以后程序会自动连上。",
            Unplugged = "Kinect 断开了。请检查电源和 USB 线，插好以后会自动接上。",
            NoPicture = "Kinect 连上了，但是没有画面。请把 USB 线换到别的 USB 3.0 接口（蓝色的，或旁边印着 SS），直接插在电脑上，不要经过 USB 集线器或延长线。还不行时：打开开始菜单里的 SDK Browser v2.0，运行 Kinect Configuration Verifier，它会说这台电脑的 USB 接口和显卡能不能用。";
        static readonly Exception Silent = new TimeoutException();         // 连着却一直没有画面：关掉重开，提示不变
        /// 连着却没有画面，过多少秒关掉重开。测试时改短
        public static double Patience = 15;

        volatile Calibration calibration;
        public Calibration Calibration => calibration;
        public string Title => "Kinect";
        public Action<Frame> OnFrame { get; set; }
        public Action<SourceStatus> OnStatus { get; set; }
        public IRawSink Sink { get; set; }

        volatile bool running, broken, recalibrate;
        volatile Exception fault;
        Thread main;
        K.KinectSensor sensor;
        double lastFrame;                                                  // Clock.Now；Volatile 读写
        readonly object gate = new object();
        ColorImage newest; uint newestTicks; float exposure, gain, gamma;  // 最新的彩色，由 gate 保护
        SourceState told = (SourceState)(-1); string toldText;             // 只在看守线程上用

        public void Start()
        {
            running = true;
            main = new Thread(Run) { IsBackground = true, Name = "kinect" };
            main.SetApartmentState(ApartmentState.MTA);
            main.Start();
        }

        /// 结束全部线程、关掉传感器。返回以后不再回调
        public void Stop()
        {
            running = false;
            Thread t = main;
            if (t != null) t.Join(10000);
        }

        bool Live => running && !broken;

        void Run()
        {
            timeBeginPeriod(1);                                            // 让 Sleep(2) 真的只睡 2 毫秒，取帧更及时
            try { while (running && Session()) for (int i = 0; i < 20 && running; i++) Thread.Sleep(100); }
            finally { timeEndPeriod(1); }
        }

        /// 打开传感器，一直用到停止或者出错。返回 true：中途出错了，过 2 秒再打开一次
        bool Session()
        {
            Thread color = null, depth = null; bool opened = false;
            broken = false; fault = null;
            try
            {
                if (told != SourceState.Waiting) Tell(SourceState.Connecting, Connecting);
                try { sensor = K.KinectSensor.GetDefault(); }
                catch (Exception e) { App.Log(e); sensor = null; }          // 驱动不全时这里就会出错
                if (sensor == null) { Tell(SourceState.Failed, KinectDriver.Missing); return false; }
                opened = true;
                sensor.Open();
                color = Spawn(ColorLoop, "kinect color"); depth = Spawn(DepthLoop, "kinect depth");
                Exception f = Watch();
                if (f == null) return false;
                if (f != Silent) Tell(SourceState.Waiting, "Kinect 出错了，正在重新连接…（" + f.Message + "）");
                return true;
            }
            catch (Exception e) { App.Log(e); Tell(SourceState.Waiting, "Kinect 出错了，正在重新连接…（" + e.Message + "）"); return true; }
            finally
            {
                broken = true;
                foreach (Thread t in new[] { color, depth }) if (t != null) t.Join(5000);
                try { if (opened) sensor.Close(); } catch (Exception e) { App.Log(e); }
                lock (gate) { if (newest != null) newest.Release(); newest = null; }
            }
        }

        Thread Spawn(ThreadStart body, string name)
        {
            var t = new Thread(() => { try { body(); } catch (Exception e) { App.Log(e); fault = e; } }) { IsBackground = true, Name = name, Priority = ThreadPriority.AboveNormal };
            t.SetApartmentState(ApartmentState.MTA);
            t.Start();
            return t;
        }

        /// 每 0.1 秒看一次：有没有接上、有没有画面。返回取画面时出的错，正常停止时返回 null
        Exception Watch()
        {
            double opened = Clock.Now; bool seen = false, was = false;
            while (running)
            {
                Exception f = fault;
                if (f != null) return f;
                bool available = sensor.IsAvailable;
                if (available && !was && seen) recalibrate = true;              // 重新插上，可能换了一台
                was = available;
                double now = Clock.Now, last = Volatile.Read(ref lastFrame);
                if (now - last < 2) { seen = true; Tell(SourceState.Running, ""); }
                else if (!available)
                {
                    if (seen) Tell(SourceState.Waiting, Unplugged);
                    else if (now - opened < 4) { if (told != SourceState.Waiting) Tell(SourceState.Connecting, Connecting); }      // 刚打开的几秒总是“不可用”；是重新打开时，原来的提示留着
                    else Tell(SourceState.Waiting, NotFound);
                }
                else if (now - Math.Max(last, opened) > 5)
                {
                    Tell(SourceState.Waiting, NoPicture);
                    if (now - Math.Max(last, opened) > Patience) return Silent;
                }
                Thread.Sleep(100);
            }
            return null;
        }

        /// 只在看守线程上调用，所以状态不会乱序
        void Tell(SourceState s, string text)
        {
            if (!running || (s == told && text == toldText)) return;
            told = s; toldText = text;
            var tell = OnStatus; if (tell != null) tell(new SourceStatus(s, text));
        }

        static uint Ticks(TimeSpan t) => unchecked((uint)(t.Ticks / 1250));     // 换成 0.125 毫秒
        /// 按传感器的时钟，从上一张到这一张走了几张。驱动不告诉我们漏没漏，只能这样算；录制据此知道传感器漏了几帧
        static uint Steps(uint now, uint last, double frame)
        {
            int d = unchecked((int)(now - last));
            return last == 0 || d <= 0 || d > 80000 ? 1 : (uint)Math.Max(1, Math.Round(d / frame));      // 隔了 10 秒以上是重新连接，不算漏
        }

        void ColorLoop()
        {
            uint sequence = 0, before = 0; double interval = 0;
            using (K.ColorFrameReader reader = sensor.ColorFrameSource.OpenReader())
                while (Live)
                {
                    ColorImage image = null; RawMeta m = default(RawMeta);
                    using (K.ColorFrame f = reader.AcquireLatestFrame())
                    {
                        if (f != null)
                        {
                            image = ColorImage.Rent();
                            try { f.CopyConvertedFrameDataToArray(image.Pixels, K.ColorImageFormat.Bgra); }
                            catch (Exception) { image.Release(); throw; }
                            K.ColorCameraSettings c = f.ColorCameraSettings;
                            double frame = c == null ? 0 : c.FrameInterval.Ticks / 1250.0, longer = Math.Max(frame, interval); interval = frame;      // 光线暗时一张 67 毫秒，亮时 33 毫秒；换挡的那一张按长的算
                            uint ticks = Ticks(f.RelativeTime); sequence += longer > 240 && longer < 600 ? Steps(ticks, before, longer) : 1; before = ticks;
                            m = new RawMeta { Ticks = ticks, Sequence = sequence, Time = Clock.Now };
                            if (c != null) { m.Exposure = (float)c.ExposureTime.TotalMilliseconds; m.Gain = c.Gain; m.Gamma = c.Gamma; }
                        }
                    }
                    if (image == null) { Thread.Sleep(2); continue; }
                    ColorImage old;
                    lock (gate) { old = newest; newest = image; newestTicks = m.Ticks; exposure = m.Exposure; gain = m.Gain; gamma = m.Gamma; }
                    if (old != null) old.Release();
                    IRawSink sink = Sink;
                    if (sink != null && running) sink.Color(image, m);         // image 由 newest 持有，录制要留着就自己 Keep
                }
        }

        void DepthLoop()
        {
            var bodies = new K.Body[sensor.BodyFrameSource.BodyCount];
            const K.FrameSourceTypes all = K.FrameSourceTypes.Depth | K.FrameSourceTypes.Infrared | K.FrameSourceTypes.BodyIndex | K.FrameSourceTypes.Body;
            uint sequence = 0, before = 0; int index = 0, without = 0; double nextTry = 0;
            using (K.MultiSourceFrameReader reader = sensor.OpenMultiSourceFrameReader(all))
                while (Live)
                {
                    K.MultiSourceFrame m = reader.AcquireLatestFrame();
                    if (m == null) { Thread.Sleep(2); continue; }
                    Frame f; bool hasBodies = false; uint bodyTicks = 0;
                    using (K.DepthFrame d = m.DepthFrameReference.AcquireFrame())
                    using (K.InfraredFrame r = m.InfraredFrameReference.AcquireFrame())
                    using (K.BodyIndexFrame b = m.BodyIndexFrameReference.AcquireFrame())
                    using (K.BodyFrame y = m.BodyFrameReference.AcquireFrame())
                    {
                        if (d == null) continue;
                        // 数组每帧新建：它们会交给录制和处理线程，之后不能再改
                        f = new Frame { Index = index++, Time = Clock.Now, DepthTicks = Ticks(d.RelativeTime), Depth = new ushort[K2.DepthCount] };
                        d.CopyFrameDataToArray(f.Depth);
                        if (r != null) { f.Infrared = new ushort[K2.DepthCount]; r.CopyFrameDataToArray(f.Infrared); }
                        if (b != null) { f.BodyIndex = new byte[K2.DepthCount]; b.CopyFrameDataToArray(f.BodyIndex); }
                        if (y != null)
                        {
                            y.GetAndRefreshBodyData(bodies);
                            hasBodies = true; bodyTicks = Ticks(y.RelativeTime);
                            K.Vector4 p = y.FloorClipPlane;
                            if (p.X != 0 || p.Y != 0 || p.Z != 0 || p.W != 0) f.Floor = new Vector4(p.X, p.Y, p.Z, p.W);
                            Collect(bodies, f.Bodies);
                        }
                    }
                    lock (gate)
                    {
                        if (newest != null) f.Color = newest.Keep();
                        f.ColorTicks = newestTicks; f.Exposure = exposure; f.Gain = gain; f.Gamma = gamma;
                    }
                    // 镜头参数要等传感器送出画面以后才有
                    if ((calibration == null || recalibrate) && f.Time >= nextTry) { nextTry = f.Time + 0.5; Calibrate(); }
                    sequence += Steps(f.DepthTicks, before, 266.667); before = f.DepthTicks;
                    var meta = new RawMeta { Ticks = f.DepthTicks, Sequence = sequence, Time = f.Time };
                    IRawSink sink = Sink;
                    if (sink != null && running) sink.Depth(f.Depth, f.Infrared, f.BodyIndex, hasBodies ? SdkBodies.Line(bodyTicks, f.DepthTicks, f.Floor, f.Bodies) : null, meta);
                    Volatile.Write(ref lastFrame, f.Time);
                    // 电脑忙的时候，偶尔有一帧取不到微软的骨架。这一帧只录下来，不当成“没有人”，不然火柴人会闪一下；一直取不到时画面还是要动
                    without = hasBodies ? 0 : without + 1;
                    Action<Frame> on = OnFrame;
                    if (on != null && running && (hasBodies || without > 5)) on(f); else f.Dispose();
                }
        }

        static void Collect(K.Body[] bodies, List<RawBody> into)
        {
            for (int i = 0; i < bodies.Length; i++)
            {
                K.Body k = bodies[i];
                if (k == null || !k.IsTracked) continue;
                var o = new RawBody
                {
                    Id = k.TrackingId, Seat = i, HandLeft = (Hand)(int)k.HandLeftState, HandRight = (Hand)(int)k.HandRightState,
                    HandLeftConfidence = (int)k.HandLeftConfidence, HandRightConfidence = (int)k.HandRightConfidence,
                    Lean = new Vector2(k.Lean.X, k.Lean.Y), ClippedEdges = (int)k.ClippedEdges,
                };
                var joints = k.Joints; var turns = k.JointOrientations;
                for (int j = 0; j < K2.Joints; j++)
                {
                    K.Joint p = joints[(K.JointType)j]; K.Vector4 q = turns[(K.JointType)j].Orientation;
                    o.Position[j] = new Vector3(p.Position.X, p.Position.Y, p.Position.Z);
                    o.State[j] = (Seen)(int)p.TrackingState;
                    o.Orientation[j] = new Quaternion(q.X, q.Y, q.Z, q.W);
                }
                into.Add(o);
            }
        }

        /// 微软的镜头参数 + 315 个空间点在彩色画面上的位置，换算成我们的标定
        void Calibrate()
        {
            try
            {
                K.CoordinateMapper map = sensor.CoordinateMapper;
                K.CameraIntrinsics k = map.GetDepthCameraIntrinsics();
                if (!(k.FocalLengthX > 0)) return;                          // 还没有送出过画面
                string serial = sensor.UniqueKinectId ?? "";
                Calibration old = calibration;
                if (old != null && old.Serial == serial) { recalibrate = false; return; }
                var samples = new List<float[]>(315);
                for (int zi = 0; zi < 5; zi++) for (int yi = -3; yi <= 3; yi++) for (int xi = -4; xi <= 4; xi++)
                {
                    var c = new K.CameraSpacePoint { Z = 1f + zi * 0.8f };
                    c.X = xi * 0.15f * c.Z; c.Y = yi * 0.14f * c.Z;
                    K.ColorSpacePoint o = map.MapCameraPointToColorSpace(c);
                    samples.Add(new[] { c.X, c.Y, c.Z, o.X, o.Y });
                }
                calibration = Calibration.FromSdk(k.FocalLengthX, k.FocalLengthY, k.PrincipalPointX, k.PrincipalPointY,
                    k.RadialDistortionSecondOrder, k.RadialDistortionFourthOrder, k.RadialDistortionSixthOrder, samples, serial);
                recalibrate = false;
            }
            catch (Exception) { }                                          // 参数还不全或者正好断开，半秒后再试
        }

        [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);
    }
}
