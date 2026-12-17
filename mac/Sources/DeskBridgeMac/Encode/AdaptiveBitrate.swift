import Foundation

/// windows側の受信統計（controlチャネル receiver-stats、約1秒間隔）。
/// REMB/PLIは実機で届かないため、この自前統計が適応制御の入力になる
/// （DESIGN §6.1、§13決定ログ 2026-12-17）。
struct ReceiverStats {
    var receivedFrames: Int
    var droppedFrames: Int
    var staleFrames: Int
    var idrWaitEntries: Int
    var jitterMs: Double
}

/// 適応制御のモード。修正前後を比べられるよう旧制御も残す
/// （windowsツールバーの「適応」選択で切替、receiver-statsで通知）。
enum AdaptiveMode: String {
    /// 旧制御（M4初期）: 下限2Mbps、悪化−30%/深刻−50%、
    /// 良好3回で+10%、jitter単独でも低下する。
    case legacy
    /// 新制御（画質優先）: 解像度に応じた下限（2560×1600で約7Mbps）、
    /// 低下は緩やか（−15%/−30%）、回復は速く（良好2回で+20%）、
    /// jitter単独では下げない（ドロップ等の複合時のみ）。
    case quality

    var label: String { self == .legacy ? "旧" : "新" }
}

/// 適応ビットレート制御（AIMD、DESIGN §6.1）。
///
/// - 静止画面では受信フレーム自体が少ないため、受信fpsの低さや
///   フレーム間隔は悪化判定に使わない（ドロップ系の信号だけを見る）
/// - ビットレートを下げ切っても悪化が続く場合はfps段階
///   （60→30→15）を落とし、回復したら戻す。解像度は変えない
///   （パイプライン再構成で一瞬固まるため。fpsはフレーム間引きで
///   即時反映できる）
struct AdaptiveBitrateController {
    static let maxBitrateBps = AgentConfig.bitrateBps
    static let fpsTiers = [60, 30, 15]

    private(set) var mode: AdaptiveMode = .quality
    private(set) var bitrateBps = AgentConfig.bitrateBps
    private(set) var fpsTierIndex = 0
    private var goodStreak = 0
    private var badStreakAtFloor = 0

    var targetFps: Int { Self.fpsTiers[fpsTierIndex] }

    /// 下限ビットレート。旧制御は固定2Mbps。新制御は画素数比例
    /// （約1.7bit/画素: 2560×1600→約7.0Mbps、1920×1200→約3.9Mbps）で、
    /// 弾幕等の動きの多い画面でもブロックノイズが目立たない水準を守る。
    var minBitrateBps: Int {
        let resolution = AgentConfig.resolution
        return Self.floorBps(
            mode: mode, width: resolution.width, height: resolution.height)
    }

    static func floorBps(mode: AdaptiveMode, width: Int, height: Int) -> Int {
        switch mode {
        case .legacy:
            return 2_000_000
        case .quality:
            return max(3_000_000, width * height * 17 / 10)
        }
    }

    /// Pacing上限の目標値（平均の1.6倍）。libdatachannel C APIには
    /// PacingHandlerのビットレート更新手段がないため、実際の反映は
    /// エンコーダのDataRateLimits（平均の1.5倍/秒、setBitrateで追従）
    /// が担い、この値は統計表示と次回セッション作成時の初期値に使う。
    var pacingTargetBps: Int { bitrateBps * 16 / 10 }

    enum Quality { case good, neutral, bad, severe }

    func classify(_ stats: ReceiverStats) -> Quality {
        let total = stats.receivedFrames + stats.droppedFrames
        // フレーム数が少ない区間（静止画面）は率が暴れるため、
        // IDR待ち・期限切れの有無だけで見る
        let dropRatio = total >= 10
            ? Double(stats.droppedFrames) / Double(total) : 0
        switch mode {
        case .legacy:
            if dropRatio > 0.15 || stats.staleFrames >= 5
                || stats.idrWaitEntries >= 2 || stats.jitterMs > 80 {
                return .severe
            }
            if dropRatio > 0.03 || stats.staleFrames >= 2
                || stats.idrWaitEntries >= 1 || stats.jitterMs > 40 {
                return .bad
            }
            if dropRatio < 0.005 && stats.staleFrames == 0
                && stats.idrWaitEntries == 0 && stats.jitterMs < 20 {
                return .good
            }
            return .neutral
        case .quality:
            // jitter単独では下げない。ドロップ・期限切れ・IDR待ちの
            // いずれかと複合した場合だけ深刻度を上げる
            let lossy = dropRatio > 0.03 || stats.staleFrames >= 2
                || stats.idrWaitEntries >= 1
            if dropRatio > 0.15 || stats.staleFrames >= 5
                || stats.idrWaitEntries >= 2
                || (lossy && stats.jitterMs > 80) {
                return .severe
            }
            if lossy {
                return .bad
            }
            if dropRatio < 0.005 && stats.staleFrames == 0
                && stats.idrWaitEntries == 0 && stats.jitterMs < 40 {
                return .good
            }
            return .neutral
        }
    }

    /// ロス信号（参照フレーム破損の疑い）があるか。IDR要求の判断に使う。
    static func hasLossSignal(_ stats: ReceiverStats) -> Bool {
        let total = stats.receivedFrames + stats.droppedFrames
        let dropRatio = total >= 10
            ? Double(stats.droppedFrames) / Double(total) : 0
        return dropRatio > 0.03 || stats.staleFrames >= 2
            || stats.idrWaitEntries >= 1
    }

    /// モード切替。比較を公平にするため目標を上限へ戻してから始める。
    /// 実際に変わったら true。
    mutating func setMode(_ newMode: AdaptiveMode) -> Bool {
        guard newMode != mode else { return false }
        mode = newMode
        bitrateBps = Self.maxBitrateBps
        fpsTierIndex = 0
        goodStreak = 0
        badStreakAtFloor = 0
        return true
    }

    /// 統計を1件取り込み、設定が変わったら true を返す。
    mutating func ingest(_ stats: ReceiverStats) -> Bool {
        let beforeBitrate = bitrateBps
        let beforeTier = fpsTierIndex
        // 解像度変更等で下限が上がっていたら即座に引き上げる
        if bitrateBps < minBitrateBps {
            bitrateBps = minBitrateBps
        }
        switch classify(stats) {
        case .severe:
            goodStreak = 0
            bitrateBps = max(minBitrateBps,
                             bitrateBps * (mode == .legacy ? 1 : 7)
                                 / (mode == .legacy ? 2 : 10))
            noteBadAtFloor()
        case .bad:
            goodStreak = 0
            bitrateBps = max(minBitrateBps,
                             bitrateBps * (mode == .legacy ? 7 : 85)
                                 / (mode == .legacy ? 10 : 100))
            noteBadAtFloor()
        case .neutral:
            goodStreak = 0
        case .good:
            badStreakAtFloor = 0
            goodStreak += 1
            let needed = mode == .legacy ? 3 : 2
            if goodStreak >= needed {
                goodStreak = 0
                if bitrateBps < Self.maxBitrateBps {
                    bitrateBps = min(
                        Self.maxBitrateBps,
                        bitrateBps * (mode == .legacy ? 11 : 12)
                            / (mode == .legacy ? 10 : 10))
                } else if fpsTierIndex > 0 {
                    // ビットレートが上限まで戻ってからfps段階を戻す
                    fpsTierIndex -= 1
                }
            }
        }
        return bitrateBps != beforeBitrate || fpsTierIndex != beforeTier
    }

    /// 下限付近でも悪化が続く場合にfps段階を落とす。
    private mutating func noteBadAtFloor() {
        guard bitrateBps <= minBitrateBps * 2 else {
            badStreakAtFloor = 0
            return
        }
        badStreakAtFloor += 1
        if badStreakAtFloor >= 3, fpsTierIndex < Self.fpsTiers.count - 1 {
            fpsTierIndex += 1
            badStreakAtFloor = 0
        }
    }

    mutating func reset() {
        let keptMode = mode
        self = AdaptiveBitrateController()
        mode = keptMode
    }
}

/// 適応制御の自動検証（--selftest-adaptive）。GUI・権限不要。
enum AdaptiveBitrateSelfTest {
    static func run() -> Int32 {
        var failures = 0
        func check(_ name: String, _ condition: Bool) {
            print("\(condition ? "PASS" : "FAIL") \(name)")
            if !condition { failures += 1 }
        }
        let good = ReceiverStats(
            receivedFrames: 60, droppedFrames: 0, staleFrames: 0,
            idrWaitEntries: 0, jitterMs: 2)
        let bad = ReceiverStats(
            receivedFrames: 40, droppedFrames: 10, staleFrames: 3,
            idrWaitEntries: 1, jitterMs: 50)
        let severe = ReceiverStats(
            receivedFrames: 10, droppedFrames: 20, staleFrames: 8,
            idrWaitEntries: 3, jitterMs: 120)
        let still = ReceiverStats(
            receivedFrames: 1, droppedFrames: 0, staleFrames: 0,
            idrWaitEntries: 0, jitterMs: 1)
        let jitterOnly = ReceiverStats(
            receivedFrames: 60, droppedFrames: 0, staleFrames: 0,
            idrWaitEntries: 0, jitterMs: 120)

        // 新制御（既定）
        var c = AdaptiveBitrateController()
        check("既定は新制御", c.mode == .quality)
        check("初期値は上限", c.bitrateBps == AdaptiveBitrateController.maxBitrateBps)
        check("新制御の下限は2560×1600で6〜8Mbps",
              (6_000_000...8_000_000).contains(
                AdaptiveBitrateController.floorBps(
                    mode: .quality, width: 2560, height: 1600)))
        _ = c.ingest(bad)
        check("悪化で即低下", c.bitrateBps < AdaptiveBitrateController.maxBitrateBps)
        check("低下は緩やか（−30%以内）",
              c.bitrateBps >= AdaptiveBitrateController.maxBitrateBps * 7 / 10)
        let afterBad = c.bitrateBps
        _ = c.ingest(good)
        check("良好1回では戻さない", c.bitrateBps == afterBad)
        _ = c.ingest(good)
        check("良好2回で段階回復", c.bitrateBps > afterBad)
        var j = AdaptiveBitrateController()
        for _ in 0..<10 { _ = j.ingest(jitterOnly) }
        check("jitter単独では下げない",
              j.bitrateBps == AdaptiveBitrateController.maxBitrateBps)
        for _ in 0..<30 { _ = c.ingest(severe) }
        check("下限で止まる", c.bitrateBps == c.minBitrateBps)
        check("下限でも悪化が続けばfps段階低下", c.targetFps == 15)
        for _ in 0..<300 { _ = c.ingest(good) }
        check("回復で上限へ戻る",
              c.bitrateBps == AdaptiveBitrateController.maxBitrateBps)
        check("回復でfps段階も戻る", c.targetFps == 60)
        var s = AdaptiveBitrateController()
        for _ in 0..<10 { _ = s.ingest(still) }
        check("静止画面を悪化と誤判定しない",
              s.bitrateBps == AdaptiveBitrateController.maxBitrateBps)

        // 旧制御（比較用に温存）
        var old = AdaptiveBitrateController()
        check("旧制御へ切替", old.setMode(.legacy))
        check("切替で上限へ戻る",
              old.bitrateBps == AdaptiveBitrateController.maxBitrateBps)
        check("旧制御の下限は2Mbps", old.minBitrateBps == 2_000_000)
        var oldJitter = AdaptiveBitrateController()
        _ = oldJitter.setMode(.legacy)
        _ = oldJitter.ingest(jitterOnly)
        check("旧制御はjitter単独でも下げる",
              oldJitter.bitrateBps < AdaptiveBitrateController.maxBitrateBps)
        for _ in 0..<30 { _ = old.ingest(severe) }
        check("旧制御は下限2Mbpsまで落ちる", old.bitrateBps == 2_000_000)
        check("同じモードへの切替は無効", !old.setMode(.legacy))
        print(failures == 0 ? "ALL PASS" : "\(failures) FAIL")
        return failures == 0 ? 0 : 1
    }
}
