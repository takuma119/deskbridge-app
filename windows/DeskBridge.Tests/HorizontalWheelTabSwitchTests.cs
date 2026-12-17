using DeskBridge.Core;
using Xunit;

namespace DeskBridge.Tests;

public class HorizontalWheelTabSwitchTests
{
    [Fact]
    public void OneNotchRight_FiresNext_OneNotchLeft_FiresPrevious()
    {
        var switcher = new HorizontalWheelTabSwitcher();
        Assert.Equal(1, switcher.Feed(120, nowMs: 0));
        Assert.Equal(-1, switcher.Feed(-120, nowMs: 1000));
    }

    [Fact]
    public void SmallDeltas_AccumulateToThreshold()
    {
        var switcher = new HorizontalWheelTabSwitcher();
        Assert.Equal(0, switcher.Feed(40, nowMs: 0));
        Assert.Equal(0, switcher.Feed(40, nowMs: 50));
        Assert.Equal(1, switcher.Feed(40, nowMs: 100));
    }

    [Fact]
    public void Cooldown_SuppressesMultiFire_ThenFiresAgain()
    {
        var switcher = new HorizontalWheelTabSwitcher();
        Assert.Equal(1, switcher.Feed(120, nowMs: 0));
        // クールダウン中の連続スクロールは捨てる
        Assert.Equal(0, switcher.Feed(120, nowMs: 100));
        Assert.Equal(0, switcher.Feed(120, nowMs: 200));
        // クールダウン明けに来れば再度発火（チルト保持でタブ送り）
        Assert.Equal(1, switcher.Feed(120, nowMs: 300));
    }

    [Fact]
    public void DirectionReversal_ResetsAccumulation()
    {
        var switcher = new HorizontalWheelTabSwitcher();
        Assert.Equal(0, switcher.Feed(80, nowMs: 0));
        Assert.Equal(0, switcher.Feed(-80, nowMs: 50));
        Assert.Equal(-1, switcher.Feed(-40, nowMs: 100));
    }

    [Fact]
    public void StaleAccumulation_IsDiscarded()
    {
        var switcher = new HorizontalWheelTabSwitcher();
        Assert.Equal(0, switcher.Feed(80, nowMs: 0));
        // 500ms超あいたら前の累積は破棄される
        Assert.Equal(0, switcher.Feed(80, nowMs: 600));
        Assert.Equal(1, switcher.Feed(40, nowMs: 650));
    }

    [Fact]
    public void KeySequence_CtrlTab()
    {
        Assert.Equal(
            new[] { ((ushort)0xE0, true), ((ushort)0x2B, true),
                    ((ushort)0x2B, false), ((ushort)0xE0, false) },
            HorizontalWheelTabSwitcher.KeySequence(TabSwitchMode.CtrlTab, 1));
        Assert.Equal(
            new[] { ((ushort)0xE0, true), ((ushort)0xE1, true), ((ushort)0x2B, true),
                    ((ushort)0x2B, false), ((ushort)0xE1, false), ((ushort)0xE0, false) },
            HorizontalWheelTabSwitcher.KeySequence(TabSwitchMode.CtrlTab, -1));
    }

    [Fact]
    public void KeySequence_CmdShiftBracket_AndOff()
    {
        var next = HorizontalWheelTabSwitcher.KeySequence(
            TabSwitchMode.CmdShiftBracket, 1);
        Assert.Contains(((ushort)0x30, true), next); // ]
        var previous = HorizontalWheelTabSwitcher.KeySequence(
            TabSwitchMode.CmdShiftBracket, -1);
        Assert.Contains(((ushort)0x2F, true), previous); // [
        Assert.Empty(HorizontalWheelTabSwitcher.KeySequence(TabSwitchMode.Off, 1));
    }
}
