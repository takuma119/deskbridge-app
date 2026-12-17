using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DeskBridge.Client.Net;
using DeskBridge.Core;

namespace DeskBridge.Client.Input;

/// <summary>
/// Raw Input（WM_INPUT）でキーボード/マウスを取得し、入力メッセージとして送る（M2）。
///
/// - 送信するのはキャプチャ中（接続中かつウィンドウ前面）のみ。
///   キャプチャ開始/終了の判定は MainForm が行い <see cref="SetCaptureActive"/> で通知する。
/// - 「送信可否（キャプチャ）」と「抑止登録（フック＋フォールバック
///   ホットキー）」は分離する（§13決定ログ 2026-12-17）。フックは
///   プロセス起動直後に設置し非キャプチャ中は素通し、自己診断は
///   キャプチャ切替から独立したプロセス寿命の状態機械として接続前に
///   一度確定させる。ホットキーは接続中（<see cref="SetSuppressionActive"/>）
///   は一時的な非アクティブ化でも登録維持し、切断・解除・終了でのみ外す。
///   キャプチャ開始/終了のたびに登録を張り替えないことで、Winキー等で
///   非アクティブ化するたび経路確定が先送りされる構造をなくす。
/// - マウス移動は表示領域→正規化座標（0〜65535）に変換し、約111Hz（9ms間隔）に
///   間引いて input-move へ。間引きで落とした最新位置はタイマーで追送する（末尾保証）。
/// - ボタン/ホイール/キーは input-event へ即時送信。ボタン/ホイールには座標を含める。
/// - キャプチャ終了（フォーカス喪失・切断）時は release-all を送って状態を初期化する
///   （押しっぱなし防止、DESIGN §4.3）。
///
/// キーボードは WH_KEYBOARD_LL 低レベルフックで取得し、キャプチャ中は
/// 原則すべてのキーを Windows 側で抑止して Mac へ送る（判定は
/// <see cref="KeyboardHookPolicy"/>）。これにより CapsLock が Windows 本体で
/// 反転せず、Win+矢印・Alt+Tab・Ctrl+Esc 等も Mac へ届く。非キャプチャ中は
/// フックは素通しのみ（他アプリのキーを奪わない）。Alt+F4 は緊急脱出として通す。
/// フック設置に失敗した場合は Raw Input キーボードへフォールバックする
/// （その場合 OS ショートカットは奪えない）。
/// 冗長化: WH_KEYBOARD_LL はコールバックのタイムアウト等で Windows に
/// 無言で外されることがあり、その場合フック経路だけだとキーボードが
/// 全滅する（マウスは Raw Input のため正常に見える）。そのため送信は
/// フックと Raw Input の両経路で行い、同一キーの近接重複を抑止する。
/// フックが生きていれば抑止+送信、死んでいれば Raw Input 送信のみで
/// 動作継続する（CapsLock/Winキーの抑止だけ効かなくなる）。
/// フックは描画・ログ等で忙しい UI スレッドから分離し、最小再現
/// （spikes/hook-test）と同じ自前 GetMessage ループの専用スレッドから
/// 設置する。最小再現では CapsLock 含め発火を確認済み（2026-12-17
/// 本人実測）だが、クライアントでは UI スレッド設置＋コールバック
/// 極小化後も hook=0 のままコールバックが一度も来なかった。UI
/// スレッドは WM_INPUT（マウス移動）・ログ描画・統計タイマー等で
/// メッセージキューが混み、フック配送が LowLevelHooksTimeout に
/// 触れて無言解除される疑いがあるため、常時アイドルな専用スレッドで
/// 受ける。コールバックは「抑止判定＋キュー投入」だけに極小化し、
/// 送信・ログ・状態更新は UI スレッドへ投げたキュー処理側で行う。
/// 設置直後と定期リフレッシュ時に SendInput 合成キー（F24）で
/// 自己診断し、不発を一度検知したら RegisterHotKey フォールバック
/// 経路にプロセス終了まで固定する（張り直し・経路切替の繰り返しは
/// 動作不安定の原因になるためしない。§13決定ログ 2026-12-17）。
/// PowerToys Keyboard Manager の単キー再マップ由来の CapsLock/英数と
/// 付随 Shift は、合成イベントでも抑止して物理 CapsLock として送る
/// （判定は <see cref="KeyboardHookPolicyEngine"/>）。Raw Input 側でも
/// 同由来の Shift は落とし、CapsLock/英数は二重経路の片側として残す。
/// </summary>
internal sealed class RawInputCapture : IDisposable
{
    private const int WmInput = 0x00FF;
    // Logi Options+ 等が Raw Input に出さずウィンドウメッセージだけで
    // 届ける場合の代替経路（MX Ergo 戻る/進む・チルト水平ホイール）
    private const int WmXButtonDown = 0x020B;
    private const int WmXButtonUp = 0x020C;
    private const int WmMouseHWheel = 0x020E;
    private const int WmHotkey = 0x0312;
    private const uint RidInput = 0x10000003;
    private const uint RimTypeMouse = 0;
    private const uint RimTypeKeyboard = 1;

    // RAWKEYBOARD.Flags
    private const ushort RiKeyBreak = 0x0001;
    private const ushort RiKeyE0 = 0x0002;
    private const ushort RiKeyE1 = 0x0004;

    // RAWMOUSE.usFlags
    private const ushort MouseMoveAbsolute = 0x0001;
    private const ushort MouseVirtualDesktop = 0x0002;

    // RAWMOUSE.usButtonFlags
    private const ushort RiMouseLeftDown = 0x0001;
    private const ushort RiMouseLeftUp = 0x0002;
    private const ushort RiMouseRightDown = 0x0004;
    private const ushort RiMouseRightUp = 0x0008;
    private const ushort RiMouseMiddleDown = 0x0010;
    private const ushort RiMouseMiddleUp = 0x0020;
    private const ushort RiMouseButton4Down = 0x0040;
    private const ushort RiMouseButton4Up = 0x0080;
    private const ushort RiMouseButton5Down = 0x0100;
    private const ushort RiMouseButton5Up = 0x0200;
    private const ushort RiMouseWheel = 0x0400;
    private const ushort RiMouseHWheel = 0x0800;

    /// <summary>マウス移動の送信間隔下限（約111Hz。DESIGN §4.2 の60〜120Hz）。</summary>
    private static readonly long MoveIntervalTicks =
        (long)(Stopwatch.Frequency * 0.009);

    private readonly Control _videoPanel;
    private readonly Func<PeerSession?> _getSession;
    private readonly Func<(int Width, int Height)> _getSourceSize;
    private readonly Action<string> _log;
    private readonly Action _onReleaseShortcut;
    private readonly Action? _onToggleFullscreen;
    private long _lastFullscreenToggleAt; // フック/Raw二重経路の多重トグル抑止

    // WH_KEYBOARD_LL（プロセス起動直後に設置し終了まで保持。非キャプチャ中は
    // 素通し。デリゲートは GC されないよう保持する）
    private const int WhKeyboardLl = 13;
    private const uint WmQuit = 0x0012;
    // 自己診断用合成キー（F24。通常キーボードに無く、ExtraInfo で識別する）
    private const int VkF24 = 0x87;
    private const long SelfTestExtraInfo = 0x44425354; // "DBST"
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;
    private const uint LlkfExtended = 0x01;
    private const uint LlkfAltDown = 0x20;
    private const uint LlkfInjected = 0x10;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    private readonly LowLevelKeyboardProc _hookProc;
    private IntPtr _hookHandle = IntPtr.Zero;
    // フック専用スレッド（自前 GetMessage ループでコールバックを受ける）
    private Thread? _hookThread;
    private uint _hookThreadId;
    // フック設置の世代。設置/解除はUIスレッドを待たせない（Wait/Join廃止）
    // ため、遅れて起動した旧スレッドが新しい設置を上書きしないよう照合する
    private int _hookInstallGeneration;
    private readonly object _hookLifecycleLock = new();
    // ログ用の絶対経過の起点（プロセス起動相当）。キャプチャ開始からの
    // 相対値では総経過が見えず、安定までの時間の切り分けができなかった
    private static readonly long ProcessStartedAt = Stopwatch.GetTimestamp();
    private long _connectedAt; // 抑止登録開始（接続）時刻。0=未接続
    // ポリシー/判定用ミラーの排他（フック専用スレッドと UI スレッドの
    // FlushPendingShift / ResetState が触る。保持は判定の間だけ）
    private readonly object _hookPolicyLock = new();
    // コールバック到達カウンタ（早期リターンの前に数える。不発と
    // 「来ているが早期リターン」を区別するための診断用）
    private int _hookCallbackCount;
    private int _selfTestCount;
    // 無言解除/不発検知用: 設置時点のカウンタ snapshot
    private int _hookCountAtInstall;
    private int _rawCountAtInstall;
    private bool _hookDeadWarned;
    private readonly KeyboardHookPolicyEngine _hookPolicy = new();
    // コールバック側の修飾状態ミラー（判定用。送信側の _modifiers とは別に
    // コールバック内で同期更新し、キュー処理の遅れに判定を依存させない）
    private readonly ModifierTracker _hookModifiers = new();
    // コールバック→キュー処理へ渡すイベント。コールバックは投入して即戻る
    private readonly ConcurrentQueue<HookKeyEvent> _hookQueue = new();
    private int _hookDrainPosted;

    /// <summary>フックコールバックで判定済みのキーイベント（キュー処理用）。</summary>
    private readonly record struct HookKeyEvent(
        KeyboardHookOutcome Outcome,
        ushort? HidUsage,
        bool Down,
        int VkCode,
        int ScanCode,
        uint Flags,
        bool Injected,
        long ExtraInfo,
        bool HasPendingShift,
        string? ExceptionMessage = null);
    private System.Threading.Timer? _pendingShiftTimer;
    private bool _loggedPowerToysNormalization;

    private readonly ModifierTracker _modifiers = new();
    // 診断カウンタ（キャプチャ終了時にログへ出す）
    private int _hookKeyCount;
    private int _rawKeyCount;
    private int _sentKeyCount;
    private int _dedupedKeyCount;
    // フック/Raw Input 二重送信の抑止（同一キー・同一方向が別経路から
    // 近接して来たら後着を捨てる。オートリピートは同経路のため通る）
    private (ushort Hid, bool Down, long At, bool FromHook)? _lastKeySent;
    private readonly HashSet<ushort> _pressedKeys = new();
    private readonly HashSet<int> _loggedUnmappedKeys = new();
    private MouseButtonsMask _buttons;
    // Raw Input 経路と代替経路の二重送信抑止（直近のRaw受信時刻）
    private long _lastRawBackAt;
    private long _lastRawForwardAt;
    private long _lastRawHWheelAt;
    private short _lastRawHWheelDelta;
    private bool _loggedRawBackForward;
    private bool _loggedRawHWheel;
    private bool _loggedFallbackButton;
    private bool _loggedFallbackHWheel;
    // 戻る/進む・水平ホイールの経路診断（キャプチャ終了時に集約表示）
    private int _rawBackForwardCount;
    private int _fallbackBackForwardCount;
    private int _rawHWheelCount;
    private int _fallbackHWheelCount;
    private int _sentBackForwardCount;
    private int _sentHWheelCount;
    private int _sentTabSwitchCount;
    // 左右スクロール→タブ切替変換（設定UIから変更。既定はCtrl+Tab）
    private readonly HorizontalWheelTabSwitcher _tabSwitcher = new();
    private volatile TabSwitchMode _tabSwitchMode = TabSwitchMode.CtrlTab;

    /// <summary>左右スクロールのタブ切替変換の割当（Offで水平スクロール）。</summary>
    public TabSwitchMode TabSwitchMode
    {
        get => _tabSwitchMode;
        set
        {
            _tabSwitchMode = value;
            _tabSwitcher.Reset();
        }
    }
    private uint _moveSequence;
    private long _lastMoveSentAt;
    private (ushort X, ushort Y)? _pendingMove;
    private System.Threading.Timer? _pendingMoveTimer;
    private bool _registered;
    private IntPtr _targetWindow;
    // RegisterHotKey フォールバック（フック自己診断NG時のみ有効化。
    // CapsLock / Win+矢印を windows 側で反応させず Mac へ送る代替策）
    private bool _hotkeysRegistered;
    // 自己診断NGを一度でも検知したらプロセス終了までフォールバック経路に
    // 固定する（キャプチャ開始直後の約1秒だけ Raw Input 経路、以降
    // ホットキー経路、という経路切替が不安定さの原因だった）
    private bool _fallbackLatched;
    private bool _fallbackLogShown;
    // フック専用スレッドからも読む（CapsLock送信者の一本化判定）
    private volatile bool _capsHotkeyRegistered;
    // 非キャプチャ中のホットキー素通し再注入の識別子とガード期限。
    // 再注入した合成CapsLock（PowerToys再マップで英数化する場合含む）が
    // キャプチャ開始直後にフック/Raw InputからMacへ送られ、意図しない
    // 英/日切替になるのを防ぐ
    private const long ReinjectExtraInfo = 0x4442524A; // "DBRJ"
    private long _capsReinjectGuardUntil;
    private readonly HashSet<int> _registeredHotkeyIds = new();
    // フックが物理キーで発火した実績（合成自己診断キー以外）。
    // これが確認できるまではフォールバックホットキーを登録したままにする
    private int _hookPhysicalSeen;
    private int _selfTestRunning;
    // 自己診断タイマーはプロセス寿命（経路確定＝NG固定 or 物理発火確認で停止）。
    // キャプチャ開始/終了では破棄しない
    private System.Threading.Timer? _selfTestTimer;
    private const int HotkeyIdCapsLock = 0xDB01;
    private const int HotkeyIdWinLeft = 0xDB02;
    private const int HotkeyIdWinRight = 0xDB03;
    private const int HotkeyIdWinUp = 0xDB04;
    private const int HotkeyIdWinDown = 0xDB05;
    private const uint ModWin = 0x0008;
    private const uint ModNoRepeat = 0x4000; // 長押し自動リピートで多重トグルしない
    // Win+矢印スナップ復元用（ホットキー登録不可時の事後処理）
    private (System.Drawing.Rectangle Bounds, FormWindowState State)? _snapRestore;
    private (System.Drawing.Rectangle Bounds, FormWindowState State)? _preWinBounds;
    private volatile bool _disposed;

    public RawInputCapture(
        Control videoPanel,
        Func<PeerSession?> getSession,
        Func<(int Width, int Height)> getSourceSize,
        Action<string> log,
        Action onReleaseShortcut,
        Action? onToggleFullscreen = null)
    {
        _videoPanel = videoPanel;
        _getSession = getSession;
        _getSourceSize = getSourceSize;
        _log = log;
        _onReleaseShortcut = onReleaseShortcut;
        _onToggleFullscreen = onToggleFullscreen;
        _hookProc = HookCallback;
    }

    private volatile bool _captureActive;
    public bool CaptureActive
    {
        get => _captureActive;
        private set => _captureActive = value;
    }

    /// <summary>
    /// 抑止登録（フォールバックホットキー登録）の有効状態。接続中は
    /// 一時的な非アクティブ化（キャプチャ終了）でも維持し、切断・
    /// 解除ショートカット・終了でのみ外す。フック自体はプロセス寿命で
    /// 設置し続け、非キャプチャ中は素通しする。
    /// </summary>
    private volatile bool _suppressionActive;
    public bool SuppressionActive
    {
        get => _suppressionActive;
        private set => _suppressionActive = value;
    }

    private static long ElapsedMsSince(long timestamp) =>
        (Stopwatch.GetTimestamp() - timestamp) * 1000 / Stopwatch.Frequency;

    /// <summary>プロセス起動／接続からの絶対経過（ログ切り分け用）。</summary>
    private string ElapsedText()
    {
        long connectedAt = Volatile.Read(ref _connectedAt);
        return connectedAt == 0
            ? $"プロセス起動から{ElapsedMsSince(ProcessStartedAt)}ms・接続前"
            : $"プロセス起動から{ElapsedMsSince(ProcessStartedAt)}ms・接続から{ElapsedMsSince(connectedAt)}ms";
    }

    /// <summary>現在の入力経路の要約（ログ用）。</summary>
    private string RouteText() =>
        _fallbackLatched ? "RegisterHotKeyフォールバック固定"
        : Volatile.Read(ref _hookPhysicalSeen) != 0 ? "フック（物理発火確認済み）"
        : "経路確定中（自己診断中）";

    /// <summary>
    /// Raw Input デバイスを登録する。RIDEV_INPUTSINK は付けないので
    /// WM_INPUT はアプリがフォアグラウンドのときだけ届く。
    /// フォームのハンドル作成後に呼ぶこと。
    /// </summary>
    public void Register(IntPtr targetWindow)
    {
        if (_registered)
            return;
        var devices = new[]
        {
            new RawInputDevice { UsagePage = 0x01, Usage = 0x06, Flags = 0, Target = targetWindow }, // キーボード
            new RawInputDevice { UsagePage = 0x01, Usage = 0x02, Flags = 0, Target = targetWindow }, // マウス
        };
        if (!RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf<RawInputDevice>()))
        {
            _log($"Raw Input登録に失敗しました (Win32 error {Marshal.GetLastWin32Error()})。入力は使えません");
            return;
        }
        _registered = true;
        _targetWindow = targetWindow;
        // 接続前にフック設置＋自己診断を始めて入力経路を確定させる。
        // 接続直後から抑止が効く状態にし、経路確定待ちの空白を作らない。
        // 非キャプチャ中フックは素通しのみで、他アプリのキーは奪わない。
        InstallKeyboardHook();
        StartSelfTestTimer();
        _log($"入力経路の自己診断を開始（{ElapsedText()}）。接続前にフック可否を確定させます");
    }

    /// <summary>接続成立を通知する（ログの「接続から」経過の起点）。</summary>
    public void NotifyConnected() =>
        Volatile.Write(ref _connectedAt, Stopwatch.GetTimestamp());

    /// <summary>
    /// 抑止登録（フォールバックホットキー）を切り替える。接続中は
    /// 一時的な非アクティブ化でも登録を維持し、切断・解除・終了でのみ
    /// 外す。キャプチャ（送信可否）とは独立に MainForm が通知する。
    /// </summary>
    public void SetSuppressionActive(bool active, string reason)
    {
        if (SuppressionActive == active)
            return;
        SuppressionActive = active;
        if (active)
        {
            // CapsLock の送信者はホットキー経路に一本化する。フックが
            // 物理発火確認済みでも解除せず、自己診断の確定も待たず
            // 先行登録して接続直後から経路を固定する（ホットキーと
            // フックの両方が押下+解放ペアを送ると英/日切替が戻る）
            RegisterFallbackHotkeys();
            InstallKeyboardHook(); // 通常は起動時に設置済み（念のため）
            _log($"抑止登録開始（{reason}、{ElapsedText()}）[入力経路: {RouteText()}]");
        }
        else
        {
            UnregisterFallbackHotkeys();
            _log($"抑止登録終了（{reason}、{ElapsedText()}）");
        }
    }

    /// <summary>
    /// キャプチャ状態（送信可否のみ）を切り替える。抑止登録（フック・
    /// ホットキー）と自己診断には触らない。終了時は release-all を送り、
    /// 押下状態を初期化する（押しっぱなし防止）。
    /// </summary>
    public void SetCaptureActive(bool active, string reason)
    {
        if (CaptureActive == active)
            return;
        CaptureActive = active;
        if (active)
        {
            _log($"入力キャプチャ開始（{reason}、{ElapsedText()}）。映像外クリックか Ctrl+Alt+Shift+Esc で解除されます"
                 + $" [入力経路: {RouteText()}]");
        }
        else
        {
            bool hadState = _pressedKeys.Count > 0 || _buttons != MouseButtonsMask.None;
            _getSession()?.SendReleaseAll();
            ResetState();
            _log($"入力キャプチャ終了（{reason}、{ElapsedText()}）" + (hadState ? "。release-allを送信しました" : "")
                 + $" [キー診断 callback={Volatile.Read(ref _hookCallbackCount)} hook={Volatile.Read(ref _hookKeyCount)} raw={Volatile.Read(ref _rawKeyCount)} 送信={Volatile.Read(ref _sentKeyCount)} 重複抑止={Volatile.Read(ref _dedupedKeyCount)}]"
                 + $" [マウス診断 戻る/進む raw={_rawBackForwardCount} 代替={_fallbackBackForwardCount} 送信={_sentBackForwardCount} / 水平ホイール raw={_rawHWheelCount} 代替={_fallbackHWheelCount} 送信={_sentHWheelCount} タブ切替={_sentTabSwitchCount}]");
        }
    }

    /// <summary>押下状態だけ初期化する（切断時など、送信先がもう無い場合）。</summary>
    public void ResetState()
    {
        lock (_hookPolicyLock)
        {
            _hookPolicy.Reset();
            _hookModifiers.Reset();
        }
        _hookQueue.Clear();
        _pendingShiftTimer?.Dispose();
        _pendingShiftTimer = null;
        _pressedKeys.Clear();
        _lastKeySent = null;
        _snapRestore = null;
        _preWinBounds = null;
        _modifiers.Reset();
        _tabSwitcher.Reset();
        _buttons = MouseButtonsMask.None;
        _pendingMove = null;
        _pendingMoveTimer?.Dispose();
        _pendingMoveTimer = null;
    }

    // ---- 低レベルキーボードフック（プロセス寿命で設置、非キャプチャ中は素通し） ----

    /// <summary>
    /// 専用スレッドを起動し、そこから WH_KEYBOARD_LL を設置する。
    /// 設置コードと GetMessage ループは最小再現（spikes/hook-test）と
    /// 同一方式。UI スレッドは WM_INPUT・ログ描画等で混むため使わない。
    /// 設置完了は待たない（UIスレッドを最大2秒ブロックしていた Wait を
    /// 廃止）。設置結果はスレッド側でログし、自己診断もそこから始める。
    /// </summary>
    private void InstallKeyboardHook(bool quiet = false)
    {
        lock (_hookLifecycleLock)
        {
            if (_disposed || _hookThread is { IsAlive: true })
                return;
            _hookCountAtInstall = Volatile.Read(ref _hookKeyCount);
            _rawCountAtInstall = Volatile.Read(ref _rawKeyCount);
            _hookDeadWarned = false;
            int generation = ++_hookInstallGeneration;
            _hookThread = new Thread(() => HookThreadMain(generation, quiet))
            {
                IsBackground = true,
                Name = "DeskBridge.KeyboardHook",
            };
            _hookThread.Start();
        }
    }

    private void HookThreadMain(int generation, bool quiet)
    {
        lock (_hookLifecycleLock)
        {
            if (generation != _hookInstallGeneration)
                return; // 起動前に解除された（古い世代）
            _hookThreadId = GetCurrentThreadId();
        }
        IntPtr handle = IntPtr.Zero;
        try
        {
            // 初回コールバックでの JIT コンパイルがフックタイムアウト
            // （LowLevelHooksTimeout）に触れて無言解除されるのを避けるため、
            // 設置前に判定・変換・シリアライズ経路を温めておく。
            WarmUpHookPath();
            // 設置前に PeekMessage でこのスレッドのメッセージキューを
            // 明示的に作成する。キュー未作成スレッドから設置すると、
            // 設置は成功してもコールバックが配送されない事例がある
            // （2026-12-17 実測: 専用スレッド設置で callback=0 が継続。
            // 最小再現のメインスレッドはコンソール側でキュー作成済み
            // だった可能性があるため、その差分を潰す）。
            PeekMessage(out _, IntPtr.Zero, 0, 0, PmNoRemove);
            // WH_KEYBOARD_LL は DLL 注入を伴わないため hMod は不要（NULL）。
            // 最小再現で発火した指定に合わせる。
            handle = SetWindowsHookEx(WhKeyboardLl, _hookProc, IntPtr.Zero, 0);
            int lastError = Marshal.GetLastWin32Error();
            bool stale;
            lock (_hookLifecycleLock)
            {
                stale = generation != _hookInstallGeneration;
                if (!stale)
                    _hookHandle = handle;
            }
            if (stale)
            {
                // 設置中に解除された古い世代。自分のハンドルだけ外して終了
                if (handle != IntPtr.Zero)
                    UnhookWindowsHookEx(handle);
                return;
            }
            if (handle != IntPtr.Zero)
            {
                if (!quiet)
                    _log($"キーボードフック設置OK（専用スレッド {_hookThreadId}、" +
                         $"handle=0x{handle:X}、{ElapsedText()}。キャプチャ中はCapsLock/Winキー等を抑止してMacへ送信）");
                // 設置直後に自己診断を1回回す（接続前確定のため。
                // 以降はプロセス寿命タイマーが確定まで繰り返す）
                if (!_fallbackLatched)
                    RunHookSelfTest(logSuccess: !quiet);
            }
            else
            {
                // 設置自体の失敗はフック経路が使えない確定事実として
                // フォールバックに固定する（自己診断待ちで空白を作らない）
                _fallbackLatched = true;
                _log($"キーボードフック設置に失敗しました (Win32 error {lastError}、{ElapsedText()})。" +
                     "RegisterHotKeyフォールバックに固定します");
            }
        }
        catch (Exception ex)
        {
            _log($"キーボードフック設置で例外: {ex.Message}");
        }

        // メッセージループ（最小再現と同一）。WM_QUIT（解除要求）で抜ける。
        // フックコールバックはこのループのポンプで配送される。
        while (GetMessage(out Msg msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }

        if (handle != IntPtr.Zero)
            UnhookWindowsHookEx(handle);
        lock (_hookLifecycleLock)
        {
            if (generation == _hookInstallGeneration)
            {
                _hookHandle = IntPtr.Zero;
                _hookThread = null;
                _hookThreadId = 0;
            }
        }
    }

    private static void WarmUpHookPath()
    {
        var engine = new KeyboardHookPolicyEngine();
        engine.Decide(KeyboardHookPolicy.VkCapsLock, 0x3A, false, true, false,
            false, ModifierFlags.None, 0);
        KeyboardHookPolicy.TryGetHidUsage(KeyboardHookPolicy.VkCapsLock, 0x3A, false, out _);
        _ = Marshal.SizeOf<KbdLlHookStruct>();
        _ = InputMessages.SerializeKey(0x39, true, ModifierFlags.None);
    }

    /// <summary>
    /// 自己診断: SendInput で合成キー F24（ExtraInfo=DBST）を送り、
    /// フックコールバックに届くか確認する。届かなければ設置成功でも
    /// 配送されていない（無言解除等）ことがその場で分かる。
    /// 不発時はキャプチャセッション中一度だけ自動で張り直す。
    /// </summary>
    /// <summary>
    /// 経路確定までの自己診断をバックグラウンドタイマー（2秒周期）で
    /// 繰り返す。プロセス寿命の状態機械として起動直後（接続前）から
    /// 回し、キャプチャ開始/終了では破棄・再開しない。確定条件は
    /// 自己診断NG（フォールバック固定）か物理キー発火確認のどちらか。
    /// 従来はキャプチャ切替のたびにタイマーが初回2秒遅延からやり直し、
    /// Winキー等で非アクティブ化するたび確定が先送りされていた
    /// （本人実測: 約90秒〜6分で安定）。
    /// </summary>
    private void StartSelfTestTimer()
    {
        if (_selfTestTimer is not null || _disposed
            || _fallbackLatched || Volatile.Read(ref _hookPhysicalSeen) != 0)
            return;
        _selfTestTimer = new System.Threading.Timer(_ =>
        {
            if (_disposed || _fallbackLatched
                || Volatile.Read(ref _hookPhysicalSeen) != 0)
            {
                _selfTestTimer?.Dispose();
                _selfTestTimer = null;
                return;
            }
            RunHookSelfTest(logSuccess: false);
        }, null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    private void RunHookSelfTest(bool logSuccess)
    {
        if (_hookHandle == IntPtr.Zero || _disposed || _fallbackLatched)
            return;
        if (Interlocked.Exchange(ref _selfTestRunning, 1) != 0)
            return; // 同時実行しない
        int before = Volatile.Read(ref _selfTestCount);
        _ = Task.Run(async () =>
        {
          try
          {
            await Task.Delay(300);
            var inputs = new[]
            {
                new Input { Type = 1, U = new InputUnion { Ki = new KeybdInput { Vk = VkF24, ExtraInfo = (IntPtr)SelfTestExtraInfo } } },
                new Input { Type = 1, U = new InputUnion { Ki = new KeybdInput { Vk = VkF24, Flags = 0x0002, ExtraInfo = (IntPtr)SelfTestExtraInfo } } },
            };
            uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
            int sendError = Marshal.GetLastWin32Error();
            await Task.Delay(700);
            if (_disposed)
                return;
            if (Volatile.Read(ref _selfTestCount) > before)
            {
                if (logSuccess)
                    _log($"キーボードフック自己診断OK（合成キーF24がフックに到達、{ElapsedText()}）");
                // 合成キー到達だけでは物理キー抑止の実績にならないため、
                // フォールバックホットキーは解除しない。物理キーで
                // フック発火を確認した時点で解除する（HookCallback）。
                return;
            }
            // NG はプロセス単位の事実として、キャプチャ開始/終了を
            // 跨いでも破棄しない（破棄すると Win キー等でキャプチャが
            // 切れるたびに確定が先送りされ、安定まで分単位かかる）
            // 不発を一度検知したらフォールバック経路に固定し、フックの
            // 張り直しはしない（張り直し・経路切替の繰り返しが
            // 「同じプログラムでも動いたり動かなかったり」の原因だった）
            _fallbackLatched = true;
            _log($"警告: キーボードフック自己診断NG（合成キーF24がフックに届きません。" +
                 $"SendInput sent={sent} error={sendError}、callback={Volatile.Read(ref _hookCallbackCount)}、" +
                 $"{ElapsedText()}）RegisterHotKeyフォールバックに固定します");
            try
            {
                _videoPanel.BeginInvoke(() =>
                {
                    if (SuppressionActive)
                        RegisterFallbackHotkeys();
                });
            }
            catch (InvalidOperationException) { }
          }
          finally
          {
            Interlocked.Exchange(ref _selfTestRunning, 0);
          }
        });
    }

    /// <summary>
    /// 定期的にフックの生存を確認する（約10秒ごと、キャプチャ状態に
    /// 依存しない）。設置後に Raw Input だけ増えてフックが一度も発火
    /// していない場合は不発として警告する。自己診断プローブで無言解除を
    /// 検知する（張り直しの churn は避ける）。
    /// </summary>
    public void RefreshKeyboardHook()
    {
        if (_disposed)
            return;
        // CapsLock ホットキーが未登録（初回登録失敗等）なら再試行する。
        // 登録できない間はフック/Raw Input が送信者になるため、登録が
        // 遅れるほど経路が切り替わり接続直後が不安定になる
        if (SuppressionActive && !_capsHotkeyRegistered)
            RegisterFallbackHotkeys();
        if (_fallbackLatched)
            return; // フォールバック固定後は張り直しも自己診断もしない
        int hookDelta = Volatile.Read(ref _hookKeyCount) - _hookCountAtInstall;
        int rawDelta = Volatile.Read(ref _rawKeyCount) - _rawCountAtInstall;
        if (hookDelta == 0 && rawDelta > 0 && !_hookDeadWarned)
        {
            _hookDeadWarned = true;
            _log($"警告: キーボードフックが発火していません（設置後 raw={rawDelta} 件に対し hook=0 件、" +
                 $"callback={Volatile.Read(ref _hookCallbackCount)}）。自己診断で経路を確定します");
        }
        // 張り直しはせず自己診断のみ。NGならフォールバックに固定される
        RunHookSelfTest(logSuccess: false);
    }

    /// <summary>
    /// フック専用スレッドへ終了を通知する（プロセス終了時のみ）。
    /// 終了確認で UI スレッドを待たせない（Join 最大500msブロックを廃止）。
    /// 世代を進めることで、遅れて起動した旧スレッドは自分で後始末する。
    /// </summary>
    private void UninstallKeyboardHook()
    {
        uint threadId;
        lock (_hookLifecycleLock)
        {
            _hookInstallGeneration++;
            threadId = _hookThreadId;
            _hookThread = null;
            _hookThreadId = 0;
            _hookHandle = IntPtr.Zero;
        }
        if (threadId != 0)
            PostThreadMessage(threadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
        // 未処理のフックイベントは送らない（release-all 済みで、遅れて
        // 押下が届くと押しっぱなしになる）
        _hookQueue.Clear();
    }


    /// <summary>
    /// フックコールバック（専用スレッドで配送される）。Windows の
    /// フックタイムアウトで無言解除されないよう、ここでは抑止判定と
    /// キュー投入だけを行い、送信・ログ・状態更新は
    /// <see cref="DrainHookQueue"/> 側で行う。
    /// </summary>
    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        // 到達カウンタは早期リターンの前に数える（不発と早期リターンの区別）
        Interlocked.Increment(ref _hookCallbackCount);
        try
        {
            if (nCode < 0)
                return CallNextHookEx(_hookHandle, nCode, wParam, lParam);

            var data = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
            // 自己診断キー（F24 + DBST）は Mac へ送らず、Windows 側でも抑止する
            if (data.VkCode == VkF24 && data.ExtraInfo.ToInt64() == SelfTestExtraInfo)
            {
                Interlocked.Increment(ref _selfTestCount);
                return 1;
            }
            // 非キャプチャ中ホットキーの素通し再注入は、キャプチャ開始と
            // 競合しても Mac へ送らない（前面アプリへ通すのが目的）。
            // PowerToys 再マップで英数化し ExtraInfo が変わる場合も、
            // ガード期間中の合成 CapsLock 系は通す
            bool injectedEarly = (data.Flags & LlkfInjected) != 0;
            if (injectedEarly
                && (data.ExtraInfo.ToInt64() == ReinjectExtraInfo
                    || (KeyboardHookPolicy.IsCapsLockKey(data.VkCode)
                        && Stopwatch.GetTimestamp()
                            < Volatile.Read(ref _capsReinjectGuardUntil))))
                return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
            if (!CaptureActive || _disposed)
                return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
            if (!injectedEarly
                && Interlocked.Exchange(ref _hookPhysicalSeen, 1) == 0)
            {
                // 物理キーでフック発火を確認。ただし CapsLock の送信者は
                // ホットキー経路に一本化したまま解除しない（解除すると
                // 経路切替の競合で押下+解放ペアが二重に届き得る）
                try
                {
                    _videoPanel.BeginInvoke(() =>
                        _log($"キーボードフックが物理キーで発火を確認（{ElapsedText()}）"));
                }
                catch (InvalidOperationException) { }
            }

            int message = wParam.ToInt32();
            bool down = message is WmKeyDown or WmSysKeyDown;
            if (!down && message is not (WmKeyUp or WmSysKeyUp))
                return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
            Interlocked.Increment(ref _hookKeyCount);

            bool injected = injectedEarly;
            KeyboardHookOutcome outcome;
            ushort? hidUsage = null;
            bool hasPendingShift;
            lock (_hookPolicyLock)
            {
                outcome = _hookPolicy.Decide(
                    data.VkCode, data.ScanCode,
                    extended: (data.Flags & LlkfExtended) != 0,
                    down,
                    altDown: (data.Flags & LlkfAltDown) != 0,
                    injected,
                    _hookModifiers.Flags,
                    extraInfo: data.ExtraInfo.ToInt64(),
                    // CapsLock ホットキー登録中はホットキーが唯一の送信者
                    capsLockSendOwnedByHotkey: _capsHotkeyRegistered);
                if (outcome.Decision == KeyboardHookDecision.SuppressAndSend
                    && KeyboardHookPolicy.TryGetHidUsage(
                        data.VkCode, data.ScanCode,
                        (data.Flags & LlkfExtended) != 0, out ushort hid))
                    hidUsage = hid;
                // 判定用ミラーはコールバック内で同期更新する（次イベントの
                // 解除ショートカット/Alt+F4 判定がキュー処理の遅れに依存しない）
                if (outcome.PrefixHidUsage is { } prefixHid)
                    _hookModifiers.Set(prefixHid, outcome.PrefixDown);
                if (hidUsage is { } mirrorHid)
                    _hookModifiers.Set(mirrorHid, down);
                hasPendingShift = _hookPolicy.HasPendingShift;
            }

            _hookQueue.Enqueue(new HookKeyEvent(
                outcome, hidUsage, down, data.VkCode, data.ScanCode,
                data.Flags, injected, data.ExtraInfo.ToInt64(),
                hasPendingShift));
            PostHookDrain();

            return outcome.Decision == KeyboardHookDecision.PassThrough
                ? CallNextHookEx(_hookHandle, nCode, wParam, lParam)
                : 1;
        }
        catch (Exception ex)
        {
            // 例外でフックが外れる/プロセスが落ちるのを防ぐ。通せば
            // Raw Input 経路でも送信されるため入力は継続する。
            // ログはコールバック内で出さずキュー処理側へ回す。
            _hookQueue.Enqueue(new HookKeyEvent(
                new KeyboardHookOutcome(KeyboardHookDecision.PassThrough),
                null, false, 0, 0, 0, false, 0, false, ex.Message));
            PostHookDrain();
            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }
    }

    /// <summary>キュー処理を UI スレッドへ1回だけ投げる（多重投稿防止）。</summary>
    private void PostHookDrain()
    {
        if (Interlocked.Exchange(ref _hookDrainPosted, 1) != 0)
            return;
        try
        {
            _videoPanel.BeginInvoke(DrainHookQueue);
        }
        catch (InvalidOperationException)
        {
            Interlocked.Exchange(ref _hookDrainPosted, 0);
        }
    }

    /// <summary>
    /// フックイベントのキュー処理（UI スレッド）。送信・ログ・解除など
    /// コールバックから外した処理はすべてここで行う。
    /// </summary>
    private void DrainHookQueue()
    {
        Interlocked.Exchange(ref _hookDrainPosted, 0);
        while (_hookQueue.TryDequeue(out HookKeyEvent ev))
        {
            if (ev.ExceptionMessage is { } exceptionMessage)
            {
                _log($"キーボードフック例外（Raw Input経路で継続）: {exceptionMessage}");
                continue;
            }

            // CapsLock系の診断ログ（切り分け用）
            if (ev.VkCode is KeyboardHookPolicy.VkCapsLock
                    or KeyboardHookPolicy.VkOemAttn or 0x2D // Insert
                || KeyboardHookPolicy.IsShiftKey(ev.VkCode))
            {
                _log($"[キー診断 hook] vk=0x{ev.VkCode:X2} scan=0x{ev.ScanCode:X2} " +
                     $"down={ev.Down} flags=0x{ev.Flags:X2} injected={ev.Injected} " +
                     $"extraInfo=0x{ev.ExtraInfo:X} 判定={ev.Outcome.Decision}");
            }

            if (ev.Injected
                && ev.ExtraInfo == KeyboardHookPolicy.PowerToysSingleKeyExtraInfo
                && ev.Outcome.Decision != KeyboardHookDecision.PassThrough
                && !_loggedPowerToysNormalization)
            {
                _loggedPowerToysNormalization = true;
                _log("PowerToys再マップ由来のCapsLock系イベントを検出: Windows側へ通さずMacへ転送します");
            }
            // 保留中の合成 Shift は、CapsLock が来なければ短時間で確定させる
            if (ev.HasPendingShift)
                SchedulePendingShiftFlush();

            switch (ev.Outcome.Decision)
            {
                case KeyboardHookDecision.PassThrough:
                    break;
                case KeyboardHookDecision.ReleaseCapture:
                    SetCaptureActive(false, "解除ショートカット");
                    _onReleaseShortcut();
                    break;
                case KeyboardHookDecision.ToggleFullscreen:
                    NotifyToggleFullscreen();
                    break;
                case KeyboardHookDecision.SuppressAndSend:
                    if (!CaptureActive)
                        break;
                    if (ev.Outcome.PrefixHidUsage is { } prefixHid)
                        SendKey(prefixHid, ev.Outcome.PrefixDown, fromHook: true);
                    if (ev.HidUsage is { } hidUsage)
                        SendKey(hidUsage, ev.Down, fromHook: true);
                    break;
                default: // SuppressOnly
                    if (!CaptureActive)
                        break;
                    if (ev.Outcome.PrefixHidUsage is { } suppressPrefixHid)
                        SendKey(suppressPrefixHid, ev.Outcome.PrefixDown, fromHook: true);
                    if (ev.Down && ev.Outcome.PrefixHidUsage is null
                        && !KeyboardHookPolicy.TryGetHidUsage(
                            ev.VkCode, ev.ScanCode,
                            (ev.Flags & LlkfExtended) != 0, out _)
                        && _loggedUnmappedKeys.Add(ev.VkCode))
                        _log($"対応表にないキーを抑止のみ: vk=0x{ev.VkCode:X2} scancode=0x{ev.ScanCode:X2}");
                    break;
            }
        }
    }

    /// <summary>
    /// PowerToys 合成 Shift の保留を短時間で確定させる。CapsLock が
    /// 続く場合は保留が解消されるため、タイマー発火時は何もしない。
    /// </summary>
    private void SchedulePendingShiftFlush()
    {
        if (_pendingShiftTimer is not null)
            return;
        _pendingShiftTimer = new System.Threading.Timer(_ =>
        {
            _pendingShiftTimer?.Dispose();
            _pendingShiftTimer = null;
            if (!CaptureActive || _disposed)
                return;
            try
            {
                _videoPanel.BeginInvoke(() =>
                {
                    ushort? flushed;
                    lock (_hookPolicyLock)
                    {
                        flushed = CaptureActive ? _hookPolicy.FlushPendingShift() : null;
                        if (flushed is { } mirrorHid)
                            _hookModifiers.Set(mirrorHid, down: true);
                    }
                    if (flushed is { } hid)
                        SendKey(hid, down: true, fromHook: true);
                });
            }
            catch (InvalidOperationException)
            {
                // 終了処理と競合した場合は確定させない（release-all 済み）
            }
        }, null, 30, Timeout.Infinite);
    }

    /// <summary>修飾状態を更新してキーイベントを送る（フック/Raw Input共通）。</summary>
    private void SendKey(ushort hidUsage, bool down, bool fromHook)
    {
        // UI スレッドのみから呼ばれる（フックはキュー経由で DrainHookQueue、
        // Raw Input は WM_INPUT）
        long now = Stopwatch.GetTimestamp();
        if (_lastKeySent is { } last
            && last.Hid == hidUsage && last.Down == down
            && (last.FromHook != fromHook || hidUsage == 0x39)
            && now - last.At < Stopwatch.Frequency / 10) // 100ms以内（CapsLock二重切替防止）
        {
            Interlocked.Increment(ref _dedupedKeyCount);
            return;
        }
        _lastKeySent = (hidUsage, down, now, fromHook);
        Interlocked.Increment(ref _sentKeyCount);
        // 修飾状態はこのイベント適用後の値で送る（修飾キー自身のイベントでも一貫する）。
        // キーリピート（押しっぱなし中の繰り返し）はそのまま転送し、
        // Mac側エディタの文字入力リピートとして使う。
        _modifiers.Set(hidUsage, down);
        if (down)
            _pressedKeys.Add(hidUsage);
        else
            _pressedKeys.Remove(hidUsage);

        _getSession()?.SendInputEvent(
            InputMessages.SerializeKey(hidUsage, down, _modifiers.Flags));
    }

    // ---- RegisterHotKey フォールバック ----

    private void RegisterFallbackHotkeys()
    {
        // 抑止登録中（接続中）だけ登録する。キャプチャ（送信可否）の
        // 開始/終了では張り替えない。CapsLock が未登録なら再試行できる
        // よう、Win+矢印だけ登録済みでも早期リターンしない
        if (_capsHotkeyRegistered || _targetWindow == IntPtr.Zero || !SuppressionActive)
            return;
        // Win+矢印はシェルのウィンドウスナップに予約されており
        // RegisterHotKey では奪えない（ERROR_HOTKEY_ALREADY_REGISTERED）。
        // その場合は Raw Input 検知＋スナップ復元で代替する（OnKeyboard）。
        // CapsLock は MOD_NOREPEAT（長押し自動リピートで英/日切替が
        // 多重に走るのを防ぐ）
        bool caps = RegisterHotKey(_targetWindow, HotkeyIdCapsLock, ModNoRepeat, 0x14);
        int capsError = Marshal.GetLastWin32Error();
        // 1409 = 既に登録済み（前セッションの解除漏れ等）。WM_HOTKEY は
        // このウィンドウに届くため、登録済みとして扱い解除対象に含める
        if (!caps && capsError == 1409)
            caps = true;
        bool left = RegisterHotKey(_targetWindow, HotkeyIdWinLeft, ModWin, 0x25);
        int leftError = Marshal.GetLastWin32Error();
        bool right = RegisterHotKey(_targetWindow, HotkeyIdWinRight, ModWin, 0x27);
        int rightError = Marshal.GetLastWin32Error();
        bool up = RegisterHotKey(_targetWindow, HotkeyIdWinUp, ModWin, 0x26);
        int upError = Marshal.GetLastWin32Error();
        bool down = RegisterHotKey(_targetWindow, HotkeyIdWinDown, ModWin, 0x28);
        int downError = Marshal.GetLastWin32Error();
        _capsHotkeyRegistered = caps;
        if (caps) _registeredHotkeyIds.Add(HotkeyIdCapsLock);
        if (left) _registeredHotkeyIds.Add(HotkeyIdWinLeft);
        if (right) _registeredHotkeyIds.Add(HotkeyIdWinRight);
        if (up) _registeredHotkeyIds.Add(HotkeyIdWinUp);
        if (down) _registeredHotkeyIds.Add(HotkeyIdWinDown);
        _hotkeysRegistered = _registeredHotkeyIds.Count > 0;
        if (!_fallbackLogShown || caps)
        {
            // 初回と、再試行で CapsLock 登録に成功したときだけ出す
            bool first = !_fallbackLogShown;
            _fallbackLogShown = true;
            if (first || caps)
                _log($"RegisterHotKeyフォールバック: CapsLock={caps}(error={capsError}) "
                     + $"Win+矢印={left}({leftError})/{right}({rightError})/{up}({upError})/{down}({downError})"
                     + $"（{ElapsedText()}）");
        }
    }

    private void UnregisterFallbackHotkeys()
    {
        if (_targetWindow == IntPtr.Zero)
            return;
        // 登録できたIDだけを確実に解除する（集約フラグで早期リターン
        // すると解除漏れが残り、次回登録が1409で失敗し続ける）
        foreach (int id in _registeredHotkeyIds)
            UnregisterHotKey(_targetWindow, id);
        _registeredHotkeyIds.Clear();
        _capsHotkeyRegistered = false;
        _hotkeysRegistered = false;
    }

    private void OnFallbackHotkey(int id)
    {
        // WM_HOTKEY は押下のみ通知されるため、押下+解放を合成して送る
        // （CapsLock短押し判定・Cmd+矢印として Mac 側で処理される）
        switch (id)
        {
            case HotkeyIdCapsLock:
                SendKey(0x39, down: true, fromHook: true);
                SendKey(0x39, down: false, fromHook: true);
                break;
            case HotkeyIdWinLeft: SendCommandArrow(0x50); break;
            case HotkeyIdWinRight: SendCommandArrow(0x4F); break;
            case HotkeyIdWinUp: SendCommandArrow(0x52); break;
            case HotkeyIdWinDown: SendCommandArrow(0x51); break;
        }
    }

    /// <summary>
    /// 抑止登録中だが非キャプチャ中（一時的な非アクティブ化等）に
    /// ホットキーが押された場合、前面アプリへ素通し相当にする。
    /// RegisterHotKey は押下を奪うため、そのままでは他アプリで
    /// CapsLock が死ぬ。対象IDだけ一時解除して合成キーを再注入し、
    /// 短時間後に再登録する（再注入が再度ホットキーに当たらないよう）。
    /// </summary>
    private void ReinjectHotkeyToForeground(int id)
    {
        if (!_registeredHotkeyIds.Remove(id))
            return;
        if (id == HotkeyIdCapsLock)
            _capsHotkeyRegistered = false;
        _hotkeysRegistered = _registeredHotkeyIds.Count > 0;
        UnregisterHotKey(_targetWindow, id);

        const ushort vkLWin = 0x5B;
        ushort arrowVk = id switch
        {
            HotkeyIdWinLeft => 0x25,
            HotkeyIdWinRight => 0x27,
            HotkeyIdWinUp => 0x26,
            HotkeyIdWinDown => 0x28,
            _ => 0,
        };
        if (id == HotkeyIdCapsLock)
        {
            // 再注入した合成 CapsLock がキャプチャ開始と競合して Mac へ
            // 送られないよう、フック/Raw Input 側で識別できる期間を置く
            Volatile.Write(ref _capsReinjectGuardUntil,
                Stopwatch.GetTimestamp() + Stopwatch.Frequency / 5); // 200ms
        }
        var inputs = new List<Input>();
        void AddKey(ushort vk, bool up) => inputs.Add(new Input
        {
            Type = 1,
            U = new InputUnion
            {
                Ki = new KeybdInput
                {
                    Vk = vk,
                    Flags = up ? 0x0002u : 0u,
                    ExtraInfo = (IntPtr)ReinjectExtraInfo,
                },
            },
        });
        if (id == HotkeyIdCapsLock)
        {
            AddKey(0x14, up: false);
            AddKey(0x14, up: true);
        }
        else if (arrowVk != 0)
        {
            AddKey(vkLWin, up: false);
            AddKey(arrowVk, up: false);
            AddKey(arrowVk, up: true);
            AddKey(vkLWin, up: true);
        }
        if (inputs.Count > 0)
            SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<Input>());

        // 再注入の配送後に再登録する。抑止登録が終わっていたら戻さない
        _ = Task.Run(async () =>
        {
            await Task.Delay(50);
            if (_disposed)
                return;
            try
            {
                _videoPanel.BeginInvoke(() =>
                {
                    if (!SuppressionActive || _disposed
                        || _registeredHotkeyIds.Contains(id))
                        return;
                    (uint modifiers, uint vk) = id == HotkeyIdCapsLock
                        ? (ModNoRepeat, 0x14u)
                        : (ModWin, (uint)arrowVk);
                    bool ok = RegisterHotKey(_targetWindow, id, modifiers, vk);
                    if (!ok && Marshal.GetLastWin32Error() == 1409)
                        ok = true;
                    if (ok)
                    {
                        _registeredHotkeyIds.Add(id);
                        if (id == HotkeyIdCapsLock)
                            _capsHotkeyRegistered = true;
                    }
                    _hotkeysRegistered = _registeredHotkeyIds.Count > 0;
                });
            }
            catch (InvalidOperationException) { }
        });
    }

    private void SendCommandArrow(ushort arrowHid)
    {
        SendKey(0xE3, down: true, fromHook: true); // 左Command
        SendKey(arrowHid, down: true, fromHook: true);
        SendKey(arrowHid, down: false, fromHook: true);
        SendKey(0xE3, down: false, fromHook: true);
    }

    /// <summary>
    /// MainForm.WndProc（WM_INPUT/WM_HOTKEY）と映像パネル WndProc
    /// （WM_XBUTTON/WM_MOUSEHWHEEL）から転送してもらう。後者は子パネル宛てで
    /// 親フォームには届かないため、パネル側転送が必須。
    /// </summary>
    public void HandleMessage(ref Message message)
    {
        if (message.Msg == WmHotkey && !_disposed)
        {
            int id = message.WParam.ToInt32();
            if (CaptureActive)
                OnFallbackHotkey(id);
            else if (SuppressionActive)
                ReinjectHotkeyToForeground(id); // 他アプリ使用中は素通し相当
            return;
        }
        if ((message.Msg is WmXButtonDown or WmXButtonUp or WmMouseHWheel)
            && CaptureActive && !_disposed)
        {
            OnWindowMouseMessage(ref message);
            return;
        }
        if (message.Msg != WmInput || !CaptureActive || _disposed)
            return;

        uint size = 0;
        uint headerSize = (uint)Marshal.SizeOf<RawInputHeader>();
        if (GetRawInputData(message.LParam, RidInput, IntPtr.Zero, ref size, headerSize) != 0
            || size == 0)
            return;
        var buffer = new byte[size];
        GCHandle pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            if (GetRawInputData(message.LParam, RidInput, pin.AddrOfPinnedObject(), ref size, headerSize)
                != size)
                return;
        }
        finally
        {
            pin.Free();
        }

        int dataOffset = (int)headerSize;
        if (buffer.Length < dataOffset + 8)
            return;
        uint type = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        switch (type)
        {
            case RimTypeKeyboard:
                // RAWINPUTHEADER: Type u32, Size u32, Device ptr, WParam ptr。
                // SendInput 合成イベントは Device が NULL になる。
                long device = IntPtr.Size == 8
                    ? BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(8))
                    : BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(8));
                OnKeyboard(buffer, dataOffset, device == 0);
                break;
            case RimTypeMouse:
                OnMouse(buffer, dataOffset);
                break;
        }
    }

    // ---- キーボード ----

    private void OnKeyboard(byte[] buffer, int offset, bool injected)
    {
        // フックと並行して送信し、二重分は SendKey の近接重複抑止で捨てる。
        // フックが無言で外れていてもこの経路でキーボードが生き続ける。
        Interlocked.Increment(ref _rawKeyCount);

        // RAWKEYBOARD: MakeCode u16, Flags u16, Reserved u16, VKey u16,
        // Message u32, ExtraInformation u32
        ushort makeCode = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(offset));
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(offset + 2));
        ushort vKey = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(offset + 6));
        uint extraInformation = buffer.Length >= offset + 16
            ? BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset + 12))
            : 0;

        if ((vKey is KeyboardHookPolicy.VkCapsLock
                or KeyboardHookPolicy.VkOemAttn or 0x2D
            || KeyboardHookPolicy.IsShiftKey(vKey))
            && !(_capsHotkeyRegistered && vKey == KeyboardHookPolicy.VkCapsLock))
        {
            _log($"[キー診断 raw] vKey=0x{vKey:X2} make=0x{makeCode:X2} " +
                 $"flags=0x{flags:X2} injected={injected} extraInfo=0x{extraInformation:X}");
        }

        // 非キャプチャ中ホットキーの素通し再注入は Mac へ送らない
        // （キャプチャ開始と競合した場合の意図しない英/日切替防止。
        // PowerToys 再マップで英数化した分はガード期間で識別する）
        if (injected
            && (extraInformation == (uint)ReinjectExtraInfo
                || (vKey is KeyboardHookPolicy.VkCapsLock
                        or KeyboardHookPolicy.VkOemAttn
                    && Stopwatch.GetTimestamp()
                        < Volatile.Read(ref _capsReinjectGuardUntil))))
            return;

        // PowerToys 再マップ由来の Shift 成分は Raw Input でも落とす
        // （フック側の正規化と二重に送らない。CapsLock/英数自体は
        // フック死亡時のフォールバックとしてこの経路に残す）。
        if (injected
            && extraInformation == KeyboardHookPolicy.PowerToysSingleKeyExtraInfo
            && KeyboardHookPolicy.IsShiftKey(vKey))
            return;
        if (makeCode == 0 || makeCode == 0xFF)
            return; // 取得できないキー/オーバーラン（メディアキー等はM2対象外）

        ScancodePrefix prefix =
            (flags & RiKeyE1) != 0 ? ScancodePrefix.E1 :
            (flags & RiKeyE0) != 0 ? ScancodePrefix.E0 :
            ScancodePrefix.None;
        bool down = (flags & RiKeyBreak) == 0;

        if (!HidKeymap.TryGetHidUsage((byte)makeCode, prefix, out ushort hidUsage))
        {
            int key = ((int)prefix << 8) | makeCode;
            if (_loggedUnmappedKeys.Add(key))
                _log($"対応表にないキーを無視: scancode=0x{makeCode:X2} prefix={prefix}");
            return;
        }

        // 全画面切替ショートカット Ctrl+Alt+Shift+F はMacへ送らない
        // （フック死亡時もこの経路で効く。修飾キー自体は送信済みで、
        // 解放時に通常どおり解放が送られる）
        if (hidUsage == 0x09 // F
            && (_modifiers.Flags & ModifierFlags.Ctrl) != 0
            && (_modifiers.Flags & ModifierFlags.Option) != 0
            && (_modifiers.Flags & ModifierFlags.Shift) != 0)
        {
            if (down)
                NotifyToggleFullscreen();
            return;
        }

        // CapsLockホットキー登録中はホットキー経路が正。Raw Input側の
        // CapsLock（遅れて届く押下等）を送るとMac側で二重に短押し判定
        // され、英/日切替が戻ってしまうため落とす
        if (_capsHotkeyRegistered && hidUsage == 0x39)
            return;

        // Win押下時点のウィンドウ位置を控える（スナップ前の位置）。
        if (down && _hotkeysRegistered && hidUsage is 0xE3 or 0xE7)
        {
            var f = _videoPanel.FindForm();
            if (f is not null)
                _preWinBounds = (f.Bounds, f.WindowState);
        }
        // Win+矢印: ホットキーで奪えないため、Cmd+矢印として送った上で
        // windows 側スナップで動いた自ウィンドウを元の位置へ戻す。
        if (down && _hotkeysRegistered
            && hidUsage is >= 0x4F and <= 0x52
            && (_pressedKeys.Contains(0xE3) || _pressedKeys.Contains(0xE7)))
            ScheduleSnapRestore();

        SendKey(hidUsage, down, fromHook: false);
    }

    /// <summary>全画面切替を通知する（フック/Raw二重経路の近接重複は捨てる）。</summary>
    private void NotifyToggleFullscreen()
    {
        long now = Stopwatch.GetTimestamp();
        if (now - _lastFullscreenToggleAt < Stopwatch.Frequency / 2)
            return;
        _lastFullscreenToggleAt = now;
        _onToggleFullscreen?.Invoke();
    }

    private void ScheduleSnapRestore()
    {
        if (_snapRestore is not null)
            return; // 連打中は最初の位置を保持
        var form = _videoPanel.FindForm();
        if (form is null)
            return;
        _snapRestore = _preWinBounds ?? (form.Bounds, form.WindowState);
        var timer = new System.Windows.Forms.Timer { Interval = 90 };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            timer.Dispose();
            var restore = _snapRestore;
            _snapRestore = null;
            if (restore is not { } r || form.IsDisposed)
                return;
            if (form.WindowState != r.State)
                form.WindowState = r.State;
            if (r.State == FormWindowState.Normal && form.Bounds != r.Bounds)
                form.Bounds = r.Bounds;
        };
        timer.Start();
    }

    // ---- マウス ----

    private void OnMouse(byte[] buffer, int offset)
    {
        // RAWMOUSE: usFlags u16, (padding u16), usButtonFlags u16, usButtonData i16,
        //           ulRawButtons u32, lLastX i32, lLastY i32, ...
        ushort usFlags = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(offset));
        ushort buttonFlags = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(offset + 4));
        short buttonData = BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(offset + 6));
        int lastX = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(offset + 12));
        int lastY = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(offset + 16));

        Point panelPoint = ToPanelPoint(usFlags, lastX, lastY);
        bool insidePanel = _videoPanel.ClientRectangle.Contains(panelPoint);
        bool dragging = _buttons != MouseButtonsMask.None;

        // ボタン/ホイールは映像の外（ツールバー等）では送らない。
        // ドラッグ中（ボタン押下中）は外に出ても解放を取りこぼさないよう送る。
        if (buttonFlags != 0 && (insidePanel || dragging)
            && TryNormalize(panelPoint, out ushort x, out ushort y))
        {
            SendMoveNow(x, y); // クリック位置と移動の競合を避ける（座標もボタン側に含む）
            HandleButtons(buttonFlags, x, y);
            HandleWheel(buttonFlags, buttonData, x, y);
        }

        if (insidePanel || dragging)
        {
            if (TryNormalize(panelPoint, out ushort moveX, out ushort moveY))
                QueueMove(moveX, moveY);
        }
    }

    private void HandleButtons(ushort buttonFlags, ushort x, ushort y)
    {
        (ushort DownFlag, ushort UpFlag, MouseButtonId Id, MouseButtonsMask Mask)[] map =
        {
            (RiMouseLeftDown, RiMouseLeftUp, MouseButtonId.Left, MouseButtonsMask.Left),
            (RiMouseRightDown, RiMouseRightUp, MouseButtonId.Right, MouseButtonsMask.Right),
            (RiMouseMiddleDown, RiMouseMiddleUp, MouseButtonId.Middle, MouseButtonsMask.Middle),
            (RiMouseButton4Down, RiMouseButton4Up, MouseButtonId.Back, MouseButtonsMask.Back),
            (RiMouseButton5Down, RiMouseButton5Up, MouseButtonId.Forward, MouseButtonsMask.Forward),
        };
        if ((buttonFlags & (RiMouseButton4Down | RiMouseButton4Up
                | RiMouseButton5Down | RiMouseButton5Up)) != 0)
        {
            _rawBackForwardCount++;
            long now = Stopwatch.GetTimestamp();
            if ((buttonFlags & (RiMouseButton4Down | RiMouseButton4Up)) != 0)
                _lastRawBackAt = now;
            if ((buttonFlags & (RiMouseButton5Down | RiMouseButton5Up)) != 0)
                _lastRawForwardAt = now;
            if (!_loggedRawBackForward)
            {
                _loggedRawBackForward = true;
                _log("[マウス診断] Raw Inputで戻る/進むボタンを受信");
            }
        }
        foreach ((ushort downFlag, ushort upFlag, MouseButtonId id, MouseButtonsMask mask) in map)
        {
            if ((buttonFlags & downFlag) != 0)
            {
                _buttons |= mask;
                if (_getSession()?.SendInputEvent(
                        InputMessages.SerializeButton(id, true, x, y)) == true
                    && id is MouseButtonId.Back or MouseButtonId.Forward)
                    _sentBackForwardCount++;
            }
            if ((buttonFlags & upFlag) != 0)
            {
                _buttons &= ~mask;
                if (_getSession()?.SendInputEvent(
                        InputMessages.SerializeButton(id, false, x, y)) == true
                    && id is MouseButtonId.Back or MouseButtonId.Forward)
                    _sentBackForwardCount++;
            }
        }
    }

    private void HandleWheel(ushort buttonFlags, short buttonData, ushort x, ushort y)
    {
        // Windowsのホイールデルタは 120=1ノッチ、正=上（垂直）/右（水平）。
        // プロトコルは 1/120行単位・正=上/右 なので、値をそのまま送る
        // （120=1行換算かノッチあたりの行数はMac側の解釈に委ねる。情報は落とさない）。
        if ((buttonFlags & RiMouseWheel) != 0 && buttonData != 0)
        {
            _getSession()?.SendInputEvent(
                InputMessages.SerializeWheel(0, buttonData, x, y));
        }
        if ((buttonFlags & RiMouseHWheel) != 0 && buttonData != 0)
        {
            _rawHWheelCount++;
            _lastRawHWheelAt = Stopwatch.GetTimestamp();
            _lastRawHWheelDelta = buttonData;
            if (!_loggedRawHWheel)
            {
                _loggedRawHWheel = true;
                _log($"[マウス診断] Raw Inputで水平ホイールを受信 delta={buttonData}");
            }
            if (SendHorizontalWheel(buttonData, x, y))
                _sentHWheelCount++;
        }
    }

    /// <summary>
    /// 水平ホイールを送る。タブ切替変換が有効なら水平スクロールでは
    /// なくタブ切替キー列として送る（右=次、左=前。閾値・クール
    /// ダウンで多重発火を抑止）。変換で発火しなかった分は捨てる
    /// （水平スクロールとしては送らない）。
    /// </summary>
    private bool SendHorizontalWheel(short delta, ushort x, ushort y)
    {
        TabSwitchMode mode = _tabSwitchMode;
        if (mode == TabSwitchMode.Off)
        {
            return _getSession()?.SendInputEvent(
                InputMessages.SerializeWheel(delta, 0, x, y)) == true;
        }
        long nowMs = Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;
        int direction = _tabSwitcher.Feed(delta, nowMs);
        if (direction == 0)
            return false;
        foreach ((ushort hidUsage, bool down) in
                 HorizontalWheelTabSwitcher.KeySequence(mode, direction))
            SendKey(hidUsage, down, fromHook: true);
        _sentTabSwitchCount++;
        return true;
    }

    /// <summary>
    /// WM_XBUTTONDOWN/UP・WM_MOUSEHWHEEL の代替経路。
    /// Raw Input で同じイベントが直近に来ていたら二重送信を避けて捨てる。
    /// </summary>
    private void OnWindowMouseMessage(ref Message message)
    {
        int lParam = message.LParam.ToInt32();
        var screenPoint = new Point(
            (short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
        Point panelPoint = _videoPanel.PointToClient(screenPoint);
        bool dragging = _buttons != MouseButtonsMask.None;
        if (!_videoPanel.ClientRectangle.Contains(panelPoint) && !dragging)
            return;
        if (!TryNormalize(panelPoint, out ushort x, out ushort y))
            return;
        long now = Stopwatch.GetTimestamp();
        long dedupeTicks = Stopwatch.Frequency / 3; // 約333ms
        if (message.Msg == WmMouseHWheel)
        {
            _fallbackHWheelCount++;
            short delta = (short)((message.WParam.ToInt64() >> 16) & 0xFFFF);
            if (delta == 0) return;
            if (delta == _lastRawHWheelDelta
                && now - _lastRawHWheelAt < Stopwatch.Frequency / 10)
                return; // Raw Input 経路で送信済み
            if (!_loggedFallbackHWheel)
            {
                _loggedFallbackHWheel = true;
                _log($"[マウス診断] WM_MOUSEHWHEEL代替経路で水平ホイール delta={delta}");
            }
            SendMoveNow(x, y);
            if (SendHorizontalWheel(delta, x, y))
                _sentHWheelCount++;
            return;
        }
        int xButton = (int)((message.WParam.ToInt64() >> 16) & 0xFFFF);
        (MouseButtonId Id, MouseButtonsMask Mask, long LastRawAt) = xButton switch
        {
            1 => (MouseButtonId.Back, MouseButtonsMask.Back, _lastRawBackAt),
            2 => (MouseButtonId.Forward, MouseButtonsMask.Forward, _lastRawForwardAt),
            _ => (MouseButtonId.Left, MouseButtonsMask.None, 0L),
        };
        if (Mask == MouseButtonsMask.None) return;
        _fallbackBackForwardCount++;
        bool down = message.Msg == WmXButtonDown;
        if (now - LastRawAt < dedupeTicks)
            return; // Raw Input 経路で送信済み
        if (down == ((_buttons & Mask) != 0))
            return; // 状態が既に一致（二重）
        if (!_loggedFallbackButton)
        {
            _loggedFallbackButton = true;
            _log("[マウス診断] WM_XBUTTON代替経路で戻る/進むボタンを受信");
        }
        if (down) _buttons |= Mask; else _buttons &= ~Mask;
        SendMoveNow(x, y);
        if (_getSession()?.SendInputEvent(
                InputMessages.SerializeButton(Id, down, x, y)) == true)
            _sentBackForwardCount++;
    }

    private void QueueMove(ushort x, ushort y)
    {
        long now = Stopwatch.GetTimestamp();
        if (now - _lastMoveSentAt >= MoveIntervalTicks)
        {
            SendMoveNow(x, y);
            return;
        }
        // 間引き中は最新値だけ保持し、間隔経過後に追送する（停止位置を取りこぼさない）
        _pendingMove = (x, y);
        if (_pendingMoveTimer is null)
        {
            long remainingTicks = MoveIntervalTicks - (now - _lastMoveSentAt);
            int dueMs = Math.Max(1, (int)(remainingTicks * 1000 / Stopwatch.Frequency));
            _pendingMoveTimer = new System.Threading.Timer(_ =>
            {
                _pendingMoveTimer?.Dispose();
                _pendingMoveTimer = null;
                if (CaptureActive && _pendingMove is { } pending)
                {
                    _pendingMove = null;
                    SendMoveNow(pending.X, pending.Y);
                }
            }, null, dueMs, Timeout.Infinite);
        }
    }

    private void SendMoveNow(ushort x, ushort y)
    {
        _pendingMove = null;
        _lastMoveSentAt = Stopwatch.GetTimestamp();
        uint sequence = ++_moveSequence;
        _getSession()?.SendInputMove(
            InputMessages.SerializeMove(sequence, x, y, _buttons));
    }

    // ---- 座標変換 ----

    private Point ToPanelPoint(ushort usFlags, int lastX, int lastY)
    {
        Point screenPoint;
        if ((usFlags & MouseMoveAbsolute) != 0)
        {
            // 絶対座標デバイス（タブレット/RDP等）: 0〜65535 を画面矩形へ戻す
            Rectangle bounds = (usFlags & MouseVirtualDesktop) != 0
                ? SystemInformation.VirtualScreen
                : Screen.PrimaryScreen?.Bounds ?? SystemInformation.VirtualScreen;
            screenPoint = new Point(
                bounds.X + (int)Math.Round(lastX / 65535.0 * Math.Max(0, bounds.Width - 1)),
                bounds.Y + (int)Math.Round(lastY / 65535.0 * Math.Max(0, bounds.Height - 1)));
        }
        else
        {
            // 通常マウスは相対移動しか来ないため、現在のカーソル位置を絶対座標として使う
            screenPoint = Cursor.Position;
        }
        return _videoPanel.PointToClient(screenPoint);
    }

    private bool TryNormalize(Point panelPoint, out ushort x, out ushort y)
    {
        (int sourceWidth, int sourceHeight) = _getSourceSize();
        LetterboxRect rect = Letterbox.Fit(
            sourceWidth, sourceHeight,
            _videoPanel.ClientSize.Width, _videoPanel.ClientSize.Height);
        return Letterbox.TryNormalize(panelPoint.X, panelPoint.Y, rect, out x, out y);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        SetCaptureActive(false, "終了");
        SetSuppressionActive(false, "終了");
        _selfTestTimer?.Dispose();
        _selfTestTimer = null;
        UninstallKeyboardHook();
        _disposed = true;
        ResetState();
    }

    // ---- P/Invoke ----

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputDevice
    {
        public ushort UsagePage;
        public ushort Usage;
        public uint Flags;
        public IntPtr Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputHeader
    {
        public uint Type;
        public uint Size;
        public IntPtr Device;
        public IntPtr WParam;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterRawInputDevices(
        RawInputDevice[] devices, uint numDevices, uint size);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(
        IntPtr rawInput, uint command, IntPtr data, ref uint size, uint sizeHeader);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public int VkCode;
        public int ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(
        int idHook, LowLevelKeyboardProc proc, IntPtr module, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(
        IntPtr hook, int nCode, IntPtr wParam, IntPtr lParam);

    // フック専用スレッドのメッセージループ（最小再現 spikes/hook-test と同一定義）
    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int PtX;
        public int PtY;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetMessage(out Msg msg, IntPtr hwnd, uint min, uint max);

    private const uint PmNoRemove = 0x0000;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessage(
        out Msg msg, IntPtr hwnd, uint min, uint max, uint removeMsg);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref Msg msg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref Msg msg);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    // 自己診断 SendInput 用。INPUT は x64 で40バイト（union は
    // MOUSEINPUT 32バイトが最大。KEYBDINPUT だけだと32バイトになり
    // SendInput が ERROR_INVALID_PARAMETER で失敗する）
    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mi;
        [FieldOffset(0)] public KeybdInput Ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeybdInput
    {
        public ushort Vk;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(
        IntPtr hwnd, int id, uint modifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);

}
