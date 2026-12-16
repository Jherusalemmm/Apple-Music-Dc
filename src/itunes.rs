use serde_json::Value;
use std::collections::{HashMap, HashSet};
use std::ffi::c_void;
use std::fmt::Write as _;
use windows::core::{w, PCWSTR};
use windows::Win32::Globalization::{
    GetUserDefaultGeoName, NormalizationD, NormalizeString,
};
use windows::Win32::Networking::WinHttp::{
    WinHttpCloseHandle, WinHttpConnect, WinHttpOpen, WinHttpOpenRequest, WinHttpQueryDataAvailable,
    WinHttpQueryHeaders, WinHttpReadData, WinHttpReceiveResponse, WinHttpSendRequest,
    WinHttpSetTimeouts, WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY, WINHTTP_FLAG_SECURE,
    WINHTTP_QUERY_FLAG_NUMBER, WINHTTP_QUERY_STATUS_CODE,
};

const MAX_CACHE_ENTRIES: usize = 500;

const HEAVY_PENALTY_TERMS: &[&str] = &[
    "karaoke",
    "tribute",
    "lullaby",
    "ringtone",
    "8 bit",
    "8bit",
    "originally performed by",
    "made famous by",
    "cover",
];

const VARIANT_PENALTY_TERMS: &[&str] = &[
    "sped up",
    "slowed",
    "reverb",
    "nightcore",
    "instrumental",
    "remix",
    "acoustic",
    "live",
    "lofi",
    "lo fi",
    "akustik",
    "canli",
    "enstrumantal",
    "yavaslatilmis",
    "hizlandirilmis",
    "unplugged",
    "demo",
    "club mix",
    "radio edit",
    "extended",
    "orchestral",
    "piano version",
    "8d",
];

const COMPILATION_TERMS: &[&str] = &[
    "greatest hits",
    "best of",
    "now thats what i call",
    "top hits",
    "compilation",
    "various artists",
    "anthology",
    "the highlights",
    "essential",
    "hits of",
    "summer hits",
    "workout",
    "chill",
    "classics",
    "collection",
    "ultimate",
    "platinum",
    "gold",
    "super hits",
    "en iyiler",
    "secmeler",
];

#[derive(Clone, Debug, Default)]
pub struct ItunesMetadata {
    pub artwork_url: Option<String>,
    pub duration_secs: Option<f64>,
}

struct InternetHandle(*mut c_void);

impl Drop for InternetHandle {
    fn drop(&mut self) {
        if !self.0.is_null() {
            unsafe {
                let _ = WinHttpCloseHandle(self.0);
            }
        }
    }
}

pub struct ItunesArtworkService {
    cache: HashMap<String, ItunesMetadata>,
    local_country: String,
}

impl ItunesArtworkService {
    pub fn new() -> Self {
        Self {
            cache: HashMap::new(),
            local_country: detect_country_code(),
        }
    }

    pub fn lookup(
        &mut self,
        title: &str,
        artist: &str,
        album: &str,
        expected_duration_secs: Option<f64>,
    ) -> ItunesMetadata {
        let trimmed_title = title.trim();
        if trimmed_title.is_empty() {
            return ItunesMetadata::default();
        }

        let trimmed_artist = artist.trim();
        let trimmed_album = album.trim();
        let key = format!(
            "{}|{}|{}",
            trimmed_title.to_lowercase(),
            trimmed_artist.to_lowercase(),
            trimmed_album.to_lowercase()
        );

        if let Some(cached) = self.cache.get(&key) {
            return cached.clone();
        }

        let clean_title = fallback_if_empty(&clean_search_text(trimmed_title), trimmed_title);
        let primary_artist = extract_primary_artist(trimmed_artist);
        let clean_artist = fallback_if_empty(&clean_search_text(&primary_artist), &primary_artist);
        let clean_album = clean_search_text(trimmed_album);

        let norm_title = normalize_text(trimmed_title);
        let search_title = if has_variant_term(&norm_title) {
            trimmed_title
        } else {
            &clean_title
        };
        let norm_clean_album = normalize_text(&clean_album);
        let include_album = !norm_clean_album.is_empty() && norm_clean_album != norm_title;

        let mut best_meta: Option<ItunesMetadata> = None;
        let mut best_score = i32::MIN;
        let mut best_album_matched = false;
        let mut all_succeeded = true;

        let is_strong_enough = |album_matched: bool, score: i32| {
            (!include_album || album_matched) && score >= if include_album { 130 } else { 105 }
        };

        let first_query = if include_album {
            build_query_term(search_title, &clean_artist, Some(&clean_album))
        } else {
            build_query_term(search_title, &clean_artist, None)
        };

        let (m1, s1, a1, ok1) = query_itunes(
            &first_query,
            &self.local_country,
            trimmed_title,
            trimmed_artist,
            trimmed_album,
            expected_duration_secs,
        );
        all_succeeded &= ok1;
        if let Some(meta) = m1 {
            if s1 > best_score {
                best_score = s1;
                best_album_matched = a1;
                best_meta = Some(meta);
            }
        }

        if include_album && !is_strong_enough(best_album_matched, best_score) {
            let base_query = build_query_term(search_title, &clean_artist, None);
            let (m2, s2, a2, ok2) = query_itunes(
                &base_query,
                &self.local_country,
                trimmed_title,
                trimmed_artist,
                trimmed_album,
                expected_duration_secs,
            );
            all_succeeded &= ok2;
            if let Some(meta) = m2 {
                if s2 > best_score {
                    best_score = s2;
                    best_album_matched = a2;
                    best_meta = Some(meta);
                }
            }
        }

        if self.local_country != "US"
            && !is_strong_enough(best_album_matched, best_score)
            && (!include_album || !best_album_matched || best_score < 95)
        {
            let us_query = build_query_term(search_title, &clean_artist, None);
            let (m3, s3, a3, ok3) = query_itunes(
                &us_query,
                "US",
                trimmed_title,
                trimmed_artist,
                trimmed_album,
                expected_duration_secs,
            );
            all_succeeded &= ok3;
            if let Some(meta) = m3 {
                if s3 > best_score {
                    best_score = s3;
                    best_album_matched = a3;
                    best_meta = Some(meta);
                }
            }
        }

        let min_score = if trimmed_artist.is_empty() { 60 } else { 75 };
        let resolved_song = best_meta.filter(|_| best_score >= min_score);
        let mut final_result = resolved_song.clone().unwrap_or_default();
        let mut should_cache = all_succeeded || best_score >= min_score;

        if include_album && !best_album_matched {
            let album_query = build_query_term(&clean_album, &clean_artist, None);
            let mut best_album_art: Option<String> = None;
            let mut best_album_score = i32::MIN;

            let (alb_art1, alb_score1, alb_ok1) = query_itunes_album(
                &album_query,
                &self.local_country,
                trimmed_album,
                trimmed_artist,
            );
            all_succeeded &= alb_ok1;
            if let Some(art) = alb_art1 {
                if alb_score1 > best_album_score {
                    best_album_score = alb_score1;
                    best_album_art = Some(art);
                }
            }

            if self.local_country != "US" && best_album_score < 105 {
                let (alb_art2, alb_score2, alb_ok2) =
                    query_itunes_album(&album_query, "US", trimmed_album, trimmed_artist);
                all_succeeded &= alb_ok2;
                if let Some(art) = alb_art2 {
                    if alb_score2 > best_album_score {
                        best_album_score = alb_score2;
                        best_album_art = Some(art);
                    }
                }
            }

            let min_album_score = if trimmed_artist.is_empty() { 60 } else { 95 };
            if let Some(art) = best_album_art.filter(|_| best_album_score >= min_album_score) {
                final_result = ItunesMetadata {
                    artwork_url: Some(art),
                    duration_secs: resolved_song.and_then(|s| s.duration_secs),
                };
                should_cache = true;
            } else {
                should_cache = all_succeeded || best_score >= min_score;
            }
        }

        if should_cache {
            if self.cache.len() >= MAX_CACHE_ENTRIES {
                self.cache.clear();
            }
            self.cache.insert(key, final_result.clone());
        }

        final_result
    }
}

fn query_itunes(
    term: &str,
    country: &str,
    target_title: &str,
    target_artist: &str,
    target_album: &str,
    expected_duration_secs: Option<f64>,
) -> (Option<ItunesMetadata>, i32, bool, bool) {
    if term.trim().is_empty() {
        return (None, i32::MIN, false, true);
    }

    let path = format!(
        "/search?term={}&country={}&media=music&entity=song&limit=25",
        percent_encode(term),
        percent_encode(country)
    );

    let Some(body) = winhttp_get_https("itunes.apple.com", &path) else {
        return (None, i32::MIN, false, false);
    };

    let Ok(root) = serde_json::from_slice::<Value>(&body) else {
        return (None, i32::MIN, false, false);
    };

    let Some(results) = root.get("results").and_then(Value::as_array) else {
        return (None, i32::MIN, false, true);
    };
    if results.is_empty() {
        return (None, i32::MIN, false, true);
    }

    let mut best_item: Option<&Value> = None;
    let mut best_score = i32::MIN;
    let mut best_album_matched = false;

    for item in results {
        let (score, album_matched) = score_candidate_detailed(
            item,
            target_title,
            target_artist,
            target_album,
            expected_duration_secs,
        );
        if score > best_score {
            best_score = score;
            best_album_matched = album_matched;
            best_item = Some(item);
        }
    }

    let Some(chosen) = best_item else {
        return (None, i32::MIN, false, true);
    };
    if best_score == i32::MIN {
        return (None, i32::MIN, false, true);
    }

    let artwork_url = chosen
        .get("artworkUrl100")
        .and_then(Value::as_str)
        .filter(|s| !s.trim().is_empty())
        .map(upscale_artwork_url);

    let duration_secs = chosen
        .get("trackTimeMillis")
        .and_then(Value::as_f64)
        .filter(|&ms| ms > 0.0)
        .map(|ms| ms / 1000.0);

    (
        Some(ItunesMetadata {
            artwork_url,
            duration_secs,
        }),
        best_score,
        best_album_matched,
        true,
    )
}

fn query_itunes_album(
    term: &str,
    country: &str,
    target_album: &str,
    target_artist: &str,
) -> (Option<String>, i32, bool) {
    if term.trim().is_empty() {
        return (None, i32::MIN, true);
    }

    let path = format!(
        "/search?term={}&country={}&media=music&entity=album&limit=10",
        percent_encode(term),
        percent_encode(country)
    );

    let Some(body) = winhttp_get_https("itunes.apple.com", &path) else {
        return (None, i32::MIN, false);
    };

    let Ok(root) = serde_json::from_slice::<Value>(&body) else {
        return (None, i32::MIN, false);
    };

    let Some(results) = root.get("results").and_then(Value::as_array) else {
        return (None, i32::MIN, true);
    };
    if results.is_empty() {
        return (None, i32::MIN, true);
    }

    let mut best_item: Option<&Value> = None;
    let mut best_score = i32::MIN;

    for item in results {
        let score = score_album_candidate(item, target_album, target_artist);
        if score > best_score {
            best_score = score;
            best_item = Some(item);
        }
    }

    let Some(chosen) = best_item else {
        return (None, i32::MIN, true);
    };
    if best_score == i32::MIN {
        return (None, i32::MIN, true);
    }

    let artwork_url = chosen
        .get("artworkUrl100")
        .and_then(Value::as_str)
        .filter(|s| !s.trim().is_empty())
        .map(upscale_artwork_url);

    (artwork_url, best_score, true)
}

fn upscale_artwork_url(raw: &str) -> String {
    let lower = raw.to_ascii_lowercase();
    if let Some(idx) = lower.find("100x100bb") {
        let mut out = String::with_capacity(raw.len());
        out.push_str(&raw[..idx]);
        out.push_str("512x512bb");
        out.push_str(&raw[idx + "100x100bb".len()..]);
        out
    } else {
        raw.to_string()
    }
}

fn winhttp_get_https(host: &str, path: &str) -> Option<Vec<u8>> {
    let host_w: Vec<u16> = host.encode_utf16().chain(std::iter::once(0)).collect();
    let path_w: Vec<u16> = path.encode_utf16().chain(std::iter::once(0)).collect();

    unsafe {
        let session_raw = WinHttpOpen(
            w!("AppleMusicDC/1.0"),
            WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY,
            PCWSTR::null(),
            PCWSTR::null(),
            0,
        );
        if session_raw.is_null() {
            return None;
        }
        let _session = InternetHandle(session_raw);

        let connect_raw = WinHttpConnect(session_raw, PCWSTR(host_w.as_ptr()), 443, 0);
        if connect_raw.is_null() {
            return None;
        }
        let _connect = InternetHandle(connect_raw);

        let req_raw = WinHttpOpenRequest(
            connect_raw,
            w!("GET"),
            PCWSTR(path_w.as_ptr()),
            PCWSTR::null(),
            PCWSTR::null(),
            std::ptr::null(),
            WINHTTP_FLAG_SECURE,
        );
        if req_raw.is_null() {
            return None;
        }
        let _req = InternetHandle(req_raw);

        let _ = WinHttpSetTimeouts(req_raw, 6000, 6000, 6000, 6000);

        if WinHttpSendRequest(req_raw, None, None, 0, 0, 0).is_err() {
            return None;
        }
        if WinHttpReceiveResponse(req_raw, std::ptr::null_mut()).is_err() {
            return None;
        }

        let mut status_code: u32 = 0;
        let mut status_len = std::mem::size_of::<u32>() as u32;
        if WinHttpQueryHeaders(
            req_raw,
            WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
            PCWSTR::null(),
            Some((&mut status_code as *mut u32).cast()),
            &mut status_len,
            std::ptr::null_mut(),
        )
        .is_err()
        {
            return None;
        }

        if !(200..=299).contains(&status_code) {
            return None;
        }

        let mut body = Vec::new();
        loop {
            let mut avail: u32 = 0;
            if WinHttpQueryDataAvailable(req_raw, &mut avail).is_err() {
                return None;
            }
            if avail == 0 {
                break;
            }
            let mut chunk = vec![0u8; avail as usize];
            let mut read: u32 = 0;
            if WinHttpReadData(req_raw, chunk.as_mut_ptr().cast(), avail, &mut read).is_err() {
                return None;
            }
            if read == 0 {
                break;
            }
            body.extend_from_slice(&chunk[..read as usize]);
        }

        Some(body)
    }
}

#[cfg(test)]
pub fn score_candidate(
    item: &Value,
    target_title: &str,
    target_artist: &str,
    target_album: &str,
    expected_duration_secs: Option<f64>,
) -> i32 {
    score_candidate_detailed(
        item,
        target_title,
        target_artist,
        target_album,
        expected_duration_secs,
    )
    .0
}

pub fn score_candidate_detailed(
    item: &Value,
    target_title: &str,
    target_artist: &str,
    target_album: &str,
    expected_duration_secs: Option<f64>,
) -> (i32, bool) {
    let raw_art = item
        .get("artworkUrl100")
        .and_then(Value::as_str)
        .unwrap_or("");
    if raw_art.trim().is_empty() {
        return (i32::MIN, false);
    }

    let kind = item.get("kind").and_then(Value::as_str).unwrap_or("");
    if !kind.trim().is_empty() && !kind.eq_ignore_ascii_case("song") {
        return (i32::MIN, false);
    }

    let item_title = item.get("trackName").and_then(Value::as_str).unwrap_or("");
    let item_artist = item.get("artistName").and_then(Value::as_str).unwrap_or("");
    let item_album = item
        .get("collectionName")
        .and_then(Value::as_str)
        .unwrap_or("");

    let norm_target_title = normalize_text(target_title);
    let norm_clean_target_title =
        normalize_text(&fallback_if_empty(&clean_search_text(target_title), target_title));
    let norm_item_title = normalize_text(item_title);
    let norm_clean_item_title =
        normalize_text(&fallback_if_empty(&clean_search_text(item_title), item_title));

    if norm_item_title.is_empty() || norm_target_title.is_empty() {
        return (i32::MIN, false);
    }

    let mut score = 0;

    if norm_item_title == norm_target_title {
        score += 65;
    } else if norm_clean_item_title == norm_clean_target_title {
        score += 50;
    } else if token_word_overlap(&norm_clean_item_title, &norm_clean_target_title) >= 0.7
        || is_strong_containment_match(&norm_clean_item_title, &norm_clean_target_title)
    {
        score += 30;
    } else {
        return (i32::MIN, false);
    }

    let artist_score = score_artist_match(target_artist, item_artist);
    if artist_score == i32::MIN {
        return (i32::MIN, false);
    }
    score += artist_score;

    let norm_target_album = normalize_text(target_album);
    let norm_item_album = normalize_text(item_album);
    let mut album_matched = false;

    if !norm_target_album.is_empty() && !norm_item_album.is_empty() {
        let norm_clean_target_album =
            normalize_text(&fallback_if_empty(&clean_search_text(target_album), target_album));
        let norm_clean_item_album =
            normalize_text(&fallback_if_empty(&clean_search_text(item_album), item_album));

        if norm_item_album == norm_target_album {
            score += 55;
            album_matched = true;
        } else if norm_clean_item_album == norm_clean_target_album {
            score += 42;
            album_matched = true;
        } else if token_word_overlap(&norm_clean_item_album, &norm_clean_target_album) >= 0.6 {
            score += 22;
            album_matched = true;
        } else if norm_clean_target_album != norm_clean_target_title {
            score -= 15;
        }
    }

    if !norm_item_album.is_empty() {
        for comp in COMPILATION_TERMS {
            if contains_word_bounded(&norm_item_album, comp)
                && !contains_word_bounded(&norm_target_album, comp)
            {
                score -= 25;
                break;
            }
        }
    }

    let target_combined = normalize_text(&format!("{target_title} {target_artist} {target_album}"));
    let item_combined = normalize_text(&format!("{item_title} {item_artist} {item_album}"));

    for heavy in HEAVY_PENALTY_TERMS {
        if contains_word_bounded(&item_combined, heavy)
            && !contains_word_bounded(&target_combined, heavy)
        {
            score -= 80;
            break;
        }
    }

    for variant in VARIANT_PENALTY_TERMS {
        if contains_word_bounded(&item_combined, variant)
            && !contains_word_bounded(&target_combined, variant)
        {
            score -= 45;
            break;
        }
    }

    for variant in VARIANT_PENALTY_TERMS {
        if contains_word_bounded(&target_combined, variant)
            && !contains_word_bounded(&item_combined, variant)
        {
            score -= 25;
            break;
        }
    }

    if let Some(expected) = expected_duration_secs.filter(|&d| d > 0.0) {
        if let Some(ms) = item.get("trackTimeMillis").and_then(Value::as_f64) {
            if ms > 0.0 {
                let diff = (expected - (ms / 1000.0)).abs();
                if diff <= 3.0 {
                    score += 20;
                } else if diff <= 8.0 {
                    score += 10;
                } else if diff > 30.0 {
                    score -= 20;
                }
            }
        }
    }

    (score, album_matched)
}

pub fn score_album_candidate(item: &Value, target_album: &str, target_artist: &str) -> i32 {
    let raw_art = item
        .get("artworkUrl100")
        .and_then(Value::as_str)
        .unwrap_or("");
    if raw_art.trim().is_empty() {
        return i32::MIN;
    }

    let item_album = item
        .get("collectionName")
        .and_then(Value::as_str)
        .unwrap_or("");
    let item_artist = item.get("artistName").and_then(Value::as_str).unwrap_or("");

    let norm_target_album = normalize_text(target_album);
    let norm_clean_target_album =
        normalize_text(&fallback_if_empty(&clean_search_text(target_album), target_album));
    let norm_item_album = normalize_text(item_album);
    let norm_clean_item_album =
        normalize_text(&fallback_if_empty(&clean_search_text(item_album), item_album));

    if norm_item_album.is_empty() || norm_target_album.is_empty() {
        return i32::MIN;
    }

    let mut score = 0;
    if norm_item_album == norm_target_album {
        score += 65;
    } else if norm_clean_item_album == norm_clean_target_album {
        score += 50;
    } else if token_word_overlap(&norm_clean_item_album, &norm_clean_target_album) >= 0.7
        || is_strong_containment_match(&norm_clean_item_album, &norm_clean_target_album)
    {
        score += 30;
    } else {
        return i32::MIN;
    }

    let artist_score = score_artist_match(target_artist, item_artist);
    if artist_score == i32::MIN {
        return i32::MIN;
    }
    score += artist_score;

    for comp in COMPILATION_TERMS {
        if contains_word_bounded(&norm_item_album, comp)
            && !contains_word_bounded(&norm_target_album, comp)
        {
            score -= 25;
            break;
        }
    }

    for heavy in HEAVY_PENALTY_TERMS {
        if contains_word_bounded(&norm_item_album, heavy)
            && !contains_word_bounded(&norm_target_album, heavy)
        {
            score -= 80;
            break;
        }
    }

    score
}

fn score_artist_match(target_artist: &str, item_artist: &str) -> i32 {
    if target_artist.trim().is_empty() {
        return 0;
    }

    let norm_target_artist = normalize_text(target_artist);
    let norm_item_artist = normalize_text(item_artist);
    let norm_primary_target = normalize_text(&extract_primary_artist(target_artist));
    let norm_primary_item = normalize_text(&extract_primary_artist(item_artist));
    let target_tokens = extract_artist_tokens(target_artist);
    let item_artist_tokens: HashSet<String> =
        extract_artist_tokens(item_artist).into_iter().collect();

    if norm_item_artist == norm_target_artist {
        return 55;
    }
    if !norm_primary_target.is_empty() && norm_primary_item == norm_primary_target {
        return 45;
    }
    if target_tokens.is_empty() {
        return i32::MIN;
    }

    let mut matched = 0usize;
    for token in &target_tokens {
        if item_artist_tokens.contains(token) || contains_word_bounded(&norm_item_artist, token) {
            matched += 1;
        }
    }
    if matched == 0 {
        return i32::MIN;
    }

    let primary_matched = !norm_primary_target.is_empty()
        && (item_artist_tokens.contains(&norm_primary_target)
            || contains_word_bounded(&norm_item_artist, &norm_primary_target));

    if matched == target_tokens.len() {
        42
    } else if primary_matched {
        28
    } else {
        18
    }
}

fn has_variant_term(normalized_text: &str) -> bool {
    !normalized_text.is_empty()
        && VARIANT_PENALTY_TERMS
            .iter()
            .any(|term| contains_word_bounded(normalized_text, term))
}

fn detect_country_code() -> String {
    let mut buf = [0u16; 8];
    let len = unsafe { GetUserDefaultGeoName(&mut buf) };
    if len > 1 {
        let end = buf
            .iter()
            .take(len as usize)
            .position(|&c| c == 0)
            .unwrap_or((len as usize).min(buf.len()));
        let code = String::from_utf16_lossy(&buf[..end]).to_uppercase();
        if code.len() == 2 && code.chars().all(|c| c.is_ascii_alphabetic()) {
            return code;
        }
    }
    "US".to_string()
}

fn percent_encode(input: &str) -> String {
    let mut out = String::with_capacity(input.len());
    for byte in input.as_bytes() {
        match byte {
            b'A'..=b'Z' | b'a'..=b'z' | b'0'..=b'9' | b'-' | b'_' | b'.' | b'~' => {
                out.push(*byte as char)
            }
            _ => {
                let _ = write!(out, "%{byte:02X}");
            }
        }
    }
    out
}

fn build_query_term(title: &str, artist: &str, album: Option<&str>) -> String {
    let mut parts = Vec::with_capacity(3);
    if !title.trim().is_empty() {
        parts.push(title.trim());
    }
    if !artist.trim().is_empty() {
        parts.push(artist.trim());
    }
    if let Some(al) = album {
        if !al.trim().is_empty() {
            parts.push(al.trim());
        }
    }
    parts.join(" ")
}

fn fallback_if_empty(candidate: &str, fallback: &str) -> String {
    if candidate.trim().is_empty() {
        fallback.trim().to_string()
    } else {
        candidate.trim().to_string()
    }
}

pub fn clean_search_text(input: &str) -> String {
    if input.trim().is_empty() {
        return String::new();
    }

    let mut out = strip_bracketed(input, '(', ')');
    out = strip_bracketed(&out, '[', ']');

    for sep in [" - ", " \u{2013} ", " \u{2014} "] {
        if let Some(idx) = out.rfind(sep) {
            let suffix = out[idx + sep.len()..].trim().to_ascii_lowercase();
            let is_release_tag = suffix == "single"
                || suffix == "ep"
                || suffix.starts_with("remaster")
                || suffix.starts_with("deluxe")
                || suffix.starts_with("explicit")
                || suffix.starts_with("expanded")
                || suffix.starts_with("anniversary")
                || suffix.starts_with("bonus");
            if is_release_tag {
                out.truncate(idx);
            }
        }
    }

    let lower = out.to_ascii_lowercase();
    for feat_marker in [" feat.", " feat ", " ft.", " ft ", " featuring "] {
        if let Some(idx) = lower.find(feat_marker) {
            out.truncate(idx);
            break;
        }
    }

    out.trim().to_string()
}

fn strip_bracketed(input: &str, open: char, close: char) -> String {
    let mut out = String::with_capacity(input.len());
    let mut depth = 0usize;
    for ch in input.chars() {
        if ch == open {
            depth += 1;
        } else if ch == close && depth > 0 {
            depth -= 1;
        } else if depth == 0 {
            out.push(ch);
        }
    }
    out
}

pub fn normalize_text(input: &str) -> String {
    if input.trim().is_empty() {
        return String::new();
    }

    let folded_turkish: String = input
        .chars()
        .map(|c| match c {
            '\u{0130}' | '\u{0131}' | 'I' => 'i',
            other => other,
        })
        .collect::<String>()
        .to_lowercase();

    let utf16: Vec<u16> = folded_turkish.encode_utf16().collect();
    let nfd_string = if utf16.is_empty() {
        String::new()
    } else {
        let mut out_buf = vec![0u16; utf16.len() * 3 + 16];
        let written = unsafe { NormalizeString(NormalizationD, &utf16, Some(&mut out_buf)) };
        if written > 0 {
            String::from_utf16_lossy(&out_buf[..written as usize])
        } else {
            folded_turkish
        }
    };

    let mut result = String::with_capacity(nfd_string.len());
    let mut last_was_space = true;

    for ch in nfd_string.chars() {
        if is_combining_mark(ch) {
            continue;
        }
        if ch.is_alphanumeric() {
            result.push(ch);
            last_was_space = false;
        } else if !last_was_space {
            result.push(' ');
            last_was_space = true;
        }
    }

    result.trim().to_string()
}

fn is_combining_mark(ch: char) -> bool {
    matches!(
        ch,
        '\u{0300}'..='\u{036F}'
            | '\u{1AB0}'..='\u{1AFF}'
            | '\u{1DC0}'..='\u{1DFF}'
            | '\u{20D0}'..='\u{20FF}'
            | '\u{FE20}'..='\u{FE2F}'
    )
}

pub fn extract_primary_artist(artist: &str) -> String {
    extract_artist_parts(artist)
        .into_iter()
        .next()
        .unwrap_or_else(|| artist.trim().to_string())
}

pub fn extract_artist_tokens(artist: &str) -> Vec<String> {
    let mut seen = HashSet::new();
    let mut tokens = Vec::new();
    for part in extract_artist_parts(artist) {
        let norm = normalize_text(&part);
        if !norm.is_empty() && seen.insert(norm.clone()) {
            tokens.push(norm);
        }
    }
    tokens
}

fn extract_artist_parts(artist: &str) -> Vec<String> {
    let trimmed = artist.trim();
    if trimmed.is_empty() {
        return Vec::new();
    }

    let mut normalized = trimmed.to_string();
    for sym in [',', '&', '+', '\u{2022}', '\u{00D7}', '/'] {
        normalized = normalized.replace(sym, "\u{001F}");
    }

    let mut result = Vec::new();
    for segment in normalized.split('\u{001F}') {
        let seg_trimmed = segment.trim();
        if seg_trimmed.is_empty() {
            continue;
        }
        let words: Vec<&str> = seg_trimmed.split_whitespace().collect();
        let mut current = Vec::new();
        for w in words {
            let wl = w.trim_end_matches('.').to_ascii_lowercase();
            let is_sep = wl == "feat" || wl == "ft" || wl == "featuring";
            if is_sep {
                if !current.is_empty() {
                    result.push(current.join(" "));
                    current.clear();
                }
            } else {
                current.push(w);
            }
        }
        if !current.is_empty() {
            result.push(current.join(" "));
        }
    }

    result
}

fn token_word_overlap(a: &str, b: &str) -> f64 {
    let set_a: HashSet<&str> = a.split_whitespace().collect();
    let set_b: HashSet<&str> = b.split_whitespace().collect();
    if set_a.is_empty() || set_b.is_empty() {
        return 0.0;
    }
    let common = set_a.intersection(&set_b).count();
    common as f64 / (set_a.len().max(set_b.len()) as f64)
}

fn is_strong_containment_match(a: &str, b: &str) -> bool {
    if a.is_empty() || b.is_empty() {
        return false;
    }
    let (shorter, longer) = if a.len() <= b.len() { (a, b) } else { (b, a) };
    let shorter_words = shorter.split_whitespace().count();
    let longer_words = longer.split_whitespace().count();
    if shorter_words < 2 || longer_words == 0 || (shorter_words as f64 / longer_words as f64) < 0.6 {
        return false;
    }
    contains_word_bounded(longer, shorter)
}

fn contains_word_bounded(haystack: &str, needle: &str) -> bool {
    if haystack.is_empty() || needle.is_empty() {
        return false;
    }
    format!(" {haystack} ").contains(&format!(" {needle} "))
}

#[cfg(test)]
mod tests {
    use super::{
        clean_search_text, extract_artist_tokens, extract_primary_artist, normalize_text,
        score_album_candidate, score_candidate, score_candidate_detailed, upscale_artwork_url,
    };
    use serde_json::json;

    const SAMPLE_ART: &str = "https://is1-ssl.mzstatic.com/image/thumb/x/100x100bb.jpg";

    #[test]
    fn normalizes_turkish_and_diacritics() {
        assert_eq!(normalize_text("Şımarık - İrem'in"), "simarik irem in");
        assert_eq!(normalize_text("Ölürüm Sana"), "olurum sana");
        assert_eq!(normalize_text("İSTANBUL IŞIK ŞĞÜÖÇ"), "istanbul isik sguoc");
    }

    #[test]
    fn cleans_parentheses_and_release_suffixes() {
        assert_eq!(
            clean_search_text("Starboy (feat. Daft Punk) - Deluxe Edition"),
            "Starboy"
        );
        assert_eq!(clean_search_text("25 - Single"), "25");
    }

    #[test]
    fn extracts_multiple_artists_without_splitting_band_and() {
        assert_eq!(extract_primary_artist("The Weeknd, Daft Punk"), "The Weeknd");
        assert_eq!(
            extract_artist_tokens("The Weeknd & Daft Punk feat. Ozan"),
            vec!["the weeknd", "daft punk", "ozan"]
        );
        assert_eq!(
            extract_artist_tokens("Florence and the Machine"),
            vec!["florence and the machine"]
        );
    }

    #[test]
    fn rejects_invalid_or_mismatched_candidates() {
        let wrong_artist = json!({
            "kind": "song",
            "artworkUrl100": SAMPLE_ART,
            "trackName": "Hello",
            "artistName": "Lionel Richie",
            "collectionName": "Can't Slow Down",
            "trackTimeMillis": 251000
        });
        assert_eq!(
            score_candidate(&wrong_artist, "Hello", "Adele", "25", Some(295.0)),
            i32::MIN
        );

        let no_art = json!({
            "kind": "song",
            "trackName": "Karma",
            "artistName": "Tarkan",
            "collectionName": "Karma"
        });
        assert_eq!(score_candidate(&no_art, "Karma", "Tarkan", "Karma", None), i32::MIN);

        let video = json!({
            "kind": "music-video",
            "artworkUrl100": SAMPLE_ART,
            "trackName": "Karma",
            "artistName": "Tarkan",
            "collectionName": "Karma"
        });
        assert_eq!(score_candidate(&video, "Karma", "Tarkan", "Karma", None), i32::MIN);

        let single_word = json!({
            "kind": "song",
            "artworkUrl100": SAMPLE_ART,
            "trackName": "Time After Time",
            "artistName": "Pink Floyd",
            "collectionName": "Other"
        });
        assert_eq!(
            score_candidate(&single_word, "Time", "Pink Floyd", "The Dark Side of the Moon", None),
            i32::MIN
        );

        let title_tribute = json!({
            "kind": "song",
            "artworkUrl100": SAMPLE_ART,
            "trackName": "Karma (Tarkan Cover)",
            "artistName": "Random Singer",
            "collectionName": "Covers"
        });
        assert_eq!(
            score_candidate(&title_tribute, "Karma", "Tarkan", "Karma", None),
            i32::MIN
        );
    }

    #[test]
    fn scores_variants_turkish_akustik_and_album_matching() {
        let original = json!({
            "kind": "song",
            "artworkUrl100": SAMPLE_ART,
            "trackName": "Karma",
            "artistName": "Tarkan",
            "collectionName": "Karma",
            "trackTimeMillis": 210000
        });
        let akustik = json!({
            "kind": "song",
            "artworkUrl100": SAMPLE_ART,
            "trackName": "Karma (Akustik)",
            "artistName": "Tarkan",
            "collectionName": "Karma"
        });
        let studio_vs_akustik = score_candidate(&akustik, "Karma", "Tarkan", "Karma", None);
        let akustik_vs_studio = score_candidate(&original, "Karma (Akustik)", "Tarkan", "Karma", None);
        let akustik_exact = score_candidate(&akustik, "Karma (Akustik)", "Tarkan", "Karma", None);
        assert!(studio_vs_akustik < akustik_exact);
        assert!(akustik_vs_studio < akustik_exact);

        let exact_album = json!({
            "kind": "song",
            "artworkUrl100": SAMPLE_ART,
            "trackName": "Blinding Lights",
            "artistName": "The Weeknd",
            "collectionName": "After Hours"
        });
        let comp_album = json!({
            "kind": "song",
            "artworkUrl100": SAMPLE_ART,
            "trackName": "Blinding Lights",
            "artistName": "The Weeknd",
            "collectionName": "The Highlights"
        });
        let single_album = json!({
            "kind": "song",
            "artworkUrl100": SAMPLE_ART,
            "trackName": "Blinding Lights",
            "artistName": "The Weeknd",
            "collectionName": "Blinding Lights - Single"
        });
        let (exact_s, exact_m) = score_candidate_detailed(&exact_album, "Blinding Lights", "The Weeknd", "After Hours", None);
        let (comp_s, comp_m) = score_candidate_detailed(&comp_album, "Blinding Lights", "The Weeknd", "After Hours", None);
        let (single_s, single_m) = score_candidate_detailed(&single_album, "Blinding Lights", "The Weeknd", "After Hours", None);
        assert!(exact_m && !comp_m && !single_m);
        assert!(exact_s > single_s && single_s > comp_s);

        let album_entity = json!({
            "artworkUrl100": SAMPLE_ART,
            "collectionName": "After Hours",
            "artistName": "The Weeknd"
        });
        assert!(score_album_candidate(&album_entity, "After Hours", "The Weeknd") >= 120);
        assert_eq!(
            score_album_candidate(&album_entity, "After Hours", "Someone Else"),
            i32::MIN
        );
        assert_eq!(
            upscale_artwork_url("https://example.com/100X100BB.jpg"),
            "https://example.com/512x512bb.jpg"
        );
    }
}
