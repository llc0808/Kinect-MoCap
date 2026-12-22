@testable import Core
import Foundation
import simd
// 按固定剧本把 Avatars 送进 Mac 版 OSCSender，收下每一步发出的包，连同输入一起写进文件给 C# 对照。
// oscseq_main <端口> <剧本.bin> <角度.bin>
struct RNG { var s: UInt64
  mutating func next() -> UInt64 { s ^= s << 13; s ^= s >> 7; s ^= s << 17; return s }
  mutating func f(_ a: Float, _ b: Float) -> Float { a + (b - a) * Float(next() % 1_000_000) / 1_000_000 }
  mutating func i(_ n: Int) -> Int { Int(next() % UInt64(n)) } }
var out = Data()
func put<T>(_ v: T) { withUnsafeBytes(of: v) { out.append(contentsOf: $0) } }
var rx: Int32 = -1
func drain() -> [[UInt8]] {
  var r: [[UInt8]] = [], buf = [UInt8](repeating: 0, count: 65536), miss = 0
  while miss < 3 { let n = recv(rx, &buf, buf.count, 0); if n > 0 { r.append(Array(buf[0..<n])); miss = 0 } else { miss += 1; usleep(700) } }
  return r }
func packets() { let p = drain(); put(Int32(p.count)); for x in p { put(Int32(x.count)); out.append(contentsOf: x) } }
var g = RNG(s: 0x9E3779B97F4A7C15)
func quat() -> simd_quatf {
  switch g.i(12) {
  case 0: return simd_quatf(ix: 0, iy: 0, iz: 0, r: 0)                                                            // 没有朝向
  case 1: return simd_quatf(angle: .pi / 2 * (g.i(2) == 0 ? 1 : -1), axis: [0, 1, 0]) * simd_quatf(angle: g.f(-3, 3), axis: [1, 0, 0])   // 正好 ±90°
  case 2: return simd_quatf(angle: g.f(-3, 3), axis: [0, 0, 1]) * simd_quatf(angle: 1.5706 * (g.i(2) == 0 ? 1 : -1), axis: [0, 1, 0])   // 差一点 90°
  case 3: return simd_quatf(ix: g.f(-1, 1), iy: g.f(-1, 1), iz: g.f(-1, 1), r: g.f(-1, 1))                        // 没有归一化
  default: return simd_quatf(ix: g.f(-1, 1), iy: g.f(-1, 1), iz: g.f(-1, 1), r: g.f(-1, 1)).normalized
  } }
func body(_ id: Int, _ t: Float, _ c: Float) -> Body {
  var b = Body(); b.trackingId = id; b.handLeft = KHand(rawValue: g.i(5))!; b.handRight = KHand(rawValue: g.i(5))!
  for k in 0..<25 {
    b.joints[k].position = SIMD3(c + 0.3 * sinf(t + Float(k)), 0.8 * cosf(Float(k)) + 0.05 * sinf(t * 2), 2.5 + 0.2 * sinf(t * 0.7 + Float(k)))
    b.joints[k].orientation = quat()
    let s = g.i(20); b.joints[k].state = s == 0 ? .notTracked : (s < 3 ? .inferred : .tracked)
  }
  if g.i(15) == 0 { b.joints[g.i(25)].position.x = .nan }
  if g.i(20) == 0 { b.joints[g.i(25)].position.y = .infinity }
  return b }
func putBody(_ b: Body?) {
  guard let b else { put(UInt8(0)); return }
  put(UInt8(1)); put(Int32(b.trackingId)); put(Int32(b.handLeft.rawValue)); put(Int32(b.handRight.rawValue))
  for j in b.joints { put(j.position.x); put(j.position.y); put(j.position.z); put(j.orientation.vector.x); put(j.orientation.vector.y); put(j.orientation.vector.z); put(j.orientation.vector.w); put(Int32(j.state.rawValue)) } }

@main struct M { static func main() { setvbuf(stdout, nil, _IONBF, 0)
  let a = CommandLine.arguments, port = Int(a[1])!
  rx = socket(AF_INET, SOCK_DGRAM, 0); var room: Int32 = 1 << 22; setsockopt(rx, SOL_SOCKET, SO_RCVBUF, &room, 4)
  var sa = sockaddr_in(); sa.sin_family = sa_family_t(AF_INET); sa.sin_port = in_port_t(UInt16(port).bigEndian); sa.sin_addr.s_addr = inet_addr("127.0.0.1")
  guard withUnsafePointer(to: &sa, { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(rx, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) } }) == 0 else { print("端口被占用"); return }
  _ = fcntl(rx, F_SETFL, O_NONBLOCK)
  let osc = OSCSender(); var cost: [Double] = []
  func aim(_ on: Bool) { put(UInt8(ascii: "A")); put(UInt8(on ? 1 : 0)); osc.aim(on ? .init(host: "127.0.0.1", port: port) : nil); usleep(300_000); packets() }
  func op(_ c: Character, _ f: () -> Void) { put(UInt8(ascii: c.unicodeScalars.first!)); f(); packets() }
  func wait(_ ms: Int32) { put(UInt8(ascii: "W")); put(ms); usleep(useconds_t(ms) * 1000) }
  func frame(_ i: Int, _ time: Double) {
    var v = Avatars(), t = Float(time)
    v.ratio = i < 50 ? .twoToThree : i < 90 ? .oneToTwo : i < 120 ? .oneToTwo : i < 170 ? .oneToOne : .twoToThree
    v.upper = v.ratio == .oneToTwo ? (i < 90 ? 0 : 1) : (i >= 250 ? 1 : 0); v.lower = v.ratio == .oneToTwo ? v.upper : 1 - v.upper
    v.floor = i < 10 || (140...150).contains(i) ? nil : SIMD4(g.f(-0.1, 0.1), g.f(0.9, 1), g.f(-0.2, 0.2), g.f(0.8, 1.2))
    v.shift = (0..<3).map { _ in SIMD2(g.f(-2, 2), g.f(-3, 0)) }
    let p0 = !(180...230).contains(i), p1 = !(20...29).contains(i) && !(v.ratio == .oneToTwo && v.upper == 0)
    v.own = [p0 && !(v.ratio == .oneToTwo && v.upper == 1) ? body(1 + i / 100, t, -0.8) : nil, p1 ? body(123456789, t, 0.8) : nil]
    v.shared = v.ratio == .oneToOne || (200...215).contains(i) ? nil : body(0, t, 0)
    put(UInt8(ascii: "F")); put(time); put(Int32(v.ratio.rawValue)); put(Int32(v.upper)); put(Int32(v.lower))
    put(UInt8(v.floor == nil ? 0 : 1)); let fl = v.floor ?? .zero; put(fl.x); put(fl.y); put(fl.z); put(fl.w)
    for s in v.shift { put(s.x); put(s.y) }
    putBody(v.own[0]); putBody(v.own[1]); putBody(v.shared)
    let c0 = hostNow(); osc.send(v, time: time); cost.append(hostNow() - c0)
    packets() }
  frame(0, 99)                                         // 还没设置接收方：什么都不发
  aim(true)
  op("H") { osc.hold() }                               // 还没有发过画面：暂停也不发
  op("R") { osc.rest() }
  var time = 100.0
  for i in 1..<300 {
    time = i == 230 ? 50 : i == 260 ? time : time + 1.0 / 30      // 时间倒退；同一时刻两次
    frame(i, time)
    if i == 60 { op("R") { osc.rest() }; wait(600); op("R") { osc.rest() }; op("R") { osc.rest() }; op("H") { osc.hold() }; op("H") { osc.hold() }; op("R") { osc.rest() }; wait(1100); op("R") { osc.rest() } }
    if i == 100 { aim(false); frame(1000, time); op("R") { osc.rest() }; op("H") { osc.hold() }; aim(true) }
    if i == 150 { op("L") { osc.lookUp(); usleep(200_000) } }
    if i == 290 { aim(true) }
  }
  aim(false)
  try! out.write(to: URL(fileURLWithPath: a[2]))
  cost.sort(); print(String(format: "Mac 版：每次 send 中位 %.1f 微秒，最慢 %.1f 微秒；已发 %d 包；问题 %@", cost[cost.count / 2] * 1e6, cost.last! * 1e6, osc.sent, osc.trouble ?? "无"))
  // 角度换算：随机四元数，带上一帧和不带
  var d = Data(); func dput<T>(_ v: T) { withUnsafeBytes(of: v) { d.append(contentsOf: $0) } }
  var last: SIMD3<Float>? = nil; let n = 300_000; dput(Int32(n))
  for k in 0..<n {
    let q = k % 7 == 0 ? quat() : simd_quatf(ix: g.f(-1, 1), iy: g.f(-1, 1), iz: g.f(-1, 1), r: g.f(-1, 1)).normalized
    let near: SIMD3<Float>? = k % 5 == 0 ? nil : (k % 3 == 0 ? SIMD3(g.f(-400, 400), g.f(-200, 200), g.f(-400, 400)) : last)
    let e = q.length > 0.5 ? OSCSender.degrees(q, near: near) : .zero; last = e
    let u = q.normalized, m = simd_float3x3(u)
    for v in [q.vector.x, q.vector.y, q.vector.z, q.vector.w] { dput(v) }; dput(UInt8(near == nil ? 0 : 1)); let l = near ?? .zero; dput(l.x); dput(l.y); dput(l.z)
    dput(e.x); dput(e.y); dput(e.z)
    for v in [u.vector.x, u.vector.y, u.vector.z, u.vector.w, m[0].x, m[0].y, m[0].z, m[1].x, m[1].y, m[1].z, m[2].z] { dput(v) }
  }
  try! d.write(to: URL(fileURLWithPath: a[3]))
  print("剧本 \(out.count) 字节，角度样本 \(n) 个")
} }
