import Foundation
import Metal
import CoreVideo
import CoreText
import CoreGraphics
import simd

enum ViewMode: Int, CaseIterable {
    case trio = 0, overview, room, stage, sticks, color, depth, infrared, index, cloud
    var title: String {
        switch self {
        case .trio: return "三个火柴人"
        case .overview: return "总览"
        case .room: return "真人拼接 · 同场"
        case .stage: return "真人拼接 · 三联"
        case .sticks: return "骨骼"
        case .color: return "彩色"
        case .depth: return "深度"
        case .infrared: return "红外"
        case .index: return "人体分割"
        case .cloud: return "三维"
        }
    }
}

/// 三维视图的观察角度，鼠标拖动改变。
struct Orbit { var yaw: Float = 0.42, pitch: Float = 0.20, distance: Float = 3.4; var target = SIMD3<Float>(0, -0.15, 2.7) }

struct RenderOptions {
    var mode = ViewMode.trio
    var skeleton = true              // 在画面上叠加火柴人
    var flip = false
    var orbit = Orbit()
    var ratio = Ratio.twoToThree     // 对照实验模式
    var upperIsFirst = true          // 共同 avatar 的上半身由人物一控制
}

/// 把一帧的所有数据画到 1920x1080 画布上。屏幕显示和录制视频用的是同一张画布。
final class ViewRenderer {
    static let W: Float = 1920, H: Float = 1080
    /// 人物一、人物二、其他人的颜色
    static let palette: [SIMD3<Float>] = [[0.25, 0.76, 1.00], [1.00, 0.62, 0.22], [0.45, 0.88, 0.50], [0.86, 0.48, 0.96], [1.00, 0.45, 0.60], [0.93, 0.90, 0.36]]
    private struct Quad { var rect = SIMD4<Float>(), canvas = SIMD4<Float>(), p = SIMD4<Float>(), colors = [SIMD4<Float>](repeating: .zero, count: 7)
        func data() -> [SIMD4<Float>] { [rect, canvas, p] + colors } }
    private struct Stick { var ab: SIMD4<Float>, color: SIMD4<Float>, r: SIMD4<Float> }
    private struct Rect { var x: Float, y: Float, w: Float, h: Float }

    let compositor = Compositor()
    private let gpu = GPU.shared
    private let room: MTLTexture, stage: MTLTexture, depthTex: MTLTexture, irTex: MTLTexture, indexTex: MTLTexture, zbuf: MTLTexture
    private let depthBuf: MTLBuffer, mapBuf: MTLBuffer, indexBuf: MTLBuffer
    private var mapsFor: CalibrationMaps?
    private let pTex, pDepth, pIR, pIndex, pStick, pCloud: MTLRenderPipelineState
    private let zOn: MTLDepthStencilState, zOff: MTLDepthStencilState
    private var labels: [String: MTLTexture] = [:]
    private var pool: CVPixelBufferPool?
    private var irWhite: Float = 4000, depthAt = -10.0, hasDepth = false
    private var avatars: Avatars?, shown = [(Body, Double)?](repeating: nil, count: 2), shownFor = (Ratio.twoToThree, 0)
    private(set) var gpuMs = 0.0

    init() {
        let d = gpu.device
        room = gpu.makeTexture(1920, 1080, .bgra8Unorm); stage = gpu.makeTexture(1920, 1080, .bgra8Unorm)
        func shared(_ f: MTLPixelFormat) -> MTLTexture {
            let t = MTLTextureDescriptor.texture2DDescriptor(pixelFormat: f, width: 512, height: 424, mipmapped: false)
            t.usage = .shaderRead; t.storageMode = .shared
            return d.makeTexture(descriptor: t)!
        }
        depthTex = shared(.r16Uint); irTex = shared(.r16Unorm); indexTex = shared(.r8Uint)
        zbuf = gpu.makeTexture(1920, 1080, .depth32Float, usage: .renderTarget)
        depthBuf = d.makeBuffer(length: K2.depthCount * 2, options: .storageModeShared)!
        mapBuf = d.makeBuffer(length: K2.depthCount * 16, options: .storageModeShared)!
        indexBuf = d.makeBuffer(length: K2.depthCount, options: .storageModeShared)!
        pTex = gpu.render("quadV", "quadTexF", depth: true, blend: true); pDepth = gpu.render("quadV", "depthF", depth: true, blend: false)
        pIR = gpu.render("quadV", "irF", depth: true, blend: false); pIndex = gpu.render("quadV", "indexF", depth: true, blend: false)
        pStick = gpu.render("stickV", "stickF", depth: true, blend: true); pCloud = gpu.render("cloudV", "cloudF", depth: true, blend: false)
        let z = MTLDepthStencilDescriptor()
        zOff = d.makeDepthStencilState(descriptor: z)!
        z.depthCompareFunction = .less; z.isDepthWriteEnabled = true
        zOn = d.makeDepthStencilState(descriptor: z)!
    }

    // MARK: 一帧

    func render(_ f: TrackedFrame, avatars: Avatars? = nil, maps: CalibrationMaps?, options o: RenderOptions) -> CVPixelBuffer {
        let out = canvas()
        self.avatars = avatars; compositor.ratio = o.ratio; compositor.upperIsFirst = o.upperIsFirst
        guard let cb = gpu.queue.makeCommandBuffer(), let (color, k0) = gpu.texture(f.sensor.colorPixels, .bgra8Unorm),
              let (dst, k1) = gpu.texture(out, .bgra8Unorm, usage: [.renderTarget, .shaderRead]) else { return out }
        upload(f, maps)
        compositor.prepare(f, maps: maps, cb)
        let all = o.mode == .overview
        if all || o.mode == .room { compositor.compose(.room, cb, into: room) }
        if o.mode == .stage { compositor.compose(.stage, cb, into: stage) }

        let rp = MTLRenderPassDescriptor()
        rp.colorAttachments[0].texture = dst; rp.colorAttachments[0].loadAction = .clear; rp.colorAttachments[0].storeAction = .store
        rp.colorAttachments[0].clearColor = MTLClearColor(red: 0.03, green: 0.03, blue: 0.035, alpha: 1)
        rp.depthAttachment.texture = zbuf; rp.depthAttachment.loadAction = .clear; rp.depthAttachment.clearDepth = 1; rp.depthAttachment.storeAction = .dontCare
        let e = cb.makeRenderCommandEncoder(descriptor: rp)!
        if all {
            panel(.trio, Rect(x: 0, y: 0, w: 1440, h: 810), e, f, color, maps, o, label: true)
            for (i, m) in [ViewMode.color, .depth, .infrared, .cloud].enumerated() { panel(m, Rect(x: 1440, y: Float(i) * 270, w: 480, h: 270), e, f, color, maps, o, label: true) }
            for (i, m) in [ViewMode.sticks, .index, .room].enumerated() { panel(m, Rect(x: Float(i) * 480, y: 810, w: 480, h: 270), e, f, color, maps, o, label: true) }
        } else {
            panel(o.mode, Rect(x: 0, y: 0, w: 1920, h: 1080), e, f, color, maps, o, label: false)
        }
        e.endEncoding()
        cb.commit(); cb.waitUntilCompleted()
        withExtendedLifetime((k0, k1)) {}
        gpuMs = (cb.gpuEndTime - cb.gpuStartTime) * 1000
        return out
    }

    private func canvas() -> CVPixelBuffer {
        if pool == nil {
            let a: [CFString: Any] = [kCVPixelBufferPixelFormatTypeKey: kCVPixelFormatType_32BGRA, kCVPixelBufferWidthKey: 1920, kCVPixelBufferHeightKey: 1080,
                                      kCVPixelBufferIOSurfacePropertiesKey: [:] as [String: Any], kCVPixelBufferMetalCompatibilityKey: true]
            CVPixelBufferPoolCreate(nil, [kCVPixelBufferPoolMinimumBufferCountKey: 4] as CFDictionary, a as CFDictionary, &pool)
        }
        var pb: CVPixelBuffer?
        CVPixelBufferPoolCreatePixelBuffer(nil, pool!, &pb)
        return pb ?? makeBGRA(1920, 1080)
    }

    private func upload(_ f: TrackedFrame, _ maps: CalibrationMaps?) {
        let region = MTLRegionMake2D(0, 0, 512, 424), now = f.sensor.hostTime
        if f.sensor.depth != nil { depthAt = now }
        hasDepth = now >= depthAt && now - depthAt < 0.3          // 偶尔缺一帧时沿用上一帧，深度和三维画面不闪黑
        if let d = f.sensor.depth {
            d.withUnsafeBytes { depthTex.replace(region: region, mipmapLevel: 0, withBytes: $0.baseAddress!, bytesPerRow: 1024); memcpy(depthBuf.contents(), $0.baseAddress!, $0.count) }
        }
        if let r = f.sensor.ir {
            r.withUnsafeBytes { irTex.replace(region: region, mipmapLevel: 0, withBytes: $0.baseAddress!, bytesPerRow: 1024) }
            var s = stride(from: 0, to: r.count, by: 131).map { r[$0] }; s.sort()
            irWhite += (max(300, Float(s[s.count * 96 / 100])) * 1.15 - irWhite) * 0.1
        }
        if f.bodyIndex.count == K2.depthCount {
            var b = f.bodyIndex
            // 分割图里存的是 0–5 的座位号，显示时换成与火柴人一致的颜色编号
            var lut = [UInt8](repeating: 255, count: 256)
            for (body, c) in ViewRenderer.colorIndices(f.bodies) { lut[body.index] = UInt8(c) }
            for i in b.indices where b[i] != 255 { b[i] = lut[Int(b[i])] }
            b.withUnsafeBytes { indexTex.replace(region: region, mipmapLevel: 0, withBytes: $0.baseAddress!, bytesPerRow: 512); memcpy(indexBuf.contents(), $0.baseAddress!, $0.count) }
        } else if !hasDepth { memset(indexBuf.contents(), 255, K2.depthCount) }
        if let maps, maps !== mapsFor {
            mapsFor = maps
            let p = mapBuf.contents().assumingMemoryBound(to: SIMD4<Float>.self)
            for i in 0..<K2.depthCount { p[i] = SIMD4(maps.rayX[i], maps.rayY[i], maps.mapX[i], maps.mapY[i]) }
        }
    }

    static func colorIndices(_ bodies: [Body]) -> [(Body, Int)] {
        var other = 2
        return bodies.map { b in
            if b.slot >= 0 { return (b, b.slot) }
            defer { other += 1 }
            return (b, min(5, other))
        }
    }

    // MARK: 画面

    private func panel(_ m: ViewMode, _ r: Rect, _ e: MTLRenderCommandEncoder, _ f: TrackedFrame, _ color: MTLTexture, _ maps: CalibrationMaps?, _ o: RenderOptions, label: Bool) {
        let small = r.w < 900
        let depthSpace = m == .depth || m == .infrared || m == .index
        let cw: Float = depthSpace ? 512 : 1920, ch: Float = depthSpace ? 424 : 1080
        let k = min(r.w / cw, r.h / ch), box = Rect(x: r.x + (r.w - cw * k) / 2, y: r.y + (r.h - ch * k) / 2, w: cw * k, h: ch * k)
        var q = Quad()
        q.rect = SIMD4(box.x, box.y, box.x + box.w, box.y + box.h)
        q.canvas = SIMD4(ViewRenderer.W, ViewRenderer.H, o.flip ? 1 : 0, 1)
        q.colors = ViewRenderer.palette.map { SIMD4($0, 1) } + [.zero]
        func scissor(_ b: Rect) { e.setScissorRect(MTLScissorRect(x: Int(b.x), y: Int(b.y), width: Int(b.w), height: Int(b.h))) }
        func quad(_ p: MTLRenderPipelineState, _ t: MTLTexture, _ t2: MTLTexture? = nil) {
            e.setRenderPipelineState(p); e.setDepthStencilState(zOff)
            let d = q.data()
            e.setVertexBytes(d, length: d.count * 16, index: 0); e.setFragmentBytes(d, length: d.count * 16, index: 0)
            e.setFragmentTexture(t, index: 0); e.setFragmentTexture(t2, index: 1)
            e.drawPrimitives(type: .triangleStrip, vertexStart: 0, vertexCount: 4)
        }
        scissor(box)
        var sticks: [Stick] = []
        let people = ViewRenderer.colorIndices(f.bodies)
        let thick: Float = small ? 2.6 : 7
        func place(_ p: SIMD2<Float>) -> SIMD2<Float> { SIMD2(box.x + (o.flip ? cw - p.x : p.x) * k, box.y + p.y * k) }
        let ups = compositor.drivers

        switch m {
        case .overview: return
        case .trio: trio(box, f, o, &sticks)
        case .room, .stage:
            quad(pTex, m == .room ? room : stage)
            if o.skeleton {
                if m == .room {
                    for (b, c) in people { figure(b, c, c, thick, &sticks) { place($0.color) } }
                    if let t = compositor.third { figure(t, ups.0, ups.1, thick, alpha: compositor.opacity, &sticks) { place($0.color) } }
                } else {
                    for i in 0..<2 { if let b = compositor.stageBodies[i] { let s = compositor.stageShift[i]; figure(b, i, i, thick, &sticks) { place($0.color + s) } } }
                    if let t = compositor.third, let u = compositor.lastPlan {
                        let s = SIMD2<Float>(compositor.stageThird - u.place.x, 0)
                        figure(t, ups.0, ups.1, thick, alpha: compositor.opacity, &sticks) { place($0.color + s) }
                    }
                }
            }
        case .color:
            quad(pTex, color)
            if o.skeleton { for (b, c) in people { figure(b, c, c, thick, &sticks) { place($0.color) } } }
        case .sticks:
            for (b, c) in people { figure(b, c, c, thick * 1.25, solid: true, &sticks) { place($0.color) } }
            if let t = compositor.third { figure(t, ups.0, ups.1, thick * 1.25, solid: true, alpha: compositor.opacity, &sticks) { place($0.color) } }
        case .depth, .infrared, .index:
            if hasDepth {
                q.p = m == .infrared ? SIMD4(irWhite, 0, 0, 0) : SIMD4(700, 5200, 0, 0)
                quad(m == .depth ? pDepth : (m == .infrared ? pIR : pIndex), m == .infrared ? irTex : depthTex, indexTex)
                if o.skeleton { for (b, c) in people { figure(b, c, c, thick, &sticks) { place($0.depth) } } }
            }
        case .cloud:
            if let maps, hasDepth { cloud(e, box, f, color, maps, o, people, ups, thick, &sticks) }
        }
        if !sticks.isEmpty {
            e.setRenderPipelineState(pStick); e.setDepthStencilState(zOff)
            var c = SIMD2(ViewRenderer.W, ViewRenderer.H)
            e.setVertexBuffer(gpu.device.makeBuffer(bytes: sticks, length: MemoryLayout<Stick>.stride * sticks.count)!, offset: 0, index: 0)
            e.setVertexBytes(&c, length: 8, index: 1)
            e.drawPrimitives(type: .triangleStrip, vertexStart: 0, vertexCount: 4, instanceCount: sticks.count)
        }
        if label, let t = labelTexture(m.title) {
            q.rect = SIMD4(r.x + 10, r.y + 8, r.x + 10 + Float(t.width), r.y + 8 + Float(t.height)); q.canvas.z = 0
            scissor(r); quad(pTex, t)
        }
    }

    /// 画一个火柴人。上半身与下半身可以用不同颜色（拼接人）。看不见、靠推断的关节画得细而淡。
    private func figure(_ b: Body, _ upper: Int, _ lower: Int, _ w: Float, solid: Bool = false, avatar: Bool = false, alpha: Float = 1, _ out: inout [Stick], _ at: (JointSample) -> SIMD2<Float>) {
        let low: Set<KJoint> = [.HipLeft, .HipRight, .KneeLeft, .KneeRight, .AnkleLeft, .AnkleRight, .FootLeft, .FootRight]
        func color(_ k: KJoint) -> SIMD3<Float> { ViewRenderer.palette[low.contains(k) ? lower : upper] }
        func add(_ a: SIMD2<Float>, _ c: SIMD2<Float>, _ r: Float, _ col: SIMD3<Float>, _ al: Float, ring: Float = 0) {
            guard a.valid, c.valid, abs(a.x) < 9000, abs(c.x) < 9000, abs(a.y) < 9000, abs(c.y) < 9000 else { return }
            out.append(Stick(ab: SIMD4(lowHalf: a, highHalf: c), color: SIMD4(col, al * alpha), r: SIMD4(r, ring, 0, 0)))
        }
        let neck = at(b[.Neck]), head = at(b[.Head])
        if avatar {                                          // avatar 不分看得见、看不见，每根骨头一样粗；头是实心的
            for k in KJoint.allCases where k != .Head {
                guard let p = k.parent, b[k].state != .notTracked, b[p].state != .notTracked else { continue }
                let hand = [KJoint.HandTipLeft, .HandTipRight, .ThumbLeft, .ThumbRight].contains(k)
                add(at(b[p]), at(b[k]), w * (hand ? 0.55 : 1), color(k), 1)
            }
            if b[.Head].state != .notTracked, b[.Neck].state != .notTracked { add(neck, head, w, color(.Head), 1); add(head, head, w * Stage.head / Stage.bone, color(.Head), 1) }
            return
        }
        let radius = max(w * 1.6, simd_length(head - neck) * 0.78)
        for pass in 0..<2 {                                  // 先画深色描边，再画本色，亮背景上也看得清
            let edge: Float = pass == 0 ? (solid ? 0 : w * 0.30) : 0
            if pass == 0 && solid { continue }
            for k in KJoint.allCases {
                guard let p = k.parent, b[k].state != .notTracked, b[p].state != .notTracked else { continue }
                let thin = b[k].state == .inferred || b[p].state == .inferred, hand = [KJoint.HandTipLeft, .HandTipRight, .ThumbLeft, .ThumbRight].contains(k)
                var c = at(b[k])
                if k == .Head, neck.valid, head.valid, simd_length(head - neck) > radius { c = head + simd_normalize(neck - head) * radius } else if k == .Head { continue }
                add(at(b[p]), c, w * (hand ? 0.32 : (thin ? 0.34 : 0.55)) + edge, pass == 0 ? .zero : color(k), pass == 0 ? 0.45 : (thin && !hand ? 0.72 : 1))
            }
            if b[.Head].state != .notTracked { add(head, head, radius + w * 0.3 + edge, pass == 0 ? .zero : color(.Head), pass == 0 ? 0.45 : 1, ring: w * 0.85 + edge * 2) }
        }
        for k in KJoint.allCases where k != .Head && b[k].state == .tracked && ![.HandTipLeft, .HandTipRight, .ThumbLeft, .ThumbRight].contains(k) { add(at(b[k]), at(b[k]), w * 0.62, [1, 1, 1], 0.95) }
        // 手势：张开 = 绿圈，握拳 = 红圈（与 SDK 示例一致）
        for (k, h) in [(KJoint.HandLeft, b.handLeft), (.HandRight, b.handRight)] where (h == .open || h == .closed) && b[k].state != .notTracked {
            add(at(b[k]), at(b[k]), w * 3.4, h == .open ? [0.25, 0.95, 0.40] : [1.0, 0.25, 0.22], 0.9, ring: w * 0.5)
        }
    }

    /// 三个火柴人并排，和 TouchDesigner 里看到的一样
    private func trio(_ box: Rect, _ f: TrackedFrame, _ o: RenderOptions, _ sticks: inout [Stick]) {
        guard let a = avatars else { return }
        let stage = Stage(floor: f.floor), focal = box.w / 2 / tanf(Stage.width / 2 * .pi / 180), mid = SIMD2(box.x + box.w / 2, box.y + box.h / 2)
        func project(_ s: SIMD3<Float>) -> SIMD2<Float> { s.z > 0.5 ? mid + SIMD2(s.x * (o.flip ? -1 : 1), Stage.eye - s.y) * focal / s.z : SIMD2(repeating: .nan) }
        // 舞者被挡住不到半秒时姿势停住，不闪没（发给 TouchDesigner 的也是这样）
        let who = (a.ratio, a.ratio == .oneToTwo ? a.upper : 0)
        if shownFor != who { shownFor = who; shown = [nil, nil] }            // 换了比例，或者 1:2 里换了舞者：不再控制的那个立刻退场
        let now = f.sensor.hostTime
        let own = (0..<2).map { i -> Body? in
            if let b = a.own[i], !b.flat { shown[i] = (b, now); return b }
            return shown[i].flatMap { now >= $0.1 && now - $0.1 < 0.5 ? $0.0 : nil }
        }
        for (b, seat, up, low) in [(own[0], 0, 0, 0), (own[1], 1, 1, 1), (a.shared, 2, a.upper, a.lower)] {
            guard let b, !b.flat, b[.SpineShoulder].position.z > 0.3 else { continue }
            func place(_ p: SIMD3<Float>) -> SIMD3<Float> { stage.level(p) + SIMD3(a.shift[seat].x, 0, a.shift[seat].y + Stage.camera) }
            let c = place(b[.SpineBase].position), r = Stage.bone * focal / max(0.5, c.z)
            // 脚下的影子
            let s = project(SIMD3(c.x - 0.2, 0, c.z)), t = project(SIMD3(c.x + 0.2, 0, c.z))
            if s.valid, t.valid { sticks.append(Stick(ab: SIMD4(lowHalf: s, highHalf: t), color: SIMD4(1, 1, 1, 0.07), r: SIMD4(r * 1.1, 0, 0, 0))) }
            figure(b, up, low, r, avatar: true, &sticks) { project(place($0.position)) }
        }
    }

    private func cloud(_ e: MTLRenderCommandEncoder, _ box: Rect, _ f: TrackedFrame, _ color: MTLTexture, _ maps: CalibrationMaps, _ o: RenderOptions,
                       _ people: [(Body, Int)], _ ups: (Int, Int), _ thick: Float, _ sticks: inout [Stick]) {
        let y = o.orbit.yaw, p = o.orbit.pitch
        let fwd = SIMD3<Float>(sin(y) * cos(p), -sin(p), cos(y) * cos(p)), right = SIMD3<Float>(cos(y), 0, -sin(y)), up = simd_cross(fwd, right)
        let eye = o.orbit.target - fwd * o.orbit.distance, focal = box.h * 1.05
        let mid = SIMD2(box.x + box.w / 2, box.y + box.h / 2)
        func project(_ v: SIMD3<Float>) -> SIMD2<Float> {
            let d = v - eye, z = simd_dot(d, fwd)
            guard z > 0.15 else { return SIMD2(repeating: .nan) }
            return mid + SIMD2(simd_dot(d, right) * (o.flip ? -1 : 1), -simd_dot(d, up)) * focal / z
        }
        // 地面网格：帮助判断远近
        if let g = f.floor, g.y > 0.5 {
            func ground(_ x: Float, _ z: Float) -> SIMD3<Float> { SIMD3(x, -(g.w + g.x * x + g.z * z) / g.y, z) }
            for i in 0...8 {
                let a = Float(i) * 0.5 - 2, b = Float(i) * 0.5 + 0.8
                for (s, t) in [(ground(a, 0.8), ground(a, 4.8)), (ground(-2, b), ground(2, b))] {
                    let q = project(s), r = project(t)
                    if q.valid, r.valid { sticks.append(Stick(ab: SIMD4(lowHalf: q, highHalf: r), color: SIMD4(0.55, 0.60, 0.70, 0.35), r: SIMD4(max(0.6, thick * 0.12), 0, 0, 0))) }
                }
            }
        }
        let c = maps.cal.color; var u = [SIMD4<Float>]()
        u += [SIMD4(right, 0), SIMD4(up, 0), SIMD4(fwd, 0), SIMD4(eye, focal), SIMD4(box.x, box.y, box.x + box.w, box.y + box.h)]
        u += [SIMD4(ViewRenderer.W, ViewRenderer.H, o.flip ? 1 : 0, focal / maps.cal.ir.fx * 1.25), SIMD4(c.fx, c.cx, c.shift_m, 1)]
        u += ViewRenderer.palette.map { SIMD4($0, 1) } + [.zero]
        e.setRenderPipelineState(pCloud); e.setDepthStencilState(zOn)
        e.setVertexBytes(u, length: u.count * 16, index: 0)
        e.setVertexBuffer(depthBuf, offset: 0, index: 1); e.setVertexBuffer(mapBuf, offset: 0, index: 2); e.setVertexBuffer(indexBuf, offset: 0, index: 3)
        e.setVertexTexture(color, index: 0)
        e.drawPrimitives(type: .point, vertexStart: 0, vertexCount: K2.depthCount)
        for (b, i) in people where b[.SpineShoulder].position.z > 0.3 { figure(b, i, i, thick, &sticks) { project($0.position) } }
        // 三维视图画的共同 avatar 就是发给 TouchDesigner 的那一份
        if let a = avatars { if let t = a.shared { figure(t, a.upper, a.lower, thick, &sticks) { project($0.position) } } }
        else if let t = compositor.third, t[.SpineShoulder].position.z > 0.3 { figure(t, ups.0, ups.1, thick, alpha: compositor.opacity, &sticks) { project($0.position) } }
    }

    private func labelTexture(_ s: String) -> MTLTexture? {
        if let t = labels[s] { return t }
        let font = CTFontCreateUIFontForLanguage(.system, 19, "zh-Hans" as CFString)!
        let line = CTLineCreateWithAttributedString(NSAttributedString(string: s, attributes: [NSAttributedString.Key(kCTFontAttributeName as String): font,
            NSAttributedString.Key(kCTForegroundColorAttributeName as String): CGColor(red: 1, green: 1, blue: 1, alpha: 1)]))
        let w = Int(ceil(CTLineGetTypographicBounds(line, nil, nil, nil))) + 20, h = 32
        var px = [UInt8](repeating: 0, count: w * h * 4)
        let ok = px.withUnsafeMutableBytes { b -> Bool in
            guard let c = CGContext(data: b.baseAddress, width: w, height: h, bitsPerComponent: 8, bytesPerRow: w * 4, space: CGColorSpaceCreateDeviceRGB(),
                                    bitmapInfo: CGImageAlphaInfo.premultipliedFirst.rawValue | CGBitmapInfo.byteOrder32Little.rawValue) else { return false }
            c.textPosition = CGPoint(x: 10, y: 9)
            CTLineDraw(line, c)
            return true
        }
        guard ok else { return nil }
        // 文字放在半透明深色圆角底上；纹理用直通 alpha
        for y in 0..<h { for x in 0..<w {
            let i = (y * w + x) * 4, a = Float(px[i + 3]) / 255
            let dx = max(0, max(7 - Float(x), Float(x) - Float(w - 8))), dy = max(0, max(7 - Float(y), Float(y) - Float(h - 8)))
            let bg = clampf(7.5 - (dx * dx + dy * dy).squareRoot(), 0, 1) * 0.55, o = a + bg * (1 - a)
            let v = o > 0 ? UInt8(clampf(a / o * 255, 0, 255)) : 0
            px[i] = v; px[i + 1] = v; px[i + 2] = v; px[i + 3] = UInt8(o * 255)
        } }
        let d = MTLTextureDescriptor.texture2DDescriptor(pixelFormat: .bgra8Unorm, width: w, height: h, mipmapped: false)
        d.usage = .shaderRead; d.storageMode = .shared
        let t = gpu.device.makeTexture(descriptor: d)!
        t.replace(region: MTLRegionMake2D(0, 0, w, h), mipmapLevel: 0, withBytes: px, bytesPerRow: w * 4)
        labels[s] = t
        return t
    }
}
