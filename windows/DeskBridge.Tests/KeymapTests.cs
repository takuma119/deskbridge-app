using DeskBridge.Core;
using Xunit;

namespace DeskBridge.Tests;

public class KeymapTests
{
    [Theory]
    [InlineData(0x1E, false, 0x04)] // A
    [InlineData(0x2C, false, 0x1D)] // Z
    [InlineData(0x02, false, 0x1E)] // 1
    [InlineData(0x0B, false, 0x27)] // 0
    [InlineData(0x1C, false, 0x28)] // Enter
    [InlineData(0x01, false, 0x29)] // Escape
    [InlineData(0x39, false, 0x2C)] // Space
    [InlineData(0x3B, false, 0x3A)] // F1
    [InlineData(0x58, false, 0x45)] // F12
    [InlineData(0x3A, false, 0x39)] // Caps Lock
    public void TryGetHidUsage_PlainKeys(byte scancode, bool extended, ushort expected)
    {
        Assert.True(HidKeymap.TryGetHidUsage(scancode, extended, out ushort hid));
        Assert.Equal(expected, hid);
    }

    [Theory]
    [InlineData(0x1D, false, 0xE0)] // Control Left
    [InlineData(0x1D, true, 0xE4)]  // Control Right (E0)
    [InlineData(0x2A, false, 0xE1)] // Shift Left
    [InlineData(0x36, false, 0xE5)] // Shift Right
    [InlineData(0x38, false, 0xE2)] // Alt Left
    [InlineData(0x38, true, 0xE6)]  // Alt Right (E0)
    [InlineData(0x5B, true, 0xE3)]  // Windows Left → Command Left
    [InlineData(0x5C, true, 0xE7)]  // Windows Right → Command Right
    public void TryGetHidUsage_ModifiersDistinguishSides(byte scancode, bool extended, ushort expected)
    {
        Assert.True(HidKeymap.TryGetHidUsage(scancode, extended, out ushort hid));
        Assert.Equal(expected, hid);
        Assert.True(HidKeymap.IsModifier(hid));
    }

    [Theory]
    // 同じスキャンコードでも E0 の有無で別キー（ナビゲーション vs テンキー）
    [InlineData(0x48, true, 0x52)]  // Up
    [InlineData(0x48, false, 0x60)] // Keypad 8
    [InlineData(0x1C, true, 0x58)]  // Keypad Enter
    [InlineData(0x35, true, 0x54)]  // Keypad /
    [InlineData(0x35, false, 0x38)] // / ?
    [InlineData(0x53, true, 0x4C)]  // Delete
    [InlineData(0x53, false, 0x63)] // Keypad .
    public void TryGetHidUsage_ExtendedDistinguishesNavigationFromKeypad(
        byte scancode, bool extended, ushort expected)
    {
        Assert.True(HidKeymap.TryGetHidUsage(scancode, extended, out ushort hid));
        Assert.Equal(expected, hid);
    }

    [Fact]
    public void TryGetHidUsage_Pause_UsesE1Prefix()
    {
        Assert.True(HidKeymap.TryGetHidUsage(0x45, ScancodePrefix.E1, out ushort hid));
        Assert.Equal((ushort)0x48, hid);
        // E1なしの 0x45 は Num Lock
        Assert.True(HidKeymap.TryGetHidUsage(0x45, ScancodePrefix.None, out ushort numLock));
        Assert.Equal((ushort)0x53, numLock);
    }

    [Theory]
    [InlineData(0x00, false)] // 未定義
    [InlineData(0xFF, false)] // オーバーラン
    [InlineData(0x5B, false)] // WinキーはE0必須（E0なしは未定義）
    public void TryGetHidUsage_Unknown_ReturnsFalse(byte scancode, bool extended)
    {
        Assert.False(HidKeymap.TryGetHidUsage(scancode, extended, out _));
    }

    [Fact]
    public void ModifierTracker_LeftAndRightShift()
    {
        var tracker = new ModifierTracker();
        Assert.Equal(ModifierFlags.None, tracker.Flags);

        tracker.Set(0xE1, down: true); // 左Shift
        Assert.Equal(ModifierFlags.Shift, tracker.Flags);

        tracker.Set(0xE5, down: true); // 右Shiftも
        Assert.Equal(ModifierFlags.Shift | ModifierFlags.RightShift, tracker.Flags);

        tracker.Set(0xE1, down: false); // 左だけ離す → 汎用ビットは残る
        Assert.Equal(ModifierFlags.Shift | ModifierFlags.RightShift, tracker.Flags);

        tracker.Set(0xE5, down: false);
        Assert.Equal(ModifierFlags.None, tracker.Flags);
    }

    [Fact]
    public void ModifierTracker_CommandAndCtrl()
    {
        var tracker = new ModifierTracker();
        tracker.Set(0xE3, down: true); // 左Win → Command
        tracker.Set(0xE4, down: true); // 右Ctrl
        Assert.Equal(
            ModifierFlags.Command | ModifierFlags.Ctrl | ModifierFlags.RightCtrl,
            tracker.Flags);
        tracker.Reset();
        Assert.Equal(ModifierFlags.None, tracker.Flags);
    }

    [Fact]
    public void ModifierTracker_IgnoresNonModifiers()
    {
        var tracker = new ModifierTracker();
        tracker.Set(0x04, down: true); // A
        Assert.Equal(ModifierFlags.None, tracker.Flags);
        Assert.False(tracker.IsDown(0x04));
    }
}
