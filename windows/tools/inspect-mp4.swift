// Opens video files with the macOS decoder and reports what a player would see: duration,
// frame size, how many frames really decode. A check of the MP4 writer independent of our own code.
//
//   ./windows/scripts/dotnet.sh run --project windows/src/RecorderSelfTest -- --keep /tmp/qa-videos
//   swift windows/tools/inspect-mp4.swift /tmp/qa-videos/*.mp4
//
// With --cut a file that decodes only up to some point counts as passed (marked ≈): that is
// what a file cut short in the middle of a piece is expected to do.
import AVFoundation
import Foundation

var failed = 0
let allowsCut = CommandLine.arguments.contains("--cut")
for path in CommandLine.arguments.dropFirst() where path != "--cut" {
    let url = URL(fileURLWithPath: path)
    let asset = AVURLAsset(url: url)
    do {
        let duration = try await asset.load(.duration).seconds
        guard let track = try await asset.loadTracks(withMediaType: .video).first else {
            print("✗ \(url.lastPathComponent): нет видеодорожки")
            failed += 1
            continue
        }
        let size = try await track.load(.naturalSize)
        let reader = try AVAssetReader(asset: asset)
        let output = AVAssetReaderTrackOutput(track: track, outputSettings: [
            kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange,
        ])
        reader.add(output)
        reader.startReading()
        var frames = 0
        var last = CMTime.zero
        while let sample = output.copyNextSampleBuffer() {
            if CMSampleBufferGetImageBuffer(sample) != nil {
                frames += 1
                last = sample.presentationTimeStamp
            }
        }
        let partial = allowsCut && reader.status == .failed && frames > 0
        let ok = reader.status == .completed && frames > 0
        if !ok && !partial { failed += 1 }
        print(String(format: "%@ %@: %.3f с, %d×%d, декодировано кадров %d, последний на %.3f с%@",
                     ok ? "✓" : partial ? "≈" : "✗", url.lastPathComponent, duration, Int(size.width), Int(size.height), frames, last.seconds,
                     reader.error.map { " — \($0.localizedDescription)" } ?? ""))
    } catch {
        failed += 1
        print("✗ \(url.lastPathComponent): \(error.localizedDescription)")
    }
}
exit(failed == 0 ? 0 : 1)
