# 参与说明

[English below](#in-english)

## 报告问题

在 [Issues](https://github.com/llc0808/Kinect-MoCap/issues) 里点 New issue，选“遇到问题 / 自检结果”，照着填：哪个程序、什么版本、做了什么、看到什么、电脑是什么系统。有提示的话，抄下原文。想要新的功能，选“想法 / 建议”。

**不要上传：**

- 有人出现的画面、截图、视频。
- 整个录制文件夹。里面有真人画面，还有 Kinect 的序列号。

最缺的是接着 Kinect 的 Windows 电脑上的结果。照[自检说明](docs/windows-selftest.md)做一遍，大约两三分钟，把 `自检结果.txt` 的文字贴上来就行。

## 改代码

1. 先开一个 Issue，说说想改什么，免得白做。
2. 照 [README](README.md#从源码构建) 构建一次，确认没改之前是好的。两个版本都要用苹果芯片的 Mac 编译。
3. 改完跑测试，细节在[技术说明](docs/技术说明.md#构建和测试)里：
   - 改了 Mac 版：`tools/test-mac.py 录制文件夹`
   - 改了 Windows 版：`tools/test-windows.sh 录制文件夹`
   - 改了 TouchDesigner 脚本：`tools/test-touchdesigner.sh`
   - 改了界面或教程：用 `--check` 存一张截图，看看放不放得下
   - 改了说明：`tools/check-docs.py`
4. 两个版本的功能要一样，`Avatars.swift` 和 `Avatars.cs` 逐行对应，改一边也要改另一边。
5. 改了功能，教程、[README](README.md)、[English README](README.en.md) 和[使用说明](使用说明.md)也要跟着改。图用 `tools/make-pictures.py` 重做，里面只有虚拟舞者。

“录制文件夹”用你自己录的。录制里有真人画面，所以没有放进项目，也请不要提交上来（`.gitignore` 已经排除了）。

- `test-mac.py` 要一份 100 秒以上的录制（拇指那一项要读到第 1381 张彩色画面，光线暗时每秒只有 15 张）。存好的标准结果是用作者的录制做的，换成你的一定对不上：先在没改过的代码上加 `--accept` 跑一次，存成你自己的标准，改完再跑一次比较。
- `test-windows.sh` 要在 Windows 上录的（里面有 `sdk_bodies.jsonl`），还要先运行一次 `tools/get-windows-tools.sh`。
- 没有 Kinect、没有录制，也可以改说明和 TouchDesigner 脚本：`tools/test-touchdesigner.sh`、`tools/check-docs.py` 和 `--check` 截图都不需要录制。改了别的，在 Pull Request 里写明哪些测试没跑。

写文字的规矩：短句，说清楚按哪里、会看到什么。数字只写量过的；没试过的，就写没试过。

## 许可

提交改动（Pull Request），就表示改动是你自己写的，并且你同意作者以任何方式使用、修改和发布它，包括以后把整个项目换成别的许可证。著作权仍归你。不同意的话，请不要提交。

项目现在的许可证是 [LICENSE](LICENSE)。

## In English

Bug reports and ideas in English are welcome. Click New issue and choose “Problem or self-test result” or “Idea”. **Never upload pictures of people or whole recording folders**: they contain camera pictures and the serial number of the Kinect.

The most useful thing right now is a self-test on a Windows PC with a Kinect. The steps are in the [English README](README.en.md#where-it-stands).

Before changing code, please open an issue to talk about it. Then:

1. Build once before your change ([Build from source](README.en.md#build-from-source)). Both versions are built on a Mac with Apple silicon.
2. After your change, run the tests that fit it. The details are in the [technical notes](docs/技术说明.md#构建和测试) (Chinese).
   - Mac version: `tools/test-mac.py <recording folder>`
   - Windows version: `tools/test-windows.sh <recording folder>`
   - TouchDesigner script: `tools/test-touchdesigner.sh`
   - Interface or tutorial: save a screenshot with `--check` and see whether everything fits
   - Documents: `tools/check-docs.py`
3. Keep both versions the same: `Avatars.swift` and `Avatars.cs` match line by line.
4. If you change a feature, update the tutorial, both READMEs and [使用说明](使用说明.md) too. Redraw pictures with `tools/make-pictures.py`; they show virtual dancers only.

The recording folder is one you made yourself. Recordings show real people, so none is included, and please do not commit yours.

- `test-mac.py` needs a recording of at least 100 seconds (the thumb test reads up to colour picture 1381, and in dim light there are only 15 a second). The stored results come from the author's recording and will not match yours: run it once with `--accept` before your change, then again after it.
- `test-windows.sh` needs a recording made on Windows (it contains `sdk_bodies.jsonl`), and `tools/get-windows-tools.sh` must have been run once.
- Without a Kinect you can still work on the documents and the TouchDesigner script: `tools/test-touchdesigner.sh`, `tools/check-docs.py` and the `--check` screenshot need no recording. For anything else, say in the pull request which tests you could not run.

By opening a pull request you confirm that the change is your own work, and you allow the author to use, modify and publish it in any way, including under a different licence later. You keep your copyright. The current licence is [LICENSE](LICENSE).
