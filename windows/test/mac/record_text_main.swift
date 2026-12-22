@testable import Core
import Foundation
import simd
// 读 C# 测试写的输入（数都是二进制原样），用 Mac 版 Recorder.text 写出 bodies.jsonl / bodies.csv，好逐字比较
@main struct M { static func main() {
  let dir = CommandLine.arguments[1]
  let lines = try! String(contentsOfFile: dir + "/in.txt", encoding: .utf8).split(separator: "\n").map { $0.split(separator: " ").map(String.init) }
  func f(_ s: String) -> Float { Float(bitPattern: UInt32(s, radix: 16)!) }
  func body(_ w: [String]) -> Body {
    var b = Body(); b.trackingId = Int(w[1])!; b.slot = Int(w[2])!; b.index = Int(w[3])!; b.handLeft = KHand(rawValue: Int(w[4])!)!; b.handRight = KHand(rawValue: Int(w[5])!)!
    b.handLeftConfidence = f(w[6]); b.handRightConfidence = f(w[7]); b.lean = SIMD2(f(w[8]), f(w[9])); b.clippedEdges = Int(w[10])!
    for j in 0..<25 { let o = 11 + j * 13; var s = JointSample()
      s.position = SIMD3(f(w[o]), f(w[o + 1]), f(w[o + 2])); s.orientation = simd_quatf(ix: f(w[o + 3]), iy: f(w[o + 4]), iz: f(w[o + 5]), r: f(w[o + 6]))
      s.color = SIMD2(f(w[o + 7]), f(w[o + 8])); s.depth = SIMD2(f(w[o + 9]), f(w[o + 10])); s.confidence = f(w[o + 11]); s.state = KTracking(rawValue: Int(w[o + 12])!)!
      b.joints[j] = s }
    return b }
  var json = "", rows = Recorder.columns + "\n", i = 0
  while i < lines.count {
    let n = lines[i]; i += 1
    let t = Double(bitPattern: UInt64(n[2], radix: 16)!), depth = n[4] == "-" ? nil : UInt32(n[4])
    let floor: SIMD4<Float>? = n[5] == "-" ? nil : { let v = n[5].split(separator: ",").map { f(String($0)) }; return SIMD4(v[0], v[1], v[2], v[3]) }()
    var a = Avatars(); a.ratio = Ratio(rawValue: Int(n[6])!)!; a.upper = Int(n[7])!; a.lower = Int(n[8])!
    let count = Int(n[10])!; var people: [Body] = []
    for _ in 0..<count { people.append(body(lines[i])); i += 1 }
    if n[9] == "1" { a.shared = body(lines[i]); i += 1 }
    let (j, r) = Recorder.text(Recorder.Note(t: t, color: UInt32(n[3])!, depth: depth, floor: floor), people, a, frame: Int(n[1])!)
    json += j + "\n"; rows += r }
  try! json.write(toFile: dir + "/swift.jsonl", atomically: false, encoding: .utf8); try! rows.write(toFile: dir + "/swift.csv", atomically: false, encoding: .utf8)
  print("Swift 写好 \(json.split(separator: "\n").count) 行")
} }
