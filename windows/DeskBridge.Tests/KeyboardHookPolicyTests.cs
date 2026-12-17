using DeskBridge.Core;
using Xunit;

namespace DeskBridge.Tests;

/// <summary>
/// WH_KEYBOARD_LL フック判定（キャプチャ中は原則すべて抑止して Mac へ送る）。
/// vkCode/scanCode は実際のフックで渡る値。
/// </summary>
public class KeyboardHookPolicyTests
{
    private static KeyboardHookDecision Decide(
        int vk, int scan, bool extended = false, bool down = true,
        bool altDown = false, bool injected = false,
        ModifierFlags modifiers = ModifierFlags.None) =>
        KeyboardHookPolicy.Decide(vk, scan, extended, down, altDown, injected, modifiers);

    [Fact]
    public void CapsLock_SuppressedAndSent_SoWindowsStateDoesNotToggle()
    {
        Assert.Equal(KeyboardHookDecision.SuppressAndSend,
            Decide(KeyboardHookPolicy.VkCapsLock, 0x3A));
        Assert.Equal(KeyboardHookDecision.SuppressAndSend,
            Decide(KeyboardHookPolicy.VkCapsLock, 0x3A, down: false));
        Assert.True(KeyboardHookPolicy.TryGetHidUsage(
            KeyboardHookPolicy.VkCapsLock, 0x3A, false, out ushort hid));
        Assert.Equal((ushort)0x39, hid);
    }

    [Fact]
    public void CapsLock_HotkeyOwnsSend_HookSuppressesOnly()
    {
        // ホットキー経路が送信者の間はフック側は抑止のみ。
        // 両方送ると押下+解放ペアが二重に届き英/日切替が戻る
        Assert.Equal(KeyboardHookDecision.SuppressOnly,
            KeyboardHookPolicy.Decide(KeyboardHookPolicy.VkCapsLock, 0x3A,
                false, true, false, false, ModifierFlags.None,
                capsLockSendOwnedByHotkey: true));
        Assert.Equal(KeyboardHookDecision.SuppressOnly,
            KeyboardHookPolicy.Decide(KeyboardHookPolicy.VkCapsLock, 0x3A,
                false, false, false, false, ModifierFlags.None,
                capsLockSendOwnedByHotkey: true));
        // PowerToys 合成英数も同様
        Assert.Equal(KeyboardHookDecision.SuppressOnly,
            KeyboardHookPolicy.Decide(KeyboardHookPolicy.VkOemAttn, 0x3A,
                false, true, false, true, ModifierFlags.None,
                extraInfo: KeyboardHookPolicy.PowerToysSingleKeyExtraInfo,
                capsLockSendOwnedByHotkey: true));
        // CapsLock 以外は通常どおり送信する
        Assert.Equal(KeyboardHookDecision.SuppressAndSend,
            KeyboardHookPolicy.Decide(0x41, 0x1E,
                false, true, false, false, ModifierFlags.None,
                capsLockSendOwnedByHotkey: true));
    }

    [Theory]
    [InlineData(0x5B, 0x5B, 0xE3)] // 左Win → Command Left
    [InlineData(0x5C, 0x5C, 0xE7)] // 右Win → Command Right
    public void WindowsKey_SuppressedAndSent(int vk, int scan, int expectedHid)
    {
        Assert.Equal(KeyboardHookDecision.SuppressAndSend,
            Decide(vk, scan, extended: true));
        Assert.True(KeyboardHookPolicy.TryGetHidUsage(vk, scan, true, out ushort hid));
        Assert.Equal((ushort)expectedHid, hid);
    }

    [Fact]
    public void WinPlusArrow_BothSuppressedAndSent()
    {
        // Win押下（Commandとして送信）→ 矢印（Win押下中でもWindowsに奪わせない）
        Assert.Equal(KeyboardHookDecision.SuppressAndSend,
            Decide(0x5B, 0x5B, extended: true));
        Assert.Equal(KeyboardHookDecision.SuppressAndSend,
            Decide(0x25, 0x4B, extended: true, modifiers: ModifierFlags.Command)); // ←
        Assert.Equal(KeyboardHookDecision.SuppressAndSend,
            Decide(0x27, 0x4D, extended: true, modifiers: ModifierFlags.Command)); // →
    }

    [Fact]
    public void AltTab_And_CtrlEsc_SuppressedAndSent()
    {
        Assert.Equal(KeyboardHookDecision.SuppressAndSend,
            Decide(0x09, 0x0F, altDown: true, modifiers: ModifierFlags.Option)); // Tab
        Assert.Equal(KeyboardHookDecision.SuppressAndSend,
            Decide(KeyboardHookPolicy.VkEscape, 0x01, modifiers: ModifierFlags.Ctrl));
        Assert.Equal(KeyboardHookDecision.SuppressAndSend,
            Decide(KeyboardHookPolicy.VkEscape, 0x01,
                altDown: true, modifiers: ModifierFlags.Option)); // Alt+Esc
    }

    [Fact]
    public void AltF4_PassesThrough_AsEmergencyExit()
    {
        Assert.Equal(KeyboardHookDecision.PassThrough,
            Decide(KeyboardHookPolicy.VkF4, 0x3E,
                altDown: true, modifiers: ModifierFlags.Option));
        // AltなしのF4は通常キーとしてMacへ
        Assert.Equal(KeyboardHookDecision.SuppressAndSend,
            Decide(KeyboardHookPolicy.VkF4, 0x3E));
    }

    [Fact]
    public void CtrlAltShiftEsc_ReleasesCapture()
    {
        const ModifierFlags mods =
            ModifierFlags.Ctrl | ModifierFlags.Option | ModifierFlags.Shift;
        Assert.Equal(KeyboardHookDecision.ReleaseCapture,
            Decide(KeyboardHookPolicy.VkEscape, 0x01, altDown: true, modifiers: mods));
        // 解放イベントは抑止のみ（Macへ送らない）
        Assert.Equal(KeyboardHookDecision.SuppressOnly,
            Decide(KeyboardHookPolicy.VkEscape, 0x01, down: false,
                altDown: true, modifiers: mods));
        // ShiftなしのCtrl+Alt+Escは通常送信
        Assert.Equal(KeyboardHookDecision.SuppressAndSend,
            Decide(KeyboardHookPolicy.VkEscape, 0x01, altDown: true,
                modifiers: ModifierFlags.Ctrl | ModifierFlags.Option));
    }

    [Fact]
    public void CtrlAltShiftF_TogglesFullscreen()
    {
        const ModifierFlags mods =
            ModifierFlags.Ctrl | ModifierFlags.Option | ModifierFlags.Shift;
        Assert.Equal(KeyboardHookDecision.ToggleFullscreen,
            Decide(KeyboardHookPolicy.VkF, 0x21, altDown: true, modifiers: mods));
        // 解放イベントは抑止のみ（Macへ送らない）
        Assert.Equal(KeyboardHookDecision.SuppressOnly,
            Decide(KeyboardHookPolicy.VkF, 0x21, down: false,
                altDown: true, modifiers: mods));
        // ShiftなしのCtrl+Alt+Fは通常送信
        Assert.Equal(KeyboardHookDecision.SuppressAndSend,
            Decide(KeyboardHookPolicy.VkF, 0x21, altDown: true,
                modifiers: ModifierFlags.Ctrl | ModifierFlags.Option));
    }

    [Fact]
    public void InjectedEvents_PassThrough()
    {
        Assert.Equal(KeyboardHookDecision.PassThrough,
            Decide(0x41, 0x1E, injected: true)); // 合成注入のA
        // 合成CapsLock/英数はextraInfoによらず抑止してMacへ送る
        Assert.Equal(KeyboardHookDecision.SuppressAndSend,
            Decide(KeyboardHookPolicy.VkCapsLock, 0x3A, injected: true));
        Assert.Equal(KeyboardHookDecision.SuppressAndSend,
            Decide(KeyboardHookPolicy.VkOemAttn, 0x3A, injected: true));
        Assert.Equal(KeyboardHookDecision.PassThrough,
            Decide(KeyboardHookPolicy.VkLShift, 0x2A, injected: true));
    }

    private static KeyboardHookOutcome PowerToys(
        KeyboardHookPolicyEngine engine, int vk, int scan,
        bool down = true, bool extended = false) =>
        engine.Decide(vk, scan, extended, down, altDown: false, injected: true,
            ModifierFlags.None,
            extraInfo: KeyboardHookPolicy.PowerToysSingleKeyExtraInfo);

    [Theory]
    [InlineData(0x14)] // CapsLock（英数/Insertからの再マップ）
    [InlineData(0xF0)] // 英数（CapsLockからの再マップ。本人環境の設定）
    public void PowerToysCapsLock_SuppressedAndSentAsCapsLock(int vk)
    {
        var engine = new KeyboardHookPolicyEngine();
        Assert.Equal(KeyboardHookDecision.SuppressAndSend,
            PowerToys(engine, vk, 0x3A).Decision);
        Assert.Equal(KeyboardHookDecision.SuppressAndSend,
            PowerToys(engine, vk, 0x3A, down: false).Decision);
        Assert.True(KeyboardHookPolicy.TryGetHidUsage(vk, 0x3A, false, out ushort hid));
        Assert.Equal((ushort)0x39, hid);
    }

    [Fact]
    public void PowerToysShiftPlusCapsLock_ShiftComponentDropped()
    {
        var engine = new KeyboardHookPolicyEngine();
        // PowerToysは修飾キー→アクションキーの順で送る
        KeyboardHookOutcome shiftDown =
            PowerToys(engine, KeyboardHookPolicy.VkLShift, 0x2A);
        Assert.Equal(KeyboardHookDecision.SuppressOnly, shiftDown.Decision);
        Assert.True(engine.HasPendingShift);

        KeyboardHookOutcome capsDown =
            PowerToys(engine, KeyboardHookPolicy.VkCapsLock, 0x3A);
        Assert.Equal(KeyboardHookDecision.SuppressAndSend, capsDown.Decision);
        Assert.Null(capsDown.PrefixHidUsage); // Shift押下はMacへ送らない
        Assert.False(engine.HasPendingShift);

        Assert.Equal(KeyboardHookDecision.SuppressAndSend,
            PowerToys(engine, KeyboardHookPolicy.VkCapsLock, 0x3A, down: false).Decision);
        Assert.Equal(KeyboardHookDecision.SuppressOnly,
            PowerToys(engine, KeyboardHookPolicy.VkLShift, 0x2A, down: false).Decision);
    }

    [Fact]
    public void PowerToysCapsLockThenShift_ShiftComponentDropped()
    {
        var engine = new KeyboardHookPolicyEngine();
        Assert.Equal(KeyboardHookDecision.SuppressAndSend,
            PowerToys(engine, KeyboardHookPolicy.VkOemAttn, 0x3A).Decision);
        Assert.Equal(KeyboardHookDecision.SuppressOnly,
            PowerToys(engine, KeyboardHookPolicy.VkShift, 0x2A).Decision);
        Assert.Equal(KeyboardHookDecision.SuppressOnly,
            PowerToys(engine, KeyboardHookPolicy.VkShift, 0x2A, down: false).Decision);
        Assert.Equal(KeyboardHookDecision.SuppressAndSend,
            PowerToys(engine, KeyboardHookPolicy.VkOemAttn, 0x3A, down: false).Decision);
    }

    [Fact]
    public void PowerToysShiftPlusOtherKey_ShiftFlushedBeforeKey()
    {
        var engine = new KeyboardHookPolicyEngine();
        Assert.Equal(KeyboardHookDecision.SuppressOnly,
            PowerToys(engine, KeyboardHookPolicy.VkLShift, 0x2A).Decision);
        KeyboardHookOutcome aDown = PowerToys(engine, 0x41, 0x1E); // A
        Assert.Equal(KeyboardHookDecision.SuppressAndSend, aDown.Decision);
        Assert.Equal((ushort)0xE1, aDown.PrefixHidUsage);
        Assert.True(aDown.PrefixDown);
        Assert.Equal(KeyboardHookDecision.SuppressAndSend,
            PowerToys(engine, 0x41, 0x1E, down: false).Decision);
        Assert.Equal(KeyboardHookDecision.SuppressAndSend,
            PowerToys(engine, KeyboardHookPolicy.VkLShift, 0x2A, down: false).Decision);
    }

    [Fact]
    public void PowerToysShiftAlone_SentAsShiftTap()
    {
        var engine = new KeyboardHookPolicyEngine();
        Assert.Equal(KeyboardHookDecision.SuppressOnly,
            PowerToys(engine, KeyboardHookPolicy.VkRShift, 0x36).Decision);
        KeyboardHookOutcome shiftUp =
            PowerToys(engine, KeyboardHookPolicy.VkRShift, 0x36, down: false);
        Assert.Equal(KeyboardHookDecision.SuppressAndSend, shiftUp.Decision);
        Assert.Equal((ushort)0xE5, shiftUp.PrefixHidUsage);
        Assert.True(shiftUp.PrefixDown);
    }

    [Fact]
    public void PowerToysPendingShift_FlushAndReset()
    {
        var engine = new KeyboardHookPolicyEngine();
        PowerToys(engine, KeyboardHookPolicy.VkLShift, 0x2A);
        Assert.Equal((ushort)0xE1, engine.FlushPendingShift());
        Assert.False(engine.HasPendingShift);
        Assert.Equal(KeyboardHookDecision.SuppressAndSend,
            PowerToys(engine, KeyboardHookPolicy.VkLShift, 0x2A, down: false).Decision);

        PowerToys(engine, KeyboardHookPolicy.VkLShift, 0x2A);
        engine.Reset();
        Assert.False(engine.HasPendingShift);
        Assert.Null(engine.FlushPendingShift());
    }

    [Fact]
    public void PowerToysOtherRemap_WithoutShift_PassesThrough()
    {
        // CapsLock系以外の再マップは従来どおり通す（範囲を限定する）
        var engine = new KeyboardHookPolicyEngine();
        Assert.Equal(KeyboardHookDecision.PassThrough,
            PowerToys(engine, 0x41, 0x1E).Decision);
    }

    [Fact]
    public void NormalKey_SuppressedAndSent()
    {
        Assert.Equal(KeyboardHookDecision.SuppressAndSend, Decide(0x41, 0x1E)); // A
    }

    [Fact]
    public void UnmappedKey_SuppressedOnly()
    {
        // 対応表にないキー（スキャンコード取得不可等）はWindows側にも作用させない
        Assert.Equal(KeyboardHookDecision.SuppressOnly,
            Decide(0xFF, 0x00));
    }

    [Theory]
    [InlineData(0x13, 0x45, false, 0x48)] // Pause（フックではE1区別不可→vkで判定）
    [InlineData(0x90, 0x45, true, 0x53)]  // NumLock（拡張ビットが立っても）
    [InlineData(0x90, 0x45, false, 0x53)]
    [InlineData(0x2C, 0x37, true, 0x46)]  // PrintScreen
    public void TryGetHidUsage_VkOverrides(int vk, int scan, bool extended, int expected)
    {
        Assert.True(KeyboardHookPolicy.TryGetHidUsage(vk, scan, extended, out ushort hid));
        Assert.Equal((ushort)expected, hid);
    }
}
