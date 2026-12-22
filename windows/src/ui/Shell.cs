using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace KinectMoCap
{
    /// 主窗口：上面是菜单，下面是黑色画面区。画面区里两张图：摄像画面（AppCore 给的位置，平滑缩放）和界面层（按屏幕像素一比一）
    sealed partial class MainWindow : Window, IShell
    {
        readonly AppCore core;
        readonly Menu menu = new Menu { IsMainMenu = false };      // 不响应 Alt 和 F10：跳舞时碰到 Alt，后面的按键不会被菜单吃掉
        readonly Canvas area = new Canvas { Background = Brushes.Black, ClipToBounds = true, Focusable = true };
        readonly Image picture = new Image { Stretch = Stretch.Fill, IsHitTestVisible = false }, layer = new Image { Stretch = Stretch.Fill, IsHitTestVisible = false };
        readonly WriteableBitmap pictureBits = new WriteableBitmap(K2.ColorW, K2.ColorH, 96, 96, PixelFormats.Bgr32, null);
        readonly DispatcherTimer timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(250) };
        readonly IJpeg jpeg = new WpfJpeg();
        WriteableBitmap layerBits;
        int picturePending, pictures;                              // pictures：一共换过几张画面，自检用
        bool layerPending, started, mayClose, closed, full, cursorHidden, down, asking;
        float scale = 1, lastX, lastY;
        int areaW, areaH;
        // 进入全屏之前的样子，退出时原样恢复
        WindowState oldState; WindowStyle oldStyle; ResizeMode oldResize; System.Windows.Rect oldBounds;

        public MainWindow(string[] args)
        {
            Title = App.Name; Background = Brushes.Black; UseLayoutRounding = true; AllowDrop = true;
            FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI");
            // 最小 1280x778，但不超过屏幕；屏幕小就直接最大化
            System.Windows.Rect work = SystemParameters.WorkArea;
            MinWidth = Math.Min(1280, work.Width); MinHeight = Math.Min(778, work.Height);
            Width = Math.Min(1440, work.Width); Height = Math.Min(868, work.Height);
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            if (work.Width < 1440 || work.Height < 868) WindowState = WindowState.Maximized;
            // 中文输入法开着时，字母键会变成 ImeProcessed；这个窗口不需要打字，直接关掉输入法
            InputMethod.SetIsInputMethodEnabled(this, false);

            System.Windows.Media.RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.Linear);
            System.Windows.Media.RenderOptions.SetBitmapScalingMode(layer, BitmapScalingMode.NearestNeighbor);
            picture.Source = pictureBits;
            area.Children.Add(picture); area.Children.Add(layer);
            var root = new DockPanel();
            DockPanel.SetDock(menu, Dock.Top); root.Children.Add(menu); root.Children.Add(area);
            Content = root;

            TextPainter.Ui = Dispatcher;
            core = new AppCore(this, args);
            BuildMenu();
            core.PictureReady = () => { if (Interlocked.Exchange(ref picturePending, 1) == 0) Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(ShowPicture)); };
            core.LayerChanged = () => { if (!layerPending) { layerPending = true; Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(ShowLayer)); } };

            area.SizeChanged += (s, e) => Measure();
            area.MouseMove += (s, e) => { Px(e); core.MouseMove(lastX, lastY); Pointer(); };
            area.MouseLeftButtonDown += (s, e) =>
            {
                area.Focus(); down = true; area.CaptureMouse();
                Px(e); core.MouseDown(lastX, lastY); Pointer(); e.Handled = true;
            };
            area.MouseLeftButtonUp += (s, e) =>
            {
                if (!down) return;
                down = false; Px(e); area.ReleaseMouseCapture(); core.MouseUp(lastX, lastY); Pointer(); e.Handled = true;
            };
            // 按着的时候被别的窗口抢走鼠标（比如切换程序）：算松开，但不算点了按钮
            area.LostMouseCapture += (s, e) => { if (down) { down = false; core.MouseUp(-1, -1); } };
            area.MouseLeave += (s, e) => { if (!down) core.MouseLeave(); };
            area.MouseWheel += (s, e) => { core.Wheel(e.Delta / 120f); e.Handled = true; };
            PreviewKeyDown += OnKey;
            PreviewKeyUp += (s, e) => { if (IsAltOrF10(e)) e.Handled = true; };
            DragOver += (s, e) => { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
            Drop += (s, e) =>
            {
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files != null && files.Length > 0) core.Drop(files[0]);
            };
            timer.Tick += (s, e) => { core.Tick(); Pointer(); };
            ContentRendered += (s, e) =>
            {
                if (started) return;
                started = true;
                Awake(true);
                Measure(); core.Start(); timer.Start(); area.Focus();
            };
            Closing += OnClosing;
            Closed += (s, e) => { closed = true; timer.Stop(); Awake(false); };
        }

        // ───────────── 画面 ─────────────

        void ShowPicture()
        {
            Interlocked.Exchange(ref picturePending, 0);
            if (closed) return;
            ColorImage c = core.TakePicture();
            if (c == null) return;
            try { pictureBits.WritePixels(new Int32Rect(0, 0, K2.ColorW, K2.ColorH), c.Pixels, K2.ColorW * 4, 0); }
            finally { c.Release(); }
            pictures++; Place();
        }

        void ShowLayer()
        {
            layerPending = false;
            if (closed || areaW == 0) return;
            Layer l = core.DrawLayer();
            if (l == null || l.W <= 0 || l.H <= 0 || l.Pixels == null || l.Pixels.Length < l.W * l.H * 4) return;
            if (layerBits == null || layerBits.PixelWidth != l.W || layerBits.PixelHeight != l.H)
            {
                layerBits = new WriteableBitmap(l.W, l.H, 96, 96, PixelFormats.Pbgra32, null);
                layer.Source = layerBits;
            }
            layerBits.WritePixels(new Int32Rect(0, 0, l.W, l.H), l.Pixels, l.W * 4, 0);
            layer.Width = l.W / scale; layer.Height = l.H / scale;
            Place();
        }

        /// 摄像画面放到 AppCore 说的位置（屏幕像素换成 WPF 的单位）
        void Place()
        {
            Box b = core.PictureBox;
            if (b.W <= 0 || b.H <= 0) { picture.Visibility = Visibility.Hidden; return; }
            picture.Visibility = Visibility.Visible;
            Canvas.SetLeft(picture, b.X / scale); Canvas.SetTop(picture, b.Y / scale);
            picture.Width = b.W / scale; picture.Height = b.H / scale;
        }

        /// 画面区的大小，单位是屏幕像素
        void Measure() => Measure(VisualTreeHelper.GetDpi(area));
        void Measure(DpiScale d)
        {
            float s = (float)d.DpiScaleX;
            int w = (int)Math.Round(area.ActualWidth * d.DpiScaleX), h = (int)Math.Round(area.ActualHeight * d.DpiScaleY);
            if (w < 1 || h < 1 || (w == areaW && h == areaH && s == scale)) return;
            areaW = w; areaH = h; scale = s;
            core.Resize(w, h, s);
            ShowLayer(); Place();
        }

        /// 窗口拖到了缩放比例不同的屏幕上。里面的控件可能晚一步才知道新比例，所以先用给的比例量，排好版以后再量一次
        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi); Measure(newDpi);
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => { if (!closed) Measure(); }));
        }

        /// 鼠标位置换成屏幕像素，记在 lastX、lastY
        void Px(MouseEventArgs e)
        {
            System.Windows.Point p = e.GetPosition(area);
            lastX = (float)(p.X * scale); lastY = (float)(p.Y * scale);
        }

        void Pointer() { area.Cursor = cursorHidden ? Cursors.None : core.OverButton ? Cursors.Hand : null; }

        // ───────────── 菜单和按键 ─────────────

        void BuildMenu()
        {
            foreach (MenuGroup g in core.Menu)
            {
                var top = new MenuItem { Header = Plain(g.Title) };
                var items = new List<KeyValuePair<MenuItem, MenuEntry>>();
                foreach (MenuEntry m in g.Entries)
                {
                    if (m.Text == null) { top.Items.Add(new Separator()); continue; }
                    var item = new MenuItem { InputGestureText = m.Shortcut ?? "" };
                    MenuEntry entry = m;
                    item.Click += (s, e) => { if (entry.Run != null) entry.Run(); };
                    top.Items.Add(item); items.Add(new KeyValuePair<MenuItem, MenuEntry>(item, m));
                }
                // 每次打开时重新读文字、勾选和能不能点
                top.SubmenuOpened += (s, e) =>
                {
                    foreach (var p in items)
                    {
                        p.Key.Header = Plain(p.Value.Text());
                        p.Key.IsChecked = p.Value.Checked != null && p.Value.Checked();
                        p.Key.IsEnabled = p.Value.Enabled == null || p.Value.Enabled();
                    }
                };
                menu.Items.Add(top);
            }
        }
        /// WPF 把下划线当作 Alt 快捷键的记号，这里要原样显示
        static string Plain(string s) => (s ?? "").Replace("_", "__");

        static bool IsAltOrF10(KeyEventArgs e) => e.Key == Key.System && (e.SystemKey == Key.LeftAlt || e.SystemKey == Key.RightAlt || e.SystemKey == Key.F10);

        void OnKey(object sender, KeyEventArgs e)
        {
            if (menu.IsKeyboardFocusWithin)
            {
                foreach (MenuItem m in menu.Items) if (m.IsSubmenuOpen) return;      // 菜单打开着：方向键和回车归菜单
                area.Focus();                                                // 菜单收起来了，只是标题还选着（按过 Esc）：按键照常用
                if (e.Key == Key.Escape) { e.Handled = true; return; }       // 再按一次 Esc 是退出菜单，不能拿去跳过教程
            }
            if (IsAltOrF10(e)) { e.Handled = true; return; }
            Key k = e.Key == Key.System ? e.SystemKey : e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key == Key.DeadCharProcessed ? e.DeadCharProcessedKey : e.Key;
            KeyPress p;
            if (!Map(k, out p)) { if (k == Key.Tab || k == Key.Up || k == Key.Down) e.Handled = true; return; }      // 这几个键会把焦点挪进菜单
            if (e.IsRepeat && p.Name != KeyName.Left && p.Name != KeyName.Right) { e.Handled = true; return; }   // 按住不放只对左右键有用
            ModifierKeys held = Keyboard.Modifiers;
            p.Ctrl = (held & ModifierKeys.Control) != 0; p.Shift = (held & ModifierKeys.Shift) != 0; p.Alt = (held & ModifierKeys.Alt) != 0;
            if (core.Key(p) || !p.Alt) e.Handled = true;                     // 没用上的左右键也不拿去挪焦点；Alt+空格 留给系统
        }

        static bool Map(Key k, out KeyPress p)
        {
            p = default(KeyPress);
            if (k >= Key.A && k <= Key.Z) p = new KeyPress((char)('A' + (k - Key.A)));
            else if (k >= Key.D0 && k <= Key.D9) p = new KeyPress((char)('0' + (k - Key.D0)));
            else if (k >= Key.NumPad0 && k <= Key.NumPad9) p = new KeyPress((char)('0' + (k - Key.NumPad0)));
            else
                switch (k)
                {
                    case Key.Left: p = new KeyPress(KeyName.Left); break;
                    case Key.Right: p = new KeyPress(KeyName.Right); break;
                    case Key.Space: p = new KeyPress(KeyName.Space); break;
                    case Key.Enter: p = new KeyPress(KeyName.Enter); break;
                    case Key.Escape: p = new KeyPress(KeyName.Escape); break;
                    case Key.F11: p = new KeyPress(KeyName.F11); break;
                    case Key.F1: p = new KeyPress(KeyName.F1); break;
                    default: return false;
                }
            return true;
        }

        // ───────────── 关窗口 ─────────────

        void OnClosing(object sender, CancelEventArgs e)
        {
            if (mayClose) return;
            bool now;
            try { now = core.Closing(); }
            catch (Exception x) { App.Report(x); now = true; }                // 收拾时出错也让用户关得掉
            if (now) mayClose = true; else e.Cancel = true;
        }

        /// Windows 要注销或关机。还有没存完的录制时返回 true：先拦住，存完自己关掉，Windows 会把这句话显示在关机画面上
        public bool HoldSession()
        {
            if (closed || !core.Unsaved) return false;
            ShutdownBlockReasonCreate(new WindowInteropHelper(this).Handle, "正在保存录制，存完会自己关掉，请稍等");
            Dispatcher.BeginInvoke(new Action(() => { if (!closed) Close(); }));
            return true;
        }
        public System.Threading.Tasks.Task Finishing => core.Finishing;
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool ShutdownBlockReasonCreate(IntPtr window, string reason);

        void IShell.Close()
        {
            mayClose = true;
            Dispatcher.BeginInvoke(new Action(() => { if (!closed) Close(); }));   // 不能在 Closing 事件里直接关
        }

        // ───────────── IShell ─────────────

        public IJpeg Jpeg => jpeg;
        public IVideo OpenVideo(string path) => new MfVideo(path);
        public ISource OpenKinect() => KinectDriver.Open();
        public LabelImage Text(string text, float size, bool bold) => TextPainter.Draw(text, size, bold);
        public string Load(string key) => SettingsFile.Load(key);
        public void Save(string key, string value) => SettingsFile.Save(key, value);

        public string PickFolder(string start)
        {
            try { return FolderDialog.Pick(new WindowInteropHelper(this).Handle, start); }
            catch (Exception e) { App.Log(e); }
            return OldPicker(start);
        }

        public const string Prompt = "选择一个录制文件夹（名字是日期和时间，例如 2026-01-01_20-00-00）";
        /// 系统的新式对话框不能用时，退回 Windows 窗体的老式文件夹选择
        [MethodImpl(MethodImplOptions.NoInlining)]
        static string OldPicker(string start)
        {
            using (var d = new System.Windows.Forms.FolderBrowserDialog { Description = Prompt, ShowNewFolderButton = true })
            {
                if (!string.IsNullOrEmpty(start) && Directory.Exists(start)) d.SelectedPath = start;
                return d.ShowDialog() == System.Windows.Forms.DialogResult.OK ? d.SelectedPath : null;
            }
        }

        public void Reveal(string folder)
        {
            try
            {
                string f = folder.Length > 3 ? folder.TrimEnd('\\') : folder;          // 引号前的反斜杠会把引号吃掉
                string args = File.Exists(f) ? "/select,\"" + f + "\"" : "\"" + f + "\"";
                using (Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true })) { }
            }
            catch (Exception e) { App.Log(e); Alert(App.Name, "打不开这个文件夹：\n" + folder); }
        }

        public void Browse(string url)
        {
            try { using (Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })) { } }
            catch (Exception e) { App.Log(e); Alert(App.Name, "打不开浏览器。请自己在浏览器里打开这个网址：\n" + url); }
        }

        public void SavePng(string path, byte[] bgra, int w, int h)
        {
            BitmapSource src = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, bgra, w * 4);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0)));   // PNG 要直通 alpha
            using (var f = new FileStream(path, FileMode.Create, FileAccess.Write)) enc.Save(f);
        }

        /// 别的程序正占着剪贴板时会出错，稍等再试
        public bool Copy(string text)
        {
            for (int i = 0; i < 3; i++)
            {
                try { Clipboard.SetText(text ?? ""); return true; }
                catch (Exception) { Thread.Sleep(80); }
            }
            return false;
        }

        public void Alert(string title, string text, Action then = null)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (closed) return;
                if (IsVisible) MessageBox.Show(this, text, title, MessageBoxButton.OK, MessageBoxImage.None);
                else MessageBox.Show(text, title, MessageBoxButton.OK, MessageBoxImage.None);
                if (then != null) then();
            }));
        }

        public void AskTarget(OscTarget now, Action<string, string> done)
        {
            if (asking) return;
            asking = true;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    string[] r = closed ? null : TargetDialog.Ask(IsVisible ? this : null, now.Host ?? "", now.Port);
                    if (r != null) done(r[0], r[1]);
                }
                finally { asking = false; }
            }));
        }

        public bool FullScreen
        {
            get { return full; }
            set
            {
                if (value == full) return;
                full = value;
                if (value)
                {
                    oldState = WindowState; oldStyle = WindowStyle; oldResize = ResizeMode;
                    oldBounds = WindowState == WindowState.Normal ? new System.Windows.Rect(Left, Top, Width, Height) : RestoreBounds;
                    menu.Visibility = Visibility.Collapsed;
                    // 顺序要紧：先还原，再去掉边框、禁止改大小，最后最大化，才会盖住任务栏
                    if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
                    WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize; WindowState = WindowState.Maximized;
                }
                else
                {
                    WindowState = WindowState.Normal;
                    WindowStyle = oldStyle; ResizeMode = oldResize;
                    if (!oldBounds.IsEmpty) { Left = oldBounds.Left; Top = oldBounds.Top; Width = oldBounds.Width; Height = oldBounds.Height; }
                    if (oldState == WindowState.Maximized) WindowState = WindowState.Maximized;
                    menu.Visibility = Visibility.Visible;
                }
                Activate(); area.Focus();
            }
        }

        public bool CursorHidden { set { cursorHidden = value; Pointer(); } }
        public void Post(Action job) => Dispatcher.BeginInvoke(DispatcherPriority.Normal, job);

        public string Home => App.Home;
        public string Videos
        {
            get
            {
                foreach (var f in new[] { Environment.SpecialFolder.MyVideos, Environment.SpecialFolder.MyDocuments })
                {
                    string p = Environment.GetFolderPath(f);
                    if (!string.IsNullOrEmpty(p)) return p;
                }
                return App.Home;
            }
        }
        public string Logs => App.Logs;

        public long FreeBytes(string folder)
        {
            try
            {
                string d = Path.GetFullPath(folder);
                while (d != null && !Directory.Exists(d)) d = Path.GetDirectoryName(d);
                ulong free, total, all;
                // 网络路径必须以反斜杠结尾
                if (d != null && GetDiskFreeSpaceEx(d.TrimEnd('\\') + "\\", out free, out total, out all)) return free > long.MaxValue ? long.MaxValue : (long)free;
            }
            catch (Exception) { }
            return long.MaxValue;
        }

        /// 运行时不让屏幕变暗、电脑睡眠
        static void Awake(bool on) => SetThreadExecutionState(on ? EsContinuous | EsSystemRequired | EsDisplayRequired : EsContinuous);
        const uint EsContinuous = 0x80000000, EsSystemRequired = 0x1, EsDisplayRequired = 0x2;
        [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool GetDiskFreeSpaceEx(string directory, out ulong freeForUser, out ulong total, out ulong totalFree);
    }

    /// 画文字。界面线程上直接画；别的线程交给一条专门画字的线程（WPF 的绘图对象要在有 Dispatcher 的单线程套间里用），等它画完。
    /// 不用 Dispatcher.Invoke 等：那样界面线程在等的时候会去处理别的事件，AppCore 可能被重入
    static class TextPainter
    {
        /// 界面线程的 Dispatcher，由主窗口设置
        public static Dispatcher Ui;
        static readonly object gate = new object();
        static Dispatcher painter;
        [ThreadStatic] static Typeface regular, bold;

        public static LabelImage Draw(string text, float size, bool heavy)
        {
            Dispatcher ui = Ui;
            if (ui != null && ui.CheckAccess()) return Paint(text, size, heavy);
            Dispatcher d = Painter();
            if (d.CheckAccess()) return Paint(text, size, heavy);
            LabelImage result = null; Exception error = null;
            using (var done = new ManualResetEventSlim())
            {
                d.BeginInvoke(new Action(() => { try { result = Paint(text, size, heavy); } catch (Exception e) { error = e; } finally { done.Set(); } }));
                done.Wait();
            }
            if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
            return result;
        }

        static Dispatcher Painter()
        {
            lock (gate)
            {
                if (painter == null)
                {
                    using (var ready = new ManualResetEventSlim())
                    {
                        var t = new Thread(() => { painter = Dispatcher.CurrentDispatcher; ready.Set(); Dispatcher.Run(); }) { IsBackground = true, Name = "text" };
                        t.SetApartmentState(ApartmentState.STA);
                        t.Start(); ready.Wait();
                    }
                }
                return painter;
            }
        }

        /// 白字，直通 alpha 的 BGRA，宽 = 字的前进宽度，高 = 行高，四周不留边
        static LabelImage Paint(string text, float size, bool heavy)
        {
            if (regular == null)
            {
                var family = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, SimHei, Segoe UI");
                regular = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
                bold = new Typeface(family, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
            }
            var ft = new FormattedText(text ?? "", CultureInfo.GetCultureInfo("zh-CN"), FlowDirection.LeftToRight, heavy ? bold : regular, Math.Max(1.0, size), Brushes.White, 1.0);
            int w = Math.Max(1, (int)Math.Ceiling(ft.WidthIncludingTrailingWhitespace)), h = Math.Max(1, (int)Math.Ceiling(ft.Height));
            var v = new DrawingVisual();
            using (DrawingContext dc = v.RenderOpen()) dc.DrawText(ft, new System.Windows.Point(0, 0));
            var rt = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rt.Render(v);
            var px = new byte[w * h * 4];
            rt.CopyPixels(px, w * 4, 0);
            for (int i = 0; i < px.Length; i += 4) px[i] = px[i + 1] = px[i + 2] = 255;      // 白字：预乘的 (a,a,a,a) 就是直通的 (255,255,255,a)
            return new LabelImage { W = w, H = h, Pixels = px };
        }
    }

    /// 填接收骨架的电脑和端口的小窗口
    static class TargetDialog
    {
        public static string[] Ask(Window owner, string host, int port)
        {
            var w = new Window
            {
                Title = "发送骨架到哪台电脑", SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
                FontFamily = new FontFamily("Microsoft YaHei UI, Microsoft YaHei, Segoe UI"), FontSize = 14,
                WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen, Owner = owner,
            };
            var h = new TextBox { Text = host, Width = 300, Margin = new Thickness(0, 4, 0, 14), Padding = new Thickness(3) };
            var p = new TextBox { Text = port > 0 ? port.ToString(CultureInfo.InvariantCulture) : "", Width = 120, Margin = new Thickness(0, 4, 0, 18), Padding = new Thickness(3), HorizontalAlignment = HorizontalAlignment.Left };
            InputMethod.SetIsInputMethodEnabled(h, false); InputMethod.SetIsInputMethodEnabled(p, false);      // 中文输入法会把“.”打成“。”
            var ok = new Button { Content = "确定", IsDefault = true, MinWidth = 84, Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(0, 0, 10, 0) };
            var cancel = new Button { Content = "取消", IsCancel = true, MinWidth = 84, Padding = new Thickness(8, 3, 8, 3) };
            ok.Click += (s, e) => w.DialogResult = true;
            var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            buttons.Children.Add(ok); buttons.Children.Add(cancel);
            var panel = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
            panel.Children.Add(new TextBlock { Text = "TouchDesigner 就在这台电脑上：填 127.0.0.1。\n在另一台电脑上：\n1. 在那台电脑上也打开“Kinect 动捕”（Windows 版、Mac 版都行），点菜单“TouchDesigner → 复制搭建命令”，\n    搭好三个火柴人，然后把那边的“Kinect 动捕”关掉。\n2. 两台电脑连同一个网络，在这里填那台电脑的地址，它会写在 TouchDesigner 的画面上。", Margin = new Thickness(0, 0, 0, 12), LineHeight = 22 });
            panel.Children.Add(new TextBlock { Text = "地址" });
            panel.Children.Add(h);
            panel.Children.Add(new TextBlock { Text = "端口（平时不用改；要和 TouchDesigner 里 OSC In 的端口一样）" });
            panel.Children.Add(p);
            panel.Children.Add(buttons);
            w.Content = panel;
            w.Loaded += (s, e) => { h.Focus(); h.SelectAll(); };
            return w.ShowDialog() == true ? new[] { h.Text.Trim(), p.Text.Trim() } : null;
        }
    }

    /// Windows 自带的选文件夹对话框（IFileOpenDialog），按 shobjidl.h 的顺序声明，只声明用到的前几个方法
    static class FolderDialog
    {
        const uint PickFolders = 0x20, ForceFileSystem = 0x40, NoChangeDir = 0x8, PathMustExist = 0x800, FileSysPath = 0x80058000;
        const int Cancelled = unchecked((int)0x800704C7);                  // HRESULT_FROM_WIN32(ERROR_CANCELLED)

        [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")] class FileOpenDialog { }

        [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IFileDialog
        {
            [PreserveSig] int Show(IntPtr owner);                                // IModalWindow
            void SetFileTypes(uint count, IntPtr specs);
            void SetFileTypeIndex(uint index);
            void GetFileTypeIndex(out uint index);
            void Advise(IntPtr events, out uint cookie);
            void Unadvise(uint cookie);
            void SetOptions(uint options);
            void GetOptions(out uint options);
            void SetDefaultFolder(IShellItem item);
            void SetFolder(IShellItem item);
            void GetFolder(out IShellItem item);
            void GetCurrentSelection(out IShellItem item);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
            void GetFileName(out IntPtr name);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
            void GetResult(out IShellItem item);
        }

        [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            void BindToHandler(IntPtr bindContext, [In] ref Guid handler, [In] ref Guid iid, out IntPtr result);
            void GetParent(out IShellItem parent);
            void GetDisplayName(uint form, out IntPtr name);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        static extern void SHCreateItemFromParsingName(string path, IntPtr bindContext, [In] ref Guid iid, out IShellItem item);

        /// 自检用：除了真的弹出来，每一步都做一遍。不能用时抛出异常
        public static void Check(string start) => Pick(IntPtr.Zero, start, false);

        /// 取消时返回 null；对话框不能用时抛出异常
        public static string Pick(IntPtr owner, string start, bool show = true)
        {
            var d = (IFileDialog)new FileOpenDialog();
            IShellItem from = null, result = null;
            try
            {
                uint o; d.GetOptions(out o);
                d.SetOptions(o | PickFolders | ForceFileSystem | NoChangeDir | PathMustExist);
                d.SetTitle(MainWindow.Prompt); d.SetOkButtonLabel("回放");
                if (!string.IsNullOrEmpty(start) && Directory.Exists(start))
                    try { Guid iid = typeof(IShellItem).GUID; SHCreateItemFromParsingName(start, IntPtr.Zero, ref iid, out from); d.SetFolder(from); }
                    catch (Exception) { if (!show) throw; }                  // 起始文件夹设不上没关系
                if (!show) return null;
                int hr = d.Show(owner);
                if (hr == Cancelled) return null;
                Marshal.ThrowExceptionForHR(hr);
                d.GetResult(out result);
                IntPtr name; result.GetDisplayName(FileSysPath, out name);
                try { return Marshal.PtrToStringUni(name); } finally { Marshal.FreeCoTaskMem(name); }
            }
            finally
            {
                if (result != null) Marshal.ReleaseComObject(result);
                if (from != null) Marshal.ReleaseComObject(from);
                Marshal.ReleaseComObject(d);
            }
        }
    }
}
