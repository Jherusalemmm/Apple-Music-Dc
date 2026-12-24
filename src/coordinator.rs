use crate::discord_ipc::DiscordIpcClient;
use crate::itunes::ItunesArtworkService;
use crate::models::{AppSettings, CoordinatorState, TrackInfo};
use crate::smtc;
use std::sync::{Arc, Condvar, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

const POLL_INTERVAL: Duration = Duration::from_secs(2);

struct SharedControl {
    settings: AppSettings,
    force_refresh: bool,
    stop_requested: bool,
    stopped: bool,
    latest_state: CoordinatorState,
}

pub struct PresenceCoordinator {
    control: Arc<Mutex<SharedControl>>,
    wake: Arc<Condvar>,
    discord: Arc<DiscordIpcClient>,
    worker: Option<JoinHandle<()>>,
}

impl PresenceCoordinator {
    pub fn start(
        initial_settings: AppSettings,
        on_state_updated: impl Fn(CoordinatorState) + Send + 'static,
    ) -> Self {
        let control = Arc::new(Mutex::new(SharedControl {
            settings: initial_settings,
            force_refresh: false,
            stop_requested: false,
            stopped: false,
            latest_state: CoordinatorState::default(),
        }));
        let wake = Arc::new(Condvar::new());
        let discord = Arc::new(DiscordIpcClient::new());

        let ctrl_thread = Arc::clone(&control);
        let wake_thread = Arc::clone(&wake);
        let discord_thread = Arc::clone(&discord);

        let worker = thread::spawn(move || {
            smtc::init_winrt();
            let mut itunes = ItunesArtworkService::new();
            let mut last_sent_track: Option<TrackInfo> = None;
            let mut presence_shown = false;

            loop {
                let settings = {
                    let Ok(guard) = ctrl_thread.lock() else {
                        break;
                    };
                    if guard.stop_requested {
                        break;
                    }
                    guard.settings.clone()
                };

                tick(
                    &settings,
                    &ctrl_thread,
                    &discord_thread,
                    &mut itunes,
                    &mut last_sent_track,
                    &mut presence_shown,
                    &on_state_updated,
                );

                let Ok(guard) = ctrl_thread.lock() else {
                    break;
                };
                if guard.stop_requested {
                    break;
                }
                let (guard, _) = wake_thread
                    .wait_timeout_while(guard, POLL_INTERVAL, |g| !g.stop_requested && !g.force_refresh)
                    .unwrap_or_else(|e| e.into_inner());
                if guard.stop_requested {
                    break;
                }
            }

            let _ = discord_thread.clear_activity();
            discord_thread.disconnect();
            if let Ok(mut guard) = ctrl_thread.lock() {
                guard.stopped = true;
            }
            wake_thread.notify_all();
        });

        Self {
            control,
            wake,
            discord,
            worker: Some(worker),
        }
    }

    pub fn update_settings(&self, new_settings: AppSettings) {
        if let Ok(mut guard) = self.control.lock() {
            guard.settings = new_settings;
            guard.force_refresh = true;
            self.wake.notify_all();
        }
    }

    pub fn latest_state(&self) -> CoordinatorState {
        self.control
            .lock()
            .map(|g| g.latest_state.clone())
            .unwrap_or_default()
    }

    pub fn stop(&mut self) {
        if self.worker.is_none() {
            return;
        }

        let finished = if let Ok(mut guard) = self.control.lock() {
            guard.stop_requested = true;
            self.wake.notify_all();
            let (guard, _) = self
                .wake
                .wait_timeout_while(guard, Duration::from_millis(1500), |g| !g.stopped)
                .unwrap_or_else(|e| e.into_inner());
            guard.stopped
        } else {
            false
        };

        if let Some(handle) = self.worker.take() {
            if finished {
                let _ = handle.join();
            } else {
                drop(handle);
            }
        }

        if self.discord.is_connected() {
            let _ = self.discord.clear_activity();
        }
        self.discord.disconnect();
    }
}

impl Drop for PresenceCoordinator {
    fn drop(&mut self) {
        self.stop();
        self.discord.disconnect();
    }
}

fn is_stop_requested(control: &Arc<Mutex<SharedControl>>) -> bool {
    control
        .lock()
        .map(|g| g.stop_requested)
        .unwrap_or(true)
}

fn tick(
    settings: &AppSettings,
    control: &Arc<Mutex<SharedControl>>,
    discord: &Arc<DiscordIpcClient>,
    itunes: &mut ItunesArtworkService,
    last_sent_track: &mut Option<TrackInfo>,
    presence_shown: &mut bool,
    on_state_updated: &(impl Fn(CoordinatorState) + Send + 'static),
) {
    if !settings.enabled {
        if *presence_shown && discord.is_connected() {
            let _ = discord.clear_activity();
        }
        *presence_shown = false;
        *last_sent_track = None;
        publish(control, on_state_updated, None, "Kapalı".to_string());
        return;
    }

    let mut track = smtc::get_current_track();
    if is_stop_requested(control) {
        return;
    }

    if let Some(ref mut t) = track {
        if t.has_track() && t.is_playing {
            let expected = if t.duration_secs > 0.0 {
                Some(t.duration_secs)
            } else {
                None
            };
            let meta = itunes.lookup(&t.title, &t.artist, &t.album, expected);
            if is_stop_requested(control) {
                return;
            }
            let duration = if t.duration_secs > 0.0 {
                t.duration_secs
            } else {
                meta.duration_secs.unwrap_or(0.0)
            };

            let mut position = t.position_secs;
            let mut captured_at = t.captured_at;
            if !t.has_real_timeline {
                if let Some(prev) = last_sent_track {
                    if prev.track_key() == t.track_key() {
                        position = prev.estimated_position_secs();
                        captured_at = Instant::now();
                    }
                }
            }

            t.artwork_url = meta.artwork_url;
            t.duration_secs = duration;
            t.position_secs = position;
            t.captured_at = captured_at;
        }
    }

    if !discord.is_connected() {
        if !discord.connect() {
            publish(control, on_state_updated, track, discord.last_status());
            return;
        }
        if let Ok(mut g) = control.lock() {
            g.force_refresh = true;
        }
    }

    let is_active = track
        .as_ref()
        .is_some_and(|t| t.has_track() && t.is_playing);
    if !is_active {
        if *presence_shown {
            let _ = discord.clear_activity();
            *presence_shown = false;
            *last_sent_track = None;
        }
        publish(control, on_state_updated, track, discord.last_status());
        return;
    }

    let active_track = track.as_ref().expect("checked active");
    let force_refresh = control.lock().map(|g| g.force_refresh).unwrap_or(false);

    if (force_refresh || should_push_update(last_sent_track.as_ref(), active_track))
        && discord.set_listening_activity(active_track)
    {
        *last_sent_track = Some(active_track.clone());
        *presence_shown = true;
        if let Ok(mut g) = control.lock() {
            g.force_refresh = false;
        }
    }

    publish(control, on_state_updated, track, discord.last_status());
}

fn should_push_update(prev: Option<&TrackInfo>, current: &TrackInfo) -> bool {
    let Some(prev) = prev else {
        return true;
    };
    if prev.track_key() != current.track_key() {
        return true;
    }
    if prev.artwork_url != current.artwork_url {
        return true;
    }
    if prev.duration_secs <= 0.0 && current.duration_secs > 0.0 {
        return true;
    }
    if current.has_real_timeline && current.duration_secs > 0.0 {
        let drift = (current.estimated_position_secs() - prev.estimated_position_secs()).abs();
        if drift > 4.5 {
            return true;
        }
    }
    false
}

fn publish(
    control: &Arc<Mutex<SharedControl>>,
    on_state_updated: &(impl Fn(CoordinatorState) + Send + 'static),
    track: Option<TrackInfo>,
    status: String,
) {
    let state = CoordinatorState {
        current_track: track,
        discord_status: status,
    };
    if let Ok(mut g) = control.lock() {
        g.latest_state = state.clone();
    }
    on_state_updated(state);
}

#[cfg(test)]
mod tests {
    use super::should_push_update;
    use crate::models::TrackInfo;
    use std::time::Instant;

    fn sample_track() -> TrackInfo {
        TrackInfo {
            title: "Song A".to_string(),
            artist: "Artist A".to_string(),
            album: "Album A".to_string(),
            is_playing: true,
            position_secs: 10.0,
            duration_secs: 200.0,
            has_real_timeline: true,
            captured_at: Instant::now(),
            artwork_url: Some("https://example.com/a.jpg".to_string()),
        }
    }

    #[test]
    fn should_push_update_detects_changes_drift_and_resolved_duration() {
        let t1 = sample_track();
        assert!(should_push_update(None, &t1));

        let small_drift = TrackInfo {
            position_secs: 12.0,
            ..t1.clone()
        };
        assert!(!should_push_update(Some(&t1), &small_drift));

        let large_drift = TrackInfo {
            position_secs: 20.0,
            ..t1.clone()
        };
        assert!(should_push_update(Some(&t1), &large_drift));

        let changed_track = TrackInfo {
            title: "Song B".to_string(),
            ..t1.clone()
        };
        assert!(should_push_update(Some(&t1), &changed_track));

        let changed_art = TrackInfo {
            artwork_url: Some("https://example.com/b.jpg".to_string()),
            ..t1.clone()
        };
        assert!(should_push_update(Some(&t1), &changed_art));

        let no_timeline = TrackInfo {
            has_real_timeline: false,
            position_secs: 90.0,
            ..t1.clone()
        };
        assert!(!should_push_update(Some(&t1), &no_timeline));

        let no_duration = TrackInfo {
            duration_secs: 0.0,
            has_real_timeline: false,
            ..t1.clone()
        };
        assert!(should_push_update(Some(&no_duration), &t1));
    }
}
