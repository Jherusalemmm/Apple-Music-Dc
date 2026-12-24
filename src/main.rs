#![windows_subsystem = "windows"]

mod coordinator;
mod discord_ipc;
mod itunes;
mod models;
mod settings;
mod smtc;
mod tray;

use crate::coordinator::PresenceCoordinator;
use crate::settings::SettingsService;
use crate::tray::{TrayCommand, TrayHandle, TrayIconManager};
use std::sync::{Arc, Mutex};
use windows::core::w;
use windows::Win32::Foundation::{CloseHandle, GetLastError, ERROR_ALREADY_EXISTS, WAIT_OBJECT_0};
use windows::Win32::System::Threading::{
    CreateEventW, CreateMutexW, OpenEventW, ReleaseMutex, SetEvent, WaitForMultipleObjects,
    EVENT_MODIFY_STATE, INFINITE,
};

fn main() {
    let minimized_arg = std::env::args().any(|a| a.eq_ignore_ascii_case("--minimized"));

    let mutex = unsafe { CreateMutexW(None, true, w!("AppleMusicDC_SingleInstance")) };
    let Ok(mutex_handle) = mutex else {
        return;
    };
    if unsafe { GetLastError() } == ERROR_ALREADY_EXISTS {
        if !minimized_arg {
            unsafe {
                if let Ok(existing_event) =
                    OpenEventW(EVENT_MODIFY_STATE, false, w!("AppleMusicDC_EnsureTray"))
                {
                    let _ = SetEvent(existing_event);
                    let _ = CloseHandle(existing_event);
                }
            }
        }
        unsafe {
            let _ = CloseHandle(mutex_handle);
        }
        return;
    }

    let ensure_event = unsafe { CreateEventW(None, false, false, w!("AppleMusicDC_EnsureTray")) }.ok();
    let stop_event = unsafe { CreateEventW(None, true, false, None) }.ok();

    let settings_service = Arc::new(SettingsService::new());
    let initial_settings = settings_service.load();
    let settings_state = Arc::new(Mutex::new(initial_settings.clone()));

    let handle_slot: Arc<Mutex<Option<TrayHandle>>> = Arc::new(Mutex::new(None));
    let coord_slot: Arc<Mutex<Option<PresenceCoordinator>>> = Arc::new(Mutex::new(None));

    let handle_for_cmd = Arc::clone(&handle_slot);
    let coord_for_cmd = Arc::clone(&coord_slot);
    let svc_for_cmd = Arc::clone(&settings_service);
    let settings_for_cmd = Arc::clone(&settings_state);

    let svc_for_query = Arc::clone(&settings_service);

    let tray = TrayIconManager::new(
        initial_settings.enabled,
        initial_settings.start_with_windows,
        move || svc_for_query.is_startup_enabled(),
        move |cmd| match cmd {
            TrayCommand::ToggleEnabled => {
                let updated = {
                    let Ok(mut s) = settings_for_cmd.lock() else {
                        return;
                    };
                    s.enabled = !s.enabled;
                    let _ = svc_for_cmd.save(&s, false);
                    s.clone()
                };
                let state = coord_for_cmd
                    .lock()
                    .ok()
                    .and_then(|g| {
                        g.as_ref().map(|c| {
                            c.update_settings(updated.clone());
                            c.latest_state()
                        })
                    })
                    .unwrap_or_default();
                if let Ok(g) = handle_for_cmd.lock() {
                    if let Some(ref h) = *g {
                        h.update_status(&state, updated.enabled, updated.start_with_windows);
                    }
                }
            }
            TrayCommand::ToggleStartup => {
                let updated = {
                    let Ok(mut s) = settings_for_cmd.lock() else {
                        return;
                    };
                    s.start_with_windows = !s.start_with_windows;
                    let applied = svc_for_cmd.save(&s, true);
                    if !applied {
                        s.start_with_windows = svc_for_cmd.is_startup_enabled();
                    }
                    s.clone()
                };
                let state = coord_for_cmd
                    .lock()
                    .ok()
                    .and_then(|g| {
                        g.as_ref().map(|c| {
                            c.update_settings(updated.clone());
                            c.latest_state()
                        })
                    })
                    .unwrap_or_default();
                if let Ok(g) = handle_for_cmd.lock() {
                    if let Some(ref h) = *g {
                        h.update_status(&state, updated.enabled, updated.start_with_windows);
                    }
                }
            }
            TrayCommand::Exit => {
                if let Ok(g) = handle_for_cmd.lock() {
                    if let Some(ref h) = *g {
                        h.request_quit();
                    }
                }
            }
        },
    );

    let mut ensure_listener = None;
    if let Some(tray) = tray {
        let tray_handle = tray.handle();
        if let Ok(mut g) = handle_slot.lock() {
            *g = Some(tray_handle.clone());
        }

        if let (Some(ev), Some(stop)) = (ensure_event, stop_event) {
            let ensure_raw = ev.0 as usize;
            let stop_raw = stop.0 as usize;
            let tray_for_ev = tray_handle.clone();
            ensure_listener = Some(std::thread::spawn(move || {
                let handles = [
                    windows::Win32::Foundation::HANDLE(ensure_raw as *mut _),
                    windows::Win32::Foundation::HANDLE(stop_raw as *mut _),
                ];
                loop {
                    let wait = unsafe { WaitForMultipleObjects(&handles, false, INFINITE) };
                    if wait == WAIT_OBJECT_0 {
                        tray_for_ev.ensure_tray_icon();
                    } else {
                        break;
                    }
                }
            }));
        }

        let settings_for_coord = Arc::clone(&settings_state);
        let coordinator = PresenceCoordinator::start(initial_settings, move |state| {
            let (enabled, start_with_windows) = settings_for_coord
                .lock()
                .map(|s| (s.enabled, s.start_with_windows))
                .unwrap_or((true, false));
            tray_handle.update_status(&state, enabled, start_with_windows);
        });
        if let Ok(mut g) = coord_slot.lock() {
            *g = Some(coordinator);
        }

        tray.run_message_loop();
    }

    if let Some(stop) = stop_event {
        unsafe {
            let _ = SetEvent(stop);
        }
    }
    if let Some(listener) = ensure_listener {
        let _ = listener.join();
    }
    if let Some(ev) = ensure_event {
        unsafe {
            let _ = CloseHandle(ev);
        }
    }
    if let Some(stop) = stop_event {
        unsafe {
            let _ = CloseHandle(stop);
        }
    }

    if let Ok(mut g) = coord_slot.lock() {
        if let Some(mut c) = g.take() {
            c.stop();
        }
    }

    unsafe {
        let _ = ReleaseMutex(mutex_handle);
        let _ = CloseHandle(mutex_handle);
    }
}
