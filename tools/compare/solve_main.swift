@testable import Core
import Foundation
import CoreImage
import CoreText
import simd

/// 用我们的算法重算一段录制，并画出左右对照视频。solve_main <录制文件夹> <输出文件夹> <第几段> <共几段>
/// 输出 ours_段.jsonl（格式同 sdk_bodies.jsonl）和 seg_段.mp4。
@main struct M {
    static let parent = [-1, 0, 20, 2, 20, 4, 5, 6, 20, 8, 9, 10, 0, 12, 13, 14, 0, 16, 17, 18, 1, 7, 6, 11, 10]
    struct Pose { var id: String, p: [SIMD3<Float>], s: [Int] }

    static func main() {
        let a = CommandLine.arguments, dir = URL(fileURLWithPath: a[1]), out = a[2], part = Int(a[3])!, parts = Int(a[4])!
        let play: PlaybackSource
        do { play = try PlaybackSource(dir) } catch { print("打不开：\(error.localizedDescription)"); exit(1) }
        guard let cal = play.calibration else { print("没有标定文件，无法换算坐标"); exit(1) }
        let maps = CalibrationMaps(cal), tracker = BodyTracker(), n = play.count, from = n * part / parts, to = n * (part + 1) / parts
        // 核对两边的坐标：同一批空间点，微软说落在彩色画面哪里，我们算出来是不是同一处
        if part == 0, let d = try? Data(contentsOf: dir.appendingPathComponent("sdk_calibration.json")), let o = try? JSONSerialization.jsonObject(with: d) as? [String: Any], let list = o["cameraToColor"] as? [[Any]] {
            let off = list.compactMap { r -> Float? in
                let v = r.map { ($0 as? NSNumber)?.floatValue ?? .nan }; guard v.count == 5, v[3] > 0, v[3] < 1920, v[4] > 0, v[4] < 1080 else { return nil }
                let q = maps.cameraToColor(SIMD3(v[0], v[1], v[2])); return q.valid ? simd_distance(q, SIMD2(v[3], v[4])) : nil
            }.sorted()
            if off.count > 20 { let m = off[off.count / 2]; print(String(format: "镜头参数核对：同一个空间点，两边在彩色画面上相差 %.1f 像素（中位），最多 %.1f 像素%@", m, off.last!, m > 8 ? "。相差太大，标定可能不是这台 Kinect 的，结果不可信" : "")) }
        }
        // 微软的骨架，按深度时刻存放
        var sdk: [UInt32: [Pose]] = [:]
        if let text = try? String(contentsOf: dir.appendingPathComponent("sdk_bodies.jsonl"), encoding: .utf8) {
            for l in text.split(separator: "\n") {
                guard let o = try? JSONSerialization.jsonObject(with: Data(l.utf8)) as? [String: Any], let k = o["depthTicks"] as? NSNumber, let bs = o["bodies"] as? [[String: Any]] else { continue }
                sdk[k.uint32Value] = bs.map { b in
                    let js = (b["joints"] as? [[String: Any]] ?? []).sorted { ($0["j"] as? Int ?? 0) < ($1["j"] as? Int ?? 0) }
                    return Pose(id: b["trackingId"] as? String ?? "\(b["trackingId"] ?? "")", p: js.map { j in let v = (j["p"] as? [Any] ?? []).map { ($0 as? NSNumber)?.floatValue ?? .nan }; return v.count == 3 ? SIMD3(v[0], v[1], v[2]) : SIMD3(repeating: .nan) }, s: js.map { $0["s"] as? Int ?? 0 })
                }
            }
        }
        let W = 1920, H = 540, video = Process(), pipe = Pipe()
        let rate = min(30, max(5, Double(n - 1) / max(0.1, play.duration)))            // 暗处彩色只有 15 帧，视频要按真实速度放
        video.executableURL = URL(fileURLWithPath: "/usr/bin/env")
        video.arguments = ["ffmpeg", "-loglevel", "error", "-y", "-f", "rawvideo", "-pix_fmt", "bgra", "-s", "\(W)x\(H)", "-r", String(format: "%.3f", rate), "-i", "-", "-c:v", "h264_videotoolbox", "-b:v", "12M", "-pix_fmt", "yuv420p", "\(out)/seg_\(part).mp4"]
        video.standardInput = pipe
        do { try video.run() } catch { print("ffmpeg 打不开：\(error)"); exit(1) }
        let ctx = CGContext(data: nil, width: W, height: H, bitsPerComponent: 8, bytesPerRow: W * 4, space: CGColorSpace(name: CGColorSpace.sRGB)!, bitmapInfo: CGImageAlphaInfo.premultipliedFirst.rawValue | CGBitmapInfo.byteOrder32Little.rawValue)!
        let ci = CIContext(options: [.workingColorSpace: NSNull()]), palette: [CGColor] = [[0.25, 0.76, 1], [1, 0.62, 0.22], [0.45, 0.88, 0.5], [0.86, 0.48, 0.96], [1, 0.45, 0.6], [0.93, 0.9, 0.36]].map { CGColor(red: $0[0], green: $0[1], blue: $0[2], alpha: 1) }
        func label(_ s: String, _ x: CGFloat) {
            let t = NSAttributedString(string: s, attributes: [.init(kCTFontAttributeName as String): CTFontCreateWithName("PingFangSC-Semibold" as CFString, 22, nil), .init(kCTForegroundColorAttributeName as String): CGColor(gray: 1, alpha: 1)])
            ctx.setFillColor(CGColor(gray: 0, alpha: 0.6)); ctx.fill(CGRect(x: x, y: CGFloat(H) - 40, width: CTLineGetTypographicBounds(CTLineCreateWithAttributedString(t), nil, nil, nil) + 24, height: 40))
            ctx.textPosition = CGPoint(x: x + 12, y: CGFloat(H) - 29); CTLineDraw(CTLineCreateWithAttributedString(t), ctx)
        }
        func draw(_ ps: [Pose], _ x0: CGFloat) {
            ctx.saveGState(); ctx.clip(to: CGRect(x: x0, y: 0, width: 960, height: 540)); ctx.setLineCap(.round)
            for (i, b) in ps.sorted(by: { $0.p[0].x < $1.p[0].x }).enumerated() where b.p.count == 25 {
                ctx.setStrokeColor(palette[i % 6])
                for k in 1..<25 where b.s[k] > 0 && b.s[parent[k]] > 0 {
                    let u = maps.cameraToColor(b.p[k]), v = maps.cameraToColor(b.p[parent[k]]); guard u.valid, v.valid, abs(u.x) < 4000, abs(v.x) < 4000, abs(u.y) < 3000, abs(v.y) < 3000 else { continue }
                    ctx.setLineWidth(b.s[k] == 2 && b.s[parent[k]] == 2 ? 5 : 1.6)
                    ctx.move(to: CGPoint(x: x0 + CGFloat(u.x) / 2, y: 540 - CGFloat(u.y) / 2)); ctx.addLine(to: CGPoint(x: x0 + CGFloat(v.x) / 2, y: 540 - CGFloat(v.y) / 2)); ctx.strokePath()
                }
            }
            ctx.restoreGState()
        }
        var lines = "", shown: [Pose] = []
        for i in max(0, from - 40)..<to {                        // 每段先热身 40 帧，接缝处才连得上
            autoreleasepool {
                guard let f = play.frame(i) else { return }
                let t = f.hostTime, r = tracker.process(f, maps: maps); guard i >= from else { return }
                let mine = r.bodies.map { b in Pose(id: "\(part)-\(b.trackingId)", p: b.joints.map { $0.position }, s: b.joints.map { $0.state.rawValue }) }
                func v(_ x: Float) -> String { x.isFinite ? String(format: "%.4f", x) : "null" }
                lines += "{\"t\":\(t),\"depthTicks\":\(f.depthTimestamp),\"bodies\":[" + mine.map { b in "{\"trackingId\":\"\(b.id)\",\"joints\":[" + (0..<25).map { "{\"j\":\($0),\"s\":\(b.s[$0]),\"p\":[\(v(b.p[$0].x)),\(v(b.p[$0].y)),\(v(b.p[$0].z))]}" }.joined(separator: ",") + "]}" }.joined(separator: ",") + "]}\n"
                if let k = sdk[f.depthTimestamp] { shown = k }
                let img = CIImage(cvPixelBuffer: f.colorPixels).transformed(by: CGAffineTransform(scaleX: 0.5, y: 0.5))
                if let cg = ci.createCGImage(img, from: CGRect(x: 0, y: 0, width: 960, height: 540)) { for x in [0, 960] { ctx.draw(cg, in: CGRect(x: x, y: 0, width: 960, height: 540)) } }
                draw(shown, 0); draw(mine, 960); label("微软 Kinect SDK", 0); label("我们的算法", 960)
                try? pipe.fileHandleForWriting.write(contentsOf: Data(bytes: ctx.data!, count: W * H * 4))
            }
        }
        try? pipe.fileHandleForWriting.close(); video.waitUntilExit()
        try! lines.write(toFile: "\(out)/ours_\(part).jsonl", atomically: true, encoding: .utf8)
        print("第 \(part + 1) 段完成：\(to - from) 帧")
    }
}
