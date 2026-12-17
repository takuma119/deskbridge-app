namespace DeskBridge.Core;

/// <summary>Windows スキャンコード（Set 1）の拡張プレフィックス。</summary>
public enum ScancodePrefix : byte
{
    None = 0x00,
    /// <summary>拡張キー（矢印、右Ctrl/Alt、Winキー等）。Raw Input の RI_KEY_E0。</summary>
    E0 = 0xE0,
    /// <summary>Pause/Break のみ。Raw Input の RI_KEY_E1。</summary>
    E1 = 0xE1,
}

/// <summary>
/// Windows スキャンコード（+拡張フラグ）→ USB HID Usage 変換（DESIGN §4.1）。
/// 対応表本体は protocol/keymap.json から生成された <see cref="Keymap"/>
/// （Keymap.Generated.cs、tools/keymap-gen）。ここはその薄いラッパで、
/// 生成表に無い E1 プレフィックス（Pause）だけを補う。
/// 物理位置ベース・US配列プロファイルのみ（v1）。
/// </summary>
public static class HidKeymap
{
    public static bool TryGetHidUsage(byte scancode, bool extended, out ushort hidUsage) =>
        TryGetHidUsage(scancode, extended ? ScancodePrefix.E0 : ScancodePrefix.None, out hidUsage);

    public static bool TryGetHidUsage(byte scancode, ScancodePrefix prefix, out ushort hidUsage)
    {
        // Pause/Break は E1 0x45。生成表のキー形式（extendedビット）では
        // Num Lock（0x45）と区別できないためここで補う。
        if (prefix == ScancodePrefix.E1)
        {
            hidUsage = scancode == 0x45 ? (ushort)0x48 : (ushort)0;
            return scancode == 0x45;
        }
        int key = (prefix == ScancodePrefix.E0 ? 0x100 : 0) | scancode;
        return Keymap.HidByScancode.TryGetValue(key, out hidUsage);
    }

    /// <summary>HID Usage が修飾キー（0xE0〜0xE7）かどうか。</summary>
    public static bool IsModifier(ushort hidUsage) => hidUsage is >= 0xE0 and <= 0xE7;
}
