use serde::{Deserialize, Serialize};
use std::time::Instant;

#[derive(Clone, Debug, PartialEq)]
pub struct TrackInfo {
    pub title: String,
    pub artist: String,
    pub album: String,
    pub is_playing: bool,
    pub position_secs: f64,
    pub duration_secs: f64,
    pub has_real_timeline: bool,
    pub captured_at: Instant,
    pub artwork_url: Option<String>,
}

impl TrackInfo {
    pub fn has_track(&self) -> bool {
        !self.title.trim().is_empty()
    }

    pub fn track_key(&self) -> String {
        format!(
            "{}|{}|{}",
            self.title.trim(),
            self.artist.trim(),
            self.album.trim()
        )
    }

    pub fn estimated_position_secs(&self) -> f64 {
        if !self.is_playing || self.duration_secs <= 0.0 {
            return self.position_secs.max(0.0);
        }

        let pos = self.position_secs + self.captured_at.elapsed().as_secs_f64();
        pos.clamp(0.0, self.duration_secs)
    }
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct AppSettings {
    pub enabled: bool,
    pub start_with_windows: bool,
    pub start_minimized: bool,
}

impl Default for AppSettings {
    fn default() -> Self {
        Self {
            enabled: true,
            start_with_windows: false,
            start_minimized: false,
        }
    }
}

#[derive(Clone, Debug)]
pub struct CoordinatorState {
    pub current_track: Option<TrackInfo>,
    pub discord_status: String,
}

impl Default for CoordinatorState {
    fn default() -> Self {
        Self {
            current_track: None,
            discord_status: "Bağlanıyor...".to_string(),
        }
    }
}
