import Darwin
import Foundation

/// 単調時計 (マイクロ秒)。同一プロセス内の差分計測専用。
enum MonotonicClock {
    private static let timebase: mach_timebase_info_data_t = {
        var info = mach_timebase_info_data_t()
        mach_timebase_info(&info)
        return info
    }()

    static func nowUs() -> Int64 {
        let nanos = Double(mach_absolute_time())
            * Double(timebase.numer) / Double(timebase.denom)
        return Int64(nanos / 1_000.0)
    }
}

/// ログ。GUI 起動時は NSLog (Console.app)、ターミナル起動時は標準出力にも
/// そのまま流れるよう FileHandle へ直接書く (バッファリングしない)。
enum Log {
    private static let lock = NSLock()
    private static let startedUs = MonotonicClock.nowUs()

    private static func write(_ handle: FileHandle, _ message: String) {
        let elapsedMs = (MonotonicClock.nowUs() - startedUs) / 1000
        lock.lock()
        defer { lock.unlock() }
        handle.write(Data("[deskbridge +\(elapsedMs)ms] \(message)\n".utf8))
    }

    static func info(_ message: String) {
        write(.standardOutput, message)
    }

    static func error(_ message: String) {
        write(.standardError, "ERROR: \(message)")
    }
}
