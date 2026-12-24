using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using AppleMusicDC.Models;
using AppleMusicDC.Services;

int passed = 0;
int failed = 0;

void Check(string name, bool condition, string? detail = null)
{
    if (condition)
    {
        passed++;
        Console.WriteLine($"[PASS] {name}");
    }
    else
    {
        failed++;
        Console.WriteLine($"[FAIL] {name}{(detail is null ? "" : $" -> {detail}")}");
    }
}

void CheckEqual<T>(string name, T actual, T expected)
{
    bool ok = EqualityComparer<T>.Default.Equals(actual, expected);
    Check(name, ok, ok ? null : $"expected '{expected}', got '{actual}'");
}

// 1. TrackInfo
{
    var empty = new TrackInfo();
    CheckEqual("TrackInfo.HasTrack empty", empty.HasTrack, false);

    var track = new TrackInfo
    {
        Title = "  Karma ",
        Artist = " Tarkan ",
        Album = " Karma ",
        IsPlaying = true,
        Position = TimeSpan.FromSeconds(180),
        Duration = TimeSpan.FromSeconds(200),
        CapturedAt = DateTimeOffset.UtcNow.AddSeconds(-60)
    };
    CheckEqual("TrackInfo.HasTrack non-empty", track.HasTrack, true);
    CheckEqual("TrackInfo.TrackKey trimmed", track.TrackKey, "Karma|Tarkan|Karma");
    CheckEqual("TrackInfo.EstimatedPosition clamped to Duration", track.EstimatedPosition, TimeSpan.FromSeconds(200));

    var paused = track with { IsPlaying = false, Position = TimeSpan.FromSeconds(42) };
    CheckEqual("TrackInfo.EstimatedPosition paused stays fixed", paused.EstimatedPosition, TimeSpan.FromSeconds(42));
}

// 2. ItunesArtworkService
{
    const string SampleArt = "https://is1-ssl.mzstatic.com/image/thumb/x/100x100bb.jpg";

    CheckEqual("NormalizeText Turkish", ItunesArtworkService.NormalizeText("İSTANBUL IŞIK ŞĞÜÖÇ"), "istanbul isik sguoc");
    CheckEqual("CleanSearchText parens/remaster", ItunesArtworkService.CleanSearchText("Blinding Lights (Official Audio) - Remastered"), "Blinding Lights");
    CheckEqual("CleanSearchText feat", ItunesArtworkService.CleanSearchText("Starboy feat. Daft Punk"), "Starboy");
    CheckEqual("ExtractPrimaryArtist", ItunesArtworkService.ExtractPrimaryArtist("The Weeknd, Daft Punk"), "The Weeknd");

    var tokens = ItunesArtworkService.ExtractArtistTokens("Tarkan & Sezen Aksu feat. Ozan");
    CheckEqual("ExtractArtistTokens count", tokens.Count, 3);

    var bandTokens = ItunesArtworkService.ExtractArtistTokens("Florence and the Machine");
    CheckEqual("ExtractArtistTokens preserves 'and' in band name", bandTokens.Count, 1);

    using var goodDoc = JsonDocument.Parse($$$"""{"kind":"song","artworkUrl100":"{{{SampleArt}}}","trackName":"Karma","artistName":"Tarkan","collectionName":"Karma","trackTimeMillis":210000}""");
    int goodScore = ItunesArtworkService.ScoreCandidate(goodDoc.RootElement, "Karma", "Tarkan", "Karma", TimeSpan.FromSeconds(210));
    Check("ScoreCandidate exact match >= 195", goodScore >= 195, $"score={goodScore}");

    using var karaokeDoc = JsonDocument.Parse($$$"""{"kind":"song","artworkUrl100":"{{{SampleArt}}}","trackName":"Karma (Karaoke Version)","artistName":"Tarkan Tribute","collectionName":"Karaoke Hits","trackTimeMillis":210000}""");
    int karaokeScore = ItunesArtworkService.ScoreCandidate(karaokeDoc.RootElement, "Karma", "Tarkan", "Karma", TimeSpan.FromSeconds(210));
    Check("ScoreCandidate karaoke penalized < 75", karaokeScore < 75, $"score={karaokeScore}");

    using var remixDoc = JsonDocument.Parse($$$"""{"kind":"song","artworkUrl100":"{{{SampleArt}}}","trackName":"Karma (Remix)","artistName":"Tarkan","collectionName":"Karma","trackTimeMillis":210000}""");
    int remixAbsentScore = ItunesArtworkService.ScoreCandidate(remixDoc.RootElement, "Karma", "Tarkan", "Karma", TimeSpan.FromSeconds(210));
    int remixTargetScore = ItunesArtworkService.ScoreCandidate(remixDoc.RootElement, "Karma (Remix)", "Tarkan", "Karma", TimeSpan.FromSeconds(210));
    Check("ScoreCandidate remix penalized when absent from target", remixAbsentScore < remixTargetScore, $"{remixAbsentScore} vs {remixTargetScore}");

    using var timeAfterTimeDoc = JsonDocument.Parse($$$"""{"kind":"song","artworkUrl100":"{{{SampleArt}}}","trackName":"Time After Time","artistName":"Pink Floyd","collectionName":"Other"}""");
    CheckEqual("ScoreCandidate rejects single-word containment Time vs Time After Time", ItunesArtworkService.ScoreCandidate(timeAfterTimeDoc.RootElement, "Time", "Pink Floyd", "The Dark Side of the Moon", null), int.MinValue);

    using var titleTributeDoc = JsonDocument.Parse($$$"""{"kind":"song","artworkUrl100":"{{{SampleArt}}}","trackName":"Karma (Tarkan Cover)","artistName":"Random Singer","collectionName":"Covers"}""");
    CheckEqual("ScoreCandidate rejects artist only in track title", ItunesArtworkService.ScoreCandidate(titleTributeDoc.RootElement, "Karma", "Tarkan", "Karma", null), int.MinValue);

    using var noArtDoc = JsonDocument.Parse("""{"kind":"song","trackName":"Karma","artistName":"Tarkan","collectionName":"Karma"}""");
    CheckEqual("ScoreCandidate rejects missing artworkUrl100", ItunesArtworkService.ScoreCandidate(noArtDoc.RootElement, "Karma", "Tarkan", "Karma", null), int.MinValue);

    using var videoDoc = JsonDocument.Parse($$$"""{"kind":"music-video","artworkUrl100":"{{{SampleArt}}}","trackName":"Karma","artistName":"Tarkan","collectionName":"Karma"}""");
    CheckEqual("ScoreCandidate rejects music-video kind", ItunesArtworkService.ScoreCandidate(videoDoc.RootElement, "Karma", "Tarkan", "Karma", null), int.MinValue);

    using var akustikDoc = JsonDocument.Parse($$$"""{"kind":"song","artworkUrl100":"{{{SampleArt}}}","trackName":"Karma (Akustik)","artistName":"Tarkan","collectionName":"Karma"}""");
    int studioVsAkustik = ItunesArtworkService.ScoreCandidate(akustikDoc.RootElement, "Karma", "Tarkan", "Karma", null);
    int akustikExact = ItunesArtworkService.ScoreCandidate(akustikDoc.RootElement, "Karma (Akustik)", "Tarkan", "Karma", null);
    Check("ScoreCandidate Turkish Akustik penalized for studio target", studioVsAkustik < akustikExact, $"{studioVsAkustik} vs {akustikExact}");

    using var exactAlbumDoc = JsonDocument.Parse($$$"""{"kind":"song","artworkUrl100":"{{{SampleArt}}}","trackName":"Blinding Lights","artistName":"The Weeknd","collectionName":"After Hours"}""");
    using var compAlbumDoc = JsonDocument.Parse($$$"""{"kind":"song","artworkUrl100":"{{{SampleArt}}}","trackName":"Blinding Lights","artistName":"The Weeknd","collectionName":"The Highlights"}""");
    using var singleAlbumDoc = JsonDocument.Parse($$$"""{"kind":"song","artworkUrl100":"{{{SampleArt}}}","trackName":"Blinding Lights","artistName":"The Weeknd","collectionName":"Blinding Lights - Single"}""");
    var (exactScore, exactMatched) = ItunesArtworkService.ScoreCandidateDetailed(exactAlbumDoc.RootElement, "Blinding Lights", "The Weeknd", "After Hours", null);
    var (compScore, compMatched) = ItunesArtworkService.ScoreCandidateDetailed(compAlbumDoc.RootElement, "Blinding Lights", "The Weeknd", "After Hours", null);
    var (singleScore, singleMatched) = ItunesArtworkService.ScoreCandidateDetailed(singleAlbumDoc.RootElement, "Blinding Lights", "The Weeknd", "After Hours", null);
    Check("ScoreCandidate exact album beats Highlights & Single", exactMatched && !compMatched && !singleMatched && exactScore > singleScore && singleScore > compScore);

    using var albumEntityDoc = JsonDocument.Parse($$$"""{"artworkUrl100":"{{{SampleArt}}}","collectionName":"After Hours","artistName":"The Weeknd"}""");
    int albumEntityScore = ItunesArtworkService.ScoreAlbumCandidate(albumEntityDoc.RootElement, "After Hours", "The Weeknd");
    Check("ScoreAlbumCandidate exact match >= 120", albumEntityScore >= 120, $"score={albumEntityScore}");
    CheckEqual("ScoreAlbumCandidate wrong artist rejected", ItunesArtworkService.ScoreAlbumCandidate(albumEntityDoc.RootElement, "After Hours", "Someone Else"), int.MinValue);
}

// 3. DiscordIpcClient
{
    CheckEqual("ClampDiscordText 1-char padded", DiscordIpcClient.ClampDiscordText("A", "Fallback"), "A ");
    CheckEqual("ClampDiscordText whitespace fallback", DiscordIpcClient.ClampDiscordText("   ", "Apple Music"), "Apple Music");

    string withBoundaryEmoji = new string('a', 126) + "\U0001F525" + "extra";
    string clampedEmoji = DiscordIpcClient.ClampDiscordText(withBoundaryEmoji, "Fallback");
    bool hasUnpairedSurrogate = false;
    for (int i = 0; i < clampedEmoji.Length; i++)
    {
        if (char.IsHighSurrogate(clampedEmoji[i]) && (i + 1 >= clampedEmoji.Length || !char.IsLowSurrogate(clampedEmoji[i + 1])))
            hasUnpairedSurrogate = true;
    }
    Check("ClampDiscordText preserves UTF-16 surrogate boundary", !hasUnpairedSurrogate && clampedEmoji.Length == 127, $"len={clampedEmoji.Length}");

    CheckEqual("TryExtractUsername whitespace global_name fallback", DiscordIpcClient.TryExtractUsername("""{"data":{"user":{"global_name":"   ","username":"fallbackuser"}}}"""), "fallbackuser");
    CheckEqual("TryExtractUsername empty global_name fallback", DiscordIpcClient.TryExtractUsername("""{"data":{"user":{"global_name":"","username":"fallbackuser"}}}"""), "fallbackuser");
}

// 4. TrayIconManager FormatTooltip & FormatStatusLine
{
    CheckEqual("FormatTooltip null track", TrayIconManager.FormatTooltip(null), "AppleMusicDC");
    CheckEqual("FormatTooltip paused track", TrayIconManager.FormatTooltip(new TrackInfo { Title = "Karma", Artist = "Tarkan", IsPlaying = false }), "AppleMusicDC");
    CheckEqual("FormatTooltip empty artist", TrayIconManager.FormatTooltip(new TrackInfo { Title = "Karma", Artist = "", IsPlaying = true }), "AppleMusicDC: Karma");
    CheckEqual("FormatTooltip with artist", TrayIconManager.FormatTooltip(new TrackInfo { Title = "Karma", Artist = "Tarkan", IsPlaying = true }), "AppleMusicDC: Karma - Tarkan");

    string emojiTip = TrayIconManager.FormatTooltip(new TrackInfo { Title = new string('a', 111) + "\U0001F525" + "extra", Artist = "", IsPlaying = true });
    bool tipUnpaired = false;
    for (int i = 0; i < emojiTip.Length; i++)
    {
        if (char.IsHighSurrogate(emojiTip[i]) && (i + 1 >= emojiTip.Length || !char.IsLowSurrogate(emojiTip[i + 1])))
            tipUnpaired = true;
    }
    Check("FormatTooltip preserves UTF-16 surrogate boundary", !tipUnpaired && emojiTip.Length == 126, $"len={emojiTip.Length}");

    CheckEqual("FormatStatusLine empty artist", TrayIconManager.FormatStatusLine(new CoordinatorState(new TrackInfo { Title = "Karma", Artist = "", IsPlaying = true }, true, "Ok")), "Çalıyor: Karma");
    CheckEqual("FormatStatusLine waiting", TrayIconManager.FormatStatusLine(new CoordinatorState(null, false, "Discord bekleniyor")), "Discord: Discord bekleniyor");
}

// 5. PresenceCoordinator.ShouldPushUpdate
{
    var t1 = new TrackInfo
    {
        Title = "Song A",
        Artist = "Artist A",
        Album = "Album A",
        IsPlaying = true,
        Position = TimeSpan.FromSeconds(10),
        Duration = TimeSpan.FromSeconds(200),
        HasRealTimeline = true,
        CapturedAt = DateTimeOffset.UtcNow,
        ArtworkUrl = "https://example.com/a.jpg"
    };

    CheckEqual("ShouldPushUpdate null lastSent", PresenceCoordinator.ShouldPushUpdate(null, t1), true);
    CheckEqual("ShouldPushUpdate small drift <= 4.5s", PresenceCoordinator.ShouldPushUpdate(t1, t1 with { Position = TimeSpan.FromSeconds(12) }), false);
    CheckEqual("ShouldPushUpdate large drift > 4.5s", PresenceCoordinator.ShouldPushUpdate(t1, t1 with { Position = TimeSpan.FromSeconds(20) }), true);
    CheckEqual("ShouldPushUpdate track change", PresenceCoordinator.ShouldPushUpdate(t1, t1 with { Title = "Song B" }), true);
    CheckEqual("ShouldPushUpdate artwork change", PresenceCoordinator.ShouldPushUpdate(t1, t1 with { ArtworkUrl = "https://example.com/b.jpg" }), true);
    CheckEqual("ShouldPushUpdate no real timeline ignores drift", PresenceCoordinator.ShouldPushUpdate(t1, t1 with { HasRealTimeline = false, Position = TimeSpan.FromSeconds(90) }), false);
    CheckEqual("ShouldPushUpdate duration resolved from zero", PresenceCoordinator.ShouldPushUpdate(t1 with { Duration = TimeSpan.Zero, HasRealTimeline = false }, t1), true);
}

// 6. SettingsService
{
    CheckEqual("ExtractExePath quoted", SettingsService.ExtractExePathFromRunValue("\"C:\\Program Files\\AppleMusicDC\\AppleMusicDC.exe\" --minimized"), @"C:\Program Files\AppleMusicDC\AppleMusicDC.exe");
    CheckEqual("ExtractExePath unquoted spaces with arg", SettingsService.ExtractExePathFromRunValue(@"C:\Program Files\AppleMusicDC\AppleMusicDC.exe --minimized"), @"C:\Program Files\AppleMusicDC\AppleMusicDC.exe");
    CheckEqual("ExtractExePath unquoted with arg", SettingsService.ExtractExePathFromRunValue(@"C:\App\AppleMusicDC.exe --minimized"), @"C:\App\AppleMusicDC.exe");
    CheckEqual("ExtractExePath bare", SettingsService.ExtractExePathFromRunValue(@"C:\App\AppleMusicDC.exe"), @"C:\App\AppleMusicDC.exe");

    CheckEqual("IsCanonicalRunValue quoted exact", SettingsService.IsCanonicalRunValue("\"C:\\Program Files\\AppleMusicDC\\AppleMusicDC.exe\"", @"C:\Program Files\AppleMusicDC\AppleMusicDC.exe"), true);
    CheckEqual("IsCanonicalRunValue unquoted rejected", SettingsService.IsCanonicalRunValue(@"C:\Program Files\AppleMusicDC\AppleMusicDC.exe", @"C:\Program Files\AppleMusicDC\AppleMusicDC.exe"), false);
    CheckEqual("IsCanonicalRunValue minimized arg rejected", SettingsService.IsCanonicalRunValue("\"C:\\Program Files\\AppleMusicDC\\AppleMusicDC.exe\" --minimized", @"C:\Program Files\AppleMusicDC\AppleMusicDC.exe"), false);

    CheckEqual("StartupApproved 0x02 enabled", SettingsService.IsStartupApprovedDisabled([0x02, 0x00]), false);
    CheckEqual("StartupApproved 0x06 enabled", SettingsService.IsStartupApprovedDisabled([0x06, 0x00]), false);
    CheckEqual("StartupApproved 0x03 disabled", SettingsService.IsStartupApprovedDisabled([0x03, 0x00]), true);
    CheckEqual("StartupApproved 0x07 disabled", SettingsService.IsStartupApprovedDisabled([0x07, 0x00]), true);
    CheckEqual("StartupApproved 0x01 disabled", SettingsService.IsStartupApprovedDisabled([0x01, 0x00]), true);
    CheckEqual("StartupApproved 0x00 not enabled", SettingsService.IsStartupApprovedDisabled([0x00, 0x00]), true);
    CheckEqual("StartupApproved null", SettingsService.IsStartupApprovedDisabled(null), false);
    CheckEqual("StartupApproved empty", SettingsService.IsStartupApprovedDisabled([]), false);

    string tempDir = Path.Combine(Path.GetTempPath(), $"AppleMusicDC-AotTest-{Guid.NewGuid():N}");
    try
    {
        string tempSettingsFile = Path.Combine(tempDir, "settings.json");
        var svc = new SettingsService(tempSettingsFile);
        var saved = new AppSettings { Enabled = false, StartWithWindows = true, StartMinimized = true };
        CheckEqual("Settings Save returns true", svc.Save(saved, applyStartup: false), true);
        Check("Atomic Save removes .tmp", !File.Exists(tempSettingsFile + ".tmp"));
        var loaded = svc.Load();
        CheckEqual("Settings round-trip Enabled", loaded.Enabled, false);
        CheckEqual("Settings round-trip StartWithWindows", loaded.StartWithWindows, true);
        CheckEqual("Settings round-trip StartMinimized", loaded.StartMinimized, true);
    }
    finally
    {
        if (Directory.Exists(tempDir))
            Directory.Delete(tempDir, true);
    }
}

// 6b. Bounded Shutdown & Stalled Pipe IPC Tests
{
    await RunBoundedShutdownTestsAsync();
}

// 7. Version check
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    string? csprojPath = null;
    while (dir is not null)
    {
        var candidate = Path.Combine(dir.FullName, "AppleMusicDC.csproj");
        if (File.Exists(candidate))
        {
            csprojPath = candidate;
            break;
        }
        dir = dir.Parent;
    }
    Check("Locate NativeAOT csproj", csprojPath is not null);
    if (csprojPath is not null)
    {
        string csprojText = File.ReadAllText(csprojPath);
        Check("Version 1.0.1", csprojText.Contains("<Version>1.0.1</Version>", StringComparison.Ordinal));
        Check("FileVersion 1.0.1.0", csprojText.Contains("<FileVersion>1.0.1.0</FileVersion>", StringComparison.Ordinal));
    }
}

Console.WriteLine();
Console.WriteLine($"Total: {passed + failed}, Passed: {passed}, Failed: {failed}");
return failed == 0 ? 0 : 1;

async Task RunBoundedShutdownTestsAsync()
{
    // 1. Live mock + stalled-pipe Discord IPC shutdown
    string pipeName = $"applemusicdc-aot-stall-{Guid.NewGuid():N}";
    using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    using var server = new NamedPipeServerStream(
        pipeName,
        PipeDirection.InOut,
        1,
        PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous);

    var serverTask = Task.Run(async () =>
    {
        await server.WaitForConnectionAsync(serverCts.Token);
        _ = await ReadPipeFrameAsync(server, serverCts.Token);
        await WritePipeFrameAsync(server, 1, """{"cmd":"DISPATCH","evt":"READY","data":{"user":{"username":"aottest"}}}""", serverCts.Token);
        try { await Task.Delay(Timeout.Infinite, serverCts.Token); } catch { }
    }, serverCts.Token);

    using (var client = new DiscordIpcClient(() => [pipeName]) { WriteTimeout = TimeSpan.FromMilliseconds(300) })
    {
        bool connected = await client.ConnectAsync(serverCts.Token);
        Check("AOT IPC ConnectAsync", connected);
        CheckEqual("AOT IPC username status", client.LastStatus, "Bağlandı (aottest)");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var clearCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        _ = await client.ClearActivityAsync(clearCts.Token);
        await client.DisconnectAsync(TimeSpan.FromMilliseconds(300));
        sw.Stop();

        Check("AOT stalled-pipe shutdown bounded < 2500ms", sw.ElapsedMilliseconds < 2500, $"elapsed={sw.ElapsedMilliseconds}ms");
        CheckEqual("AOT stalled-pipe disconnected", client.IsConnected, false);
    }

    serverCts.Cancel();
    try { await serverTask; } catch { }

    // 2. PresenceCoordinator.StopAsync bounds a hung detector
    using var releaseDetector = new ManualResetEventSlim(false);
    using var dummyDiscord = new DiscordIpcClient(() => []);
    using (var coord = new PresenceCoordinator(
        new AppSettings { Enabled = true },
        async _ =>
        {
            await Task.Run(() => releaseDetector.Wait(TimeSpan.FromSeconds(5)));
            return null;
        },
        dummyDiscord))
    {
        coord.Start();
        await Task.Delay(120);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await coord.StopAsync(TimeSpan.FromMilliseconds(800));
        sw.Stop();
        Check("AOT Coordinator.StopAsync bounded < 2500ms", sw.ElapsedMilliseconds < 2500, $"elapsed={sw.ElapsedMilliseconds}ms");
    }
    releaseDetector.Set();
}

static async Task WritePipeFrameAsync(Stream stream, int opcode, string json, CancellationToken ct)
{
    byte[] body = Encoding.UTF8.GetBytes(json);
    byte[] packet = new byte[8 + body.Length];
    BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(0, 4), opcode);
    BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4, 4), body.Length);
    Buffer.BlockCopy(body, 0, packet, 8, body.Length);
    await stream.WriteAsync(packet, ct);
    await stream.FlushAsync(ct);
}

static async Task<(int Opcode, string Json)?> ReadPipeFrameAsync(Stream stream, CancellationToken ct)
{
    byte[] header = new byte[8];
    if (!await ReadExactBytesAsync(stream, header, ct))
        return null;

    int opcode = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
    int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
    byte[] body = new byte[length];
    if (length > 0 && !await ReadExactBytesAsync(stream, body, ct))
        return null;

    return (opcode, Encoding.UTF8.GetString(body));
}

static async Task<bool> ReadExactBytesAsync(Stream stream, byte[] buffer, CancellationToken ct)
{
    int offset = 0;
    while (offset < buffer.Length)
    {
        int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct);
        if (read == 0)
            return false;
        offset += read;
    }
    return true;
}
