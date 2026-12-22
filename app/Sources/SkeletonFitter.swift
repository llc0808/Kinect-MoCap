import Foundation
import simd

/// C++ 骨架核心（app/Core/SkeletonFit.cpp，Mac 与 Windows 共用）的外壳。每个被追踪的人一个。
final class SkeletonFitter {
    private let core = sf_create()!
    deinit { sf_destroy(core) }

    func solve(_ scene: UnsafePointer<SFScene>, _ rays: [SFRay], _ time: Double) -> SFResult? {
        var r = SFResult()
        return sf_solve(core, scene, rays, time, &r) != 0 ? r : nil
    }
}

extension SFResult {
    private func triple<T>(_ t: T, _ i: Int) -> SIMD3<Float> {
        withUnsafeBytes(of: t) { let f = $0.bindMemory(to: Float.self); return SIMD3(f[i * 3], f[i * 3 + 1], f[i * 3 + 2]) }
    }
    func joint(_ i: Int) -> SIMD3<Float> { triple(position, i) }
    func speed(_ i: Int) -> SIMD3<Float> { triple(velocity, i) }
    func tracking(_ i: Int) -> KTracking { withUnsafeBytes(of: state) { KTracking(rawValue: Int($0[i]))! } }
    var lengths: [Float] { withUnsafeBytes(of: length) { Array($0.bindMemory(to: Float.self)) } }
    var girths: [Float] { withUnsafeBytes(of: girth) { Array($0.bindMemory(to: Float.self)) } }
}
