import Darwin
import Foundation

/// LAN アドレスの自動検出と「LAN 内か」の判定。
///
/// libdatachannel の bindAddress に LAN IP を明示しないと Tailscale 等の
/// 別インターフェース候補が選ばれてしまう (スパイク D で確認)。
/// そのためセッション開始ごとにここで検出して渡す。
enum LANAddress {
    /// IPv4 アドレス文字列を 32bit 整数 (ホストバイトオーダー) へ。
    static func parseIPv4(_ string: String) -> UInt32? {
        var addr = in_addr()
        guard inet_pton(AF_INET, string, &addr) == 1 else { return nil }
        return UInt32(bigEndian: addr.s_addr)
    }

    /// 簡易ペアリング (M1): 接続元が LAN 内 (RFC1918 私設 + ループバック)
    /// の場合のみ許可する。Tailscale の 100.64.0.0/10 (CGNAT) は LAN では
    /// ないため許可しない。本ペアリング (PIN + 鍵固定) は M3。
    static func isLANPeer(_ ipString: String) -> Bool {
        guard let ip = parseIPv4(ipString) else { return false }
        let a = ip >> 24
        let b = (ip >> 16) & 0xFF
        if a == 127 { return true }                    // loopback (開発用)
        if a == 10 { return true }                     // 10.0.0.0/8
        if a == 172 && (16...31).contains(b) { return true }  // 172.16.0.0/12
        if a == 192 && b == 168 { return true }        // 192.168.0.0/16
        return false
    }

    /// 候補インターフェースをスコア順に並べ、最良の LAN IPv4 を返す。
    /// en* (Wi-Fi/有線) を優先し、utun (VPN/Tailscale)・リンクローカル・
    /// CGNAT を除外する。見つからなければ nil (呼び出し側は bindAddress
    /// なしで続行し、警告ログを出す)。
    static func detect() -> String? {
        var ifaddrsPtr: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&ifaddrsPtr) == 0, let first = ifaddrsPtr else {
            return nil
        }
        defer { freeifaddrs(ifaddrsPtr) }

        var candidates: [(score: Int, name: String, ip: String)] = []
        var cursor: UnsafeMutablePointer<ifaddrs>? = first
        while let ifa = cursor {
            defer { cursor = ifa.pointee.ifa_next }
            let flags = Int32(ifa.pointee.ifa_flags)
            guard flags & IFF_UP != 0, flags & IFF_LOOPBACK == 0,
                  let addr = ifa.pointee.ifa_addr,
                  addr.pointee.sa_family == sa_family_t(AF_INET)
            else { continue }

            let name = String(cString: ifa.pointee.ifa_name)
            var host = [CChar](repeating: 0, count: Int(NI_MAXHOST))
            guard getnameinfo(
                addr, socklen_t(addr.pointee.sa_len),
                &host, socklen_t(host.count), nil, 0, NI_NUMERICHOST) == 0
            else { continue }
            let ip = String(cString: host)
            guard let value = parseIPv4(ip) else { continue }
            let a = value >> 24
            let b = (value >> 16) & 0xFF
            // リンクローカルと CGNAT (Tailscale) は LAN 候補にしない。
            if a == 169 && b == 254 { continue }
            if a == 100 && (64...127).contains(b) { continue }
            guard isLANPeer(ip) else { continue }

            var score = 0
            if name.hasPrefix("en") { score += 100 }
            if name.hasPrefix("utun") || name.hasPrefix("awdl")
                || name.hasPrefix("llw") { score -= 100 }
            // 家庭内 LAN で最も一般的な 192.168 をわずかに優先。
            if a == 192 && b == 168 { score += 10 }
            candidates.append((score, name, ip))
        }

        candidates.sort { $0.score > $1.score }
        if let best = candidates.first {
            Log.info("[net] LAN IP 検出: \(best.ip) (interface=\(best.name), "
                + "候補=\(candidates.map { "\($0.name):\($0.ip)" }.joined(separator: ",")))")
            return best.ip
        }
        Log.error("[net] LAN IP を検出できませんでした (Wi-Fi 未接続?)")
        return nil
    }
}
