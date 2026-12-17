import Darwin
import Foundation

/// LAN 発見: UDP 47101 ブロードキャスト応答と Bonjour/mDNS 公開の併用。
///
/// UDP 要求 (Windows -> Mac, ブロードキャスト/ユニキャスト):
///   {"type":"discover","protocol":1}
/// UDP 応答 (Mac -> Windows, ユニキャスト):
///   {"type":"announce","name":"<コンピュータ名>","tcpPort":47100,
///    "version":"0.1.0","protocol":1,"address":"<MacのLAN IP>"}
/// Windows は応答の送信元アドレス (または address) の tcpPort へ接続する。
///
/// あわせて NetService で _deskbridge._tcp (ポート = シグナリング、
/// TXT に name/version/protocol) を公開する。ブロードキャストが AP に
/// フィルタされる環境でも mDNS マルチキャストは通ることが多く、
/// どちらか一方で windows の一覧に出るようにする。
final class DiscoveryService {
    private var socketFd: Int32 = -1
    private var thread: Thread?
    private let lock = NSLock()
    private var running = false
    private var bonjourService: NetService?
    private let bonjourDelegate = BonjourDelegate()

    func start() {
        lock.lock()
        defer { lock.unlock() }
        guard !running else { return }
        publishBonjourLocked()

        let fd = socket(AF_INET, SOCK_DGRAM, 0)
        guard fd >= 0 else {
            Log.error("[discovery] socket 作成失敗 errno=\(errno)")
            return
        }
        var reuse: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &reuse,
                   socklen_t(MemoryLayout<Int32>.size))
        var addr = sockaddr_in()
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = AgentConfig.discoveryPort.bigEndian
        addr.sin_addr.s_addr = INADDR_ANY.bigEndian
        let bound = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        guard bound == 0 else {
            Log.error("[discovery] UDP \(AgentConfig.discoveryPort) bind 失敗 "
                + "errno=\(errno) (既に起動中?)")
            close(fd)
            return
        }
        socketFd = fd
        running = true
        Log.info("[discovery] UDP \(AgentConfig.discoveryPort) で発見待受開始")

        let thread = Thread { [weak self] in self?.receiveLoop(fd: fd) }
        thread.name = "deskbridge.discovery"
        thread.start()
        self.thread = thread
    }

    func stop() {
        lock.lock()
        running = false
        let fd = socketFd
        socketFd = -1
        let service = bonjourService
        bonjourService = nil
        lock.unlock()
        if fd >= 0 { close(fd) }
        if let service {
            // NetService はメイン RunLoop に載せているため停止もメインで
            DispatchQueue.main.async {
                service.stop()
                service.remove(from: .main, forMode: .common)
            }
        }
    }

    /// Bonjour 公開を開始する (lock 保持中に呼ぶ)。
    /// LAN IP 変化時の張り直し (stop -> start) でも再公開される。
    private func publishBonjourLocked() {
        guard bonjourService == nil else { return }
        let service = NetService(
            domain: "local.",
            type: AgentConfig.bonjourServiceType + ".",
            name: AgentConfig.displayName,
            port: Int32(AgentConfig.signalingPort))
        service.delegate = bonjourDelegate
        service.setTXTRecord(NetService.data(fromTXTRecord: [
            "name": Data(AgentConfig.displayName.utf8),
            "version": Data(AgentConfig.version.utf8),
            "protocol": Data(String(AgentConfig.protocolVersion).utf8),
        ]))
        bonjourService = service
        DispatchQueue.main.async {
            service.schedule(in: .main, forMode: .common)
            service.publish()
        }
        Log.info("[discovery] Bonjour 公開開始 "
            + "\(AgentConfig.bonjourServiceType) name=\(AgentConfig.displayName) "
            + "port=\(AgentConfig.signalingPort)")
    }

    private func receiveLoop(fd: Int32) {
        var buffer = [UInt8](repeating: 0, count: 4096)
        while true {
            var peer = sockaddr_in()
            var peerLen = socklen_t(MemoryLayout<sockaddr_in>.size)
            let received = withUnsafeMutablePointer(to: &peer) { peerPtr in
                peerPtr.withMemoryRebound(to: sockaddr.self, capacity: 1) { peerSock in
                    buffer.withUnsafeMutableBytes { raw in
                        recvfrom(fd, raw.baseAddress, raw.count, 0, peerSock, &peerLen)
                    }
                }
            }
            lock.lock()
            let isRunning = running
            lock.unlock()
            guard isRunning else { return }
            guard received > 0 else {
                if errno == EINTR { continue }
                Log.error("[discovery] recvfrom 失敗 errno=\(errno)")
                return
            }

            let peerIp = String(cString: inet_ntoa(peer.sin_addr))
            let data = Data(buffer[0..<received])
            guard let object = try? JSONSerialization.jsonObject(with: data),
                  let json = object as? [String: Any],
                  json["type"] as? String == "discover"
            else {
                Log.info("[discovery] 不明なデータグラムを無視 from=\(peerIp) "
                    + "bytes=\(received)")
                continue
            }
            guard LANAddress.isLANPeer(peerIp) else {
                Log.error("[discovery] LAN 外からの発見要求を拒否 from=\(peerIp)")
                continue
            }

            var announce: [String: Any] = [
                "type": "announce",
                "name": AgentConfig.displayName,
                "tcpPort": Int(AgentConfig.signalingPort),
                "version": AgentConfig.version,
                "protocol": AgentConfig.protocolVersion,
            ]
            if let lanIp = LANAddress.detect() {
                announce["address"] = lanIp
            }
            guard let payload = try? JSONSerialization.data(withJSONObject: announce)
            else { continue }
            let sent = withUnsafePointer(to: &peer) { peerPtr in
                peerPtr.withMemoryRebound(to: sockaddr.self, capacity: 1) { peerSock in
                    payload.withUnsafeBytes { raw in
                        sendto(fd, raw.baseAddress, raw.count, 0, peerSock, peerLen)
                    }
                }
            }
            Log.info("[discovery] announce 送信 to=\(peerIp) bytes=\(sent) "
                + "name=\(AgentConfig.displayName) tcpPort=\(AgentConfig.signalingPort)")
        }
    }
}

/// Bonjour 公開結果のログ用デリゲート (メイン RunLoop 上で呼ばれる)。
private final class BonjourDelegate: NSObject, NetServiceDelegate {
    func netServiceDidPublish(_ sender: NetService) {
        Log.info("[discovery] Bonjour 公開成功 name=\(sender.name) "
            + "type=\(sender.type) port=\(sender.port)")
    }

    func netService(
        _ sender: NetService, didNotPublish errorDict: [String: NSNumber]
    ) {
        Log.error("[discovery] Bonjour 公開失敗 name=\(sender.name) "
            + "error=\(errorDict)")
    }
}
