import Darwin
import Foundation

/// TCP シグナリング接続 1 本。フレーミングは両方向共通:
///   [4 バイト ビッグエンディアン長][UTF-8 JSON]
/// JSON はオブジェクトで、必ず "type" 文字列を持つ (仕様は mac/README.md)。
final class SignalingConnection {
    let peerIp: String
    private let fd: Int32
    private let sendLock = NSLock()
    private let stateLock = NSLock()
    private var closed = false

    init(fd: Int32, peerIp: String) {
        self.fd = fd
        self.peerIp = peerIp
        var noDelay: Int32 = 1
        setsockopt(fd, IPPROTO_TCP, TCP_NODELAY, &noDelay,
                   socklen_t(MemoryLayout<Int32>.size))
    }

    @discardableResult
    func send(_ object: [String: Any]) -> Bool {
        guard let payload = try? JSONSerialization.data(withJSONObject: object)
        else { return false }
        var frame = Data()
        var length = UInt32(payload.count).bigEndian
        withUnsafeBytes(of: &length) { frame.append(contentsOf: $0) }
        frame.append(payload)

        sendLock.lock()
        defer { sendLock.unlock() }
        stateLock.lock()
        let isClosed = closed
        stateLock.unlock()
        guard !isClosed else { return false }

        var sent = 0
        while sent < frame.count {
            let result = frame.withUnsafeBytes { raw in
                write(fd, raw.baseAddress! + sent, frame.count - sent)
            }
            if result <= 0 {
                if errno == EINTR { continue }
                Log.error("[signaling] 送信失敗 to=\(peerIp) errno=\(errno)")
                return false
            }
            sent += result
        }
        return true
    }

    /// 次のメッセージを読む。切断・エラー・不正フレームで nil。
    /// timeoutSeconds を指定すると、その時間内に届かなければ nil
    /// (呼び出し側は切断と区別できないため、交渉フェーズ専用)。
    func receive(timeoutSeconds: Int? = nil) -> [String: Any]? {
        if let timeoutSeconds {
            var timeout = timeval(tv_sec: timeoutSeconds, tv_usec: 0)
            setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout,
                       socklen_t(MemoryLayout<timeval>.size))
        } else {
            var timeout = timeval(tv_sec: 0, tv_usec: 0)
            setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout,
                       socklen_t(MemoryLayout<timeval>.size))
        }
        var header = [UInt8](repeating: 0, count: 4)
        guard readExact(&header, count: 4) else { return nil }
        let length = Int(UInt32(bigEndian:
            header.withUnsafeBytes { $0.load(as: UInt32.self) }))
        // SDP でも数十 KB。異常な長さは切断する。
        guard length > 0, length <= 1_048_576 else {
            Log.error("[signaling] 不正なフレーム長 \(length) from=\(peerIp)")
            return nil
        }
        var payload = [UInt8](repeating: 0, count: length)
        guard readExact(&payload, count: length) else { return nil }
        guard let object = try? JSONSerialization.jsonObject(with: Data(payload)),
              let json = object as? [String: Any]
        else {
            Log.error("[signaling] JSON として読めないフレーム from=\(peerIp)")
            return nil
        }
        return json
    }

    private func readExact(_ buffer: inout [UInt8], count: Int) -> Bool {
        var got = 0
        while got < count {
            let result = buffer.withUnsafeMutableBytes { raw in
                read(fd, raw.baseAddress! + got, count - got)
            }
            if result == 0 { return false }  // 相手が閉じた
            if result < 0 {
                if errno == EINTR { continue }
                return false
            }
            got += result
        }
        return true
    }

    func close() {
        stateLock.lock()
        if closed {
            stateLock.unlock()
            return
        }
        closed = true
        stateLock.unlock()
        // ブロッキング read 中のスレッドを起こすため shutdown してから閉じる。
        shutdown(fd, SHUT_RDWR)
        Darwin.close(fd)
    }
}

/// TCP 47100 待受。接続ごとにハンドラを別スレッドで呼ぶ。
/// 同時 1 セッション制限と LAN 内判定はハンドラ側 (Agent) が行うが、
/// LAN 外はここでも即座に拒否してログに残す。
final class SignalingServer {
    var onConnection: ((SignalingConnection) -> Void)?

    private var listenFd: Int32 = -1
    private let lock = NSLock()
    private var running = false

    func start() {
        lock.lock()
        defer { lock.unlock() }
        guard !running else { return }

        let fd = socket(AF_INET, SOCK_STREAM, 0)
        guard fd >= 0 else {
            Log.error("[signaling] socket 作成失敗 errno=\(errno)")
            return
        }
        var reuse: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &reuse,
                   socklen_t(MemoryLayout<Int32>.size))
        var addr = sockaddr_in()
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = AgentConfig.signalingPort.bigEndian
        addr.sin_addr.s_addr = INADDR_ANY.bigEndian
        let bound = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        guard bound == 0, listen(fd, 4) == 0 else {
            Log.error("[signaling] TCP \(AgentConfig.signalingPort) 待受失敗 "
                + "errno=\(errno) (既に起動中?)")
            close(fd)
            return
        }
        listenFd = fd
        running = true
        Log.info("[signaling] TCP \(AgentConfig.signalingPort) で待受開始")

        let thread = Thread { [weak self] in self?.acceptLoop(fd: fd) }
        thread.name = "deskbridge.signaling-accept"
        thread.start()
    }

    func stop() {
        lock.lock()
        running = false
        let fd = listenFd
        listenFd = -1
        lock.unlock()
        if fd >= 0 {
            shutdown(fd, SHUT_RDWR)
            close(fd)
        }
    }

    private func acceptLoop(fd: Int32) {
        while true {
            var peer = sockaddr_in()
            var peerLen = socklen_t(MemoryLayout<sockaddr_in>.size)
            let clientFd = withUnsafeMutablePointer(to: &peer) { peerPtr in
                peerPtr.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    accept(fd, $0, &peerLen)
                }
            }
            lock.lock()
            let isRunning = running
            lock.unlock()
            guard isRunning else { return }
            guard clientFd >= 0 else {
                if errno == EINTR { continue }
                Log.error("[signaling] accept 失敗 errno=\(errno)")
                return
            }
            let peerIp = String(cString: inet_ntoa(peer.sin_addr))
            let peerPort = UInt16(bigEndian: peer.sin_port)
            // LAN 内からの接続のみ受け付け、必ずログに残す。認証は Agent (M3)。
            guard LANAddress.isLANPeer(peerIp) else {
                Log.error("[signaling] LAN 外からの接続を拒否 from=\(peerIp):\(peerPort)")
                close(clientFd)
                continue
            }
            Log.info("[signaling] 接続受付 from=\(peerIp):\(peerPort) (LAN 内として許可)")
            let connection = SignalingConnection(fd: clientFd, peerIp: peerIp)
            let thread = Thread { [weak self] in
                self?.onConnection?(connection)
            }
            thread.name = "deskbridge.signaling-session"
            thread.start()
        }
    }
}
