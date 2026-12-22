@testable import Core
import Foundation
import simd
/// 两只手腕挨在一起时，一只手只能算给最近的那只手腕；另一只手的状态各自过期；指尖跟着手腕平移
@main struct M { static func main() {
  let r = SynthRenderer(), t = BodyTracker(); var tests = 0, wrong = 0, cross = 0, time = 1000.0
  for i in 0..<240 { let f = r.render(Float(i) / 30 * 1.4, crossing: true); f.hostTime = Double(i) / 30 + 1; _ = t.process(f, maps: r.maps)
    let live = t.tracks.indices.filter { t.tracks[$0].lastSeen == f.hostTime }
    var ws: [(Int, Int, SIMD2<Float>, Float)] = []
    for k in live { let b = t.tracks[k].body, s = max(40, simd_length(b[.SpineBase].color - b[.SpineShoulder].color)); for h in 0..<2 { if let w = t.tracks[k].wrist(h) { ws.append((k, h, w, s)) } } }
    for a in ws { for b in ws where (a.0, a.1) != (b.0, b.1) && simd_distance(a.2, b.2) < 0.40 * a.3 && simd_distance(a.2, b.2) > 4 {
      time += 10; tests += 1; if a.0 != b.0 { cross += 1 }
      t.assignHands([.init(wrist: b.2 + SIMD2(1, 0), confidence: 1, state: .closed, tip: b.2 + SIMD2(30, 0), thumb: nil)], live, time)
      let got = live.flatMap { k in (0..<2).filter { t.tracks[k].handAt[$0] == time }.map { (k, $0) } }
      if got.count != 1 || got[0] != (b.0, b.1) { wrong += 1 }
    } } }
  print("挨着的手腕 \(tests) 组（两个人之间 \(cross) 组），分错 \(wrong)")
  // 左手一直看得到，右手只看到过一次：0.5 秒后右手应变回不确定，左手保持
  let live = [0], w0 = t.tracks[0].wrist(0)!, w1 = t.tracks[0].wrist(1)!; time += 100
  t.assignHands([.init(wrist: w0, confidence: 1, state: .open, tip: w0 + 20, thumb: w0 + 5), .init(wrist: w1, confidence: 1, state: .closed, tip: w1 + 20, thumb: nil)], live, time); print("一开始：左 \(t.tracks[0].hands[0]) 右 \(t.tracks[0].hands[1])")
  for k in 1...6 { t.assignHands([.init(wrist: w0, confidence: 1, state: .open, tip: w0 + 20, thumb: w0 + 5)], live, time + Double(k) * 0.1) }; print("0.6 秒后：左 \(t.tracks[0].hands[0]) 右 \(t.tracks[0].hands[1])，右指尖 \(t.tracks[0].tips[2] == nil ? "已清掉" : "还在")")
  var x = t.tracks[0]; let tip = x.tips[0]!, thumb = x.tips[1]!, now = x.handAt[0]
  x.body[.WristLeft].confidence = 1; x.body[.WristLeft].color = w0 + SIMD2(40, -25); t.carryTips(&x, now + 0.033); print("手腕移动 (40,-25)：指尖移动 \(x.tips[0]! - tip) 拇指 \(x.tips[1]! - thumb)")
  t.carryTips(&x, now + 0.12); print("0.12 秒没有新检测：指尖 \(x.tips[0] == nil ? "不再使用" : "还在用")")
} }
