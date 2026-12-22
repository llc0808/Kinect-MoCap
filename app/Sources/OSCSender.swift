import Foundation
import simd

/// 把三副骨架按 OSC（UDP）实时发出去。TouchDesigner 里放一个 OSC In CHOP、端口填一样的数字就能收到。
///
/// 通道名仿照 TouchDesigner 的 Kinect 节点：p1/head:tx。p1、p2 是两位舞者，p3 是共同 avatar。
/// 位置单位是米，坐标轴同 Kinect SDK；角度单位是度，旋转次序是 TouchDesigner 默认的 Rx Ry Rz。
final class OSCSender {
    static let names = ["hip_c", "spine", "neck", "head", "shoulder_l", "elbow_l", "wrist_l", "hand_l", "shoulder_r", "elbow_r", "wrist_r", "hand_r",
                        "hip_l", "knee_l", "ankle_l", "foot_l", "hip_r", "knee_r", "ankle_r", "foot_r", "shoulder_c", "handtip_l", "thumb_l", "handtip_r", "thumb_r"]
    static let parts = ["tx", "ty", "tz", "rx", "ry", "rz", "len", "tracked"]
    static let general = ["frame", "time", "ratio/dancers", "ratio/avatars", "p1/active", "p2/active", "p3/active", "p1/id", "p2/id", "p3/upper", "p3/lower",
                          "floor/x", "floor/y", "floor/z", "floor/w", "p1/stage:tx", "p1/stage:tz", "p2/stage:tx", "p2/stage:tz", "p3/stage:tx", "p3/stage:tz"]
    static let hands = ["hand_l:state", "hand_r:state"]

    /// 一组固定的通道。包的内容只有数值会变，其余事先排好；每个包不超过 1400 字节，走网线、无线都不用拆开。
    private struct Block {
        var packets: [[UInt8]] = [], at: [(Int, Int)] = []
        init(_ names: [String]) {
            for n in names {
                var m = Array("/\(n)".utf8) + [0]
                while m.count % 4 != 0 { m.append(0) }
                m += [0x2C, 0x66, 0, 0, 0, 0, 0, 0]                                        // ",f" 和 4 字节数值
                if packets.isEmpty || packets[packets.count - 1].count + 4 + m.count > 1400 {
                    packets.append(Array("#bundle".utf8) + [0, 0, 0, 0, 0, 0, 0, 0, 1])     // 时间标签 1 = 立即生效
                }
                let i = packets.count - 1
                packets[i] += [0, 0, UInt8(m.count >> 8), UInt8(m.count & 255)] + m
                at.append((i, packets[i].count - 4))
            }
        }
        mutating func set(_ i: Int, _ v: Float) {
            let (p, o) = at[i], b = (v.isFinite ? v : 0).bitPattern
            packets[p][o] = UInt8(b >> 24); packets[p][o + 1] = UInt8(b >> 16 & 255); packets[p][o + 2] = UInt8(b >> 8 & 255); packets[p][o + 3] = UInt8(b & 255)
        }
    }

    struct Target: Equatable { var host = "127.0.0.1", port = 7000 }

    private let lock = NSLock()
    private var fd: Int32 = -1, address = sockaddr_in()
    private var target: Target?, looking: Target?, problem: String?, sentCount = 0
    private var head = Block(OSCSender.general)
    private var bodies = (1...3).map { p in Block(OSCSender.names.flatMap { n in OSCSender.parts.map { "p\(p)/\(n):\($0)" } } + OSCSender.hands.map { "p\(p)/\($0)" }) }
    private var euler = [SIMD3<Float>?](repeating: nil, count: 75)
    private var seen = [-10.0, -10.0, -10.0], frame = 0, idle = 0.0, start: Double?, who = (Ratio.twoToThree, 0), quiet = 0.0

    /// 正在发往哪里；nil = 没有发送
    var current: Target? { lock.lock(); defer { lock.unlock() }; return target }
    /// 最近一次发送的问题；nil = 正常
    var trouble: String? { lock.lock(); defer { lock.unlock() }; return problem }
    /// 已发出的包数
    var sent: Int { lock.lock(); defer { lock.unlock() }; return sentCount }

    /// 设置接收方，nil = 停止发送。
    func aim(_ t: Target?) {
        lock.lock()
        if fd >= 0 { farewell(); close(fd); fd = -1 }
        target = t; problem = nil
        lock.unlock()
        lookUp()
    }

    /// 查接收方的地址。开始发送时查一次，之后每隔几秒再查：那台电脑可能还没开机，重新联网后地址也可能变。
    /// 查找主机名可能要几秒，所以放在后台，不耽误发送。
    func lookUp() {
        lock.lock(); let t = target, busy = t == looking; if t != nil { looking = t }; lock.unlock()
        guard let t, !busy else { return }
        DispatchQueue.global(qos: .userInitiated).async { [self] in
            var hints = addrinfo(), list: UnsafeMutablePointer<addrinfo>?
            hints.ai_family = AF_INET; hints.ai_socktype = SOCK_DGRAM
            let e = getaddrinfo(t.host, String(t.port), &hints, &list)
            defer { if let list { freeaddrinfo(list) } }
            lock.lock(); defer { lock.unlock() }
            if looking == t { looking = nil }
            guard target == t else { return }
            let found = e == 0 ? list?.pointee.ai_addr?.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee } : nil
            // 开着代理软件时，不存在的名字也会得到一个 198.18 开头的假地址
            guard let a = found, UInt32(bigEndian: a.sin_addr.s_addr) >> 17 != 0xC612 >> 1 else { if fd < 0 { problem = "找不到“\(t.host)”，请改填那台电脑的 IP 地址" }; return }      // 已经在发送就继续用原来的地址
            address = a
            guard fd < 0 else { return }
            let s = socket(AF_INET, SOCK_DGRAM, 0)
            guard s >= 0 else { problem = String(cString: strerror(errno)); return }
            var on: Int32 = 1, room: Int32 = 1 << 18
            setsockopt(s, SOL_SOCKET, SO_BROADCAST, &on, 4); setsockopt(s, SOL_SOCKET, SO_SNDBUF, &room, 4)
            _ = fcntl(s, F_SETFL, O_NONBLOCK)
            fd = s; problem = nil
        }
    }

    /// 没有新画面时（断线、正在连接）由界面定时调用：告诉接收端现在没有人，否则那边的 avatar 会一直僵在最后一个姿势。
    func rest() {
        lock.lock(); defer { lock.unlock() }
        guard fd >= 0, hostNow() - quiet > 1 else { return }
        quiet = hostNow(); farewell()
    }
    /// 暂停回放时由界面定时调用：姿势停住，同时让接收端知道这边还连着，不要当成断线。
    func hold() {
        lock.lock(); defer { lock.unlock() }
        guard fd >= 0, start != nil else { return }
        frame += 1; quiet = hostNow() - 0.5; head.set(0, Float(frame % 16_000_000))
        for b in bodies { post(b) }                      // 接收端可能是暂停以后才打开的
        post(head)
    }
    private func farewell() { for i in 4...10 { head.set(i, 0) }; post(head) }      // 三个 active 和后面的编号都归零

    /// 发一帧。在处理线程上调用，只花几十微秒。
    func send(_ a: Avatars, time: Double) {
        lock.lock(); defer { lock.unlock() }
        guard fd >= 0 else { return }
        frame += 1; quiet = hostNow() - 0.5              // 停止来画面半秒后才算没人
        if start == nil || time < start! { start = time; idle = 0; seen = [-10, -10, -10] }
        let now = (a.ratio, a.ratio == .oneToTwo ? a.upper : 0)
        if who != now { who = now; seen = [-10, -10, -10] }                      // 换了比例，或者 1:2 里换了舞者：不再控制的 avatar 立刻停
        let all = [a.own[0], a.own[1], a.shared].map { $0?.flat == true ? nil : $0 }, everything = abs(time - idle) > 1
        if everything { idle = time }
        for (i, b) in all.enumerated() {
            if let b { seen[i] = time; fill(i, b); post(bodies[i]) } else if everything { post(bodies[i]) }     // 没有人时每秒补发一次，接收端随时打开都能看到全部通道
        }
        func alive(_ i: Int) -> Float { all[i] != nil || time - seen[i] < 0.5 ? 1 : 0 }                        // 被挡住不到半秒：姿势停住，不闪没
        let three = alive(2) > 0
        for (i, v) in [Float(frame % 16_000_000), Float(time - start!), Float(a.ratio.dancers), Float(a.ratio.avatars), alive(0), alive(1), alive(2), Float(all[0]?.trackingId ?? 0), Float(all[1]?.trackingId ?? 0),
                       three ? Float(a.upper + 1) : 0, three ? Float(a.lower + 1) : 0].enumerated() { head.set(i, v) }
        let g = a.floor ?? .zero                         // 四个 0 = 还不知道地面在哪里
        for (i, v) in ([g.x, g.y, g.z, g.w] + a.shift.flatMap { [$0.x, $0.y] }).enumerated() { head.set(11 + i, v) }
        post(head)
    }

    private func fill(_ i: Int, _ b: Body) {
        let n = OSCSender.parts.count
        for k in KJoint.allCases {
            let j = b[k], o = k.rawValue * n
            bodies[i].set(o + 7, Float(j.state.rawValue) / 2)                       // 1 = 看得见，0.5 = 推断，0 = 没有
            guard j.state != .notTracked else { continue }                         // 没有数据时保留上一次的位置
            for c in 0..<3 { bodies[i].set(o + c, j.position[c]) }
            if j.orientation.length > 0.5 {
                let r = OSCSender.degrees(j.orientation, near: euler[i * 25 + k.rawValue])
                euler[i * 25 + k.rawValue] = r
                for c in 0..<3 { bodies[i].set(o + 3 + c, r[c]) }
            }
            bodies[i].set(o + 6, k.parent.map { b[$0].state == .notTracked ? 0 : simd_length(j.position - b[$0].position) } ?? 0)
        }
        bodies[i].set(25 * n, Float(b.handLeft.rawValue)); bodies[i].set(25 * n + 1, Float(b.handRight.rawValue))
    }

    private func post(_ b: Block) {
        for p in b.packets {
            let r = withUnsafePointer(to: &address) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { sendto(fd, p, p.count, 0, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) } }
            if r == p.count { problem = nil; sentCount += 1 } else if errno != ENOBUFS && errno != EAGAIN {
                problem = errno == EHOSTUNREACH || errno == EPERM ? "网络不通，或者没有允许访问本地网络（系统设置 → 隐私与安全性 → 本地网络）" : String(cString: strerror(errno))
            }
        }
    }

    /// 四元数 → 先绕 X、再绕 Y、再绕 Z 的角度。同一个姿势有多种写法，取离上一帧最近的，角度不会在 ±180° 之间乱跳。
    static func degrees(_ q: simd_quatf, near last: SIMD3<Float>?) -> SIMD3<Float> {
        let m = simd_float3x3(q.normalized), d = 180 / Float.pi
        let y = asinf(clampf(-m[0].z, -1, 1))
        // 正好抬到 ±90° 时 X、Z 分不开，沿用上一帧的 Z
        let a = abs(m[0].z) > 0.99999
            ? { () -> SIMD3<Float> in let z = (last?.z ?? 0) / d; return SIMD3(m[0].z < 0 ? atan2f(m[1].x, m[1].y) + z : atan2f(-m[1].x, m[1].y) - z, y, z) * d }()
            : SIMD3(atan2f(m[1].z, m[2].z), y, atan2f(m[0].y, m[0].x)) * d
        let b = SIMD3(a.x + 180, 180 - a.y, a.z + 180)
        guard let l = last else {
            let w = { (v: SIMD3<Float>) in SIMD3(remainderf(v.x, 360), remainderf(v.y, 360), remainderf(v.z, 360)) }, p = w(a), r = w(b)
            return abs(p.x) + abs(p.z) <= abs(r.x) + abs(r.z) ? p : r
        }
        let w = { (v: SIMD3<Float>) in l + SIMD3(remainderf(v.x - l.x, 360), remainderf(v.y - l.y, 360), remainderf(v.z - l.z, 360)) }, p = w(a), r = w(b)
        return simd_length_squared(p - l) <= simd_length_squared(r - l) ? p : r
    }
}
