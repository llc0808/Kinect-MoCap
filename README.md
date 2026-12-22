# Kinect 动捕

用一台 Xbox Kinect v2，把两位舞者实时变成三个火柴人。左右是两位舞者自己的 avatar；中间是**共同 avatar**，上半身跟着一位舞者动，下半身跟着另一位。骨架同时发给 TouchDesigner，Kinect 的画面和骨架也可以全部录下来。

有 Mac 版和 Windows 版。第一次打开会自动出现教程，点“下一步”一页页看，走完一遍就不再出现。

![三个火柴人在跳舞，中间那个的上半身是蓝色舞者的，下半身是橙色舞者的](docs/images/three-avatars.gif)

*图里是程序自带的虚拟舞者，这一页的图片都没有真人。没有 Kinect 也能打开看演示。*

[下载](#下载) · [使用说明](使用说明.md) · [三种比例](#三种比例) · [接到 TouchDesigner](#接到-touchdesigner) · [骨架有多准](#骨架有多准) · [English](#english)

## 要准备什么

- 一台 Kinect v2：Xbox One 用的那种，或者 Kinect for Windows v2。Xbox 360 的旧 Kinect 不行。
- Kinect 的电源和 USB 转接盒（Kinect Adapter for Windows）。
- 电脑上一个 USB 3.0 接口，直接插，不要经过扩展坞。只有 USB-C 小口时，用写着 USB 3.0 或更高的转接头。

## 下载

现在是 0.9.0 测试版。

### Mac

**[下载 Kinect-MoCap-Mac.zip](https://github.com/llc0808/Kinect-MoCap/releases/latest/download/Kinect-MoCap-Mac.zip)**

- 要苹果芯片（M1 或更新），macOS 14 或更新。点屏幕左上角的苹果 → 关于本机，“芯片”写着 Apple M 开头就可以。
- 接 Kinect 看过画面，还没有两个人在前面完整跳过一段。在云端的 macOS 15 和 26 上也打开过，录制、回放都能用（那里没有 Kinect）。

打开：

1. 解压，把“Kinect 动捕”拖进“应用程序”文件夹，双击。不用装驱动。
2. 如果说“未打开”或者无法验证：先关掉这个提示，不要点“移到废纸篓”。再打开“系统设置 → 隐私与安全性”，拉到最下面，点“仍要打开”，输入电脑密码，再点一次“仍要打开”（有的系统上叫“打开”）。这是因为程序没有买苹果的签名证书。
3. 第一次插上 Kinect 时，如果问是否允许配件连接，点“允许”。

### Windows

**[下载 Kinect-MoCap-Windows.zip](https://github.com/llc0808/Kinect-MoCap/releases/latest/download/Kinect-MoCap-Windows.zip)**

- 在云端的 Windows 11、Windows Server 2022 和 2025 上自检过，界面、录制、回放都正常。云端没有 Kinect，**接着 Kinect 的 Windows 电脑上还没有试过**。愿意帮忙的话，请照[自检说明](docs/windows-selftest.md)做一遍，大约两三分钟。
- 要 Windows 10（1903 或更新）或 Windows 11，64 位，Intel 或 AMD 处理器。在“设置 → 系统 → 系统信息”里看。

打开：

1. 装微软的 [Kinect for Windows SDK 2.0](https://www.microsoft.com/en-us/download/details.aspx?id=44561)。网页是英文的，点 Download，下载的文件叫 `KinectSDK-v2.0_1409-Setup.exe`，约 276 MB。装完重启，再插 Kinect。
2. 在下载的压缩包上点右键，选“全部解压缩”。
3. 打开解压出来的文件夹，再打开里面的 `KinectMoCap` 文件夹，双击 `KinectMoCap`。
4. 如果出现“Windows 已保护你的电脑”：点“更多信息”，再点“仍要运行”。这是因为程序没有买签名证书。

打不开的话，看同一个文件夹里的 `程序说明.txt`。

## 它能做什么

![总览画面：三个火柴人、彩色、深度、红外、骨骼、人体分割、真人拼接和三维](docs/images/overview.jpg)

- **认人**：最多同时识别 6 个人，每人 25 个关节，其中两位当舞者。跳舞换位以后，左右不会弄混。
- **多种画面**：三个火柴人、骨骼、彩色、深度、红外、人体分割、三维，按数字键切换，也可以全屏。
- **录制**：彩色、深度、红外、人体分割和骨架全部存下来，录的时候画面照常动。没有录声音。
- **回放**：把录制文件夹拖进窗口，可以暂停，一帧一帧看。
- **发给 TouchDesigner**：三副骨架实时发出去，附带搭好三个火柴人的脚本。

Mac 版和 Windows 版功能一样，只有真人画面拼接是 Mac 版才有的。

## 三种比例

“舞者数 : avatar 数”，可以拿来做对照实验：同样两个人，换一种控制方式，编舞会怎么变。

| 1:1 | 1:2 | 2:3 |
|---|---|---|
| ![1:1](docs/images/ratio-1-1.png) | ![1:2](docs/images/ratio-1-2.png) | ![2:3](docs/images/ratio-2-3.png) |
| 每人只控制自己的 avatar，中间没有人 | 一位舞者同时控制自己的和中间的 | 两人各控制自己的，再一起控制中间的 |

按 Q、W、E 切换，按 S 换谁出上半身。每次录制都会记下当时的比例。

## 教程

![教程第四页：圈出“上下互换”按钮，说明怎么用](docs/images/tutorial.png)

Mac 版、Windows 版和 TouchDesigner 文件各有一份教程。想再看一遍：程序里点菜单“帮助 → 使用教程”；TouchDesigner 里点“Avatars”页最下面的“看教程”。

完整的用法在[使用说明](使用说明.md)里。

## 接到 TouchDesigner

1. 在程序里点菜单“TouchDesigner → 复制搭建命令”。
2. 打开 TouchDesigner，点菜单 Dialogs → Textport，左上角的小按钮要显示 Py。粘贴，回车，三个火柴人就搭好了。
3. 保存工程，以后直接打开就行。

想自己做别的效果，可以直接用 OSC 通道（默认端口 7000，共 627 个）：每个关节的位置、朝向、骨头长度和可信程度。通道名见[使用说明](使用说明.md#接到-touchdesigner)。

这部分只在模拟环境里测过，**还没有在真的 TouchDesigner 里运行过**。

## 骨架有多准

拿一段真人录制（两个人，92 秒）和微软 Kinect SDK 2.0 的骨架比。58 张画面上的关节由 AI 看照片点出（独立点了两遍，取平均），不是人工标的；再看骨架离标出的点多远：

| | 微软 SDK | Mac 版 | Windows 版 |
|---|---|---|---|
| 一半的关节误差不超过（厘米） | 3.9 | **2.8** | **3.2** |
| 九成的关节误差不超过（厘米） | 8.7 | **7.5** | **7.7** |
| 骨头忽长忽短的幅度 | 7.8% 到 8.2% | **0.5%** | **1.5%** |

微软仍然更好的地方主要是：颈根、胯和指尖离标注点更近，关节更少跑出身体轮廓；和 Windows 版比，突然乱跳和左右认反也更少。

这个比较有局限：只有一段录制，没有专业动捕设备，看不出前后方向的误差；其中 28 张画面也用来调过 Windows 版的参数，只看另外 30 张，结果差不多。录制里有真人，所以没有公开。每个关节的数字和测量方法在[技术说明](docs/技术说明.md#测量结果)里。

## 已知问题

- 双臂抱在胸前，或者快速转身时手臂挡住脸，骨架会错一两秒。
- 两个人交叉走过时，从后面出来的那位，左右手脚可能会反大约 0.2 秒（Mac 版）。
- 程序界面只有中文。

遇到问题请在 [Issues](https://github.com/llc0808/Kinect-MoCap/issues) 里说。不要上传有人出现的画面和整个录制文件夹：里面有真人画面，还有 Kinect 的序列号。

## 从源码构建

两个版本都在苹果芯片的 Mac 上编译，需要命令行开发工具（`xcode-select --install`），不需要 Xcode。

Mac 版：

```bash
brew install uv jpeg-turbo
tools/build.sh
```

Windows 版（第一次先从官方地址下载约 131 MB 的编译工具，不装到系统里；它们各有自己的许可证，见 [THIRD_PARTY.md](THIRD_PARTY.md)）：

```bash
tools/get-windows-tools.sh
tools/build-windows.sh
```

程序怎么工作、怎么测试，写在[技术说明](docs/技术说明.md)里。

| 文件夹 | 内容 |
|---|---|
| `app` | Mac 版，Swift + Metal；`app/Core` 是两个版本共用的骨架求解，C++ |
| `windows` | Windows 版，C# + WPF，少量 C++ |
| `touchdesigner` | 在 TouchDesigner 里搭三个火柴人的脚本 |
| `tools` | 构建、测试、和微软骨架比较 |
| `docs` | 技术说明、自检说明、图片 |

## 许可

可以免费下载、使用，也可以为自己使用而修改；其他权利保留，见 [LICENSE](LICENSE)。用到的第三方组件见 [THIRD_PARTY.md](THIRD_PARTY.md)。

Kinect 是微软的商标，TouchDesigner 是 Derivative 的商标。这是独立的个人项目，和它们没有关系。

## English

Kinect-MoCap turns two dancers in front of one Kinect v2 into three stick figures in real time: each dancer's own avatar, plus a **shared avatar** in the middle whose upper body follows one dancer and whose lower body follows the other. Skeletons are streamed to TouchDesigner over OSC (port 7000), and colour, depth, infrared, body segmentation and skeletons can be recorded and played back (no audio).

- **Mac**: Apple silicon, macOS 14 or later, no driver needed. If macOS refuses to open the app, go to System Settings → Privacy & Security → Open Anyway. Tried with a Kinect on one Mac, and without one on cloud machines running macOS 15 and 26.
- **Windows**: Windows 10 1903 or later, x64, with [Kinect for Windows SDK 2.0](https://www.microsoft.com/en-us/download/details.aspx?id=44561). The self-test passes on cloud machines (Windows 11, Windows Server 2022 and 2025), which have no Kinect. It has **not been tried on a Windows PC with a Kinect yet**; [test reports](docs/windows-selftest.md) are welcome.
- **TouchDesigner**: tested only against a simulated environment so far.
- The interface and the documentation are in Chinese.

You may download, run and modify the software for your own use; all other rights are reserved. See [LICENSE](LICENSE).
