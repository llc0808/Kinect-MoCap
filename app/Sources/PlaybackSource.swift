import Foundation
import Compression

/// 回放录制的原始数据。骨骼识别和拼接会重新计算，所以以后算法改进了，旧录制也能用上。
final class PlaybackSource: FrameSource {
    let calibration: Calibration?
    let folder: URL
    var title: String { "回放 · \(folder.lastPathComponent)" }
    @Locked var onFrame: ((SensorFrame) -> Void)?
    @Locked var onStatus: ((SourceStatus) -> Void)?
    /// 用不上：回放时只录骨骼和画面，原始数据在被回放的那次录制里已经有了。
    @Locked var sink: RawSink?
    var loop = true
    /// 供进度条使用：当前秒数。
    var onPosition: ((Double) -> Void)?

    private struct C { var ticks: UInt32, seq: UInt32, time: Double, off: UInt64, len: Int, exposure: Float, gain: Float, gamma: Float }
    private struct D { var at: Int, ticks: UInt32, seq: UInt32, time: Double, hasIR: Bool }
    private let color: [C], depth: [D]
    private let q = DispatchQueue(label: "playback", qos: .userInteractive)
    private let ch: FileHandle, dh: FileHandle?, ih: FileHandle?
    private let decoder = JPEGDecoder()
    private var pos = 0, last = -1000, running = false, paused = false, generation = 0, base = 0.0, served = 0
    private let lock = NSLock()

    var duration: Double { color.last.map { $0.time - color[0].time } ?? 0 }
    var count: Int { color.count }
    var isPaused: Bool { lock.lock(); defer { lock.unlock() }; return paused }
    /// 画面上是第几帧
    var shown: Int { lock.lock(); defer { lock.unlock() }; return max(last, 0) }

    init(_ folder: URL) throws {
        self.folder = folder
        func bad(_ s: String) -> NSError { NSError(domain: "Playback", code: 1, userInfo: [NSLocalizedDescriptionKey: s]) }
        guard let d = try? Data(contentsOf: folder.appendingPathComponent(RecFile.session)), let o = try? JSONSerialization.jsonObject(with: d) as? [String: Any], o["format"] as? String == "Kinect-MoCap" else {
            throw bad("这个文件夹不是一次录制。请选里面以日期和时间命名的那个文件夹，例如 2026-01-01_20-00-00。")
        }
        guard o["scope"] as? String != "skeleton" else { throw bad("这次录制只存了骨骼和画面，没有原始数据，不能回放。可以直接打开里面的“画面.mp4”。") }
        if let c = o["calibration"], let j = try? JSONSerialization.data(withJSONObject: c) { calibration = try? JSONDecoder().decode(Calibration.self, from: j) } else {
            // 录制里没有标定时，找录制旁边的 calibration.json，再找上两级的 calibration 文件夹（同一台传感器以前在 Mac 上读到的）
            let shelf = folder.deletingLastPathComponent().deletingLastPathComponent().appendingPathComponent("calibration")
            let files = ((try? FileManager.default.contentsOfDirectory(at: shelf, includingPropertiesForKeys: nil)) ?? []).filter { $0.pathExtension == "json" && !$0.lastPathComponent.hasPrefix("._") }.sorted { $0.path < $1.path }
            calibration = ([folder.appendingPathComponent("calibration.json")] + files).lazy.compactMap { try? JSONDecoder().decode(Calibration.self, from: Data(contentsOf: $0)) }.first
        }
        func rows(_ name: String) -> [[Substring]] {
            guard let s = try? String(contentsOf: folder.appendingPathComponent(name), encoding: .utf8) else { return [] }
            return s.split(separator: "\n").dropFirst().map { $0.split(separator: ",", omittingEmptySubsequences: false) }
        }
        let cURL = folder.appendingPathComponent(RecFile.color), dURL = folder.appendingPathComponent(RecFile.depth)
        func size(_ u: URL) -> UInt64 { (try? FileManager.default.attributesOfItem(atPath: u.path)[.size] as? UInt64) ?? 0 }
        let cSize = size(cURL), dFrames = Int(size(dURL)) / (K2.depthCount * 2)
        // 录制若意外中断，索引和数据可能差最后几帧，只用两边都完整的部分
        color = rows(RecFile.colorIndex).compactMap { r in
            guard r.count >= 9, let t = UInt32(r[1]), let s = UInt32(r[2]), let h = Double(r[3]), let o = UInt64(r[4]), let n = Int(r[5]), n > 0, o + UInt64(n) <= cSize else { return nil }
            return C(ticks: t, seq: s, time: h, off: o, len: n, exposure: Float(r[6]) ?? 0, gain: Float(r[7]) ?? 0, gamma: Float(r[8]) ?? 0)
        }
        depth = rows(RecFile.depthIndex).compactMap { r in
            guard r.count >= 5, let i = Int(r[0]), i < dFrames, let t = UInt32(r[1]), let s = UInt32(r[2]), let h = Double(r[3]) else { return nil }
            return D(at: i, ticks: t, seq: s, time: h, hasIR: r[4] == "1")
        }
        guard !color.isEmpty else { throw bad("录制里没有彩色画面") }
        ch = try FileHandle(forReadingFrom: cURL)
        dh = try? FileHandle(forReadingFrom: dURL); ih = try? FileHandle(forReadingFrom: folder.appendingPathComponent(RecFile.ir))
    }

    func start() { lock.lock(); running = true; lock.unlock(); onStatus?(.running); restart(at: 0) }
    func stop() { lock.lock(); running = false; generation += 1; lock.unlock(); q.sync {} }

    func togglePause() {
        // 播放时 pos 已经指着下一帧。暂停时退回画面上的那一帧，之后单步从它算起
        lock.lock(); paused.toggle(); if paused { pos = max(last, 0) }; let p = paused, i = pos; lock.unlock()
        if !p { restart(at: i) }
    }
    func seek(_ seconds: Double) {
        let t = color[0].time + seconds, i = color.firstIndex { $0.time >= t } ?? color.count - 1
        if isPaused { show(i) } else { restart(at: i) }
    }
    func step(_ n: Int) { lock.lock(); if !paused { paused = true; pos = max(last, 0) }; generation += 1; let i = min(max(0, pos + n), color.count - 1); lock.unlock(); show(i) }

    /// 暂停时显示某一帧。跳到远处的话同一帧多送几次，骨架才稳得下来。
    private func show(_ i: Int) {
        lock.lock(); pos = i; let g = generation; lock.unlock()
        q.async { [self] in
            for k in 0..<(abs(i - last) > 15 ? 6 : 1) {
                lock.lock(); let current = g == generation && pos == i; lock.unlock()
                guard current else { return }
                if k > 0 { usleep(45_000) }
                emit(i)
            }
        }
    }

    private func restart(at i: Int) {
        lock.lock(); pos = i; generation += 1; let g = generation; base = hostNow() - color[i].time; lock.unlock()
        q.async { [self] in run(g) }
    }

    private func run(_ g: Int) {
        lock.lock()
        guard running, g == generation, !paused else { lock.unlock(); return }
        let i = pos, due = base + color[i].time
        lock.unlock()
        let wait = due - hostNow()
        if wait > 0.001 { q.asyncAfter(deadline: .now() + wait) { [self] in run(g) }; return }
        // 处理跟不上时跳到当前该播的帧，保持原速
        var k = i
        while k + 1 < color.count, base + color[k + 1].time <= hostNow() { k += 1 }
        emit(k)
        lock.lock()
        guard g == generation else { lock.unlock(); return }
        pos = paused ? k : k + 1
        let end = pos >= color.count
        if end { pos = 0; if loop { base = hostNow() + 0.03 - color[0].time } else { paused = true } }
        lock.unlock()
        if end && !loop { onStatus?(.ended); return }
        q.async { [self] in run(g) }
    }

    /// 取一帧（测试也会直接调用）。
    func frame(_ i: Int) -> SensorFrame? {
        let c = color[i]
        guard (try? ch.seek(toOffset: c.off)) != nil, let j = try? ch.read(upToCount: c.len), j.count == c.len, let pb = decoder.decode(j) else { return nil }
        let f = SensorFrame(color: pb)
        f.index = i; f.colorJPEG = j; f.colorTimestamp = c.ticks; f.colorSequence = c.seq; f.hostTime = c.time; f.exposure = c.exposure; f.gain = c.gain; f.gamma = c.gamma
        if let d = nearest(c) {
            func read(_ h: FileHandle?) -> [UInt16]? {
                let n = K2.depthCount * 2
                guard let h, (try? h.seek(toOffset: UInt64(d.at) * UInt64(n))) != nil, let b = try? h.read(upToCount: n), b.count == n else { return nil }
                return b.withUnsafeBytes { Array($0.bindMemory(to: UInt16.self)) }
            }
            f.depth = read(dh); f.ir = d.hasIR ? read(ih) : nil; f.depthTimestamp = d.ticks; f.depthSequence = d.seq
        }
        return f
    }

    /// 和这张彩色画面同一时刻的深度。先按电脑时间找到附近，再按设备时钟挑最近的：
    /// 录到一半重新连接过的话，设备时钟会从头走，不能直接拿它查找。
    private func nearest(_ c: C) -> D? {
        var lo = 0, hi = depth.count
        while lo < hi { let m = (lo + hi) / 2; if depth[m].time < c.time { lo = m + 1 } else { hi = m } }
        let d = depth[max(0, lo - 12)..<min(depth.count, lo + 12)].min { tickGap($0.ticks, c.ticks) < tickGap($1.ticks, c.ticks) }
        return d.flatMap { tickGap($0.ticks, c.ticks) < 800 && abs($0.time - c.time) < 1 ? $0 : nil }
    }

    private func emit(_ i: Int) {
        guard let f = frame(i) else { return }
        let c = color[i]
        f.hostTime = hostNow(); f.index = served; served += 1
        f.cut = i < last - 3 || i > last + 15; lock.lock(); last = i; lock.unlock()
        onPosition?(c.time - color[0].time)
        onFrame?(f)
    }
}
