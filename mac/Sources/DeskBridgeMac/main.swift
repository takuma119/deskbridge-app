import AppKit
import Foundation

// DeskBridge Mac エージェント (M1: 映像のみ LAN 伝送)
// メニューバー常駐アプリ。GUI セッションで起動すること
// (画面収録 TCC 許可とメニューバー表示のため)。
//   open build-app/DeskBridgeMac.app
// 開発時は .build/release/DeskBridgeMac を直接実行してもよいが、
// 画面収録許可は責任プロセス (Terminal 等) に紐付く点に注意。

let arguments = CommandLine.arguments
if arguments.contains("--help") || arguments.contains("-h") {
    print("""
        DeskBridgeMac \(AgentConfig.version) — Mac 画面を LAN 内の Windows へ配信するエージェント
        使い方: DeskBridgeMac [--help] [--version]
          オプションなしでメニューバー常駐として起動します。
          待受: TCP \(AgentConfig.signalingPort) (シグナリング) / UDP \(AgentConfig.discoveryPort) (発見)
        """)
    exit(0)
}
if arguments.contains("--version") {
    print(AgentConfig.version)
    exit(0)
}
if arguments.contains("--selftest-adaptive") {
    // 適応ビットレート制御の自動検証。GUI常駐はしない。
    exit(AdaptiveBitrateSelfTest.run())
}
if arguments.contains("--selftest-security") {
    // M3 セキュリティ（署名/PIN証明/Keychain/DTLS証明書）の自動検証。
    exit(SecuritySelfTest.run())
}
if arguments.contains("--selftest-input") {
    // 入力注入の自動検証 (tools/selftest 参照)。GUI 常駐はしない。
    exit(InputSelfTest.run())
}

let app = NSApplication.shared
app.setActivationPolicy(.accessory)  // Dock に出さない
let delegate = AppDelegate()
app.delegate = delegate
app.run()
