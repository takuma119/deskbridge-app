import AppKit
import ApplicationServices
import CryptoKit
import Foundation

/// クリップボード同期（段階A）＋ドロップ・トゥ・センド（段階B、DESIGN §17.2）。
/// windowsでコピー → clipboard/file チャネルで受け、ペーストボードへ
/// 反映して Cmd+V で貼れる。逆方向（nmacでコピー → windows）も同じ。
/// ファイルはステージングへ保存してからファイルURLを載せる。
/// 自分が反映した内容を再送しないよう changeCount と内容署名で抑止する。
/// プロトコルは protocol/SPEC.md（windows DeskBridge.Core と対）。
final class ClipboardSync {
    private enum Kind: UInt8 {
        case text = 1
        case imagePng = 2
        case files = 3

        var limit: Int64 {
            switch self {
            case .text: return 10 * 1024 * 1024
            case .imagePng: return 50 * 1024 * 1024
            case .files: return 1024 * 1024 * 1024
            }
        }
    }

    private static let maxChunkBytes = 64 * 1024
    private static let maxFileBytes: Int64 = 512 * 1024 * 1024
    private static let maxFileCount = 100

    private weak var peer: PeerSession?
    private var timer: Timer?
    private var lastChangeCount = -1
    private var lastSignature: String?
    private var applyingRemote = false
    private var nextTransferId: UInt32 = 1
    private let sendQueue = DispatchQueue(label: "deskbridge.clipboard.send")
    private let lock = NSLock()
    private var receiver: Receiver?
    private var pendingDrops: [UInt32: (x: UInt16, y: UInt16)] = [:]

    // MARK: - セッション

    func attach(peer: PeerSession) {
        detach()
        self.peer = peer
        lastChangeCount = -1
        peer.onClipboardMessage = { [weak self] data in
            self?.onRemoteMessage(data)
        }
        peer.onClipboardChannelOpen = { [weak self] in
            DispatchQueue.main.async { self?.poll(force: true) }
        }
        DispatchQueue.main.async { [weak self] in
            guard let self, self.timer == nil else { return }
            let timer = Timer(timeInterval: 0.7, repeats: true) { [weak self] _ in
                self?.poll(force: false)
            }
            RunLoop.main.add(timer, forMode: .common)
            self.timer = timer
        }
    }

    func detach() {
        timer?.invalidate()
        timer = nil
        peer?.onClipboardMessage = nil
        peer?.onClipboardChannelOpen = nil
        peer = nil
        lock.lock()
        receiver?.close()
        receiver = nil
        pendingDrops.removeAll()
        lock.unlock()
    }

    // MARK: - 送信

    private struct Snapshot {
        let kind: Kind
        let payload: Data?
        let files: [URL]?
        let signature: String
    }

    private func poll(force: Bool) {
        guard let peer, peer.isClipboardReady, !applyingRemote else { return }
        let pasteboard = NSPasteboard.general
        if !force && pasteboard.changeCount == lastChangeCount { return }
        lastChangeCount = pasteboard.changeCount
        guard let snapshot = takeSnapshot(pasteboard),
              snapshot.signature != lastSignature
        else { return }
        lastSignature = snapshot.signature
        let id = nextTransferId
        nextTransferId += 1
        sendQueue.async { [weak self] in
            self?.send(snapshot, id: id, peer: peer)
        }
    }

    private func takeSnapshot(_ pasteboard: NSPasteboard) -> Snapshot? {
        // ファイル優先（Finderコピーは文字列も併せ持つことがある）
        if let urls = pasteboard.readObjects(
            forClasses: [NSURL.self],
            options: [.urlReadingFileURLsOnly: true]) as? [URL],
           !urls.isEmpty {
            let files = urls.filter {
                (try? $0.resourceValues(forKeys: [.isRegularFileKey]))?
                    .isRegularFile == true
            }
            if files.count != urls.count {
                Log.info("[clipboard] フォルダ等\(urls.count - files.count)件は転送対象外")
            }
            guard !files.isEmpty else { return nil }
            guard files.count <= Self.maxFileCount else {
                Log.info("[clipboard] ファイル数が上限を超えるため送らない")
                return nil
            }
            var total: Int64 = 0
            var parts: [String] = []
            for file in files {
                let values = try? file.resourceValues(
                    forKeys: [.fileSizeKey, .contentModificationDateKey])
                let size = Int64(values?.fileSize ?? 0)
                if size > Self.maxFileBytes {
                    Log.info("[clipboard] ファイルサイズが上限を超えるため送らない")
                    return nil
                }
                total += size
                parts.append(
                    "\(file.path):\(size):\(values?.contentModificationDate?.timeIntervalSince1970 ?? 0)")
            }
            guard total <= Kind.files.limit else {
                Log.info("[clipboard] 合計サイズが上限を超えるため送らない")
                return nil
            }
            return Snapshot(
                kind: .files, payload: nil, files: files,
                signature: "files:" + parts.joined(separator: "|"))
        }
        if let png = pasteboard.data(forType: .png)
            ?? pasteboard.data(forType: .tiff).flatMap(Self.tiffToPng) {
            guard Int64(png.count) <= Kind.imagePng.limit else {
                Log.info("[clipboard] 画像が上限を超えるため送らない")
                return nil
            }
            return Snapshot(
                kind: .imagePng, payload: png, files: nil,
                signature: "image:" + Self.sha256Hex(png))
        }
        if let text = pasteboard.string(forType: .string), !text.isEmpty {
            let payload = Data(text.utf8)
            guard Int64(payload.count) <= Kind.text.limit else {
                Log.info("[clipboard] テキストが上限を超えるため送らない")
                return nil
            }
            return Snapshot(
                kind: .text, payload: payload, files: nil,
                signature: "text:" + Self.sha256Hex(payload))
        }
        return nil
    }

    private static func tiffToPng(_ tiff: Data) -> Data? {
        guard let rep = NSBitmapImageRep(data: tiff) else { return nil }
        return rep.representation(using: .png, properties: [:])
    }

    private func send(_ snapshot: Snapshot, id: UInt32, peer: PeerSession) {
        let useFile = snapshot.kind == .files
        let total: Int64 = snapshot.files?.reduce(0) { sum, url in
            sum + Int64((try? url.resourceValues(forKeys: [.fileSizeKey]))?
                .fileSize ?? 0)
        } ?? Int64(snapshot.payload?.count ?? 0)
        guard peer.sendClipboard(
            Self.begin(id: id, kind: snapshot.kind,
                       fileCount: snapshot.files?.count ?? 0, total: total),
            fileChannel: useFile)
        else { return }
        var sent: Int64 = 0
        var lastPercent = -1
        func report() {
            let percent = total == 0 ? 100 : Int(sent * 100 / total)
            if percent != lastPercent && (percent % 10 == 0 || percent == 100) {
                lastPercent = percent
                Log.info("[clipboard] 送信中 \(percent)%")
            }
        }
        if let files = snapshot.files {
            for (index, url) in files.enumerated() {
                let size = Int64((try? url.resourceValues(
                    forKeys: [.fileSizeKey]))?.fileSize ?? 0)
                guard peer.sendClipboard(
                    Self.fileBegin(id: id, index: index, size: size,
                                   name: url.lastPathComponent),
                    fileChannel: true),
                      let handle = try? FileHandle(forReadingFrom: url)
                else { return }
                var hasher = SHA256()
                var seq: UInt32 = 0
                while true {
                    let chunk = handle.readData(ofLength: Self.maxChunkBytes)
                    if chunk.isEmpty { break }
                    hasher.update(data: chunk)
                    guard peer.sendClipboard(
                        Self.chunk(id: id, seq: seq, data: chunk),
                        fileChannel: true)
                    else { try? handle.close(); return }
                    seq += 1
                    sent += Int64(chunk.count)
                    report()
                }
                try? handle.close()
                guard peer.sendClipboard(
                    Self.fileEnd(id: id, index: index,
                                 hash: Data(hasher.finalize())),
                    fileChannel: true)
                else { return }
            }
            _ = peer.sendClipboard(
                Self.end(id: id, hash: Data(count: 32)), fileChannel: true)
        } else if let payload = snapshot.payload {
            var seq: UInt32 = 0
            var offset = 0
            while offset < payload.count {
                let length = min(Self.maxChunkBytes, payload.count - offset)
                let chunk = payload.subdata(in: offset..<(offset + length))
                guard peer.sendClipboard(
                    Self.chunk(id: id, seq: seq, data: chunk),
                    fileChannel: false)
                else { return }
                seq += 1
                offset += length
                sent += Int64(length)
                report()
            }
            _ = peer.sendClipboard(
                Self.end(id: id, hash: Data(SHA256.hash(data: payload))),
                fileChannel: false)
        }
        Log.info("[clipboard] 送信完了 kind=\(snapshot.kind.rawValue) \(total)バイト")
    }

    // MARK: - 受信

    private final class Receiver {
        let id: UInt32
        let kind: Kind
        let fileCount: Int
        let totalSize: Int64
        var received: Int64 = 0
        var buffer = Data()
        var stagingDir: URL?
        var stagedFiles: [URL] = []
        var currentHandle: FileHandle?
        var currentPath: URL?
        var currentSize: Int64 = 0
        var currentReceived: Int64 = 0
        var currentHasher: SHA256?
        var nextIndex = 0
        var nextSeq: UInt32 = 0
        var lastPercent = -1

        init(id: UInt32, kind: Kind, fileCount: Int, totalSize: Int64) {
            self.id = id
            self.kind = kind
            self.fileCount = fileCount
            self.totalSize = totalSize
        }

        func close() {
            try? currentHandle?.close()
            currentHandle = nil
        }
    }

    private func onRemoteMessage(_ data: Data) {
        guard let message = Message.parse(data) else { return }
        lock.lock()
        defer { lock.unlock() }
        do {
            switch message {
            case .begin(let id, let kind, let fileCount, let total):
                try startReceive(id: id, kind: kind,
                                 fileCount: fileCount, total: total)
            case .fileBegin(let id, let index, let size, let name):
                try startFile(id: id, index: index, size: size, name: name)
            case .chunk(let id, let seq, let chunk):
                try receiveChunk(id: id, seq: seq, chunk: chunk)
            case .fileEnd(let id, let index, let hash):
                try finishFile(id: id, index: index, hash: hash)
            case .end(let id, let hash):
                try finishReceive(id: id, hash: hash)
            case .abort:
                Log.info("[clipboard] 受信が相手側で中止された")
                receiver?.close()
                receiver = nil
            case .progress:
                break
            case .dropTarget(let id, let x, let y):
                pendingDrops[id] = (x, y)
            }
        } catch {
            Log.error("[clipboard] 受信失敗: \(error)")
            receiver?.close()
            receiver = nil
        }
    }

    private enum ReceiveError: Error {
        case invalid(String)
    }

    private func require(_ id: UInt32) throws -> Receiver {
        guard let receiver, receiver.id == id else {
            throw ReceiveError.invalid("転送開始なしにデータが届いた")
        }
        return receiver
    }

    private func startReceive(
        id: UInt32, kind: Kind, fileCount: Int, total: Int64
    ) throws {
        receiver?.close()
        receiver = nil
        guard total >= 0, total <= kind.limit,
              fileCount >= 0, fileCount <= Self.maxFileCount,
              kind != .files || fileCount > 0
        else {
            Log.info("[clipboard] 受信を拒否（サイズ/件数が上限超過）")
            return
        }
        let r = Receiver(id: id, kind: kind, fileCount: fileCount, totalSize: total)
        if kind == .files {
            let dir = FileManager.default.urls(
                for: .applicationSupportDirectory, in: .userDomainMask)[0]
                .appendingPathComponent("DeskBridge/Staging", isDirectory: true)
            try FileManager.default.createDirectory(
                at: dir, withIntermediateDirectories: true)
            r.stagingDir = dir
        }
        receiver = r
        Log.info("[clipboard] 受信開始 kind=\(kind.rawValue) \(total)バイト")
    }

    private func startFile(
        id: UInt32, index: Int, size: Int64, name: String
    ) throws {
        let r = try require(id)
        guard r.kind == .files, index == r.nextIndex,
              size >= 0, size <= Self.maxFileBytes, r.currentHandle == nil,
              let dir = r.stagingDir
        else { throw ReceiveError.invalid("ファイル開始メッセージが不正") }
        let safe = Self.sanitize(name)
        let path = Self.uniquePath(dir: dir, name: safe)
        FileManager.default.createFile(atPath: path.path, contents: nil)
        r.currentPath = path
        r.currentHandle = try FileHandle(forWritingTo: path)
        r.currentSize = size
        r.currentReceived = 0
        r.currentHasher = SHA256()
        r.nextSeq = 0
    }

    private func receiveChunk(id: UInt32, seq: UInt32, chunk: Data) throws {
        let r = try require(id)
        guard seq == r.nextSeq else {
            throw ReceiveError.invalid("チャンク順序が不正")
        }
        r.nextSeq += 1
        if r.kind == .files {
            guard let handle = r.currentHandle,
                  r.currentReceived + Int64(chunk.count) <= r.currentSize
            else { throw ReceiveError.invalid("ファイルデータが宣言サイズ超過") }
            handle.write(chunk)
            r.currentHasher?.update(data: chunk)
            r.currentReceived += Int64(chunk.count)
        } else {
            guard r.received + Int64(chunk.count) <= r.totalSize else {
                throw ReceiveError.invalid("データが宣言サイズ超過")
            }
            r.buffer.append(chunk)
        }
        r.received += Int64(chunk.count)
        let percent = r.totalSize == 0 ? 100 : Int(r.received * 100 / r.totalSize)
        if percent != r.lastPercent && (percent % 10 == 0 || percent == 100) {
            r.lastPercent = percent
            Log.info("[clipboard] 受信中 \(percent)%")
            peer?.sendClipboard(
                Self.progress(id: r.id, received: r.received),
                fileChannel: r.kind == .files)
        }
    }

    private func finishFile(id: UInt32, index: Int, hash: Data) throws {
        let r = try require(id)
        guard r.currentHandle != nil, index == r.nextIndex,
              r.currentReceived == r.currentSize,
              let path = r.currentPath, var hasher = r.currentHasher
        else { throw ReceiveError.invalid("ファイル終了メッセージが不正") }
        let actual = Data(hasher.finalize())
        r.close()
        r.currentHasher = nil
        guard actual == hash else {
            try? FileManager.default.removeItem(at: path)
            throw ReceiveError.invalid("ファイルのハッシュ不一致")
        }
        r.stagedFiles.append(path)
        r.currentPath = nil
        r.nextIndex += 1
    }

    private func finishReceive(id: UInt32, hash: Data) throws {
        let r = try require(id)
        receiver = nil
        guard r.received == r.totalSize else {
            throw ReceiveError.invalid("受信サイズが宣言と不一致")
        }
        let kind = r.kind
        let buffer = r.buffer
        let files = r.stagedFiles
        let fileCount = r.fileCount
        let drop = pendingDrops.removeValue(forKey: id)
        DispatchQueue.main.async { [weak self] in
            guard let self else { return }
            self.applyingRemote = true
            defer {
                self.applyingRemote = false
                self.lastChangeCount = NSPasteboard.general.changeCount
            }
            let pasteboard = NSPasteboard.general
            switch kind {
            case .text:
                guard Data(SHA256.hash(data: buffer)) == hash,
                      let text = String(data: buffer, encoding: .utf8)
                else {
                    Log.error("[clipboard] テキストのハッシュ不一致")
                    return
                }
                pasteboard.clearContents()
                pasteboard.setString(text, forType: .string)
                self.lastSignature = "text:" + Self.sha256Hex(buffer)
            case .imagePng:
                guard Data(SHA256.hash(data: buffer)) == hash else {
                    Log.error("[clipboard] 画像のハッシュ不一致")
                    return
                }
                pasteboard.clearContents()
                pasteboard.setData(buffer, forType: .png)
                self.lastSignature = "image:" + Self.sha256Hex(buffer)
            case .files:
                guard files.count == fileCount else {
                    Log.error("[clipboard] ファイル数が宣言と不一致")
                    return
                }
                // 固定ステージングから最終保存先へ移す（IDフォルダは作らない）。
                // ドロップ先フォルダが分かればそこ、無ければダウンロード。
                let dest = drop.map { Self.dropFolder(x: $0.x, y: $0.y) }
                    ?? Self.downloadsDir
                let moved = Self.move(files, to: dest)
                pasteboard.clearContents()
                pasteboard.writeObjects(moved as [NSURL])
                self.lastSignature = nil
                Log.info("[clipboard] 保存先: \(dest.path)")
                Log.info("[clipboard] 受信完了 kind=\(kind.rawValue)（Cmd+Vで貼れます）")
                if let drop {
                    self.deliverDrop(files: moved, x: drop.x, y: drop.y)
                }
                return
            }
            Log.info("[clipboard] 受信完了 kind=\(kind.rawValue)（Cmd+Vで貼れます）")
        }
    }

    // MARK: - ドロップ受け渡し（段階B）


    private static var downloadsDir: URL {
        FileManager.default.urls(for: .downloadsDirectory, in: .userDomainMask)[0]
    }

    /// ステージングのファイルを保存先へ移す。同名はリネーム。
    /// 移動に失敗したファイルは元の場所のまま返す。
    private static func move(_ files: [URL], to dir: URL) -> [URL] {
        try? FileManager.default.createDirectory(
            at: dir, withIntermediateDirectories: true)
        return files.map { file in
            if file.deletingLastPathComponent().path == dir.path { return file }
            let dest = uniquePath(dir: dir, name: file.lastPathComponent)
            do {
                try FileManager.default.moveItem(at: file, to: dest)
                return dest
            } catch {
                Log.error("[clipboard] 保存先への移動失敗: \(error)")
                return file
            }
        }
    }

    /// ドロップ位置のフォルダを特定する。Finderウィンドウならその
    /// フォルダ、デスクトップなら ~/Desktop、それ以外はダウンロード。
    private static func dropFolder(x: UInt16, y: UInt16) -> URL {
        let point = point(x: x, y: y)
        var element: AXUIElement?
        guard AXUIElementCopyElementAtPosition(
            AXUIElementCreateSystemWide(),
            Float(point.x), Float(point.y), &element) == .success,
            var current = element
        else { return downloadsDir }
        var pid: pid_t = 0
        AXUIElementGetPid(current, &pid)
        let bundle = pid > 0
            ? NSRunningApplication(processIdentifier: pid)?.bundleIdentifier : nil
        guard bundle == "com.apple.finder" else { return downloadsDir }
        var sawWindow = false
        for _ in 0..<16 {
            for attr in [kAXDocumentAttribute, kAXFilenameAttribute,
                         kAXURLAttribute] {
                var value: CFTypeRef?
                if AXUIElementCopyAttributeValue(
                    current, attr as CFString, &value) == .success,
                   let url = fileURL(value) {
                    var isDir: ObjCBool = false
                    if FileManager.default.fileExists(
                        atPath: url.path, isDirectory: &isDir) {
                        return isDir.boolValue
                            ? url : url.deletingLastPathComponent()
                    }
                }
            }
            var role: CFTypeRef?
            if AXUIElementCopyAttributeValue(
                current, kAXRoleAttribute as CFString, &role) == .success,
               (role as? String) == (kAXWindowRole as String) {
                sawWindow = true
            }
            var parent: CFTypeRef?
            guard AXUIElementCopyAttributeValue(
                current, kAXParentAttribute as CFString, &parent) == .success,
                let parent, CFGetTypeID(parent) == AXUIElementGetTypeID()
            else { break }
            current = parent as! AXUIElement
        }
        if !sawWindow {
            return FileManager.default.urls(
                for: .desktopDirectory, in: .userDomainMask)[0]
        }
        return downloadsDir
    }

    private static func fileURL(_ value: CFTypeRef?) -> URL? {
        if let url = value as? URL, url.isFileURL { return url }
        if let str = value as? String {
            if str.hasPrefix("/") { return URL(fileURLWithPath: str) }
            if let url = URL(string: str), url.isFileURL { return url }
        }
        return nil
    }

    /// ドロップ位置のアプリへファイルを渡す。ペーストボード反映済みの
    /// 前提で、対象アプリを前面化してクリック＋Cmd+Vを合成する。
    /// Finder/デスクトップや特定失敗時はFinderで表示する。
    private func deliverDrop(files: [URL], x: UInt16, y: UInt16) {
        let point = Self.point(x: x, y: y)
        var pid: pid_t = 0
        let systemWide = AXUIElementCreateSystemWide()
        var element: AXUIElement?
        if AXUIElementCopyElementAtPosition(
            systemWide, Float(point.x), Float(point.y), &element) == .success,
           let element {
            AXUIElementGetPid(element, &pid)
        }
        let app = pid > 0
            ? NSRunningApplication(processIdentifier: pid) : nil
        guard let app, app.bundleIdentifier != "com.apple.finder",
              app.bundleIdentifier != Bundle.main.bundleIdentifier
        else {
            Log.info("[clipboard] ドロップ先はFinder/不明のためFinderで表示")
            NSWorkspace.shared.activateFileViewerSelecting(files)
            return
        }
        Log.info("[clipboard] ドロップ先アプリへ貼り付け: "
            + "\(app.localizedName ?? "?")")
        app.activate()
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.35) {
            let source = CGEventSource(stateID: .combinedSessionState)
            for type in [CGEventType.leftMouseDown, .leftMouseUp] {
                CGEvent(mouseEventSource: source, mouseType: type,
                        mouseCursorPosition: point, mouseButton: .left)?
                    .post(tap: .cghidEventTap)
            }
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.15) {
                for down in [true, false] {
                    guard let event = CGEvent(
                        keyboardEventSource: source, virtualKey: 9,
                        keyDown: down) else { continue }
                    event.flags = .maskCommand
                    event.post(tap: .cghidEventTap)
                }
            }
        }
    }

    /// 正規化座標0–65535 → 対象ディスプレイのポイント座標。
    /// 入力注入（InputInjector.point）と同じ変換。
    private static func point(x: UInt16, y: UInt16) -> CGPoint {
        var bounds = ClamshellManager.shared.preferredDisplayID
            .map { CGDisplayBounds($0) } ?? CGDisplayBounds(CGMainDisplayID())
        if bounds.width <= 0 || bounds.height <= 0 {
            bounds = CGDisplayBounds(CGMainDisplayID())
        }
        return CGPoint(
            x: bounds.origin.x + Double(x) / 65_535.0 * max(bounds.width - 1, 0),
            y: bounds.origin.y + Double(y) / 65_535.0 * max(bounds.height - 1, 0))
    }

    // MARK: - ユーティリティ

    static func sanitize(_ name: String) -> String {
        var base = name.replacingOccurrences(of: "\\", with: "/")
        if let slash = base.lastIndex(of: "/") {
            base = String(base[base.index(after: slash)...])
        }
        let cleaned = String(base.unicodeScalars.filter {
            $0.value >= 0x20 && $0.value != 0x7f
                && !"<>:\"|?*".unicodeScalars.contains($0)
        }).trimmingCharacters(in: CharacterSet(charactersIn: " ."))
        if cleaned.isEmpty { return "file" }
        return String(cleaned.prefix(200))
    }

    private static func uniquePath(dir: URL, name: String) -> URL {
        var candidate = dir.appendingPathComponent(name)
        if !FileManager.default.fileExists(atPath: candidate.path) {
            return candidate
        }
        let stem = (name as NSString).deletingPathExtension
        let ext = (name as NSString).pathExtension
        var i = 1
        while true {
            let fileName = ext.isEmpty ? "\(stem) (\(i))" : "\(stem) (\(i)).\(ext)"
            candidate = dir.appendingPathComponent(fileName)
            if !FileManager.default.fileExists(atPath: candidate.path) {
                return candidate
            }
            i += 1
        }
    }

    private static func sha256Hex(_ data: Data) -> String {
        SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined()
    }

    // MARK: - ワイヤ形式（protocol/SPEC.md）

    private static func header(_ type: UInt16, payload: Int) -> Data {
        var data = Data(count: 4 + payload)
        data[0] = UInt8(type & 0xff)
        data[1] = UInt8(type >> 8)
        data[2] = 1
        return data
    }

    private static func putU16(_ data: inout Data, _ offset: Int, _ value: UInt16) {
        data[offset] = UInt8(value & 0xff)
        data[offset + 1] = UInt8(value >> 8)
    }

    private static func putU32(_ data: inout Data, _ offset: Int, _ value: UInt32) {
        for i in 0..<4 { data[offset + i] = UInt8((value >> (8 * i)) & 0xff) }
    }

    private static func putU64(_ data: inout Data, _ offset: Int, _ value: UInt64) {
        for i in 0..<8 { data[offset + i] = UInt8((value >> (8 * i)) & 0xff) }
    }

    private static func begin(
        id: UInt32, kind: Kind, fileCount: Int, total: Int64
    ) -> Data {
        var data = header(0x0020, payload: 15)
        putU32(&data, 4, id)
        data[8] = kind.rawValue
        putU16(&data, 9, UInt16(fileCount))
        putU64(&data, 11, UInt64(total))
        return data
    }

    private static func fileBegin(
        id: UInt32, index: Int, size: Int64, name: String
    ) -> Data {
        let nameBytes = Data(name.utf8)
        var data = header(0x0021, payload: 16 + nameBytes.count)
        putU32(&data, 4, id)
        putU16(&data, 8, UInt16(index))
        putU64(&data, 10, UInt64(size))
        putU16(&data, 18, UInt16(nameBytes.count))
        data.replaceSubrange(20..<(20 + nameBytes.count), with: nameBytes)
        return data
    }

    private static func chunk(id: UInt32, seq: UInt32, data chunk: Data) -> Data {
        var data = header(0x0022, payload: 8 + chunk.count)
        putU32(&data, 4, id)
        putU32(&data, 8, seq)
        data.replaceSubrange(12..<(12 + chunk.count), with: chunk)
        return data
    }

    private static func fileEnd(id: UInt32, index: Int, hash: Data) -> Data {
        var data = header(0x0023, payload: 38)
        putU32(&data, 4, id)
        putU16(&data, 8, UInt16(index))
        data.replaceSubrange(10..<42, with: hash.prefix(32))
        return data
    }

    private static func end(id: UInt32, hash: Data) -> Data {
        var data = header(0x0024, payload: 36)
        putU32(&data, 4, id)
        data.replaceSubrange(8..<40, with: hash.prefix(32))
        return data
    }

    private static func progress(id: UInt32, received: Int64) -> Data {
        var data = header(0x0026, payload: 12)
        putU32(&data, 4, id)
        putU64(&data, 8, UInt64(received))
        return data
    }

    private enum Message {
        case begin(id: UInt32, kind: Kind, fileCount: Int, total: Int64)
        case fileBegin(id: UInt32, index: Int, size: Int64, name: String)
        case chunk(id: UInt32, seq: UInt32, data: Data)
        case fileEnd(id: UInt32, index: Int, hash: Data)
        case end(id: UInt32, hash: Data)
        case abort(id: UInt32)
        case progress(id: UInt32, received: Int64)
        case dropTarget(id: UInt32, x: UInt16, y: UInt16)

        static func parse(_ data: Data) -> Message? {
            let bytes = [UInt8](data)
            guard bytes.count >= 4, bytes[2] == 1 else { return nil }
            let type = UInt16(bytes[0]) | (UInt16(bytes[1]) << 8)
            let p = Array(bytes.dropFirst(4))
            func u16(_ o: Int) -> UInt16 {
                UInt16(p[o]) | (UInt16(p[o + 1]) << 8)
            }
            func u32(_ o: Int) -> UInt32 {
                (0..<4).reduce(0) { $0 | (UInt32(p[o + $1]) << (8 * $1)) }
            }
            func u64(_ o: Int) -> UInt64 {
                (0..<8).reduce(0) { $0 | (UInt64(p[o + $1]) << (8 * $1)) }
            }
            switch type {
            case 0x0020:
                guard p.count >= 15, let kind = Kind(rawValue: p[4])
                else { return nil }
                return .begin(id: u32(0), kind: kind,
                              fileCount: Int(u16(5)), total: Int64(u64(7)))
            case 0x0021:
                guard p.count >= 16 else { return nil }
                let nameLen = Int(u16(14))
                guard nameLen <= 512, p.count >= 16 + nameLen,
                      let name = String(
                        bytes: p[16..<(16 + nameLen)], encoding: .utf8)
                else { return nil }
                return .fileBegin(id: u32(0), index: Int(u16(4)),
                                  size: Int64(u64(6)), name: name)
            case 0x0022:
                guard p.count >= 8, p.count - 8 <= ClipboardSync.maxChunkBytes
                else { return nil }
                return .chunk(id: u32(0), seq: u32(4), data: Data(p.dropFirst(8)))
            case 0x0023:
                guard p.count >= 38 else { return nil }
                return .fileEnd(id: u32(0), index: Int(u16(4)),
                                hash: Data(p[6..<38]))
            case 0x0024:
                guard p.count >= 36 else { return nil }
                return .end(id: u32(0), hash: Data(p[4..<36]))
            case 0x0025:
                guard p.count >= 5 else { return nil }
                return .abort(id: u32(0))
            case 0x0026:
                guard p.count >= 12 else { return nil }
                return .progress(id: u32(0), received: Int64(u64(4)))
            case 0x0027:
                guard p.count >= 8 else { return nil }
                return .dropTarget(id: u32(0), x: u16(4), y: u16(6))
            default:
                return nil
            }
        }
    }
}
