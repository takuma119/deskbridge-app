import CLibDataChannel
import Darwin
import Foundation

/// libdatachannel PeerConnection 1 セッション分
/// (映像送信 + control + input-event / input-move)。
///
/// スパイク D の実証済み構成を踏襲する:
/// - Mac が offerer。disableAutoNegotiation=true で、DataChannel と
///   映像トラックを作成してから明示的に offer を生成する
///   (自動交渉だとトラックなし offer が先に出て映像が開かない)
/// - bindAddress に LAN IP を指定 (Tailscale 候補の誤選択防止)
/// - ハンドラチェーン順序: H264Packetizer -> RtcpSrReporter ->
///   RtcpNackResponder -> PliHandler -> RembHandler -> PacingHandler
/// - ICE は host 候補のみ (STUN/TURN なし)。候補は offer SDP に埋め込む
///   (gathering 完了を待ってから送る非トリクル方式)
final class PeerSession {
    enum State: String {
        case connecting, connected, disconnected, failed, closed
    }

    var onStateChange: ((State) -> Void)?
    /// PLI 受信 (IDR 要求)。間引きは呼び出し側。
    var onKeyframeRequested: (() -> Void)?
    /// control DataChannel のテキストメッセージ受信。
    var onControlMessage: ((String) -> Void)?
    /// control DataChannel の heartbeat (バイナリ 0x0005) 受信。
    var onHeartbeat: (() -> Void)?
    /// input-event DataChannel (信頼・順序保証) のバイナリメッセージ受信。
    var onInputEvent: ((Data) -> Void)?
    /// input-move DataChannel (非信頼・順序なし) のバイナリメッセージ受信。
    var onInputMove: ((Data) -> Void)?
    /// clipboard/file DataChannel (信頼・順序保証) のバイナリ受信 (段階A)。
    var onClipboardMessage: ((Data) -> Void)?
    /// clipboard/file チャネル開通通知。
    var onClipboardChannelOpen: (() -> Void)?

    private var pc: Int32 = -1
    private var track: Int32 = -1
    private var audioTrack: Int32 = -1
    private var controlChannel: Int32 = -1
    private var inputEventChannel: Int32 = -1
    private var inputMoveChannel: Int32 = -1
    private var clipboardChannel: Int32 = -1
    private var fileChannel: Int32 = -1
    private var bindAddressCString: UnsafeMutablePointer<CChar>?
    private var certPathCString: UnsafeMutablePointer<CChar>?
    private var keyPathCString: UnsafeMutablePointer<CChar>?
    private let gatheringComplete = DispatchSemaphore(value: 0)
    private let lock = NSLock()
    private var closed = false
    private(set) var pliCount = 0
    private(set) var lastRembBps: UInt32 = 0
    private(set) var sentAudioPackets = 0
    private(set) var sentFrames = 0
    private(set) var sentBytes = 0
    private(set) var sendErrorCount = 0

    private static let payloadType: Int32 = 96
    private static let ssrc: UInt32 = 42
    // 音声トラック (protocol/SPEC.md)
    private static let audioPayloadType: Int32 = 111
    private static let audioSsrc: UInt32 = 43

    /// PeerConnection・トラック・control チャネルを作成する。
    /// 成功したら makeOffer() で offer SDP を取得できる。
    func start(
        bindAddress: String?, certPath: String? = nil, keyPath: String? = nil
    ) -> Bool {
        rtcInitLogger(RTC_LOG_WARNING, nil)

        var config = rtcConfiguration()
        config.disableAutoNegotiation = true
        if let bindAddress {
            bindAddressCString = strdup(bindAddress)
            config.bindAddress = UnsafePointer(bindAddressCString)
            Log.info("[peer] bindAddress=\(bindAddress)")
        } else {
            Log.error("[peer] bindAddress なしで開始 (候補誤選択の可能性)")
        }
        // M3: 永続DTLS証明書でフィンガープリントを固定する
        if let certPath, let keyPath {
            certPathCString = strdup(certPath)
            keyPathCString = strdup(keyPath)
            config.certificatePemFile = UnsafePointer(certPathCString)
            config.keyPemFile = UnsafePointer(keyPathCString)
        }
        pc = rtcCreatePeerConnection(&config)
        guard pc >= 0 else {
            Log.error("[peer] rtcCreatePeerConnection 失敗 (\(pc))")
            return false
        }
        rtcSetUserPointer(pc, Unmanaged.passUnretained(self).toOpaque())
        rtcSetStateChangeCallback(pc) { _, state, ptr in
            guard let ptr else { return }
            let session = Unmanaged<PeerSession>.fromOpaque(ptr)
                .takeUnretainedValue()
            session.handleStateChange(state)
        }
        rtcSetIceStateChangeCallback(pc) { _, state, _ in
            Log.info("[peer] ICE state=\(state.rawValue)")
        }
        rtcSetGatheringStateChangeCallback(pc) { _, state, ptr in
            Log.info("[peer] gathering state=\(state.rawValue)")
            if state == RTC_GATHERING_COMPLETE, let ptr {
                Unmanaged<PeerSession>.fromOpaque(ptr)
                    .takeUnretainedValue().gatheringComplete.signal()
            }
        }

        // DataChannel は offerer (Mac) が offer に含めて作成する (M2 確定仕様):
        //   control     信頼・順序保証 (JSON テキスト + heartbeat バイナリ)
        //   input-event 信頼・順序保証 (キー/ボタン/ホイール/release-all)
        //   input-move  非信頼・順序なし maxRetransmits=0 (マウス移動)
        // libdatachannel C API ではバイナリメッセージの size が負になる
        // (実長は -size)。送信側の付け方に依らず両対応で受ける。
        controlChannel = rtcCreateDataChannel(pc, "control")
        inputEventChannel = rtcCreateDataChannel(pc, "input-event")
        var moveInit = rtcDataChannelInit()
        moveInit.reliability.unordered = true
        moveInit.reliability.unreliable = true
        moveInit.reliability.maxRetransmits = 0
        inputMoveChannel = rtcCreateDataChannelEx(pc, "input-move", &moveInit)
        clipboardChannel = rtcCreateDataChannel(pc, "clipboard")
        fileChannel = rtcCreateDataChannel(pc, "file")
        guard controlChannel >= 0, inputEventChannel >= 0, inputMoveChannel >= 0,
              clipboardChannel >= 0, fileChannel >= 0
        else {
            Log.error("[peer] DataChannel 作成失敗 control=\(controlChannel) "
                + "input-event=\(inputEventChannel) input-move=\(inputMoveChannel) "
                + "clipboard=\(clipboardChannel) file=\(fileChannel)")
            return false
        }
        for channel in [controlChannel, inputEventChannel, inputMoveChannel,
                        clipboardChannel, fileChannel] {
            rtcSetUserPointer(channel, Unmanaged.passUnretained(self).toOpaque())
        }
        // C コールバックはキャプチャできないためラベルごとに書く。
        rtcSetOpenCallback(controlChannel) { _, _ in
            Log.info("[peer] control DataChannel open")
        }
        rtcSetOpenCallback(inputEventChannel) { _, _ in
            Log.info("[peer] input-event DataChannel open")
        }
        rtcSetOpenCallback(inputMoveChannel) { _, _ in
            Log.info("[peer] input-move DataChannel open")
        }
        rtcSetMessageCallback(controlChannel) { _, message, size, ptr in
            guard let message, size != 0, let ptr else { return }
            let data = Data(bytes: message, count: Int(abs(size)))
            let session = Unmanaged<PeerSession>.fromOpaque(ptr)
                .takeUnretainedValue()
            if InputMessage.isHeartbeat(data) {
                session.onHeartbeat?()
            } else if let text = String(data: data, encoding: .utf8) {
                session.onControlMessage?(text)
            }
        }
        rtcSetMessageCallback(inputEventChannel) { _, message, size, ptr in
            guard let message, size != 0, let ptr else { return }
            let data = Data(bytes: message, count: Int(abs(size)))
            Unmanaged<PeerSession>.fromOpaque(ptr)
                .takeUnretainedValue().onInputEvent?(data)
        }
        rtcSetMessageCallback(inputMoveChannel) { _, message, size, ptr in
            guard let message, size != 0, let ptr else { return }
            let data = Data(bytes: message, count: Int(abs(size)))
            Unmanaged<PeerSession>.fromOpaque(ptr)
                .takeUnretainedValue().onInputMove?(data)
        }
        for channel in [clipboardChannel, fileChannel] {
            rtcSetOpenCallback(channel) { _, ptr in
                Log.info("[peer] clipboard/file DataChannel open")
                guard let ptr else { return }
                Unmanaged<PeerSession>.fromOpaque(ptr)
                    .takeUnretainedValue().onClipboardChannelOpen?()
            }
            rtcSetMessageCallback(channel) { _, message, size, ptr in
                guard let message, size != 0, let ptr else { return }
                let data = Data(bytes: message, count: Int(abs(size)))
                Unmanaged<PeerSession>.fromOpaque(ptr)
                    .takeUnretainedValue().onClipboardMessage?(data)
            }
        }

        // 映像トラック (sendonly H.264)。
        var trackInit = rtcTrackInit()
        trackInit.direction = RTC_DIRECTION_SENDONLY
        trackInit.codec = RTC_CODEC_H264
        trackInit.payloadType = Self.payloadType
        trackInit.ssrc = Self.ssrc
        trackInit.mid = UnsafePointer(strdup("video"))
        trackInit.name = UnsafePointer(strdup("video"))
        trackInit.msid = UnsafePointer(strdup("deskbridge"))
        trackInit.profile = UnsafePointer(strdup(
            "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f"))
        track = rtcAddTrackEx(pc, &trackInit)
        guard track >= 0 else {
            Log.error("[peer] rtcAddTrackEx 失敗 (\(track))")
            return false
        }
        rtcSetUserPointer(track, Unmanaged.passUnretained(self).toOpaque())
        rtcSetOpenCallback(track) { _, _ in
            Log.info("[peer] 映像トラック open")
        }

        var packetizer = rtcPacketizerInit()
        packetizer.ssrc = Self.ssrc
        packetizer.cname = UnsafePointer(strdup("deskbridge-mac"))
        packetizer.payloadType = UInt8(Self.payloadType)
        packetizer.clockRate = 90_000
        packetizer.nalSeparator = RTC_NAL_SEPARATOR_LONG_START_SEQUENCE
        let chainResults: [(String, Int32)] = [
            ("H264Packetizer", rtcSetH264Packetizer(track, &packetizer)),
            ("RtcpSrReporter", rtcChainRtcpSrReporter(track)),
            ("RtcpNackResponder", rtcChainRtcpNackResponder(track, 512)),
            ("PliHandler", rtcChainPliHandler(track) { _, ptr in
                guard let ptr else { return }
                let session = Unmanaged<PeerSession>.fromOpaque(ptr)
                    .takeUnretainedValue()
                session.lock.lock()
                session.pliCount += 1
                session.lock.unlock()
                Log.info("[peer] PLI 受信 -> IDR 要求")
                session.onKeyframeRequested?()
            }),
            ("RembHandler", rtcChainRembHandler(track) { _, bitrate, ptr in
                guard let ptr else { return }
                let session = Unmanaged<PeerSession>.fromOpaque(ptr)
                    .takeUnretainedValue()
                session.lock.lock()
                session.lastRembBps = bitrate
                session.lock.unlock()
                Log.info("[peer] REMB bitrate=\(bitrate)bps")
            }),
            ("PacingHandler",
             rtcChainPacingHandler(track, Double(AgentConfig.pacingBps), 5)),
        ]
        for (name, result) in chainResults where result < 0 {
            Log.error("[peer] ハンドラチェーン \(name) 失敗 (\(result))")
            return false
        }
        // 音声トラック (sendonly Opus 48kHz ステレオ)。
        var audioInit = rtcTrackInit()
        audioInit.direction = RTC_DIRECTION_SENDONLY
        audioInit.codec = RTC_CODEC_OPUS
        audioInit.payloadType = Self.audioPayloadType
        audioInit.ssrc = Self.audioSsrc
        audioInit.mid = UnsafePointer(strdup("audio"))
        audioInit.name = UnsafePointer(strdup("audio"))
        audioInit.msid = UnsafePointer(strdup("deskbridge"))
        audioInit.profile = UnsafePointer(strdup("minptime=10;useinbandfec=1"))
        audioTrack = rtcAddTrackEx(pc, &audioInit)
        guard audioTrack >= 0 else {
            Log.error("[peer] 音声 rtcAddTrackEx 失敗 (\(audioTrack))")
            return false
        }
        rtcSetUserPointer(audioTrack, Unmanaged.passUnretained(self).toOpaque())
        rtcSetOpenCallback(audioTrack) { _, _ in
            Log.info("[peer] 音声トラック open")
        }
        var audioPacketizer = rtcPacketizerInit()
        audioPacketizer.ssrc = Self.audioSsrc
        audioPacketizer.cname = UnsafePointer(strdup("deskbridge-mac"))
        audioPacketizer.payloadType = UInt8(Self.audioPayloadType)
        audioPacketizer.clockRate = UInt32(AudioEncoder.sampleRate)
        let audioChain: [(String, Int32)] = [
            ("OpusPacketizer", rtcSetOpusPacketizer(audioTrack, &audioPacketizer)),
            ("RtcpSrReporter", rtcChainRtcpSrReporter(audioTrack)),
            ("RtcpNackResponder", rtcChainRtcpNackResponder(audioTrack, 128)),
        ]
        for (name, result) in audioChain where result < 0 {
            Log.error("[peer] 音声ハンドラチェーン \(name) 失敗 (\(result))")
            return false
        }
        Log.info("[peer] PeerConnection 作成完了 (track=\(track) "
            + "audioTrack=\(audioTrack) control=\(controlChannel) input-event=\(inputEventChannel) "
            + "input-move=\(inputMoveChannel))")
        return true
    }

    /// offer を生成し、ICE gathering 完了後の SDP (候補埋め込み) を返す。
    func makeOffer(timeoutSeconds: Double = 5) -> String? {
        let result = rtcSetLocalDescription(pc, "offer")
        guard result >= 0 else {
            Log.error("[peer] rtcSetLocalDescription(offer) 失敗 (\(result))")
            return nil
        }
        if gatheringComplete.wait(timeout: .now() + timeoutSeconds) == .timedOut {
            Log.error("[peer] ICE gathering タイムアウト。現在の候補で offer を送る")
        }
        var buffer = [CChar](repeating: 0, count: 65_536)
        let length = rtcGetLocalDescription(pc, &buffer, Int32(buffer.count))
        guard length >= 0 else {
            Log.error("[peer] rtcGetLocalDescription 失敗 (\(length))")
            return nil
        }
        let sdp = String(cString: buffer)
        let candidates = sdp.components(separatedBy: "a=candidate").count - 1
        Log.info("[peer] offer 生成 \(sdp.count)bytes 候補=\(candidates)件")
        return sdp
    }

    @discardableResult
    func setRemoteAnswer(_ sdp: String) -> Bool {
        let result = rtcSetRemoteDescription(pc, sdp, "answer")
        if result < 0 {
            Log.error("[peer] rtcSetRemoteDescription(answer) 失敗 (\(result))")
            return false
        }
        Log.info("[peer] answer 受理 \(sdp.count)bytes")
        return true
    }

    /// トリクル ICE 候補の追加 (相手が候補を個別送信する場合)。
    func addRemoteCandidate(_ candidate: String, mid: String?) {
        let result = rtcAddRemoteCandidate(pc, candidate, mid)
        if result < 0 {
            Log.error("[peer] rtcAddRemoteCandidate 失敗 (\(result)): \(candidate)")
        }
    }

    private func handleStateChange(_ state: rtcState) {
        Log.info("[peer] PC state=\(state.rawValue)")
        switch state {
        case RTC_CONNECTED:
            var local = [CChar](repeating: 0, count: 512)
            var remote = [CChar](repeating: 0, count: 512)
            if rtcGetSelectedCandidatePair(pc, &local, 512, &remote, 512) >= 0 {
                Log.info("[peer] 選択候補ペア local=\(String(cString: local)) "
                    + "remote=\(String(cString: remote))")
            }
            onStateChange?(.connected)
        case RTC_DISCONNECTED:
            onStateChange?(.disconnected)
        case RTC_FAILED:
            onStateChange?(.failed)
        case RTC_CLOSED:
            onStateChange?(.closed)
        default:
            onStateChange?(.connecting)
        }
    }

    var isTrackOpen: Bool {
        track >= 0 && rtcIsOpen(track)
    }

    /// Annex-B 1 フレームを映像トラックへ送る。
    func sendVideoFrame(_ data: Data) {
        guard isTrackOpen else { return }
        let result = data.withUnsafeBytes { raw -> Int32 in
            guard let base = raw.baseAddress else { return -1 }
            return rtcSendMessage(
                track, base.assumingMemoryBound(to: CChar.self), Int32(data.count))
        }
        lock.lock()
        if result < 0 {
            sendErrorCount += 1
        } else {
            sentFrames += 1
            sentBytes += data.count
        }
        lock.unlock()
        if result < 0 {
            Log.error("[peer] 映像送信失敗 (\(result)) bytes=\(data.count)")
        }
    }

    var isAudioTrackOpen: Bool {
        audioTrack >= 0 && rtcIsOpen(audioTrack)
    }

    /// Opus 1 パケット (20ms) を音声トラックへ送る。
    func sendAudioPacket(_ data: Data) {
        guard isAudioTrackOpen else { return }
        let result = data.withUnsafeBytes { raw -> Int32 in
            guard let base = raw.baseAddress else { return -1 }
            return rtcSendMessage(
                audioTrack, base.assumingMemoryBound(to: CChar.self),
                Int32(data.count))
        }
        lock.lock()
        if result < 0 {
            sendErrorCount += 1
        } else {
            sentAudioPackets += 1
        }
        lock.unlock()
    }

    /// control チャネルへ JSON テキストを送る。
    func sendControl(_ object: [String: Any]) {
        guard controlChannel >= 0, rtcIsOpen(controlChannel),
              let data = try? JSONSerialization.data(withJSONObject: object),
              let text = String(data: data, encoding: .utf8)
        else { return }
        _ = text.withCString {
            rtcSendMessage(controlChannel, $0, Int32(text.utf8.count))
        }
    }

    var isClipboardReady: Bool {
        clipboardChannel >= 0 && rtcIsOpen(clipboardChannel)
    }
    var isFileReady: Bool {
        fileChannel >= 0 && rtcIsOpen(fileChannel)
    }

    /// clipboard/file チャネルへ送る。bufferedAmount が上限を超えている間は
    /// 待ってから送る (映像を圧迫しないバックプレッシャ)。送信キューから呼ぶこと。
    @discardableResult
    func sendClipboard(_ data: Data, fileChannel useFile: Bool) -> Bool {
        let channel = useFile ? fileChannel : clipboardChannel
        guard channel >= 0, rtcIsOpen(channel) else { return false }
        let maxBuffered: Int32 = 1024 * 1024
        var waitedMs = 0
        while rtcGetBufferedAmount(channel) > maxBuffered {
            if !rtcIsOpen(channel) || waitedMs > 30_000 { return false }
            Thread.sleep(forTimeInterval: 0.005)
            waitedMs += 5
        }
        let result = data.withUnsafeBytes { raw -> Int32 in
            guard let base = raw.baseAddress else { return -1 }
            return rtcSendMessage(
                channel, base.assumingMemoryBound(to: CChar.self),
                Int32(data.count))
        }
        return result >= 0
    }

    func close() {
        lock.lock()
        if closed {
            lock.unlock()
            return
        }
        closed = true
        let summary = "送信フレーム=\(sentFrames) 送信バイト=\(sentBytes) "
            + "送信エラー=\(sendErrorCount) PLI=\(pliCount)"
        lock.unlock()
        if pc >= 0 {
            rtcClosePeerConnection(pc)
            rtcDeletePeerConnection(pc)
            pc = -1
            track = -1
            audioTrack = -1
            controlChannel = -1
            inputEventChannel = -1
            inputMoveChannel = -1
            clipboardChannel = -1
            fileChannel = -1
        }
        if let bindAddressCString {
            free(bindAddressCString)
            self.bindAddressCString = nil
        }
        if let certPathCString {
            free(certPathCString)
            self.certPathCString = nil
        }
        if let keyPathCString {
            free(keyPathCString)
            self.keyPathCString = nil
        }
        Log.info("[peer] セッション終了 \(summary)")
    }
}
