import Foundation

struct CoordinatorState: Equatable {
    let currentTrack: TrackInfo?
    let isDiscordConnected: Bool
    let discordStatus: String
}

final class PresenceCoordinator {
    private let detector = MusicDetector()
    private let itunes = ItunesArtworkService()
    private let discord = DiscordIpcClient()

    private let stateLock = NSLock()
    private var settings: AppSettings
    private var loopTask: Task<Void, Never>?
    private var lastSentTrack: TrackInfo?
    private var presenceCurrentlyShown = false
    private var forceRefresh = false
    private var latestNotificationTrack: TrackInfo?
    private var isTickRunning = false
    private var pendingTick = false
    private var pendingUseHint = false
    private var isStopped = false

    var onStateUpdated: ((CoordinatorState) -> Void)?

    init(initialSettings: AppSettings) {
        self.settings = initialSettings
    }

    func start() {
        guard loopTask == nil else { return }

        stateLock.lock()
        isStopped = false
        stateLock.unlock()

        detector.onNotificationTrack = { [weak self] noteTrack in
            guard let self else { return }
            self.stateLock.lock()
            self.latestNotificationTrack = noteTrack
            self.forceRefresh = true
            self.stateLock.unlock()
            self.requestTick(useNotificationHint: true)
        }
        detector.startListening()

        loopTask = Task { [weak self] in
            while !Task.isCancelled {
                self?.requestTick(useNotificationHint: false)
                try? await Task.sleep(nanoseconds: 2_500_000_000)
            }
        }
    }

    func updateSettings(_ newSettings: AppSettings) {
        stateLock.lock()
        settings = newSettings
        forceRefresh = true
        stateLock.unlock()
        requestTick(useNotificationHint: false)
    }

    func stop() {
        detector.stopListening()
        loopTask?.cancel()
        loopTask = nil

        stateLock.lock()
        isStopped = true
        pendingTick = false
        pendingUseHint = false
        latestNotificationTrack = nil
        stateLock.unlock()

        _ = discord.clearActivity()
        discord.disconnect()
    }

    private func requestTick(useNotificationHint: Bool) {
        stateLock.lock()
        if useNotificationHint {
            pendingUseHint = true
        }
        pendingTick = true
        if isTickRunning {
            stateLock.unlock()
            return
        }
        isTickRunning = true
        stateLock.unlock()

        Task { [weak self] in
            await self?.drainTicks()
        }
    }

    private func drainTicks() async {
        while true {
            stateLock.lock()
            let stopped = isStopped
            let shouldRun = !stopped && pendingTick
            let useHint = pendingUseHint
            pendingTick = false
            pendingUseHint = false
            if !shouldRun {
                isTickRunning = false
                stateLock.unlock()
                break
            }
            stateLock.unlock()

            await tick(useNotificationHint: useHint)
        }
    }

    private func isStoppedSnapshot() -> Bool {
        stateLock.lock()
        defer { stateLock.unlock() }
        return isStopped
    }

    private func tick(useNotificationHint: Bool) async {
        stateLock.lock()
        let stopped = isStopped
        let currentSettings = settings
        let hintedTrack = useNotificationHint ? latestNotificationTrack : nil
        stateLock.unlock()

        if stopped { return }

        if !currentSettings.enabled {
            if presenceCurrentlyShown && discord.isConnected {
                _ = await discord.clearActivityAsync()
            }
            presenceCurrentlyShown = false
            lastSentTrack = nil
            publish(track: nil, connected: false, status: "Kapalı")
            return
        }

        var track: TrackInfo?
        if !MusicDetector.isMusicRunning() {
            stateLock.lock()
            latestNotificationTrack = nil
            stateLock.unlock()
            track = nil
        } else if let hinted = hintedTrack, !hinted.isPlaying {
            track = hinted
        } else {
            let polled = await detector.queryCurrentTrack()
            if isStoppedSnapshot() { return }
            if let polled {
                track = polled
            } else {
                stateLock.lock()
                track = hintedTrack ?? latestNotificationTrack
                stateLock.unlock()
            }
        }

        if var playingTrack = track, playingTrack.hasTrack, playingTrack.isPlaying {
            let meta = await itunes.lookup(
                title: playingTrack.title,
                artist: playingTrack.artist,
                album: playingTrack.album,
                expectedDuration: playingTrack.duration > 0 ? playingTrack.duration : nil
            )
            if isStoppedSnapshot() { return }
            let dur = playingTrack.duration > 0 ? playingTrack.duration : (meta.duration ?? 0)

            var pos = playingTrack.position
            var cap = playingTrack.capturedAt
            if !playingTrack.hasRealTimeline,
               let prev = lastSentTrack,
               prev.trackKey == playingTrack.trackKey {
                pos = prev.estimatedPosition
                cap = Date()
            }

            playingTrack = TrackInfo(
                title: playingTrack.title,
                artist: playingTrack.artist,
                album: playingTrack.album,
                isPlaying: true,
                position: pos,
                duration: dur,
                hasRealTimeline: playingTrack.hasRealTimeline,
                capturedAt: cap,
                artworkUrl: meta.artworkUrl
            )
            track = playingTrack
        }

        if !discord.isConnected {
            if !(await discord.connectAsync()) {
                if isStoppedSnapshot() { return }
                publish(track: track, connected: false, status: discord.lastStatus)
                return
            }
            if isStoppedSnapshot() { return }
            stateLock.lock()
            forceRefresh = true
            stateLock.unlock()
        }

        guard let activeTrack = track, activeTrack.hasTrack, activeTrack.isPlaying else {
            if presenceCurrentlyShown {
                _ = await discord.clearActivityAsync()
                presenceCurrentlyShown = false
                lastSentTrack = nil
            }
            if isStoppedSnapshot() { return }
            publish(track: track, connected: discord.isConnected, status: discord.lastStatus)
            return
        }

        stateLock.lock()
        let needForce = forceRefresh
        stateLock.unlock()

        if needForce || shouldPushUpdate(current: activeTrack) {
            if await discord.setListeningActivityAsync(track: activeTrack) {
                lastSentTrack = activeTrack
                presenceCurrentlyShown = true
                stateLock.lock()
                forceRefresh = false
                stateLock.unlock()
            }
        }

        if isStoppedSnapshot() { return }
        publish(track: activeTrack, connected: discord.isConnected, status: discord.lastStatus)
    }

    private func shouldPushUpdate(current: TrackInfo) -> Bool {
        guard let prev = lastSentTrack else { return true }
        if prev.trackKey != current.trackKey { return true }
        if prev.artworkUrl != current.artworkUrl { return true }
        if prev.duration <= 0 && current.duration > 0 { return true }

        if current.hasRealTimeline && current.duration > 0 {
            let drift = abs(current.estimatedPosition - prev.estimatedPosition)
            if drift > 4.5 { return true }
        }
        return false
    }

    private func publish(track: TrackInfo?, connected: Bool, status: String) {
        let snapshot = CoordinatorState(
            currentTrack: track,
            isDiscordConnected: connected,
            discordStatus: status
        )
        onStateUpdated?(snapshot)
    }
}
