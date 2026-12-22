import Foundation
import CoreVideo
import simd

// 传感器固定规格（Kinect v2）
enum K2 {
    static let colorW = 1920, colorH = 1080
    static let depthW = 512, depthH = 424
    static let depthCount = depthW * depthH
    static let maxBodies = 6
}

/// 与微软 Kinect SDK 2.0 的 JointType 顺序、命名完全一致。
enum KJoint: Int, CaseIterable {
    case SpineBase = 0, SpineMid, Neck, Head
    case ShoulderLeft, ElbowLeft, WristLeft, HandLeft
    case ShoulderRight, ElbowRight, WristRight, HandRight
    case HipLeft, KneeLeft, AnkleLeft, FootLeft
    case HipRight, KneeRight, AnkleRight, FootRight
    case SpineShoulder, HandTipLeft, ThumbLeft, HandTipRight, ThumbRight
    var name: String { String(describing: self) }
    static let count = 25
    /// 左右对称的那个关节；中轴关节是它自己。
    var mirror: KJoint {
        switch rawValue { case 4...7, 12...15: return KJoint(rawValue: rawValue + 4)!; case 8...11, 16...19: return KJoint(rawValue: rawValue - 4)!
        case 21, 22: return KJoint(rawValue: rawValue + 2)!; case 23, 24: return KJoint(rawValue: rawValue - 2)!; default: return self }
    }

    /// 骨架层级（父关节），SpineBase 为根。
    var parent: KJoint? {
        switch self {
        case .SpineBase: return nil
        case .SpineMid: return .SpineBase
        case .SpineShoulder: return .SpineMid
        case .Neck: return .SpineShoulder
        case .Head: return .Neck
        case .ShoulderLeft, .ShoulderRight: return .SpineShoulder
        case .ElbowLeft: return .ShoulderLeft
        case .WristLeft: return .ElbowLeft
        case .HandLeft: return .WristLeft
        case .HandTipLeft: return .HandLeft
        case .ThumbLeft: return .WristLeft
        case .ElbowRight: return .ShoulderRight
        case .WristRight: return .ElbowRight
        case .HandRight: return .WristRight
        case .HandTipRight: return .HandRight
        case .ThumbRight: return .WristRight
        case .HipLeft, .HipRight: return .SpineBase
        case .KneeLeft: return .HipLeft
        case .AnkleLeft: return .KneeLeft
        case .FootLeft: return .AnkleLeft
        case .KneeRight: return .HipRight
        case .AnkleRight: return .KneeRight
        case .FootRight: return .AnkleRight
        }
    }
}

/// 与 SDK 的 TrackingState 数值一致。
enum KTracking: Int { case notTracked = 0, inferred = 1, tracked = 2 }
/// 与 SDK 的 HandState 数值一致（本程序只产生 unknown/notTracked/open/closed）。
enum KHand: Int { case unknown = 0, notTracked = 1, open = 2, closed = 3, lasso = 4 }

struct JointSample {
    var position = SIMD3<Float>(repeating: 0)      // 相机空间，米。x 向画面右、y 向上、z 远离传感器
    var color = SIMD2<Float>(repeating: .nan)      // 彩色画面像素
    var depth = SIMD2<Float>(repeating: .nan)      // 深度画面像素
    var orientation = simd_quatf(ix: 0, iy: 0, iz: 0, r: 0)
    var state = KTracking.notTracked
    var confidence: Float = 0
}

struct Body {
    var trackingId: Int = 0
    var slot: Int = -1                 // 0 = 人物一，1 = 人物二，-1 = 其他人
    var index: Int = 0                 // 0–5，同 SDK 的 BodyIndex，人在画面里期间不变
    var instance: Int = 0              // bodyIndex / 遮罩里的编号（1 起），0 = 没有遮罩
    var joints = [JointSample](repeating: JointSample(), count: KJoint.count)
    var handLeft = KHand.unknown, handRight = KHand.unknown
    var handLeftConfidence: Float = 0, handRightConfidence: Float = 0
    var lean = SIMD2<Float>(repeating: 0)
    var clippedEdges = 0               // 1 右 2 左 4 上 8 下，同 SDK FrameEdges
    var confidence: Float = 0
    var face: Float = 0                // 1 = 看得见正脸，-1 = 只看得见后脑，0 = 不确定
    var flat = false                   // 只有画面上的位置，没有三维坐标（深度画面中断，或者没有标定）
    subscript(j: KJoint) -> JointSample {
        get { joints[j.rawValue] }
        set { joints[j.rawValue] = newValue }
    }
}

/// 出厂标定。字段与 libfreenect2 的 IrCameraParams / ColorCameraParams 一一对应。
struct Calibration: Codable {
    struct IR: Codable { var fx, fy, cx, cy, k1, k2, k3, p1, p2: Float }
    struct Color: Codable {
        var fx, fy, cx, cy, shift_d, shift_m: Float
        /// 次序：x3y0 x0y3 x2y1 x1y2 x2y0 x0y2 x1y1 x1y0 x0y1 x0y0
        var mx: [Float]
        var my: [Float]
    }
    var ir: IR
    var color: Color
    var serial = ""
    var firmware = ""
    /// 传感器原始画面左右镜像（Kinect v2 经 libfreenect2 读出时为 true）。
    var mirrored = true
}

/// 一次同步好的传感器画面。彩色必有；深度、红外可能缺失（例如 USB 掉包）。
final class SensorFrame {
    var index = 0
    var hostTime: Double = 0                 // 秒，单调时钟
    var colorPixels: CVPixelBuffer           // 1920x1080 BGRA，IOSurface 支持
    var colorJPEG: Data?                     // 相机原始 JPEG
    var colorTimestamp: UInt32 = 0           // 设备时钟，0.125 ms
    var colorSequence: UInt32 = 0
    var exposure: Float = 0, gain: Float = 0, gamma: Float = 0
    var depth: [UInt16]?                     // 毫米，0 = 无效
    var ir: [UInt16]?
    var depthTimestamp: UInt32 = 0
    var depthSequence: UInt32 = 0
    var cut = false                          // 时间线在这一帧断开（回放跳转、循环回到开头），骨架要重新开始
    var truth: SynthTruth?                   // 只有虚拟场景才有的标准答案
    /// 彩色的时间戳比深度的晚多少秒。两台相机各拍各的，设备时钟单位 0.125 ms。
    var offset: Float { depth == nil || colorTimestamp == 0 || depthTimestamp == 0 ? 0 : clampf(Float(Int32(bitPattern: colorTimestamp &- depthTimestamp)) * 0.000125, -0.05, 0.05) }
    /// 彩色画面里的动作比深度画面里的晚多少秒。时间戳记的是曝光结束，画面平均是半个曝光时间以前的样子；昏暗时曝光 50 多毫秒，不能忽略（用真人录制核对过）。
    var lag: Float { depth == nil || colorTimestamp == 0 || depthTimestamp == 0 ? 0 : offset - min(max(exposure, 0), 70) * 0.0005 }
    init(color: CVPixelBuffer) { colorPixels = color }
}

struct SynthTruth {
    var joints: [[SIMD3<Float>]]             // [人][25]，米，深度相机坐标
    var colorJoints: [[SIMD2<Float>]]        // 彩色像素
}

/// 传感器逐帧元数据，原样来自设备。
struct RawMeta {
    var timestamp: UInt32 = 0, sequence: UInt32 = 0, hostTime = 0.0
    var exposure: Float = 0, gain: Float = 0, gamma: Float = 0
}

/// 录制用的原始数据出口。与显示处理完全分开，处理再忙也不影响录制完整性。
protocol RawSink: AnyObject {
    func color(_ jpeg: Data, _ m: RawMeta)
    func depth(_ depth: [UInt16], _ ir: [UInt16]?, _ m: RawMeta)
}

protocol FrameSource: AnyObject {
    var calibration: Calibration? { get }
    var title: String { get }
    /// 在任意线程回调；接收方必须立刻返回。
    var onFrame: ((SensorFrame) -> Void)? { get set }
    var sink: RawSink? { get set }
    var onStatus: ((SourceStatus) -> Void)? { get set }
    func start()
    func stop()
}

enum SourceStatus: Equatable {
    case connecting(String)
    case running
    case waiting(String)
    case failed(String)
    case ended
}

func hostNow() -> Double { Double(DispatchTime.now().uptimeNanoseconds) * 1e-9 }

/// 两个设备时刻相差多少，单位 0.125 ms。计数器会绕回零，不能直接相减。
func tickGap(_ a: UInt32, _ b: UInt32) -> Int { abs(Int(Int32(bitPattern: a &- b))) }

/// 几个线程都要读写的变量，每次读写都加锁。
@propertyWrapper final class Locked<T> {
    private let lock = NSLock()
    private var value: T
    init(wrappedValue: T) { value = wrappedValue }
    var wrappedValue: T {
        get { lock.lock(); defer { lock.unlock() }; return value }
        set { lock.lock(); let old = value; value = newValue; lock.unlock(); withExtendedLifetime(old) {} }     // 旧值在锁外释放
    }
}

func makeBGRA(_ w: Int, _ h: Int) -> CVPixelBuffer {
    var pb: CVPixelBuffer?
    let attrs: [CFString: Any] = [kCVPixelBufferIOSurfacePropertiesKey: [:] as [String: Any],
                                  kCVPixelBufferMetalCompatibilityKey: true]
    CVPixelBufferCreate(nil, w, h, kCVPixelFormatType_32BGRA, attrs as CFDictionary, &pb)
    return pb!
}
