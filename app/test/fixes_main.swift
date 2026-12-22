@testable import Core
import Foundation
import simd
/// 这一轮审查里修好的几处：连着换来源、缺深度时的地面、暂停很久再继续、暂停时重画
final class Slow: FrameSource {
  let title: String; var calibration: Calibration? = nil; var onFrame: ((SensorFrame) -> Void)?; var onStatus: ((SourceStatus) -> Void)?; var sink: RawSink?
  @Locked var log = ""; init(_ t: String) { title = t }
  func start() { log += "开始 " }
  func stop() { usleep(300_000); log += "停止 " }
}
@main struct M { static func main() { setvbuf(stdout, nil, _IONBF, 0)
  let p = Pipeline(), a = Slow("甲"), b = Slow("乙"), c = Slow("丙")
  p.use(a); usleep(50_000); p.use(b); p.use(c); usleep(1_200_000); print("连着换来源：甲", a.log, "| 乙", b.log.isEmpty ? "没启动" : b.log, "| 丙", c.log)
  let d = Slow("丁"); p.use(d); p.shutdown(); usleep(500_000); print("换来源时退出：丙", c.log, "| 丁", d.log.isEmpty ? "没启动" : d.log)
  let r = SynthRenderer(), t = BodyTracker(), mk = AvatarMaker(); var o = RenderOptions(); o.ratio = .twoToThree
  var last: TrackedFrame!, missing = 0, av = Avatars(), time = 0.0
  for i in 0..<120 { let f = r.render(Float(i) / 30); time = Double(i) / 30; f.hostTime = time; if i > 60 && i % 10 == 0 { f.depth = nil }; last = t.process(f, maps: r.maps); if i > 60 && last.floor == nil { missing += 1 }; av = mk.make(last, o, maps: r.maps) }
  print("缺深度的画面里丢了地面的帧数", missing)
  let s0 = av.shift, h0 = av.shared!
  for _ in 0..<300 { av = mk.make(last, o, maps: r.maps) }
  print(String(format: "暂停时重画 300 次，共同 avatar 移动 %.4f 毫米", KJoint.allCases.map { simd_distance(h0[$0].position, av.shared![$0].position) }.max()! * 1000))
  last.sensor.hostTime += 5; av = mk.make(last, o, maps: r.maps)
  let mv = (0..<3).map { simd_distance(s0[$0], av.shift[$0]) }
  print("暂停 5 秒再继续，三个人在台上移动了几米", mv)
} }
