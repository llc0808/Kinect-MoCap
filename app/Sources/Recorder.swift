import Foundation
import AVFoundation
import Compression
import simd

/// 录制目录里的文件名，录制和回放共用。
enum RecFile {
    static let session = "session.json", color = "color.mjpg", colorIndex = "color_index.csv", depth = "depth.u16", ir = "ir.u16", depthIndex = "depth_index.csv"
    static let bodies = "bodies.jsonl", bodiesCSV = "bodies.csv", index = "bodyindex.z", indexIndex = "bodyindex_index.csv", video = "画面.mp4"
}

/// 顺序写文件：先攒到 1 MB 再落盘。一旦出错就不再写，只记住第一个错误。
private final class Appender {
    private let h: FileHandle
    private var buf = Data()
    private(set) var offset: UInt64 = 0, error: Error?
    init(_ url: URL) throws {
        guard FileManager.default.createFile(atPath: url.path, contents: nil) else { throw CocoaError(.fileWriteUnknown, userInfo: [NSFilePathErrorKey: url.path]) }
        h = try FileHandle(forWritingTo: url)
    }
    func write(_ d: Data) {
        offset += UInt64(d.count)
        buf.append(d)
        if buf.count > 1 << 20 { flush() }
    }
    func line(_ s: String) { write(Data((s + "\n").utf8)) }
    func flush() { attempt { if !buf.isEmpty { try h.write(contentsOf: buf) } }; buf.removeAll(keepingCapacity: true) }
    func close() { flush(); attempt { try h.synchronize() }; try? h.close() }
    private func attempt(_ f: () throws -> Void) { if error == nil { do { try f() } catch let e { error = e } } }
    var problem: String? { error.map(Recorder.plain) }
}

struct RecordStats {
    var seconds = 0.0, colorFrames = 0, depthFrames = 0, bodyFrames = 0, dropped = 0, gaps = 0, bytes: UInt64 = 0
    var error: String?                 // 数据写不进磁盘
    var videoError: String?            // 只有画面视频出了问题，数据不受影响
}

/// 录制。原始数据直接来自驱动回调，与显示处理无关；写盘跟不上时宁可计数报告，也不悄悄丢帧。
final class Recorder: RawSink {
    enum Scope: Int { case everything = 0, skeleton = 1 }      // 全部数据 / 只要骨骼和画面
    private struct Raw { let color, colorIdx, depth, ir, depthIdx, index, indexIdx: Appender }

    /// 写盘出错的原因，给用户看
    static func plain(_ error: Error) -> String {
        let e = error as NSError, inner = e.userInfo[NSUnderlyingErrorKey] as? NSError ?? e
        if inner.domain == NSPOSIXErrorDomain, inner.code == Int(EFBIG) { return "这个盘是 FAT32 格式，一个文件最大 4 GB，已经满了。请换一个 exFAT 或 APFS 格式的盘再录。" }
        return (error as? CocoaError)?.code == .fileWriteOutOfSpace ? "磁盘已经满了" : "硬盘可能断开了（\(error.localizedDescription)）"
    }
    /// 这个盘是不是 FAT32 格式：一个文件最大 4 GB，全部数据录五分钟就到顶了
    static func isFAT32(_ u: URL) -> Bool {
        var s = statfs(); guard statfs(u.path, &s) == 0 else { return false }
        return withUnsafeBytes(of: &s.f_fstypename) { $0.starts(with: Array("msdos".utf8)) }
    }

    let folder: URL, scope: Scope
    private let q = DispatchQueue(label: "recorder", qos: .userInitiated)
    private let vq = DispatchQueue(label: "recorder.video", qos: .userInitiated)      // 视频单独排队，编码器偶尔卡一下不会耽误数据
    private let lock = NSLock()
    private var queued = 0, queuedVideo = 0, open = true
    private var stats = RecordStats(), written: UInt64 = 0, videoFrames = 0, videoDrops = 0
    private var lastColorSeq: UInt32?, lastDepthSeq: UInt32?
    private let start = hostNow(), startDate = Date()
    private let raw: Raw?, bodies: Appender, table: Appender, files: [Appender]
    private var indexCount = 0, flushed = 0.0                   // 只在写盘队列里用
    private var writer: AVAssetWriter?, input: AVAssetWriterInput?, adaptor: AVAssetWriterInputPixelBufferAdaptor?
    private var lastVideo = CMTime.invalid                      // 只在视频队列里用
    private var meta: [String: Any]
    /// 写盘队列里最多积压这么多字节（约 12 秒的数据），超过才丢帧并计数
    private static let limit = 700 << 20
    /// 等着编码的画面最多几张（每张 8 MB）
    private static let videoLimit = 20

    init(root: URL, calibration: Calibration?, source: String, scope: Scope, video: Bool = true) throws {
        self.scope = scope
        let f = DateFormatter(); f.locale = Locale(identifier: "en_US_POSIX"); f.dateFormat = "yyyy-MM-dd_HH-mm-ss"
        var dir = root.appendingPathComponent(f.string(from: startDate)), n = 2
        while FileManager.default.fileExists(atPath: dir.path) { dir = root.appendingPathComponent(f.string(from: startDate) + "_\(n)"); n += 1 }
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        folder = dir
        func file(_ n: String) throws -> Appender { try Appender(dir.appendingPathComponent(n)) }
        bodies = try file(RecFile.bodies); table = try file(RecFile.bodiesCSV)
        table.line(Recorder.columns)
        if scope == .everything {
            let r = try Raw(color: file(RecFile.color), colorIdx: file(RecFile.colorIndex), depth: file(RecFile.depth), ir: file(RecFile.ir), depthIdx: file(RecFile.depthIndex), index: file(RecFile.index), indexIdx: file(RecFile.indexIndex))
            r.colorIdx.line("frame,device_ticks,sequence,host_seconds,offset,bytes,exposure_ms,gain,gamma")
            r.depthIdx.line("frame,device_ticks,sequence,host_seconds,has_ir")
            r.indexIdx.line("frame,depth_ticks,offset,bytes")
            raw = r; files = [bodies, table, r.color, r.colorIdx, r.depth, r.ir, r.depthIdx, r.index, r.indexIdx]
        } else { raw = nil; files = [bodies, table] }
        meta = ["format": "Kinect-MoCap", "version": 1, "source": source, "started": ISO8601DateFormatter().string(from: startDate), "complete": false,
                "scope": scope == .everything ? "everything" : "skeleton",
                "color": ["width": 1920, "height": 1080, "file": RecFile.color, "encoding": "JPEG, original camera data, concatenated"],
                "depth": ["width": 512, "height": 424, "file": RecFile.depth, "encoding": "uint16 little-endian, millimetres, 0 = invalid"],
                "infrared": ["width": 512, "height": 424, "file": RecFile.ir, "encoding": "uint16 little-endian"],
                "bodyIndex": ["width": 512, "height": 424, "file": RecFile.index, "encoding": "uint8 per pixel, zlib (raw deflate) per frame, 0-5 = body, 255 = none"],
                "timestampUnit": "device clock, 0.125 ms per tick", "joints": KJoint.allCases.map { $0.name },
                "mirroredImage": calibration?.mirrored ?? true]
        if let c = calibration, let d = try? JSONEncoder().encode(c), let o = try? JSONSerialization.jsonObject(with: d) { meta["calibration"] = o }
        try saveMeta()
        if video { try startVideo(dir.appendingPathComponent(RecFile.video)) }
    }

    private func saveMeta() throws {
        try JSONSerialization.data(withJSONObject: meta, options: [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]).write(to: folder.appendingPathComponent(RecFile.session), options: .atomic)
    }

    private func startVideo(_ url: URL) throws {
        let w = try AVAssetWriter(outputURL: url, fileType: .mp4)
        w.movieFragmentInterval = CMTime(seconds: 2, preferredTimescale: 600)     // 断电或崩溃时前面的画面仍能播放
        let i = AVAssetWriterInput(mediaType: .video, outputSettings: [AVVideoCodecKey: AVVideoCodecType.hevc, AVVideoWidthKey: 1920, AVVideoHeightKey: 1080,
            AVVideoCompressionPropertiesKey: [AVVideoAverageBitRateKey: 16_000_000, AVVideoExpectedSourceFrameRateKey: 30, AVVideoMaxKeyFrameIntervalKey: 60]])
        i.expectsMediaDataInRealTime = true
        let a = AVAssetWriterInputPixelBufferAdaptor(assetWriterInput: i, sourcePixelBufferAttributes: nil)
        w.add(i)
        guard w.startWriting() else { throw w.error ?? CocoaError(.fileWriteUnknown) }
        w.startSession(atSourceTime: .zero)
        writer = w; input = i; adaptor = a
    }

    var status: RecordStats {
        lock.lock(); defer { lock.unlock() }
        var s = stats
        s.bytes = written + UInt64(videoFrames) * 66_000        // 视频按码率估算
        if open { s.seconds = hostNow() - start }
        return s
    }

    /// 排队写一份数据。队列满了就不写，记一次丢失。
    private func enqueue(_ bytes: Int, _ job: @escaping () -> Void) {
        lock.lock(); defer { lock.unlock() }
        guard open else { return }
        if queued + bytes > Recorder.limit { stats.dropped += 1; return }
        queued += bytes
        // 在锁内入队：stop() 关门之后不会再有新任务排到收尾工作后面
        q.async { [self] in
            job()
            if hostNow() - flushed > 1 { files.forEach { $0.flush() }; flushed = hostNow() }     // 突然断电最多丢一秒
            let e = files.lazy.compactMap { $0.problem }.first, n = files.reduce(0) { $0 + $1.offset }
            lock.lock(); queued -= bytes; written = n; if stats.error == nil { stats.error = e }; lock.unlock()
        }
    }
    /// 计数加一，返回这是第几个（从 0 起）
    private func tally(_ k: WritableKeyPath<RecordStats, Int>) -> Int { lock.lock(); defer { lock.unlock() }; stats[keyPath: k] += 1; return stats[keyPath: k] - 1 }

    private func gap(_ last: inout UInt32?, _ seq: UInt32) {
        if let l = last, seq > l &+ 1, seq - l < 10_000 { stats.gaps += Int(seq - l - 1) }
        last = seq
    }

    // MARK: 原始数据（驱动线程）

    func color(_ jpeg: Data, _ m: RawMeta) {
        guard let raw else { return }
        lock.lock(); gap(&lastColorSeq, m.sequence); lock.unlock()
        enqueue(jpeg.count) { [self] in
            raw.colorIdx.line("\(tally(\.colorFrames)),\(m.timestamp),\(m.sequence),\(String(format: "%.6f", m.hostTime - start)),\(raw.color.offset),\(jpeg.count),\(m.exposure),\(m.gain),\(m.gamma)")
            raw.color.write(jpeg)
        }
    }

    func depth(_ d: [UInt16], _ r: [UInt16]?, _ m: RawMeta) {
        guard let raw else { return }
        lock.lock(); gap(&lastDepthSeq, m.sequence); lock.unlock()
        enqueue(K2.depthCount * 4) { [self] in
            raw.depthIdx.line("\(tally(\.depthFrames)),\(m.timestamp),\(m.sequence),\(String(format: "%.6f", m.hostTime - start)),\(r == nil ? 0 : 1)")
            d.withUnsafeBytes { raw.depth.write(Data($0)) }
            if let r { r.withUnsafeBytes { raw.ir.write(Data($0)) } } else { raw.ir.write(Data(count: K2.depthCount * 2)) }
        }
    }

    // MARK: 处理结果（处理线程）

    func tracked(_ f: TrackedFrame, _ avatars: Avatars, canvas: CVPixelBuffer) {
        let t = f.sensor.hostTime - start
        guard t >= 0 else { return }
        // 只带走要写的几个数，不留住整帧：一帧连画面有十几 MB，写盘一慢内存就会撑满
        let note = Note(t: t, color: f.sensor.colorTimestamp, depth: f.sensor.depth == nil ? nil : f.sensor.depthTimestamp, floor: f.floor), people = f.bodies
        enqueue(40_000) { [self] in
            let (json, rows) = Recorder.text(note, people, avatars, frame: tally(\.bodyFrames))
            bodies.line(json); table.write(Data(rows.utf8))
        }
        if let raw, f.bodyIndex.count == K2.depthCount {
            let map = f.bodyIndex, ticks = f.sensor.depthTimestamp
            enqueue(map.count) { [self] in
                var out = Data(count: map.count + 1024)
                let c = out.withUnsafeMutableBytes { o in compression_encode_buffer(o.bindMemory(to: UInt8.self).baseAddress!, map.count + 1024, map, map.count, nil, COMPRESSION_ZLIB) }
                guard c > 0 else { return }
                raw.indexIdx.line("\(indexCount),\(ticks),\(raw.index.offset),\(c)"); indexCount += 1
                raw.index.write(out.prefix(c))
            }
        }
        lock.lock(); defer { lock.unlock() }
        guard writer != nil, open else { return }
        guard queuedVideo < Recorder.videoLimit else { videoDrops += 1; return }
        queuedVideo += 1
        vq.async { [self] in
            let ok = append(canvas, CMTime(seconds: t, preferredTimescale: 90_000)), failed = writer?.status == .failed
            lock.lock(); queuedVideo -= 1; if ok { videoFrames += 1 } else { videoDrops += 1 }
            if failed, stats.videoError == nil { stats.videoError = writer?.error?.localizedDescription ?? "未知原因" }; lock.unlock()
        }
    }

    private func append(_ pb: CVPixelBuffer, _ t: CMTime) -> Bool {
        guard let writer, let input, let adaptor, !lastVideo.isValid || t > lastVideo else { return false }
        for _ in 0..<250 where writer.status == .writing && !input.isReadyForMoreMediaData { usleep(2000) }       // 编码器偶尔要喘口气
        guard writer.status == .writing, input.isReadyForMoreMediaData, adaptor.append(pb, withPresentationTime: t) else { return false }
        lastVideo = t
        return true
    }

    /// 收尾。会等全部数据写完；在后台线程调用。
    func stop() -> RecordStats {
        lock.lock()
        guard open else { let s = stats; lock.unlock(); return s }
        open = false; stats.seconds = hostNow() - start
        lock.unlock()
        q.sync {}; vq.sync {}
        files.forEach { $0.close() }
        var late = false
        if let writer, let input, writer.status == .writing {
            if lastVideo.isValid {
                input.markAsFinished()
                let s = DispatchSemaphore(value: 0)
                writer.finishWriting { s.signal() }
                late = s.wait(timeout: .now() + 60) == .timedOut
            } else { writer.cancelWriting() }
        }
        lock.lock()
        if stats.error == nil { stats.error = files.lazy.compactMap { $0.problem }.first }
        if stats.videoError == nil, let w = writer, late || w.status == .failed { stats.videoError = late ? "收尾超时" : w.error?.localizedDescription ?? "未知原因" }
        lock.unlock()
        let s = status
        meta["complete"] = s.error == nil && s.videoError == nil
        meta["stats"] = ["seconds": s.seconds, "colorFrames": s.colorFrames, "depthFrames": s.depthFrames, "bodyFrames": s.bodyFrames, "videoFrames": videoFrames,
                         "framesNotWritten": s.dropped, "framesMissingFromSensor": s.gaps, "videoFramesSkipped": videoDrops] as [String: Any]
        if let e = s.error ?? s.videoError { meta["error"] = e }
        try? saveMeta()
        return s
    }

    // MARK: 骨骼的文字格式

    struct Note { var t: Double, color: UInt32, depth: UInt32?, floor: SIMD4<Float>? }
    private static let hands = ["unknown", "not_tracked", "open", "closed", "lasso"], states = ["not_tracked", "inferred", "tracked"]
    static let columns = (["frame", "time_s", "dancers", "avatars", "shared_upper", "shared_lower", "role", "tracking_id", "body_index", "hand_left", "hand_right", "lean_x", "lean_y", "clipped_edges"]
        + KJoint.allCases.flatMap { j in ["x", "y", "z", "qx", "qy", "qz", "qw", "color_x", "color_y", "depth_x", "depth_y", "state"].map { "\(j.name)_\($0)" } }).joined(separator: ",")

    /// 一帧骨架写成一行 JSON，同时每人写一行表格（Excel、Numbers、TouchDesigner、Blender 脚本都能直接读）。没有的数 JSON 里是 null，表格里留空。
    static func text(_ note: Note, _ bodies: [Body], _ avatars: Avatars, frame: Int) -> (json: String, rows: String) {
        func n(_ v: Float, _ d: Int = 4) -> String { v.isFinite ? String(format: "%.\(d)f", v) : "null" }
        let time = String(format: "%.6f", note.t), shared = avatars.shared
        let by = shared == nil ? ["", ""] : ["person\(avatars.upper + 1)", "person\(avatars.lower + 1)"]
        var list: [String] = [], rows = ""
        for (b, role) in bodies.map({ ($0, $0.slot == 0 ? "person1" : ($0.slot == 1 ? "person2" : "other")) }) + (shared.map { [($0, "shared")] } ?? []) {
            var js: [String] = []
            var row = [String(frame), time, String(avatars.ratio.dancers), String(avatars.ratio.avatars), by[0], by[1], role, String(b.trackingId), String(b.index),
                       hands[b.handLeft.rawValue], hands[b.handRight.rawValue], n(b.lean.x, 3), n(b.lean.y, 3), String(b.clippedEdges)]
            for (i, j) in b.joints.enumerated() {
                let v = j.orientation.vector
                let p = b.flat ? ["null", "null", "null"] : [n(j.position.x), n(j.position.y), n(j.position.z)], q = [n(v.x), n(v.y), n(v.z), n(v.w)]
                let c = [n(j.color.x, 1), n(j.color.y, 1)], d = [n(j.depth.x, 1), n(j.depth.y, 1)]
                js.append("{\"j\":\(i),\"s\":\(j.state.rawValue),\"p\":[\(p.joined(separator: ","))],\"q\":[\(q.joined(separator: ","))],\"c\":[\(c.joined(separator: ","))],\"d\":[\(d.joined(separator: ","))],\"conf\":\(n(j.confidence, 2))}")
                row += (p + q + c + d).map { j.state == .notTracked || $0 == "null" ? "" : $0 } + [states[j.state.rawValue]]
            }
            rows += row.joined(separator: ",") + "\n"
            list.append("{\"trackingId\":\(b.trackingId),\"bodyIndex\":\(b.index),\"role\":\"\(role)\",\"handLeft\":\(b.handLeft.rawValue),\"handLeftConfidence\":\(n(b.handLeftConfidence, 2)),\"handRight\":\(b.handRight.rawValue),\"handRightConfidence\":\(n(b.handRightConfidence, 2)),\"lean\":[\(n(b.lean.x, 3)),\(n(b.lean.y, 3))],\"clippedEdges\":\(b.clippedEdges),\"joints\":[\(js.joined(separator: ","))]}")
        }
        let who = shared == nil ? "" : ",\"sharedUpper\":\"\(by[0])\",\"sharedLower\":\"\(by[1])\""
        let floor = note.floor.map { "[\(n($0.x)),\(n($0.y)),\(n($0.z)),\(n($0.w))]" } ?? "null"
        return ("{\"t\":\(time),\"colorTicks\":\(note.color),\"depthTicks\":\(note.depth.map(String.init) ?? "null"),\"floor\":\(floor),\"ratio\":\"\(avatars.ratio.title)\"\(who),\"bodies\":[\(list.joined(separator: ","))]}", rows)
    }
}
