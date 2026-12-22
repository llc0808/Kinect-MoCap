import Foundation
import CoreVideo

/// libjpeg-turbo 封装。每个线程各用一个实例。
final class JPEGDecoder {
    private let h = tjInitDecompress()
    private var pool: CVPixelBufferPool?
    deinit { if let h { tjDestroy(h) } }

    func decode(_ d: Data) -> CVPixelBuffer? {
        guard let h, !d.isEmpty else { return nil }
        return d.withUnsafeBytes { raw -> CVPixelBuffer? in
            let p = raw.bindMemory(to: UInt8.self).baseAddress!
            var w: Int32 = 0, hgt: Int32 = 0, ss: Int32 = 0, cs: Int32 = 0
            guard tjDecompressHeader3(h, p, UInt(d.count), &w, &hgt, &ss, &cs) == 0, w == 1920, hgt == 1080 else { return nil }
            if pool == nil {
                let a: [CFString: Any] = [kCVPixelBufferPixelFormatTypeKey: kCVPixelFormatType_32BGRA, kCVPixelBufferWidthKey: 1920, kCVPixelBufferHeightKey: 1080,
                                          kCVPixelBufferIOSurfacePropertiesKey: [:] as [String: Any], kCVPixelBufferMetalCompatibilityKey: true]
                CVPixelBufferPoolCreate(nil, nil, a as CFDictionary, &pool)
            }
            var pb: CVPixelBuffer?
            guard CVPixelBufferPoolCreatePixelBuffer(nil, pool!, &pb) == kCVReturnSuccess, let out = pb else { return nil }
            CVPixelBufferLockBaseAddress(out, []); defer { CVPixelBufferUnlockBaseAddress(out, []) }
            let r = tjDecompress2(h, p, UInt(d.count), CVPixelBufferGetBaseAddress(out)!.assumingMemoryBound(to: UInt8.self), 1920,
                                  Int32(CVPixelBufferGetBytesPerRow(out)), 1080, Int32(TJPF_BGRA.rawValue), TJFLAG_FASTDCT)
            // 警告级错误（尾部缺几个字节）仍可显示，致命错误丢弃
            return r == 0 || tjGetErrorCode(h) == Int32(TJERR_WARNING.rawValue) ? out : nil
        }
    }
}

final class JPEGEncoder {
    private let h = tjInitCompress()
    deinit { if let h { tjDestroy(h) } }
    func encode(_ pb: CVPixelBuffer, quality: Int32 = 90) -> Data? {
        guard let h else { return nil }
        CVPixelBufferLockBaseAddress(pb, .readOnly); defer { CVPixelBufferUnlockBaseAddress(pb, .readOnly) }
        var out: UnsafeMutablePointer<UInt8>?, n: UInt = 0
        let r = tjCompress2(h, CVPixelBufferGetBaseAddress(pb)!.assumingMemoryBound(to: UInt8.self), Int32(CVPixelBufferGetWidth(pb)), Int32(CVPixelBufferGetBytesPerRow(pb)),
                            Int32(CVPixelBufferGetHeight(pb)), Int32(TJPF_BGRA.rawValue), &out, &n, Int32(TJSAMP_422.rawValue), quality, TJFLAG_FASTDCT)
        defer { tjFree(out) }
        guard r == 0, let out else { return nil }
        return Data(bytes: out, count: Int(n))
    }
}
