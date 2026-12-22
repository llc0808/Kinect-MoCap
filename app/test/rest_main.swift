@testable import Core
import Foundation
import simd
/// 接收端视角：画面断了、停止发送、对方地址查不到时各收到什么
@main struct M { static func main() {
  let fd = socket(AF_INET, SOCK_DGRAM, 0); var a = sockaddr_in(); a.sin_family = sa_family_t(AF_INET); a.sin_port = in_port_t(7199).bigEndian; a.sin_addr.s_addr = inet_addr("127.0.0.1")
  _ = withUnsafePointer(to: &a) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) } }; _ = fcntl(fd, F_SETFL, O_NONBLOCK)
  var now: [String: Float] = [:], packets = 0
  func drain() { var b = [UInt8](repeating: 0, count: 65536); while true { let n = recv(fd, &b, b.count, 0); guard n > 0 else { break }; packets += 1; var i = 16
    while i + 4 <= n { let L = Int(b[i + 2]) << 8 | Int(b[i + 3]); let m = Array(b[(i + 4)..<(i + 4 + L)]); let name = String(decoding: m.prefix { $0 != 0 }, as: UTF8.self)
      now[name] = Float(bitPattern: UInt32(m[L - 4]) << 24 | UInt32(m[L - 3]) << 16 | UInt32(m[L - 2]) << 8 | UInt32(m[L - 1])); i += 4 + L } } }
  func act() -> String { "p1 \(now["/p1/active"] ?? -1) p2 \(now["/p2/active"] ?? -1) p3 \(now["/p3/active"] ?? -1)" }
  let r = SynthRenderer(), t = BodyTracker(), maps = CalibrationMaps(.standard), av = AvatarMaker(), osc = OSCSender(); osc.aim(.init(host: "127.0.0.1", port: 7199)); usleep(100_000)
  var hip = SIMD3<Float>.zero, zero = 0, lastA: Avatars?
  for i in 0..<70 { let f = r.render(Float(i) / 30); f.hostTime = hostNow(); if (40...55).contains(i) { f.depth = nil }
    let o = t.process(f, maps: maps); lastA = av.make(o, RenderOptions(), maps: maps); osc.send(lastA!, time: f.hostTime); usleep(3000); drain()
    if i > 10 { hip = SIMD3(now["/p1/hip_c:tx"] ?? 0, now["/p1/hip_c:ty"] ?? 0, now["/p1/hip_c:tz"] ?? 0); if hip.z < 0.5 { zero += 1 } } }
  print("正常发送：\(act())，收到 \(packets) 包，胯在原点的次数 \(zero)")
  osc.rest(); usleep(20_000); drain(); print("刚停 0 秒：\(act())")
  usleep(300_000); osc.rest(); usleep(20_000); drain(); print("停 0.3 秒：\(act())")
  usleep(300_000); osc.rest(); usleep(20_000); drain(); print("停 0.6 秒：\(act())，胯位置还在 \(now["/p1/hip_c:tz"]! > 0.5)")
  osc.lookUp(); usleep(100_000); osc.send(lastA!, time: hostNow()); usleep(20_000); drain(); print("画面恢复：\(act())，重新查地址后照常发送")
  osc.aim(nil); usleep(20_000); drain(); print("停止发送：\(act())")
  for h in ["no-such-host.invalid", "no-such-pc.local", "192.168.1.300"] { osc.aim(.init(host: h, port: 7199)); var w = 0.0; while osc.trouble == nil, w < 12 { usleep(100_000); w += 0.1 }; print(String(format: "%@ %.1f 秒后：", h, w), osc.trouble ?? "没有提示") }
  osc.aim(.init(host: "localhost", port: 7199)); usleep(300_000); osc.send(lastA!, time: hostNow()); usleep(20_000); drain(); print("改成 localhost：\(act()) 提示 \(osc.trouble ?? "无")")
} }
