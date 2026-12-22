@testable import Core
import Foundation
import simd
@main struct M { static func main() { setvbuf(stdout, nil, _IONBF, 0)
  let r = SynthRenderer(), t = BodyTracker(), a = CommandLine.arguments, from = Int(a[1])!, to = Int(a[2])!
  r.looks[0].arm = 1.07; r.looks[0].leg = 0.94; r.looks[0].torso = 1.05; r.looks[0].girth = 1.18; r.looks[1].arm = 0.93; r.looks[1].leg = 1.07; r.looks[1].torso = 0.95; r.looks[1].hip = 0.108
  for i in from..<to { let time = Double(i) / 30, f = r.render(Float(time) * 1.6, crossing: true); f.hostTime = time; let T = f.truth!
    let o = t.process(f, maps: r.maps)
    let tr = (0..<2).map { String(format: "真%d x%.0f z%.2f", $0, T.colorJoints[$0][20].x, T.joints[$0][20].z) }.joined(separator: " ")
    let bs = o.bodies.map { b in String(format: "[id%d 槽%d 块%d x%.0f z%.2f 检测%d]", b.trackingId, b.slot, b.instance, b[.SpineShoulder].color.x, b[.SpineShoulder].position.z, b.joints.filter { $0.confidence > 0.12 }.count) }.joined(separator: " ")
    print("帧", i, tr, "|", bs) }
} }
