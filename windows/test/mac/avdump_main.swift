@testable import Core
import Foundation
import simd
// 把骨架追踪的结果（AvatarMaker 之前）和 Mac 版 AvatarMaker 做出的 Avatars 写进文件，给 C# 的 AvatarTest 对照。
//   avdump_main scan <录制>                 每 50 帧的人数和动作量，用来挑一段动得多的
//   avdump_main dump <录制|demo> <输出> <起> <止>
var out = Data()
func put<T>(_ v: T) { withUnsafeBytes(of: v) { out.append(contentsOf: $0) } }
func putBody(_ b: Body?) {
  guard let b else { put(UInt8(0)); return }
  put(UInt8(1)); put(Int32(b.trackingId)); put(Int32(b.slot)); put(Int32(b.index)); put(UInt8(b.flat ? 1 : 0))
  for j in b.joints {
    for v in [j.position.x, j.position.y, j.position.z, j.color.x, j.color.y, j.depth.x, j.depth.y, j.orientation.vector.x, j.orientation.vector.y, j.orientation.vector.z, j.orientation.vector.w, j.confidence] { put(v) }
    put(Int32(j.state.rawValue)) }
  put(Int32(b.handLeft.rawValue)); put(Int32(b.handRight.rawValue)); put(b.handLeftConfidence); put(b.handRightConfidence); put(b.lean.x); put(b.lean.y); put(Int32(b.clippedEdges)); put(b.confidence) }
func putFloor(_ f: SIMD4<Float>?) { put(UInt8(f == nil ? 0 : 1)); let g = f ?? .zero; put(g.x); put(g.y); put(g.z); put(g.w) }
func putCal(_ c: Calibration) {
  put(UInt8(ascii: "C"))
  for v in [c.ir.fx, c.ir.fy, c.ir.cx, c.ir.cy, c.ir.k1, c.ir.k2, c.ir.k3, c.ir.p1, c.ir.p2, c.color.fx, c.color.fy, c.color.cx, c.color.cy, c.color.shift_d, c.color.shift_m] { put(v) }
  for v in c.color.mx + c.color.my { put(v) } }

@main struct M { static func main() throws { setvbuf(stdout, nil, _IONBF, 0)
  let a = CommandLine.arguments
  if a[1] == "scan" {
    let play = try PlaybackSource(URL(fileURLWithPath: a[2])), maps = CalibrationMaps(play.calibration!), t = BodyTracker()
    var last: [Int: Body] = [:], move: Float = 0, people = 0, flat = 0
    for i in 0..<play.count { autoreleasepool {
      guard let f = play.frame(i) else { return }; let k = t.process(f, maps: maps)
      for s in 0..<2 { if let b = k.slot(s) { people += 1; if b.flat { flat += 1 }; if let l = last[s] { for j in 0..<20 { move += simd_length(b.joints[j].position - l.joints[j].position) } }; last[s] = b } else { last[s] = nil } }
      if i % 50 == 49 { print(String(format: "帧 %4d–%4d 时间 %.1f s：两个槽平均 %.2f 人，动作量 %.1f m，无三维 %d", i - 49, i, f.hostTime, Float(people) / 50, move, flat)); move = 0; people = 0; flat = 0 }
    } }
    return
  }
  let from = Int(a[4])!, to = Int(a[5])!, t = BodyTracker()
  var frames: [TrackedFrame] = []
  if a[2] == "demo" {
    let r = SynthRenderer(); putCal(r.maps.cal)
    for i in 0..<to { let f = r.render(Float(i) / 30 * 1.6, dancing: i % 200 > 100); f.hostTime = 1000 + Double(i) / 30; let k = t.process(f, maps: r.maps); if i >= from { frames.append(k) } }
  } else {
    let play = try PlaybackSource(URL(fileURLWithPath: a[2])), maps = CalibrationMaps(play.calibration!); putCal(play.calibration!)
    for i in 0..<to { autoreleasepool { if let f = play.frame(i) { let k = t.process(f, maps: maps); if i >= from { frames.append(k) } } } }
  }
  let maps = a[2] == "demo" ? CalibrationMaps.standard : CalibrationMaps(try PlaybackSource(URL(fileURLWithPath: a[2])).calibration!)
  let t0 = frames[0].sensor.hostTime, span = frames.last!.sensor.hostTime - t0, n = frames.count
  print("共 \(n) 帧，\(String(format: "%.1f", span)) 秒")
  var makes = 0, shared = 0
  // 每种比例一遍，再来一遍比例来回切换；中途换上身由谁控制、一位舞者离开 0.4 秒和 1.5 秒、同一帧做两次（dt = 0）
  for (name, plan) in [("2:3", 0), ("1:2", 1), ("1:1", 2), ("切换", 3), ("先后离开", 4)] {
    put(UInt8(ascii: "S")); let mk = AvatarMaker(); var o = RenderOptions()
    for (k, src) in frames.enumerated() {
      let time = src.sensor.hostTime - t0
      o.ratio = plan == 0 || plan == 4 ? .twoToThree : plan == 1 ? .oneToTwo : plan == 2 ? .oneToOne : [.twoToThree, .oneToTwo, .oneToOne, .twoToThree, .oneToTwo][k * 5 / n]
      o.upperIsFirst = plan == 4 || !(k >= n / 3 && k < n * 2 / 3)
      let tf = TrackedFrame(src.sensor); tf.floor = src.floor
      // 先后离开：上身那位离开 1.5 秒，他回来之前 0.5 秒下身那位也离开 0.6 秒
      let gone0 = plan == 4 ? time >= span * 0.3 && time < span * 0.3 + 1.5 : time >= span * 0.55 && time < span * 0.55 + 1.5
      let gone1 = plan == 4 ? time >= span * 0.3 + 1.0 && time < span * 0.3 + 1.6 : (time >= span * 0.2 && time < span * 0.2 + 0.4) || (time >= span * 0.8 && time < span * 0.8 + 0.4)
      tf.bodies = src.bodies.filter { !($0.slot == 0 && gone0) && !($0.slot == 1 && gone1) }
      for again in 0..<(k == n / 2 + 7 || k == n / 4 ? 2 : 1) {
        let v = mk.make(tf, o, maps: maps); makes += 1; if v.shared != nil { shared += 1 }
        put(UInt8(ascii: "M")); put(Int32(o.ratio.rawValue)); put(UInt8(o.upperIsFirst ? 1 : 0)); put(tf.sensor.hostTime); putFloor(tf.floor)
        put(Int32(tf.bodies.count)); for b in tf.bodies { putBody(b) }
        put(Int32(v.ratio.rawValue)); put(Int32(v.upper)); put(Int32(v.lower)); putFloor(v.floor); for s in v.shift { put(s.x); put(s.y) }
        putBody(v.own[0]); putBody(v.own[1]); putBody(v.shared); put(mk.currentTwist)
        _ = again
      }
    }
    print(name, "完成")
  }
  try out.write(to: URL(fileURLWithPath: a[3]))
  print("make \(makes) 次，有共同 avatar \(shared) 次，\(out.count / 1_000_000) MB")
} }
