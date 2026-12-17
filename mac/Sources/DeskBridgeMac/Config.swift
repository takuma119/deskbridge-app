import Foundation

/// M1 の固定値とユーザー設定。ポート・プロトコル番号は Windows 側と
/// 合わせる契約値なので、変える場合は両側同時に変えること。
enum AgentConfig {
    /// アプリバージョン (発見応答・hello で名乗る)。
    static let version = "0.1.0"
    /// シグナリング/発見 JSON のプロトコル番号。
    static let protocolVersion = 1
    /// TCP シグナリング待受ポート。
    static let signalingPort: UInt16 = 47100
    /// UDP 発見待受ポート。
    static let discoveryPort: UInt16 = 47101
    /// Bonjour/mDNS サービス種別 (Windows 側 MdnsMessage.ServiceType と
    /// 合わせる契約値。Info.plist の NSBonjourServices にも同じ値を書く)。
    static let bonjourServiceType = "_deskbridge._tcp"

    static let fps = 60
    /// 初期 AverageBitRate (DESIGN §3.2: 初期 25Mbps、適応は M4)。
    static let bitrateBps = 25_000_000
    /// Pacing 上限。平均ビットレートの瞬間バーストを許すため 1.6 倍。
    static let pacingBps = 40_000_000

    /// 選択可能なキャプチャ解像度 (DESIGN §3.1)。
    struct Resolution: Equatable {
        let width: Int
        let height: Int
        var label: String { "\(width)×\(height)" }
    }

    static let smoothResolution = Resolution(width: 1920, height: 1200)
    static let nativeResolution = Resolution(width: 2560, height: 1600)
    static let resolutions = [smoothResolution, nativeResolution]

    private static let resolutionDefaultsKey = "captureResolution"
    /// 既定を2560×1600へ変えた移行を適用済みか (2026-12-17)。
    /// 保存値1920×1200は旧既定が接続時に自動保存されたものと
    /// 本人の明示選択を区別できないため、移行を一度だけ適用して
    /// 新既定へ寄せ、以後は保存値を尊重する。
    private static let resolutionDefaultMigrationKey =
        "captureResolutionDefault2560Applied"

    /// 現在の解像度設定 (既定 2560×1600 = Native)。UserDefaults に永続化。
    static var resolution: Resolution {
        get {
            let defaults = UserDefaults.standard
            if !defaults.bool(forKey: resolutionDefaultMigrationKey) {
                defaults.set(true, forKey: resolutionDefaultMigrationKey)
                defaults.set(
                    "\(nativeResolution.width)x\(nativeResolution.height)",
                    forKey: resolutionDefaultsKey)
                return nativeResolution
            }
            let stored = defaults.string(forKey: resolutionDefaultsKey)
            return resolutions.first { "\($0.width)x\($0.height)" == stored }
                ?? nativeResolution
        }
        set {
            let defaults = UserDefaults.standard
            defaults.set(true, forKey: resolutionDefaultMigrationKey)
            defaults.set(
                "\(newValue.width)x\(newValue.height)", forKey: resolutionDefaultsKey)
        }
    }

    /// Windows 側 CapsLock キーの動作 (DESIGN §13 決定ログ 2026-12-17)。
    /// macOS の「Caps Lock 短押しで入力ソース切替」は物理キーの
    /// flagsChanged + 押下時間判定で動くため、CGEvent の keyDown/keyUp
    /// 合成では再現できない。既定は TIS API で入力ソースを直接切り替える。
    enum CapsLockAction: String {
        /// 短押しで入力ソース切替 (英字⇔ひらがな)、長押しで CapsLock 切替。
        case inputSource
        /// 常に CapsLock 状態の切替 (flagsChanged 合成)。
        case capsLock
    }

    private static let capsLockActionDefaultsKey = "capsLockAction"

    static var capsLockAction: CapsLockAction {
        get {
            CapsLockAction(
                rawValue: UserDefaults.standard.string(
                    forKey: capsLockActionDefaultsKey) ?? "") ?? .inputSource
        }
        set {
            UserDefaults.standard.set(
                newValue.rawValue, forKey: capsLockActionDefaultsKey)
        }
    }

    private static let clamshellDefaultsKey = "clamshellEnabled"

    /// クラムシェル対応 (仮想ディスプレイ + スリープ抑止、DESIGN §16)。
    /// 既定オフ。電源接続が前提。
    static var clamshellEnabled: Bool {
        get { UserDefaults.standard.bool(forKey: clamshellDefaultsKey) }
        set { UserDefaults.standard.set(newValue, forKey: clamshellDefaultsKey) }
    }

    /// 発見応答・hello で名乗る表示名。コンピュータ名を使う。
    static var displayName: String {
        Host.current().localizedName ?? ProcessInfo.processInfo.hostName
    }
}
