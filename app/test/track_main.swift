@testable import Core
import Foundation
import simd
@main struct M { static func main() {
  let crossing = CommandLine.arguments.last == "crossing"; do {
    let r = SynthRenderer(), t = BodyTracker(); var e2: [Float] = [], e3: [Float] = [], ms: [Double] = [], swaps = 0, both = 0, n = 0, perJ = [[Float]](repeating: [], count: 25); var ref: [Int: Int] = [:]
    for i in 0..<240 { let f = r.render(Float(i) / 30 * (crossing ? 1.4 : 1.6), crossing: crossing); f.hostTime = Double(i) / 30
      let o = t.process(f, maps: r.maps); ms.append(o.visionMs); n += 1; if o.slot(0) != nil && o.slot(1) != nil { both += 1 }
      for b in o.bodies where b.slot >= 0 {
        let c = (0..<2).min { simd_length(f.truth!.colorJoints[$0][0] - b[.SpineBase].color) < simd_length(f.truth!.colorJoints[$1][0] - b[.SpineBase].color) }!
        // 身份只在两人分开时判定
        if !t.settled { ref = [:] } else if abs(f.truth!.colorJoints[0][0].x - f.truth!.colorJoints[1][0].x) > 260 { if let p = ref[b.slot] { if p != c { swaps += 1; ref[b.slot] = c } } else { ref[b.slot] = c } }
        if !crossing && i > 10 { for k in 0..<25 where b.joints[k].state != .notTracked { e2.append(simd_length(b.joints[k].color - f.truth!.colorJoints[c][k])); let d = simd_length(b.joints[k].position - f.truth!.joints[c][k]); e3.append(d); perJ[k].append(d) } } } }
    e2.sort(); e3.sort(); ms.sort()
    print(crossing ? "crossing" : "normal", "frames", n, "both slots", both, "identity swaps", swaps, "ms median", String(format: "%.1f p95 %.1f", ms[n/2], ms[n*95/100]), "floor", t.tracks.count)
    if !e2.isEmpty { print(String(format: "2D err median %.1f px  3D err median %.1f cm p90 %.1f cm", e2[e2.count/2], e3[e3.count/2]*100, e3[e3.count*9/10]*100))
      print(KJoint.allCases.map { k in let v = perJ[k.rawValue].sorted(); return v.isEmpty ? "\(k.name):-" : String(format: "%@:%.0f", k.name, v[v.count/2]*100) }.joined(separator: " ")) }
  } } }
