using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using KinectMoCap;

/// 在 Mac 上把 AppCore 整个跑起来：假的外壳（设置在内存里、文字用 TestMac、视频用 TestVideo、Kinect 一直“等待”），
/// 用主线程当界面线程，每 0.25 秒 Tick 一次。
///   AppTest shots <输出文件夹>      各种窗口大小、状态、每一页教程的截图（画面 + 界面层）
///   AppTest notes <输出文件夹> windows/src/ui/KinectSource.cs   每一条连接提示的截图
///   AppTest selftest <输出文件夹> [录制文件夹]   跑 --selftest，打印自检结果；给了录制文件夹时用它回放出来的数据当作连上的 Kinect（只读）
static class AppTest
{
    sealed class NoKinect : ISource
    {
        public Calibration Calibration => null;
        public string Title => "Kinect v2";
        public Action<Frame> OnFrame { get; set; }
        public Action<SourceStatus> OnStatus { get; set; }
        public IRawSink Sink { get; set; }
        public string Note = "没有找到 Kinect。请确认电源适配器已通电、USB 线插在 USB 3.0 接口上";
        public void Start() { var s = OnStatus; if (s != null) s(new SourceStatus(SourceState.Waiting, Note)); }
        public void Stop() { }
    }

    sealed class Shell : IShell
    {
        public AppCore Core; public readonly BlockingCollection<Action> Jobs = new BlockingCollection<Action>();
        public readonly Dictionary<string, string> Settings = new Dictionary<string, string>();
        public readonly List<string> Said = new List<string>();
        public int W = 1440, H = 868, FW = 1920, FH = 1080, Layers; public float Scale = 1; public bool Full, Closed, Hidden; public string Caption = "";
        public long Free = 500L << 30; public ColorImage Shown; public string Root;
        public IJpeg Jpeg { get; } = new TestJpeg();
        public IVideo OpenVideo(string path) => new TestVideo(path);
        public Func<ISource> Kinect = () => new NoKinect();
        public ISource OpenKinect() => Kinect();
        public LabelImage Text(string text, float size, bool bold) => TestMac.Text(text, size, bold);
        public string Load(string key) { string v; return Settings.TryGetValue(key, out v) ? v : null; }
        public void Save(string key, string value) => Settings[key] = value;
        public string PickFolder(string start) { Said.Add("选文件夹 " + start); return null; }
        public void Reveal(string folder) => Said.Add("打开 " + folder);
        public void Browse(string url) => Said.Add("网页 " + url);
        public void SavePng(string path, byte[] bgra, int w, int h) => TestMac.Png(path, bgra, w, h);
        public bool Copy(string text) { Said.Add("复制 " + text); return true; }
        public void Alert(string title, string text, Action then) { Said.Add("提示 " + title + "：" + text); if (then != null) then(); }
        public void AskTarget(OscTarget now, Action<string, string> done) => Said.Add("问地址");
        public bool FullScreen { get { return Full; } set { if (Full == value) return; Full = value; Post(() => Core.Resize(Full ? FW : W, Full ? FH : H, Scale)); } }
        public string Title { set { Caption = value; } }
        public bool CursorHidden { set { Hidden = value; } }
        public void Post(Action job) => Jobs.Add(job);
        public void Close() => Closed = true;
        public void SelfTest(Func<RenderOptions> options, Action<bool?, string> item, Action done) { item(null, "（Mac 上的假窗口，没有可查的）"); done(); }
        public string Home => Path.Combine(Root, "home");
        public string Videos => Path.Combine(Root, "videos");
        public string Logs => Path.Combine(Root, "logs");
        public long FreeBytes(string folder) => Free;
    }

    static double offset;                                       // 模拟时钟比真实时钟快多少
    static double Now() => Clock.Now + offset;

    static Shell Open(string root, string[] args, int w, int h, float scale, bool taught = true, Shell s = null)
    {
        s = s ?? new Shell { Root = root }; s.W = w; s.H = h; s.Scale = scale;
        if (taught) s.Settings["tutorialDone"] = "True";
        var c = new AppCore(s, args); s.Core = c; c.Now = Now;
        c.PictureReady = () => s.Post(() => { var p = c.TakePicture(); if (p != null) { if (s.Shown != null) s.Shown.Release(); s.Shown = p; } });
        c.LayerChanged = () => s.Layers++;
        c.Resize(w, h, scale); c.Start();
        return s;
    }

    /// 当界面线程跑 seconds 秒
    static void Pump(Shell s, double seconds)
    {
        double end = Clock.Now + seconds, tick = Clock.Now + 0.25;
        while (Clock.Now < end && !s.Closed)
        {
            Action a; if (s.Jobs.TryTake(out a, 5)) a();
            if (Clock.Now >= tick) { tick += 0.25; s.Core.Tick(); }
        }
    }
    static void Shot(Shell s, string dir, string name)
    {
        var t = Stopwatch.StartNew(); var px = s.Core.Snapshot(); double ms = t.Elapsed.TotalMilliseconds;
        int w = s.Full ? s.FW : s.W, h = s.Full ? s.FH : s.H;
        TestMac.Png(Path.Combine(dir, name + ".png"), px, w, h);
        var l = Stopwatch.StartNew(); for (int i = 0; i < 5; i++) s.Core.DrawLayer();
        Console.WriteLine($"{name}: {w}x{h} 画界面层 {l.Elapsed.TotalMilliseconds / 5:0.0} ms，截图 {ms:0} ms，标题“{s.Caption}”");
    }
    static void Close(Shell s)
    {
        if (!s.Core.Closing()) Pump(s, 15);
        if (!s.Closed) Console.WriteLine("没有关掉！");
        if (s.Shown != null) s.Shown.Release();
    }
    static void Mouse(Shell s, string name, int part = -1)
    {
        // 在界面层上找控件：借自检用的位置信息
        var b = s.Core.Where(name, part); s.Core.MouseMove(b.MidX, b.MidY);
    }

    /// 录制存在哪里：程序打开以后才建的 recordings 也要找得到，但正在录的时候不能换地方
    static void Folders(string dir)
    {
        var s = Open(dir, new[] { "--demo" }, 1440, 868, 1); Pump(s, 1);
        string late = Path.Combine(dir, "home", "recordings"), videos = Path.Combine(dir, "videos", "Kinect-MoCap"); int bad = 0;
        void Want(string when, string folder)
        {
            foreach (var g in s.Core.Menu) foreach (var e in g.Entries) if (e.Text != null && e.Text() == "打开录制所在的文件夹") e.Run();
            string got = s.Said.Count > 0 ? s.Said[s.Said.Count - 1] : ""; if (got == "打开 " + folder) return;
            bad++; Console.WriteLine($"录制位置不对  {when}：{got}");
        }
        Want("没有 recordings", videos);
        s.Core.Key(new KeyPress('R')); Pump(s, 1); Directory.CreateDirectory(late); Want("录的时候才建", videos);
        s.Core.Key(new KeyPress('R')); Pump(s, 1.5); Want("录完以后", late);
        s.Core.Key(new KeyPress('R')); Pump(s, 1); s.Core.Key(new KeyPress('R')); Pump(s, 1.5);
        int first = Directory.GetDirectories(videos).Length, second = Directory.GetDirectories(late).Length;
        if (first != 1 || second != 1) { bad++; Console.WriteLine($"录制位置不对  视频文件夹里 {first} 段，recordings 里 {second} 段，应该各一段"); }
        Close(s); Directory.Delete(late, true); Directory.Delete(videos, true);
        Console.WriteLine(bad == 0 ? "录制位置：四种情况都对" : "录制位置：不通过");
    }

    static int Main(string[] a)
    {
        string mode = a[0], dir = a[1]; Directory.CreateDirectory(dir);
        foreach (string d in new[] { "home", "videos", "logs" }) Directory.CreateDirectory(Path.Combine(dir, d));
        File.WriteAllText(Path.Combine(dir, "home", "avatars.py"), "# 测试用\n");
        if (mode == "selftest" || mode == "folders") Folders(dir);
        if (mode == "folders") return 0;
        if (mode == "selftest")
        {
            var s = new Shell { Root = dir };
#if KINECT
            // 假驱动 + 真的 ui/KinectSource.cs：DEFINE=KINECT MORE="windows/test/FakeKinect.cs windows/src/ui/KinectSource.cs"
            if (a.Length > 2) { Microsoft.Kinect.Fake.Load(a[2]); s.Kinect = () => new KinectSource(); }
#else
            if (a.Length > 2) s.Kinect = () => new Playback(a[2], s.Jpeg);
#endif
            // 程序旁边放一个用户自己的 recordings：自检只能录进自己的临时文件夹，录完删掉，这里一点都不能动
            string own = Path.Combine(dir, "home", "recordings"), usual = Path.Combine(dir, "videos", "Kinect-MoCap"); Directory.CreateDirectory(Path.Combine(own, "用户的录制"));
            s = Open(dir, new[] { "--selftest" }, 1440, 868, 1, true, s);
            Pump(s, 240);
            if (Directory.GetFileSystemEntries(own).Length != 1 || Directory.Exists(usual)) Console.WriteLine("录制位置不对  自检录进了用户平时的文件夹");
            if (Directory.GetDirectories(Path.Combine(dir, "logs"), "自检录制*").Length > 0) Console.WriteLine("录制位置不对  自检没有删掉自己的录制");
            Console.WriteLine(s.Closed ? "自检结束，窗口已关" : "自检没有结束！");
            string f = Path.Combine(dir, "logs", "自检结果.txt"); Console.WriteLine(File.Exists(f) ? File.ReadAllText(f) : "没有结果文件");
            foreach (string x in s.Said) Console.WriteLine("外壳收到：" + x);
            foreach (var kv in s.Settings) Console.WriteLine("外壳里的设置：" + kv.Key + "=" + kv.Value);
            return 0;
        }
        string shots = Path.Combine(dir, "shots"); Directory.CreateDirectory(shots);
        if (mode == "notes")
        {
            // 每一条连接提示在最小的窗口里放不放得下
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(a[2]), "(Missing|NotFound|Unplugged|NoPicture) = \"([^\"]+)\""))
                foreach (var (w, h, sc) in new[] { (1280, 778, 1f), (2560, 1500, 2f) })
                {
                    var s = new Shell { Root = dir }; string note = m.Groups[2].Value; s.Kinect = () => new NoKinect { Note = note };
                    s = Open(dir, new string[0], w, h, sc, true, s); Pump(s, 0.8); Shot(s, shots, $"提示-{m.Groups[1].Value}-{w}"); Close(s);
                }
            return 0;
        }
        {
            var s = Open(dir, new[] { "--demo" }, 1440, 868, 1);
            Pump(s, 2); Shot(s, shots, "01-窗口1440");
            int before = s.Layers; Pump(s, 2); Console.WriteLine($"演示时界面层 2 秒内要求重画 {s.Layers - before} 次");
            s.W = 1280; s.H = 778; s.Core.Resize(1280, 778, 1); Pump(s, 0.5); Shot(s, shots, "02-窗口1280");
            Mouse(s, "画面", 3); offset += 0.7; Pump(s, 0.3); Shot(s, shots, "03-提示-彩色");
            Mouse(s, "录制"); offset += 0.7; Pump(s, 0.3); Shot(s, shots, "04-提示-录制");
            s.Core.Key(new KeyPress('R')); Pump(s, 2.5); s.Core.MouseLeave(); Pump(s, 0.3); Shot(s, shots, "05-录制中1280");
            s.Core.Key(new KeyPress('R')); Pump(s, 2); Shot(s, shots, "06-保存提示");
            s.W = 2560; s.H = 1500; s.Scale = 2; s.Core.Resize(2560, 1500, 2); Pump(s, 0.5); Shot(s, shots, "07-窗口2560缩放2");
            s.Core.Key(new KeyPress('Q')); Pump(s, 0.3); Shot(s, shots, "08-比例1比1缩放2");
            s.W = 1440; s.H = 868; s.Scale = 1; s.Core.Resize(1440, 868, 1);
            s.Core.Key(new KeyPress('E'));
            s.Core.Key(new KeyPress(KeyName.F11)); Pump(s, 0.5); s.Core.MouseMove(960, 500); Pump(s, 0.3); Shot(s, shots, "09-全屏1920");
            offset += 3; Pump(s, 0.6); Shot(s, shots, "10-全屏按钮藏起来"); Console.WriteLine("全屏藏起来以后鼠标隐藏：" + s.Hidden);
            s.Core.MouseMove(900, 500); Pump(s, 0.3); Console.WriteLine("动鼠标以后鼠标隐藏：" + s.Hidden);
            s.Core.Key(new KeyPress(KeyName.Escape)); Pump(s, 0.5);
            string rec = Directory.GetDirectories(Path.Combine(dir, "videos", "Kinect-MoCap"))[0];
            s.Core.Drop(rec); Pump(s, 1.5); Shot(s, shots, "11-回放1440");
            s.Core.Key(new KeyPress(KeyName.Space)); s.Core.Key(new KeyPress('R')); Pump(s, 2.5);
            s.W = 1280; s.H = 778; s.Core.Resize(1280, 778, 1); Pump(s, 0.3); Shot(s, shots, "12-回放暂停录制中1280");
            s.Core.Key(new KeyPress('R')); Pump(s, 2);
            s.Core.Key(new KeyPress('L', true)); Pump(s, 1); Shot(s, shots, "13-等待Kinect");
            s.Core.Key(new KeyPress('7')); s.Core.Key(new KeyPress('T', true)); s.Core.Key(new KeyPress('T', true)); Pump(s, 0.5); Shot(s, shots, "14-三维和发送提示");
            Close(s);
        }
        foreach (var (w, h, sc) in new[] { (1280, 778, 1f), (1440, 868, 1f), (2560, 1500, 2f), (1600, 973, 1.25f) })
        {
            var s = Open(dir, new[] { "--tutorial" }, w, h, sc, false);
            for (int i = 0; i < 10; i++)
            {
                Pump(s, i == 0 ? 2 : 0.4);
                Shot(s, shots, $"教程{w}-{i + 1:00}");
                if (i < 9) s.Core.Key(new KeyPress(KeyName.Enter));
            }
            s.Core.Key(new KeyPress(KeyName.Enter)); Pump(s, 0.5);
            Console.WriteLine("教程走完：tutorialDone=" + s.Load("tutorialDone"));
            s.Core.Key(new KeyPress(KeyName.F11)); s.Core.Key(new KeyPress(KeyName.F1)); Pump(s, 0.5); s.Core.Key(new KeyPress(KeyName.Right)); s.Core.Key(new KeyPress(KeyName.Right)); s.Core.Key(new KeyPress(KeyName.Right));
            Pump(s, 0.4); Shot(s, shots, $"教程{w}-全屏第4页");
            Close(s);
        }
        return 0;
    }
}
