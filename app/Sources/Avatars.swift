import Foundation
import simd

/// 对照实验模式：舞者数 : avatar 数。
enum Ratio: Int, CaseIterable {
    case oneToOne = 0, oneToTwo, twoToThree
    var dancers: Int { self == .twoToThree ? 2 : 1 }
    var avatars: Int { rawValue + 1 }
    var title: String { "\(dancers):\(avatars)" }
    var hint: String { ["每位舞者只控制自己的 avatar", "一位舞者控制自己的 avatar，同时控制共同 avatar", "两位舞者各控制自己的 avatar，再一起控制共同 avatar"][rawValue] }
}

/// 一帧里的全部 avatar，相机空间，单位米。发给 TouchDesigner、写进录制、画在三维视图里的是同一份。
struct Avatars {
    var ratio = Ratio.twoToThree
    var own: [Body?] = [nil, nil]          // 两位舞者各自的 avatar
    var shared: Body?                      // 共同 avatar
    var upper = 0, lower = 1               // 共同 avatar 的上、下半身由哪位舞者控制
    var floor: SIMD4<Float>?
    var shift = Stage.home.map { SIMD2($0, -2.5) }      // 每个 avatar 放到舞台上要平移多少：地面放平以后的 x、z
}

/// 三个火柴人在屏幕上怎么摆：左右是两位舞者，中间是共同 avatar，各占一格。单位米。
/// 平移量由这里算好发给 TouchDesigner，所以程序里和 TouchDesigner 里看到的站位一样。
struct Stage {
    static let home: [Float] = [-1.55, 1.55, 0]                              // 一号、二号、共同 avatar 那一格的中间
    static let free = [SIMD2<Float>(0.20, 0.4), SIMD2(0.20, 0.4), SIMD2(0.10, 0.4)]      // 离中间多远以内随便走（左右、前后）
    static let most = [SIMD2<Float>(0.50, 0.9), SIMD2(0.50, 0.9), SIMD2(0.30, 0.9)]      // 最远能走到哪里
    static let camera: Float = 7, eye: Float = 1.0, width: Float = 44        // 观众离舞台多远、眼睛多高，横向视角多少度
    static let bone: Float = 0.032, head: Float = 0.115                      // 骨头的半径、头的半径

    private let x: SIMD3<Float>, y: SIMD3<Float>, z: SIMD3<Float>, h: Float
    /// 把地面放平：传感器稍微朝下装时，人也是站直的。不知道地面在哪里时，当作传感器端正地放在 1 米高
    init(floor: SIMD4<Float>?) {
        let f = floor ?? SIMD4(0, 1, 0, 1), m = max(1e-6, simd_length(SIMD3(f.x, f.y, f.z)))
        y = SIMD3(f.x, f.y, f.z) / m; h = f.w / m
        x = simd_normalize(SIMD3(1, 0, 0) - y * y.x); z = simd_cross(x, y)
    }
    /// 相机空间 → x 向画面右、y 离地多高、z 离传感器多远
    func level(_ p: SIMD3<Float>) -> SIMD3<Float> { SIMD3(simd_dot(p, x), simd_dot(p, y) + h, simd_dot(p, z)) }
}

/// 由两位舞者的骨架生成共同 avatar。只用骨架，不依赖画面抠像。
final class AvatarMaker {
    /// 归下半身那位舞者控制的关节
    static let lower: Set<KJoint> = [.SpineBase, .HipLeft, .HipRight, .KneeLeft, .KneeRight, .AnkleLeft, .AnkleRight, .FootLeft, .FootRight]
    private var pair = (-1, -1), last = 0.0, size: Float = 1
    private var gap: Float = 0, twist: Float = 0          // 两人朝向相差多少、共同 avatar 的腰实际扭了多少（弧度）
    private var held = [(body: Body, at: Double)?](repeating: nil, count: 2), live = (true, true)      // 两位舞者最近一次的骨架；这一帧是不是真的看到了
    private var lead = (who: 0, choice: -1, at: -10.0)    // 1:2 里由谁控制、界面上选的是谁、最后一次看到选定的那位是什么时候
    private var offset = SIMD3<Float>.zero                // 共同 avatar 的骨盆比出下半身的舞者偏多少（水平方向）
    private var ankles: (SIMD3<Float>, SIMD3<Float>)?, slow: Float = 0      // 出下半身那位的两只脚踝；较慢那只脚的速度（米/秒）
    private var shown: Body?, carry = [SIMD3<Float>](repeating: .zero, count: KJoint.count)
    private var spots = [(shift: SIMD2<Float>, at: SIMD2<Float>, feet: (SIMD3<Float>, SIMD3<Float>), time: Double, id: Int)?](repeating: nil, count: 3)

    func reset() { pair = (-1, -1); held = [nil, nil]; shown = nil; spots = [nil, nil, nil]; lead.choice = -1 }

    /// 这个 avatar 放到舞台上要平移多少。刚出现时站在自己那一格的中间，之后照真人的走动走；
    /// 快走出这一格时，只抵消继续往外走的那部分，而且只在脚正在迈步时抵消。所以三个人不会撞在一起，站着时脚也不会滑。
    private func spot(_ i: Int, _ b: Body?, _ id: Int, _ stage: Stage, _ now: Double) -> SIMD2<Float> {
        let home = SIMD2(Stage.home[i], 0)
        guard let b, !b.flat, b[.SpineBase].state != .notTracked else { return spots[i]?.shift ?? SIMD2(home.x, -2.5) }
        let q = stage.level(b[.SpineBase].position), p = SIMD2(q.x, q.z), feet = (b[.AnkleLeft].position, b[.AnkleRight].position)
        var s = (shift: home - p, at: p, feet: feet, time: now, id: id)
        // 暂停很久再继续时，同一个人留在原地；走出了自己那一格才回到中间
        if let l = spots[i], now >= l.time, now - l.time < 2 || (l.id == id && abs(p.x + l.shift.x - home.x) < Stage.most[i].x && abs(p.y + l.shift.y) < Stage.most[i].y) {
            if l.id != id { s.shift = l.at + l.shift - p } else {                  // 换了人：站到原来那个人的位置
                s.shift = l.shift
                let step = p - l.at, off = p + l.shift - home
                let walk = smooth01(0.1, 0.4, max(simd_length(feet.0 - l.feet.0), simd_length(feet.1 - l.feet.1)) / Float(max(0.01, now - l.time)))
                for c in 0..<2 where step[c] * off[c] > 0 { s.shift[c] -= walk * step[c] * smooth01(Stage.free[i][c], Stage.most[i][c], abs(off[c])) }
            }
        }
        spots[i] = s
        return s.shift
    }

    /// 这位舞者的骨架。被挡住、没认出来不到 0.8 秒时，用最后看到的那一份顶上，共同 avatar 不会一闪一闪。
    private func recent(_ i: Int, _ f: TrackedFrame) -> (body: Body, live: Bool)? {
        let now = f.sensor.hostTime
        if let b = f.slot(i) { if b.flat { return nil }; held[i] = (b, now); return (b, true) }
        guard let h = held[i], now >= h.at, now - h.at < 0.8 else { return nil }
        return (h.body, false)
    }

    /// 1:2 里由谁控制：选定的那位。他离开 0.8 秒以上才换成另一位，被挡住一瞬间时不来回换。
    private func leader(_ first: Int, _ f: TrackedFrame) -> Int {
        let now = f.sensor.hostTime
        if f.slot(first) != nil || lead.choice != first || now < lead.at { lead = (f.slot(first) != nil ? first : 1 - first, first, now) }
        else if !(now - lead.at < 0.8), f.slot(1 - first) != nil { lead.who = 1 - first }          // 和 recent 同一条界线，中间不空一帧
        return lead.who
    }

    func make(_ f: TrackedFrame, _ o: RenderOptions, maps: CalibrationMaps?) -> Avatars {
        var r = Avatars(), dt = Float(f.sensor.hostTime - last)
        last = f.sensor.hostTime; dt = dt >= 0 && dt < 0.5 ? dt : 1 / 30           // 0 = 暂停时把同一帧重画一遍，什么都不该动
        let first = o.upperIsFirst ? 0 : 1
        r.ratio = o.ratio
        switch o.ratio {
        case .oneToOne:
            r.own = [f.slot(0), f.slot(1)]
        case .oneToTwo:
            let i = leader(first, f)
            r.upper = i; r.lower = i; r.own[i] = f.slot(i)
            if let a = recent(i, f), a.body[.SpineBase].state != .notTracked { r.shared = place(a.body, SIMD3(1, 0, 0), f, maps) }
        case .twoToThree:
            r.own = [f.slot(0), f.slot(1)]; r.upper = first; r.lower = 1 - first
            if let a = recent(first, f), let b = recent(1 - first, f), a.live || b.live { r.shared = join(a.body, b.body, f, maps, dt, (a.live, b.live)) }
        }
        if o.ratio != .twoToThree || r.shared == nil { shown = nil }
        let stage = Stage(floor: f.floor), now = f.sensor.hostTime
        r.floor = f.floor
        r.shift = [spot(0, r.own[0], r.own[0]?.trackingId ?? 0, stage, now), spot(1, r.own[1], r.own[1]?.trackingId ?? 0, stage, now),
                   spot(2, r.shared, (f.slot(r.upper)?.trackingId ?? pair.0) << 16 + (f.slot(r.lower)?.trackingId ?? pair.1) << 1 + r.upper, stage, now)]
        return r
    }

    /// 平移到新位置，重新算画面坐标和关节朝向。
    private func place(_ b: Body, _ shift: SIMD3<Float>, _ f: TrackedFrame, _ maps: CalibrationMaps?) -> Body {
        var r = b
        r.trackingId = 0; r.slot = -1; r.index = 0; r.instance = 0; r.clippedEdges = 0
        for i in 0..<KJoint.count where r.joints[i].state != .notTracked {
            r.joints[i].position += shift
            r.joints[i].color = maps.map { $0.cameraToColor(r.joints[i].position) } ?? SIMD2(repeating: .nan)
            r.joints[i].depth = maps.map { $0.cameraToDepth(r.joints[i].position) } ?? SIMD2(repeating: .nan)
        }
        r.orient()
        return r
    }

    private func join(_ a: Body, _ b: Body, _ f: TrackedFrame, _ maps: CalibrationMaps?, _ dt: Float, _ now: (Bool, Bool)) -> Body? {
        for k in [KJoint.SpineBase, .SpineMid, .SpineShoulder, .ShoulderLeft, .ShoulderRight] where a[k].state == .notTracked { return nil }
        for k in [KJoint.SpineBase, .HipLeft, .HipRight, .KneeLeft, .KneeRight, .AnkleLeft, .AnkleRight] where b[k].state == .notTracked { return nil }
        func len(_ x: Body, _ p: KJoint, _ q: KJoint) -> Float { simd_length(x[p].position - x[q].position) }
        let fresh = pair != (a.trackingId, b.trackingId) || shown == nil
        pair = (a.trackingId, b.trackingId)

        // 大小：高个子的上身配矮个子的腿时，按正常身材比例把上身调整一部分
        let torso = len(a, .SpineBase, .SpineMid) + len(a, .SpineMid, .SpineShoulder)
        let leg = (len(b, .HipLeft, .KneeLeft) + len(b, .KneeLeft, .AnkleLeft) + len(b, .HipRight, .KneeRight) + len(b, .KneeRight, .AnkleRight)) / 2
        guard torso > 0.1, leg > 0.2 else { return nil }
        let want = clampf(powf(leg * 0.60 / torso, 0.6), 0.80, 1.25)
        size = fresh ? want : size + (want - size) * (1 - expf(-dt))

        // 朝向：上身跟着控制它的舞者转，但腰不能无限扭。真人录制里，肩和胯的夹角 95% 的时间在 35° 以内，99% 在 50° 以内；
        // 所以两人朝向相差 35° 以内完全照搬，再多就逐渐停在 52° 左右
        let n = f.floor.map { simd_normalize(SIMD3($0.x, $0.y, $0.z)) } ?? SIMD3<Float>(0, 1, 0)
        let e1 = simd_normalize(simd_cross(n, SIMD3(0, 0, 1))), e2 = simd_cross(n, e1)
        func heading(_ v: SIMD3<Float>) -> Float? {
            let x = simd_dot(v, e1), y = simd_dot(v, e2)
            return x * x + y * y > 0.12 * simd_length_squared(v) ? atan2f(y, x) : nil      // 身体横躺时没有朝向可言
        }
        if let h = heading(a[.ShoulderRight].position - a[.ShoulderLeft].position), let g = heading(b[.HipRight].position - b[.HipLeft].position) {
            var d = remainderf(h - g, 2 * .pi)
            // 背对背附近来回抖动时不要让腰左右来回甩
            if !fresh { if gap > 2, d < 0, d + 2 * .pi < 3.6 { d += 2 * .pi } else if gap < -2, d > 0, d - 2 * .pi > -3.6 { d -= 2 * .pi } }
            gap = d
        } else if fresh { gap = 0 }
        let x = abs(gap), free: Float = 0.61, more: Float = 0.30
        let goal = (x <= free ? x : free + more * (1 - expf(-(x - free) / more))) * (gap < 0 ? -1 : 1)
        twist = fresh ? goal : twist + clampf(goal - twist, -6 * dt, 6 * dt)
        let spin = simd_quatf(angle: twist - gap, axis: n)

        var r = b
        let pa = a[.SpineBase].position, pb = b[.SpineBase].position
        for k in KJoint.allCases where !AvatarMaker.lower.contains(k) {
            r[k] = a[k]
            r[k].position = pb + spin.act(a[k].position - pa) * size
        }
        r.handLeft = a.handLeft; r.handRight = a.handRight; r.handLeftConfidence = a.handLeftConfidence; r.handRightConfidence = a.handRightConfidence
        r.lean = a.lean; r.face = 0; r.confidence = min(a.confidence, b.confidence)
        // 站在两人中间，脚的高低不变。走动只跟出下半身的那位：他站着，这里也站着，脚不会在地上滑。
        // 偏离正中间以后，趁他两只脚都在动时慢慢挪回来；他站着时每秒最多挪 1.5 厘米，看不出来
        let feet = (b[.AnkleLeft].position, b[.AnkleRight].position)
        if dt == 0 {} else if let was = ankles, !fresh, now.1, live.1 { slow += (min(simd_length(feet.0 - was.0), simd_length(feet.1 - was.1)) / dt - slow) * (1 - expf(-dt / 0.1)) } else { slow = 0 }
        ankles = feet
        var middle = (pa - pb) * 0.5
        middle -= n * simd_dot(middle, n)
        let d = middle - offset, m = simd_length(d), step = (0.015 + 0.5 * max(0, slow - 0.1)) * dt
        offset = fresh || m <= step ? middle : offset + d * (step / m)
        offset -= n * simd_dot(offset, n)
        var s = place(r, offset, f, maps)

        // 没看到的那位重新出现时，姿势在 0.2 秒左右接上，不会突然跳
        let back = (now.0 && !live.0) || (now.1 && !live.1)
        live = now
        if fresh { carry = [SIMD3<Float>](repeating: .zero, count: KJoint.count) }
        else if back, let l = shown { for i in 0..<KJoint.count { carry[i] = s.joints[i].state != .notTracked && l.joints[i].state != .notTracked ? l.joints[i].position - s.joints[i].position : .zero } }
        if carry.contains(where: { simd_length_squared($0) > 1e-8 }) {
            for i in 0..<KJoint.count { carry[i] *= expf(-dt / 0.08); s.joints[i].position += carry[i] }
            s = place(s, .zero, f, maps)
        }
        shown = s
        return s
    }

    /// 测试用：当前腰部扭转（弧度）
    var currentTwist: Float { twist }
}

// MARK: 关节朝向

extension Body {
    /// 标准站姿（面向传感器、双臂平举）时每个关节的朝向
    private static let rest: [simd_quatf] = KJoint.allCases.map { k in
        let l = SIMD3<Float>(-1, 0, 0), u = SIMD3<Float>(0, 1, 0), f = SIMD3<Float>(0, 0, -1)
        let y: SIMD3<Float>, z: SIMD3<Float>
        switch k {
        case .SpineBase, .SpineMid, .SpineShoulder, .Neck, .Head: (y, z) = (u, f)
        case .ShoulderLeft, .ElbowLeft, .WristLeft, .HandLeft, .HandTipLeft, .HipLeft: (y, z) = (l, f)
        case .ShoulderRight, .ElbowRight, .WristRight, .HandRight, .HandTipRight, .HipRight: (y, z) = (-l, f)
        case .KneeLeft, .AnkleLeft, .KneeRight, .AnkleRight: (y, z) = (-u, f)
        case .FootLeft, .FootRight, .ThumbLeft, .ThumbRight: (y, z) = (f, u)
        }
        return simd_quatf(simd_float3x3(simd_cross(y, z), y, z))
    }
    private static let order: [KJoint] = [.Neck, .Head, .ShoulderLeft, .ElbowLeft, .WristLeft, .HandLeft, .HandTipLeft, .ThumbLeft, .ShoulderRight, .ElbowRight, .WristRight, .HandRight, .HandTipRight, .ThumbRight,
                                          .HipLeft, .KneeLeft, .AnkleLeft, .FootLeft, .HipRight, .KneeRight, .AnkleRight, .FootRight]

    /// 计算全部关节的朝向。约定同 SDK：骨骼（父关节 → 本关节）沿局部 Y 轴，Z 朝身体正面，X 朝人的左侧。
    /// 绕骨骼自身的转角从父骨骼传下来，再用肘、膝的弯曲方向和脚尖、拇指修正，所以手臂前伸、上举时不会突然翻转。
    mutating func orient() {
        func ok(_ k: KJoint) -> Bool { self[k].state != .notTracked }
        func bone(_ k: KJoint) -> SIMD3<Float>? {
            guard let p = k.parent, ok(k), ok(p) else { return nil }
            let v = self[k].position - self[p].position, m = simd_length(v)
            return m > 1e-3 ? v / m : nil
        }
        func frame(_ up: SIMD3<Float>?, _ a: KJoint, _ b: KJoint) -> simd_quatf? {
            guard let y = up, ok(a), ok(b) else { return nil }
            var x = self[a].position - self[b].position; x -= y * simd_dot(x, y)
            guard simd_length(x) > 0.02 else { return nil }
            x = simd_normalize(x)
            return simd_quatf(simd_float3x3(x, y, simd_cross(x, y)))
        }
        func align(_ q: simd_quatf, _ d: SIMD3<Float>) -> simd_quatf {
            let y = q.act(SIMD3(0, 1, 0))
            return simd_dot(y, d) < -0.9999 ? simd_quatf(angle: .pi, axis: q.act(SIMD3(1, 0, 0))) * q : simd_quatf(from: y, to: d) * q
        }
        func roll(_ q: simd_quatf, toward v: SIMD3<Float>?, _ from: Float, _ to: Float, _ sign: Float = 1) -> simd_quatf {
            guard let v else { return q }
            let y = q.act(SIMD3(0, 1, 0)), z = q.act(SIMD3(0, 0, 1)), t = (v - y * simd_dot(v, y)) * sign, m = simd_length(t), w = smooth01(from, to, m)
            guard w > 0 else { return q }
            return simd_quatf(angle: atan2f(simd_dot(simd_cross(z, t), y), simd_dot(z, t)) * w, axis: y) * q
        }
        for i in 0..<KJoint.count { joints[i].orientation = simd_quatf(ix: 0, iy: 0, iz: 0, r: 0) }
        let low = bone(.SpineMid), high = bone(.SpineShoulder) ?? low
        guard let chest = frame(high, .ShoulderLeft, .ShoulderRight) ?? frame(low, .HipLeft, .HipRight) else { return }
        let pelvis = frame(low, .HipLeft, .HipRight) ?? chest
        self[.SpineBase].orientation = pelvis
        self[.SpineMid].orientation = align(simd_slerp(pelvis, chest, 0.5), low ?? chest.act(SIMD3(0, 1, 0)))
        self[.SpineShoulder].orientation = chest
        for k in Body.order {
            guard let p = k.parent, let d = bone(k), self[p].orientation.length > 0.5 else { continue }
            var q = align(self[p].orientation * Body.rest[p.rawValue].inverse * Body.rest[k.rawValue], d)
            switch k {
            case .ElbowLeft: q = roll(q, toward: bone(.WristLeft), 0.25, 0.7)
            case .ElbowRight: q = roll(q, toward: bone(.WristRight), 0.25, 0.7)
            case .HandLeft where self[.ThumbLeft].state == .tracked: q = roll(q, toward: bone(.ThumbLeft), 0.2, 0.6)
            case .HandRight where self[.ThumbRight].state == .tracked: q = roll(q, toward: bone(.ThumbRight), 0.2, 0.6)
            case .KneeLeft: q = roll(roll(q, toward: bone(.FootLeft), 0.3, 0.8), toward: bone(.AnkleLeft), 0.25, 0.7, -1)
            case .KneeRight: q = roll(roll(q, toward: bone(.FootRight), 0.3, 0.8), toward: bone(.AnkleRight), 0.25, 0.7, -1)
            case .AnkleLeft: q = roll(q, toward: bone(.FootLeft), 0.3, 0.8)
            case .AnkleRight: q = roll(q, toward: bone(.FootRight), 0.3, 0.8)
            default: break
            }
            self[k].orientation = q.normalized
        }
    }
}
