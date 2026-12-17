using System.Diagnostics;

namespace DeskBridge.Client.Media;

/// <summary>受信したH.264アクセスユニット1個（Annex-B、長スタートコード区切り）。</summary>
internal sealed class VideoFrame
{
    public required byte[] Data { get; init; }
    public required uint RtpTimestamp { get; init; }
    public required long ArrivalTimestamp { get; init; } // Stopwatch.GetTimestamp()
    public required bool IsKeyFrame { get; init; }      // IDR (NAL type 5) を含む
    // frame_num欠番を検知したフレーム（参照が壊れているので表示しない）。
    // 受信コールバックで付けるためinitではなくset
    public bool ReferenceBroken { get; set; }

    public double AgeMilliseconds =>
        (Stopwatch.GetTimestamp() - ArrivalTimestamp) * 1000.0 / Stopwatch.Frequency;
}
