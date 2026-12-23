# 在 Windows 上做一次自检

Windows 版是在 Mac 上编译的。它在没有 Kinect 的云端电脑（Windows 11、Windows Server 2022 和 2025）上自检过，还没有在接着 Kinect 的 Windows 电脑上试过。做一次自检，就能知道它在你的电脑上哪里正常、哪里不对。大约两三分钟，自己做，或者让电脑上的 AI 助手照着做，都可以。

只检查，不要改程序文件，也不要关闭 SmartScreen、杀毒软件或其他安全保护。被拦住时，把提示原文记下来，要不要放行由电脑的主人决定。

AI 助手做完以后，把结果交给电脑的主人，不要替主人发帖。

## 步骤

1. 下载 [Kinect-MoCap-Windows.zip](https://github.com/llc0808/Kinect-MoCap/releases/latest/download/Kinect-MoCap-Windows.zip)，在它上面点右键，选“全部解压缩”，解压到桌面。
2. 接好 Kinect 并通电，关掉 Kinect Studio 等正在用 Kinect 的程序。电脑上要装好 [Kinect for Windows SDK 2.0](https://www.microsoft.com/en-us/download/details.aspx?id=44561)。没有 Kinect 也可以做，结果里会有一行“Kinect 没有连上”。
3. 打开解压出来的文件夹，再打开里面的 `KinectMoCap` 文件夹，在窗口上方的地址栏输入 `cmd`，回车，再运行：

   ```
   KinectMoCap.exe --selftest
   ```

4. 程序会自己开窗口、动鼠标、按键盘、全屏，做完自己关掉。**这段时间不要碰键盘和鼠标，也不要锁屏。** 过了五分钟还没关掉的话，先用手机拍一张屏幕，再按 Ctrl + Shift + Esc 打开任务管理器，选中“Kinect 动捕”，点“结束任务”。
5. 按 Win + R，输入 `%LOCALAPPDATA%\Kinect-MoCap`，回车。结果在 `自检结果.txt` 里；程序出过错的话，还会有 `出错记录.txt`。

结果里“画面视频”“完整保存”这几行都不正常时，多半是这台 Windows 没有媒体功能（常见于 N 版），不是程序坏了。

程序根本打不开时，请记下提示的原文、Windows 版本和显卡型号。

## 怎么反馈

登录 GitHub（没有账号要先免费注册一个），打开 [Issues](https://github.com/llc0808/Kinect-MoCap/issues)，点 New issue，选“遇到问题 / 自检结果”，把 `自检结果.txt` 的全部文字贴进去，有 `出错记录.txt` 的话也贴上。

- 贴之前看一眼：文件夹路径里可能带着你的 Windows 用户名，不想公开就改掉。
- **不要上传 `自检-Kinect.png`**，它可能拍到了房间里的人。

自检没有问题以后，双击 `KinectMoCap` 打开一次，跟着教程点一遍，再和另一个人一起站到 Kinect 前面试试。
