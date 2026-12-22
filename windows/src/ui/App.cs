using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

[assembly: TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]
[assembly: AssemblyTitle("Kinect 动捕")]
[assembly: AssemblyProduct("Kinect-MoCap")]
// 版本号由 tools/build-windows.sh 按 VERSION 文件写进去

// ui 目录：只在 Windows 上编译的外壳（WPF、Kinect 驱动、Media Foundation）。逻辑都在 core 里。
namespace KinectMoCap
{
    /// 程序入口：出错记录、找 Kinect 驱动、只许开一个
    static class App
    {
        public const string Name = "Kinect 动捕";
        /// 程序所在的文件夹
        public static readonly string Home = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
        /// %LOCALAPPDATA%\Kinect-MoCap：出错记录和自检结果
        public static string Logs { get; private set; }
        /// 自检时没有人看屏幕，不弹窗
        static bool quiet;
        static int told, logged;
        static readonly object logGate = new object();

        [STAThread]
        static int Main(string[] args)
        {
            AppContext.SetSwitch("Switch.System.Windows.DoNotScaleForDpiChanges", false);       // 每块屏幕各自的缩放
            Logs = Folder(Environment.SpecialFolder.LocalApplicationData);
            quiet = Array.IndexOf(args, "--selftest") >= 0;
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Report(e.ExceptionObject);
            TaskScheduler.UnobservedTaskException += (s, e) => { e.SetObserved(); Log(e.Exception); };       // 这里跑在回收内存的线程上，不能弹窗：窗口不关，内存就一直不放
            AppDomain.CurrentDomain.AssemblyResolve += FindKinect;
            GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;       // 后台回收，画面不因整理内存而卡顿
            SettingsFile.Open(Folder(Environment.SpecialFolder.ApplicationData));
            string broken = Broken();
            if (broken != null)
            {
                if (quiet) WriteSafely(Path.Combine(Logs, "自检结果.txt"), "自检没有做：" + broken + "\r\n");
                else MessageBox.Show(broken, Name, MessageBoxButton.OK, MessageBoxImage.Warning);
                return 3;
            }
            bool first;
            using (var once = new Mutex(true, @"Local\Kinect-MoCap.Running", out first))
            {
                if (!first)
                {
                    const string busy = "Kinect 动捕已经打开了，请在任务栏里找到它的窗口。同一台电脑一次只能开一个。";
                    if (quiet) WriteSafely(Path.Combine(Logs, "自检结果.txt"), "自检没有做：" + busy + "请先关掉它，再运行 KinectMoCap.exe --selftest。\r\n");
                    else MessageBox.Show(busy, Name, MessageBoxButton.OK, MessageBoxImage.Information);
                    return 2;
                }
                timeBeginPeriod(1);                                        // 回放、演示、发骨架的间隔要准：Windows 平时 15.6 毫秒才看一次表
                KeepPace();
                try
                {
                    var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                    app.DispatcherUnhandledException += (s, e) => { e.Handled = true; Report(e.Exception); };
                    var window = new MainWindow(args);
                    app.SessionEnding += (s, e) => { if (window.HoldSession()) e.Cancel = true; };        // 正在录制时关机：先存完
                    app.Run(window);
                    if (window.Finishing != null) window.Finishing.Wait(30000);
                }
                catch (Exception e) { Report(e); return 1; }
                finally { timeEndPeriod(1); }
                once.ReleaseMutex();
            }
            return 0;
        }

        /// 程序文件齐不齐。齐的返回 null，不齐时返回给用户看的说明
        static string Broken()
        {
            string dll = Path.Combine(Home, Core.Dll + ".dll");              // 只有它是少不了的；缺了 KinectVideo.dll 只是不能录视频，见 MfVideo
            if (!File.Exists(dll))
                return "程序文件不全，找不到 " + Core.Dll + ".dll。\n\n如果是在压缩包里直接双击的：请先在压缩包上点右键，选“全部解压缩”，再打开解压出来的文件夹里的 KinectMoCap.exe。\n\n如果已经解压过：请把整个 KinectMoCap 文件夹重新拷一份。杀毒软件有时会把它删掉。";
            if (LoadLibrary(dll) == IntPtr.Zero)
                return "Windows 不让程序打开 " + Core.Dll + ".dll（错误代码 " + Marshal.GetLastWin32Error() + "）。\n\n多半是被杀毒软件拦下了，请在杀毒软件里允许 KinectMoCap 文件夹；也可能是文件拷坏了，请重新拷一份。";
            return null;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibrary(string path);
        /// 窗口被别的程序盖住时（例如 TouchDesigner 全屏）也照常跑：Windows 11 平时会让看不见的程序慢下来。旧的 Windows 没有这个设置，叫了也没事
        static void KeepPace()
        {
            var t = new Throttling { Version = 1, Control = 1 | 4, State = 0 };      // 不降速 | 不忽略上面的 timeBeginPeriod
            try { SetProcessInformation(GetCurrentProcess(), 4, ref t, Marshal.SizeOf(typeof(Throttling))); } catch (EntryPointNotFoundException) { }
        }
        [StructLayout(LayoutKind.Sequential)] struct Throttling { public uint Version, Control, State; }
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool SetProcessInformation(IntPtr process, int kind, ref Throttling value, int size);
        [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);

        /// 记进出错记录，第一次出错时告诉用户一声
        public static void Report(object error)
        {
            string path = Log(error);
            if (quiet || Interlocked.Exchange(ref told, 1) != 0) return;
            MessageBox.Show("程序出了一个问题，详细情况记在这个文件里：\n" + path + "\n\n如果程序不能正常用了，请关掉重新打开。问题总是出现的话，请把这个文件发给帮你装程序的人。",
                Name, MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        /// 只记进出错记录，不打扰用户。返回文件路径
        public static string Log(object error)
        {
            string path = Path.Combine(Logs, "出错记录.txt");
            if (Interlocked.Increment(ref logged) > 200) return path;        // 同一个错每帧都出时，不让文件越来越大
            lock (logGate)
                try { File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "  " + error + "\r\n\r\n", Encoding.UTF8); }
                catch (Exception) { }
            return path;
        }

        static void WriteSafely(string path, string text) { try { File.WriteAllText(path, text, Encoding.UTF8); } catch (Exception) { } }

        /// %APPDATA% 之类下面的 Kinect-MoCap 文件夹，一定存在
        static string Folder(Environment.SpecialFolder where)
        {
            foreach (string root in new[] { Environment.GetFolderPath(where), Path.GetTempPath() })
                if (!string.IsNullOrEmpty(root))
                    try { return Directory.CreateDirectory(Path.Combine(root, "Kinect-MoCap")).FullName; } catch (Exception) { }
            return Home;
        }

        /// Microsoft.Kinect.dll 随驱动装进系统（GAC）。万一不在那里，再看驱动的安装目录和程序旁边
        static Assembly FindKinect(object sender, ResolveEventArgs e)
        {
            string name = e.Name ?? "";
            if (!(name.Equals("Microsoft.Kinect", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Microsoft.Kinect,", StringComparison.OrdinalIgnoreCase))) return null;
            string sdk = Environment.GetEnvironmentVariable("KINECTSDK20_DIR");
            var places = new List<string>();
            if (!string.IsNullOrEmpty(sdk)) try { places.Add(Path.Combine(sdk.Trim('"'), "Assemblies", "Microsoft.Kinect.dll")); } catch (ArgumentException) { }
            places.Add(Path.Combine(Home, "Microsoft.Kinect.dll"));
            foreach (string p in places)
                if (File.Exists(p))
                    try { return Assembly.LoadFrom(p); } catch (Exception x) { Log(x); }
            return null;
        }
    }

    /// 设置：%APPDATA%\Kinect-MoCap\settings.txt，每行“键=值”，UTF-8。文件坏了就当没有设置
    static class SettingsFile
    {
        static readonly Dictionary<string, string> values = new Dictionary<string, string>();
        static string file;

        public static void Open(string folder)
        {
            file = Path.Combine(folder, "settings.txt");
            try
            {
                if (!File.Exists(file)) return;
                foreach (string line in File.ReadAllLines(file, Encoding.UTF8))
                {
                    int i = line.IndexOf('=');
                    if (i > 0) values[line.Substring(0, i)] = Unescape(line.Substring(i + 1));
                }
            }
            catch (Exception e) { values.Clear(); App.Log(e); }
        }

        /// 重新从文件里读，自检用
        public static string OnDisk(string key)
        {
            lock (values) foreach (string line in File.ReadAllLines(file, Encoding.UTF8)) if (line.StartsWith(key + "=", StringComparison.Ordinal)) return Unescape(line.Substring(key.Length + 1));
            return null;
        }

        public static string Load(string key) { lock (values) { string v; return values.TryGetValue(key, out v) ? v : null; } }

        /// 没变就不写。写时整个重写：先写新文件，再替换旧的，断电也不会只剩半个文件
        public static void Save(string key, string value)
        {
            lock (values)
            {
                string old; values.TryGetValue(key, out old);
                if (value == old) return;
                if (value == null) values.Remove(key); else values[key] = value;
                var s = new StringBuilder();
                foreach (var kv in values) s.Append(kv.Key).Append('=').Append(Escape(kv.Value)).Append("\r\n");
                string fresh = file + ".new";
                try
                {
                    byte[] bytes = new UTF8Encoding(false).GetBytes(s.ToString());
                    using (var f = new FileStream(fresh, FileMode.Create, FileAccess.Write, FileShare.None)) { f.Write(bytes, 0, bytes.Length); f.Flush(true); }
                    if (!File.Exists(file)) File.Move(fresh, file);
                    else try { File.Replace(fresh, file, null); } catch (IOException) { File.Copy(fresh, file, true); File.Delete(fresh); }
                }
                catch (Exception e) { App.Log(e); }
            }
        }

        static string Escape(string v) => v.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n");
        static string Unescape(string v)
        {
            if (v.IndexOf('\\') < 0) return v;
            var s = new StringBuilder(v.Length);
            for (int i = 0; i < v.Length; i++)
            {
                char c = v[i];
                if (c == '\\' && i + 1 < v.Length) { char n = v[++i]; s.Append(n == 'n' ? '\n' : n == 'r' ? '\r' : n); }
                else s.Append(c);
            }
            return s.ToString();
        }
    }
}
