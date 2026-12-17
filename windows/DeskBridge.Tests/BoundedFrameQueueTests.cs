using DeskBridge.Core;
using Xunit;

namespace DeskBridge.Tests;

/// <summary>容量3 FIFO フレームキュー（参照破綻の吸収）。</summary>
public class BoundedFrameQueueTests
{
    private sealed record Frame(int Id, bool Key);

    private static BoundedFrameQueue<Frame> NewQueue() =>
        new(capacity: 3, isKeyFrame: f => f.Key);

    private static Frame Take(BoundedFrameQueue<Frame> q, out bool broken)
    {
        Frame? frame = q.Take(TimeSpan.FromMilliseconds(100),
            CancellationToken.None, out broken);
        Assert.NotNull(frame);
        return frame;
    }

    [Fact]
    public void FifoOrder_WithinCapacity_NoDrop()
    {
        var q = NewQueue();
        q.Put(new Frame(1, Key: true));
        q.Put(new Frame(2, Key: false));
        q.Put(new Frame(3, Key: false));

        Assert.Equal(1, Take(q, out bool b1).Id);
        Assert.False(b1);
        Assert.Equal(2, Take(q, out _).Id);
        Assert.Equal(3, Take(q, out _).Id);
        Assert.Equal(0, q.DroppedCount);
    }

    [Fact]
    public void Overflow_DropsOldest_ReferenceBroken()
    {
        var q = NewQueue();
        q.Put(new Frame(1, Key: true));
        q.Put(new Frame(2, Key: false));
        q.Put(new Frame(3, Key: false));
        q.Put(new Frame(4, Key: false)); // 1を捨てる → 先頭2は参照破綻

        Assert.Equal(1, q.DroppedCount);
        Assert.Equal(2, Take(q, out bool broken).Id);
        Assert.True(broken);
        // 破綻フラグは一度だけ通知される
        Assert.Equal(3, Take(q, out bool broken2).Id);
        Assert.False(broken2);
    }

    [Fact]
    public void Overflow_HeadIsKeyFrame_NoReferenceBroken()
    {
        var q = NewQueue();
        q.Put(new Frame(1, Key: false));
        q.Put(new Frame(2, Key: true));
        q.Put(new Frame(3, Key: false));
        q.Put(new Frame(4, Key: false)); // 1を捨てる → 先頭2はIDR

        Assert.Equal(1, q.DroppedCount);
        Assert.Equal(2, Take(q, out bool broken).Id);
        Assert.False(broken);
    }

    [Fact]
    public void Clear_ResetsQueueAndBrokenFlag()
    {
        var q = NewQueue();
        q.Put(new Frame(1, Key: true));
        q.Put(new Frame(2, Key: false));
        q.Put(new Frame(3, Key: false));
        q.Put(new Frame(4, Key: false));
        q.Clear();
        q.Put(new Frame(5, Key: true));

        Assert.Equal(5, Take(q, out bool broken).Id);
        Assert.False(broken);
    }
}
