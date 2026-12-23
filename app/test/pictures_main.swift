@testable import Core
import CoreImage
import Foundation

/// 做说明文档里的图：两个虚拟舞者跳舞，把要的时刻、要的画面各存一张 1920×1080 的 PNG。不是测试，由 tools/make-pictures.py 调用。
/// 用法：pictures_main 目录 名字=秒,画面编号[,比例][,nostick][,s] …     比例 0、1、2 = 1:1、1:2、2:3；nostick = 不叠加骨骼；s = 上下互换
@main struct M {
    struct Shot { var name: String, at: Int, mode: ViewMode, ratio = Ratio.twoToThree, stick = true, swap = false }
    static func main() {
        let out = CommandLine.arguments[1], shots: [Shot] = CommandLine.arguments.dropFirst(2).map { a in
            let p = a.split(separator: "=", maxSplits: 1), w = p[1].split(separator: ",").map(String.init)
            var s = Shot(name: String(p[0]), at: Int((Double(w[0])! * 30).rounded()), mode: ViewMode(rawValue: Int(w[1])!)!)
            for x in w.dropFirst(2) { if x == "nostick" { s.stick = false } else if x == "s" { s.swap = true } else { s.ratio = Ratio(rawValue: Int(x)!)! } }
            return s
        }
        let r = SynthRenderer(), t = BodyTracker(), ci = CIContext(); var each: [Int: (AvatarMaker, ViewRenderer)] = [:]      // 每种比例各用一套，从头跟到尾，互不影响
        for s in shots { each[s.ratio.rawValue * 2 + (s.swap ? 1 : 0)] = (AvatarMaker(), ViewRenderer()) }
        for i in 0...(shots.map(\.at).max() ?? 0) {
            autoreleasepool {
                let f = r.render(Float(i) / 30, dancing: true); f.hostTime = Double(i) / 30
                let k = t.process(f, maps: r.maps)
                for (key, (mk, v)) in each {
                    var o = RenderOptions(); o.ratio = Ratio(rawValue: key / 2)!; o.upperIsFirst = key % 2 == 0
                    let a = mk.make(k, o, maps: r.maps)
                    // 提前一秒开始画：真人拼接的第三个人是慢慢淡入的
                    for s in shots where s.at - 30 <= i && i <= s.at && s.ratio == o.ratio && s.swap != o.upperIsFirst {
                        o.mode = s.mode; o.skeleton = s.stick; let p = v.render(k, avatars: a, maps: r.maps, options: o); if i < s.at { continue }
                        try! ci.writePNGRepresentation(of: CIImage(cvPixelBuffer: p), to: URL(fileURLWithPath: "\(out)/\(s.name).png"), format: .RGBA8, colorSpace: CGColorSpace(name: CGColorSpace.sRGB)!)
                    }
                }
            }
        }
    }
}
