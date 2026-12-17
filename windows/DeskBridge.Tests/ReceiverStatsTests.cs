using DeskBridge.Core;
using Xunit;

namespace DeskBridge.Tests;

public class ReceiverStatsTests
{
    [Fact]
    public void ReportSerializesToControlJson()
    {
        var report = new ReceiverStatsReport(
            ReceivedFrames: 58, DroppedFrames: 2, StaleFrames: 1,
            IdrWaitEntries: 0, JitterMilliseconds: 12.34);
        Assert.Equal(
            "{\"type\":\"receiver-stats\",\"receivedFrames\":58,"
            + "\"droppedFrames\":2,\"staleFrames\":1,\"idrWaitEntries\":0,"
            + "\"jitterMs\":12.3,\"adaptiveMode\":\"quality\"}",
            report.ToJson());
    }

    [Fact]
    public void ReportCarriesLegacyModeForComparison()
    {
        var report = new ReceiverStatsReport(
            ReceivedFrames: 60, DroppedFrames: 0, StaleFrames: 0,
            IdrWaitEntries: 0, JitterMilliseconds: 2,
            AdaptiveMode: "legacy");
        Assert.Contains("\"adaptiveMode\":\"legacy\"", report.ToJson());
        // 未知の値は新制御へ寄せる
        var unknown = report with { AdaptiveMode = "bogus" };
        Assert.Contains("\"adaptiveMode\":\"quality\"", unknown.ToJson());
    }

    [Fact]
    public void JitterStaysNearZeroForSteadyArrival()
    {
        var jitter = new JitterEstimator();
        // 60fps: RTP 1500刻み（90kHz）、到着も正確に同じ間隔
        for (int i = 0; i < 120; i++)
            jitter.Observe((uint)(i * 1500), i * 16667, 1_000_000);
        Assert.True(jitter.JitterMilliseconds < 0.1);
    }

    [Fact]
    public void JitterGrowsWithArrivalVariation()
    {
        var jitter = new JitterEstimator();
        for (int i = 0; i < 120; i++)
        {
            long arrival = i * 16667 + (i % 2 == 0 ? 0 : 20000);
            jitter.Observe((uint)(i * 1500), arrival, 1_000_000);
        }
        Assert.True(jitter.JitterMilliseconds > 5);
    }

    [Fact]
    public void JitterIgnoresStillScreenGaps()
    {
        var jitter = new JitterEstimator();
        jitter.Observe(0, 0, 1_000_000);
        // 5秒空いて次のフレーム（静止画面）。ジッタに数えない
        jitter.Observe(450_000, 5_000_000, 1_000_000);
        Assert.Equal(0, jitter.JitterMilliseconds);
    }
}
