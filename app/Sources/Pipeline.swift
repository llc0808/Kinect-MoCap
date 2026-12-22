import Foundation
import CoreVideo

struct PipelineStats { var fps = 0.0, latencyMs = 0.0, visionMs = 0.0, gpuMs = 0.0, people = 0, dancers = 0, hasSplice = false, skipped = 0, colorFPS = 0.0, exposure: Float = 0 }

/// 传感器 → 识别 → 合成 → 显示 / 录制。处理线程只取最新一帧，忙不过来就跳帧，画面不会越来越滞后。
final class Pipeline {
    let tracker = BodyTracker(), renderer = ViewRenderer(), avatars = AvatarMaker(), osc = OSCSender()
    @Locked private(set) var source: FrameSource?
    /// 画布就绪（处理线程回调）。
    var onCanvas: ((CVPixelBuffer) -> Void)?
    var onStatus: ((SourceStatus) -> Void)?

    private let q = DispatchQueue(label: "pipeline", qos: .userInteractive), switching = DispatchQueue(label: "pipeline.switch", qos: .userInitiated)
    private let lock = NSLock(), saves = DispatchGroup()
    private var pending: (SensorFrame, FrameSource)?, busy = false, stale = false, optionsValue = RenderOptions()
    private var recorder: Recorder?
    private var maps: CalibrationMaps?, mapsKey = ""
    private var stats = PipelineStats(), times: [Double] = [], arrivals: [Double] = []
    private var last: TrackedFrame?

    var options: RenderOptions {
        get { lock.lock(); defer { lock.unlock() }; return optionsValue }
        set { lock.lock(); optionsValue = newValue; lock.unlock() }
    }
    var currentStats: PipelineStats { lock.lock(); defer { lock.unlock() }; return stats }
    var isRecording: Bool { lock.lock(); defer { lock.unlock() }; return recorder != nil }
    var recordStatus: RecordStats? { lock.lock(); let r = recorder; lock.unlock(); return r?.status }

    /// 换数据来源。旧来源在后台关闭（真机要几秒），完成后才启动新的。
    func use(_ s: FrameSource) {
        let old = source
        source = s
        s.onStatus = { [weak self, weak s] st in guard let self, let s, self.source === s else { return }; self.onStatus?(st) }
        s.onFrame = { [weak self, weak s] f in guard let self, let s, self.source === s else { return }; self.accept(f, s) }
        // 旧来源的人物、地面和镜头参数都不能带过来
        perform { [self] in tracker.resetSource(); avatars.reset(); renderer.compositor.splicer.forget(keeping: []); maps = nil; mapsKey = ""; last = nil }
        // 一个一个来。连着换几次时，中间那个来源不能在被换掉以后才启动
        switching.async { [weak self] in old?.stop(); if self?.source === s { s.start() } }
    }

    func shutdown() { osc.aim(nil); let s = source; source = nil; switching.sync { s?.stop() }; q.sync {} }

    /// 在处理线程上安全地修改追踪器、合成器状态。
    func perform(_ job: @escaping () -> Void) { q.async(execute: job) }

    private func accept(_ f: SensorFrame, _ s: FrameSource) {
        lock.lock()
        if pending != nil { stats.skipped += 1 }
        pending = (f, s)
        arrivals.append(hostNow()); if arrivals.count > 31 { arrivals.removeFirst() }
        if arrivals.count > 2 { stats.colorFPS = Double(arrivals.count - 1) / max(1e-3, arrivals.last! - arrivals[0]) }
        let kick = !busy
        busy = true
        lock.unlock()
        if kick { q.async { [weak self] in self?.drain() } }
    }

    private func drain() {
        lock.lock()
        guard let (f, s) = pending else { busy = false; lock.unlock(); return }
        pending = nil
        let o = optionsValue, r = recorder
        lock.unlock()
        if s === source { autoreleasepool { process(f, s, o, r) } }
        q.async { [weak self] in self?.drain() }        // 每帧重新排队，停止录制、切换设置等操作才插得进来
    }

    private func process(_ f: SensorFrame, _ s: FrameSource, _ o: RenderOptions, _ r: Recorder?) {
        if let c = s.calibration {
            let key = c.serial + "\(c.ir.fx)\(c.color.shift_m)"
            if key != mapsKey { maps = CalibrationMaps(c); mapsKey = key }
        }
        if f.cut { tracker.resetSlots(); avatars.reset() }
        let t = tracker.process(f, maps: maps)
        last = t
        output(t, o, r)
        let now = hostNow()
        times.append(now); if times.count > 31 { times.removeFirst() }
        lock.lock()
        stats.fps = times.count > 2 ? Double(times.count - 1) / max(1e-3, now - times[0]) : 0
        stats.latencyMs = (now - f.hostTime) * 1000; stats.visionMs = t.visionMs
        stats.people = t.bodies.count; stats.dancers = (0..<2).filter { t.slot($0) != nil }.count; stats.exposure = f.exposure
        lock.unlock()
    }

    private func output(_ t: TrackedFrame, _ o: RenderOptions, _ r: Recorder?) {
        let a = avatars.make(t, o, maps: maps)
        osc.send(a, time: t.sensor.hostTime)             // 先发骨架再画图，TouchDesigner 那边延迟最小
        let canvas = renderer.render(t, avatars: a, maps: maps, options: o)
        r?.tracked(t, a, canvas: canvas)
        onCanvas?(canvas)
        lock.lock(); stats.gpuMs = renderer.gpuMs; stats.hasSplice = a.shared != nil; lock.unlock()
    }

    /// 改了视图选项。画面在动时下一帧就会用上；停住时（暂停、断线）把最后一帧重画一遍。
    func redraw() {
        lock.lock(); let first = !stale; stale = true; lock.unlock()
        guard first else { return }                      // 已经有一次在排队，拖动视角时不会越积越多
        q.async { [self] in
            lock.lock(); stale = false; let idle = !busy; lock.unlock()
            guard let t = last else { return }
            if idle, hostNow() - t.sensor.hostTime > 0.1 { output(t, options, nil) } else {
                q.asyncAfter(deadline: .now() + 0.1) { [self] in if last === t { redraw() } }
            }
        }
    }

    // MARK: 录制

    func startRecording(root: URL, scope: Recorder.Scope) throws -> URL {
        let s = source, r = try Recorder(root: root, calibration: s?.calibration, source: s?.title ?? "", scope: scope)
        lock.lock(); recorder = r; lock.unlock()
        s?.sink = r
        return r.folder
    }

    /// 停止并等待写盘完成；完成后在主线程回调。
    func stopRecording(_ done: @escaping (URL, RecordStats) -> Void) {
        saves.enter()
        DispatchQueue.global(qos: .userInitiated).async { [self] in
            defer { saves.leave() }
            guard let (u, s) = finishRecording() else { return }
            DispatchQueue.main.async { done(u, s) }
        }
    }

    /// 停止录制并等到全部写完。不要在主线程调用。
    @discardableResult
    func finishRecording() -> (URL, RecordStats)? {
        lock.lock(); let r = recorder; recorder = nil; lock.unlock()
        guard let r else { return nil }
        source?.sink = nil
        q.sync {}                                      // 正在处理的这一帧也要进录制
        return (r.folder, r.stop())
    }

    /// 等正在后台保存的录制写完。退出程序前调用。
    func waitForSaves() { saves.wait() }
}
