import CryptoKit
import Foundation
import Security

/// M3 セキュリティ（PINペアリング＋シグナリング署名＋DTLSフィンガープリント固定）。
/// Windows側 DeskBridge.Core/SecurityProtocol.cs と正規化文字列・符号化を
/// 完全一致させること（protocol/SPEC.md「シグナリング認証」）。
///
/// - 長期鍵は ECDSA P-256（CryptoKit / .NET 標準で相互運用できるため。
///   DESIGN §7 の Ed25519 から変更、決定ログ参照）。
///   公開鍵は X9.63 非圧縮形式（65バイト）base64、署名は r‖s（64バイト）base64。
/// - 鍵・DTLS証明書・ペアリング相手は Keychain（汎用パスワード）に保存する。
///   平文ファイルに置かない（DESIGN §7）。DTLS PEM は libdatachannel が
///   ファイルパス要求のため接続時に Application Support へ 0600 で実体化する。
/// - DTLS 証明書は永続化してフィンガープリントを固定可能にする。
///   生成は /usr/bin/openssl（LibreSSL）の自己署名 EC 証明書。

struct PairedPeer: Codable, Equatable {
    var deviceId: String
    var name: String
    var publicKey: String
    var dtlsFingerprint: String?
}

enum SecurityProtocol {
    static func newNonce() -> String {
        var bytes = [UInt8](repeating: 0, count: 32)
        _ = SecRandomCopyBytes(kSecRandomDefault, bytes.count, &bytes)
        return Data(bytes).base64EncodedString()
    }

    static func deriveDeviceId(publicKeyBase64: String) -> String? {
        guard let publicKey = Data(base64Encoded: publicKeyBase64) else {
            return nil
        }
        let hash = SHA256.hash(data: publicKey)
        return hash.prefix(16).map { String(format: "%02x", $0) }.joined()
    }

    // 正規化文字列（署名対象）。Windows側と完全一致させる。
    static func canonicalHello(
        deviceId: String, nonce: String, publicKey: String
    ) -> String {
        "deskbridge-signaling-v1\nhello\n\(deviceId)\n\(nonce)\n\(publicKey)"
    }

    static func canonicalHelloReply(
        type: String, macDeviceId: String, winNonce: String,
        macNonce: String, macPublicKey: String
    ) -> String {
        "deskbridge-signaling-v1\n\(type)\n\(macDeviceId)\n\(winNonce)\n"
            + "\(macNonce)\n\(macPublicKey)"
    }

    static func canonicalPaired(
        macDeviceId: String, winDeviceId: String,
        winNonce: String, macNonce: String
    ) -> String {
        "deskbridge-signaling-v1\npaired\n\(macDeviceId)\n\(winDeviceId)\n"
            + "\(winNonce)\n\(macNonce)"
    }

    static func canonicalDescription(
        type: String, senderDeviceId: String, winNonce: String,
        macNonce: String, sdp: String
    ) -> String {
        "deskbridge-signaling-v1\n\(type)\n\(senderDeviceId)\n\(winNonce)\n"
            + "\(macNonce)\n\(sdp)"
    }

    static func canonicalCandidate(
        senderDeviceId: String, winNonce: String, macNonce: String,
        mid: String?, candidate: String
    ) -> String {
        "deskbridge-signaling-v1\ncandidate\n\(senderDeviceId)\n\(winNonce)\n"
            + "\(macNonce)\n\(mid ?? "")\n\(candidate)"
    }

    static func computePinProof(
        pin: String, winNonce: String, macNonce: String,
        winPublicKey: String, macPublicKey: String
    ) -> String {
        let keyData = Data(SHA256.hash(
            data: Data("deskbridge-pin-v1:\(pin)".utf8)))
        let message = Data((
            "deskbridge-pin-proof-v1\n\(winNonce)\n\(macNonce)\n"
                + "\(winPublicKey)\n\(macPublicKey)").utf8)
        let code = HMAC<SHA256>.authenticationCode(
            for: message, using: SymmetricKey(data: keyData))
        return Data(code).base64EncodedString()
    }

    static func verifyPinProof(
        pin: String, winNonce: String, macNonce: String,
        winPublicKey: String, macPublicKey: String, proof: String?
    ) -> Bool {
        guard let proof else { return false }
        let expected = computePinProof(
            pin: pin, winNonce: winNonce, macNonce: macNonce,
            winPublicKey: winPublicKey, macPublicKey: macPublicKey)
        let expectedBytes = [UInt8](expected.utf8)
        let actualBytes = [UInt8](proof.utf8)
        guard expectedBytes.count == actualBytes.count else { return false }
        var diff: UInt8 = 0
        for i in expectedBytes.indices {
            diff |= expectedBytes[i] ^ actualBytes[i]
        }
        return diff == 0
    }

    static func verify(
        publicKeyBase64: String, canonical: String, signatureBase64: String?
    ) -> Bool {
        guard let signatureBase64,
              let publicKeyData = Data(base64Encoded: publicKeyBase64),
              let signatureData = Data(base64Encoded: signatureBase64),
              publicKeyData.count == 65, signatureData.count == 64,
              let publicKey = try? P256.Signing.PublicKey(
                  x963Representation: publicKeyData),
              let signature = try? P256.Signing.ECDSASignature(
                  rawRepresentation: signatureData)
        else { return false }
        return publicKey.isValidSignature(
            signature, for: Data(canonical.utf8))
    }

    /// SDP の a=fingerprint:sha-256 を正規形（コロン除去・大文字）で返す。
    /// 無い/競合する場合は nil。
    static func extractFingerprint(sdp: String) -> String? {
        var found: String?
        // CRLF は Swift の split(separator:) では1文字扱いで割れないため
        // components(separatedBy:) を使う（実SDPはCRLF）
        for rawLine in sdp.components(separatedBy: .newlines) {
            let line = rawLine.trimmingCharacters(
                in: CharacterSet(charactersIn: "\r \t"))
            let prefix = "a=fingerprint:sha-256 "
            guard line.lowercased().hasPrefix(prefix) else { continue }
            let normalized = line.dropFirst(prefix.count)
                .replacingOccurrences(of: ":", with: "")
                .replacingOccurrences(of: " ", with: "")
                .uppercased()
            guard normalized.count == 64,
                  normalized.allSatisfy({ $0.isHexDigit })
            else { return nil }
            if let found, found != normalized { return nil }
            found = normalized
        }
        return found
    }

    static func generatePin() -> String {
        // 6桁。剰余バイアスを避けるため棄却サンプリングする。
        while true {
            var value: UInt32 = 0
            _ = withUnsafeMutableBytes(of: &value) {
                SecRandomCopyBytes(kSecRandomDefault, 4, $0.baseAddress!)
            }
            if value < 4_294_000_000 {
                return String(format: "%06d", value % 1_000_000)
            }
        }
    }
}

final class DeviceIdentity {
    private let signingKey: P256.Signing.PrivateKey
    let publicKeyBase64: String
    let deviceId: String
    private let dtlsCertPem: String
    private let dtlsKeyPem: String
    private(set) var peers: [PairedPeer]
    private let lock = NSLock()

    init(
        signingKey: P256.Signing.PrivateKey, dtlsCertPem: String,
        dtlsKeyPem: String, peers: [PairedPeer]
    ) {
        self.signingKey = signingKey
        self.publicKeyBase64 = signingKey.publicKey.x963Representation
            .base64EncodedString()
        self.deviceId = SecurityProtocol.deriveDeviceId(
            publicKeyBase64: publicKeyBase64) ?? ""
        self.dtlsCertPem = dtlsCertPem
        self.dtlsKeyPem = dtlsKeyPem
        self.peers = peers
    }

    func sign(_ canonical: String) -> String? {
        guard let signature = try? signingKey.signature(
            for: Data(canonical.utf8))
        else { return nil }
        return signature.rawRepresentation.base64EncodedString()
    }

    func findPeer(deviceId: String) -> PairedPeer? {
        lock.lock()
        defer { lock.unlock() }
        return peers.first { $0.deviceId == deviceId }
    }

    func upsertPeer(_ peer: PairedPeer) {
        lock.lock()
        if let index = peers.firstIndex(where: { $0.deviceId == peer.deviceId }) {
            peers[index] = peer
        } else {
            peers.append(peer)
        }
        lock.unlock()
        IdentityStore.save(self)
    }

    func removeAllPeers() {
        lock.lock()
        peers.removeAll()
        lock.unlock()
        IdentityStore.save(self)
    }

    var peerCount: Int {
        lock.lock()
        defer { lock.unlock() }
        return peers.count
    }

    fileprivate var storedJson: [String: Any] {
        lock.lock()
        let peers = self.peers
        lock.unlock()
        return [
            "signingKey": signingKey.rawRepresentation.base64EncodedString(),
            "dtlsCertPem": dtlsCertPem,
            "dtlsKeyPem": dtlsKeyPem,
            "peers": peers.map { peer in
                var dict: [String: Any] = [
                    "deviceId": peer.deviceId,
                    "name": peer.name,
                    "publicKey": peer.publicKey,
                ]
                if let fingerprint = peer.dtlsFingerprint {
                    dict["dtlsFingerprint"] = fingerprint
                }
                return dict
            },
        ]
    }

    /// libdatachannel 用に DTLS 証明書/鍵 PEM を 0600 でファイル化する。
    func materializeDtlsPem() -> (certPath: String, keyPath: String)? {
        guard let support = FileManager.default.urls(
            for: .applicationSupportDirectory, in: .userDomainMask).first
        else { return nil }
        let dir = support.appendingPathComponent(
            "DeskBridge/dtls", isDirectory: true)
        do {
            try FileManager.default.createDirectory(
                at: dir, withIntermediateDirectories: true,
                attributes: [.posixPermissions: 0o700])
            let certPath = dir.appendingPathComponent("cert.pem")
            let keyPath = dir.appendingPathComponent("key.pem")
            try dtlsCertPem.write(
                to: certPath, atomically: true, encoding: .utf8)
            try dtlsKeyPem.write(
                to: keyPath, atomically: true, encoding: .utf8)
            try FileManager.default.setAttributes(
                [.posixPermissions: 0o600], ofItemAtPath: keyPath.path)
            return (certPath.path, keyPath.path)
        } catch {
            Log.error("[security] DTLS PEM 実体化失敗: \(error)")
            return nil
        }
    }
}

enum IdentityStore {
    private static let service = "local.deskbridge.identity"
    private static let account = "identity-v1"

    /// Keychain から読む。無ければ生成して保存する。失敗時は nil（接続拒否）。
    static func loadOrCreate() -> DeviceIdentity? {
        if let data = keychainLoad(service: service, account: account) {
            guard let identity = decode(data) else {
                Log.error("[security] Keychain のアイデンティティが壊れています")
                return nil
            }
            Log.info("[security] アイデンティティ読込 ID="
                + "\(identity.deviceId.prefix(8))… ペアリング済み"
                + "\(identity.peerCount)台")
            return identity
        }
        guard let (certPem, keyPem) = generateDtlsCertificate() else {
            Log.error("[security] DTLS証明書生成失敗")
            return nil
        }
        let identity = DeviceIdentity(
            signingKey: P256.Signing.PrivateKey(),
            dtlsCertPem: certPem, dtlsKeyPem: keyPem, peers: [])
        guard save(identity) else {
            Log.error("[security] Keychain 保存失敗")
            return nil
        }
        Log.info("[security] アイデンティティ新規生成 ID="
            + "\(identity.deviceId.prefix(8))…")
        return identity
    }

    @discardableResult
    static func save(_ identity: DeviceIdentity) -> Bool {
        guard let data = try? JSONSerialization.data(
            withJSONObject: identity.storedJson)
        else { return false }
        return keychainSave(service: service, account: account, data: data)
    }

    private static func decode(_ data: Data) -> DeviceIdentity? {
        guard let object = try? JSONSerialization.jsonObject(with: data),
              let json = object as? [String: Any],
              let signingKeyBase64 = json["signingKey"] as? String,
              let signingKeyData = Data(base64Encoded: signingKeyBase64),
              let signingKey = try? P256.Signing.PrivateKey(
                  rawRepresentation: signingKeyData),
              let certPem = json["dtlsCertPem"] as? String,
              let keyPem = json["dtlsKeyPem"] as? String
        else { return nil }
        var peers: [PairedPeer] = []
        for element in (json["peers"] as? [[String: Any]]) ?? [] {
            guard let deviceId = element["deviceId"] as? String,
                  let publicKey = element["publicKey"] as? String
            else { continue }
            peers.append(PairedPeer(
                deviceId: deviceId,
                name: element["name"] as? String ?? "",
                publicKey: publicKey,
                dtlsFingerprint: element["dtlsFingerprint"] as? String))
        }
        return DeviceIdentity(
            signingKey: signingKey, dtlsCertPem: certPem,
            dtlsKeyPem: keyPem, peers: peers)
    }

    // MARK: - Keychain

    static func keychainLoad(service: String, account: String) -> Data? {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: account,
            kSecReturnData as String: true,
            kSecMatchLimit as String: kSecMatchLimitOne,
        ]
        var result: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        guard status == errSecSuccess else {
            if status != errSecItemNotFound {
                Log.error("[security] Keychain 読込失敗 status=\(status)")
            }
            return nil
        }
        return result as? Data
    }

    @discardableResult
    static func keychainSave(service: String, account: String, data: Data) -> Bool {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: account,
        ]
        let attributes: [String: Any] = [
            kSecValueData as String: data,
            kSecAttrAccessible as String:
                kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly,
        ]
        var status = SecItemUpdate(
            query as CFDictionary, attributes as CFDictionary)
        if status == errSecItemNotFound {
            var add = query
            add.merge(attributes) { _, new in new }
            status = SecItemAdd(add as CFDictionary, nil)
        }
        if status != errSecSuccess {
            Log.error("[security] Keychain 保存失敗 status=\(status)")
        }
        return status == errSecSuccess
    }

    @discardableResult
    static func keychainDelete(service: String, account: String) -> Bool {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: account,
        ]
        let status = SecItemDelete(query as CFDictionary)
        return status == errSecSuccess || status == errSecItemNotFound
    }

    // MARK: - DTLS 証明書生成

    /// /usr/bin/openssl で自己署名 EC P-256 証明書（10年）を生成する。
    static func generateDtlsCertificate() -> (certPem: String, keyPem: String)? {
        let dir = FileManager.default.temporaryDirectory
            .appendingPathComponent(
                "deskbridge-dtls-\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: dir) }
        do {
            try FileManager.default.createDirectory(
                at: dir, withIntermediateDirectories: true,
                attributes: [.posixPermissions: 0o700])
        } catch {
            return nil
        }
        let certPath = dir.appendingPathComponent("cert.pem").path
        let keyPath = dir.appendingPathComponent("key.pem").path
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/usr/bin/openssl")
        process.arguments = [
            "req", "-x509", "-newkey", "ec",
            "-pkeyopt", "ec_paramgen_curve:prime256v1",
            "-nodes", "-keyout", keyPath, "-out", certPath,
            "-days", "3650", "-subj", "/CN=DeskBridge",
        ]
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
        do {
            try process.run()
            process.waitUntilExit()
        } catch {
            return nil
        }
        guard process.terminationStatus == 0,
              let certPem = try? String(
                  contentsOfFile: certPath, encoding: .utf8),
              let keyPem = try? String(
                  contentsOfFile: keyPath, encoding: .utf8),
              certPem.contains("BEGIN CERTIFICATE"),
              keyPem.contains("PRIVATE KEY")
        else { return nil }
        return (certPem, keyPem)
    }
}
