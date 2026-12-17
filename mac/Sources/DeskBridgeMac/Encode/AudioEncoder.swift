import AVFoundation
import Foundation

/// システム音声 PCM (48kHz ステレオ Float32 interleaved) を
/// AudioToolbox 標準 Opus エンコーダで 20ms フレーム (960 サンプル) に
/// エンコードする (DESIGN §13 決定ログ 2026-12-17)。
/// libopus 同梱は不要 (実機で標準エンコーダの存在と動作を確認済み)。
/// bitRate は設定値より実効が低く出る (複合音+ノイズ合成信号で実測:
/// 設定64kbps→実効約47kbps、128→76、192→122、256→183kbps)。
/// LAN 内で帯域に余裕があるため 256kbps 設定 (実効約180kbps) とする。
/// 当初の 64kbps 設定は実効約47kbps で、音楽では音質不足だった。
final class AudioEncoder {
    static let sampleRate = 48_000
    static let channels = 2
    static let frameSamples = 960  // 20ms

    /// Opus パケット (1 フレーム分) の受け口。
    var onPacket: ((Data) -> Void)?

    private let converter: AVAudioConverter
    private let inputFormat: AVAudioFormat
    private let outputFormat: AVAudioFormat
    private let lock = NSLock()
    /// interleaved Float32 の蓄積 (960*2 サンプルで 1 フレーム)。
    private var pending: [Float] = []
    private(set) var encodedPackets = 0
    private(set) var encodeErrorCount = 0

    init?() {
        guard let input = AVAudioFormat(
            commonFormat: .pcmFormatFloat32,
            sampleRate: Double(Self.sampleRate),
            channels: AVAudioChannelCount(Self.channels),
            interleaved: true)
        else { return nil }
        var description = AudioStreamBasicDescription(
            mSampleRate: Double(Self.sampleRate),
            mFormatID: kAudioFormatOpus,
            mFormatFlags: 0,
            mBytesPerPacket: 0,
            mFramesPerPacket: UInt32(Self.frameSamples),
            mBytesPerFrame: 0,
            mChannelsPerFrame: UInt32(Self.channels),
            mBitsPerChannel: 0,
            mReserved: 0)
        guard let output = AVAudioFormat(streamDescription: &description),
              let converter = AVAudioConverter(from: input, to: output)
        else { return nil }
        converter.bitRate = 256_000
        inputFormat = input
        outputFormat = output
        self.converter = converter
        pending.reserveCapacity(Self.frameSamples * Self.channels * 4)
    }

    /// interleaved Float32 サンプル列を投入する。960 サンプル溜まるごとに
    /// エンコードして onPacket へ渡す。溜め込み上限を超えたら古い分を捨てる
    /// (遅延を溜めない)。
    func append(interleaved samples: [Float]) {
        lock.lock()
        pending.append(contentsOf: samples)
        let frameFloats = Self.frameSamples * Self.channels
        // 上限 200ms 分。それ以上溜まったら古い音を捨てて最新に追いつく。
        let maxFloats = frameFloats * 10
        if pending.count > maxFloats {
            pending.removeFirst(pending.count - maxFloats)
        }
        var frames: [[Float]] = []
        while pending.count >= frameFloats {
            frames.append(Array(pending.prefix(frameFloats)))
            pending.removeFirst(frameFloats)
        }
        lock.unlock()
        for frame in frames {
            encode(frame: frame)
        }
    }

    func reset() {
        lock.lock()
        pending.removeAll()
        lock.unlock()
        converter.reset()
    }

    private func encode(frame: [Float]) {
        guard let inputBuffer = AVAudioPCMBuffer(
            pcmFormat: inputFormat,
            frameCapacity: AVAudioFrameCount(Self.frameSamples))
        else { return }
        inputBuffer.frameLength = AVAudioFrameCount(Self.frameSamples)
        frame.withUnsafeBufferPointer { source in
            inputBuffer.floatChannelData![0].update(
                from: source.baseAddress!, count: frame.count)
        }
        let outputBuffer = AVAudioCompressedBuffer(
            format: outputFormat, packetCapacity: 1,
            maximumPacketSize: converter.maximumOutputPacketSize)
        var fed = false
        var error: NSError?
        let status = converter.convert(to: outputBuffer, error: &error) {
            _, outStatus in
            if fed {
                outStatus.pointee = .noDataNow
                return nil
            }
            fed = true
            outStatus.pointee = .haveData
            return inputBuffer
        }
        guard status != .error, outputBuffer.packetCount > 0,
              outputBuffer.byteLength > 0
        else {
            lock.lock()
            encodeErrorCount += 1
            let count = encodeErrorCount
            lock.unlock()
            if count <= 3 {
                Log.error("[audio] Opus エンコード失敗 status=\(status.rawValue) "
                    + "\(error?.localizedDescription ?? "")")
            }
            return
        }
        let data = Data(
            bytes: outputBuffer.data, count: Int(outputBuffer.byteLength))
        lock.lock()
        encodedPackets += 1
        lock.unlock()
        onPacket?(data)
    }
}
