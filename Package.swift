// swift-tools-version:5.10
import PackageDescription

let package = Package(
    name: "Haul",
    platforms: [.macOS(.v13)],
    products: [
        .library(name: "HaulCore", targets: ["HaulCore"]),
        .executable(name: "haul", targets: ["haul"]),
        .executable(name: "HaulApp", targets: ["HaulApp"]),
        .executable(name: "haul-js", targets: ["haul-js"]),
    ],
    targets: [
        .target(name: "HaulCore"),
        .executableTarget(name: "haul", dependencies: ["HaulCore"]),
        .executableTarget(name: "HaulApp", dependencies: ["HaulCore"]),
        // macOS' JavaScript engine as a small program, for yt-dlp's YouTube solver (see YtDlpPlugin).
        .executableTarget(name: "haul-js"),
        // Swift Testing. With only the Command Line Tools: Tests/run-tests.sh (plain `swift test` doesn't find it).
        .testTarget(name: "HaulCoreTests", dependencies: ["HaulCore"], path: "Tests/HaulCoreTests"),
    ]
)
