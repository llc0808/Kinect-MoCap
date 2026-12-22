import Foundation
import Accelerate
import os

/// 真机：自动连接、掉线自动重连，并把彩色和时间最接近的深度配成一帧。
final class KinectSource: FrameSource {
    @Locked private(set) var calibration: Calibration?
    let title = "Kinect v2"                                   // 序列号只存在录制里，不显示：截图会发到网上
    @Locked var onFrame: ((SensorFrame) -> Void)?
    @Locked var onStatus: ((SourceStatus) -> Void)?
    @Locked var sink: RawSink?
    /// 限制曝光时间（毫秒）让彩色保持 30 帧；0 = 相机全自动（暗处会掉到 15 帧）。
    var exposureMs: Float = 16 { didSet { control.async { [self] in if let d = device { kb_set_exposure(d, exposureMs) } } } }

    private let control = DispatchQueue(label: "kinect.control")
    private let decodeQueue = DispatchQueue(label: "kinect.decode", qos: .userInteractive)
    private let lock = NSLock()
    private var device: OpaquePointer?, running = false        // 只在 control 队列里用
    private var pendingColor: (Data, RawMeta)?
    private var decoding = false
    private var depths: [([UInt16], [UInt16]?, RawMeta)] = []
    private var lastColor = 0.0, lastDepth = 0.0, index = 0
    private let decoder = JPEGDecoder()
    private static let logLock = NSLock()
    private static var lastErrors: [String] = []

    func start() {
        kb_set_log({ _, level, msg in
            guard level <= 2, let msg else { return }
            let s = String(cString: msg)
            KinectSource.logLock.lock(); KinectSource.lastErrors = Array((KinectSource.lastErrors + [s]).suffix(6)); KinectSource.logLock.unlock()
            FileHandle.standardError.write(Data("[driver] \(s)\n".utf8))
        }, nil)
        control.async { [self] in running = true; connect() }
    }

    func stop() { control.sync { running = false; close() } }

    private func close() {
        if let d = device { device = nil; kb_close(d) }     // 会等回调全部结束；驱动给硬件留了 4 秒复位时间
    }

    private func connect() {
        guard running, device == nil else { return }
        onStatus?(.connecting("正在连接 Kinect…"))
        KinectSource.logLock.lock(); KinectSource.lastErrors = []; KinectSource.logLock.unlock()
        lock.lock(); depths = []; pendingColor = nil; lock.unlock()          // 重新连接后设备时钟从头走，旧画面不能再拿来配对
        var err = [CChar](repeating: 0, count: 256)
        let me = Unmanaged.passUnretained(self).toOpaque()
        let d = kb_open({ ctx, p, n, m in
            Unmanaged<KinectSource>.fromOpaque(ctx!).takeUnretainedValue().gotColor(Data(bytes: p!, count: n), m)
        }, { ctx, z, ir, m in
            Unmanaged<KinectSource>.fromOpaque(ctx!).takeUnretainedValue().gotDepth(z!, ir, m)
        }, me, &err, err.count)
        guard let d else {
            onStatus?(.waiting(KinectSource.explain(String(cString: err))))
            control.asyncAfter(deadline: .now() + 2) { [weak self] in self?.connect() }
            return
        }
        device = d
        var c = KBCalibration()
        kb_calibration(d, &c)
        calibration = Calibration(
            ir: .init(fx: c.fx, fy: c.fy, cx: c.cx, cy: c.cy, k1: c.k1, k2: c.k2, k3: c.k3, p1: c.p1, p2: c.p2),
            color: .init(fx: c.cfx, fy: c.cfy, cx: c.ccx, cy: c.ccy, shift_d: c.shift_d, shift_m: c.shift_m,
                         mx: withUnsafeBytes(of: &c.mx) { Array($0.bindMemory(to: Float.self)) }, my: withUnsafeBytes(of: &c.my) { Array($0.bindMemory(to: Float.self)) }),
            serial: withUnsafeBytes(of: &c.serial) { String(cString: $0.bindMemory(to: CChar.self).baseAddress!) },
            firmware: withUnsafeBytes(of: &c.firmware) { String(cString: $0.bindMemory(to: CChar.self).baseAddress!) }, mirrored: true)
        kb_set_exposure(d, exposureMs)
        lock.lock(); lastColor = hostNow(); lastDepth = lastColor; lock.unlock()
        onStatus?(.running)
        control.asyncAfter(deadline: .now() + 1) { [weak self] in self?.watch() }
    }

    private func watch() {
        guard running, let d = device else { return }
        var s = KBStatus()
        kb_status(d, &s)
        lock.lock(); let quiet = hostNow() - max(lastColor, lastDepth); lock.unlock()
        if s.state == 3 || s.state == 4 || quiet > 3 {
            onStatus?(.waiting(s.state == 3 ? "Kinect 断开了，请检查 USB 和电源，插好后会自动恢复" : "Kinect 没有数据，正在重新连接…"))
            close()
            control.asyncAfter(deadline: .now() + 1) { [weak self] in self?.connect() }
            return
        }
        control.asyncAfter(deadline: .now() + 1) { [weak self] in self?.watch() }
    }

    private static func explain(_ e: String) -> String {
        logLock.lock(); let log = lastErrors.joined(separator: " "); logLock.unlock()
        if e == "no_device" { return "没有找到 Kinect。请确认电源适配器已通电、USB 线已插好" }
        if log.localizedCaseInsensitiveContains("USB 2") || log.contains("SuperSpeed") { return "Kinect 接在了 USB 2 速度上。请直接插到 Mac 机身上；用转接头时，要买写着 USB 3.0 的" }
        if log.contains("BUSY") || log.contains("ACCESS") || log.contains("claim") { return "Kinect 正被别的程序占用，稍后自动重试" }
        return "Kinect 暂时打不开，正在重试（\(e)）"
    }

    // MARK: 驱动线程回调：只拷贝，立即返回

    private func meta(_ m: KBMeta) -> RawMeta {
        RawMeta(timestamp: m.timestamp, sequence: m.sequence, hostTime: hostNow(), exposure: m.exposure, gain: m.gain, gamma: m.gamma)
    }

    private func gotDepth(_ z: UnsafePointer<Float>, _ ir: UnsafePointer<Float>?, _ km: KBMeta) {
        func u16(_ p: UnsafePointer<Float>, _ hi: Float) -> [UInt16] {
            var t = [Float](repeating: 0, count: K2.depthCount), out = [UInt16](repeating: 0, count: K2.depthCount)
            for i in 0..<K2.depthCount { let v = p[i]; t[i] = v.isFinite ? v : 0 }
            var lo: Float = 0, h = hi
            vDSP_vclip(t, 1, &lo, &h, &t, 1, vDSP_Length(K2.depthCount))
            vDSP_vfixru16(t, 1, &out, 1, vDSP_Length(K2.depthCount))
            return out
        }
        let m = meta(km), d = u16(z, 8000), i = ir.map { u16($0, 65535) }
        lock.lock()
        lastDepth = m.hostTime
        depths.append((d, i, m)); if depths.count > 4 { depths.removeFirst() }
        lock.unlock()
        sink?.depth(d, i, m)
    }

    private func gotColor(_ jpeg: Data, _ km: KBMeta) {
        let m = meta(km)
        sink?.color(jpeg, m)
        lock.lock()
        lastColor = m.hostTime
        pendingColor = (jpeg, m)                 // 只保留最新一帧：显示宁可跳帧也不积压延迟
        let kick = !decoding
        decoding = true
        lock.unlock()
        if kick { decodeQueue.async { [weak self] in self?.drain() } }
    }

    private func drain() {
        while true {
            lock.lock()
            guard let (jpeg, m) = pendingColor else { decoding = false; lock.unlock(); return }
            pendingColor = nil
            let near = depths.min { tickGap($0.2.timestamp, m.timestamp) < tickGap($1.2.timestamp, m.timestamp) }
            lock.unlock()
            guard let pb = decoder.decode(jpeg) else { continue }
            let f = SensorFrame(color: pb)
            f.colorJPEG = jpeg; f.hostTime = m.hostTime; f.colorTimestamp = m.timestamp; f.colorSequence = m.sequence
            f.exposure = m.exposure; f.gain = m.gain; f.gamma = m.gamma
            f.index = index; index += 1
            if let n = near, tickGap(n.2.timestamp, m.timestamp) < 800 {     // 100 ms 以内才算同一时刻
                f.depth = n.0; f.ir = n.1; f.depthTimestamp = n.2.timestamp; f.depthSequence = n.2.sequence
            }
            onFrame?(f)
        }
    }
}
