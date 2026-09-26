import AVFoundation
import Foundation

/// Quality preset exposed in the UI. Expressed as bits per pixel per frame, so the
/// bitrate scales with the size of the recorded region and the frame rate.
public enum QualityPreset: String, CaseIterable, Codable, Sendable {
    case economy
    case standard
    case high

    var bitsPerPixelPerFrame: Double {
        switch self {
        case .economy: 0.03
        case .standard: 0.05
        case .high: 0.09
        }
    }
}

public struct EncoderSettings: Equatable, Sendable {
    public var width: Int
    public var height: Int
    public var fps: Int
    /// Average bitrate target, bits per second.
    public var bitrate: Int
    /// A keyframe costs as much as dozens of regular frames on screen content, so they are rare.
    public var keyframeInterval: Double = 30
    /// The file is written as a fragmented MP4: after a crash everything up to the last fragment stays playable.
    public var fragmentInterval: Double = 5

    public init(width: Int, height: Int, fps: Int, bitrate: Int) {
        self.width = width
        self.height = height
        self.fps = fps
        self.bitrate = bitrate
    }

    public init(width: Int, height: Int, fps: Int, quality: QualityPreset) {
        self.init(width: width, height: height, fps: fps,
                  bitrate: Self.bitrate(width: width, height: height, fps: fps, quality: quality))
    }

    public static func bitrate(width: Int, height: Int, fps: Int, quality: QualityPreset) -> Int {
        let raw = Double(width * height * fps) * quality.bitsPerPixelPerFrame
        return Int(min(max(raw, 150_000), 8_000_000))
    }

    /// Upper estimate of disk usage for an hour of continuous on-screen activity.
    public var megabytesPerHour: Double {
        Double(bitrate) * 3600 / 8 / 1_000_000
    }

    /// Output frame size for a region, clamped to what the H.264 hardware encoder accepts.
    /// Dimensions are even because H.264 stores colour at half resolution.
    public static func frameSize(points: CGSize, pixelsPerPoint: CGFloat) -> (width: Int, height: Int) {
        var width = max(points.width * pixelsPerPoint, 2)
        var height = max(points.height * pixelsPerPoint, 2)
        let (maxWidth, maxHeight): (CGFloat, CGFloat) = width >= height ? (4096, 2304) : (2304, 4096)
        let fit = min(1, maxWidth / width, maxHeight / height)
        width *= fit
        height *= fit
        func even(_ value: CGFloat) -> Int { max(2, Int(value) & ~1) }
        return (even(width), even(height))
    }

    var outputSettings: [String: Any] {
        [
            AVVideoCodecKey: AVVideoCodecType.h264,
            AVVideoWidthKey: width,
            AVVideoHeightKey: height,
            AVVideoColorPropertiesKey: [
                AVVideoColorPrimariesKey: AVVideoColorPrimaries_ITU_R_709_2,
                AVVideoTransferFunctionKey: AVVideoTransferFunction_ITU_R_709_2,
                AVVideoYCbCrMatrixKey: AVVideoYCbCrMatrix_ITU_R_709_2,
            ],
            AVVideoCompressionPropertiesKey: [
                AVVideoAverageBitRateKey: bitrate,
                AVVideoExpectedSourceFrameRateKey: fps,
                AVVideoMaxKeyFrameIntervalKey: max(1, Int(Double(fps) * keyframeInterval)),
                AVVideoMaxKeyFrameIntervalDurationKey: keyframeInterval,
                AVVideoProfileLevelKey: AVVideoProfileLevelH264HighAutoLevel,
                AVVideoH264EntropyModeKey: AVVideoH264EntropyModeCABAC,
                // B-frames break fragmented MP4 as soon as the screen stays still for a couple of
                // seconds (finishWriting fails). They gain little on screen content anyway.
                AVVideoAllowFrameReorderingKey: false,
            ] as [String: Any],
        ]
    }
}
