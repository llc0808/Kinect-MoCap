@testable import Core
import Foundation
import simd
import CoreVideo
/// 深度画面缺失时：不崩溃、不发 (0,0,0)、短时间内误差可接受、恢复后马上正常
@main struct M { static func main() {
  let r = SynthRenderer(), t = BodyTracker(), maps = CalibrationMaps(.standard), av = AvatarMaker(), view = ViewRenderer()
  var o = RenderOptions(), bad = 0, n = 0
  func err(_ out: TrackedFrame) -> (Float, Int, Int) {        // 平均误差(厘米)、平的人数、总人数
    var e: Float = 0, k: Float = 0
    for b in out.bodies where !b.flat {
      let T = out.sensor.truth!.joints
      let who = T.indices.min { p, q in simd_distance(T[p][20], b[.SpineShoulder].position) < simd_distance(T[q][20], b[.SpineShoulder].position) }!
      for j in 0..<21 where b.joints[j].state != .notTracked { e += simd_distance(b.joints[j].position, T[who][j]); k += 1 }
    }
    return (k > 0 ? e / k * 100 : -1, out.bodies.filter { $0.flat }.count, out.bodies.count)
  }
  var line = ""
  for i in 0..<210 {
    let f = r.render(Float(i) / 30); f.hostTime = 1 + Double(i) / 30
    let gap = (60...60).contains(i) || (80...82).contains(i) || (110...150).contains(i)
    if gap { f.depth = nil; f.ir = nil }
    let out = t.process(f, maps: maps)
    o.mode = ViewMode(rawValue: i % 9 + 1)!; o.ratio = Ratio(rawValue: i / 3 % 3)!; o.upperIsFirst = i / 7 % 2 == 0
    let a = av.make(out, o, maps: maps); _ = view.render(out, avatars: a, maps: maps, options: o)
    for b in out.bodies + [a.shared].compactMap({ $0 }) where !b.flat { for j in b.joints where j.state != .notTracked && !(j.position.z > 0.5 && j.position.z.isFinite) { bad += 1 } }
    if a.shared?.flat == true { bad += 1 }
    let (json, rows) = Recorder.text(.init(t: 0, color: 0, depth: nil, floor: nil), out.bodies, a, frame: i); n += 1
    if json.contains("[0.0000,0.0000,0.0000]") && out.bodies.contains(where: { $0.flat }) { bad += 1 }
    let cols = Recorder.columns.split(separator: ",").count
    for l in rows.split(separator: "\n") where l.split(separator: ",", omittingEmptySubsequences: false).count != cols { bad += 1 }
    if (try? JSONSerialization.jsonObject(with: Data(json.utf8))) == nil { bad += 1 }
    if [59, 60, 61, 79, 80, 81, 82, 83, 109, 110, 112, 114, 117, 118, 119, 130, 150, 151, 152, 155].contains(i) { let e = err(out); line += "帧\(i)\(gap ? " 无深度" : "") 误差\(String(format: "%.1f", e.0)) 只有平面\(e.1)/\(e.2)\n" }
  }
  print(line, "坏数据", bad, "检查了", n, "帧")
  // 直接喂没有手肘位置的人给取色函数：以前会在这里崩溃
  let f = r.render(0.5); f.hostTime = 100; var out = t.process(f, maps: maps); for k in 1..<6 { let g = r.render(0.5 + Float(k) / 30); g.hostTime = 100 + Double(k) / 30; out = t.process(g, maps: maps) }
  if var b = out.bodies.first(where: { $0.slot >= 0 }), let m = out.masks[b.slot] {
    let w = Wardrobe(), pb = out.sensor.colorPixels; CVPixelBufferLockBaseAddress(pb, .readOnly)
    let cr = ColorReader(base: UnsafePointer(CVPixelBufferGetBaseAddress(pb)!.assumingMemoryBound(to: UInt8.self)), bpr: CVPixelBufferGetBytesPerRow(pb))
    let up = simd_normalize(b[.SpineShoulder].color - b[.SpineBase].color), fr = Frame2D(origin: b[.SpineBase].color, up: up, len: simd_length(b[.SpineShoulder].color - b[.SpineBase].color))
    for k in [KJoint.ElbowLeft, .HandLeft, .ElbowRight, .HandRight] { b[k].color = SIMD2(repeating: .nan) }; b[.WristLeft].confidence = 1; b[.WristRight].confidence = 1
    w.observe(b, frame: fr, mask: MaskReader(m), color: cr); b[.HandLeft].color = SIMD2(1e30, -1e30); w.observe(b, frame: fr, mask: MaskReader(m), color: cr); print("缺手肘取色：没有崩溃")
  } else { print("没认出人，这项没测成") }
} }
