<div align="center">

<img src="docs/images/icon.png" width="112" alt="图标：蓝、上蓝下橙、橙三个火柴人">

# Kinect 动捕

**两位舞者，三个 avatar**

用一台 Xbox Kinect v2 实时捕捉两个人的动作。<br>
左右是两人各自的 avatar，中间那个由两个人一起控制。

[![版本](docs/images/badge-version.svg)](https://github.com/llc0808/Kinect-MoCap/releases/latest)
[![Mac](docs/images/badge-mac.svg)](#mac)
[![Windows](docs/images/badge-windows.svg)](#windows)
[![Kinect v2](docs/images/badge-kinect.svg)](#要准备什么)
[![TouchDesigner](docs/images/badge-osc.svg)](#接到-touchdesigner)

[下载和安装](#下载和安装) · [快速开始](#快速开始) · [使用说明](使用说明.md) · [技术说明](docs/技术说明.md) · [更新记录](CHANGELOG.md) · [English](README.en.md)

<img src="docs/images/three-avatars.gif" alt="三个火柴人在跳舞：左边蓝色，右边橙色，中间那个上半身是蓝色、下半身是橙色">

<sub>图里是程序自带的虚拟舞者，这一页的图片都没有真人。没有 Kinect 也能打开程序，看到同样的画面。</sub>

</div>

## 这是什么

两位舞者在一台 Kinect 前面跳舞。主画面里没有真人，只有三个火柴人（想看真人，要自己切到彩色、总览这些画面）：

- 左边和右边，是两位舞者**各自的 avatar**。
- 中间是**共同 avatar**：上半身跟着一位舞者动，下半身跟着另一位。

想看的是：一个身体由两个人一起控制时，他们会怎样配合、怎样即兴编舞；控制方式从 1:1、1:2 换到 2:3，又会带来什么变化。

想投影，程序自己就能全屏（按 F）。骨架同时实时发给 TouchDesigner，可以在那里做成别的画面。Kinect 看到的画面和骨架也可以全部录下来，录的时候照常看。

有 Mac 版和 Windows 版。第一次打开会自动出现教程，点“下一步”一页页看，走完一遍就不再出现。

## 共同 avatar 是怎么来的

![示意图：舞者一的上半身，加上舞者二的下半身，等于共同 avatar](docs/images/how-it-works.png)

它要看起来像一个人，而不是两半拼在一起。程序做了这几件事：

- **接得上**：上半身整个接到下半身那位的骨盆上，按正常身材的比例调大小。
- **转得自然**：上身跟着控制它的那位转。两个人的朝向差得太多时，最多转到 52° 左右，腰不会拧过头。
- **站得稳**：走动只跟着出下半身的那位。那位站着不动时，共同 avatar 的脚也不会在地上滑。
- **不断线**：有人被挡住一下（不到 0.8 秒），先用最后的姿势顶上，重新看到以后再平滑地接回去。

按 S 键，两个人上下对调。

## 三种比例

比例的意思是“几位舞者控制几个 avatar”。可以拿来做对照实验：同样两个人，换一种控制方式，编舞会怎么变。

| 1:1 | 1:2 | 2:3 |
|---|---|---|
| ![1:1：只有左右两个火柴人](docs/images/ratio-1-1.png) | ![1:2：左边和中间的火柴人动作一样](docs/images/ratio-1-2.png) | ![2:3：三个火柴人，中间那个上蓝下橙](docs/images/ratio-2-3.png) |
| 每人只控制自己的 avatar，中间没有人 | 一位舞者同时控制自己的和中间的，另一位的 avatar 不出现（按 S 换人） | 两人各控制自己的，再一起控制中间的 |

三张图是同一个瞬间。

## 功能

![总览画面：三个火柴人占最大一格，旁边是彩色、深度、红外、骨骼、人体分割、真人拼接和三维](docs/images/overview.jpg)

| | |
|---|---|
| **认人** | 最多同时识别 6 个人，每人 25 个关节，其中两位当舞者。跳舞换了位置，谁是谁也不会弄混。离开一分钟内回来，还认得；要是这期间画面里还有别人，位置会让给别人 |
| **实时观看** | 火柴人、骨骼、彩色、深度、红外、人体分割、三维，按数字键切换，可以全屏 |
| **录制** | 彩色、深度、红外、人体分割和骨架全部存下来，录的时候画面照常动。没有录声音 |
| **回放** | 把录制文件夹拖进窗口，可以暂停，一帧一帧看 |
| **对照实验** | 1:1、1:2、2:3 三种比例随时切换，录制里每一帧都记着当时的比例 |
| **发给 TouchDesigner** | 三副骨架实时发出去，附带一条命令就能搭好三个火柴人的脚本 |
| **教程** | Mac 版、Windows 版和 TouchDesigner 文件各有一份 |

除了三个火柴人，还能看这些画面。手上的绿圈是手张开，红圈是握拳：

<table>
  <tr>
    <td width="33%" valign="top"><img src="docs/images/view-sticks.jpg" alt="骨骼画面：黑底上三副骨骼"><br><b>骨骼</b><br>关节和骨头，共同 avatar 也在里面</td>
    <td width="33%" valign="top"><img src="docs/images/view-color.jpg" alt="彩色画面：两位虚拟舞者，身上叠着骨骼"><br><b>彩色</b><br>1920×1080 的照片画面，可以叠加骨骼</td>
    <td width="33%" valign="top"><img src="docs/images/view-depth.jpg" alt="深度画面：用颜色表示远近"><br><b>深度</b><br>用颜色表示离 Kinect 多远：橙红最近，绿色居中，蓝色最远</td>
  </tr>
  <tr>
    <td width="33%" valign="top"><img src="docs/images/view-infrared.jpg" alt="红外画面：黑白"><br><b>红外</b><br>不靠灯光也看得见人</td>
    <td width="33%" valign="top"><img src="docs/images/view-index.jpg" alt="人体分割画面：两个人各填一种颜色"><br><b>人体分割</b><br>哪些像素是谁的</td>
    <td width="33%" valign="top"><img src="docs/images/view-3d.jpg" alt="三维画面：房间和人变成立体的点，斜着看"><br><b>三维</b><br>拖动鼠标转视角，滚动缩放</td>
  </tr>
</table>

Mac 版还可以用真实画面拼出第三个人，Windows 版没有这一项。按 2，三个人站在同一个房间里；按 3，三个人分开站：

![真人拼接画面：第三个人穿着舞者一的红上衣和舞者二的绿裤子](docs/images/people.jpg)

## 要准备什么

![示意图：Kinect 接转接盒，转接盒插电源，再用 USB 3.0 线直接插电脑；Kinect 放在约 1 米高，人站在 2.5 到 3.5 米处，两个人并排站](docs/images/setup.png)

1. **一台 Kinect v2**：Xbox One 用的那种，或者 Kinect for Windows v2。Xbox 360 的旧 Kinect 不行。
2. **电源和 USB 转接盒**（Kinect Adapter for Windows）。Xbox One 用的那种要另外买；Kinect for Windows v2 一般自带，买二手的请问清楚。
3. **一台电脑**，有 USB 3.0 接口（蓝色的，或旁边印着 SS）。线直接插在电脑上，不要经过扩展坞、集线器或延长线。
4. **电脑只有 USB-C 小口时**（例如新的 MacBook）：再买一个单口的“USB-C 转 USB-A”转接头，要写着 USB 3.0 或更高。不要用一拖多的扩展坞。

怎么摆：Kinect 放在约 1 米高，稍微朝下，要拍得到脚。两个人并排站在 2.5 到 3.5 米处，不要一前一后（2.5 米处，镜头能拍到的宽度约 3.5 米）。灯光尽量亮，背后不要有大镜子和强阳光。

| | Mac 版 | Windows 版 |
|---|---|---|
| 系统 | macOS 14 或更新 | Windows 10（1903 或更新）或 Windows 11，64 位 |
| 处理器 | 苹果芯片（M1 或更新） | Intel 或 AMD。骁龙（ARM）装不了 Kinect 驱动 |
| 显卡 | 自带的就行 | 支持 DirectX 11（近十年的电脑一般都有） |
| Kinect 驱动 | 不用装 | 微软的 Kinect for Windows SDK 2.0 |

不知道自己的电脑行不行：

- **Mac**：点屏幕左上角的苹果 → 关于本机。“芯片”写着 Apple M 开头，“macOS”后面的数字是 14 或更大，就可以。
- **Windows**：打开“设置 → 系统 → 系统信息”（Windows 10 叫“关于”）。“系统类型”要写着 64 位、基于 x64 的处理器。写着基于 ARM，或者处理器是 Snapdragon（骁龙），就不行。

## 下载和安装

点下面加粗的链接就能下载。页面上方绿色的“Code”按钮下载的是源代码，不是程序。

现在是测试版，哪些试过、哪些还没试过，写在[现在做到哪里了](#现在做到哪里了)。

### Mac

**[下载 Kinect-MoCap-Mac.zip](https://github.com/llc0808/Kinect-MoCap/releases/latest/download/Kinect-MoCap-Mac.zip)**

1. 解压，把“Kinect 动捕”拖进“应用程序”文件夹，双击。
2. 如果说“未打开”或者无法验证：先关掉这个提示（点“完成”或“取消”），不要点“移到废纸篓”。再打开“系统设置 → 隐私与安全”（有的系统上叫“隐私与安全性”），拉到最下面，点“仍要打开”，输入电脑密码，再点一次“仍要打开”（有的系统上叫“打开”）。这是因为程序没有买苹果的签名证书。
3. 第一次插上 Kinect 时，如果问是否允许配件连接，点“允许”。

### Windows

**[下载 Kinect-MoCap-Windows.zip](https://github.com/llc0808/Kinect-MoCap/releases/latest/download/Kinect-MoCap-Windows.zip)**

1. 装微软的 [Kinect for Windows SDK 2.0](https://www.microsoft.com/en-us/download/details.aspx?id=44561)。网页是英文的，点 Download，下载的文件叫 `KinectSDK-v2.0_1409-Setup.exe`，约 276 MB。装完重启，再插 Kinect。
2. 在下载的压缩包上点右键，选“全部解压缩”。
3. 打开解压出来的文件夹，再打开里面的 `KinectMoCap` 文件夹，双击 `KinectMoCap`。
4. 如果出现“Windows 已保护你的电脑”：点“更多信息”，再点“仍要运行”。这是因为程序没有买签名证书。

打不开的话，看同一个文件夹里的 `程序说明.txt`。

![Windows 版的窗口，正在看总览画面](docs/images/windows.png)

*Windows 版在一台云端 Windows 电脑上运行的样子，画面里是虚拟舞者。云端电脑没有真的显卡，所以标题栏上的帧数偏低，不代表真电脑的速度。*

## 快速开始

1. **先看演示**：没接 Kinect 时，点菜单“文件 → 演示模式”，两位虚拟舞者会跳给你看。
2. **接上 Kinect**：插好电源和 USB 线，程序会自己连上。正在看演示或回放的话，点控制条上的“回到实时”。
3. **两个人走进画面，站定一秒**。画面左边的人就是左边蓝色的火柴人，之后怎么换位都跟着人走。
4. **换比例**：按 Q、W、E。按 S，上下半身互换。
5. **录下来**：按 R 开始，再按 R 停止。

![控制条上的九组按钮，以及对应的按键](docs/images/controls.png)

*图里是 Mac 版。Windows 版没有“真人”“三联”两个按钮，画面键是 0 到 7；全屏也可以按 F11。*

| 按键 | 作用 |
|---|---|
| <kbd>0</kbd> | 三个火柴人 |
| <kbd>1</kbd> | 总览，几种画面同时看 |
| Mac：<kbd>2</kbd> <kbd>3</kbd> | 真人拼接：同一个房间、分开站 |
| Mac：<kbd>4</kbd> 到 <kbd>9</kbd><br>Windows：<kbd>2</kbd> 到 <kbd>7</kbd> | 依次是骨骼、彩色、深度、红外、人体分割、三维 |
| <kbd>Q</kbd> <kbd>W</kbd> <kbd>E</kbd> | 比例 1:1、1:2、2:3 |
| <kbd>S</kbd> | 2:3 里换谁出上半身；1:2 里换哪位舞者来控制 |
| <kbd>R</kbd> | 开始或停止录制 |
| <kbd>空格</kbd> <kbd>←</kbd> <kbd>→</kbd> | 回放时暂停或继续；暂停时一帧一帧看 |
| <kbd>B</kbd> <kbd>M</kbd> | 叠加骨骼；整个画面左右翻转 |
| <kbd>P</kbd> | 重新分配左右 |
| <kbd>F</kbd> <kbd>Esc</kbd> | 进入、退出全屏 |

[使用说明](使用说明.md)是完整的操作手册，可以打印出来带去排练厅。

### 教程

![教程第四页：圈出“上下互换”按钮，说明怎么用](docs/images/tutorial.png)

教程会圈出要点的按钮，一页讲一件事。想再看一遍：点菜单“帮助 → 使用教程”。TouchDesigner 里点“Avatars”页最下面的“看教程”。

## 录制和回放

![正在回放一段录制：下面多出一条进度条](docs/images/playback.jpg)

按 R 录。要回放，就把录好的文件夹拖进窗口，或者点菜单“文件 → 打开录制…”。每录一次，“影片”（Windows 是“视频”）里的 `Kinect-MoCap` 会多一个文件夹：

| 文件 | 内容 |
|---|---|
| `画面.mp4` | 屏幕上看到的画面，可以直接播放 |
| `bodies.csv` | 每帧每个人的骨架，以及这一帧的比例、共同 avatar 由谁控制，可以用 Excel 打开 |
| `bodies.jsonl` | 同样的骨架，更完整，给程序用 |
| `color.mjpg` | 彩色原始画面，1920×1080 |
| `depth.u16` | 深度原始数据，512×424，单位毫米 |
| `ir.u16` | 红外原始数据，512×424 |
| `bodyindex.z` | 每个像素属于谁 |
| `sdk_bodies.jsonl` | 微软算出的骨架，只有 Windows 录的才有 |
| `color_index.csv` `depth_index.csv` `bodyindex_index.csv` | 每一帧的时间，以及它在原始数据里的位置（回放要用） |
| `session.json` | 以上文件的格式，以及这台 Kinect 的镜头参数 |

- 每分钟大约 2 到 3 GB，硬盘剩不到 5 GB 时不能开始录。
- 只想省空间：点菜单“文件 → 只录骨骼和画面（省空间）”，这样录的不能回放。这个选择会一直保留，要改回来，点“录制全部数据（可回放）”。
- 一个人的骨架是 25 个关节，每个关节有位置、朝向和可信程度，另有左右手的手势。
- 想直接录进移动硬盘：把程序放在移动硬盘上，旁边建一个叫 `recordings` 的文件夹。Mac 问能不能访问移动硬盘上的文件时，点“允许”。然后点菜单“文件 → 在访达中显示录制”（Windows 是“打开录制所在的文件夹”）看一眼，打开的是移动硬盘上的 `recordings` 才算成功；不是的话，原因见[使用说明](使用说明.md#录制和回放)。
- 移动硬盘的格式：Mac 和 Windows 都要用，就用 exFAT；只在 Mac 上用，APFS 也行；只在 Windows 上用，NTFS 也行。FAT32 不行（一个文件最大 4 GB），程序会改存到电脑里。

## 接到 TouchDesigner

![数据怎么走：Kinect 到 Kinect 动捕，再分三路：屏幕或投影、录制文件夹、TouchDesigner](docs/images/data-flow.png)

> 这部分只在模拟环境里测过，还没有在真的 TouchDesigner 里运行过。

还没有 TouchDesigner：在 [derivative.ca](https://derivative.ca/download) 下载，第一次打开时注册一个免费账号，领免费的 Non-Commercial 许可。

1. 在程序里点菜单“TouchDesigner → 复制搭建命令”。
2. 打开 TouchDesigner，点菜单 Dialogs → Textport。它左上角的小按钮要显示 Py（显示 T 时点一下它）。粘贴，回车，三个火柴人就搭好了，还会出现一个小教程。
3. 保存工程（Ctrl+S，Mac 按 Cmd+S），以后直接打开就行。

点一下 `avatars` 节点，右边会出现“Avatars”页（没出现就按 P）。颜色、粗细、背景、三人间距、观众离得多远、全屏投影，都在这一页里调。TouchDesigner 在另一台电脑上也可以，做法见[使用说明](使用说明.md#接到-touchdesigner)。

<details>
<summary><b>想自己做别的效果：可以直接用的 OSC 通道</b></summary>

默认端口 7000，共 627 个通道。常用的有：

| 通道 | 意思 |
|---|---|
| `p1/…` `p2/…` `p3/…` | 舞者一、舞者二、共同 avatar |
| `p1/hand_r:tx` `:ty` `:tz` | 右手的位置，单位米。其他 24 个关节同样写法 |
| `p1/hand_r:rx` `:ry` `:rz` | 朝向，单位度 |
| `p1/hand_r:len` `:tracked` | 这段骨头的长度；看得清是 1，推测的是 0.5，没有是 0 |
| `p3/upper` `p3/lower` | 共同 avatar 的上、下半身由几号舞者控制 |
| `ratio/dancers` `ratio/avatars` | 当前比例，例如 2 和 3 |

更多通道和全部关节名在[使用说明](使用说明.md#接到-touchdesigner)里，发送的格式在[技术说明](docs/技术说明.md#发给-touchdesigner-的通道)里。
</details>

## 骨架有多准

拿一段真人录制（两个人，92 秒）和微软 Kinect SDK 2.0 的骨架比：挑出 58 张画面，由 AI 看照片点出关节（独立点了两遍，取平均，不是人工标的），再看骨架离标出的点多远。

![每个关节的误差：微软、Mac 版、Windows 版三个点一排，越靠左越准](docs/images/accuracy.png)

| | 微软 SDK | Mac 版 | Windows 版 |
|---|---|---|---|
| 一半的关节误差不超过（厘米） | 3.9 | **2.8** | **3.2** |
| 九成的关节误差不超过（厘米） | 8.7 | **7.5** | **7.7** |
| 骨头忽长忽短的幅度 | 7.8% 到 8.2% | **0.5%** | **1.5%** |

微软仍然更好的地方主要是：颈根和指尖离标注点更近，关节更少跑出身体轮廓；和 Windows 版比，突然乱跳和左右认反也更少。胯的标注点和骨架里“胯”的定义不同，没法比。

这个比较有局限：只有一段录制，没有专业动捕设备，看不出前后方向的误差；其中 28 张画面也用来调过 Windows 版的参数，只看另外 30 张，结果差不多。录制里有真人，所以没有公开。每个关节的数字和测量方法在[技术说明](docs/技术说明.md#测量结果)里。

## 常见问题

<details>
<summary><b>没有 Kinect，能先看看吗？</b></summary>

能。打开程序，点菜单“文件 → 演示模式”。两位虚拟舞者会一直跳，比例、画面、录制、发给 TouchDesigner 都能试。

教程走完以后，没接 Kinect 时窗口上会写“等待 Kinect”，这是正常的。Windows 上没装 Kinect 驱动时写的是“出错”，下面有说明，演示和回放照样能用。
</details>

<details>
<summary><b>一定要两个人吗？</b></summary>

不一定。1:2 只要一位舞者，由这个人同时控制自己的和中间的 avatar。2:3 要两个人都在画面里，中间那个才会出现。
</details>

<details>
<summary><b>程序说没有找到 Kinect</b></summary>

依次检查：

1. 转接盒的电源插上了没有。
2. USB 线是不是直接插在电脑上，没有经过扩展坞、集线器或延长线。
3. 是不是 USB 3.0 接口（蓝色的，或旁边印着 SS）。用转接头时，要写着 USB 3.0 或更高的，USB 2.0 的不行。
4. Windows 上装了 Kinect for Windows SDK 2.0 没有，装完有没有重启。第一次插上，Windows 要一两分钟才能装好。
5. Mac 上：有没有别的程序正在用 Kinect（例如另外开着一份“Kinect 动捕”）。把它关掉，程序会自己重新连接。
</details>

<details>
<summary><b>会把我的画面传到网上吗？</b></summary>

不会。画面和录制只留在你的电脑里。程序往外发的只有骨架数据，发到你填的 TouchDesigner 地址，默认就是这台电脑自己。
</details>

<details>
<summary><b>屏幕上会出现真人吗？</b></summary>

三个火柴人（按 0）的画面里没有真人，发给 TouchDesigner 的也只有骨架。

总览（按 1）、彩色、红外、三维，还有 Mac 版的真人拼接，都看得到真人；深度和人体分割看得出人的轮廓。给观众投影时，先把程序窗口拖到投影那块屏幕上，按 0，再按 F 全屏。镜头前有人时不要打开教程，教程有一页会切到总览。
</details>

<details>
<summary><b>能用在演出里吗？</b></summary>

程序可以免费运行，许可里没有限制场合。TouchDesigner 的免费版只能用在没有报酬的非商业项目里，画面最大 1280×1280。有收入，或者要更大的画面，需要买它的许可。

演出前先完整排练一遍，现在还是测试版。
</details>

<details>
<summary><b>能让共同 avatar 单独左右相反，或者慢半拍吗？</b></summary>

现在不能。1:2 里它的动作和本人完全一样，2:3 里直接来自两位舞者。想要的话，得改程序，或者在 TouchDesigner 里自己做。

M 键和 TouchDesigner 里的“像照镜子 Mirror”是另一回事：把整个画面左右翻过来，三个火柴人一起翻。
</details>

<details>
<summary><b>TouchDesigner 里的火柴人不动</b></summary>

1. 先让火柴人动起来（接上 Kinect，或者点“文件 → 演示模式”），再看程序窗口的标题栏，要写着“骨架发往 …… 端口 7000”。写着“骨架没发出去”的话，照它后面的提示改；两句都没有的话，打开菜单“TouchDesigner”，看“实时发送骨架（OSC）”前面有没有勾，没有勾才点它。
2. TouchDesigner 在同一台电脑上：在“TouchDesigner → 接收地址和端口…”里填 127.0.0.1。在另一台电脑上：填 TouchDesigner 画面上写着的地址，两台电脑要连同一个网络。
3. TouchDesigner 那台是 Windows，第一次弹出防火墙提示时没有点“允许”：打开“Windows 安全中心 → 防火墙和网络保护 → 允许应用通过防火墙”，先点右上角的“更改设置”，再给 TouchDesigner 勾上“专用”（列表里没有它，就点“允许其他应用”把它加进来）。再到“设置 → 网络和 Internet → 现在连着的网络”，改成“专用网络”。
4. 用 Mac 发到另一台电脑：在“系统设置 → 隐私与安全 → 本地网络”里，打开“Kinect 动捕”。macOS 14 没有这一项，不用管。
</details>

<details>
<summary><b>Windows 说“智能应用控制已阻止”，没有“仍要运行”</b></summary>

这台电脑不允许没有签名的程序。不建议为了这个程序关掉“智能应用控制”，关掉以后可能要重装 Windows 才能再打开。请换一台电脑。
</details>

<details>
<summary><b>有声音吗？</b></summary>

没有。Kinect 的麦克风没有用到，录制里也没有声音。
</details>

## 现在做到哪里了

| | 试过的 | 还没试过的 |
|---|---|---|
| **Mac 版** | 在一台 Mac 上接 Kinect 看过画面；在云端的 macOS 15 和 26 上打开、录制、回放过（云端没有 Kinect） | 两个人在前面完整跳一段；macOS 14 |
| **Windows 版** | 在云端的 Windows Server 2022、2025 和 Windows 11 上自检过，界面、录制、回放都正常（云端没有 Kinect；那台 Windows 11 是 ARM 电脑，只说明程序能打开，ARM 电脑还是装不了 Kinect 驱动） | 接着 Kinect 的 Windows 电脑 |
| **TouchDesigner** | 模拟环境 | 真的 TouchDesigner |
| **骨架准不准** | 一段 92 秒的真人录制 | 和专业动捕设备比；前后方向的误差 |

已知问题：

- 双臂抱在胸前，或者快速转身时手臂挡住脸，骨架会错一两秒。
- 两个人交叉走过时，从后面出来的那位，左右手脚会反大约 0.2 秒（Mac 版，用虚拟舞者测的，真人还没测过）。
- 程序界面只有中文。

接下来要做的，就是把上面“还没试过的”逐项试掉，再用两个人真正跳舞的录制，继续调共同 avatar 的自然程度。

有接着 Kinect 的 Windows 电脑，愿意帮忙的话，请照[自检说明](docs/windows-selftest.md)做一遍，大约两三分钟。

## 从源码构建

两个版本都在苹果芯片的 Mac 上编译，需要命令行开发工具（`xcode-select --install`），不需要 Xcode。

Mac 版（要先装 [Homebrew](https://brew.sh)；第一次会从 GitHub 下载 libusb 和 libfreenect2-metal 的源码）：

```bash
brew install uv jpeg-turbo
tools/build.sh
```

Windows 版（第一次先从官方地址下载约 131 MB 的编译工具，不装到系统里；它们各有自己的许可证，见 [THIRD_PARTY.md](THIRD_PARTY.md)）：

```bash
tools/get-windows-tools.sh
tools/build-windows.sh
```

| 文件夹 | 内容 |
|---|---|
| `app` | Mac 版，Swift + Metal；`app/Core` 是两个版本共用的 C++ 部分（骨架求解、人体分割） |
| `windows` | Windows 版，C# + WPF，少量 C++ |
| `touchdesigner` | 在 TouchDesigner 里搭三个火柴人的脚本 |
| `tools` | 构建、测试、做说明图、和微软骨架比较 |
| `docs` | 技术说明、自检说明、图片 |
| `vendor` | Mac 版读 Kinect 用的开源驱动的补丁，以及第三方许可证 |
| `.github` | 云端自检、反馈用的表格 |

程序怎么工作、怎么测试，写在[技术说明](docs/技术说明.md)里。

## 反馈和参与

遇到问题，或者有想法，请在 [Issues](https://github.com/llc0808/Kinect-MoCap/issues) 里点 New issue 告诉我（要先登录 GitHub，免费注册）。**不要上传有人出现的画面和整个录制文件夹**：里面有真人画面，还有 Kinect 的序列号。

想改代码，先看[参与说明](CONTRIBUTING.md)。

## 许可和致谢

可以免费下载、使用，也可以为自己使用而修改；其他权利保留，见 [LICENSE](LICENSE)。

Mac 版读 Kinect 用的是 [libfreenect2-metal](https://github.com/hbmartin/libfreenect2-metal)，它来自 [OpenKinect 的 libfreenect2](https://github.com/OpenKinect/libfreenect2)；另外用到 [libusb](https://github.com/libusb/libusb) 和 [libjpeg-turbo](https://github.com/libjpeg-turbo/libjpeg-turbo)。Windows 版通过微软的 Kinect for Windows SDK 2.0 读 Kinect。全部第三方组件和许可证见 [THIRD_PARTY.md](THIRD_PARTY.md)。

Kinect 是微软的商标，TouchDesigner 是 Derivative 的商标。这是独立的个人项目，和它们没有关系。
