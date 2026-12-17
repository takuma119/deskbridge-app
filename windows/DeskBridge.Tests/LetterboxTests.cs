using DeskBridge.Core;
using Xunit;

namespace DeskBridge.Tests;

public class LetterboxTests
{
    [Fact]
    public void Fit_SameAspect_FillsTarget()
    {
        Assert.Equal(new LetterboxRect(0, 0, 1920, 1200), Letterbox.Fit(1920, 1200, 1920, 1200));
    }

    [Fact]
    public void Fit_WiderTarget_AddsSideBars()
    {
        // 1920x1200 (16:10) を 1920x1080 (16:9) へ: 高さ基準で幅1728、左右96ずつ
        Assert.Equal(new LetterboxRect(96, 0, 1728, 1080), Letterbox.Fit(1920, 1200, 1920, 1080));
    }

    [Fact]
    public void Fit_TallerTarget_AddsTopBottomBars()
    {
        // 1920x1200 を 1280x1280 へ: 幅基準で高さ800、上下240ずつ
        Assert.Equal(new LetterboxRect(0, 240, 1280, 800), Letterbox.Fit(1920, 1200, 1280, 1280));
    }

    [Fact]
    public void Fit_InvalidSource_ReturnsTarget()
    {
        Assert.Equal(new LetterboxRect(0, 0, 800, 600), Letterbox.Fit(0, 0, 800, 600));
    }

    [Fact]
    public void TryNormalize_Corners_MapToExtremes()
    {
        var rect = new LetterboxRect(96, 0, 1728, 1080);
        Assert.True(Letterbox.TryNormalize(96, 0, rect, out ushort x0, out ushort y0));
        Assert.Equal((ushort)0, x0);
        Assert.Equal((ushort)0, y0);
        Assert.True(Letterbox.TryNormalize(96 + 1728 - 1, 1079, rect, out ushort x1, out ushort y1));
        Assert.Equal((ushort)65535, x1);
        Assert.Equal((ushort)65535, y1);
    }

    [Fact]
    public void TryNormalize_Center_IsApproximatelyHalf()
    {
        var rect = new LetterboxRect(0, 0, 1920, 1200);
        Assert.True(Letterbox.TryNormalize(960, 600, rect, out ushort x, out ushort y));
        Assert.InRange(x, 32700, 32850);
        Assert.InRange(y, 32700, 32850);
    }

    [Fact]
    public void TryNormalize_OutsideRect_ClampsToEdge()
    {
        var rect = new LetterboxRect(96, 10, 1728, 1080);
        // 左の黒帯・上方向は 0 に、右下方向は 65535 にクランプ（ドラッグ時の端張り付き）
        Assert.True(Letterbox.TryNormalize(0, -50, rect, out ushort x0, out ushort y0));
        Assert.Equal((ushort)0, x0);
        Assert.Equal((ushort)0, y0);
        Assert.True(Letterbox.TryNormalize(5000, 5000, rect, out ushort x1, out ushort y1));
        Assert.Equal((ushort)65535, x1);
        Assert.Equal((ushort)65535, y1);
    }

    [Fact]
    public void TryNormalize_EmptyRect_ReturnsFalse()
    {
        Assert.False(Letterbox.TryNormalize(10, 10, new LetterboxRect(0, 0, 0, 0), out _, out _));
    }
}
