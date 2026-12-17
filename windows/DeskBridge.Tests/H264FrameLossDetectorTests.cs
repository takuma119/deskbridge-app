using DeskBridge.Core;
using Xunit;

namespace DeskBridge.Tests;

public class H264FrameLossDetectorTests
{
    // SPS: profile100, log2_max_frame_num_minus4=0（frame_num 4bit）,
    // poc_type=0, max_num_ref_frames=1, gaps許容=0
    private static readonly byte[] Sps = { 0x00, 0x00, 0x00, 0x01, 0x67, 0x64, 0x00, 0x28, 0xAC, 0xE9 };
    private static readonly byte[] Pps = { 0x00, 0x00, 0x00, 0x01, 0x68, 0xCE, 0x38, 0x80 };

    // IDRスライス: first_mb=0, slice_type=2(I), pps_id=0, frame_num=0
    private static byte[] Idr() => Concat(Sps, Pps,
        new byte[] { 0x00, 0x00, 0x00, 0x01, 0x65, 0xB8, 0x80 });

    // Pスライス: first_mb=0, slice_type=0(P), pps_id=0, frame_num=n（4bit）
    private static byte[] PFrame(int frameNum)
    {
        // ビット列 111 + frame_num(4bit) + trailing 1
        byte slice = (byte)(0b1110_0001 | (frameNum << 1));
        return new byte[] { 0x00, 0x00, 0x00, 0x01, 0x41, slice };
    }

    private static byte[] Concat(params byte[][] parts) =>
        parts.SelectMany(p => p).ToArray();

    [Fact]
    public void ConsecutiveFramesAreNotLoss()
    {
        var detector = new H264FrameLossDetector();
        Assert.False(detector.Observe(Idr()));       // frame_num 0
        Assert.False(detector.Observe(PFrame(1)));
        Assert.False(detector.Observe(PFrame(2)));
        Assert.False(detector.Observe(PFrame(3)));
    }

    [Fact]
    public void FrameNumGapIsLossImmediately()
    {
        var detector = new H264FrameLossDetector();
        Assert.False(detector.Observe(Idr()));
        Assert.False(detector.Observe(PFrame(1)));
        // frame_num 2 が欠落。3 の到着時点で検知する（統計待ちなし）
        Assert.True(detector.Observe(PFrame(3)));
        // 同じ欠落で繰り返し発火しない
        Assert.False(detector.Observe(PFrame(4)));
    }

    [Fact]
    public void IdrResetsBaseline()
    {
        var detector = new H264FrameLossDetector();
        Assert.False(detector.Observe(Idr()));
        Assert.True(detector.Observe(PFrame(5))); // 欠落
        Assert.False(detector.Observe(Idr()));    // IDRで回復
        Assert.False(detector.Observe(PFrame(1)));
    }

    [Fact]
    public void FrameNumWrapsAround()
    {
        var detector = new H264FrameLossDetector();
        Assert.False(detector.Observe(Idr()));
        for (int n = 1; n <= 15; n++)
            Assert.False(detector.Observe(PFrame(n)));
        Assert.False(detector.Observe(PFrame(0))); // 4bit巡回
        Assert.True(detector.Observe(PFrame(2)));  // 1が欠落
    }

    [Fact]
    public void DuplicateFrameIsNotLoss()
    {
        var detector = new H264FrameLossDetector();
        Assert.False(detector.Observe(Idr()));
        Assert.False(detector.Observe(PFrame(1)));
        Assert.False(detector.Observe(PFrame(1))); // 重複
        Assert.False(detector.Observe(PFrame(2)));
    }

    [Fact]
    public void WithoutSpsNothingIsDetected()
    {
        var detector = new H264FrameLossDetector();
        // SPS未受信ではframe_numのビット数が分からない
        Assert.False(detector.Observe(PFrame(1)));
        Assert.False(detector.Observe(PFrame(3)));
    }

    [Fact]
    public void ResetClearsBaseline()
    {
        var detector = new H264FrameLossDetector();
        Assert.False(detector.Observe(Idr()));
        Assert.False(detector.Observe(PFrame(1)));
        detector.Reset();
        Assert.False(detector.Observe(Idr()));
        Assert.False(detector.Observe(PFrame(1)));
    }
}
