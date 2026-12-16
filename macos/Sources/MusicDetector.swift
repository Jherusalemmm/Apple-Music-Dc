import AppKit
import Foundation

final class MusicDetector {
    private let scriptQueue = DispatchQueue(label: "com.jherusalemmm.applemusicdc.script")
    private var observer: NSObjectProtocol?
    var onNotificationTrack: ((TrackInfo?) -> Void)?

    private static let pollScriptSource = """
    tell application "Music"
        if player state is playing then
            set pState to "PLAYING"
        else if player state is paused then
            set pState to "PAUSED"
        else
            return "STOPPED"
        end if
        try
            set tName to name of current track
            set tArtist to artist of current track
            set tAlbum to album of current track
            set tDur to duration of current track
            set tPos to player position
            set sep to character id 31
            return pState & sep & tName & sep & tArtist & sep & tAlbum & sep & (tPos as string) & sep & (tDur as string)
        on error
            return "STOPPED"
        end try
    end tell
    """

    deinit {
        stopListening()
    }

    func startListening() {
        guard observer == nil else { return }
        observer = DistributedNotificationCenter.default().addObserver(
            forName: NSNotification.Name("com.apple.Music.playerInfo"),
            object: nil,
            queue: .main
        ) { [weak self] note in
            guard let self else { return }
            let parsed = Self.parseNotification(note.userInfo)
            self.onNotificationTrack?(parsed)
        }
    }

    func stopListening() {
        if let observer {
            DistributedNotificationCenter.default().removeObserver(observer)
            self.observer = nil
        }
    }

    func queryCurrentTrack() async -> TrackInfo? {
        guard Self.isMusicRunning() else { return nil }
        return await withCheckedContinuation { continuation in
            scriptQueue.async {
                continuation.resume(returning: Self.runAppleScript())
            }
        }
    }

    static func isMusicRunning() -> Bool {
        NSWorkspace.shared.runningApplications.contains { $0.bundleIdentifier == "com.apple.Music" }
    }

    private static func runAppleScript() -> TrackInfo? {
        guard let script = NSAppleScript(source: pollScriptSource) else { return nil }
        var errorDict: NSDictionary?
        let output = script.executeAndReturnError(&errorDict)
        guard errorDict == nil, let raw = output.stringValue else { return nil }

        let lines = raw.components(separatedBy: "\u{1F}")
        guard lines.count >= 6 else { return nil }

        let state = lines[0]
        guard state == "PLAYING" || state == "PAUSED" else { return nil }

        let title = lines[1].trimmingCharacters(in: .whitespacesAndNewlines)
        guard !title.isEmpty else { return nil }

        let artist = lines[2].trimmingCharacters(in: .whitespacesAndNewlines)
        let album = lines[3].trimmingCharacters(in: .whitespacesAndNewlines)
        let pos = parseLocaleDouble(lines[4])
        let dur = parseLocaleDouble(lines[5])

        return TrackInfo(
            title: title,
            artist: artist,
            album: album,
            isPlaying: state == "PLAYING",
            position: max(0, pos),
            duration: max(0, dur),
            hasRealTimeline: dur > 0,
            capturedAt: Date(),
            artworkUrl: nil
        )
    }

    private static func parseNotification(_ info: [AnyHashable: Any]?) -> TrackInfo? {
        guard let info else { return nil }
        let state = (info["Player State"] as? String) ?? ""
        guard state == "Playing" || state == "Paused" else { return nil }

        let title = ((info["Name"] as? String) ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        guard !title.isEmpty else { return nil }

        let artist = ((info["Artist"] as? String) ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        let album = ((info["Album"] as? String) ?? "").trimmingCharacters(in: .whitespacesAndNewlines)

        var durationSec: Double = 0
        if let num = info["Total Time"] as? NSNumber, num.doubleValue > 0 {
            durationSec = num.doubleValue / 1000.0
        }

        return TrackInfo(
            title: title,
            artist: artist,
            album: album,
            isPlaying: state == "Playing",
            position: 0,
            duration: durationSec,
            hasRealTimeline: false,
            capturedAt: Date(),
            artworkUrl: nil
        )
    }

    private static func parseLocaleDouble(_ text: String) -> Double {
        let normalized = text
            .trimmingCharacters(in: .whitespacesAndNewlines)
            .replacingOccurrences(of: ",", with: ".")
        return Double(normalized) ?? 0
    }
}
