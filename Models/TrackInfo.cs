namespace AppleMusicDC.Models;

public sealed record TrackInfo
{
    public string Title { get; init; } = string.Empty;
    public string Artist { get; init; } = string.Empty;
    public string Album { get; init; } = string.Empty;
    public bool IsPlaying { get; init; }
    public TimeSpan Position { get; init; }
    public TimeSpan Duration { get; init; }
    public bool HasRealTimeline { get; init; }
    public DateTimeOffset CapturedAt { get; init; } = DateTimeOffset.UtcNow;
    public string? ArtworkUrl { get; init; }

    public bool HasTrack => !string.IsNullOrWhiteSpace(Title);

    public string TrackKey => $"{Title.Trim()}|{Artist.Trim()}|{Album.Trim()}";

    public TimeSpan EstimatedPosition
    {
        get
        {
            if (!IsPlaying || Duration <= TimeSpan.Zero)
                return Position;

            var elapsed = DateTimeOffset.UtcNow - CapturedAt;
            var est = Position + elapsed;
            return est > Duration ? Duration : (est < TimeSpan.Zero ? TimeSpan.Zero : est);
        }
    }
}
