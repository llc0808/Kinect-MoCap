@testable import Core
import Foundation
@main struct M { static func main() { setvbuf(stdout, nil, _IONBF, 0)
  let root = URL(fileURLWithPath: CommandLine.arguments[1]), secs = Double(CommandLine.arguments[2])!
  let p = Pipeline(), s = SynthSource(); var n = 0; p.onCanvas = { _ in n += 1 }; p.use(s); Thread.sleep(forTimeInterval: 1.5)
  let dir = try! p.startRecording(root: root, scope: .everything); Thread.sleep(forTimeInterval: secs); print("live stats", p.currentStats); print("before stop", p.recordStatus!)
  let sem = DispatchSemaphore(value: 0); let t0 = hostNow(); var st: RecordStats!
  DispatchQueue.global().async { p.stopRecording { _, r in st = r; sem.signal() } }
  while sem.wait(timeout: .now()) == .timedOut { RunLoop.main.run(until: Date().addingTimeInterval(0.02)) }
  print("stopped in", hostNow() - t0, st!); p.shutdown(); print("canvases", n)
  let pb = try! PlaybackSource(dir); print("playback frames", pb.count, "duration", pb.duration)
  let a = pb.frame(20)!; print("frame20 depth", a.depth?.count ?? 0, "ir", a.ir?.count ?? 0, "ticks", a.colorTimestamp, a.depthTimestamp)
  let q = Pipeline(); var m = 0, pos = 0.0; q.onCanvas = { _ in m += 1 }; pb.onPosition = { pos = $0 }; q.use(pb); Thread.sleep(forTimeInterval: 3); print("played canvases", m, "pos", pos, "stats", q.currentStats)
  pb.togglePause(); Thread.sleep(forTimeInterval: 0.3); let m1 = m; Thread.sleep(forTimeInterval: 0.5); print("paused stays", m == m1); pb.seek(1.0); Thread.sleep(forTimeInterval: 0.3); print("seek pos", pos, "one frame", m - m1); pb.step(1); Thread.sleep(forTimeInterval: 0.2); print("step pos", pos)
  // 接着播，再暂停：按一下只走一帧，不能跳
  pb.togglePause(); Thread.sleep(forTimeInterval: 0.6); pb.togglePause(); Thread.sleep(forTimeInterval: 0.2); let was = pb.shown, p1 = pos
  pb.step(1); Thread.sleep(forTimeInterval: 0.2); let next = pb.shown, p2 = pos; pb.step(-1); Thread.sleep(forTimeInterval: 0.2)
  print("暂停后走一帧", next == was + 1 && p2 > p1 && p2 - p1 < 0.06, "退一帧", pb.shown == was && pos == p1, String(format: "%.0f 毫秒", (p2 - p1) * 1000))
  q.shutdown(); print("DIR", dir.path)
} }
