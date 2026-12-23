<div align="center">

<img src="docs/images/icon.png" width="112" alt="Icon: three stick figures, one blue, one blue above and orange below, one orange">

# Kinect-MoCap

**Two dancers, three avatars**

Live motion capture of two people with one Xbox Kinect v2.<br>
Each dancer has an avatar of their own; the one in the middle is moved by both of them together.

[![version](docs/images/badge-version.en.svg)](https://github.com/llc0808/Kinect-MoCap/releases/latest)
[![Mac](docs/images/badge-mac.svg)](#mac)
[![Windows](docs/images/badge-windows.svg)](#windows)
[![Kinect v2](docs/images/badge-kinect.svg)](#what-you-need)
[![TouchDesigner](docs/images/badge-osc.svg)](#touchdesigner)

[Download](#download-and-install) · [Quick start](#quick-start) · [User guide (Chinese)](使用说明.md) · [Technical notes (Chinese)](docs/技术说明.md) · [Changelog (Chinese)](CHANGELOG.md) · [中文](README.md)

<img src="docs/images/three-avatars.gif" alt="Three dancing stick figures: blue on the left, orange on the right, and in the middle one with a blue upper body and an orange lower body">

<sub>The dancers here are the virtual ones built into the app. No picture on this page shows a real person, and you can see the same thing without a Kinect.</sub>

</div>

> [!NOTE]
> The app itself and the detailed documents are in Chinese. This page explains the keys in English and [translates the buttons and menus](#chinese-labels-in-the-app).

## What it is

Two dancers move in front of one Kinect. The main view shows no real people, only three stick figures (the colour view, the overview and a few others do show people; you switch to those yourself):

- On the left and on the right, **each dancer's own avatar**.
- In the middle, the **shared avatar**: its upper body follows one dancer, its lower body follows the other.

The question behind it: when two people have to move one body together, how do they cooperate, and how do they improvise? And what changes when the control goes from 1:1 to 1:2 to 2:3?

To project the figures, use the app's own full screen (F). The skeletons are also sent live to TouchDesigner, where you can turn them into a picture of your own. Everything the Kinect sees, and the skeletons, can be recorded while you keep watching.

There is a Mac version and a Windows version. A tutorial opens the first time you start the app. Click through it once and it stays away.

## How the shared avatar is made

![Diagram: the upper body of dancer 1 and the lower body of dancer 2 make the shared avatar](docs/images/how-it-works.en.png)

It should look like one person, not like two halves stuck together. So:

- **The halves fit.** The whole upper body is attached to the pelvis of the dancer who provides the lower body, and scaled to normal body proportions.
- **It turns naturally.** The torso turns with the dancer who controls it. If the two dancers face very different ways, the waist stops at about 52° instead of twisting further.
- **It stands firmly.** Only the dancer who provides the lower body makes it walk. When that dancer stands still, the feet of the shared avatar do not slide.
- **It does not drop out.** If a dancer is hidden for a moment (under 0.8 seconds), the last pose is kept, then blended back smoothly.

Press S to swap who moves the upper body and who moves the lower body.

## Three ratios

A ratio says how many dancers control how many avatars. Use it for comparisons: the same two people, a different way of controlling the figures. How does the choreography change?

| 1:1 | 1:2 | 2:3 |
|---|---|---|
| ![1:1: only the left and right figures](docs/images/ratio-1-1.png) | ![1:2: the left and middle figures make the same movement](docs/images/ratio-1-2.png) | ![2:3: three figures, the middle one blue above and orange below](docs/images/ratio-2-3.png) |
| Each dancer moves only their own avatar; nobody in the middle | One dancer moves their own avatar and the middle one; the other dancer's avatar is not shown (S swaps the dancers) | Each moves their own, and together they move the middle one |

All three pictures show the same moment.

## Features

![Overview: the three stick figures in the largest tile, with colour, depth, infrared, skeletons, body segmentation, the spliced person and the 3D view around them](docs/images/overview.jpg)

| | |
|---|---|
| **Tracking** | Up to 6 people, 25 joints each; two of them are the dancers. The app keeps track of who is who when they change places. It still knows a dancer who comes back within a minute, but if someone else is in view meanwhile, that person takes the place |
| **Live views** | Avatars, skeletons, colour, depth, infrared, body segmentation, 3D. Switch with the number keys; full screen is available |
| **Recording** | Colour, depth, infrared, body segmentation and skeletons are all saved while the live view keeps running. No sound |
| **Playback** | Drag a recording folder into the window; pause and step frame by frame |
| **Experiments** | Switch between 1:1, 1:2 and 2:3 at any time. Recordings store the ratio with every frame |
| **TouchDesigner** | All three skeletons are sent live. A script that builds the three stick figures is included |
| **Tutorials** | One each for the Mac version, the Windows version and the TouchDesigner file |

Besides the three avatars you can watch these views. A green circle on a hand means open, a red one closed:

<table>
  <tr>
    <td width="33%" valign="top"><img src="docs/images/view-sticks.jpg" alt="Skeleton view: three skeletons on black"><br><b>Skeletons</b><br>Joints and bones, including the shared avatar</td>
    <td width="33%" valign="top"><img src="docs/images/view-color.jpg" alt="Colour view: two virtual dancers with skeletons drawn on top"><br><b>Colour</b><br>The 1920×1080 camera picture, with or without skeletons</td>
    <td width="33%" valign="top"><img src="docs/images/view-depth.jpg" alt="Depth view: colours show distance"><br><b>Depth</b><br>Colours show the distance from the Kinect: orange-red is near, green in between, blue far</td>
  </tr>
  <tr>
    <td width="33%" valign="top"><img src="docs/images/view-infrared.jpg" alt="Infrared view: black and white"><br><b>Infrared</b><br>Shows people even without room light</td>
    <td width="33%" valign="top"><img src="docs/images/view-index.jpg" alt="Segmentation view: each person filled with one colour"><br><b>Body segmentation</b><br>Which pixels belong to whom</td>
    <td width="33%" valign="top"><img src="docs/images/view-3d.jpg" alt="3D view: the room and the people as points, seen from an angle"><br><b>3D</b><br>Drag to turn, scroll to zoom</td>
  </tr>
</table>

The Mac version can also build the third person from the real camera picture; the Windows version cannot. Press 2 to see all three in the same room, 3 to see them standing apart:

![Spliced picture: the third person wears dancer 1's red top and dancer 2's green trousers](docs/images/people.jpg)

## What you need

![Diagram: the Kinect plugs into the adapter, the adapter needs wall power and goes straight into the computer by USB 3.0; the Kinect stands about 1 m high, the dancers stand side by side 2.5 to 3.5 m away](docs/images/setup.en.png)

1. **A Kinect v2**: the one for the Xbox One, or Kinect for Windows v2. The older Xbox 360 Kinect does not work.
2. **The power supply and USB adapter** (Kinect Adapter for Windows). For the Xbox One Kinect you buy it separately; Kinect for Windows v2 normally comes with it, but ask if you buy second-hand.
3. **A computer** with a USB 3.0 port (blue, or marked SS). Plug in directly, not through a dock, hub or extension.
4. **If the computer only has USB-C** (a recent MacBook, for example): a single-port USB-C to USB-A adapter labelled USB 3.0 or higher. Do not use a multi-port dock.

Where to put things: the Kinect about 1 m high, tilted down a little so that the feet are in view. The dancers stand side by side, 2.5 to 3.5 m away, not one behind the other (at 2.5 m the camera sees about 3.5 m across). Make the room as bright as you can, with no large mirrors or strong sunlight behind the dancers.

| | Mac version | Windows version |
|---|---|---|
| System | macOS 14 or later | Windows 10 (1903 or later) or Windows 11, 64-bit |
| Processor | Apple silicon (M1 or later) | Intel or AMD. The Kinect driver cannot be installed on Snapdragon (ARM) PCs |
| Graphics | built in | DirectX 11 (most computers of the last ten years) |
| Kinect driver | none needed | Microsoft's Kinect for Windows SDK 2.0 |

Not sure about your computer?

- **Mac**: Apple menu → About This Mac. “Chip” must start with Apple M, and the number after “macOS” must be 14 or higher.
- **Windows**: Settings → System → About. “System type” must say 64-bit and x64-based processor. ARM-based PCs (Snapdragon) do not work.

## Download and install

Use the bold links below. The green “Code” button at the top of the page downloads the source code, not the app.

This is a beta. What has been tried and what has not is listed under [Where it stands](#where-it-stands).

### Mac

**[Download Kinect-MoCap-Mac.zip](https://github.com/llc0808/Kinect-MoCap/releases/latest/download/Kinect-MoCap-Mac.zip)**

1. Unzip it, drag “Kinect 动捕” into Applications and double-click it.
2. If macOS says the app was not opened or cannot be verified, close that message (“Done” or “Cancel”); do not click “Move to Trash”. Open System Settings → Privacy & Security, scroll down, click “Open Anyway”, enter your password, then click “Open Anyway” once more (on some systems the button says “Open”). This happens because the app is not signed with a paid Apple certificate.
3. If the Mac asks whether the Kinect may connect the first time you plug it in, click “Allow”.

### Windows

**[Download Kinect-MoCap-Windows.zip](https://github.com/llc0808/Kinect-MoCap/releases/latest/download/Kinect-MoCap-Windows.zip)**

1. Install Microsoft's [Kinect for Windows SDK 2.0](https://www.microsoft.com/en-us/download/details.aspx?id=44561). The file is called `KinectSDK-v2.0_1409-Setup.exe`, about 276 MB. Restart, then plug in the Kinect.
2. Right-click the zip file and choose “Extract All”.
3. Open the extracted folder, then the `KinectMoCap` folder inside it, and double-click `KinectMoCap`.
4. If you see “Windows protected your PC”, click “More info”, then “Run anyway”. This happens because the app is not signed with a paid certificate.

If it does not open, see `程序说明.txt` in the same folder (in Chinese).

![The Windows version showing the overview](docs/images/windows.png)

*The Windows version on a cloud Windows machine, with the virtual dancers. That machine has no real graphics card, so the frame rate in the title bar is low; it says nothing about a real PC.*

## Quick start

1. **See the demo.** Without a Kinect, choose the menu 文件 → 演示模式 (File → Demo mode). Two virtual dancers will dance for you.
2. **Connect the Kinect**: power and USB. The app finds it by itself. If the demo or a recording is playing, click 回到实时 (Live).
3. **Both dancers walk into view and stand still for a second.** The person on the left of the picture becomes the blue figure on the left, and stays so when they change places.
4. **Change the ratio** with Q, W and E. Swap upper and lower body with S.
5. **Record** with R; press R again to stop.

![The nine groups of buttons on the control bar and their keys](docs/images/controls.en.png)

*This is the Mac version. The Windows version has no 真人 and 三联 buttons, its view keys are 0 to 7, and F11 also toggles full screen.*

| Key | What it does |
|---|---|
| <kbd>0</kbd> | The three avatars |
| <kbd>1</kbd> | Overview: several views at once |
| Mac: <kbd>2</kbd> <kbd>3</kbd> | The spliced person: in the same room, standing apart |
| Mac: <kbd>4</kbd> to <kbd>9</kbd><br>Windows: <kbd>2</kbd> to <kbd>7</kbd> | In this order: skeletons, colour, depth, infrared, segmentation, 3D |
| <kbd>Q</kbd> <kbd>W</kbd> <kbd>E</kbd> | Ratio 1:1, 1:2, 2:3 |
| <kbd>S</kbd> | In 2:3, swap who moves the upper body; in 1:2, swap which dancer is in control |
| <kbd>R</kbd> | Start or stop recording |
| <kbd>Space</kbd> <kbd>←</kbd> <kbd>→</kbd> | During playback: pause or resume; while paused, step frame by frame |
| <kbd>B</kbd> <kbd>M</kbd> | Draw skeletons on the picture; mirror the whole picture |
| <kbd>P</kbd> | Assign left and right again |
| <kbd>F</kbd> <kbd>Esc</kbd> | Enter, leave full screen |

### Chinese labels in the app

<details>
<summary><b>Buttons and menus, translated</b></summary>

| Where | Chinese | English |
|---|---|---|
| Control bar | 录制 / 停止 | Record / stop |
| | 上下互换, in 1:2 换舞者 | Swap upper and lower body, in 1:2 swap dancers |
| | 三人 · 总览 · 真人 · 三联 | Avatars · overview · spliced person in the room · standing apart |
| | 骨骼 · 彩色 · 深度 · 红外 · 分割 · 三维 | Skeletons · colour · depth · infrared · segmentation · 3D |
| | 骨骼 (the separate button after the views) | Draw skeletons on the picture |
| | 回到实时 · 全屏 | Back to the Kinect · full screen |
| 文件 (File) | 开始录制 / 停止录制 | Start / stop recording |
| | 打开录制… | Open a recording… |
| | 在访达中显示录制 (Windows: 打开录制所在的文件夹) | Show the recordings folder |
| | 录制全部数据（可回放） | Record everything (can be played back) |
| | 只录骨骼和画面（省空间） | Record skeletons and screen only (saves space) |
| | Kinect 实时画面 | Live from the Kinect |
| | 演示模式（没有 Kinect 也能试） | Demo mode (works without a Kinect) |
| 视图 (View) | 三个火柴人, 总览, “真人拼接 · 同场”, “真人拼接 · 三联” | Avatars, overview, spliced person in the room, standing apart (the last two on the Mac only) |
| | 骨骼 · 彩色 · 深度 · 红外 · 人体分割 · 三维 | Skeletons · colour · depth · infrared · segmentation · 3D |
| | 叠加骨骼 · 左右镜像 · 全屏 | Draw skeletons on the picture · mirror · full screen |
| 人物 (People) | 上下半身互换, in 1:2 换另一位舞者控制 | Swap upper and lower body, in 1:2 swap dancers |
| | 重新选人 | Choose the dancers again |
| TouchDesigner | 实时发送骨架（OSC） | Send skeletons live (OSC) |
| | 接收地址和端口… | Receiving address and port… |
| | 复制搭建命令 | Copy the build command |
| 相机 (Camera, Mac only) | 流畅优先 · 折中 · 亮度优先 | Smooth, keeps 30 fps · balanced · bright, may drop to 15 fps in the dark |
| 帮助 (Help) | 使用教程 | Tutorial |
| | Kinect 驱动在哪里下载 · 打开自检结果文件夹 (Windows only) | Where to download the Kinect driver · open the self-test results |
| Tutorial | 下一步 · 上一步 · 跳过教程 · 开始使用 | Next · back · skip · start using the app |

</details>

### Tutorial

![Page 4 of the tutorial: the swap button is circled and explained](docs/images/tutorial.png)

The tutorial circles the button to press and explains one thing per page: 下一步 Next, 上一步 Back, 跳过教程 Skip. To see it again: 帮助 → 使用教程 (Help → Tutorial), or F1 on Windows. The TouchDesigner file has a tutorial of its own, in Chinese and English; to see it again, switch on “看教程 Tutorial” at the bottom of its “Avatars” page.

## Recording and playback

![Playing back a recording, with a progress bar at the bottom](docs/images/playback.jpg)

Press R to record. To play a recording back, drag its folder into the window, or choose 文件 → 打开录制… (File → Open recording…). Every recording is a new folder inside `Kinect-MoCap` in your Movies folder (Videos on Windows):

| File | Content |
|---|---|
| `画面.mp4` | What was on the screen, as an ordinary video |
| `bodies.csv` | Everyone's skeleton in every frame, with the ratio and who controls the shared avatar; opens in Excel |
| `bodies.jsonl` | The same skeletons in more detail, for programs |
| `color.mjpg` | Raw colour, 1920×1080 |
| `depth.u16` | Raw depth, 512×424, in millimetres |
| `ir.u16` | Raw infrared, 512×424 |
| `bodyindex.z` | Which person each pixel belongs to |
| `sdk_bodies.jsonl` | Microsoft's own skeletons; only in recordings made on Windows |
| `color_index.csv` `depth_index.csv` `bodyindex_index.csv` | Time of every frame and its place in the raw data (needed for playback) |
| `session.json` | The format of these files and the lens data of this Kinect |

- One minute takes about 2 to 3 GB. Recording does not start with less than 5 GB free.
- To save space, choose 文件 → 只录骨骼和画面（省空间） (Record skeletons and screen only). Such recordings cannot be played back in the app. The choice stays on; to switch back, choose 录制全部数据（可回放） (Record everything).
- A skeleton has 25 joints, each with position, orientation and confidence, plus the state of both hands.
- To record straight to an external drive, put the app on that drive with a folder called `recordings` next to it. If the Mac asks whether the app may use files on a removable drive, click “Allow”. Then check with 文件 → 在访达中显示录制 (Windows: 打开录制所在的文件夹): it must open the `recordings` folder on the drive. If it does not, check the name of the folder, that it is right next to the app, and the format of the drive. On a Mac, if you clicked “Don't Allow”, switch the app on again in System Settings → Privacy & Security → Files & Folders.
- Format of the drive: exFAT for both systems; APFS is fine for Mac only, NTFS for Windows only. FAT32 does not work (4 GB per file); the app then records to the computer instead.

## TouchDesigner

![How the data flows: from the Kinect to Kinect-MoCap, then to the screen or projector, to the recording folder and to TouchDesigner](docs/images/data-flow.en.png)

> So far this part has only been tested in a simulated environment, not in TouchDesigner itself.

No TouchDesigner yet? Download it from [derivative.ca](https://derivative.ca/download). When you first open it, register a free account and take the free Non-Commercial licence.

1. In the app, choose TouchDesigner → 复制搭建命令 (Copy build command).
2. In TouchDesigner, open Dialogs → Textport. The small button at its top left must read Py; if it reads T, click it. Paste and press Enter. The three stick figures are built for you, and a short tutorial opens.
3. Save the project (Ctrl+S, on a Mac Cmd+S). From then on, just open it.

Colours, background, thickness, spacing, camera distance and full-screen projection are set on the “Avatars” page of the `avatars` node: click the node and the page appears on the right (press P if it does not). Its labels are in Chinese and English.

If TouchDesigner runs on another computer:

1. That computer needs a saved project (`.toe`).
   - If you have one, copy it over and open it.
   - If not, install Kinect-MoCap there too (the version for that computer's system), build the figures as above, save, then quit Kinect-MoCap on that computer: two copies sending at the same time get in each other's way.
   - If Kinect-MoCap cannot run there (on an Intel Mac, for example), copy only `avatars.py` to it. It is in the Windows download and [here on GitHub](touchdesigner/avatars.py). In the Textport, enter `exec(open(r"full path", encoding="utf-8").read())` with the real path of the file in place of “full path”, press Enter, then save the project. To copy the path on a Mac, select the file in Finder and press Option+Cmd+C. On Windows, Shift+right-click the file and choose “Copy as path”; after pasting, delete the extra pair of quotes.
2. Connect both computers to the same network. On the computer with the Kinect, choose TouchDesigner → 接收地址和端口… (Address and port) and enter the address that TouchDesigner shows in its picture.
3. If the firewall asks, allow TouchDesigner. If nothing arrives on a Windows PC, set its network to Private. If a Mac asks about devices on the local network, click “Allow”.

<details>
<summary><b>Build something of your own: the OSC channels</b></summary>

UDP port 7000 by default, 627 channels:

| Channel | Meaning |
|---|---|
| `p1/…` `p2/…` `p3/…` | Dancer 1, dancer 2, shared avatar |
| `p1/active` | 1 = this person is in view |
| `p1/id` `p2/id` | This person's number; it changes when someone else takes the place |
| `p1/hand_r:tx` `:ty` `:tz` | Position of the right hand in metres |
| `p1/hand_r:rx` `:ry` `:rz` | Orientation in degrees, order Rx Ry Rz |
| `p1/hand_r:len` | Length of this bone in metres |
| `p1/hand_r:tracked` | 1 clearly seen, 0.5 inferred, 0 missing |
| `p1/hand_r:state` | Hand: 2 open, 3 closed, 4 two fingers out (Windows only), 0 or 1 not sure |
| `p1/stage:tx` `:tz` | How far to move this figure to its place on stage, in metres |
| `p3/upper` `p3/lower` | Which dancer moves the upper and the lower body of the shared avatar |
| `floor/x` `/y` `/z` `/w` | The floor plane |
| `ratio/dancers` `ratio/avatars` | The current ratio, for example 2 and 3 |
| `frame` `time` | Frame number; seconds since sending started |

Joints: `hip_c spine shoulder_c neck head`, then on the left `shoulder_l elbow_l wrist_l hand_l handtip_l thumb_l hip_l knee_l ankle_l foot_l`; on the right, `_r` instead of `_l`.

How the messages are packed is described in the [technical notes](docs/技术说明.md#发给-touchdesigner-的通道) (Chinese).

</details>

## How accurate is it

One recording of two real people (92 seconds) was compared with the skeleton of Microsoft's Kinect SDK 2.0. In 58 frames an AI marked the joints on the photos (twice, independently, then averaged; not marked by hand). Then we measured how far each skeleton is from those marks.

![Error of every joint, one row per joint with a dot each for Microsoft, the Mac version and the Windows version; further left is better](docs/images/accuracy.en.png)

| | Microsoft SDK | Mac version | Windows version |
|---|---|---|---|
| Half of the joint errors are below (cm) | 3.9 | **2.8** | **3.2** |
| 90% of the joint errors are below (cm) | 8.7 | **7.5** | **7.7** |
| How much bone lengths vary | 7.8% to 8.2% | **0.5%** | **1.5%** |

Microsoft is still better in these points: the neck base and the fingertips are closer to the marks, and joints leave the outline of the body less often. Compared with the Windows version, it also has fewer sudden jumps and fewer left/right mix-ups. The hips cannot be compared: the marked point is not where a skeleton has its hip.

This comparison has limits. It is one recording, there was no professional motion capture system to compare with, and errors towards or away from the camera cannot be seen. 28 of the frames were also used to tune the Windows version; the other 30 alone give about the same result. The recording shows real people, so it is not published. Numbers for every joint and the method are in the [technical notes](docs/技术说明.md#测量结果) (Chinese).

## Questions

<details>
<summary><b>Can I try it without a Kinect?</b></summary>

Yes. Choose 文件 → 演示模式 (File → Demo mode). Two virtual dancers keep dancing, and you can try ratios, views, recording and TouchDesigner.

After the tutorial, without a Kinect, the window says 等待 Kinect (waiting for the Kinect). That is normal. On Windows without the Kinect driver it says 出错 (error) with an explanation; the demo and playback work all the same.
</details>

<details>
<summary><b>Do I need two people?</b></summary>

Not always. 1:2 needs only one dancer, who moves both their own avatar and the middle one. In 2:3 the middle avatar appears only when both dancers are in view.
</details>

<details>
<summary><b>The app cannot find the Kinect</b></summary>

Check in this order:

1. The adapter is plugged into wall power.
2. The USB cable goes straight into the computer, without a dock, hub or extension.
3. The port is USB 3.0 (blue, or marked SS), and any USB-C adapter is labelled USB 3.0 or higher. USB 2.0 does not work.
4. On Windows: Kinect for Windows SDK 2.0 is installed and the PC was restarted afterwards. The first time, Windows needs a minute or two to set up the Kinect.
5. On a Mac: no other program is using the Kinect, for example a second copy of this app. Quit it, and the app reconnects by itself.
</details>

<details>
<summary><b>Does it upload my picture?</b></summary>

No. Pictures and recordings stay on your computer. The only thing the app sends is skeleton data, to the TouchDesigner address you enter; by default that is this same computer.
</details>

<details>
<summary><b>Will real people appear on the screen?</b></summary>

Not in the view with the three stick figures (press 0), and TouchDesigner receives only skeletons.

The overview (press 1), colour, infrared, 3D and, on the Mac, the spliced person do show real people; depth and segmentation show their outlines. For an audience, drag the app window to the projector's screen, press 0, then F for full screen. Do not open the tutorial while people are in front of the camera: one of its pages switches to the overview.
</details>

<details>
<summary><b>Can I use it in a performance?</b></summary>

The app is free, and its licence does not restrict where you use it. The free version of TouchDesigner may only be used for unpaid, non-commercial work and is limited to 1280×1280 pixels; for anything else you need to buy a TouchDesigner licence.

Rehearse the whole piece with it first. It is still a beta.
</details>

<details>
<summary><b>Can the shared avatar mirror a dancer, or move half a beat later?</b></summary>

Not yet. In 1:2 it moves exactly like its dancer, in 2:3 it comes straight from both dancers. For anything else, change the program or build it in TouchDesigner.

The M key and the mirror option in TouchDesigner are something different: they flip the whole picture, all three figures together.
</details>

<details>
<summary><b>The figures in TouchDesigner do not move</b></summary>

1. First get the figures moving in the app (with the Kinect, or 文件 → 演示模式 for the demo). Then its title bar must say 骨架发往 … 端口 7000 (sending skeletons to … port 7000). If it says 骨架没发出去 (not sent), follow the hint after it. If it says neither, open the TouchDesigner menu and choose 实时发送骨架（OSC） (Send skeletons live) only if it has no tick.
2. Under TouchDesigner → 接收地址和端口… (Address and port), enter 127.0.0.1 if TouchDesigner runs on the same computer. If not, enter the address shown in the TouchDesigner picture; both computers must be on the same network.
3. If TouchDesigner runs on Windows and you did not click “Allow” when the firewall asked: Windows Security → Firewall & network protection → Allow an app through firewall → Change settings, and tick “Private” for TouchDesigner (if it is not in the list, add it with “Allow another app…”). Then set the network you are on to Private in Settings → Network & internet.
4. Sending from a Mac to another computer: System Settings → Privacy & Security → Local Network, switch on “Kinect 动捕”. macOS 14 has no such setting and needs none.
</details>

<details>
<summary><b>Windows says Smart App Control blocked the app, and there is no “Run anyway”</b></summary>

This PC does not allow apps without a signature. We do not recommend turning Smart App Control off for this app: you may have to reinstall Windows to turn it on again. Please use another PC.
</details>

<details>
<summary><b>Is there sound?</b></summary>

No. The Kinect's microphones are not used, and recordings have no sound.
</details>

## Where it stands

| | Tried | Not tried yet |
|---|---|---|
| **Mac version** | Watched live with a Kinect on one Mac; opened, recorded and played back on cloud machines with macOS 15 and 26 (no Kinect there) | Two people dancing a whole piece in front of it; macOS 14 |
| **Windows version** | The self-test passes on cloud machines with Windows Server 2022, 2025 and Windows 11: interface, recording, playback (no Kinect there; the Windows 11 machine is an ARM one, which only shows that the app opens: the Kinect driver still cannot be installed on ARM) | A Windows PC with a Kinect |
| **TouchDesigner** | A simulated environment | TouchDesigner itself |
| **Accuracy** | One 92-second recording of real people | Comparison with professional motion capture; errors in depth |

Known problems:

- With arms folded across the chest, or an arm in front of the face during a fast turn, the skeleton can be wrong for a second or two.
- When two people cross, the one who comes out from behind has left and right swapped for about 0.2 seconds (Mac version, measured with the virtual dancers, not yet with real people).
- The interface is only in Chinese.

Next: try everything in the right-hand column, then use recordings of two people really dancing to make the shared avatar more natural.

If you have a Windows PC with a Kinect and would like to help, please run the self-test ([full instructions, in Chinese](docs/windows-selftest.md)). It takes two or three minutes:

1. Open the extracted folder, then the `KinectMoCap` folder inside it. Click the address bar of the window, type `cmd` and press Enter. In the black window, enter `KinectMoCap.exe --selftest`.
2. The app opens, moves the mouse, presses keys and closes by itself. Until then, do not touch mouse or keyboard and do not lock the screen. If it is still open after five minutes, photograph the screen with a phone, then press Ctrl+Shift+Esc, select “Kinect 动捕” and click “End task”.
3. Press Win+R, enter `%LOCALAPPDATA%\Kinect-MoCap` and press Enter. Open an [issue](https://github.com/llc0808/Kinect-MoCap/issues) and paste the whole text of `自检结果.txt`, and of `出错记录.txt` if it exists. The text may contain your Windows user name; change it if you do not want it public. **Do not upload `自检-Kinect.png`**: it may show people in the room.

## Build from source

Both versions are built on a Mac with Apple silicon. You need Apple's Command Line Tools (`xcode-select --install`), not Xcode.

Mac version (needs [Homebrew](https://brew.sh); the first build downloads the sources of libusb and libfreenect2-metal from GitHub):

```bash
brew install uv jpeg-turbo
tools/build.sh
```

Windows version (the first command downloads about 131 MB of build tools from their official sites; nothing is installed into the system, and each tool has its own licence, see [THIRD_PARTY.md](THIRD_PARTY.md)):

```bash
tools/get-windows-tools.sh
tools/build-windows.sh
```

| Folder | Content |
|---|---|
| `app` | Mac version, Swift + Metal; `app/Core` is the C++ part shared by both versions (skeleton solver, body segmentation) |
| `windows` | Windows version, C# + WPF, some C++ |
| `touchdesigner` | The script that builds the three stick figures in TouchDesigner |
| `tools` | Building, testing, making the pictures, comparing with Microsoft's skeleton |
| `docs` | Technical notes, self-test instructions, pictures |
| `vendor` | Our patch for the open-source driver that reads the Kinect on the Mac, and third-party licences |
| `.github` | Cloud self-test, forms for feedback |

## Feedback and contributing

Problems and ideas are welcome in [Issues](https://github.com/llc0808/Kinect-MoCap/issues) (click New issue; you need a free GitHub account). English is fine. **Do not upload pictures with people in them, or whole recording folders**: they contain camera pictures of real people and the serial number of the Kinect.

If you want to change the code, read [CONTRIBUTING.md](CONTRIBUTING.md) first.

## Licence and thanks

You may download, run and modify the software for your own use; all other rights are reserved. See [LICENSE](LICENSE).

The Mac version reads the Kinect through [libfreenect2-metal](https://github.com/hbmartin/libfreenect2-metal), which comes from [OpenKinect's libfreenect2](https://github.com/OpenKinect/libfreenect2), and also uses [libusb](https://github.com/libusb/libusb) and [libjpeg-turbo](https://github.com/libjpeg-turbo/libjpeg-turbo). The Windows version reads the Kinect through Microsoft's Kinect for Windows SDK 2.0. All third-party components and their licences are listed in [THIRD_PARTY.md](THIRD_PARTY.md).

Kinect is a trademark of Microsoft, TouchDesigner is a trademark of Derivative. This is an independent personal project and is not affiliated with either company.
