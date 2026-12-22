@testable import Core
import Foundation
import simd
/// 磁盘写满、被拔掉、写盘太慢时录制器的表现。disk_main <录制位置> <秒> [flood]
@main struct M {
  static func mem() -> Int { var i = task_vm_info_data_t(), n = mach_msg_type_number_t(MemoryLayout<task_vm_info_data_t>.size / 4); _ = withUnsafeMutablePointer(to: &i) { $0.withMemoryRebound(to: integer_t.self, capacity: Int(n)) { task_info(mach_task_self_, task_flavor_t(TASK_VM_INFO), $0, &n) } }; return Int(i.phys_footprint >> 20) }
  static func main() throws {
    let a = CommandLine.arguments, secs = Double(a[2])!, flood = a.count > 3
    let r = SynthRenderer(), t = BodyTracker(), maps = CalibrationMaps(.standard), av = AvatarMaker(); var out: TrackedFrame!
    for i in 0..<6 { let f = r.render(Float(i) / 30); f.hostTime = hostNow(); out = t.process(f, maps: maps); usleep(20_000) }
    let av1 = av.make(out, RenderOptions(), maps: maps), jpeg = Data((0..<900_000).map { _ in UInt8.random(in: 0...255) }), base = out.sensor.depth!, ir = [UInt16](repeating: 700, count: K2.depthCount)
    let rec = try Recorder(root: URL(fileURLWithPath: a[1]), calibration: .standard, source: "测试", scope: .everything), t0 = hostNow(); var i: UInt32 = 0, peak = mem(), seen: Double?
    print("开始时内存 \(peak) MB")
    while hostNow() - t0 < secs {
      let m = RawMeta(timestamp: i * 266, sequence: i, hostTime: hostNow()); i += 1
      rec.color(jpeg, m); var d = base; d[0] = UInt16(i & 0xFFF); rec.depth(d, ir, m)
      let f = SensorFrame(color: makeBGRA(1920, 1080)); f.depth = d; f.hostTime = hostNow(); let o = TrackedFrame(f); o.bodies = out.bodies; o.bodyIndex = [UInt8](repeating: UInt8(i & 3), count: K2.depthCount)
      rec.tracked(o, av1, canvas: makeBGRA(1920, 1080)); peak = max(peak, mem())
      if seen == nil, let e = rec.status.error { seen = hostNow() - t0; print(String(format: "%.1f 秒时发现写不进去：", seen!), e) }
      if !flood { usleep(33_000) }
      if seen != nil, hostNow() - t0 > seen! + 1 { break }
    }
    let t1 = hostNow(), s = rec.stop(); print(String(format: "收尾用了 %.1f 秒", hostNow() - t1), "内存最高 \(peak) MB")
    print("彩色 \(s.colorFrames) 深度 \(s.depthFrames) 骨骼 \(s.bodyFrames) 丢 \(s.dropped) 错误 \(s.error ?? "无") 视频 \(s.videoError ?? "正常")")
    if let d = try? Data(contentsOf: rec.folder.appendingPathComponent(RecFile.session)), let o = try? JSONSerialization.jsonObject(with: d) as? [String: Any] { print("complete =", o["complete"] ?? "?", o["stats"] ?? "") }
    if s.error == nil, let p = try? PlaybackSource(rec.folder) { print("能打开，\(p.count) 帧"); let n = try String(contentsOf: rec.folder.appendingPathComponent(RecFile.bodiesCSV), encoding: .utf8).split(separator: "\n").count; print("表格 \(n - 1) 行") }
  }
}
