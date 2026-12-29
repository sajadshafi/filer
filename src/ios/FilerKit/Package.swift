// swift-tools-version: 6.0
import PackageDescription

let package = Package(
    name: "FilerKit",
    platforms: [.iOS(.v17), .macOS(.v14)],
    products: [
        .library(name: "FilerProtocol", targets: ["FilerProtocol"]),
        .library(name: "FilerNetwork", targets: ["FilerNetwork"]),
    ],
    targets: [
        .target(name: "FilerProtocol"),
        .target(name: "FilerNetwork", dependencies: ["FilerProtocol"]),
        .testTarget(name: "FilerProtocolTests", dependencies: ["FilerProtocol"]),
    ]
)
