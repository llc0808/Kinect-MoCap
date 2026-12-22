@testable import Core
import Foundation
import simd
// 用标准答案骨架测共同 avatar：上半身舞者原地转圈，看腰会不会拧过头、动作是否连续、朝向是否平滑
func body(_ p: [SIMD3<Float>], _ slot: Int) -> Body { var b = Body(); b.slot = slot; b.trackingId = slot + 1; for i in 0..<25 { b.joints[i].position = p[i]; b.joints[i].state = .tracked }; b.orient(); return b }
func angle(_ a: simd_quatf, _ b: simd_quatf) -> Float { let q = a * b.inverse; return 2 * acosf(min(1, abs(q.real))) * 180 / .pi }
struct Stat { var move: Float = 0, turn: [Float] = [], worst: Float = 0, who = ""
  mutating func add(_ now: Body, _ before: Body?, _ i: Int) { guard let b = before else { return }
    for k in KJoint.allCases { move = max(move, simd_length(now[k].position - b[k].position)); let g = angle(now[k].orientation, b[k].orientation); turn.append(g); if g > worst { worst = g; who = "\(k.name) 第\(i)帧" } } }
  func text() -> String { let t = turn.sorted(); return String(format: "一帧位移最大 %.1f cm，朝向变化 p99 %.1f° 最大 %.1f°（%@）", move * 100, t[t.count * 99 / 100], worst, who) } }
@main struct M { static func main() { setvbuf(stdout, nil, _IONBF, 0)
  let r = SynthRenderer(), mk = AvatarMaker(), blank = makeBGRA(64, 36); var o = RenderOptions(); o.ratio = .twoToThree
  for (name, kind) in [("不转", 0), ("上身舞者 6 秒转两圈", 1), ("上身舞者来回转到背面", 2)] {
    mk.reset(); var ps: Body?, pa: Body?, shared = Stat(), dancer = Stat(), twist: Float = 0, axis: Float = 0, euler: Float = 0, legs: Float = 0, le = [SIMD3<Float>?](repeating: nil, count: 25), n = 0
    for i in 0..<180 { let time = Double(i) / 30, w = Float(time) * 1.6, a0 = r.pose(0, w), c = a0[0]
      let th: Float = kind == 0 ? 0 : (kind == 1 ? 4 * .pi * Float(time) / 6 : 3.4 * (0.5 - 0.5 * cosf(Float(time) * 2.1))), q = simd_quatf(angle: th, axis: [0, 1, 0])
      let A = body(a0.map { c + q.act($0 - c) }, 0), B = body(r.pose(1, w), 1), f = SensorFrame(color: blank); f.hostTime = time
      var tf = r.blank(f); tf.bodies = [A, B]; tf.floor = [0, 1, 0, 1]
      guard let s = mk.make(tf, o, maps: r.maps).shared else { continue }
      n += 1; twist = max(twist, abs(mk.currentTwist))
      for k in KJoint.allCases { guard let p = k.parent else { continue }
        let d = simd_normalize(s[k].position - s[p].position); axis = max(axis, simd_length(s[k].orientation.act([0, 1, 0]) - d))
        let e = OSCSender.degrees(s[k].orientation, near: le[k.rawValue]); if let l = le[k.rawValue] { euler = max(euler, abs(e - l).max()) }; le[k.rawValue] = e }
      for k in [KJoint.KneeLeft, .AnkleLeft, .FootRight] { let u = s[k].position - s[.SpineBase].position, v = B[k].position - B[.SpineBase].position; legs = max(legs, simd_length(u - v)) }
      shared.add(s, ps, i); dancer.add(A, pa, i); ps = s; pa = A }
    print("\(name)：\(n) 帧。" + String(format: "腰最多扭 %.0f°，腿与控制者相差 %.4f m，骨骼轴误差 %.4f，角度每帧最多变 %.0f°", twist * 180 / .pi, legs, axis, euler)); print("   共同 avatar：" + shared.text()); print("   舞者本人：  " + dancer.text()) }
} }
extension SynthRenderer { func blank(_ f: SensorFrame) -> TrackedFrame { let t = BodyTracker(); return t.process(f, maps: nil) } }
