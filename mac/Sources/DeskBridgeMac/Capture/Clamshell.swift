import AppKit
import CoreGraphics
import Foundation
import IOKit
import IOKit.ps
import IOKit.pwr_mgt

/// クラムシェル対応 (DESIGN §16)。
///
/// 方式はソフトウェア仮想ディスプレイ (CGVirtualDisplay, private API)。
/// 私的ヘッダに依存せず NSClassFromString + KVC/IMP で実行時ルックアップ
/// するため、将来の macOS で API が消えても「生成失敗」として劣化する
/// だけで起動不能にはならない。ダミープラグ方式は公開 API の範囲で
/// 安定だがポート占有と EDID 依存があるため、まずこちらを採用する
/// (スパイク spikes/clamshell で生成成功を実測)。
///
/// 運用前提: 電源接続。蓋閉じスリープは「外部ディスプレイ + 電源」が
/// 条件で、仮想ディスプレイが外部扱いになるかは実機の蓋閉じ確認が要る。
/// 合わせて IOPMAssertion でアイドルスリープも抑止する。
///
/// 表示先の切替: 蓋が開いている間は内蔵をキャプチャし、蓋閉じ (または
/// 内蔵消失) で仮想へ切り替える。蓋を開け直すと内蔵へ戻る。
final class ClamshellManager {
    static let shared = ClamshellManager()

    /// 表示先が変わり得る変化 (蓋開閉・ディスプレイ増減) で呼ばれる。
    var onDisplayEnvironmentChanged: (() -> Void)?

    private let lock = NSLock()
    private var virtualDisplay: NSObject?
    private var virtualDisplayID: CGDirectDisplayID = 0
    private var sleepAssertion: IOPMAssertionID = 0
    private var lidTimer: DispatchSourceTimer?
    private var lastLidClosed: Bool?
    private var reconfigCallbackRegistered = false
    private var lastCreateAttempt = Date.distantPast
    private var serialCounter = 0
    private var createInFlight = false
    private var lastModeHealAttempt = Date.distantPast
    private var pendingNotify: DispatchWorkItem?
    /// 集約中の最初の変化時刻 (メインキューでのみ触る)。
    private var pendingNotifyFirstAt: Date?
    /// モード自己修復チェーンの同時実行を1本に制限する。
    private var modeHealInFlight = false
    private var lastOnACPower: Bool?

    private init() {}

    var isEnabled: Bool { AgentConfig.clamshellEnabled }

    /// キャプチャ・入力座標の対象として優先すべき displayID。
    /// nil なら従来どおり内蔵優先。
    var preferredDisplayID: CGDirectDisplayID? {
        guard isEnabled else { return nil }
        lock.lock()
        let virtualID = virtualDisplayID
        lock.unlock()
        guard virtualID != 0 else { return nil }
        // 蓋閉じ中、または内蔵がアクティブ一覧に無いときだけ仮想を使う。
        // 蓋開け中は内蔵のデスクトップをそのまま見せる。
        if Self.isLidClosed() || !Self.hasActiveBuiltinDisplay() {
            return virtualID
        }
        return nil
    }

    var statusLabel: String {
        guard isEnabled else { return "オフ" }
        lock.lock()
        let virtualID = virtualDisplayID
        lock.unlock()
        if virtualID == 0 { return "オン (仮想ディスプレイ生成失敗)" }
        // 蓋閉じスリープ回避は「外部ディスプレイ + 電源接続」が条件。
        // バッテリー駆動では仮想があっても蓋を閉じるとスリープし、
        // 「クラムシェルが起動しない」ように見える (2026-12-17 実測:
        // 新版反映後に電源が抜けており Battery Power だった)
        if !Self.isOnACPower() {
            return "オン (電源未接続: 蓋を閉じるとスリープします)"
        }
        return Self.isLidClosed()
            ? "オン (蓋閉じ・仮想ディスプレイ配信中)"
            : "オン (蓋開け・内蔵配信、蓋閉じで切替)"
    }

    /// 設定変更・起動時に呼ぶ。冪等。
    func applySetting() {
        if isEnabled {
            createVirtualDisplayIfNeeded()
            acquireSleepAssertion()
            startLidWatch()
            registerReconfigCallback()
        } else {
            stopLidWatch()
            releaseSleepAssertion()
            lock.lock()
            virtualDisplay = nil  // 解放で仮想ディスプレイは消える
            virtualDisplayID = 0
            lock.unlock()
            Log.info("[clamshell] 無効化。仮想ディスプレイを破棄")
        }
        scheduleEnvironmentChangedNotification()
    }

    /// 構成変化通知を700ms集約する。蓋閉じ時は内蔵削除・仮想追加・
    /// 主ディスプレイ切替・モード設定が連続発火し、そのたびに
    /// キャプチャ全再構成が走ると映像停止・IDR待ちが連鎖するため。
    ///
    /// ただし集約には上限を設け、最初の変化から最大1.5秒で必ず
    /// 発火する。自己修復のモード再試行が構成変化を発火し続けると、
    /// 「最後の変化から700ms」だけでは通知が永久に先送りされ、
    /// キャプチャ再構成・入力対象切替が一度も走らず「クラムシェルが
    /// 起動しない」状態になる (2026-12-17実測)。モードが定着しなく
    /// ても切替通知は止めない。
    func scheduleEnvironmentChangedNotification() {
        DispatchQueue.main.async { [weak self] in
            guard let self else { return }
            let now = Date()
            let firstAt = self.pendingNotifyFirstAt ?? now
            self.pendingNotifyFirstAt = firstAt
            self.pendingNotify?.cancel()
            let work = DispatchWorkItem { [weak self] in
                self?.pendingNotify = nil
                self?.pendingNotifyFirstAt = nil
                self?.onDisplayEnvironmentChanged?()
            }
            self.pendingNotify = work
            let delay = min(0.7, max(0, 1.5 - now.timeIntervalSince(firstAt)))
            DispatchQueue.main.asyncAfter(
                deadline: .now() + delay, execute: work)
        }
    }

    // MARK: - 仮想ディスプレイ

    /// 内蔵ディスプレイの論理サイズ (pt) と物理サイズ (mm)。
    /// 仮想ディスプレイはこれに合わせ、蓋開け時と同じコンテンツの
    /// 大きさで見えるようにする。配信解像度 (1920×1200 等) とは別物:
    /// 旧実装は仮想の論理サイズも 1920×1200pt にしていたため、内蔵
    /// 1680×1050pt よりデスクトップが広く、コンテンツが約 7/8 に
    /// 小さく表示されていた (2026-12-17 本人実測)。
    private struct BuiltinGeometry {
        let logicalWidth: Int
        let logicalHeight: Int
        let millimeters: CGSize
        /// 内蔵を実際に観測できたか。蓋閉じ中は内蔵がオンライン一覧から
        /// 消えるため観測できず、保存値/既定値になる。この場合は既存の
        /// 仮想ディスプレイとサイズが食い違っても作り直してはいけない
        /// (本人のスケーリング設定が既定1680×1050と違うと、蓋を閉じる
        /// たびに不一致→破棄→再生成失敗を繰り返す。2026-12-17実測)。
        let observed: Bool
    }

    private static func builtinGeometry() -> BuiltinGeometry {
        // 蓋閉じ中は内蔵がアクティブ一覧から消えるためオンライン一覧で探す
        var ids = [CGDirectDisplayID](repeating: 0, count: 16)
        var count: UInt32 = 0
        if CGGetOnlineDisplayList(UInt32(ids.count), &ids, &count) == .success,
           let builtin = ids.prefix(Int(count)).first(where: {
               CGDisplayIsBuiltin($0) != 0
           }) {
            let bounds = CGDisplayBounds(builtin)
            let mm = CGDisplayScreenSize(builtin)
            if bounds.width > 0, bounds.height > 0, mm.width > 0 {
                let geometry = BuiltinGeometry(
                    logicalWidth: Int(bounds.width),
                    logicalHeight: Int(bounds.height),
                    millimeters: mm, observed: true)
                Self.persistGeometry(geometry)
                return geometry
            }
        }
        // 蓋閉じ中など内蔵を観測できないときは、前回観測した値を保存
        // しておいたものを使う。無ければ M1 MacBook Air 内蔵の既定
        // (1680×1050pt / 約286×179mm)。
        if let saved = Self.savedGeometry() { return saved }
        return BuiltinGeometry(
            logicalWidth: 1680, logicalHeight: 1050,
            millimeters: CGSize(width: 286.4, height: 179.0),
            observed: false)
    }

    private static let geometryDefaultsKey = "clamshellBuiltinGeometry"

    private static func persistGeometry(_ geometry: BuiltinGeometry) {
        UserDefaults.standard.set(
            [geometry.logicalWidth, geometry.logicalHeight,
             Int(geometry.millimeters.width * 10),
             Int(geometry.millimeters.height * 10)],
            forKey: geometryDefaultsKey)
    }

    private static func savedGeometry() -> BuiltinGeometry? {
        guard let values = UserDefaults.standard
                .array(forKey: geometryDefaultsKey) as? [Int],
              values.count == 4, values[0] > 0, values[1] > 0
        else { return nil }
        return BuiltinGeometry(
            logicalWidth: values[0], logicalHeight: values[1],
            millimeters: CGSize(
                width: Double(values[2]) / 10,
                height: Double(values[3]) / 10),
            observed: false)
    }

    private func createVirtualDisplayIfNeeded() {
        // 蓋監視タイマー・設定変更・構成変化から同時に呼ばれても
        // 生成は1つだけにする (並行生成は増殖の原因になる)
        lock.lock()
        if createInFlight {
            lock.unlock()
            return
        }
        createInFlight = true
        lock.unlock()
        defer {
            lock.lock()
            createInFlight = false
            lock.unlock()
        }
        let geometry = Self.builtinGeometry()
        lock.lock()
        let existingID = virtualDisplayID
        lock.unlock()
        if existingID != 0 {
            // 内蔵を実際に観測できて、かつスケーリング設定が変わって
            // いた場合だけ作り直す。蓋閉じ中 (未観測) の推測値との
            // 不一致では破棄しない。
            let bounds = CGDisplayBounds(existingID)
            // 旧生成方式の仮想は論理サイズが合っていても
            // backingScale 1.0 (画素=論理) で荒い。画素数が論理の
            // 2倍未満なら作り直して HiDPI 化する
            if Self.modeMatches(displayID: existingID, geometry: geometry) {
                return
            }
            // モード不一致 (800×500固定等) は破棄・再生成ではなく
            // モード再設定で自己修復する。蓋閉じ中でも保存ジオメトリ
            // 基準で直す。再生成は仮想が一瞬消えて蓋閉じスリープや
            // 構成変化連鎖の引き金になるため、内蔵を観測できて
            // スケーリング設定自体が変わった蓋開け中だけに限る。
            let logicalChanged = geometry.observed
                && (Int(bounds.width) != geometry.logicalWidth
                    || Int(bounds.height) != geometry.logicalHeight)
            if !(logicalChanged && !Self.isLidClosed()) {
                Log.info("[clamshell] 仮想モード不一致 "
                    + "(\(Int(bounds.width))×\(Int(bounds.height))pt)。"
                    + "モード再設定で自己修復")
                applyHiDPIMode(
                    displayID: existingID, geometry: geometry)
                return
            }
            Log.info("[clamshell] 仮想ディスプレイの論理サイズ不一致 "
                + "(\(Int(bounds.width))×\(Int(bounds.height))pt != "
                + "\(geometry.logicalWidth)×\(geometry.logicalHeight)pt)。"
                + "作り直す")
        }
        // 生成失敗時は蓋開閉を待たず、監視タイマーから定期的に再試行
        // できるよう試行時刻を残す (間隔は呼び出し側で絞る)。
        lock.lock()
        lastCreateAttempt = Date()
        serialCounter += 1
        let serial = serialCounter
        lock.unlock()
        guard let display = Self.makeVirtualDisplay(
            geometry: geometry, serial: serial)
        else {
            Log.error("[clamshell] 仮想ディスプレイ生成失敗。"
                + "既存の仮想ディスプレイは維持し、定期的に再試行する")
            return
        }
        let displayID = (display.value(forKey: "displayID") as? NSNumber)?
            .uint32Value ?? 0
        guard displayID != 0 else {
            Log.error("[clamshell] 仮想ディスプレイの displayID が 0。"
                + "既存を維持し、定期的に再試行する")
            return
        }
        // 新規生成が成功してから旧を解放する。同じ product/vendor/serial
        // の仮想ディスプレイが残っていると init が失敗するため
        // (実機プローブで確認)、serial は生成ごとに変える。
        lock.lock()
        virtualDisplay = display
        virtualDisplayID = displayID
        lock.unlock()
        applyHiDPIMode(displayID: displayID, geometry: geometry)
        let bounds = CGDisplayBounds(displayID)
        Log.info("[clamshell] 仮想ディスプレイ生成 id=\(displayID) "
            + "論理 \(Int(bounds.width))×\(Int(bounds.height))pt "
            + "(内蔵 \(geometry.logicalWidth)×\(geometry.logicalHeight)pt "
            + "に一致、電源接続が前提)")
    }

    /// 生成直後は macOS が同名ディスプレイの保存モード (旧方式の
    /// 1920×1200@1x 等) を復元することがあるため、論理サイズ=
    /// 内蔵・画素=2倍の HiDPI モードを明示的に選ぶ。
    /// 現在のモードが論理=内蔵・画素=2倍 (HiDPI) になっているか。
    private static func modeMatches(
        displayID: CGDirectDisplayID, geometry: BuiltinGeometry
    ) -> Bool {
        guard let mode = CGDisplayCopyDisplayMode(displayID) else {
            return false
        }
        return mode.width == geometry.logicalWidth
            && mode.height == geometry.logicalHeight
            && mode.pixelWidth >= geometry.logicalWidth * 2
            && mode.pixelHeight >= geometry.logicalHeight * 2
    }

    /// 自己修復チェーンは同時実行1本だけ。再試行間隔は通知集約
    /// (700ms) より長い1秒にし、モード設定の構成変化で切替通知が
    /// 先送りされ続けないようにする (集約側にも上限1.5秒あり)。
    private func applyHiDPIMode(
        displayID: CGDirectDisplayID, geometry: BuiltinGeometry,
        attempt: Int = 0
    ) {
        lock.lock()
        if attempt == 0 {
            if modeHealInFlight {
                lock.unlock()
                return
            }
            modeHealInFlight = true
        }
        lock.unlock()
        func finish() {
            lock.lock()
            modeHealInFlight = false
            lock.unlock()
        }
        if Self.modeMatches(displayID: displayID, geometry: geometry) {
            finish()
            return
        }
        let options = [kCGDisplayShowDuplicateLowResolutionModes: true]
            as CFDictionary
        guard let modes = CGDisplayCopyAllDisplayModes(displayID, options)
                as? [CGDisplayMode],
              let mode = modes.first(where: {
                  $0.width == geometry.logicalWidth
                      && $0.height == geometry.logicalHeight
                      && $0.pixelWidth == geometry.logicalWidth * 2
                      && $0.pixelHeight == geometry.logicalHeight * 2
              })
        else {
            // 生成直後はモード一覧が未確定で見つからないことがある
            // (実測)。少し待って再試行する
            if attempt < 10 {
                DispatchQueue.main.asyncAfter(deadline: .now() + 1.0) {
                    [weak self] in
                    self?.applyHiDPIMode(
                        displayID: displayID, geometry: geometry,
                        attempt: attempt + 1)
                }
                return
            }
            Log.error("[clamshell] HiDPIモードが見つからない "
                + "(\(geometry.logicalWidth)×\(geometry.logicalHeight)pt / "
                + "画素\(geometry.logicalWidth * 2)×"
                + "\(geometry.logicalHeight * 2))")
            finish()
            return
        }
        let result = CGDisplaySetDisplayMode(displayID, mode, nil)
        Log.info("[clamshell] HiDPIモード設定 "
            + "\(mode.width)×\(mode.height)pt 画素"
            + "\(mode.pixelWidth)×\(mode.pixelHeight) result=\(result.rawValue)")
        // 設定が反映されないまま固定されることがあるため検証し、
        // 未反映なら再試行する (監視タイマーの自己修復でも拾う)
        if !Self.modeMatches(displayID: displayID, geometry: geometry),
           attempt < 10 {
            DispatchQueue.main.asyncAfter(deadline: .now() + 1.0) {
                [weak self] in
                self?.applyHiDPIMode(
                    displayID: displayID, geometry: geometry,
                    attempt: attempt + 1)
            }
        } else {
            finish()
        }
    }

    /// CGVirtualDisplay 系 private クラスを実行時ルックアップで生成する。
    /// モードは論理サイズそのもの、maxPixels は論理の2倍、hiDPI=1 と
    /// すると、論理サイズが内蔵と一致したまま backingScale 2.0
    /// (画素3360×2100) になる (2026-12-17実機プローブ)。
    /// 旧方式 (モード=論理の2倍・maxPixels=モード寸法) では論理は
    /// 合うが backingScale 1.0 で、クラムシェル時に描画が荒くなった。
    private static func makeVirtualDisplay(
        geometry: BuiltinGeometry, serial: Int
    ) -> NSObject? {
        let width = geometry.logicalWidth
        let height = geometry.logicalHeight
        guard let descriptorClass = NSClassFromString(
                "CGVirtualDisplayDescriptor") as? NSObject.Type,
              let modeClass = NSClassFromString(
                "CGVirtualDisplayMode") as? NSObject.Type,
              let settingsClass = NSClassFromString(
                "CGVirtualDisplaySettings") as? NSObject.Type,
              let displayClass = NSClassFromString(
                "CGVirtualDisplay") as? NSObject.Type
        else { return nil }

        let descriptor = descriptorClass.init()
        descriptor.setValue("DeskBridge Virtual", forKey: "name")
        descriptor.setValue(width * 2, forKey: "maxPixelsWide")
        descriptor.setValue(height * 2, forKey: "maxPixelsHigh")
        // 物理サイズも内蔵に合わせる (インチ数・dpi 認識を揃える)
        descriptor.setValue(
            NSValue(size: geometry.millimeters),
            forKey: "sizeInMillimeters")
        descriptor.setValue(0xDB01, forKey: "productID")
        descriptor.setValue(0xDB02, forKey: "vendorID")
        descriptor.setValue(serial, forKey: "serialNum")
        descriptor.setValue(DispatchQueue.main, forKey: "queue")

        guard let mode = makeObject(
            modeClass, selector: "initWithWidth:height:refreshRate:",
            args: [UInt(width), UInt(height), 60.0])
        else { return nil }
        let settings = settingsClass.init()
        settings.setValue([mode], forKey: "modes")
        settings.setValue(1, forKey: "hiDPI")

        guard let display = makeObject(
            displayClass, selector: "initWithDescriptor:", args: [descriptor])
            as? NSObject
        else { return nil }
        let applySel = NSSelectorFromString("applySettings:")
        typealias Apply = @convention(c) (AnyObject, Selector, AnyObject) -> Bool
        guard let imp = display.method(for: applySel),
              unsafeBitCast(imp, to: Apply.self)(display, applySel, settings)
        else { return nil }
        return display
    }

    /// alloc + 指定 init を IMP 経由で呼ぶ。引数は最大3個
    /// (UInt, UInt, Double) か (AnyObject) のどちらか。
    ///
    /// alloc/init は合わせて +1 の所有権を返す (init が alloc の
    /// 所有権を引き継ぐ)。@convention(c) の戻り値を AnyObject として
    /// 受けると ARC は +0 (autorelease 済み) とみなすため、参照が
    /// 1つ漏れてオブジェクトが永遠に解放されない。CGVirtualDisplay
    /// ではこれが「作り直すたびに旧仮想ディスプレイが残り (1)(2)(3)
    /// と増殖する」不具合になった (2026-12-17実測)。
    ///
    /// 逆に alloc と init の両方を takeRetainedValue すると、実参照
    /// 1つに対して ARC が2回解放し、解放済みオブジェクトへの
    /// アクセスでクラッシュする (同日、起動直後クラッシュで実測)。
    /// 所有権は init 結果の takeRetainedValue 1回だけ引き渡す。
    /// alloc 側は Unmanaged のまま保持し、init へ渡す。
    private static func makeObject(
        _ cls: NSObject.Type, selector: String, args: [Any]
    ) -> AnyObject? {
        let allocSel = NSSelectorFromString("alloc")
        typealias Alloc = @convention(c) (AnyObject, Selector)
            -> Unmanaged<AnyObject>
        guard let allocImp = (cls as AnyObject).method(for: allocSel)
        else { return nil }
        let allocatedRef = unsafeBitCast(allocImp, to: Alloc.self)(
            cls, allocSel)
        let allocated = allocatedRef.takeUnretainedValue()
        let sel = NSSelectorFromString(selector)
        guard let imp = allocated.method(for: sel) else {
            // init を呼べない場合は alloc の所有権をここで解放する
            allocatedRef.release()
            return nil
        }
        if args.count == 1, let object = args[0] as? AnyObject {
            typealias Init1 = @convention(c) (AnyObject, Selector, AnyObject)
                -> Unmanaged<AnyObject>?
            return unsafeBitCast(imp, to: Init1.self)(allocated, sel, object)?
                .takeRetainedValue()
        }
        if args.count == 3,
           let a = args[0] as? UInt, let b = args[1] as? UInt,
           let c = args[2] as? Double {
            typealias Init3 = @convention(c)
                (AnyObject, Selector, UInt, UInt, Double)
                -> Unmanaged<AnyObject>?
            return unsafeBitCast(imp, to: Init3.self)(allocated, sel, a, b, c)?
                .takeRetainedValue()
        }
        allocatedRef.release()
        return nil
    }

    // MARK: - スリープ抑止・蓋検出・構成変化

    private func acquireSleepAssertion() {
        lock.lock()
        let held = sleepAssertion != 0
        lock.unlock()
        guard !held else { return }
        var assertionID: IOPMAssertionID = 0
        // PreventUserIdleSystemSleep はアイドル起因のみ。蓋閉じ直後の
        // システムスリープも抑えるため PreventSystemSleep を使う
        // (電源接続時のみ有効。バッテリー時は蓋閉じスリープが優先)
        let result = IOPMAssertionCreateWithName(
            kIOPMAssertionTypePreventSystemSleep as CFString,
            IOPMAssertionLevel(kIOPMAssertionLevelOn),
            "DeskBridge クラムシェル配信" as CFString,
            &assertionID)
        if result == kIOReturnSuccess {
            lock.lock()
            sleepAssertion = assertionID
            lock.unlock()
            Log.info("[clamshell] スリープ抑止アサーション取得")
        } else {
            Log.error("[clamshell] スリープ抑止アサーション取得失敗 (\(result))")
        }
    }

    private func releaseSleepAssertion() {
        lock.lock()
        let assertionID = sleepAssertion
        sleepAssertion = 0
        lock.unlock()
        if assertionID != 0 {
            IOPMAssertionRelease(assertionID)
        }
    }

    /// AppleClamshellState を1秒間隔で監視する (通知登録より単純で確実)。
    private func startLidWatch() {
        lock.lock()
        let watching = lidTimer != nil
        lock.unlock()
        guard !watching else { return }
        lastLidClosed = Self.isLidClosed()
        let timer = DispatchSource.makeTimerSource(
            queue: DispatchQueue.global(qos: .utility))
        timer.schedule(deadline: .now() + 1, repeating: 1)
        timer.setEventHandler { [weak self] in
            guard let self else { return }
            let closed = Self.isLidClosed()
            // 生成失敗中は蓋開閉を待たず5秒間隔で再試行する
            self.lock.lock()
            let failed = self.virtualDisplayID == 0
            let sinceAttempt = Date().timeIntervalSince(self.lastCreateAttempt)
            self.lock.unlock()
            if failed, sinceAttempt >= 5 {
                self.createVirtualDisplayIfNeeded()
                self.scheduleEnvironmentChangedNotification()
            }
            // モード不一致の定期自己修復 (5秒間隔)。蓋閉じ中でも
            // 保存ジオメトリ基準で再設定し、800×500固定を解消する
            self.lock.lock()
            let virtualID = self.virtualDisplayID
            let sinceHeal = Date().timeIntervalSince(
                self.lastModeHealAttempt)
            self.lock.unlock()
            if virtualID != 0, sinceHeal >= 5 {
                let geometry = Self.builtinGeometry()
                if !Self.modeMatches(
                    displayID: virtualID, geometry: geometry) {
                    self.lock.lock()
                    self.lastModeHealAttempt = Date()
                    self.lock.unlock()
                    Log.info("[clamshell] 仮想モード不一致を定期検出。"
                        + "自己修復を試行")
                    applyHiDPIMode(
                        displayID: virtualID, geometry: geometry)
                }
            }
            let onAC = Self.isOnACPower()
            if onAC != self.lastOnACPower {
                if self.lastOnACPower != nil {
                    Log.info("[clamshell] 電源状態変化: "
                        + (onAC ? "AC接続" : "バッテリー駆動 "
                            + "(蓋を閉じるとスリープします)"))
                }
                self.lastOnACPower = onAC
            }
            if closed != self.lastLidClosed {
                self.lastLidClosed = closed
                Log.info("[clamshell] 蓋状態変化: \(closed ? "閉じ" : "開け")")
                // 仮想が消えていたら作り直してから切替を通知する
                self.createVirtualDisplayIfNeeded()
                self.scheduleEnvironmentChangedNotification()
            }
        }
        timer.resume()
        lock.lock()
        lidTimer = timer
        lock.unlock()
    }

    private func stopLidWatch() {
        lock.lock()
        let timer = lidTimer
        lidTimer = nil
        lock.unlock()
        timer?.cancel()
    }

    private func registerReconfigCallback() {
        lock.lock()
        let registered = reconfigCallbackRegistered
        reconfigCallbackRegistered = true
        lock.unlock()
        guard !registered else { return }
        CGDisplayRegisterReconfigurationCallback(
            { _, flags, _ in
                // 追加・削除・モード変更の完了時だけ通知する
                let interesting: CGDisplayChangeSummaryFlags = [
                    .addFlag, .removeFlag, .setModeFlag, .setMainFlag,
                ]
                guard !flags.intersection(interesting).isEmpty,
                      !flags.contains(.beginConfigurationFlag)
                else { return }
                ClamshellManager.shared
                    .scheduleEnvironmentChangedNotification()
            }, nil)
    }

    /// IORegistry の AppleClamshellState。取得できなければ開け扱い。
    static func isLidClosed() -> Bool {
        let service = IOServiceGetMatchingService(
            kIOMainPortDefault, IOServiceMatching("IOPMrootDomain"))
        guard service != 0 else { return false }
        defer { IOObjectRelease(service) }
        guard let value = IORegistryEntryCreateCFProperty(
            service, "AppleClamshellState" as CFString,
            kCFAllocatorDefault, 0)?.takeRetainedValue() as? Bool
        else { return false }
        return value
    }

    private static func hasActiveBuiltinDisplay() -> Bool {
        var ids = [CGDirectDisplayID](repeating: 0, count: 16)
        var count: UInt32 = 0
        guard CGGetActiveDisplayList(
            UInt32(ids.count), &ids, &count) == .success
        else { return true }
        return ids.prefix(Int(count)).contains { CGDisplayIsBuiltin($0) != 0 }
    }

    /// AC電源に接続されているか。蓋閉じスリープ回避の必須条件。
    /// 取得できなければ接続扱い (警告を出さない側に倒す)。
    static func isOnACPower() -> Bool {
        guard let info = IOPSCopyPowerSourcesInfo()?.takeRetainedValue(),
              let type = IOPSGetProvidingPowerSourceType(info)?
                .takeUnretainedValue() as String?
        else { return true }
        return type == kIOPSACPowerValue
    }
}
