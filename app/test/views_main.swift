@testable import Core
import Foundation
import CoreImage
import ImageIO
import UniformTypeIdentifiers
let ci = CIContext()
func save(_ pb: CVPixelBuffer, _ p: String) { let c = ci.createCGImage(CIImage(cvPixelBuffer: pb), from: CGRect(x: 0, y: 0, width: 1920, height: 1080))!; let d = CGImageDestinationCreateWithURL(URL(fileURLWithPath: p) as CFURL, UTType.png.identifier as CFString, 1, nil)!; CGImageDestinationAddImage(d, c, nil); CGImageDestinationFinalize(d) }
@main struct M { static func main() {
  let out = CommandLine.arguments[1], people = Int(CommandLine.arguments[2])!
  let r = SynthRenderer(), t = BodyTracker(), v = ViewRenderer(); var g: [Double] = [], tot: [Double] = []; var o = RenderOptions()
  for i in 0..<60 { let f = r.render(Float(i) / 30 * 1.5, people: people); f.hostTime = Double(i) / 30; let t0 = hostNow(); let k = t.process(f, maps: r.maps)
    o.mode = i < 45 ? .overview : ViewMode(rawValue: i - 44) ?? .cloud
    let p = v.render(k, maps: r.maps, options: o); if i < 45 { tot.append((hostNow() - t0) * 1000); g.append(v.gpuMs) }
    if i >= 44 && i <= 53 { save(p, out + "/v\(people)_\(o.mode.rawValue).png") } }
  g.sort(); tot.sort(); print(String(format: "overview: gpu median %.1f ms, total median %.1f p95 %.1f", g[22], tot[22], tot[42]))
} }
