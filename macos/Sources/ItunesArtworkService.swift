import Foundation

struct ItunesMetadata {
    let artworkUrl: String?
    let duration: Double?
}

final class ItunesArtworkService {
    private static let maxCacheEntries = 500
    private static let localCountry = detectCountryCode()

    private static let heavyPenaltyTerms = [
        "karaoke", "tribute", "lullaby", "ringtone", "8 bit", "8bit",
        "originally performed by", "made famous by", "cover"
    ]

    private static let variantPenaltyTerms = [
        "sped up", "slowed", "reverb", "nightcore", "instrumental",
        "remix", "acoustic", "live", "lofi", "lo fi",
        "akustik", "canli", "enstrumantal", "yavaslatilmis", "hizlandirilmis",
        "unplugged", "demo", "club mix", "radio edit", "extended",
        "orchestral", "piano version", "8d"
    ]

    private static let compilationTerms = [
        "greatest hits", "best of", "now thats what i call", "top hits",
        "compilation", "various artists", "anthology",
        "the highlights", "essential", "hits of", "summer hits",
        "workout", "chill", "classics", "collection", "ultimate",
        "platinum", "gold", "super hits", "en iyiler", "secmeler"
    ]

    private let lock = NSLock()
    private var cache: [String: ItunesMetadata] = [:]
    private let session: URLSession

    init() {
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest = 6
        config.timeoutIntervalForResource = 6
        config.httpAdditionalHeaders = ["User-Agent": "AppleMusicDC/1.0"]
        session = URLSession(configuration: config)
    }

    func lookup(title: String, artist: String, album: String, expectedDuration: Double? = nil) async -> ItunesMetadata {
        let trimmedTitle = title.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmedTitle.isEmpty else {
            return ItunesMetadata(artworkUrl: nil, duration: nil)
        }

        let trimmedArtist = artist.trimmingCharacters(in: .whitespacesAndNewlines)
        let trimmedAlbum = album.trimmingCharacters(in: .whitespacesAndNewlines)
        let key = "\(trimmedTitle.lowercased())|\(trimmedArtist.lowercased())|\(trimmedAlbum.lowercased())"

        lock.lock()
        if let cached = cache[key] {
            lock.unlock()
            return cached
        }
        lock.unlock()

        let cleanTitle = Self.fallbackIfEmpty(Self.cleanSearchText(trimmedTitle), fallback: trimmedTitle)
        let primaryArtist = Self.extractPrimaryArtist(trimmedArtist)
        let cleanArtist = Self.fallbackIfEmpty(Self.cleanSearchText(primaryArtist), fallback: primaryArtist)
        let cleanAlbum = Self.cleanSearchText(trimmedAlbum)

        let normTitle = Self.normalizeText(trimmedTitle)
        let searchTitle = Self.hasVariantTerm(normTitle) ? trimmedTitle : cleanTitle
        let normCleanAlbum = Self.normalizeText(cleanAlbum)
        let includeAlbum = !normCleanAlbum.isEmpty && normCleanAlbum != normTitle

        var bestMeta: ItunesMetadata?
        var bestScore = Int.min
        var bestAlbumMatched = false
        var allSucceeded = true

        func isStrongEnough() -> Bool {
            (!includeAlbum || bestAlbumMatched) && bestScore >= (includeAlbum ? 130 : 105)
        }

        let firstQuery = includeAlbum
            ? Self.buildQueryTerm(title: searchTitle, artist: cleanArtist, album: cleanAlbum)
            : Self.buildQueryTerm(title: searchTitle, artist: cleanArtist, album: nil)

        let (m1, s1, a1, ok1) = await queryItunes(
            term: firstQuery,
            country: Self.localCountry,
            targetTitle: trimmedTitle,
            targetArtist: trimmedArtist,
            targetAlbum: trimmedAlbum,
            expectedDuration: expectedDuration
        )
        allSucceeded = allSucceeded && ok1
        if let m1, s1 > bestScore {
            bestMeta = m1
            bestScore = s1
            bestAlbumMatched = a1
        }

        if includeAlbum && !isStrongEnough() {
            let baseQuery = Self.buildQueryTerm(title: searchTitle, artist: cleanArtist, album: nil)
            let (m2, s2, a2, ok2) = await queryItunes(
                term: baseQuery,
                country: Self.localCountry,
                targetTitle: trimmedTitle,
                targetArtist: trimmedArtist,
                targetAlbum: trimmedAlbum,
                expectedDuration: expectedDuration
            )
            allSucceeded = allSucceeded && ok2
            if let m2, s2 > bestScore {
                bestMeta = m2
                bestScore = s2
                bestAlbumMatched = a2
            }
        }

        if Self.localCountry != "US" && !isStrongEnough() && (!includeAlbum || !bestAlbumMatched || bestScore < 95) {
            let usQuery = Self.buildQueryTerm(title: searchTitle, artist: cleanArtist, album: nil)
            let (m3, s3, a3, ok3) = await queryItunes(
                term: usQuery,
                country: "US",
                targetTitle: trimmedTitle,
                targetArtist: trimmedArtist,
                targetAlbum: trimmedAlbum,
                expectedDuration: expectedDuration
            )
            allSucceeded = allSucceeded && ok3
            if let m3, s3 > bestScore {
                bestMeta = m3
                bestScore = s3
                bestAlbumMatched = a3
            }
        }

        let minScore = trimmedArtist.isEmpty ? 60 : 75
        let resolvedSong = (bestMeta != nil && bestScore >= minScore) ? bestMeta : nil
        var finalResult = resolvedSong ?? ItunesMetadata(artworkUrl: nil, duration: nil)
        var shouldCache = allSucceeded || bestScore >= minScore

        if includeAlbum && !bestAlbumMatched {
            let albumQuery = Self.buildQueryTerm(title: cleanAlbum, artist: cleanArtist, album: nil)
            var bestAlbumArt: String?
            var bestAlbumScore = Int.min

            let (albArt1, albScore1, albOk1) = await queryItunesAlbum(
                term: albumQuery,
                country: Self.localCountry,
                targetAlbum: trimmedAlbum,
                targetArtist: trimmedArtist
            )
            allSucceeded = allSucceeded && albOk1
            if let albArt1, albScore1 > bestAlbumScore {
                bestAlbumArt = albArt1
                bestAlbumScore = albScore1
            }

            if Self.localCountry != "US" && bestAlbumScore < 105 {
                let (albArt2, albScore2, albOk2) = await queryItunesAlbum(
                    term: albumQuery,
                    country: "US",
                    targetAlbum: trimmedAlbum,
                    targetArtist: trimmedArtist
                )
                allSucceeded = allSucceeded && albOk2
                if let albArt2, albScore2 > bestAlbumScore {
                    bestAlbumArt = albArt2
                    bestAlbumScore = albScore2
                }
            }

            let minAlbumScore = trimmedArtist.isEmpty ? 60 : 95
            if let bestAlbumArt, bestAlbumScore >= minAlbumScore {
                finalResult = ItunesMetadata(artworkUrl: bestAlbumArt, duration: resolvedSong?.duration)
                shouldCache = true
            } else {
                shouldCache = allSucceeded || bestScore >= minScore
            }
        }

        if shouldCache {
            lock.lock()
            if cache.count >= Self.maxCacheEntries {
                cache.removeAll()
            }
            cache[key] = finalResult
            lock.unlock()
        }

        return finalResult
    }

    private func queryItunes(
        term: String,
        country: String,
        targetTitle: String,
        targetArtist: String,
        targetAlbum: String,
        expectedDuration: Double?
    ) async -> (ItunesMetadata?, Int, Bool, Bool) {
        guard !term.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
            return (nil, Int.min, false, true)
        }

        var components = URLComponents(string: "https://itunes.apple.com/search")
        components?.queryItems = [
            URLQueryItem(name: "term", value: term),
            URLQueryItem(name: "country", value: country),
            URLQueryItem(name: "media", value: "music"),
            URLQueryItem(name: "entity", value: "song"),
            URLQueryItem(name: "limit", value: "25")
        ]
        guard let url = components?.url else {
            return (nil, Int.min, false, true)
        }

        do {
            let (data, response) = try await session.data(from: url)
            guard let http = response as? HTTPURLResponse, (200...299).contains(http.statusCode) else {
                return (nil, Int.min, false, false)
            }

            guard let root = try JSONSerialization.jsonObject(with: data) as? [String: Any],
                  let results = root["results"] as? [[String: Any]],
                  !results.isEmpty else {
                return (nil, Int.min, false, true)
            }

            var best: [String: Any]?
            var bestScore = Int.min
            var bestAlbumMatched = false

            for item in results {
                let (score, albumMatched) = Self.scoreCandidateDetailed(
                    item: item,
                    targetTitle: targetTitle,
                    targetArtist: targetArtist,
                    targetAlbum: targetAlbum,
                    expectedDuration: expectedDuration
                )
                if score > bestScore {
                    bestScore = score
                    bestAlbumMatched = albumMatched
                    best = item
                }
            }

            guard let chosen = best, bestScore != Int.min else {
                return (nil, Int.min, false, true)
            }

            var artwork: String?
            if let rawArt = chosen["artworkUrl100"] as? String, !rawArt.isEmpty {
                artwork = rawArt.replacingOccurrences(of: "100x100bb", with: "512x512bb", options: .caseInsensitive)
            }

            var duration: Double?
            if let ms = chosen["trackTimeMillis"] as? Double, ms > 0 {
                duration = ms / 1000.0
            } else if let msInt = chosen["trackTimeMillis"] as? Int, msInt > 0 {
                duration = Double(msInt) / 1000.0
            }

            return (ItunesMetadata(artworkUrl: artwork, duration: duration), bestScore, bestAlbumMatched, true)
        } catch {
            return (nil, Int.min, false, false)
        }
    }

    private func queryItunesAlbum(
        term: String,
        country: String,
        targetAlbum: String,
        targetArtist: String
    ) async -> (String?, Int, Bool) {
        guard !term.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
            return (nil, Int.min, true)
        }

        var components = URLComponents(string: "https://itunes.apple.com/search")
        components?.queryItems = [
            URLQueryItem(name: "term", value: term),
            URLQueryItem(name: "country", value: country),
            URLQueryItem(name: "media", value: "music"),
            URLQueryItem(name: "entity", value: "album"),
            URLQueryItem(name: "limit", value: "10")
        ]
        guard let url = components?.url else {
            return (nil, Int.min, true)
        }

        do {
            let (data, response) = try await session.data(from: url)
            guard let http = response as? HTTPURLResponse, (200...299).contains(http.statusCode) else {
                return (nil, Int.min, false)
            }

            guard let root = try JSONSerialization.jsonObject(with: data) as? [String: Any],
                  let results = root["results"] as? [[String: Any]],
                  !results.isEmpty else {
                return (nil, Int.min, true)
            }

            var best: [String: Any]?
            var bestScore = Int.min

            for item in results {
                let score = Self.scoreAlbumCandidate(
                    item: item,
                    targetAlbum: targetAlbum,
                    targetArtist: targetArtist
                )
                if score > bestScore {
                    bestScore = score
                    best = item
                }
            }

            guard let chosen = best, bestScore != Int.min else {
                return (nil, Int.min, true)
            }

            var artwork: String?
            if let rawArt = chosen["artworkUrl100"] as? String, !rawArt.isEmpty {
                artwork = rawArt.replacingOccurrences(of: "100x100bb", with: "512x512bb", options: .caseInsensitive)
            }

            return (artwork, bestScore, true)
        } catch {
            return (nil, Int.min, false)
        }
    }

    private static func scoreCandidateDetailed(
        item: [String: Any],
        targetTitle: String,
        targetArtist: String,
        targetAlbum: String,
        expectedDuration: Double?
    ) -> (Int, Bool) {
        guard let rawArt = item["artworkUrl100"] as? String,
              !rawArt.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
            return (Int.min, false)
        }

        if let kind = item["kind"] as? String,
           !kind.isEmpty,
           kind.caseInsensitiveCompare("song") != .orderedSame {
            return (Int.min, false)
        }

        let itemTitle = (item["trackName"] as? String) ?? ""
        let itemArtist = (item["artistName"] as? String) ?? ""
        let itemAlbum = (item["collectionName"] as? String) ?? ""

        let normTargetTitle = normalizeText(targetTitle)
        let normCleanTargetTitle = normalizeText(fallbackIfEmpty(cleanSearchText(targetTitle), fallback: targetTitle))
        let normItemTitle = normalizeText(itemTitle)
        let normCleanItemTitle = normalizeText(fallbackIfEmpty(cleanSearchText(itemTitle), fallback: itemTitle))

        guard !normItemTitle.isEmpty, !normTargetTitle.isEmpty else {
            return (Int.min, false)
        }

        var score = 0

        if normItemTitle == normTargetTitle {
            score += 65
        } else if normCleanItemTitle == normCleanTargetTitle {
            score += 50
        } else if tokenWordOverlap(normCleanItemTitle, normCleanTargetTitle) >= 0.7
                    || isStrongContainmentMatch(normCleanItemTitle, normCleanTargetTitle) {
            score += 30
        } else {
            return (Int.min, false)
        }

        let artistScore = scoreArtistMatch(targetArtist: targetArtist, itemArtist: itemArtist)
        if artistScore == Int.min {
            return (Int.min, false)
        }
        score += artistScore

        let normTargetAlbum = normalizeText(targetAlbum)
        let normItemAlbum = normalizeText(itemAlbum)
        var albumMatched = false

        if !normTargetAlbum.isEmpty && !normItemAlbum.isEmpty {
            let normCleanTargetAlbum = normalizeText(fallbackIfEmpty(cleanSearchText(targetAlbum), fallback: targetAlbum))
            let normCleanItemAlbum = normalizeText(fallbackIfEmpty(cleanSearchText(itemAlbum), fallback: itemAlbum))

            if normItemAlbum == normTargetAlbum {
                score += 55
                albumMatched = true
            } else if normCleanItemAlbum == normCleanTargetAlbum {
                score += 42
                albumMatched = true
            } else if tokenWordOverlap(normCleanItemAlbum, normCleanTargetAlbum) >= 0.6 {
                score += 22
                albumMatched = true
            } else if normCleanTargetAlbum != normCleanTargetTitle {
                score -= 15
            }
        }

        if !normItemAlbum.isEmpty {
            for comp in compilationTerms {
                if containsWordBounded(normItemAlbum, comp) && !containsWordBounded(normTargetAlbum, comp) {
                    score -= 25
                    break
                }
            }
        }

        let targetCombined = normalizeText("\(targetTitle) \(targetArtist) \(targetAlbum)")
        let itemCombined = normalizeText("\(itemTitle) \(itemArtist) \(itemAlbum)")

        for heavy in heavyPenaltyTerms {
            if containsWordBounded(itemCombined, heavy) && !containsWordBounded(targetCombined, heavy) {
                score -= 80
                break
            }
        }

        for variant in variantPenaltyTerms {
            if containsWordBounded(itemCombined, variant) && !containsWordBounded(targetCombined, variant) {
                score -= 45
                break
            }
        }

        for variant in variantPenaltyTerms {
            if containsWordBounded(targetCombined, variant) && !containsWordBounded(itemCombined, variant) {
                score -= 25
                break
            }
        }

        if let expected = expectedDuration, expected > 0 {
            let msValue: Double?
            if let ms = item["trackTimeMillis"] as? Double, ms > 0 {
                msValue = ms
            } else if let msInt = item["trackTimeMillis"] as? Int, msInt > 0 {
                msValue = Double(msInt)
            } else {
                msValue = nil
            }

            if let msValue {
                let diffSec = abs(expected - (msValue / 1000.0))
                if diffSec <= 3.0 {
                    score += 20
                } else if diffSec <= 8.0 {
                    score += 10
                } else if diffSec > 30.0 {
                    score -= 20
                }
            }
        }

        return (score, albumMatched)
    }

    private static func scoreAlbumCandidate(
        item: [String: Any],
        targetAlbum: String,
        targetArtist: String
    ) -> Int {
        guard let rawArt = item["artworkUrl100"] as? String,
              !rawArt.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
            return Int.min
        }

        let itemAlbum = (item["collectionName"] as? String) ?? ""
        let itemArtist = (item["artistName"] as? String) ?? ""

        let normTargetAlbum = normalizeText(targetAlbum)
        let normCleanTargetAlbum = normalizeText(fallbackIfEmpty(cleanSearchText(targetAlbum), fallback: targetAlbum))
        let normItemAlbum = normalizeText(itemAlbum)
        let normCleanItemAlbum = normalizeText(fallbackIfEmpty(cleanSearchText(itemAlbum), fallback: itemAlbum))

        guard !normItemAlbum.isEmpty, !normTargetAlbum.isEmpty else {
            return Int.min
        }

        var score = 0
        if normItemAlbum == normTargetAlbum {
            score += 65
        } else if normCleanItemAlbum == normCleanTargetAlbum {
            score += 50
        } else if tokenWordOverlap(normCleanItemAlbum, normCleanTargetAlbum) >= 0.7
                    || isStrongContainmentMatch(normCleanItemAlbum, normCleanTargetAlbum) {
            score += 30
        } else {
            return Int.min
        }

        let artistScore = scoreArtistMatch(targetArtist: targetArtist, itemArtist: itemArtist)
        if artistScore == Int.min {
            return Int.min
        }
        score += artistScore

        for comp in compilationTerms {
            if containsWordBounded(normItemAlbum, comp) && !containsWordBounded(normTargetAlbum, comp) {
                score -= 25
                break
            }
        }

        for heavy in heavyPenaltyTerms {
            if containsWordBounded(normItemAlbum, heavy) && !containsWordBounded(normTargetAlbum, heavy) {
                score -= 80
                break
            }
        }

        return score
    }

    private static func scoreArtistMatch(targetArtist: String, itemArtist: String) -> Int {
        guard !targetArtist.isEmpty else { return 0 }

        let normTargetArtist = normalizeText(targetArtist)
        let normItemArtist = normalizeText(itemArtist)
        let normPrimaryTarget = normalizeText(extractPrimaryArtist(targetArtist))
        let normPrimaryItem = normalizeText(extractPrimaryArtist(itemArtist))
        let targetTokens = extractArtistTokens(targetArtist)
        let itemArtistTokens = Set(extractArtistTokens(itemArtist))

        if normItemArtist == normTargetArtist {
            return 55
        }
        if !normPrimaryTarget.isEmpty && normPrimaryItem == normPrimaryTarget {
            return 45
        }
        guard !targetTokens.isEmpty else {
            return Int.min
        }

        var matched = 0
        for token in targetTokens {
            if itemArtistTokens.contains(token) || containsWordBounded(normItemArtist, token) {
                matched += 1
            }
        }

        if matched == 0 {
            return Int.min
        }

        let primaryMatched = !normPrimaryTarget.isEmpty
            && (itemArtistTokens.contains(normPrimaryTarget) || containsWordBounded(normItemArtist, normPrimaryTarget))

        if matched == targetTokens.count {
            return 42
        }
        return primaryMatched ? 28 : 18
    }

    private static func hasVariantTerm(_ normalizedText: String) -> Bool {
        guard !normalizedText.isEmpty else { return false }
        for term in variantPenaltyTerms where containsWordBounded(normalizedText, term) {
            return true
        }
        return false
    }

    private static func detectCountryCode() -> String {
        if let code = Locale.current.region?.identifier.uppercased(),
           code.count == 2,
           code.allSatisfy({ $0.isASCII && $0.isLetter }) {
            return code
        }
        return "US"
    }

    private static func buildQueryTerm(title: String, artist: String, album: String?) -> String {
        var parts: [String] = []
        let t = title.trimmingCharacters(in: .whitespacesAndNewlines)
        let a = artist.trimmingCharacters(in: .whitespacesAndNewlines)
        if !t.isEmpty { parts.append(t) }
        if !a.isEmpty { parts.append(a) }
        if let album {
            let al = album.trimmingCharacters(in: .whitespacesAndNewlines)
            if !al.isEmpty { parts.append(al) }
        }
        return parts.joined(separator: " ")
    }

    private static func fallbackIfEmpty(_ candidate: String, fallback: String) -> String {
        candidate.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ? fallback : candidate
    }

    private static func cleanSearchText(_ input: String) -> String {
        guard !input.isEmpty else { return "" }
        var text = input.replacingOccurrences(of: "\\s*[\\(\\[].*?[\\)\\]]", with: "", options: .regularExpression)
        text = text.replacingOccurrences(
            of: "\\s*[-–—]\\s*(Single|EP|Remaster(ed)?|Deluxe.*|Explicit.*|Expanded.*|Anniversary.*|Bonus.*)$",
            with: "",
            options: [.regularExpression, .caseInsensitive]
        )
        text = text.replacingOccurrences(
            of: "\\s+(feat\\.?|ft\\.?|featuring)\\b.*$",
            with: "",
            options: [.regularExpression, .caseInsensitive]
        )
        return text.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    private static func normalizeText(_ input: String) -> String {
        guard !input.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return "" }
        let folded = input
            .replacingOccurrences(of: "\u{0130}", with: "i")
            .replacingOccurrences(of: "\u{0131}", with: "i")
            .folding(options: [.diacriticInsensitive, .caseInsensitive], locale: Locale(identifier: "en_US_POSIX"))

        var result = ""
        result.reserveCapacity(folded.count)
        var lastWasSpace = true

        for ch in folded {
            if ch.isLetter || ch.isNumber {
                result.append(ch)
                lastWasSpace = false
            } else if !lastWasSpace {
                result.append(" ")
                lastWasSpace = true
            }
        }

        return result.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    private static func extractPrimaryArtist(_ artist: String) -> String {
        let trimmed = artist.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return "" }
        let marked = trimmed.replacingOccurrences(
            of: "\\s*(?:,|&|\\+|•|×|/|\\bfeat\\.?\\b|\\bft\\.?\\b|\\bfeaturing\\b)\\s*",
            with: "\u{1F}",
            options: [.regularExpression, .caseInsensitive]
        )
        return marked.components(separatedBy: "\u{1F}").first?.trimmingCharacters(in: .whitespacesAndNewlines) ?? trimmed
    }

    private static func extractArtistTokens(_ artist: String) -> [String] {
        let trimmed = artist.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return [] }
        let marked = trimmed.replacingOccurrences(
            of: "\\s*(?:,|&|\\+|•|×|/|\\bfeat\\.?\\b|\\bft\\.?\\b|\\bfeaturing\\b)\\s*",
            with: "\u{1F}",
            options: [.regularExpression, .caseInsensitive]
        )
        var seen = Set<String>()
        var result: [String] = []
        for part in marked.components(separatedBy: "\u{1F}") {
            let norm = normalizeText(part)
            if !norm.isEmpty && seen.insert(norm).inserted {
                result.append(norm)
            }
        }
        return result
    }

    private static func tokenWordOverlap(_ a: String, _ b: String) -> Double {
        let wordsA = a.split(separator: " ")
        let wordsB = b.split(separator: " ")
        guard !wordsA.isEmpty, !wordsB.isEmpty else { return 0 }
        let setA = Set(wordsA)
        let setB = Set(wordsB)
        let common = setA.intersection(setB).count
        return Double(common) / Double(max(setA.count, setB.count))
    }

    private static func isStrongContainmentMatch(_ a: String, _ b: String) -> Bool {
        guard !a.isEmpty, !b.isEmpty else { return false }
        let shorter = a.count <= b.count ? a : b
        let longer = a.count <= b.count ? b : a
        let shorterWords = shorter.split(separator: " ").count
        let longerWords = longer.split(separator: " ").count
        if shorterWords < 2 || longerWords == 0 || Double(shorterWords) / Double(longerWords) < 0.6 {
            return false
        }
        return containsWordBounded(longer, shorter)
    }

    private static func containsWordBounded(_ haystack: String, _ needle: String) -> Bool {
        guard !haystack.isEmpty, !needle.isEmpty else { return false }
        return " \(haystack) ".contains(" \(needle) ")
    }
}
