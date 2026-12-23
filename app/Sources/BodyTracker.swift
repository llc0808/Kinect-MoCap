import Foundation
import Vision
import CoreVideo
import simd

/// 一帧的追踪结果，供拼接、显示和录制共用。
final class TrackedFrame {
    let sensor: SensorFrame
    var bodies: [Body] = []
    var labels: LabelMap?                    // 每像素属于哪个实例
    var masks: [Int: CVPixelBuffer] = [:]    // 槽位 -> 512x384 浮点遮罩
    let grid = ColorDepthGrid()
    var bodyIndex: [UInt8] = []              // 512x424，同 SDK BodyIndexFrame：0–5 = 哪个人，255 = 没有人
    var floor: SIMD4<Float>?                 // 地面方程，同 SDK FloorClipPlane：xyz 法线 + w 高度
    var visionMs = 0.0
    init(_ s: SensorFrame) { sensor = s }
    func slot(_ i: Int) -> Body? { bodies.first { $0.slot == i } }
}

struct LabelMap {
    let w: Int, h: Int
    let data: [UInt8]
    init(_ pb: CVPixelBuffer) {
        CVPixelBufferLockBaseAddress(pb, .readOnly); defer { CVPixelBufferUnlockBaseAddress(pb, .readOnly) }
        let w = CVPixelBufferGetWidth(pb), h = CVPixelBufferGetHeight(pb)
        let bpr = CVPixelBufferGetBytesPerRow(pb), base = CVPixelBufferGetBaseAddress(pb)!.assumingMemoryBound(to: UInt8.self)
        var d = [UInt8](repeating: 0, count: w * h)
        d.withUnsafeMutableBufferPointer { o in for y in 0..<h { memcpy(o.baseAddress! + y * w, base + y * bpr, w) } }
        self.w = w; self.h = h; data = d
    }
    @inline(__always) func at(_ px: SIMD2<Float>) -> Int {
        guard px.valid else { return 0 }
        let x = Int(px.x * Float(w) / 1920), y = Int(px.y * Float(h) / 1080)
        return x >= 0 && y >= 0 && x < w && y < h ? Int(data[y * w + x]) : 0
    }
}

/// 拇指单独处理。照片里能直接看到它，但常常隔几帧才看见一次，偶尔还会认到别处去（别人的手、背景）。
/// 它长在手上：小臂转到哪里，先跟到哪里；再慢慢靠向直接看到的位置，没看到时靠向平常的位置（由真人录制里看清楚的 929 次定出来）。
/// 相对小臂每秒最多动 1.2 米，所以不会突然跳出去。
struct Thumb {
    private var at = SIMD3<Float>(repeating: 0), arm = SIMD3<Float>(repeating: 0)      // 上一刻：拇指相对手腕的位置，小臂的方向
    /// seen：看到拇指的那条视线（经过的一点，相对手腕；方向）；forearm：肘到腕；inward：从这只手指向身体另一侧的方向；front：身体正前方。
    /// 返回拇指相对手腕的位置（米），以及这一次看到的能不能信
    mutating func follow(_ seen: (SIMD3<Float>, SIMD3<Float>)?, forearm: SIMD3<Float>, inward: SIMD3<Float>, front: SIMD3<Float>, _ dt: Float) -> (at: SIMD3<Float>, sure: Bool) {
        let n = simd_length(forearm), l = clampf(n, 0.12, 0.35), first = simd_length(arm) == 0, dir = n > 1e-3 ? forearm / n : first ? SIMD3(0, -1, 0) : arm
        // 平常在小臂旁边，朝身体内侧、略微向前。手臂向两侧平举时，内侧和小臂在一条线上，就靠“向前”
        var side = inward + front * 0.5; side -= dir * simd_dot(side, dir)
        let usual = forearm * 0.54 + side * (0.22 * l / max(simd_length(side), 0.2))
        // 照片看不出远近：取视线上离平常位置最近的一点。小臂正对着镜头时尤其重要
        let v = seen.map { $0.0 + $0.1 * simd_dot(usual - $0.0, $0.1) }.flatMap { simd_length($0) < 0.85 * l ? $0 : nil }
        if first || simd_dot(arm, dir) <= -0.99 { at = usual } else { at = simd_quatf(from: arm, to: dir).act(at) }      // 一下子掉了个头，就不知道该往哪边转，直接回到平常的位置
        var step = ((v ?? usual) - at) * (1 - exp(-dt / (v == nil ? 0.25 : 0.06)))
        step *= min(1, 1.2 * dt / max(simd_length(step), 1e-6))
        at += step; at *= min(1, 0.72 * l / max(simd_length(at), 1e-6)); arm = dir
        return (at, v != nil)
    }
}

final class BodyTracker {
    struct Track {
        var id: Int, seat = 0, z: Float = 0, body = Body(), lastSeen = 0.0, look: [Float] = []
        let fitter = SkeletonFitter()
        var last: Body?, fit: SFResult?, fitAt = -10.0    // 上一次的完整骨架，以及它是哪一刻的姿势
        var hits = 0                                      // 确认过几帧，刚出现的先观察
        var solid = 0                                     // 有几帧在深度画面里确实有一具身体。玻璃和镜子里的倒影、海报上的人没有
        var known: Bool { hits >= 3 && solid >= 3 }
        var f2 = [OneEuro](repeating: OneEuro(2.5, 0.012), count: 50)
        var f3 = [OneEuro](repeating: OneEuro(1.6, 3.5), count: 75), filteredAt = -10.0      // 只有退路 refine 才用这两组滤波
        var hands = [KHand](repeating: .unknown, count: 2), handConf: [Float] = [0, 0], handAt = [0.0, 0.0]      // 左、右手各记各的
        var tips = [SIMD2<Float>?](repeating: nil, count: 4) // 左指尖 左拇指 右指尖 右拇指
        var tipWrist = [SIMD2<Float>?](repeating: nil, count: 2)      // 得到指尖位置时手腕在哪
        var thumbs = [Thumb(), Thumb()]
        /// 三维还没算出来时手腕在画面里的位置：先用这一帧的检测，没检测到就用上一帧的
        func wrist(_ side: Int) -> SIMD2<Float>? {
            let k = side == 0 ? KJoint.WristLeft : .WristRight
            if body[k].confidence > 0.12 { return body[k].color }
            return last.flatMap { $0[k].state != .notTracked && $0[k].color.valid ? $0[k].color : nil }
        }
    }
    struct Slot { var track = -1; var look: [Float] = []; var lastSeen = -100.0 }

    private(set) var tracks: [Track] = []
    private(set) var slots = [Slot(), Slot()]
    private(set) var settled = false                      // 一号、二号的左右次序定下来了没有
    private var arrived = 0.0, crossed = 0.0, still: (at: [SIMD3<Float>], since: Double)?
    private var nextId = 1, lastTime = 0.0, frameNo = 0
    private var floor: SIMD4<Float>?
    private let scene = sm_create()!                      // 地面和背景，由深度画面学出来
    private let q = DispatchQueue(label: "vision", qos: .userInteractive, attributes: .concurrent)
    private let poseReq = VNDetectHumanBodyPoseRequest(), maskReq = VNGeneratePersonInstanceMaskRequest()
    private let handReq: VNDetectHumanHandPoseRequest = { let r = VNDetectHumanHandPoseRequest(); r.maximumHandCount = 4; return r }()

    func resetSlots() { slots = [Slot(), Slot()]; tracks = []; settled = false; crossed = 0; still = nil; sm_forget(scene) }
    /// 换了数据来源：人和地面都重新认
    func resetSource() { resetSlots(); floor = nil; sm_reset(scene); lastTime = 0; frameNo = 0 }
    deinit { sm_destroy(scene) }

    // MARK: 主流程

    func process(_ s: SensorFrame, maps: CalibrationMaps?) -> TrackedFrame {
        let out = TrackedFrame(s), t0 = hostNow()
        let now = s.hostTime
        let dt = Float(clampf(Float(now - lastTime), 1 / 120, 0.2)); lastTime = now
        frameNo += 1
        let doHands = frameNo % 2 == 0
        let g = DispatchGroup(), pb = s.colorPixels
        var found: [Points] = []
        q.async(group: g) { found = self.detect(pb) }
        q.async(group: g) { try? VNImageRequestHandler(cvPixelBuffer: pb).perform([self.maskReq]) }
        if doHands { q.async(group: g) { try? VNImageRequestHandler(cvPixelBuffer: pb).perform([self.handReq]) } }
        if let d = s.depth, let maps { out.grid.build(depth: d, maps: maps) }
        g.wait()
        let observation = maskReq.results?.first
        if let o = observation { out.labels = LabelMap(o.instanceMask) }
        let mirrored = maps?.cal.mirrored ?? true

        var detections: [Body] = []
        for p in found { if let b = lift(p, mirrored: mirrored) { detections.append(b) } }
        assignInstances(&detections, out.labels)
        // 同一个人被检测两次时只留关节更可靠的那个。按关节位置判断，不能按遮罩：超过 4 人时遮罩会把几个人并成一块
        detections.sort { quality($0) > quality($1) }
        var unique: [Body] = []
        for d in detections where !unique.contains(where: { same($0, d) }) { unique.append(d) }
        detections = Array(joinFragments(unique).prefix(K2.maxBodies))
        let zs = detections.map { torsoDepth($0, out) ?? 0 }
        handReq.maximumHandCount = max(4, min(12, detections.count * 2))
        let looks = detections.map { appearance($0, s.colorPixels, out.labels) }
        associate(detections, looks, zs, maps, now: now)

        let live = tracks.indices.filter { tracks[$0].lastSeen == now }
        // 先按二维骨骼把深度像素分给每个人，求解时各用各的表面
        if let d = s.depth, let maps { separate(d, maps, out, live, now) } else { for i in live { tracks[i].solid += 1 } }
        out.floor = floor                                     // 这一帧没有深度画面时，地面还在原来的地方
        if doHands { assignHands((handReq.results ?? []).compactMap(BodyTracker.hand), live, now) } else { for i in live { carryTips(&tracks[i], now) } }
        let solved = independentJoints ? [:] : fit(live, out, maps, now)
        for i in live {
            var fitted = true
            if let r = solved[i], let maps { apply(r, &tracks[i], maps, s) } else if !coast(&tracks[i], maps, now) { refine(&tracks[i], out, maps: maps, dt: dt, now); fitted = false }
            synthesize(&tracks[i], maps: maps, fitted: fitted, dt)
            tracks[i].last = tracks[i].body
            tracks[i].body.clippedEdges = clipped(tracks[i].body.instance, out.labels)
        }
        tracks.removeAll { now - $0.lastSeen > ($0.known ? 1.5 : 0.1) }
        updateSlots(now)
        for t in tracks where t.lastSeen == now && t.known {
            var b = t.body
            b.trackingId = t.id
            b.index = t.seat
            b.slot = slots.firstIndex { $0.track == t.id } ?? -1
            out.bodies.append(b)
            if b.slot >= 0, b.instance > 0, let o = observation { out.masks[b.slot] = try? o.generateMask(forInstances: IndexSet(integer: b.instance)) }
        }
        out.bodies.sort { ($0.slot < 0 ? 9 : $0.slot, $0.trackingId) < ($1.slot < 0 ? 9 : $1.slot, $1.trackingId) }
        out.visionMs = (hostNow() - t0) * 1000
        return out
    }

    // MARK: 2D -> 3D

    private typealias V = VNHumanBodyPoseObservation.JointName
    // 表面到关节中心的距离（米），深度相机只能看到身体表面
    private static let inset: [KJoint: Float] = [.SpineBase: 0.11, .SpineShoulder: 0.08, .Head: 0.09, .ShoulderLeft: 0.06, .ShoulderRight: 0.06,
        .ElbowLeft: 0.04, .ElbowRight: 0.04, .WristLeft: 0.025, .WristRight: 0.025, .HipLeft: 0.09, .HipRight: 0.09,
        .KneeLeft: 0.055, .KneeRight: 0.055, .AnkleLeft: 0.04, .AnkleRight: 0.04]

    private typealias Points = [V: SIMD3<Float>]          // 彩色像素 x、y，和置信度

    /// 先在整幅画面里找到人，再把每个人单独放大检测一遍。检测网络的输入分辨率是固定的，人占得越满越准：真人录制上误差小了一成半。
    private func detect(_ pb: CVPixelBuffer) -> [Points] {
        func read(_ o: VNHumanBodyPoseObservation, _ r: CGRect) -> Points {
            ((try? o.recognizedPoints(.all)) ?? [:]).compactMapValues { q in
                q.confidence > 0.05 ? SIMD3(Float(r.minX + q.location.x * r.width) * 1920, Float(1 - r.minY - q.location.y * r.height) * 1080, q.confidence) : nil }
        }
        try? VNImageRequestHandler(cvPixelBuffer: pb).perform([poseReq])
        var all = (poseReq.results ?? []).map { read($0, CGRect(x: 0, y: 0, width: 1, height: 1)) }
        // 人多时先照顾正在参与拼接的两个人，其余按大小排；最多放大 3 个，保证跟得上画面
        let stars = slots.compactMap { s in tracks.first { $0.id == s.track }?.last?[.SpineShoulder].color }
        var jobs: [(i: Int, box: CGRect, rank: Float)] = []
        for (i, p) in all.enumerated() {
            let v = p.values.filter { $0.z > 0.12 }; guard v.count >= 6 else { continue }
            let x0 = v.map(\.x).min()!, x1 = v.map(\.x).max()!, y0 = v.map(\.y).min()!, y1 = v.map(\.y).max()!, size = max(x1 - x0, y1 - y0); guard size > 60 else { continue }
            let l = max(0, x0 - size * 0.12), r = min(1920, x1 + size * 0.12), t = max(0, y0 - size * 0.12), b = min(1080, y1 + size * 0.10)
            let mid = SIMD2((x0 + x1) / 2, (y0 + y1) / 2), star = stars.contains { simd_length((p[.neck].map { SIMD2($0.x, $0.y) } ?? mid) - $0) < size * 0.3 }
            jobs.append((i, CGRect(x: CGFloat(l / 1920), y: CGFloat(1 - b / 1080), width: CGFloat((r - l) / 1920), height: CGFloat((b - t) / 1080)), size + (star ? 5000 : 0)))
        }
        jobs.sort { $0.rank > $1.rank }
        let first = all
        for job in jobs.prefix(3) {
            let req = VNDetectHumanBodyPoseRequest(); req.regionOfInterest = job.box
            try? VNImageRequestHandler(cvPixelBuffer: pb).perform([req])
            let old = first[job.i], h = Float(job.box.height) * 1080
            // 旁边的人也可能露在框里，挑和刚才同一个人的那份
            var best: (Float, Points)?
            for o in req.results ?? [] {
                let p = read(o, job.box); guard let d = BodyTracker.gap(old, p), d < min(best?.0 ?? .infinity, h * 0.08) else { continue }
                if first.indices.contains(where: { $0 != job.i && (BodyTracker.gap(first[$0], p) ?? .infinity) < d }) { continue }
                best = (d, p)
            }
            guard var p = best?.1 else { continue }
            for (k, q) in old where q.z > 0.3 && (p[k]?.z ?? 0) <= 0.12 { p[k] = q }      // 放大后反而没认出来的点，留着原来的
            all[job.i] = p
        }
        return all
    }
    private static let centers: [(V, V)] = [(.leftShoulder, .rightShoulder), (.leftHip, .rightHip), (.leftKnee, .rightKnee), (.leftAnkle, .rightAnkle), (.neck, .neck)]
    /// 两份检测平均差多少像素。左右成对的关节比中点，左右认反了也不影响。
    private static func gap(_ p: Points, _ q: Points) -> Float? {
        var d: Float = 0, n: Float = 0
        for (k, k2) in centers { if let a = middle(p, k, k2), let b = middle(q, k, k2) { d += simd_length(a - b); n += 1 } }
        return n >= 2 ? d / n : nil
    }
    private static func middle(_ p: Points, _ a: V, _ b: V) -> SIMD2<Float>? { guard let u = p[a], let v = p[b], u.z > 0.12, v.z > 0.12 else { return nil }; return SIMD2((u.x + v.x) / 2, (u.y + v.y) / 2) }

    private func lift(_ pts: Points, mirrored: Bool) -> Body? {
        var b = Body()
        // Vision 总按“正常照片”命名左右；镜像画面里要对调，才是本人真正的左手和右手。
        let pairs: [(V, V, KJoint, KJoint)] = [(.leftShoulder, .rightShoulder, .ShoulderLeft, .ShoulderRight), (.leftElbow, .rightElbow, .ElbowLeft, .ElbowRight),
            (.leftWrist, .rightWrist, .WristLeft, .WristRight), (.leftHip, .rightHip, .HipLeft, .HipRight),
            (.leftKnee, .rightKnee, .KneeLeft, .KneeRight), (.leftAnkle, .rightAnkle, .AnkleLeft, .AnkleRight)]
        func put(_ v: V, _ k: KJoint) {
            guard let q = pts[v], q.z > 0.12 else { return }
            b[k].color = SIMD2(q.x, q.y)
            b[k].confidence = q.z
        }
        for (l, r, kl, kr) in pairs { put(l, mirrored ? kr : kl); put(r, mirrored ? kl : kr) }
        put(.root, .SpineBase); put(.neck, .SpineShoulder)
        // 头中心：两耳中点优先，否则用五官平均
        var hc = SIMD2<Float>.zero, hw: Float = 0
        for (v, w) in [(V.leftEar, Float(1.6)), (.rightEar, 1.6), (.nose, 1), (.leftEye, 0.6), (.rightEye, 0.6)] {
            if let q = pts[v], q.z > 0.2 { hc += SIMD2(q.x, q.y) * w; hw += w }
        }
        // 正脸 = 鼻子和眼睛都清楚；后脑 = 头在，但鼻子眼睛都看不见
        func sure(_ v: V) -> Float { pts[v]?.z ?? 0 }
        let eyes = max(sure(.leftEye), sure(.rightEye)), ears = max(sure(.leftEar), sure(.rightEar))
        if sure(.nose) > 0.45 && eyes > 0.45 { b.face = 1 } else if ears > 0.3 && sure(.nose) < 0.12 && eyes < 0.12 { b.face = -1 }
        if hw > 0 { b[.Head].color = hc / hw; b[.Head].confidence = min(1, hw / 2) }
        // 至少要有躯干，才算一个可用的人
        let core: [KJoint] = [.SpineShoulder, .ShoulderLeft, .ShoulderRight, .SpineBase, .HipLeft, .HipRight]
        guard core.filter({ b[$0].confidence > 0.12 }).count >= 3 else { return nil }
        b.confidence = pts.values.reduce(0) { $0 + $1.z } / 19
        return b
    }

    /// 人挨得近时 Vision 会把一个人拆成上下两截。只有腿的那截并回上半身，找不到主人就丢掉。
    private func joinFragments(_ all: [Body]) -> [Body] {
        let chest: [KJoint] = [.SpineShoulder, .ShoulderLeft, .ShoulderRight]
        func hasChest(_ b: Body) -> Bool { chest.contains { b[$0].confidence > 0.12 } }
        var whole = all.filter(hasChest)
        for f in all where !hasChest(f) {
            let root = f[.SpineBase].confidence > 0.12 ? f[.SpineBase].color : (f[.HipLeft].color + f[.HipRight].color) * 0.5
            guard root.valid else { continue }
            var best = -1, bd: Float = 0.45
            for (i, w) in whole.enumerated() where w[.SpineBase].confidence > 0.12 || w[.HipLeft].confidence > 0.12 || w[.HipRight].confidence > 0.12 {
                let r = w[.SpineBase].confidence > 0.12 ? w[.SpineBase].color : (w[.HipLeft].confidence > 0.12 ? w[.HipLeft].color : w[.HipRight].color)
                let top = center(w), size = max(60, simd_length(r - top) * 2)
                let d = simd_length(r - root) / size
                if d < bd { bd = d; best = i }
            }
            guard best >= 0 else { continue }
            for k in 0..<25 where f.joints[k].confidence > max(0.12, whole[best].joints[k].confidence) { whole[best].joints[k] = f.joints[k] }
        }
        return whole
    }

    private func torsoDepth(_ b: Body, _ out: TrackedFrame) -> Float? {
        var v: [Float] = []
        for k in [KJoint.SpineBase, .SpineShoulder, .ShoulderLeft, .ShoulderRight, .HipLeft, .HipRight] where b[k].confidence > 0.12 {
            if let z = out.grid.sample(b[k].color, radius: 4) { v.append(z) }
        }
        v.sort()
        return v.isEmpty ? nil : v[v.count / 2] * 0.001
    }

    private func same(_ a: Body, _ b: Body) -> Bool {
        var d: Float = 0, n: Float = 0
        for k in [KJoint.SpineShoulder, .ShoulderLeft, .ShoulderRight, .SpineBase, .HipLeft, .HipRight] where a[k].confidence > 0.12 && b[k].confidence > 0.12 {
            d += simd_length(a[k].color - b[k].color); n += 1
        }
        guard n >= 2 else { return false }
        let size = max(simd_length(a[.SpineShoulder].color - a[.SpineBase].color), 60)
        return d / n < 0.30 * (size.isFinite ? size : 120)
    }

    /// 正在画面里的人，加上刚刚还在、这一刻没被认出来的人（最多 1 秒）。后者的像素也要替他留着，不然会算到旁边的人头上。
    private struct Present { var seat: Int, track: Int, label: Int, mm: Float, expect: Float, whole: Bool }
    private func present(_ live: [Int], _ out: TrackedFrame, _ now: Double) -> [Present] {
        let missed = tracks.indices.filter { tracks[$0].known && tracks[$0].lastSeen < now && now - tracks[$0].lastSeen < 1 && tracks[$0].last != nil }
        var ghosts = missed.map { tracks[$0].last! }
        for i in ghosts.indices { ghosts[i].instance = 0; for k in KJoint.allCases { ghosts[i][k].confidence = ghosts[i][k].state == .notTracked ? 0 : 0.5 } }
        assignInstances(&ghosts, out.labels)
        func expect(_ t: Track) -> Float { t.fit.map { now - t.fitAt < 1 ? ($0.joint(KJoint.SpineBase.rawValue).z + $0.joint(KJoint.SpineShoulder.rawValue).z) * 500 - 100 : 0 } ?? 0 }
        return live.map { let t = tracks[$0]; return Present(seat: t.seat, track: $0, label: t.body.instance, mm: t.z * 1000, expect: expect(t), whole: BodyTracker.ends.allSatisfy { t.body[$0].confidence > 0.3 }) }
            + zip(missed, ghosts).map { let t = tracks[$0]; return Present(seat: t.seat, track: $0, label: $1.instance, mm: t.z * 1000, expect: expect(t), whole: false) }
    }

    /// 每 4x4 个深度像素离每个人的身体范围多远（米）。这一帧检测到的关节优先，没检测到的用上一刻的位置。
    private func distances(_ d: [UInt16], _ maps: CalibrationMaps, _ people: [Present], _ now: Double) -> [Float] {
        let cells = Int(SM_CELLS); var r = [Float](repeating: 9, count: people.count * cells)
        for (n, p) in people.enumerated() {
            let t = tracks[p.track], seen = t.lastSeen == now; var bones: [SMBone] = []
            func at(_ k: KJoint) -> SIMD2<Float>? {
                if seen && t.body[k].confidence > 0.12 { return t.body[k].color }
                return t.last.flatMap { $0[k].state != .notTracked && $0[k].color.valid ? $0[k].color : nil }
            }
            for (i, (a, b)) in BodyTracker.coarse.enumerated() { if let u = at(a), let v = at(b) { bones.append(SMBone(ax: u.x, ay: u.y, bx: v.x, by: v.y, reach: BodyTracker.reach[i])) } }
            for k in [KJoint.WristLeft, .WristRight, .AnkleLeft, .AnkleRight] { if let u = at(k) { bones.append(SMBone(ax: u.x, ay: u.y, bx: u.x, by: u.y, reach: 0.25)) } }     // 手掌和脚掌
            guard !bones.isEmpty else { continue }
            r.withUnsafeMutableBufferPointer { sm_near(d, maps.mapX, maps.mapY, maps.cal.color.fx, maps.cal.color.cx, maps.cal.color.shift_m, bones, Int32(bones.count), $0.baseAddress! + n * cells) }
        }
        return r
    }
    private static let ends: [KJoint] = [.ElbowLeft, .ElbowRight, .WristLeft, .WristRight, .KneeLeft, .KneeRight, .AnkleLeft, .AnkleRight]
    private static let reach: [Float] = [0.24, 0.32, 0.22, 0.28, 0.18, 0.16, 0.18, 0.16, 0.24, 0.20, 0.24, 0.20, 0.16, 0.16]      // 骨头周围多远以内可能是身体（米），顺序同 coarse

    /// 每个深度像素属于谁：先看苹果的人像编号，几个人挤在同一块里时按离谁的骨头近来分。
    private func indexMap(_ d: [UInt16], _ maps: CalibrationMaps, _ out: TrackedFrame, _ people: [Present], _ near: [Float]) -> [UInt8] {
        var r = [UInt8](repeating: 255, count: K2.depthCount)
        guard let labels = out.labels, !people.isEmpty else { return r }
        let cells = Int(SM_CELLS)
        d.withUnsafeBufferPointer { d in r.withUnsafeMutableBufferPointer { r in near.withUnsafeBufferPointer { near in
            for i in 0..<K2.depthCount where d[i] > 0 {
                let mm = Float(d[i]), l = labels.at(maps.depthToColor(i, mm)); guard l > 0 else { continue }
                let cell = (i / K2.depthW / 4) * 128 + i % K2.depthW / 4
                var best: UInt8 = 255, bd = Float.infinity
                for (n, p) in people.enumerated() where p.mm < 300 || abs(mm - p.mm) < 900 {
                    var k = near[n * cells + cell]
                    if p.label != l { guard k < 0.03 else { continue }; k += 0.15 }          // 遮罩常把旁边那个人的手臂也圈进来：只有紧贴骨头才算他的
                    if p.expect > 300 { k += max(0, abs(mm - p.expect) * 0.001 - 0.35) * 0.3 }
                    if k < bd { bd = k; best = UInt8(p.seat) }
                }
                r[i] = best
            }
        } } }
        return r
    }

    /// 更新地面，把不属于人的像素去掉、漏掉的补回来，再看每个人在深度画面里有没有真的身体。
    private func separate(_ d: [UInt16], _ maps: CalibrationMaps, _ out: TrackedFrame, _ live: [Int], _ now: Double) {
        let people = present(live, out, now), near = distances(d, maps, people, now), cells = Int(SM_CELLS)
        out.bodyIndex = indexMap(d, maps, out, people, near)
        onIndex?(out.bodyIndex)
        var g: (Float, Float, Float, Float) = (0, 0, 0, 0)
        withUnsafeMutablePointer(to: &g) { p in p.withMemoryRebound(to: Float.self, capacity: 4) { g in
            if floor == nil || frameNo % 8 == 0 { if sm_floor(scene, d, maps.rays, out.bodyIndex, g) != 0 { floor = SIMD4(g[0], g[1], g[2], g[3]) } } else if let f = floor { for k in 0..<4 { g[k] = f[k] } }
            near.withUnsafeBufferPointer { n in
                let all = people.indices.map { i -> SMPerson in
                    let p = people[i], alone = p.label > 0 && !people.contains { $0.seat != p.seat && $0.label == p.label }
                    return SMPerson(seat: Int32(p.seat), expect: p.expect, whole: p.whole ? 1 : 0, vague: alone ? 0 : 1, near: n.baseAddress! + i * cells)
                }
                sm_clean(scene, d, maps.rays, g, &out.bodyIndex, all, Int32(all.count))
            }
        } }
        // 正面面积（平方米）：站着的人约 0.5，只露出头和肩也有 0.1
        var area = [Float](repeating: 0, count: 256); let f2 = maps.cal.ir.fx * maps.cal.ir.fy
        for k in 0..<K2.depthCount where out.bodyIndex[k] != 255 { let z = Float(d[k]) * 0.001; area[Int(out.bodyIndex[k])] += z * z / f2 }
        for i in live where area[tracks[i].seat] > 0.08 || !maps.depthSees(center(tracks[i].body)) { tracks[i].solid += 1 }
    }

    private static let coarse: [(KJoint, KJoint)] = [(.Head, .SpineShoulder), (.SpineShoulder, .SpineBase), (.ShoulderLeft, .ShoulderRight), (.HipLeft, .HipRight),
        (.ShoulderLeft, .ElbowLeft), (.ElbowLeft, .WristLeft), (.ShoulderRight, .ElbowRight), (.ElbowRight, .WristRight),
        (.HipLeft, .KneeLeft), (.KneeLeft, .AnkleLeft), (.HipRight, .KneeRight), (.KneeRight, .AnkleRight), (.WristLeft, .HandTipLeft), (.WristRight, .HandTipRight)]

    private func quality(_ b: Body) -> Float { b.joints.reduce(0) { $0 + $1.confidence } }

    private func assignInstances(_ bodies: inout [Body], _ labels: LabelMap?) {
        guard let labels else { return }
        for i in bodies.indices {
            var votes = [Int: Float]()
            for (k, j) in bodies[i].joints.enumerated() where j.confidence > 0.2 {
                let w: Float = [0, 2, 20, 4, 8, 12, 16].contains(k) ? 2 : 1   // 躯干关节更可信
                let l = labels.at(j.color)
                if l > 0 { votes[l, default: 0] += w * j.confidence }
            }
            if let best = votes.max(by: { $0.value < $1.value }), best.value > 1.2 { bodies[i].instance = best.key }
        }
    }

    // MARK: 骨架拟合

    /// 只供测试对比用：打开后回到“每个关节各算各的”的旧算法。
    var independentJoints = false
    /// 只供测试用：拿到求解器的输入，离线反复调试。
    var onFit: ((TrackedFrame, [Track], [[SFRay]], SIMD4<Float>?) -> Void)?
    /// 只供测试用：清理之前的人体编号图。
    var onIndex: (([UInt8]) -> Void)?
    /// 二维检测的典型横向误差（米）。髋和躯干在衣服下面，看不准；手腕、手肘较准。
    private static let blur: [KJoint: Float] = [.SpineBase: 0.050, .SpineShoulder: 0.045, .Head: 0.025, .ShoulderLeft: 0.030, .ShoulderRight: 0.030,
        .ElbowLeft: 0.026, .ElbowRight: 0.026, .WristLeft: 0.022, .WristRight: 0.022, .HipLeft: 0.045, .HipRight: 0.045,
        .KneeLeft: 0.030, .KneeRight: 0.030, .AnkleLeft: 0.028, .AnkleRight: 0.028]

    private func fit(_ live: [Int], _ out: TrackedFrame, _ maps: CalibrationMaps?, _ now: Double) -> [Int: SFResult] {
        guard let maps, let depth = out.sensor.depth, out.bodyIndex.count == K2.depthCount, !live.isEmpty else { return [:] }
        let rays = live.map { sightLines(tracks[$0], out, maps) }, fitters = live.map { tracks[$0].fitter }, seats = live.map { Int32(tracks[$0].seat) }, faces = live.map { tracks[$0].body.face }
        onFit?(out, live.map { tracks[$0] }, rays, floor)
        var results = [SFResult?](repeating: nil, count: live.count)
        let f = floor, lag = out.sensor.lag
        depth.withUnsafeBufferPointer { d in maps.rays.withUnsafeBufferPointer { r in out.bodyIndex.withUnsafeBufferPointer { ix in results.withUnsafeMutableBufferPointer { o in
            let base = SFScene(depth: d.baseAddress, ray: r.baseAddress, index: ix.baseAddress, body: 0, floor: (f?.x ?? 0, f?.y ?? 0, f?.z ?? 0, f?.w ?? 0), face: 0, lag: lag)
            let slots = o.baseAddress!
            DispatchQueue.concurrentPerform(iterations: live.count) { n in
                var s = base; s.body = seats[n]; s.face = faces[n]
                slots[n] = fitters[n].solve(&s, rays[n], now)
            }
        } } } }
        return Dictionary(uniqueKeysWithValues: zip(live, results).compactMap { i, r in r.map { (i, $0) } })
    }

    /// 二维关键点 -> 三维视线。
    private func sightLines(_ t: Track, _ out: TrackedFrame, _ maps: CalibrationMaps) -> [SFRay] {
        var rays = [SFRay](repeating: SFRay(), count: 25)
        func inBody(_ k: Int) -> Bool { let i = Int(out.grid.from[k]); return i >= 0 && Int(out.bodyIndex[i]) == t.seat }
        func put(_ k: KJoint, _ px: SIMD2<Float>, _ confidence: Float, _ blur: Float) {
            let a = maps.colorToCamera(px, z: 1), d = simd_normalize(maps.colorToCamera(px, z: 4) - a)
            var z: Float = 0
            if let s = out.grid.sample(px, radius: 2, accept: inBody), t.z == 0 || abs(s * 0.001 - t.z) < 0.9 { z = s * 0.001 + (BodyTracker.inset[k] ?? 0.03) }
            // 置信度越低越不可信；远处的人像素少，误差不低于 3 像素
            let doubt = 1 + 2.5 * pow(1 - clampf((confidence - 0.12) / 0.6, 0, 1), 2)
            let sigma = max(blur * doubt, 3 * max(t.z, 0.5) / maps.cal.color.fx)
            rays[k.rawValue] = SFRay(origin: (a.x, a.y, a.z), dir: (d.x, d.y, d.z), sigma: sigma, z: z)
        }
        for (k, b) in BodyTracker.blur where t.body[k].confidence > 0.12 && t.body[k].color.valid { put(k, t.body[k].color, t.body[k].confidence, b) }
        for (i, k) in [KJoint.HandTipLeft, .HandTipRight].enumerated() { if let q = t.tips[i * 2] { put(k, q, 0.7, t.handAt[i] == t.lastSeen ? 0.025 : 0.05) } }
        return rays
    }

    private func apply(_ r: SFResult, _ t: inout Track, _ maps: CalibrationMaps, _ s: SensorFrame) {
        t.fit = r; t.fitAt = s.hostTime - Double(s.offset)
        for i in 0..<25 {
            t.body.joints[i].state = r.tracking(i)
            t.body.joints[i].position = r.joint(i)
            t.body.joints[i].color = maps.cameraToColor(r.joint(i) + r.speed(i) * s.lag)
        }
    }

    /// 深度画面偶尔缺一帧，或者这一帧没拟合出来：骨架顺着刚才的动作往前推一点，全部标成“推断”。超过 0.3 秒就不再猜。
    private func coast(_ t: inout Track, _ maps: CalibrationMaps?, _ now: Double) -> Bool {
        guard let maps, let f = t.fit, now - t.fitAt < 0.3 else { t.fit = nil; return false }
        let ahead = clampf(Float(now - t.fitAt), 0, 0.1)
        for i in 0..<25 {
            let p = f.joint(i) + f.speed(i) * ahead
            t.body.joints[i].state = f.tracking(i) == .notTracked ? .notTracked : .inferred
            t.body.joints[i].position = p; t.body.joints[i].color = maps.cameraToColor(p)
        }
        return true
    }

    /// 骨架核心没有结果时的退路：每个关节各算各的。身上完全没有深度就只留画面上的位置（flat）。
    private func refine(_ t: inout Track, _ out: TrackedFrame, maps: CalibrationMaps?, dt: Float, _ now: Double) {
        if now - t.filteredAt > 0.3 { for k in t.f2.indices { t.f2[k].reset() }; for k in t.f3.indices { t.f3[k].reset() } }
        t.filteredAt = now
        var b = t.body
        let inst = b.instance
        let labels = out.labels
        let sx = 1 / ColorDepthGrid.scale
        func inBody(_ k: Int) -> Bool {
            guard inst > 0, let labels else { return true }
            return labels.at(SIMD2(Float(k % ColorDepthGrid.w) * sx + 2, Float(k / ColorDepthGrid.w) * sx + 2)) == inst
        }
        // 躯干深度作为基准，其余关节偏离太多就视为看错
        var torso: [Float] = []
        for k in [KJoint.SpineBase, .SpineShoulder, .ShoulderLeft, .ShoulderRight, .HipLeft, .HipRight] where b[k].confidence > 0.12 {
            if let z = out.grid.sample(b[k].color, radius: 4, accept: inBody) { torso.append(z) }
        }
        torso.sort()
        let ref = torso.isEmpty ? nil : torso[torso.count / 2] * 0.001
        b.flat = maps == nil || ref == nil
        for k in KJoint.allCases {
            let i = k.rawValue
            guard b.joints[i].confidence > 0.12 else {
                b.joints[i].state = .notTracked
                continue
            }
            b.joints[i].color.x = t.f2[i * 2].filter(b.joints[i].color.x, dt)
            b.joints[i].color.y = t.f2[i * 2 + 1].filter(b.joints[i].color.y, dt)
            b.joints[i].state = b.joints[i].confidence > 0.35 ? .tracked : .inferred
            guard let maps, let ref else { continue }
            var z = ref + 0.02
            if let s = out.grid.sample(b.joints[i].color, radius: 2, accept: inBody), abs(s * 0.001 - ref) < 0.9 {
                z = s * 0.001 + (BodyTracker.inset[k] ?? 0.03)
            } else { b.joints[i].state = .inferred }
            var p = maps.colorToCamera(b.joints[i].color, z: z)
            p.z = t.f3[i * 3 + 2].filter(p.z, dt)
            // x、y 跟随已滤波的二维点，只对深度再滤波，避免两次延迟
            p = maps.colorToCamera(b.joints[i].color, z: p.z)
            b.joints[i].position = p
        }
        t.body = b
    }

    /// 补全 Vision 不直接给的关节，并推断短暂看不见的关节；最后计算朝向、倾斜。
    private func synthesize(_ t: inout Track, maps: CalibrationMaps?, fitted: Bool, _ dt: Float) {
        var b = t.body; defer { t.body = b }
        let has3D = maps != nil && b[.SpineShoulder].position.z + b[.SpineBase].position.z + b[.ShoulderLeft].position.z > 0
        func ok(_ k: KJoint) -> Bool { b[k].state != .notTracked }
        func set(_ k: KJoint, _ p3: SIMD3<Float>, _ p2: SIMD2<Float>, _ st: KTracking) {
            b[k].position = p3; b[k].color = p2; b[k].state = st
        }
        func blend(_ k: KJoint, _ a: KJoint, _ c: KJoint, _ f: Float, force: Bool = false) {
            guard force || !ok(k), ok(a), ok(c) else { return }
            set(k, simd_mix(b[a].position, b[c].position, SIMD3(repeating: f)), simd_mix(b[a].color, b[c].color, SIMD2(repeating: f)),
                force && b[a].state == .tracked && b[c].state == .tracked ? .tracked : .inferred)
        }
        /// 沿 a->c 方向再延长 f 倍
        func extend(_ k: KJoint, _ a: KJoint, _ c: KJoint, _ f: Float) {
            guard !ok(k), ok(a), ok(c) else { return }
            set(k, b[c].position + (b[c].position - b[a].position) * f, b[c].color + (b[c].color - b[a].color) * f, .inferred)
        }
        blend(.SpineBase, .HipLeft, .HipRight, 0.5)
        blend(.SpineShoulder, .ShoulderLeft, .ShoulderRight, 0.5)
        for (a, o) in [(KJoint.ShoulderLeft, KJoint.ShoulderRight), (.ShoulderRight, .ShoulderLeft)] where !ok(a) && ok(o) && ok(.SpineShoulder) { extend(a, o, .SpineShoulder, 1) }
        for (a, o) in [(KJoint.HipLeft, KJoint.HipRight), (.HipRight, .HipLeft)] where !ok(a) && ok(o) && ok(.SpineBase) { extend(a, o, .SpineBase, 1) }
        if !ok(.SpineBase), ok(.SpineShoulder), ok(.Head) {   // 只看到上半身
            let d = b[.SpineShoulder].color - b[.Head].color, d3 = b[.SpineShoulder].position - b[.Head].position
            set(.SpineBase, b[.SpineShoulder].position + d3 * 2.3, b[.SpineShoulder].color + SIMD2(d.x * 0.5, abs(d.y) * 2.3), .inferred)
        }
        if ok(.SpineBase), ok(.SpineShoulder) {
            let torso2 = b[.SpineBase].color - b[.SpineShoulder].color, L2 = simd_length(torso2)
            let L3 = simd_length(b[.SpineBase].position - b[.SpineShoulder].position)
            for (hip, knee, ankle, sg) in [(KJoint.HipLeft, KJoint.KneeLeft, KJoint.AnkleLeft, Float(-1)), (.HipRight, .KneeRight, .AnkleRight, 1)] {
                if !ok(hip) { set(hip, b[.SpineBase].position + SIMD3(sg * 0.18 * L3, 0, 0), b[.SpineBase].color + SIMD2(sg * 0.18 * L2, 0), .inferred) }
                // 腿出画或被挡：按身体比例向下推断
                if !ok(knee) { set(knee, b[hip].position + SIMD3(0, -0.84 * L3, 0), b[hip].color + SIMD2(0, 0.84 * L2), .inferred) }
                if !ok(ankle) {
                    let d2 = b[knee].color - b[hip].color, d3 = b[knee].position - b[hip].position
                    let down: Float = d2.y > 0 ? 1 : 0
                    set(ankle, b[knee].position + d3 * 0.95 * down - SIMD3(0, (1 - down) * 0.8 * L3, 0), b[knee].color + d2 * 0.95 * down + SIMD2(0, (1 - down) * 0.8 * L2), .inferred)
                }
            }
            if !ok(.Head) { extend(.Head, .SpineBase, .SpineShoulder, 0.45) }
        }
        if !fitted {
            blend(.SpineMid, .SpineBase, .SpineShoulder, 0.54, force: true)
            blend(.Neck, .SpineShoulder, .Head, 0.30, force: true)
        }

        // 正面方向：上 × 右
        let across = b[.ShoulderRight].position - b[.ShoulderLeft].position, up = b[.SpineShoulder].position - b[.SpineBase].position
        var front = simd_cross(up, across)
        front = simd_length(front) > 1e-5 ? simd_normalize(front) : SIMD3(0, 0, -1)

        // 求解器纠正左右认反时，两条胳膊整个对调：拇指记住的位置也跟着换边
        if let p = t.last, ok(.ElbowLeft), ok(.ElbowRight), p[.ElbowLeft].state != .notTracked, p[.ElbowRight].state != .notTracked {
            let (l, r, l0, r0) = (b[.ElbowLeft].position, b[.ElbowRight].position, p[.ElbowLeft].position, p[.ElbowRight].position)
            if simd_length(l - r0) + simd_length(r - l0) < 0.5 * (simd_length(l - l0) + simd_length(r - r0)) { t.thumbs.swapAt(0, 1) }
        }
        for (elbow, wrist, hand, tip, thumb, h) in [(KJoint.ElbowLeft, KJoint.WristLeft, KJoint.HandLeft, KJoint.HandTipLeft, KJoint.ThumbLeft, 0),
                                                    (.ElbowRight, .WristRight, .HandRight, .HandTipRight, .ThumbRight, 1)] {
            guard ok(wrist), ok(elbow) else { continue }
            let f3 = b[wrist].position - b[elbow].position, f2 = b[wrist].color - b[elbow].color
            if !fitted {
            set(hand, b[wrist].position + f3 * 0.30, b[wrist].color + f2 * 0.30, .inferred)
            set(tip, b[wrist].position + f3 * 0.62, b[wrist].color + f2 * 0.62, .inferred)
            }
            set(thumb, b[wrist].position + f3 * 0.45, b[wrist].color + f2 * 0.45, .inferred)
            if let maps, has3D {
                let seen = t.handAt[h] == t.lastSeen ? KTracking.tracked : .inferred      // 隔帧检测，中间那帧是推出来的
                if !fitted, let q = t.tips[h * 2] {
                    let p = maps.colorToCamera(q, z: b[wrist].position.z)
                    if simd_length(p - b[wrist].position) < clampf(simd_length(f3), 0.12, 0.35) { set(tip, p, q, seen); set(hand, simd_mix(b[wrist].position, p, SIMD3(repeating: 0.5)), (b[wrist].color + q) * 0.5, seen) }      // 更远的是认到别处去了
                }
                let l = simd_length(across), v = t.thumbs[h].follow(t.tips[h * 2 + 1].map { let a = maps.colorToCamera($0, z: 1); return (a - b[wrist].position, simd_normalize(maps.colorToCamera($0, z: 4) - a)) },
                                                                    forearm: f3, inward: across * ((h == 0 ? 1 : -1) / max(l, 1e-3)), front: front, dt), p = b[wrist].position + v.at
                // 彩色画面比深度画面晚一点：手腕在画面里的位置已经补过，拇指跟着手腕走
                let at = maps.cameraToColor(p), c = at + b[wrist].color - maps.cameraToColor(b[wrist].position)
                set(thumb, p, c.valid ? c : at, v.sure ? seen : .inferred)
            }
        }
        for (ankle, foot) in [(KJoint.AnkleLeft, KJoint.FootLeft), (.AnkleRight, .FootRight)] where ok(ankle) && !fitted {
            let p = b[ankle].position + SIMD3(front.x, 0, front.z) * 0.12 - SIMD3(0, 0.055, 0)
            let c = maps != nil && has3D ? maps!.cameraToColor(p) : b[ankle].color + SIMD2(0, 0.10 * simd_length(b[.SpineBase].color - b[.SpineShoulder].color))
            set(foot, p, c, .inferred)
        }
        if let maps, has3D { for i in 0..<25 where b.joints[i].state != .notTracked { b.joints[i].depth = maps.cameraToDepth(b.joints[i].position) } }

        if has3D { b.orient() }
        let l = b[.SpineShoulder].position - b[.SpineBase].position
        if has3D, l.y > 0.01 { b.lean = SIMD2(clampf(atan2(l.x, l.y) / (.pi / 4), -1, 1), clampf(atan2(-l.z, l.y) / (.pi / 4), -1, 1)) }
        b.handLeft = t.hands[0]; b.handRight = t.hands[1]
        b.handLeftConfidence = t.handConf[0]; b.handRightConfidence = t.handConf[1]
    }

    // MARK: 手

    /// 画面里检测到的一只手，像素坐标。
    struct Hand { var wrist: SIMD2<Float>, confidence: Float, state: KHand, tip: SIMD2<Float>?, thumb: SIMD2<Float>? }

    private static func hand(_ o: VNHumanHandPoseObservation) -> Hand? {
        guard let p = try? o.recognizedPoints(.all), let w = p[.wrist], w.confidence > 0.3 else { return nil }
        func px(_ q: VNRecognizedPoint) -> SIMD2<Float> { SIMD2(Float(q.location.x) * 1920, (1 - Float(q.location.y)) * 1080) }
        let wp = px(w)
        var ratio: Float = 0, n: Float = 0
        for (tip, mcp) in [(VNHumanHandPoseObservation.JointName.indexTip, VNHumanHandPoseObservation.JointName.indexMCP), (.middleTip, .middleMCP), (.ringTip, .ringMCP), (.littleTip, .littleMCP)] {
            if let a = p[tip], let c = p[mcp], a.confidence > 0.25, c.confidence > 0.25 { ratio += simd_length(px(a) - wp) / max(1, simd_length(px(c) - wp)); n += 1 }
        }
        guard n >= 2 else { return nil }
        ratio /= n
        func sure(_ j: VNHumanHandPoseObservation.JointName) -> SIMD2<Float>? { p[j].flatMap { $0.confidence > 0.3 ? px($0) : nil } }
        return Hand(wrist: wp, confidence: min(1, n / 4) * w.confidence, state: ratio > 1.5 ? .open : (ratio < 1.2 ? .closed : .unknown), tip: sure(.middleTip), thumb: sure(.thumbTip))
    }

    /// 把检测到的手分给手腕。所有人放在一起、从最近的开始分：两人的手挨着时，一只手不会同时算给两个人。
    func assignHands(_ found: [Hand], _ live: [Int], _ now: Double) {
        var pairs: [(far: Float, who: Int, side: Int, hand: Int)] = []
        for i in live {
            let t = tracks[i], size = simd_length(t.body[.SpineBase].color - t.body[.SpineShoulder].color), scale = size.isFinite ? max(40, size) : 40
            for side in 0..<2 {
                tracks[i].tips[side * 2] = nil; tracks[i].tips[side * 2 + 1] = nil
                guard let w = t.wrist(side) else { continue }
                for (k, h) in found.enumerated() { let d = simd_length(h.wrist - w) / scale; if d < 0.45 { pairs.append((d, i, side, k)) } }
            }
        }
        var used = Set<Int>()
        for p in pairs.sorted(by: { $0.far < $1.far }) where !used.contains(p.hand) && tracks[p.who].handAt[p.side] != now {
            let h = found[p.hand]
            used.insert(p.hand)
            tracks[p.who].hands[p.side] = h.state; tracks[p.who].handConf[p.side] = h.confidence; tracks[p.who].handAt[p.side] = now
            tracks[p.who].tips[p.side * 2] = h.tip; tracks[p.who].tips[p.side * 2 + 1] = h.thumb; tracks[p.who].tipWrist[p.side] = tracks[p.who].wrist(p.side)
        }
        for i in live { for s in 0..<2 where now - tracks[i].handAt[s] > 0.4 {
            tracks[i].hands[s] = tracks[i].wrist(s) == nil ? .notTracked : .unknown
            tracks[i].handConf[s] = 0
        } }
    }

    /// 手每两帧检测一次。中间那一帧让指尖跟着手腕平移，否则手快速挥动时指尖会慢一拍。
    func carryTips(_ t: inout Track, _ now: Double) {
        for s in 0..<2 {
            if now - t.handAt[s] < 0.07, let a = t.tipWrist[s], let b = t.wrist(s) {
                for k in [s * 2, s * 2 + 1] { t.tips[k]? += b - a }
                t.tipWrist[s] = b
            } else { t.tips[s * 2] = nil; t.tips[s * 2 + 1] = nil }
        }
    }

    // MARK: 身份

    /// 上衣和裤子的颜色直方图：两个人交叉、遮挡后靠它认回来。
    private func appearance(_ b: Body, _ pb: CVPixelBuffer, _ labels: LabelMap?) -> [Float] {
        CVPixelBufferLockBaseAddress(pb, .readOnly); defer { CVPixelBufferUnlockBaseAddress(pb, .readOnly) }
        let base = CVPixelBufferGetBaseAddress(pb)!.assumingMemoryBound(to: UInt8.self), bpr = CVPixelBufferGetBytesPerRow(pb)
        var h = [Float](repeating: 0, count: 2 * 36), n: [Float] = [0, 0]
        let quads: [(KJoint, KJoint, KJoint, KJoint)] = [(.ShoulderLeft, .ShoulderRight, .HipLeft, .HipRight), (.HipLeft, .HipRight, .KneeLeft, .KneeRight)]
        for (r, q) in quads.enumerated() {
            let c = [q.0, q.1, q.2, q.3].map { b[$0].color }
            guard c.allSatisfy({ $0.valid }) else { continue }
            for i in 1..<12 { for j in 1..<12 {
                let u = Float(i) / 12, v = Float(j) / 12
                let p = simd_mix(simd_mix(c[0], c[1], SIMD2(repeating: u)), simd_mix(c[2], c[3], SIMD2(repeating: u)), SIMD2(repeating: v))
                let x = Int(p.x), y = Int(p.y)
                guard x >= 0, y >= 0, x < 1920, y < 1080, b.instance == 0 || labels == nil || labels!.at(p) == b.instance else { continue }
                let o = base + y * bpr + x * 4, B = Float(o[0]), G = Float(o[1]), R = Float(o[2])
                let mx = max(R, G, B), mn = min(R, G, B), sat = mx > 0 ? (mx - mn) / mx : 0
                let bin: Int
                if sat < 0.18 || mx < 30 { bin = 32 + min(3, Int(mx / 64)) } else {
                    var hue: Float = mx == R ? (G - B) / (mx - mn) : (mx == G ? 2 + (B - R) / (mx - mn) : 4 + (R - G) / (mx - mn))
                    if hue < 0 { hue += 6 }
                    bin = min(15, Int(hue / 6 * 16)) * 2 + (mx > 110 ? 1 : 0)
                }
                h[r * 36 + bin] += 1; n[r] += 1
            } }
        }
        for r in 0..<2 where n[r] > 0 { for k in 0..<36 { h[r * 36 + k] /= n[r] } }
        return n[0] + n[1] > 20 ? h : []
    }

    static func lookDistance(_ a: [Float], _ b: [Float]) -> Float {
        guard !a.isEmpty, !b.isEmpty else { return 0.5 }
        var d: Float = 0, w: Float = 0
        for r in 0..<2 {
            let sa = a[(r * 36)..<(r * 36 + 36)], sb = b[(r * 36)..<(r * 36 + 36)]
            guard sa.contains(where: { $0 > 0 }), sb.contains(where: { $0 > 0 }) else { continue }
            var o: Float = 0
            for (x, y) in zip(sa, sb) { o += (x * y).squareRoot() }
            d += 1 - o; w += 1
        }
        return w > 0 ? d / w : 0.5
    }

    /// 匹配代价高于它就当成新来的人
    private static let newcomer: Float = 2.4

    private func center(_ b: Body) -> SIMD2<Float> {
        let s = b[.SpineShoulder].confidence > 0.12 ? b[.SpineShoulder].color : (b[.ShoulderLeft].color + b[.ShoulderRight].color) * 0.5
        let r = b[.SpineBase].confidence > 0.12 ? b[.SpineBase].color : s
        return s.valid && r.valid ? (s + r) * 0.5 : (s.valid ? s : b[.Head].color)
    }

    /// 检测与某个已知的人像不像：逐关节比较预测位置，单位是躯干长度。左右可能认反，取两种里更像的。
    private func jointDistance(_ t: Track, _ d: Body, _ maps: CalibrationMaps?, _ now: Double) -> Float? {
        guard let l = t.last else { return nil }
        var p = l.joints.map { $0.color }
        if let f = t.fit, let maps { for k in 0..<25 { p[k] = maps.cameraToColor(f.joint(k) + f.speed(k) * clampf(Float(now - t.fitAt), 0, 0.15)) } }
        let size = max(80, simd_length(p[0] - p[20]))
        guard size.isFinite else { return nil }
        func mean(_ swap: Bool) -> Float? {
            var v: [Float] = []
            for k in KJoint.allCases where d[k].confidence > 0.12 && d[k].color.valid {
                let i = swap ? k.mirror.rawValue : k.rawValue
                if l.joints[i].state != .notTracked, p[i].valid { v.append(min(simd_length(d[k].color - p[i]) / size, 2.5)) }
            }
            guard v.count >= 4 else { return nil }
            v.sort(); let m = max(3, v.count * 3 / 4)       // 去掉最差的四分之一，遮挡时总有几个关节乱飞
            return v.prefix(m).reduce(0, +) / Float(m)
        }
        guard let a = mean(false) else { return nil }
        return min(a, (mean(true) ?? 9) + 0.1)
    }

    private func associate(_ dets: [Body], _ looks: [[Float]], _ zs: [Float], _ maps: CalibrationMaps?, now: Double) {
        let n = min(K2.maxBodies, dets.count)
        // 两个人的遮罩连成一块时互相遮挡，衣服颜色会取错，外观的分量要降低
        let mixed = (0..<n).map { d in dets[d].instance > 0 && (0..<n).contains { $0 != d && dets[$0].instance == dets[d].instance } }
        // 穷举所有匹配，取总代价最小的，两人交叉时不会各走各的
        var best: [Int] = [], bestCost = Float.infinity
        let cost: [[Float]] = tracks.map { t in (0..<n).map { d in
            let a = center(t.body), c = center(dets[d])
            guard a.valid, c.valid else { return 9 }
            let size = max(80, simd_length(t.body[.SpineBase].color - t.body[.SpineShoulder].color))
            let age = Float(now - t.lastSeen), look = BodyTracker.lookDistance(t.look, looks[d])
            let dist = jointDistance(t, dets[d], maps, now) ?? simd_length(a - c) / size
            // 刚跟丢时以位置为主；丢得久了衣着更重要
            if dist > 1.2 + age * 4 && look > 0.25 || dist > 3 + age * 8 { return 9 }
            // 前后站位差得远，多半不是同一个人
            let dz = t.z > 0 && zs[d] > 0 ? max(0, abs(t.z - zs[d]) - 0.12 - age * 1.5) : 0
            return min(dist, 2.5) * (age > 0.3 ? 0.35 : 0.8) + look * (mixed[d] ? 0.6 : 1.6) + min(dz, 1) * 1.8
        } }
        func go(_ t: Int, _ used: Int, _ acc: Float, _ pick: [Int]) {
            if acc >= bestCost { return }
            if t == tracks.count { bestCost = acc; best = pick; return }
            for d in 0..<n where used & (1 << d) == 0 && cost[t][d] < BodyTracker.newcomer { go(t + 1, used | (1 << d), acc + cost[t][d], pick + [d]) }
            go(t + 1, used, acc + BodyTracker.newcomer, pick + [-1])
        }
        go(0, 0, 0, [])
        var taken = Set<Int>()
        for (t, d) in best.enumerated() where d >= 0 {
            taken.insert(d)
            tracks[t].body = dets[d]; tracks[t].lastSeen = now; tracks[t].hits += 1
            if zs[d] > 0 { tracks[t].z = zs[d] }
            if !looks[d].isEmpty, !mixed[d] || tracks[t].look.isEmpty { tracks[t].look = tracks[t].look.isEmpty ? looks[d] : zip(tracks[t].look, looks[d]).map { $0 * 0.95 + $1 * 0.05 } }
        }
        for d in 0..<n where !taken.contains(d) {
            let seat = (0..<K2.maxBodies).first { s in !tracks.contains { $0.seat == s } } ?? {
                // 满员：让出最久没看见的位置
                let k = tracks.indices.min { tracks[$0].lastSeen < tracks[$1].lastSeen }!
                return tracks.remove(at: k).seat
            }()
            var t = Track(id: nextId, seat: seat); nextId += 1
            t.body = dets[d]; t.lastSeen = now; t.look = looks[d]; t.z = zs[d]; t.hits = 1
            tracks.append(t)
        }
    }

    private func updateSlots(_ now: Double) {
        for i in 0..<2 {
            if let t = tracks.first(where: { $0.id == slots[i].track }) {
                slots[i].look = t.look
                if t.lastSeen == now { slots[i].lastSeen = now }
            } else { slots[i].track = -1 }
        }
        var free = tracks.filter { t in t.lastSeen == now && t.known && t.body.instance > 0 && !slots.contains { $0.track == t.id } }
        // 离开又回来的人优先回到原来的位置
        for i in 0..<2 where slots[i].track < 0 && !slots[i].look.isEmpty && now - slots[i].lastSeen < 60 {
            if let k = free.indices.min(by: { BodyTracker.lookDistance(free[$0].look, slots[i].look) < BodyTracker.lookDistance(free[$1].look, slots[i].look) }),
               BodyTracker.lookDistance(free[k].look, slots[i].look) < 0.22 {
                slots[i].track = free[k].id; slots[i].lastSeen = now; free.remove(at: k)
            }
        }
        // 其余的按画面里从左到右补位；空位要先空出 1 秒，防止闪一下就换人
        free.sort { quality($0.body) > quality($1.body) }
        var chosen = Array(free.prefix(slots.filter { $0.track < 0 && now - $0.lastSeen > 1 }.count))
        chosen.sort { center($0.body).x < center($1.body).x }
        for i in 0..<2 where slots[i].track < 0 && now - slots[i].lastSeen > 1 && !chosen.isEmpty {
            slots[i].track = chosen.removeFirst().id; slots[i].lastSeen = now; slots[i].look = []
            settled = false; arrived = now; crossed = now; still = nil
        }
        settle(now)
    }

    /// 一号总是画面左边那位。两个人先后走进来时，先来的会先当一号，所以两人到齐后再按左右排一次；
    /// 两个人都站定一秒，或者到齐五秒以后，次序就固定下来，之后跳舞时换位也不变。
    private func settle(_ now: Double) {
        guard !settled else { return }
        let two = slots.compactMap { s in tracks.first { $0.id == s.track && $0.lastSeen == now }?.last }.filter { !$0.flat && $0[.SpineBase].state != .notTracked }.map { $0[.SpineBase].position }
        guard two.count == 2 else { arrived = now; crossed = now; still = nil; return }
        let gap = two[1].x - two[0].x                                                     // 大于 0：一号在左边
        if gap > -0.15 { crossed = now } else if now - crossed > 0.3 { slots.swapAt(0, 1); crossed = now; still = nil; return }
        if still == nil || gap < 0.15 || zip(two, still!.at).contains(where: { simd_distance($0, $1) > 0.25 }) { still = (two, now) }
        settled = now - still!.since > 1 || (now - arrived > 5 && gap > 0.15)
    }

    // MARK: 其他

    private func clipped(_ inst: Int, _ labels: LabelMap?) -> Int {
        guard inst > 0, let l = labels else { return 0 }
        var e = 0
        for y in 0..<l.h { if l.data[y * l.w + l.w - 1] == inst { e |= 1 }; if l.data[y * l.w] == inst { e |= 2 } }
        for x in 0..<l.w { if l.data[x] == inst { e |= 4 }; if l.data[(l.h - 1) * l.w + x] == inst { e |= 8 } }
        return e
    }
}
