using System.Text;

namespace DeskBridge.Core;

/// <summary>mDNS 応答から組み立てた DeskBridge サービス 1 件。</summary>
public sealed record MdnsServiceInstance(
    string InstanceName,
    string? HostName,
    int? Port,
    IReadOnlyDictionary<string, string> Txt,
    IReadOnlyList<string> Addresses);

/// <summary>
/// Bonjour/mDNS 探索のメッセージ生成・解析（追加依存なしの自前実装）。
///
/// Mac 側は NetService で <c>_deskbridge._tcp</c> を公開し、windows 側は
/// 224.0.0.251:5353 へ PTR クエリを送る。クエリには QU ビット
/// （ユニキャスト応答要求）を立てるため、応答は送信元ポートへ
/// ユニキャストで返り、windows のファイアウォール（Public プロファイル）
/// でも状態保持で受信できる。ブロードキャストが AP にフィルタされる
/// 環境でも、mDNS マルチキャストは通ることが多い。
///
/// 応答の PTR（インスタンス名）・SRV（ポートとホスト名）・TXT
/// （name/version/protocol）・A（IPv4 アドレス）を名前圧縮込みで解析し、
/// インスタンスごとに組み立てる。壊れたパケットは空を返す。
/// </summary>
public static class MdnsMessage
{
    /// <summary>Mac 側と合わせる契約値（末尾ドットなし）。</summary>
    public const string ServiceType = "_deskbridge._tcp.local";

    public const ushort TypeA = 1;
    public const ushort TypePtr = 12;
    public const ushort TypeTxt = 16;
    public const ushort TypeSrv = 33;

    /// <summary>クラス IN + QU ビット（ユニキャスト応答要求）。</summary>
    private const ushort ClassInQu = 0x8001;

    /// <summary>サービス種別の PTR クエリ（探索の第一段）。</summary>
    public static byte[] BuildServiceQuery() =>
        BuildQuery(new[] { (ServiceType, TypePtr) });

    /// <summary>
    /// インスタンスの SRV/TXT クエリ（PTR だけ返って追加レコードが
    /// 付かなかった場合の第二段）。ホスト名が分かっていれば A も聞く。
    /// </summary>
    public static byte[] BuildInstanceQuery(string instanceName, string? hostName)
    {
        var questions = new List<(string, ushort)>
        {
            (instanceName, TypeSrv),
            (instanceName, TypeTxt),
        };
        if (!string.IsNullOrWhiteSpace(hostName))
            questions.Add((hostName, TypeA));
        return BuildQuery(questions);
    }

    /// <summary>ホスト名の A クエリ（SRV はあるが A が無い場合）。</summary>
    public static byte[] BuildAddressQuery(string hostName) =>
        BuildQuery(new[] { (hostName, TypeA) });

    public static byte[] BuildQuery(IReadOnlyList<(string Name, ushort Type)> questions)
    {
        using var stream = new MemoryStream();
        // ヘッダ: ID=0 (mDNS)、flags=0、QDCOUNT、AN/NS/AR=0
        WriteUInt16(stream, 0);
        WriteUInt16(stream, 0);
        WriteUInt16(stream, (ushort)questions.Count);
        WriteUInt16(stream, 0);
        WriteUInt16(stream, 0);
        WriteUInt16(stream, 0);
        foreach ((string name, ushort type) in questions)
        {
            WriteName(stream, name);
            WriteUInt16(stream, type);
            WriteUInt16(stream, ClassInQu);
        }
        return stream.ToArray();
    }

    /// <summary>
    /// mDNS 応答パケットから DeskBridge インスタンスを組み立てる。
    /// PTR が無く SRV だけの応答（第二段クエリへの応答）でも、
    /// 名前がサービス種別で終わるものはインスタンスとして返す。
    /// </summary>
    public static IReadOnlyList<MdnsServiceInstance> ParseResponse(
        ReadOnlySpan<byte> packet)
    {
        var reader = new Reader(packet);
        if (!reader.TryReadUInt16(out ushort _)
            || !reader.TryReadUInt16(out ushort flags)
            || !reader.TryReadUInt16(out ushort qdCount)
            || !reader.TryReadUInt16(out ushort anCount)
            || !reader.TryReadUInt16(out ushort nsCount)
            || !reader.TryReadUInt16(out ushort arCount))
            return Array.Empty<MdnsServiceInstance>();
        if ((flags & 0x8000) == 0)
            return Array.Empty<MdnsServiceInstance>(); // クエリは対象外

        for (int i = 0; i < qdCount; i++)
        {
            if (!reader.TryReadName(out _)
                || !reader.TryReadUInt16(out _)
                || !reader.TryReadUInt16(out _))
                return Array.Empty<MdnsServiceInstance>();
        }

        var instances = new Dictionary<string, InstanceBuilder>(
            StringComparer.OrdinalIgnoreCase);
        var addressesByHost = new Dictionary<string, List<string>>(
            StringComparer.OrdinalIgnoreCase);

        int recordCount = anCount + nsCount + arCount;
        for (int i = 0; i < recordCount; i++)
        {
            if (!reader.TryReadName(out string name)
                || !reader.TryReadUInt16(out ushort type)
                || !reader.TryReadUInt16(out _) // class (cache-flush ビット含む)
                || !reader.TryReadUInt32(out _) // TTL
                || !reader.TryReadUInt16(out ushort rdLength))
                break;
            int rdataStart = reader.Position;
            if (rdataStart + rdLength > packet.Length)
                break;

            switch (type)
            {
                case TypePtr when NameEquals(name, ServiceType):
                    if (reader.TryReadName(out string instance))
                        GetOrAdd(instances, instance);
                    break;
                case TypeSrv when IsInstanceName(name):
                    if (reader.TryReadUInt16(out _) // priority
                        && reader.TryReadUInt16(out _) // weight
                        && reader.TryReadUInt16(out ushort port)
                        && reader.TryReadName(out string target))
                    {
                        InstanceBuilder builder = GetOrAdd(instances, name);
                        builder.Port = port;
                        builder.HostName = target;
                    }
                    break;
                case TypeTxt when IsInstanceName(name):
                    GetOrAdd(instances, name).Txt =
                        ReadTxt(packet.Slice(rdataStart, rdLength));
                    break;
                case TypeA when rdLength == 4:
                    string address =
                        $"{packet[rdataStart]}.{packet[rdataStart + 1]}." +
                        $"{packet[rdataStart + 2]}.{packet[rdataStart + 3]}";
                    if (!addressesByHost.TryGetValue(name, out List<string>? list))
                        addressesByHost[name] = list = new List<string>();
                    if (!list.Contains(address))
                        list.Add(address);
                    break;
            }
            reader.Position = rdataStart + rdLength;
        }

        var result = new List<MdnsServiceInstance>();
        foreach (InstanceBuilder builder in instances.Values)
        {
            IReadOnlyList<string> addresses =
                builder.HostName is not null
                && addressesByHost.TryGetValue(builder.HostName, out List<string>? found)
                    ? found
                    : Array.Empty<string>();
            result.Add(new MdnsServiceInstance(
                builder.InstanceName, builder.HostName, builder.Port,
                builder.Txt, addresses));
        }
        return result;
    }

    private sealed class InstanceBuilder
    {
        public required string InstanceName { get; init; }
        public string? HostName { get; set; }
        public int? Port { get; set; }
        public IReadOnlyDictionary<string, string> Txt { get; set; } =
            new Dictionary<string, string>();
    }

    private static InstanceBuilder GetOrAdd(
        Dictionary<string, InstanceBuilder> instances, string instanceName)
    {
        if (!instances.TryGetValue(instanceName, out InstanceBuilder? builder))
            instances[instanceName] = builder =
                new InstanceBuilder { InstanceName = instanceName };
        return builder;
    }

    private static bool NameEquals(string a, string b) =>
        string.Equals(a.TrimEnd('.'), b.TrimEnd('.'),
            StringComparison.OrdinalIgnoreCase);

    private static bool IsInstanceName(string name) =>
        name.TrimEnd('.').EndsWith("." + ServiceType,
            StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyDictionary<string, string> ReadTxt(ReadOnlySpan<byte> rdata)
    {
        var txt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int pos = 0;
        while (pos < rdata.Length)
        {
            int length = rdata[pos++];
            if (length == 0 || pos + length > rdata.Length)
                break;
            string entry = Encoding.UTF8.GetString(rdata.Slice(pos, length));
            pos += length;
            int eq = entry.IndexOf('=');
            if (eq > 0)
                txt[entry[..eq]] = entry[(eq + 1)..];
            else if (entry.Length > 0)
                txt[entry] = "";
        }
        return txt;
    }

    private static void WriteName(Stream stream, string name)
    {
        foreach (string label in name.TrimEnd('.').Split('.'))
        {
            byte[] bytes = Encoding.UTF8.GetBytes(label);
            if (bytes.Length is 0 or > 63)
                throw new ArgumentException($"不正な DNS ラベル: {label}", nameof(name));
            stream.WriteByte((byte)bytes.Length);
            stream.Write(bytes, 0, bytes.Length);
        }
        stream.WriteByte(0);
    }

    private static void WriteUInt16(Stream stream, ushort value)
    {
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)value);
    }

    /// <summary>名前圧縮ポインタ対応の読み取りカーソル。</summary>
    private ref struct Reader
    {
        private readonly ReadOnlySpan<byte> _packet;
        public int Position;

        public Reader(ReadOnlySpan<byte> packet)
        {
            _packet = packet;
            Position = 0;
        }

        public bool TryReadUInt16(out ushort value)
        {
            value = 0;
            if (Position + 2 > _packet.Length)
                return false;
            value = (ushort)((_packet[Position] << 8) | _packet[Position + 1]);
            Position += 2;
            return true;
        }

        public bool TryReadUInt32(out uint value)
        {
            value = 0;
            if (Position + 4 > _packet.Length)
                return false;
            value = (uint)((_packet[Position] << 24) | (_packet[Position + 1] << 16)
                           | (_packet[Position + 2] << 8) | _packet[Position + 3]);
            Position += 4;
            return true;
        }

        public bool TryReadName(out string name)
        {
            name = "";
            var labels = new List<string>();
            int pos = Position;
            int nextPosition = -1; // ポインタを辿った場合の戻り先
            int jumps = 0;
            while (true)
            {
                if (pos >= _packet.Length)
                    return false;
                int length = _packet[pos];
                if (length == 0)
                {
                    pos++;
                    break;
                }
                if ((length & 0xC0) == 0xC0)
                {
                    if (pos + 2 > _packet.Length || ++jumps > 16)
                        return false;
                    int pointer = ((length & 0x3F) << 8) | _packet[pos + 1];
                    if (nextPosition < 0)
                        nextPosition = pos + 2;
                    pos = pointer;
                    continue;
                }
                if ((length & 0xC0) != 0 || pos + 1 + length > _packet.Length)
                    return false;
                labels.Add(Encoding.UTF8.GetString(
                    _packet.Slice(pos + 1, length)));
                pos += 1 + length;
            }
            Position = nextPosition >= 0 ? nextPosition : pos;
            name = string.Join(".", labels);
            return true;
        }
    }
}
