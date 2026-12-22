using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace KinectMoCap
{
    struct EngineStats
    {
        public double Fps, SourceFps, LatencyMs, SolveMs, DrawMs; public int People, Skipped; public bool HasShared; public float Exposure;
        public int Errors; public string LastError;                // 处理线程里出过几次错、最近一次是什么。出错的那一帧跳过，程序不退出
    }

    /// 来源 → 骨架 → avatar → 发送 → 画面 → 录制。自己有一条处理线程，只取最新一帧，忙不过来就跳帧，画面不会越来越滞后。
    sealed class Engine
    {
        public readonly OscSender Osc = new OscSender();
        public readonly Picture Picture = new Picture();
        /// 画好一张就在处理线程上回调。收到的图已经算一次使用，用完必须 Release
        public Action<ColorImage> OnPicture;
        /// 任意线程回调
        public Action<SourceStatus> OnStatus;

        readonly IJpeg jpeg; readonly Tracker tracker = new Tracker(); readonly AvatarMaker avatars = new AvatarMaker();
        readonly object gate = new object(), switching = new object();
        readonly Queue<Action> jobs = new Queue<Action>(); readonly Thread worker;
        Frame pending; ISource pendingFrom; volatile ISource source; bool closing, stale;
        RenderOptions options = RenderOptions.Default; EngineStats stats; Recorder recorder; int saving;
        readonly Queue<double> times = new Queue<double>(), arrivals = new Queue<double>();
        // 以下只在处理线程上用
        CalibrationMaps maps; Calibration mapsFor; TrackedFrame last;

        public Engine(IJpeg jpeg)
        {
            this.jpeg = jpeg;
            worker = new Thread(Loop) { IsBackground = true, Name = "engine", Priority = ThreadPriority.AboveNormal };
            worker.Start();
        }

        public ISource Source => source;
        public RenderOptions Options { get { lock (gate) return options; } set { lock (gate) options = value; } }
        public EngineStats Stats { get { lock (gate) return stats; } }
        public bool IsRecording { get { lock (gate) return recorder != null; } }
        /// 没有在录制时为 null
        public RecordStats? RecordStatus { get { Recorder r; lock (gate) r = recorder; return r == null ? (RecordStats?)null : r.Status; } }

        /// 换数据来源。旧来源在后台关闭（Kinect 要几秒），完成后才启动新的；马上返回
        public void Use(ISource s)
        {
            ISource old = source; source = s;
            s.OnStatus = st => { if (source == s) { var tell = OnStatus; if (tell != null) tell(st); } };
            s.OnFrame = f => Accept(f, s);
            // 旧来源的人物、地面和镜头参数都不能带过来
            Perform(() => { tracker.ResetSource(); avatars.Reset(); Picture.Reset(); maps = null; mapsFor = null; Drop(ref last); lock (gate) { times.Clear(); arrivals.Clear(); stats = new EngineStats { Errors = stats.Errors, LastError = stats.LastError }; } });
            // 一个一个来。连着换几次时，中间那个来源不能在被换掉以后才启动
            Task.Run(() => { lock (switching) { if (old != null) Quietly(old.Stop); if (source == s) Quietly(s.Start); } });
        }

        void Quietly(Action a) { try { a(); } catch (Exception e) { Failed(e); var tell = OnStatus; if (tell != null) tell(new SourceStatus(SourceState.Failed, "出错了：" + e.Message)); } }
        void Failed(Exception e) { lock (gate) { stats.Errors++; stats.LastError = e.ToString(); } }
        static void Drop(ref TrackedFrame t) { if (t != null) t.Sensor.Dispose(); t = null; }

        /// 在处理线程上执行
        void Perform(Action job) { lock (gate) { jobs.Enqueue(job); Monitor.PulseAll(gate); } }

        void Accept(Frame f, ISource s)
        {
            Frame unused = f;
            lock (gate)
            {
                if (source == s && !closing)
                {
                    unused = pending; if (pending != null) stats.Skipped++;
                    pending = f; pendingFrom = s;
                    stats.SourceFps = Rate(arrivals);
                    Monitor.PulseAll(gate);
                }
            }
            if (unused != null) unused.Dispose();
        }
        static double Rate(Queue<double> q) { double now = Clock.Now; q.Enqueue(now); while (q.Count > 31) q.Dequeue(); return q.Count < 3 ? 0 : (q.Count - 1) / Math.Max(1e-3, now - q.Peek()); }

        void Loop()
        {
            for (;;)
            {
                Action job = null; Frame f = null; ISource s = null;
                lock (gate)
                {
                    while (jobs.Count == 0 && pending == null && !closing) Monitor.Wait(gate);
                    if (jobs.Count > 0) job = jobs.Dequeue();
                    else if (pending != null) { f = pending; s = pendingFrom; pending = null; }
                    else return;
                }
                try { if (job != null) job(); else if (s == source) Process(f, s); else f.Dispose(); }
                catch (Exception e) { Failed(e); }                  // 一帧出错不影响后面的
            }
        }

        void Process(Frame f, ISource s)
        {
            RenderOptions o; Recorder r; lock (gate) { o = options; r = recorder; }
            Calibration c = s.Calibration;
            if (c != null && !ReferenceEquals(c, mapsFor)) { maps = new CalibrationMaps(c); mapsFor = c; }
            if (r != null) r.Calibrated(c);
            if (f.Cut) { tracker.ResetSlots(); avatars.Reset(); }
            TrackedFrame t = tracker.Process(f, maps), before = last;
            last = t; Drop(ref before);
            Output(t, o, r);
            lock (gate)
            {
                stats.Fps = Rate(times); stats.LatencyMs = (Clock.Now - f.Time) * 1000; stats.SolveMs = t.SolveMs;
                stats.People = t.Bodies.Count; stats.Exposure = f.Exposure;
            }
        }

        void Output(TrackedFrame t, RenderOptions o, Recorder r)
        {
            Avatars a = avatars.Make(t, o, maps);
            Osc.Send(a, t.Sensor.Time);                             // 先发骨架再画图，TouchDesigner 那边延迟最小
            ColorImage image = Picture.Draw(t, a, maps, o);
            if (r != null) r.Tracked(t, a, image);
            lock (gate) { stats.DrawMs = Picture.Milliseconds; stats.HasShared = a.Shared != null; }
            var show = OnPicture; if (show != null) show(image); else image.Release();
        }

        /// 改了选项以后调用。画面在动时下一帧就会用上；停住时（暂停、断线）把最后一帧重画一遍
        public void Redraw()
        {
            lock (gate) { if (stale) return; stale = true; }        // 已经有一次在排队，拖动视角时不会越积越多
            Perform(() =>
            {
                bool idle; lock (gate) { stale = false; idle = pending == null; }
                TrackedFrame t = last; if (t == null) return;
                if (idle && Clock.Now - t.Sensor.Time > 0.1) Output(t, Options, null);
                else Task.Delay(100).ContinueWith(_ => { if (last == t) Redraw(); });
            });
        }

        /// 重新选人
        public void Repick() { Perform(tracker.ResetSlots); Redraw(); }

        // ───────────── 录制 ─────────────

        /// 开始录制，返回文件夹。失败时抛出异常
        public string StartRecording(string root, RecordScope scope, Func<string, IVideo> video)
        {
            ISource s = source; var r = new Recorder(root, s == null ? null : s.Calibration, s == null ? "" : s.Title, scope, jpeg, video);
            lock (gate) recorder = r;
            if (s != null) s.Sink = r;
            return r.Folder;
        }
        /// 停止录制；全部写完后在后台线程回调（文件夹，统计）
        public void StopRecording(Action<string, RecordStats> done)
        {
            Interlocked.Increment(ref saving);
            Task.Run(() =>
            {
                try { RecordStats st; string folder = FinishRecording(out st); if (folder != null) done(folder, st); }
                finally { Interlocked.Decrement(ref saving); }
            });
        }
        /// 停止录制并等到写完。没有在录制时返回 null。不要在界面线程调用
        public string FinishRecording(out RecordStats result)
        {
            result = default(RecordStats); Recorder r; lock (gate) { r = recorder; recorder = null; }
            if (r == null) return null;
            ISource s = source; if (s != null) s.Sink = null;
            using (var through = new ManualResetEventSlim()) { Perform(through.Set); through.Wait(3000); }     // 正在处理的这一帧也要进录制
            if (s != null) r.Calibrated(s.Calibration);
            result = r.Stop(); return r.Folder;
        }
        /// 等正在后台保存的录制写完
        public void WaitForSaves() { while (Volatile.Read(ref saving) > 0) Thread.Sleep(20); }

        /// 关掉来源和处理线程。不要在界面线程调用
        public void Shutdown()
        {
            Osc.Aim(null); ISource s = source; source = null;
            lock (switching) if (s != null) Quietly(s.Stop);
            Perform(() => Drop(ref last));
            lock (gate) { closing = true; if (pending != null) { pending.Dispose(); pending = null; } Monitor.PulseAll(gate); }
            if (Thread.CurrentThread != worker) worker.Join(3000);
        }
    }
}
