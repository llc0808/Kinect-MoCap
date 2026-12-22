@testable import Core
import Foundation
import simd
// sides_main：一号是不是画面左边那位。real <录制> <帧数> | late（两个人先后出现）
@main struct M { static func main() throws { setvbuf(stdout, nil, _IONBF, 0)
  let a = CommandLine.arguments, t = BodyTracker(); var last = "", n = 0
  func show(_ o: TrackedFrame, _ i: Int, _ time: Double) {
    let x = (0..<2).map { o.slot($0).map { String(format: "%@号人 x=%+.2f", "\($0.trackingId)", $0[.SpineBase].position.x) } ?? "-" }
    let k = "\(o.slot(0)?.trackingId ?? 0) \(o.slot(1)?.trackingId ?? 0) \(t.settled)"
    if k != last || i == n - 1 { print(String(format: "帧%d %.2f 秒", i, time), "一号", x[0], "| 二号", x[1], t.settled ? "已固定" : "未固定"); last = k } }
  if a[1] == "real" { let p = try PlaybackSource(URL(fileURLWithPath: a[2])), m = CalibrationMaps(p.calibration!); n = Int(a[3])!
    for i in 0..<n { autoreleasepool { if let f = p.frame(i) { show(t.process(f, maps: m), i, f.hostTime) } } } }
  else { let r = SynthRenderer(); n = 300
    for i in 0..<n { let f = r.render(Float(i) / 30, crossing: a.count > 2, people: i < 45 ? 1 : 2); f.hostTime = Double(i) / 30; show(t.process(f, maps: r.maps), i, f.hostTime) } }
} }
