@testable import Core
import Foundation
import simd
func rot(_ e: SIMD3<Float>) -> simd_float3x3 { let r = e * .pi / 180   // 先 X 再 Y 再 Z
  return simd_float3x3(simd_quatf(angle: r.z, axis: [0,0,1]) * simd_quatf(angle: r.y, axis: [0,1,0]) * simd_quatf(angle: r.x, axis: [1,0,0])) }
/// 每次都一样的随机数，结果才能逐字比较
struct Dice: RandomNumberGenerator { var s: UInt64 = 20261222; mutating func next() -> UInt64 { s = s &* 6364136223846793005 &+ 1442695040888963407; return (s ^ (s >> 33)) &* 0xff51afd7ed558ccd } }
@main struct M { static func main() { setvbuf(stdout, nil, _IONBF, 0)
  let port = Int(CommandLine.arguments[1])!, out = CommandLine.arguments[2]
  let r = SynthRenderer(), t = BodyTracker(), mk = AvatarMaker(), osc = OSCSender()
  // 角度换算：随机姿势往返。离 ±90° 不到 0.26° 时 X、Z 分不开，误差会大一些，最多约半度
  var dice = Dice()
  var worst: Float = 0; var last: SIMD3<Float>? = nil
  for _ in 0..<20000 { let q = simd_quatf(ix: .random(in: -1...1, using: &dice), iy: .random(in: -1...1, using: &dice), iz: .random(in: -1...1, using: &dice), r: .random(in: -1...1, using: &dice)).normalized
    let e = OSCSender.degrees(q, near: last); last = e; let a = rot(e), b = simd_float3x3(q); for c in 0..<3 { worst = max(worst, simd_length(a[c] - b[c])) } }
  for s in [Float(1), -1] { for z in stride(from: Float(-170), to: 180, by: 20) { let q = simd_quatf(angle: z * .pi/180, axis: [0,0,1]) * simd_quatf(angle: s * .pi/2, axis: [0,1,0]) * simd_quatf(angle: 0.6, axis: [1,0,0])
    let a = rot(OSCSender.degrees(q, near: [10, 80, 30])), b = simd_float3x3(q); for c in 0..<3 { worst = max(worst, simd_length(a[c] - b[c])) } } }
  print("角度往返最大误差", worst)
  osc.aim(.init(host: "127.0.0.1", port: port)); usleep(300_000)
  var o = RenderOptions(), lines = "", cost: [Double] = []
  let t0 = hostNow()
  for i in 0..<150 { let time = Double(i) / 30, f = r.render(Float(time) * 1.6); f.hostTime = time
    let k = t.process(f, maps: r.maps); o.ratio = i < 50 ? .twoToThree : (i < 100 ? .oneToTwo : .oneToOne)
    let a = mk.make(k, o, maps: r.maps); while hostNow() - t0 < time { usleep(500) }
    let c0 = hostNow(); osc.send(a, time: time); cost.append(hostNow() - c0)
    var d = ["i=\(i + 1)", "ratio=\(a.ratio.dancers)\(a.ratio.avatars)"]
    for (n, b) in [a.own[0], a.own[1], a.shared].enumerated() { guard let b else { d.append("p\(n+1)=-"); continue }
      d.append("p\(n+1)=" + KJoint.allCases.map { j in let p = b[j].position; return "\(p.x),\(p.y),\(p.z)" }.joined(separator: ";")) }
    lines += d.joined(separator: " ") + "\n" }
  try! lines.write(toFile: out, atomically: true, encoding: .utf8)
  cost.sort(); print(String(format: "发送耗时 中位 %.0f 微秒 最大 %.0f 微秒，已发 %d 包，问题 %@", cost[75] * 1e6, cost.last! * 1e6, osc.sent, osc.trouble ?? "无"))
} }
