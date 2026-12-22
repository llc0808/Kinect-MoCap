using System;
using System.Collections.Generic;

namespace KinectMoCap
{
    // 界面分成两层：
    //   AppCore（core/AppCore.cs）管全部逻辑，按钮、教程、提示都由它自己画，所以在 Mac 上也能整套测试；
    //   外壳（ui/Shell.cs，WPF）只管窗口、系统菜单、对话框这些离不开 Windows 的事，越薄越好。

    /// 外壳要提供的东西。没有特别注明的都只在界面线程上调用
    interface IShell
    {
        IJpeg Jpeg { get; }
        /// 新建一个写视频的东西；系统不支持时抛出异常。录制线程上调用
        IVideo OpenVideo(string path);
        /// 新建一个 Kinect 来源，每次都是新的
        ISource OpenKinect();
        /// 画一行文字：白色，直通 alpha 的 BGRA 小图，四周不留边。size = 字号（像素）。任何线程都可以调用
        LabelImage Text(string text, float size, bool bold);

        /// 设置。没有存过时返回 null
        string Load(string key);
        void Save(string key, string value);

        /// 让用户选一个文件夹；取消时返回 null
        string PickFolder(string start);
        /// 在资源管理器里打开
        void Reveal(string folder);
        /// 用浏览器打开网址
        void Browse(string url);
        /// 存一张图。预乘 alpha 的 BGRA
        void SavePng(string path, byte[] bgra, int w, int h);
        /// 把文字放进剪贴板；没放成功返回 false
        bool Copy(string text);
        /// 弹出提示框。立刻返回，不等用户点掉；用户点掉以后调用 then
        void Alert(string title, string text, Action then);
        /// 让用户填接收骨架的电脑和端口。用户确定后回调（外壳不检查填得对不对），取消就不回调。立刻返回
        void AskTarget(OscTarget now, Action<string, string> done);

        bool FullScreen { get; set; }
        /// 窗口标题
        string Title { set; }
        bool CursorHidden { set; }
        /// 放到界面线程上执行。任何线程都可以调用
        void Post(Action job);
        /// 自检时调用：检查只有真正的 Windows 上才查得到的东西。options：现在的显示设置；item：一项结果（true 正常，false 不正常，null 只是说明）；全部查完后调用 done
        void SelfTest(Func<RenderOptions> options, Action<bool?, string> item, Action done);
        /// 真正关掉窗口。AppCore 收拾完以后调用
        void Close();

        /// 程序所在的文件夹；用户的“视频”文件夹；放自检结果和出错记录的文件夹（一定存在）
        string Home { get; }
        string Videos { get; }
        string Logs { get; }
        /// 这个文件夹所在的硬盘还剩多少字节（文件夹可以还没有建）；不知道时返回 long.MaxValue
        long FreeBytes(string folder);
    }

    /// 键盘按键。字母和数字用 Char（大写），其余用 Named
    enum KeyName { None = 0, Left, Right, Space, Enter, Escape, F11, F1 }
    struct KeyPress
    {
        public KeyName Name; public char Char;                     // 二选一，另一个为 0
        public bool Ctrl, Shift, Alt;
        public KeyPress(char c, bool ctrl = false) { Name = KeyName.None; Char = char.ToUpperInvariant(c); Ctrl = ctrl; Shift = Alt = false; }
        public KeyPress(KeyName n) { Name = n; Char = '\0'; Ctrl = Shift = Alt = false; }
    }

    /// 系统菜单的内容。外壳照着建菜单；每次打开时重新读 Text、Checked、Enabled
    sealed class MenuEntry
    {
        public Func<string> Text; public string Shortcut = "";      // 快捷键只是显示出来，按键由 AppCore.Key 处理。Text 为 null = 分隔线
        public Action Run; public Func<bool> Checked, Enabled;      // 可以为 null
    }
    sealed class MenuGroup { public string Title; public readonly List<MenuEntry> Entries = new List<MenuEntry>(); }

    /// 叠在画面上的一层界面，预乘 alpha 的 BGRA
    sealed class Layer { public int W, H; public byte[] Pixels = new byte[0]; }
    struct Box
    {
        public float X, Y, W, H;
        public Box(float x, float y, float w, float h) { X = x; Y = y; W = w; H = h; }
        public float Right => X + W; public float Bottom => Y + H; public float MidX => X + W / 2; public float MidY => Y + H / 2;
        public bool Contains(float x, float y) => x >= X && y >= Y && x < X + W && y < Y + H;
    }
}
