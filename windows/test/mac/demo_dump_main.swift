import Foundation
import CoreImage
import ImageIO
import UniformTypeIdentifiers
@testable import Core
// 给 Windows 版演示来源做对照：60 秒的关节、几帧深度/红外、一张彩色
@main struct M { static func main() {
  let out = CommandLine.arguments[1], r = SynthRenderer()
  var js = [Float]()
  for n in 0..<1800 { for p in 0..<2 { for v in r.pose(p, Float(n) / 30) { js += [v.x, v.y, v.z] } } }
  js.withUnsafeBufferPointer { try! Data(buffer: $0).write(to: URL(fileURLWithPath: out + "/joints.f32")) }
  let ci = CIContext()
  for n in [0, 95, 300, 517, 900, 1333, 1799] {
    let t0 = hostNow(); let f = r.render(Float(n) / 30); let dt = hostNow() - t0
    f.depth!.withUnsafeBufferPointer { try! Data(buffer: $0).write(to: URL(fileURLWithPath: out + "/depth_\(n).u16")) }
    f.ir!.withUnsafeBufferPointer { try! Data(buffer: $0).write(to: URL(fileURLWithPath: out + "/ir_\(n).u16")) }
    if n == 0 || n == 517 {
      let img = ci.createCGImage(CIImage(cvPixelBuffer: f.colorPixels), from: CGRect(x: 0, y: 0, width: 1920, height: 1080))!
      let d = CGImageDestinationCreateWithURL(URL(fileURLWithPath: "\(out)/swift_color_\(n).png") as CFURL, UTType.png.identifier as CFString, 1, nil)!; CGImageDestinationAddImage(d, img, nil); CGImageDestinationFinalize(d)
    }
    print("frame", n, "render ms", dt * 1000)
  }
} }
