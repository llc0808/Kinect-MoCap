# 第三方组件

项目地址：<https://github.com/llc0808/Kinect-MoCap>。下载包里带着这些组件的许可证原文：Mac 版在 `Kinect 动捕.app/Contents/Resources/licenses`，Windows 版在 `KinectMoCap/licenses`。

## Mac 版里编进去的

| 组件 | 版本 | 许可证 | 用来做什么 |
|---|---|---|---|
| [libfreenect2-metal](https://github.com/hbmartin/libfreenect2-metal)（libfreenect2 的一个分支） | 提交 600cef5，加了我们的[补丁](vendor/patches/libfreenect2-kinect-mocap.patch) | Apache-2.0（它也可以选 GPL-2.0，这里选 Apache-2.0） | 读 Kinect v2 |
| [libusb](https://github.com/libusb/libusb) | 1.0.30，没有改动 | LGPL-2.1 | 和 USB 设备通信 |
| [libjpeg-turbo](https://github.com/libjpeg-turbo/libjpeg-turbo) | 3.2.0，没有改动 | IJG、BSD-3-Clause、zlib | 解码彩色画面 |
| [nlohmann/json](https://github.com/nlohmann/json)（libfreenect2-metal 自带） | 3.12.0 | MIT | 驱动内部使用 |

- 补丁改了五个文件：没有 Xcode 也能用显卡解码深度；彩色画面原样交出来，不重新压缩；macOS 上别的程序碰过 USB 接口时多等一会儿再连接。
- 本程序用了 libusb，它按 LGPL-2.1 授权。你可以换成自己改过的 libusb：先运行一次 `tools/build.sh`，它会把 libusb 1.0.30 的源码下载到 `~/Library/Caches/Kinect-MoCap/src/libusb`；改好那里的源码，再依次运行 `tools/build-vendor.sh` 和 `tools/build.sh`，就会重新链接。所用的源码也附在每个版本的下载页上：<https://github.com/llc0808/Kinect-MoCap/releases>。
- This software is based in part on the work of the Independent JPEG Group.

## Windows 版里编进去的

编译器自动带进两个 DLL 的运行库：

| 组件 | 许可证 |
|---|---|
| LLVM 的 libc++、libc++abi、libunwind | Apache-2.0，带 LLVM 例外条款 |
| mingw-w64 的启动代码 | ZPL-2.1，部分公有领域 |
| zig 的 compiler_rt | MIT |
| musl 的数学函数（zig 移植） | MIT |

Windows 版不包含微软的任何文件。`Microsoft.Kinect.dll` 来自电脑上装好的 Kinect for Windows SDK 2.0，编译时只用到微软在 NuGet 上发布的引用包。

## 只在编译时用到，不在下载包里

.NET 运行时 10.0.16、Roslyn 5.13.0、.NET Framework 4.8 引用程序集和 zig 0.17.1 是 MIT 许可证；Microsoft.Kinect 2.0.1410.19000 按 [Kinect for Windows SDK 2.0 的许可条款](https://download.microsoft.com/download/0/D/C/0DC5308E-36A7-4DCD-B299-B01CDFC8E345/Kinect-SDK2.0-EULA_en-US.pdf)使用。`tools/get-windows-tools.sh` 从官方地址下载它们，运行它就表示你同意这些许可证。

## 商标

Kinect、Windows、Xbox 是微软集团的商标，macOS 是苹果的商标，TouchDesigner 是 Derivative 的商标。本项目是独立的个人项目，和这些公司没有关系，也没有得到它们的认可。
