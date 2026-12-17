import AppKit
import ApplicationServices
import Carbon
import CoreGraphics
import Foundation

/// Windows からの入力メッセージを CGEvent として Mac へ注入する (M2)。
///
/// - キー: HID Usage -> CGKeyCode (Keymap.Generated.swift、生成物)。
///   修飾状態は送信側スナップショット (modifiers バイト) と、こちらで
///   追跡する修飾キー押下状態の和集合を CGEvent flags に反映する
/// - マウス: 正規化座標 0〜65535 を対象ディスプレイ (キャプチャ対象と
///   同じ内蔵ディスプレイ優先) のポイント座標へ変換。ボタン押下中の
///   移動は dragged イベント種別を使う。ダブルクリックは clickState で表現
/// - ホイール: Windows 規約 (正 = 上/右) を同符号で CGEvent へ (1ノッチ=3行)。
///   自然スクロール設定との二重反転を避けるための確定仕様。
///   1/120 行単位の端数は蓄積して取りこぼさない
/// - CapsLock (HID 0x39): 通常キーとして注入しない。macOS の短押し
///   入力ソース切替は物理 flagsChanged + 押下時間判定のため keyDown/keyUp
///   合成では発火せず、自前トグル追跡は物理キーボード操作とずれて
///   alphaShift を全イベントに誤って載せる原因になる。既定は短押しで
///   TIS API による入力ソース切替、長押しで CapsLock 切替
///   (AgentConfig.capsLockAction で変更可)。alphaShift は追跡せず
///   注入のたびにシステム状態を読む (物理操作と常に一致させる)
/// - 押しっぱなし防止 (DESIGN §4.3): 切断・release-all・heartbeat
///   3 秒途絶 (ウォッチドッグ) で全キー/全ボタンの解放を注入する
///
/// CGEvent 注入にはアクセシビリティ許可が必要。未許可だとイベントは
/// システムに破棄されるため、状態をログとメニューで明示する。
final class InputInjector {
    // MARK: - アクセシビリティ許可

    /// アクセシビリティ許可 (CGEvent 注入に必須) の有無。
    static var isAccessibilityTrusted: Bool { AXIsProcessTrusted() }

    static var accessibilityStatusLabel: String {
        isAccessibilityTrusted ? "許可あり" : "未許可 (入力注入できません)"
    }

    // MARK: - 状態

    private let lock = NSLock()
    private let eventSource = CGEventSource(stateID: .hidSystemState)

    /// 物理イベントで maskNumericPad が付くキー (矢印・Home/End・
    /// PageUp/Down・ForwardDelete・Help・テンキー)。
    private static let numericPadKeyCodes: Set<UInt16> = [
        0x7B, 0x7C, 0x7D, 0x7E,  // 矢印
        0x73, 0x77, 0x74, 0x79,  // Home/End/PageUp/PageDown
        0x75, 0x72,  // ForwardDelete/Help
        0x52, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5B, 0x5C,
        0x41, 0x43, 0x45, 0x47, 0x4B, 0x4C, 0x4E, 0x51, 0x4A, 0x4D,
    ]
    /// 物理イベントで maskSecondaryFn が付くキー (上記ナビゲーション系
    /// + F1〜F12)。
    private static let functionKeyCodes: Set<UInt16> = numericPadKeyCodes
        .subtracting([
            0x52, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5B, 0x5C,
            0x41, 0x43, 0x45, 0x47, 0x4B, 0x4C, 0x4E, 0x51, 0x4A, 0x4D,
        ])
        .union([
            0x7A, 0x78, 0x63, 0x76, 0x60, 0x61,
            0x62, 0x64, 0x65, 0x6D, 0x67, 0x6F,
        ])

    private var sessionActive = false
    private var targetDisplayID: CGDirectDisplayID = CGMainDisplayID()

    /// 押下中キー (HID Usage)。解放漏れ防止の台帳。
    private var pressedKeys: Set<UInt16> = []
    /// 追跡中の修飾状態 (ModifierBits)。修飾キー自身の押下/解放で更新。
    private var trackedModifiers: UInt8 = 0
    /// CapsLock 押下開始時刻 (短押し/長押し判定用)。nil = 押していない。
    private var capsLockDownUs: Int64?
    /// 入力ソース切替で直前に離れたソース ID (英字⇔ひらがなの往復用)。
    private var previousInputSourceID: String?
    /// CapsLock 長押しとみなす押下時間 (物理 Mac の挙動に合わせる)。
    private static let capsLockLongPressUs: Int64 = 600_000
    /// 押下中マウスボタン (0=left, 1=right, 2=middle, 3=back, 4=forward)。
    private var pressedButtons: Set<UInt8> = []
    private var lastPosition: CGPoint?
    private var lastMoveSeq: UInt32?
    /// ボタンごとの clickState (ダブルクリック表現用)。
    private var clickStateByButton: [UInt8: Int64] = [:]
    private var lastButtonDown: (button: UInt8, timeUs: Int64, position: CGPoint)?
    /// ホイール端数 (行単位)。
    private var wheelRemainderX = 0.0
    private var wheelRemainderY = 0.0
    private var warnedUnknownHids: Set<UInt16> = []
    private var loggedBackForward = false
    private var loggedHorizontalWheel = false

    // heartbeat ウォッチドッグ
    private var watchdogTimer: DispatchSourceTimer?
    private var lastHeartbeatUs: Int64 = 0
    private var heartbeatSeen = false
    private var watchdogFired = false
    /// heartbeat 途絶とみなす時間 (DESIGN §4.3: 3 秒)。
    private static let heartbeatTimeoutUs: Int64 = 3_000_000

    // アクセシビリティ未許可警告の間引き
    private var lastTrustCheckUs: Int64 = 0
    private var cachedTrusted = false
    private var lastTrustWarningUs: Int64 = 0

    // 統計 (ログ用)
    private(set) var injectedKeyCount = 0
    private(set) var injectedButtonCount = 0
    private(set) var injectedMoveCount = 0
    private(set) var injectedWheelCount = 0
    private(set) var releaseAllCount = 0

    var statsSummary: String {
        lock.lock()
        defer { lock.unlock() }
        return "入力注入 key=\(injectedKeyCount) button=\(injectedButtonCount) "
            + "move=\(injectedMoveCount) wheel=\(injectedWheelCount) "
            + "全解放=\(releaseAllCount) 押下中key=\(pressedKeys.count) "
            + "button=\(pressedButtons.count)"
    }

    // MARK: - セッションライフサイクル

    /// セッション開始 (PeerConnection 接続時)。状態初期化と
    /// ウォッチドッグ開始、許可状態の明示を行う。
    func beginSession() {
        lock.lock()
        sessionActive = true
        pressedKeys.removeAll()
        trackedModifiers = 0
        pressedButtons.removeAll()
        lastPosition = nil
        lastMoveSeq = nil
        clickStateByButton.removeAll()
        lastButtonDown = nil
        wheelRemainderX = 0
        wheelRemainderY = 0
        warnedUnknownHids.removeAll()
        loggedBackForward = false
        loggedHorizontalWheel = false
        capsLockDownUs = nil
        lastHeartbeatUs = MonotonicClock.nowUs()
        heartbeatSeen = false
        watchdogFired = false
        lock.unlock()

        refreshTargetDisplay()
        let trusted = Self.isAccessibilityTrusted
        if trusted {
            Log.info("[input] アクセシビリティ許可: あり。入力注入可能")
        } else {
            Log.error("[input] アクセシビリティ許可がありません。入力は注入されません。"
                + "システム設定 > プライバシーとセキュリティ > アクセシビリティ で "
                + "DeskBridgeMac を有効にしてください")
        }
        startWatchdog()
        Log.info("[input] 入力セッション開始 (heartbeat ウォッチドッグ 3 秒)")
    }

    /// セッション終了 (切断時)。押しっぱなし防止のため必ず全解放する。
    func endSession(reason: String) {
        stopWatchdog()
        lock.lock()
        sessionActive = false
        lock.unlock()
        releaseAll(reason: reason)
        Log.info("[input] 入力セッション終了 (\(reason)) \(statsSummary)")
    }

    /// control チャネルの heartbeat 受信。
    func noteHeartbeat() {
        lock.lock()
        lastHeartbeatUs = MonotonicClock.nowUs()
        let first = !heartbeatSeen
        heartbeatSeen = true
        watchdogFired = false
        lock.unlock()
        if first {
            Log.info("[input] heartbeat 受信開始")
        }
    }

    // MARK: - メッセージ処理

    /// input-event / input-move チャネルのバイナリメッセージを処理する。
    /// 未知の種別は無視する (前方互換)。
    func handle(_ data: Data) {
        guard let message = InputMessage.parse(data) else { return }
        switch message {
        case .heartbeat:
            noteHeartbeat()
        case .releaseAll:
            releaseAll(reason: "release-all 受信")
        case .key(let hid, let down, let modifiers):
            injectKey(hidUsage: hid, down: down, modifiers: modifiers)
        case .mouseButton(let button, let down, let x, let y):
            injectMouseButton(button: button, down: down, x: x, y: y)
        case .wheel(let deltaX, let deltaY, let x, let y, let pixelUnit):
            injectWheel(
                deltaX: deltaX, deltaY: deltaY, x: x, y: y, pixelUnit: pixelUnit)
        case .mouseMove(let seq, let x, let y, let buttons):
            injectMouseMove(seq: seq, x: x, y: y, buttons: buttons)
        }
    }

    /// 全キー・全ボタンの解放イベントを注入して状態を初期化する。
    /// 切断・release-all・ウォッチドッグの共通経路。
    func releaseAll(reason: String) {
        lock.lock()
        let keys = pressedKeys
        let buttons = pressedButtons
        let position = lastPosition
        pressedKeys.removeAll()
        pressedButtons.removeAll()
        clickStateByButton.removeAll()
        lastButtonDown = nil
        capsLockDownUs = nil  // 押下中の切断では切替を発火させない
        wheelRemainderX = 0
        wheelRemainderY = 0
        if !keys.isEmpty || !buttons.isEmpty {
            releaseAllCount += 1
        }
        lock.unlock()
        guard !keys.isEmpty || !buttons.isEmpty else {
            lock.lock()
            trackedModifiers = 0
            lock.unlock()
            return
        }
        Log.info("[input] 全解放 (\(reason)): key=\(keys.count) button=\(buttons.count)")

        // 通常キー -> 修飾キーの順に離す (修飾 flags を保ったまま離すため)。
        let sortedKeys = keys.sorted {
            (ModifierBits.bit(forHidUsage: $0) != nil ? 1 : 0)
                < (ModifierBits.bit(forHidUsage: $1) != nil ? 1 : 0)
        }
        for hid in sortedKeys {
            lock.lock()
            if let bit = ModifierBits.bit(forHidUsage: hid) {
                trackedModifiers &= ~bit
            }
            let flags = eventFlags(modifiersByte: 0)
            lock.unlock()
            // CapsLock はキーイベントを注入しない設計のため解放も不要。
            guard hid != 0x39,
                  let macKeyCode = Keymap.macKeyCodeByHid[hid] else { continue }
            if ModifierBits.bit(forHidUsage: hid) != nil {
                postFlagsChangedEvent(macKeyCode: macKeyCode, flags: flags)
            } else {
                postKeyEvent(macKeyCode: macKeyCode, down: false, flags: flags,
                             autorepeat: false)
            }
        }
        lock.lock()
        trackedModifiers = 0
        lock.unlock()

        let releasePosition = position
            ?? CGEvent(source: nil)?.location
            ?? CGPoint(x: 0, y: 0)
        for button in buttons.sorted() {
            postMouseButtonEvent(
                button: button, down: false, position: releasePosition,
                clickState: 1)
        }
    }

    // MARK: - キー注入

    private func injectKey(hidUsage hid: UInt16, down: Bool, modifiers: UInt8) {
        guard let macKeyCode = Keymap.macKeyCodeByHid[hid] else {
            lock.lock()
            let firstWarning = warnedUnknownHids.insert(hid).inserted
            lock.unlock()
            if firstWarning {
                Log.info("[input] 対応表にないキー HID=0x"
                    + String(format: "%02X", hid)
                    + " (\(Keymap.nameByHid[hid] ?? "不明")) を無視")
            }
            return
        }
        warnIfUntrusted()

        // CapsLock は通常キーとして注入しない (クラス説明参照)。
        // 押下時間を測り、解放時に短押し/長押しで動作を分ける。
        if hid == 0x39 {
            lock.lock()
            injectedKeyCount += 1
            if down {
                if capsLockDownUs == nil {  // オートリピートでは再計測しない
                    capsLockDownUs = MonotonicClock.nowUs()
                    pressedKeys.insert(hid)
                }
                lock.unlock()
                return
            }
            let downUs = capsLockDownUs
            capsLockDownUs = nil
            pressedKeys.remove(hid)
            lock.unlock()
            guard let downUs else { return }
            let heldUs = MonotonicClock.nowUs() - downUs
            switch AgentConfig.capsLockAction {
            case .inputSource where heldUs < Self.capsLockLongPressUs:
                switchInputSource()
            case .inputSource, .capsLock:
                toggleCapsLock()
            }
            return
        }

        lock.lock()
        // 修飾キー自身の状態を先に更新する (down では flags に含まれ、
        // up では含まれないのが macOS の通常のイベント列)。
        if let bit = ModifierBits.bit(forHidUsage: hid) {
            if down {
                trackedModifiers |= bit
            } else {
                trackedModifiers &= ~bit
            }
        }
        let autorepeat = down && pressedKeys.contains(hid)
        if down {
            pressedKeys.insert(hid)
        } else {
            pressedKeys.remove(hid)
        }
        let flags = eventFlags(modifiersByte: modifiers)
        injectedKeyCount += 1
        lock.unlock()

        // 修飾キーは物理キーボードと同様 flagsChanged で通知する。
        // keyDown/keyUp で送るとシステムの修飾状態に反映されず、
        // Command/Option が効かない（Control扱いに見える）ことがある。
        if ModifierBits.bit(forHidUsage: hid) != nil {
            postFlagsChangedEvent(macKeyCode: macKeyCode, flags: flags)
            return
        }
        postKeyEvent(
            macKeyCode: macKeyCode, down: down, flags: flags,
            autorepeat: autorepeat)
    }

    private func postFlagsChangedEvent(macKeyCode: UInt16, flags: CGEventFlags) {
        // 空イベントの type 書き換えではなく、キーボードイベントとして
        // 生成してから flagsChanged 化する (keycode/flags が確実に載る形)。
        guard let event = CGEvent(
            keyboardEventSource: eventSource,
            virtualKey: CGKeyCode(macKeyCode), keyDown: true)
        else { return }
        event.type = .flagsChanged
        event.flags = flags
        event.post(tap: .cghidEventTap)
    }

    private func postKeyEvent(
        macKeyCode: UInt16, down: Bool, flags: CGEventFlags, autorepeat: Bool
    ) {
        guard let event = CGEvent(
            keyboardEventSource: eventSource,
            virtualKey: CGKeyCode(macKeyCode), keyDown: down)
        else { return }
        // 矢印・ナビゲーション・Fキーは物理キーボードでは
        // maskNumericPad / maskSecondaryFn 付きで届く。Mission Control 等の
        // システムショートカットは登録修飾値にこれらを含む
        // (実測: Ctrl+↑ = 0xA40000) ため、付けないと一致せず発火しない。
        // Cmd+C 等の通常ショートカットは修飾のみで一致するため影響なし。
        var flags = flags
        if Self.numericPadKeyCodes.contains(macKeyCode) {
            flags.insert(.maskNumericPad)
        }
        if Self.functionKeyCodes.contains(macKeyCode) {
            flags.insert(.maskSecondaryFn)
        }
        event.flags = flags
        if autorepeat {
            event.setIntegerValueField(.keyboardEventAutorepeat, value: 1)
        }
        event.post(tap: .cghidEventTap)
    }

    // MARK: - CapsLock / 入力ソース切替

    /// CapsLock 短押し: 前回の入力ソースへ戻る往復切替 (英字⇔ひらがな)。
    /// 前回が不明・無効なら選択可能なソース一覧の次へ進む。
    private func switchInputSource() {
        let sources = Self.selectableInputSources()
        guard sources.count > 1,
              let current = TISCopyCurrentKeyboardInputSource()?
                .takeRetainedValue(),
              let currentID = Self.inputSourceID(current)
        else {
            Log.error("[input] 入力ソース切替: 選択可能なソースが不足")
            return
        }
        lock.lock()
        let previousID = previousInputSourceID
        lock.unlock()
        // 前回不明時の初回切替先: レイアウト (英字) からは日本語入力モード、
        // 入力モードからは英字レイアウトを優先する (拼音等へ飛ばないため)。
        let currentIsLayout = sources.first { $0.id == currentID }?.isLayout
            ?? true
        let firstTarget = currentIsLayout
            ? sources.first { !$0.isLayout && $0.id.contains("Japanese") }
                ?? sources.first { !$0.isLayout }
            : sources.first { $0.isLayout && $0.id.hasSuffix(".ABC") }
                ?? sources.first { $0.isLayout }
        let target = sources.first { $0.id == previousID && $0.id != currentID }
            ?? firstTarget
            ?? sources.first { $0.id != currentID }
        guard let target else { return }
        let status = TISSelectInputSource(target.source)
        if status == noErr {
            lock.lock()
            previousInputSourceID = currentID
            lock.unlock()
            Log.info("[input] 入力ソース切替: \(currentID) -> \(target.id)")
        } else {
            Log.error("[input] 入力ソース切替失敗 status=\(status) "
                + "\(currentID) -> \(target.id)")
        }
    }

    private struct InputSourceEntry {
        let id: String
        let isLayout: Bool
        let source: TISInputSource
    }

    /// 選択可能なキーボード入力ソース (レイアウト/入力モードのみ。
    /// IME 本体や文字パレット等の非キーボード系は除く)。
    private static func selectableInputSources() -> [InputSourceEntry] {
        guard let list = TISCreateInputSourceList(nil, false)?
            .takeRetainedValue() as? [TISInputSource]
        else { return [] }
        return list.compactMap { source in
            guard tisProperty(source, kTISPropertyInputSourceCategory)
                    == (kTISCategoryKeyboardInputSource as String),
                  tisProperty(source, kTISPropertyInputSourceIsSelectCapable)
                    == true,
                  let type = tisProperty(source, kTISPropertyInputSourceType)
                    as String?,
                  type == (kTISTypeKeyboardLayout as String)
                    || type == (kTISTypeKeyboardInputMode as String),
                  let id = inputSourceID(source)
            else { return nil }
            return InputSourceEntry(
                id: id,
                isLayout: type == (kTISTypeKeyboardLayout as String),
                source: source)
        }
    }

    private static func inputSourceID(_ source: TISInputSource) -> String? {
        tisProperty(source, kTISPropertyInputSourceID) as String?
    }

    private static func tisProperty<T>(
        _ source: TISInputSource, _ key: CFString
    ) -> T? {
        guard let pointer = TISGetInputSourceProperty(source, key)
        else { return nil }
        return Unmanaged<CFTypeRef>.fromOpaque(pointer)
            .takeUnretainedValue() as? T
    }

    /// CapsLock 長押し / capsLock モード: flagsChanged 合成で状態を切り替える。
    /// 物理 CapsLock は keyDown ではなく flagsChanged (alphaShift) で
    /// 通知されるため、同じ形で送る。
    private func toggleCapsLock() {
        guard let event = CGEvent(source: eventSource) else { return }
        event.type = .flagsChanged
        event.setIntegerValueField(.keyboardEventKeycode, value: 0x39)
        let turningOn = !CGEventSource.flagsState(.combinedSessionState)
            .contains(.maskAlphaShift)
        // リモート側で押下中の修飾は維持する (alphaShift は切替後の値で上書き)。
        lock.lock()
        var flags = eventFlags(modifiersByte: 0)
        lock.unlock()
        if turningOn {
            flags.insert(.maskAlphaShift)
        } else {
            flags.remove(.maskAlphaShift)
        }
        event.flags = flags
        event.post(tap: .cghidEventTap)
        Log.info("[input] CapsLock 切替 (flagsChanged alphaShift="
            + "\(flags.contains(.maskAlphaShift) ? "on" : "off"))")
    }

    /// modifiers バイト (送信側スナップショット) と追跡中修飾状態の
    /// 和集合を CGEventFlags にする。左右区別のデバイス依存ビットも付ける。
    /// lock 保持中に呼ぶこと。
    private func eventFlags(modifiersByte: UInt8) -> CGEventFlags {
        let bits = modifiersByte | trackedModifiers
        var raw: UInt64 = 0
        // NX_DEVICEL*KEYMASK / NX_DEVICER*KEYMASK
        if bits & ModifierBits.control != 0 { raw |= 0x0000_0001 }
        if bits & ModifierBits.shift != 0 { raw |= 0x0000_0002 }
        if bits & ModifierBits.rightShift != 0 { raw |= 0x0000_0004 }
        if bits & ModifierBits.command != 0 { raw |= 0x0000_0008 }
        if bits & ModifierBits.rightCommand != 0 { raw |= 0x0000_0010 }
        if bits & ModifierBits.option != 0 { raw |= 0x0000_0020 }
        if bits & ModifierBits.rightOption != 0 { raw |= 0x0000_0040 }
        if bits & ModifierBits.rightControl != 0 { raw |= 0x0000_2000 }
        var flags = CGEventFlags(rawValue: raw)
        if bits & (ModifierBits.shift | ModifierBits.rightShift) != 0 {
            flags.insert(.maskShift)
        }
        if bits & (ModifierBits.control | ModifierBits.rightControl) != 0 {
            flags.insert(.maskControl)
        }
        if bits & (ModifierBits.option | ModifierBits.rightOption) != 0 {
            flags.insert(.maskAlternate)
        }
        if bits & (ModifierBits.command | ModifierBits.rightCommand) != 0 {
            flags.insert(.maskCommand)
        }
        // alphaShift は自前追跡せずシステム状態を読む。物理キーボードで
        // CapsLock を切り替えてもリモート注入とずれない (干渉防止)。
        // 他の修飾はリモート側の状態で上書きし、物理側の押下を持ち込まない。
        if CGEventSource.flagsState(.combinedSessionState)
            .contains(.maskAlphaShift)
        {
            flags.insert(.maskAlphaShift)
        }
        return flags
    }

    // MARK: - マウス注入

    private func injectMouseMove(seq: UInt32, x: UInt16, y: UInt16, buttons: UInt8) {
        lock.lock()
        // 非信頼・順序なしチャネル: 古い移動は捨てる (連番の巡回比較)。
        if let last = lastMoveSeq, Int32(bitPattern: seq &- last) <= 0 {
            lock.unlock()
            return
        }
        lastMoveSeq = seq
        // ボタン状態は自前の台帳を正とし、移動メッセージの bitmask は
        // チャネル間の到着順ずれ (button-down より move が先着) の補完に使う。
        var effectiveButtons = pressedButtons
        for button in UInt8(0)..<5 where buttons & (1 << button) != 0 {
            effectiveButtons.insert(button)
        }
        injectedMoveCount += 1
        lock.unlock()

        let position = point(x: x, y: y)
        lock.lock()
        lastPosition = position
        lock.unlock()
        warnIfUntrusted()

        let type: CGEventType
        let cgButton: CGMouseButton
        if effectiveButtons.contains(0) {
            type = .leftMouseDragged
            cgButton = .left
        } else if effectiveButtons.contains(1) {
            type = .rightMouseDragged
            cgButton = .right
        } else if let other = effectiveButtons.min() {
            type = .otherMouseDragged
            cgButton = CGMouseButton(rawValue: UInt32(other)) ?? .center
        } else {
            type = .mouseMoved
            cgButton = .left
        }
        guard let event = CGEvent(
            mouseEventSource: eventSource, mouseType: type,
            mouseCursorPosition: position, mouseButton: cgButton)
        else { return }
        lock.lock()
        event.flags = eventFlags(modifiersByte: 0)
        lock.unlock()
        event.post(tap: .cghidEventTap)
    }

    private func injectMouseButton(button: UInt8, down: Bool, x: UInt16, y: UInt16) {
        guard button < 5 else {
            Log.info("[input] 未知のマウスボタン \(button) を無視")
            return
        }
        warnIfUntrusted()
        let position = point(x: x, y: y)
        let now = MonotonicClock.nowUs()

        lock.lock()
        lastPosition = position
        var clickState: Int64 = 1
        if down {
            pressedButtons.insert(button)
            // ダブルクリック判定: 同ボタン・間隔内・近傍なら clickState を進める。
            if let last = lastButtonDown, last.button == button,
               Double(now - last.timeUs) / 1_000_000 < NSEvent.doubleClickInterval,
               hypot(position.x - last.position.x, position.y - last.position.y) < 6
            {
                clickState = min((clickStateByButton[button] ?? 1) + 1, 3)
            }
            clickStateByButton[button] = clickState
            lastButtonDown = (button, now, position)
        } else {
            pressedButtons.remove(button)
            clickState = clickStateByButton[button] ?? 1
        }
        injectedButtonCount += 1
        let shouldLog = button >= 3 && !loggedBackForward
        if shouldLog { loggedBackForward = true }
        lock.unlock()
        if shouldLog {
            Log.info("[input] 戻る/進むボタンを注入 button=\(button) down=\(down)")
        }

        postMouseButtonEvent(
            button: button, down: down, position: position, clickState: clickState)
    }

    private func postMouseButtonEvent(
        button: UInt8, down: Bool, position: CGPoint, clickState: Int64
    ) {
        let type: CGEventType
        let cgButton: CGMouseButton
        switch button {
        case 0:
            type = down ? .leftMouseDown : .leftMouseUp
            cgButton = .left
        case 1:
            type = down ? .rightMouseDown : .rightMouseUp
            cgButton = .right
        default:
            type = down ? .otherMouseDown : .otherMouseUp
            cgButton = CGMouseButton(rawValue: UInt32(button)) ?? .center
        }
        guard let event = CGEvent(
            mouseEventSource: eventSource, mouseType: type,
            mouseCursorPosition: position, mouseButton: cgButton)
        else { return }
        event.setIntegerValueField(.mouseEventClickState, value: clickState)
        // 戻る/進む (button 3/4) をアプリが判別できるよう明示する
        event.setIntegerValueField(
            .mouseEventButtonNumber, value: Int64(button))
        lock.lock()
        event.flags = eventFlags(modifiersByte: 0)
        lock.unlock()
        event.post(tap: .cghidEventTap)
    }

    private func injectWheel(
        deltaX: Int16, deltaY: Int16, x: UInt16, y: UInt16, pixelUnit: Bool
    ) {
        warnIfUntrusted()
        let position = point(x: x, y: y)

        // Windows 規約 (正 = 上/右) -> CGEvent も同符号。1ノッチ=3行。
        let wheel1: Int32  // 垂直
        let wheel2: Int32  // 水平
        let units: CGScrollEventUnit
        lock.lock()
        lastPosition = position
        if pixelUnit {
            units = .pixel
            wheel1 = -Int32(deltaY)
            wheel2 = -Int32(deltaX)
        } else {
            units = .line
            // 1/120 行単位の端数を蓄積し、整数行分だけ発行する。
            wheelRemainderY += Double(deltaY) / 120.0 * 3.0
            wheelRemainderX += Double(deltaX) / 120.0 * 3.0
            wheel1 = Int32(wheelRemainderY.rounded(.towardZero))
            wheel2 = Int32(wheelRemainderX.rounded(.towardZero))
            wheelRemainderY -= Double(wheel1)
            wheelRemainderX -= Double(wheel2)
        }
        if wheel1 != 0 || wheel2 != 0 {
            injectedWheelCount += 1
        }
        let flags = eventFlags(modifiersByte: 0)
        let shouldLog = deltaX != 0 && !loggedHorizontalWheel
        if shouldLog { loggedHorizontalWheel = true }
        lock.unlock()
        if shouldLog {
            Log.info("[input] 水平ホイールを注入 deltaX=\(deltaX) wheel2=\(wheel2)")
        }
        guard wheel1 != 0 || wheel2 != 0 else { return }

        guard let event = CGEvent(
            scrollWheelEvent2Source: eventSource, units: units,
            wheelCount: 2, wheel1: wheel1, wheel2: wheel2, wheel3: 0)
        else { return }
        event.location = position
        event.flags = flags
        event.post(tap: .cghidEventTap)
    }

    // MARK: - 座標変換

    /// ディスプレイ構成変化時 (蓋開閉等) に Agent から呼ぶ。
    func refreshTargetDisplayForEnvironmentChange() {
        refreshTargetDisplay()
    }

    /// キャプチャ対象と同じく、クラムシェル時は仮想、それ以外は内蔵優先。
    private func refreshTargetDisplay() {
        var displayIDs = [CGDirectDisplayID](repeating: 0, count: 16)
        var count: UInt32 = 0
        let result = CGGetActiveDisplayList(
            UInt32(displayIDs.count), &displayIDs, &count)
        var chosen = CGMainDisplayID()
        if result == .success, count > 0 {
            let active = Array(displayIDs.prefix(Int(count)))
            let preferredID = ClamshellManager.shared.preferredDisplayID
            chosen = active.first(where: { $0 == preferredID })
                ?? active.first(where: { CGDisplayIsBuiltin($0) != 0 })
                ?? active[0]
        }
        lock.lock()
        targetDisplayID = chosen
        lock.unlock()
        let bounds = CGDisplayBounds(chosen)
        Log.info("[input] 対象ディスプレイ id=\(chosen) "
            + "\(Int(bounds.width))×\(Int(bounds.height))pt "
            + "origin=(\(Int(bounds.origin.x)),\(Int(bounds.origin.y)))")
    }

    /// 正規化座標 0〜65535 -> 対象ディスプレイのポイント座標 (全体座標系)。
    private func point(x: UInt16, y: UInt16) -> CGPoint {
        lock.lock()
        let displayID = targetDisplayID
        lock.unlock()
        var bounds = CGDisplayBounds(displayID)
        if bounds.width <= 0 || bounds.height <= 0 {
            bounds = CGDisplayBounds(CGMainDisplayID())
        }
        let fractionX = Double(x) / 65_535.0
        let fractionY = Double(y) / 65_535.0
        return CGPoint(
            x: bounds.origin.x + fractionX * max(bounds.width - 1, 0),
            y: bounds.origin.y + fractionY * max(bounds.height - 1, 0))
    }

    // MARK: - heartbeat ウォッチドッグ

    private func startWatchdog() {
        stopWatchdog()
        let timer = DispatchSource.makeTimerSource(
            queue: DispatchQueue.global(qos: .utility))
        timer.schedule(deadline: .now() + 0.5, repeating: .milliseconds(500))
        timer.setEventHandler { [weak self] in self?.checkWatchdog() }
        timer.resume()
        lock.lock()
        watchdogTimer = timer
        lock.unlock()
    }

    private func stopWatchdog() {
        lock.lock()
        let timer = watchdogTimer
        watchdogTimer = nil
        lock.unlock()
        timer?.cancel()
    }

    private func checkWatchdog() {
        let now = MonotonicClock.nowUs()
        lock.lock()
        let active = sessionActive
        let silenceUs = now - lastHeartbeatUs
        let seen = heartbeatSeen
        let alreadyFired = watchdogFired
        let hasPressed = !pressedKeys.isEmpty || !pressedButtons.isEmpty
        if active, silenceUs > Self.heartbeatTimeoutUs {
            watchdogFired = true
        }
        lock.unlock()
        guard active, silenceUs > Self.heartbeatTimeoutUs else { return }
        if !alreadyFired {
            Log.error("[input] heartbeat が \(silenceUs / 1_000_000) 秒途絶"
                + (seen ? "" : " (一度も受信なし)")
                + "。押しっぱなし防止のため全解放します")
        }
        // 途絶が続く間に入力が来て再度押された場合も解放し続ける。
        if hasPressed {
            releaseAll(reason: "heartbeat 途絶")
        }
    }

    // MARK: - 許可警告

    /// 未許可のまま注入しようとしたら間引いて警告する (イベント自体は
    /// 投げるがシステムに破棄される)。
    private func warnIfUntrusted() {
        let now = MonotonicClock.nowUs()
        lock.lock()
        if now - lastTrustCheckUs > 1_000_000 {
            lastTrustCheckUs = now
            cachedTrusted = Self.isAccessibilityTrusted
        }
        let trusted = cachedTrusted
        let shouldWarn = !trusted && now - lastTrustWarningUs > 10_000_000
        if shouldWarn {
            lastTrustWarningUs = now
        }
        lock.unlock()
        if shouldWarn {
            Log.error("[input] アクセシビリティ未許可のため入力イベントが"
                + "破棄されています。システム設定 > プライバシーとセキュリティ > "
                + "アクセシビリティ で DeskBridgeMac を有効にしてください")
        }
    }
}
