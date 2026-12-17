namespace DeskBridge.Core;

/// <summary>レターボックス表示矩形（ピクセル座標）。</summary>
public readonly record struct LetterboxRect(int X, int Y, int Width, int Height)
{
    public bool IsEmpty => Width <= 0 || Height <= 0;
}

/// <summary>
/// レターボックス矩形の計算と、表示領域内座標 → 正規化座標（0〜65535）変換。
/// 描画（Client）とマウス入力（M2）で同じ計算を共有する（DESIGN §3.4 / §4.2）。
/// UI非依存のため System.Drawing には依存しない。
/// </summary>
public static class Letterbox
{
    /// <summary>source を target 内にアスペクト比維持で収める矩形（中央寄せ）。</summary>
    public static LetterboxRect Fit(int sourceWidth, int sourceHeight, int targetWidth, int targetHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0 || targetWidth <= 0 || targetHeight <= 0)
            return new LetterboxRect(0, 0, Math.Max(0, targetWidth), Math.Max(0, targetHeight));

        double scale = Math.Min((double)targetWidth / sourceWidth, (double)targetHeight / sourceHeight);
        int width = Math.Max(1, (int)Math.Round(sourceWidth * scale));
        int height = Math.Max(1, (int)Math.Round(sourceHeight * scale));
        int x = (targetWidth - width) / 2;
        int y = (targetHeight - height) / 2;
        return new LetterboxRect(x, y, width, height);
    }

    /// <summary>
    /// 表示領域（rect）内のピクセル座標を正規化座標 0〜65535 に変換する。
    /// rect の左上ピクセルが (0,0)、右下ピクセルが (65535,65535) に対応する。
    /// rect 外（黒帯やウィンドウ外ドラッグ）は最も近い端にクランプする。
    /// rect が空の場合は false。
    /// </summary>
    public static bool TryNormalize(
        int pixelX, int pixelY, LetterboxRect rect, out ushort normalizedX, out ushort normalizedY)
    {
        normalizedX = 0;
        normalizedY = 0;
        if (rect.IsEmpty)
            return false;
        normalizedX = NormalizeAxis(pixelX - rect.X, rect.Width);
        normalizedY = NormalizeAxis(pixelY - rect.Y, rect.Height);
        return true;
    }

    private static ushort NormalizeAxis(int offset, int length)
    {
        if (length <= 1)
            return 0;
        double value = (double)offset * 65535.0 / (length - 1);
        if (value <= 0) return 0;
        if (value >= 65535.0) return 65535;
        return (ushort)Math.Round(value);
    }
}
