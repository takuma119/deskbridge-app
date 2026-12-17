import CoreMedia
import CoreVideo
import Foundation
import VideoToolbox

/// エンコード済み 1 フレーム (Annex-B)。
struct EncodedFrame {
    let data: Data
    let isIDR: Bool
    /// キャプチャ PTS (マイクロ秒)。統計・対応付け用。
    let capturePtsUs: Int64
    /// EncodeFrame 投入から出力コールバックまでの時間。
    let encodeMs: Double
}

enum VideoEncoderError: Error, CustomStringConvertible {
    case sessionCreateFailed(OSStatus)
    case prepareFailed(OSStatus)
    case requiredPropertyFailed(String, OSStatus)

    var description: String {
        switch self {
        case .sessionCreateFailed(let status):
            return "VTCompressionSessionCreate 失敗 (OSStatus=\(status))"
        case .prepareFailed(let status):
            return "VTCompressionSessionPrepareToEncodeFrames 失敗 (OSStatus=\(status))"
        case .requiredPropertyFailed(let name, let status):
            return "必須プロパティ \(name) の設定失敗 (OSStatus=\(status))"
        }
    }
}

/// VideoToolbox 低遅延 H.264 エンコーダ (DESIGN §3.2)。
///
/// スパイク A の実測知見を反映:
/// - 入力は NV12 前提 (BGRA は M1 で遅延が跳ね上がる)
/// - EnableLowLatencyRateControl はセッション生成時に指定 (後から変更不可)
/// - MaxFrameDelayCount=0 は M1 では設定不可 (-12900) のため試行のみ・非致命
/// - 出力 AVCC を Annex-B へ変換し、IDR 前に SPS/PPS を挿入する
final class VideoEncoder {
    /// エンコード済みフレームの受け口。専用シリアルキューから呼ばれる。
    var onEncoded: ((EncodedFrame) -> Void)?

    let width: Int
    let height: Int
    private let fps: Int
    private var session: VTCompressionSession?
    private let outputQueue = DispatchQueue(
        label: "deskbridge.encoder-output", qos: .userInteractive)

    private let lock = NSLock()
    /// 投入済みフレームの submit 時刻 FIFO (出力は投入順に返る前提:
    /// 並べ替えなし設定のため順序が保たれる)。
    private var pendingSubmits: [(ptsUs: Int64, submitUs: Int64)] = []
    /// IDR 武装フラグ。IDR が実際に出力されるまで保持する
    /// (投入時点で消費すると、ドロップ時に要求自体が消えるため)。
    private var forceKeyframeNext = true  // 先頭は必ず IDR
    /// 最終キャプチャフレーム。IDR 要求時に再エンコードして即 IDR を出す
    /// (静止画面では新規キャプチャが来ず、IDR 待ちが自己増幅するため)。
    private var lastPixelBuffer: CVPixelBuffer?
    private var lastSubmittedPtsUs: Int64 = 0
    /// 武装中のドロップ再試行回数 (無限ループ防止)。
    private var keyframeRetryCount = 0
    private(set) var submittedCount = 0
    private(set) var outputCount = 0
    private(set) var idrOutputCount = 0
    private(set) var droppedCount = 0
    private(set) var errorCount = 0
    private var inFlight = 0
    private(set) var maxInFlight = 0

    var currentInFlight: Int {
        lock.lock()
        defer { lock.unlock() }
        return inFlight
    }

    init(width: Int, height: Int, fps: Int, bitrateBps: Int) throws {
        self.width = width
        self.height = height
        self.fps = fps

        let specification = [
            kVTVideoEncoderSpecification_EnableLowLatencyRateControl: true as CFBoolean
        ] as CFDictionary
        var created: VTCompressionSession?
        let createStatus = VTCompressionSessionCreate(
            allocator: kCFAllocatorDefault,
            width: Int32(width),
            height: Int32(height),
            codecType: kCMVideoCodecType_H264,
            encoderSpecification: specification,
            imageBufferAttributes: nil,
            compressedDataAllocator: nil,
            outputCallback: videoEncoderOutputCallback,
            refcon: Unmanaged.passUnretained(self).toOpaque(),
            compressionSessionOut: &created)
        guard createStatus == noErr, let created else {
            throw VideoEncoderError.sessionCreateFailed(createStatus)
        }
        session = created

        // 低遅延の前提になる 2 つは必須 (失敗したらセッションを作り直す意味がない)。
        for (key, value, name) in [
            (kVTCompressionPropertyKey_RealTime, kCFBooleanTrue as CFTypeRef, "RealTime=true"),
            (kVTCompressionPropertyKey_AllowFrameReordering,
             kCFBooleanFalse as CFTypeRef, "AllowFrameReordering=false"),
        ] {
            let status = setProperty(created, key: key, value: value, name: name)
            guard status == noErr else {
                VTCompressionSessionInvalidate(created)
                session = nil
                throw VideoEncoderError.requiredPropertyFailed(name, status)
            }
        }
        // 非致命の試行・明示設定。
        setProperty(created, key: kVTCompressionPropertyKey_MaxFrameDelayCount,
                    value: NSNumber(value: 0), name: "MaxFrameDelayCount=0 (試行のみ)")
        setProperty(created, key: kVTCompressionPropertyKey_ExpectedFrameRate,
                    value: NSNumber(value: Double(fps)), name: "ExpectedFrameRate=\(fps)")
        setProperty(created, key: kVTCompressionPropertyKey_ProfileLevel,
                    value: kVTProfileLevel_H264_High_AutoLevel,
                    name: "ProfileLevel=H264_High_AutoLevel")
        // IDR は要求時のみ (周期キーフレームのビットレートスパイク回避)。
        setProperty(created, key: kVTCompressionPropertyKey_MaxKeyFrameInterval,
                    value: NSNumber(value: 36_000), name: "MaxKeyFrameInterval=36000")
        applyBitrate(bitrateBps, to: created)

        let prepareStatus = VTCompressionSessionPrepareToEncodeFrames(created)
        guard prepareStatus == noErr else {
            VTCompressionSessionInvalidate(created)
            session = nil
            throw VideoEncoderError.prepareFailed(prepareStatus)
        }
        Log.info("[encoder] セッション作成 \(width)×\(height) \(fps)fps "
            + "bitrate=\(bitrateBps / 1_000_000)Mbps 低遅延レート制御=有効")
    }

    /// AverageBitRate と DataRateLimits (平均の 1.5 倍/秒, DESIGN §3.2) を設定。
    /// セッション再生成なしに変更できるため適応制御 (M4) でも使う。
    func setBitrate(_ bitrateBps: Int) {
        guard let session else { return }
        applyBitrate(bitrateBps, to: session)
    }

    /// 適応制御のfps段階に合わせる（実間引きはキャプチャ側で行う）。
    func setFps(_ fps: Int) {
        guard let session else { return }
        setProperty(session, key: kVTCompressionPropertyKey_ExpectedFrameRate,
                    value: NSNumber(value: Double(fps)),
                    name: "ExpectedFrameRate=\(fps)")
    }

    private func applyBitrate(_ bitrateBps: Int, to session: VTCompressionSession) {
        setProperty(session, key: kVTCompressionPropertyKey_AverageBitRate,
                    value: NSNumber(value: bitrateBps),
                    name: "AverageBitRate=\(bitrateBps)bps")
        // DataRateLimits は [バイト数, 秒数] の配列。低遅延レート制御と
        // 競合して弾かれる場合は警告のみで続行する (スパイク A 未検証項目)。
        let limitBytes = Int(Double(bitrateBps) * 1.5 / 8.0)
        let limits = [NSNumber(value: limitBytes), NSNumber(value: 1)] as CFArray
        setProperty(session, key: kVTCompressionPropertyKey_DataRateLimits,
                    value: limits, name: "DataRateLimits=\(limitBytes)B/1s (試行)")
    }

    @discardableResult
    private func setProperty(
        _ session: VTCompressionSession, key: CFString, value: CFTypeRef, name: String
    ) -> OSStatus {
        let status = VTSessionSetProperty(session, key: key, value: value)
        if status != noErr {
            Log.error("[encoder] プロパティ設定失敗: \(name) (OSStatus=\(status))")
        }
        return status
    }

    /// IDR を要求する (PLI 受信時など)。最終フレームを即再エンコードし、
    /// 静止画面でも IDR を出す。武装は IDR 出力まで保持される。
    func requestKeyframe() {
        lock.lock()
        forceKeyframeNext = true
        keyframeRetryCount = 0
        let last = lastPixelBuffer
        let ptsUs = lastSubmittedPtsUs + Int64(1_000_000 / max(1, fps))
        lock.unlock()
        guard let last else { return }  // 未キャプチャなら次のフレームが IDR
        encode(pixelBuffer: last, ptsUs: ptsUs, isReencode: true)
    }

    /// 1 フレーム投入する (非同期。結果は onEncoded)。
    func encode(pixelBuffer: CVPixelBuffer, ptsUs: Int64) {
        encode(pixelBuffer: pixelBuffer, ptsUs: ptsUs, isReencode: false)
    }

    private func encode(pixelBuffer: CVPixelBuffer, ptsUs: Int64, isReencode: Bool) {
        guard let session else { return }
        lock.lock()
        let forceKeyframe = forceKeyframeNext
        if !isReencode { lastPixelBuffer = pixelBuffer }
        lastSubmittedPtsUs = max(lastSubmittedPtsUs, ptsUs)
        pendingSubmits.append((ptsUs: ptsUs, submitUs: MonotonicClock.nowUs()))
        submittedCount += 1
        inFlight += 1
        maxInFlight = max(maxInFlight, inFlight)
        lock.unlock()

        let frameProperties: CFDictionary? = forceKeyframe
            ? [kVTEncodeFrameOptionKey_ForceKeyFrame: true as CFBoolean] as CFDictionary
            : nil
        var infoFlags = VTEncodeInfoFlags()
        let status = VTCompressionSessionEncodeFrame(
            session,
            imageBuffer: pixelBuffer,
            presentationTimeStamp: CMTime(value: ptsUs, timescale: 1_000_000),
            duration: CMTime(value: 1, timescale: CMTimeScale(fps)),
            frameProperties: frameProperties,
            sourceFrameRefcon: nil,
            infoFlagsOut: &infoFlags)
        if status != noErr {
            Log.error("[encoder] EncodeFrame 失敗 (OSStatus=\(status))")
            lock.lock()
            errorCount += 1
            inFlight = max(0, inFlight - 1)
            if let index = pendingSubmits.firstIndex(where: { $0.ptsUs == ptsUs }) {
                pendingSubmits.remove(at: index)
            }
            // 武装は保持されたまま。次フレーム/再要求で IDR が出る。
            lock.unlock()
        }
    }

    /// 投入済みを吐き出させてセッションを閉じる。所有者はこれが終わるまで
    /// 本オブジェクトを解放しないこと (コールバック refcon が unretained)。
    func invalidate() {
        if let session {
            VTCompressionSessionCompleteFrames(
                session, untilPresentationTimeStamp: .invalid)
        }
        outputQueue.sync {}
        if let session {
            VTCompressionSessionInvalidate(session)
            self.session = nil
        }
        lock.lock()
        let summary = "投入=\(submittedCount) 出力=\(outputCount) IDR=\(idrOutputCount) "
            + "ドロップ=\(droppedCount) エラー=\(errorCount) 処理中最大=\(maxInFlight)"
        lock.unlock()
        Log.info("[encoder] セッション終了 \(summary)")
    }

    fileprivate func handleOutput(
        status: OSStatus, infoFlags: VTEncodeInfoFlags, sampleBuffer: CMSampleBuffer?
    ) {
        let outputUs = MonotonicClock.nowUs()
        lock.lock()
        inFlight = max(0, inFlight - 1)
        let dropped = infoFlags.contains(.frameDropped)
        if dropped { droppedCount += 1 }
        // 武装中にドロップされたら最終フレームを再投入して IDR を出し直す。
        let shouldRetry = dropped && forceKeyframeNext && keyframeRetryCount < 3
        if shouldRetry { keyframeRetryCount += 1 }
        lock.unlock()
        if shouldRetry {
            outputQueue.async { [weak self] in
                guard let self else { return }
                self.lock.lock()
                let last = self.lastPixelBuffer
                let ptsUs = self.lastSubmittedPtsUs
                    + Int64(1_000_000 / max(1, self.fps))
                self.lock.unlock()
                if let last {
                    self.encode(pixelBuffer: last, ptsUs: ptsUs, isReencode: true)
                }
            }
        }

        guard status == noErr, let sampleBuffer else {
            lock.lock()
            errorCount += 1
            lock.unlock()
            Log.error("[encoder] 出力コールバックエラー status=\(status) "
                + "infoFlags=\(infoFlags.rawValue)")
            return
        }
        outputQueue.async { [weak self] in
            self?.processOutput(sampleBuffer: sampleBuffer, outputUs: outputUs)
        }
    }

    private func processOutput(sampleBuffer: CMSampleBuffer, outputUs: Int64) {
        let pts = CMSampleBufferGetPresentationTimeStamp(sampleBuffer)
        let ptsUs = pts.isValid ? Int64((pts.seconds * 1_000_000).rounded()) : -1

        lock.lock()
        var submitUs: Int64 = 0
        if let index = pendingSubmits.firstIndex(where: { $0.ptsUs == ptsUs }) {
            submitUs = pendingSubmits[index].submitUs
            pendingSubmits.remove(at: index)
        } else if !pendingSubmits.isEmpty {
            // PTS が丸めでずれた場合は最古の投入と対応付ける (順序保証前提)。
            submitUs = pendingSubmits.removeFirst().submitUs
        }
        lock.unlock()

        guard let converted = AnnexBConverter.convert(sampleBuffer: sampleBuffer) else {
            lock.lock()
            errorCount += 1
            lock.unlock()
            Log.error("[encoder] Annex-B 変換失敗 ptsUs=\(ptsUs)")
            return
        }
        lock.lock()
        outputCount += 1
        if converted.isIDR {
            idrOutputCount += 1
            forceKeyframeNext = false  // IDR 出力で武装解除
            keyframeRetryCount = 0
        }
        lock.unlock()
        onEncoded?(EncodedFrame(
            data: converted.data,
            isIDR: converted.isIDR,
            capturePtsUs: ptsUs,
            encodeMs: submitUs > 0 ? Double(outputUs - submitUs) / 1000.0 : 0))
    }
}

/// VTCompressionSession 生成時に渡す C コールバック (キャプチャなし)。
private func videoEncoderOutputCallback(
    outputCallbackRefCon: UnsafeMutableRawPointer?,
    sourceFrameRefCon: UnsafeMutableRawPointer?,
    status: OSStatus,
    infoFlags: VTEncodeInfoFlags,
    sampleBuffer: CMSampleBuffer?
) {
    guard let outputCallbackRefCon else { return }
    let encoder = Unmanaged<VideoEncoder>.fromOpaque(outputCallbackRefCon)
        .takeUnretainedValue()
    encoder.handleOutput(
        status: status, infoFlags: infoFlags, sampleBuffer: sampleBuffer)
}

/// VideoToolbox の AVCC (長さ前置) 出力を Annex-B (スタートコード) へ変換。
/// IDR フレームには SPS/PPS を先頭に挿入する (DESIGN §3.2)。
enum AnnexBConverter {
    private static let startCode: [UInt8] = [0x00, 0x00, 0x00, 0x01]

    static func convert(
        sampleBuffer: CMSampleBuffer
    ) -> (data: Data, isIDR: Bool)? {
        guard let blockBuffer = CMSampleBufferGetDataBuffer(sampleBuffer) else {
            return nil
        }
        let totalLength = CMBlockBufferGetDataLength(blockBuffer)
        guard totalLength > 0 else { return nil }
        var bytes = [UInt8](repeating: 0, count: totalLength)
        let copyStatus = bytes.withUnsafeMutableBytes { raw -> OSStatus in
            guard let destination = raw.baseAddress else { return -1 }
            return CMBlockBufferCopyDataBytes(
                blockBuffer, atOffset: 0, dataLength: totalLength,
                destination: destination)
        }
        guard copyStatus == noErr else { return nil }

        // NAL 長さ前置のバイト数と SPS/PPS はフォーマット記述から取る。
        var nalHeaderLength = 4
        var parameterSets: [Data] = []
        if let format = CMSampleBufferGetFormatDescription(sampleBuffer) {
            var headerLength: Int32 = 0
            var count = 0
            let status = CMVideoFormatDescriptionGetH264ParameterSetAtIndex(
                format, parameterSetIndex: 0,
                parameterSetPointerOut: nil, parameterSetSizeOut: nil,
                parameterSetCountOut: &count,
                nalUnitHeaderLengthOut: &headerLength)
            if status == noErr {
                if headerLength > 0 && headerLength <= 4 {
                    nalHeaderLength = Int(headerLength)
                }
                for index in 0..<count {
                    var pointer: UnsafePointer<UInt8>?
                    var size = 0
                    let psStatus = CMVideoFormatDescriptionGetH264ParameterSetAtIndex(
                        format, parameterSetIndex: index,
                        parameterSetPointerOut: &pointer,
                        parameterSetSizeOut: &size,
                        parameterSetCountOut: nil,
                        nalUnitHeaderLengthOut: nil)
                    if psStatus == noErr, let pointer, size > 0 {
                        parameterSets.append(Data(bytes: pointer, count: size))
                    }
                }
            }
        }

        var nalRanges: [Range<Int>] = []
        var isIDR = false
        var offset = 0
        while offset + nalHeaderLength <= totalLength {
            var nalLength = 0
            for i in 0..<nalHeaderLength {
                nalLength = (nalLength << 8) | Int(bytes[offset + i])
            }
            let start = offset + nalHeaderLength
            let end = start + nalLength
            guard nalLength > 0, end <= totalLength else { return nil }
            if bytes[start] & 0x1F == 5 { isIDR = true }
            nalRanges.append(start..<end)
            offset = end
        }
        guard offset == totalLength, !nalRanges.isEmpty else { return nil }

        var data = Data()
        data.reserveCapacity(totalLength + 64)
        if isIDR {
            if parameterSets.isEmpty {
                Log.error("[encoder] IDR だが SPS/PPS を取得できませんでした")
            }
            for parameterSet in parameterSets {
                data.append(contentsOf: startCode)
                data.append(parameterSet)
            }
        }
        for range in nalRanges {
            data.append(contentsOf: startCode)
            data.append(contentsOf: bytes[range])
        }
        return (data, isIDR)
    }
}
