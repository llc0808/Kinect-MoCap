@testable import Core
import Foundation
import simd
/// 拇指离手腕多远、会不会突然跳：照片里的拇指偶尔会认到别处去，也常常隔几帧才看见一次。
/// thumb_main <起秒> <止秒> [crossing]  虚拟舞者，和真实位置比。crossing：两人来回交叉，其中一位不时离开；第 30 到 33 秒有两次左右认反又被纠正
/// thumb_main <录制文件夹> <起> <止>    真人录制，只看长度和跳动
@main struct M { static func main() {
  let a = CommandLine.arguments, crossing = a.last == "crossing", real = a.count > 3 && !crossing, t = BodyTracker(), mk = AvatarMaker(), r = SynthRenderer()
  let p = real ? try! PlaybackSource(URL(fileURLWithPath: a[1])) : nil, maps = real ? CalibrationMaps(p!.calibration!) : r.maps
  let from = real ? Int(a[2])! : Int(Double(a[1])! * 30), to = real ? min(p!.count, Int(a[3])!) : Int(Double(a[2])! * 30)
  var length: [Float] = [], jump: [Float] = [], fast = 0, wrong: [Float] = [], stick: [Float] = [], last: [Int: (v: SIMD3<Float>, frame: Int, time: Double, arm: SIMD3<Float>)] = [:], seen = 0
  var elbows: [Int: [SIMD3<Float>]] = [:], swaps = 0
  if from >= to { print("录制太短：这一项从第 \(from) 张彩色画面开始，这份录制只有 \(to) 张"); exit(1) }
  for i in from..<to { autoreleasepool {
    let f: SensorFrame; if let p { guard let g = p.frame(i) else { return }; f = g } else { f = crossing ? r.render(Float(i) / 30, crossing: true, people: i % 150 < 45 ? 1 : 2) : r.render(Float(i) / 30, dancing: true); f.hostTime = Double(i) / 30 }
    let k = t.process(f, maps: maps)
    for b in k.bodies {
      // 左右认反被纠正的那一帧，两条胳膊整个对调：和另一只手上一帧的拇指比
      let id = Int(b.trackingId), was = [last[id * 2], last[id * 2 + 1]], now = [b[.ElbowLeft].position, b[.ElbowRight].position]
      let swapped = elbows[id].map { simd_length(now[0] - $0[1]) + simd_length(now[1] - $0[0]) < 0.5 * (simd_length(now[0] - $0[0]) + simd_length(now[1] - $0[1])) } ?? false
      if swapped { swaps += 1 }; elbows[id] = now
      for (h, e, w, th) in [(0, KJoint.ElbowLeft, KJoint.WristLeft, KJoint.ThumbLeft), (1, .ElbowRight, .WristRight, .ThumbRight)] where b[th].state != .notTracked && b[w].state != .notTracked {
      let v = b[th].position - b[w].position, key = id * 2 + h; length.append(simd_length(v)); if b[th].state == .tracked { seen += 1 }
      // 小臂自己转动带来的位移不算跳：先把上一帧的拇指跟着小臂转过来，再比
      let arm = simd_normalize(b[w].position - b[e].position)
      if let q = was[swapped ? 1 - h : h], q.frame == i - 1 { let d = simd_length(v - simd_quatf(from: q.arm, to: arm).act(q.v)); jump.append(d); if Double(d) > 1.8 * max(1 / 30.0, f.hostTime - q.time) { fast += 1 } }; last[key] = (v, i, f.hostTime, arm)
      if let truth = f.truth { let c = truth.joints.indices.min { simd_length(truth.joints[$0][0] - b[.SpineBase].position) < simd_length(truth.joints[$1][0] - b[.SpineBase].position) }!
        wrong.append(simd_length(v - (truth.joints[c][th.rawValue] - truth.joints[c][w.rawValue]))) }
    } }
    let av = mk.make(k, RenderOptions(), maps: maps)
    if let s = av.shared { for (w, th) in [(KJoint.WristLeft, KJoint.ThumbLeft), (.WristRight, .ThumbRight)] where s[th].state != .notTracked { stick.append(simd_length(s[th].position - s[w].position)) } }
  } }
  func q(_ x: [Float]) -> String { let s = x.sorted(), n = s.count; return n == 0 ? "-" : String(format: "%.1f / %.1f / %.1f / %.1f", s[n / 2] * 100, s[n * 9 / 10] * 100, s[n * 99 / 100] * 100, s[n - 1] * 100) }
  print("拇指 \(length.count) 个，这一帧直接看到 \(seen) 个，左右对调 \(swaps) 次。厘米：中位数 / 90% / 99% / 最大")
  print("  离手腕      ", q(length)); print("  一帧里跳动  ", q(jump), "  快过每秒 1.8 米 \(fast) 次"); print("  共同 avatar ", q(stick)); if !wrong.isEmpty { print("  离真实位置  ", q(wrong)) }
  let ok = (length.max() ?? 0) < 0.25 && (stick.max() ?? 0) < 0.25 && Double(fast) < 0.005 * Double(jump.count)
  print(ok ? "通过" : "不通过"); exit(ok ? 0 : 1)
} }
