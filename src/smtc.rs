use crate::models::TrackInfo;
use std::time::{Instant, SystemTime, UNIX_EPOCH};
use windows::Media::Control::{
    GlobalSystemMediaTransportControlsSession,
    GlobalSystemMediaTransportControlsSessionManager,
    GlobalSystemMediaTransportControlsSessionPlaybackStatus,
};
use windows::Win32::System::WinRT::{RoInitialize, RO_INIT_MULTITHREADED};

pub fn init_winrt() {
    unsafe {
        let _ = RoInitialize(RO_INIT_MULTITHREADED);
    }
}

pub fn get_current_track() -> Option<TrackInfo> {
    let op = GlobalSystemMediaTransportControlsSessionManager::RequestAsync().ok()?;
    let manager = op.get().ok()?;
    let sessions = manager.GetSessions().ok()?;
    let count = sessions.Size().ok()?;

    for i in 0..count {
        let Ok(session) = sessions.GetAt(i) else {
            continue;
        };
        let Ok(app_id) = session.SourceAppUserModelId() else {
            continue;
        };
        if !is_apple_music_app_id(&app_id.to_string_lossy()) {
            continue;
        }
        if let Some(track) = read_session(&session) {
            return Some(track);
        }
    }

    None
}

fn read_session(session: &GlobalSystemMediaTransportControlsSession) -> Option<TrackInfo> {
    let playback = session.GetPlaybackInfo().ok()?;
    let status = playback.PlaybackStatus().ok()?;
    let is_playing = match status {
        GlobalSystemMediaTransportControlsSessionPlaybackStatus::Playing => true,
        GlobalSystemMediaTransportControlsSessionPlaybackStatus::Paused => false,
        _ => return None,
    };

    let props_op = session.TryGetMediaPropertiesAsync().ok()?;
    let props = props_op.get().ok()?;
    let title = props.Title().ok()?.to_string_lossy().trim().to_string();
    if title.is_empty() {
        return None;
    }

    let album_artist = props
        .AlbumArtist()
        .map(|s| s.to_string_lossy().trim().to_string())
        .unwrap_or_default();
    let mut artist = props
        .Artist()
        .map(|s| s.to_string_lossy().trim().to_string())
        .unwrap_or_default();
    let mut album = props
        .AlbumTitle()
        .map(|s| s.to_string_lossy().trim().to_string())
        .unwrap_or_default();

    if !artist.is_empty() {
        let (split_artist, split_album) = split_artist_and_album(&artist);
        artist = split_artist;
        if album.is_empty() {
            album = split_album;
        }
    }

    if artist.is_empty() && !album_artist.is_empty() {
        artist = album_artist;
    }

    let mut duration_secs = 0.0;
    let mut position_secs = 0.0;

    if let Ok(timeline) = session.GetTimelineProperties() {
        let start_ticks = timeline.StartTime().map(|t| t.Duration).unwrap_or(0);
        let end_ticks = timeline.EndTime().map(|t| t.Duration).unwrap_or(0);
        let pos_ticks = timeline.Position().map(|t| t.Duration).unwrap_or(0);
        let last_updated_ft = timeline
            .LastUpdatedTime()
            .map(|dt| dt.UniversalTime)
            .unwrap_or(0);

        if end_ticks > start_ticks {
            duration_secs = (end_ticks - start_ticks) as f64 / 10_000_000.0;
            position_secs = (pos_ticks - start_ticks) as f64 / 10_000_000.0;

            if is_playing && last_updated_ft > 0 {
                let now_ft = current_filetime_100ns();
                let diff_ticks = now_ft - last_updated_ft;
                if diff_ticks > 0 {
                    let since_secs = diff_ticks as f64 / 10_000_000.0;
                    if since_secs < 3600.0 {
                        position_secs += since_secs;
                    }
                }
            }

            position_secs = position_secs.clamp(0.0, duration_secs);
        }
    }

    Some(TrackInfo {
        title,
        artist,
        album,
        is_playing,
        position_secs,
        duration_secs,
        has_real_timeline: duration_secs > 0.0,
        captured_at: Instant::now(),
        artwork_url: None,
    })
}

fn current_filetime_100ns() -> i64 {
    const WINDOWS_TO_UNIX_EPOCH_TICKS: i64 = 116_444_736_000_000_000;
    let since_unix = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| (d.as_nanos() / 100) as i64)
        .unwrap_or(0);
    WINDOWS_TO_UNIX_EPOCH_TICKS + since_unix
}

fn is_apple_music_app_id(app_id: &str) -> bool {
    let lower = app_id.to_ascii_lowercase();
    lower.contains("applemusic") || lower.contains("itunes")
}

pub fn split_artist_and_album(combined: &str) -> (String, String) {
    for sep in [" \u{2014} ", " \u{2013} "] {
        if let Some(idx) = combined.find(sep) {
            if idx > 0 {
                let left = combined[..idx].trim().to_string();
                let right = combined[idx + sep.len()..].trim().to_string();
                return (left, right);
            }
        }
    }
    (combined.to_string(), String::new())
}

#[cfg(test)]
mod tests {
    use super::split_artist_and_album;

    #[test]
    fn splits_em_dash_artist_album() {
        let (artist, album) = split_artist_and_album("Tarkan \u{2014} Ölürüm Sana");
        assert_eq!(artist, "Tarkan");
        assert_eq!(album, "Ölürüm Sana");
    }

    #[test]
    fn keeps_plain_artist_intact() {
        let (artist, album) = split_artist_and_album("Adele");
        assert_eq!(artist, "Adele");
        assert_eq!(album, "");
    }
}
