using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AppleMusicDC.Services;

public sealed record ItunesTrackMetadata(string? ArtworkUrl, TimeSpan? Duration);

public sealed class ItunesArtworkService : IDisposable
{
    private const int MaxCacheEntries = 500;
    private static readonly string LocalCountry = DetectCountryCode();

    private static readonly string[] HeavyPenaltyTerms =
    [
        "karaoke", "tribute", "lullaby", "ringtone", "8 bit", "8bit",
        "originally performed by", "made famous by", "cover"
    ];

    private static readonly string[] VariantPenaltyTerms =
    [
        "sped up", "slowed", "reverb", "nightcore", "instrumental",
        "remix", "acoustic", "live", "lofi", "lo fi",
        "akustik", "canli", "enstrumantal", "yavaslatilmis", "hizlandirilmis",
        "unplugged", "demo", "club mix", "radio edit", "extended",
        "orchestral", "piano version", "8d"
    ];

    private static readonly string[] CompilationTerms =
    [
        "greatest hits", "best of", "now thats what i call", "top hits",
        "compilation", "various artists", "anthology",
        "the highlights", "essential", "hits of", "summer hits",
        "workout", "chill", "classics", "collection", "ultimate",
        "platinum", "gold", "super hits", "en iyiler", "secmeler"
    ];

    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, ItunesTrackMetadata> _cache = new(StringComparer.OrdinalIgnoreCase);

    public ItunesArtworkService()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("AppleMusicDC/1.0");
    }

    public async Task<ItunesTrackMetadata> LookupAsync(
        string title,
        string artist,
        string album,
        TimeSpan? expectedDuration = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(title))
            return new ItunesTrackMetadata(null, null);

        var key = $"{title.Trim()}|{artist.Trim()}|{album.Trim()}";
        if (_cache.TryGetValue(key, out var cached))
            return cached;

        var cleanTitle = FallbackIfEmpty(CleanSearchText(title), title.Trim());
        var primaryArtist = ExtractPrimaryArtist(artist);
        var cleanArtist = FallbackIfEmpty(CleanSearchText(primaryArtist), primaryArtist);
        var cleanAlbum = CleanSearchText(album);

        var normTitle = NormalizeText(title);
        var searchTitle = HasVariantTerm(normTitle) ? title.Trim() : cleanTitle;
        var normCleanAlbum = NormalizeText(cleanAlbum);
        bool includeAlbum = !string.IsNullOrWhiteSpace(normCleanAlbum)
            && !string.Equals(normCleanAlbum, normTitle, StringComparison.Ordinal);

        ItunesTrackMetadata? bestMeta = null;
        int bestScore = int.MinValue;
        bool bestAlbumMatched = false;
        bool allSucceeded = true;

        bool IsStrongEnough() => (!includeAlbum || bestAlbumMatched) && bestScore >= (includeAlbum ? 130 : 105);

        var firstQuery = includeAlbum
            ? BuildQueryTerm(searchTitle, cleanArtist, cleanAlbum)
            : BuildQueryTerm(searchTitle, cleanArtist, null);

        var (m1, s1, a1, ok1) = await QueryItunesAsync(firstQuery, LocalCountry, title, artist, album, expectedDuration, ct);
        allSucceeded &= ok1;
        if (m1 is not null && s1 > bestScore)
        {
            bestMeta = m1;
            bestScore = s1;
            bestAlbumMatched = a1;
        }

        if (includeAlbum && !IsStrongEnough())
        {
            var baseQuery = BuildQueryTerm(searchTitle, cleanArtist, null);
            var (m2, s2, a2, ok2) = await QueryItunesAsync(baseQuery, LocalCountry, title, artist, album, expectedDuration, ct);
            allSucceeded &= ok2;
            if (m2 is not null && s2 > bestScore)
            {
                bestMeta = m2;
                bestScore = s2;
                bestAlbumMatched = a2;
            }
        }

        if (!string.Equals(LocalCountry, "US", StringComparison.OrdinalIgnoreCase)
            && !IsStrongEnough()
            && (!includeAlbum || !bestAlbumMatched || bestScore < 95))
        {
            var usQuery = BuildQueryTerm(searchTitle, cleanArtist, null);
            var (m3, s3, a3, ok3) = await QueryItunesAsync(usQuery, "US", title, artist, album, expectedDuration, ct);
            allSucceeded &= ok3;
            if (m3 is not null && s3 > bestScore)
            {
                bestMeta = m3;
                bestScore = s3;
                bestAlbumMatched = a3;
            }
        }

        int minScore = string.IsNullOrWhiteSpace(artist) ? 60 : 75;
        var resolvedSong = bestMeta is not null && bestScore >= minScore ? bestMeta : null;
        var finalResult = resolvedSong ?? new ItunesTrackMetadata(null, null);
        bool shouldCache = allSucceeded || bestScore >= minScore;

        if (includeAlbum && !bestAlbumMatched)
        {
            var albumQuery = BuildQueryTerm(cleanAlbum, cleanArtist, null);
            string? bestAlbumArt = null;
            int bestAlbumScore = int.MinValue;

            var (albArt1, albScore1, albOk1) = await QueryItunesAlbumAsync(albumQuery, LocalCountry, album, artist, ct);
            allSucceeded &= albOk1;
            if (albArt1 is not null && albScore1 > bestAlbumScore)
            {
                bestAlbumArt = albArt1;
                bestAlbumScore = albScore1;
            }

            if (!string.Equals(LocalCountry, "US", StringComparison.OrdinalIgnoreCase) && bestAlbumScore < 105)
            {
                var (albArt2, albScore2, albOk2) = await QueryItunesAlbumAsync(albumQuery, "US", album, artist, ct);
                allSucceeded &= albOk2;
                if (albArt2 is not null && albScore2 > bestAlbumScore)
                {
                    bestAlbumArt = albArt2;
                    bestAlbumScore = albScore2;
                }
            }

            int minAlbumScore = string.IsNullOrWhiteSpace(artist) ? 60 : 95;
            if (bestAlbumArt is not null && bestAlbumScore >= minAlbumScore)
            {
                finalResult = new ItunesTrackMetadata(bestAlbumArt, resolvedSong?.Duration);
                shouldCache = true;
            }
            else
            {
                shouldCache = allSucceeded || bestScore >= minScore;
            }
        }

        if (shouldCache)
        {
            if (_cache.Count >= MaxCacheEntries)
                _cache.Clear();
            _cache[key] = finalResult;
        }

        return finalResult;
    }

    private async Task<(ItunesTrackMetadata? Metadata, int Score, bool AlbumMatched, bool Succeeded)> QueryItunesAsync(
        string term,
        string country,
        string targetTitle,
        string targetArtist,
        string targetAlbum,
        TimeSpan? expectedDuration,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(term))
            return (null, int.MinValue, false, true);

        try
        {
            var url = $"https://itunes.apple.com/search?term={Uri.EscapeDataString(term)}&country={country}&media=music&entity=song&limit=25";

            using var response = await _http.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode)
                return (null, int.MinValue, false, false);

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

            if (!doc.RootElement.TryGetProperty("results", out var results) || results.GetArrayLength() == 0)
                return (null, int.MinValue, false, true);

            JsonElement? best = null;
            int bestScore = int.MinValue;
            bool bestAlbumMatched = false;

            foreach (var item in results.EnumerateArray())
            {
                var (score, albumMatched) = ScoreCandidateDetailed(item, targetTitle, targetArtist, targetAlbum, expectedDuration);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestAlbumMatched = albumMatched;
                    best = item;
                }
            }

            if (best is null || bestScore == int.MinValue)
                return (null, int.MinValue, false, true);

            var rawArt = GetString(best.Value, "artworkUrl100");
            var artwork = string.IsNullOrWhiteSpace(rawArt)
                ? null
                : rawArt.Replace("100x100bb", "512x512bb", StringComparison.OrdinalIgnoreCase);

            TimeSpan? duration = null;
            if (best.Value.TryGetProperty("trackTimeMillis", out var msProp) && msProp.TryGetInt64(out var ms) && ms > 0)
                duration = TimeSpan.FromMilliseconds(ms);

            return (new ItunesTrackMetadata(artwork, duration), bestScore, bestAlbumMatched, true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (null, int.MinValue, false, false);
        }
    }

    private async Task<(string? ArtworkUrl, int Score, bool Succeeded)> QueryItunesAlbumAsync(
        string term,
        string country,
        string targetAlbum,
        string targetArtist,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(term))
            return (null, int.MinValue, true);

        try
        {
            var url = $"https://itunes.apple.com/search?term={Uri.EscapeDataString(term)}&country={country}&media=music&entity=album&limit=10";

            using var response = await _http.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode)
                return (null, int.MinValue, false);

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

            if (!doc.RootElement.TryGetProperty("results", out var results) || results.GetArrayLength() == 0)
                return (null, int.MinValue, true);

            JsonElement? best = null;
            int bestScore = int.MinValue;

            foreach (var item in results.EnumerateArray())
            {
                int score = ScoreAlbumCandidate(item, targetAlbum, targetArtist);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = item;
                }
            }

            if (best is null || bestScore == int.MinValue)
                return (null, int.MinValue, true);

            var rawArt = GetString(best.Value, "artworkUrl100");
            var artwork = string.IsNullOrWhiteSpace(rawArt)
                ? null
                : rawArt.Replace("100x100bb", "512x512bb", StringComparison.OrdinalIgnoreCase);

            return (artwork, bestScore, true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (null, int.MinValue, false);
        }
    }

    internal static int ScoreCandidate(
        JsonElement item,
        string targetTitle,
        string targetArtist,
        string targetAlbum,
        TimeSpan? expectedDuration) =>
        ScoreCandidateDetailed(item, targetTitle, targetArtist, targetAlbum, expectedDuration).Score;

    internal static (int Score, bool AlbumMatched) ScoreCandidateDetailed(
        JsonElement item,
        string targetTitle,
        string targetArtist,
        string targetAlbum,
        TimeSpan? expectedDuration)
    {
        if (string.IsNullOrWhiteSpace(GetString(item, "artworkUrl100")))
            return (int.MinValue, false);

        var kind = GetString(item, "kind");
        if (!string.IsNullOrWhiteSpace(kind) && !string.Equals(kind, "song", StringComparison.OrdinalIgnoreCase))
            return (int.MinValue, false);

        var itemTitle = GetString(item, "trackName");
        var itemArtist = GetString(item, "artistName");
        var itemAlbum = GetString(item, "collectionName");

        var normTargetTitle = NormalizeText(targetTitle);
        var normCleanTargetTitle = NormalizeText(FallbackIfEmpty(CleanSearchText(targetTitle), targetTitle));
        var normItemTitle = NormalizeText(itemTitle);
        var normCleanItemTitle = NormalizeText(FallbackIfEmpty(CleanSearchText(itemTitle), itemTitle));

        if (string.IsNullOrEmpty(normItemTitle) || string.IsNullOrEmpty(normTargetTitle))
            return (int.MinValue, false);

        int score = 0;

        if (string.Equals(normItemTitle, normTargetTitle, StringComparison.Ordinal))
        {
            score += 65;
        }
        else if (string.Equals(normCleanItemTitle, normCleanTargetTitle, StringComparison.Ordinal))
        {
            score += 50;
        }
        else if (TokenWordOverlap(normCleanItemTitle, normCleanTargetTitle) >= 0.7
              || IsStrongContainmentMatch(normCleanItemTitle, normCleanTargetTitle))
        {
            score += 30;
        }
        else
        {
            return (int.MinValue, false);
        }

        int artistScore = ScoreArtistMatch(targetArtist, itemArtist);
        if (artistScore == int.MinValue)
            return (int.MinValue, false);
        score += artistScore;

        var normTargetAlbum = NormalizeText(targetAlbum);
        var normItemAlbum = NormalizeText(itemAlbum);
        bool albumMatched = false;

        if (!string.IsNullOrEmpty(normTargetAlbum) && !string.IsNullOrEmpty(normItemAlbum))
        {
            var normCleanTargetAlbum = NormalizeText(FallbackIfEmpty(CleanSearchText(targetAlbum), targetAlbum));
            var normCleanItemAlbum = NormalizeText(FallbackIfEmpty(CleanSearchText(itemAlbum), itemAlbum));

            if (string.Equals(normItemAlbum, normTargetAlbum, StringComparison.Ordinal))
            {
                score += 55;
                albumMatched = true;
            }
            else if (string.Equals(normCleanItemAlbum, normCleanTargetAlbum, StringComparison.Ordinal))
            {
                score += 42;
                albumMatched = true;
            }
            else if (TokenWordOverlap(normCleanItemAlbum, normCleanTargetAlbum) >= 0.6)
            {
                score += 22;
                albumMatched = true;
            }
            else if (!string.Equals(normCleanTargetAlbum, normCleanTargetTitle, StringComparison.Ordinal))
            {
                score -= 15;
            }
        }

        if (!string.IsNullOrEmpty(normItemAlbum))
        {
            foreach (var comp in CompilationTerms)
            {
                if (ContainsWordBounded(normItemAlbum, comp) && !ContainsWordBounded(normTargetAlbum, comp))
                {
                    score -= 25;
                    break;
                }
            }
        }

        var targetCombined = NormalizeText($"{targetTitle} {targetArtist} {targetAlbum}");
        var itemCombined = NormalizeText($"{itemTitle} {itemArtist} {itemAlbum}");

        foreach (var heavy in HeavyPenaltyTerms)
        {
            if (ContainsWordBounded(itemCombined, heavy) && !ContainsWordBounded(targetCombined, heavy))
            {
                score -= 80;
                break;
            }
        }

        foreach (var variant in VariantPenaltyTerms)
        {
            if (ContainsWordBounded(itemCombined, variant) && !ContainsWordBounded(targetCombined, variant))
            {
                score -= 45;
                break;
            }
        }

        foreach (var variant in VariantPenaltyTerms)
        {
            if (ContainsWordBounded(targetCombined, variant) && !ContainsWordBounded(itemCombined, variant))
            {
                score -= 25;
                break;
            }
        }

        if (expectedDuration is { TotalSeconds: > 0 } exp
            && item.TryGetProperty("trackTimeMillis", out var msProp)
            && msProp.TryGetInt64(out var ms)
            && ms > 0)
        {
            double diffSec = Math.Abs(exp.TotalSeconds - (ms / 1000.0));
            if (diffSec <= 3.0)
                score += 20;
            else if (diffSec <= 8.0)
                score += 10;
            else if (diffSec > 30.0)
                score -= 20;
        }

        return (score, albumMatched);
    }

    internal static int ScoreAlbumCandidate(JsonElement item, string targetAlbum, string targetArtist)
    {
        if (string.IsNullOrWhiteSpace(GetString(item, "artworkUrl100")))
            return int.MinValue;

        var itemAlbum = GetString(item, "collectionName");
        var itemArtist = GetString(item, "artistName");

        var normTargetAlbum = NormalizeText(targetAlbum);
        var normCleanTargetAlbum = NormalizeText(FallbackIfEmpty(CleanSearchText(targetAlbum), targetAlbum));
        var normItemAlbum = NormalizeText(itemAlbum);
        var normCleanItemAlbum = NormalizeText(FallbackIfEmpty(CleanSearchText(itemAlbum), itemAlbum));

        if (string.IsNullOrEmpty(normItemAlbum) || string.IsNullOrEmpty(normTargetAlbum))
            return int.MinValue;

        int score = 0;

        if (string.Equals(normItemAlbum, normTargetAlbum, StringComparison.Ordinal))
            score += 65;
        else if (string.Equals(normCleanItemAlbum, normCleanTargetAlbum, StringComparison.Ordinal))
            score += 50;
        else if (TokenWordOverlap(normCleanItemAlbum, normCleanTargetAlbum) >= 0.7
              || IsStrongContainmentMatch(normCleanItemAlbum, normCleanTargetAlbum))
            score += 30;
        else
            return int.MinValue;

        int artistScore = ScoreArtistMatch(targetArtist, itemArtist);
        if (artistScore == int.MinValue)
            return int.MinValue;
        score += artistScore;

        foreach (var comp in CompilationTerms)
        {
            if (ContainsWordBounded(normItemAlbum, comp) && !ContainsWordBounded(normTargetAlbum, comp))
            {
                score -= 25;
                break;
            }
        }

        foreach (var heavy in HeavyPenaltyTerms)
        {
            if (ContainsWordBounded(normItemAlbum, heavy) && !ContainsWordBounded(normTargetAlbum, heavy))
            {
                score -= 80;
                break;
            }
        }

        return score;
    }

    private static int ScoreArtistMatch(string targetArtist, string itemArtist)
    {
        if (string.IsNullOrWhiteSpace(targetArtist))
            return 0;

        var normTargetArtist = NormalizeText(targetArtist);
        var normItemArtist = NormalizeText(itemArtist);
        var normPrimaryTarget = NormalizeText(ExtractPrimaryArtist(targetArtist));
        var normPrimaryItem = NormalizeText(ExtractPrimaryArtist(itemArtist));
        var targetTokens = ExtractArtistTokens(targetArtist);
        var itemArtistTokens = ExtractArtistTokens(itemArtist);

        if (string.Equals(normItemArtist, normTargetArtist, StringComparison.Ordinal))
            return 55;

        if (!string.IsNullOrEmpty(normPrimaryTarget)
            && string.Equals(normPrimaryItem, normPrimaryTarget, StringComparison.Ordinal))
            return 45;

        if (targetTokens.Count == 0)
            return int.MinValue;

        int matched = 0;
        foreach (var token in targetTokens)
        {
            if (itemArtistTokens.Contains(token) || ContainsWordBounded(normItemArtist, token))
                matched++;
        }

        if (matched == 0)
            return int.MinValue;

        bool primaryMatched = !string.IsNullOrEmpty(normPrimaryTarget)
            && (itemArtistTokens.Contains(normPrimaryTarget) || ContainsWordBounded(normItemArtist, normPrimaryTarget));

        if (matched == targetTokens.Count)
            return 42;

        return primaryMatched ? 28 : 18;
    }

    private static bool HasVariantTerm(string normalizedText)
    {
        if (string.IsNullOrEmpty(normalizedText))
            return false;

        foreach (var term in VariantPenaltyTerms)
        {
            if (ContainsWordBounded(normalizedText, term))
                return true;
        }

        return false;
    }

    private static string DetectCountryCode()
    {
        try
        {
            var code = RegionInfo.CurrentRegion.TwoLetterISORegionName;
            if (!string.IsNullOrWhiteSpace(code) && code.Length == 2
                && char.IsAsciiLetter(code[0]) && char.IsAsciiLetter(code[1]))
            {
                return code.ToUpperInvariant();
            }
        }
        catch { }

        return "US";
    }

    private static string BuildQueryTerm(string title, string artist, string? album)
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(title)) parts.Add(title.Trim());
        if (!string.IsNullOrWhiteSpace(artist)) parts.Add(artist.Trim());
        if (!string.IsNullOrWhiteSpace(album)) parts.Add(album.Trim());
        return string.Join(' ', parts);
    }

    private static string FallbackIfEmpty(string candidate, string fallback) =>
        string.IsNullOrWhiteSpace(candidate) ? fallback : candidate;

    internal static string CleanSearchText(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        var cleaned = Regex.Replace(input, @"\s*[\(\[].*?[\)\]]", string.Empty);
        cleaned = Regex.Replace(
            cleaned,
            @"\s*[-–—]\s*(Single|EP|Remaster(ed)?|Deluxe.*|Explicit.*|Expanded.*|Anniversary.*|Bonus.*)$",
            string.Empty,
            RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"\s+(feat\.?|ft\.?|featuring)\b.*$", string.Empty, RegexOptions.IgnoreCase);
        return cleaned.Trim();
    }

    internal static string NormalizeText(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        var folded = input
            .Replace('\u0130', 'i')
            .Replace('\u0131', 'i')
            .ToLowerInvariant()
            .Normalize(NormalizationForm.FormD);

        var sb = new StringBuilder(folded.Length);
        bool lastWasSpace = true;

        foreach (var ch in folded)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue;

            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
                lastWasSpace = false;
            }
            else if (!lastWasSpace)
            {
                sb.Append(' ');
                lastWasSpace = true;
            }
        }

        return sb.ToString().Trim();
    }

    internal static string ExtractPrimaryArtist(string artist)
    {
        if (string.IsNullOrWhiteSpace(artist))
            return string.Empty;

        var parts = Regex.Split(artist, @"\s*(?:,|&|\+|•|×|/|\bfeat\.?\b|\bft\.?\b|\bfeaturing\b)\s*", RegexOptions.IgnoreCase);
        return parts.Length > 0 ? parts[0].Trim() : artist.Trim();
    }

    internal static List<string> ExtractArtistTokens(string artist)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(artist))
            return result;

        var parts = Regex.Split(
            artist,
            @"\s*(?:,|&|\+|•|×|/|\bfeat\.?\b|\bft\.?\b|\bfeaturing\b)\s*",
            RegexOptions.IgnoreCase);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in parts)
        {
            var norm = NormalizeText(part);
            if (!string.IsNullOrEmpty(norm) && seen.Add(norm))
                result.Add(norm);
        }

        return result;
    }

    private static double TokenWordOverlap(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
            return 0.0;

        var wordsA = a.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var wordsB = b.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (wordsA.Length == 0 || wordsB.Length == 0)
            return 0.0;

        var setA = new HashSet<string>(wordsA, StringComparer.Ordinal);
        var setB = new HashSet<string>(wordsB, StringComparer.Ordinal);
        int common = 0;
        foreach (var w in setA)
        {
            if (setB.Contains(w))
                common++;
        }

        return (double)common / Math.Max(setA.Count, setB.Count);
    }

    private static bool IsStrongContainmentMatch(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
            return false;

        var shorter = a.Length <= b.Length ? a : b;
        var longer = a.Length <= b.Length ? b : a;
        var shorterWords = shorter.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        var longerWords = longer.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;

        if (shorterWords < 2 || longerWords == 0 || (double)shorterWords / longerWords < 0.6)
            return false;

        return ContainsWordBounded(longer, shorter);
    }

    private static bool ContainsWordBounded(string haystack, string needle)
    {
        if (string.IsNullOrEmpty(haystack) || string.IsNullOrEmpty(needle))
            return false;

        return $" {haystack} ".Contains($" {needle} ", StringComparison.Ordinal);
    }

    private static string GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    public void Dispose() => _http.Dispose();
}
