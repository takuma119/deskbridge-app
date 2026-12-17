import AppKit
import Foundation

/// メニューバー常駐 UI: 状態表示・解像度切替・入力許可表示・終了。
final class AppDelegate: NSObject, NSApplicationDelegate, NSMenuDelegate {
    private let agent = Agent()
    private var statusItem: NSStatusItem?
    private let statusMenuItem = NSMenuItem(
        title: "待受中", action: nil, keyEquivalent: "")
    private let statsMenuItem = NSMenuItem(
        title: "", action: nil, keyEquivalent: "")
    private var resolutionItems: [NSMenuItem] = []
    private var capsLockItems: [NSMenuItem] = []
    private let clamshellMenuItem = NSMenuItem(
        title: "クラムシェル対応 (蓋閉じ配信・電源接続前提)",
        action: #selector(toggleClamshell), keyEquivalent: "")
    private let accessibilityMenuItem = NSMenuItem(
        title: "", action: nil, keyEquivalent: "")
    private let openAccessibilitySettingsItem = NSMenuItem(
        title: "アクセシビリティ設定を開く…",
        action: #selector(openAccessibilitySettings), keyEquivalent: "")
    private let pairingMenuItem = NSMenuItem(
        title: "", action: nil, keyEquivalent: "")
    private let resetPairingItem = NSMenuItem(
        title: "ペアリングを解除…",
        action: #selector(resetPairing), keyEquivalent: "")
    private var pinPanel: NSPanel?

    func applicationDidFinishLaunching(_ notification: Notification) {
        signal(SIGPIPE, SIG_IGN)
        setupMenuBar()
        agent.onStatusChange = { [weak self] status in
            self?.refreshMenu(status: status)
        }
        agent.onPairingPin = { [weak self] pin, peerName in
            self?.showPinPanel(pin: pin, peerName: peerName)
        }
        agent.onPairingFinished = { [weak self] in
            self?.hidePinPanel()
            self?.refreshMenu(status: self?.agent.currentStatus ?? .waiting)
        }
        agent.start()
        refreshMenu(status: agent.currentStatus)
        Log.info("[app] メニューバー常駐開始 (BundleID="
            + "\(Bundle.main.bundleIdentifier ?? "(なし: CLI実行)"))")
    }

    func applicationWillTerminate(_ notification: Notification) {
        agent.stop()
    }

    private func setupMenuBar() {
        let item = NSStatusBar.system.statusItem(
            withLength: NSStatusItem.variableLength)
        item.button?.title = "DeskBridge"
        item.button?.toolTip = "DeskBridge Mac エージェント"

        let menu = NSMenu()
        menu.delegate = self
        statusMenuItem.isEnabled = false
        statsMenuItem.isEnabled = false
        statsMenuItem.isHidden = true
        menu.addItem(statusMenuItem)
        menu.addItem(statsMenuItem)
        accessibilityMenuItem.isEnabled = false
        menu.addItem(accessibilityMenuItem)
        openAccessibilitySettingsItem.target = self
        menu.addItem(openAccessibilitySettingsItem)
        menu.addItem(.separator())

        let resolutionHeader = NSMenuItem(
            title: "配信解像度 (画面サイズは不変)", action: nil, keyEquivalent: "")
        resolutionHeader.isEnabled = false
        menu.addItem(resolutionHeader)
        for resolution in AgentConfig.resolutions {
            let suffix = resolution == AgentConfig.smoothResolution
                ? " フルHD" : " 2K (既定)"
            let menuItem = NSMenuItem(
                title: "  \(resolution.label)\(suffix)",
                action: #selector(selectResolution(_:)),
                keyEquivalent: "")
            menuItem.target = self
            menuItem.representedObject =
                "\(resolution.width)x\(resolution.height)"
            menu.addItem(menuItem)
            resolutionItems.append(menuItem)
        }
        menu.addItem(.separator())

        let capsLockHeader = NSMenuItem(
            title: "Windows CapsLock キー", action: nil, keyEquivalent: "")
        capsLockHeader.isEnabled = false
        menu.addItem(capsLockHeader)
        for (action, title) in [
            (AgentConfig.CapsLockAction.inputSource,
             "  短押しで入力ソース切替 (長押しでCapsLock)"),
            (AgentConfig.CapsLockAction.capsLock,
             "  CapsLock 切替"),
        ] {
            let menuItem = NSMenuItem(
                title: title,
                action: #selector(selectCapsLockAction(_:)),
                keyEquivalent: "")
            menuItem.target = self
            menuItem.representedObject = action.rawValue
            menu.addItem(menuItem)
            capsLockItems.append(menuItem)
        }
        menu.addItem(.separator())
        clamshellMenuItem.target = self
        menu.addItem(clamshellMenuItem)
        menu.addItem(.separator())
        pairingMenuItem.isEnabled = false
        menu.addItem(pairingMenuItem)
        resetPairingItem.target = self
        menu.addItem(resetPairingItem)
        menu.addItem(.separator())
        let quitItem = NSMenuItem(
            title: "DeskBridge を終了",
            action: #selector(quit), keyEquivalent: "q")
        quitItem.target = self
        menu.addItem(quitItem)

        item.menu = menu
        statusItem = item
    }

    func menuNeedsUpdate(_ menu: NSMenu) {
        refreshMenu(status: agent.currentStatus)
    }

    private func refreshMenu(status: Agent.Status) {
        statusMenuItem.title = "状態: \(status.label)"
        let stats = agent.lastStatsLine
        statsMenuItem.title = stats
        statsMenuItem.isHidden = stats.isEmpty
        // 入力注入にはアクセシビリティ許可が必須 (M2)。未許可なら設定導線を出す。
        accessibilityMenuItem.title = "入力注入 (アクセシビリティ): "
            + InputInjector.accessibilityStatusLabel
        openAccessibilitySettingsItem.isHidden =
            InputInjector.isAccessibilityTrusted
        let current = AgentConfig.resolution
        for item in resolutionItems {
            item.state = (item.representedObject as? String)
                == "\(current.width)x\(current.height)" ? .on : .off
        }
        for item in capsLockItems {
            item.state = (item.representedObject as? String)
                == AgentConfig.capsLockAction.rawValue ? .on : .off
        }
        pairingMenuItem.title = "ペアリング済み: \(agent.pairedPeerCount)台"
        resetPairingItem.isEnabled = agent.pairedPeerCount > 0
        clamshellMenuItem.state = AgentConfig.clamshellEnabled ? .on : .off
        clamshellMenuItem.title = "クラムシェル対応: "
            + ClamshellManager.shared.statusLabel
        // 配信中はタイトルに印を付けて一目で分かるようにする。
        if case .streaming = status {
            statusItem?.button?.title = "DeskBridge ●"
        } else {
            statusItem?.button?.title = "DeskBridge"
        }
    }

    @objc private func selectResolution(_ sender: NSMenuItem) {
        guard let key = sender.representedObject as? String,
              let resolution = AgentConfig.resolutions.first(where: {
                  "\($0.width)x\($0.height)" == key
              })
        else { return }
        agent.setResolution(resolution)
        refreshMenu(status: agent.currentStatus)
    }

    @objc private func selectCapsLockAction(_ sender: NSMenuItem) {
        guard let raw = sender.representedObject as? String,
              let action = AgentConfig.CapsLockAction(rawValue: raw)
        else { return }
        AgentConfig.capsLockAction = action
        refreshMenu(status: agent.currentStatus)
    }

    @objc private func toggleClamshell() {
        agent.setClamshellEnabled(!AgentConfig.clamshellEnabled)
        refreshMenu(status: agent.currentStatus)
    }

    @objc private func openAccessibilitySettings() {
        // 許可の付与自体はユーザーがシステム設定で行う (勝手に変更しない)。
        if let url = URL(string: "x-apple.systempreferences:"
            + "com.apple.preference.security?Privacy_Accessibility") {
            NSWorkspace.shared.open(url)
        }
    }

    @objc private func resetPairing() {
        let alert = NSAlert()
        alert.messageText = "ペアリングを解除しますか？"
        alert.informativeText = "次回接続時にPINペアリングからやり直しになります。"
        alert.addButton(withTitle: "解除")
        alert.addButton(withTitle: "キャンセル")
        NSApp.activate(ignoringOtherApps: true)
        if alert.runModal() == .alertFirstButtonReturn {
            agent.resetPairing()
            refreshMenu(status: agent.currentStatus)
        }
    }

    /// ペアリングPINを画面中央のパネルに大きく表示する（M3）。
    /// Windows側で入力され、完了/失敗/タイムアウトで自動的に消える。
    private func showPinPanel(pin: String, peerName: String) {
        hidePinPanel()
        let panel = NSPanel(
            contentRect: NSRect(x: 0, y: 0, width: 420, height: 200),
            styleMask: [.titled, .nonactivatingPanel],
            backing: .buffered, defer: false)
        panel.title = "DeskBridge ペアリング"
        panel.level = .floating
        panel.isReleasedWhenClosed = false
        let label = NSTextField(wrappingLabelWithString:
            "\(peerName) が接続しようとしています。\n"
            + "Windows側で次のPINを入力してください（初回のみ）。")
        label.alignment = .center
        label.frame = NSRect(x: 20, y: 120, width: 380, height: 60)
        let pinLabel = NSTextField(labelWithString: pin)
        pinLabel.alignment = .center
        pinLabel.font = NSFont.monospacedDigitSystemFont(
            ofSize: 56, weight: .bold)
        pinLabel.frame = NSRect(x: 20, y: 30, width: 380, height: 80)
        panel.contentView?.addSubview(label)
        panel.contentView?.addSubview(pinLabel)
        panel.center()
        panel.orderFrontRegardless()
        pinPanel = panel
    }

    private func hidePinPanel() {
        pinPanel?.close()
        pinPanel = nil
    }

    @objc private func quit() {
        NSApp.terminate(nil)
    }
}
