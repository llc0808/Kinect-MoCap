@testable import Core
import Foundation
/// 录到一半传感器重连、设备时钟从头走：每张彩色配到的深度应该和原来一样
@main struct M { static func main() throws {
  let a = CommandLine.arguments, src = URL(fileURLWithPath: a[1]), dst = URL(fileURLWithPath: a[2]), fm = FileManager.default
  try? fm.createDirectory(at: dst, withIntermediateDirectories: true)
  for n in try fm.contentsOfDirectory(atPath: src.path) where n != "对比" && !n.hasSuffix("_index.csv") { try? fm.copyItem(at: src.appendingPathComponent(n), to: dst.appendingPathComponent(n)) }
  func rows(_ n: String) throws -> [[String]] { try String(contentsOf: src.appendingPathComponent(n), encoding: .utf8).split(separator: "\n").map { $0.split(separator: ",", omittingEmptySubsequences: false).map(String.init) } }
  var c = try rows("color_index.csv"), d = try rows("depth_index.csv"); let mid = c.count / 2, t0 = Double(c[mid][3])!, k0 = UInt32(c[mid][1])!
  for i in 1..<c.count where Double(c[i][3])! >= t0 { c[i][1] = String(UInt32(c[i][1])! &- k0 &+ 900) }
  for i in 1..<d.count where Double(d[i][3])! >= t0 - 0.01 { d[i][1] = String(UInt32(d[i][1])! &- k0 &+ 900) }
  try (c.map { $0.joined(separator: ",") }.joined(separator: "\n") + "\n").write(to: dst.appendingPathComponent("color_index.csv"), atomically: true, encoding: .utf8)
  try (d.map { $0.joined(separator: ",") }.joined(separator: "\n") + "\n").write(to: dst.appendingPathComponent("depth_index.csv"), atomically: true, encoding: .utf8)
  let A = try PlaybackSource(src), B = try PlaybackSource(dst); var same = 0, miss = 0, other = 0
  for i in 0..<A.count { let x = A.frame(i)!, y = B.frame(i)!; if y.depth == nil { miss += 1 } else if x.depthSequence == y.depthSequence && x.depth! == y.depth! { same += 1 } else { other += 1 } }
  print("共 \(A.count) 帧：配对相同 \(same)，没配上 \(miss)，配错 \(other)")
} }
