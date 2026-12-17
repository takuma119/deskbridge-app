namespace DeskBridge.Core;

/// <summary>
/// 修飾キーの押下状態を左右区別で保持し、キーイベントの modifiers バイトを組み立てる
/// （DESIGN §4.1）。押しっぱなし防止のため、フォーカス喪失・切断時は
/// ReleaseAll 送信とあわせて <see cref="Reset"/> すること。
/// </summary>
public sealed class ModifierTracker
{
    private readonly HashSet<ushort> _pressed = new();

    /// <summary>修飾キー（HID 0xE0〜0xE7）の押下/解放を反映する。修飾キー以外は無視。</summary>
    public void Set(ushort hidUsage, bool down)
    {
        if (!HidKeymap.IsModifier(hidUsage))
            return;
        if (down)
            _pressed.Add(hidUsage);
        else
            _pressed.Remove(hidUsage);
    }

    public bool IsDown(ushort hidUsage) => _pressed.Contains(hidUsage);

    public void Reset() => _pressed.Clear();

    /// <summary>
    /// 現在の modifiers バイト。汎用ビットは左右どちらかで立ち、
    /// 右側ビットは右側押下時に加えて立つ（<see cref="ModifierFlags"/> 参照）。
    /// </summary>
    public ModifierFlags Flags
    {
        get
        {
            ModifierFlags flags = ModifierFlags.None;
            if (_pressed.Contains(0xE1) || _pressed.Contains(0xE5)) flags |= ModifierFlags.Shift;
            if (_pressed.Contains(0xE0) || _pressed.Contains(0xE4)) flags |= ModifierFlags.Ctrl;
            if (_pressed.Contains(0xE2) || _pressed.Contains(0xE6)) flags |= ModifierFlags.Option;
            if (_pressed.Contains(0xE3) || _pressed.Contains(0xE7)) flags |= ModifierFlags.Command;
            if (_pressed.Contains(0xE5)) flags |= ModifierFlags.RightShift;
            if (_pressed.Contains(0xE4)) flags |= ModifierFlags.RightCtrl;
            if (_pressed.Contains(0xE6)) flags |= ModifierFlags.RightOption;
            if (_pressed.Contains(0xE7)) flags |= ModifierFlags.RightCommand;
            return flags;
        }
    }
}
