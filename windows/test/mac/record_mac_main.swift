@testable import Core
import Foundation
import simd
// open <文件夹>：用 Mac 版的 PlaybackSource 打开 Windows 版录的文件夹，逐帧读一遍
// make <录制> <放新录制的文件夹>：用 Mac 版的 Recorder 录 3 秒，数据取自一次录制，骨架是编出来的
@main struct M { static func main() { setvbuf(stdout, nil, _IONBF, 0)
  let a = CommandLine.arguments
  if a[1] == "open" {
    let p: PlaybackSource
    do { p = try PlaybackSource(URL(fileURLWithPath: a[2])) } catch { print("Mac 打不开：\(error.localizedDescription)"); exit(1) }
    var depth = 0, ir = 0, n = 0
    for i in 0..<p.count { guard let f = p.frame(i) else { continue }; n += 1; if f.depth != nil { depth += 1 }; if f.ir != nil { ir += 1 } }
    let c = p.calibration
    print("Mac 打开：\(p.count) 张彩色，\(String(format: "%.2f", p.duration)) 秒；读出 \(n) 帧，有深度 \(depth)，有红外 \(ir)；标定 \(c.map { "\($0.serial) \($0.firmware) fx=\($0.ir.fx) shift_m=\($0.color.shift_m) mx7=\($0.color.mx[7])" } ?? "没有")")
    // 真的播一秒
    var got = 0; let lock = NSLock(); p.onFrame = { _ in lock.lock(); got += 1; lock.unlock() }; p.start(); usleep(1_000_000); p.stop()
    print("Mac 播放 1 秒收到 \(got) 帧")
    print(n == p.count && depth == n && ir == n && c != nil && got > 10 ? "Mac 通过" : "Mac 不对")
    return
  }
  let src = try! PlaybackSource(URL(fileURLWithPath: a[2]))
  let r = try! Recorder(root: URL(fileURLWithPath: a[3]), calibration: src.calibration, source: "Mac 测试", scope: .everything, video: false)
  let canvas = makeBGRA(64, 36), start = hostNow(), first = 600
  for k in 0..<45 {
    while hostNow() < start + Double(k) / 15 { usleep(1000) }
    guard let f = src.frame(first + k) else { continue }
    f.hostTime = hostNow()
    r.color(f.colorJPEG!, RawMeta(timestamp: f.colorTimestamp, sequence: f.colorSequence, hostTime: f.hostTime, exposure: f.exposure, gain: f.gain, gamma: f.gamma))
    if let d = f.depth { r.depth(d, f.ir, RawMeta(timestamp: f.depthTimestamp, sequence: f.depthSequence, hostTime: f.hostTime)) }
    let t = TrackedFrame(f); t.floor = k % 5 == 0 ? nil : SIMD4(0.01, 0.99, -0.02, 0.75)
    for s in 0..<(k % 4) {
      var b = Body(); b.trackingId = 100 + s; b.slot = s < 2 ? s : -1; b.index = s + 1; b.handLeft = .open; b.handLeftConfidence = s == 0 ? 0.9 : 0.2; b.lean = SIMD2(0.1, -0.2)
      for j in 0..<25 { b.joints[j].position = SIMD3(Float(j) * 0.01 + Float(s), Float(k) * 0.001, 2.5); b.joints[j].state = KTracking(rawValue: (j + k) % 3)!; b.joints[j].orientation = simd_quatf(ix: 0, iy: 1, iz: 0, r: 0) }
      if s == 1 && k % 2 == 0 { b.flat = true }
      t.bodies.append(b) }
    t.bodyIndex = [UInt8](repeating: k % 2 == 0 ? 255 : 1, count: K2.depthCount)
    var av = Avatars(); if let b = t.bodies.first { av.shared = b }
    r.tracked(t, av, canvas: canvas) }
  let s = r.stop()
  print("Mac 录好 \(r.folder.path)：彩色 \(s.colorFrames)，深度 \(s.depthFrames)，骨架 \(s.bodyFrames)")
  try! r.folder.path.write(toFile: a[3] + "/mac.txt", atomically: false, encoding: .utf8)
} }
