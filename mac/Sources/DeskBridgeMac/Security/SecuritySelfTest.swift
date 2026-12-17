import CryptoKit
import Foundation

/// M3 セキュリティの自動検証（--selftest-security）。
/// 署名/検証・PIN証明・フィンガープリント抽出・DTLS証明書生成・
/// Keychain ラウンドトリップを確認する。Keychain が使えない実行環境
/// （SSH直接実行等）ではその項目だけ SKIP する。
enum SecuritySelfTest {
    static func run() -> Int32 {
        var lines: [String] = []
        func emit(_ line: String) {
            print(line)
            lines.append(line)
        }
        defer {
            // open --args 経由（GUIセッション）でも結果を読めるようにする
            try? lines.joined(separator: "\n").write(
                toFile: "/tmp/deskbridge-security-selftest.log",
                atomically: true, encoding: .utf8)
        }
        var passed = 0
        var failed = 0
        var skipped = 0
        func check(_ name: String, _ condition: Bool) {
            if condition {
                passed += 1
                emit("PASS \(name)")
            } else {
                failed += 1
                emit("FAIL \(name)")
            }
        }

        // 署名/検証
        let identity = DeviceIdentity(
            signingKey: P256.Signing.PrivateKey(),
            dtlsCertPem: "", dtlsKeyPem: "", peers: [])
        let canonical = SecurityProtocol.canonicalHello(
            deviceId: identity.deviceId, nonce: "nonce1",
            publicKey: identity.publicKeyBase64)
        let signature = identity.sign(canonical)
        check("sign/verify", SecurityProtocol.verify(
            publicKeyBase64: identity.publicKeyBase64,
            canonical: canonical, signatureBase64: signature))
        check("replay rejected", !SecurityProtocol.verify(
            publicKeyBase64: identity.publicKeyBase64,
            canonical: SecurityProtocol.canonicalHello(
                deviceId: identity.deviceId, nonce: "nonce2",
                publicKey: identity.publicKeyBase64),
            signatureBase64: signature))
        check("deviceId derived",
              SecurityProtocol.deriveDeviceId(
                  publicKeyBase64: identity.publicKeyBase64)
                  == identity.deviceId
                  && identity.deviceId.count == 32)

        // PIN証明
        let proof = SecurityProtocol.computePinProof(
            pin: "123456", winNonce: "w", macNonce: "m",
            winPublicKey: "winPub", macPublicKey: "macPub")
        check("pin proof", SecurityProtocol.verifyPinProof(
            pin: "123456", winNonce: "w", macNonce: "m",
            winPublicKey: "winPub", macPublicKey: "macPub", proof: proof))
        check("pin proof wrong pin", !SecurityProtocol.verifyPinProof(
            pin: "654321", winNonce: "w", macNonce: "m",
            winPublicKey: "winPub", macPublicKey: "macPub", proof: proof))
        check("pin proof key substitution", !SecurityProtocol.verifyPinProof(
            pin: "123456", winNonce: "w", macNonce: "m",
            winPublicKey: "attackerPub", macPublicKey: "macPub",
            proof: proof))
        check("pin format", SecurityProtocol.generatePin().count == 6)

        // フィンガープリント抽出
        let sdp = "v=0\r\na=fingerprint:sha-256 "
            + "10:24:68:B5:5C:25:E0:DA:BF:E8:31:53:BB:16:08:85:"
            + "38:DC:FF:77:42:16:0E:5F:09:6A:F3:FA:71:54:D7:BE\r\n"
        check("fingerprint extract",
              SecurityProtocol.extractFingerprint(sdp: sdp)
                  == "102468B55C25E0DABFE83153BB16088538DCFF7742160E5F096AF3FA7154D7BE")
        check("fingerprint missing",
              SecurityProtocol.extractFingerprint(sdp: "v=0\r\n") == nil)

        // DTLS証明書生成（openssl）
        if let (certPem, keyPem) = IdentityStore.generateDtlsCertificate() {
            check("dtls cert generated",
                  certPem.contains("BEGIN CERTIFICATE")
                      && keyPem.contains("PRIVATE KEY"))
            // 証明書DERのSHA-256がSDPフィンガープリント形式になること
            let derBase64 = certPem
                .split(separator: "\n")
                .filter { !$0.hasPrefix("-----") }
                .joined()
            if let der = Data(base64Encoded: derBase64) {
                let fingerprint = SHA256.hash(data: der)
                    .map { String(format: "%02X", $0) }.joined()
                check("dtls fingerprint form", fingerprint.count == 64)
            } else {
                check("dtls fingerprint form", false)
            }
        } else {
            check("dtls cert generated", false)
        }

        // Keychain ラウンドトリップ（テスト用アカウント、後始末する）
        let service = "local.deskbridge.selftest"
        let account = "selftest-\(UUID().uuidString)"
        let payload = Data("deskbridge-selftest".utf8)
        if IdentityStore.keychainSave(
            service: service, account: account, data: payload) {
            check("keychain roundtrip",
                  IdentityStore.keychainLoad(
                      service: service, account: account) == payload)
            IdentityStore.keychainDelete(service: service, account: account)
            check("keychain delete",
                  IdentityStore.keychainLoad(
                      service: service, account: account) == nil)
        } else {
            skipped += 1
            emit("SKIP keychain (この実行環境では保存不可)")
        }

        emit("security selftest: \(passed) passed, \(failed) failed, "
            + "\(skipped) skipped")
        return failed == 0 ? 0 : 1
    }
}
