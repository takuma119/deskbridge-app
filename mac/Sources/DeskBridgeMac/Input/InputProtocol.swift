import Foundation

/// 入力系 DataChannel のバイナリメッセージ (M2 確定仕様)。
///
/// 共通ヘッダ: [type: u16 LE][version: u8 = 1][flags: u8][payload...]
/// 未知の type / version は無視する (前方互換)。
///
/// | type   | チャネル    | ペイロード |
/// |--------|-------------|------------|
/// | 0x0005 | control     | なし (heartbeat、Windows が 1 秒間隔で送信) |
/// | 0x0006 | input-event | なし (release-all) |
/// | 0x0010 | input-event | key: [hidUsage u16][down u8][modifiers u8] |
/// | 0x0011 | input-event | mouse button: [button u8][down u8][x u16][y u16] |
/// | 0x0012 | input-event | wheel: [deltaX i16][deltaY i16][x u16][y u16][flags u8] |
/// | 0x0013 | input-move  | mouse move: [seq u32][x u16][y u16][buttons u8] |
///
/// 座標 x/y は対象ディスプレイに対する正規化座標 0〜65535。
/// wheel delta は 1/120 行単位 (正 = 上/右スクロール、Windows 規約)。
/// wheel flags bit0 = ピクセル単位 (delta はピクセル値そのもの)。
enum InputMessage {
    case heartbeat
    case releaseAll
    case key(hidUsage: UInt16, down: Bool, modifiers: UInt8)
    case mouseButton(button: UInt8, down: Bool, x: UInt16, y: UInt16)
    case wheel(deltaX: Int16, deltaY: Int16, x: UInt16, y: UInt16, pixelUnit: Bool)
    case mouseMove(seq: UInt32, x: UInt16, y: UInt16, buttons: UInt8)

    static let protocolVersion: UInt8 = 1

    /// バイナリメッセージを解析する。未知・不正なら nil (呼び出し側で無視)。
    static func parse(_ data: Data) -> InputMessage? {
        let bytes = [UInt8](data)
        guard bytes.count >= 4 else { return nil }
        let type = UInt16(bytes[0]) | (UInt16(bytes[1]) << 8)
        guard bytes[2] == protocolVersion else { return nil }
        // bytes[3] は共通 flags (現行未使用)
        let payload = Array(bytes.dropFirst(4))

        func u16(_ offset: Int) -> UInt16 {
            UInt16(payload[offset]) | (UInt16(payload[offset + 1]) << 8)
        }
        func i16(_ offset: Int) -> Int16 { Int16(bitPattern: u16(offset)) }
        func u32(_ offset: Int) -> UInt32 {
            UInt32(payload[offset])
                | (UInt32(payload[offset + 1]) << 8)
                | (UInt32(payload[offset + 2]) << 16)
                | (UInt32(payload[offset + 3]) << 24)
        }

        switch type {
        case 0x0005:
            return .heartbeat
        case 0x0006:
            return .releaseAll
        case 0x0010:
            guard payload.count >= 4 else { return nil }
            return .key(
                hidUsage: u16(0), down: payload[2] != 0, modifiers: payload[3])
        case 0x0011:
            guard payload.count >= 6 else { return nil }
            return .mouseButton(
                button: payload[0], down: payload[1] != 0,
                x: u16(2), y: u16(4))
        case 0x0012:
            guard payload.count >= 9 else { return nil }
            return .wheel(
                deltaX: i16(0), deltaY: i16(2), x: u16(4), y: u16(6),
                pixelUnit: payload[8] & 0x01 != 0)
        case 0x0013:
            guard payload.count >= 9 else { return nil }
            return .mouseMove(
                seq: u32(0), x: u16(4), y: u16(6), buttons: payload[8])
        default:
            return nil
        }
    }

    /// control チャネルのバイナリが heartbeat かどうか。
    /// control は JSON テキストと共用するため、JSON ('{' 始まり) と
    /// 誤認しないよう type と長さを厳密に見る。
    static func isHeartbeat(_ data: Data) -> Bool {
        if case .heartbeat = parse(data) { return true }
        return false
    }
}

/// key メッセージの modifiers バイトのビット割り当て (送信側が付与する
/// 修飾状態スナップショット)。左右を区別する。
enum ModifierBits {
    static let shift: UInt8 = 1 << 0
    static let control: UInt8 = 1 << 1
    static let option: UInt8 = 1 << 2   // Windows Alt
    static let command: UInt8 = 1 << 3  // Windows キー
    static let rightShift: UInt8 = 1 << 4
    static let rightControl: UInt8 = 1 << 5
    static let rightOption: UInt8 = 1 << 6
    static let rightCommand: UInt8 = 1 << 7

    /// 修飾キー HID Usage (0xE0〜0xE7) に対応するビット。修飾キー以外は nil。
    static func bit(forHidUsage hid: UInt16) -> UInt8? {
        switch hid {
        case 0xE0: return control
        case 0xE1: return shift
        case 0xE2: return option
        case 0xE3: return command
        case 0xE4: return rightControl
        case 0xE5: return rightShift
        case 0xE6: return rightOption
        case 0xE7: return rightCommand
        default: return nil
        }
    }
}
