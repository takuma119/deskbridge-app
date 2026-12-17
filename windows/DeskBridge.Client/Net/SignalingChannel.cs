using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace DeskBridge.Client.Net;

/// <summary>シグナリングメッセージ1通。形式は windows/README.md「シグナリング仕様」参照。</summary>
internal sealed record SignalingMessage(
    string Type,
    string? Sdp = null,
    string? Candidate = null,
    string? Mid = null,
    string? Role = null,
    string? Name = null,
    string? Message = null,
    // M3 認証（protocol/SPEC.md「シグナリング認証」）
    string? DeviceId = null,
    string? PublicKey = null,
    string? Nonce = null,
    string? Signature = null,
    string? PinProof = null);

/// <summary>
/// TCPシグナリングチャネル。フレーミングは 4バイト big-endian 長さ + UTF-8 JSON。
/// 送信はスレッドセーフ。受信は呼び出し側が1スレッドで回すこと。
/// </summary>
internal sealed class SignalingChannel : IDisposable
{
    public const int DefaultPort = 47100;
    private const int MaxMessageBytes = 1024 * 1024;

    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private bool _disposed;

    private SignalingChannel(TcpClient client)
    {
        _client = client;
        _stream = client.GetStream();
        _client.NoDelay = true;
    }

    public static async Task<SignalingChannel> ConnectAsync(
        string host, int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var client = new TcpClient();
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);
            await client.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
            return new SignalingChannel(client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public async Task SendAsync(SignalingMessage message, CancellationToken cancellationToken = default)
    {
        var fields = new Dictionary<string, object?>
        {
            ["type"] = message.Type,
            ["app"] = "deskbridge",
            ["version"] = 1,
        };
        if (message.Sdp is not null) fields["sdp"] = message.Sdp;
        if (message.Candidate is not null) fields["candidate"] = message.Candidate;
        if (message.Mid is not null) fields["mid"] = message.Mid;
        if (message.Role is not null) fields["role"] = message.Role;
        if (message.Name is not null) fields["name"] = message.Name;
        if (message.Message is not null) fields["message"] = message.Message;
        if (message.DeviceId is not null) fields["deviceId"] = message.DeviceId;
        if (message.PublicKey is not null) fields["publicKey"] = message.PublicKey;
        if (message.Nonce is not null) fields["nonce"] = message.Nonce;
        if (message.Signature is not null) fields["signature"] = message.Signature;
        if (message.PinProof is not null) fields["pinProof"] = message.PinProof;

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(fields);
        byte[] header = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)payload.Length);

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
            await _stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>次のメッセージを読む。相手が閉じたら null。未知フィールドは無視する。</summary>
    public async Task<SignalingMessage?> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        byte[] header = new byte[4];
        if (!await ReadExactAsync(header, cancellationToken).ConfigureAwait(false))
            return null;

        uint length = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (length == 0 || length > MaxMessageBytes)
            throw new InvalidDataException($"シグナリングメッセージ長が不正です: {length}");

        byte[] payload = new byte[length];
        if (!await ReadExactAsync(payload, cancellationToken).ConfigureAwait(false))
            return null;

        using JsonDocument doc = JsonDocument.Parse(payload);
        JsonElement root = doc.RootElement;
        string type = GetString(root, "type") ?? "";
        return new SignalingMessage(
            Type: type,
            Sdp: GetString(root, "sdp"),
            Candidate: GetString(root, "candidate"),
            Mid: GetString(root, "mid"),
            Role: GetString(root, "role"),
            Name: GetString(root, "name"),
            Message: GetString(root, "message"),
            DeviceId: GetString(root, "deviceId"),
            PublicKey: GetString(root, "publicKey"),
            Nonce: GetString(root, "nonce"),
            Signature: GetString(root, "signature"),
            PinProof: GetString(root, "pinProof"));
    }

    private static string? GetString(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(name, out JsonElement value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private async Task<bool> ReadExactAsync(byte[] buffer, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await _stream
                .ReadAsync(buffer.AsMemory(offset), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0) return false;
            offset += read;
        }
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _stream.Dispose(); } catch { /* 終了処理では握りつぶす */ }
        try { _client.Dispose(); } catch { /* 同上 */ }
        _sendLock.Dispose();
    }
}
