namespace DeskBridge.Client.Media;

/// <summary>
/// レターボックス矩形の計算。計算本体は DeskBridge.Core.Letterbox にあり、
/// 描画とM2のマウス座標変換で同じ計算を共有する（DESIGN §3.4 / §4.2）。
/// ここは System.Drawing.Rectangle への変換だけを行う薄いラッパ。
/// </summary>
internal static class Letterbox
{
    /// <summary>source を target 内にアスペクト比維持で収める矩形（中央寄せ）。</summary>
    public static Rectangle Fit(int sourceWidth, int sourceHeight, int targetWidth, int targetHeight)
    {
        Core.LetterboxRect rect = Core.Letterbox.Fit(sourceWidth, sourceHeight, targetWidth, targetHeight);
        return new Rectangle(rect.X, rect.Y, rect.Width, rect.Height);
    }
}
