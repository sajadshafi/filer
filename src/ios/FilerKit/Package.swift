// swift-tools-version: 6.0
import PackageDescription

let package = Package(
    name: "FilerKit",
    platforms: [.iOS(.v17), .macOS(.v14)],
    products: [
        .library(name: "FilerProtocol", targets: ["FilerProtocol"]),
        .library(name: "FilerNetwork", targets: ["FilerNetwork"]),
        .library(name: "FilerTransfer", targets: ["FilerTransfer"]),
    ],
    targets: [
        .target(name: "FilerProtocol"),
        .target(name: "FilerTransfer", dependencies: ["FilerProtocol"]),
        .target(name: "FilerNetwork", dependencies: ["FilerProtocol", "FilerTransfer"]),
        // Runs the iPhone's engine against the real desktop engine in CI. Not part of the app.
        .executableTarget(name: "filer-peer", dependencies: ["FilerProtocol", "FilerNetwork", "FilerTransfer"]),
        .testTarget(name: "FilerProtocolTests", dependencies: ["FilerProtocol"]),
        .testTarget(name: "FilerTransferTests", dependencies: ["FilerProtocol", "FilerTransfer"]),
    ]
)
