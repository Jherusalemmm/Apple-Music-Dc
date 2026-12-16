import Combine
import SwiftUI

@MainActor
final class ProgressClock: ObservableObject {
    @Published var tick: Date = Date()
    private var timer: Timer?

    func setActive(_ active: Bool) {
        if active {
            tick = Date()
            if timer == nil {
                timer = Timer.scheduledTimer(withTimeInterval: 1.0, repeats: true) { [weak self] _ in
                    Task { @MainActor [weak self] in
                        self?.tick = Date()
                    }
                }
            }
        } else {
            timer?.invalidate()
            timer = nil
        }
    }
}

@MainActor
final class AppViewModel: ObservableObject {
    @Published var currentTrack: TrackInfo?
    @Published var isDiscordConnected: Bool = false
    @Published var discordStatus: String = "Bağlanıyor..."
    @Published var settings: AppSettings

    let progressClock = ProgressClock()
    var onSettingsChanged: ((AppSettings) -> Void)?

    init(settings: AppSettings) {
        self.settings = settings
    }

    func applyState(_ state: CoordinatorState) {
        currentTrack = state.currentTrack
        isDiscordConnected = state.isDiscordConnected
        discordStatus = state.discordStatus
    }

    func setWindowVisible(_ visible: Bool) {
        progressClock.setActive(visible)
    }
}

struct MainWindowView: View {
    @ObservedObject var viewModel: AppViewModel

    private static let bgMain = Color(red: 0x14 / 255.0, green: 0x15 / 255.0, blue: 0x19 / 255.0)
    private static let bgCard = Color(red: 0x1E / 255.0, green: 0x20 / 255.0, blue: 0x28 / 255.0)
    private static let borderSubtle = Color(red: 0x32 / 255.0, green: 0x36 / 255.0, blue: 0x44 / 255.0)
    private static let accentPink = Color(red: 0xFA / 255.0, green: 0x24 / 255.0, blue: 0x3C / 255.0)
    private static let textPrimary = Color(red: 0xF5 / 255.0, green: 0xF6 / 255.0, blue: 0xFA / 255.0)
    private static let textSecondary = Color(red: 0xA0 / 255.0, green: 0xA5 / 255.0, blue: 0xB5 / 255.0)
    private static let statusGreen = Color(red: 0x23 / 255.0, green: 0xA5 / 255.0, blue: 0x5A / 255.0)
    private static let statusYellow = Color(red: 0xF0 / 255.0, green: 0xB2 / 255.0, blue: 0x32 / 255.0)

    private var playingTrack: TrackInfo? {
        guard let t = viewModel.currentTrack, t.hasTrack, t.isPlaying else { return nil }
        return t
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack(alignment: .center) {
                VStack(alignment: .leading, spacing: 2) {
                    Text("AppleMusicDC")
                        .font(.system(size: 20, weight: .bold))
                        .foregroundColor(Self.textPrimary)
                    Text("Apple Music → Discord")
                        .font(.system(size: 12))
                        .foregroundColor(Self.textSecondary)
                }

                Spacer()

                HStack(spacing: 6) {
                    Circle()
                        .fill(viewModel.isDiscordConnected ? Self.statusGreen : Self.statusYellow)
                        .frame(width: 8, height: 8)
                    Text(viewModel.discordStatus)
                        .font(.system(size: 11.5, weight: .semibold))
                        .foregroundColor(Self.textPrimary)
                        .lineLimit(1)
                }
                .padding(.horizontal, 10)
                .padding(.vertical, 5)
                .background(Color(red: 0x26 / 255.0, green: 0x29 / 255.0, blue: 0x34 / 255.0))
                .clipShape(Capsule())
            }
            .padding(.bottom, 2)

            HStack(spacing: 12) {
                ZStack {
                    RoundedRectangle(cornerRadius: 8)
                        .fill(Color(red: 0x2A / 255.0, green: 0x2D / 255.0, blue: 0x38 / 255.0))

                    Text("♫")
                        .font(.system(size: 30))
                        .foregroundColor(Self.accentPink)

                    if let urlStr = playingTrack?.artworkUrl, let url = URL(string: urlStr) {
                        AsyncImage(url: url) { phase in
                            if let image = phase.image {
                                image
                                    .resizable()
                                    .scaledToFill()
                            }
                        }
                    }
                }
                .frame(width: 76, height: 76)
                .clipShape(RoundedRectangle(cornerRadius: 8))

                VStack(alignment: .leading, spacing: 3) {
                    Text(playingTrack != nil ? "ÇALIYOR" : "BEKLENİYOR")
                        .font(.system(size: 10, weight: .bold))
                        .foregroundColor(playingTrack != nil ? Self.statusGreen : Self.accentPink)
                        .padding(.horizontal, 6)
                        .padding(.vertical, 2)
                        .background((playingTrack != nil ? Self.statusGreen : Self.accentPink).opacity(0.2))
                        .clipShape(RoundedRectangle(cornerRadius: 4))

                    Text(playingTrack?.title ?? "Şarkı çalmıyor")
                        .font(.system(size: 15, weight: .semibold))
                        .foregroundColor(Self.textPrimary)
                        .lineLimit(1)

                    Text(playingTrack.map { $0.artist.isEmpty ? "Bilinmeyen Sanatçı" : $0.artist } ?? "Apple Music'te bir şarkı başlat")
                        .font(.system(size: 12))
                        .foregroundColor(Self.textSecondary)
                        .lineLimit(1)

                    Text(playingTrack?.album ?? " ")
                        .font(.system(size: 11))
                        .foregroundColor(Color(red: 0x7D / 255.0, green: 0x83 / 255.0, blue: 0x94 / 255.0))
                        .lineLimit(1)
                        .padding(.bottom, 2)

                    TrackProgressView(
                        clock: viewModel.progressClock,
                        track: playingTrack,
                        accentColor: Self.accentPink,
                        secondaryTextColor: Self.textSecondary
                    )
                }
            }
            .padding(12)
            .background(Self.bgCard)
            .overlay(
                RoundedRectangle(cornerRadius: 12)
                    .stroke(Self.borderSubtle, lineWidth: 1)
            )
            .clipShape(RoundedRectangle(cornerRadius: 12))

            VStack(alignment: .leading, spacing: 8) {
                Toggle("Discord'da göster", isOn: binding(for: \.enabled))
                Toggle("Mac açılışında otomatik başlat", isOn: binding(for: \.startAtLogin))
                Toggle("Menü çubuğunda gizli başla", isOn: binding(for: \.startMinimized))
            }
            .toggleStyle(.checkbox)
            .font(.system(size: 13))
            .foregroundColor(Self.textPrimary)
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(.horizontal, 12)
            .padding(.vertical, 10)
            .background(Self.bgCard)
            .overlay(
                RoundedRectangle(cornerRadius: 12)
                    .stroke(Self.borderSubtle, lineWidth: 1)
            )
            .clipShape(RoundedRectangle(cornerRadius: 12))
        }
        .padding(16)
        .frame(width: 400)
        .background(Self.bgMain)
    }

    private func binding(for keyPath: WritableKeyPath<AppSettings, Bool>) -> Binding<Bool> {
        Binding(
            get: { viewModel.settings[keyPath: keyPath] },
            set: { newValue in
                viewModel.settings[keyPath: keyPath] = newValue
                viewModel.onSettingsChanged?(viewModel.settings)
            }
        )
    }
}

private struct TrackProgressView: View {
    @ObservedObject var clock: ProgressClock
    let track: TrackInfo?
    let accentColor: Color
    let secondaryTextColor: Color

    var body: some View {
        let _ = clock.tick
        let pos = track?.estimatedPosition ?? 0
        let dur = track?.duration ?? 0
        let fraction = dur > 0 ? min(1.0, max(0.0, pos / dur)) : 0.0

        VStack(alignment: .leading, spacing: 3) {
            GeometryReader { geo in
                ZStack(alignment: .leading) {
                    RoundedRectangle(cornerRadius: 2)
                        .fill(Color(red: 0x2D / 255.0, green: 0x31 / 255.0, blue: 0x40 / 255.0))
                        .frame(height: 4)
                    RoundedRectangle(cornerRadius: 2)
                        .fill(accentColor)
                        .frame(width: geo.size.width * fraction, height: 4)
                }
            }
            .frame(height: 4)

            HStack {
                Text(Self.formatTime(dur > 0 ? pos : 0))
                Spacer()
                Text(Self.formatTime(dur))
            }
            .font(.system(size: 10.5))
            .foregroundColor(secondaryTextColor)
        }
    }

    private static func formatTime(_ seconds: Double) -> String {
        let total = max(0, Int(seconds.rounded(.down)))
        let h = total / 3600
        let m = (total % 3600) / 60
        let s = total % 60
        if h > 0 {
            return String(format: "%d:%02d:%02d", h, m, s)
        }
        return String(format: "%d:%02d", m, s)
    }
}
