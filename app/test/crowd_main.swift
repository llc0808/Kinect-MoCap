@testable import Core
import Foundation
import CoreImage
import ImageIO
import UniformTypeIdentifiers
import simd
let ci = CIContext()
func save(_ pb: CVPixelBuffer, _ p: String) { let c = ci.createCGImage(CIImage(cvPixelBuffer: pb), from: CGRect(x: 0, y: 0, width: 1920, height: 1080))!; let d = CGImageDestinationCreateWithURL(URL(fileURLWithPath: p) as CFURL, UTType.png.identifier as CFString, 1, nil)!; CGImageDestinationAddImage(d, c, nil); CGImageDestinationFinalize(d) }
@main struct M { static func main() {
  let people = Int(CommandLine.arguments[2])!, dbg = CommandLine.arguments.count > 3; do {
    let r = SynthRenderer(), t = BodyTracker(); var hist = [Int](repeating: 0, count: 8), ms: [Double] = [], swaps = 0, ref: [Int: Int] = [:], joints = 0, frames = 0, e: [Float] = [], ids = Set<Int>()
    for i in 0..<120 { let f = r.render(Float(i) / 30 * 1.4, people: people); f.hostTime = Double(i) / 30
      let o = t.process(f, maps: r.maps); hist[min(7, o.bodies.count)] += 1; ms.append(o.visionMs)
      for b in o.bodies { ids.insert(b.trackingId); frames += 1; joints += b.joints.filter { $0.state != .notTracked }.count
        let c = (0..<people).min { simd_length(f.truth!.colorJoints[$0][20] - b[.SpineShoulder].color) < simd_length(f.truth!.colorJoints[$1][20] - b[.SpineShoulder].color) }!
        e.append(simd_length(f.truth!.joints[c][20] - b[.SpineShoulder].position)); if dbg, ref[b.trackingId] == nil { print("new id", b.trackingId, "frame", i, "person", c, "x", b[.SpineShoulder].color.x, "inst", b.instance, "conf", b.joints.map { Int($0.confidence * 9) }) }; if let p = ref[b.trackingId], p != c { swaps += 1; if dbg { print("swap frame", i, "id", b.trackingId, p, "->", c, "x", b[.SpineShoulder].color.x) } }; ref[b.trackingId] = c }
      if i == 60 { save(f.colorPixels, CommandLine.arguments[1] + "/crowd\(people).png") } }
    ms.sort(); e.sort(); print("people", people, "bodies/frame histogram", hist, "swaps", swaps, "ids used", ids.count, "joints per body", Double(joints) / Double(max(1, frames)), String(format: "ms median %.1f p95 %.1f, chest err median %.1f cm", ms[60], ms[114], e[e.count / 2] * 100)) }
} }
