@testable import Core
import Foundation
import CoreImage
// 舞蹈动作一览：每个动作一张小图
@main struct M { static func main() { let r = SynthRenderer(), ci = CIContext(), dir = CommandLine.arguments[1]
  for i in 0..<18 { let f = r.render(Float(i) * 0.85 + 0.02, dancing: true)
    try! ci.writePNGRepresentation(of: CIImage(cvPixelBuffer: f.colorPixels).transformed(by: .init(scaleX: 0.1667, y: 0.1667)), to: URL(fileURLWithPath: dir + String(format: "/d%02d.png", i)), format: .RGBA8, colorSpace: CGColorSpace(name: CGColorSpace.sRGB)!) } } }
