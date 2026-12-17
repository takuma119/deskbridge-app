using System.Security.Cryptography;
using System.Text;

namespace DeskBridge.Core;

/// <summary>ペアリング済み相手の固定情報（公開鍵＋DTLSフィンガープリント）。</summary>
public sealed record PairedPeer(
    string DeviceId,
    string Name,
    string PublicKey,
    string? DtlsFingerprint);

/// <summary>
/// M3 セキュリティ（PINペアリング＋シグナリング署名＋DTLSフィンガープリント固定）の
/// 両OS共通プロトコル。Mac側 Swift 実装（Security/Identity.swift）と
/// 正規化文字列・符号化を完全一致させること（protocol/SPEC.md「シグナリング認証」）。
///
/// - 長期鍵は ECDSA P-256（CryptoKit / .NET 標準で相互運用できるため。
///   DESIGN §7 の Ed25519 から変更、決定ログ参照）。
///   公開鍵は X9.63 非圧縮形式（0x04‖X‖Y、65バイト）の base64。
///   署名は ECDSA/SHA-256、IEEE P1363 形式（r‖s、64バイト）の base64。
/// - deviceId は公開鍵 SHA-256 の先頭16バイト hex（公開鍵から導出可能で、
///   なりすましで他人の deviceId を名乗れない）。
/// - PIN は平文送信せず、両者の nonce・公開鍵に束縛した HMAC 証明で送る
///   （中間者が鍵を差し替えると証明が一致しない）。
/// - SDP（offer/answer）と trickle candidate は長期鍵で署名し、
///   セッションごとの nonce に束縛してリプレイを防ぐ。
///   SDP 内の DTLS フィンガープリントはペアリング時に固定し以後照合する。
/// </summary>
public static class SecurityProtocol
{
    public const int NonceBytes = 32;
    public const int PinLength = 6;

    public static string NewNonce() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(NonceBytes));

    public static string DeriveDeviceId(byte[] publicKeyX963)
    {
        byte[] hash = SHA256.HashData(publicKeyX963);
        return Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
    }

    public static string DeriveDeviceId(string publicKeyBase64) =>
        DeriveDeviceId(Convert.FromBase64String(publicKeyBase64));

    // ---- 正規化文字列（署名対象）。改行区切り、末尾改行なし ----

    public static string CanonicalHello(
        string deviceId, string nonce, string publicKey) =>
        $"deskbridge-signaling-v1\nhello\n{deviceId}\n{nonce}\n{publicKey}";

    /// <summary>Mac→Windows の hello 応答 / pairing-required 共通形。</summary>
    public static string CanonicalHelloReply(
        string type, string macDeviceId, string winNonce, string macNonce,
        string macPublicKey) =>
        $"deskbridge-signaling-v1\n{type}\n{macDeviceId}\n{winNonce}\n{macNonce}\n{macPublicKey}";

    public static string CanonicalPaired(
        string macDeviceId, string winDeviceId, string winNonce, string macNonce) =>
        $"deskbridge-signaling-v1\npaired\n{macDeviceId}\n{winDeviceId}\n{winNonce}\n{macNonce}";

    public static string CanonicalDescription(
        string type, string senderDeviceId, string winNonce, string macNonce,
        string sdp) =>
        $"deskbridge-signaling-v1\n{type}\n{senderDeviceId}\n{winNonce}\n{macNonce}\n{sdp}";

    public static string CanonicalCandidate(
        string senderDeviceId, string winNonce, string macNonce,
        string? mid, string candidate) =>
        $"deskbridge-signaling-v1\ncandidate\n{senderDeviceId}\n{winNonce}\n{macNonce}\n{mid ?? ""}\n{candidate}";

    // ---- PIN 証明 ----

    public static string ComputePinProof(
        string pin, string winNonce, string macNonce,
        string winPublicKey, string macPublicKey)
    {
        byte[] key = SHA256.HashData(
            Encoding.UTF8.GetBytes("deskbridge-pin-v1:" + pin));
        byte[] message = Encoding.UTF8.GetBytes(
            $"deskbridge-pin-proof-v1\n{winNonce}\n{macNonce}\n{winPublicKey}\n{macPublicKey}");
        using var hmac = new HMACSHA256(key);
        return Convert.ToBase64String(hmac.ComputeHash(message));
    }

    public static bool VerifyPinProof(
        string pin, string winNonce, string macNonce,
        string winPublicKey, string macPublicKey, string? proofBase64)
    {
        if (proofBase64 is null) return false;
        string expected = ComputePinProof(
            pin, winNonce, macNonce, winPublicKey, macPublicKey);
        byte[] expectedBytes = Encoding.UTF8.GetBytes(expected);
        byte[] actualBytes = Encoding.UTF8.GetBytes(proofBase64);
        return expectedBytes.Length == actualBytes.Length
            && CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    // ---- ECDSA P-256 ----

    public static ECDsa CreateSigningKey() =>
        ECDsa.Create(ECCurve.NamedCurves.nistP256);

    /// <summary>公開鍵を X9.63 非圧縮形式（65バイト）で取り出す。</summary>
    public static byte[] ExportPublicKeyX963(ECDsa key)
    {
        ECParameters p = key.ExportParameters(false);
        byte[] x = Pad32(p.Q.X!);
        byte[] y = Pad32(p.Q.Y!);
        byte[] result = new byte[65];
        result[0] = 0x04;
        x.CopyTo(result, 1);
        y.CopyTo(result, 33);
        return result;
    }

    public static string Sign(ECDsa key, string canonical)
    {
        byte[] signature = key.SignData(
            Encoding.UTF8.GetBytes(canonical),
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return Convert.ToBase64String(signature);
    }

    public static bool Verify(
        string publicKeyBase64, string canonical, string? signatureBase64)
    {
        if (signatureBase64 is null) return false;
        try
        {
            byte[] publicKey = Convert.FromBase64String(publicKeyBase64);
            byte[] signature = Convert.FromBase64String(signatureBase64);
            if (publicKey.Length != 65 || publicKey[0] != 0x04
                || signature.Length != 64)
                return false;
            using ECDsa key = ECDsa.Create();
            key.ImportParameters(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint
                {
                    X = publicKey.AsSpan(1, 32).ToArray(),
                    Y = publicKey.AsSpan(33, 32).ToArray(),
                },
            });
            return key.VerifyData(
                Encoding.UTF8.GetBytes(canonical), signature,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (Exception ex) when (
            ex is FormatException or CryptographicException)
        {
            return false;
        }
    }

    private static byte[] Pad32(byte[] value)
    {
        if (value.Length == 32) return value;
        byte[] result = new byte[32];
        value.CopyTo(result, 32 - value.Length);
        return result;
    }

    // ---- DTLS フィンガープリント ----

    /// <summary>
    /// SDP の a=fingerprint:sha-256 行を取り出し、コロン除去・大文字化した
    /// 正規形を返す。無ければ null。複数行ある場合は全て一致する場合のみ返す
    /// （不一致は改ざん疑いとして null）。
    /// </summary>
    public static string? ExtractFingerprint(string sdp)
    {
        string? found = null;
        foreach (string rawLine in sdp.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r').Trim();
            const string prefix = "a=fingerprint:sha-256 ";
            if (!line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;
            string normalized = line[prefix.Length..]
                .Replace(":", "").Replace(" ", "").ToUpperInvariant();
            if (normalized.Length != 64
                || normalized.Any(c => !Uri.IsHexDigit(c)))
                return null;
            if (found is not null && found != normalized)
                return null;
            found = normalized;
        }
        return found;
    }
}
