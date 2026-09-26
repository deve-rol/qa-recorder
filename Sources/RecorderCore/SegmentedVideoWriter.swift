import AVFoundation
import CoreMedia
import CoreVideo
import Foundation

public enum WriterError: LocalizedError {
    case cannotAddInput
    case cannotStart(Error?)
    case appendFailed(Error?)
    case finishFailed(Error?)

    public var errorDescription: String? {
        switch self {
        case .cannotAddInput:
            "Не удалось настроить кодировщик видео."
        case .cannotStart(let error):
            "Не удалось создать видеофайл. \(error?.localizedDescription ?? "")"
        case .appendFailed(let error):
            "Не удалось записать кадр в файл. \(error?.localizedDescription ?? "")"
        case .finishFailed(let error):
            "Не удалось завершить видеофайл. \(error?.localizedDescription ?? "")"
        }
    }
}

/// Writes a continuous stream of frames into consecutive MP4 files of a fixed duration.
///
/// Not thread-safe: call every method from the same serial queue. Times are host-clock
/// timestamps of the frames, as delivered by ScreenCaptureKit.
///
/// ScreenCaptureKit sends a frame only when something on screen changes, so the writer
/// does not rely on frames to cut files: `tick(now:)` closes a segment on time even when the
/// screen is static, and each new file opens with the last known image.
///
/// When the screen goes still, `tick` also repeats the last frame a couple of times: the encoder
/// spends those nearly free frames on sharpening an image that was compressed hard in motion
/// (e.g. text right after scrolling), which otherwise would stay blurry until the next change.
///
/// `markBug(at:)` marks the file with that moment: «_БАГ» at the end of its name and a red
/// Finder tag «Баг». Files keep their regular length; only stopping the recording cuts one short.
public final class SegmentedVideoWriter {
    public struct Configuration {
        public var directory: URL
        public var title: String
        public var encoder: EncoderSettings
        public var segmentDuration: Double
        /// Self-test feeds frames faster than real time: wait for the encoder instead of dropping frames.
        public var waitForEncoder = false
        /// Repeats of the last frame once the screen goes still, one per second.
        public var refinementFrames = 2
        /// A mark this early in a file marks the previous file too: the bug most likely started there.
        public var bugLookback: Double = 30

        public init(directory: URL, title: String, encoder: EncoderSettings, segmentDuration: Double) {
            self.directory = directory
            self.title = title
            self.encoder = encoder
            self.segmentDuration = segmentDuration
        }
    }

    public struct Segment: Sendable {
        public let url: URL
        public let index: Int
        public let duration: Double
        public let bytes: Int64
        public let frames: Int
        public let isBug: Bool
    }

    /// Result of `markBug(at:)`: names the marked files have (or will have once written).
    public struct BugMark: Sendable {
        /// The file being recorded now; it is renamed when it is complete.
        public let currentFile: String?
        /// The previous file: marked when the mark comes early in the current file,
        /// or on its own while the recording is paused.
        public let previousFile: String?

        public var isEmpty: Bool { currentFile == nil && previousFile == nil }
    }

    /// Called on an arbitrary queue once a file is completely written.
    public var onSegmentFinished: ((Segment) -> Void)?
    /// Called on an arbitrary queue. After a failure the writer ignores further frames.
    public var onFailure: ((Error) -> Void)?

    public private(set) var hasFailed = false
    public private(set) var droppedFrames = 0
    public var currentSegmentURL: URL? { current?.url }

    /// Everything except the lock-guarded bug state is touched only on the writer's queue.
    private final class OpenSegment: @unchecked Sendable {
        let url: URL
        let index: Int
        let writer: AVAssetWriter
        let input: AVAssetWriterInput
        let adaptor: AVAssetWriterInputPixelBufferAdaptor
        let start: CMTime
        let end: CMTime
        var lastTime = CMTime.invalid
        var frames = 0

        /// Guards `isBug` and `writtenURL`: the encoder finishes files on its own queue.
        let lock = NSLock()
        var isBug = false
        /// Where the finished file ended up (with the prefix if it was marked in time).
        var writtenURL: URL?

        init(url: URL, index: Int, writer: AVAssetWriter, input: AVAssetWriterInput,
             adaptor: AVAssetWriterInputPixelBufferAdaptor, start: CMTime, end: CMTime) {
            self.url = url
            self.index = index
            self.writer = writer
            self.input = input
            self.adaptor = adaptor
            self.start = start
            self.end = end
        }
    }

    private static let timescale: CMTimeScale = 600
    /// How long `tick` waits past a boundary for late frames before cutting the file itself.
    private static let rotationGrace = CMTime(value: 3, timescale: 10)

    private let config: Configuration
    private let segmentDuration: CMTime
    private let pending = DispatchGroup()
    private var current: OpenSegment?
    /// The last closed file, for a bug mark that comes early in the next one or during a pause.
    private var previous: OpenSegment?
    private var nextIndex = 1
    private var lastFrame: CVPixelBuffer?
    private var lastFrameTime = CMTime.invalid
    private var refinementsDone = 0
    private var reference: (host: CMTime, date: Date)

    public init(configuration: Configuration, referenceHostTime: CMTime, referenceDate: Date = Date()) {
        config = configuration
        segmentDuration = CMTime(seconds: configuration.segmentDuration, preferredTimescale: Self.timescale)
        reference = (referenceHostTime, referenceDate)
    }

    /// Maps host time to wall-clock time for file names. Refresh it after the Mac wakes up:
    /// the host clock stands still during sleep.
    public func setClockReference(hostTime: CMTime, date: Date) {
        reference = (hostTime, date)
    }

    public func append(_ pixelBuffer: CVPixelBuffer, at time: CMTime) {
        guard !hasFailed else { return }
        if current == nil {
            openSegment(at: time, seed: nil, firstFrameAt: time)
        }
        while let segment = current, time >= segment.end {
            rotate(boundary: segment.end, now: time, firstFrameAt: time)
        }
        guard let segment = current else { return }
        write(pixelBuffer, at: time, into: segment)
        lastFrame = pixelBuffer
        lastFrameTime = time
        refinementsDone = 0
    }

    /// Call regularly (twice a second is plenty) so files are cut on time on a static screen.
    public func tick(now: CMTime) {
        guard !hasFailed, let segment = current else { return }
        if now >= segment.end + Self.rotationGrace {
            rotate(boundary: segment.end, now: now, firstFrameAt: nil)
            return
        }
        if let frame = lastFrame, refinementsDone < config.refinementFrames, now < segment.end,
           now - lastFrameTime >= CMTime(value: 1, timescale: 1) {
            write(frame, at: now, into: segment)
            lastFrameTime = now
            refinementsDone += 1
        }
    }

    /// Closes the current file at `time` (pause or stop). The next frame opens a new file.
    public func closeSegment(at time: CMTime) {
        lastFrame = nil
        guard let segment = current else { return }
        current = nil
        finish(segment, at: time)
    }

    /// Marks `time` as the moment of a bug. The file recording it is marked when complete;
    /// its length and the recording are not affected.
    @discardableResult
    public func markBug(at time: CMTime) -> BugMark {
        guard let segment = current else {
            // Paused: the last written file is the one that shows the bug.
            return BugMark(currentFile: nil, previousFile: previous.flatMap(markClosed))
        }
        segment.lock.withLock { segment.isBug = true }
        let previousFile = (time - segment.start).seconds < config.bugLookback ? previous.flatMap(markClosed) : nil
        return BugMark(currentFile: FileNaming.bugFileName(segment.url.lastPathComponent), previousFile: previousFile)
    }

    /// Runs `block` once every file handed to the encoder is fully written.
    public func notifyWhenIdle(queue: DispatchQueue, _ block: @escaping () -> Void) {
        pending.notify(queue: queue, execute: block)
    }

    private func rotate(boundary: CMTime, now: CMTime, firstFrameAt: CMTime?) {
        guard let segment = current else { return }
        current = nil
        finish(segment, at: boundary)
        // The next file starts exactly where the previous one ended. If the process was stalled
        // for longer than a whole segment, start from now instead of producing empty files.
        let start = now - boundary < segmentDuration ? boundary : now
        openSegment(at: start, seed: lastFrame, firstFrameAt: firstFrameAt)
    }

    private func openSegment(at start: CMTime, seed: CVPixelBuffer?, firstFrameAt: CMTime?) {
        let index = nextIndex
        nextIndex += 1
        let date = reference.date.addingTimeInterval((start - reference.host).seconds)
        let url = config.directory.appendingPathComponent(
            FileNaming.segmentFileName(title: config.title, index: index, start: date))
        do {
            let writer = try AVAssetWriter(outputURL: url, fileType: .mp4)
            writer.movieFragmentInterval = CMTime(seconds: config.encoder.fragmentInterval,
                                                  preferredTimescale: Self.timescale)
            let input = AVAssetWriterInput(mediaType: .video, outputSettings: config.encoder.outputSettings)
            input.expectsMediaDataInRealTime = true
            input.mediaTimeScale = Self.timescale
            guard writer.canAdd(input) else { throw WriterError.cannotAddInput }
            writer.add(input)
            let adaptor = AVAssetWriterInputPixelBufferAdaptor(assetWriterInput: input,
                                                               sourcePixelBufferAttributes: nil)
            guard writer.startWriting() else { throw WriterError.cannotStart(writer.error) }
            writer.startSession(atSourceTime: .zero)

            let segment = OpenSegment(url: url, index: index, writer: writer, input: input, adaptor: adaptor,
                                      start: start, end: start + segmentDuration)
            current = segment
            // Open with the image that is on screen right now, unless a fresh frame lands exactly
            // on the boundary and takes its place.
            if let seed, firstFrameAt.map({ relativeTime($0, in: segment) > .zero }) ?? true {
                write(seed, at: start, into: segment)
            }
        } catch {
            fail(error)
        }
    }

    private func write(_ pixelBuffer: CVPixelBuffer, at time: CMTime, into segment: OpenSegment) {
        let t = relativeTime(time, in: segment)
        guard t >= .zero, !segment.lastTime.isValid || t > segment.lastTime else { return }

        let input = segment.input
        if !input.isReadyForMoreMediaData && config.waitForEncoder {
            while !input.isReadyForMoreMediaData && segment.writer.status == .writing {
                usleep(1_000)
            }
        }
        guard input.isReadyForMoreMediaData else {
            droppedFrames += 1
            return
        }
        guard segment.adaptor.append(pixelBuffer, withPresentationTime: t) else {
            fail(WriterError.appendFailed(segment.writer.error))
            return
        }
        segment.lastTime = t
        segment.frames += 1
    }

    private func finish(_ segment: OpenSegment, at time: CMTime) {
        guard segment.frames > 0 else {
            segment.writer.cancelWriting()
            try? FileManager.default.removeItem(at: segment.url)
            return
        }
        previous = segment
        // The last frame stays on screen until the end of the segment.
        let oneFrame = CMTime(value: 1, timescale: CMTimeScale(max(config.encoder.fps, 1)))
        let end = max(relativeTime(time, in: segment), segment.lastTime + oneFrame)
        segment.input.markAsFinished()
        segment.writer.endSession(atSourceTime: end)

        let writer = segment.writer
        let pending = pending
        let onFinished = onSegmentFinished
        let onFailure = onFailure
        pending.enter()
        writer.finishWriting {
            defer { pending.leave() }
            guard writer.status == .completed else {
                onFailure?(WriterError.finishFailed(writer.error))
                return
            }
            let url = segment.lock.withLock {
                let url = segment.isBug ? Self.markFileAsBug(segment.url) : segment.url
                segment.writtenURL = url
                return url
            }
            let bytes = (try? url.resourceValues(forKeys: [.fileSizeKey]).fileSize).map(Int64.init) ?? 0
            onFinished?(Segment(url: url, index: segment.index, duration: end.seconds,
                                bytes: bytes, frames: segment.frames, isBug: url != segment.url))
        }
    }

    /// Marks a file that is already closed; renames it right away if the encoder is done with it,
    /// otherwise the finishing callback does.
    private func markClosed(_ segment: OpenSegment) -> String {
        segment.lock.withLock {
            if !segment.isBug {
                segment.isBug = true
                segment.writtenURL = segment.writtenURL.map(Self.markFileAsBug)
            }
            return FileNaming.bugFileName(segment.url.lastPathComponent)
        }
    }

    /// Renames a written file to its «_БАГ» name and tags it; returns where it ended up.
    private static func markFileAsBug(_ url: URL) -> URL {
        let target = url.deletingLastPathComponent()
            .appendingPathComponent(FileNaming.bugFileName(url.lastPathComponent))
        let result = (try? FileManager.default.moveItem(at: url, to: target)) != nil ? target : url
        FinderTags.add(FinderTags.bug, color: FinderTags.red, to: result)
        return result
    }

    private func fail(_ error: Error) {
        hasFailed = true
        // A failed writer cannot be finished, but fragments already on disk remain playable.
        current = nil
        lastFrame = nil
        onFailure?(error)
    }

    private func relativeTime(_ time: CMTime, in segment: OpenSegment) -> CMTime {
        CMTimeConvertScale(time - segment.start, timescale: Self.timescale, method: .roundTowardZero)
    }
}
