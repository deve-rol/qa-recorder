// Makes the H.264 test stream for RecorderSelfTest: synthetic "screen" frames encoded by the Mac's
// own encoder (High profile, no B-frames, a keyframe every 30 frames), stored the way the Windows
// encoder hands frames over: Annex B, SPS and PPS in front of every keyframe.
//
//   swift windows/tools/make-h264-fixture.swift windows/src/RecorderSelfTest/Fixtures/screen-320x200.h264frames
//
// File format: "QAH264", u16 width, u16 height, u16 frame count, then per frame:
// u32 length, u8 keyframe flag, Annex B bytes (all little-endian).
import CoreMedia
import CoreVideo
import Foundation
import VideoToolbox

let width = 320, height = 200, frameCount = 90
let output = URL(fileURLWithPath: CommandLine.arguments[1])

var frames: [(key: Bool, data: Data)] = []
let startCode = Data([0, 0, 0, 1])

func annexB(_ sample: CMSampleBuffer) -> (Bool, Data)? {
    guard let block = sample.dataBuffer, let format = sample.formatDescription else { return nil }
    let attachments = CMSampleBufferGetSampleAttachmentsArray(sample, createIfNecessary: false) as? [[CFString: Any]]
    let key = !(attachments?.first?[kCMSampleAttachmentKey_NotSync] as? Bool ?? false)
    var data = Data()
    if key {
        var count = 0
        CMVideoFormatDescriptionGetH264ParameterSetAtIndex(format, parameterSetIndex: 0, parameterSetPointerOut: nil,
                                                           parameterSetSizeOut: nil, parameterSetCountOut: &count,
                                                           nalUnitHeaderLengthOut: nil)
        for index in 0..<count {
            var pointer: UnsafePointer<UInt8>?
            var size = 0
            CMVideoFormatDescriptionGetH264ParameterSetAtIndex(format, parameterSetIndex: index,
                                                               parameterSetPointerOut: &pointer, parameterSetSizeOut: &size,
                                                               parameterSetCountOut: nil, nalUnitHeaderLengthOut: nil)
            data.append(startCode)
            data.append(pointer!, count: size)
        }
    }
    let length = CMBlockBufferGetDataLength(block)
    var bytes = [UInt8](repeating: 0, count: length)
    CMBlockBufferCopyDataBytes(block, atOffset: 0, dataLength: length, destination: &bytes)
    var offset = 0
    while offset + 4 <= length {
        let size = Int(bytes[offset]) << 24 | Int(bytes[offset + 1]) << 16 | Int(bytes[offset + 2]) << 8 | Int(bytes[offset + 3])
        data.append(startCode)
        data.append(contentsOf: bytes[(offset + 4)..<(offset + 4 + size)])
        offset += 4 + size
    }
    return (key, data)
}

var session: VTCompressionSession?
VTCompressionSessionCreate(allocator: nil, width: Int32(width), height: Int32(height), codecType: kCMVideoCodecType_H264,
                           encoderSpecification: nil, imageBufferAttributes: nil, compressedDataAllocator: nil,
                           outputCallback: nil, refcon: nil, compressionSessionOut: &session)
let encoder = session!
VTSessionSetProperty(encoder, key: kVTCompressionPropertyKey_ProfileLevel, value: kVTProfileLevel_H264_High_AutoLevel)
VTSessionSetProperty(encoder, key: kVTCompressionPropertyKey_AllowFrameReordering, value: kCFBooleanFalse)
VTSessionSetProperty(encoder, key: kVTCompressionPropertyKey_MaxKeyFrameInterval, value: 30 as CFNumber)
VTSessionSetProperty(encoder, key: kVTCompressionPropertyKey_AverageBitRate, value: 200_000 as CFNumber)
VTSessionSetProperty(encoder, key: kVTCompressionPropertyKey_RealTime, value: kCFBooleanFalse)

for index in 0..<frameCount {
    var buffer: CVPixelBuffer?
    CVPixelBufferCreate(nil, width, height, kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange,
                        [kCVPixelBufferIOSurfacePropertiesKey: [:]] as CFDictionary, &buffer)
    let pixels = buffer!
    CVPixelBufferLockBaseAddress(pixels, [])
    let luma = CVPixelBufferGetBaseAddressOfPlane(pixels, 0)!.assumingMemoryBound(to: UInt8.self)
    let lumaStride = CVPixelBufferGetBytesPerRowOfPlane(pixels, 0)
    for y in 0..<height {
        for x in 0..<width {
            // White page with "text lines" and a block that moves with every frame.
            var value: UInt8 = (y % 20 < 8 && (x / 12 + y / 20) % 3 != 0 && x > 20 && x < width - 20) ? 50 : 235
            if x >= index * 3 && x < index * 3 + 24 && y >= 150 && y < 174 { value = 90 }
            luma[y * lumaStride + x] = value
        }
    }
    let chroma = CVPixelBufferGetBaseAddressOfPlane(pixels, 1)!.assumingMemoryBound(to: UInt8.self)
    let chromaStride = CVPixelBufferGetBytesPerRowOfPlane(pixels, 1)
    for y in 0..<(height / 2) {
        for x in 0..<width { chroma[y * chromaStride + x] = 128 }
    }
    CVPixelBufferUnlockBaseAddress(pixels, [])
    VTCompressionSessionEncodeFrame(encoder, imageBuffer: pixels,
                                    presentationTimeStamp: CMTime(value: CMTimeValue(index), timescale: 10),
                                    duration: .invalid, frameProperties: nil, infoFlagsOut: nil) { status, _, sample in
        guard status == noErr, let sample, let frame = annexB(sample) else { return }
        frames.append((frame.0, frame.1))
    }
}
VTCompressionSessionCompleteFrames(encoder, untilPresentationTimeStamp: .invalid)

func le<T: FixedWidthInteger>(_ value: T) -> Data { withUnsafeBytes(of: value.littleEndian) { Data($0) } }
var file = Data("QAH264".utf8)
file.append(le(UInt16(width)))
file.append(le(UInt16(height)))
file.append(le(UInt16(frames.count)))
for frame in frames {
    file.append(le(UInt32(frame.data.count)))
    file.append(frame.key ? 1 : 0)
    file.append(frame.data)
}
try file.write(to: output)
print("\(frames.count) frames, \(frames.filter(\.key).count) keyframes, \(file.count) bytes → \(output.path)")
