// swift-tools-version: 6.2
import PackageDescription

let package = Package(
    name: "AgentBridgeAppleCore",
    platforms: [.macOS(.v26), .iOS(.v26)],
    products: [.library(name: "AgentBridgeAppleCore", targets: ["AgentBridgeAppleCore"])],
    targets: [
        .target(name: "AgentBridgeAppleCore"),
        .target(name: "AgentBridgeClientState", dependencies: ["AgentBridgeAppleCore"], path: "State"),
        .testTarget(name: "AgentBridgeClientStateTests", dependencies: ["AgentBridgeClientState", "AgentBridgeAppleCore"]),
        .testTarget(name: "AgentBridgeAppleCoreTests", dependencies: ["AgentBridgeAppleCore"],
                    resources: [.copy("Resources/noise-xx-p256-vectors.json")]),
    ]
)
