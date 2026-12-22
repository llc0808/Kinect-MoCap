@testable import Core
import Foundation
import simd

/// 把两种骨架投到标注过的彩色画面上，供 labels.py 打分。labels_main <录制文件夹> <标注.json> <输出.jsonl> <我们的骨架.jsonl>…
@main struct M {
    typealias B = (id: String, p: [SIMD3<Float>], s: [Int])
    static let lag: Float = -0.0207                       // 彩色曝光的中点比深度早这么多秒，骨架按速度换算到那一刻再比

    static func load(_ path: String) throws -> [(ticks: UInt32, bodies: [B])] {
        try String(contentsOfFile: path, encoding: .utf8).split(separator: "\n").compactMap { l in
            guard let o = try? JSONSerialization.jsonObject(with: Data(l.utf8)) as? [String: Any], let k = o["depthTicks"] as? NSNumber, let bs = o["bodies"] as? [[String: Any]] else { return nil }
            return (k.uint32Value, bs.compactMap { b in
                let js = (b["joints"] as? [[String: Any]] ?? []).sorted { ($0["j"] as? Int ?? 0) < ($1["j"] as? Int ?? 0) }
                guard js.count == 25 else { return nil }
                return ("\(b["trackingId"] ?? "")", js.map { let v = ($0["p"] as? [Any] ?? []).map { ($0 as? NSNumber)?.floatValue ?? .nan }; return v.count == 3 ? SIMD3(v[0], v[1], v[2]) : SIMD3(repeating: .nan) }, js.map { $0["s"] as? Int ?? 0 })
            })
        }
    }

    static func main() throws {
        let a = CommandLine.arguments, dir = URL(fileURLWithPath: a[1]), play = try PlaybackSource(dir), maps = CalibrationMaps(play.calibration!)
        let labels = try JSONSerialization.jsonObject(with: Data(contentsOf: URL(fileURLWithPath: a[2]))) as! [[String: Any]]
        let sdk = try load(dir.appendingPathComponent("sdk_bodies.jsonl").path), at = Dictionary(sdk.enumerated().map { ($1.ticks, $0) }, uniquingKeysWith: { x, _ in x })
        let ours = Dictionary(try a.dropFirst(4).flatMap(load).map { ($0.ticks, $0.bodies) }, uniquingKeysWith: { x, _ in x })
        var out = ""
        func put(_ n: Int, _ kind: String, _ list: [B], _ before: [B], _ dt: Float, _ chest: SIMD2<Float>) {
            let near = list.map { ($0, simd_distance(maps.cameraToColor($0.p[20]), chest)) }.filter { $0.1 < 130 }.min { $0.1 < $1.1 }
            guard let b = near?.0 else { out += "{\"n\":\(n),\"kind\":\"\(kind)\"}\n"; return }
            let old = before.first { $0.id == b.id }
            let p: [[Double]] = (0..<25).map { j in
                var q = b.p[j]
                guard b.s[j] > 0 else { return [] }
                if let o = old, o.s[j] > 0, simd_distance(o.p[j], q) < 0.4 { q += (q - o.p[j]) * (lag / dt) }
                let c = maps.cameraToColor(q)
                return c.x.isFinite && c.y.isFinite ? [Double(c.x), Double(c.y), Double(q.z)] : []
            }
            out += String(data: try! JSONSerialization.data(withJSONObject: ["n": n, "kind": kind, "p": p]), encoding: .utf8)! + "\n"
        }
        for (n, l) in labels.enumerated() {
            let t = (l["ticks"] as! NSNumber).uint32Value, c = (l["chest"] as! [NSNumber]).map(\.floatValue), chest = SIMD2(c[0], c[1])
            if let k = at[t] { put(n, "sdk", sdk[k].bodies, k > 0 ? sdk[k - 1].bodies : [], 1 / 30, chest) }
            put(n, "ours", ours[t] ?? [], ours[(l["before"] as! NSNumber).uint32Value] ?? [], (l["dt"] as! NSNumber).floatValue, chest)
        }
        try out.write(toFile: a[3], atomically: true, encoding: .utf8)
    }
}
