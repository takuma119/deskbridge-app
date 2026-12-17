using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text.Json;
using DeskBridge.Client.ClipboardFeature;
using DeskBridge.Client.Input;
using DeskBridge.Client.Media;
using DeskBridge.Client.Net;
using DeskBridge.Core;

namespace DeskBridge.Client;

/// <summary>
/// メインウィンドウ: 発見・接続操作、映像表示（D3D11スワップチェーン）、
/// 統計HUD（下部ステータスバー）、ログ、入力キャプチャ制御（M2）。
/// 映像パネルをクリックしてフォーカスが入っている間だけ入力をMacへ送る。
/// </summary>
internal sealed class MainForm : Form
{
    private readonly ComboBox _hostCombo = new()
    {
        Width = 300,
        DropDownStyle = ComboBoxStyle.DropDown, // 手動IP入力も可
    };
    private readonly Button _discoverButton = new() { Text = "発見", AutoSize = true };
    private readonly Button _connectButton = new() { Text = "接続", AutoSize = true };
    private readonly Button _disconnectButton = new() { Text = "切断", AutoSize = true, Enabled = false };
    private readonly Label _stateLabel = new() { Text = "未接続", AutoSize = true };
    private readonly TrackBar _volumeBar = new()
    {
        Minimum = 0, Maximum = 100, Value = 100, Width = 110,
        TickStyle = TickStyle.None,
    };
    private readonly CheckBox _muteCheck = new() { Text = "ミュート", AutoSize = true };
    // 左右スクロール→タブ切替変換（右=次のタブ、左=前のタブ）
    private readonly CheckBox _tabSwitchCheck = new()
        { Text = "左右スクロール→タブ切替", AutoSize = true, Checked = true };
    private readonly ComboBox _tabSwitchModeCombo = new()
    {
        Width = 150,
        DropDownStyle = ComboBoxStyle.DropDownList,
    };
    // 映像上ローカルカーソルのサイズ（px）
    private static readonly int[] CursorSizes = { 24, 32, 36, 40, 48 };
    private const int DefaultCursorSize = 36;
    private readonly ComboBox _cursorSizeCombo = new()
    {
        Width = 70,
        DropDownStyle = ComboBoxStyle.DropDownList,
    };
    // 配信画素数（UIの大きさはそのまま、1920x1200 / 2560x1600）
    private static readonly (int Width, int Height)[] Resolutions =
        { (1920, 1200), (2560, 1600) };
    private readonly ComboBox _resolutionCombo = new()
    {
        Width = 150,
        DropDownStyle = ComboBoxStyle.DropDownList,
    };
    private bool _resolutionDefault2560Applied;
    private string? _lastKnownHost; // 前回接続先IP（探索のユニキャスト併送先）
    private string? _pendingHost; // 接続試行中の相手（成功したら保存）
    // 自動再接続: ユーザーが接続を希望している間だけ、予期せぬ切断で
    // 指数バックオフ再試行する。手動切断・終了で希望を取り消す。
    private bool _wantConnection;
    private string? _desiredHost;
    private int _desiredPort = SignalingChannel.DefaultPort;
    private CancellationTokenSource? _reconnectCts;
    private Task? _reconnectTask;
    private readonly Button _fullscreenButton = new()
        { Text = "全画面", AutoSize = true };
    // 既定はコンパクト表示。「詳細」で副次項目・ログ欄を出す
    private readonly Button _detailButton = new()
        { Text = "詳細", AutoSize = true };
    private bool _compact = true;
    // コンパクト表示で畳む副次項目（音量・タブ切替・カーソル等）
    private readonly List<Control> _compactHiddenControls = new();
    private TableLayoutPanel? _layout;
    private bool _isFullscreen;
    private bool _startFullscreen; // 設定で保存された全画面状態（起動時に適用）
    private Rectangle _preFullscreenBounds;
    private FormWindowState _preFullscreenState;
    private FormBorderStyle _preFullscreenBorder;
    private readonly SelectablePanel _videoPanel = new()
    {
        BackColor = Color.Black,
        BorderStyle = BorderStyle.None,
        Dock = DockStyle.Fill,
        // 既定マージン(四方3px)が残ると全画面時に白い枠線になる
        Margin = Padding.Empty,
        Padding = Padding.Empty,
    };
    // 映像上のローカルカーソル。nmac側カーソルは映像内で遅れて追従し
    // 二重に見えるため、ローカル側を大きく高コントラストにして
    // 「今の位置」はこちらで分かるようにする
    private Cursor _videoCursor = CreateArrowCursor(DefaultCursorSize);
    private readonly TextBox _logBox = new()
    {
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Vertical,
        Dock = DockStyle.Fill,
        Font = new Font("Consolas", 9f),
        WordWrap = false,
    };
    private readonly Label _statsLabel = new()
    {
        Text = "fps - / Mbps - / drop - / decode - ms",
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleLeft,
        Font = new Font("Consolas", 10f),
        BorderStyle = BorderStyle.Fixed3D,
    };
    private readonly System.Windows.Forms.Timer _statsTimer = new() { Interval = 500 };

    private D3D11VideoRenderer? _renderer;
    private VideoPipeline? _pipeline;
    private PeerSession? _session;
    private ClipboardSyncService? _clipboardSync;
    private string _transferStatus = "";
    private AudioPlayer? _audioPlayer;
    private RawInputCapture? _capture;
    private bool _cleaningUp;
    private bool _connected;
    private bool _formActive;
    /// <summary>解除ショートカットで止めた状態。映像クリックまで再開しない。</summary>
    private bool _captureReleaseLatched;
    private int _statsTickCount;
    private int _logLineCount; // Lines.Length の全行走査を毎ログでしない
    private VideoStats? _previousStats;
    private DateTimeOffset _previousStatsAt;
    // 適応ビットレート（M4）: nmacから通知される現在の目標
    private double _adaptiveTargetMbps;
    private int _adaptiveTargetFps;
    // receiver-stats送信の差分基準（約1秒間隔）
    private VideoStats? _lastReportedStats;

    /// <summary>--connect で指定された自動接続先（null なら通常起動で発見から）。</summary>
    private readonly string? _autoConnectTarget;

    public MainForm(string? autoConnectTarget = null)
    {
        _autoConnectTarget = autoConnectTarget;
        Text = "DeskBridge";
        // タスクバー/タイトルバーのアイコンはForm.Icon（ApplicationIconはexe用で効かない）
        try
        {
            using var iconStream = typeof(MainForm).Assembly
                .GetManifestResourceStream("DeskBridge.Client.DeskBridge.ico");
            if (iconStream is not null) Icon = new Icon(iconStream);
        }
        catch { /* アイコン取得失敗時は既定のまま */ }
        // 背景の黒は全画面中だけ（ToggleFullscreenで切替）。
        // 常時黒にすると通常表示の設定欄の文字が見えなくなる
        Margin = Padding.Empty;
        Padding = Padding.Empty;
        _videoPanel.Cursor = _videoCursor;
        ClientSize = new Size(1280, 860);
        MinimumSize = new Size(800, 600);

        var toolbar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = false,
            Margin = Padding.Empty,
            Padding = new Padding(6),
        };
        toolbar.Controls.Add(new Label { Text = "Mac:", AutoSize = true, Padding = new Padding(0, 6, 0, 0) });
        toolbar.Controls.Add(_hostCombo);
        toolbar.Controls.Add(_discoverButton);
        toolbar.Controls.Add(_connectButton);
        toolbar.Controls.Add(_disconnectButton);
        toolbar.Controls.Add(_stateLabel);
        // 並び順（本人指定）: 接続・切断 → 全画面 → 詳細 →
        // 音量 → ミュート → カーソル → 左右スクロールタブ切替
        toolbar.Controls.Add(_fullscreenButton);
        toolbar.Controls.Add(_detailButton);
        var volumeLabel = new Label
            { Text = "音量:", AutoSize = true, Padding = new Padding(12, 6, 0, 0) };
        toolbar.Controls.Add(volumeLabel);
        toolbar.Controls.Add(_volumeBar);
        toolbar.Controls.Add(_muteCheck);
        _compactHiddenControls.AddRange(
            new Control[] { volumeLabel, _volumeBar, _muteCheck });
        var cursorLabel = new Label
            { Text = "カーソル:", AutoSize = true, Padding = new Padding(12, 6, 0, 0) };
        toolbar.Controls.Add(cursorLabel);
        _compactHiddenControls.Add(cursorLabel);
        _cursorSizeCombo.Items.AddRange(CursorSizes
            .Select(size => (object)$"{size}px").ToArray());
        _cursorSizeCombo.SelectedIndex = Array.IndexOf(CursorSizes, DefaultCursorSize);
        toolbar.Controls.Add(_cursorSizeCombo);
        _compactHiddenControls.Add(_cursorSizeCombo);
        _tabSwitchModeCombo.Items.AddRange(new object[]
            { "Ctrl+Tab", "Cmd+Shift+] / [" });
        _tabSwitchModeCombo.SelectedIndex = 0;
        toolbar.Controls.Add(_tabSwitchCheck);
        toolbar.Controls.Add(_tabSwitchModeCombo);
        _compactHiddenControls.AddRange(
            new Control[] { _tabSwitchCheck, _tabSwitchModeCombo });
        var resolutionLabel = new Label
            { Text = "画素数:", AutoSize = true, Padding = new Padding(12, 6, 0, 0) };
        toolbar.Controls.Add(resolutionLabel);
        _resolutionCombo.Items.AddRange(new object[]
            { "フルHD 1920×1200", "2K 2560×1600" });
        _resolutionCombo.SelectedIndex = 1; // 既定は2K 2560×1600
        toolbar.Controls.Add(_resolutionCombo);
        _compactHiddenControls.AddRange(
            new Control[] { resolutionLabel, _resolutionCombo });
        var layout = new TableLayoutPanel
        {
            CellBorderStyle = TableLayoutPanelCellBorderStyle.None,
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            ColumnCount = 1,
            RowCount = 4,
        };
        _logBox.Margin = Padding.Empty;
        _statsLabel.Margin = Padding.Empty;
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 120f));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28f)); // 下部ステータスバー
        layout.Controls.Add(toolbar, 0, 0);
        layout.Controls.Add(_videoPanel, 0, 1);
        layout.Controls.Add(_logBox, 0, 2);
        layout.Controls.Add(_statsLabel, 0, 3);
        _layout = layout;
        Controls.Add(layout);

        _discoverButton.Click += async (_, _) => await DiscoverAsync();
        _connectButton.Click += async (_, _) => await ConnectAsync();
        _disconnectButton.Click += async (_, _) =>
            await DisconnectAsync("切断しました", manual: true);
        _volumeBar.ValueChanged += (_, _) =>
        {
            if (_audioPlayer is not null)
                _audioPlayer.Volume = _volumeBar.Value / 100f;
        };
        _muteCheck.CheckedChanged += (_, _) =>
        {
            if (_audioPlayer is not null)
                _audioPlayer.Muted = _muteCheck.Checked;
        };
        LoadClientSettings();
        ApplyCompact(); // 既定はコンパクト表示
        _tabSwitchCheck.CheckedChanged += (_, _) => ApplyTabSwitchSettings(save: true);
        _tabSwitchModeCombo.SelectedIndexChanged += (_, _) =>
            ApplyTabSwitchSettings(save: true);
        _cursorSizeCombo.SelectedIndexChanged += (_, _) =>
            ApplyCursorSize(save: true);
        _fullscreenButton.Click += (_, _) => ToggleFullscreen();
        _detailButton.Click += (_, _) =>
        {
            _compact = !_compact;
            ApplyCompact();
            // ボタンにフォーカスが残ると入力キャプチャが
            // 止まったように見えるため、映像へ戻して状態を再判定する
            _videoPanel.Focus();
            UpdateCaptureState("詳細切替");
        };
        _resolutionCombo.SelectedIndexChanged += (_, _) =>
            ApplyResolution(save: true);
        _videoPanel.Resize += (_, _) =>
        {
            try
            {
                _renderer?.Resize(
                    _videoPanel.ClientSize.Width, _videoPanel.ClientSize.Height);
            }
            catch (Exception ex)
            {
                // 全画面/コンパクト切替時のスワップチェーン再作成失敗で
                // UIスレッドを落とさない。次フレームで再試行される
                Log($"映像リサイズ失敗: {ex.Message}");
            }
        };
        _statsTimer.Tick += (_, _) =>
        {
            UpdateStats();
            _clipboardSync?.Poll();
            // 約10秒ごとにキーボードフック生存を確認する（無言解除対策。
            // 張り直しはせず自己診断のみ）
            // 約1秒ごとに受信統計をnmacへ送る（適応ビットレート制御）
            if (_statsTickCount % 2 == 0)
                SendReceiverStats();
            if (++_statsTickCount % 20 == 0)
                _capture?.RefreshKeyboardHook();
        };
        Load += OnLoad;
        FormClosing += OnFormClosing;

        // 入力キャプチャ（M2）: 映像パネルのフォーカスで開始/終了する
        KeyPreview = true;
        _videoPanel.MouseDown += (_, _) =>
        {
            _captureReleaseLatched = false;
            _videoPanel.Focus();
            UpdateCaptureState("映像クリック");
        };
        _videoPanel.GotFocus += (_, _) => UpdateCaptureState("映像フォーカス");
        // ドラッグ&ドロップ転送（段階B）: wmac画面へファイルをドロップ
        _videoPanel.AllowDrop = true;
        _videoPanel.DragEnter += (_, e) =>
        {
            e.Effect = _connected && _clipboardSync is not null
                && e.Data?.GetDataPresent(DataFormats.FileDrop) == true
                ? DragDropEffects.Copy
                : DragDropEffects.None;
        };
        _videoPanel.DragDrop += (_, e) =>
        {
            if (e.Data?.GetData(DataFormats.FileDrop) is not string[] paths
                || paths.Length == 0 || _clipboardSync is null)
                return;
            Point panelPoint = _videoPanel.PointToClient(new Point(e.X, e.Y));
            VideoStats? stats = _pipeline?.GetStats();
            (int sourceWidth, int sourceHeight) =
                stats is { Width: > 0, Height: > 0 }
                    ? (stats.Width, stats.Height)
                    : (2560, 1600);
            LetterboxRect rect = Core.Letterbox.Fit(
                sourceWidth, sourceHeight,
                _videoPanel.ClientSize.Width, _videoPanel.ClientSize.Height);
            // レターボックス余白へのドロップは端にクランプされる
            if (!Core.Letterbox.TryNormalize(
                    panelPoint.X, panelPoint.Y, rect, out ushort x, out ushort y))
                return;
            _clipboardSync.SendDroppedFiles(paths, x, y);
        };
        _videoPanel.LostFocus += (_, _) => UpdateCaptureState("映像フォーカス喪失");
        Activated += (_, _) =>
        {
            _formActive = true;
            UpdateCaptureState("ウィンドウ復帰");
        };
        Deactivate += (_, _) =>
        {
            _formActive = false;
            UpdateCaptureState("フォーカス喪失");
        };
        // キャプチャ中はキーをローカルUI（ボタン起動・フォーカス移動等）に使わせない。
        // Raw Input側でMacへ送るのが本体で、こちらは二重作用の防止。
        KeyDown += (_, e) => SuppressKeyIfCapturing(e);
        KeyUp += (_, e) => SuppressKeyIfCapturing(e);
        KeyPress += (_, e) =>
        {
            if (_capture?.CaptureActive == true)
                e.Handled = true;
        };
    }

    private void SuppressKeyIfCapturing(KeyEventArgs e)
    {
        if (_capture?.CaptureActive != true)
            return;
        e.Handled = true;
        e.SuppressKeyPress = true;
    }

    /// <summary>
    /// キャプチャ中はTab/矢印等のコマンドキーでフォーカスが逃げないようにする。
    /// （Alt+Tab・Windowsキー等のOSショートカットは低レベルフック側で抑止する）
    /// </summary>
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        // Alt+F4（ウィンドウを閉じる）だけは緊急脱出として常に通す
        if (_capture?.CaptureActive == true && keyData != (Keys.Alt | Keys.F4))
            return true;
        // 非キャプチャ時はF11で全画面切替（キャプチャ中はMacへ送るため、
        // 代わりに Ctrl+Alt+Shift+F を入力キャプチャ側で受ける）
        if (keyData == Keys.F11)
        {
            ToggleFullscreen();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void WndProc(ref Message m)
    {
        _capture?.HandleMessage(ref m); // WM_INPUT のみ処理する
        base.WndProc(ref m); // WM_INPUT の後始末のため必ず呼ぶ
    }

    // ---- 映像上ローカルカーソル ----

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        public bool FIcon;
        public int XHotspot;
        public int YHotspot;
        public IntPtr HbmMask;
        public IntPtr HbmColor;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconIndirect(ref IconInfo iconInfo);

    [DllImport("user32.dll")]
    private static extern bool GetIconInfo(IntPtr hIcon, out IconInfo iconInfo);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    private int SelectedCursorSize =>
        _cursorSizeCombo.SelectedIndex >= 0
            ? CursorSizes[_cursorSizeCombo.SelectedIndex]
            : DefaultCursorSize;

    private void ApplyCursorSize(bool save)
    {
        Cursor old = _videoCursor;
        _videoCursor = CreateArrowCursor(SelectedCursorSize);
        _videoPanel.Cursor = _videoCursor;
        if (!ReferenceEquals(old, Cursors.Arrow))
            old.Dispose();
        if (save)
            SaveClientSettings();
    }

    /// <summary>
    /// 矢印カーソル（白地＋黒縁＋影、指定px）を生成する。
    /// 標準カーソルや十字は映像の内容に埋もれて見失いやすいため、
    /// 明暗どちらの背景でも輪郭が残る配色にする。ホットスポットは矢印の先端。
    /// 形状は48px基準の座標を指定サイズへ比例縮小する。
    /// </summary>
    private static Cursor CreateArrowCursor(int size)
    {
        float scale = size / 48f;
        using var bitmap = new Bitmap(size, size);
        using (Graphics g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            PointF[] arrow =
            {
                new(6, 3), new(6, 38), new(15, 30), new(21, 45),
                new(28, 42), new(22, 28), new(35, 28),
            };
            arrow = arrow
                .Select(p => new PointF(p.X * scale, p.Y * scale)).ToArray();
            // 影（右下へずらした半透明黒）
            PointF[] shadow = arrow
                .Select(p => new PointF(p.X + 3 * scale, p.Y + 3 * scale)).ToArray();
            using (var shadowBrush = new SolidBrush(Color.FromArgb(110, 0, 0, 0)))
                g.FillPolygon(shadowBrush, shadow);
            using (var fill = new SolidBrush(Color.White))
                g.FillPolygon(fill, arrow);
            using var outline = new Pen(Color.Black, Math.Max(1.5f, 3f * scale))
            {
                LineJoin = LineJoin.Round,
            };
            g.DrawPolygon(outline, arrow);
        }
        IntPtr hIcon = bitmap.GetHicon();
        if (!GetIconInfo(hIcon, out IconInfo info))
        {
            DestroyIcon(hIcon);
            return Cursors.Arrow;
        }
        info.FIcon = false; // カーソル
        info.XHotspot = Math.Max(1, (int)Math.Round(6 * scale));
        info.YHotspot = Math.Max(1, (int)Math.Round(3 * scale));
        IntPtr hCursor = CreateIconIndirect(ref info);
        DeleteObject(info.HbmMask);
        DeleteObject(info.HbmColor);
        DestroyIcon(hIcon);
        return hCursor != IntPtr.Zero ? new Cursor(hCursor) : Cursors.Arrow;
    }

    // ---- クライアント設定（タブ切替変換・カーソルサイズ） ----

    // 後から追加した項目は旧設定ファイルでは欠落するため nullable にする
    private sealed record ClientSettings(
        bool Enabled, int ModeIndex, int? CursorSize = null,
        bool? Fullscreen = null,
        int? ResolutionIndex = null,
        bool? ResolutionDefault2560Applied = null,
        string? LastKnownHost = null);

    private static string ClientSettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DeskBridge", "client-settings.json");

    private void LoadClientSettings()
    {
        try
        {
            if (!File.Exists(ClientSettingsPath))
            {
                _resolutionDefault2560Applied = true;
                return;
            }
            var settings = JsonSerializer.Deserialize<ClientSettings>(
                File.ReadAllText(ClientSettingsPath));
            if (settings is null)
                return;
            _tabSwitchCheck.Checked = settings.Enabled;
            _tabSwitchModeCombo.SelectedIndex =
                Math.Clamp(settings.ModeIndex, 0, _tabSwitchModeCombo.Items.Count - 1);
            int cursorSize = settings.CursorSize ?? DefaultCursorSize;
            int index = Array.IndexOf(CursorSizes, cursorSize);
            _cursorSizeCombo.SelectedIndex = index >= 0
                ? index
                : Array.IndexOf(CursorSizes, DefaultCursorSize);
            ApplyCursorSize(save: false);
            _lastKnownHost = settings.LastKnownHost;
            _startFullscreen = settings.Fullscreen ?? false;
            // 既定を2560×1600へ変えた移行を一度だけ適用する。
            // 保存値1920×1200は旧既定が自動保存されたものと明示選択を
            // 区別できないため新既定へ寄せ、以後は保存値を尊重する。
            _resolutionDefault2560Applied =
                settings.ResolutionDefault2560Applied ?? false;
            _resolutionCombo.SelectedIndex = _resolutionDefault2560Applied
                ? Math.Clamp(
                    settings.ResolutionIndex ?? 1, 0, Resolutions.Length - 1)
                : 1;
            if (!_resolutionDefault2560Applied)
            {
                _resolutionDefault2560Applied = true;
                SaveClientSettings();
            }
        }
        catch (Exception)
        {
            // 設定ファイルが壊れていても既定値で起動する
        }
    }

    private void SaveClientSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ClientSettingsPath)!);
            File.WriteAllText(ClientSettingsPath, JsonSerializer.Serialize(
                new ClientSettings(
                    _tabSwitchCheck.Checked,
                    _tabSwitchModeCombo.SelectedIndex,
                    SelectedCursorSize,
                    _isFullscreen || _startFullscreen,
                    _resolutionCombo.SelectedIndex,
                    _resolutionDefault2560Applied,
                    _lastKnownHost)));
        }
        catch (Exception ex)
        {
            Log($"クライアント設定の保存に失敗: {ex.Message}");
        }
    }

    private void ApplyTabSwitchSettings(bool save)
    {
        _tabSwitchModeCombo.Enabled = _tabSwitchCheck.Checked;
        if (_capture is not null)
        {
            _capture.TabSwitchMode = !_tabSwitchCheck.Checked
                ? TabSwitchMode.Off
                : _tabSwitchModeCombo.SelectedIndex == 1
                    ? TabSwitchMode.CmdShiftBracket
                    : TabSwitchMode.CtrlTab;
        }
        if (save)
            SaveClientSettings();
    }

    private (int Width, int Height) SelectedResolution =>
        Resolutions[Math.Clamp(
            _resolutionCombo.SelectedIndex, 0, Resolutions.Length - 1)];

    private void ApplyResolution(bool save)
    {
        var (width, height) = SelectedResolution;
        _session?.SetDesiredResolution(width, height);
        if (save)
            SaveClientSettings();
    }

    /// <summary>
    /// コンパクト表示（既定）: 上部設定帯の副次項目とログ欄を畳み、
    /// 映像を広げる。接続操作と全画面・詳細は残す。「詳細」を押すと
    /// 副次項目とログ欄を出す通常表示になる。起動時は常にコンパクト。
    /// </summary>
    private void ApplyCompact()
    {
        bool compact = _compact;
        _detailButton.Text = compact ? "詳細" : "コンパクト";
        foreach (Control control in _compactHiddenControls)
            control.Visible = !compact;
        if (_layout is not null && !_isFullscreen)
        {
            _layout.RowStyles[2] = new RowStyle(
                SizeType.Absolute, compact ? 0f : 120f); // ログ欄
            _layout.RowStyles[3] = new RowStyle(
                SizeType.Absolute, compact ? 22f : 28f); // ステータスバー
        }
        _logBox.Visible = !compact && !_isFullscreen;
    }

    /// <summary>
    /// 全画面表示の切替。映像だけを画面いっぱいに表示し、設定帯・
    /// ログ・ステータスバーを隠す。切替はボタン／F11（非キャプチャ時）／
    /// Ctrl+Alt+Shift+F（キャプチャ中）。状態は設定に保存し次回起動時も復元。
    /// </summary>
    private void ToggleFullscreen()
    {
        if (_layout is null)
            return;
        if (!_isFullscreen)
        {
            _preFullscreenBounds = Bounds;
            _preFullscreenState = WindowState;
            _preFullscreenBorder = FormBorderStyle;
            _isFullscreen = true;
            _startFullscreen = false;
            // 全画面中だけ横の余白（レターボックス）を黒にし、
            // 隙間から明るい背景が覗いて白い枠線にならないようにする
            BackColor = Color.Black;
            _layout.BackColor = Color.Black;
            FormBorderStyle = FormBorderStyle.None;
            WindowState = FormWindowState.Normal;
            Bounds = Screen.FromControl(this).Bounds;
            _layout.RowStyles[0] = new RowStyle(SizeType.Absolute, 0f);
            _layout.RowStyles[2] = new RowStyle(SizeType.Absolute, 0f);
            _layout.RowStyles[3] = new RowStyle(SizeType.Absolute, 0f);
            _logBox.Visible = false;
            _fullscreenButton.Text = "全画面解除";
            Log("全画面表示（Ctrl+Alt+Shift+F または F11 で解除）");
        }
        else
        {
            _isFullscreen = false;
            _startFullscreen = false;
            // 通常表示では既定色に戻し、設定欄の文字を見えるようにする
            BackColor = SystemColors.Control;
            _layout.BackColor = SystemColors.Control;
            FormBorderStyle = _preFullscreenBorder;
            WindowState = _preFullscreenState;
            if (_preFullscreenState == FormWindowState.Normal)
                Bounds = _preFullscreenBounds;
            _layout.RowStyles[0] = new RowStyle(SizeType.AutoSize);
            _fullscreenButton.Text = "全画面";
            ApplyCompact(); // ログ欄・ステータスバーの高さを戻す
        }
        _videoPanel.Focus();
        UpdateCaptureState("全画面切替");
        SaveClientSettings();
    }

    /// <summary>
    /// 接続中かつウィンドウが前面のとき入力を送る。
    /// 以前は映像パネルにフォーカスがある場合のみだったが、接続直後は
    /// フォーカスが接続ボタン等に残り、映像をクリックするまで
    /// CapsLock/Winキー等の修飾キーが windows 側の動作になって
    /// 「起動後しばらく効かない」状態になっていた。テキスト入力中
    /// （接続先コンボボックス等）のみ除外し、それ以外は即キャプチャする。
    /// </summary>
    private void UpdateCaptureState(string reason)
    {
        bool textInputFocused = ActiveControl is ComboBox or TextBoxBase;
        bool active = _connected && _formActive && !textInputFocused
            && !_captureReleaseLatched;
        // 抑止登録（ホットキー）は接続中は一時的な非アクティブ化でも
        // 維持し、送信可否（キャプチャ）だけを切り替える。開始時は
        // 抑止→送信、終了時は送信→抑止の順で空白を作らない
        bool suppression = _connected && !_captureReleaseLatched;
        if (active)
        {
            _capture?.SetSuppressionActive(suppression, reason);
            _capture?.SetCaptureActive(active, reason);
        }
        else
        {
            _capture?.SetCaptureActive(active, reason);
            _capture?.SetSuppressionActive(suppression, reason);
        }
    }

    private async void OnLoad(object? sender, EventArgs e)
    {
        try
        {
            _renderer = new D3D11VideoRenderer(
                _videoPanel.Handle, _videoPanel.ClientSize.Width, _videoPanel.ClientSize.Height);
            _pipeline = new VideoPipeline(_renderer, Log, () => _session?.RequestKeyframe());
            _pipeline.Start();
            _audioPlayer = new AudioPlayer(Log)
            {
                Volume = _volumeBar.Value / 100f,
                Muted = _muteCheck.Checked,
            };
            _videoPanel.MessageReceived = (ref Message message) =>
                _capture?.HandleMessage(ref message);
            _capture = new RawInputCapture(
                _videoPanel,
                getSession: () => _session,
                getSourceSize: () =>
                {
                    VideoStats? stats = _pipeline?.GetStats();
                    return stats is { Width: > 0, Height: > 0 }
                        ? (stats.Width, stats.Height)
                        : (2560, 1600); // 初回フレーム前の既定（VideoPipelineと同じ）
                },
                log: Log,
                onReleaseShortcut: () =>
                {
                    _captureReleaseLatched = true;
                    UpdateCaptureState("解除ショートカット");
                },
                onToggleFullscreen: ToggleFullscreen);
            ApplyTabSwitchSettings(save: false);
            _capture.Register(Handle);
            Log("DeskBridge クライアント起動（M2: 映像+入力。入力経路は接続前に自己診断で確定し、接続直後から入力できます）");
        }
        catch (Exception ex)
        {
            Log($"描画初期化に失敗: {ex.Message}");
            _stateLabel.Text = "描画初期化エラー";
            return;
        }

        string dllPath = Path.Combine(AppContext.BaseDirectory, "datachannel.dll");
        if (!File.Exists(dllPath))
        {
            Log("警告: datachannel.dll が実行ファイルと同じフォルダにありません。" +
                "windows/README.md の手順で windows/native/ に配置して再ビルドしてください");
            _stateLabel.Text = "datachannel.dll 未配置";
        }

        if (_startFullscreen)
            ToggleFullscreen();
        _statsTimer.Start();
        if (_autoConnectTarget is not null)
        {
            // --connect 指定時: 発見を飛ばして指定先へ即接続する
            _hostCombo.Text = _autoConnectTarget;
            Log($"自動接続 (--connect): {_autoConnectTarget}");
            await ConnectAsync();
        }
        else
        {
            await DiscoverAsync();
        }
    }

    private async Task<IReadOnlyList<DiscoveredHost>> DiscoverAsync()
    {
        _discoverButton.Enabled = false;
        try
        {
            Log(_lastKnownHost is null
                ? $"LAN発見中… (UDPブロードキャスト {DiscoveryClient.DiscoveryPort} + mDNS)"
                : $"LAN発見中… (UDPブロードキャスト + mDNS + 前回接続先 {_lastKnownHost} へユニキャスト)");
            IReadOnlyList<DiscoveredHost> hosts =
                await DiscoveryClient.DiscoverAsync(
                    TimeSpan.FromMilliseconds(1500),
                    new[] { _lastKnownHost });
            _hostCombo.Items.Clear();
            foreach (DiscoveredHost host in hosts)
                _hostCombo.Items.Add(host);
            if (hosts.Count > 0)
            {
                _hostCombo.SelectedIndex = 0;
                Log($"発見: {string.Join(", ", hosts)}");
            }
            else
            {
                Log("Macが見つかりません。Mac側エージェント起動後に再発見するか、IPを手動入力してください");
            }
            return hosts;
        }
        catch (Exception ex)
        {
            Log($"発見エラー: {ex.Message}");
            return Array.Empty<DiscoveredHost>();
        }
        finally
        {
            _discoverButton.Enabled = _session is null && !_wantConnection;
        }
    }

    private async Task ConnectAsync()
    {
        if (_session is not null || _pipeline is null) return;
        string host;
        int port;
        if (_hostCombo.SelectedItem is DiscoveredHost discovered
            && _hostCombo.Text == discovered.ToString())
        {
            // 発見応答の signalingPort をそのまま使う
            host = discovered.Host;
            port = discovered.SignalingPort;
        }
        else if (!TryParseHost(_hostCombo.Text, out host, out port))
        {
            Log("接続先を入力してください（発見リストから選ぶか、IPアドレスを手動入力）");
            return;
        }

        _wantConnection = true;
        _desiredHost = host;
        _desiredPort = port;
        await ConnectToAsync(host, port);
    }

    /// <summary>
    /// M3ペアリング: Mac画面に表示された6桁PINを入力させる。
    /// PeerSession（非UIスレッド）から呼ばれるため Invoke でUIへ回す。
    /// キャンセルは null（自動再接続も止まる）。
    /// </summary>
    private Task<string?> PromptPinAsync(string peerName)
    {
        var completion = new TaskCompletionSource<string?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        BeginInvoke(() =>
        {
            try
            {
                using var dialog = new Form
                {
                    Text = "DeskBridge ペアリング",
                    FormBorderStyle = FormBorderStyle.FixedDialog,
                    StartPosition = FormStartPosition.CenterParent,
                    MinimizeBox = false,
                    MaximizeBox = false,
                    ClientSize = new Size(360, 150),
                };
                var label = new Label
                {
                    Text = $"{peerName} の画面に表示された6桁のPINを入力してください。\n"
                        + "初回のみ必要です。",
                    AutoSize = true,
                    Location = new Point(16, 16),
                };
                var input = new TextBox
                {
                    Location = new Point(16, 64),
                    Width = 160,
                    MaxLength = 6,
                    Font = new Font(Font.FontFamily, 16),
                    TextAlign = HorizontalAlignment.Center,
                };
                input.KeyPress += (_, e) =>
                {
                    if (!char.IsDigit(e.KeyChar) && !char.IsControl(e.KeyChar))
                        e.Handled = true;
                };
                var ok = new Button
                {
                    Text = "ペアリング",
                    DialogResult = DialogResult.OK,
                    Location = new Point(190, 100),
                    Width = 90,
                };
                var cancel = new Button
                {
                    Text = "キャンセル",
                    DialogResult = DialogResult.Cancel,
                    Location = new Point(286, 100),
                    Width = 70,
                };
                dialog.Controls.AddRange(new Control[] { label, input, ok, cancel });
                dialog.AcceptButton = ok;
                dialog.CancelButton = cancel;
                DialogResult result = dialog.ShowDialog(this);
                completion.TrySetResult(
                    result == DialogResult.OK && input.Text.Length == 6
                        ? input.Text
                        : null);
            }
            catch (Exception ex)
            {
                Log($"PIN入力ダイアログエラー: {ex.Message}");
                completion.TrySetResult(null);
            }
        });
        return completion.Task;
    }

    /// <summary>シグナリング接続まで進めたら true。失敗時は後片付け済み。</summary>
    private async Task<bool> ConnectToAsync(string host, int port)
    {
        if (_session is not null || _pipeline is null) return false;
        _pendingHost = host;
        SetSessionUiActive(true);
        _pipeline.RequestReset();
        var session = new PeerSession(
            host, port,
            onFrame: _pipeline.OnFrameReceived,
            log: Log,
            onStateChanged: OnSessionStateChanged,
            onAudioPacket: (packet, timestamp) =>
                _audioPlayer?.OnOpusPacket(packet, timestamp),
            pinProvider: PromptPinAsync);
        _session = session;
        _lastReportedStats = null;
        session.OnAdaptiveTarget = (mbps, fps, _) =>
        {
            _adaptiveTargetMbps = mbps;
            _adaptiveTargetFps = fps;
        };
        _clipboardSync ??= new ClipboardSyncService(this, Log, status =>
        {
            if (IsDisposed) return;
            if (InvokeRequired) { BeginInvoke(() => _transferStatus = status); }
            else _transferStatus = status;
        });
        _clipboardSync.Attach(session);
        // 保存済みの画素数選択を接続時にMacへ送る（control開通時送信）
        var (width, height) = SelectedResolution;
        session.SetDesiredResolution(width, height);
        try
        {
            await session.ConnectAsync();
            return true;
        }
        catch (DllNotFoundException)
        {
            // 配置ミスは再試行しても直らないので自動再接続しない
            _wantConnection = false;
            Log("datachannel.dll を読み込めません。windows/README.md の手順で配置してください");
            _stateLabel.Text = "datachannel.dll 未配置";
            await DisconnectAsync("接続失敗");
            return false;
        }
        catch (DeskBridgeSecurityException ex)
        {
            // 認証・ペアリング失敗は自動再接続しても直らない
            _wantConnection = false;
            Log($"認証失敗: {ex.Message}");
            _stateLabel.Text = "認証失敗";
            await DisconnectAsync("認証失敗");
            return false;
        }
        catch (Exception ex)
        {
            Log($"接続失敗: {ex.Message}");
            _stateLabel.Text = "接続失敗";
            await DisconnectAsync("接続失敗");
            return false;
        }
    }

    /// <summary>
    /// 予期せぬ切断後の自動再接続。探索を再開してIP変化にも追従し、
    /// 見つからなければ既知IPへ直接試す。手動切断で止まる。
    /// </summary>
    private void ScheduleReconnect()
    {
        if (!_wantConnection || _desiredHost is null || IsDisposed) return;
        if (_reconnectTask is { IsCompleted: false }) return;
        _reconnectCts?.Dispose();
        _reconnectCts = new CancellationTokenSource();
        CancellationToken token = _reconnectCts.Token;
        _disconnectButton.Enabled = true; // 再接続待ちの取消に使う
        _reconnectTask = Task.Run(async () =>
        {
            int attempt = 0;
            while (_wantConnection && !token.IsCancellationRequested)
            {
                attempt++;
                TimeSpan delay = ReconnectPolicy.DelayForAttempt(attempt);
                BeginInvoke(() =>
                {
                    if (!_wantConnection) return;
                    _stateLabel.Text =
                        $"再接続待機中… ({attempt}回目、{delay.TotalSeconds:0}秒後)";
                    Log($"自動再接続 {attempt}回目を{delay.TotalSeconds:0}秒後に試行");
                });
                try { await Task.Delay(delay, token); }
                catch (OperationCanceledException) { return; }
                if (!_wantConnection || _connected || _session is not null)
                    return;

                // UIスレッドで探索→接続（IPが変わっていれば発見結果を優先）
                var done = new TaskCompletionSource<bool>();
                BeginInvoke(async () =>
                {
                    try
                    {
                        if (!_wantConnection || _session is not null)
                        {
                            done.TrySetResult(false);
                            return;
                        }
                        IReadOnlyList<DiscoveredHost> hosts =
                            await DiscoverAsync();
                        string host = _desiredHost!;
                        int port = _desiredPort;
                        if (hosts.Count > 0)
                        {
                            host = hosts[0].Host;
                            port = hosts[0].SignalingPort;
                            _desiredHost = host;
                            _desiredPort = port;
                        }
                        done.TrySetResult(await ConnectToAsync(host, port));
                    }
                    catch (Exception ex)
                    {
                        Log($"自動再接続エラー: {ex.Message}");
                        done.TrySetResult(false);
                    }
                });
                bool signalingOk = await done.Task;
                if (signalingOk)
                {
                    // WebRTC確立を少し待ち、失敗すれば状態変化側で再予約される
                    try { await Task.Delay(TimeSpan.FromSeconds(5), token); }
                    catch (OperationCanceledException) { return; }
                    if (_connected || _session is not null) return;
                }
            }
        }, token);
    }

    private void OnSessionStateChanged(SessionState state, string message)
    {
        if (IsDisposed) return;
        BeginInvoke(() =>
        {
            _stateLabel.Text = message;
            _connected = state == SessionState.Connected;
            if (_connected)
            {
                // 次回探索のユニキャスト併送先として接続先IPを保存する
                if (_pendingHost is not null
                    && DiscoveryTargets.NormalizeKnownHosts(
                        new[] { _pendingHost }).Count > 0
                    && _lastKnownHost != _pendingHost)
                {
                    _lastKnownHost = _pendingHost;
                    SaveClientSettings();
                }
                _capture?.NotifyConnected();
                // 接続直後から入力を使えるよう映像パネルへフォーカスを移す
                // （接続ボタンにフォーカスが残ると修飾キーが windows 側で
                // 動作してしまうため）
                _captureReleaseLatched = false;
                _videoPanel.Focus();
            }
            UpdateCaptureState(state == SessionState.Connected ? "接続" : "切断");
            if ((state is SessionState.Disconnected or SessionState.Failed) && _session is not null)
                _ = DisconnectAsync(message);
        });
    }

    private async Task DisconnectAsync(string reason, bool manual = false)
    {
        if (manual)
        {
            // 手動切断では自動再接続しない
            _wantConnection = false;
            _reconnectCts?.Cancel();
        }
        if (_cleaningUp) return;
        _cleaningUp = true;
        try
        {
            // セッションを閉じる前に release-all を送る（押しっぱなし防止）
            _capture?.SetCaptureActive(false, "切断");
            _capture?.SetSuppressionActive(false, "切断");
            PeerSession? session = _session;
            _session = null;
            _clipboardSync?.Detach();
            _connected = false;
            if (session is not null)
            {
                await session.DisposeAsync();
                Log(reason);
            }
            _pipeline?.RequestReset();
            _stateLabel.Text = reason;
            SetSessionUiActive(false);
        }
        finally
        {
            _cleaningUp = false;
        }
        // 予期せぬ切断なら自動再接続を予約する（手動切断時は希望が消えている）
        if (_wantConnection)
            ScheduleReconnect();
    }

    private void SetSessionUiActive(bool active)
    {
        _connectButton.Enabled = !active;
        _discoverButton.Enabled = !active;
        _hostCombo.Enabled = !active;
        _disconnectButton.Enabled = active;
    }

    /// <summary>
    /// 接続先文字列を解釈する。対応形式:
    /// "名前 (192.168.1.10)"（発見リスト）/ "192.168.1.10" / "192.168.1.10:47100" / ホスト名。
    /// </summary>
    private static bool TryParseHost(string text, out string host, out int port)
    {
        host = "";
        port = SignalingChannel.DefaultPort;
        text = text.Trim();
        if (text.Length == 0) return false;

        int open = text.LastIndexOf('(');
        if (open >= 0 && text.EndsWith(')'))
            text = text[(open + 1)..^1].Trim();

        int colon = text.LastIndexOf(':');
        if (colon > 0 && int.TryParse(text[(colon + 1)..], out int parsedPort)
            && text.IndexOf(':') == colon) // IPv6リテラルは対象外
        {
            host = text[..colon].Trim();
            port = parsedPort;
        }
        else
        {
            host = text;
        }
        return host.Length > 0;
    }

    private void UpdateStats()
    {
        if (_pipeline is null) return;
        VideoStats stats = _pipeline.GetStats();
        DateTimeOffset now = DateTimeOffset.UtcNow;

        if (_previousStats is not null)
        {
            double seconds = (now - _previousStatsAt).TotalSeconds;
            if (seconds > 0)
            {
                double presentedFps = (stats.PresentedFrames - _previousStats.PresentedFrames) / seconds;
                double receivedFps = (stats.ReceivedFrames - _previousStats.ReceivedFrames) / seconds;
                double mbps = (stats.ReceivedBytes - _previousStats.ReceivedBytes) * 8 / seconds / 1_000_000;
                long droppedDelta = stats.DroppedFrames - _previousStats.DroppedFrames;
                string resolution = stats.Width > 0 ? $"{stats.Width}x{stats.Height}" : "-";
                string stall = "";
                if (_connected && stats.LastFrameAt is { } lastFrame
                    && now - lastFrame > TimeSpan.FromSeconds(2))
                {
                    stall = " / 映像停止中（IDR要求）";
                    _session?.RequestKeyframe();
                }
                string inputState =
                    _capture?.CaptureActive == true ? "入力キャプチャ中" :
                    _session?.IsInputReady == true ? "入力待機（映像クリックで開始）" :
                    _connected ? "入力チャネル待ち" : "入力未接続";
                string audioStats = "";
                if (_audioPlayer is not null)
                {
                    var a = _audioPlayer.Stats;
                    if (a.Packets > 0)
                        audioStats = $" / 音声 {a.Packets}pkt buf{a.BufferedMs}ms drop{a.Dropped} under{a.Underruns} plc{a.PlcFrames}";
                }
                string adaptive = _adaptiveTargetMbps > 0
                    ? $" / 適応目標 {_adaptiveTargetMbps:F1}Mbps/{_adaptiveTargetFps}fps"
                      + $" jitter {stats.JitterMilliseconds:F0}ms"
                    : "";
                _statsLabel.Text =
                    $"表示 {presentedFps:F1} fps / 受信 {receivedFps:F1} fps / {mbps:F1} Mbps / " +
                    $"drop {stats.DroppedFrames} (+{droppedDelta}){adaptive} / " +
                    $"decode {stats.DecodeMillisecondsEma:F2} ms / {resolution} / {inputState}{audioStats}{stall}" +
                    (_transferStatus.Length > 0 ? $" / {_transferStatus}" : "");
            }
        }
        _previousStats = stats;
        _previousStatsAt = now;
    }

    /// <summary>
    /// 受信統計の差分をnmacへ送る（適応ビットレート制御の入力、M4）。
    /// 未接続時は基準だけ更新して送らない。
    /// </summary>
    private void SendReceiverStats()
    {
        if (_pipeline is null) return;
        VideoStats stats = _pipeline.GetStats();
        VideoStats? previous = _lastReportedStats;
        _lastReportedStats = stats;
        if (previous is null || !_connected || _session is null) return;
        // 適応制御は画質優先（quality）固定。AdaptiveMode既定値を使う
        _session.SendReceiverStats(new Core.ReceiverStatsReport(
            ReceivedFrames: Math.Max(0, stats.ReceivedFrames - previous.ReceivedFrames),
            DroppedFrames: Math.Max(0, stats.DroppedFrames - previous.DroppedFrames),
            StaleFrames: Math.Max(0, stats.DropStale - previous.DropStale),
            IdrWaitEntries: Math.Max(0, stats.IdrWaitEntries - previous.IdrWaitEntries),
            JitterMilliseconds: stats.JitterMilliseconds));
    }

    private void Log(string message)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => Log(message));
            return;
        }
        _logBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        // ログが無限に伸びないよう古い行を落とす
        if (++_logLineCount > 600)
        {
            _logLineCount = 400;
            _logBox.Lines = _logBox.Lines.Skip(200).ToArray();
            _logBox.SelectionStart = _logBox.TextLength;
            _logBox.ScrollToCaret();
        }
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        _wantConnection = false;
        _reconnectCts?.Cancel();
        _statsTimer.Stop();
        _capture?.Dispose(); // release-all を送ってからセッションを閉じる
        PeerSession? session = _session;
        _session = null;
        if (session is not null)
        {
            try { session.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3)); }
            catch { /* 終了時は無視 */ }
        }
        _pipeline?.Dispose();
        _audioPlayer?.Dispose();
        _renderer?.Dispose();
    }
}

/// <summary>
/// フォーカスを受けられる映像パネル（通常の Panel は Selectable でない）。
/// WM_XBUTTONDOWN/UP・WM_MOUSEHWHEEL はカーソル下/フォーカスのある
/// 子パネルへ届き、親フォームの WndProc には来ない。そのため代替経路の
/// メッセージをここから入力キャプチャへ転送する。
/// </summary>
internal sealed class SelectablePanel : Panel
{
    public delegate void MessageHandler(ref Message message);

    public MessageHandler? MessageReceived { get; set; }

    public SelectablePanel()
    {
        SetStyle(ControlStyles.Selectable, true);
        TabStop = true;
    }

    protected override void WndProc(ref Message m)
    {
        MessageReceived?.Invoke(ref m);
        base.WndProc(ref m);
    }
}
