import Foundation

struct TrackInfo: Equatable {
    let title: String
    let artist: String
    let album: String
    let isPlaying: Bool
    let position: Double
    let duration: Double
    let hasRealTimeline: Bool
    let capturedAt: Date
    var artworkUrl: String?

    var hasTrack: Bool {
        !title.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
    }

    var trackKey: String {
        let t = title.trimmingCharacters(in: .whitespacesAndNewlines)
        let ar = artist.trimmingCharacters(in: .whitespacesAndNewlines)
        let al = album.trimmingCharacters(in: .whitespacesAndNewlines)
        return "\(t)|\(ar)|\(al)"
    }

    var estimatedPosition: Double {
        guard isPlaying, duration > 0 else { return position }
        let elapsed = Date().timeIntervalSince(capturedAt)
        return min(duration, max(0, position + elapsed))
    }
}

struct AppSettings: Codable, Equatable {
    var enabled: Bool = true
    var startAtLogin: Bool = false
    var startMinimized: Bool = false
}
