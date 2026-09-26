import CoreMedia
import Foundation
import RecorderCore
import ScreenCaptureKit

/// Connects an `SCStream` to a `SegmentedVideoWriter`. Frames, file rotation and stream state
/// all live on one serial queue; the stream can be stopped and started again (pause/resume)
/// while the writer keeps numbering files within the session.
// State is only touched on `queue`.
final class CaptureEngine: NSObject, SCStreamOutput, SCStreamDelegate, @unchecked Sendable {
    /// Called on the main queue when the stream stops by itself: display disconnected,
    /// permission revoked, sharing stopped from the system menu.
    var onStreamStopped: ((Error) -> Void)?

    private let queue = DispatchQueue(label: "QARecorder.capture", qos: .userInitiated)
    private let writer: SegmentedVideoWriter
    private var stream: SCStream?
    private var tickTimer: DispatchSourceTimer?

    init(writer: SegmentedVideoWriter) {
        self.writer = writer
    }

    static func hostTimeNow() -> CMTime {
        CMClockGetTime(CMClockGetHostTimeClock())
    }

    func startStream(filter: SCContentFilter, configuration: SCStreamConfiguration) async throws {
        let stream = SCStream(filter: filter, configuration: configuration, delegate: self)
        try stream.addStreamOutput(self, type: .screen, sampleHandlerQueue: queue)
        await onQueue {
            // The host clock stands still while the Mac sleeps: re-anchor file timestamps.
            self.writer.setClockReference(hostTime: Self.hostTimeNow(), date: Date())
            self.stream = stream
        }
        do {
            try await stream.startCapture()
        } catch {
            await onQueue { if self.stream === stream { self.stream = nil } }
            throw error
        }
        await onQueue { self.startTicking() }
    }

    /// Stops capturing and closes the current file. Used for pause and for stop.
    func stopStream() async {
        let stream = await onQueue { () -> SCStream? in
            let stream = self.stream
            self.stream = nil
            self.stopTicking()
            self.writer.closeSegment(at: Self.hostTimeNow())
            return stream
        }
        try? await stream?.stopCapture()
    }

    func markBug() async -> SegmentedVideoWriter.BugMark {
        await onQueue { self.writer.markBug(at: Self.hostTimeNow()) }
    }

    /// Waits until every file handed to the encoder is completely written.
    func waitForPendingFiles() async {
        await withCheckedContinuation { continuation in
            queue.async {
                self.writer.notifyWhenIdle(queue: .main) { continuation.resume() }
            }
        }
    }

    // MARK: SCStreamOutput

    func stream(_ stream: SCStream, didOutputSampleBuffer sampleBuffer: CMSampleBuffer, of type: SCStreamOutputType) {
        guard type == .screen, stream === self.stream, sampleBuffer.isValid,
              let attachments = CMSampleBufferGetSampleAttachmentsArray(sampleBuffer, createIfNecessary: false)
                as? [[SCStreamFrameInfo: Any]],
              let rawStatus = attachments.first?[.status] as? Int,
              SCFrameStatus(rawValue: rawStatus) == .complete,
              let pixelBuffer = sampleBuffer.imageBuffer
        else { return }
        writer.append(pixelBuffer, at: sampleBuffer.presentationTimeStamp)
    }

    // MARK: SCStreamDelegate

    func stream(_ stream: SCStream, didStopWithError error: Error) {
        queue.async {
            guard stream === self.stream else { return }
            self.stream = nil
            self.stopTicking()
            self.writer.closeSegment(at: Self.hostTimeNow())
            DispatchQueue.main.async { self.onStreamStopped?(error) }
        }
    }

    // MARK: Private

    private func startTicking() {
        stopTicking()
        let timer = DispatchSource.makeTimerSource(queue: queue)
        timer.schedule(deadline: .now() + .milliseconds(500), repeating: .milliseconds(500))
        timer.setEventHandler { [weak self] in self?.writer.tick(now: Self.hostTimeNow()) }
        timer.resume()
        tickTimer = timer
    }

    private func stopTicking() {
        tickTimer?.cancel()
        tickTimer = nil
    }

    private func onQueue<T>(_ body: @escaping () -> T) async -> T {
        await withCheckedContinuation { continuation in
            queue.async { continuation.resume(returning: body()) }
        }
    }
}

extension SCStreamConfiguration {
    static func make(region: ResolvedRegion, encoder: EncoderSettings, showsCursor: Bool) -> SCStreamConfiguration {
        let configuration = SCStreamConfiguration()
        configuration.sourceRect = region.rect
        configuration.width = encoder.width
        configuration.height = encoder.height
        configuration.minimumFrameInterval = CMTime(value: 1, timescale: CMTimeScale(encoder.fps))
        // The encoder works in YUV 4:2:0 natively; asking for it avoids a conversion per frame.
        configuration.pixelFormat = kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange
        configuration.colorMatrix = CGDisplayStream.yCbCrMatrix_ITU_R_709_2
        configuration.colorSpaceName = CGColorSpace.sRGB
        configuration.showsCursor = showsCursor
        configuration.capturesAudio = false
        // Frames held by the encoder and the "last frame" kept for the next file come from this pool.
        configuration.queueDepth = 8
        return configuration
    }
}
