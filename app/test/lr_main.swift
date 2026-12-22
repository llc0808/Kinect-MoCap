@testable import Core
import Foundation
import simd
// 从录制的某一帧开始，逐帧列出检测（视线）和求解结果的左右次序。lr_main <文件夹> <起> <止>
@main struct M { static func main() { setvbuf(stdout, nil, _IONBF, 0)
  let a = CommandLine.arguments, p = try! PlaybackSource(URL(fileURLWithPath: a[1])), t = BodyTracker(), maps = CalibrationMaps(p.calibration!)
  let pairs: [(String, Int, Int)] = [("肩", 4, 8), ("肘", 5, 9), ("腕", 6, 10), ("胯", 12, 16), ("膝", 13, 17), ("踝", 14, 18)]
  t.onFit = { f, tracks, rays, _ in for (k, r) in zip(tracks, rays) { var s = "帧\(f.sensor.index) id\(k.id) 脸\(k.body.face) 检测 "
      for (n, l, h) in pairs { let x = r[l], y = r[h]; s += x.sigma > 0 && y.sigma > 0 ? "\(n)\(y.dir.0 / y.dir.2 > x.dir.0 / x.dir.2 ? "+" : "-")" : "\(n)." }; print(s) } }
  for i in Int(a[2])!..<Int(a[3])! { let f = p.frame(i)!, o = t.process(f, maps: maps)
    for b in o.bodies { var s = "      → id\(b.trackingId) 求解 "; for (n, l, h) in pairs { s += "\(n)\(b.joints[h].position.x > b.joints[l].position.x ? "+" : "-")" }; print(s) } } } }
