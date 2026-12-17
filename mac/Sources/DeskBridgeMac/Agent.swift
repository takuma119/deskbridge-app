import Foundation
import Network

/// エージェント本体: 発見・シグナリング待受と、1 セッション分の
/// キャプチャ -> エンコード -> 送信パイプラインを束ねる。
///
/// セッション手順 (Windows 側が合わせる契約。詳細は mac/README.md):
///   1. Windows が TCP 47100 へ接続し署名付き hello を送る (M3)
///   2. ペアリング済みなら Mac が署名付き hello を返す。
///      未ペアリングなら PIN を画面表示し pairing-required を送り、
///      Windows の PIN 証明を検証してから paired を返す
///   3. Mac が署名付き offer (ICE 候補埋め込み) を送る
///   4. Windows が署名付き answer を返す (DTLSフィンガープリント照合)
///   5. WebRTC 接続後、Mac がキャプチャを開始して映像を送る
///   6. どちらかが bye を送るか TCP を閉じるとセッション終了
/// 未ペアリング・署名不正・フィンガープリント不一致は拒否する。
final class Agent {
    enum Status: Equatable {
        case waiting
        case negotiating(peer: String)
        case streaming(peer: String)
        case error(String)

        var label: String {
            switch self {
            case .waiting: return "待受中"
            case .negotiating(let peer): return "接続中: \(peer)"
            case .streaming(let peer): return "配信中: \(peer)"
            case .error(let message): return "エラー: \(message)"
            }
        }
    }

    var onStatusChange: ((Status) -> Void)?
    /// ペアリングPIN表示要求 (PIN, 相手名)。UI側で画面表示する。
    var onPairingPin: ((String, String) -> Void)?
    /// ペアリング終了（成功・失敗・タイムアウト）でPIN表示を消す。
    var onPairingFinished: (() -> Void)?
    /// 長期アイデンティティ (M3)。読込失敗時は接続を全て拒否する。
    private(set) var identity: DeviceIdentity?
    /// ペアリング失敗直後の再試行クールダウン用。
    private var lastPairingFailure: Date?

    private let discovery = DiscoveryService()
    private let signaling = SignalingServer()
    /// LAN IP変化（Wi-Fi切断・再接続、DHCP変更）の検知用。
    private let pathMonitor = NWPathMonitor()
    private var lastKnownLanIp: String?
    /// 入力注入 (M2)。セッション接続で begin、切断で全解放して end。
    let inputInjector = InputInjector()
    /// クリップボード同期（段階A）。セッション接続で attach、切断で detach。
    let clipboardSync = ClipboardSync()

    private let lock = NSLock()
    private var status: Status = .waiting
    private var activeConnection: SignalingConnection?
    private var peer: PeerSession?
    private var capture: ScreenCapture?
    private var encoder: VideoEncoder?
    private var audioEncoder: AudioEncoder?
    private var peerName = ""
    private var lastKeyframeRequestUs: Int64 = 0
    /// パイプライン世代。作り直しのたびに進め、旧キャプチャから
    /// 遅れて届くエラー/フレームで現行セッションを落とさない。
    private var pipelineGeneration = 0
    /// キャプチャエラー後の再構成試行回数。フレームが流れれば戻す。
    private var captureRestartAttempts = 0
    /// stop+start の組を直列化する (表示先切替とエラー再開の競合防止)。
    private let pipelineTransitionLock = NSLock()

    // 統計ウィンドウ (5 秒ごとに集計してリセット)
    private var statsTimer: DispatchSourceTimer?
    private var windowFrames = 0
    private var windowBytes = 0
    private var windowEncodeMs: [Double] = []
    private var windowStartedUs: Int64 = 0
    private(set) var lastStatsLine = ""
    /// 適応ビットレート制御（M4）。receiver-stats で駆動する。
    private var adaptive = AdaptiveBitrateController()
    /// fps段階のフレーム間引き用（最後にエンコーダへ渡したPTS）。
    private var lastForwardedPtsUs: Int64 = 0

    func start() {
        ClamshellManager.shared.onDisplayEnvironmentChanged = { [weak self] in
            self?.handleDisplayEnvironmentChanged()
        }
        ClamshellManager.shared.applySetting()
        identity = IdentityStore.loadOrCreate()
        if identity == nil {
            setStatus(.error("アイデンティティ読込失敗（Keychain確認）"))
        }
        discovery.start()
        signaling.onConnection = { [weak self] connection in
            self?.handleConnection(connection)
        }
        signaling.start()
        lastKnownLanIp = LANAddress.detect()
        pathMonitor.pathUpdateHandler = { [weak self] _ in
            self?.handleNetworkPathChanged()
        }
        pathMonitor.start(queue: DispatchQueue(label: "deskbridge.path-monitor"))
        setStatus(.waiting)
        Log.info("[input] アクセシビリティ許可: "
            + InputInjector.accessibilityStatusLabel)
        Log.info("[agent] 起動 name=\(AgentConfig.displayName) "
            + "version=\(AgentConfig.version) 解像度=\(AgentConfig.resolution.label) "
            + "LAN IP=\(LANAddress.detect() ?? "不明")")
    }

    /// LAN IPが変わったら待受を張り直す。ソケット自体はINADDR_ANYだが、
    /// Wi-Fi切断→再接続で古い待受が応答しなくなる場合や、announceの
    /// addressが古いままになる場合に備え、発見・シグナリングを再起動する。
    private func handleNetworkPathChanged() {
        // 経路確定直後はIP取得が間に合わないことがあるため少し待つ
        DispatchQueue.global().asyncAfter(deadline: .now() + 1.0) { [weak self] in
            guard let self else { return }
            let current = LANAddress.detect()
            self.lock.lock()
            let previous = self.lastKnownLanIp
            if current != previous {
                self.lastKnownLanIp = current
            }
            self.lock.unlock()
            guard current != previous else { return }
            Log.info("[agent] LAN IP変化 \(previous ?? "なし") -> "
                + "\(current ?? "なし")。待受を張り直す")
            self.discovery.stop()
            self.signaling.stop()
            // close直後の再bind競合を避ける
            Thread.sleep(forTimeInterval: 0.3)
            self.discovery.start()
            self.signaling.start()
        }
    }

    func stop() {
        pathMonitor.cancel()
        clipboardSync.detach()
        inputInjector.endSession(reason: "エージェント停止")
        discovery.stop()
        signaling.stop()
        lock.lock()
        let connection = activeConnection
        lock.unlock()
        connection?.close()
        stopPipeline()
        lock.lock()
        let peer = self.peer
        self.peer = nil
        lock.unlock()
        peer?.close()
    }

    var currentStatus: Status {
        lock.lock()
        defer { lock.unlock() }
        return status
    }

    private func setStatus(_ newStatus: Status) {
        lock.lock()
        status = newStatus
        lock.unlock()
        Log.info("[agent] 状態: \(newStatus.label)")
        DispatchQueue.main.async { [weak self] in
            self?.onStatusChange?(newStatus)
        }
    }

    /// クラムシェル対応のオン/オフ (メニューから、DESIGN §16)。
    func setClamshellEnabled(_ enabled: Bool) {
        AgentConfig.clamshellEnabled = enabled
        Log.info("[agent] クラムシェル対応: \(enabled ? "オン" : "オフ")"
            + " (電源接続が前提)")
        ClamshellManager.shared.applySetting()
    }

    /// ペアリング解除（メニューから）。次回接続でPINペアリングからやり直す。
    func resetPairing() {
        identity?.removeAllPeers()
        Log.info("[security] ペアリングを全て解除しました")
    }

    var pairedPeerCount: Int { identity?.peerCount ?? 0 }

    /// 蓋開閉・ディスプレイ増減で表示先が変わり得るため、
    /// 配信中ならキャプチャを作り直し、入力座標の対象も更新する。
    private func handleDisplayEnvironmentChanged() {
        inputInjector.refreshTargetDisplayForEnvironmentChange()
        lock.lock()
        let isStreaming = capture != nil
        lock.unlock()
        guard isStreaming else { return }
        Log.info("[agent] ディスプレイ構成変化。キャプチャを再構成")
        pipelineTransitionLock.lock()
        stopPipeline()
        startPipeline()
        pipelineTransitionLock.unlock()
    }

    /// 解像度切替 (メニューから)。配信中ならパイプラインを作り直し、
    /// control チャネルで相手へ通知する (SPS でも伝わるが明示する)。
    func setResolution(_ resolution: AgentConfig.Resolution) {
        AgentConfig.resolution = resolution
        Log.info("[agent] 解像度設定: \(resolution.label)")
        lock.lock()
        let isStreaming = capture != nil
        let peer = self.peer
        lock.unlock()
        guard isStreaming else { return }
        pipelineTransitionLock.lock()
        stopPipeline()
        startPipeline()
        pipelineTransitionLock.unlock()
        peer?.sendControl([
            "type": "video-config",
            "width": resolution.width,
            "height": resolution.height,
            "fps": AgentConfig.fps,
        ])
    }

    // MARK: - セッション

    private func handleConnection(_ connection: SignalingConnection) {
        // 同時 1 セッションのみ (DESIGN §5.2)。
        lock.lock()
        if activeConnection != nil {
            lock.unlock()
            Log.error("[agent] セッション使用中のため接続を拒否 from=\(connection.peerIp)")
            connection.send(["type": "error", "message": "busy"])
            connection.close()
            return
        }
        activeConnection = connection
        lock.unlock()
        defer { teardown(connection: connection) }

        setStatus(.negotiating(peer: connection.peerIp))

        guard let identity else {
            Log.error("[security] アイデンティティなしのため接続を拒否")
            connection.send([
                "type": "error", "message": "identity unavailable"])
            return
        }

        // --- M3 認証: 署名付き hello ---
        guard let hello = connection.receive(timeoutSeconds: 10),
              hello["type"] as? String == "hello",
              let winDeviceId = hello["deviceId"] as? String,
              let winPublicKey = hello["publicKey"] as? String,
              let winNonce = hello["nonce"] as? String
        else {
            Log.error("[security] 認証情報のない hello を拒否 "
                + "from=\(connection.peerIp)（旧版クライアント？）")
            connection.send([
                "type": "error",
                "message": "pairing required: update client"])
            return
        }
        let remoteName = hello["name"] as? String ?? "(不明)"
        guard SecurityProtocol.deriveDeviceId(
                publicKeyBase64: winPublicKey) == winDeviceId,
              SecurityProtocol.verify(
                publicKeyBase64: winPublicKey,
                canonical: SecurityProtocol.canonicalHello(
                    deviceId: winDeviceId, nonce: winNonce,
                    publicKey: winPublicKey),
                signatureBase64: hello["signature"] as? String)
        else {
            Log.error("[security] hello 署名検証失敗のため拒否 "
                + "from=\(connection.peerIp) name=\(remoteName)")
            connection.send([
                "type": "error", "message": "signature verification failed"])
            return
        }
        lock.lock()
        peerName = remoteName
        lock.unlock()
        let macNonce = SecurityProtocol.newNonce()
        var peer = identity.findPeer(deviceId: winDeviceId)
        var justPaired = false

        if let known = peer {
            guard known.publicKey == winPublicKey else {
                Log.error("[security] ペアリング済みIDと公開鍵不一致のため拒否 "
                    + "from=\(connection.peerIp)")
                connection.send([
                    "type": "error", "message": "public key mismatch"])
                return
            }
            Log.info("[security] ペアリング済み接続を許可 name=\(remoteName) "
                + "ID=\(winDeviceId.prefix(8))…")
            let resolution = AgentConfig.resolution
            connection.send([
                "type": "hello",
                "name": AgentConfig.displayName,
                "version": AgentConfig.version,
                "protocol": AgentConfig.protocolVersion,
                "width": resolution.width,
                "height": resolution.height,
                "fps": AgentConfig.fps,
                "deviceId": identity.deviceId,
                "publicKey": identity.publicKeyBase64,
                "nonce": macNonce,
                "signature": identity.sign(
                    SecurityProtocol.canonicalHelloReply(
                        type: "hello", macDeviceId: identity.deviceId,
                        winNonce: winNonce, macNonce: macNonce,
                        macPublicKey: identity.publicKeyBase64)) ?? "",
            ])
        } else {
            // --- 未ペアリング: PINペアリング ---
            lock.lock()
            let cooldown = lastPairingFailure.map {
                Date().timeIntervalSince($0) < 5
            } ?? false
            lock.unlock()
            guard !cooldown else {
                Log.error("[security] ペアリング失敗直後のため一時拒否 "
                    + "from=\(connection.peerIp)")
                connection.send([
                    "type": "error", "message": "pairing cooldown"])
                return
            }
            let pin = SecurityProtocol.generatePin()
            Log.info("[security] 未ペアリング接続 name=\(remoteName) "
                + "ID=\(winDeviceId.prefix(8))… PINを表示")
            DispatchQueue.main.async { [weak self] in
                self?.onPairingPin?(pin, remoteName)
            }
            defer {
                DispatchQueue.main.async { [weak self] in
                    self?.onPairingFinished?()
                }
            }
            connection.send([
                "type": "pairing-required",
                "name": AgentConfig.displayName,
                "version": AgentConfig.version,
                "protocol": AgentConfig.protocolVersion,
                "deviceId": identity.deviceId,
                "publicKey": identity.publicKeyBase64,
                "nonce": macNonce,
                "signature": identity.sign(
                    SecurityProtocol.canonicalHelloReply(
                        type: "pairing-required",
                        macDeviceId: identity.deviceId,
                        winNonce: winNonce, macNonce: macNonce,
                        macPublicKey: identity.publicKeyBase64)) ?? "",
            ])
            var attempts = 0
            var paired = false
            while attempts < 3 && !paired {
                guard let message = connection.receive(timeoutSeconds: 90),
                      message["type"] as? String == "pair"
                else {
                    Log.error("[security] ペアリング応答なし/不正のため拒否 "
                        + "from=\(connection.peerIp)")
                    connection.send([
                        "type": "error", "message": "pairing timeout"])
                    return
                }
                attempts += 1
                if SecurityProtocol.verifyPinProof(
                    pin: pin, winNonce: winNonce, macNonce: macNonce,
                    winPublicKey: winPublicKey,
                    macPublicKey: identity.publicKeyBase64,
                    proof: message["pinProof"] as? String) {
                    paired = true
                } else {
                    Log.error("[security] PIN証明不一致 "
                        + "(試行\(attempts)/3) from=\(connection.peerIp)")
                    connection.send([
                        "type": "pairing-failed",
                        "name": AgentConfig.displayName,
                    ])
                }
            }
            guard paired else {
                lock.lock()
                lastPairingFailure = Date()
                lock.unlock()
                Log.error("[security] ペアリング失敗（試行上限）のため拒否 "
                    + "from=\(connection.peerIp)")
                connection.send([
                    "type": "error", "message": "pairing failed"])
                return
            }
            let newPeer = PairedPeer(
                deviceId: winDeviceId, name: remoteName,
                publicKey: winPublicKey, dtlsFingerprint: nil)
            identity.upsertPeer(newPeer)
            peer = newPeer
            justPaired = true
            Log.info("[security] ペアリング完了 name=\(remoteName) "
                + "ID=\(winDeviceId.prefix(8))…")
            connection.send([
                "type": "paired",
                "name": AgentConfig.displayName,
                "signature": identity.sign(
                    SecurityProtocol.canonicalPaired(
                        macDeviceId: identity.deviceId,
                        winDeviceId: winDeviceId,
                        winNonce: winNonce, macNonce: macNonce)) ?? "",
            ])
        }
        guard let peer else { return }

        let peerSession = PeerSession()
        peerSession.onStateChange = { [weak self] state in
            self?.handlePeerState(state, connection: connection)
        }
        peerSession.onKeyframeRequested = { [weak self] in
            self?.requestKeyframe(reason: "PLI")
        }
        peerSession.onControlMessage = { [weak self] text in
            self?.handleControlMessage(text)
        }
        peerSession.onHeartbeat = { [weak self] in
            self?.inputInjector.noteHeartbeat()
        }
        peerSession.onInputEvent = { [weak self] data in
            self?.inputInjector.handle(data)
        }
        peerSession.onInputMove = { [weak self] data in
            self?.inputInjector.handle(data)
        }
        clipboardSync.attach(peer: peerSession)
        lock.lock()
        self.peer = peerSession
        lock.unlock()

        guard let dtls = identity.materializeDtlsPem(),
              peerSession.start(
                bindAddress: LANAddress.detect(),
                certPath: dtls.certPath, keyPath: dtls.keyPath),
              let offer = peerSession.makeOffer()
        else {
            connection.send(["type": "error", "message": "peer setup failed"])
            return
        }
        guard connection.send([
            "type": "offer",
            "sdp": offer,
            "signature": identity.sign(
                SecurityProtocol.canonicalDescription(
                    type: "offer", senderDeviceId: identity.deviceId,
                    winNonce: winNonce, macNonce: macNonce, sdp: offer)) ?? "",
        ]) else { return }
        Log.info("[agent] offer 送信 to=\(connection.peerIp)")

        // 交渉〜セッション中のシグナリング受信ループ。
        // answer 前は 15 秒タイムアウト、接続後は無期限 (bye/切断で終了)。
        // answer/candidate は署名検証し、answer のフィンガープリントを照合する。
        var answered = false
        while true {
            guard let message = connection.receive(
                timeoutSeconds: answered ? nil : 15)
            else {
                Log.info("[agent] シグナリング終了 from=\(connection.peerIp) "
                    + "(answered=\(answered))")
                return
            }
            switch message["type"] as? String {
            case "answer":
                guard let sdp = message["sdp"] as? String else {
                    Log.error("[agent] sdp のない answer を無視")
                    continue
                }
                guard SecurityProtocol.verify(
                    publicKeyBase64: peer.publicKey,
                    canonical: SecurityProtocol.canonicalDescription(
                        type: "answer", senderDeviceId: winDeviceId,
                        winNonce: winNonce, macNonce: macNonce, sdp: sdp),
                    signatureBase64: message["signature"] as? String)
                else {
                    Log.error("[security] answer 署名検証失敗のため切断 "
                        + "from=\(connection.peerIp)")
                    connection.send([
                        "type": "error",
                        "message": "signature verification failed"])
                    return
                }
                guard let fingerprint = SecurityProtocol
                    .extractFingerprint(sdp: sdp)
                else {
                    Log.error("[security] answer にフィンガープリントなし"
                        + "のため切断 from=\(connection.peerIp)")
                    connection.send([
                        "type": "error", "message": "fingerprint missing"])
                    return
                }
                if let pinned = peer.dtlsFingerprint {
                    guard pinned == fingerprint else {
                        Log.error("[security] DTLSフィンガープリント不一致"
                            + "のため切断 from=\(connection.peerIp)")
                        connection.send([
                            "type": "error",
                            "message": "fingerprint mismatch"])
                        return
                    }
                } else if justPaired {
                    var updated = peer
                    updated.dtlsFingerprint = fingerprint
                    identity.upsertPeer(updated)
                    Log.info("[security] DTLSフィンガープリントを固定: "
                        + "\(fingerprint.prefix(16))…")
                } else {
                    Log.error("[security] フィンガープリント未固定のため切断")
                    connection.send([
                        "type": "error",
                        "message": "fingerprint not pinned"])
                    return
                }
                if peerSession.setRemoteAnswer(sdp) { answered = true }
            case "candidate":
                if let candidate = message["candidate"] as? String {
                    let mid = message["mid"] as? String
                    guard SecurityProtocol.verify(
                        publicKeyBase64: peer.publicKey,
                        canonical: SecurityProtocol.canonicalCandidate(
                            senderDeviceId: winDeviceId,
                            winNonce: winNonce, macNonce: macNonce,
                            mid: mid, candidate: candidate),
                        signatureBase64: message["signature"] as? String)
                    else {
                        Log.error("[security] candidate 署名検証失敗のため切断")
                        connection.send([
                            "type": "error",
                            "message": "signature verification failed"])
                        return
                    }
                    peerSession.addRemoteCandidate(candidate, mid: mid)
                }
            case "bye":
                Log.info("[agent] bye 受信 from=\(connection.peerIp)")
                return
            case "hello":
                Log.info("[agent] 再 hello を無視 from=\(connection.peerIp)")
            default:
                Log.info("[agent] 未知のシグナリング種別を無視: "
                    + "\(message["type"] ?? "?")")
            }
        }
    }

    private func handlePeerState(
        _ state: PeerSession.State, connection: SignalingConnection
    ) {
        switch state {
        case .connected:
            lock.lock()
            let name = peerName
            lock.unlock()
            setStatus(.streaming(peer: name.isEmpty ? connection.peerIp : name))
            inputInjector.beginSession()
            startPipeline()
            startStatsTimer()
        case .disconnected, .failed, .closed:
            // シグナリングを閉じて受信ループ側で一元的に後始末する。
            Log.info("[agent] PeerConnection \(state.rawValue) -> セッション終了")
            connection.close()
        case .connecting:
            break
        }
    }

    private func teardown(connection: SignalingConnection) {
        clipboardSync.detach()
        inputInjector.endSession(reason: "セッション終了")
        stopStatsTimer()
        stopPipeline()
        lock.lock()
        let peer = self.peer
        self.peer = nil
        if activeConnection === connection {
            activeConnection = nil
        }
        peerName = ""
        lock.unlock()
        peer?.close()
        connection.close()
        lock.lock()
        adaptive.reset()
        lock.unlock()
        setStatus(.waiting)
        Log.info("[agent] セッション終了 from=\(connection.peerIp)。待受に戻る")
    }

    // MARK: - パイプライン

    private func startPipeline() {
        lock.lock()
        pipelineGeneration += 1
        let generation = pipelineGeneration
        lock.unlock()
        let resolution = AgentConfig.resolution
        lock.lock()
        let startBitrate = adaptive.bitrateBps
        let startFps = adaptive.targetFps
        lastForwardedPtsUs = 0
        lock.unlock()
        let encoder: VideoEncoder
        do {
            encoder = try VideoEncoder(
                width: resolution.width, height: resolution.height,
                fps: startFps, bitrateBps: startBitrate)
        } catch {
            Log.error("[agent] エンコーダ作成失敗: \(error)")
            setStatus(.error("エンコーダ作成失敗"))
            return
        }
        encoder.onEncoded = { [weak self] frame in
            guard let self else { return }
            self.lock.lock()
            let peer = self.peer
            self.captureRestartAttempts = 0
            self.windowFrames += 1
            self.windowBytes += frame.data.count
            self.windowEncodeMs.append(frame.encodeMs)
            self.lock.unlock()
            peer?.sendVideoFrame(frame.data)
        }

        let capture = ScreenCapture(
            width: resolution.width, height: resolution.height,
            fps: AgentConfig.fps)
        capture.onFrame = { [weak self, weak encoder] pixelBuffer, ptsUs in
            guard let self, let encoder else { return }
            // 適応制御のfps段階で間引く（60fps時は全通し）
            self.lock.lock()
            let targetFps = self.adaptive.targetFps
            let intervalUs = Int64(1_000_000 / max(1, targetFps))
            let shouldForward = targetFps >= AgentConfig.fps
                || ptsUs - self.lastForwardedPtsUs >= intervalUs * 9 / 10
            if shouldForward { self.lastForwardedPtsUs = ptsUs }
            self.lock.unlock()
            if shouldForward {
                encoder.encode(pixelBuffer: pixelBuffer, ptsUs: ptsUs)
            }
        }
        // 音声: SCK システム音声 -> Opus -> 音声トラック
        let audioEncoder = AudioEncoder()
        if let audioEncoder {
            audioEncoder.onPacket = { [weak self] packet in
                self?.lock.lock()
                let peer = self?.peer
                self?.lock.unlock()
                peer?.sendAudioPacket(packet)
            }
            capture.onAudio = { [weak audioEncoder] samples in
                audioEncoder?.append(interleaved: samples)
            }
        } else {
            Log.error("[audio] Opus エンコーダ作成失敗。音声なしで続行")
        }
        capture.onError = { [weak self] message in
            self?.handleCaptureError(message, generation: generation)
        }

        lock.lock()
        self.encoder = encoder
        self.audioEncoder = audioEncoder
        self.capture = capture
        lock.unlock()
        capture.start()
    }

    private func stopPipeline() {
        lock.lock()
        pipelineGeneration += 1
        let capture = self.capture
        let encoder = self.encoder
        self.capture = nil
        self.encoder = nil
        self.audioEncoder = nil
        lock.unlock()
        capture?.stop()
        encoder?.invalidate()
    }

    /// キャプチャエラー。接続したまま蓋を閉じると、内蔵を掴んだ
    /// SCStream が対象ディスプレイ消失でエラー停止する。従来はこれを
    /// 致命的エラーとしてセッションごと切断していたため、表示先切替
    /// 通知 (集約で最大1.5秒) より先に切断が勝ち、「蓋を閉じた状態で
    /// 接続すれば使えるが、接続したまま閉じるとできない」状態だった。
    /// クラムシェル対応オンの間は切断せず、仮想ディスプレイで
    /// パイプラインを再構成して配信を続ける。再試行に上限を設け、
    /// 画面収録許可なし等の本当の致命的エラーでは従来どおり終了する。
    private func handleCaptureError(_ message: String, generation: Int) {
        lock.lock()
        let isCurrent = generation == pipelineGeneration
        let hasSession = activeConnection != nil
        let attempt = captureRestartAttempts + 1
        let shouldRestart = isCurrent && hasSession
            && AgentConfig.clamshellEnabled && attempt <= 8
        if shouldRestart {
            captureRestartAttempts = attempt
        }
        lock.unlock()
        guard isCurrent else {
            Log.info("[agent] 旧パイプラインのキャプチャエラーを無視: \(message)")
            return
        }
        if shouldRestart {
            Log.info("[agent] キャプチャエラー (\(message))。"
                + "切断せず表示先を切り替えて再開する (試行\(attempt)/8)")
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.7) { [weak self] in
                guard let self else { return }
                self.lock.lock()
                let stillCurrent = generation == self.pipelineGeneration
                    && self.activeConnection != nil
                self.lock.unlock()
                // 表示先切替通知側で既に再構成済みなら何もしない
                guard stillCurrent else { return }
                self.pipelineTransitionLock.lock()
                self.stopPipeline()
                self.startPipeline()
                self.pipelineTransitionLock.unlock()
            }
            return
        }
        setStatus(.error(message))
        lock.lock()
        let connection = activeConnection
        lock.unlock()
        connection?.send(["type": "error", "message": message])
        connection?.close()
    }

    /// IDR 要求。100ms に 1 回まで間引く (DESIGN §3.2)。
    /// windows側のframe_num欠番即時検知に合わせ、回復を速める。
    private func requestKeyframe(reason: String) {
        let now = MonotonicClock.nowUs()
        lock.lock()
        let elapsed = now - lastKeyframeRequestUs
        if elapsed >= 100_000 {
            lastKeyframeRequestUs = now
        }
        let encoder = self.encoder
        lock.unlock()
        guard elapsed >= 100_000 else {
            Log.info("[agent] IDR 要求を間引き (\(reason), 前回から\(elapsed / 1000)ms)")
            return
        }
        Log.info("[agent] IDR 要求 (\(reason))")
        encoder?.requestKeyframe()
    }

    private func handleControlMessage(_ text: String) {
        guard let data = text.data(using: .utf8),
              let object = try? JSONSerialization.jsonObject(with: data),
              let json = object as? [String: Any]
        else {
            Log.info("[agent] control: JSON でないメッセージを無視")
            return
        }
        switch json["type"] as? String {
        case "request-keyframe":
            requestKeyframe(reason: "control")
        case "receiver-stats":
            // 適応ビットレート制御の入力（M4、約1秒間隔）
            func intField(_ key: String) -> Int {
                (json[key] as? NSNumber)?.intValue ?? 0
            }
            let stats = ReceiverStats(
                receivedFrames: intField("receivedFrames"),
                droppedFrames: intField("droppedFrames"),
                staleFrames: intField("staleFrames"),
                idrWaitEntries: intField("idrWaitEntries"),
                jitterMs: (json["jitterMs"] as? NSNumber)?.doubleValue ?? 0)
            // 旧/新制御の切替（windowsツールバー「適応」、比較用）。
            // 未知・欠落（旧版windows）は現在のモードを維持する
            let requestedMode = (json["adaptiveMode"] as? String)
                .flatMap(AdaptiveMode.init(rawValue:))
            lock.lock()
            let modeChanged = requestedMode.map { adaptive.setMode($0) }
                ?? false
            let changed = adaptive.ingest(stats) || modeChanged
            let bitrate = adaptive.bitrateBps
            let targetFps = adaptive.targetFps
            let mode = adaptive.mode
            let pacingMbps = Double(adaptive.pacingTargetBps) / 1_000_000
            let encoder = self.encoder
            lock.unlock()
            if changed {
                encoder?.setBitrate(bitrate)
                encoder?.setFps(targetFps)
                Log.info("[adaptive] 目標[\(mode.label)] "
                    + "\(Double(bitrate) / 1_000_000)Mbps / \(targetFps)fps "
                    + "pacing目標\(pacingMbps)Mbps "
                    + "(受信\(stats.receivedFrames) drop\(stats.droppedFrames) "
                    + "期限切れ\(stats.staleFrames) IDR待ち\(stats.idrWaitEntries) "
                    + "jitter\(stats.jitterMs)ms)")
            }
            // 新制御: 目標変更直後とロス検知時にIDRを要求し、
            // 参照破損の崩れが残る時間を短くする（100ms間引きあり）。
            // 旧制御は比較のため従来どおり要求しない
            if mode == .quality,
               changed || AdaptiveBitrateController.hasLossSignal(stats) {
                requestKeyframe(reason: "adaptive")
            }
        case "set-resolution":
            // windows側UIの画素数選択 (1920×1200 / 2560×1600)。
            // 論理サイズ (UIの大きさ) は変えず、キャプチャ/エンコーダ
            // 解像度だけ追従させる。選択はUserDefaultsにも残る
            let width = (json["width"] as? NSNumber)?.intValue ?? 0
            let height = (json["height"] as? NSNumber)?.intValue ?? 0
            if let resolution = AgentConfig.resolutions.first(where: {
                $0.width == width && $0.height == height
            }) {
                if resolution != AgentConfig.resolution {
                    setResolution(resolution)
                }
            } else {
                Log.info("[agent] control: 未対応の解像度を無視 "
                    + "\(width)×\(height)")
            }
        default:
            Log.info("[agent] control: 未知の種別を無視 \(json["type"] ?? "?")")
        }
    }

    // MARK: - 統計

    private func startStatsTimer() {
        lock.lock()
        windowFrames = 0
        windowBytes = 0
        windowEncodeMs = []
        windowStartedUs = MonotonicClock.nowUs()
        lock.unlock()

        let timer = DispatchSource.makeTimerSource(
            queue: DispatchQueue.global(qos: .utility))
        timer.schedule(deadline: .now() + 5, repeating: .seconds(5))
        timer.setEventHandler { [weak self] in self?.emitStats() }
        timer.resume()
        lock.lock()
        statsTimer = timer
        lock.unlock()
    }

    private func stopStatsTimer() {
        lock.lock()
        let timer = statsTimer
        statsTimer = nil
        lock.unlock()
        timer?.cancel()
    }

    private func emitStats() {
        let now = MonotonicClock.nowUs()
        lock.lock()
        let frames = windowFrames
        let bytes = windowBytes
        let encodeMs = windowEncodeMs.sorted()
        let elapsed = Double(now - windowStartedUs) / 1_000_000
        windowFrames = 0
        windowBytes = 0
        windowEncodeMs = []
        windowStartedUs = now
        let peer = self.peer
        let capture = self.capture
        let encoder = self.encoder
        let targetBitrateMbps = Double(adaptive.bitrateBps) / 1_000_000
        let targetFps = adaptive.targetFps
        let adaptiveMode = adaptive.mode
        lock.unlock()
        guard elapsed > 0 else { return }

        let fps = Double(frames) / elapsed
        let mbps = Double(bytes) * 8 / elapsed / 1_000_000
        func percentile(_ fraction: Double) -> Double {
            guard !encodeMs.isEmpty else { return 0 }
            let index = min(
                encodeMs.count - 1,
                max(0, Int((Double(encodeMs.count) * fraction).rounded(.up)) - 1))
            return encodeMs[index]
        }
        let median = percentile(0.5)
        let p95 = percentile(0.95)
        let line = String(
            format: "[stats] fps=%.1f bitrate=%.2fMbps encodeMs 中央値=%.2f p95=%.2f",
            fps, mbps, median, p95)
            + " 処理中=\(encoder?.currentInFlight ?? 0) "
            + "キャプチャドロップ=\(capture?.droppedLatestCount ?? 0) IDR累計=\(encoder?.idrOutputCount ?? 0) "
            + "PLI累計=\(peer?.pliCount ?? 0) 送信エラー=\(peer?.sendErrorCount ?? 0) "
            + "音声パケット累計=\(peer?.sentAudioPackets ?? 0) "
            + "適応目標[\(adaptiveMode.label)]=\(targetBitrateMbps)Mbps/\(targetFps)fps "
            + inputInjector.statsSummary
        lock.lock()
        lastStatsLine = line
        lock.unlock()
        Log.info(line)
        peer?.sendControl([
            "type": "stats",
            "fps": (fps * 10).rounded() / 10,
            "bitrateMbps": (mbps * 100).rounded() / 100,
            "encodeMsMedian": (median * 100).rounded() / 100,
            "encodeMsP95": (p95 * 100).rounded() / 100,
            "targetBitrateMbps": (targetBitrateMbps * 10).rounded() / 10,
            "targetFps": targetFps,
            "adaptiveMode": adaptiveMode.rawValue,
        ])
    }
}
