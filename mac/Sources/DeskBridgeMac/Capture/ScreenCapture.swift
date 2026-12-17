import AudioToolbox
import CoreAudio
import CoreGraphics
import CoreMedia
import CoreVideo
import Foundation
import ScreenCaptureKit

/// ScreenCaptureKit キャプチャ (DESIGN §3.1)。
///
/// - NV12 (420YpCbCr8BiPlanarVideoRange) 固定。BGRA は M1 で
///   エンコーダ遅延が跳ね上がる (スパイク A 実測)
/// - minimumFrameInterval = 1/60、queueDepth = 3、カーソル込み
/// - complete フレームのみを容量 1「最新のみ」キューへ渡し、
///   古い未処理フレームは捨てる (キャプチャコールバックでブロックしない)
/// - 静止画面ではフレームが来ない。その間エンコードも送信もしない
final class ScreenCapture: NSObject, SCStreamOutput, SCStreamDelegate {
    /// フレーム受け口。専用シリアルキューから呼ばれる。
    var onFrame: ((CVPixelBuffer, Int64) -> Void)?
    /// ストリームがエラーで止まったとき。
    var onError: ((String) -> Void)?
    /// システム音声 (48kHz ステレオ interleaved Float32) の受け口。
    var onAudio: (([Float]) -> Void)?

    private let width: Int
    private let height: Int
    private let fps: Int
    private var stream: SCStream?
    private let captureQueue = DispatchQueue(
        label: "deskbridge.capture", qos: .userInteractive)
    private let deliverQueue = DispatchQueue(
        label: "deskbridge.capture-deliver", qos: .userInteractive)

    private let lock = NSLock()
    private var pending: (pixelBuffer: CVPixelBuffer, ptsUs: Int64)?
    private var workerScheduled = false
    private var running = false
    private(set) var completeCount = 0
    private(set) var droppedLatestCount = 0
    private(set) var lastFrameUs: Int64 = 0

    init(width: Int, height: Int, fps: Int) {
        self.width = width
        self.height = height
        self.fps = fps
        super.init()
    }

    func start() {
        lock.lock()
        if running {
            lock.unlock()
            return
        }
        running = true
        lock.unlock()

        if CGPreflightScreenCaptureAccess() {
            Log.info("[capture] 画面収録許可: あり")
        } else {
            Log.error("[capture] 画面収録許可が確認できません。許可要求を試みます "
                + "(システム設定 > プライバシーとセキュリティ > 画面収録 で "
                + "DeskBridgeMac を有効にしてください)")
            _ = CGRequestScreenCaptureAccess()
        }

        // 完了ハンドラ版は macOS 15 SDK で解決できないため async 版を使う
        // (スパイク A で確認した知見)。
        Task { [weak self] in
            guard let self else { return }
            let content: SCShareableContent
            do {
                content = try await SCShareableContent.excludingDesktopWindows(
                    false, onScreenWindowsOnly: true)
            } catch {
                Log.error("[capture] SCShareableContent 取得失敗: \(error) "
                    + "(画面収録許可・GUI セッション・画面ロックを確認)")
                self.fail("画面キャプチャを開始できません (画面収録許可を確認)")
                return
            }
            // クラムシェル時は仮想ディスプレイ、それ以外は内蔵優先 (§16)
            let preferredID = ClamshellManager.shared.preferredDisplayID
            guard let display = content.displays.first(where: {
                $0.displayID == preferredID
            }) ?? content.displays.first(where: {
                CGDisplayIsBuiltin($0.displayID) != 0
            }) ?? content.displays.first else {
                self.fail("キャプチャ可能なディスプレイがありません")
                return
            }
            Log.info("[capture] 対象 display id=\(display.displayID) "
                + "\(display.width)×\(display.height)pt -> \(self.width)×\(self.height)px NV12")
            self.startStream(display: display, content: content)
        }
    }

    private func startStream(display: SCDisplay, content: SCShareableContent) {
        var excluding: [SCRunningApplication] = []
        if let bundleId = Bundle.main.bundleIdentifier,
           let own = content.applications.first(where: {
               $0.bundleIdentifier == bundleId
           }) {
            excluding = [own]
        }
        let filter = SCContentFilter(
            display: display, excludingApplications: excluding, exceptingWindows: [])
        let configuration = SCStreamConfiguration()
        configuration.width = width
        configuration.height = height
        configuration.minimumFrameInterval = CMTime(
            value: 1, timescale: CMTimeScale(fps))
        configuration.queueDepth = 3
        configuration.showsCursor = true
        configuration.pixelFormat = kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange
        configuration.capturesAudio = true
        configuration.sampleRate = AudioEncoder.sampleRate
        configuration.channelCount = AudioEncoder.channels
        // 自プロセスの音 (通知音等) は送らない
        configuration.excludesCurrentProcessAudio = true

        let stream = SCStream(
            filter: filter, configuration: configuration, delegate: self)
        lock.lock()
        self.stream = stream
        let stillRunning = running
        lock.unlock()
        guard stillRunning else { return }
        do {
            try stream.addStreamOutput(
                self, type: .screen, sampleHandlerQueue: captureQueue)
            try stream.addStreamOutput(
                self, type: .audio, sampleHandlerQueue: captureQueue)
        } catch {
            fail("addStreamOutput 失敗: \(error)")
            return
        }
        stream.startCapture { [weak self] error in
            if let error {
                Log.error("[capture] startCapture 失敗: \(error)")
                self?.fail("キャプチャ開始失敗 (画面収録許可を確認)")
            } else {
                Log.info("[capture] キャプチャ開始 \(self?.width ?? 0)×\(self?.height ?? 0)")
            }
        }
    }

    func stop() {
        lock.lock()
        running = false
        pending = nil
        let stream = self.stream
        self.stream = nil
        let summary = "complete=\(completeCount) ドロップ(最新のみ)=\(droppedLatestCount)"
        lock.unlock()
        stream?.stopCapture { error in
            if let error {
                Log.error("[capture] stopCapture エラー: \(error)")
            }
        }
        Log.info("[capture] 停止 \(summary)")
    }

    private func fail(_ message: String) {
        lock.lock()
        running = false
        lock.unlock()
        onError?(message)
    }

    // MARK: - SCStreamOutput

    func stream(
        _ stream: SCStream,
        didOutputSampleBuffer sampleBuffer: CMSampleBuffer,
        of type: SCStreamOutputType
    ) {
        if type == .audio {
            handleAudio(sampleBuffer)
            return
        }
        guard type == .screen,
              let attachments = CMSampleBufferGetSampleAttachmentsArray(
                  sampleBuffer, createIfNecessary: false)
                  as? [[SCStreamFrameInfo: Any]],
              let rawStatus = attachments.first?[.status] as? Int,
              SCFrameStatus(rawValue: rawStatus) == .complete,
              let pixelBuffer = CMSampleBufferGetImageBuffer(sampleBuffer)
        else { return }

        let pts = CMSampleBufferGetPresentationTimeStamp(sampleBuffer)
        let ptsUs = pts.isValid
            ? Int64((pts.seconds * 1_000_000).rounded())
            : MonotonicClock.nowUs()

        lock.lock()
        guard running else {
            lock.unlock()
            return
        }
        completeCount += 1
        lastFrameUs = MonotonicClock.nowUs()
        if pending != nil { droppedLatestCount += 1 }
        pending = (pixelBuffer, ptsUs)
        let shouldSchedule = !workerScheduled
        if shouldSchedule { workerScheduled = true }
        lock.unlock()

        if shouldSchedule {
            deliverQueue.async { [weak self] in self?.drain() }
        }
    }

    func stream(_ stream: SCStream, didStopWithError error: Error) {
        // 意図的な停止・作り直しの後に旧ストリームから遅れて届く
        // エラーで現行セッションを落とさない。現行ストリームの
        // エラーだけを上へ伝える (蓋閉じで内蔵が消えた場合など)。
        lock.lock()
        let isCurrent = running && self.stream === stream
        if isCurrent {
            running = false
            self.stream = nil
        }
        lock.unlock()
        guard isCurrent else {
            Log.info("[capture] 旧ストリームのエラー停止を無視: \(error)")
            return
        }
        Log.error("[capture] SCStream エラー停止: \(error)")
        fail("キャプチャがエラーで停止しました")
    }

    private func drain() {
        while true {
            lock.lock()
            guard let frame = pending else {
                workerScheduled = false
                lock.unlock()
                return
            }
            pending = nil
            lock.unlock()
            onFrame?(frame.pixelBuffer, frame.ptsUs)
        }
    }
}

extension ScreenCapture {
    /// SCK 音声サンプルバッファを interleaved Float32 ステレオへ変換する。
    /// 形式は通常 Float32。interleaved / non-interleaved、Int16 の場合にも対応。
    fileprivate func handleAudio(_ sampleBuffer: CMSampleBuffer) {
        guard let format = CMSampleBufferGetFormatDescription(sampleBuffer),
              let asbd = CMAudioFormatDescriptionGetStreamBasicDescription(format)?.pointee
        else { return }
        var blockBuffer: CMBlockBuffer?
        var bufferList = AudioBufferList(
            mNumberBuffers: 1,
            mBuffers: AudioBuffer(
                mNumberChannels: 0, mDataByteSize: 0, mData: nil))
        var listSize = MemoryLayout<AudioBufferList>.size
        // まず必要なサイズを取得する (non-interleaved はチャンネル数分のバッファ)
        var status = CMSampleBufferGetAudioBufferListWithRetainedBlockBuffer(
            sampleBuffer, bufferListSizeNeededOut: &listSize,
            bufferListOut: nil, bufferListSize: 0,
            blockBufferAllocator: nil, blockBufferMemoryAllocator: nil,
            flags: 0, blockBufferOut: &blockBuffer)
        guard status == noErr, listSize > 0 else { return }
        let rawList = UnsafeMutableRawPointer.allocate(
            byteCount: listSize, alignment: MemoryLayout<AudioBufferList>.alignment)
        defer { rawList.deallocate() }
        let listPointer = rawList.assumingMemoryBound(to: AudioBufferList.self)
        status = CMSampleBufferGetAudioBufferListWithRetainedBlockBuffer(
            sampleBuffer, bufferListSizeNeededOut: nil,
            bufferListOut: listPointer, bufferListSize: listSize,
            blockBufferAllocator: nil, blockBufferMemoryAllocator: nil,
            flags: 0, blockBufferOut: &blockBuffer)
        guard status == noErr else { return }
        _ = bufferList  // サイズ取得用の仮置き

        let buffers = UnsafeMutableAudioBufferListPointer(listPointer)
        let channels = max(1, Int(asbd.mChannelsPerFrame))
        let isFloat = asbd.mFormatFlags & kAudioFormatFlagIsFloat != 0
        let bits = Int(asbd.mBitsPerChannel)
        func sample(_ buffer: AudioBuffer, _ index: Int) -> Float {
            guard let data = buffer.mData else { return 0 }
            if isFloat && bits == 32 {
                return data.assumingMemoryBound(to: Float.self)[index]
            }
            if !isFloat && bits == 16 {
                return Float(data.assumingMemoryBound(to: Int16.self)[index]) / 32768
            }
            return 0
        }
        var interleaved: [Float] = []
        if buffers.count >= channels && channels > 1 {
            // non-interleaved: チャンネルごとのバッファ
            let frames = buffers.map {
                Int($0.mDataByteSize) / max(1, bits / 8)
            }.min() ?? 0
            interleaved.reserveCapacity(frames * 2)
            for frame in 0..<frames {
                interleaved.append(sample(buffers[0], frame))
                interleaved.append(sample(buffers[1], frame))
            }
        } else if let buffer = buffers.first {
            let total = Int(buffer.mDataByteSize) / max(1, bits / 8)
            let frames = total / channels
            interleaved.reserveCapacity(frames * 2)
            for frame in 0..<frames {
                interleaved.append(sample(buffer, frame * channels))
                interleaved.append(
                    channels > 1 ? sample(buffer, frame * channels + 1)
                        : sample(buffer, frame * channels))
            }
        }
        if !interleaved.isEmpty {
            onAudio?(interleaved)
        }
    }
}
