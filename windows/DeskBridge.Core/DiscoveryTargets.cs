using System.Net;
using System.Net.Sockets;

namespace DeskBridge.Core;

/// <summary>
/// LAN発見のユニキャスト併送先（前回接続先）の検証。
/// ブロードキャストが届かない環境（APのフィルタ、Mac側ローカル
/// ネットワーク許可の喪失等）でも、既知IPへ直接 discover を送れば
/// announce が返る。誤って外部へ送らないよう RFC1918 私設アドレスと
/// ループバックのみを受け付ける。
/// </summary>
public static class DiscoveryTargets
{
    /// <summary>候補文字列から有効な併送先IPだけを重複なしで返す。</summary>
    public static IReadOnlyList<string> NormalizeKnownHosts(
        IEnumerable<string?>? candidates)
    {
        var result = new List<string>();
        if (candidates is null)
            return result;
        var seen = new HashSet<string>();
        foreach (string? candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                continue;
            if (!IPAddress.TryParse(candidate.Trim(), out IPAddress? address)
                || address.AddressFamily != AddressFamily.InterNetwork
                || !IsPrivateOrLoopback(address))
                continue;
            string normalized = address.ToString();
            if (seen.Add(normalized))
                result.Add(normalized);
        }
        return result;
    }

    /// <summary>RFC1918 私設アドレスかループバックか。</summary>
    public static bool IsPrivateOrLoopback(IPAddress address)
    {
        byte[] b = address.GetAddressBytes();
        return b[0] == 10
               || b[0] == 127
               || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
               || (b[0] == 192 && b[1] == 168);
    }
}
