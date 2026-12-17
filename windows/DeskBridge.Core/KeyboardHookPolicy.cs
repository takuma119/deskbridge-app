namespace DeskBridge.Core;

/// <summary>WH_KEYBOARD_LL フックで受けたキーイベントに対する判定。</summary>
public enum KeyboardHookDecision
{
    /// <summary>抑止せず Windows 側へ通す（Mac へは送らない）。</summary>
    PassThrough,
    /// <summary>Windows 側で抑止し、Mac へ送信する。</summary>
    SuppressAndSend,
    /// <summary>Windows 側で抑止するが、Mac へは送らない（対応表にないキー等）。</summary>
    SuppressOnly,
    /// <summary>キャプチャ解除ショートカット。抑止してキャプチャを終了する。</summary>
    ReleaseCapture,
    /// <summary>全画面切替ショートカット。抑止して全画面を切り替える。</summary>
    ToggleFullscreen,
}

/// <summary>
/// フック判定の結果。Prefix は「現在のキーより前に Mac へ送るべきキー」
/// （PowerToys 合成 Shift を保留していて、CapsLock 以外が来たため
/// Shift 押下として確定させる場合など）。
/// </summary>
public readonly record struct KeyboardHookOutcome(
    KeyboardHookDecision Decision,
    ushort? PrefixHidUsage = null,
    bool PrefixDown = false);

/// <summary>
/// 低レベルキーボードフック（WH_KEYBOARD_LL）の判定ロジック（UI非依存、テスト対象）。
///
/// キャプチャ中（映像フォーカス中）は原則すべてのキーを抑止して Mac へ送る。
/// これにより CapsLock が Windows 本体で反転せず、Windowsキー単体・
/// Win+矢印・Alt+Tab・Ctrl+Esc 等の OS ショートカットも Windows 側で
/// 先に処理されずに Mac へ届く。送信はフックと Raw Input の二重経路で、
/// 同一キーの近接重複は呼び出し側で抑止する。
///
/// 例外（Windows 側へ通す/解除する）:
/// - 合成注入イベント（LLKHF_INJECTED）: 原則は他アプリの SendInput 等を
///   奪わないため通す。ただし PowerToys Keyboard Manager の単キー再マップ
///   由来（dwExtraInfo = <see cref="PowerToysSingleKeyExtraInfo"/>）の
///   CapsLock / 英数（VK_OEM_ATTN）と、それに付随する Shift だけは例外で、
///   抑止して物理 CapsLock 押下として Mac へ送る。本人環境では CapsLock が
///   英数（VK 0xF0）へ再マップされており、合成イベントを一律に通すと
///   Windows 側 IME/CapsLock も反応してしまうため。Shift+CapsLock 形式の
///   再マップでも Shift 成分を落として CapsLock 単体として送る。
/// - Alt+F4: 緊急脱出としてウィンドウを閉じる操作を通す（Mac へは送らない）
/// - Ctrl+Alt+Shift+Esc: キャプチャ解除ショートカット（DESIGN §4.1）
/// - Ctrl+Alt+Shift+F: 全画面切替ショートカット（F11はMac側を奪わないため使わない）
/// Ctrl+Alt+Del は OS のセキュアアテンションのためフックでは奪えない
/// （押すとフォーカス喪失でキャプチャが終了する）。
/// </summary>
public static class KeyboardHookPolicy
{
    // 仮想キーコード（判定に使うものだけ）
    public const int VkEscape = 0x1B;
    public const int VkF4 = 0x73;
    public const int VkF = 0x46;
    public const int VkShift = 0x10;
    public const int VkCapsLock = 0x14;
    public const int VkPause = 0x13;
    public const int VkSnapshot = 0x2C; // PrintScreen
    public const int VkNumLock = 0x90;
    public const int VkLWin = 0x5B;
    public const int VkRWin = 0x5C;
    public const int VkApps = 0x5D; // Menu キー（対応表では Application 0x65）
    public const int VkLShift = 0xA0;
    public const int VkRShift = 0xA1;
    public const int VkOemAttn = 0xF0; // 英数（VK_DBE_ALPHANUMERIC）

    /// <summary>
    /// PowerToys Keyboard Manager が単キー再マップの SendInput に付ける
    /// dwExtraInfo（KEYBOARDMANAGER_SINGLEKEY_FLAG）。他アプリの合成注入と
    /// 区別し、奪う範囲を PowerToys 由来の CapsLock 系だけに限定するために使う。
    /// </summary>
    public const long PowerToysSingleKeyExtraInfo = 0x11;

    public static bool IsShiftKey(int vkCode) =>
        vkCode is VkShift or VkLShift or VkRShift;

    public static bool IsCapsLockKey(int vkCode) =>
        vkCode is VkCapsLock or VkOemAttn;

    /// <summary>
    /// 状態を持たない単発判定（互換用）。PowerToys 合成 Shift の保留など
    /// イベント列の判定が必要な場合は <see cref="KeyboardHookPolicyEngine"/> を使う。
    /// </summary>
    public static KeyboardHookDecision Decide(
        int vkCode, int scanCode, bool extended, bool down,
        bool altDown, bool injected, ModifierFlags modifiers,
        long extraInfo = 0, bool capsLockSendOwnedByHotkey = false) =>
        new KeyboardHookPolicyEngine().Decide(
            vkCode, scanCode, extended, down, altDown, injected, modifiers,
            extraInfo, capsLockSendOwnedByHotkey)
            .Decision;

    /// <summary>
    /// フックの (vkCode, scanCode, extended) → HID Usage 変換。
    /// 基本はスキャンコード対応表（keymap.json 生成）だが、フックでは
    /// E1 プレフィックスや拡張ビットが Raw Input と食い違うキーを vkCode で補う。
    /// </summary>
    public static bool TryGetHidUsage(int vkCode, int scanCode, bool extended, out ushort hidUsage)
    {
        switch (vkCode)
        {
            case VkCapsLock:
            case VkOemAttn: hidUsage = 0x39; return true; // 英数も物理 CapsLock として扱う
            case VkShift:
            case VkLShift: hidUsage = 0xE1; return true;
            case VkRShift: hidUsage = 0xE5; return true;
            case VkPause: hidUsage = 0x48; return true;    // E1 0x45（フックでは区別不可）
            case VkNumLock: hidUsage = 0x53; return true;  // 0x45。拡張ビットが立つ環境がある
            case VkSnapshot: hidUsage = 0x46; return true; // PrintScreen（E0 0x37）
            case VkLWin: hidUsage = 0xE3; return true;     // → Command Left
            case VkRWin: hidUsage = 0xE7; return true;     // → Command Right
        }
        if (scanCode <= 0 || scanCode > 0xFF)
        {
            hidUsage = 0;
            return false;
        }
        return HidKeymap.TryGetHidUsage((byte)scanCode, extended, out hidUsage);
    }
}

/// <summary>
/// イベント列を踏まえたフック判定。PowerToys 合成 Shift は、次に来るのが
/// CapsLock 系なら Shift 成分として捨て、それ以外なら Shift 押下として
/// 確定させるため、押下イベントを保留する。保留が続く場合（Shift 単体の
/// 再マップを押しっぱなし等）は呼び出し側が短いタイマーで
/// <see cref="FlushPendingShift"/> を呼んで確定させる。
/// </summary>
public sealed class KeyboardHookPolicyEngine
{
    private ushort? _pendingShiftHid;   // 保留中の PowerToys 合成 Shift（未送信）
    private ushort? _activeShiftHid;    // 確定して Mac へ押下送信済みの合成 Shift
    private ushort? _discardedShiftHid; // CapsLock 付随として捨てた合成 Shift（解放待ち）
    private bool _capsLockDown;         // PowerToys 合成 CapsLock/英数の押下中

    public bool HasPendingShift => _pendingShiftHid.HasValue;

    public void Reset()
    {
        _pendingShiftHid = null;
        _activeShiftHid = null;
        _discardedShiftHid = null;
        _capsLockDown = false;
    }

    /// <summary>保留中の合成 Shift を Shift 押下として確定させる（タイマー用）。</summary>
    public ushort? FlushPendingShift()
    {
        if (_pendingShiftHid is not { } hid)
            return null;
        _pendingShiftHid = null;
        _activeShiftHid = hid;
        return hid;
    }

    /// <summary>
    /// フックイベントの判定。modifiers はこのイベント適用前の修飾状態
    /// （解除ショートカットと Alt+F4 の判定に使う）。
    /// </summary>
    public KeyboardHookOutcome Decide(
        int vkCode, int scanCode, bool extended, bool down,
        bool altDown, bool injected, ModifierFlags modifiers,
        long extraInfo = 0, bool capsLockSendOwnedByHotkey = false)
    {
        bool isPowerToys = injected
            && extraInfo == KeyboardHookPolicy.PowerToysSingleKeyExtraInfo;
        // 合成 CapsLock/英数は dwExtraInfo によらず抑止して Mac へ送る。
        // PowerToys 以外の再マッパーや extraInfo が伝播しない経路でも
        // windows 側 CapsLock/IME が反応しないようにするため（キャプチャ中のみ）。
        if (injected && KeyboardHookPolicy.IsCapsLockKey(vkCode))
            return DecidePowerToys(vkCode, scanCode, extended, down,
                capsLockSendOwnedByHotkey);
        if (injected && !isPowerToys)
            return new KeyboardHookOutcome(KeyboardHookDecision.PassThrough);
        if (isPowerToys)
            return DecidePowerToys(vkCode, scanCode, extended, down,
                capsLockSendOwnedByHotkey);

        bool ctrl = (modifiers & ModifierFlags.Ctrl) != 0;
        bool alt = altDown || (modifiers & ModifierFlags.Option) != 0;
        bool shift = (modifiers & ModifierFlags.Shift) != 0;

        // キャプチャ解除ショートカット（押下時のみ。解放は抑止のみで Mac へ送らない）
        if (vkCode == KeyboardHookPolicy.VkEscape && ctrl && alt && shift)
            return new KeyboardHookOutcome(down
                ? KeyboardHookDecision.ReleaseCapture
                : KeyboardHookDecision.SuppressOnly);

        // 全画面切替ショートカット（押下時のみ。解放は抑止のみで Mac へ送らない）
        if (vkCode == KeyboardHookPolicy.VkF && ctrl && alt && shift)
            return new KeyboardHookOutcome(down
                ? KeyboardHookDecision.ToggleFullscreen
                : KeyboardHookDecision.SuppressOnly);

        // Alt+F4 は緊急脱出として通す。F4 の押下・解放とも Mac へ送らない
        // （Alt 自体の押下は送信済みだが、終了時の release-all で解放される）。
        if (vkCode == KeyboardHookPolicy.VkF4 && alt)
            return new KeyboardHookOutcome(KeyboardHookDecision.PassThrough);

        // CapsLock の送信者が RegisterHotKey 経路に一本化されている間は、
        // フック側は抑止のみにする。ホットキーの合成押下+解放とフックの
        // 実押下+解放が両方 Mac へ届くと、短押し判定が2回走って
        // 英/日切替が戻ってしまう（押下+解放ペアの二重送信は同一方向の
        // 近接重複抑止では防げない）。付随する保留 Shift も捨てる。
        if (capsLockSendOwnedByHotkey
            && KeyboardHookPolicy.IsCapsLockKey(vkCode))
        {
            if (down)
            {
                _capsLockDown = true;
                if (_pendingShiftHid is { } pending)
                {
                    _discardedShiftHid = pending;
                    _pendingShiftHid = null;
                }
            }
            else
            {
                _capsLockDown = false;
            }
            return new KeyboardHookOutcome(KeyboardHookDecision.SuppressOnly);
        }

        // 保留中の合成 Shift がある状態で物理キーが来たら、Shift 押下として
        // 先に確定させてから現在のキーを送る（押しっぱなしの再マップ Shift が
        // 物理キー入力の修飾として効くように）。
        ushort? prefix = FlushPendingShift();
        KeyboardHookDecision decision =
            KeyboardHookPolicy.TryGetHidUsage(vkCode, scanCode, extended, out _)
                ? KeyboardHookDecision.SuppressAndSend
                : KeyboardHookDecision.SuppressOnly;
        return new KeyboardHookOutcome(decision, prefix, PrefixDown: prefix.HasValue);
    }

    private KeyboardHookOutcome DecidePowerToys(
        int vkCode, int scanCode, bool extended, bool down,
        bool capsLockSendOwnedByHotkey = false)
    {
        if (KeyboardHookPolicy.IsShiftKey(vkCode))
        {
            KeyboardHookPolicy.TryGetHidUsage(vkCode, scanCode, extended, out ushort hid);
            if (down)
            {
                // CapsLock 押下中の Shift（逆順の組み合わせ）も付随成分として捨てる
                if (_capsLockDown)
                {
                    _discardedShiftHid = hid;
                    return new KeyboardHookOutcome(KeyboardHookDecision.SuppressOnly);
                }
                if (_pendingShiftHid == hid || _activeShiftHid == hid
                    || _discardedShiftHid == hid)
                    return new KeyboardHookOutcome(KeyboardHookDecision.SuppressOnly);
                // 別の Shift が保留中なら先に確定させてから保留を移す
                ushort? prefix = FlushPendingShift();
                _pendingShiftHid = hid;
                return new KeyboardHookOutcome(
                    KeyboardHookDecision.SuppressOnly, prefix, PrefixDown: prefix.HasValue);
            }

            if (_discardedShiftHid == hid)
            {
                _discardedShiftHid = null;
                return new KeyboardHookOutcome(KeyboardHookDecision.SuppressOnly);
            }
            if (_activeShiftHid == hid)
            {
                _activeShiftHid = null;
                return new KeyboardHookOutcome(KeyboardHookDecision.SuppressAndSend);
            }
            if (_pendingShiftHid == hid)
            {
                // Shift 単体の再マップ: 押下を前置して解放とあわせて送る
                _pendingShiftHid = null;
                return new KeyboardHookOutcome(
                    KeyboardHookDecision.SuppressAndSend, hid, PrefixDown: true);
            }
            // 対応する押下を見ていない解放は、Windows 側の Shift 状態を
            // 残さないよう通す（キャプチャ開始前から押されていた場合等）
            return new KeyboardHookOutcome(KeyboardHookDecision.PassThrough);
        }

        if (KeyboardHookPolicy.IsCapsLockKey(vkCode))
        {
            if (down)
            {
                _capsLockDown = true;
                // 付随 Shift は捨て、物理 CapsLock 単体として送る
                if (_pendingShiftHid is { } pending)
                {
                    _discardedShiftHid = pending;
                    _pendingShiftHid = null;
                }
            }
            else
            {
                _capsLockDown = false;
            }
            // 送信者がホットキー経路に一本化されている間は抑止のみ
            // （物理 CapsLock と同じ理由。二重の短押し判定を防ぐ）
            return new KeyboardHookOutcome(capsLockSendOwnedByHotkey
                ? KeyboardHookDecision.SuppressOnly
                : KeyboardHookDecision.SuppressAndSend);
        }

        // CapsLock 系以外の PowerToys 再マップは従来どおり通す。ただし
        // 保留中の Shift がある場合（Shift+他キー形式の再マップ）は、
        // Shift と現在のキーを Mac へ送って組み合わせを成立させる。
        if (_pendingShiftHid.HasValue || _activeShiftHid.HasValue)
        {
            ushort? prefix = FlushPendingShift();
            KeyboardHookDecision decision =
                KeyboardHookPolicy.TryGetHidUsage(vkCode, scanCode, extended, out _)
                    ? KeyboardHookDecision.SuppressAndSend
                    : KeyboardHookDecision.SuppressOnly;
            return new KeyboardHookOutcome(decision, prefix, PrefixDown: prefix.HasValue);
        }
        return new KeyboardHookOutcome(KeyboardHookDecision.PassThrough);
    }
}
