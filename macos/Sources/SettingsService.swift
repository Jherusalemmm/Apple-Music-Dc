import Foundation
import ServiceManagement

final class SettingsService {
    private let fileURL: URL

    init() {
        let base = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? URL(fileURLWithPath: NSHomeDirectory()).appendingPathComponent("Library/Application Support", isDirectory: true)
        let folder = base.appendingPathComponent("AppleMusicDC", isDirectory: true)
        try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        fileURL = folder.appendingPathComponent("settings.json")
    }

    func load() -> AppSettings {
        if let data = try? Data(contentsOf: fileURL),
           var settings = try? JSONDecoder().decode(AppSettings.self, from: data) {
            settings.startAtLogin = isLoginItemEnabled()
            return settings
        }
        return AppSettings(enabled: true, startAtLogin: isLoginItemEnabled(), startMinimized: false)
    }

    func isLoginItemEnabled() -> Bool {
        SMAppService.mainApp.status == .enabled
    }

    func save(_ settings: AppSettings, applyLoginItem: Bool = false) {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        if let data = try? encoder.encode(settings) {
            try? data.write(to: fileURL, options: .atomic)
        }
        if applyLoginItem {
            applyLoginItemSetting(settings.startAtLogin)
        }
    }

    private func applyLoginItemSetting(_ enable: Bool) {
        let status = SMAppService.mainApp.status
        if enable {
            if status != .enabled {
                try? SMAppService.mainApp.register()
            }
        } else {
            if status == .enabled || status == .requiresApproval {
                try? SMAppService.mainApp.unregister()
            }
        }
    }
}
