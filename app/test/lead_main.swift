@testable import Core
import Foundation
import simd
/// 1:2 模式：谁在控制。挡住一瞬间不换人；离开 0.8 秒以上才换；回来就换回来；按 S 立刻换
@main struct M { static func main() { setvbuf(stdout, nil, _IONBF, 0)
  let r = SynthRenderer(), t = BodyTracker(), mk = AvatarMaker(); var o = RenderOptions(); o.ratio = .oneToTwo; o.upperIsFirst = true
  var frames: [TrackedFrame] = []
  for i in 0..<200 { let f = r.render(Float(i) / 30); f.hostTime = Double(i) / 30; frames.append(t.process(f, maps: r.maps)) }
  func run(_ title: String, hide: (Int) -> Set<Int>, first: (Int) -> Bool = { _ in true }) {
    mk.reset(); var line = "", old = "", none = 0
    for i in 20..<200 { let f = frames[i], keep = f.bodies; f.bodies.removeAll { hide(i).contains($0.slot) }; o.upperIsFirst = first(i)
      let a = mk.make(f, o, maps: r.maps); f.bodies = keep
      let s = "控制=\(a.upper + 1) 自己=\(a.own[0] != nil ? "1" : "-")\(a.own[1] != nil ? "2" : "-") 共同=\(a.shared != nil ? "有" : "无")"; if a.shared == nil { none += 1 }
      if s != old { line += "  帧\(i) \(s)\n"; old = s } }
    print(title, "共同 avatar 缺席 \(none) 帧\n" + line) }
  run("一号挡住 5 帧", hide: { (60..<65).contains($0) ? [0] : [] })
  run("一号离开 2 秒", hide: { (60..<120).contains($0) ? [0] : [] })
  run("两个人都离开 2 秒", hide: { (60..<120).contains($0) ? [0, 1] : [] })
  run("按 S 换舞者", hide: { _ in [] }, first: { $0 < 80 })
} }
