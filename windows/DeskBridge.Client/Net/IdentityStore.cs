using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using DeskBridge.Core;

namespace DeskBridge.Client.Net;

/// <summary>
/// 自端末の長期アイデンティティ（M3）。
/// - 署名鍵（ECDSA P-256）と DTLS 証明書（自己署名・永続）を保持する。
///   DTLS 証明書を永続化することでフィンガープリントが固定され、
///   ペアリング時に相手へ固定（pinning）できる。
/// - 保存は DPAPI（CurrentUser）で暗号化した identity.dpapi のみ。
///   平文ファイルに鍵を置かない（DESIGN §7）。DTLS PEM は
///   libdatachannel がファイルパス要求のため接続時に実体化する
///   （ユーザープロファイル配下、ACL は既定の本人限定）。
/// </summary>
internal sealed class DeviceIdentity
{
    public ECDsa SigningKey { get; }
    public string PublicKeyBase64 { get; }
    public string DeviceId { get; }
    private readonly string _dtlsCertPem;
    private readonly string _dtlsKeyPem;
    private readonly List<PairedPeer> _peers;

    public IReadOnlyList<PairedPeer> Peers => _peers;

    internal DeviceIdentity(
        ECDsa signingKey, string dtlsCertPem, string dtlsKeyPem,
        List<PairedPeer> peers)
    {
        SigningKey = signingKey;
        PublicKeyBase64 = Convert.ToBase64String(
            SecurityProtocol.ExportPublicKeyX963(signingKey));
        DeviceId = SecurityProtocol.DeriveDeviceId(PublicKeyBase64);
        _dtlsCertPem = dtlsCertPem;
        _dtlsKeyPem = dtlsKeyPem;
        _peers = peers;
    }

    public PairedPeer? FindPeer(string deviceId) =>
        _peers.FirstOrDefault(p => p.DeviceId == deviceId);

    /// <summary>ペアリング相手を追加/更新して保存する。</summary>
    public void UpsertPeer(PairedPeer peer)
    {
        int index = _peers.FindIndex(p => p.DeviceId == peer.DeviceId);
        if (index >= 0) _peers[index] = peer;
        else _peers.Add(peer);
        IdentityStore.Save(this);
    }

    internal string ExportSigningKeyBase64() =>
        Convert.ToBase64String(SigningKey.ExportPkcs8PrivateKey());

    internal (string CertPem, string KeyPem) DtlsPem => (_dtlsCertPem, _dtlsKeyPem);

    /// <summary>libdatachannel 用に DTLS 証明書/鍵 PEM をファイル化する。</summary>
    public (string CertPath, string KeyPath) MaterializeDtlsPem()
    {
        string dir = Path.Combine(IdentityStore.DataDirectory, "dtls");
        Directory.CreateDirectory(dir);
        string certPath = Path.Combine(dir, "cert.pem");
        string keyPath = Path.Combine(dir, "key.pem");
        File.WriteAllText(certPath, _dtlsCertPem);
        File.WriteAllText(keyPath, _dtlsKeyPem);
        return (certPath, keyPath);
    }
}

internal static class IdentityStore
{
    private static readonly byte[] Entropy =
        Encoding.UTF8.GetBytes("DeskBridge identity v1");

    public static string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DeskBridge");

    private static string IdentityPath =>
        Path.Combine(DataDirectory, "identity.dpapi");

    /// <summary>保存済みアイデンティティを読む。無ければ生成して保存する。</summary>
    public static DeviceIdentity LoadOrCreate()
    {
        if (File.Exists(IdentityPath))
        {
            byte[] plain = DpapiUnprotect(File.ReadAllBytes(IdentityPath));
            using JsonDocument doc = JsonDocument.Parse(plain);
            JsonElement root = doc.RootElement;
            ECDsa signingKey = ECDsa.Create();
            signingKey.ImportPkcs8PrivateKey(
                Convert.FromBase64String(
                    root.GetProperty("signingKey").GetString()!), out _);
            var peers = new List<PairedPeer>();
            if (root.TryGetProperty("peers", out JsonElement peerArray))
            {
                foreach (JsonElement element in peerArray.EnumerateArray())
                {
                    peers.Add(new PairedPeer(
                        element.GetProperty("deviceId").GetString()!,
                        element.GetProperty("name").GetString() ?? "",
                        element.GetProperty("publicKey").GetString()!,
                        element.TryGetProperty("dtlsFingerprint", out JsonElement fp)
                            && fp.ValueKind == JsonValueKind.String
                            ? fp.GetString()
                            : null));
                }
            }
            return new DeviceIdentity(
                signingKey,
                root.GetProperty("dtlsCertPem").GetString()!,
                root.GetProperty("dtlsKeyPem").GetString()!,
                peers);
        }

        ECDsa newSigningKey = SecurityProtocol.CreateSigningKey();
        (string certPem, string keyPem) = CreateDtlsCertificate();
        var identity = new DeviceIdentity(
            newSigningKey, certPem, keyPem, new List<PairedPeer>());
        Save(identity);
        return identity;
    }

    public static void Save(DeviceIdentity identity)
    {
        (string certPem, string keyPem) = identity.DtlsPem;
        var data = new
        {
            signingKey = identity.ExportSigningKeyBase64(),
            dtlsCertPem = certPem,
            dtlsKeyPem = keyPem,
            peers = identity.Peers.Select(p => new
            {
                deviceId = p.DeviceId,
                name = p.Name,
                publicKey = p.PublicKey,
                dtlsFingerprint = p.DtlsFingerprint,
            }).ToArray(),
        };
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(data);
        Directory.CreateDirectory(DataDirectory);
        // 書き込み途中の破損を避けるため一時ファイル経由で置き換える
        string tempPath = IdentityPath + ".tmp";
        File.WriteAllBytes(tempPath, DpapiProtect(plain));
        File.Move(tempPath, IdentityPath, overwrite: true);
    }

    /// <summary>DTLS 用の自己署名 ECDSA P-256 証明書（10年）を作る。</summary>
    private static (string CertPem, string KeyPem) CreateDtlsCertificate()
    {
        using ECDsa dtlsKey = SecurityProtocol.CreateSigningKey();
        var request = new CertificateRequest(
            "CN=DeskBridge", dtlsKey, HashAlgorithmName.SHA256);
        using X509Certificate2 cert = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddYears(10));
        string certPem = PemEncoding.WriteString("CERTIFICATE", cert.RawData);
        string keyPem = dtlsKey.ExportPkcs8PrivateKeyPem();
        return (certPem, keyPem);
    }

    // ---- DPAPI (crypt32)。追加パッケージを避けるため P/Invoke する ----

    private const int CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn, string? description, ref DataBlob optionalEntropy,
        IntPtr reserved, IntPtr promptStruct, int flags, out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn, IntPtr description, ref DataBlob optionalEntropy,
        IntPtr reserved, IntPtr promptStruct, int flags, out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    private static byte[] DpapiProtect(byte[] plain) =>
        DpapiTransform(plain, protect: true);

    private static byte[] DpapiUnprotect(byte[] encrypted) =>
        DpapiTransform(encrypted, protect: false);

    private static byte[] DpapiTransform(byte[] input, bool protect)
    {
        IntPtr inputPtr = Marshal.AllocHGlobal(input.Length);
        IntPtr entropyPtr = Marshal.AllocHGlobal(Entropy.Length);
        try
        {
            Marshal.Copy(input, 0, inputPtr, input.Length);
            Marshal.Copy(Entropy, 0, entropyPtr, Entropy.Length);
            var dataIn = new DataBlob { Size = input.Length, Data = inputPtr };
            var entropy = new DataBlob { Size = Entropy.Length, Data = entropyPtr };
            bool ok = protect
                ? CryptProtectData(ref dataIn, "DeskBridge identity",
                    ref entropy, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out DataBlob dataOut)
                : CryptUnprotectData(ref dataIn, IntPtr.Zero,
                    ref entropy, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out dataOut);
            if (!ok)
                throw new CryptographicException(
                    $"DPAPI {(protect ? "暗号化" : "復号")}失敗: "
                    + Marshal.GetLastWin32Error());
            try
            {
                byte[] result = new byte[dataOut.Size];
                Marshal.Copy(dataOut.Data, result, 0, dataOut.Size);
                return result;
            }
            finally
            {
                LocalFree(dataOut.Data);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(inputPtr);
            Marshal.FreeHGlobal(entropyPtr);
        }
    }
}

/// <summary>
/// 認証・ペアリング失敗。自動再接続しても直らないため、
/// MainForm は再接続を止める（PIN入力キャンセル含む）。
/// </summary>
internal sealed class DeskBridgeSecurityException : Exception
{
    public DeskBridgeSecurityException(string message) : base(message) { }
}
