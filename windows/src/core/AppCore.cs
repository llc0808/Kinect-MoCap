using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace KinectMoCap
{
    /// 程序的全部逻辑：数据来源、录制、回放、发给 TouchDesigner、教程，还有叠在画面上的整层界面（控制条、提示、教程卡片都由这里自己画）。
    /// 对应 Mac 版 AppMain.swift 里的 AppController。外壳只管窗口、系统菜单和对话框，见 Shell.cs。除了注明的以外都只在界面线程上调用。
    /// 命令行：--demo 演示模式；--play <文件夹> 回放；--view n 视图；--ratio 2:3 比例；--osc <端口> 发到这个端口；--tutorial [第几页] 打开教程；--selftest 自检（见 SelfTest.cs）
    sealed partial class AppCore
    {
        readonly IShell shell; readonly string[] args; readonly Engine engine; readonly Painter paint; readonly Layer layer = new Layer();
        ISource kinect; Playback playback; SourceStatus status = new SourceStatus(SourceState.Connecting, "正在启动…");
        Func<ISource> openKinect;
        RecordScope scope; OscTarget target; bool sending; string root;
        bool saving, quitting, closed, shownControls = true; string stopReason, toast = "";
        double toastUntil = -1, idle, lookedUp = -10, position, hoverSince;
        Tutorial tutorial; Action<bool> afterTutorial;
        readonly object pictures = new object(); ColorImage latest, shown;

        // 界面：尺寸单位是像素，scale = 屏幕缩放
        int width, height; float scale = 1, mx = -1, my = -1, lastX, lastY;
        Box bar, seek, slider, statusPlate, messagePlate, tipBox, picture; string tip, look, timeText = "", statusText = "", title; uint dot;
        List<string> messageLines = new List<string>();
        Control hover, press; int hoverPart = -1, pressPart = -1; bool scrubbing, orbiting, compact;
        readonly Control record = new Control("录制") { Icon = Icon.Record }, ratio = new Control("比例"), swap = new Control("上下互换") { Icon = Icon.Swap },
            view = new Control("画面"), sticks = new Control("骨骼") { Text = "骨骼", Icon = Icon.Sticks, Tip = "在画面上叠加骨骼（按 B）" },
            flip = new Control("镜像") { Icon = Icon.Flip, Tip = "左右翻转画面（按 M）" }, open = new Control("回放") { Icon = Icon.Open, Tip = "打开以前的录制（Ctrl+O），也可以把录制文件夹拖进窗口" },
            live = new Control("回到实时") { Text = "回到实时", Icon = Icon.Live, Tip = "回到 Kinect 实时画面（Ctrl+L）" }, full = new Control("全屏") { Icon = Icon.Full },
            pause = new Control("暂停") { Icon = Icon.Pause, Plain = true, Tip = "播放 / 暂停（按空格），暂停时按 ← → 一帧一帧看" },
            info = new Control("录制信息") { Plain = true, Enabled = false, Size = 13 };
        readonly Control[] row;
        readonly List<MenuGroup> menu = new List<MenuGroup>();

        /// 时钟（秒）。测试时换成模拟的
        public Func<double> Now = () => Clock.Now;

        public AppCore(IShell shell, string[] args)
        {
            this.shell = shell; this.args = args ?? new string[0];
            if (Has("--selftest")) probe = new Probe();                     // 自检：设置只记在内存里，不动平时的
            engine = new Engine(shell.Jpeg); openKinect = shell.OpenKinect;
            paint = new Painter((s, size, bold) => shell.Text(s, size, bold));
            engine.Picture.Label = s => string.IsNullOrEmpty(s) ? null : shell.Text(s, 19, false);
            engine.OnPicture = image =>
            {
                if (image == null) return;
                lock (pictures) { if (latest != null) latest.Release(); latest = image; }
                Interlocked.Increment(ref frames);
                var ready = PictureReady; if (ready != null) ready();
            };
            engine.OnStatus = st => shell.Post(() => { status = st; Refresh(); });

            var o = RenderOptions.Default;
            int mode = Int("screen", 0), q = Int("ratio", (int)Ratio.TwoToThree), port = Int("oscPort", 7000);
            o.Mode = mode >= 0 && mode < ViewModes.Count ? (ViewMode)mode : ViewMode.Trio; o.Skeleton = Flag("skeleton", true); o.Flip = Flag("flip", false);
            o.Ratio = q >= 0 && q <= 2 ? (Ratio)q : Ratio.TwoToThree; o.UpperIsFirst = Flag("upperIsFirst", true);
            target = new OscTarget(Load("oscHost") ?? "127.0.0.1", port >= 1 && port <= 65535 ? port : 7000); sending = Flag("osc", true);
            scope = Int("scope", 0) == 1 ? RecordScope.Skeleton : RecordScope.Everything;
            int n;
            if (int.TryParse(Arg("--view"), out n) && n >= 0 && n < ViewModes.Count) o.Mode = (ViewMode)n;
            for (int i = 0; i < 3; i++) if (Arg("--ratio") == ((Ratio)i).Title()) o.Ratio = (Ratio)i;
            if (int.TryParse(Arg("--osc"), out n)) { target.Port = n; sending = true; }
            engine.Options = o;
            if (sending) engine.Osc.Aim(target);

            record.Click = ToggleRecord; swap.Click = SwapHalves; sticks.Click = ToggleSticks; flip.Click = ToggleFlip; open.Click = OpenPanel; live.Click = StartKinect; full.Click = ToggleFullScreen; pause.Click = PausePlay;
            ratio.Segments = new[] { "1:1", "1:2", "2:3" }; ratio.Tips = new string[3]; ratio.Pick = i => SetRatio((Ratio)i);
            for (int i = 0; i < 3; i++) ratio.Tips[i] = ((Ratio)i).Title() + "　" + ((Ratio)i).Hint() + "（按 " + "QWE"[i] + "）";
            view.Segments = new string[ViewModes.Count]; view.Tips = new string[ViewModes.Count]; view.Pick = i => Change((ref RenderOptions r) => r.Mode = (ViewMode)i);
            for (int i = 0; i < ViewModes.Count; i++) { view.Segments[i] = ((ViewMode)i).Short(); view.Tips[i] = ((ViewMode)i).Title() + "（按 " + i + "）"; }
            row = new[] { record, info, ratio, swap, view, sticks, flip, open, live, full };
            BuildMenu();
        }

        bool Has(string k) => Array.IndexOf(args, k) >= 0;
        string Arg(string k) { int i = Array.IndexOf(args, k); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }

        // ───────────── 设置（键名和默认值同 Mac 版） ─────────────

        string Load(string k) { if (probe == null) return shell.Load(k); string v; return probe.Settings.TryGetValue(k, out v) ? v : null; }
        void Save(string k, object v) { string s = Convert.ToString(v, CultureInfo.InvariantCulture); if (probe != null) probe.Settings[k] = s; else shell.Save(k, s); }
        int Int(string k, int d) { int v; return int.TryParse(Load(k), NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : d; }
        bool Flag(string k, bool d) { string v = Load(k); return v == null ? d : v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase); }
        const string taught = "tutorialDone";

        // ───────────── 启动与关闭 ─────────────

        /// 窗口出现以后调用一次
        public void Start()
        {
            idle = Now();
            bool first = !Flag(taught, false) && !Has("--demo");
            string play = Arg("--play");
            if (probe != null) { StartDemo(); Drive(); }
            else if (play != null) OpenRecording(play);
            else if (first || Has("--tutorial")) StartTutorial();
            else if (Has("--demo")) StartDemo();
            else StartKinect();
            int page; if (tutorial != null && int.TryParse(Arg("--tutorial"), out page)) for (int i = 1; i < page && tutorial != null; i++) tutorial.Forward();
            Refresh();
        }

        /// 用户要关窗口。先停止录制、等全部写完、关掉 Kinect，然后自己调用 IShell.Close
        public bool Closing()
        {
            if (closed) return true;
            if (quitting) return false;
            quitting = true; Toast("正在保存并关闭…", 60); Refresh();
            Finishing = Task.Run(() =>
            {
                string folder = null; RecordStats st = default(RecordStats);
                try { folder = engine.FinishRecording(out st); if (probe != null) probe.Final = folder; engine.WaitForSaves(); engine.Shutdown(); }
                finally { shell.Post(() => Closed(folder, st)); }
            });
            return false;
        }
        /// 还有没存完的录制
        public bool Unsaved => !closed && (engine.IsRecording || saving || quitting);
        /// 关窗口时的收尾。Windows 要关机时窗口会先被关掉，程序要等它做完再退出。没有在关时为 null
        public Task Finishing { get; private set; }
        void Closed(string folder, RecordStats s)
        {
            closed = true;
            lock (pictures) { if (latest != null) latest.Release(); if (shown != null) shown.Release(); latest = shown = null; }
            if (probe != null) { Finish(); shell.Close(); }
            else if (folder != null && (s.Error ?? s.VideoError) != null) Trouble(folder, s, "", shell.Close);          // 最后这一段没存好，也要说一声再走
            else shell.Close();
        }
        void Quit() { if (Closing()) shell.Close(); }

        // ───────────── 数据来源 ─────────────

        void StartKinect()
        {
            if (!Leave()) return;
            ISource k;
            try { k = openKinect(); }
            catch (Exception e) { status = new SourceStatus(SourceState.Failed, "打不开 Kinect：" + e.Message); Refresh(); return; }
            kinect = k; playback = null; engine.Use(k); Refresh();
        }
        void StartDemo()
        {
            if (!Leave()) return;
            kinect = null; playback = null; engine.Use(new DemoSource { NeedsColor = () => Picture.UsesColor(engine.Options.Mode) }); Refresh();
        }
        bool Leave()
        {
            if (quitting) return false;
            if (engine.IsRecording) { Toast("请先停止录制", 3); return false; }
            EndTutorial(false);                                     // 教程看到一半去打开别的画面：当作看完了
            status = new SourceStatus(SourceState.Connecting, "正在切换…");
            return true;
        }
        void OpenPanel() { string f = Pick(Directory.Exists(Root) ? Root : shell.Videos); if (f != null) OpenRecording(f); }
        void OpenRecording(string path)
        {
            string dir = path;
            if (File.Exists(path) && File.Exists(Path.Combine(Path.GetDirectoryName(path), RecFile.Session))) dir = Path.GetDirectoryName(path);
            Playback p;
            try { p = new Playback(dir, shell.Jpeg); }
            catch (Exception e) { Alert("打不开这个录制", e.Message); return; }
            if (!Leave()) return;
            p.OnPosition = t => shell.Post(() => { if (playback == p && !scrubbing) { position = t; Refresh(); } });
            kinect = null; playback = p; position = 0; engine.Use(p); Refresh();
        }
        /// 把文件或文件夹拖进了窗口
        public void Drop(string path) => OpenRecording(path);

        // ───────────── 教程 ─────────────

        /// 教程用两个虚拟舞者示范。镜头前已经有人时就用真人画面，免得断开 Kinect 再等它重新启动。
        void StartTutorial()
        {
            if (tutorial != null || quitting) return;
            if (engine.IsRecording || saving) { Toast("请先停止录制", 3); return; }
            RenderOptions options = engine.Options; string folder = playback == null ? null : playback.Folder;
            bool live = kinect != null && status.State == SourceState.Running && engine.Stats.People > 0, demo = engine.Source is DemoSource;
            if (!live && !demo) StartDemo();
            Action View(ViewMode m) => () => Change((ref RenderOptions r) => { r.Mode = m; r.Ratio = Ratio.TwoToThree; });
            var pages = new[]
            {
                new Tutorial.Page { Title = "欢迎使用 Kinect 动捕", Text = "左右两个火柴人，就是两位舞者。\n中间那个是拼出来的：一个人的上半身，接另一个人的下半身。\n" + (live ? "现在画面里就是镜头前的人。" : "现在画面里是两个虚拟舞者，给你示范用。"), Enter = View(ViewMode.Trio) },
                new Tutorial.Page { Title = "摆好 Kinect", Text = "放在大约 1 米高，稍微朝下，要能拍到脚。灯开亮一点，背后不要有大镜子。\n接好 Kinect 的电源，USB 线插在电脑的 USB 3.0 接口上（蓝色的，或旁边印着 SS）。\n电脑只有椭圆形的小口（USB-C）时，加一个写着 USB 3.0 的转接头。", Picture = true, Enter = View(ViewMode.Trio) },
                new Tutorial.Page { Title = "谁在左，谁在右", Text = "两个人都走进画面，站定一秒。站在画面左边的人，就是左边蓝色的火柴人。\n之后跳舞换位，颜色也一直跟着人走。\n想重新分配左右，按键盘上的 P。", Enter = View(ViewMode.Trio) },
                new Tutorial.Page { Title = "上半身换人", Text = "点圈出来的按钮，中间的火柴人就换成另一个人出上半身。看颜色就知道哪一半是谁的。\n现在就可以点一下试试。", Target = swap.Name, TryIt = true, Enter = View(ViewMode.Trio) },
                new Tutorial.Page { Title = "三种比例", Text = "1:1　每人只控制自己，中间没有人。\n1:2　一个人同时控制自己和中间那个。\n2:3　两个人各控制自己，再一起控制中间那个。", Target = ratio.Name, TryIt = true, Enter = View(ViewMode.Trio) },
                new Tutorial.Page { Title = "换一种画面", Text = "三个火柴人、总览、骨骼、彩色、深度、红外、人体分割、三维，点一下就切换。\n也可以按数字键 0 到 7。", Target = view.Name, TryIt = true, Enter = View(ViewMode.Overview) },
                new Tutorial.Page { Title = "录制", Text = "要录的时候点圈出来的按钮，再点一下停，画面照常动。\n彩色、深度、红外、人体分割、骨架全部存下来（不录声音），一分钟大约 2 到 3 GB。\n存在：" + Root, Target = record.Name, Enter = View(ViewMode.Trio) },
                new Tutorial.Page { Title = "看以前的录制", Text = "要看的时候点圈出来的按钮，选一个录制文件夹；或者直接把文件夹拖进窗口。\n空格键暂停，暂停时按 ← → 一帧一帧看。", Target = open.Name, Enter = View(ViewMode.Trio) },
                new Tutorial.Page { Title = "接到 TouchDesigner", Text = "骨架一直在实时发出去。第一次用时：点窗口上方的菜单“TouchDesigner → 复制搭建命令”，\n到 TouchDesigner 里打开 Dialogs → Textport（左上角要显示 Py），粘贴，回车，火柴人就搭好了。\nTouchDesigner 在另一台电脑上时：点菜单“TouchDesigner → 接收地址和端口”，那里写着怎么做。", Enter = View(ViewMode.Trio) },
                new Tutorial.Page { Title = "可以开始了", Text = "投影时，先把这个窗口拖到投影那块屏幕上，再点圈出来的按钮（或按 F11）全屏。\n鼠标不动几秒，按钮会自己藏起来；按 Esc 退出全屏。\n想再看一遍教程：窗口上方的菜单“帮助 → 使用教程”，或者按 F1。", Target = full.Name, Enter = View(ViewMode.Trio) },
            };
            afterTutorial = back =>
            {
                Change((ref RenderOptions r) => r = options);
                if (back && !live && !demo) { if (folder != null) OpenRecording(folder); else StartKinect(); }
            };
            tutorial = new Tutorial(pages, skipped =>
            {
                EndTutorial(true);
                if (skipped) Toast("以后想看：窗口上方的菜单“帮助 → 使用教程”，或者按 F1", 4);
            });
            Refresh();
        }
        void EndTutorial(bool back)
        {
            if (tutorial == null) return;
            tutorial = null; Save(taught, true);
            var after = afterTutorial; afterTutorial = null;
            if (after != null) after(back);
            Refresh();
        }

        // ───────────── 录制 ─────────────

        /// 程序旁边或上面两层有 recordings 文件夹就存那里（FAT32 格式的 U 盘除外，录五分钟就到顶了），否则存在“视频”文件夹里
        string Root
        {
            get
            {
                if (root != null && (engine.IsRecording || probe != null)) return root;          // 录的时候不换地方，自检只录进自己的文件夹（Drive 里定好）；平时每次都重新找，文件夹可能是程序打开以后才建的
                var at = new DirectoryInfo(shell.Home);
                for (int i = 0; i < 3 && at != null; i++, at = at.Parent) { string r = Path.Combine(at.FullName, "recordings"); if (Directory.Exists(r) && !Recorder.Fat32(r)) return root = r; }
                return root = Path.Combine(shell.Videos, "Kinect-MoCap");
            }
        }
        long Free => shell.FreeBytes(Root);

        void ToggleRecord()
        {
            if (saving || quitting || tutorial != null) return;
            if (engine.IsRecording)
            {
                saving = true; Refresh();
                engine.StopRecording((folder, st) => shell.Post(() => Recorded(folder, st)));
                return;
            }
            if (status.State != SourceState.Running) { Toast("还没有画面，暂时不能录制", 3); return; }
            if (Free <= 5L << 30) { Alert("磁盘空间不足", "录制位置只剩不到 5 GB，请先腾出空间。\n" + Root); return; }
            try
            {
                engine.StartRecording(Root, playback == null ? scope : RecordScope.Skeleton, shell.OpenVideo);
                if (playback != null && scope == RecordScope.Everything) Toast("正在回放，所以只录骨骼和画面", 4);
            }
            catch (Exception e) { Alert("无法开始录制", e.Message + "\n" + Root); }
            Refresh();
        }
        void Recorded(string folder, RecordStats s)
        {
            string why = stopReason;
            if (probe != null) { probe.Made.Add(folder); probe.Last = s; }
            saving = false; stopReason = null; Refresh();
            if (s.Error != null || s.VideoError != null) { Trouble(folder, s, s.Error != null && why != null ? why + "，" : "", null); return; }
            if (why != null) { Alert(why + "，已自动停止录制", "已录下的 " + Hms(s.Seconds) + " 都保存好了。\n\n文件夹：" + folder); return; }
            string t = "已保存 " + Path.GetFileName(folder) + "（" + Hms(s.Seconds) + "）";
            if (s.Dropped > 0) t += "，写盘跟不上，少了 " + s.Dropped + " 帧";
            if (s.Gaps > 0) t += "，传感器漏了 " + s.Gaps + " 帧";
            Toast(t, 6);
        }
        void Trouble(string folder, RecordStats s, string why, Action then) =>
            Alert(why + (s.Error != null ? "录制没有完整保存" : "画面视频不完整，其他数据都保存好了"), (s.Error ?? s.VideoError) + "\n\n文件夹：" + folder, then);
        void RevealRecordings()
        {
            try { Directory.CreateDirectory(Root); } catch (Exception e) { Alert("打不开录制所在的文件夹", e.Message + "\n" + Root); return; }
            Reveal(Root);
        }
        void SetScope(RecordScope s) { scope = s; Save("scope", (int)s); }

        // ───────────── 操作 ─────────────

        delegate void Edit(ref RenderOptions o);
        void Change(Edit e)
        {
            var o = engine.Options; e(ref o); engine.Options = o;
            Save("screen", (int)o.Mode); Save("skeleton", o.Skeleton); Save("flip", o.Flip); Save("ratio", (int)o.Ratio); Save("upperIsFirst", o.UpperIsFirst);
            engine.Redraw(); Refresh();
        }
        void ToggleSticks() => Change((ref RenderOptions o) => o.Skeleton = !o.Skeleton);
        void ToggleFlip() => Change((ref RenderOptions o) => o.Flip = !o.Flip);
        void SwapHalves() { if (engine.Options.Ratio != Ratio.OneToOne) Change((ref RenderOptions o) => o.UpperIsFirst = !o.UpperIsFirst); }
        void SetRatio(Ratio q) { if (q == engine.Options.Ratio) return; Change((ref RenderOptions o) => o.Ratio = q); Toast(q.Title() + "　" + q.Hint(), 2.5); }
        void Repick() { engine.Repick(); Toast("已重新选人", 2); }
        void ToggleFullScreen() { shell.FullScreen = !shell.FullScreen; idle = Now(); ShowControls(true); Refresh(); }
        void PausePlay() { if (playback != null) playback.TogglePause(); Refresh(); }

        // ───────────── 发给 TouchDesigner ─────────────

        void Aim()
        {
            Save("osc", sending); Save("oscHost", target.Host); Save("oscPort", target.Port);
            engine.Osc.Aim(sending ? target : (OscTarget?)null); Refresh();
        }
        void ToggleOsc() { sending = !sending; Aim(); Toast(sending ? "正在发送骨架到 " + target.Host + "，端口 " + target.Port : "已停止发送骨架", 3); }
        /// 在 TouchDesigner 里搭好三个火柴人的那一行。脚本就在程序旁边，程序搬到哪里路径都对
        string BuildLine
        {
            get
            {
                string f = Path.Combine(shell.Home, "avatars.py");
                return File.Exists(f) ? "exec(open('" + f.Replace("\\", "\\\\").Replace("'", "\\'") + "', encoding='utf-8').read())" : null;
            }
        }
        void CopyBuildLine()
        {
            string line = BuildLine;
            if (line == null) { Alert("找不到搭建脚本", "程序不完整，请重新拷一份。"); return; }
            if (!Copy(line)) { Alert("没有复制成功", "剪贴板正被别的程序占着，请再试一次。"); return; }
            Toast("已复制。到 TouchDesigner 的菜单 Dialogs → Textport 里粘贴，回车", 6);
        }
        void EditTarget() => Ask(target, SetTarget);
        void SetTarget(string host, string port)
        {
            string h = (host ?? "").Trim(); int p;
            if (h.Length == 0 || !int.TryParse((port ?? "").Trim(), out p) || p < 1024 || p > 65535) { Alert("地址或端口不对", "地址不能空着，端口填 1024 到 65535 之间的数字。"); return; }
            target = new OscTarget(h, p); sending = true; Aim();
        }

        // 自检时这些不真的弹出来，只记下来（见 SelfTest.cs）
        void Alert(string t, string s, Action then = null) { if (probe == null) { shell.Alert(t, s, then); return; } probe.Alerts.Add(t); if (then != null) then(); }
        void Reveal(string f) { if (probe != null) probe.Opened.Add(f); else shell.Reveal(f); }
        void Browse(string u) { if (probe != null) probe.Opened.Add(u); else shell.Browse(u); }
        bool Copy(string s) { if (probe == null) return shell.Copy(s); probe.Copied = s; return true; }
        string Pick(string start) => probe != null ? probe.Pick : shell.PickFolder(start);
        void Ask(OscTarget now, Action<string, string> done) { if (probe != null) probe.Asked = done; else shell.AskTarget(now, done); }

        // ───────────── 键盘 ─────────────

        /// 处理了就返回 true
        public bool Key(KeyPress k)
        {
            if (k.Alt) return false;
            if (k.Ctrl)
            {
                switch (k.Char)
                {
                    case 'R': ToggleRecord(); break;
                    case 'O': OpenPanel(); break;
                    case 'L': StartKinect(); break;
                    case 'T': ToggleOsc(); break;
                    default: return false;
                }
                return true;
            }
            if (tutorial != null && !(k.Name == KeyName.Escape && shell.FullScreen) && tutorial.Key(k)) { Refresh(); return true; }      // 全屏时按 Esc 先退出全屏
            switch (k.Name)
            {
                case KeyName.Left: case KeyName.Right:
                    if (playback == null || !playback.IsPaused) return false;
                    playback.Step(k.Name == KeyName.Left ? -1 : 1); return true;
                case KeyName.Space: if (playback == null) return false; PausePlay(); return true;
                case KeyName.Escape: if (!shell.FullScreen) return false; ToggleFullScreen(); return true;
                case KeyName.F11: ToggleFullScreen(); return true;
                case KeyName.F1: StartTutorial(); return true;
                case KeyName.None: break;
                default: return false;
            }
            char c = k.Char;
            if (c >= '0' && c < '0' + ViewModes.Count) { Change((ref RenderOptions o) => o.Mode = (ViewMode)(c - '0')); return true; }
            switch (c)
            {
                case 'Q': SetRatio(Ratio.OneToOne); break;
                case 'W': SetRatio(Ratio.OneToTwo); break;
                case 'E': SetRatio(Ratio.TwoToThree); break;
                case 'S': SwapHalves(); break;
                case 'B': ToggleSticks(); break;
                case 'M': ToggleFlip(); break;
                case 'R': ToggleRecord(); break;
                case 'F': ToggleFullScreen(); break;
                case 'P': Repick(); break;
                default: return false;
            }
            return true;
        }

        // ───────────── 鼠标 ─────────────

        /// 点在哪个控件上；blocked = 教程挡住了，点了没反应
        Control HitAt(float x, float y, out int part, out bool blocked)
        {
            part = -1; blocked = false;
            if (tutorial != null)
            {
                if (tutorial.OnCard(x, y)) { foreach (var c in tutorial.Controls) if ((part = c.Hit(x, y)) >= 0) return c; blocked = true; return null; }
                if (!tutorial.Passes(x, y)) { blocked = true; return null; }
            }
            if (!shownControls) return null;
            foreach (var c in row) if (c != info && (part = c.Hit(x, y)) >= 0) return c;
            if (playback != null && (part = pause.Hit(x, y)) >= 0) return pause;
            return null;
        }
        bool OnSlider(float x, float y) => playback != null && shownControls && tutorial == null && slider.Contains(x, y);

        public void MouseMove(float x, float y)
        {
            if (x != mx || y != my) { idle = Now(); if (!shownControls) ShowControls(true); }
            if (scrubbing) Scrub(x);
            else if (orbiting)
            {
                var o = engine.Options;
                o.Orbit.Yaw += (x - lastX) / scale * 0.006f; o.Orbit.Pitch = Util.Clamp(o.Orbit.Pitch + (y - lastY) / scale * 0.006f, -0.6f, 1.4f);
                engine.Options = o; engine.Redraw();
            }
            mx = x; my = y; lastX = x; lastY = y;
            Hover();
            Refresh();
        }
        void Hover()
        {
            int part = -1; bool blocked; Control c = mx < 0 ? null : HitAt(mx, my, out part, out blocked);
            if (c == null) part = -1;
            if (c == hover && part == hoverPart) return;
            hover = c; hoverPart = part; hoverSince = Now();
            if (c != null) Task.Delay(650).ContinueWith(_ => shell.Post(Refresh));       // 停 0.6 秒出提示
        }
        public void MouseDown(float x, float y)
        {
            mx = x; my = y; int part; bool blocked;
            var c = HitAt(x, y, out part, out blocked);
            if (c != null) { if (c.Enabled) { press = c; pressPart = part; } }
            else if (OnSlider(x, y)) { scrubbing = true; Scrub(x); }
            else if (!blocked && engine.Options.Mode == ViewMode.Cloud && picture.Contains(x, y) && !bar.Contains(x, y) && !(playback != null && seek.Contains(x, y))) { orbiting = true; lastX = x; lastY = y; }
            Refresh();
        }
        public void MouseUp(float x, float y)
        {
            var p = press; int pp = pressPart; press = null; pressPart = -1; scrubbing = orbiting = false;
            int part; bool blocked;
            if (p != null && HitAt(x, y, out part, out blocked) == p && part == pp && p.Enabled) { if (p.Segments != null) p.Pick(part); else p.Click(); }
            Hover(); Refresh();
        }
        public void MouseLeave() { mx = my = -1; Hover(); Refresh(); }
        /// 滚轮，向前一格 = 1。三维视图里拉近拉远
        public void Wheel(float notches)
        {
            if (engine.Options.Mode != ViewMode.Cloud || tutorial != null) return;
            var o = engine.Options; o.Orbit.Distance = Util.Clamp(o.Orbit.Distance * Util.Exp(-notches * 0.12f), 0.8f, 9); engine.Options = o; engine.Redraw();
        }
        /// 鼠标现在是不是停在能点的东西上（外壳据此换手形指针）
        public bool OverButton => hover != null && hover.Enabled || OnSlider(mx, my);
        void Scrub(float x)
        {
            if (playback == null) return;
            position = Util.Clamp((x - slider.X) / Math.Max(1, slider.W), 0, 1) * Math.Max(0.1, playback.Duration);
            playback.Seek(position);
        }

        // ───────────── 画面 ─────────────

        /// 有新画面了。处理线程上回调；外壳应当 Post 到界面线程再调用 TakePicture
        public Action PictureReady;
        /// 取走最新的一张画面，用完必须 Release；没有新的就返回 null。任何线程都可以调用
        public ColorImage TakePicture()
        {
            lock (pictures)
            {
                var p = latest; latest = null;
                if (p != null) { if (shown != null) shown.Release(); shown = p.Keep(); }       // 留一份给自检截图
                return p;
            }
        }
        /// 画面放在哪里（保持 16:9，周围是黑色）
        public Box PictureBox => picture;

        /// 画面区域的大小，单位是屏幕像素；scale = 屏幕缩放
        public void Resize(int width, int height, float scale)
        {
            this.width = Math.Max(1, width); this.height = Math.Max(1, height); this.scale = scale > 0 ? scale : 1;
            Hover(); Refresh();
        }

        /// 每 0.25 秒调用一次
        public void Tick()
        {
            double now = Now();
            // 全屏时鼠标静止 2.5 秒后收起所有控件，只留作品画面
            bool over = bar.Contains(mx, my) || playback != null && seek.Contains(mx, my);
            if (shell.FullScreen && now - idle > 2.5 && !over && tutorial == null && press == null) ShowControls(false);
            else if (!shell.FullScreen) ShowControls(true);
            if (engine.IsRecording && !saving)
            {
                var r = engine.RecordStatus;
                if (r.HasValue && r.Value.Error != null) stopReason = "数据写不进磁盘"; else if (Free < 3L << 30) stopReason = "磁盘快满了";
                if (stopReason != null) ToggleRecord();
            }
            if (playback != null && playback.IsPaused) engine.Osc.Hold(); else engine.Osc.Rest();      // 画面断了就告诉接收端没有人；暂停回放时保持姿势
            if (sending && now - lookedUp > 5) { lookedUp = now; engine.Osc.LookUp(); }
            Refresh();
        }
        void ShowControls(bool on)
        {
            if (shownControls == on) return;
            shownControls = on; shell.CursorHidden = !on;
            if (!on) { hover = null; hoverPart = -1; }
        }
        void Toast(string s, double seconds) { toast = s; toastUntil = Now() + seconds; Refresh(); }
        static string Hms(double s) { int t = (int)Math.Min(int.MaxValue, Math.Max(0, s)); return t >= 3600 ? string.Format("{0}:{1:00}:{2:00}", t / 3600, t / 60 % 60, t % 60) : string.Format("{0}:{1:00}", t / 60, t % 60); }
        static string Size(long b) => b > 1L << 30 ? (b / 1073741824.0).ToString("0.0", CultureInfo.InvariantCulture) + " GB" : (b >> 20) + " MB";

        // ───────────── 界面层 ─────────────

        /// 界面层需要重画时回调（界面线程）
        public Action LayerChanged;

        /// 按现在的状态更新按钮、文字和位置；样子变了就通知外壳重画
        void Refresh()
        {
            if (width == 0) return;
            var o = engine.Options; var s = engine.Stats; bool rec = engine.IsRecording, fullScreen = shell.FullScreen;
            paint.Scale = scale;
            // 按钮
            ratio.Selected = (int)o.Ratio; view.Selected = (int)o.Mode;
            swap.Enabled = o.Ratio != Ratio.OneToOne; swap.Text = o.Ratio == Ratio.OneToTwo ? "换舞者" : "上下互换";
            swap.Tip = o.Ratio == Ratio.OneToTwo ? "换另一位舞者来控制两个 avatar（按 S）" : o.Ratio == Ratio.OneToOne ? "1:1 里没有中间的火柴人，不用互换" : "换另一个人出上半身（按 S）";
            sticks.On = o.Skeleton; flip.On = o.Flip; live.Visible = kinect == null;
            full.Icon = fullScreen ? Icon.Unfull : Icon.Full; full.Tip = fullScreen ? "退出全屏（按 Esc）" : "全屏（按 F11 或 F），按 Esc 退出";
            if (playback != null) { pause.Icon = playback.IsPaused ? Icon.Play : Icon.Pause; position = Math.Min(position, Math.Max(0.1, playback.Duration)); }
            record.Enabled = !saving && !quitting; record.Text = saving ? "正在保存…" : rec ? "停止" : "录制"; record.Icon = rec ? Icon.Stop : Icon.Record;
            record.Fill = rec ? Ink.Rgb(0.80f, 0.16f, 0.14f, 0.55f) : 0; record.Tip = "开始 / 停止录制（按 R）";
            var r = engine.RecordStatus;
            if (r.HasValue)
            {
                var st = r.Value; string t = Hms(st.Seconds) + " · " + Size(st.Bytes);
                if (st.Seconds > 5 && Free != long.MaxValue && st.Bytes > 0 && width / scale >= 1400) t += " · 还能录 " + Hms((Free - (3L << 30)) / (st.Bytes / st.Seconds));
                if (st.Dropped > 0) t += " · 丢 " + st.Dropped + " 帧";
                if (st.VideoError != null) t += " · 画面视频已中断";
                info.Text = t; info.Visible = true;
                info.Wide = (float)Math.Ceiling(paint.Width(Regex.Replace(t, "[0-9]", "0"), 13, false) / scale) + 8;      // 数字变了宽度不变，按钮不会跟着跳
            }
            else info.Visible = false;

            // 状态
            string note = null, name = engine.Source == null ? "" : engine.Source.Title ?? ""; dot = Ink.Green;
            switch (status.State)
            {
                case SourceState.Running:
                    statusText = name + " · " + Math.Round(s.Fps) + " 帧/秒 · " + s.People + " 人";
                    if (s.People < 2 && o.Ratio == Ratio.TwoToThree && (o.Mode == ViewMode.Trio || o.Mode == ViewMode.Overview || o.Mode == ViewMode.Cloud)) statusText += "（两个人都入镜才会出现中间的火柴人）";
                    string trouble = engine.Osc.Trouble; OscTarget? to = engine.Osc.Current;
                    if (trouble != null) statusText += " · 骨架没发出去：" + trouble;
                    else if (to.HasValue) statusText += " · 骨架发往 " + (to.Value.Host == "127.0.0.1" ? "本机" : to.Value.Host) + " 端口 " + to.Value.Port;
                    if (playback != null && playback.IsPaused) statusText = name + " · 已暂停";
                    break;
                case SourceState.Connecting: statusText = status.Text; dot = Ink.Yellow; note = status.Text; break;
                case SourceState.Waiting: statusText = "等待 Kinect"; dot = Ink.Amber; note = status.Text; break;
                case SourceState.Failed: statusText = "出错"; dot = Ink.Red; note = status.Text; break;
                default: statusText = "播放完毕"; break;
            }
            if (rec) { dot = Ink.Red; statusText = "正在录制 · " + statusText; }
            string t2 = "Kinect 动捕 — " + statusText;
            if (t2 != title) shell.Title = title = t2;                // 窗口模式把状态放进标题栏；全屏时才显示浮动的状态条
            string message = Now() < toastUntil ? toast : string.IsNullOrEmpty(note) ? null : note;
            messageLines = message == null ? new List<string>() : paint.Wrap(message, 17, true, paint.U(560));
            timeText = playback == null ? "" : Hms(position) + " / " + Hms(Math.Max(0.1, playback.Duration));

            Layout(fullScreen);
            tip = null;
            if (hover != null && press == null && Now() - hoverSince >= 0.6) tip = hover.TipFor(hoverPart);
            if (tip != null)
            {
                Box at = hover.Segments != null && hoverPart >= 0 ? hover.Parts[hoverPart] : hover.Box;
                var t = paint.Label(tip, 13, false); float w = t.W + paint.U(18), h = t.H + paint.U(10);
                float x = Util.Clamp(at.MidX - w / 2, paint.U(6), width - paint.U(6) - w), y = at.Y - paint.U(8) - h;
                if (y < 0) y = at.Bottom + paint.U(8);
                tipBox = Painter.Snap(new Box(x, y, w, h));
            }

            var k = new StringBuilder();
            k.Append(width).Append('x').Append(height).Append('@').Append(scale).Append(fullScreen).Append(shownControls).Append('|').Append(compact);
            foreach (var c in row) k.Append('|').Append(c.Visible).Append(c.Enabled).Append(c.On).Append(c.Selected).Append(c.Text).Append(c.Icon).Append(c.Fill).Append(c.Box.X);
            k.Append('|').Append(hover == null ? "" : hover.Name).Append(hoverPart).Append(press == null ? "" : press.Name).Append(pressPart).Append('|').Append(tip);
            k.Append('|').Append(fullScreen ? statusText : "").Append(dot).Append('|').Append(message);
            if (playback != null) k.Append('|').Append(pause.Icon).Append(timeText).Append((int)Knob());
            if (tutorial != null) { k.Append("|教程").Append(tutorial.Index).Append(tutorial.Ring.HasValue ? tutorial.Ring.Value.X : -1); foreach (var c in tutorial.Controls) k.Append(c.Text).Append(c.Visible); }
            string now = k.ToString();
            if (now != look) { look = now; var tell = LayerChanged; if (tell != null) tell(); }
        }

        float Knob() => slider.X + slider.W * (float)(playback == null ? 0 : Util.Clamp((float)(position / Math.Max(0.1, playback.Duration)), 0, 1));

        /// 窗口模式下控制条单独占 58 单位高的一行，不压住画面；全屏时画面铺满，控制条浮在上面、自动隐藏。
        void Layout(bool fullScreen)
        {
            var p = paint; float strip = fullScreen ? 0 : p.U(58);
            // 控制条：放不下时把“骨骼”“回到实时”改成只有图标
            for (int pass = 0; pass < 2; pass++)
            {
                compact = pass == 1;
                sticks.Text = compact ? "" : "骨骼"; live.Text = compact ? "" : "回到实时";
                float total = 0; Control before = null;
                foreach (var c in row) if (c.Visible) { if (before != null) total += Gap(before); total += c.Measure(p); before = c; }
                float x = (float)Math.Round((width - total) / 2), barH = p.U(44), y = height - p.U(7) - barH;
                bar = Painter.Snap(new Box(x - p.U(12), y, total + p.U(24), barH));
                if (bar.W > width - p.U(8) && pass == 0) continue;
                before = null;
                foreach (var c in row)
                {
                    if (!c.Visible) continue;
                    if (before != null) x += Gap(before);
                    c.Place(p, x, y + (barH - c.Height(p)) / 2); x += c.Box.W; before = c;
                }
                break;
            }
            // 回放进度条，在控制条上方
            if (playback != null)
            {
                var t = p.Label(timeText.Length > 0 ? timeText : "0:00", 13, false);
                float w = Math.Min(p.U(520), width - p.U(140) - t.W), total = p.U(28) + p.U(10) + w + p.U(10) + t.W, x = (float)Math.Round((width - total) / 2);
                seek = Painter.Snap(new Box(x - p.U(12), bar.Y - p.U(14) - p.U(44), total + p.U(24), p.U(44)));
                pause.Wide = 28; pause.Place(p, x, seek.MidY - pause.Height(p) / 2);
                slider = Painter.Snap(new Box(pause.Box.Right + p.U(10), seek.Y + p.U(8), w, p.U(28)));
            }
            // 全屏时上方的状态条
            var st = p.Label(statusText, 13, false);
            float sw = p.U(11) + p.U(8) + p.U(7) + st.W + p.U(12), sh = Math.Max(st.H, p.U(8)) + p.U(12);
            statusPlate = Painter.Snap(new Box((width - sw) / 2, p.U(14), sw, sh));
            // 画面中间的提示
            if (messageLines.Count > 0)
            {
                float mw = 0, lh = p.LineHeight(17, true) + p.U(3);
                foreach (string l in messageLines) mw = Math.Max(mw, p.Width(l, 17, true));
                float mh = messageLines.Count * lh - p.U(3);
                messagePlate = Painter.Snap(new Box((width - mw) / 2 - p.U(24), (height - mh) / 2 - p.U(16), mw + p.U(48), mh + p.U(32)));
            }
            // 教程卡片和画面
            if (tutorial != null) tutorial.Place(p, width, height, strip, Locate);
            float low = tutorial != null ? tutorial.Reach : strip, aw = width, ah = Math.Max(1, height - low);
            float pw = Math.Min(aw, ah * 16 / 9), ph = pw * 9 / 16;
            picture = Painter.Snap(new Box((aw - pw) / 2, (ah - ph) / 2, pw, ph));
        }
        float Gap(Control c) => paint.U(c == info || c == view || c == swap || c == flip ? 16 : 8);
        Box? Locate(string name) { foreach (var c in row) if (c.Name == name && c.Visible) return c.Box; return null; }

        /// 重画并返回界面层，大小同 Resize。返回的对象反复使用
        public Layer DrawLayer()
        {
            if (layer.W != width || layer.H != height) { layer.W = width; layer.H = height; layer.Pixels = new byte[width * height * 4]; }
            var p = paint; p.Scale = scale; p.Begin(layer);
            int H(Control c) => c == hover ? hoverPart : -1; int P(Control c) => c == press ? pressPart : -1;
            if (shownControls)
            {
                Plate(bar);
                foreach (var c in row)
                {
                    if (c != info) { c.Draw(p, H(c), P(c)); continue; }
                    if (c.Visible) { var t = p.Label(c.Text, 13, false); p.Write(t, c.Box.X, c.Box.MidY - t.H / 2f, Ink.White(0.62f)); }
                }
                if (playback != null)
                {
                    Plate(seek); pause.Draw(p, H(pause), P(pause));
                    float k = Knob(), cy = slider.MidY, th = Math.Max(2, (float)Math.Round(p.U(4)));
                    p.Fill(new Box(slider.X, cy - th / 2, slider.W, th), th / 2, Ink.White(0.22f));
                    p.Fill(new Box(slider.X, cy - th / 2, k - slider.X, th), th / 2, Ink.Accent);
                    p.Circle(k, cy, p.U(scrubbing || OnSlider(mx, my) ? 8 : 7), Ink.White(0.95f));
                    var t = p.Label(timeText, 13, false); p.Write(t, slider.Right + p.U(10), seek.MidY - t.H / 2f, Ink.White(0.82f));
                }
                if (shell.FullScreen)
                {
                    Plate(statusPlate);
                    p.Circle(statusPlate.X + p.U(15), statusPlate.MidY, p.U(4), dot);
                    var t = p.Label(statusText, 13, false); p.Write(t, statusPlate.X + p.U(26), statusPlate.MidY - t.H / 2f, Ink.White(0.9f));
                }
            }
            if (messageLines.Count > 0)
            {
                Plate(messagePlate);
                float lh = p.LineHeight(17, true) + p.U(3), y = messagePlate.Y + p.U(16);
                foreach (string l in messageLines) { var t = p.Label(l, 17, true); p.Write(t, messagePlate.MidX - t.W / 2f, y, Ink.White(1)); y += lh; }
            }
            if (tutorial != null) tutorial.Draw(p, H, P);
            if (tip != null)
            {
                p.Fill(tipBox, p.U(6), Ink.Rgb(0.17f, 0.17f, 0.185f, 0.97f)); p.Border(tipBox, p.U(6), Math.Max(1, p.U(1)), Ink.White(0.16f));
                p.Center(tip, 13, false, tipBox, Ink.White(0.95f));
            }
            return layer;
        }
        void Plate(Box b) { paint.Fill(b, paint.U(12), Ink.Plate); paint.Border(b, paint.U(12), Math.Max(1, paint.U(1)), Ink.White(0.09f)); }

        // ───────────── 菜单 ─────────────

        /// 菜单结构固定不变
        public IList<MenuGroup> Menu => menu;

        void BuildMenu()
        {
            MenuGroup group = null;
            void G(string t) { group = new MenuGroup { Title = t }; menu.Add(group); }
            void E(Func<string> text, string key, Action run, Func<bool> check = null, Func<bool> enabled = null) =>
                group.Entries.Add(new MenuEntry { Text = text, Shortcut = key, Run = () => { run(); Refresh(); }, Checked = check, Enabled = enabled });
            void A(string text, string key, Action run, Func<bool> check = null, Func<bool> enabled = null) => E(() => text, key, run, check, enabled);
            void Line() => group.Entries.Add(new MenuEntry());

            G("文件");
            E(() => engine.IsRecording ? "停止录制" : "开始录制", "Ctrl+R", ToggleRecord, null, () => !saving && !quitting && tutorial == null);
            A("打开录制…", "Ctrl+O", OpenPanel); A("打开录制所在的文件夹", "", RevealRecordings); Line();
            A("录制全部数据（可回放）", "", () => SetScope(RecordScope.Everything), () => scope == RecordScope.Everything, () => !engine.IsRecording);
            A("只录骨骼和画面（省空间）", "", () => SetScope(RecordScope.Skeleton), () => scope == RecordScope.Skeleton, () => !engine.IsRecording); Line();
            A("Kinect 实时画面", "Ctrl+L", StartKinect, () => kinect != null); A("演示模式（没有 Kinect 也能试）", "", StartDemo, () => engine.Source is DemoSource); Line();
            A("退出", "Alt+F4", Quit);
            G("视图");
            for (int i = 0; i < ViewModes.Count; i++) { var m = (ViewMode)i; A(m.Title(), i.ToString(), () => Change((ref RenderOptions o) => o.Mode = m), () => engine.Options.Mode == m); }
            Line(); A("叠加骨骼", "B", ToggleSticks, () => engine.Options.Skeleton); A("左右镜像", "M", ToggleFlip, () => engine.Options.Flip); A("全屏", "F11", ToggleFullScreen, () => shell.FullScreen);
            G("人物");
            for (int i = 0; i < 3; i++) { var q = (Ratio)i; A(q.Title() + "　" + q.Hint(), "QWE"[i].ToString(), () => SetRatio(q), () => engine.Options.Ratio == q); }
            Line(); E(() => engine.Options.Ratio == Ratio.OneToTwo ? "换另一位舞者控制" : "上下半身互换", "S", SwapHalves, null, () => engine.Options.Ratio != Ratio.OneToOne);
            A("重新选人", "P", Repick);
            G("TouchDesigner");
            A("实时发送骨架（OSC）", "Ctrl+T", ToggleOsc, () => sending); A("接收地址和端口…", "", EditTarget); Line();
            A("复制搭建命令（在 TouchDesigner 里搭好三个火柴人）", "", CopyBuildLine);
            G("帮助");
            A("使用教程", "F1", StartTutorial, null, () => tutorial == null && !engine.IsRecording && !saving);
            A("Kinect 驱动在哪里下载", "", () => Browse("https://www.microsoft.com/en-us/download/details.aspx?id=44561"));
            A("打开自检结果文件夹", "", () => Reveal(shell.Logs));
        }
    }
}
