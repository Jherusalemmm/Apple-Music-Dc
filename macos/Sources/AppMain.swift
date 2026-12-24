import AppKit
import SwiftUI

@main
@MainActor
enum AppleMusicDCApp {
    private static var retainedDelegate: AppDelegate?

    static func main() {
        let bundleId = Bundle.main.bundleIdentifier ?? "com.jherusalemmm.AppleMusicDC"
        let running = NSRunningApplication.runningApplications(withBundleIdentifier: bundleId)
        if running.count > 1 {
            if !CommandLine.arguments.contains("--minimized") {
                for app in running where app.processIdentifier != ProcessInfo.processInfo.processIdentifier {
                    app.activate(options: [.activateIgnoringOtherApps])
                }
            }
            exit(0)
        }

        let app = NSApplication.shared
        let delegate = AppDelegate()
        retainedDelegate = delegate
        app.delegate = delegate
        app.run()
    }
}

@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate, NSWindowDelegate {
    private let settingsService = SettingsService()
    private var coordinator: PresenceCoordinator!
    private var viewModel: AppViewModel!
    private var window: NSWindow?
    private var statusItem: NSStatusItem!
    private var toggleMenuItem: NSMenuItem!
    private var lastKnownStartAtLogin = false

    func applicationDidFinishLaunching(_ notification: Notification) {
        let initialSettings = settingsService.load()
        lastKnownStartAtLogin = initialSettings.startAtLogin
        viewModel = AppViewModel(settings: initialSettings)
        coordinator = PresenceCoordinator(initialSettings: initialSettings)

        viewModel.onSettingsChanged = { [weak self] updated in
            guard let self else { return }
            let loginItemChanged = updated.startAtLogin != self.lastKnownStartAtLogin
            self.settingsService.save(updated, applyLoginItem: loginItemChanged)
            if loginItemChanged {
                let actualLogin = self.settingsService.isLoginItemEnabled()
                self.lastKnownStartAtLogin = actualLogin
                if self.viewModel.settings.startAtLogin != actualLogin {
                    self.viewModel.settings.startAtLogin = actualLogin
                }
            }
            self.coordinator.updateSettings(self.viewModel.settings)
            self.updateMenuState()
        }

        setupStatusBar()

        coordinator.onStateUpdated = { [weak self] state in
            Task { @MainActor [weak self] in
                guard let self else { return }
                self.viewModel.applyState(state)
                self.updateStatusTooltip(state: state)
            }
        }

        coordinator.start()

        let startHidden = initialSettings.startMinimized
            || CommandLine.arguments.contains("--minimized")

        if startHidden {
            NSApp.setActivationPolicy(.accessory)
        } else {
            showMainWindow()
        }
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        if !flag {
            showMainWindow()
        }
        return true
    }

    func applicationWillTerminate(_ notification: Notification) {
        coordinator?.stop()
    }

    func windowShouldClose(_ sender: NSWindow) -> Bool {
        sender.orderOut(nil)
        viewModel.setWindowVisible(false)
        NSApp.setActivationPolicy(.accessory)
        return false
    }

    func windowDidMiniaturize(_ notification: Notification) {
        viewModel.setWindowVisible(false)
    }

    func windowDidDeminiaturize(_ notification: Notification) {
        viewModel.setWindowVisible(true)
    }

    private func setupStatusBar() {
        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        if let button = statusItem.button {
            if let img = NSImage(systemSymbolName: "music.note", accessibilityDescription: "AppleMusicDC") {
                img.isTemplate = true
                button.image = img
            } else {
                button.title = "♫"
            }
            button.toolTip = "AppleMusicDC"
        }

        let menu = NSMenu()
        let openItem = NSMenuItem(title: "Pencereyi Aç", action: #selector(handleOpenWindow), keyEquivalent: "")
        openItem.target = self
        menu.addItem(openItem)

        toggleMenuItem = NSMenuItem(title: "Discord'da göster", action: #selector(handleToggleEnabled), keyEquivalent: "")
        toggleMenuItem.target = self
        menu.addItem(toggleMenuItem)

        menu.addItem(.separator())

        let quitItem = NSMenuItem(title: "Çıkış", action: #selector(handleQuit), keyEquivalent: "q")
        quitItem.target = self
        menu.addItem(quitItem)

        statusItem.menu = menu
        updateMenuState()
    }

    private func updateMenuState() {
        toggleMenuItem?.state = viewModel.settings.enabled ? .on : .off
    }

    private func updateStatusTooltip(state: CoordinatorState) {
        if let t = state.currentTrack, t.hasTrack, t.isPlaying {
            statusItem.button?.toolTip = t.artist.isEmpty ? "AppleMusicDC: \(t.title)" : "AppleMusicDC: \(t.title) - \(t.artist)"
        } else {
            statusItem.button?.toolTip = "AppleMusicDC"
        }
    }

    private func showMainWindow() {
        NSApp.setActivationPolicy(.regular)

        let actualLogin = settingsService.isLoginItemEnabled()
        lastKnownStartAtLogin = actualLogin
        if viewModel.settings.startAtLogin != actualLogin {
            viewModel.settings.startAtLogin = actualLogin
        }

        if window == nil {
            let hosting = NSHostingView(rootView: MainWindowView(viewModel: viewModel))
            let fit = hosting.fittingSize
            hosting.frame = NSRect(x: 0, y: 0, width: 400, height: max(300, ceil(fit.height)))

            let win = NSWindow(
                contentRect: hosting.frame,
                styleMask: [.titled, .closable, .miniaturizable],
                backing: .buffered,
                defer: false
            )
            win.title = "AppleMusicDC"
            win.appearance = NSAppearance(named: .darkAqua)
            win.titlebarAppearsTransparent = true
            win.backgroundColor = NSColor(red: 0x14 / 255.0, green: 0x15 / 255.0, blue: 0x19 / 255.0, alpha: 1.0)
            win.isReleasedWhenClosed = false
            win.contentView = hosting
            win.center()
            win.delegate = self
            window = win
        }

        viewModel.setWindowVisible(true)
        window?.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    @objc private func handleOpenWindow() {
        showMainWindow()
    }

    @objc private func handleToggleEnabled() {
        viewModel.settings.enabled.toggle()
        settingsService.save(viewModel.settings, applyLoginItem: false)
        coordinator.updateSettings(viewModel.settings)
        updateMenuState()
    }

    @objc private func handleQuit() {
        NSApp.terminate(nil)
    }
}
