@testable import Core
import Foundation
import CoreImage
import simd
@main struct M { static func main() { setvbuf(stdout, nil, _IONBF, 0)
  let dir = CommandLine.arguments[1], people = Int(CommandLine.arguments[2])!, r = SynthRenderer(), t = BodyTracker(), v = ViewRenderer(), mk = AvatarMaker(), ci = CIContext()
  var i = 0
  for ratio in Ratio.allCases { var o = RenderOptions(); o.ratio = ratio; var keep: (TrackedFrame, Avatars)?
    for _ in 0..<24 { let f = r.render(Float(i) / 30 * 1.5, people: people); f.hostTime = Double(i) / 30; i += 1; let k = t.process(f, maps: r.maps), a = mk.make(k, o, maps: r.maps); o.mode = .overview; _ = v.render(k, avatars: a, maps: r.maps, options: o); keep = (k, a) }
    guard let (k, a) = keep else { continue }
    print("模式", ratio.title, "舞者数", people, "→ 自己的", a.own.map { $0 != nil }, "共同", a.shared != nil, "控制者", a.upper, a.lower)
    for m in [ViewMode.room, .stage, .cloud] { o.mode = m; let p = v.render(k, avatars: a, maps: r.maps, options: o)
      try! ci.writePNGRepresentation(of: CIImage(cvPixelBuffer: p).transformed(by: .init(scaleX: 0.3333, y: 0.3333)), to: URL(fileURLWithPath: "\(dir)/r\(people)_\(ratio.rawValue)_\(m.rawValue).png"), format: .RGBA8, colorSpace: CGColorSpace(name: CGColorSpace.sRGB)!) } }
} }
