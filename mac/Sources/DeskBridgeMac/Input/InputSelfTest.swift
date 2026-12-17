import Carbon
import CoreGraphics
import Foundation

/// 入力注入の自動検証ハーネス (`--selftest-input`)。
///
/// ユーザーが毎回実機で試さなくて済むよう、DeskBridge 経路の後半
/// (InputInjector.handle -> CGEvent 注入) を合成プロトコルメッセージで
/// 駆動し、CGEventTap (listenOnly) で実際にシステムへ配送された
/// イベントの type / keyCode / flags を観測して判定する。
///
/// 判定対象: 修飾キー3種+ Shift が区別できること
///   Ctrl (HID 0xE0) -> maskControl / Alt (0xE2) -> maskAlternate /
///   Win (0xE3) -> maskCommand / Shift (0xE1) -> maskShift
/// 各修飾について「修飾down -> A down/up -> 修飾up」を送り、
/// 観測した A の keyDown flags に期待マスクだけが立つかを見る。
///
/// 結果は標準出力と /tmp/deskbridge-selftest.log に出し、
/// 全合格で exit 0、不合格で exit 1。
/// アクセシビリティ許可が無いとタップ作成/注入ができないため、
/// その場合は exit 2 で明示する (ユーザー操作が必要な箇所)。
enum InputSelfTest {
    private struct Observed {
        let type: CGEventType
        let keyCode: Int64
        let flags: CGEventFlags
    }

    private static var observed: [Observed] = []
    private static var tap: CFMachPort?

    private static let callback: CGEventTapCallBack = { _, type, event, _ in
        if type == .keyDown || type == .keyUp || type == .flagsChanged {
            observed.append(Observed(
                type: type,
                keyCode: event.getIntegerValueField(.keyboardEventKeycode),
                flags: event.flags))
        }
        return Unmanaged.passUnretained(event)
    }

    static func run() -> Int32 {
        var lines: [String] = []
        func emit(_ line: String) {
            lines.append(line)
            print(line)
            fflush(stdout)
        }
        defer {
            try? lines.joined(separator: "\n").appending("\n")
                .write(toFile: "/tmp/deskbridge-selftest.log",
                       atomically: true, encoding: .utf8)
        }

        guard InputInjector.isAccessibilityTrusted else {
            emit("SELFTEST SKIP: アクセシビリティ未許可のため実行不可 "
                + "(DeskBridgeMac に許可が必要)")
            return 2
        }

        let mask = CGEventMask(
            (1 << CGEventType.keyDown.rawValue)
                | (1 << CGEventType.keyUp.rawValue)
                | (1 << CGEventType.flagsChanged.rawValue))
        guard let createdTap = CGEvent.tapCreate(
            tap: .cgSessionEventTap, place: .headInsertEventTap,
            options: .listenOnly, eventsOfInterest: mask,
            callback: callback, userInfo: nil)
        else {
            emit("SELFTEST SKIP: CGEventTap 作成失敗 (許可不足の可能性)")
            return 2
        }
        tap = createdTap
        let source = CFMachPortCreateRunLoopSource(nil, createdTap, 0)
        CFRunLoopAddSource(CFRunLoopGetCurrent(), source, .commonModes)
        CGEvent.tapEnable(tap: createdTap, enable: true)

        let injector = InputInjector()
        injector.beginSession()

        // (名前, 修飾HID, modifiersビット, 期待マスク)
        let cases: [(String, UInt16, UInt8, CGEventFlags)] = [
            ("Ctrl->Control", 0xE0, ModifierBits.control, .maskControl),
            ("Alt->Option", 0xE2, ModifierBits.option, .maskAlternate),
            ("Win->Command", 0xE3, ModifierBits.command, .maskCommand),
            ("Shift->Shift", 0xE1, ModifierBits.shift, .maskShift),
        ]
        let allMasks: CGEventFlags = [
            .maskControl, .maskAlternate, .maskCommand, .maskShift,
        ]
        let keyA: UInt16 = 0x04  // HID 'A' -> CGKeyCode 0x00
        var failures = 0

        // 接続直後（beginSession 直後、待ち時間なし）から安定しているかを
        // 含め、3ラウンド繰り返す。1ラウンド目は即時投入。
        for round in 1...3 {
        for (name, hid, bit, expected) in cases {
            observed.removeAll()
            injector.handle(keyMessage(hid: hid, down: true, modifiers: bit))
            pump(seconds: 0.15)
            injector.handle(keyMessage(hid: keyA, down: true, modifiers: bit))
            pump(seconds: 0.15)
            injector.handle(keyMessage(hid: keyA, down: false, modifiers: bit))
            injector.handle(keyMessage(hid: hid, down: false, modifiers: 0))
            pump(seconds: 0.25)

            let aDown = observed.first {
                $0.type == .keyDown && $0.keyCode == 0x00
            }
            let flagsChanged = observed.filter { $0.type == .flagsChanged }
            guard let aDown else {
                emit("SELFTEST FAIL \(name): A keyDown が観測できない "
                    + "(observed=\(observed.count))")
                failures += 1
                continue
            }
            let present = aDown.flags.intersection(allMasks)
            if present == expected {
                emit("SELFTEST PASS r\(round) \(name): "
                    + "A flags=\(describe(aDown.flags)) "
                    + "flagsChanged=\(flagsChanged.count)件")
            } else {
                emit("SELFTEST FAIL r\(round) \(name): "
                    + "A flags=\(describe(aDown.flags)) "
                    + "期待=\(describe(expected)) "
                    + "flagsChanged=\(flagsChanged.map { describe($0.flags) })")
                failures += 1
            }
        }
        }

        // Ctrl+↑ (Mission Control) の登録修飾値 0xA40000
        // (Control+NumericPad+SecondaryFn) と一致するか。
        // 矢印キー固有フラグが無いとシステムショートカットが発火しない。
        observed.removeAll()
        injector.handle(keyMessage(
            hid: 0xE0, down: true, modifiers: ModifierBits.control))
        pump(seconds: 0.15)
        injector.handle(keyMessage(
            hid: 0x52, down: true, modifiers: ModifierBits.control))
        pump(seconds: 0.15)
        injector.handle(keyMessage(
            hid: 0x52, down: false, modifiers: ModifierBits.control))
        injector.handle(keyMessage(hid: 0xE0, down: false, modifiers: 0))
        pump(seconds: 0.25)
        let upDown = observed.first {
            $0.type == .keyDown && $0.keyCode == 0x7E
        }
        let required: UInt64 = 0xA4_0000
        if let upDown, upDown.flags.rawValue & required == required {
            emit("SELFTEST PASS Ctrl+Up flags=0x"
                + String(upDown.flags.rawValue, radix: 16))
        } else {
            emit("SELFTEST FAIL Ctrl+Up flags="
                + (upDown.map {
                    "0x" + String($0.flags.rawValue, radix: 16)
                } ?? "未観測"))
            failures += 1
        }

        // CapsLock 短押しで入力ソースが往復するか (2回押して元に戻す)。
        // 接続直後相当の即時投入で確認する。
        let sourceBefore = currentInputSourceID()
        for press in 1...2 {
            injector.handle(keyMessage(hid: 0x39, down: true, modifiers: 0))
            pump(seconds: 0.1)
            injector.handle(keyMessage(hid: 0x39, down: false, modifiers: 0))
            pump(seconds: 0.4)
            let now = currentInputSourceID()
            let ok = press == 1 ? now != sourceBefore : now == sourceBefore
            emit("SELFTEST \(ok ? "PASS" : "FAIL") CapsLock切替\(press)回目: "
                + "\(sourceBefore ?? "?") -> \(now ?? "?")")
            if !ok { failures += 1 }
        }

        injector.endSession(reason: "selftest 終了")
        CGEvent.tapEnable(tap: createdTap, enable: false)
        emit(failures == 0
            ? "SELFTEST RESULT: ALL PASS"
            : "SELFTEST RESULT: \(failures) FAIL")
        return failures == 0 ? 0 : 1
    }

    /// key メッセージ (type 0x0010) をプロトコル形式で組み立てる。
    private static func keyMessage(
        hid: UInt16, down: Bool, modifiers: UInt8
    ) -> Data {
        Data([
            0x10, 0x00, 1, 0,
            UInt8(hid & 0xFF), UInt8(hid >> 8),
            down ? 1 : 0, modifiers,
        ])
    }

    private static func currentInputSourceID() -> String? {
        guard let source = TISCopyCurrentKeyboardInputSource()?
            .takeRetainedValue(),
              let pointer = TISGetInputSourceProperty(
                source, kTISPropertyInputSourceID)
        else { return nil }
        return Unmanaged<CFTypeRef>.fromOpaque(pointer)
            .takeUnretainedValue() as? String
    }

    private static func pump(seconds: TimeInterval) {
        CFRunLoopRunInMode(.defaultMode, seconds, false)
    }

    private static func describe(_ flags: CGEventFlags) -> String {
        var parts: [String] = []
        if flags.contains(.maskControl) { parts.append("Control") }
        if flags.contains(.maskAlternate) { parts.append("Option") }
        if flags.contains(.maskCommand) { parts.append("Command") }
        if flags.contains(.maskShift) { parts.append("Shift") }
        if flags.contains(.maskAlphaShift) { parts.append("CapsLock") }
        return parts.isEmpty ? "(none)" : parts.joined(separator: "+")
    }
}
