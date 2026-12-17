namespace DeskBridge.Core;

/// <summary>
/// 容量上限付き FIFO フレームキュー（UI非依存、テスト対象）。
///
/// 従来の容量1「最新のみ」スロットでは、デコードが一瞬遅れるだけで
/// 未デコードフレームを上書きし、H.264 の参照チェーンが切れて
/// IDR待ち（両側500ms間引きで滞在約550ms）が繰り返し発生した
/// （2026-12-17 本人ログ）。容量3（60fpsで最大約50ms）で瞬間的な
/// 遅れを吸収し、参照チェーンを保つ。溢れた場合は最古を捨て、
/// 残りの先頭がキーフレームでなければ参照破綻として知らせる。
/// 溜め込みによる遅延は呼び出し側の期限切れ判定（150ms）で抑える。
/// </summary>
public sealed class BoundedFrameQueue<T> where T : class
{
    private readonly object _lock = new();
    private readonly Queue<T> _queue = new();
    private readonly int _capacity;
    private readonly Func<T, bool> _isKeyFrame;
    private bool _referenceBroken;
    private long _droppedCount;

    private readonly ManualResetEventSlim _available = new(false);

    public BoundedFrameQueue(int capacity, Func<T, bool> isKeyFrame)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _capacity = capacity;
        _isKeyFrame = isKeyFrame;
    }

    /// <summary>溢れて捨てたフレーム数。</summary>
    public long DroppedCount => Interlocked.Read(ref _droppedCount);

    public void Put(T frame)
    {
        lock (_lock)
        {
            _queue.Enqueue(frame);
            while (_queue.Count > _capacity)
            {
                _queue.Dequeue();
                Interlocked.Increment(ref _droppedCount);
                // 捨てたフレームを参照する P フレームが先頭に残る場合は
                // 参照破綻。先頭がキーフレームならチェーンはそこから再開できる
                if (_queue.Count > 0 && !_isKeyFrame(_queue.Peek()))
                    _referenceBroken = true;
            }
        }
        _available.Set();
    }

    /// <summary>
    /// フレームが来るまで待ち、最古の1枚を取り出す。
    /// タイムアウト・キャンセル時は null。
    /// </summary>
    public T? Take(TimeSpan timeout, CancellationToken cancellationToken,
        out bool referenceBroken)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!cancellationToken.IsCancellationRequested)
        {
            lock (_lock)
            {
                if (_queue.Count > 0)
                {
                    T frame = _queue.Dequeue();
                    referenceBroken = _referenceBroken;
                    _referenceBroken = false;
                    if (_queue.Count == 0)
                        _available.Reset();
                    return frame;
                }
            }
            TimeSpan remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                break;
            _available.Wait(remaining);
        }
        referenceBroken = false;
        return null;
    }

    public void Clear()
    {
        lock (_lock)
        {
            _queue.Clear();
            _referenceBroken = false;
        }
        _available.Reset();
    }
}
