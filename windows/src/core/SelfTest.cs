using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace KinectMoCap
{
    // 自检（--selftest）：对应 Mac 版 AppMain.swift 里的 drive()。
    // 用两个虚拟舞者把每个按键、按钮（在按钮真正的位置按下、松开）、菜单、教程、录制、回放都走一遍，每一步都核对结果；
    // 然后连 Kinect 最多 20 秒，录 5 秒完整数据，最后边录边关窗口。结果写进 <Logs>\自检结果.txt，另存几张截图，然后自己关掉。
    // 自检用的设置只记在内存里，录制放在 Logs 下面的临时文件夹，结束后删掉（只删自己建的）。
    sealed partial class AppCore
    {
        /// 自检进行中时不为空。对话框、剪贴板、打开文件夹都不真的做，只记下来
        sealed class Probe
        {
            public readonly Dictionary<string, string> Settings = new Dictionary<string, string>();
            public readonly List<string> Alerts = new List<string>(), Opened = new List<string>(), Made = new List<string>(), Pictures = new List<string>(), Machine = new List<string>(), Kinect = new List<string>();
            public string Copied, Pick, Final, Folder; public Action<string, string> Asked;
            public readonly StringBuilder Log = new StringBuilder(); public int Bad, Total; public bool OwnFolder;
            public RecordStats Last;                                   // 最近一次保存好的录制
        }
        Probe probe; int frames;
        public string Speed { get { EngineStats e = engine.Stats; return "认人 " + e.SolveMs.ToString("0.0", CultureInfo.InvariantCulture) + " 毫秒，画一张 " + e.DrawMs.ToString("0.0", CultureInfo.InvariantCulture) + " 毫秒"; } }
        /// 正在回放的录制：一共几张、播到第几张、播到第几秒
        public int TakeCount => playback == null ? 0 : playback.Count;
        public int TakeAt => playback == null ? 0 : playback.Shown;
        public double TakeTime => playback == null ? 0 : position;

        sealed class Step { public string Name; public double Wait; public Action Go; public Func<bool> Ok; }
        readonly List<Step> steps = new List<Step>();

        void After(double seconds, Action a) => Task.Delay(TimeSpan.FromSeconds(seconds)).ContinueWith(_ => shell.Post(a));
        void Add(string name, Action go, Func<bool> ok, double wait = 0.15) => steps.Add(new Step { Name = name, Wait = wait, Go = go, Ok = ok });

        void Press(char c) => Key(new KeyPress(c));
        void Press(KeyName n) => Key(new KeyPress(n));
        /// 在控件真正的位置上按下、松开
        void Click(Control c, int part = 0)
        {
            Box b = c.Segments != null ? c.Parts[part] : c.Box;
            MouseMove(b.MidX, b.MidY); MouseDown(b.MidX, b.MidY); MouseUp(b.MidX, b.MidY);
        }
        /// 点控件中间能不能点到它
        bool Reaches(Control c) { int part; bool blocked; return c.Visible && HitAt(c.Box.MidX, c.Box.MidY, out part, out blocked) == c; }
        void Choose(string text)
        {
            foreach (var g in menu) foreach (var e in g.Entries)
                    if (e.Text != null && e.Text().StartsWith(text, StringComparison.Ordinal))
                    {
                        if (e.Enabled != null && !e.Enabled()) { probe.Log.Append("  （菜单“" + text + "”是灰的）\n"); return; }
                        e.Run(); return;
                    }
            probe.Log.Append("  （没有找到菜单“" + text + "”）\n");
        }
        bool Showing(string s) => Now() < toastUntil && toast.Contains(s) && messageLines.Count > 0;
        static string Session(string folder) { try { return File.ReadAllText(Path.Combine(folder, RecFile.Session)); } catch { return ""; } }
        static bool Complete(string folder) => Regex.IsMatch(Session(folder), "\"complete\"\\s*:\\s*true");
        string State(RenderOptions o) =>
            "现在：" + o.Ratio.Title() + " 上身=" + o.UpperIsFirst + " 视图" + (int)o.Mode + " 骨骼" + o.Skeleton + " 镜像" + o.Flip + " " + engine.Stats.People + "人 发送" + sending + ":" + target.Port +
            " 录制" + engine.IsRecording + " 提示“" + (Now() < toastUntil ? toast : "") + "” 进度" + position.ToString("0.00", CultureInfo.InvariantCulture) + " 来源" + status.State + " " + status.Text;

        void Drive()
        {
            var p = probe; RenderOptions before = engine.Options, was = before; double at = 0; int frame = 0; string folder = null;
            p.Folder = root = Path.Combine(shell.Logs, "自检录制-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
            p.OwnFolder = !Directory.Exists(root);
            RenderOptions O() => engine.Options;
            void Keep() => before = engine.Options;

            Add("有画面", () => { }, () => status.State == SourceState.Running && Volatile.Read(ref frames) > 10, 3);
            Add("截图：演示", () => { p.Log.Append("　演示画面每秒 " + engine.Stats.Fps.ToString("0.0", CultureInfo.InvariantCulture) + " 张（没有显卡或处理器较慢时不到 30），" + Speed + "\n"); Shoot("自检-演示.png"); }, () => true);
            for (int i = 0; i < 3; i++)
            {
                var q = (Ratio)i; int n = i;
                Func<bool> ok = () => O().Ratio == q && ratio.Selected == n && swap.Enabled == (n > 0) && swap.Text == (n == 1 ? "换舞者" : "上下互换");
                Add("按键 " + "QWE"[n] + " " + q.Title(), () => Press("QWE"[n]), ok, 0.3);
                Add("菜单 " + q.Title(), () => Choose(q.Title() + "　"), ok, 0.3);
                Add("按钮 " + q.Title(), () => Click(ratio, n), ok, 0.3);
            }
            Add("S 上下互换", () => { Keep(); Press('S'); }, () => O().UpperIsFirst != before.UpperIsFirst);
            Add("菜单 上下互换", () => { Keep(); Choose("上下半身互换"); }, () => O().UpperIsFirst != before.UpperIsFirst);
            Add("按钮 上下互换", () => { Keep(); Click(swap); }, () => O().UpperIsFirst != before.UpperIsFirst);
            Add("1:1 里 S 不起作用，按钮是灰的", () => { Press('Q'); Keep(); Press('S'); Click(swap); }, () => O().UpperIsFirst == before.UpperIsFirst && !swap.Enabled);
            Add("回到 2:3", () => Press('E'), () => O().Ratio == Ratio.TwoToThree);
            for (int i = 0; i < ViewModes.Count; i++) { var m = (ViewMode)i; Add("按键 " + i + " " + m.Title(), () => Press((char)('0' + (int)m)), () => O().Mode == m && view.Selected == (int)m, 0.25); }
            for (int i = 0; i < ViewModes.Count; i++) { var m = (ViewMode)i; Add("菜单 " + m.Title(), () => Choose(m.Title()), () => O().Mode == m); }
            Add("按钮 骨骼视图", () => Click(view, 2), () => O().Mode == ViewMode.Sticks);
            Add("按钮 三个火柴人", () => Click(view, 0), () => O().Mode == ViewMode.Trio);
            Add("B 骨骼开关", () => { Keep(); Press('B'); }, () => O().Skeleton != before.Skeleton && sticks.On == O().Skeleton);
            Add("菜单 骨骼开关", () => { Keep(); Choose("叠加骨骼"); }, () => O().Skeleton != before.Skeleton && sticks.On == O().Skeleton);
            Add("按钮 骨骼开关", () => { Keep(); Click(sticks); }, () => O().Skeleton != before.Skeleton && sticks.On == O().Skeleton);
            Add("M 镜像开关", () => { Keep(); Press('M'); }, () => O().Flip != before.Flip && flip.On == O().Flip);
            Add("菜单 镜像开关", () => { Keep(); Choose("左右镜像"); }, () => O().Flip != before.Flip && flip.On == O().Flip);
            Add("按钮 镜像开关", () => { Keep(); Click(flip); }, () => O().Flip != before.Flip && flip.On == O().Flip);
            Add("三维视图：拖动转视角、滚轮拉远", () =>
            {
                Press('7'); Keep(); float x = picture.MidX, y = picture.MidY;
                MouseMove(x, y); MouseDown(x, y); MouseMove(x + 60, y + 20); MouseUp(x + 60, y + 20); Wheel(-2);
            }, () => O().Orbit.Yaw > before.Orbit.Yaw && O().Orbit.Pitch > before.Orbit.Pitch && O().Orbit.Distance > before.Orbit.Distance);
            Add("回到三个火柴人", () => Press('0'), () => O().Mode == ViewMode.Trio);
            Add("P 重新选人", () => Press('P'), () => Showing("已重新选人"));
            Add("重新选人后又认出两人", () => { }, () => engine.Stats.People == 2, 1.2);
            Add("Ctrl+T 停止发送骨架", () => { if (!sending) ToggleOsc(); Key(new KeyPress('T', true)); }, () => !sending && engine.Osc.Current == null);
            Add("菜单 恢复发送骨架", () => Choose("实时发送骨架"), () => sending && engine.Osc.Current.HasValue && engine.Osc.Current.Value.Equals(target));
            Add("地址窗口打开", () => { p.Asked = null; Choose("接收地址和端口"); }, () => p.Asked != null);
            Add("端口填错会提示", () => { p.Alerts.Clear(); p.Asked(target.Host, "99"); }, () => target.Port != 99 && p.Alerts.Contains("地址或端口不对"));
            Add("改端口生效", () => { p.Asked = null; Choose("接收地址和端口"); if (p.Asked != null) p.Asked("127.0.0.1", "7109"); }, () => target.Port == 7109 && engine.Osc.Current.HasValue && engine.Osc.Current.Value.Port == 7109);
            Add("复制搭建命令", () => { p.Copied = null; Choose("复制搭建命令"); },
                () => p.Copied != null && p.Copied.StartsWith("exec(open('", StringComparison.Ordinal) && p.Copied.Contains("avatars.py") && Showing("已复制"));
            Add("菜单 Kinect 驱动下载", () => Choose("Kinect 驱动在哪里下载"), () => p.Opened.Count > 0 && p.Opened[p.Opened.Count - 1].StartsWith("https://www.microsoft.com/", StringComparison.Ordinal));
            Add("菜单 打开自检结果文件夹", () => Choose("打开自检结果文件夹"), () => p.Opened[p.Opened.Count - 1] == shell.Logs);
            Add("菜单 打开录制所在的文件夹", () => Choose("打开录制所在的文件夹"), () => p.Opened[p.Opened.Count - 1] == root && Directory.Exists(root));
            Add("菜单 只录骨骼和画面", () => Choose("只录骨骼和画面"), () => scope == RecordScope.Skeleton);
            Add("菜单 录制全部数据", () => Choose("录制全部数据"), () => scope == RecordScope.Everything);
            Add("鼠标停在按钮上出提示", () => { MouseMove(record.Box.MidX, record.Box.MidY); }, () => tip == "开始 / 停止录制（按 R）" && OverButton, 0.9);
            Add("鼠标移开提示消失", () => MouseLeave(), () => tip == null && !OverButton);
            Add("F11 全屏", () => Press(KeyName.F11), () => shell.FullScreen && shownControls, 0.6);
            Add("全屏时鼠标不动，按钮藏起来", () => { }, () => !shownControls, 3.2);
            Add("动一下鼠标，按钮回来", () => MouseMove(width / 2f + (mx == width / 2f ? 40 : 0), height / 2f), () => shownControls);      // 真的鼠标可能正好停在正中间
            Add("Esc 退出全屏", () => Press(KeyName.Escape), () => !shell.FullScreen, 0.6);
            Add("按钮 全屏", () => Click(full), () => shell.FullScreen, 0.6);
            Add("F 退出全屏", () => Press('F'), () => !shell.FullScreen && shownControls, 0.6);

            Add("R 开始录制", () => Press('R'), () => engine.IsRecording && record.Text == "停止" && info.Visible, 2.5);
            Add("录制时不能换来源", () => StartDemo(), () => engine.IsRecording && Showing("请先停止录制"));
            Add("录制时不能看教程", () => Press(KeyName.F1), () => tutorial == null);
            Add("录制时切换模式", () => { Press('W'); Press('5'); }, () => O().Ratio == Ratio.OneToTwo && engine.IsRecording, 0.6);
            Add("按钮 停止录制", () => Click(record), () => !engine.IsRecording && !saving && Showing("已保存") && p.Made.Count == 1 && Complete(p.Made[0]), 3);
            Add("菜单 打开录制…", () => { folder = p.Pick = p.Made.Count > 0 ? p.Made[0] : null; Choose("打开录制…"); },
                () => playback != null && status.State == SourceState.Running && Reaches(pause) && live.Visible, 1.5);
            Add("截图：回放", () => Shoot("自检-回放.png"), () => true);
            Add("空格 暂停", () => Press(KeyName.Space), () => playback != null && playback.IsPaused && pause.Icon == Icon.Play, 0.4);
            Add("→ 下一帧", () => { at = position; frame = playback == null ? 0 : playback.Shown; Press(KeyName.Right); }, () => playback != null && playback.Shown == frame + 1 && position > at, 0.4);
            Add("← 上一帧", () => { at = position; frame = playback == null ? 0 : playback.Shown; Press(KeyName.Left); }, () => playback != null && playback.Shown == frame - 1 && position < at, 0.4);
            Add("暂停时换模式", () => { Press('2'); Press('E'); }, () => O().Ratio == Ratio.TwoToThree && engine.Stats.HasShared, 0.5);
            Add("暂停时上下互换，中间的人还在", () => { Keep(); Press('S'); }, () => O().UpperIsFirst != before.UpperIsFirst && engine.Stats.HasShared, 0.5);
            Add("拖动进度条到第 1 秒", () =>
            {
                float x = slider.X + slider.W * (float)(1 / Math.Max(0.1, playback.Duration)), y = slider.MidY;
                MouseMove(x - 30, y); MouseDown(x - 30, y); MouseMove(x, y); MouseUp(x, y);
            }, () => playback != null && Math.Abs(position - 1) < Math.Max(0.15, 3 * playback.Duration / playback.Count), 0.6);      // 慢的电脑一秒只录得到几张，离得最近的一张也可能差零点几秒
            Add("按钮 继续播放", () => Click(pause), () => playback != null && !playback.IsPaused, 0.4);
            Add("回放时录制", () => Press('R'), () => engine.IsRecording, 1.5);
            Add("回放时只录骨骼和画面", () => Choose("停止录制"), () =>
                !engine.IsRecording && p.Made.Count == 2 && Regex.IsMatch(Session(p.Made[1]), "\"scope\"\\s*:\\s*\"skeleton\"") && Complete(p.Made[1]), 3);
            Add("菜单 演示模式", () => Choose("演示模式"), () => playback == null && status.State == SourceState.Running && engine.Stats.People == 2 && live.Visible, 2);

            // 教程：打开、点下一步走完、恢复原来的设置；看到一半打开别的画面就收起来
            Add("打开教程", () => { Press('1'); Press('W'); was = engine.Options; Choose("使用教程"); },
                () => tutorial != null && tutorial.Index == 0 && O().Mode == ViewMode.Trio && O().Ratio == Ratio.TwoToThree && picture.Bottom <= height - tutorial.Reach + 1, 0.4);
            Add("教程里 R 不会开始录制", () => Press('R'), () => !engine.IsRecording && tutorial != null);
            var aim = new Dictionary<int, Control> { { 3, swap }, { 4, ratio }, { 5, view }, { 6, record }, { 7, open }, { 9, full } };
            for (int i = 1; i < 10; i++)
            {
                int n = i;
                Add("教程第 " + (n + 1) + " 页", () => { if (n % 2 == 0) Press(KeyName.Enter); else Click(tutorial.Next); }, () =>
                {
                    if (tutorial == null || tutorial.Index != n || tutorial.Clipped) return false;
                    Control c; if (!aim.TryGetValue(n, out c)) return !tutorial.Ring.HasValue;
                    // 圈出来的控件：能试的点得到，不能试的点不到
                    return tutorial.Ring.HasValue && tutorial.Ring.Value.Contains(c.Box.MidX, c.Box.MidY) && Reaches(c) == (n >= 3 && n <= 5);
                }, 0.25);
                if (n == 1) Add("截图：教程", () => Shoot("自检-教程.png"), () => true);
            }
            Add("教程里试一下上下互换", () => { for (int k = 0; k < 6; k++) Press(KeyName.Left); Keep(); Click(swap); }, () => tutorial != null && tutorial.Index == 3 && O().UpperIsFirst != before.UpperIsFirst);
            Add("教程里点不到别的按钮", () => { Keep(); Click(sticks); Click(view, 4); }, () => tutorial != null && O().Skeleton == before.Skeleton && O().Mode == before.Mode);
            Add("教程走完，设置恢复", () => { for (int k = 0; k < 7; k++) Press(KeyName.Right); },
                () => tutorial == null && O().Mode == was.Mode && O().Ratio == was.Ratio && O().UpperIsFirst == was.UpperIsFirst && Flag(taught, false) && picture.Bottom <= height - paint.U(58) + 1, 0.4);
            Add("教程上一步", () => { StartTutorial(); Press(KeyName.Enter); Click(tutorial.Back); }, () => tutorial != null && tutorial.Index == 0);
            Add("按钮 跳过教程", () => Click(tutorial.Skip), () => tutorial == null && Showing("帮助"), 0.3);
            Add("F1 打开教程，Esc 跳过", () => { Press(KeyName.F1); Press(KeyName.Escape); }, () => tutorial == null && Showing("帮助"), 0.3);
            Add("全屏看教程，Esc 先退出全屏", () => { StartTutorial(); ToggleFullScreen(); Press(KeyName.Escape); }, () => tutorial != null && !shell.FullScreen, 0.5);
            Add("再按一次 Esc 才跳过教程", () => Press(KeyName.Escape), () => tutorial == null, 0.3);
            Add("教程看到一半去回放", () => { StartTutorial(); OpenRecording(folder); }, () => tutorial == null && playback != null && status.State == SourceState.Running, 1.5);
            Add("回放时看教程，看完接着回放", () => { StartTutorial(); for (int k = 0; k < 10; k++) Press(KeyName.Enter); },
                () => tutorial == null && playback != null && playback.Folder == folder && status.State == SourceState.Running, 2);
            Add("按钮 回到实时（Kinect）", () => Click(live), () => kinect != null && !live.Visible, 0.5);
            Add("Ctrl+L 也是 Kinect", () => Key(new KeyPress('L', true)), () => kinect != null, 0.5);
            Add("再回到演示", () => StartDemo(), () => playback == null && status.State == SourceState.Running && engine.Stats.People == 2, 2.5);
            Run(0);
        }

        void Run(int i)
        {
            var p = probe;
            if (i == steps.Count) { Real(); return; }
            var s = steps[i];
            double start = Clock.Now;
            try { s.Go(); } catch (Exception e) { p.Log.Append("  （" + s.Name + " 出错：" + e.Message + "）\n"); }
            void Look()
            {
                Refresh(); bool good; double late = Clock.Now - start - s.Wait;
                try { good = s.Ok(); } catch { good = false; }
                if (!good && late < 5) { After(0.2, Look); return; }       // 慢的电脑再等等，最多 5 秒
                p.Total++; if (!good) p.Bad++;
                p.Log.Append(good ? "✓ " : "✗ ").Append(s.Name).Append(!good ? "　" + State(engine.Options) : late > 0.5 ? "（慢了 " + late.ToString("0.0", CultureInfo.InvariantCulture) + " 秒）" : "").Append('\n');
                Run(i + 1);
            }
            After(s.Wait, Look);
        }

        /// 停在刚录的那一段上，画面和按钮都不动，让外壳检查真正的窗口、键盘、鼠标和编码器，然后去连 Kinect
        void Real()
        {
            if (probe.Made.Count > 0) OpenRecording(probe.Made[0]);
            Press('0');
            After(1, () =>
            {
                if (playback != null) Press(KeyName.Space);
                toastUntil = 0; MouseLeave();
                After(0.5, () => shell.SelfTest(() => engine.Options, (good, text) =>
                {
                    if (good.HasValue) { probe.Total++; if (!good.Value) probe.Bad++; }
                    probe.Machine.Add((good.HasValue ? good.Value ? "✓ " : "✗ " : "　") + text);
                }, Kinect));
            });
        }

        /// 自检时包在 Kinect 外面，数一数它送来了什么
        sealed class Watch : ISource
        {
            readonly ISource inner; uint lastColor;
            public int Frames, Colors, Bodies; public Vector4? Floor; public double First, Last;
            public Watch(ISource s)
            {
                inner = s;
                inner.OnFrame = f =>
                {
                    lock (this)
                    {
                        Frames++; if (Frames == 1) First = Clock.Now; Last = Clock.Now;
                        if (f.Color != null && f.ColorTicks != lastColor) { Colors++; lastColor = f.ColorTicks; }
                        Bodies = Math.Max(Bodies, f.Bodies.Count); if (f.Floor.HasValue) Floor = f.Floor;
                    }
                    var tell = OnFrame; if (tell != null) tell(f); else f.Dispose();
                };
                inner.OnStatus = st => { var tell = OnStatus; if (tell != null) tell(st); };
            }
            public Calibration Calibration => inner.Calibration;
            public string Title => inner.Title;
            public Action<Frame> OnFrame { get; set; }
            public Action<SourceStatus> OnStatus { get; set; }
            public IRawSink Sink { get { return inner.Sink; } set { inner.Sink = value; } }
            public void Start() => inner.Start();
            public void Stop() => inner.Stop();
        }

        /// 连 Kinect 最多 20 秒；连上了就量一量，再录 5 秒完整数据
        void Kinect()
        {
            var p = probe; Watch w = null; double start = Clock.Now; var k = p.Kinect;
            openKinect = () => w = new Watch(shell.OpenKinect());
            Change((ref RenderOptions o) => { o.Mode = ViewMode.Overview; o.Ratio = Ratio.TwoToThree; o.Flip = false; o.Skeleton = true; });      // 截图里什么都看得到
            Choose("Kinect 实时画面");
            void Item(bool good, string text) { p.Total++; if (!good) p.Bad++; k.Add((good ? "✓ " : "✗ ") + text); }
            void Wait()
            {
                bool running = status.State == SourceState.Running && w != null && w.Frames >= 30;
                if (!running && Clock.Now - start < 20 && status.State != SourceState.Failed) { After(0.5, Wait); return; }
                if (!running)
                {
                    Item(false, "Kinect 没有连上：" + (w == null ? "打不开 Kinect" : string.IsNullOrEmpty(status.Text) ? "20 秒内没有收到画面" : status.Text));
                    Closing2(); return;
                }
                Item(true, "Kinect 连上了（" + (engine.Source == null ? "" : engine.Source.Title) + "），用了 " + (Clock.Now - start).ToString("0.0", CultureInfo.InvariantCulture) + " 秒");
                Measure(w);
            }
            After(0.5, Wait);
        }

        void Measure(Watch w)
        {
            var p = probe; var k = p.Kinect; int tidy = GC.CollectionCount(2), made = p.Made.Count, samples = 0, people = 0; double fps = 0, src = 0, solve = 0, draw = 0, late = 0, t0 = Clock.Now;
            int f0, c0; lock (w) { f0 = w.Frames; c0 = w.Colors; }
            scope = RecordScope.Everything; Press('R');
            void Item(bool good, string text) { p.Total++; if (!good) p.Bad++; k.Add((good ? "✓ " : "✗ ") + text); }
            void Sample()
            {
                var s = engine.Stats; samples++; fps += s.Fps; src += s.SourceFps; solve += s.SolveMs; draw += s.DrawMs; late += s.LatencyMs; people = Math.Max(people, s.People);
                if (Clock.Now - t0 < 5) { After(0.5, Sample); return; }
                Shoot("自检-Kinect.png");
                double span = Clock.Now - t0; int frames, colors, bodies; Vector4? floor; lock (w) { frames = w.Frames - f0; colors = w.Colors - c0; bodies = w.Bodies; floor = w.Floor; }
                var inv = CultureInfo.InvariantCulture; var e = engine.Stats;
                Item(frames / span > 20, "深度画面 " + (frames / span).ToString("0.0", inv) + " 帧/秒（应当接近 30）");
                Item(colors / span > 10, "彩色画面 " + (colors / span).ToString("0.0", inv) + " 帧/秒（光线暗时会降到 15）");
                Item(fps / samples > 20, "处理后的画面 " + (fps / samples).ToString("0.0", inv) + " 帧/秒");
                k.Add("　镜头前最多 " + people + " 人（微软骨架最多 " + bodies + " 人）" + (people == 0 ? "，镜头前没有人时这是正常的" : ""));
                k.Add(floor.HasValue ? "　地面：认出来了，Kinect 离地 " + floor.Value.W.ToString("0.00", inv) + " 米，前后倾斜 " + Math.Abs(Math.Atan2(floor.Value.Z, floor.Value.Y) * 180 / Math.PI).ToString("0", inv) + " 度" : "　地面：没有认出来（脚要在画面里，地面要露出来）");
                Item(solve / samples < 25, "算骨架平均 " + (solve / samples).ToString("0.0", inv) + " 毫秒");
                Item(draw / samples < 25, "画一帧平均 " + (draw / samples).ToString("0.0", inv) + " 毫秒");
                Item(late / samples < 100, "从拍到到画好平均 " + (late / samples).ToString("0", inv) + " 毫秒");
                using (var me = System.Diagnostics.Process.GetCurrentProcess()) k.Add("　录了 " + span.ToString("0", inv) + " 秒，整理内存 " + (GC.CollectionCount(2) - tidy) + " 次，程序占用内存 " + (me.PrivateMemorySize64 >> 20) + " MB");
                Item(e.Errors == 0, e.Errors == 0 ? "处理时没有出错" : "处理时出错 " + e.Errors + " 次，最近一次：" + e.LastError);
                Press('R');
                double stop = Clock.Now;
                void Saved()
                {
                    if (saving && Clock.Now - stop < 30) { After(0.5, Saved); return; }
                    if (p.Made.Count == made) { Item(false, "5 秒的完整录制没有保存下来" + (p.Alerts.Count > 0 ? "：" + p.Alerts[p.Alerts.Count - 1] : "")); Closing2(); return; }
                    string f = p.Made[p.Made.Count - 1]; var st = p.Last;
                    Item(Complete(f) && st.Error == null && st.VideoError == null && st.ColorFrames > 0 && st.DepthFrames > 100 && st.Dropped == 0,
                        "5 秒完整录制：" + st.Seconds.ToString("0.0", inv) + " 秒，彩色 " + st.ColorFrames + " 帧，深度 " + st.DepthFrames + " 帧，" + Size(st.Bytes) +
                        (st.Dropped > 0 ? "，写盘跟不上少了 " + st.Dropped + " 帧" : "") + (st.Gaps > 0 ? "，传感器漏了 " + st.Gaps + " 帧" : "") +
                        (st.Error != null ? "，出错：" + st.Error : "") + (st.VideoError != null ? "，画面视频：" + st.VideoError : "") + (Complete(f) ? "" : "，没有标记为完整"));
                    Closing2();
                }
                After(0.5, Saved);
            }
            After(0.5, Sample);
        }

        /// 最后一步：回到演示，边录边关窗口，关之前要把录制完整存好
        void Closing2()
        {
            Choose("演示模式");
            After(2.5, () =>
            {
                Press('R');
                After(1.5, () =>
                {
                    probe.Total++; bool good = engine.IsRecording; if (!good) probe.Bad++;
                    probe.Log.Append(good ? "✓ " : "✗ ").Append("再录一段，不等保存完就关窗口\n");
                    Choose("退出"); Press('R');                       // 正在关：这时按录制不能又录一段
                });
            });
        }

        /// 关窗口时由 Closed 调用：核对最后一段录制，写结果，删掉临时录制
        void Finish()
        {
            var p = probe; var inv = CultureInfo.InvariantCulture;
            p.Total++; bool good = p.Final != null && Complete(p.Final); if (!good) p.Bad++;
            p.Log.Append(good ? "✓ " : "✗ ").Append("关窗口前录制已完整保存").Append(good ? "" : "（" + (p.Final ?? "没有录制") + "）").Append('\n');
            int extra = 0; if (p.OwnFolder && Directory.Exists(p.Folder)) foreach (string d in Directory.GetDirectories(p.Folder)) if (d != p.Final && !p.Made.Contains(d)) extra++;
            p.Total++; if (extra > 0) p.Bad++; p.Log.Append(extra == 0 ? "✓ " : "✗ ").Append("正在关窗口时按录制，不会又录一段\n");
            var text = new StringBuilder();
            text.Append(p.Bad == 0 ? "全部正常" : p.Bad + " 项不正常").Append("（共 ").Append(p.Total).Append(" 项）\n");
            text.Append("时间：").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", inv)).Append("　窗口：").Append(width).Append('x').Append(height).Append(" 缩放 ").Append(scale.ToString(inv)).Append('\n');
            if (p.Machine.Count > 0) { text.Append("\n【这台电脑和窗口】\n"); foreach (string l in p.Machine) text.Append(l).Append('\n'); }
            text.Append("\n【Kinect】\n"); foreach (string l in p.Kinect) text.Append(l).Append('\n');
            text.Append("\n【界面和功能】\n").Append(p.Log);
            if (p.Alerts.Count > 0) text.Append("\n弹出过的提示：").Append(string.Join("；", p.Alerts)).Append('\n');
            text.Append("\n截图：").Append(string.Join("、", p.Pictures)).Append('\n');
            // 只删自己建的：先删每段测试录制，文件夹空了再删它
            var made = new List<string>(p.Made); if (p.Final != null) made.Add(p.Final);
            foreach (string f in made)
                try { if (Path.GetDirectoryName(Path.GetFullPath(f)) == Path.GetFullPath(p.Folder) && Directory.Exists(f)) Directory.Delete(f, true); }
                catch (Exception e) { text.Append("测试录制没删掉：").Append(f).Append("（").Append(e.Message).Append("）\n"); }
            try { if (p.OwnFolder && Directory.Exists(p.Folder) && Directory.GetFileSystemEntries(p.Folder).Length == 0) Directory.Delete(p.Folder); } catch (Exception) { }
            File.WriteAllText(Path.Combine(shell.Logs, "自检结果.txt"), text.ToString(), new UTF8Encoding(true));
        }

        /// 画面加界面层合成一张图，就是窗口里看到的样子（预乘 alpha 的 BGRA，不透明）
        public byte[] Snapshot()
        {
            ColorImage pic; lock (pictures) { pic = latest ?? shown; if (pic != null) pic.Keep(); }
            var l = DrawLayer(); int w = l.W, h = l.H; var px = new byte[w * h * 4]; Box b = picture;
            Parallel.For(0, h, y =>
            {
                for (int x = 0; x < w; x++)
                {
                    int o = (y * w + x) * 4; byte r = 0, g = 0, bl = 0;
                    if (pic != null && b.Contains(x + 0.5f, y + 0.5f))
                    {
                        int sx = Math.Min(K2.ColorW - 1, (int)((x + 0.5f - b.X) / b.W * K2.ColorW)), sy = Math.Min(K2.ColorH - 1, (int)((y + 0.5f - b.Y) / b.H * K2.ColorH)), s = (sy * K2.ColorW + sx) * 4;
                        bl = pic.Pixels[s]; g = pic.Pixels[s + 1]; r = pic.Pixels[s + 2];
                    }
                    int keep = 255 - l.Pixels[o + 3];
                    px[o] = (byte)(l.Pixels[o] + bl * keep / 255); px[o + 1] = (byte)(l.Pixels[o + 1] + g * keep / 255); px[o + 2] = (byte)(l.Pixels[o + 2] + r * keep / 255); px[o + 3] = 255;
                }
            });
            if (pic != null) pic.Release();
            return px;
        }
        /// 按名字找控件现在在哪里（像素）；part = 分段选择的第几段。测试用
        public Box Where(string name, int part = -1)
        {
            var all = new List<Control>(row) { pause }; if (tutorial != null) all.AddRange(tutorial.Controls);
            foreach (var c in all) if (c.Name == name) return part >= 0 && c.Segments != null ? c.Parts[part] : c.Box;
            return new Box(-1, -1, 0, 0);
        }
        void Shoot(string name)
        {
            try { shell.SavePng(Path.Combine(shell.Logs, name), Snapshot(), width, height); probe.Pictures.Add(name); }
            catch (Exception e) { probe.Log.Append("  （截图 " + name + " 没存下来：" + e.Message + "）\n"); }
        }
    }
}
