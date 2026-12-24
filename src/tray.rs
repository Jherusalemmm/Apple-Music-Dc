use crate::models::{CoordinatorState, TrackInfo};
use std::ffi::c_void;
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};
use windows::core::{w, PCWSTR};
use windows::Win32::Foundation::{HWND, LPARAM, LRESULT, POINT, WPARAM};
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
use windows::Win32::UI::Shell::{
    ExtractIconExW, Shell_NotifyIconW, NIF_ICON, NIF_MESSAGE, NIF_TIP, NIM_ADD, NIM_DELETE,
    NIM_MODIFY, NOTIFYICONDATAW, NOTIFY_ICON_DATA_FLAGS,
};
use windows::Win32::UI::WindowsAndMessaging::{
    AppendMenuW, CreatePopupMenu, CreateWindowExW, DefWindowProcW, DestroyIcon, DestroyMenu,
    DestroyWindow, DispatchMessageW, GetCursorPos, GetMessageW, KillTimer, LoadIconW, PostMessageW,
    PostQuitMessage, RegisterClassExW, RegisterWindowMessageW, SetForegroundWindow, SetTimer,
    TrackPopupMenuEx, TranslateMessage, UnregisterClassW, HICON, IDI_APPLICATION, MF_CHECKED,
    MF_GRAYED, MF_SEPARATOR, MF_STRING, MSG, TPM_RETURNCMD, TPM_RIGHTBUTTON, WM_APP, WM_CLOSE,
    WM_ENDSESSION, WM_LBUTTONUP, WM_RBUTTONUP, WM_TIMER, WNDCLASSEXW,
};

const WM_CALLBACK: u32 = WM_APP + 1;
const WM_STATE_UPDATED: u32 = WM_APP + 2;
const WM_ENSURE_TRAY: u32 = WM_APP + 3;
const TIMER_RETRY_ID: usize = 1;
const TIMER_RETRY_MS: u32 = 2000;

const CMD_STATUS: usize = 1;
const CMD_TOGGLE: usize = 2;
const CMD_STARTUP: usize = 3;
const CMD_EXIT: usize = 4;

static TRAY_PTR: AtomicUsize = AtomicUsize::new(0);

#[derive(Copy, Clone, Debug, Eq, PartialEq)]
pub enum TrayCommand {
    ToggleEnabled,
    ToggleStartup,
    Exit,
}

struct Snapshot {
    tooltip: String,
    status_line: String,
    enabled: bool,
    start_with_windows: bool,
}

struct TrayShared {
    hwnd_raw: usize,
    hicon_raw: usize,
    owns_icon: bool,
    taskbar_created_msg: u32,
    retry_count: AtomicUsize,
    retry_active: AtomicBool,
    icon_added: AtomicBool,
    disposed: AtomicBool,
    snapshot: Mutex<Snapshot>,
    query_startup: Box<dyn Fn() -> bool + Send + Sync>,
    on_command: Box<dyn Fn(TrayCommand) + Send + Sync>,
}

impl TrayShared {
    fn hwnd(&self) -> HWND {
        HWND(self.hwnd_raw as *mut c_void)
    }

    fn hicon(&self) -> HICON {
        HICON(self.hicon_raw as *mut c_void)
    }
}

#[derive(Clone)]
pub struct TrayHandle {
    shared: Arc<TrayShared>,
}

impl TrayHandle {
    pub fn update_status(&self, state: &CoordinatorState, enabled: bool, start_with_windows: bool) {
        if self.shared.disposed.load(Ordering::Relaxed) {
            return;
        }

        let tip = format_tooltip(state.current_track.as_ref());
        let status_text = format_status_line(state);

        let should_post = {
            let Ok(mut snap) = self.shared.snapshot.lock() else {
                return;
            };
            let changed = snap.tooltip != tip;
            snap.enabled = enabled;
            snap.start_with_windows = start_with_windows;
            snap.status_line = status_text;
            snap.tooltip = tip;
            changed || !self.shared.icon_added.load(Ordering::Relaxed)
        };

        if should_post && self.shared.hwnd_raw != 0 {
            unsafe {
                let _ = PostMessageW(self.shared.hwnd(), WM_STATE_UPDATED, WPARAM(0), LPARAM(0));
            }
        }
    }

    pub fn ensure_tray_icon(&self) {
        if !self.shared.disposed.load(Ordering::Relaxed) && self.shared.hwnd_raw != 0 {
            unsafe {
                let _ = PostMessageW(self.shared.hwnd(), WM_ENSURE_TRAY, WPARAM(0), LPARAM(0));
            }
        }
    }

    pub fn request_quit(&self) {
        if self.shared.hwnd_raw != 0 {
            unsafe {
                let _ = PostMessageW(self.shared.hwnd(), WM_CLOSE, WPARAM(0), LPARAM(0));
            }
        }
    }
}

pub fn format_tooltip(track: Option<&TrackInfo>) -> String {
    let raw = match track {
        Some(t) if t.has_track() && t.is_playing => {
            if t.artist.trim().is_empty() {
                format!("AppleMusicDC: {}", t.title)
            } else {
                format!("AppleMusicDC: {} - {}", t.title, t.artist)
            }
        }
        _ => return "AppleMusicDC".to_string(),
    };
    truncate_utf16_with_ellipsis(&raw, 127)
}

pub fn format_status_line(state: &CoordinatorState) -> String {
    let raw = match &state.current_track {
        Some(t) if t.has_track() && t.is_playing => {
            if t.artist.trim().is_empty() {
                format!("Çalıyor: {}", t.title)
            } else {
                format!("Çalıyor: {} - {}", t.title, t.artist)
            }
        }
        _ => format!("Discord: {}", state.discord_status),
    };
    truncate_utf16_with_ellipsis(&raw, 64)
}

fn truncate_utf16_with_ellipsis(text: &str, max_units: usize) -> String {
    let total_units: usize = text.chars().map(char::len_utf16).sum();
    if total_units <= max_units {
        return text.to_string();
    }

    let limit = max_units.saturating_sub(1);
    let mut out = String::new();
    let mut units = 0usize;
    for ch in text.chars() {
        let w = ch.len_utf16();
        if units + w > limit {
            break;
        }
        out.push(ch);
        units += w;
    }
    out.push('…');
    out
}

pub struct TrayIconManager {
    class_atom: u16,
    shared: Arc<TrayShared>,
}

impl TrayIconManager {
    pub fn new(
        initial_enabled: bool,
        initial_start_with_windows: bool,
        query_startup: impl Fn() -> bool + Send + Sync + 'static,
        on_command: impl Fn(TrayCommand) + Send + Sync + 'static,
    ) -> Option<Self> {
        unsafe {
            let hinstance = GetModuleHandleW(None).ok()?;
            let class_name = w!("AppleMusicDC_TrayWnd");

            let wc = WNDCLASSEXW {
                cbSize: std::mem::size_of::<WNDCLASSEXW>() as u32,
                lpfnWndProc: Some(wnd_proc),
                hInstance: hinstance.into(),
                lpszClassName: class_name,
                ..Default::default()
            };

            let class_atom = RegisterClassExW(&wc);
            let hwnd = CreateWindowExW(
                Default::default(),
                class_name,
                w!("AppleMusicDC_Tray"),
                Default::default(),
                0,
                0,
                0,
                0,
                None,
                None,
                hinstance,
                None,
            )
            .ok()?;

            let (hicon, owns_icon) = load_app_icon();
            let taskbar_created_msg = RegisterWindowMessageW(w!("TaskbarCreated"));

            let shared = Arc::new(TrayShared {
                hwnd_raw: hwnd.0 as usize,
                hicon_raw: hicon.0 as usize,
                owns_icon,
                taskbar_created_msg,
                retry_count: AtomicUsize::new(0),
                retry_active: AtomicBool::new(false),
                icon_added: AtomicBool::new(false),
                disposed: AtomicBool::new(false),
                snapshot: Mutex::new(Snapshot {
                    tooltip: "AppleMusicDC".to_string(),
                    status_line: "Discord: Bağlanıyor...".to_string(),
                    enabled: initial_enabled,
                    start_with_windows: initial_start_with_windows,
                }),
                query_startup: Box::new(query_startup),
                on_command: Box::new(on_command),
            });

            TRAY_PTR.store(Arc::as_ptr(&shared) as usize, Ordering::SeqCst);

            if !add_tray_icon(&shared) {
                schedule_add_retry(&shared);
            }

            Some(Self { class_atom, shared })
        }
    }

    pub fn handle(&self) -> TrayHandle {
        TrayHandle {
            shared: Arc::clone(&self.shared),
        }
    }

    pub fn run_message_loop(&self) {
        unsafe {
            let mut msg = MSG::default();
            while GetMessageW(&mut msg, HWND::default(), 0, 0).as_bool() {
                let _ = TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
        }
    }
}

impl Drop for TrayIconManager {
    fn drop(&mut self) {
        self.shared.disposed.store(true, Ordering::SeqCst);
        stop_add_retry(&self.shared);

        if self.shared.hwnd_raw != 0 {
            let data = create_notify_data(&self.shared, NOTIFY_ICON_DATA_FLAGS(0));
            unsafe {
                let _ = Shell_NotifyIconW(NIM_DELETE, &data);
                let _ = DestroyWindow(self.shared.hwnd());
            }
        }

        TRAY_PTR.store(0, Ordering::SeqCst);

        if self.class_atom != 0 {
            unsafe {
                if let Ok(hinst) = GetModuleHandleW(None) {
                    let _ = UnregisterClassW(w!("AppleMusicDC_TrayWnd"), hinst);
                }
            }
        }

        if self.shared.owns_icon && self.shared.hicon_raw != 0 {
            unsafe {
                let _ = DestroyIcon(self.shared.hicon());
            }
        }
    }
}

unsafe extern "system" fn wnd_proc(
    hwnd: HWND,
    msg: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    let ptr = TRAY_PTR.load(Ordering::SeqCst) as *const TrayShared;
    if !ptr.is_null() {
        let shared = &*ptr;

        if shared.taskbar_created_msg != 0 && msg == shared.taskbar_created_msg {
            shared.icon_added.store(false, Ordering::Relaxed);
            if !add_tray_icon(shared) {
                schedule_add_retry(shared);
            }
            return LRESULT(0);
        }

        if msg == WM_ENSURE_TRAY {
            if !shared.disposed.load(Ordering::Relaxed)
                && !shared.icon_added.load(Ordering::Relaxed)
                && !add_tray_icon(shared)
            {
                schedule_add_retry(shared);
            }
            return LRESULT(0);
        }

        if msg == WM_STATE_UPDATED {
            if !shared.disposed.load(Ordering::Relaxed) {
                if !shared.icon_added.load(Ordering::Relaxed) {
                    if !add_tray_icon(shared) {
                        schedule_add_retry(shared);
                    }
                } else {
                    let data = create_notify_data(shared, NIF_TIP);
                    if !Shell_NotifyIconW(NIM_MODIFY, &data).as_bool() {
                        shared.icon_added.store(false, Ordering::Relaxed);
                        if !add_tray_icon(shared) {
                            schedule_add_retry(shared);
                        }
                    }
                }
            }
            return LRESULT(0);
        }

        if msg == WM_TIMER && wparam.0 == TIMER_RETRY_ID {
            let tries = shared.retry_count.fetch_add(1, Ordering::Relaxed) + 1;
            if shared.disposed.load(Ordering::Relaxed) || add_tray_icon(shared) || tries >= 60 {
                stop_add_retry(shared);
            }
            return LRESULT(0);
        }

        if msg == WM_CALLBACK {
            let mouse_msg = (lparam.0 & 0xFFFF) as u32;
            if mouse_msg == WM_RBUTTONUP || mouse_msg == WM_LBUTTONUP {
                show_context_menu(shared, hwnd);
                return LRESULT(0);
            }
        }

        if msg == WM_CLOSE {
            PostQuitMessage(0);
            return LRESULT(0);
        }

        if msg == WM_ENDSESSION && wparam.0 != 0 {
            PostQuitMessage(0);
            return LRESULT(0);
        }
    }

    DefWindowProcW(hwnd, msg, wparam, lparam)
}

fn add_tray_icon(shared: &TrayShared) -> bool {
    if shared.disposed.load(Ordering::Relaxed) || shared.hwnd_raw == 0 {
        return false;
    }
    let data = create_notify_data(shared, NIF_MESSAGE | NIF_ICON | NIF_TIP);
    unsafe {
        if Shell_NotifyIconW(NIM_ADD, &data).as_bool() {
            shared.icon_added.store(true, Ordering::Relaxed);
            stop_add_retry(shared);
            return true;
        }
    }
    false
}

fn schedule_add_retry(shared: &TrayShared) {
    if shared.disposed.load(Ordering::Relaxed)
        || shared.retry_active.load(Ordering::Relaxed)
        || shared.hwnd_raw == 0
    {
        return;
    }
    shared.retry_count.store(0, Ordering::Relaxed);
    unsafe {
        if SetTimer(shared.hwnd(), TIMER_RETRY_ID, TIMER_RETRY_MS, None) != 0 {
            shared.retry_active.store(true, Ordering::Relaxed);
        }
    }
}

fn stop_add_retry(shared: &TrayShared) {
    if shared.retry_active.swap(false, Ordering::SeqCst) && shared.hwnd_raw != 0 {
        unsafe {
            let _ = KillTimer(shared.hwnd(), TIMER_RETRY_ID);
        }
    }
}

fn create_notify_data(shared: &TrayShared, flags: NOTIFY_ICON_DATA_FLAGS) -> NOTIFYICONDATAW {
    let tip = shared
        .snapshot
        .lock()
        .map(|s| s.tooltip.clone())
        .unwrap_or_else(|_| "AppleMusicDC".to_string());

    let mut data = NOTIFYICONDATAW {
        cbSize: std::mem::size_of::<NOTIFYICONDATAW>() as u32,
        hWnd: shared.hwnd(),
        uID: 1,
        uFlags: flags,
        uCallbackMessage: WM_CALLBACK,
        hIcon: shared.hicon(),
        ..Default::default()
    };

    let utf16: Vec<u16> = tip.encode_utf16().collect();
    let mut copy_len = utf16.len().min(data.szTip.len().saturating_sub(1));
    if copy_len > 0 && (0xD800..=0xDBFF).contains(&utf16[copy_len - 1]) {
        copy_len -= 1;
    }
    data.szTip[..copy_len].copy_from_slice(&utf16[..copy_len]);
    data
}

fn show_context_menu(shared: &TrayShared, hwnd: HWND) {
    if shared.disposed.load(Ordering::Relaxed) {
        return;
    }

    let live_startup = (shared.query_startup)();
    let (status_line, enabled, start_with_windows) = match shared.snapshot.lock() {
        Ok(mut s) => {
            s.start_with_windows = live_startup;
            (s.status_line.clone(), s.enabled, s.start_with_windows)
        }
        Err(_) => return,
    };

    unsafe {
        let Ok(menu) = CreatePopupMenu() else {
            return;
        };

        let status_w: Vec<u16> = status_line.encode_utf16().chain(std::iter::once(0)).collect();
        let _ = AppendMenuW(
            menu,
            MF_STRING | MF_GRAYED,
            CMD_STATUS,
            PCWSTR(status_w.as_ptr()),
        );
        let _ = AppendMenuW(menu, MF_SEPARATOR, 0, PCWSTR::null());

        let toggle_flags = if enabled {
            MF_STRING | MF_CHECKED
        } else {
            MF_STRING
        };
        let _ = AppendMenuW(menu, toggle_flags, CMD_TOGGLE, w!("Discord'da göster"));

        let startup_flags = if start_with_windows {
            MF_STRING | MF_CHECKED
        } else {
            MF_STRING
        };
        let _ = AppendMenuW(
            menu,
            startup_flags,
            CMD_STARTUP,
            w!("Windows açılışında başlat"),
        );

        let _ = AppendMenuW(menu, MF_SEPARATOR, 0, PCWSTR::null());
        let _ = AppendMenuW(menu, MF_STRING, CMD_EXIT, w!("Çıkış"));

        let mut pt = POINT::default();
        let _ = GetCursorPos(&mut pt);
        let _ = SetForegroundWindow(hwnd);

        let cmd = TrackPopupMenuEx(
            menu,
            (TPM_RIGHTBUTTON | TPM_RETURNCMD).0,
            pt.x,
            pt.y,
            hwnd,
            None,
        );
        let _ = PostMessageW(hwnd, 0, WPARAM(0), LPARAM(0));
        let _ = DestroyMenu(menu);

        match cmd.0 as usize {
            CMD_TOGGLE => (shared.on_command)(TrayCommand::ToggleEnabled),
            CMD_STARTUP => (shared.on_command)(TrayCommand::ToggleStartup),
            CMD_EXIT => (shared.on_command)(TrayCommand::Exit),
            _ => {}
        }
    }
}

fn load_app_icon() -> (HICON, bool) {
    if let Ok(exe) = std::env::current_exe() {
        let exe_w: Vec<u16> = exe
            .to_string_lossy()
            .encode_utf16()
            .chain(std::iter::once(0))
            .collect();
        let mut small = [HICON::default(); 1];
        let count = unsafe {
            ExtractIconExW(
                PCWSTR(exe_w.as_ptr()),
                0,
                None,
                Some(small.as_mut_ptr()),
                1,
            )
        };
        if count > 0 && small[0] != HICON::default() {
            return (small[0], true);
        }
    }

    let fallback = unsafe { LoadIconW(None, IDI_APPLICATION).unwrap_or_default() };
    (fallback, false)
}

#[cfg(test)]
mod tests {
    use super::{format_status_line, format_tooltip};
    use crate::models::{CoordinatorState, TrackInfo};
    use std::time::Instant;

    fn playing_track(title: &str, artist: &str) -> TrackInfo {
        TrackInfo {
            title: title.to_string(),
            artist: artist.to_string(),
            album: String::new(),
            is_playing: true,
            position_secs: 0.0,
            duration_secs: 180.0,
            has_real_timeline: true,
            captured_at: Instant::now(),
            artwork_url: None,
        }
    }

    #[test]
    fn formats_tooltip_without_dangling_separator_and_respects_surrogates() {
        assert_eq!(format_tooltip(None), "AppleMusicDC");

        let mut paused = playing_track("Karma", "Tarkan");
        paused.is_playing = false;
        assert_eq!(format_tooltip(Some(&paused)), "AppleMusicDC");

        assert_eq!(
            format_tooltip(Some(&playing_track("Karma", ""))),
            "AppleMusicDC: Karma"
        );
        assert_eq!(
            format_tooltip(Some(&playing_track("Karma", "Tarkan"))),
            "AppleMusicDC: Karma - Tarkan"
        );

        let emoji_title = format!("{}\u{1F525}extra", "a".repeat(111));
        let tip = format_tooltip(Some(&playing_track(&emoji_title, "")));
        assert_eq!(tip.encode_utf16().count(), 126);
        assert!(tip.ends_with('…'));
    }

    #[test]
    fn formats_status_line_cleanly() {
        let state_empty_artist = CoordinatorState {
            current_track: Some(playing_track("Karma", "")),
            discord_status: "Ok".to_string(),
        };
        assert_eq!(format_status_line(&state_empty_artist), "Çalıyor: Karma");

        let state_waiting = CoordinatorState {
            current_track: None,
            discord_status: "Discord bekleniyor".to_string(),
        };
        assert_eq!(
            format_status_line(&state_waiting),
            "Discord: Discord bekleniyor"
        );
    }
}
