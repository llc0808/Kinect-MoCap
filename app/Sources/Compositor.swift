import Foundation
import Metal
import MetalPerformanceShaders
import CoreVideo
import simd

enum SpliceMode: Int { case room = 0, stage = 1, soloForEvaluation = 2 }

/// 把一帧追踪结果渲染成 1920x1080 的最终画面。
final class Compositor {
    private struct ViewU { var mode = SIMD4<Float>(), stage = SIMD4<Float>(), present = SIMD4<Float>() }
    private struct FuseU { var z = SIMD4<Float>(), floor = SIMD4<Float>(), cam = SIMD4<Float>(1081.37, 1081.37, 959.5, 539.5) }

    /// 一个人的抠像资源。
    private final class Person {
        let raw: MTLTexture, fused: [MTLTexture], coef: MTLTexture, matte: MTLTexture, fg: MTLTexture, pants: MTLTexture
        var flip = 0, id = -1, fresh = false
        init(_ g: GPU) {
            let d = MTLTextureDescriptor.texture2DDescriptor(pixelFormat: .r32Float, width: 512, height: 384, mipmapped: false)
            d.usage = .shaderRead; d.storageMode = .shared
            raw = g.device.makeTexture(descriptor: d)!
            fused = [g.makeTexture(480, 270, .r16Float), g.makeTexture(480, 270, .r16Float)]
            coef = g.makeTexture(480, 270, .rgba16Float)
            matte = g.makeTexture(1920, 1080, .r16Float)
            fg = g.makeTexture(960, 540, .rgba16Float, mips: true)
            pants = g.makeTexture(960, 540, .rgba16Float, mips: true)
        }
    }

    let gpu = GPU.shared
    let splicer = Splicer()
    var upperIsFirst = true          // true：人物一出上半身，人物二出下半身
    var ratio = Ratio.twoToThree     // 对照实验模式，决定有没有第三个人、由谁控制
    private(set) var gpuMs = 0.0
    private var people: [Person]
    private let depthTex: MTLTexture, small: MTLTexture
    private let pFuse, pDown, pFg, pPants, pCompose: MTLComputePipelineState
    private let guided: MPSImageGuidedFilter
    /// 一帧准备好的全部合成材料。短暂丢失一个人时整份保留，继续显示并淡出，画面不会闪。
    private struct Scene { var color: CVPixelBuffer; var plan: SpliceU?; var bodies: [Body?]; var ia: Int; var ib: Int; var third: Body?; var time: Double; var ratio: Ratio }
    private var scene: Scene?, live: CVPixelBuffer!
    private var fade: Float = 0, lastTime = 0.0, keep: [CVMetalTexture] = []
    private(set) var stageShift = [SIMD2<Float>](repeating: .zero, count: 2)
    private(set) var stageThird: Float = 0
    /// 当前拼接人的骨骼（彩色画面坐标，同场位置）
    var third: Body? { fade > 0.02 ? scene?.third : nil }
    var opacity: Float { fade }
    var stageBodies: [Body?] { guard let s = scene else { return [nil, nil] }; return (0..<2).map { s.ratio != .oneToTwo || $0 == s.ia ? s.bodies[$0] : nil } }
    /// 第三个人的上、下半身来自哪位舞者
    var drivers: (Int, Int) { scene.map { ($0.ia, $0.ib) } ?? (0, 1) }

    init() {
        people = [Person(gpu), Person(gpu)]
        let d = MTLTextureDescriptor.texture2DDescriptor(pixelFormat: .r16Uint, width: 480, height: 270, mipmapped: false)
        d.usage = .shaderRead; d.storageMode = .shared
        depthTex = gpu.device.makeTexture(descriptor: d)!
        small = gpu.makeTexture(480, 270, .bgra8Unorm)
        pFuse = gpu.compute("maskFuse"); pDown = gpu.compute("downsample4"); pFg = gpu.compute("foreground")
        pPants = gpu.compute("pantsSource"); pCompose = gpu.compute("compose")
        guided = MPSImageGuidedFilter(device: gpu.device, kernelDiameter: 5)
        guided.epsilon = 0.0012
    }

    /// 第一步：规划拼接、更新两个人的抠像。每帧调用一次，之后可以合成任意多个画面。
    func prepare(_ f: TrackedFrame, maps: CalibrationMaps?, _ cb: MTLCommandBuffer) {
        keep = []
        let now = f.sensor.hostTime, again = now == lastTime             // again = 画面停住，同一帧重画
        let dt = Float(clampf(Float(now - lastTime), 0, 0.2)); lastTime = now
        let bodies = [f.slot(0), f.slot(1)]
        var ia = upperIsFirst ? 0 : 1, ib = upperIsFirst ? 1 : 0
        if ratio == .oneToTwo { if bodies[ia] == nil, bodies[ib] != nil { ia = ib }; ib = ia }
        live = f.sensor.colorPixels
        var plan: SpliceU?
        if ratio != .oneToOne, let a = bodies[ia], let b = bodies[ib] { plan = splicer.plan(f, upper: a, lower: b) }
        if let p = plan {
            if scene?.ia != ia || scene?.ratio != ratio || splicer.jumped { fade = 0; splicer.jumped = false }
            fade = again ? 1 : min(1, fade + dt / 0.35)
            scene = Scene(color: live, plan: p, bodies: bodies, ia: ia, ib: ib, third: splicer.body(p, upper: bodies[ia]!, lower: bodies[ib]!, maps: maps), time: now, ratio: ratio)
        } else if let s = scene, s.plan != nil, s.ia == ia, s.ratio == ratio, now - s.time < 0.7, now >= s.time {
            fade = max(0, fade - dt / 0.6)
            return                                        // 沿用上一份材料，抠像和彩色都停在同一刻
        } else {
            fade = 0
            scene = Scene(color: live, plan: nil, bodies: bodies, ia: ia, ib: ib, third: nil, time: now, ratio: ratio)
        }
        guard let (color, k0) = gpu.texture(live, .bgra8Unorm) else { return }
        keep.append(k0)
        let hasDepth = f.sensor.depth != nil
        if hasDepth { f.grid.mm.withUnsafeBytes { depthTex.replace(region: MTLRegionMake2D(0, 0, 480, 270), mipmapLevel: 0, withBytes: $0.baseAddress!, bytesPerRow: 960) } }
        var e = cb.makeComputeCommandEncoder()!
        e.setTexture(color, index: 0); e.setTexture(small, index: 1); e.run(pDown, 480, 270)
        var active: [Int] = []
        for i in 0..<2 {
            guard let m = f.masks[i], let b = bodies[i] else { people[i].fresh = false; continue }
            let p = people[i]
            CVPixelBufferLockBaseAddress(m, .readOnly)
            p.raw.replace(region: MTLRegionMake2D(0, 0, 512, 384), mipmapLevel: 0, withBytes: CVPixelBufferGetBaseAddress(m)!, bytesPerRow: CVPixelBufferGetBytesPerRow(m))
            CVPixelBufferUnlockBaseAddress(m, .readOnly)
            let z = b[.SpineBase].position.z > 0.3 ? b[.SpineBase].position.z : b[.SpineShoulder].position.z
            var u = FuseU(z: SIMD4(z * 1000 - 100, p.id == b.trackingId && p.fresh ? 0.55 : 1, hasDepth && z > 0.3 ? 1 : 0, f.floor == nil ? 0 : 1), floor: f.floor ?? .zero)
            e.setTexture(p.raw, index: 0); e.setTexture(depthTex, index: 1); e.setTexture(p.fused[p.flip], index: 2); e.setTexture(p.fused[1 - p.flip], index: 3)
            e.setBytes(&u, length: MemoryLayout<FuseU>.stride, index: 0); e.run(pFuse, 480, 270)
            p.flip = 1 - p.flip; p.id = b.trackingId; p.fresh = true
            active.append(i)
        }
        e.endEncoding()
        for i in active {
            let p = people[i]
            guided.encodeRegression(to: cb, sourceTexture: p.fused[p.flip], guidanceTexture: small, weightsTexture: nil, destinationCoefficientsTexture: p.coef)
            guided.encodeReconstruction(to: cb, guidanceTexture: color, coefficientsTexture: p.coef, destinationTexture: p.matte)
        }
        guard !active.isEmpty else { return }
        e = cb.makeComputeCommandEncoder()!
        for i in active {
            let p = people[i]
            e.setTexture(color, index: 0); e.setTexture(p.matte, index: 1); e.setTexture(p.fg, index: 2); e.run(pFg, 960, 540)
            if i == ib, ia != ib, var u = plan { e.setTexture(p.pants, index: 2); e.setBytes(&u, length: MemoryLayout<SpliceU>.stride, index: 0); e.run(pPants, 960, 540) }
        }
        e.endEncoding()
        let b = cb.makeBlitCommandEncoder()!
        for i in active { b.generateMipmaps(for: people[i].fg); if i == ib, ia != ib, plan != nil { b.generateMipmaps(for: people[i].pants) } }
        b.endEncoding()
    }

    /// 第二步：合成一个 1920x1080 画面。
    func compose(_ mode: SpliceMode, _ cb: MTLCommandBuffer, into dst: MTLTexture, matte: MTLTexture? = nil) {
        guard let s = scene, let (src, k0) = gpu.texture(s.color, .bgra8Unorm), let (now, k1) = gpu.texture(live, .bgra8Unorm) else { return }
        keep += [k0, k1]
        var u = s.plan ?? SpliceU(), v = ViewU()
        u.place.z = mode == .soloForEvaluation ? 1 : fade
        // 三联画面按 avatar 个数均匀站开
        let both = s.bodies[0] != nil && s.bodies[1] != nil
        let (left, right, middle): (Float, Float, Float) = s.ratio == .twoToThree ? (400, 1520, 960) : (s.ratio == .oneToTwo ? (640, 640, 1280) : (both ? (640, 1280, 0) : (960, 960, 0)))
        stageThird = middle + splicer.nudge - u.origin.z
        if mode != .room { u.place.x = mode == .stage ? stageThird : 960 - u.origin.z }
        v.mode = SIMD4(Float(mode.rawValue), 0, s.plan != nil && u.place.z > 0.003 ? 1 : 0, s.ia == s.ib ? 1 : 0)
        func column(_ i: Int, _ x: Float) -> SIMD2<Float> { SIMD2(x - (s.bodies[i]?[.SpineBase].color.x ?? x), 0) }
        // 原本靠左的人站舞台左边
        let order = (s.bodies[0]?[.SpineBase].color.x ?? 0) <= (s.bodies[1]?[.SpineBase].color.x ?? 1920)
        stageShift = [column(0, order ? left : right), column(1, order ? right : left)]
        v.stage = SIMD4(stageShift[0].x, stageShift[0].y, stageShift[1].x, stageShift[1].y)
        let foot = [KJoint.AnkleLeft, .AnkleRight].compactMap { k in s.bodies[s.ib].map { $0[k].color.y } }.filter { $0.isFinite }.max() ?? 1000
        let shown = stageBodies
        v.present = SIMD4(people[0].fresh && shown[0] != nil ? 1 : 0, people[1].fresh && shown[1] != nil ? 1 : 0, min(1060, foot + 30), 0.42)
        let A = people[s.ia], B = people[s.ib], e = cb.makeComputeCommandEncoder()!
        for (i, t) in [mode == .room ? now : src, src, A.matte, B.matte, A.fg, B.pants, people[0].matte, people[1].matte, people[0].fg, people[1].fg, dst].enumerated() { e.setTexture(t, index: i) }
        e.setTexture(matte, index: 11)
        e.setBytes(&u, length: MemoryLayout<SpliceU>.stride, index: 0); e.setBytes(&v, length: MemoryLayout<ViewU>.stride, index: 1)
        e.run(pCompose, 1920, 1080)
        e.endEncoding()
    }

    var lastPlan: SpliceU? { scene?.plan }

    /// 测试用：单独渲染一个画面。
    func render(_ f: TrackedFrame, _ mode: SpliceMode, maps: CalibrationMaps? = nil, matte: MTLTexture? = nil) -> CVPixelBuffer {
        let out = makeBGRA(1920, 1080), cb = gpu.queue.makeCommandBuffer()!
        let (dst, k) = gpu.texture(out, .bgra8Unorm, usage: [.shaderRead, .shaderWrite])!
        prepare(f, maps: maps, cb); compose(mode, cb, into: dst, matte: matte)
        cb.commit(); cb.waitUntilCompleted(); _ = k
        gpuMs = (cb.gpuEndTime - cb.gpuStartTime) * 1000
        return out
    }
}
