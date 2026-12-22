import Foundation
import CoreVideo
import simd

/// 传给着色器的拼接参数，字段次序与 Splice.metal 的 SpliceU 一致。
struct SpliceU {
    typealias F4 = SIMD4<Float>
    static let off = F4(-1e4, -1e4, -1e4, -1e4)
    var origin = F4(), up = F4(), scale = F4(), place = F4()
    var cutA = (F4(), F4()), cutB = (F4(), F4())
    var width = F4(), widthB = F4(), pelvisB = F4()
    var armA = (off, off, off, off, off, off), armB = (off, off, off, off, off, off)
    var legB = (off, off, off, off)
    var armR = F4(), legR = F4()
    var refPantsA = F4(), refArmA = F4(), refPantsB = F4(), refArmB = F4()
    var feet = off
    var topA = (F4(), F4(), F4(), F4(), F4()), topB = (F4(), F4(), F4(), F4(), F4())
}

/// 可调参数。评测脚本和界面都改这里。
struct SpliceTuning: Codable {
    var proportion: Float = 0.6        // 0 = 严格按真实尺寸拼，1 = 完全按标准身材比例调上半身大小
    var hemShadow: Float = 0.30
    var feather: Float = 0.010         // 接缝羽化，单位：躯干长
    var maxWiden: Float = 1.25
    var minNarrow: Float = 0.84
}

/// 低清遮罩的 CPU 读取，用来量腰宽。
struct MaskReader {
    let w: Int, h: Int, data: [Float]
    init(_ pb: CVPixelBuffer) {
        CVPixelBufferLockBaseAddress(pb, .readOnly); defer { CVPixelBufferUnlockBaseAddress(pb, .readOnly) }
        let w = CVPixelBufferGetWidth(pb), h = CVPixelBufferGetHeight(pb), bpr = CVPixelBufferGetBytesPerRow(pb)
        let base = CVPixelBufferGetBaseAddress(pb)!
        var d = [Float](repeating: 0, count: w * h)
        d.withUnsafeMutableBufferPointer { o in for y in 0..<h { memcpy(o.baseAddress! + y * w, base + y * bpr, w * 4) } }
        self.w = w; self.h = h; data = d
    }
    @inline(__always) func at(_ p: SIMD2<Float>) -> Float {
        let x = p.x * Float(w) / 1920 - 0.5, y = p.y * Float(h) / 1080 - 0.5
        guard x >= 0, y >= 0, x < Float(w - 1), y < Float(h - 1) else { return 0 }
        let i = Int(x), j = Int(y), fx = x - Float(i), fy = y - Float(j), k = j * w + i
        return mix(mix(data[k], data[k + 1], fx), mix(data[k + w], data[k + w + 1], fx), fy)
    }
}

/// 彩色画面取样（取小块平均，抗噪）。
struct ColorReader {
    let base: UnsafePointer<UInt8>, bpr: Int
    func patch(_ p: SIMD2<Float>, _ r: Int = 2) -> SIMD3<Float>? {
        guard p.x >= Float(r), p.y >= Float(r), p.x < Float(1920 - r), p.y < Float(1080 - r) else { return nil }      // 没检测到的关节是 NaN，也在这里挡住
        let x = Int(p.x), y = Int(p.y)
        var s = SIMD3<Float>.zero
        for j in stride(from: -r, through: r, by: 2) { for i in stride(from: -r, through: r, by: 2) {
            let o = base + (y + j) * bpr + (x + i) * 4
            s += SIMD3(Float(o[2]), Float(o[1]), Float(o[0]))
        } }
        let n = Float((r + 1) * (r + 1))
        return s / (n * 255)
    }
}

/// 每个人随时间积累的“衣着与身材模型”，与具体哪一帧无关。
final class Wardrobe {
    var hem = [Float](repeating: 0, count: 5), hemConf = [Float](repeating: 0, count: 5), n = 0
    var top = [SIMD4<Float>](repeating: .zero, count: 5), pants = SIMD4<Float>.zero, arm = SIMD4<Float>.zero
    var torso3: Float = 0, leg3: Float = 0
    static let columns: [Float] = [-0.26, -0.13, 0, 0.13, 0.26]

    /// 找上衣和裤子的分界：沿躯干到大腿取颜色，拟合一个“上衣色 -> 裤子色”的台阶。
    func observe(_ b: Body, frame g: Frame2D, mask: MaskReader, color: ColorReader) {
        let L = g.len, r = SIMD2<Float>(-g.up.y, g.up.x)
        let armSeg = g.arms(b)
        func inArm(_ p: SIMD2<Float>) -> Bool { armSeg.contains { Splicer.segDist(p, $0) < 0.13 * L } }
        func point(_ col: Int, _ v: Float) -> SIMD2<Float> {
            let u = Wardrobe.columns[col]
            if v >= 0 || col == 2 { return g.origin + g.up * v * L + r * u * L }
            // 骨盆以下沿着大腿走
            let s = u < 0 ? (b[.HipLeft].color, b[.KneeLeft].color) : (b[.HipRight].color, b[.KneeRight].color)
            let left = simd_dot(s.0 - g.origin, r) * u >= 0 ? s : (u < 0 ? (b[.HipRight].color, b[.KneeRight].color) : (b[.HipLeft].color, b[.KneeLeft].color))
            let hipU = simd_dot(left.0 - g.origin, r) / L
            return left.0 + (left.1 - left.0) * (-v / 0.84) + r * (u - hipU) * L * 0.8
        }
        var pantsSum = SIMD3<Float>.zero, pantsN: Float = 0
        for c in [0, 1, 3, 4, 2] {                           // 中间一列放最后：两腿间没有裤子可参考，借两侧的颜色
            let vs = Array(stride(from: Float(0.46), through: c == 2 ? -0.40 : -0.76, by: -0.02))
            var col: [(Float, SIMD3<Float>)] = []
            for v in vs {
                let p = point(c, v)
                guard mask.at(p) > 0.8, !inArm(p), let q = color.patch(p, 2) else { continue }
                col.append((v, q))
            }
            let up = col.filter { $0.0 > 0.22 }, lo = col.filter { $0.0 < -0.46 }
            guard up.count >= 4 else { continue }
            let mu = up.reduce(SIMD3<Float>.zero) { $0 + $1.1 } / Float(up.count), ml: SIMD3<Float>
            top[c] = top[c].w == 0 ? SIMD4(mu, 1) : simd_mix(top[c], SIMD4(mu, 1), SIMD4(repeating: 0.08))
            if c == 2 {
                guard pantsN > 0 || pants.w > 0 else { continue }
                ml = pantsN > 0 ? pantsSum / pantsN : SIMD3(pants.x, pants.y, pants.z)
            } else {
                guard lo.count >= 3 else { continue }
                ml = lo.reduce(SIMD3<Float>.zero) { $0 + $1.1 } / Float(lo.count)
                pantsSum += ml; pantsN += 1
            }
            let axis = ml - mu, len2 = simd_length_squared(axis)
            guard len2 > 0.0036 else { continue }             // 上下几乎同色：接在哪里都看不出来，用默认位置
            let t = col.map { clampf(simd_dot($0.1 - mu, axis) / len2, -0.3, 1.3) }
            var below = t.reduce(0) { $0 + (1 - $1) * (1 - $1) }, above: Float = 0, best = Float.infinity, bi = 0
            for i in 0...t.count { if above + below < best { best = above + below; bi = i }; if i < t.count { above += t[i] * t[i]; below -= (1 - t[i]) * (1 - t[i]) } }
            guard bi > 0, bi < col.count else { continue }
            let conf = clampf(1 - best / Float(col.count) * 5, 0, 1) * clampf((len2.squareRoot() - 0.05) / 0.12, 0.2, 1)
            let h = (col[bi - 1].0 + col[bi].0) * 0.5
            let k = max(0.05, 1 / Float(n + 1)) * conf
            hem[c] = hemConf[c] == 0 ? h : mix(hem[c], h, k)
            hemConf[c] = max(hemConf[c] * 0.995, conf)
        }
        n += 1
        if pantsN > 0 { let c = SIMD4(pantsSum / pantsN, 1); pants = pants.w == 0 ? c : simd_mix(pants, c, SIMD4(repeating: 0.08)) }
        var a = SIMD3<Float>.zero, an: Float = 0
        for (e, w, h) in [(KJoint.ElbowLeft, KJoint.WristLeft, KJoint.HandLeft), (.ElbowRight, .WristRight, .HandRight)] where b[w].confidence > 0.3 {
            for f: Float in [0.5, 0.75, 0.95] { if let q = color.patch(simd_mix(b[e].color, b[w].color, SIMD2(repeating: f)), 2) { a += q; an += 0.5 } ; an += 0.5 }
            if let q = color.patch(b[h].color, 2) { a += q; an += 1 }
        }
        if an > 0 { let c = SIMD4(a / an, 0.8); arm = arm.w == 0 ? c : simd_mix(arm, c, SIMD4(repeating: 0.08)) }
        // 身材（米）：站直、关节可靠时才更新
        let t3 = simd_length(b[.SpineShoulder].position - b[.SpineBase].position)
        if b[.SpineBase].state == .tracked, b[.SpineShoulder].state == .tracked, t3 > 0.25, t3 < 0.8 { torso3 = torso3 == 0 ? t3 : mix(torso3, t3, 0.03) }
        var l3: Float = 0, ln: Float = 0
        for (h, k, a) in [(KJoint.HipLeft, KJoint.KneeLeft, KJoint.AnkleLeft), (.HipRight, .KneeRight, .AnkleRight)] where b[h].state == .tracked && b[k].state == .tracked && b[a].state == .tracked {
            l3 += simd_length(b[k].position - b[h].position) + simd_length(b[a].position - b[k].position); ln += 1
        }
        if ln > 0 { l3 /= ln; if l3 > 0.4, l3 < 1.2 { leg3 = leg3 == 0 ? l3 : mix(leg3, l3, 0.03) } }
    }

    /// 平滑后的 5 列高度；没把握的列向邻居和默认值靠拢。
    func profile(fallback: Float) -> [Float] {
        let base = zip(hem, hemConf).map { mix(fallback, $0, clampf($1 * 1.6, 0, 1)) }
        let any = hemConf.max() ?? 0
        let mean = any > 0 ? zip(hem, hemConf).reduce(0) { $0 + $1.0 * $1.1 } / hemConf.reduce(0, +) : fallback
        let raw: [Float] = (0..<5).map { i in
            let own = hemConf[i] > 0.15 ? base[i] : mix(fallback, mean, clampf(any * 1.6, 0, 1))
            let l = base[max(0, i - 1)], r = base[min(4, i + 1)]
            let cl = hemConf[max(0, i - 1)] + 0.05, cr = hemConf[min(4, i + 1)] + 0.05, co = 2 * hemConf[i] + 0.1
            return (own * co + l * cl + r * cr) / (co + cl + cr)
        }
        // 外侧可以更低（敞开的外套），但不会比内侧高出一截：那多半是手臂或胯部造成的误判
        return [min(raw[0], raw[1] + 0.03), raw[1], raw[2], raw[3], min(raw[4], raw[3] + 0.03)]
    }
}

/// 一个人在画面里的骨盆坐标系。
struct Frame2D {
    var origin: SIMD2<Float>, up: SIMD2<Float>, len: Float
    func arms(_ b: Body) -> [SIMD4<Float>] {
        func seg(_ a: KJoint, _ c: KJoint) -> SIMD4<Float> {
            guard b[a].state != .notTracked, b[c].state != .notTracked, b[a].color.valid, b[c].color.valid else { return SpliceU.off }
            return SIMD4(b[a].color.x, b[a].color.y, b[c].color.x, b[c].color.y)
        }
        return [seg(.ElbowLeft, .WristLeft), seg(.WristLeft, .HandLeft), seg(.HandLeft, .HandTipLeft),
                seg(.ElbowRight, .WristRight), seg(.WristRight, .HandRight), seg(.HandRight, .HandTipRight)]
    }
}

final class Splicer {
    var tuning = SpliceTuning()
    var jumped = false                         // 本帧换了站位，合成时重新淡入
    var nudge: Float = 0                       // 手动左右微调（像素）
    private var wardrobes: [Int: Wardrobe] = [:]
    private var fScale = OneEuro(0.4, 0.05), fA = [OneEuro](repeating: OneEuro(3.0, 0.02), count: 2)
    private var fUp = [OneEuro](repeating: OneEuro(1.2, 0.6), count: 2), fLen = [OneEuro](repeating: OneEuro(0.8, 0.004), count: 2)
    private var fW = [OneEuro](repeating: OneEuro(0.6, 0.004), count: 6)
    private var pair = (-1, -1), lastTime = 0.0, x: Float?, side = 0

    static func segDist(_ p: SIMD2<Float>, _ s: SIMD4<Float>) -> Float {
        guard s.z > -9000 else { return 1e5 }
        let a = p - SIMD2(s.x, s.y), b = SIMD2(s.z, s.w) - SIMD2(s.x, s.y)
        return simd_length(a - b * clampf(simd_dot(a, b) / max(simd_length_squared(b), 1e-3), 0, 1))
    }

    func wardrobe(_ id: Int) -> Wardrobe { if let w = wardrobes[id] { return w }; let w = Wardrobe(); wardrobes[id] = w; return w }

    private func frame(_ b: Body, _ i: Int, _ dt: Float) -> Frame2D? {
        let o = b[.SpineBase].color, t = b[.SpineShoulder].color
        guard o.valid, t.valid, b[.SpineShoulder].state != .notTracked, b[.SpineBase].state != .notTracked else { return nil }
        let d = t - o, L = simd_length(d)
        guard L > 40 else { return nil }
        // 倒立时角度会在 ±180° 之间跳，换算到离上一帧最近的那一圈再滤波
        let raw = atan2(d.x, -d.y), near = fUp[i].x ?? raw
        let ang = fUp[i].filter(near + remainderf(raw - near, 2 * .pi), dt)
        return Frame2D(origin: o, up: SIMD2(sin(ang), -cos(ang)), len: fLen[i].filter(L, dt))
    }

    /// 从骨盆轴线向一侧量到身体边缘（不把垂下的手臂算进去）。
    private func extent(_ g: Frame2D, _ m: MaskReader, _ arms: [SIMD4<Float>], v: Float, side: Float) -> Float {
        let r = SIMD2<Float>(-g.up.y, g.up.x) * side, c = g.origin + g.up * v * g.len
        var last: Float = 0, d: Float = 0
        while d < g.len * 0.75 {
            let p = c + r * d
            if d > 0.12 * g.len, m.at(p) < 0.5 { break }
            if d > 0.24 * g.len, arms.contains(where: { Splicer.segDist(p, $0) < 0.085 * g.len }) { break }
            last = d; d += 2
        }
        return clampf(last, 0.20 * g.len, 0.62 * g.len)
    }

    /// 计算本帧的拼接参数。a 提供上半身，b 提供下半身。缺条件时返回 nil。
    func plan(_ f: TrackedFrame, upper a: Body, lower b: Body) -> SpliceU? {
        guard let ma = f.masks[a.slot], let mb = f.masks[b.slot] else { return nil }
        let dt = Float(clampf(Float(f.sensor.hostTime - lastTime), 1 / 120, 0.2)); lastTime = f.sensor.hostTime
        if pair != (a.trackingId, b.trackingId) {
            pair = (a.trackingId, b.trackingId)
            fScale.reset()
            for i in 0..<2 { fA[i].reset(); fUp[i].reset(); fLen[i].reset() }
            for i in fW.indices { fW[i].reset() }
        }
        guard let ga = frame(a, 0, dt), let gb = frame(b, 1, dt) else { return nil }
        func feet(_ p: Body, _ g: Frame2D) -> SIMD4<Float> {
            let l = p[.AnkleLeft].color, r = p[.AnkleRight].color, dy = 0.13 * g.len
            return l.y < 1120 || r.y < 1120 ? SIMD4(l.x, l.y + dy, r.x, r.y + dy) : SpliceU.off
        }
        if a.trackingId == b.trackingId {                 // 一位舞者控制两个 avatar：整个人原样复制，不裁剪
            var u = SpliceU()
            u.origin = SIMD4(ga.origin.x, ga.origin.y, ga.origin.x, ga.origin.y); u.up = SIMD4(ga.up.x, ga.up.y, ga.up.x, ga.up.y)
            u.scale = SIMD4(1, ga.len, ga.len, tuning.feather); u.feet = feet(a, ga)
            u.place = SIMD4(placement(a, ga, dt: dt), 0, 1, tuning.hemShadow)
            return u
        }
        let ra = MaskReader(ma), rb = MaskReader(mb), wa = wardrobe(a.trackingId), wb = wardrobe(b.trackingId)
        let pb = f.sensor.colorPixels
        CVPixelBufferLockBaseAddress(pb, .readOnly)
        let cr = ColorReader(base: UnsafePointer(CVPixelBufferGetBaseAddress(pb)!.assumingMemoryBound(to: UInt8.self)), bpr: CVPixelBufferGetBytesPerRow(pb))
        wa.observe(a, frame: ga, mask: ra, color: cr); wb.observe(b, frame: gb, mask: rb, color: cr)
        CVPixelBufferUnlockBaseAddress(pb, .readOnly)

        // ---- 大小：先换算到同一距离（真实比例），再按身材比例做部分修正 ----
        let za = a[.SpineBase].position.z, zb = b[.SpineBase].position.z
        var s: Float = za > 0.3 && zb > 0.3 ? za / zb : gb.len / ga.len
        if wa.torso3 > 0, wb.leg3 > 0 { s *= clampf(powf(wb.leg3 * 0.60 / wa.torso3, tuning.proportion), 0.80, 1.25) }
        else if wa.torso3 > 0, wb.torso3 > 0 { s *= clampf(powf(wb.torso3 / wa.torso3, tuning.proportion), 0.80, 1.25) }
        s = fScale.filter(clampf(s, 0.35, 2.8), dt)
        let L = ga.len * s

        var u = SpliceU()
        u.origin = SIMD4(ga.origin.x, ga.origin.y, gb.origin.x, gb.origin.y)
        u.up = SIMD4(ga.up.x, ga.up.y, gb.up.x, gb.up.y)
        u.scale = SIMD4(s, ga.len, L, tuning.feather)
        // B 的裤腰是按 B 自己的躯干长度量的，换算到拼接人的单位
        let kb = gb.len / L
        let ca = wa.profile(fallback: 0.02).map { $0 + 0.012 }, cb = wb.profile(fallback: 0.12).map { $0 * kb }
        u.cutA = (SIMD4(ca[0], ca[1], ca[2], ca[3]), SIMD4(ca[4], 0, 0, 0))
        u.cutB = (SIMD4(cb[0], cb[1], cb[2], cb[3]), SIMD4(cb[4], 0, 0, 0))

        // ---- 腰部轮廓对齐 ----
        let armA = ga.arms(a), armB = gb.arms(b)
        let seam = (ca[1] + ca[2] + ca[3]) / 3, beltB = (cb[1] + cb[3]) * 0.5
        var wA = SIMD2(extent(ga, ra, armA, v: seam + 0.06, side: -1), extent(ga, ra, armA, v: seam + 0.06, side: 1))
        let vb = min(seam - 0.06, beltB - 0.06) / kb
        var wB = SIMD2(extent(gb, rb, armB, v: vb, side: -1), extent(gb, rb, armB, v: vb, side: 1))
        // 重心略偏时左右各自会差很多；一半按各自、一半按平均，轮廓更稳
        wA = (wA + SIMD2(repeating: (wA.x + wA.y) * 0.5)) * 0.5; wB = (wB + SIMD2(repeating: (wB.x + wB.y) * 0.5)) * 0.5
        wA = SIMD2(fW[0].filter(wA.x, dt), fW[1].filter(wA.y, dt)); wB = SIMD2(fW[2].filter(wB.x, dt), fW[3].filter(wB.y, dt))
        var sa = SIMD2<Float>(1, 1), sb = SIMD2<Float>(1, 1)
        for i in 0..<2 {
            let have = wA[i] * s, need = wB[i] * 1.03
            if have < need {                                   // 上衣比胯窄：上衣放宽一些，胯收一些
                sa[i] = min(tuning.maxWiden, powf(need / have, 0.65))
                sb[i] = max(tuning.minNarrow, have * sa[i] / need)
            } else if have > need * 1.40 {                     // 上衣宽太多：收一点
                sa[i] = max(0.86, powf(need * 1.40 / have, 0.6))
            }
        }
        u.width = SIMD4(wA.x, wA.y, sa.x, sa.y)
        u.widthB = SIMD4(wB.x, wB.y, sb.x, sb.y)
        u.pelvisB = SIMD4(wB.x, wB.y, 0, 0)

        func t6(_ v: [SIMD4<Float>]) -> (SIMD4<Float>, SIMD4<Float>, SIMD4<Float>, SIMD4<Float>, SIMD4<Float>, SIMD4<Float>) { (v[0], v[1], v[2], v[3], v[4], v[5]) }
        u.armA = t6(armA); u.armB = t6(armB)
        func leg(_ p: KJoint, _ q: KJoint) -> SIMD4<Float> { SIMD4(b[p].color.x, b[p].color.y, b[q].color.x, b[q].color.y) }
        u.legB = (leg(.HipLeft, .KneeLeft), leg(.KneeLeft, .AnkleLeft), leg(.HipRight, .KneeRight), leg(.KneeRight, .AnkleRight))
        u.armR = SIMD4(0.105 * ga.len, 0.135 * ga.len, 0.13 * gb.len, 0.17 * gb.len)
        let thigh = max(0.15 * gb.len, (wB.x + wB.y) * 0.5 - abs(simd_dot(b[.HipRight].color - b[.HipLeft].color, SIMD2(-gb.up.y, gb.up.x))) * 0.5)
        u.legR = SIMD4(min(thigh, 0.24 * gb.len), min(thigh, 0.24 * gb.len) * 0.72, 0, 0)
        u.refPantsA = wa.pants; u.refArmA = wa.arm; u.refPantsB = wb.pants; u.refArmB = wb.arm
        u.topA = (wa.top[0], wa.top[1], wa.top[2], wa.top[3], wa.top[4]); u.topB = (wb.top[0], wb.top[1], wb.top[2], wb.top[3], wb.top[4])
        u.feet = feet(b, gb)
        u.place = SIMD4(placement(a, gb, dt: dt), 0, 1, tuning.hemShadow)
        return u
    }

    /// 第三个人站哪儿：优先两人中间的空当，不够就去更空的一侧；移动要平缓。
    private func placement(_ a: Body, _ g: Frame2D, dt: Float) -> Float {
        let bx = g.origin.x
        let xs = [a[.SpineBase].color.x, bx].sorted(), half = g.len * 0.62
        // 三个候选位置：中间、最左、最右。取离两个人和画面边缘都最宽松的，中间稍微优先
        let spots: [Float] = [(xs[0] + xs[1]) * 0.5, max(half, min(xs[0] * 0.5, xs[0] - half * 2)), min(1920 - half, max((xs[1] + 1920) * 0.5, xs[1] + half * 2))]
        func room(_ c: Float) -> Float { min(abs(c - xs[0]), abs(c - xs[1])) - half * 1.7 + min(0, min(c, 1920 - c) - half) }
        var score = spots.map { min(room($0), half) }
        score[0] += half * 0.25
        if x != nil { score[side] += half * 0.45 }               // 迟滞：原位置还行就不挪
        side = score.indices.max { score[$0] < score[$1] }!
        let target = spots[side] + nudge
        // 要换到很远的位置时不从别人身上滑过去，直接在新位置重新出现
        if let old = x, abs(target - old) > half * 1.6 { x = target; jumped = true }
        x = x.map { $0 + (target - $0) * (1 - expf(-dt * 2.2)) } ?? target
        return x! - bx
    }

    /// 第三个人的骨骼：上半身关节来自 a，下半身来自 b，位置与画面里的拼接人一致。
    func body(_ u: SpliceU, upper a: Body, lower b: Body, maps: CalibrationMaps?) -> Body {
        var r = b
        r.trackingId = 0; r.slot = -1; r.index = 0; r.instance = 0
        r.handLeft = a.handLeft; r.handRight = a.handRight; r.handLeftConfidence = a.handLeftConfidence; r.handRightConfidence = a.handRightConfidence
        let s = u.scale.x, oa = SIMD2(u.origin.x, u.origin.y), ob = SIMD2(u.origin.z, u.origin.w), shift = SIMD2(u.place.x, u.place.y)
        let za = a[.SpineBase].position.z, zb = b[.SpineBase].position.z, s3 = za > 0.3 && zb > 0.3 ? s * zb / za : 1
        let metres = maps.map { shift.x / $0.cal.color.fx * max(zb, 0) } ?? 0
        let lower: Set<KJoint> = [.SpineBase, .HipLeft, .HipRight, .KneeLeft, .KneeRight, .AnkleLeft, .AnkleRight, .FootLeft, .FootRight]
        for k in KJoint.allCases {
            if lower.contains(k) {
                r[k] = b[k]; r[k].color += shift
            } else {
                r[k] = a[k]
                r[k].color = ob + (a[k].color - oa) * s + shift
                r[k].position = b[.SpineBase].position + (a[k].position - a[.SpineBase].position) * s3
            }
            r[k].position.x += metres
            r[k].depth = maps.map { $0.cameraToDepth(r[k].position) } ?? SIMD2(repeating: .nan)
        }
        return r
    }

    func forget(keeping ids: Set<Int>) { wardrobes = wardrobes.filter { ids.contains($0.key) } }
}
