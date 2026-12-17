using System.Security.Cryptography;
using DeskBridge.Core;
using Xunit;

namespace DeskBridge.Tests;

public class SecurityProtocolTests
{
    [Fact]
    public void DeviceIdIsDerivedFromPublicKey()
    {
        using ECDsa key = SecurityProtocol.CreateSigningKey();
        byte[] publicKey = SecurityProtocol.ExportPublicKeyX963(key);
        Assert.Equal(65, publicKey.Length);
        Assert.Equal(0x04, publicKey[0]);
        string id = SecurityProtocol.DeriveDeviceId(publicKey);
        Assert.Equal(32, id.Length);
        Assert.Equal(id, SecurityProtocol.DeriveDeviceId(
            Convert.ToBase64String(publicKey)));
        // 別の鍵では別のID（他人のIDを名乗れない）
        using ECDsa other = SecurityProtocol.CreateSigningKey();
        Assert.NotEqual(id, SecurityProtocol.DeriveDeviceId(
            SecurityProtocol.ExportPublicKeyX963(other)));
    }

    [Fact]
    public void SignVerifyRoundTripAndTamperFails()
    {
        using ECDsa key = SecurityProtocol.CreateSigningKey();
        string publicKey = Convert.ToBase64String(
            SecurityProtocol.ExportPublicKeyX963(key));
        string canonical = SecurityProtocol.CanonicalHello(
            "abc", "nonce1", publicKey);
        string signature = SecurityProtocol.Sign(key, canonical);
        Assert.True(SecurityProtocol.Verify(publicKey, canonical, signature));
        // nonce が違う（リプレイ）と検証失敗
        string replay = SecurityProtocol.CanonicalHello(
            "abc", "nonce2", publicKey);
        Assert.False(SecurityProtocol.Verify(publicKey, replay, signature));
        // 別の鍵では失敗
        using ECDsa other = SecurityProtocol.CreateSigningKey();
        string otherPublic = Convert.ToBase64String(
            SecurityProtocol.ExportPublicKeyX963(other));
        Assert.False(SecurityProtocol.Verify(otherPublic, canonical, signature));
        Assert.False(SecurityProtocol.Verify(publicKey, canonical, null));
        Assert.False(SecurityProtocol.Verify(publicKey, canonical, "!!"));
    }

    [Fact]
    public void PinProofBindsKeysAndNonces()
    {
        string proof = SecurityProtocol.ComputePinProof(
            "123456", "winNonce", "macNonce", "winPub", "macPub");
        Assert.True(SecurityProtocol.VerifyPinProof(
            "123456", "winNonce", "macNonce", "winPub", "macPub", proof));
        // PIN違い
        Assert.False(SecurityProtocol.VerifyPinProof(
            "654321", "winNonce", "macNonce", "winPub", "macPub", proof));
        // 中間者が鍵を差し替えると不一致
        Assert.False(SecurityProtocol.VerifyPinProof(
            "123456", "winNonce", "macNonce", "attackerPub", "macPub", proof));
        Assert.False(SecurityProtocol.VerifyPinProof(
            "123456", "winNonce", "macNonce", "winPub", "macPub", null));
    }

    [Fact]
    public void ExtractFingerprintNormalizes()
    {
        string sdp = "v=0\r\n"
            + "a=fingerprint:sha-256 10:24:68:B5:5C:25:E0:DA:BF:E8:31:53:BB:16:08:85:"
            + "38:DC:FF:77:42:16:0E:5F:09:6A:F3:FA:71:54:D7:BE\r\n"
            + "a=setup:actpass\r\n";
        Assert.Equal(
            "102468B55C25E0DABFE83153BB16088538DCFF7742160E5F096AF3FA7154D7BE",
            SecurityProtocol.ExtractFingerprint(sdp));
    }

    [Fact]
    public void ExtractFingerprintRejectsMissingOrConflicting()
    {
        Assert.Null(SecurityProtocol.ExtractFingerprint("v=0\r\n"));
        string a = new('A', 64);
        string b = new('B', 64);
        string sdp = $"a=fingerprint:sha-256 {a}\r\na=fingerprint:sha-256 {b}\r\n";
        Assert.Null(SecurityProtocol.ExtractFingerprint(sdp));
        // 同じ値の繰り返しは可
        string same = $"a=fingerprint:sha-256 {a}\r\na=fingerprint:sha-256 {a}\r\n";
        Assert.Equal(a, SecurityProtocol.ExtractFingerprint(same));
    }
}
