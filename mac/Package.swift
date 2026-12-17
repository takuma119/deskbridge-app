// swift-tools-version: 5.9
import Foundation
import PackageDescription

// DeskBridge Mac エージェント (M1: 映像のみ LAN 伝送)
// - デプロイメントターゲット macOS 15.0 (AGENTS.md)
// - libdatachannel v0.25.0 は Mac 実機でソースビルドした dylib をリンクする。
//   既定パス: ~/third_party/libdatachannel/build
//   環境変数 LDC_LIB_DIR で上書き可。
//   開発実行 (swift run / .build/release) は rpath でそのディレクトリを参照し、
//   .app 配布時は make-app.sh が dylib + OpenSSL を Contents/Frameworks へ
//   同梱して install name を @rpath へ書き換える (mac/README.md 参照)。
let ldcLibDir = ProcessInfo.processInfo.environment["LDC_LIB_DIR"]
    ?? "\(NSHomeDirectory())/third_party/libdatachannel/build"

let package = Package(
    name: "DeskBridgeMac",
    platforms: [.macOS("15.0")],
    targets: [
        .systemLibrary(name: "CLibDataChannel", path: "Sources/CLibDataChannel"),
        .executableTarget(
            name: "DeskBridgeMac",
            dependencies: ["CLibDataChannel"],
            linkerSettings: [
                .linkedFramework("AppKit"),
                .linkedFramework("ScreenCaptureKit"),
                .linkedFramework("VideoToolbox"),
                .linkedFramework("CoreMedia"),
                .linkedFramework("CoreVideo"),
                .linkedFramework("CoreGraphics"),
                .linkedFramework("AVFoundation"),
                .linkedFramework("AudioToolbox"),
                .linkedFramework("CryptoKit"),
                .linkedFramework("Security"),
                .unsafeFlags([
                    "-L\(ldcLibDir)", "-ldatachannel",
                    "-Xlinker", "-rpath", "-Xlinker", ldcLibDir,
                    // .app 同梱時 (Contents/MacOS/DeskBridgeMac -> Contents/Frameworks)
                    "-Xlinker", "-rpath", "-Xlinker", "@executable_path/../Frameworks",
                ]),
            ]
        ),
    ]
)
