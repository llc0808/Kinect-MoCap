using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace KinectMoCap
{
    // 自检里只有真正的 Windows 电脑才查得到的部分：系统情况、图片和视频编码、屏幕上看到的是不是程序画的、
    // 真的键盘和鼠标、菜单、全屏。由 core/SelfTest.cs 在功能走完一遍以后调用，这时停在一段暂停的回放上，画面不动。
    sealed partial class MainWindow
    {
        static readonly CultureInfo inv = CultureInfo.InvariantCulture;
        static string F(double v, string f = "0.0") => v.ToString(f, inv);
        IntPtr Handle => new WindowInteropHelper(this).Handle;

        /// item：true 正常，false 不正常，null 只是说明
        async void IShell.SelfTest(Func<RenderOptions> options, Action<bool?, string> item, Action done)
        {
            async Task Part(string what, Func<Task> go) { try { await go(); } catch (Exception e) { App.Log(e); item(false, what + "时出错：" + e.Message); } }
            try
            {
                await Part("看系统情况", () => { foreach (string l in SystemFacts()) item(null, l); return Task.CompletedTask; });
                await Part("查图片编码", () => Task.Run(() => TestJpeg(item)));
                await Part("查视频编码", () => Task.Run(() => TestVideo(item)));
                await Part("查设置和对话框", () => { TestSystemParts(item); return Task.CompletedTask; });
                Topmost = true; Activate(); area.Focus();                    // 免得截到盖在上面的别的窗口
                await Task.Delay(600);
                await Part("看窗口", () => TestWindow(item));
                await Part("试键盘和鼠标", () => TestInput(options, item));
                await Part("试菜单", () => TestMenus(options, item));
                await Part("试全屏", () => TestFullScreen(item));
            }
            finally { Topmost = false; done(); }
        }

        // ───────────── 系统情况 ─────────────

        static string Reg(string key, string name) { try { return Convert.ToString(Registry.GetValue(@"HKEY_LOCAL_MACHINE\" + key, name, null), inv).Trim(); } catch (Exception) { return ""; } }

        IEnumerable<string> SystemFacts()
        {
            const string nt = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
            yield return "程序版本：" + typeof(App).Assembly.GetName().Version.ToString(3);
            int build; string name = Reg(nt, "ProductName"); if (int.TryParse(Reg(nt, "CurrentBuild"), out build) && build >= 22000) name = name.Replace("Windows 10", "Windows 11");      // Windows 11 在这里还写着 10
            yield return "系统：" + name + " " + Reg(nt, "DisplayVersion") + "（" + Reg(nt, "CurrentBuild") + "." + Reg(nt, "UBR") + "），.NET Framework " +
                Reg(@"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full", "Version") + "，处理器类型 " + Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE");
            var m = new MemoryStatus { Length = (uint)Marshal.SizeOf(typeof(MemoryStatus)) }; GlobalMemoryStatusEx(ref m);
            yield return "处理器：" + Reg(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString") + "，" + Environment.ProcessorCount + " 线程；内存 " + F(m.Total / 1073741824.0) + " GB，空闲 " + F(m.Free / 1073741824.0) + " GB";
            yield return "显示：" + (RenderCapability.Tier >> 16 == 2 ? "显卡加速" : "没有完整的显卡加速（等级 " + (RenderCapability.Tier >> 16) + "）") + "，" + GetSystemMetrics(80) + " 块屏幕，窗口所在的屏幕 " + Monitor() + "，缩放 " + F(scale * 100, "0") + "%，画面区 " + areaW + "x" + areaH;
            yield return "Kinect 驱动：" + DriverPlace();
            string td = Path.Combine(Environment.GetEnvironmentVariable("ProgramW6432") ?? @"C:\Program Files", @"Derivative\TouchDesigner\bin\TouchDesigner.exe");
            yield return "TouchDesigner：" + (File.Exists(td) ? "装了（" + FileVersionInfo.GetVersionInfo(td).ProductVersion + "）" : "没有在默认位置找到");
            long free = FreeBytes(App.Logs);
            yield return "硬盘：放自检结果的盘还剩 " + (free == long.MaxValue ? "（查不到）" : F(free / 1073741824.0) + " GB");
            var w = Stopwatch.StartNew(); for (int i = 0; i < 50; i++) Thread.Sleep(2);
            yield return "计时：Sleep(2) 实际 " + F(w.Elapsed.TotalMilliseconds / 50) + " 毫秒";
        }
        static string DriverPlace()
        {
            string sdk = Environment.GetEnvironmentVariable("KINECTSDK20_DIR");
            try { return DriverFile() + (string.IsNullOrEmpty(sdk) ? "（只有驱动，没有开发包）" : ""); }
            catch (Exception e) { return "没有装，或者装得不完整（" + e.GetType().Name + "）"; }
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        static string DriverFile() { var a = typeof(Microsoft.Kinect.KinectSensor).Assembly; return a.Location + " " + a.GetName().Version; }

        // ───────────── 图片和视频编码（后台线程，和录制时一样） ─────────────

        /// 有渐变、有色块、有一条会动的亮线的测试画面
        static void Pattern(ColorImage c, int n)
        {
            byte[] p = c.Pixels;
            for (int y = 0, o = 0; y < K2.ColorH; y++)
                for (int x = 0; x < K2.ColorW; x++, o += 4)
                {
                    bool block = y > 700 && y < 900; int k = x / 240;
                    p[o] = (byte)(block ? (k & 1) * 200 + 20 : x * 255 / K2.ColorW); p[o + 1] = (byte)(block ? (k >> 1 & 1) * 200 + 20 : y * 255 / K2.ColorH); p[o + 2] = (byte)(block ? (k >> 2 & 1) * 200 + 20 : 90);
                    if (Math.Abs(x - n * 16 % K2.ColorW) < 6) p[o] = p[o + 1] = p[o + 2] = 250;
                    p[o + 3] = 255;
                }
        }

        void TestJpeg(Action<bool?, string> item)
        {
            ColorImage a = ColorImage.Rent(), b = ColorImage.Rent();
            try
            {
                Pattern(a, 40); byte[] data = jpeg.Encode(a); const int rounds = 8;       // 第一次要加载系统组件，不算时间
                var w = Stopwatch.StartNew(); for (int i = 0; i < rounds; i++) data = jpeg.Encode(a); double en = w.Elapsed.TotalMilliseconds / rounds;
                bool ok = jpeg.Decode(data, b);
                w.Restart(); for (int i = 0; i < rounds; i++) ok &= jpeg.Decode(data, b); double de = w.Elapsed.TotalMilliseconds / rounds;
                double sum = 0; for (int i = 0; i < a.Pixels.Length; i += 4 * 7) for (int k = 0; k < 3; k++) sum += Math.Abs(a.Pixels[i + k] - b.Pixels[i + k]);
                double mean = sum / (a.Pixels.Length / (4 * 7)) / 3;
                bool broken = jpeg.Decode(new byte[] { 0xFF, 0xD8, 1, 2, 3 }, b);
                item(ok && mean < 3 && !broken, "图片编码：存一张 " + F(en) + " 毫秒，读一张 " + F(de) + " 毫秒，" + data.Length / 1024 + " KB，误差 " + F(mean, "0.00") + "/255" + (broken ? "，坏图片没有认出来" : ""));
            }
            finally { a.Release(); b.Release(); }
        }

        static int Find(byte[] d, string tag, int from = 0) { byte[] t = Encoding.ASCII.GetBytes(tag); for (int i = from; i + 40 <= d.Length; i++) if (d[i] == t[0] && d[i + 1] == t[1] && d[i + 2] == t[2] && d[i + 3] == t[3]) return i; return -1; }
        static uint Big(byte[] d, int at) => (uint)(d[at] << 24 | d[at + 1] << 16 | d[at + 2] << 8 | d[at + 3]);

        void TestVideo(Action<bool?, string> item)
        {
            string path = Path.Combine(App.Logs, "自检视频.mp4"); const int frames = 60; var w = new Stopwatch();
            IVideo v; try { v = OpenVideo(path); } catch (Exception e) { item(false, "画面视频：" + e.Message); return; }
            bool ok = true; ColorImage c = ColorImage.Rent();                // 第一张晚来 0.1 秒：视频还是要从 0 秒算起
            try { for (int i = 3; i < frames && ok; i++) { Pattern(c, i); w.Start(); ok = v.Add(c, i / 30.0); w.Stop(); } }
            finally { c.Release(); }
            string error = v.Close();
            if (!ok || error != null) { item(false, "画面视频：" + (error ?? "写不进去")); return; }
            byte[] d = File.ReadAllBytes(path); int at = Find(d, "mvhd"), width = 0, height = 0;
            for (int i = 0; width == 0 && (i = Find(d, "avc1", i)) >= 0; i += 4)
                if (Big(d, i + 16) == 0 && Big(d, i + 20) == 0) { width = d[i + 28] << 8 | d[i + 29]; height = d[i + 30] << 8 | d[i + 31]; }       // 文件头里也有 avc1 这几个字，后面跟着 0 的才是画面说明
            double seconds = at < 0 ? 0 : d[at + 4] == 0 ? Big(d, at + 20) / (double)Big(d, at + 16) : Big(d, at + 32) / (double)Big(d, at + 24);
            item(Math.Abs(seconds - 2) < 0.1 && width == K2.ColorW && height == K2.ColorH, "画面视频：" + width + "x" + height + "，" + F(seconds, "0.00") + " 秒（应当是 2 秒），" + d.Length / 1024 + " KB，写一张 " + F(w.Elapsed.TotalMilliseconds / (frames - 3)) + " 毫秒。留在自检视频.mp4 里，可以打开看看");
        }

        // ───────────── 设置、剪贴板、选文件夹 ─────────────

        void TestSystemParts(Action<bool?, string> item)
        {
            const string key = "selftest", value = "D:\\录制\\a=b\n第二行";
            SettingsFile.Save(key, value); bool kept = SettingsFile.OnDisk(key) == value; SettingsFile.Save(key, null);
            item(kept && SettingsFile.OnDisk(key) == null, "设置存得下、读得出");
            try { FolderDialog.Check(App.Logs); item(true, "选文件夹的对话框能用"); } catch (Exception e) { App.Log(e); item(false, "选文件夹的对话框用不了，会改用老式的：" + e.Message); }
            // 剪贴板里有图片或文件时不去动它
            try
            {
                IDataObject had = Clipboard.GetDataObject(); bool text = Clipboard.ContainsText(), empty = had == null || had.GetFormats().Length == 0;
                if (!text && !empty) { item(null, "剪贴板里有别的东西，没有测复制"); return; }
                string before = text ? Clipboard.GetText() : null; bool ok = Copy("自检 exec(open('C:\\\\a'))") && Clipboard.GetText() == "自检 exec(open('C:\\\\a'))";
                if (before != null) Copy(before); else Clipboard.Clear();
                item(ok, "复制到剪贴板");
            }
            catch (Exception e) { item(false, "剪贴板用不了：" + e.Message); }
        }

        // ───────────── 屏幕上看到的 ─────────────

        /// 截下屏幕上的一块，坐标是屏幕像素
        static byte[] Grab(int x, int y, int w, int h)
        {
            var px = new byte[w * h * 4];
            using (var b = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppRgb))
            {
                using (var g = System.Drawing.Graphics.FromImage(b)) g.CopyFromScreen(x, y, 0, 0, new System.Drawing.Size(w, h));
                var d = b.LockBits(new System.Drawing.Rectangle(0, 0, w, h), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                Marshal.Copy(d.Scan0, px, 0, px.Length); b.UnlockBits(d);
            }
            for (int i = 3; i < px.Length; i += 4) px[i] = 255;
            return px;
        }
        byte[] GrabArea() { System.Windows.Point o = area.PointToScreen(new System.Windows.Point(0, 0)); return Grab((int)Math.Round(o.X), (int)Math.Round(o.Y), areaW, areaH); }

        /// 两张同样大小的图在 r 这一块里平均差多少（0–255），b 先挪动 dx、dy
        static double Differ(byte[] a, byte[] b, int w, int h, Box r, int dx = 0, int dy = 0)
        {
            long sum = 0, n = 0; int x0 = Math.Max(4, (int)r.X), x1 = Math.Min(w - 4, (int)r.Right), y0 = Math.Max(4, (int)r.Y), y1 = Math.Min(h - 4, (int)r.Bottom);
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++, n += 3) { int i = (y * w + x) * 4, j = ((y + dy) * w + x + dx) * 4; for (int k = 0; k < 3; k++) sum += Math.Abs(a[i + k] - b[j + k]); }
            return n == 0 ? 255 : sum / (double)n;
        }
        void Shot(string name, byte[] px, int w, int h, bool hidden)
        {
            string path = Path.Combine(App.Logs, name);
            if (!hidden) SavePng(path, px, w, h); else File.Delete(path);    // 被挡住时截到的是别人的窗口，不存
        }
        Edges AreaRect() { System.Windows.Point o = area.PointToScreen(new System.Windows.Point(0, 0)); int x = (int)Math.Round(o.X), y = (int)Math.Round(o.Y); return new Edges { L = x, T = y, R = x + areaW, B = y + areaH }; }
        /// 屏幕上这一块有没有被别的程序的窗口挡住。挡住时返回那个程序的名字，没有挡住返回 null
        string Covered(Edges r)
        {
            for (int j = 1; j < 10; j++)
                for (int i = 1; i < 10; i++)
                {
                    IntPtr h = GetAncestor(WindowFromPoint(new Dot { X = r.L + (r.R - r.L) * i / 10, Y = r.T + (r.B - r.T) * j / 10 }), 2);
                    if (h == Handle || h == IntPtr.Zero) continue;
                    uint pid; GetWindowThreadProcessId(h, out pid);
                    try { using (Process p = Process.GetProcessById((int)pid)) return p.ProcessName; } catch (Exception) { return "不知道名字的程序"; }
                }
            return null;
        }
        Box ButtonRow() { Box a = core.Where("录制"), b = core.Where("全屏"); return new Box(a.X, a.Y, b.Right - a.X, a.H); }

        async Task TestWindow(Action<bool?, string> item)
        {
            core.MouseLeave(); await Task.Delay(400);
            byte[] want = core.Snapshot(), got = GrabArea(); int w = areaW, h = areaH; string cover = Covered(AreaRect());
            Shot("自检-真实窗口.png", got, w, h, cover != null);
            double all = Differ(want, got, w, h, new Box(0, 0, w, h)); Box row = ButtonRow(); double best = 255; int bx = 0, by = 0;
            for (int dy = -3; dy <= 3; dy++) for (int dx = -3; dx <= 3; dx++) { double d = Differ(want, got, w, h, row, dx, dy) + (dx == 0 && dy == 0 ? 0 : 0.01); if (d < best) { best = d; bx = dx; by = dy; } }
            if (cover != null) item(null, "窗口被别的程序挡住了（" + cover + "），没有比对屏幕上看到的画面");
            else item(all < 3 && best < 3 && bx == 0 && by == 0, "屏幕上看到的和程序画的一样：整个画面平均差 " + F(all, "0.00") + "，按钮那一行差 " + F(Differ(want, got, w, h, row), "0.00") + "（满分 255）" + (bx != 0 || by != 0 ? "，按钮偏了 " + bx + "," + by + " 像素" : "") + "。截图：自检-真实窗口.png");
            item(layerBits != null && layerBits.PixelWidth == w && layerBits.PixelHeight == h && Math.Abs(layer.ActualWidth * scale - w) < 0.6 && Math.Abs(layer.ActualHeight * scale - h) < 0.6, "按钮和文字按屏幕像素一比一显示（" + layer.ActualWidth.ToString(inv) + " × " + scale.ToString(inv) + " = " + F(layer.ActualWidth * scale, "0.##") + "，应当是 " + w + "）");
        }

        // ───────────── 真的键盘和鼠标 ─────────────

        bool InFront => GetForegroundWindow() == Handle;
        /// 让本窗口到最前面。别的程序占着时，系统不让程序自己抢，就像人一样点一下标题栏
        async Task<bool> ToFront()
        {
            if (InFront) return true;
            Activate(); area.Focus(); if (await Until(() => InFront, 0.3)) return true;
            Edges r = WindowRect(); if (!await ClickAt(new Dot { X = (r.L + r.R) / 2, Y = r.T + (int)(14 * scale) })) return false;
            bool ok = await Until(() => InFront, 1); area.Focus(); return ok;
        }
        /// 只在本窗口位于最前面时才按，免得按到别的程序里去
        async Task<bool> Tap(int vk)
        {
            if (!await ToFront()) return false;
            var k = new[] { new Input { Type = 1 }, new Input { Type = 1 } };
            for (int i = 0; i < 2; i++) { k[i].U.Key.Vk = (ushort)vk; k[i].U.Key.Scan = (ushort)MapVirtualKey((uint)vk, 0); k[i].U.Key.Flags = i == 0 ? 0u : 2u; }
            SendInput(2, k, Marshal.SizeOf(typeof(Input))); await Task.Delay(350); return true;
        }
        /// 在控件的中间点一下真的鼠标
        Task<bool> ClickOn(Box b)
        {
            System.Windows.Point p = area.PointToScreen(new System.Windows.Point(b.MidX / scale, b.MidY / scale));
            return ClickAt(new Dot { X = (int)Math.Round(p.X), Y = (int)Math.Round(p.Y) });
        }
        /// 在屏幕上的这一点点一下；这里盖着别的窗口就不点
        async Task<bool> ClickAt(Dot at)
        {
            if (GetAncestor(WindowFromPoint(at), 2) != Handle) return false;
            Dot old; GetCursorPos(out old); SetCursorPos(at.X, at.Y); await Task.Delay(150);
            var m = new[] { new Input { Type = 0 }, new Input { Type = 0 } }; m[0].U.Mouse.Flags = 2; m[1].U.Mouse.Flags = 4;
            SendInput(2, m, Marshal.SizeOf(typeof(Input))); await Task.Delay(350); SetCursorPos(old.X, old.Y); return true;
        }

        /// 等到 ok 成立，最多等 seconds 秒（慢的电脑反应慢）
        static async Task<bool> Until(Func<bool> ok, double seconds = 3)
        {
            for (var w = Stopwatch.StartNew(); !ok(); await Task.Delay(50)) if (w.Elapsed.TotalSeconds > seconds) return false;
            return true;
        }

        async Task TestInput(Func<RenderOptions> options, Action<bool?, string> item)
        {
            bool on = options().Skeleton; var dead = new List<string>();
            if (!await Tap('B')) item(null, "窗口没能到最前面，没有测真的键盘");
            else
            {
                if (!await Until(() => options().Skeleton != on)) dead.Add("B");
                await Tap('B'); if (!await Until(() => options().Skeleton == on)) dead.Add("再按 B");
                await Tap('3'); if (!await Until(() => options().Mode == ViewMode.Color)) dead.Add("3");
                await Tap('0'); if (!await Until(() => options().Mode == ViewMode.Trio)) dead.Add("0");
                item(dead.Count == 0, "真的键盘：" + (dead.Count == 0 ? "B、3、0 都有反应" : "没有反应的键：" + string.Join("、", dead)) + (InputLanguageManager.Current.CurrentInputLanguage == null ? "" : "（现在的输入法 " + InputLanguageManager.Current.CurrentInputLanguage.Name + "）"));
                // 空格继续播放，数一数窗口换了几张画面，再暂停。要和这段时间里播过的张数比：慢的电脑录下来的有疏有密，拿整段的平均数比不准
                await Tap(0x20); int shown0 = pictures, at0 = core.TakeAt; double t0 = core.TakeTime; var w = Stopwatch.StartNew(); await Task.Delay(1200);
                int shown = pictures - shown0, played = core.TakeAt - at0; double run = core.TakeTime - t0, sec = w.Elapsed.TotalSeconds; await Tap(0x20);
                if (played < 0) { played += core.TakeCount; run = sec; }          // 播到头，又从头开始了
                item(played > 0 && run > sec * 0.5 && shown + 2 > played * 0.85, "空格能继续播放：" + F(sec) + " 秒里录制走了 " + F(run) + " 秒，播过 " + played + " 张，窗口换了 " + shown + " 张画面（" + core.Speed + "）");
            }
            on = options().Skeleton; dead.Clear();
            if (!await ClickOn(core.Where("骨骼"))) { item(null, "按钮被别的窗口挡住了，没有测真的鼠标"); return; }
            if (!await Until(() => options().Skeleton != on)) dead.Add("骨骼");
            await ClickOn(core.Where("画面", 4)); if (!await Until(() => options().Mode == ViewMode.Depth)) dead.Add("深度");
            await ClickOn(core.Where("画面", 0)); if (!await Until(() => options().Mode == ViewMode.Trio)) dead.Add("三人");
            await ClickOn(core.Where("骨骼")); if (!await Until(() => options().Skeleton == on)) dead.Add("再点骨骼");
            item(dead.Count == 0, "真的鼠标：" + (dead.Count == 0 ? "点哪里就是哪里（骨骼、深度、三人）" : "点了没有反应的按钮：" + string.Join("、", dead)));
        }

        // ───────────── 菜单和全屏 ─────────────

        async Task TestMenus(Func<RenderOptions> options, Action<bool?, string> item)
        {
            var bad = new List<string>(); int count = 0; bool hidden = Covered(AreaRect()) != null;      // 要在打开菜单以前看，菜单自己也是一个窗口
            foreach (MenuItem top in menu.Items)
            {
                top.IsSubmenuOpen = true; await Task.Delay(250);
                if (!top.IsSubmenuOpen) bad.Add(top.Header + " 打不开");
                foreach (MenuItem m in top.Items.OfType<MenuItem>()) { count++; if (string.IsNullOrEmpty(m.Header as string)) bad.Add(top.Header + " 里有空白的一行"); else if (m.ActualHeight < 10) bad.Add(m.Header + " 没有显示出来"); }
                if (Equals(top.Header, "视图")) Shot("自检-菜单.png", GrabArea(), areaW, areaH, hidden);
                top.IsSubmenuOpen = false; await Task.Delay(120);
            }
            RenderOptions a = options(); bool sent = await Tap('M'), works = sent && await Until(() => options().Flip != a.Flip); if (sent) await Tap('M');       // 菜单关上以后按键还得管用
            item(bad.Count == 0 && (!sent || works), "菜单：" + menu.Items.Count + " 个、共 " + count + " 项，都打得开" + (sent ? "，关上以后按键照常" : "") + (bad.Count > 0 ? "。不对的：" + string.Join("；", bad) : works || !sent ? "" : "。关上菜单以后按键没有反应"));
        }

        string Monitor() { Edges r = ScreenRect(); return (r.R - r.L) + "x" + (r.B - r.T); }
        Edges ScreenRect() { var i = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) }; GetMonitorInfo(MonitorFromWindow(Handle, 2), ref i); return i.All; }
        Edges WindowRect() { Edges r; GetWindowRect(Handle, out r); return r; }

        async Task TestFullScreen(Action<bool?, string> item)
        {
            foreach (bool max in new[] { false, true })
            {
                WindowState = max ? WindowState.Maximized : WindowState.Normal; await Task.Delay(500);
                Edges before = WindowRect(), screen = ScreenRect(); string from = max ? "最大化的窗口" : "普通窗口";
                if (!await Tap(0x7A)) FullScreen = true;                      // F11
                await Until(() => full && WindowRect().B >= screen.B); await Task.Delay(700); core.MouseLeave(); await Task.Delay(300);
                Edges now = WindowRect(); byte[] want = core.Snapshot(), got = Grab(screen.L, screen.T, screen.R - screen.L, screen.B - screen.T); string cover = Covered(screen);
                bool covers = full && now.L <= screen.L && now.T <= screen.T && now.R >= screen.R && now.B >= screen.B, same = areaW == screen.R - screen.L && areaH == screen.B - screen.T;
                double d = same ? Differ(want, got, areaW, areaH, new Box(0, 0, areaW, areaH)) : 255, low = same ? Differ(want, got, areaW, areaH, new Box(0, areaH - 70 * scale, areaW, 70 * scale)) : 255;
                if (!max) Shot("自检-真实全屏.png", got, screen.R - screen.L, screen.B - screen.T, cover != null);
                if (!await Tap(0x1B)) FullScreen = false;                     // Esc
                await Until(() => !full); await Task.Delay(700); Edges after = WindowRect();
                bool back = !full && Math.Abs(after.L - before.L) <= 2 && Math.Abs(after.T - before.T) <= 2 && Math.Abs(after.R - before.R) <= 2 && Math.Abs(after.B - before.B) <= 2 && (WindowState == WindowState.Maximized) == max;
                item(!covers || !back ? false : cover != null ? (bool?)null : d < 3 && low < 3, "从" + from + "进全屏：" + (covers ? "盖住了整块屏幕" : "没有盖住整块屏幕（" + now + "，屏幕 " + screen + "）") + (cover != null ? "，被别的程序挡住了（" + cover + "），没有比对画面" : "，和程序画的差 " + F(d, "0.00") + "，任务栏的位置差 " + F(low, "0.00")) + "；退出后" + (back ? "回到原来的样子" : "没有回到原来的样子（" + before + " → " + after + "）"));
            }
            WindowState = WindowState.Normal; await Task.Delay(300);
        }

        // ───────────── Windows 自带的函数 ─────────────

        [StructLayout(LayoutKind.Sequential)] struct Dot { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] struct Edges { public int L, T, R, B; public override string ToString() => L + "," + T + " 到 " + R + "," + B; }
        [StructLayout(LayoutKind.Sequential)] struct MonitorInfo { public int Size; public Edges All, Work; public uint Flags; }
        [StructLayout(LayoutKind.Sequential)] struct MemoryStatus { public uint Length, Load; public ulong Total, Free, PageTotal, PageFree, VirtualTotal, VirtualFree, Extended; }
        [StructLayout(LayoutKind.Sequential)] struct MouseInput { public int X, Y; public uint Data, Flags, Time; public UIntPtr Extra; }
        [StructLayout(LayoutKind.Sequential)] struct KeyInput { public ushort Vk, Scan; public uint Flags, Time; public UIntPtr Extra; }
        [StructLayout(LayoutKind.Explicit)] struct Either { [FieldOffset(0)] public MouseInput Mouse; [FieldOffset(0)] public KeyInput Key; }
        [StructLayout(LayoutKind.Sequential)] struct Input { public uint Type; public Either U; }
        [DllImport("user32.dll")] static extern uint SendInput(uint count, Input[] inputs, int size);
        [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint type);
        [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] static extern bool GetCursorPos(out Dot p);
        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Dot p);
        [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out Edges r);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr m, ref MonitorInfo i);
        [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
        [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MemoryStatus m);
    }
}
