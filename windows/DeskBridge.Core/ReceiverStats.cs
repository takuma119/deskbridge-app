using System.Globalization;

namespace DeskBridge.Core;

/// <summary>
/// 適応ビットレート制御（M4）用の受信統計。windowsが約1秒間隔で
/// controlチャネルへJSONで送り、nmacがエンコーダ設定を調整する。
/// REMB/PLIは実機で届かないため自前統計が入力になる（DESIGN §6.1）。
/// 値はすべて直前区間の差分（累計ではない）。
/// </summary>
public sealed record ReceiverStatsReport(
    long ReceivedFrames,
    long DroppedFrames,
    long StaleFrames,
    long IdrWaitEntries,
    double JitterMilliseconds,
    // 適応制御モード（"quality"=新・画質優先 / "legacy"=旧、比較用）。
    // 旧版nmacは未知フィールドとして無視する
    string AdaptiveMode = "quality")
{
    public string ToJson() =>
        "{\"type\":\"receiver-stats\""
        + ",\"receivedFrames\":" + ReceivedFrames
        + ",\"droppedFrames\":" + DroppedFrames
        + ",\"staleFrames\":" + StaleFrames
        + ",\"idrWaitEntries\":" + IdrWaitEntries
        + ",\"jitterMs\":"
        + JitterMilliseconds.ToString("F1", CultureInfo.InvariantCulture)
        + ",\"adaptiveMode\":\""
        + (AdaptiveMode == "legacy" ? "legacy" : "quality") + "\""
        + "}";
}

/// <summary>
/// RTPタイムスタンプ（90kHz）と到着時刻の差からジッタを推定する
/// （RFC 3550の推定式 J += (|D| - J) / 16）。静止画面でフレーム
/// 間隔が空く場合は対象外にする（間隔自体は悪化信号ではない）。
/// </summary>
public sealed class JitterEstimator
{
    private uint _lastRtpTimestamp;
    private long _lastArrivalTicks;
    private bool _hasPrevious;
    private double _jitterMs;

    public double JitterMilliseconds => _jitterMs;

    /// <param name="arrivalTicks">Stopwatch.GetTimestamp() の値。</param>
    /// <param name="ticksPerSecond">Stopwatch.Frequency。</param>
    public void Observe(uint rtpTimestamp, long arrivalTicks, long ticksPerSecond)
    {
        if (_hasPrevious && ticksPerSecond > 0)
        {
            // RTPは32bit巡回するので符号付き差分で取る
            int rtpDelta = unchecked((int)(rtpTimestamp - _lastRtpTimestamp));
            double expectedMs = rtpDelta / 90.0; // 90kHzクロック
            double actualMs =
                (arrivalTicks - _lastArrivalTicks) * 1000.0 / ticksPerSecond;
            // 1秒超の間隔（静止画面・再接続）はジッタとして数えない
            if (expectedMs is > 0 and < 1000 && actualMs < 1000)
            {
                double deviation = Math.Abs(actualMs - expectedMs);
                _jitterMs += (deviation - _jitterMs) / 16.0;
            }
        }
        _lastRtpTimestamp = rtpTimestamp;
        _lastArrivalTicks = arrivalTicks;
        _hasPrevious = true;
    }

    public void Reset()
    {
        _hasPrevious = false;
        _jitterMs = 0;
    }
}
