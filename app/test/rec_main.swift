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
  q.shutdown(); print("DIR", dir.path)
} }
