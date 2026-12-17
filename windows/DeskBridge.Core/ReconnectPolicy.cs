namespace DeskBridge.Core;

/// <summary>
/// 自動再接続の指数バックオフ。Wi-Fi復帰直後は短く、長引くほど
/// 間隔を空けて探索・接続試行の負荷を抑える（上限30秒）。
/// </summary>
public static class ReconnectPolicy
{
    public static TimeSpan DelayForAttempt(int attempt)
    {
        if (attempt < 1) attempt = 1;
        double seconds = Math.Min(30.0, Math.Pow(2, attempt - 1));
        return TimeSpan.FromSeconds(seconds);
    }
}
