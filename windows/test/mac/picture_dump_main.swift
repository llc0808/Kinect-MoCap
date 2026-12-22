@testable import Core
import Foundation
import CoreVideo
import simd
// picture_dump_main <录制文件夹> <输出文件夹> 帧,帧,…   另加一帧虚拟场景（名字 demo）
// 每个样本写 <名>.frame（TrackedFrame + 三种比例的 Avatars + 标定）和 <名>_<画面>.bgra（ViewRenderer 画的 1920x1080 BGRA）
@main struct M {
  static func main() throws {
    let a = CommandLine.arguments, out = a[2], want = a[3].split(separator: ",").map { Int($0)! }
    let play = try PlaybackSource(URL(fileURLWithPath: a[1])), rmaps = CalibrationMaps(play.calibration!)
    var samples: [(String, [SensorFrame], CalibrationMaps)] = []
    for i in want { samples.append(("rec\(i)", (i - 20...i).compactMap { play.frame($0) }, rmaps)) }
    let synth = SynthRenderer()
    samples.append(("demo", (0...20).map { k -> SensorFrame in let f = synth.render(Float(40 + k) / 30 * 1.5, people: 2); f.hostTime = Double(40 + k) / 30; return f }, synth.maps))
    let views: [(String, ViewMode, Ratio, Bool)] = [("trio23", .trio, .twoToThree, false), ("trio12", .trio, .oneToTwo, false), ("trio11", .trio, .oneToOne, false), ("trioflip", .trio, .twoToThree, true),
      ("color", .color, .twoToThree, false), ("colorflip", .color, .twoToThree, true), ("depth", .depth, .twoToThree, false), ("depthflip", .depth, .twoToThree, true),
      ("infrared", .infrared, .twoToThree, false), ("index", .index, .twoToThree, false), ("cloud", .cloud, .twoToThree, false), ("cloudflip", .cloud, .twoToThree, true),
      ("overview", .overview, .twoToThree, false), ("sticks", .sticks, .twoToThree, false)]
    for (name, frames, maps) in samples {
      let t = BodyTracker(), makers = Ratio.allCases.map { _ in AvatarMaker() }
      var k: TrackedFrame!, av: [Avatars] = []
      for f in frames {
        k = t.process(f, maps: maps)
        av = Ratio.allCases.map { r in var o = RenderOptions(); o.ratio = r; return makers[r.rawValue].make(k, o, maps: maps) }
      }
      let s = k.sensor
      var d = Data()
      func put<T>(_ v: [T]) { v.withUnsafeBytes { d.append(contentsOf: $0) } }
      func i32(_ v: Int) { put([Int32(v)]) }
      func f4(_ v: SIMD4<Float>?) { i32(v == nil ? 0 : 1); let g = v ?? .zero; put([g.x, g.y, g.z, g.w]) }
      func body(_ b: Body?) {
        i32(b == nil ? 0 : 1); guard let b else { return }
        put([Int32(b.trackingId), Int32(b.slot), Int32(b.index), Int32(b.handLeft.rawValue), Int32(b.handRight.rawValue)]); put([b.handLeftConfidence, b.handRightConfidence, b.confidence])
        for j in b.joints { put([j.position.x, j.position.y, j.position.z, j.color.x, j.color.y, j.depth.x, j.depth.y, j.orientation.imag.x, j.orientation.imag.y, j.orientation.imag.z, j.orientation.real]); i32(j.state.rawValue); put([j.confidence]) }
      }
      put([s.hostTime]); f4(k.floor)
      let c = maps.cal
      put([c.ir.fx, c.ir.fy, c.ir.cx, c.ir.cy, c.ir.k1, c.ir.k2, c.ir.k3, c.ir.p1, c.ir.p2, c.color.fx, c.color.fy, c.color.cx, c.color.cy, c.color.shift_d, c.color.shift_m]); put(c.color.mx); put(c.color.my)
      i32(s.depth == nil ? 0 : 1); if let v = s.depth { put(v) }
      i32(s.ir == nil ? 0 : 1); if let v = s.ir { put(v) }
      i32(k.bodyIndex.count); put(k.bodyIndex)
      i32(1); d.append(bgra(s.colorPixels))
      i32(k.bodies.count); for b in k.bodies { body(b) }
      for v in av { i32(v.ratio.rawValue); i32(v.upper); i32(v.lower); body(v.own[0]); body(v.own[1]); body(v.shared); for q in v.shift { put([q.x, q.y]) }; f4(v.floor) }
      try d.write(to: URL(fileURLWithPath: "\(out)/\(name).frame"))
      print(name, "时间", s.hostTime, "人", k.bodies.map { "\($0.slot)/\($0.index)" }, "深度", s.depth != nil, "红外", s.ir != nil, "共同", av[2].shared != nil, "地面", k.floor.map { "\($0)" } ?? "无")
      for (vn, mode, ratio, flip) in views {
        let r = ViewRenderer(); var o = RenderOptions(); o.mode = mode; o.ratio = ratio; o.flip = flip
        let pb = r.render(k, avatars: av[ratio.rawValue], maps: maps, options: o)
        try bgra(pb).write(to: URL(fileURLWithPath: "\(out)/\(name)_\(vn).bgra"))
      }
    }
  }
  static func bgra(_ pb: CVPixelBuffer) -> Data {
    CVPixelBufferLockBaseAddress(pb, .readOnly); defer { CVPixelBufferUnlockBaseAddress(pb, .readOnly) }
    let w = CVPixelBufferGetWidth(pb), h = CVPixelBufferGetHeight(pb), row = CVPixelBufferGetBytesPerRow(pb), base = CVPixelBufferGetBaseAddress(pb)!
    var d = Data(capacity: w * h * 4)
    for y in 0..<h { d.append(base.advanced(by: y * row).assumingMemoryBound(to: UInt8.self), count: w * 4) }
    return d
  }
}
