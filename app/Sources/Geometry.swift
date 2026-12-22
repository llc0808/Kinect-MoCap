import Foundation
import simd

/// 由出厂标定预先算好的查找表：深度像素 <-> 相机空间 <-> 彩色像素。
final class CalibrationMaps {
    let cal: Calibration
    private(set) var rayX: [Float]        // 去畸变后的归一化方向 X/Z
    private(set) var rayY: [Float]        // 图像向下为正
    private(set) var rays: [Float]        // 同上两项交错排列，给骨架核心用
    private(set) var mapX: [Float]        // libfreenect2 depth_to_color_map_x
    private(set) var mapY: [Float]

    init(_ c: Calibration) {
        cal = c
        let n = K2.depthCount
        rayX = [Float](repeating: 0, count: n); rayY = rayX; mapX = rayX; mapY = rayX
        rays = [Float](repeating: 0, count: n * 2)
        let dq: Float = 0.01, cq: Float = 0.002199
        for y in 0..<K2.depthH {
            for x in 0..<K2.depthW {
                let i = y * K2.depthW + x
                // 原始深度像素（带畸变） -> 理想针孔方向，迭代求逆
                let xd = (Float(x) - c.ir.cx) / c.ir.fx, yd = (Float(y) - c.ir.cy) / c.ir.fy
                var u = xd, v = yd
                for _ in 0..<8 {
                    let r2 = u * u + v * v
                    let k = 1 + ((c.ir.k3 * r2 + c.ir.k2) * r2 + c.ir.k1) * r2
                    let tx = 2 * c.ir.p1 * u * v + c.ir.p2 * (r2 + 2 * u * u)
                    let ty = c.ir.p1 * (r2 + 2 * v * v) + 2 * c.ir.p2 * u * v
                    u = (xd - tx) / k; v = (yd - ty) / k
                }
                rayX[i] = u; rayY[i] = v; rays[i * 2] = u; rays[i * 2 + 1] = v
                // 映射公式的输入是去畸变后的像素偏移
                let (rx, ry) = CalibrationMaps.colorMap(c, u * c.ir.fx * dq, v * c.ir.fy * dq, cq)
                mapX[i] = rx; mapY[i] = ry
            }
        }
    }

    private static func colorMap(_ c: Calibration, _ mx: Float, _ my: Float, _ cq: Float) -> (Float, Float) {
        let t: [Float] = [mx * mx * mx, my * my * my, mx * mx * my, my * my * mx, mx * mx, my * my, mx * my, mx, my, 1]
        var wx: Float = 0, wy: Float = 0
        for i in 0..<10 { wx += t[i] * c.color.mx[i]; wy += t[i] * c.color.my[i] }
        return (wx / (c.color.fx * cq) - c.color.shift_m / c.color.shift_d, wy / cq + c.color.cy)
    }

    /// 深度像素 + 毫米 -> 彩色像素
    @inline(__always) func depthToColor(_ i: Int, _ mm: Float) -> SIMD2<Float> {
        SIMD2((mapX[i] + cal.color.shift_m / mm) * cal.color.fx + cal.color.cx, mapY[i])
    }

    /// 深度像素 + 毫米 -> 相机空间米（y 向上）
    @inline(__always) func depthToCamera(_ i: Int, _ mm: Float) -> SIMD3<Float> {
        let z = mm * 0.001
        return SIMD3(rayX[i] * z, -rayY[i] * z, z)
    }

    /// 相机空间 -> 深度像素（含畸变，用于标注与裁剪判断）
    func cameraToDepth(_ p: SIMD3<Float>) -> SIMD2<Float> {
        guard p.z > 0.01 else { return SIMD2(repeating: .nan) }
        let u = p.x / p.z, v = -p.y / p.z, c = cal.ir, r2 = u * u + v * v
        let k = 1 + ((c.k3 * r2 + c.k2) * r2 + c.k1) * r2
        let xd = u * k + 2 * c.p1 * u * v + c.p2 * (r2 + 2 * u * u)
        let yd = v * k + c.p1 * (r2 + 2 * v * v) + 2 * c.p2 * u * v
        return SIMD2(xd * c.fx + c.cx, yd * c.fy + c.cy)
    }

    /// 彩色画面比深度画面宽，左右两边的人深度相机拍不到。
    func depthSees(_ px: SIMD2<Float>) -> Bool { px.x > view.0 && px.x < view.1 }
    private lazy var view: (Float, Float) = (depthToColor(212 * K2.depthW + 14, 2500).x, depthToColor(212 * K2.depthW + 497, 2500).x)

    /// 相机空间 -> 彩色像素
    func cameraToColor(_ p: SIMD3<Float>) -> SIMD2<Float> {
        guard p.z > 0.01 else { return SIMD2(repeating: .nan) }
        let (rx, ry) = CalibrationMaps.colorMap(cal, p.x / p.z * cal.ir.fx * 0.01, -p.y / p.z * cal.ir.fy * 0.01, 0.002199)
        return SIMD2((rx + cal.color.shift_m / (p.z * 1000)) * cal.color.fx + cal.color.cx, ry)
    }

    /// 彩色像素 + 深度（米） -> 相机空间。映射近似可分离，用两步迭代求逆。
    func colorToCamera(_ px: SIMD2<Float>, z: Float) -> SIMD3<Float> {
        var p = SIMD3<Float>((px.x - cal.color.cx) / cal.color.fx * z, -(px.y - cal.color.cy) / cal.color.fy * z, z)
        for _ in 0..<4 {
            let e = px - cameraToColor(p)
            p.x += e.x / cal.color.fx * z
            p.y -= e.y / cal.color.fy * z
        }
        return p
    }

    static let standard = CalibrationMaps(.standard)
}

extension Calibration {
    /// 虚拟场景用的典型 Kinect v2 参数（没有畸变，彩色相机相对深度相机平移 52 mm）。
    static var standard: Calibration {
        let ir = IR(fx: 366, fy: 366, cx: 256, cy: 212, k1: 0, k2: 0, k3: 0, p1: 0, p2: 0)
        let f: Float = 1081.37, q: Float = 0.002199
        let mx1 = f * q / (0.01 * ir.fx)
        return Calibration(ir: ir, color: Color(fx: f, fy: f, cx: 959.5, cy: 539.5, shift_d: 863, shift_m: 52,
            mx: [0, 0, 0, 0, 0, 0, 0, mx1, 0, 52.0 / 863 * f * q],
            my: [0, 0, 0, 0, 0, 0, 0, 0, mx1, 0]), serial: "SYNTHETIC", firmware: "-", mirrored: true)
    }
}

/// 深度图投到彩色画面的 1/4 网格（480x270），保留最近的一层；给关节取深度和前后遮挡判断用。
final class ColorDepthGrid {
    static let w = 480, h = 270, scale: Float = 0.25
    var mm = [UInt16](repeating: 0, count: w * h)
    var from = [Int32](repeating: -1, count: w * h)      // 这一格来自哪个深度像素

    func build(depth: [UInt16], maps: CalibrationMaps) {
        let W = ColorDepthGrid.w, H = ColorDepthGrid.h
        mm.withUnsafeMutableBufferPointer { out in from.withUnsafeMutableBufferPointer { src in
            out.update(repeating: 0); src.update(repeating: -1)
            depth.withUnsafeBufferPointer { d in
                for i in 0..<K2.depthCount where d[i] > 0 {
                    let c = maps.depthToColor(i, Float(d[i])) * ColorDepthGrid.scale
                    guard c.x > -1, c.y > -1, c.x < Float(W), c.y < Float(H) else { continue }
                    let x = Int(c.x), y = Int(c.y)
                    // 深度像素略大于一个网格单元，向右下各补一格避免空洞
                    for yy in max(0, y)...min(H - 1, max(0, y + 1)) {
                        for xx in max(0, x)...min(W - 1, max(0, x + 1)) {
                            let k = yy * W + xx
                            if out[k] == 0 || d[i] < out[k] { out[k] = d[i]; src[k] = Int32(i) }
                        }
                    }
                }
            }
        } }
    }

    /// 在彩色像素附近取稳健深度（毫米）：取较近的四分位，避免取到背景。
    func sample(_ px: SIMD2<Float>, radius: Int = 2, accept: (Int) -> Bool = { _ in true }) -> Float? {
        guard px.x >= 0, px.y >= 0, px.x <= 1920, px.y <= 1080 else { return nil }      // 画面外的点和 NaN 都在这里挡住
        let W = ColorDepthGrid.w, H = ColorDepthGrid.h
        let cx = Int(px.x * ColorDepthGrid.scale), cy = Int(px.y * ColorDepthGrid.scale)
        var v: [UInt16] = []
        for y in max(0, cy - radius)...max(0, min(H - 1, cy + radius)) where y < H {
            for x in max(0, cx - radius)...max(0, min(W - 1, cx + radius)) where x < W {
                let k = y * W + x
                if mm[k] > 0, accept(k) { v.append(mm[k]) }
            }
        }
        guard v.count >= 3 else { return nil }
        v.sort()
        return Float(v[v.count / 4])
    }
}

/// One Euro 滤波：静止时压抖动，快速运动时几乎不加延迟。
struct OneEuro {
    var minCutoff: Float, beta: Float
    var x: Float?, dx: Float = 0
    init(_ minCutoff: Float = 1.5, _ beta: Float = 0.02) { self.minCutoff = minCutoff; self.beta = beta }
    mutating func reset() { x = nil; dx = 0 }
    mutating func filter(_ v: Float, _ dt: Float) -> Float {
        guard let p = x, v.isFinite else { if v.isFinite { x = v }; return v }
        func alpha(_ fc: Float) -> Float { let t = 1 / (2 * Float.pi * fc); return 1 / (1 + t / dt) }
        dx += alpha(1) * ((v - p) / dt - dx)
        let r = p + alpha(minCutoff + beta * abs(dx)) * (v - p)
        x = r
        return r
    }
}

@inline(__always) func mix(_ a: Float, _ b: Float, _ t: Float) -> Float { a + (b - a) * t }
@inline(__always) func clampf(_ v: Float, _ a: Float, _ b: Float) -> Float { min(max(v, a), b) }
@inline(__always) func smooth01(_ a: Float, _ b: Float, _ x: Float) -> Float {
    let t = clampf((x - a) / (b - a), 0, 1); return t * t * (3 - 2 * t)
}
extension SIMD2 where Scalar == Float { var valid: Bool { x.isFinite && y.isFinite } }
