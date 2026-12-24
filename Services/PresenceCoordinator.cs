using AppleMusicDC.Models;

namespace AppleMusicDC.Services;

public sealed record CoordinatorState(
    TrackInfo? CurrentTrack,
    bool IsDiscordConnected,
    string DiscordStatus);

public sealed class PresenceCoordinator : IDisposable
{
    private const int PollIntervalMs = 2000;

    private readonly ItunesArtworkService _itunes = new();
    private readonly DiscordIpcClient _discord;
    private readonly bool _ownsDiscord;
    private readonly Func<CancellationToken, Task<TrackInfo?>> _trackDetector;

    private volatile AppSettings _settings;
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    private TrackInfo? _lastSentTrack;
    private bool _presenceCurrentlyShown;
    private volatile bool _forceRefresh;

    public event Action<CoordinatorState>? StateUpdated;
    public CoordinatorState LatestState { get; private set; }

    public PresenceCoordinator(AppSettings initialSettings)
        : this(initialSettings, null, null)
    {
    }

    internal PresenceCoordinator(
        AppSettings initialSettings,
        Func<CancellationToken, Task<TrackInfo?>>? trackDetector,
        DiscordIpcClient? discordClient)
    {
        _settings = CloneSettings(initialSettings);
        _trackDetector = trackDetector ?? AppleMusicDetector.GetCurrentTrackAsync;
        if (discordClient is not null)
        {
            _discord = discordClient;
            _ownsDiscord = false;
        }
        else
        {
            _discord = new DiscordIpcClient();
            _ownsDiscord = true;
        }
        LatestState = new CoordinatorState(null, false, "Başlatılıyor...");
    }

    public void Start()
    {
        if (_loopTask is not null)
            return;

        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => RunLoopAsync(_cts.Token));
    }

    public void UpdateSettings(AppSettings newSettings)
    {
        _settings = CloneSettings(newSettings);
        _forceRefresh = true;
        if (_wakeSignal.CurrentCount == 0)
        {
            try { _wakeSignal.Release(); }
            catch (ObjectDisposedException) { }
            catch (SemaphoreFullException) { }
        }
    }

    public Task StopAsync() => StopAsync(TimeSpan.FromSeconds(2));

    public async Task StopAsync(TimeSpan? timeout)
    {
        var totalBudget = timeout ?? TimeSpan.FromSeconds(2);
        var loopBudget = TimeSpan.FromMilliseconds(Math.Clamp(totalBudget.TotalMilliseconds * 0.5, 100, 1000));
        var clearBudget = TimeSpan.FromMilliseconds(Math.Clamp(totalBudget.TotalMilliseconds * 0.35, 100, 750));
        var disconnectBudget = TimeSpan.FromMilliseconds(Math.Clamp(totalBudget.TotalMilliseconds * 0.25, 100, 500));

        if (_cts is not null)
        {
            try { _cts.Cancel(); } catch { }
            try
            {
                if (_wakeSignal.CurrentCount == 0)
                    _wakeSignal.Release();
            }
            catch { }

            if (_loopTask is not null)
            {
                try
                {
                    using var loopDelayCts = new CancellationTokenSource();
                    var delayTask = Task.Delay(loopBudget, loopDelayCts.Token);
                    var finished = await Task.WhenAny(_loopTask, delayTask);
                    if (finished == _loopTask)
                    {
                        loopDelayCts.Cancel();
                        await _loopTask;
                    }
                }
                catch { }
            }

            try { _cts.Dispose(); } catch { }
            _cts = null;
            _loopTask = null;
        }

        try
        {
            if (_discord.IsConnected)
            {
                using var clearCts = new CancellationTokenSource(clearBudget);
                _ = await _discord.ClearActivityAsync(clearCts.Token);
            }
        }
        catch { }

        try
        {
            await _discord.DisconnectAsync(disconnectBudget);
        }
        catch { }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await TickAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                PublishState(null, false, "Hata");
            }

            try
            {
                await _wakeSignal.WaitAsync(PollIntervalMs, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        if (!_settings.Enabled)
        {
            if (_presenceCurrentlyShown && _discord.IsConnected)
            {
                await _discord.ClearActivityAsync(ct);
            }
            _presenceCurrentlyShown = false;
            _lastSentTrack = null;
            PublishState(null, false, "Kapalı");
            return;
        }

        var track = await _trackDetector(ct);

        if (track is { HasTrack: true, IsPlaying: true })
        {
            var expectedDuration = track.Duration > TimeSpan.Zero ? track.Duration : (TimeSpan?)null;
            var meta = await _itunes.LookupAsync(track.Title, track.Artist, track.Album, expectedDuration, ct);
            var duration = track.Duration > TimeSpan.Zero ? track.Duration : (meta.Duration ?? TimeSpan.Zero);

            var position = track.Position;
            var capturedAt = track.CapturedAt;
            if (!track.HasRealTimeline && _lastSentTrack is not null
                && string.Equals(_lastSentTrack.TrackKey, track.TrackKey, StringComparison.Ordinal))
            {
                position = _lastSentTrack.EstimatedPosition;
                capturedAt = DateTimeOffset.UtcNow;
            }

            track = track with
            {
                ArtworkUrl = meta.ArtworkUrl,
                Duration = duration,
                Position = position,
                CapturedAt = capturedAt
            };
        }

        if (!_discord.IsConnected)
        {
            var connected = await _discord.ConnectAsync(ct);
            if (!connected)
            {
                PublishState(track, false, _discord.LastStatus);
                return;
            }
            _forceRefresh = true;
        }

        if (track is not { HasTrack: true, IsPlaying: true })
        {
            if (_presenceCurrentlyShown)
            {
                await _discord.ClearActivityAsync(ct);
                _presenceCurrentlyShown = false;
                _lastSentTrack = null;
            }

            PublishState(track, _discord.IsConnected, _discord.LastStatus);
            return;
        }

        if (_forceRefresh || ShouldPushUpdate(track))
        {
            if (await _discord.SetListeningActivityAsync(track, ct))
            {
                _lastSentTrack = track;
                _presenceCurrentlyShown = true;
                _forceRefresh = false;
            }
        }

        PublishState(track, _discord.IsConnected, _discord.LastStatus);
    }

    private bool ShouldPushUpdate(TrackInfo current) => ShouldPushUpdate(_lastSentTrack, current);

    internal static bool ShouldPushUpdate(TrackInfo? lastSent, TrackInfo current)
    {
        if (lastSent is null)
            return true;

        if (!string.Equals(lastSent.TrackKey, current.TrackKey, StringComparison.Ordinal))
            return true;

        if (lastSent.ArtworkUrl != current.ArtworkUrl)
            return true;

        if (lastSent.Duration <= TimeSpan.Zero && current.Duration > TimeSpan.Zero)
            return true;

        if (current.HasRealTimeline && current.Duration > TimeSpan.Zero)
        {
            var drift = Math.Abs((current.EstimatedPosition - lastSent.EstimatedPosition).TotalSeconds);
            if (drift > 4.5)
                return true;
        }

        return false;
    }

    private static AppSettings CloneSettings(AppSettings source) => new()
    {
        Enabled = source.Enabled,
        StartWithWindows = source.StartWithWindows,
        StartMinimized = source.StartMinimized
    };

    private void PublishState(TrackInfo? track, bool connected, string status)
    {
        var state = new CoordinatorState(track, connected, status);
        LatestState = state;
        StateUpdated?.Invoke(state);
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _cts?.Dispose(); } catch { }
        _cts = null;
        if (_wakeSignal.CurrentCount == 0)
        {
            try { _wakeSignal.Release(); } catch { }
        }
        try { _wakeSignal.Dispose(); } catch { }
        if (_ownsDiscord)
            _discord.Dispose();
        _itunes.Dispose();
    }
}
