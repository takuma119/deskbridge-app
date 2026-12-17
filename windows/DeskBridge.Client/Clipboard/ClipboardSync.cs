using System.Collections.Specialized;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using DeskBridge.Client.Net;
using DeskBridge.Core;

namespace DeskBridge.Client.ClipboardFeature;

/// <summary>
/// クリップボード同期（段階A、DESIGN §17.2）。
/// windowsでコピー → clipboard/file チャネルでMacへ送り、Cmd+Vで貼れる。
/// Macから受けた内容はwindowsクリップボードへ反映する（Ctrl+V）。
/// ファイルはステージングへ保存してからファイル一覧を載せる。
/// 自分が反映した内容を再送しないよう、シーケンス番号と内容署名で抑止する。
/// Clipboard API はUIスレッド（STA）からのみ呼ぶこと。受信はUIへ marshal する。
/// </summary>
internal sealed class ClipboardSyncService : IDisposable
{
    private readonly Action<string> _log;
    private readonly Action<string> _progress;
    private readonly Control _ui;
    private PeerSession? _session;
    private CancellationTokenSource? _cts;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private uint _nextTransferId = 1;
    private uint _lastSequence;
    private bool _sequenceInitialized;
    private bool _applyingRemote;
    private string? _lastSignature;
    private Receiver? _receiver;
    private readonly Dictionary<uint, (ushort X, ushort Y)> _pendingDrops = new();

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    public ClipboardSyncService(Control ui, Action<string> log, Action<string> progress)
    {
        _ui = ui;
        _log = log;
        _progress = progress;
    }

    public void Attach(PeerSession session)
    {
        Detach();
        _session = session;
        _cts = new CancellationTokenSource();
        _sequenceInitialized = false;
        session.OnClipboardMessage = data =>
        {
            if (!_ui.IsDisposed)
                _ui.BeginInvoke(() => OnRemoteMessage(data));
        };
        session.OnClipboardChannelOpen = () =>
        {
            // 開通時点のクリップボードを初期同期する
            if (!_ui.IsDisposed)
                _ui.BeginInvoke(() => Poll(force: true));
        };
    }

    public void Detach()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        if (_session is not null)
        {
            _session.OnClipboardMessage = null;
            _session.OnClipboardChannelOpen = null;
        }
        _session = null;
        _receiver?.Dispose();
        _receiver = null;
        _progress("");
    }

    public void Dispose() => Detach();

    /// <summary>UIタイマーから定期的に呼ぶ（700ms目安）。</summary>
    public void Poll(bool force = false)
    {
        PeerSession? session = _session;
        if (session is null || !session.IsClipboardReady || _applyingRemote)
            return;
        uint sequence = GetClipboardSequenceNumber();
        if (!force && _sequenceInitialized && sequence == _lastSequence)
            return;
        Snapshot? snapshot;
        try
        {
            snapshot = TakeSnapshot();
        }
        catch (Exception ex)
        {
            // 他アプリがクリップボードを掴んでいる等。次回ポーリングで再試行
            _log($"クリップボード読み取り失敗（再試行します）: {ex.Message}");
            return;
        }
        _lastSequence = sequence;
        _sequenceInitialized = true;
        if (snapshot is null || snapshot.Signature == _lastSignature)
            return;
        _lastSignature = snapshot.Signature;
        CancellationToken ct = _cts?.Token ?? CancellationToken.None;
        _ = Task.Run(() => SendSnapshotAsync(session, snapshot, ct), ct);
    }

    private sealed record Snapshot(
        ClipboardKind Kind, byte[]? Payload, List<string>? Files, string Signature,
        (ushort X, ushort Y)? DropTarget = null);

    /// <summary>
    /// ドラッグ&ドロップ転送（段階B）: wmac画面へドロップされたファイルを
    /// ドロップ位置（正規化座標）付きでMacへ送る。フォルダは中身の
    /// ファイルへ展開する（階層は平坦化）。
    /// </summary>
    public void SendDroppedFiles(IEnumerable<string> paths, ushort x, ushort y)
    {
        PeerSession? session = _session;
        if (session is null || !session.IsClipboardReady)
        {
            _log("ドロップ転送: 未接続のため送れません");
            return;
        }
        var files = new List<string>();
        foreach (string path in paths)
        {
            if (File.Exists(path))
                files.Add(path);
            else if (Directory.Exists(path))
                files.AddRange(Directory.EnumerateFiles(
                    path, "*", SearchOption.AllDirectories));
        }
        if (files.Count == 0)
        {
            _log("ドロップ転送: 送れるファイルがありません");
            return;
        }
        if (files.Count > ClipboardMessages.MaxFileCount)
        {
            _log($"ドロップ転送: ファイル数が上限{ClipboardMessages.MaxFileCount}を超えるため送りません");
            return;
        }
        long total = files.Sum(f => new FileInfo(f).Length);
        if (total > ClipboardMessages.MaxTotalFileBytes
            || files.Any(f => new FileInfo(f).Length > ClipboardMessages.MaxFileBytes))
        {
            _log("ドロップ転送: ファイルサイズが上限を超えるため送りません");
            return;
        }
        var snapshot = new Snapshot(
            ClipboardKind.Files, null, files,
            "drop:" + Guid.NewGuid().ToString("N"), (x, y));
        CancellationToken ct = _cts?.Token ?? CancellationToken.None;
        _log($"ドロップ転送開始: {files.Count}ファイル {total}バイト");
        _ = Task.Run(() => SendSnapshotAsync(session, snapshot, ct), ct);
    }

    private Snapshot? TakeSnapshot()
    {
        if (Clipboard.ContainsFileDropList())
        {
            StringCollection list = Clipboard.GetFileDropList();
            var files = list.Cast<string>()
                .Where(File.Exists).ToList();
            int skipped = list.Count - files.Count;
            if (skipped > 0)
                _log($"クリップボード: フォルダ等{skipped}件は転送対象外（ファイルのみ）");
            if (files.Count == 0)
                return null;
            if (files.Count > ClipboardMessages.MaxFileCount)
            {
                _log($"クリップボード: ファイル数が上限{ClipboardMessages.MaxFileCount}を超えるため送りません");
                return null;
            }
            long total = files.Sum(f => new FileInfo(f).Length);
            if (total > ClipboardMessages.MaxTotalFileBytes
                || files.Any(f => new FileInfo(f).Length > ClipboardMessages.MaxFileBytes))
            {
                _log("クリップボード: ファイルサイズが上限を超えるため送りません");
                return null;
            }
            string signature = "files:" + string.Join("|", files.Select(f =>
            {
                var info = new FileInfo(f);
                return $"{f}:{info.Length}:{info.LastWriteTimeUtc.Ticks}";
            }));
            return new Snapshot(ClipboardKind.Files, null, files, signature);
        }
        if (Clipboard.ContainsImage())
        {
            using Image? image = Clipboard.GetImage();
            if (image is null)
                return null;
            using var stream = new MemoryStream();
            image.Save(stream, ImageFormat.Png);
            byte[] png = stream.ToArray();
            if (png.Length > ClipboardMessages.MaxImageBytes)
            {
                _log("クリップボード: 画像が上限を超えるため送りません");
                return null;
            }
            return new Snapshot(ClipboardKind.ImagePng, png, null,
                "image:" + Convert.ToHexString(SHA256.HashData(png)));
        }
        if (Clipboard.ContainsText())
        {
            string text = Clipboard.GetText();
            if (text.Length == 0)
                return null;
            byte[] payload = Encoding.UTF8.GetBytes(text);
            if (payload.Length > ClipboardMessages.MaxTextBytes)
            {
                _log("クリップボード: テキストが上限を超えるため送りません");
                return null;
            }
            return new Snapshot(ClipboardKind.Text, payload, null,
                "text:" + Convert.ToHexString(SHA256.HashData(payload)));
        }
        return null;
    }

    private async Task SendSnapshotAsync(
        PeerSession session, Snapshot snapshot, CancellationToken ct)
    {
        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        uint id = _nextTransferId++;
        bool fileChannel = snapshot.Kind == ClipboardKind.Files;
        try
        {
            long total = snapshot.Kind == ClipboardKind.Files
                ? snapshot.Files!.Sum(f => new FileInfo(f).Length)
                : snapshot.Payload!.Length;
            int count = snapshot.Files?.Count ?? 0;
            if (snapshot.DropTarget is { } drop
                && !await session.SendClipboardAsync(
                    ClipboardMessages.SerializeDropTarget(id, drop.X, drop.Y),
                    fileChannel, ct).ConfigureAwait(false))
                return;
            if (!await session.SendClipboardAsync(
                    ClipboardMessages.SerializeBegin(id, snapshot.Kind, count, total),
                    fileChannel, ct).ConfigureAwait(false))
                return;
            long sent = 0;
            int lastPercent = -1;
            void Report()
            {
                int percent = total == 0 ? 100 : (int)(sent * 100 / total);
                if (percent != lastPercent && (percent % 10 == 0 || percent == 100))
                {
                    lastPercent = percent;
                    _progress($"クリップボード送信中 {percent}%");
                }
            }

            if (snapshot.Kind == ClipboardKind.Files)
            {
                for (int i = 0; i < snapshot.Files!.Count; i++)
                {
                    string path = snapshot.Files[i];
                    var info = new FileInfo(path);
                    await session.SendClipboardAsync(
                        ClipboardMessages.SerializeFileBegin(
                            id, i, info.Length, Path.GetFileName(path)),
                        fileChannel, ct).ConfigureAwait(false);
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    uint seq = 0;
                    await using var stream = File.OpenRead(path);
                    var buffer = new byte[ClipboardMessages.MaxChunkBytes];
                    int read;
                    while ((read = await stream.ReadAsync(buffer, ct)
                               .ConfigureAwait(false)) > 0)
                    {
                        hash.AppendData(buffer, 0, read);
                        if (!await session.SendClipboardAsync(
                                ClipboardMessages.SerializeChunk(
                                    id, seq++, buffer.AsSpan(0, read)),
                                fileChannel, ct).ConfigureAwait(false))
                            return;
                        sent += read;
                        Report();
                    }
                    await session.SendClipboardAsync(
                        ClipboardMessages.SerializeFileEnd(id, i, hash.GetHashAndReset()),
                        fileChannel, ct).ConfigureAwait(false);
                }
                await session.SendClipboardAsync(
                    ClipboardMessages.SerializeEnd(id, new byte[32]),
                    fileChannel, ct).ConfigureAwait(false);
            }
            else
            {
                byte[] payload = snapshot.Payload!;
                uint seq = 0;
                for (int offset = 0; offset < payload.Length;
                     offset += ClipboardMessages.MaxChunkBytes)
                {
                    int length = Math.Min(
                        ClipboardMessages.MaxChunkBytes, payload.Length - offset);
                    if (!await session.SendClipboardAsync(
                            ClipboardMessages.SerializeChunk(
                                id, seq++, payload.AsSpan(offset, length)),
                            fileChannel, ct).ConfigureAwait(false))
                        return;
                    sent += length;
                    Report();
                }
                await session.SendClipboardAsync(
                    ClipboardMessages.SerializeEnd(id, SHA256.HashData(payload)),
                    fileChannel, ct).ConfigureAwait(false);
            }
            _log($"クリップボード送信完了: {snapshot.Kind} {total}バイト");
            _progress("");
        }
        catch (OperationCanceledException)
        {
            // 切断時
        }
        catch (Exception ex)
        {
            _log($"クリップボード送信失敗: {ex.Message}");
            _progress("");
            try
            {
                await session.SendClipboardAsync(
                    ClipboardMessages.SerializeAbort(id), fileChannel)
                    .ConfigureAwait(false);
            }
            catch { /* 切断中は無視 */ }
        }
        finally
        {
            _sendGate.Release();
        }
    }

    // ---- 受信 ----

    private sealed class Receiver : IDisposable
    {
        public required uint Id;
        public required ClipboardKind Kind;
        public required int FileCount;
        public required long TotalSize;
        public long Received;
        public MemoryStream? Buffer;
        public string? StagingDir;
        public List<string> StagedFiles = new();
        public FileStream? CurrentFile;
        public string? CurrentPath;
        public long CurrentSize;
        public long CurrentReceived;
        public IncrementalHash? CurrentHash;
        public int NextIndex;
        public uint NextSeq;
        public int LastPercent = -1;

        public void Dispose()
        {
            Buffer?.Dispose();
            CurrentFile?.Dispose();
            CurrentHash?.Dispose();
        }
    }

    private void OnRemoteMessage(byte[] data)
    {
        if (!ClipboardMessages.TryParse(data, out ClipboardMessage? message)
            || message is null)
            return;
        try
        {
            switch (message)
            {
                case ClipboardBeginMessage begin:
                    StartReceive(begin);
                    break;
                case ClipboardFileBeginMessage fileBegin:
                    StartFile(fileBegin);
                    break;
                case ClipboardChunkMessage chunk:
                    ReceiveChunk(chunk);
                    break;
                case ClipboardFileEndMessage fileEnd:
                    FinishFile(fileEnd);
                    break;
                case ClipboardEndMessage end:
                    FinishReceive(end);
                    break;
                case ClipboardAbortMessage:
                    _log("クリップボード受信が相手側で中止されました");
                    _receiver?.Dispose();
                    _receiver = null;
                    _progress("");
                    break;
                case ClipboardProgressMessage:
                    break; // 送信進捗はローカル表示で足りる
                case ClipboardDropTargetMessage drop:
                    _pendingDrops[drop.TransferId] = (drop.X, drop.Y);
                    break;
            }
        }
        catch (Exception ex)
        {
            _log($"クリップボード受信失敗: {ex.Message}");
            _receiver?.Dispose();
            _receiver = null;
            _progress("");
        }
    }

    private void StartReceive(ClipboardBeginMessage begin)
    {
        _receiver?.Dispose();
        _receiver = null;
        if (begin.TotalSize < 0
            || begin.TotalSize > ClipboardMessages.LimitFor(begin.Kind)
            || begin.FileCount < 0
            || begin.FileCount > ClipboardMessages.MaxFileCount
            || (begin.Kind == ClipboardKind.Files && begin.FileCount == 0))
        {
            _log("クリップボード受信を拒否（サイズ/件数が上限超過）");
            return;
        }
        _receiver = new Receiver
        {
            Id = begin.TransferId,
            Kind = begin.Kind,
            FileCount = begin.FileCount,
            TotalSize = begin.TotalSize,
            Buffer = begin.Kind == ClipboardKind.Files ? null : new MemoryStream(),
        };
        if (begin.Kind == ClipboardKind.Files)
        {
            _receiver.StagingDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DeskBridge", "Staging");
            Directory.CreateDirectory(_receiver.StagingDir);
        }
        _progress("クリップボード受信中 0%");
    }

    private Receiver Require(uint id)
    {
        if (_receiver is null || _receiver.Id != id)
            throw new InvalidOperationException("転送開始なしにデータが届きました");
        return _receiver;
    }

    private void StartFile(ClipboardFileBeginMessage fileBegin)
    {
        Receiver r = Require(fileBegin.TransferId);
        if (r.Kind != ClipboardKind.Files || fileBegin.Index != r.NextIndex
            || fileBegin.Size < 0 || fileBegin.Size > ClipboardMessages.MaxFileBytes
            || r.CurrentFile is not null)
            throw new InvalidOperationException("ファイル開始メッセージが不正です");
        string name = ClipboardMessages.SanitizeFileName(fileBegin.Name);
        r.CurrentPath = ClipboardMessages.UniqueFileName(r.StagingDir!, name);
        r.CurrentFile = File.Create(r.CurrentPath);
        r.CurrentSize = fileBegin.Size;
        r.CurrentReceived = 0;
        r.CurrentHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        r.NextSeq = 0;
    }

    private void ReceiveChunk(ClipboardChunkMessage chunk)
    {
        Receiver r = Require(chunk.TransferId);
        if (chunk.Seq != r.NextSeq++)
            throw new InvalidOperationException("チャンク順序が不正です");
        if (r.Kind == ClipboardKind.Files)
        {
            if (r.CurrentFile is null
                || r.CurrentReceived + chunk.Data.Length > r.CurrentSize)
                throw new InvalidOperationException("ファイルデータが宣言サイズを超えています");
            r.CurrentFile.Write(chunk.Data);
            r.CurrentHash!.AppendData(chunk.Data);
            r.CurrentReceived += chunk.Data.Length;
        }
        else
        {
            if (r.Received + chunk.Data.Length > r.TotalSize)
                throw new InvalidOperationException("データが宣言サイズを超えています");
            r.Buffer!.Write(chunk.Data);
        }
        r.Received += chunk.Data.Length;
        int percent = r.TotalSize == 0 ? 100 : (int)(r.Received * 100 / r.TotalSize);
        if (percent != r.LastPercent && (percent % 10 == 0 || percent == 100))
        {
            r.LastPercent = percent;
            _progress($"クリップボード受信中 {percent}%");
            // 受信進捗を相手へ返す（1割ごと）
            PeerSession? session = _session;
            if (session is not null)
            {
                _ = session.SendClipboardAsync(
                    ClipboardMessages.SerializeProgress(r.Id, r.Received),
                    r.Kind == ClipboardKind.Files);
            }
        }
    }

    private void FinishFile(ClipboardFileEndMessage fileEnd)
    {
        Receiver r = Require(fileEnd.TransferId);
        if (r.CurrentFile is null || fileEnd.Index != r.NextIndex
            || r.CurrentReceived != r.CurrentSize)
            throw new InvalidOperationException("ファイル終了メッセージが不正です");
        byte[] hash = r.CurrentHash!.GetHashAndReset();
        r.CurrentFile.Dispose();
        r.CurrentFile = null;
        r.CurrentHash.Dispose();
        r.CurrentHash = null;
        if (!hash.AsSpan().SequenceEqual(fileEnd.Sha256))
        {
            File.Delete(r.CurrentPath!);
            throw new InvalidOperationException("ファイルのハッシュが一致しません");
        }
        r.StagedFiles.Add(r.CurrentPath!);
        r.CurrentPath = null;
        r.NextIndex++;
    }

    private void FinishReceive(ClipboardEndMessage end)
    {
        Receiver r = Require(end.TransferId);
        _receiver = null;
        using (r)
        {
            if (r.Received != r.TotalSize)
                throw new InvalidOperationException("受信サイズが宣言と一致しません");
            _applyingRemote = true;
            try
            {
                switch (r.Kind)
                {
                    case ClipboardKind.Text:
                    {
                        byte[] payload = r.Buffer!.ToArray();
                        if (!SHA256.HashData(payload).AsSpan().SequenceEqual(end.Sha256))
                            throw new InvalidOperationException("テキストのハッシュが一致しません");
                        string text = Encoding.UTF8.GetString(payload);
                        Clipboard.SetText(text);
                        _lastSignature = "text:"
                            + Convert.ToHexString(SHA256.HashData(payload));
                        break;
                    }
                    case ClipboardKind.ImagePng:
                    {
                        byte[] payload = r.Buffer!.ToArray();
                        if (!SHA256.HashData(payload).AsSpan().SequenceEqual(end.Sha256))
                            throw new InvalidOperationException("画像のハッシュが一致しません");
                        using var stream = new MemoryStream(payload);
                        using Image image = Image.FromStream(stream);
                        Clipboard.SetImage(image);
                        _lastSignature = "image:"
                            + Convert.ToHexString(SHA256.HashData(payload));
                        break;
                    }
                    case ClipboardKind.Files:
                    {
                        if (r.StagedFiles.Count != r.FileCount)
                            throw new InvalidOperationException("ファイル数が宣言と一致しません");
                        // 固定ステージングからダウンロードへ移す
                        string downloads = Path.Combine(
                            Environment.GetFolderPath(
                                Environment.SpecialFolder.UserProfile),
                            "Downloads");
                        Directory.CreateDirectory(downloads);
                        var moved = r.StagedFiles.Select(f =>
                        {
                            string dest = ClipboardMessages.UniqueFileName(
                                downloads, Path.GetFileName(f));
                            try { File.Move(f, dest); return dest; }
                            catch { return f; }
                        }).ToArray();
                        var list = new StringCollection();
                        list.AddRange(moved);
                        Clipboard.SetFileDropList(list);
                        _lastSignature = null; // パスが変わるため署名では抑止しない
                        // 自分が載せた分はシーケンス更新で抑止する
                        break;
                    }
                }
            }
            finally
            {
                _applyingRemote = false;
                _lastSequence = GetClipboardSequenceNumber();
                _sequenceInitialized = true;
            }
        }
        _log($"クリップボード受信完了: {r.Kind} {r.TotalSize}バイト（Ctrl+Vで貼れます）");
        if (_pendingDrops.Remove(end.TransferId)
            && r.Kind == ClipboardKind.Files && r.StagedFiles.Count > 0)
        {
            // ドロップ転送の逆方向受信: Explorerで表示する
            try
            {
                System.Diagnostics.Process.Start("explorer.exe",
                    $"/select,\"{r.StagedFiles[0]}\"");
            }
            catch (Exception ex)
            {
                _log($"Explorer表示に失敗: {ex.Message}");
            }
        }
        _progress("");
    }
}
