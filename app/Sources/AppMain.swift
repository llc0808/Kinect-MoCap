import AppKit
import MetalKit
import CoreImage

@main enum Main {
    static func main() {
        let app = NSApplication.shared
        let d = AppController()
        app.delegate = d
        app.setActivationPolicy(.regular)
        withExtendedLifetime(d) { app.run() }
    }
}

/// 显示画布的视图；负责按键、三维视角拖动和拖入录制文件夹。
final class CanvasView: MTKView {
    private let pipe = { () -> MTLRenderPipelineState in
        let d = MTLRenderPipelineDescriptor()
        d.vertexFunction = GPU.shared.library.makeFunction(name: "presentV"); d.fragmentFunction = GPU.shared.library.makeFunction(name: "presentF")
        d.colorAttachments[0].pixelFormat = .bgra8Unorm
        return try! GPU.shared.device.makeRenderPipelineState(descriptor: d)
    }()
    private(set) var canvas: CVPixelBuffer?
    var onKey: ((NSEvent) -> Bool)?, onDrag: ((CGFloat, CGFloat) -> Void)?, onZoom: ((CGFloat) -> Void)?, onDrop: ((URL) -> Void)?, onMove: (() -> Void)?

    init() {
        super.init(frame: .zero, device: GPU.shared.device)
        colorPixelFormat = .bgra8Unorm
        clearColor = MTLClearColor(red: 0.02, green: 0.02, blue: 0.024, alpha: 1)
        isPaused = true; enableSetNeedsDisplay = false
        (layer as? CAMetalLayer)?.colorspace = CGColorSpace(name: CGColorSpace.sRGB)
        registerForDraggedTypes([.fileURL])
    }
    required init(coder: NSCoder) { fatalError() }

    func show(_ pb: CVPixelBuffer) { canvas = pb; draw() }
    override func setFrameSize(_ s: NSSize) { super.setFrameSize(s); draw() }

    override func draw(_ r: NSRect) {
        guard let rp = currentRenderPassDescriptor, let dr = currentDrawable, let cb = GPU.shared.queue.makeCommandBuffer(), let e = cb.makeRenderCommandEncoder(descriptor: rp) else { return }
        var keep: CVMetalTexture?
        if let c = canvas, let (t, k) = GPU.shared.texture(c, .bgra8Unorm) {
            keep = k
            let a = Float(drawableSize.width / max(1, drawableSize.height)), b: Float = 1920 / 1080
            var fit = a > b ? SIMD2<Float>(b / a, 1) : SIMD2<Float>(1, a / b)
            e.setRenderPipelineState(pipe); e.setVertexBytes(&fit, length: 8, index: 0); e.setFragmentTexture(t, index: 0)
            e.drawPrimitives(type: .triangleStrip, vertexStart: 0, vertexCount: 4)
        }
        e.endEncoding(); cb.present(dr)
        cb.addCompletedHandler { _ in withExtendedLifetime(keep) {} }
        cb.commit()
    }

    override var acceptsFirstResponder: Bool { true }
    override func keyDown(with e: NSEvent) { if onKey?(e) != true { super.keyDown(with: e) } }
    override func mouseDragged(with e: NSEvent) { onDrag?(e.deltaX, e.deltaY) }
    override func scrollWheel(with e: NSEvent) { onZoom?(e.scrollingDeltaY) }
    override func updateTrackingAreas() {
        super.updateTrackingAreas()
        trackingAreas.forEach(removeTrackingArea)
        addTrackingArea(NSTrackingArea(rect: .zero, options: [.mouseMoved, .activeInKeyWindow, .inVisibleRect], owner: self))
    }
    override func mouseMoved(with e: NSEvent) { onMove?() }
    override func draggingEntered(_ s: NSDraggingInfo) -> NSDragOperation { .copy }
    override func performDragOperation(_ s: NSDraggingInfo) -> Bool {
        guard let u = NSURL(from: s.draggingPasteboard) as URL? else { return false }
        onDrop?(u); return true
    }
}

/// 自检截图用：不管接的是什么屏幕，按钮上的图标和字都按两倍画
final class SharpWindow: NSWindow { override var backingScaleFactor: CGFloat { 2 } }

/// 深色半透明圆角底板
final class Plate: NSVisualEffectView {
    init(_ v: NSView, _ inset: NSEdgeInsets = NSEdgeInsets(top: 8, left: 12, bottom: 8, right: 12)) {
        super.init(frame: .zero)
        material = .hudWindow; blendingMode = .withinWindow; state = .active; appearance = NSAppearance(named: .vibrantDark)
        wantsLayer = true; layer?.cornerRadius = 12; layer?.masksToBounds = true
        translatesAutoresizingMaskIntoConstraints = false; v.translatesAutoresizingMaskIntoConstraints = false
        addSubview(v)
        NSLayoutConstraint.activate([v.leadingAnchor.constraint(equalTo: leadingAnchor, constant: inset.left), v.trailingAnchor.constraint(equalTo: trailingAnchor, constant: -inset.right),
                                     v.topAnchor.constraint(equalTo: topAnchor, constant: inset.top), v.bottomAnchor.constraint(equalTo: bottomAnchor, constant: -inset.bottom)])
    }
    required init?(coder: NSCoder) { fatalError() }
}

final class AppController: NSObject, NSApplicationDelegate, NSWindowDelegate, NSMenuItemValidation {
    private let pipe = Pipeline(), canvas = CanvasView()
    private var window: NSWindow!
    private var kinect: KinectSource?
    private var playback: PlaybackSource?
    private var activity: NSObjectProtocol?
    private var timer: Timer?, idle = Date(), saving = false, quitting = false
    private var status: SourceStatus = .connecting("正在启动…")
    private var scope = Recorder.Scope.everything
    private var exposure: Float = 16
    private var toastUntil = Date.distantPast
    private var target = OSCSender.Target(), sending = true, lookedUp = Date()      // 骨架发给谁，上次查地址的时间
    private var stopReason: String?                              // 程序自己停止录制的原因
    private var tutorial: Tutorial?, afterTutorial: ((_ back: Bool) -> Void)?      // 教程结束后恢复原来的设置；back = 还要回到原来的画面来源

    // 界面
    private let recordButton = NSButton(), recordLabel = NSTextField(labelWithString: ""), viewPicker = NSSegmentedControl(), ratioPicker = NSSegmentedControl(), swapButton = NSButton()
    private let stickButton = NSButton(), flipButton = NSButton(), openButton = NSButton(), liveButton = NSButton(), fullButton = NSButton()
    private let statusLabel = NSTextField(labelWithString: ""), message = NSTextField(wrappingLabelWithString: ""), slider = NSSlider(), timeLabel = NSTextField(labelWithString: "0:00"), pauseButton = NSButton()
    private var bar: Plate!, statusPlate: Plate!, messagePlate: Plate!, seekPlate: Plate!
    private let dot = NSView()

    // MARK: 启动与退出

    func applicationDidFinishLaunching(_ n: Notification) {
        let u = UserDefaults.standard
        u.register(defaults: ["screen": 0, "skeleton": true, "flip": false, "scope": 0, "exposure": 16.0, "ratio": Ratio.twoToThree.rawValue, "upperIsFirst": true, "osc": true, "oscHost": "127.0.0.1", "oscPort": 7000])
        var o = RenderOptions()
        o.mode = ViewMode(rawValue: u.integer(forKey: "screen")) ?? .trio; o.skeleton = u.bool(forKey: "skeleton"); o.flip = u.bool(forKey: "flip")
        o.ratio = Ratio(rawValue: u.integer(forKey: "ratio")) ?? .twoToThree; o.upperIsFirst = u.bool(forKey: "upperIsFirst")
        target = OSCSender.Target(host: u.string(forKey: "oscHost") ?? "127.0.0.1", port: u.integer(forKey: "oscPort")); sending = u.bool(forKey: "osc")
        scope = Recorder.Scope(rawValue: u.integer(forKey: "scope")) ?? .everything
        exposure = u.float(forKey: "exposure")
        let args = CommandLine.arguments
        func arg(_ k: String) -> String? { args.firstIndex(of: k).flatMap { $0 + 1 < args.count ? args[$0 + 1] : nil } }
        if let v = arg("--view"), let m = Int(v).flatMap(ViewMode.init) { o.mode = m }
        if let v = arg("--ratio"), let q = Ratio.allCases.first(where: { $0.title == v }) { o.ratio = q }
        if let v = arg("--osc").flatMap(Int.init) { target.port = v; sending = true }
        pipe.options = o
        if sending { pipe.osc.aim(target) }

        buildMenu(); buildWindow()
        activity = ProcessInfo.processInfo.beginActivity(options: [.userInitiated, .idleDisplaySleepDisabled, .latencyCritical], reason: "实时动捕")
        pipe.onCanvas = { [weak self] pb in DispatchQueue.main.async { self?.canvas.show(pb) } }
        pipe.onStatus = { [weak self] s in DispatchQueue.main.async { self?.status = s; self?.refresh() } }
        // 第一次打开：先走一遍教程，走完再连 Kinect
        let first = !u.bool(forKey: AppController.taught) && (!args.contains("--check") || args.contains("--walk")) && !args.contains("--demo")
        if let p = arg("--play") { openRecording(URL(fileURLWithPath: p)) } else if first || args.contains("--tutorial") { startTutorial() } else if args.contains("--demo") { startDemo() } else { startKinect() }
        for _ in 0..<(arg("--tutorial").flatMap(Int.init) ?? 1) - 1 { tutorial?.forward() }
        timer = Timer.scheduledTimer(withTimeInterval: 0.25, repeats: true) { [weak self] _ in self?.tick() }
        RunLoop.main.add(timer!, forMode: .common)
        if !args.contains("--check") { NSApp.activate(ignoringOtherApps: true) }      // 自检时不抢焦点
        if let p = arg("--check") {
            try? FileManager.default.createDirectory(atPath: p, withIntermediateDirectories: true)
            if let v = arg("--size")?.split(separator: "x").compactMap({ Double($0) }), v.count == 2 { window.setContentSize(NSSize(width: v[0], height: v[1])) }
            if args.contains("--drive") { drive(p) } else { selfCheck(p, after: Double(arg("--seconds") ?? "") ?? 6, record: args.contains("--record")) }
        }
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ a: NSApplication) -> Bool { true }
    func applicationSupportsSecureRestorableState(_ a: NSApplication) -> Bool { true }

    func applicationShouldTerminate(_ a: NSApplication) -> NSApplication.TerminateReply {
        if quitting { return .terminateLater }
        quitting = true
        toast("正在保存并关闭…", 60); refresh()
        DispatchQueue.global(qos: .userInitiated).async { [self] in
            pipe.finishRecording(); pipe.waitForSaves(); pipe.shutdown()
            // 退出时主线程在等待，主队列可能不再派活，所以直接交给运行循环
            RunLoop.main.perform(inModes: [.default, .common, .modalPanel]) { NSApp.reply(toApplicationShouldTerminate: true) }
            CFRunLoopWakeUp(CFRunLoopGetMain())
        }
        return .terminateLater
    }

    // MARK: 数据来源

    @objc private func startKinect() {
        guard leaveForNewSource() else { return }
        let k = KinectSource(); k.exposureMs = exposure
        kinect = k; playback = nil; pipe.use(k); refresh()
    }
    @objc private func startDemo() {
        guard leaveForNewSource() else { return }
        kinect = nil; playback = nil; pipe.use(SynthSource()); refresh()
    }
    private func leaveForNewSource() -> Bool {
        if pipe.isRecording { toast("请先停止录制", 3); return false }
        endTutorial(back: false)                         // 教程看到一半去打开别的画面：当作看完了
        status = .connecting("正在切换…")
        return true
    }
    @objc private func openPanel() {
        let p = NSOpenPanel()
        p.canChooseDirectories = true; p.canChooseFiles = false; p.directoryURL = recordingsRoot; p.message = "选择一个录制文件夹（名字是日期和时间，例如 2026-01-01_20-00-00）"; p.prompt = "回放"
        p.beginSheetModal(for: window) { [weak self] r in if r == .OK, let u = p.url { self?.openRecording(u) } }
    }
    private func openRecording(_ url: URL) {
        var dir = url
        if !url.hasDirectoryPath, FileManager.default.fileExists(atPath: url.deletingLastPathComponent().appendingPathComponent(RecFile.session).path) { dir = url.deletingLastPathComponent() }
        do {
            let p = try PlaybackSource(dir)
            guard leaveForNewSource() else { return }
            slider.maxValue = max(0.1, p.duration)
            p.onPosition = { [weak self] t in DispatchQueue.main.async { self?.moved(t) } }
            kinect = nil; playback = p; pipe.use(p); refresh()
        } catch { alert("打不开这个录制", error.localizedDescription) }
    }
    private func moved(_ t: Double) {
        slider.doubleValue = t
        timeLabel.stringValue = "\(clock(t)) / \(clock(slider.maxValue))"
    }

    // MARK: 教程

    static let taught = "tutorialDone"
    /// 教程用两个虚拟舞者示范。镜头前已经有人时就用真人画面，免得断开 Kinect 再等它重新启动。
    @objc private func startTutorial() {
        guard tutorial == nil else { return }
        if pipe.isRecording || saving { toast("请先停止录制", 3); return }
        let options = pipe.options, folder = playback?.folder, live = kinect != nil && status == .running && pipe.currentStats.people > 0, demo = pipe.source is SynthSource
        if !live && !demo { startDemo() }
        func view(_ m: ViewMode, _ q: Ratio = .twoToThree) -> () -> Void { { [weak self] in self?.change { $0.mode = m; $0.ratio = q } } }
        let t = Tutorial([
            .init(title: "欢迎使用 Kinect 动捕", text: "左右两个火柴人，就是两位舞者。\n中间那个是拼出来的：一个人的上半身，接另一个人的下半身。\n" + (live ? "现在画面里就是镜头前的人。" : "现在画面里是两个虚拟舞者，给你示范用。"), enter: view(.trio)),
            .init(title: "摆好 Kinect", text: "放在大约 1 米高，稍微朝下，要能拍到脚。灯开亮一点，背后不要有大镜子。\n接好 Kinect 的电源，USB 线直接插在电脑上。\n电脑只有椭圆形的小口（USB-C）时，加一个写着 USB 3.0 的转接头。", picture: true, enter: view(.trio)),
            .init(title: "谁在左，谁在右", text: "两个人都走进画面，站定一秒。站在画面左边的人，就是左边蓝色的火柴人。\n之后跳舞换位，颜色也一直跟着人走。\n想重新分配左右，按键盘上的 P。", enter: view(.trio)),
            .init(title: "上半身换人", text: "点圈出来的按钮，中间的火柴人就换成另一个人出上半身。看颜色就知道哪一半是谁的。\n现在就可以点一下试试。", target: { [weak self] in self?.swapButton }, tryIt: true, enter: view(.trio)),
            .init(title: "三种比例", text: "1:1　每人只控制自己，中间没有人。\n1:2　一个人同时控制自己和中间那个。\n2:3　两个人各控制自己，再一起控制中间那个。", target: { [weak self] in self?.ratioPicker }, tryIt: true, enter: view(.trio)),
            .init(title: "换一种画面", text: "三个火柴人、总览、真人拼接、骨骼、彩色、深度、红外、人体分割、三维，点一下就切换。\n也可以按数字键 0 到 9。", target: { [weak self] in self?.viewPicker }, tryIt: true, enter: view(.overview)),
            .init(title: "录制", text: "要录的时候点圈出来的按钮，再点一下停，画面照常动。\n彩色、深度、红外、人体分割、骨架全部存下来（不录声音），一分钟大约 2 到 3 GB。\n存在：\(recordingsRoot.path)", target: { [weak self] in self?.recordButton }, enter: view(.trio)),
            .init(title: "看以前的录制", text: "要看的时候点圈出来的按钮，选一个录制文件夹；或者直接把文件夹拖进窗口。\n空格键暂停，暂停时按 ← → 一帧一帧看。", target: { [weak self] in self?.openButton }, enter: view(.trio)),
            .init(title: "接到 TouchDesigner", text: "骨架一直在实时发给 TouchDesigner。第一次用时：点菜单“TouchDesigner → 复制搭建命令”，\n到 TouchDesigner 里打开菜单 Dialogs → Textport（左上角要显示 Py），粘贴，回车，三个火柴人就搭好了。\nTouchDesigner 在另一台电脑上时：点菜单“TouchDesigner → 接收地址和端口”，那里写着怎么做。", enter: view(.trio)),
            .init(title: "可以开始了", text: "投影时，先把这个窗口拖到投影那块屏幕上，再点圈出来的按钮全屏。\n鼠标不动几秒，按钮会自己藏起来；按 Esc 退出全屏。\n想再看一遍教程：菜单“帮助 → 使用教程”。", target: { [weak self] in self?.fullButton }, enter: view(.trio)),
        ], strip: { [weak self] in self?.window.styleMask.contains(.fullScreen) == true ? 0 : AppController.strip }) { [weak self] skipped in
            self?.endTutorial(back: true)
            if skipped { self?.toast("以后想看：菜单“帮助 → 使用教程”", 4) }
        }
        afterTutorial = { [weak self] back in
            self?.change { $0 = options }
            if back && !live && !demo { if let f = folder { self?.openRecording(f) } else { self?.startKinect() } }
        }
        let root = window.contentView!
        root.addSubview(t); tutorial = t
        NSLayoutConstraint.activate([t.leadingAnchor.constraint(equalTo: root.leadingAnchor), t.trailingAnchor.constraint(equalTo: root.trailingAnchor), t.topAnchor.constraint(equalTo: root.topAnchor), t.bottomAnchor.constraint(equalTo: root.bottomAnchor)])
        layoutCanvas()
    }

    private func endTutorial(back: Bool) {
        guard let t = tutorial else { return }
        t.removeFromSuperview(); tutorial = nil; layoutCanvas()
        UserDefaults.standard.set(true, forKey: AppController.taught)
        afterTutorial?(back); afterTutorial = nil
        window.makeFirstResponder(canvas)
    }

    // MARK: 录制

    /// 程序放在哪个文件夹里。从网上下载、还没有用访达挪过位置的程序，系统会放到一个临时的地方去运行，要问它原来在哪里
    private static let home: URL = {
        let now = Bundle.main.bundleURL
        typealias Original = @convention(c) (CFURL, UnsafeMutableRawPointer?) -> Unmanaged<CFURL>?
        guard now.path.contains("/AppTranslocation/"), let h = dlopen("/System/Library/Frameworks/Security.framework/Security", RTLD_LAZY), let f = dlsym(h, "SecTranslocateCreateOriginalPathForURL") else { return now.deletingLastPathComponent() }
        return ((unsafeBitCast(f, to: Original.self)(now as CFURL, nil)?.takeRetainedValue() as URL?) ?? now).deletingLastPathComponent()
    }()
    private var root: URL?
    /// 录制存在哪里。录的时候不换地方；平时每次都重新找：recordings 文件夹可能是程序打开以后才建的，也可能刚刚才点了“允许”
    private var recordingsRoot: URL {
        if let root, pipe.isRecording { return root }
        let u = findRoot(); root = u; return u
    }
    private func findRoot() -> URL {
        let fm = FileManager.default, args = CommandLine.arguments
        if let i = args.firstIndex(of: "--check"), i + 1 < args.count, !args.contains("--usual") { return URL(fileURLWithPath: args[i + 1]).appendingPathComponent("recordings") }      // 自检录的不混进平时的录制
        let near = Self.home.appendingPathComponent("recordings")
        if fm.isWritableFile(atPath: near.path) && !Recorder.isFAT32(near) { return near }      // Mac 只能读的硬盘（NTFS）不行；FAT32 格式的 U 盘录五分钟就到顶了
        return fm.urls(for: .moviesDirectory, in: .userDomainMask)[0].appendingPathComponent("Kinect-MoCap")
    }
    /// 录制位置还剩多少字节。文件夹还没建的话看它的上一级
    private var free: Int64 {
        var u = recordingsRoot
        while !FileManager.default.fileExists(atPath: u.path), u.path != "/" { u.deleteLastPathComponent() }
        u.removeAllCachedResourceValues()
        return (try? u.resourceValues(forKeys: [.volumeAvailableCapacityKey]))?.volumeAvailableCapacity.map(Int64.init) ?? .max
    }

    @objc private func toggleRecord() {
        if saving || quitting || tutorial != nil { return }
        if pipe.isRecording {
            saving = true; refresh()
            pipe.stopRecording { [weak self] url, s in self?.recorded(url, s) }
            return
        }
        guard status == .running else { toast("还没有画面，暂时不能录制", 3); return }
        guard free > 5 << 30 else { alert("磁盘空间不足", "录制位置只剩不到 5 GB，请先腾出空间。\n\(recordingsRoot.path)"); return }
        do {
            _ = try pipe.startRecording(root: recordingsRoot, scope: playback == nil ? scope : .skeleton)
            if playback != nil, scope == .everything { toast("正在回放，所以只录骨骼和画面", 4) }
        } catch { alert("无法开始录制", "\(error.localizedDescription)\n\(recordingsRoot.path)") }
        refresh()
    }
    private func recorded(_ url: URL, _ s: RecordStats) {
        let why = stopReason
        saving = false; stopReason = nil; refresh()
        if let e = s.error { alert("\(why.map { $0 + "，" } ?? "")录制没有完整保存", "\(e)\n\n文件夹：\(url.path)"); return }
        if let e = s.videoError { alert("画面视频不完整，其他数据都保存好了", "\(e)\n\n文件夹：\(url.path)"); return }
        if let why { alert("\(why)，已自动停止录制", "已录下的 \(clock(s.seconds)) 都保存好了。\n\n文件夹：\(url.path)"); return }
        var t = "已保存 \(url.lastPathComponent)（\(clock(s.seconds))）"
        if s.dropped > 0 { t += "，写盘跟不上，少了 \(s.dropped) 帧" }
        if s.gaps > 0 { t += "，传感器漏了 \(s.gaps) 帧" }
        toast(t, 6)
    }
    @objc private func revealRecordings() { try? FileManager.default.createDirectory(at: recordingsRoot, withIntermediateDirectories: true); NSWorkspace.shared.open(recordingsRoot) }

    // MARK: 操作

    private func change(_ f: (inout RenderOptions) -> Void) {
        var o = pipe.options; f(&o); pipe.options = o
        let u = UserDefaults.standard
        u.set(o.mode.rawValue, forKey: "screen"); u.set(o.skeleton, forKey: "skeleton"); u.set(o.flip, forKey: "flip")
        u.set(o.ratio.rawValue, forKey: "ratio"); u.set(o.upperIsFirst, forKey: "upperIsFirst")
        pipe.redraw(); refresh()
    }
    @objc private func pickView() { change { $0.mode = ViewMode(rawValue: viewPicker.selectedSegment) ?? .trio } }
    @objc private func menuView(_ m: NSMenuItem) { change { $0.mode = ViewMode(rawValue: m.tag) ?? .trio } }
    @objc private func toggleSticks() { change { $0.skeleton.toggle() } }
    @objc private func toggleFlip() { change { $0.flip.toggle() } }
    @objc private func swapHalves() { if pipe.options.ratio != .oneToOne { change { $0.upperIsFirst.toggle() } } }
    @objc private func pickRatio() { set(Ratio.allCases[max(0, ratioPicker.selectedSegment)]) }
    @objc private func menuRatio(_ m: NSMenuItem) { set(Ratio(rawValue: m.tag) ?? .twoToThree) }
    private func set(_ q: Ratio) { guard q != pipe.options.ratio else { return }; change { $0.ratio = q }; toast("\(q.title)　\(q.hint)", 2.5) }

    // MARK: 发给 TouchDesigner

    private func aim() {
        let u = UserDefaults.standard; u.set(sending, forKey: "osc"); u.set(target.host, forKey: "oscHost"); u.set(target.port, forKey: "oscPort")
        pipe.osc.aim(sending ? target : nil); refresh()
    }
    @objc private func toggleOSC() { sending.toggle(); aim(); toast(sending ? "正在发送骨架到 \(target.host)，端口 \(target.port)" : "已停止发送骨架", 3) }
    /// 把“在 TouchDesigner 里搭好三个火柴人”的那一行放进剪贴板。脚本就在程序里面，程序搬到哪里路径都对
    private var buildLine: String? {
        Bundle.main.url(forResource: "avatars", withExtension: "py").map { "exec(open('\($0.path.replacingOccurrences(of: "\\", with: "\\\\").replacingOccurrences(of: "'", with: "\\'"))', encoding='utf-8').read())" }
    }
    @objc private func copyBuildLine() {
        guard let line = buildLine else { alert("找不到搭建脚本", "程序不完整，请重新拷一份。"); return }
        NSPasteboard.general.clearContents(); NSPasteboard.general.setString(line, forType: .string)
        toast("已复制。到 TouchDesigner 的菜单 Dialogs → Textport 里粘贴，回车", 6)
    }
    @objc private func editTarget() {
        let a = NSAlert(); a.messageText = "骨架发到哪台电脑"
        a.informativeText = "TouchDesigner 就在这台 Mac 上：地址填 127.0.0.1。\n\n在另一台电脑上：\n1. 在那台电脑上也打开“Kinect 动捕”（Mac 版、Windows 版都行），点菜单“TouchDesigner → 复制搭建命令”，搭好三个火柴人，然后把那边的“Kinect 动捕”关掉。\n2. 两台连同一个网络，在这里填那台电脑的地址，它会写在 TouchDesigner 的画面上。\n3. Mac 问能不能访问本地网络时，点“允许”。\n\n端口平时不用改，要和 TouchDesigner 里 OSC In CHOP 的 Network Port 一样。"
        let host = NSTextField(string: target.host), port = NSTextField(string: "\(target.port)")
        for (f, l) in [(host, "地址"), (port, "端口")] { f.setAccessibilityLabel(l); f.widthAnchor.constraint(equalToConstant: 210).isActive = true }
        let g = NSGridView(views: [[NSTextField(labelWithString: "地址"), host], [NSTextField(labelWithString: "端口"), port]]); g.rowSpacing = 8; g.columnSpacing = 8; g.rowAlignment = .firstBaseline
        g.frame = NSRect(origin: .zero, size: g.fittingSize); a.accessoryView = g; a.window.initialFirstResponder = host
        a.addButton(withTitle: "开始发送"); a.addButton(withTitle: "取消")
        a.beginSheetModal(for: window) { [weak self] r in
            guard let self, r == .alertFirstButtonReturn else { return }
            let h = host.stringValue.trimmingCharacters(in: .whitespaces)
            guard !h.isEmpty, let p = Int(port.stringValue.trimmingCharacters(in: .whitespaces)), (1024...65535).contains(p) else {
                DispatchQueue.main.async { self.alert("地址或端口不对", "地址不能空着，端口填 1024 到 65535 之间的数字。") }; return }
            self.target = OSCSender.Target(host: h, port: p); self.sending = true; self.aim()
        }
    }
    @objc private func repick() { pipe.perform { [self] in pipe.tracker.resetSlots() }; toast("已重新选人", 2) }
    private var zooming = false                                     // 正在进入或退出全屏，动画约一秒
    @objc private func fullScreen() { window.toggleFullScreen(nil) }
    @objc private func pausePlay() { playback?.togglePause(); refresh() }
    @objc private func seek() { playback?.seek(slider.doubleValue) }
    @objc private func setScope(_ m: NSMenuItem) { scope = Recorder.Scope(rawValue: m.tag) ?? .everything; UserDefaults.standard.set(scope.rawValue, forKey: "scope") }
    @objc private func setExposure(_ m: NSMenuItem) { exposure = Float(m.tag); kinect?.exposureMs = exposure; UserDefaults.standard.set(exposure, forKey: "exposure") }
    private func nudge(_ d: Float) { pipe.perform { [self] in pipe.renderer.compositor.splicer.nudge += d }; pipe.redraw() }

    private func key(_ e: NSEvent) -> Bool {
        guard e.modifierFlags.intersection([.command, .control, .option]).isEmpty else { return false }
        if e.keyCode == 53, zooming || window.styleMask.contains(.fullScreen) { if !zooming { fullScreen() }; return true }      // 全屏时（包括正在变大的那一秒）按 Esc 先退出全屏，再按才是跳过教程
        if tutorial?.key(e) == true { return true }
        switch e.keyCode {
        case 123, 124:
            let d: Float = e.keyCode == 123 ? -1 : 1
            if let p = playback, p.isPaused { p.step(Int(d)) } else { nudge(d * 20) }
            return true
        case 49: if playback != nil { pausePlay(); return true }
        default: break
        }
        switch e.charactersIgnoringModifiers?.lowercased() ?? "" {
        case let c where Int(c).flatMap(ViewMode.init) != nil: change { $0.mode = ViewMode(rawValue: Int(c)!)! }
        case "q": set(.oneToOne)
        case "w": set(.oneToTwo)
        case "e": set(.twoToThree)
        case "s": swapHalves()
        case "b": toggleSticks()
        case "m": toggleFlip()
        case "r": toggleRecord()
        case "f": fullScreen()
        case "p": repick()
        default: return false
        }
        return true
    }

    // MARK: 界面

    private func buildWindow() {
        let told = CommandLine.arguments, kind: NSWindow.Type = told.contains("--check") && !told.contains("--drive") ? SharpWindow.self : NSWindow.self
        window = kind.init(contentRect: NSRect(x: 0, y: 0, width: 1440, height: 810 + AppController.strip), styleMask: [.titled, .closable, .miniaturizable, .resizable], backing: .buffered, defer: false)
        window.title = "Kinect 动捕"; window.backgroundColor = .black
        window.appearance = NSAppearance(named: .darkAqua); window.contentMinSize = NSSize(width: 1280, height: 720 + AppController.strip); window.collectionBehavior = [.fullScreenPrimary]
        window.isReleasedWhenClosed = false; window.delegate = self
        let root = window.contentView!
        root.addSubview(canvas); layoutCanvas()
        canvas.onKey = { [weak self] in self?.key($0) ?? false }
        canvas.onMove = { [weak self] in self?.idle = Date(); self?.showControls(true) }
        canvas.onDrop = { [weak self] in self?.openRecording($0) }
        canvas.onDrag = { [weak self] dx, dy in guard let self, self.pipe.options.mode == .cloud else { return }
            var o = self.pipe.options; o.orbit.yaw += Float(dx) * 0.006; o.orbit.pitch = clampf(o.orbit.pitch + Float(dy) * 0.006, -0.6, 1.4); self.pipe.options = o; self.pipe.redraw() }
        canvas.onZoom = { [weak self] d in guard let self, self.pipe.options.mode == .cloud else { return }
            var o = self.pipe.options; o.orbit.distance = clampf(o.orbit.distance * exp(-Float(d) * 0.01), 0.8, 9); self.pipe.options = o; self.pipe.redraw() }

        func style(_ b: NSButton, _ t: String, _ symbol: String, _ a: Selector, _ tip: String, toggle: Bool = false) {
            b.title = t; b.image = NSImage(systemSymbolName: symbol, accessibilityDescription: t); b.imagePosition = .imageLeading; b.bezelStyle = .rounded
            b.setButtonType(toggle ? .pushOnPushOff : .momentaryPushIn); b.target = self; b.action = a; b.toolTip = tip; b.refusesFirstResponder = true
            b.setContentCompressionResistancePriority(.required, for: .horizontal)
        }
        style(recordButton, "录制", "record.circle", #selector(toggleRecord), "开始 / 停止录制全部数据（R）")
        recordButton.contentTintColor = .systemRed
        style(swapButton, "上下互换", "arrow.up.arrow.down", #selector(swapHalves), "换另一个人出上半身（S）")
        style(stickButton, "骨骼", "figure.stand", #selector(toggleSticks), "在画面上叠加骨骼（B）", toggle: true)
        style(flipButton, "镜像", "arrow.left.and.right", #selector(toggleFlip), "左右翻转画面（M）", toggle: true)
        style(openButton, "回放…", "play.rectangle", #selector(openPanel), "打开以前的录制")
        for b in [flipButton, openButton] { b.imagePosition = .imageOnly; b.setAccessibilityLabel(b.title) }
        style(liveButton, "回到实时", "dot.radiowaves.left.and.right", #selector(startKinect), "回到 Kinect 实时画面")
        style(fullButton, "", "arrow.up.left.and.arrow.down.right", #selector(fullScreen), "全屏（F）"); fullButton.imagePosition = .imageOnly
        fullButton.setAccessibilityLabel("全屏")
        style(pauseButton, "", "pause.fill", #selector(pausePlay), "播放 / 暂停（空格），暂停时 ← → 逐帧"); pauseButton.imagePosition = .imageOnly; pauseButton.isBordered = false
        viewPicker.segmentCount = ViewMode.allCases.count; viewPicker.trackingMode = .selectOne; viewPicker.target = self; viewPicker.action = #selector(pickView); viewPicker.refusesFirstResponder = true
        for (i, m) in ViewMode.allCases.enumerated() { viewPicker.setLabel([.trio: "三人", .room: "真人", .stage: "三联", .index: "分割"][m] ?? m.title, forSegment: i); viewPicker.setToolTip("\(m.title)（\(m.rawValue)）", forSegment: i) }
        ratioPicker.segmentCount = Ratio.allCases.count; ratioPicker.trackingMode = .selectOne; ratioPicker.target = self; ratioPicker.action = #selector(pickRatio); ratioPicker.refusesFirstResponder = true
        ratioPicker.setAccessibilityLabel("舞者和 avatar 的比例")
        for (i, q) in Ratio.allCases.enumerated() { ratioPicker.setLabel(q.title, forSegment: i); ratioPicker.setToolTip("\(q.title)　\(q.hint)（\(["Q", "W", "E"][i])）", forSegment: i) }
        recordLabel.font = .monospacedDigitSystemFont(ofSize: 12, weight: .medium); recordLabel.textColor = .secondaryLabelColor
        recordLabel.setContentCompressionResistancePriority(.required, for: .horizontal)
        let row = NSStackView(views: [recordButton, recordLabel, ratioPicker, swapButton, viewPicker, stickButton, flipButton, openButton, liveButton, fullButton])
        row.spacing = 8; row.setCustomSpacing(16, after: recordLabel); row.setCustomSpacing(16, after: viewPicker); row.setCustomSpacing(16, after: swapButton); row.setCustomSpacing(16, after: flipButton); row.detachesHiddenViews = true
        bar = Plate(row)
        dot.wantsLayer = true; dot.layer?.cornerRadius = 4; dot.widthAnchor.constraint(equalToConstant: 8).isActive = true; dot.heightAnchor.constraint(equalToConstant: 8).isActive = true
        statusLabel.font = .monospacedDigitSystemFont(ofSize: 12, weight: .regular)
        let sr = NSStackView(views: [dot, statusLabel]); sr.spacing = 7
        statusPlate = Plate(sr, NSEdgeInsets(top: 6, left: 11, bottom: 6, right: 12))
        message.font = .systemFont(ofSize: 17, weight: .medium); message.alignment = .center; message.preferredMaxLayoutWidth = 560; message.isSelectable = false
        messagePlate = Plate(message, NSEdgeInsets(top: 16, left: 24, bottom: 16, right: 24))
        slider.target = self; slider.action = #selector(seek); slider.isContinuous = true; slider.widthAnchor.constraint(equalToConstant: 520).isActive = true; slider.refusesFirstResponder = true
        slider.setAccessibilityLabel("回放进度")
        timeLabel.font = .monospacedDigitSystemFont(ofSize: 12, weight: .regular)
        let pr = NSStackView(views: [pauseButton, slider, timeLabel]); pr.spacing = 10
        seekPlate = Plate(pr)
        for v in [bar!, statusPlate!, messagePlate!, seekPlate!] { root.addSubview(v) }
        NSLayoutConstraint.activate([
            bar.centerXAnchor.constraint(equalTo: root.centerXAnchor), bar.bottomAnchor.constraint(equalTo: root.bottomAnchor, constant: -7),
            seekPlate.centerXAnchor.constraint(equalTo: root.centerXAnchor), seekPlate.bottomAnchor.constraint(equalTo: bar.topAnchor, constant: -14),
            statusPlate.centerXAnchor.constraint(equalTo: root.centerXAnchor), statusPlate.topAnchor.constraint(equalTo: root.topAnchor, constant: 14),
            messagePlate.centerXAnchor.constraint(equalTo: root.centerXAnchor), messagePlate.centerYAnchor.constraint(equalTo: root.centerYAnchor)])
        window.center(); window.setFrameAutosaveName("main"); if CommandLine.arguments.contains("--check") { window.orderBack(nil) } else { window.makeKeyAndOrderFront(nil) }; window.makeFirstResponder(canvas)
        refresh()
    }

    /// 窗口模式下控制条单独占一行，不压住画面；全屏时画面铺满，控制条浮在上面、自动隐藏。
    private static let strip: CGFloat = 58
    private func layoutCanvas() {
        guard let b = window.contentView?.bounds else { return }
        let full = window.styleMask.contains(.fullScreen)
        let low = tutorial.map { $0.place(); return $0.reach } ?? (full ? 0 : AppController.strip)      // 教程开着时画面缩小一点，卡片不挡住脚
        canvas.frame = NSRect(x: 0, y: low, width: b.width, height: b.height - low)
    }
    func windowDidResize(_ n: Notification) { layoutCanvas() }
    func windowWillEnterFullScreen(_ n: Notification) { zooming = true }
    func windowDidEnterFullScreen(_ n: Notification) { zooming = false; layoutCanvas(); idle = Date(); refresh() }
    func windowDidFailToEnterFullScreen(_ w: NSWindow) { zooming = false }
    func windowWillExitFullScreen(_ n: Notification) { zooming = true }
    func windowDidExitFullScreen(_ n: Notification) { zooming = false; layoutCanvas(); showControls(true); refresh() }
    func windowDidFailToExitFullScreen(_ w: NSWindow) { zooming = false }

    private func toast(_ s: String, _ t: Double) { message.stringValue = s; toastUntil = Date().addingTimeInterval(t); messagePlate.isHidden = false }
    private func alert(_ t: String, _ s: String) { let a = NSAlert(); a.alertStyle = .warning; a.messageText = t; a.informativeText = s; a.addButton(withTitle: "好"); a.beginSheetModal(for: window) }
    private func clock(_ s: Double) -> String { let t = Int(max(0, s)); return t >= 3600 ? String(format: "%d:%02d:%02d", t / 3600, t / 60 % 60, t % 60) : String(format: "%d:%02d", t / 60, t % 60) }
    private func size(_ b: UInt64) -> String { b > 1 << 30 ? String(format: "%.1f GB", Double(b) / 1_073_741_824) : "\(b >> 20) MB" }

    private func showControls(_ on: Bool) {
        for v in [bar!, statusPlate!, seekPlate!] where (v.alphaValue > 0.5) != on { NSAnimationContext.runAnimationGroup { $0.duration = 0.2; v.animator().alphaValue = on ? 1 : 0 } }
        if !on { NSCursor.setHiddenUntilMouseMoves(true) }
    }

    private func tick() {
        // 全屏时鼠标静止 2.5 秒后收起所有控件，只留作品画面
        let mouse = window.contentView.map { $0.convert(window.mouseLocationOutsideOfEventStream, from: nil) } ?? .zero
        let over = bar.frame.contains(mouse) || seekPlate.frame.contains(mouse) && !seekPlate.isHidden
        if window.styleMask.contains(.fullScreen), Date().timeIntervalSince(idle) > 2.5, !over, tutorial == nil { showControls(false) } else if !window.styleMask.contains(.fullScreen) { showControls(true) }
        if pipe.isRecording, !saving {
            if pipe.recordStatus?.error != nil { stopReason = "数据写不进磁盘" } else if free < 3 << 30 { stopReason = "磁盘快满了" }
            if stopReason != nil { toggleRecord() }
        }
        if playback?.isPaused == true { pipe.osc.hold() } else { pipe.osc.rest() }          // 画面断了就告诉接收端没有人；暂停回放时保持姿势
        if sending, Date().timeIntervalSince(lookedUp) > 5 { lookedUp = Date(); pipe.osc.lookUp() }
        refresh()
    }

    private func refresh() {
        guard bar != nil else { return }
        let o = pipe.options, s = pipe.currentStats
        viewPicker.selectedSegment = o.mode.rawValue
        ratioPicker.selectedSegment = Ratio.allCases.firstIndex(of: o.ratio) ?? 2
        swapButton.isEnabled = o.ratio != .oneToOne; swapButton.title = o.ratio == .oneToTwo ? "换舞者" : "上下互换"
        swapButton.toolTip = o.ratio == .oneToTwo ? "换另一位舞者来控制两个 avatar（S）" : "换另一个人出上半身（S）"
        stickButton.state = o.skeleton ? .on : .off; flipButton.state = o.flip ? .on : .off
        liveButton.isHidden = kinect != nil; seekPlate.isHidden = playback == nil
        if let p = playback { pauseButton.image = NSImage(systemSymbolName: p.isPaused ? "play.fill" : "pause.fill", accessibilityDescription: p.isPaused ? "播放" : "暂停") }
        if saving { recordButton.title = "正在保存…"; recordButton.isEnabled = false } else {
            recordButton.isEnabled = true
            recordButton.title = pipe.isRecording ? "停止" : "录制"
            recordButton.image = NSImage(systemSymbolName: pipe.isRecording ? "stop.circle.fill" : "record.circle", accessibilityDescription: recordButton.title)
        }
        if let r = pipe.recordStatus {
            var t = "\(clock(r.seconds)) · \(size(r.bytes))"
            if r.seconds > 5, r.bytes > 0, free < .max, window.contentView!.bounds.width >= 1400 { t += " · 还能录 \(clock(Double(free - 3 << 30) / (Double(r.bytes) / r.seconds)))" }
            if r.dropped > 0 { t += " · 丢 \(r.dropped) 帧" }
            if r.videoError != nil { t += " · 画面视频已中断" }
            recordLabel.stringValue = t; recordLabel.isHidden = false
        } else { recordLabel.isHidden = true }

        var note: String?, color = NSColor.systemGreen, text = ""
        switch status {
        case .running:
            text = "\(pipe.source?.title ?? "") · \(Int(s.fps.rounded())) 帧/秒 · \(s.people) 人"
            if s.people < 2 && o.ratio == .twoToThree && [.trio, .overview, .room, .stage, .cloud].contains(o.mode) { text += "（两个人都入镜才会出现中间的火柴人）" }
            if let t = pipe.osc.trouble { text += " · 骨架没发出去：\(t)" } else if let t = pipe.osc.current { text += " · 骨架发往 \(t.host == "127.0.0.1" ? "本机" : t.host) 端口 \(t.port)" }
            if playback?.isPaused == true { text = "\(pipe.source?.title ?? "") · 已暂停" }
        case .connecting(let m): text = m; color = .systemYellow; note = m
        case .waiting(let m): text = "等待 Kinect"; color = .systemOrange; note = m
        case .failed(let m): text = "出错"; color = .systemRed; note = m
        case .ended: text = "播放完毕"
        }
        if pipe.isRecording { color = .systemRed; text = "正在录制 · " + text }
        // 窗口模式把状态放进标题栏；全屏时才显示浮动的状态条
        let full = window.styleMask.contains(.fullScreen)
        statusPlate.isHidden = !full; window.subtitle = text
        statusLabel.stringValue = text; dot.layer?.backgroundColor = color.cgColor
        if Date() < toastUntil { messagePlate.isHidden = false } else if let n = note { message.stringValue = n; messagePlate.isHidden = false } else { messagePlate.isHidden = true }
    }

    private func buildMenu() {
        let main = NSMenu()
        func menu(_ t: String) -> NSMenu { let i = NSMenuItem(), m = NSMenu(title: t); i.submenu = m; main.addItem(i); return m }
        func add(_ m: NSMenu, _ t: String, _ a: Selector?, _ k: String = "", tag: Int = 0, target: AnyObject? = nil) { let i = NSMenuItem(title: t, action: a, keyEquivalent: k); i.tag = tag; i.target = target ?? self; m.addItem(i) }
        let app = menu("Kinect 动捕")
        add(app, "关于 Kinect 动捕", #selector(NSApplication.orderFrontStandardAboutPanel(_:)), target: NSApp); app.addItem(.separator())
        add(app, "隐藏", #selector(NSApplication.hide(_:)), "h", target: NSApp); add(app, "退出 Kinect 动捕", #selector(NSApplication.terminate(_:)), "q", target: NSApp)
        let file = menu("文件")
        add(file, "开始 / 停止录制", #selector(toggleRecord), "r"); add(file, "打开录制…", #selector(openPanel), "o"); add(file, "在访达中显示录制", #selector(revealRecordings)); file.addItem(.separator())
        add(file, "录制全部数据（可回放）", #selector(setScope), tag: 0); add(file, "只录骨骼和画面（省空间）", #selector(setScope), tag: 1); file.addItem(.separator())
        add(file, "Kinect 实时画面", #selector(startKinect), "l"); add(file, "演示模式（没有 Kinect 也能试）", #selector(startDemo)); file.addItem(.separator())
        add(file, "关闭窗口", #selector(NSWindow.performClose(_:)), "w", target: nil); file.items.last?.target = nil
        let view = menu("视图")
        for m in ViewMode.allCases { add(view, m.title, #selector(menuView), "\(m.rawValue)", tag: m.rawValue) }
        view.addItem(.separator()); add(view, "叠加骨骼", #selector(toggleSticks), "b"); add(view, "左右镜像", #selector(toggleFlip), "m"); add(view, "全屏", #selector(fullScreen), "f"); view.items.last?.keyEquivalentModifierMask = [.command, .control]
        let who = menu("人物")
        for q in Ratio.allCases { add(who, "\(q.title)　\(q.hint)", #selector(menuRatio), "\(q.rawValue + 1)", tag: q.rawValue); who.items.last?.keyEquivalentModifierMask = [.command, .option] }
        who.addItem(.separator()); add(who, "上下半身互换", #selector(swapHalves), "s"); add(who, "重新选人", #selector(repick), "p")
        let td = menu("TouchDesigner")
        add(td, "实时发送骨架（OSC）", #selector(toggleOSC), "t"); add(td, "接收地址和端口…", #selector(editTarget))
        td.addItem(.separator()); add(td, "复制搭建命令（在 TouchDesigner 里搭好三个火柴人）", #selector(copyBuildLine))
        let cam = menu("相机")
        let help = menu("帮助")
        add(help, "使用教程", #selector(startTutorial), "?")
        add(cam, "流畅优先（保持 30 帧）", #selector(setExposure), tag: 16); add(cam, "折中", #selector(setExposure), tag: 30); add(cam, "亮度优先（暗处会降到 15 帧）", #selector(setExposure), tag: 0)
        NSApp.mainMenu = main
    }

    func validateMenuItem(_ m: NSMenuItem) -> Bool {
        let o = pipe.options
        switch m.action {
        case #selector(menuView(_:)): m.state = m.tag == o.mode.rawValue ? .on : .off
        case #selector(toggleSticks): m.state = o.skeleton ? .on : .off
        case #selector(toggleFlip): m.state = o.flip ? .on : .off
        case #selector(menuRatio(_:)): m.state = m.tag == o.ratio.rawValue ? .on : .off
        case #selector(swapHalves): m.title = o.ratio == .oneToTwo ? "换另一位舞者控制" : "上下半身互换"; return o.ratio != .oneToOne
        case #selector(toggleOSC): m.state = sending ? .on : .off
        case #selector(setScope(_:)): m.state = m.tag == scope.rawValue ? .on : .off; return !pipe.isRecording
        case #selector(setExposure(_:)): m.state = Float(m.tag) == exposure ? .on : .off
        case #selector(toggleRecord): m.title = pipe.isRecording ? "停止录制" : "开始录制"; return !saving && tutorial == nil
        case #selector(startTutorial): return tutorial == nil && !pipe.isRecording && !saving
        default: break
        }
        return true
    }
}

// MARK: 自检（构建脚本用）

extension AppController {
    /// 运行几秒，存一张界面图和一份统计，然后退出
    private func selfCheck(_ dir: String, after s: Double, record: Bool) {
        if record { DispatchQueue.main.asyncAfter(deadline: .now() + s * 0.35) { [self] in toggleRecord() } }
        DispatchQueue.main.asyncAfter(deadline: .now() + s) { [self] in
            var walked = 0                                    // --walk：像第一次打开那样启动，教程出来了就一页页点完
            if CommandLine.arguments.contains("--walk") { while let t = tutorial { t.forward(); walked += 1 } }
            refresh(); window.contentView?.layoutSubtreeIfNeeded()
            let st = pipe.currentStats, rs = pipe.recordStatus
            func sheet(_ s: NSSize) -> NSBitmapImageRep {             // 每个点两个像素、标准色：不管接的是什么屏幕，截图都一样
                let r = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: Int(s.width * 2), pixelsHigh: Int(s.height * 2), bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
                                         colorSpaceName: .calibratedRGB, bytesPerRow: 0, bitsPerPixel: 0)!.retagging(with: .sRGB)!
                r.size = s; return r
            }
            let size = window.contentView!.bounds.size, page = sheet(size)
            NSGraphicsContext.saveGraphicsState(); NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: page)
            NSGraphicsContext.current?.imageInterpolation = .high
            NSColor.black.setFill(); NSRect(origin: .zero, size: size).fill()
            if let c = canvas.canvas, let cg = CIContext().createCGImage(CIImage(cvPixelBuffer: c), from: CGRect(x: 0, y: 0, width: 1920, height: 1080)) {
                let f = canvas.frame, k = min(f.width / 1920, f.height / 1080), w = 1920 * k, h = 1080 * k
                NSImage(cgImage: cg, size: .zero).draw(in: NSRect(x: f.midX - w / 2, y: f.midY - h / 2, width: w, height: h))
            }
            for v in [bar!, statusPlate!, seekPlate!, messagePlate!] where !v.isHidden {
                NSColor(white: 0.12, alpha: 0.9).setFill(); NSBezierPath(roundedRect: v.frame, xRadius: 12, yRadius: 12).fill()
                let r = sheet(v.bounds.size); v.cacheDisplay(in: v.bounds, to: r); r.draw(in: v.frame, from: .zero, operation: .sourceOver, fraction: 1, respectFlipped: true, hints: nil)
            }
            if let t = tutorial { let r = sheet(t.bounds.size); t.layoutSubtreeIfNeeded(); t.cacheDisplay(in: t.bounds, to: r); r.draw(in: t.frame, from: .zero, operation: .sourceOver, fraction: 1, respectFlipped: true, hints: nil) }
            NSGraphicsContext.restoreGraphicsState()
            // 每个按钮在窗口里的位置（原点在左下角），做说明图时按它标注
            let controls = (bar.subviews.compactMap { $0 as? NSStackView }.first?.arrangedSubviews ?? []).filter { !$0.isHidden }.map { v -> String in
                let r = v.convert(v.bounds, to: nil); return "\(Int(r.minX)),\(Int(r.minY)),\(Int(r.width)),\(Int(r.height))" }.joined(separator: ";")
            if let p = page.representation(using: .png, properties: [:]) { try? p.write(to: URL(fileURLWithPath: dir + "/check.png")) }
            try? "status=\(status)\nstats=\(st)\nrecord=\(String(describing: rs))\nosc=\(String(describing: pipe.osc.current)) sent=\(pipe.osc.sent) trouble=\(pipe.osc.trouble ?? "无")\nbar=\(bar.frame) controls=\(controls) window=\(window.contentView!.bounds.size)\nsubtitle=\(window.subtitle)\napp=\(Bundle.main.bundlePath)\nroot=\(recordingsRoot.path)\ntutorial=\(tutorial.map { "第 \($0.index + 1) 页" } ?? "没有开着") walked=\(walked)\nline=\(buildLine ?? "没有")\n".write(toFile: dir + "/check.txt", atomically: true, encoding: .utf8)
            NSApp.perform(#selector(NSApplication.terminate(_:)), with: nil, afterDelay: 0)
        }
    }

    /// 把每个按键、按钮和菜单都按一遍，核对结果，写进 drive.txt，然后退出
    private func drive(_ dir: String) {
        let id = Bundle.main.bundleIdentifier ?? "", u = UserDefaults.standard, saved = u.persistentDomain(forName: id)      // 自检不能改掉平时的设置
        var log = "", bad = 0, skipped = 0, steps: [(String, Double, () -> Void, () -> Bool)] = [], before = pipe.options, nudged: Float = 0, at = 0.0, frame = 0, folder: URL?, made: [URL] = []
        func event(_ c: String, _ f: NSEvent.ModifierFlags, _ code: UInt16) -> NSEvent { NSEvent.keyEvent(with: .keyDown, location: .zero, modifierFlags: f, timestamp: 0, windowNumber: window.windowNumber, context: nil, characters: c, charactersIgnoringModifiers: c, isARepeat: false, keyCode: code)! }
        func press(_ c: String, _ code: UInt16 = 0) { before = pipe.options; nudged = pipe.renderer.compositor.splicer.nudge; canvas.keyDown(with: event(c, [], code)) }
        func menu(_ c: String, _ f: NSEvent.ModifierFlags = .command) { before = pipe.options; if NSApp.mainMenu?.performKeyEquivalent(with: event(c, f, 0)) != true { log += "菜单没有响应 \(c)\n" } }
        func step(_ n: String, wait: Double = 0.12, _ go: @escaping () -> Void, _ ok: @escaping () -> Bool) { steps.append((n, wait, go, ok)) }
        func fields(_ v: NSView?) -> [NSTextField] { (v?.subviews ?? []).flatMap { ($0 as? NSTextField).map { [$0] } ?? fields($0) }.filter { $0.isEditable } }
        func sheet(_ press: String) { func find(_ v: NSView?) -> NSButton? { (v as? NSButton).flatMap { $0.title == press ? $0 : nil } ?? v?.subviews.lazy.compactMap(find).first }; find(window.attachedSheet?.contentView)?.performClick(nil) }
        var o: RenderOptions { pipe.options }
        func all() -> [URL] { ((try? FileManager.default.contentsOfDirectory(at: recordingsRoot, includingPropertiesForKeys: nil)) ?? []).filter { !$0.lastPathComponent.hasPrefix(".") } }
        func near() -> Double { max(0.15, playback.map { 3 * $0.duration / Double($0.count) } ?? 0) }              // 慢的电脑一秒只录得到几张，离得最近的一张也可能差零点几秒
        let old = Set(all().map(\.lastPathComponent))              // 测试开始前就有的录制，一份都不碰
        func newest() -> URL? { all().filter { !old.contains($0.lastPathComponent) }.max { $0.lastPathComponent < $1.lastPathComponent } }
        func info(_ u: URL?) -> [String: Any] { u.flatMap { try? Data(contentsOf: $0.appendingPathComponent(RecFile.session)) }.flatMap { try? JSONSerialization.jsonObject(with: $0) as? [String: Any] } ?? [:] }

        step("有画面", wait: 3, {}, { [self] in status == .running && canvas.canvas != nil })
        for (key, make) in [("按键", { (i: Int) in press(["q", "w", "e"][i]) }), ("菜单", { i in menu("\(i + 1)", [.command, .option]) }), ("按钮", { [self] i in before = o; ratioPicker.selectedSegment = i; pickRatio() })] as [(String, (Int) -> Void)] {
            for (i, q) in Ratio.allCases.enumerated() { step("\(key) \(q.title)", wait: 0.3, { make(i) }, { [self] in o.ratio == q && ratioPicker.selectedSegment == i && swapButton.isEnabled == (i > 0) && swapButton.title == (i == 1 ? "换舞者" : "上下互换") }) }
        }
        step("S 上下互换", { press("s") }, { o.upperIsFirst != before.upperIsFirst }); step("菜单 上下互换", { menu("s") }, { o.upperIsFirst != before.upperIsFirst })
        step("按钮 上下互换", { [self] in before = o; swapButton.performClick(nil) }, { o.upperIsFirst != before.upperIsFirst })
        step("1:1 里 S 不起作用", { press("q"); press("s") }, { o.upperIsFirst == before.upperIsFirst }); step("回到 2:3", { press("e") }, { o.ratio == .twoToThree })
        for m in ViewMode.allCases { step("按键 \(m.rawValue) \(m.title)", wait: 0.25, { press("\(m.rawValue)") }, { [self] in o.mode == m && viewPicker.selectedSegment == m.rawValue }) }
        for m in ViewMode.allCases { step("菜单 \(m.rawValue)", { menu("\(m.rawValue)") }, { o.mode == m }) }
        step("按钮 同场", { [self] in viewPicker.selectedSegment = 2; pickView() }, { o.mode == .room })
        for how in [press, { menu($0, .command); _ = $1 }] as [(String, UInt16) -> Void] {
            step("火柴人开关", { how("b", 0) }, { [self] in o.skeleton != before.skeleton && (stickButton.state == .on) == o.skeleton }); step("镜像开关", { how("m", 0) }, { [self] in o.flip != before.flip && (flipButton.state == .on) == o.flip })
        }
        step("→ 微调拼接", { press("", 124) }, { [self] in pipe.renderer.compositor.splicer.nudge == nudged + 20 }); step("← 微调拼接", { press("", 123) }, { [self] in pipe.renderer.compositor.splicer.nudge == nudged - 20 })
        step("P 重新选人", { press("p") }, { [self] in message.stringValue == "已重新选人" && !messagePlate.isHidden }); step("重新选人后又认出两人", wait: 1, {}, { [self] in pipe.currentStats.dancers == 2 })
        step("停止发送骨架", { [self] in if !sending { toggleOSC() }; menu("t") }, { [self] in !sending && pipe.osc.current == nil }); step("恢复发送骨架", { menu("t") }, { [self] in sending && pipe.osc.current == target })
        step("地址窗口打开", wait: 0.6, { [self] in editTarget() }, { [self] in fields(window.attachedSheet?.contentView).count == 2 })
        step("端口填错会提示", wait: 1.2, { [self] in fields(window.attachedSheet?.contentView).last?.stringValue = "99"; sheet("开始发送") }, { [self] in target.port != 99 && window.attachedSheet != nil }); step("关掉提示", wait: 0.8, { sheet("好") }, { [self] in window.attachedSheet == nil })
        step("地址窗口再打开", wait: 0.6, { [self] in editTarget() }, { [self] in fields(window.attachedSheet?.contentView).count == 2 })
        step("改端口生效", wait: 0.8, { [self] in fields(window.attachedSheet?.contentView).last?.stringValue = "7109"; sheet("开始发送") }, { [self] in target.port == 7109 && pipe.osc.current?.port == 7109 && window.attachedSheet == nil })
        step("R 开始录制", wait: 2.5, { press("r") }, { [self] in pipe.isRecording && recordButton.title == "停止" && !recordLabel.isHidden }); step("录制时不能换来源", { [self] in startDemo() }, { [self] in pipe.isRecording })
        step("录制时切换模式", wait: 0.6, { press("w"); press("5") }, { [self] in o.ratio == .oneToTwo && pipe.isRecording })
        step("R 停止录制", wait: 2, { press("r") }, { [self] in !pipe.isRecording && !saving && message.stringValue.hasPrefix("已保存") })
        step("回放刚才的录制", wait: 1.5, { [self] in folder = newest(); if let f = folder { made.append(f); openRecording(f) } }, { [self] in playback != nil && status == .running && !seekPlate.isHidden && pipe.currentStats.dancers == 2 })      // 两位舞者都定下来再往下，后面要在暂停时看拼接
        step("空格 暂停", wait: 0.4, { press(" ", 49) }, { [self] in playback?.isPaused == true }); step("→ 下一帧", wait: 0.4, { [self] in at = slider.doubleValue; frame = playback?.shown ?? 0; press("", 124) }, { [self] in playback?.shown == frame + 1 && slider.doubleValue > at }); step("← 上一帧", wait: 0.4, { [self] in at = slider.doubleValue; frame = playback?.shown ?? 0; press("", 123) }, { [self] in playback?.shown == frame - 1 && slider.doubleValue < at })
        step("暂停时换模式", wait: 0.5, { press("2"); press("e") }, { o.ratio == .twoToThree && o.mode == .room })
        step("暂停时换模式，第三个人还在", wait: 0.5, {}, { [self] in pipe.currentStats.hasSplice && pipe.renderer.compositor.opacity == 1 })
        step("暂停时上下互换", wait: 0.5, { press("s") }, { o.upperIsFirst != before.upperIsFirst })
        step("暂停时上下互换，第三个人还在", wait: 0.5, {}, { [self] in pipe.renderer.compositor.drivers.0 == (o.upperIsFirst ? 0 : 1) && pipe.renderer.compositor.opacity == 1 })
        step("拖动进度条", wait: 0.6, { [self] in slider.doubleValue = 1; seek() }, { [self] in abs(slider.doubleValue - 1) < near() }); step("空格 继续", wait: 0.4, { press(" ", 49) }, { [self] in playback?.isPaused == false })
        step("回放时录制", wait: 1.5, { press("r") }, { [self] in pipe.isRecording }); step("只录骨骼和画面", wait: 1.5, { press("r") }, { [self] in if let n = newest(), n != made.last { made.append(n) }; let i = info(made.last); return !pipe.isRecording && i["scope"] as? String == "skeleton" && i["complete"] as? Bool == true })
        step("回到演示", wait: 2, { [self] in startDemo() }, { [self] in playback == nil && status == .running && seekPlate.isHidden && pipe.currentStats.dancers == 2 })

        // 教程：打开、点下一步走完、恢复原来的设置；看到一半打开别的画面就收起来
        var was = pipe.options
        step("打开教程", wait: 0.4, { [self] in press("1"); press("w"); was = pipe.options; startTutorial() }, { [self] in tutorial?.index == 0 && tutorial?.clipped == false && o.mode == .trio && o.ratio == .twoToThree && canvas.frame.minY >= tutorial!.reach })
        step("教程里 R 不会开始录制", { press("r") }, { [self] in !pipe.isRecording && tutorial != nil })
        for i in 1..<10 {
            step("教程第 \(i + 1) 页", wait: 0.25, { [self] in if i % 2 == 0 { press("", 36) } else { tutorial?.next.performClick(nil) } }, { [self] in
                guard let t = tutorial, t.index == i, !t.clipped else { return false }
                let v: NSView? = [3: swapButton, 4: ratioPicker, 5: viewPicker, 6: recordButton, 7: openButton, 9: fullButton][i]
                guard let v else { return true }
                let c = v.convert(NSPoint(x: v.bounds.midX, y: v.bounds.midY), to: window.contentView!), hit = window.contentView!.hitTest(c)      // 圈出来的控件：能试的点得到，不能试的点不到
                return t.ring?.contains(t.convert(c, from: window.contentView!)) == true && ((hit === v || hit?.isDescendant(of: v) == true) == [3, 4, 5].contains(i))
            })
        }
        step("教程里试一下上下互换", { [self] in for _ in 0..<6 { press("", 123) }; before = o; swapButton.performClick(nil) }, { [self] in tutorial?.index == 3 && o.upperIsFirst != before.upperIsFirst })
        step("教程走完，设置恢复", wait: 0.4, { for _ in 0..<7 { press("", 124) } }, { [self] in tutorial == nil && o.mode == was.mode && o.ratio == was.ratio && o.upperIsFirst == was.upperIsFirst && u.bool(forKey: AppController.taught) && canvas.frame.minY == AppController.strip })
        step("跳过教程", wait: 0.3, { [self] in startTutorial(); press("", 53) }, { [self] in tutorial == nil && message.stringValue.contains("帮助") })
        let locked = (CGSessionCopyCurrentDictionary() as? [String: Any])?["CGSSessionScreenIsLocked"] as? Bool == true      // 锁屏时系统不让任何窗口进全屏
        step("正在变成全屏时按 Esc，教程还在", wait: 3, { [self] in startTutorial(); fullScreen(); press("", 53) }, { [self] in tutorial != nil && !zooming && window.styleMask.contains(.fullScreen) != locked })
        step("全屏看教程，Esc 先退出全屏" + (locked ? "（没测：Mac 锁着屏，进不了全屏）" : ""), wait: 3, { if !locked { press("", 53) } }, { [self] in tutorial != nil && !window.styleMask.contains(.fullScreen) && !zooming })
        step("再按一次 Esc 才跳过教程", wait: 0.3, { press("", 53) }, { [self] in tutorial == nil })
        step("教程看到一半去回放", wait: 1.5, { [self] in startTutorial(); openRecording(folder!) }, { [self] in tutorial == nil && playback != nil && status == .running })
        step("回放时看教程，看完接着回放", wait: 2, { [self] in startTutorial(); for _ in 0..<10 { press("", 36) } }, { [self] in tutorial == nil && playback?.folder == folder && status == .running })
        step("再回到演示", wait: 2, { [self] in startDemo() }, { [self] in playback == nil && status == .running && pipe.currentStats.dancers == 2 })

        step("再录一段，不等保存完就退出", wait: 2, { press("r") }, { [self] in pipe.isRecording })

        func run(_ i: Int) {
            guard i < steps.count else {
                let q = pipe.currentStats, v = ProcessInfo.processInfo.operatingSystemVersion
                log += String(format: "　macOS %d.%d.%d，%@，每秒 %.1f 张，认人 %.1f 毫秒，画图 %.1f 毫秒\n", v.majorVersion, v.minorVersion, v.patchVersion, GPU.shared.device.name, q.fps, q.visionMs, q.gpuMs)
                press("r"); made.append(newest()!)                // 退出后由 tools/test-mac.py --app 检查这一份是否完整
                log += bad > 0 ? "\(bad) 项不对，共 \(steps.count) 项\n" : skipped > 0 ? "\(steps.count - skipped) 项正常，\(skipped) 项没测\n" : "全部 \(steps.count) 项正常\n"; for f in made { log += "测试录制：\(f.path)\n" }
                try? log.write(toFile: dir + "/drive.txt", atomically: true, encoding: .utf8)
                u.setPersistentDomain(saved ?? [:], forName: id); u.synchronize()
                NSApp.perform(#selector(NSApplication.terminate(_:)), with: nil, afterDelay: 0); return
            }
            try? log.write(toFile: dir + "/drive.txt", atomically: true, encoding: .utf8)      // 每做完一步存一次，半路停下也看得出做到哪里
            let (n, wait, go, ok) = steps[i], start = CACurrentMediaTime(); go()
            func look() {
                refresh(); let good = ok(), late = CACurrentMediaTime() - start - wait, s = pipe.currentStats
                if !good && late < max(5, 20 / max(s.fps, 0.5)) { DispatchQueue.main.asyncAfter(deadline: .now() + 0.2, execute: look); return }      // 慢的电脑再等等：最多 5 秒，或者二十张画面的时间
                // 云端的 Mac 没有神经网络芯片，认一次人要一秒多，两张画面隔得太远，拼不出第三个人
                if !good && s.visionMs > 300 && n.hasSuffix("第三个人还在") { skipped += 1; log += String(format: "－ \(n)（没测：这台电脑认一次人要 %.1f 秒，来不及拼接）\n", s.visionMs / 1000); return run(i + 1) }
                if !good { bad += 1 }
                log += "\(good ? "✓" : "✗") \(n)\(good ? late > 0.5 ? String(format: "（慢了 %.1f 秒）", late) : "" : "　现在：\(o.ratio.title) 上身=\(o.upperIsFirst) 视图\(o.mode.rawValue) 火柴人\(o.skeleton) 镜像\(o.flip) 微调\(pipe.renderer.compositor.splicer.nudge) \(pipe.currentStats.people)人 发送\(sending):\(target.port) 录制\(pipe.isRecording) 提示“\(message.stringValue)” 进度\(slider.doubleValue) 来源\(status)")\n"
                run(i + 1)
            }
            DispatchQueue.main.asyncAfter(deadline: .now() + wait, execute: look)
        }
        run(0)
    }
}
