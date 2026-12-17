using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using DeskBridge.Core;

namespace DeskBridge.Client.Net;

/// <summary>発見できたMacホスト1台。</summary>
internal sealed record DiscoveredHost(string Name, string Host, int SignalingPort)
{
    public override string ToString() => $"{Name} ({Host})";
}

/// <summary>
/// LAN発見: UDP 47101 ブロードキャスト＋前回接続先へのユニキャスト併送と、
/// Bonjour/mDNS（_deskbridge._tcp）探索を並行して行い、IPで重複排除する。
/// ブロードキャストと mDNS マルチキャストは AP のフィルタ条件が違うため、
/// どちらか一方しか通らない環境でも一覧に出るようにする。
/// UDP 形式は windows/README.md「シグナリング仕様」参照。1データグラム = JSON 1個（長さ前置なし）。
/// </summary>
internal static class DiscoveryClient
{
    public const int DiscoveryPort = 47101;

    public static async Task<IReadOnlyList<DiscoveredHost>> DiscoverAsync(
        TimeSpan timeout,
        IEnumerable<string?>? knownHosts = null,
        CancellationToken cancellationToken = default)
    {
        Task<IReadOnlyList<DiscoveredHost>> udpTask =
            DiscoverViaUdpAsync(timeout, knownHosts, cancellationToken);
        Task<IReadOnlyList<DiscoveredHost>> mdnsTask =
            MdnsDiscoveryClient.DiscoverAsync(timeout, cancellationToken);
        IReadOnlyList<DiscoveredHost>[] results =
            await Task.WhenAll(udpTask, mdnsTask).ConfigureAwait(false);
        var found = new Dictionary<string, DiscoveredHost>();
        foreach (DiscoveredHost host in results.SelectMany(r => r))
            found.TryAdd(host.Host, host);
        return found.Values.ToList();
    }

    private static async Task<IReadOnlyList<DiscoveredHost>> DiscoverViaUdpAsync(
        TimeSpan timeout,
        IEnumerable<string?>? knownHosts,
        CancellationToken cancellationToken)
    {
        using var udp = new UdpClient();
        udp.EnableBroadcast = true;
        // 応答を受けるため任意ポートで待受（送信元ポートへユニキャストで返ってくる）
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
        // ブロードキャスト先のどこかから ICMP port unreachable が返ると、
        // Windows の UDP 受信が WSAECONNRESET で落ちる (M1統合テストで実測)。
        // SIO_UDP_CONNRESET を切って無視させる。
        try
        {
            const int SioUdpConnReset = -1744830452;
            udp.Client.IOControl(SioUdpConnReset, new byte[] { 0, 0, 0, 0 }, null);
        }
        catch (SocketException)
        {
            // 使えない環境では受信側の例外継続でしのぐ
        }

        byte[] query = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
        {
            ["type"] = "discover",
            ["app"] = "deskbridge",
            ["version"] = 1,
            ["name"] = Environment.MachineName,
        });
        // 限定ブロードキャスト (255.255.255.255) だけだと、Tailscale 等の
        // 仮想インターフェースがある環境でそちらへ出て LAN に届かない
        // (M1統合テストで実測)。各 IPv4 インターフェースの
        // サブネット宛ブロードキャストにも送る。
        var targets = new HashSet<IPAddress>(BroadcastTargets());
        foreach (string known in DiscoveryTargets.NormalizeKnownHosts(knownHosts))
            targets.Add(IPAddress.Parse(known));
        foreach (IPAddress target in targets)
        {
            try
            {
                await udp.SendAsync(query, new IPEndPoint(target, DiscoveryPort), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (SocketException)
            {
                // 送信できないインターフェースは飛ばす
            }
        }

        var found = new Dictionary<string, DiscoveredHost>();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        try
        {
            while (true)
            {
                UdpReceiveResult result;
                try
                {
                    result = await udp.ReceiveAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (SocketException)
                {
                    continue; // ICMP到達不能由来のリセット等は無視して待ち続ける
                }
                DiscoveredHost? host = ParseAnnounce(result);
                if (host is not null)
                    found[host.Host] = host;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // 収集タイムアウトは正常終了
        }
        return found.Values.ToList();
    }

    /// <summary>発見クエリの送信先: 限定ブロードキャスト + 各インターフェースの directed broadcast。</summary>
    private static IEnumerable<IPAddress> BroadcastTargets()
    {
        var targets = new HashSet<IPAddress> { IPAddress.Broadcast };
        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up
                || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            foreach (UnicastIPAddressInformation unicast in
                     nic.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork
                    || unicast.IPv4Mask is null
                    || !IsPrivateIPv4(unicast.Address))
                    continue; // Tailscale (100.64.0.0/10) 等の非LANは対象外
                byte[] ip = unicast.Address.GetAddressBytes();
                byte[] mask = unicast.IPv4Mask.GetAddressBytes();
                var broadcast = new byte[4];
                for (int i = 0; i < 4; i++)
                    broadcast[i] = (byte)(ip[i] | ~mask[i]);
                targets.Add(new IPAddress(broadcast));
            }
        }
        return targets;
    }

    /// <summary>RFC1918 私設アドレスか（Mac側の LAN 内判定と揃える）。</summary>
    private static bool IsPrivateIPv4(IPAddress address)
    {
        byte[] b = address.GetAddressBytes();
        return b[0] == 10
               || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
               || (b[0] == 192 && b[1] == 168);
    }

    private static DiscoveredHost? ParseAnnounce(UdpReceiveResult result)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(result.Buffer);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("type", out JsonElement type) || type.GetString() != "announce")
                return null;

            string name = root.TryGetProperty("name", out JsonElement n) && n.ValueKind == JsonValueKind.String
                ? n.GetString() ?? "Mac"
                : "Mac";
            // Mac側は address / tcpPort 名義で返す。どちらも無ければ送信元IPと既定ポート
            string host = GetNonEmptyString(root, "host")
                          ?? GetNonEmptyString(root, "address")
                          ?? result.RemoteEndPoint.Address.ToString();
            int port = GetPort(root, "signalingPort")
                       ?? GetPort(root, "tcpPort")
                       ?? SignalingChannel.DefaultPort;
            return new DiscoveredHost(name, host, port);
        }
        catch (JsonException)
        {
            return null; // 他アプリのブロードキャスト等は無視
        }
    }

    private static string? GetNonEmptyString(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value)
        && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;

    private static int? GetPort(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out int port)
            ? port
            : null;
}
