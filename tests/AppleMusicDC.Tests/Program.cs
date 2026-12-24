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

// 2. AppleMusicDetector
{
    CheckEqual("IsAppleMusicAppId AppleMusic", AppleMusicDetector.IsAppleMusicAppId("AppleInc.AppleMusicWin_nzyj5cx40ttqa!App"), true);
    CheckEqual("IsAppleMusicAppId iTunes", AppleMusicDetector.IsAppleMusicAppId("AppleInc.iTunes_nzyj5cx40ttqa!iTunes"), true);
    CheckEqual("IsAppleMusicAppId Spotify", AppleMusicDetector.IsAppleMusicAppId("SpotifyAB.SpotifyMusic"), false);

    var (ar1, al1) = AppleMusicDetector.SplitArtistAndAlbum("Tarkan — Karma");
    CheckEqual("SplitArtistAndAlbum em-dash", $"{ar1}|{al1}", "Tarkan|Karma");
    var (ar2, al2) = AppleMusicDetector.SplitArtistAndAlbum("Daft Punk – Discovery");
    CheckEqual("SplitArtistAndAlbum en-dash", $"{ar2}|{al2}", "Daft Punk|Discovery");
    var (ar3, al3) = AppleMusicDetector.SplitArtistAndAlbum("Sezen Aksu");
    CheckEqual("SplitArtistAndAlbum no-sep", $"{ar3}|{al3}", "Sezen Aksu|");

    Check("TryParseClock 3:45", AppleMusicDetector.TryParseClock("3:45", out var c1) && c1 == TimeSpan.FromSeconds(225));
    Check("TryParseClock -1:20", AppleMusicDetector.TryParseClock("-1:20", out var c2) && c2 == TimeSpan.FromSeconds(80));
    Check("TryParseClock U+2212 1:20", AppleMusicDetector.TryParseClock("\u22121:20", out var c3) && c3 == TimeSpan.FromSeconds(80));
    Check("TryParseClock 1:02:03", AppleMusicDetector.TryParseClock("1:02:03", out var c4) && c4 == new TimeSpan(1, 2, 3));
    CheckEqual("TryParseClock invalid", AppleMusicDetector.TryParseClock("abc", out _), false);
    CheckEqual("TryParseClock rejects negative seconds", AppleMusicDetector.TryParseClock("1:-20", out _), false);
    CheckEqual("TryParseClock rejects >= 60 seconds", AppleMusicDetector.TryParseClock("1:99", out _), false);
    CheckEqual("TryParseClock rejects >= 60 minutes in h:mm:ss", AppleMusicDetector.TryParseClock("1:65:00", out _), false);
    Check("TryParseClock accepts 0:59", AppleMusicDetector.TryParseClock("0:59", out var c5) && c5 == TimeSpan.FromSeconds(59));
    Check("TryParseClock accepts 1:59:59", AppleMusicDetector.TryParseClock("1:59:59", out var c6) && c6 == new TimeSpan(1, 59, 59));

    var tAscii = AppleMusicDetector.ResolveTimelineFromClockTexts("1:00", "-2:30");
    CheckEqual("ResolveTimeline ASCII minus remaining", tAscii, (TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(210)));

    var tUnicode = AppleMusicDetector.ResolveTimelineFromClockTexts("1:00", "\u22122:30");
    CheckEqual("ResolveTimeline Unicode U+2212 remaining", tUnicode, (TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(210)));

    var tTotal = AppleMusicDetector.ResolveTimelineFromClockTexts("1:00", "3:30");
    CheckEqual("ResolveTimeline positive total", tTotal, (TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(210)));

    var tClamp = AppleMusicDetector.ResolveTimelineFromClockTexts("4:00", "3:30");
    CheckEqual("ResolveTimeline clamp pos > total", tClamp, (TimeSpan.FromSeconds(210), TimeSpan.FromSeconds(210)));

    CheckEqual("IsUiBadgeText Lossless", AppleMusicDetector.IsUiBadgeText("Lossless"), true);
    CheckEqual("IsUiBadgeText Dolby Atmos", AppleMusicDetector.IsUiBadgeText("Dolby Atmos"), true);
    CheckEqual("IsUiBadgeText Explicit", AppleMusicDetector.IsUiBadgeText("Explicit"), true);
    CheckEqual("IsUiBadgeText E", AppleMusicDetector.IsUiBadgeText("E"), true);
    CheckEqual("IsUiBadgeText track title", AppleMusicDetector.IsUiBadgeText("Karma"), false);
}

// 3. ItunesArtworkService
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

    using var crazyInLoveDoc = JsonDocument.Parse($$$"""{"kind":"song","artworkUrl100":"{{{SampleArt}}}","trackName":"Crazy In Love","artistName":"Artist","collectionName":"Other"}""");
    CheckEqual("ScoreCandidate rejects single-word containment Love vs Crazy In Love", ItunesArtworkService.ScoreCandidate(crazyInLoveDoc.RootElement, "Love", "Artist", "Album", null), int.MinValue);

    using var titleTributeDoc = JsonDocument.Parse($$$"""{"kind":"song","artworkUrl100":"{{{SampleArt}}}","trackName":"Karma (Tarkan Cover)","artistName":"Random Singer","collectionName":"Covers"}""");
    CheckEqual("ScoreCandidate rejects artist only in track title", ItunesArtworkService.ScoreCandidate(titleTributeDoc.RootElement, "Karma", "Tarkan", "Karma", null), int.MinValue);

    using var noArtDoc = JsonDocument.Parse("""{"kind":"song","trackName":"Karma","artistName":"Tarkan","collectionName":"Karma"}""");
    CheckEqual("ScoreCandidate rejects missing artworkUrl100", ItunesArtworkService.ScoreCandidate(noArtDoc.RootElement, "Karma", "Tarkan", "Karma", null), int.MinValue);

    using var videoDoc = JsonDocument.Parse($$$"""{"kind":"music-video","artworkUrl100":"{{{SampleArt}}}","trackName":"Karma","artistName":"Tarkan","collectionName":"Karma"}""");
    CheckEqual("ScoreCandidate rejects music-video kind", ItunesArtworkService.ScoreCandidate(videoDoc.RootElement, "Karma", "Tarkan", "Karma", null), int.MinValue);

    using var akustikDoc = JsonDocument.Parse($$$"""{"kind":"song","artworkUrl100":"{{{SampleArt}}}","trackName":"Karma (Akustik)","artistName":"Tarkan","collectionName":"Karma"}""");
    int studioVsAkustik = ItunesArtworkService.ScoreCandidate(akustikDoc.RootElement, "Karma", "Tarkan", "Karma", null);
    int akustikVsStudio = ItunesArtworkService.ScoreCandidate(goodDoc.RootElement, "Karma (Akustik)", "Tarkan", "Karma", null);
    int akustikExact = ItunesArtworkService.ScoreCandidate(akustikDoc.RootElement, "Karma (Akustik)", "Tarkan", "Karma", null);
    Check("ScoreCandidate Turkish Akustik penalized for studio target", studioVsAkustik < akustikExact, $"{studioVsAkustik} vs {akustikExact}");
    Check("ScoreCandidate studio penalized for Akustik target", akustikVsStudio < akustikExact, $"{akustikVsStudio} vs {akustikExact}");

    using var exactAlbumDoc = JsonDocument.Parse($$$"""{"kind":"song","artworkUrl100":"{{{SampleArt}}}","trackName":"Blinding Lights","artistName":"The Weeknd","collectionName":"After Hours"}""");
    using var compAlbumDoc = JsonDocument.Parse($$$"""{"kind":"song","artworkUrl100":"{{{SampleArt}}}","trackName":"Blinding Lights","artistName":"The Weeknd","collectionName":"The Highlights"}""");
    using var singleAlbumDoc = JsonDocument.Parse($$$"""{"kind":"song","artworkUrl100":"{{{SampleArt}}}","trackName":"Blinding Lights","artistName":"The Weeknd","collectionName":"Blinding Lights - Single"}""");
    var (exactScore, exactMatched) = ItunesArtworkService.ScoreCandidateDetailed(exactAlbumDoc.RootElement, "Blinding Lights", "The Weeknd", "After Hours", null);
    var (compScore, compMatched) = ItunesArtworkService.ScoreCandidateDetailed(compAlbumDoc.RootElement, "Blinding Lights", "The Weeknd", "After Hours", null);
    var (singleScore, singleMatched) = ItunesArtworkService.ScoreCandidateDetailed(singleAlbumDoc.RootElement, "Blinding Lights", "The Weeknd", "After Hours", null);
    Check("ScoreCandidate exact album beats Highlights & Single", exactMatched && !compMatched && !singleMatched && exactScore > singleScore && singleScore > compScore, $"exact={exactScore}, single={singleScore}, comp={compScore}");

    using var albumEntityDoc = JsonDocument.Parse($$$"""{"artworkUrl100":"{{{SampleArt}}}","collectionName":"After Hours","artistName":"The Weeknd"}""");
    int albumEntityScore = ItunesArtworkService.ScoreAlbumCandidate(albumEntityDoc.RootElement, "After Hours", "The Weeknd");
    Check("ScoreAlbumCandidate exact match >= 120", albumEntityScore >= 120, $"score={albumEntityScore}");
    CheckEqual("ScoreAlbumCandidate wrong artist rejected", ItunesArtworkService.ScoreAlbumCandidate(albumEntityDoc.RootElement, "After Hours", "Someone Else"), int.MinValue);
}

// 4. DiscordIpcClient ClampDiscordText
{
    CheckEqual("ClampDiscordText 1-char padded", DiscordIpcClient.ClampDiscordText("A", "Fallback"), "A ");
    CheckEqual("ClampDiscordText whitespace fallback", DiscordIpcClient.ClampDiscordText("   ", "Apple Music"), "Apple Music");

    string long150 = new('x', 150);
    string clamped150 = DiscordIpcClient.ClampDiscordText(long150, "Fallback");
    CheckEqual("ClampDiscordText 150->128", clamped150.Length, 128);
    Check("ClampDiscordText ends with ellipsis", clamped150.EndsWith('…'));

    // 126 ASCII chars + 1 surrogate-pair emoji (2 UTF-16 chars) + extra chars => index 126 is high surrogate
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

// 4b. TrayIconManager.FormatTooltip
{
    CheckEqual("FormatTooltip null track", TrayIconManager.FormatTooltip(null), "AppleMusicDC");
    CheckEqual("FormatTooltip paused track", TrayIconManager.FormatTooltip(new TrackInfo { Title = "Karma", Artist = "Tarkan", IsPlaying = false }), "AppleMusicDC");
    CheckEqual("FormatTooltip empty artist", TrayIconManager.FormatTooltip(new TrackInfo { Title = "Karma", Artist = "", IsPlaying = true }), "AppleMusicDC: Karma");
    CheckEqual("FormatTooltip with artist", TrayIconManager.FormatTooltip(new TrackInfo { Title = "Karma", Artist = "Tarkan", IsPlaying = true }), "AppleMusicDC: Karma - Tarkan");

    string longTip = TrayIconManager.FormatTooltip(new TrackInfo { Title = new string('x', 150), Artist = "", IsPlaying = true });
    Check("FormatTooltip truncates to 127 with ellipsis", longTip.Length == 127 && longTip.EndsWith('…'), $"len={longTip.Length}");

    // "AppleMusicDC: " (14) + 111 'a' = 125 -> high surrogate sits at index 125 (cut - 1)
    string emojiTip = TrayIconManager.FormatTooltip(new TrackInfo { Title = new string('a', 111) + "\U0001F525" + "extra", Artist = "", IsPlaying = true });
    bool tipUnpaired = false;
    for (int i = 0; i < emojiTip.Length; i++)
    {
        if (char.IsHighSurrogate(emojiTip[i]) && (i + 1 >= emojiTip.Length || !char.IsLowSurrogate(emojiTip[i + 1])))
            tipUnpaired = true;
    }
    Check("FormatTooltip preserves UTF-16 surrogate boundary", !tipUnpaired && emojiTip.Length == 126, $"len={emojiTip.Length}");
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

// 6. SettingsService.ExtractExePathFromRunValue, StartupApproved, Canonical & Atomic Save/Load
{
    CheckEqual("ExtractExePath quoted", SettingsService.ExtractExePathFromRunValue("\"C:\\Program Files\\AppleMusicDC\\AppleMusicDC.exe\" --minimized"), @"C:\Program Files\AppleMusicDC\AppleMusicDC.exe");
    CheckEqual("ExtractExePath unquoted spaces with arg", SettingsService.ExtractExePathFromRunValue(@"C:\Program Files\AppleMusicDC\AppleMusicDC.exe --minimized"), @"C:\Program Files\AppleMusicDC\AppleMusicDC.exe");
    CheckEqual("ExtractExePath unquoted with arg", SettingsService.ExtractExePathFromRunValue(@"C:\App\AppleMusicDC.exe --minimized"), @"C:\App\AppleMusicDC.exe");
    CheckEqual("ExtractExePath bare", SettingsService.ExtractExePathFromRunValue(@"C:\App\AppleMusicDC.exe"), @"C:\App\AppleMusicDC.exe");

    CheckEqual("IsCanonicalRunValue quoted exact", SettingsService.IsCanonicalRunValue("\"C:\\Program Files\\AppleMusicDC\\AppleMusicDC.exe\"", @"C:\Program Files\AppleMusicDC\AppleMusicDC.exe"), true);
    CheckEqual("IsCanonicalRunValue unquoted rejected", SettingsService.IsCanonicalRunValue(@"C:\Program Files\AppleMusicDC\AppleMusicDC.exe", @"C:\Program Files\AppleMusicDC\AppleMusicDC.exe"), false);
    CheckEqual("IsCanonicalRunValue minimized arg rejected", SettingsService.IsCanonicalRunValue("\"C:\\Program Files\\AppleMusicDC\\AppleMusicDC.exe\" --minimized", @"C:\Program Files\AppleMusicDC\AppleMusicDC.exe"), false);

    CheckEqual("StartupApproved 0x02 enabled", SettingsService.IsStartupApprovedDisabled([0x02, 0x00]), false);
    CheckEqual("StartupApproved 0x03 disabled", SettingsService.IsStartupApprovedDisabled([0x03, 0x00]), true);
    CheckEqual("StartupApproved 0x06 enabled", SettingsService.IsStartupApprovedDisabled([0x06, 0x00]), false);
    CheckEqual("StartupApproved 0x07 disabled", SettingsService.IsStartupApprovedDisabled([0x07, 0x00]), true);
    CheckEqual("StartupApproved 0x01 disabled", SettingsService.IsStartupApprovedDisabled([0x01, 0x00]), true);
    CheckEqual("StartupApproved 0x00 not enabled", SettingsService.IsStartupApprovedDisabled([0x00, 0x00]), true);
    CheckEqual("StartupApproved null", SettingsService.IsStartupApprovedDisabled(null), false);
    CheckEqual("StartupApproved empty", SettingsService.IsStartupApprovedDisabled([]), false);

    string tempDir = Path.Combine(Path.GetTempPath(), $"AppleMusicDC-Test-{Guid.NewGuid():N}");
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

// 7. Live Mock Named Pipe Discord IPC Integration Test
{
    await RunDiscordMockIpcTestAsync();
}

// 7b. Bounded Shutdown & Hung Probe Tests
{
    await RunBoundedShutdownTestsAsync();
}

// 8. macOS LF Hygiene & Parity Check
{
    var repoRoot = FindRepoRoot();
    Check("Locate AppleMusicDC repo root", repoRoot is not null);
    if (repoRoot is not null)
    {
        var macosFiles = Directory.GetFiles(Path.Combine(repoRoot, "macos"), "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".sh", StringComparison.OrdinalIgnoreCase)
                     || f.EndsWith(".swift", StringComparison.OrdinalIgnoreCase)
                     || f.EndsWith(".plist", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Check("macOS files found >= 10", macosFiles.Count >= 10, $"count={macosFiles.Count}");
        foreach (var file in macosFiles)
        {
            byte[] bytes = File.ReadAllBytes(file);
            bool hasCr = Array.IndexOf(bytes, (byte)'\r') >= 0;
            Check($"macOS LF line endings: {Path.GetFileName(file)}", !hasCr);
        }

        string csprojText = File.ReadAllText(Path.Combine(repoRoot, "AppleMusicDC.csproj"));
        Check("Version parity: csproj Version 1.0.0", csprojText.Contains("<Version>1.0.0</Version>", StringComparison.Ordinal));
        Check("Version parity: csproj FileVersion 1.0.0.0", csprojText.Contains("<FileVersion>1.0.0.0</FileVersion>", StringComparison.Ordinal));

        string plistText = File.ReadAllText(Path.Combine(repoRoot, "macos", "Info.plist"));
        Check("Version parity: Info.plist CFBundleShortVersionString 1.0.0", plistText.Contains("<key>CFBundleShortVersionString</key>\n    <string>1.0.0</string>", StringComparison.Ordinal));
        Check("Version parity: Info.plist CFBundleVersion 1.0.0", plistText.Contains("<key>CFBundleVersion</key>\n    <string>1.0.0</string>", StringComparison.Ordinal));

        string swiftIpcText = File.ReadAllText(Path.Combine(repoRoot, "macos", "Sources", "DiscordIpcClient.swift"));
        Check("macOS parity: DiscordIpcClient.extractUsername trims whitespace", swiftIpcText.Contains("trimmingCharacters(in: .whitespacesAndNewlines)", StringComparison.Ordinal));
        Check("macOS parity: DiscordIpcClient has bounded shutdown()", swiftIpcText.Contains("func shutdown(timeoutSeconds:", StringComparison.Ordinal));

        string swiftSettingsText = File.ReadAllText(Path.Combine(repoRoot, "macos", "Sources", "SettingsService.swift"));
        Check("macOS parity: SettingsService unregisters .requiresApproval", swiftSettingsText.Contains(".requiresApproval", StringComparison.Ordinal));
    }
}

Console.WriteLine();
Console.WriteLine($"Total: {passed + failed}, Passed: {passed}, Failed: {failed}");
return failed == 0 ? 0 : 1;

static string? FindRepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "AppleMusicDC.csproj")))
            return dir.FullName;
        dir = dir.Parent;
    }
    return null;
}

async Task RunDiscordMockIpcTestAsync()
{
    string pipeName = $"applemusicdc-test-{Guid.NewGuid():N}";
    using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    using var server = new NamedPipeServerStream(
        pipeName,
        PipeDirection.InOut,
        1,
        PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous);

    string? handshakeClientId = null;
    bool gotPong = false;
    string? setActivityCmd = null;
    int setActivityType = -1;
    string? setActivityDetails = null;
    bool clearedActivityIsNull = false;

    var serverTask = Task.Run(async () =>
    {
        await server.WaitForConnectionAsync(serverCts.Token);

        // 1. Read Handshake
        var hs = await ReadPipeFrameAsync(server, serverCts.Token);
        if (hs is { Opcode: 0 })
        {
            using var doc = JsonDocument.Parse(hs.Value.Json);
            handshakeClientId = doc.RootElement.GetProperty("client_id").GetString();
        }

        await WritePipeFrameAsync(server, 1, """{"cmd":"DISPATCH","evt":"READY","data":{"user":{"global_name":"TestUser","username":"testuser"}}}""", serverCts.Token);

        // 2. Send OpPing (3) and expect OpPong (4)
        await WritePipeFrameAsync(server, 3, "{}", serverCts.Token);
        var pongFrame = await ReadPipeFrameAsync(server, serverCts.Token);
        gotPong = pongFrame is { Opcode: 4 };

        // 3. Read SET_ACTIVITY
        var setFrame = await ReadPipeFrameAsync(server, serverCts.Token);
        if (setFrame is { Opcode: 1 })
        {
            using var doc = JsonDocument.Parse(setFrame.Value.Json);
            setActivityCmd = doc.RootElement.GetProperty("cmd").GetString();
            var activity = doc.RootElement.GetProperty("args").GetProperty("activity");
            setActivityType = activity.GetProperty("type").GetInt32();
            setActivityDetails = activity.GetProperty("details").GetString();
        }

        // 4. Send ERROR event
        await WritePipeFrameAsync(server, 1, """{"evt":"ERROR","data":{"message":"Rate limited"}}""", serverCts.Token);

        // 5. Read ClearActivity
        var clearFrame = await ReadPipeFrameAsync(server, serverCts.Token);
        if (clearFrame is { Opcode: 1 })
        {
            using var doc = JsonDocument.Parse(clearFrame.Value.Json);
            var argsEl = doc.RootElement.GetProperty("args");
            clearedActivityIsNull = !argsEl.TryGetProperty("activity", out var actProp)
                || actProp.ValueKind == JsonValueKind.Null;
        }
    }, serverCts.Token);

    using var client = new DiscordIpcClient(() => [pipeName]);
    bool connected = await client.ConnectAsync(serverCts.Token);
    Check("IPC ConnectAsync", connected);
    CheckEqual("IPC Handshake username status", client.LastStatus, "Bağlandı (TestUser)");

    await Task.Delay(120, serverCts.Token);

    var sampleTrack = new TrackInfo
    {
        Title = "Dudu",
        Artist = "Tarkan",
        Album = "Dudu",
        IsPlaying = true,
        Position = TimeSpan.FromSeconds(15),
        Duration = TimeSpan.FromSeconds(240),
        HasRealTimeline = true,
        CapturedAt = DateTimeOffset.UtcNow,
        ArtworkUrl = "https://is1-ssl.mzstatic.com/image/thumb/sample/512x512bb.jpg"
    };
    bool sentSet = await client.SetListeningActivityAsync(sampleTrack, serverCts.Token);
    Check("IPC SetListeningActivityAsync", sentSet);

    await Task.Delay(120, serverCts.Token);
    CheckEqual("IPC Error event captured", client.LastStatus, "Discord: Rate limited");

    bool sentClear = await client.ClearActivityAsync(serverCts.Token);
    Check("IPC ClearActivityAsync", sentClear);

    await serverTask;
    await client.DisconnectAsync();

    CheckEqual("IPC disconnected state", client.IsConnected, false);
    CheckEqual("IPC server saw client_id", handshakeClientId, "1582104036545396788");
    Check("IPC server received PONG for PING", gotPong);
    CheckEqual("IPC server saw SET_ACTIVITY", setActivityCmd, "SET_ACTIVITY");
    CheckEqual("IPC server saw Listening type=2", setActivityType, 2);
    CheckEqual("IPC server saw track details", setActivityDetails, "Dudu");
    Check("IPC server saw null activity on Clear", clearedActivityIsNull);
}

async Task RunBoundedShutdownTestsAsync()
{
    // 1. Stalled pipe shutdown completes promptly
    string stalledPipe = $"applemusicdc-stall-{Guid.NewGuid():N}";
    using var stallServerCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    using var stallServer = new NamedPipeServerStream(
        stalledPipe,
        PipeDirection.InOut,
        1,
        PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous);

    var serverAccept = Task.Run(async () =>
    {
        await stallServer.WaitForConnectionAsync(stallServerCts.Token);
        _ = await ReadPipeFrameAsync(stallServer, stallServerCts.Token);
        await WritePipeFrameAsync(stallServer, 1, """{"cmd":"DISPATCH","evt":"READY","data":{"user":{"username":"stalltest"}}}""", stallServerCts.Token);
        // Stop reading to simulate a frozen Discord instance
        try { await Task.Delay(Timeout.Infinite, stallServerCts.Token); } catch { }
    }, stallServerCts.Token);

    using (var stalledClient = new DiscordIpcClient(() => [stalledPipe]) { WriteTimeout = TimeSpan.FromMilliseconds(300) })
    {
        bool connected = await stalledClient.ConnectAsync(stallServerCts.Token);
        Check("Stalled-pipe ConnectAsync", connected);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var clearCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        _ = await stalledClient.ClearActivityAsync(clearCts.Token);
        await stalledClient.DisconnectAsync(TimeSpan.FromMilliseconds(300));
        sw.Stop();

        Check("Stalled-pipe shutdown bounded < 2500ms", sw.ElapsedMilliseconds < 2500, $"elapsed={sw.ElapsedMilliseconds}ms");
        CheckEqual("Stalled-pipe client disconnected", stalledClient.IsConnected, false);
    }
    stallServerCts.Cancel();
    try { await serverAccept; } catch { }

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
        Check("Coordinator.StopAsync bounded against hung detector < 2500ms", sw.ElapsedMilliseconds < 2500, $"elapsed={sw.ElapsedMilliseconds}ms");
    }
    releaseDetector.Set();

    // 3. AppleMusicDetector.RunUiAutomationBoundedAsync enforces timeout and single-flight gate
    using var releaseGate = new ManualResetEventSlim(false);
    var firstTask = AppleMusicDetector.RunUiAutomationBoundedAsync<string>(() =>
    {
        releaseGate.Wait(TimeSpan.FromSeconds(3));
        return "done";
    }, TimeSpan.FromMilliseconds(120));

    await Task.Delay(30);
    int secondInvoked = 0;
    var secondResult = await AppleMusicDetector.RunUiAutomationBoundedAsync<string>(() =>
    {
        Interlocked.Increment(ref secondInvoked);
        return "overlap";
    }, TimeSpan.FromMilliseconds(120));
    var firstResult = await firstTask;

    CheckEqual("RunUiAutomationBoundedAsync times out returning null", firstResult, null);
    Check("RunUiAutomationBoundedAsync single-flight skips overlap", secondResult is null && secondInvoked == 0, $"invoked={secondInvoked}");

    releaseGate.Set();
    string? recovered = null;
    for (int i = 0; i < 20; i++)
    {
        recovered = await AppleMusicDetector.RunUiAutomationBoundedAsync(() => "ok", TimeSpan.FromMilliseconds(500));
        if (recovered == "ok")
            break;
        await Task.Delay(50);
    }
    CheckEqual("RunUiAutomationBoundedAsync recovers after hung probe exits", recovered, "ok");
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
