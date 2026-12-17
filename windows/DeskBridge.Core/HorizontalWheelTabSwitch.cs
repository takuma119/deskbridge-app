namespace DeskBridge.Core;

/// <summary>左右スクロール（水平ホイール）のタブ切替変換の割当。</summary>
public enum TabSwitchMode
{
    /// <summary>変換しない（水平スクロールとしてそのまま送る）。</summary>
    Off = 0,
    /// <summary>右=Ctrl+Tab（次のタブ）、左=Ctrl+Shift+Tab（前のタブ）。</summary>
    CtrlTab = 1,
    /// <summary>右=Cmd+Shift+]（次のタブ）、左=Cmd+Shift+[（前のタブ）。</summary>
    CmdShiftBracket = 2,
}

/// <summary>
/// 水平ホイールデルタをタブ切替の発火判定へ変換する（DESIGN §13決定ログ
/// 2026-12-17）。Logi Options+ で左右スクロールにタブ切替を割り当てて
/// いても、注入イベントは対象外で効かないため DeskBridge 側で変換する。
///
/// - デルタを累積し、閾値（120=1ノッチ）に達したら1回だけ発火する。
///   高精細ホイールの小さいデルタの連続でも取りこぼさない。
/// - 発火後はクールダウン中デルタを捨て、連続スクロールでの
///   多重発火（タブが一気に何枚も進む）を抑える。チルト保持で
///   イベントが来続ければクールダウンごとに1回発火する。
/// - 方向が逆転したら累積をリセットする。累積は短時間（500ms）
///   途切れたら破棄し、間を置いた小さいデルタ同士で誤発火しない。
/// </summary>
public sealed class HorizontalWheelTabSwitcher
{
    /// <summary>発火閾値（Windows ホイールデルタ 120=1ノッチ）。</summary>
    public const int Threshold = 120;
    /// <summary>発火後の多重発火抑止期間。</summary>
    public const long CooldownMs = 300;
    /// <summary>累積を保持する最大のイベント間隔。</summary>
    public const long AccumulateWindowMs = 500;

    private int _accumulated;
    private long _lastFeedAtMs = long.MinValue;
    private long _cooldownUntilMs = long.MinValue;

    /// <summary>
    /// デルタ（正=右、負=左）を投入し、発火する方向を返す
    /// （+1=次のタブ、-1=前のタブ、0=発火しない）。
    /// </summary>
    public int Feed(int delta, long nowMs)
    {
        if (delta == 0)
            return 0;
        if (nowMs < _cooldownUntilMs)
            return 0; // クールダウン中は捨てる（溜めて後で一気に発火させない）
        if (nowMs - _lastFeedAtMs > AccumulateWindowMs
            || Math.Sign(delta) != Math.Sign(_accumulated))
            _accumulated = 0;
        _lastFeedAtMs = nowMs;
        _accumulated += delta;
        if (Math.Abs(_accumulated) < Threshold)
            return 0;
        int direction = Math.Sign(_accumulated);
        _accumulated = 0;
        _cooldownUntilMs = nowMs + CooldownMs;
        return direction;
    }

    public void Reset()
    {
        _accumulated = 0;
        _lastFeedAtMs = long.MinValue;
        _cooldownUntilMs = long.MinValue;
    }

    // HID Usage（protocol/keymap.json が正本）
    private const ushort HidTab = 0x2B;
    private const ushort HidBracketLeft = 0x2F;
    private const ushort HidBracketRight = 0x30;
    private const ushort HidLeftCtrl = 0xE0;
    private const ushort HidLeftShift = 0xE1;
    private const ushort HidLeftCommand = 0xE3;

    /// <summary>
    /// 割当と方向から送るキー列（押下→解放）を返す。修飾キーも
    /// 押下/解放として送り、Mac 側で flagsChanged として注入させる
    /// （Win+矢印の SendCommandArrow と同じ方式）。
    /// </summary>
    public static IReadOnlyList<(ushort HidUsage, bool Down)> KeySequence(
        TabSwitchMode mode, int direction)
    {
        bool next = direction > 0;
        return mode switch
        {
            TabSwitchMode.CtrlTab when next => new[]
            {
                (HidLeftCtrl, true), (HidTab, true),
                (HidTab, false), (HidLeftCtrl, false),
            },
            TabSwitchMode.CtrlTab => new[]
            {
                (HidLeftCtrl, true), (HidLeftShift, true), (HidTab, true),
                (HidTab, false), (HidLeftShift, false), (HidLeftCtrl, false),
            },
            TabSwitchMode.CmdShiftBracket => new[]
            {
                (HidLeftCommand, true), (HidLeftShift, true),
                (next ? HidBracketRight : HidBracketLeft, true),
                (next ? HidBracketRight : HidBracketLeft, false),
                (HidLeftShift, false), (HidLeftCommand, false),
            },
            _ => Array.Empty<(ushort, bool)>(),
        };
    }
}
