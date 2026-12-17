using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using DeskBridge.Core;

namespace DeskBridge.Client.Net;

/// <summary>
/// Bonjour/mDNS 探索: 224.0.0.251:5353 へ _deskbridge._tcp.local の
/// PTR クエリを送り、応答から Mac ホストを組み立てる。
/// クエリの QU ビットで応答はユニキャストで返るため、5353 の待受や
/// ファイアウォール規則は不要。UDP ブロードキャスト探索と併用し、
/// どちらか一方しか通らない環境でも一覧に出るようにする。
/// </summary>
internal static class MdnsDiscoveryClient
{
    private static readonly IPAddress MulticastGroup = IPAddress.Parse("224.0.0.251");
    private const int MdnsPort = 5353;

    public static async Task<IReadOnlyList<DiscoveredHost>> DiscoverAsync(
        TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var udp = new UdpClient();
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
        try
        {
            const int SioUdpConnReset = -1744830452;
            udp.Client.IOControl(SioUdpConnReset, new byte[] { 0, 0, 0, 0 }, null);
            udp.Client.SetSocketOption(
                SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
        }
        catch (SocketException)
        {
            // 使えない環境では既定値で送る
        }

        var instances = new Dictionary<string, MdnsServiceInstance>(
            StringComparer.OrdinalIgnoreCase);
        var followUpSent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        async Task SendAsync(byte[] query)
        {
            // 仮想インターフェースへ出て LAN に届かない問題を避けるため、
            // 私設 IPv4 を持つ各インターフェースから送る。1 つも無ければ
            // 既定経路で 1 回だけ送る。
            List<IPAddress> interfaces = PrivateIPv4Interfaces();
            if (interfaces.Count == 0)
            {
                try
                {
                    await udp.SendAsync(query,
                        new IPEndPoint(MulticastGroup, MdnsPort), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (SocketException)
                {
                }
                return;
            }
            foreach (IPAddress local in interfaces)
            {
                try
                {
                    udp.Client.SetSocketOption(SocketOptionLevel.IP,
                        SocketOptionName.MulticastInterface,
                        local.GetAddressBytes());
                    await udp.SendAsync(query,
                        new IPEndPoint(MulticastGroup, MdnsPort), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (SocketException)
                {
                    // 送れないインターフェースは飛ばす
                }
            }
        }

        using var timeoutCts =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        // 応答ロスに備え、期限の半ばでもう一度だけ聞く
        using var resendCts =
            CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token);
        resendCts.CancelAfter(TimeSpan.FromMilliseconds(timeout.TotalMilliseconds / 2));
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, resendCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!timeoutCts.IsCancellationRequested)
            {
                await SendAsync(MdnsMessage.BuildServiceQuery()).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 探索終了
            }
        }, CancellationToken.None);

        await SendAsync(MdnsMessage.BuildServiceQuery()).ConfigureAwait(false);
        try
        {
            while (true)
            {
                UdpReceiveResult result;
                try
                {
                    result = await udp.ReceiveAsync(timeoutCts.Token)
                        .ConfigureAwait(false);
                }
                catch (SocketException)
                {
                    continue;
                }
                foreach (MdnsServiceInstance instance in
                         MdnsMessage.ParseResponse(result.Buffer))
                {
                    instances.TryGetValue(instance.InstanceName,
                        out MdnsServiceInstance? previous);
                    MdnsServiceInstance merged = Merge(previous, instance);
                    instances[instance.InstanceName] = merged;

                    // PTR だけで SRV/A が付いてこなかった場合は追加で聞く
                    string followUpKey = merged.InstanceName + "|"
                                         + (merged.HostName ?? "");
                    if ((merged.Port is null || merged.Addresses.Count == 0)
                        && followUpSent.Add(followUpKey))
                    {
                        byte[] query = merged.Port is null
                            ? MdnsMessage.BuildInstanceQuery(
                                merged.InstanceName, merged.HostName)
                            : MdnsMessage.BuildAddressQuery(merged.HostName!);
                        await SendAsync(query).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // 収集タイムアウトは正常終了
        }

        var hosts = new List<DiscoveredHost>();
        foreach (MdnsServiceInstance instance in instances.Values)
        {
            string? address = instance.Addresses.FirstOrDefault(a =>
                IPAddress.TryParse(a, out IPAddress? parsed)
                && DiscoveryTargets.IsPrivateOrLoopback(parsed));
            if (address is null)
                continue; // LAN 外のアドレスは対象外
            string name = instance.Txt.TryGetValue("name", out string? txtName)
                          && !string.IsNullOrWhiteSpace(txtName)
                ? txtName
                : InstanceLabel(instance.InstanceName);
            hosts.Add(new DiscoveredHost(
                name, address, instance.Port ?? SignalingChannel.DefaultPort));
        }
        return hosts;
    }

    /// <summary>後着の応答で欠けた項目だけ補う（先着の値を優先）。</summary>
    private static MdnsServiceInstance Merge(
        MdnsServiceInstance? previous, MdnsServiceInstance next)
    {
        if (previous is null)
            return next;
        return new MdnsServiceInstance(
            previous.InstanceName,
            previous.HostName ?? next.HostName,
            previous.Port ?? next.Port,
            previous.Txt.Count > 0 ? previous.Txt : next.Txt,
            previous.Addresses.Count > 0 ? previous.Addresses : next.Addresses);
    }

    private static string InstanceLabel(string instanceName)
    {
        string suffix = "." + MdnsMessage.ServiceType;
        return instanceName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? instanceName[..^suffix.Length]
            : instanceName;
    }

    private static List<IPAddress> PrivateIPv4Interfaces()
    {
        var result = new List<IPAddress>();
        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up
                || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback
                || !nic.SupportsMulticast)
                continue;
            foreach (UnicastIPAddressInformation unicast in
                     nic.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily == AddressFamily.InterNetwork
                    && DiscoveryTargets.IsPrivateOrLoopback(unicast.Address)
                    && !IPAddress.IsLoopback(unicast.Address))
                    result.Add(unicast.Address);
            }
        }
        return result;
    }
}
