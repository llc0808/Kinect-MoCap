import Foundation
import Metal
import simd

/// 虚拟双人：两个体型、衣着不同的人在房间里活动，输出与真机同格式的彩色 + 深度。
final class SynthRenderer {
    struct Look {
        var height: Float, shoulder: Float, hip: Float, girth: Float
        var longHair: Bool, longTop: Bool, longSleeve: Bool
        var arm: Float = 1, leg: Float = 1, torso: Float = 1     // 各段比例
        var colors: [SIMD3<Float>]     // 皮肤 上衣 裤子 鞋 头发 五官
    }
    struct Prim { var a, b, f: SIMD4<Float>; var m: SIMD4<Int32> }
    struct U {
        var cam = SIMD4<Float>(), origin = SIMD4<Float>(), size = SIMD4<Float>()
        var count = SIMD4<Int32>()
        var bound = (SIMD4<Float>(), SIMD4<Float>(), SIMD4<Float>(), SIMD4<Float>(), SIMD4<Float>(), SIMD4<Float>())
        var range = (SIMD4<Int32>(), SIMD4<Int32>(), SIMD4<Int32>(), SIMD4<Int32>(), SIMD4<Int32>(), SIMD4<Int32>())
        var floorY = SIMD4<Float>()
    }

    /// 多人场景的站位（x, z），前后两排错开
    static let crowd: [SIMD2<Float>] = [[-0.36, 3.0], [0.42, 3.4], [1.12, 3.0], [-1.25, 3.4], [-1.86, 3.0], [2.05, 3.4]]
    var looks: [Look] = SynthRenderer.base + (2..<6).map { i in
        var l = SynthRenderer.base[i % 2]; l.height *= [0.97, 1.05, 1.02, 0.95][i - 2]
        l.colors[1] = [[0.16, 0.42, 0.30], [0.80, 0.62, 0.20], [0.20, 0.30, 0.62], [0.55, 0.25, 0.50]][i - 2]
        l.colors[2] = [[0.55, 0.50, 0.42], [0.12, 0.12, 0.13], [0.35, 0.30, 0.28], [0.70, 0.70, 0.72]][i - 2]
        return l
    }
    private static let base: [Look] = [
        Look(height: 1.80, shoulder: 0.205, hip: 0.095, girth: 1.06, longHair: false, longTop: true, longSleeve: true,
             colors: [[0.80, 0.60, 0.48], [0.62, 0.16, 0.15], [0.16, 0.19, 0.27], [0.86, 0.86, 0.84], [0.09, 0.07, 0.06], [0.25, 0.12, 0.10]]),
        Look(height: 1.64, shoulder: 0.172, hip: 0.098, girth: 0.90, longHair: true, longTop: false, longSleeve: false,
             colors: [[0.90, 0.71, 0.60], [0.90, 0.89, 0.84], [0.42, 0.45, 0.33], [0.18, 0.15, 0.14], [0.24, 0.14, 0.09], [0.55, 0.20, 0.18]]),
    ]
    let maps = CalibrationMaps.standard
    private let pColor = GPU.shared.compute("synthColor"), pDepth = GPU.shared.compute("synthDepth")
    private let depthBuffer = GPU.shared.device.makeBuffer(length: K2.depthCount * 8, options: .storageModeShared)!
    static let floorY: Float = -0.95, wallZ: Float = 4.4

    /// 摆姿势：返回 25 个关节（相机空间米）。画面是镜像的，所以人物的左侧在画面左边。
    func pose(_ person: Int, _ t: Float, crossing: Bool = false, crowd: Bool = false) -> [SIMD3<Float>] {
        let who = person % 2, L = looks[person], s = L.height / 1.75
        let ph = t + Float(person) * 1.7
        var x: Float = who == 0 ? -0.62 : 0.66, z: Float = who == 0 ? 2.75 : 2.95
        if crowd { x = SynthRenderer.crowd[person].x; z = SynthRenderer.crowd[person].y }
        x += 0.07 * sin(ph * 0.5); z += 0.10 * sin(ph * 0.37)
        if crossing { x = (who == 0 ? -1 : 1) * 0.8 * cos(t * 0.6); z = who == 0 ? 2.5 : 3.2 }
        let yaw = 0.32 * sin(ph * 0.43) + (who == 0 ? 0.12 : -0.10)
        let right = SIMD3<Float>(cos(yaw), 0, sin(yaw)), up = SIMD3<Float>(0, 1, 0)
        let front = SIMD3<Float>(sin(yaw), 0, -cos(yaw))
        let step = who == 1 ? 0.5 + 0.5 * sin(ph * 0.9) : 0.3 + 0.3 * sin(ph * 0.7)
        let squat = 0.05 * s * (0.5 + 0.5 * sin(ph * 0.8))
        let thigh = 0.43 * s * L.leg, shin = 0.42 * s * L.leg, ankleH: Float = 0.085 * s
        let lean = 0.10 * sin(ph * 0.55), bend = 0.05 + 0.05 * sin(ph * 0.4)

        var j = [SIMD3<Float>](repeating: .zero, count: 25)
        func set(_ k: KJoint, _ v: SIMD3<Float>) { j[k.rawValue] = v }
        func g(_ k: KJoint) -> SIMD3<Float> { j[k.rawValue] }
        let hipY = SynthRenderer.floorY + ankleH + thigh + shin - squat
        let base = SIMD3<Float>(x, hipY, z)
        let sp = simd_normalize(up + right * lean + front * bend)
        set(.SpineBase, base + up * 0.03 * s)
        set(.SpineMid, base + sp * 0.27 * s * L.torso)
        set(.SpineShoulder, base + sp * 0.50 * s * L.torso)
        set(.Neck, base + sp * (0.50 * L.torso + 0.07) * s)
        let headTilt = simd_normalize(sp + right * 0.08 * sin(ph * 0.9))
        set(.Head, g(.Neck) + headTilt * 0.155 * s)
        for side in 0..<2 {
            let sg: Float = side == 0 ? -1 : 1
            let sh = base + sp * (0.50 * L.torso - 0.025) * s + right * sg * L.shoulder
            // 手臂：A 挥手 / 叉腰，B 自然摆动 / 抬手
            var upper = SIMD3<Float>(sg * 0.18, -1, 0), fore = SIMD3<Float>(sg * 0.10, -1, 0.25)
            let a = who == 0 ? sin(ph * 0.6) : sin(ph * 0.5 + 1)
            if (side == 0) == (who == 0) {
                let k = smooth01(-0.2, 0.7, a)
                upper = simd_mix(upper, SIMD3(sg * 0.95, 0.10, 0.1), SIMD3(repeating: k))
                fore = simd_mix(fore, SIMD3(sg * (0.25 + 0.35 * sin(t * 3.1)), 1, 0.15), SIMD3(repeating: k))
            } else {
                upper.z = 0.22 * sin(ph * 1.1); fore.z = 0.35 + 0.25 * sin(ph * 1.1)
            }
            func w(_ v: SIMD3<Float>) -> SIMD3<Float> { simd_normalize(right * v.x + sp * v.y + front * v.z) }
            let el = sh + w(upper) * 0.29 * s * L.arm, wr = el + w(fore) * 0.255 * s * L.arm
            let hd = wr + w(fore) * 0.075 * s, tip = hd + w(fore) * 0.085 * s
            let th = wr + w(fore) * 0.06 * s + simd_normalize(right * -sg + front * 0.4) * 0.045 * s
            let hp = base + right * sg * L.hip * s
            // 腿：重心转移与小踏步，两骨 IK 保证脚贴地
            let lift = max(0, sin(ph * 1.3 + Float(side) * .pi)) * step * 0.10
            let foot = SIMD3<Float>(x, SynthRenderer.floorY + ankleH + lift, z) + right * sg * (0.115 * s + 0.03) + front * (lift * 0.9)
            let v = foot - hp, d = min(simd_length(v), thigh + shin - 0.002), dir = simd_normalize(v)
            let c = (thigh * thigh + d * d - shin * shin) / (2 * thigh * d)
            let kneeOut = simd_normalize(front + right * sg * 0.12 - dir * simd_dot(front + right * sg * 0.12, dir))
            let kn = hp + dir * thigh * c + kneeOut * thigh * sqrt(max(0, 1 - c * c))
            let an = hp + dir * d
            let ft = an + simd_normalize(front + right * sg * 0.22) * 0.13 * s - up * 0.055 * s
            if side == 0 {
                set(.ShoulderLeft, sh); set(.ElbowLeft, el); set(.WristLeft, wr); set(.HandLeft, hd); set(.HandTipLeft, tip); set(.ThumbLeft, th)
                set(.HipLeft, hp); set(.KneeLeft, kn); set(.AnkleLeft, an); set(.FootLeft, ft)
            } else {
                set(.ShoulderRight, sh); set(.ElbowRight, el); set(.WristRight, wr); set(.HandRight, hd); set(.HandTipRight, tip); set(.ThumbRight, th)
                set(.HipRight, hp); set(.KneeRight, kn); set(.AnkleRight, an); set(.FootRight, ft)
            }
        }
        return j
    }

    /// 一组舞蹈动作：转圈、举臂侧弯、弓步、抱臂、俯身、踢腿、下蹲、跳跃。两个人错开，同一时刻做不同的动作。
    /// 手臂方向用（向外，沿脊柱向上，向前），脚用相对平时站位的偏移（向外，向上，向前）。
    private struct Move { var yaw: Float = 0, bend: Float = 0.05, side: Float = 0, squat: Float = 0.02, jump: Float = 0
        var l = Move.down, r = Move.down, fl = SIMD3<Float>(), fr = SIMD3<Float>()
        typealias Arm = (SIMD3<Float>, SIMD3<Float>)
        static let down: Arm = ([0.15, -1, 0], [0.10, -1, 0.2]), wide: Arm = ([1, 0, 0], [1, 0.05, 0.05]), high: Arm = ([0.35, 0.95, 0.1], [-0.25, 0.95, 0.1]), ahead: Arm = ([0.15, -0.1, 1], [0, 0.1, 1])
        static let hug: Arm = ([0.1, -0.6, 0.6], [-1, 0.1, 0.35]), waist: Arm = ([0.7, -0.7, -0.2], [-0.8, -0.5, 0.35]), back: Arm = ([0.3, -0.8, -0.6], [0.2, -0.8, -0.5]), slant: Arm = ([0.75, 0.65, 0], [0.7, 0.7, 0]) }
    private static let moves: [Move] = [
        Move(), Move(l: Move.wide, r: Move.wide), Move(yaw: 90, l: Move.wide, r: Move.wide), Move(yaw: 180, l: Move.wide, r: Move.wide), Move(yaw: 270, l: Move.wide, r: Move.wide), Move(yaw: 360, l: Move.wide, r: Move.wide),
        Move(yaw: 360, side: 0.28, l: Move.high, r: Move.high), Move(yaw: 360, side: -0.28, l: Move.high, r: Move.high),
        Move(yaw: 350, side: 0.1, squat: 0.24, l: Move.wide, r: Move.slant, fr: [0.42, 0, 0]), Move(yaw: 385, l: Move.hug, r: Move.hug), Move(yaw: 370, bend: 1.5, squat: 0.05, l: Move.ahead, r: Move.ahead),
        Move(yaw: 360, l: Move.back, r: Move.back), Move(yaw: 340, bend: -0.05, l: Move.wide, r: Move.wide, fr: [0.05, 0.62, 0.62]), Move(yaw: 365, side: 0.15, l: Move.high, r: Move.wide, fl: [0.55, 0.55, 0.1]),
        Move(yaw: 360, bend: 0.35, squat: 0.34, l: Move.ahead, r: Move.ahead), Move(yaw: 360, jump: 0.24, l: Move.high, r: Move.high), Move(yaw: 320, l: Move.waist, r: Move.down), Move(yaw: 400, l: Move.slant, r: Move.waist, fl: [0.2, 0, 0.25])]
    /// 跳完一遍的时间（秒）
    static let danceLength = Float(moves.count) * 0.85

    func dance(_ person: Int, _ t: Float) -> [SIMD3<Float>] {
        let L = looks[person], s = L.height / 1.75, all = SynthRenderer.moves, n = all.count
        let at = (t / 0.85 + Float(person) * 7).truncatingRemainder(dividingBy: Float(n)), i = min(n - 1, Int(at)), w = smooth01(0, 1, at - Float(i)), a = all[i], b = all[(i + 1) % n]
        func m(_ x: Float, _ y: Float) -> Float { mix(x, y, w) }
        func m3(_ x: SIMD3<Float>, _ y: SIMD3<Float>) -> SIMD3<Float> { simd_mix(x, y, SIMD3(repeating: w)) }
        let yaw = m(a.yaw, i == n - 1 ? 360 : b.yaw) * .pi / 180
        let x: Float = person % 2 == 0 ? -0.78 : 0.80, z: Float = person % 2 == 0 ? 2.9 : 3.0
        let right = SIMD3<Float>(cos(yaw), 0, sin(yaw)), up = SIMD3<Float>(0, 1, 0), front = SIMD3<Float>(sin(yaw), 0, -cos(yaw))
        let thigh = 0.43 * s * L.leg, shin = 0.42 * s * L.leg, ankleH: Float = 0.085 * s, jump = m(a.jump, b.jump)
        let base = SIMD3<Float>(x, SynthRenderer.floorY + ankleH + thigh + shin - 0.012 - m(a.squat, b.squat) * s + jump, z)
        let sp = simd_normalize(up + right * m(a.side, b.side) + front * m(a.bend, b.bend)), fwd = simd_normalize(simd_cross(sp, right))
        var j = [SIMD3<Float>](repeating: .zero, count: 25)
        func set(_ k: KJoint, _ v: SIMD3<Float>) { j[k.rawValue] = v }
        set(.SpineBase, base + up * 0.03 * s); set(.SpineMid, base + sp * 0.27 * s * L.torso); set(.SpineShoulder, base + sp * 0.50 * s * L.torso)
        set(.Neck, base + sp * (0.50 * L.torso + 0.07) * s); set(.Head, j[2] + simd_normalize(sp + up * 0.3) * 0.155 * s)
        for side in 0..<2 {
            let sg: Float = side == 0 ? -1 : 1, p = side == 0 ? a.l : a.r, q = side == 0 ? b.l : b.r
            func dir(_ v: SIMD3<Float>) -> SIMD3<Float> { simd_normalize(right * v.x * sg + sp * v.y + fwd * v.z) }
            let u = dir(m3(p.0, q.0)), f = dir(m3(p.1, q.1)), sh = base + sp * (0.50 * L.torso - 0.025) * s + right * sg * L.shoulder
            let el = sh + u * 0.29 * s * L.arm, wr = el + f * 0.255 * s * L.arm, hd = wr + f * 0.075 * s, tip = hd + f * 0.085 * s
            let inward = simd_normalize(simd_cross(f, simd_cross(fwd - right * sg, f)) + SIMD3(repeating: 1e-4)), th = wr + f * 0.06 * s + inward * 0.045 * s
            let hp = base + right * sg * L.hip * s, o = side == 0 ? m3(a.fl, b.fl) : m3(a.fr, b.fr)
            let foot = SIMD3<Float>(x, SynthRenderer.floorY + ankleH + jump, z) + right * sg * (0.115 * s + 0.03 + o.x) + up * o.y + front * o.z
            let v = foot - hp, d = min(simd_length(v), thigh + shin - 0.004), e = simd_normalize(v), c = (thigh * thigh + d * d - shin * shin) / (2 * thigh * d)
            let out = front + right * sg * (0.12 + 0.6 * smooth01(0.1, 0.5, o.x)), knee = simd_normalize(out - e * simd_dot(out, e))
            let kn = hp + e * thigh * c + knee * thigh * sqrt(max(0, 1 - c * c)), an = hp + e * d, lift = smooth01(0.1, 0.4, o.y)
            let ft = an + simd_normalize(simd_mix(front + right * sg * 0.22 - up * 0.42, simd_normalize(an - kn) + knee * 0.5, SIMD3(repeating: lift))) * 0.14 * s
            let ks: [KJoint] = side == 0 ? [.ShoulderLeft, .ElbowLeft, .WristLeft, .HandLeft, .HandTipLeft, .ThumbLeft, .HipLeft, .KneeLeft, .AnkleLeft, .FootLeft] : [.ShoulderRight, .ElbowRight, .WristRight, .HandRight, .HandTipRight, .ThumbRight, .HipRight, .KneeRight, .AnkleRight, .FootRight]
            for (k, v) in zip(ks, [sh, el, wr, hd, tip, th, hp, kn, an, ft]) { set(k, v) }
        }
        return j
    }

    private func primitives(_ who: Int, _ j: [SIMD3<Float>]) -> [Prim] {
        let L = looks[who], s = L.height / 1.75, q = L.girth
        func g(_ k: KJoint) -> SIMD3<Float> { j[k.rawValue] }
        var out: [Prim] = []
        let right = simd_normalize(g(.ShoulderRight) - g(.ShoulderLeft)), sp = simd_normalize(g(.Neck) - g(.SpineBase))
        let front = simd_normalize(simd_cross(sp, right))
        let fr = front
        func add(_ a: SIMD3<Float>, _ ra: Float, _ b: SIMD3<Float>, _ rb: Float, _ mat: Int32, _ grp: Int32, flat: Float = 1, dir: SIMD3<Float>? = nil) {
            let d = dir ?? fr
            out.append(Prim(a: SIMD4(a, ra * s), b: SIMD4(b, rb * s), f: SIMD4(d, flat), m: SIMD4(mat, Int32(who), grp, 0)))
        }
        let sb = g(.SpineBase), sm = g(.SpineMid), ss = g(.SpineShoulder), nk = g(.Neck), hd = g(.Head)
        // 躯干（上衣，组 1）
        add(ss - sp * 0.05 * s, 0.150 * q, sm, 0.135 * q, 1, 1, flat: 1.45)
        add(sm, 0.135 * q, sb + sp * 0.03, 0.140 * q, 1, 1, flat: 1.42)
        add(g(.ShoulderLeft) + right * 0.03, 0.062 * q, g(.ShoulderRight) - right * 0.03, 0.062 * q, 1, 1)
        // 平下摆：比胯宽一圈
        let hemY: Float = L.longTop ? -0.075 : 0.035
        add(g(.HipLeft) + right * 0.012 + sp * hemY * s, 0.132 * q, g(.HipRight) - right * 0.012 + sp * hemY * s, 0.132 * q, 1, 1, flat: 1.0)
        add(sb + sp * 0.12 * s, 0.140 * q, sb + sp * hemY * s, 0.150 * q, 1, 1, flat: 1.35)
        // 骨盆与腿（裤子，组 2）
        add(g(.HipLeft) + right * 0.02, 0.098 * q, g(.HipRight) - right * 0.02, 0.098 * q, 2, 2, flat: 1.12)
        for side in 0..<2 {
            let l = side == 0
            let hp = l ? g(.HipLeft) : g(.HipRight), kn = l ? g(.KneeLeft) : g(.KneeRight)
            let an = l ? g(.AnkleLeft) : g(.AnkleRight), ft = l ? g(.FootLeft) : g(.FootRight)
            add(hp, 0.088 * q, kn, 0.060 * q, 2, 2); add(kn, 0.061 * q, an + (kn - an) * 0.06, 0.046 * q, 2, 2)
            add(an - simd_normalize(ft - an) * 0.03, 0.043, ft, 0.036, 3, 3)
            let sh = l ? g(.ShoulderLeft) : g(.ShoulderRight), el = l ? g(.ElbowLeft) : g(.ElbowRight)
            let wr = l ? g(.WristLeft) : g(.WristRight), ha = l ? g(.HandLeft) : g(.HandRight)
            let tip = l ? g(.HandTipLeft) : g(.HandTipRight), th = l ? g(.ThumbLeft) : g(.ThumbRight)
            if L.longSleeve {
                add(sh, 0.058 * q, el, 0.047 * q, 1, 1); add(el, 0.047 * q, wr + (el - wr) * 0.08, 0.036 * q, 1, 1)
            } else {
                add(sh, 0.060 * q, simd_mix(sh, el, SIMD3(repeating: 0.55)), 0.058 * q, 1, 1)
                add(sh, 0.046 * q, el, 0.039 * q, 0, 0); add(el, 0.039 * q, wr, 0.028 * q, 0, 0)
            }
            add(wr, 0.027, ha, 0.036, 0, 0); add(ha, 0.034, tip, 0.017, 0, 0); add(wr + (ha - wr) * 0.4, 0.016, th, 0.012, 0, 0)
        }
        // 颈和头（皮肤，组 0）
        add(nk - sp * 0.05 * s, 0.056, hd - sp * 0.05 * s, 0.052, 0, 0)
        add(hd - sp * 0.030 * s + fr * 0.012, 0.066, hd + sp * 0.040 * s, 0.082, 0, 0)
        add(hd - sp * 0.075 * s + fr * 0.028, 0.040, hd - sp * 0.03 * s + fr * 0.02, 0.060, 0, 0)
        add(hd + fr * 0.085 - sp * 0.012, 0.011, hd + fr * 0.094 - sp * 0.028, 0.013, 0, 0)          // 鼻
        for e: Float in [-1, 1] {
            add(hd + fr * 0.078 + right * e * 0.031 + sp * 0.012, 0.010, hd + fr * 0.078 + right * e * 0.034 + sp * 0.012, 0.010, 4, 3) // 眼
            add(hd + fr * 0.080 + right * e * 0.022 + sp * 0.034, 0.005, hd + fr * 0.076 + right * e * 0.044 + sp * 0.034, 0.004, 4, 3) // 眉
            add(hd + right * e * 0.083 - sp * 0.004, 0.014, hd + right * e * 0.083 + sp * 0.016, 0.016, 0, 0)                          // 耳
        }
        add(hd + fr * 0.076 - right * 0.018 - sp * 0.055, 0.006, hd + fr * 0.076 + right * 0.018 - sp * 0.055, 0.006, 5, 3)         // 嘴
        add(hd + sp * 0.050 * s - fr * 0.022, 0.088, hd + sp * 0.052 * s + fr * 0.018, 0.078, 4, 3)
        add(hd + sp * 0.01 - fr * 0.045, 0.074, hd - sp * 0.05 * s - fr * 0.045, L.longHair ? 0.072 : 0.045, 4, 3)
        if L.longHair {
            for e: Float in [-1, 1] { add(hd + right * e * 0.062 + sp * 0.03 - fr * 0.02, 0.042, hd + right * e * 0.085 - sp * 0.21 * s - fr * 0.02, 0.030, 4, 3) }
            add(hd - fr * 0.05, 0.075, hd - sp * 0.24 * s - fr * 0.055, 0.060, 4, 3)
        }
        return out
    }

    func render(_ t: Float, crossing: Bool = false, dancing: Bool = false, people: Int = 2, depth wantDepth: Bool = true) -> SensorFrame {
        let gpu = GPU.shared
        let joints = (0..<people).map { dancing ? dance($0, t) : pose($0, t, crossing: crossing, crowd: people > 2) }
        var prims: [Prim] = [], u = U(), colors: [SIMD4<Float>] = [SIMD4<Float>](repeating: .zero, count: 48)
        withUnsafeMutablePointer(to: &u.bound) { bp in
            withUnsafeMutablePointer(to: &u.range) { rp in
                let b = UnsafeMutableRawPointer(bp).assumingMemoryBound(to: SIMD4<Float>.self)
                let r = UnsafeMutableRawPointer(rp).assumingMemoryBound(to: SIMD4<Int32>.self)
                for k in 0..<people {
                    let p = primitives(k, joints[k])
                    r[k] = SIMD4(Int32(prims.count), Int32(prims.count + p.count), 0, 0)
                    var lo = joints[k][0], hi = lo
                    for q in p { lo = simd_min(lo, simd_min(q.a.xyz, q.b.xyz)); hi = simd_max(hi, simd_max(q.a.xyz, q.b.xyz)) }
                    b[k] = SIMD4((lo + hi) * 0.5, simd_length(hi - lo) * 0.5 + 0.14)
                    prims += p
                    for (i, c) in looks[k].colors.enumerated() { colors[k * 8 + i] = SIMD4(c, 1) }
                }
            }
        }
        u.count = SIMD4(Int32(prims.count), Int32(people), 0, 0)
        u.floorY = SIMD4(SynthRenderer.floorY, SynthRenderer.wallZ, 0, 0)
        let pb = makeBGRA(K2.colorW, K2.colorH)
        let cb = gpu.queue.makeCommandBuffer()!, enc = cb.makeComputeCommandEncoder()!
        let (tex, keep) = gpu.texture(pb, .bgra8Unorm, usage: [.shaderWrite])!
        var uc = u; let c = maps.cal.color
        uc.cam = SIMD4(c.fx, c.fy, c.cx, c.cy); uc.origin = SIMD4(-c.shift_m * 0.001, 0, 0, 0)
        uc.size = SIMD4(1920, 1080, 0, t.truncatingRemainder(dividingBy: 97))
        func bind(_ v: inout U) {
            // U 之后紧跟颜色表，与着色器里的结构一致
            var data = Data(bytes: &v, count: MemoryLayout<U>.stride)
            colors.withUnsafeBytes { data.append(contentsOf: $0) }
            data.withUnsafeBytes { enc.setBytes($0.baseAddress!, length: data.count, index: 0) }
        }
        let primBuffer = gpu.device.makeBuffer(bytes: prims, length: MemoryLayout<Prim>.stride * max(1, prims.count))!
        bind(&uc); enc.setBuffer(primBuffer, offset: 0, index: 1); enc.setTexture(tex, index: 0)
        enc.run(pColor, 1920, 1080)
        if wantDepth {
            var ud = u; let i = maps.cal.ir
            ud.cam = SIMD4(i.fx, i.fy, i.cx, i.cy); ud.size = SIMD4(512, 424, 0, uc.size.w)
            bind(&ud); enc.setBuffer(depthBuffer, offset: 0, index: 2)
            enc.run(pDepth, 512, 424)
        }
        enc.endEncoding(); cb.commit(); cb.waitUntilCompleted(); _ = keep

        let f = SensorFrame(color: pb)
        f.hostTime = Double(t); f.colorTimestamp = UInt32(t * 8000); f.depthTimestamp = f.colorTimestamp
        if wantDepth {
            let src = depthBuffer.contents().assumingMemoryBound(to: SIMD2<Float>.self)
            var d = [UInt16](repeating: 0, count: K2.depthCount), ir = d
            for i in 0..<K2.depthCount {
                let v = src[i], x = i % 512
                // 真机在物体边缘会丢深度，这里照样制造空洞
                let edge = x > 0 && x < 511 && abs(src[i - 1].x - src[i + 1].x) > 0.12
                d[i] = edge ? 0 : UInt16(clampf(v.x * 1000, 0, 8000))
                ir[i] = UInt16(clampf(9000 / max(0.3, v.x * v.x) * (v.y > 0 ? 1.0 : 0.7), 0, 65535))
            }
            f.depth = d; f.ir = ir
        }
        f.truth = SynthTruth(joints: joints, colorJoints: joints.map { $0.map { maps.cameraToColor($0) } })
        return f
    }
}

extension SIMD4 where Scalar == Float { var xyz: SIMD3<Float> { SIMD3(x, y, z) } }

/// 以 30 fps 播放虚拟场景。
final class SynthSource: FrameSource {
    let calibration: Calibration? = .standard
    let title = "演示模式（虚拟人物）"
    @Locked var onFrame: ((SensorFrame) -> Void)?
    @Locked var onStatus: ((SourceStatus) -> Void)?
    private let queue = DispatchQueue(label: "synth", qos: .userInitiated)
    private var timer: DispatchSourceTimer?
    private var n = 0
    private lazy var renderer = SynthRenderer()
    private let encoder = JPEGEncoder()
    @Locked var sink: RawSink?

    func start() {
        let t = DispatchSource.makeTimerSource(queue: queue)
        t.schedule(deadline: .now(), repeating: 1.0 / 30, leeway: .milliseconds(1))
        t.setEventHandler { [weak self] in
            guard let self else { return }
            let f = self.renderer.render(Float(self.n) / 30)
            f.index = self.n; f.colorSequence = UInt32(self.n); f.depthSequence = f.colorSequence; f.hostTime = hostNow()
            self.n += 1
            if let sink = self.sink, let j = self.encoder.encode(f.colorPixels) {
                let m = RawMeta(timestamp: f.colorTimestamp, sequence: f.colorSequence, hostTime: f.hostTime)
                sink.color(j, m); if let d = f.depth { sink.depth(d, f.ir, m) }
            }
            self.onFrame?(f)
        }
        timer = t; t.resume(); onStatus?(.running)
    }
    func stop() { timer?.cancel(); timer = nil; queue.sync {} }
}
