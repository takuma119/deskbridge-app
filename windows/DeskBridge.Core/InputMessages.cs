using System.Buffers.Binary;

namespace DeskBridge.Core;

/// <summary>
/// 機能メッセージ種別（protocol/SPEC.md、M2で確定）。
/// チャネル割り当て: Heartbeat=control、ReleaseAll/Key/Button/Wheel=input-event、
/// Move=input-move（非信頼・順序なし）。
/// </summary>
public enum MessageType : ushort
{
    Heartbeat = 0x0005,
    ReleaseAll = 0x0006,
    Key = 0x0010,
    Button = 0x0011,
    Wheel = 0x0012,
    Move = 0x0013,
}

/// <summary>
/// キーイベントの modifiers バイト。
/// 汎用ビット（Shift/Ctrl/Option/Command）は左右どちらかが押されていれば立つ。
/// 右側ビットは右側が押されているときに加えて立つ（左のみなら右ビットは立たない）。
/// </summary>
[Flags]
public enum ModifierFlags : byte
{
    None = 0,
    Shift = 1 << 0,
    Ctrl = 1 << 1,
    Option = 1 << 2,   // Windows Alt
    Command = 1 << 3,  // Windowsキー
    RightShift = 1 << 4,
    RightCtrl = 1 << 5,
    RightOption = 1 << 6,
    RightCommand = 1 << 7,
}

/// <summary>マウスボタンID（Buttonメッセージの button フィールド）。</summary>
public enum MouseButtonId : byte
{
    Left = 0,
    Right = 1,
    Middle = 2,
    Back = 3,
    Forward = 4,
}

/// <summary>Moveメッセージの buttons ビットマスク（ビット位置は <see cref="MouseButtonId"/> と同じ）。</summary>
[Flags]
public enum MouseButtonsMask : byte
{
    None = 0,
    Left = 1 << 0,
    Right = 1 << 1,
    Middle = 1 << 2,
    Back = 1 << 3,
    Forward = 1 << 4,
}

/// <summary>Wheelメッセージのペイロード flags。</summary>
[Flags]
public enum WheelFlags : byte
{
    None = 0,
    /// <summary>デルタがピクセル単位（立っていなければ 1/120行単位）。</summary>
    PixelUnits = 1 << 0,
}

/// <summary>デシリアライズ結果の基底。未知種別・壊れたデータは TryParse が false を返す。</summary>
public abstract record InputMessage(MessageType Type);

public sealed record HeartbeatMessage() : InputMessage(MessageType.Heartbeat);

public sealed record ReleaseAllMessage() : InputMessage(MessageType.ReleaseAll);

/// <param name="HidUsage">USB HID Usage ID（キーボードページ）。</param>
/// <param name="Down">true=押下、false=解放。</param>
/// <param name="Modifiers">イベント発生時点の修飾キー状態（このキー自身が修飾キーの場合は適用後の状態）。</param>
public sealed record KeyMessage(ushort HidUsage, bool Down, ModifierFlags Modifiers)
    : InputMessage(MessageType.Key);

/// <param name="X">正規化座標 0〜65535。</param>
/// <param name="Y">正規化座標 0〜65535。</param>
public sealed record ButtonMessage(MouseButtonId Button, bool Down, ushort X, ushort Y)
    : InputMessage(MessageType.Button);

/// <param name="DeltaX">1/120行単位（PixelUnits時はピクセル）。正=右。</param>
/// <param name="DeltaY">1/120行単位（PixelUnits時はピクセル）。正=上。</param>
public sealed record WheelMessage(short DeltaX, short DeltaY, ushort X, ushort Y, WheelFlags Flags)
    : InputMessage(MessageType.Wheel);

/// <param name="Sequence">送信側連番（古い移動の破棄用、ラップアラウンド可）。</param>
/// <param name="Buttons">移動時点のボタン押下状態（ドラッグ判定用）。</param>
public sealed record MoveMessage(uint Sequence, ushort X, ushort Y, MouseButtonsMask Buttons)
    : InputMessage(MessageType.Move);

/// <summary>
/// 機能メッセージのシリアライズ/デシリアライズ。
/// 共通ヘッダ: [type:u16 LE][version:u8=1][flags:u8]。整数はすべてリトルエンディアン。
/// ヘッダ flags は現状未使用（送信時0、受信時無視）で前方互換のために残す。
/// </summary>
public static class InputMessages
{
    public const byte ProtocolVersion = 1;
    public const int HeaderSize = 4;

    public static byte[] SerializeHeartbeat() => Header(MessageType.Heartbeat, payloadSize: 0);

    public static byte[] SerializeReleaseAll() => Header(MessageType.ReleaseAll, payloadSize: 0);

    public static byte[] SerializeKey(ushort hidUsage, bool down, ModifierFlags modifiers)
    {
        byte[] buffer = Header(MessageType.Key, payloadSize: 4);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4), hidUsage);
        buffer[6] = down ? (byte)1 : (byte)0;
        buffer[7] = (byte)modifiers;
        return buffer;
    }

    public static byte[] SerializeButton(MouseButtonId button, bool down, ushort x, ushort y)
    {
        byte[] buffer = Header(MessageType.Button, payloadSize: 6);
        buffer[4] = (byte)button;
        buffer[5] = down ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(6), x);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(8), y);
        return buffer;
    }

    public static byte[] SerializeWheel(
        short deltaX, short deltaY, ushort x, ushort y, WheelFlags flags = WheelFlags.None)
    {
        byte[] buffer = Header(MessageType.Wheel, payloadSize: 9);
        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(4), deltaX);
        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(6), deltaY);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(8), x);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(10), y);
        buffer[12] = (byte)flags;
        return buffer;
    }

    public static byte[] SerializeMove(uint sequence, ushort x, ushort y, MouseButtonsMask buttons)
    {
        byte[] buffer = Header(MessageType.Move, payloadSize: 9);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4), sequence);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(8), x);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(10), y);
        buffer[12] = (byte)buttons;
        return buffer;
    }

    /// <summary>
    /// 1メッセージを解釈する。未知種別・バージョン違い・短すぎるデータは false
    /// （呼び出し側は無視すること。前方互換のため例外は投げない）。
    /// 余分な末尾バイトは無視する（将来のペイロード拡張に耐えるため）。
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> data, out InputMessage? message)
    {
        message = null;
        if (data.Length < HeaderSize)
            return false;
        var type = (MessageType)BinaryPrimitives.ReadUInt16LittleEndian(data);
        if (data[2] != ProtocolVersion)
            return false;
        ReadOnlySpan<byte> payload = data[HeaderSize..];

        switch (type)
        {
            case MessageType.Heartbeat:
                message = new HeartbeatMessage();
                return true;
            case MessageType.ReleaseAll:
                message = new ReleaseAllMessage();
                return true;
            case MessageType.Key:
                if (payload.Length < 4) return false;
                message = new KeyMessage(
                    BinaryPrimitives.ReadUInt16LittleEndian(payload),
                    payload[2] != 0,
                    (ModifierFlags)payload[3]);
                return true;
            case MessageType.Button:
                if (payload.Length < 6) return false;
                message = new ButtonMessage(
                    (MouseButtonId)payload[0],
                    payload[1] != 0,
                    BinaryPrimitives.ReadUInt16LittleEndian(payload[2..]),
                    BinaryPrimitives.ReadUInt16LittleEndian(payload[4..]));
                return true;
            case MessageType.Wheel:
                if (payload.Length < 9) return false;
                message = new WheelMessage(
                    BinaryPrimitives.ReadInt16LittleEndian(payload),
                    BinaryPrimitives.ReadInt16LittleEndian(payload[2..]),
                    BinaryPrimitives.ReadUInt16LittleEndian(payload[4..]),
                    BinaryPrimitives.ReadUInt16LittleEndian(payload[6..]),
                    (WheelFlags)payload[8]);
                return true;
            case MessageType.Move:
                if (payload.Length < 9) return false;
                message = new MoveMessage(
                    BinaryPrimitives.ReadUInt32LittleEndian(payload),
                    BinaryPrimitives.ReadUInt16LittleEndian(payload[4..]),
                    BinaryPrimitives.ReadUInt16LittleEndian(payload[6..]),
                    (MouseButtonsMask)payload[8]);
                return true;
            default:
                return false; // 未知種別は無視（前方互換）
        }
    }

    private static byte[] Header(MessageType type, int payloadSize)
    {
        var buffer = new byte[HeaderSize + payloadSize];
        BinaryPrimitives.WriteUInt16LittleEndian(buffer, (ushort)type);
        buffer[2] = ProtocolVersion;
        buffer[3] = 0; // flags 未使用
        return buffer;
    }
}
