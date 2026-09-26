// swift-tools-version:5.10
import PackageDescription

let package = Package(
    name: "QARecorder",
    platforms: [.macOS(.v14)],
    targets: [
        // Recording logic without UI: segmented H.264 writer, file naming, retention.
        .target(name: "RecorderCore"),
        // The menu bar app itself.
        .executableTarget(name: "QARecorder", dependencies: ["RecorderCore"]),
        // Self-check of RecorderCore on synthetic frames (no screen recording permission needed).
        .executableTarget(name: "RecorderSelfTest", dependencies: ["RecorderCore"]),
    ]
)
