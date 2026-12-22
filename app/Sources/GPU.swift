import Foundation
import Metal
import CoreVideo

/// 共享的 Metal 设备与着色器库。着色器在启动时从源码编译（这台机器没有完整 Xcode）。
final class GPU {
    static let shared = GPU()
    let device: MTLDevice
    let queue: MTLCommandQueue
    let library: MTLLibrary
    private var cache: CVMetalTextureCache!

    private init() {
        guard let d = MTLCreateSystemDefaultDevice(), let q = d.makeCommandQueue() else { fatalError("没有可用的 Metal 显卡") }
        device = d; queue = q
        var source = ""
        for f in ["Synth", "Splice", "Views"] {
            let url = GPU.resources.appendingPathComponent("\(f).metal")
            guard let s = try? String(contentsOf: url, encoding: .utf8) else { continue }
            source += "\n#line 1 \"\(f).metal\"\n" + s
        }
        do { library = try d.makeLibrary(source: source, options: nil) } catch { fatalError("着色器编译失败：\(error)") }
        CVMetalTextureCacheCreate(nil, nil, d, nil, &cache)
    }

    static let resources: URL = {
        if let p = ProcessInfo.processInfo.environment["KINECT_MOCAP_SHADERS"] { return URL(fileURLWithPath: p) }
        return Bundle.main.resourceURL ?? URL(fileURLWithPath: ".")
    }()

    func compute(_ name: String) -> MTLComputePipelineState {
        do { return try device.makeComputePipelineState(function: library.makeFunction(name: name)!) } catch { fatalError("\(name): \(error)") }
    }

    func render(_ v: String, _ f: String, depth: Bool, blend: Bool) -> MTLRenderPipelineState {
        let d = MTLRenderPipelineDescriptor()
        d.vertexFunction = library.makeFunction(name: v); d.fragmentFunction = library.makeFunction(name: f)
        let a = d.colorAttachments[0]!
        a.pixelFormat = .bgra8Unorm
        if blend { a.isBlendingEnabled = true; a.sourceRGBBlendFactor = .sourceAlpha; a.destinationRGBBlendFactor = .oneMinusSourceAlpha; a.sourceAlphaBlendFactor = .one; a.destinationAlphaBlendFactor = .oneMinusSourceAlpha }
        if depth { d.depthAttachmentPixelFormat = .depth32Float }
        do { return try device.makeRenderPipelineState(descriptor: d) } catch { fatalError("\(v): \(error)") }
    }

    /// 把 CVPixelBuffer 零拷贝包成纹理。返回的 CVMetalTexture 必须活到 GPU 用完。
    func texture(_ pb: CVPixelBuffer, _ format: MTLPixelFormat, plane: Int = 0, usage: MTLTextureUsage = [.shaderRead]) -> (MTLTexture, CVMetalTexture)? {
        var t: CVMetalTexture?
        let planar = CVPixelBufferIsPlanar(pb)
        let w = planar ? CVPixelBufferGetWidthOfPlane(pb, plane) : CVPixelBufferGetWidth(pb)
        let h = planar ? CVPixelBufferGetHeightOfPlane(pb, plane) : CVPixelBufferGetHeight(pb)
        let attrs = [kCVMetalTextureUsage: usage.rawValue] as CFDictionary
        guard CVMetalTextureCacheCreateTextureFromImage(nil, cache, pb, attrs, format, w, h, plane, &t) == kCVReturnSuccess,
              let c = t, let m = CVMetalTextureGetTexture(c) else { return nil }
        return (m, c)
    }

    func makeTexture(_ w: Int, _ h: Int, _ f: MTLPixelFormat, mips: Bool = false, usage: MTLTextureUsage = [.shaderRead, .shaderWrite]) -> MTLTexture {
        let d = MTLTextureDescriptor.texture2DDescriptor(pixelFormat: f, width: w, height: h, mipmapped: mips)
        d.usage = usage
        d.storageMode = .private
        return device.makeTexture(descriptor: d)!
    }
}

extension MTLComputeCommandEncoder {
    func run(_ p: MTLComputePipelineState, _ w: Int, _ h: Int) {
        setComputePipelineState(p)
        let tw = p.threadExecutionWidth, th = max(1, p.maxTotalThreadsPerThreadgroup / tw)
        dispatchThreads(MTLSize(width: w, height: h, depth: 1), threadsPerThreadgroup: MTLSize(width: tw, height: min(th, 16), depth: 1))
    }
}
