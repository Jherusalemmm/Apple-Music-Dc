use crate::models::TrackInfo;
use serde::Serialize;
use serde_json::Value;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{SystemTime, UNIX_EPOCH};
use windows::core::PCWSTR;
use windows::Win32::Foundation::{
    CloseHandle, GetLastError, ERROR_IO_PENDING, HANDLE, INVALID_HANDLE_VALUE, WAIT_OBJECT_0,
};
use windows::Win32::Storage::FileSystem::{
    CreateFileW, FindClose, FindFirstFileW, FindNextFileW, ReadFile, WriteFile,
    FILE_FLAG_OVERLAPPED, FILE_SHARE_READ, FILE_SHARE_WRITE, OPEN_EXISTING, WIN32_FIND_DATAW,
};
use windows::Win32::System::Threading::{
    CreateEventW, SetEvent, WaitForMultipleObjects, INFINITE,
};
use windows::Win32::System::IO::{CancelIoEx, GetOverlappedResult, OVERLAPPED};

const CLIENT_ID: &str = "1582104036545396788";
const OP_HANDSHAKE: u32 = 0;
const OP_FRAME: u32 = 1;
const OP_CLOSE: u32 = 2;
const OP_PING: u32 = 3;
const OP_PONG: u32 = 4;

static NONCE_COUNTER: AtomicU64 = AtomicU64::new(1);

struct PipeConn {
    id: u64,
    handle: HANDLE,
    stop_event: HANDLE,
}

unsafe impl Send for PipeConn {}

impl PipeConn {
    fn close(self) {
        unsafe {
            let _ = SetEvent(self.stop_event);
            let _ = CancelIoEx(self.handle, None);
            let _ = CloseHandle(self.handle);
            let _ = CloseHandle(self.stop_event);
        }
    }
}

struct IpcState {
    conn: Option<PipeConn>,
    next_id: u64,
    last_status: String,
}

pub struct DiscordIpcClient {
    inner: Arc<Mutex<IpcState>>,
    write_lock: Arc<Mutex<()>>,
}

#[derive(Serialize)]
struct HandshakePayload<'a> {
    v: u32,
    client_id: &'a str,
}

#[derive(Serialize)]
struct Timestamps {
    start: i64,
    end: i64,
}

#[derive(Serialize)]
struct Assets<'a> {
    large_image: &'a str,
    large_text: &'a str,
}

#[derive(Serialize)]
struct Activity<'a> {
    #[serde(rename = "type")]
    kind: u32,
    details: &'a str,
    state: &'a str,
    #[serde(skip_serializing_if = "Option::is_none")]
    timestamps: Option<Timestamps>,
    #[serde(skip_serializing_if = "Option::is_none")]
    assets: Option<Assets<'a>>,
}

#[derive(Serialize)]
struct SetActivityArgs<'a> {
    pid: u32,
    activity: Option<Activity<'a>>,
}

#[derive(Serialize)]
struct SetActivityPayload<'a> {
    cmd: &'a str,
    args: SetActivityArgs<'a>,
    nonce: String,
}

#[derive(Serialize)]
struct EmptyPayload {}

impl DiscordIpcClient {
    pub fn new() -> Self {
        Self {
            inner: Arc::new(Mutex::new(IpcState {
                conn: None,
                next_id: 1,
                last_status: "Bağlı değil".to_string(),
            })),
            write_lock: Arc::new(Mutex::new(())),
        }
    }

    pub fn is_connected(&self) -> bool {
        self.inner.lock().map(|g| g.conn.is_some()).unwrap_or(false)
    }

    pub fn last_status(&self) -> String {
        self.inner
            .lock()
            .map(|g| g.last_status.clone())
            .unwrap_or_else(|_| "Hata".to_string())
    }

    pub fn connect(&self) -> bool {
        if self.is_connected() {
            return true;
        }

        self.disconnect_silent();

        let mut opened: Option<(HANDLE, HANDLE)> = None;
        for name in available_pipe_names() {
            let full = format!(r"\\.\pipe\{name}");
            if let Some(pair) = open_overlapped_pipe(&full) {
                opened = Some(pair);
                break;
            }
        }

        let Some((handle, stop_event)) = opened else {
            if let Ok(mut g) = self.inner.lock() {
                g.last_status = "Discord bekleniyor".to_string();
            }
            return false;
        };

        let handshake = HandshakePayload {
            v: 1,
            client_id: CLIENT_ID,
        };
        let Ok(handshake_bytes) = serialize_frame(OP_HANDSHAKE, &handshake) else {
            unsafe {
                let _ = CloseHandle(handle);
                let _ = CloseHandle(stop_event);
            }
            return false;
        };

        if !write_overlapped(handle, stop_event, &handshake_bytes) {
            unsafe {
                let _ = CloseHandle(handle);
                let _ = CloseHandle(stop_event);
            }
            if let Ok(mut g) = self.inner.lock() {
                g.last_status = "Bağlantı hatası".to_string();
            }
            return false;
        }

        let frame = read_frame_overlapped(handle, stop_event, Some(3000));
        let Some((op, payload)) = frame else {
            unsafe {
                let _ = CloseHandle(handle);
                let _ = CloseHandle(stop_event);
            }
            if let Ok(mut g) = self.inner.lock() {
                g.last_status = "Bağlantı reddedildi".to_string();
            }
            return false;
        };

        if op == OP_CLOSE {
            unsafe {
                let _ = CloseHandle(handle);
                let _ = CloseHandle(stop_event);
            }
            if let Ok(mut g) = self.inner.lock() {
                g.last_status = "Bağlantı reddedildi".to_string();
            }
            return false;
        }

        let status = match extract_username(&payload) {
            Some(user) => format!("Bağlandı ({user})"),
            None => "Discord'a bağlandı".to_string(),
        };

        let conn_id = {
            let mut g = match self.inner.lock() {
                Ok(g) => g,
                Err(_) => return false,
            };
            let id = g.next_id;
            g.next_id += 1;
            if let Some(old) = g.conn.take() {
                old.close();
            }
            g.conn = Some(PipeConn {
                id,
                handle,
                stop_event,
            });
            g.last_status = status;
            id
        };

        let inner_clone = Arc::clone(&self.inner);
        let write_lock_clone = Arc::clone(&self.write_lock);
        let raw_handle = handle.0 as usize;
        let raw_stop = stop_event.0 as usize;
        std::thread::spawn(move || {
            background_read_loop(
                inner_clone,
                write_lock_clone,
                conn_id,
                HANDLE(raw_handle as *mut _),
                HANDLE(raw_stop as *mut _),
            );
        });

        true
    }

    pub fn set_listening_activity(&self, track: &TrackInfo) -> bool {
        if !self.is_connected() {
            return false;
        }

        let details = clamp_discord_text(&track.title, "Bilinmeyen Şarkı");
        let state_raw = if track.artist.trim().is_empty() {
            if track.album.trim().is_empty() {
                "Apple Music"
            } else {
                &track.album
            }
        } else {
            &track.artist
        };
        let state = clamp_discord_text(state_raw, "Apple Music");

        let timestamps = if track.duration_secs > 0.0 {
            let now = SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .map(|d| d.as_secs_f64())
                .unwrap_or(0.0);
            let pos = track.estimated_position_secs();
            Some(Timestamps {
                start: (now - pos).round() as i64,
                end: (now - pos + track.duration_secs).round() as i64,
            })
        } else {
            None
        };

        let large_text_owned = clamp_discord_text(
            if track.album.trim().is_empty() {
                &track.title
            } else {
                &track.album
            },
            "Apple Music",
        );

        let assets = track.artwork_url.as_deref().and_then(|url| {
            if url.trim().is_empty() {
                None
            } else {
                Some(Assets {
                    large_image: url,
                    large_text: &large_text_owned,
                })
            }
        });

        let payload = SetActivityPayload {
            cmd: "SET_ACTIVITY",
            args: SetActivityArgs {
                pid: std::process::id(),
                activity: Some(Activity {
                    kind: 2,
                    details: &details,
                    state: &state,
                    timestamps,
                    assets,
                }),
            },
            nonce: next_nonce(),
        };

        self.send_frame_safe(OP_FRAME, &payload)
    }

    pub fn clear_activity(&self) -> bool {
        if !self.is_connected() {
            return false;
        }

        let payload = SetActivityPayload {
            cmd: "SET_ACTIVITY",
            args: SetActivityArgs {
                pid: std::process::id(),
                activity: None,
            },
            nonce: next_nonce(),
        };

        self.send_frame_safe(OP_FRAME, &payload)
    }

    pub fn disconnect(&self) {
        if let Ok(mut g) = self.inner.lock() {
            if let Some(old) = g.conn.take() {
                old.close();
            }
            g.last_status = "Bağlantı kesildi".to_string();
        }
    }

    fn disconnect_silent(&self) {
        if let Ok(mut g) = self.inner.lock() {
            if let Some(old) = g.conn.take() {
                old.close();
            }
        }
    }

    fn send_frame_safe<T: Serialize>(&self, opcode: u32, payload: &T) -> bool {
        let Ok(bytes) = serialize_frame(opcode, payload) else {
            return false;
        };

        let _write_guard = match self.write_lock.lock() {
            Ok(g) => g,
            Err(_) => return false,
        };

        let (handle, stop_event) = {
            let Ok(g) = self.inner.lock() else {
                return false;
            };
            let Some(conn) = g.conn.as_ref() else {
                return false;
            };
            (conn.handle, conn.stop_event)
        };

        if write_overlapped(handle, stop_event, &bytes) {
            return true;
        }

        if let Ok(mut g) = self.inner.lock() {
            if let Some(old) = g.conn.take() {
                old.close();
            }
            g.last_status = "Bağlantı koptu".to_string();
        }
        false
    }
}

impl Drop for DiscordIpcClient {
    fn drop(&mut self) {
        self.disconnect_silent();
    }
}

fn background_read_loop(
    inner: Arc<Mutex<IpcState>>,
    write_lock: Arc<Mutex<()>>,
    conn_id: u64,
    handle: HANDLE,
    stop_event: HANDLE,
) {
    loop {
        let Some((opcode, payload)) = read_frame_overlapped(handle, stop_event, None) else {
            mark_closed_if_current(&inner, conn_id, "Discord kapandı");
            break;
        };

        if opcode == OP_CLOSE {
            mark_closed_if_current(&inner, conn_id, "Discord kapandı");
            break;
        }

        if opcode == OP_PING {
            if let Ok(bytes) = serialize_frame(OP_PONG, &EmptyPayload {}) {
                if let Ok(_guard) = write_lock.lock() {
                    let _ = write_overlapped(handle, stop_event, &bytes);
                }
            }
        } else if opcode == OP_FRAME {
            try_capture_discord_error(&inner, conn_id, &payload);
        }
    }
}

fn mark_closed_if_current(inner: &Arc<Mutex<IpcState>>, conn_id: u64, status: &str) {
    if let Ok(mut g) = inner.lock() {
        if g.conn.as_ref().is_some_and(|c| c.id == conn_id) {
            if let Some(old) = g.conn.take() {
                old.close();
            }
            g.last_status = status.to_string();
        }
    }
}

fn try_capture_discord_error(inner: &Arc<Mutex<IpcState>>, conn_id: u64, json: &str) {
    let Ok(val) = serde_json::from_str::<Value>(json) else {
        return;
    };
    if !val
        .get("evt")
        .and_then(Value::as_str)
        .is_some_and(|e| e.eq_ignore_ascii_case("ERROR"))
    {
        return;
    }
    if let Some(msg) = val
        .get("data")
        .and_then(|d| d.get("message"))
        .and_then(Value::as_str)
    {
        if !msg.trim().is_empty() {
            if let Ok(mut g) = inner.lock() {
                if g.conn.as_ref().is_some_and(|c| c.id == conn_id) {
                    g.last_status = format!("Discord: {msg}");
                }
            }
        }
    }
}

fn extract_username(json: &str) -> Option<String> {
    let val = serde_json::from_str::<Value>(json).ok()?;
    let user = val.get("data")?.get("user")?;
    for field in ["global_name", "username"] {
        if let Some(s) = user.get(field).and_then(Value::as_str) {
            let trimmed = s.trim();
            if !trimmed.is_empty() {
                return Some(trimmed.to_string());
            }
        }
    }
    None
}

fn available_pipe_names() -> Vec<String> {
    let pattern: Vec<u16> = r"\\.\pipe\discord-ipc-*"
        .encode_utf16()
        .chain(std::iter::once(0))
        .collect();
    let mut data = WIN32_FIND_DATAW::default();
    let mut names = Vec::new();

    unsafe {
        let Ok(find_handle) = FindFirstFileW(PCWSTR(pattern.as_ptr()), &mut data) else {
            return names;
        };

        loop {
            let len = data
                .cFileName
                .iter()
                .position(|&c| c == 0)
                .unwrap_or(data.cFileName.len());
            let name = String::from_utf16_lossy(&data.cFileName[..len]);
            if !name.trim().is_empty() {
                names.push(name);
            }
            if FindNextFileW(find_handle, &mut data).is_err() {
                break;
            }
        }
        let _ = FindClose(find_handle);
    }

    names.sort();
    names
}

fn open_overlapped_pipe(path: &str) -> Option<(HANDLE, HANDLE)> {
    let path_w: Vec<u16> = path.encode_utf16().chain(std::iter::once(0)).collect();
    unsafe {
        let handle = CreateFileW(
            PCWSTR(path_w.as_ptr()),
            0xC000_0000, // GENERIC_READ | GENERIC_WRITE
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            None,
            OPEN_EXISTING,
            FILE_FLAG_OVERLAPPED,
            None,
        )
        .ok()?;
        if handle == INVALID_HANDLE_VALUE {
            return None;
        }

        let Ok(stop_event) = CreateEventW(None, true, false, PCWSTR::null()) else {
            let _ = CloseHandle(handle);
            return None;
        };

        Some((handle, stop_event))
    }
}

fn write_overlapped(handle: HANDLE, stop_event: HANDLE, data: &[u8]) -> bool {
    unsafe {
        let Ok(event) = CreateEventW(None, true, false, PCWSTR::null()) else {
            return false;
        };

        let mut offset = 0usize;
        let mut ok = true;
        while offset < data.len() {
            let mut ov = OVERLAPPED {
                hEvent: event,
                ..Default::default()
            };
            let mut written: u32 = 0;
            let res = WriteFile(
                handle,
                Some(&data[offset..]),
                Some(&mut written),
                Some(&mut ov),
            );
            if res.is_err() {
                if GetLastError() != ERROR_IO_PENDING {
                    ok = false;
                    break;
                }
                let handles = [event, stop_event];
                if WaitForMultipleObjects(&handles, false, 2000) != WAIT_OBJECT_0 {
                    let _ = CancelIoEx(handle, Some(&ov));
                    ok = false;
                    break;
                }
                if GetOverlappedResult(handle, &ov, &mut written, false).is_err() {
                    ok = false;
                    break;
                }
            }
            if written == 0 {
                ok = false;
                break;
            }
            offset += written as usize;
        }

        let _ = CloseHandle(event);
        ok
    }
}

fn read_exact_overlapped(
    handle: HANDLE,
    stop_event: HANDLE,
    buf: &mut [u8],
    timeout_ms: Option<u32>,
) -> bool {
    unsafe {
        let Ok(read_event) = CreateEventW(None, true, false, PCWSTR::null()) else {
            return false;
        };

        let mut offset = 0usize;
        let mut ok = true;
        while offset < buf.len() {
            let mut ov = OVERLAPPED {
                hEvent: read_event,
                ..Default::default()
            };
            let mut bytes_read: u32 = 0;
            let res = ReadFile(
                handle,
                Some(&mut buf[offset..]),
                Some(&mut bytes_read),
                Some(&mut ov),
            );
            if res.is_err() {
                if GetLastError() != ERROR_IO_PENDING {
                    ok = false;
                    break;
                }
                let handles = [read_event, stop_event];
                let wait = WaitForMultipleObjects(&handles, false, timeout_ms.unwrap_or(INFINITE));
                if wait != WAIT_OBJECT_0 {
                    let _ = CancelIoEx(handle, Some(&ov));
                    ok = false;
                    break;
                }
                if GetOverlappedResult(handle, &ov, &mut bytes_read, false).is_err() {
                    ok = false;
                    break;
                }
            }
            if bytes_read == 0 {
                ok = false;
                break;
            }
            offset += bytes_read as usize;
        }

        let _ = CloseHandle(read_event);
        ok
    }
}

fn read_frame_overlapped(
    handle: HANDLE,
    stop_event: HANDLE,
    timeout_ms: Option<u32>,
) -> Option<(u32, String)> {
    let mut header = [0u8; 8];
    if !read_exact_overlapped(handle, stop_event, &mut header, timeout_ms) {
        return None;
    }

    let opcode = u32::from_le_bytes(header[0..4].try_into().ok()?);
    let len = u32::from_le_bytes(header[4..8].try_into().ok()?) as usize;
    if len > 1024 * 1024 {
        return None;
    }

    let mut body = vec![0u8; len];
    if len > 0 && !read_exact_overlapped(handle, stop_event, &mut body, timeout_ms) {
        return None;
    }

    Some((opcode, String::from_utf8_lossy(&body).into_owned()))
}

pub fn serialize_frame<T: Serialize>(opcode: u32, payload: &T) -> Result<Vec<u8>, serde_json::Error> {
    let json = serde_json::to_vec(payload)?;
    let mut out = Vec::with_capacity(8 + json.len());
    out.extend_from_slice(&opcode.to_le_bytes());
    out.extend_from_slice(&(json.len() as u32).to_le_bytes());
    out.extend_from_slice(&json);
    Ok(out)
}

pub fn clamp_discord_text(text: &str, fallback: &str) -> String {
    let trimmed = text.trim();
    if trimmed.is_empty() {
        return fallback.to_string();
    }
    let utf16_len: usize = trimmed.chars().map(char::len_utf16).sum();
    if utf16_len < 2 {
        return format!("{trimmed} ");
    }
    if utf16_len > 128 {
        let mut out = String::new();
        let mut units = 0usize;
        for ch in trimmed.chars() {
            let w = ch.len_utf16();
            if units + w > 127 {
                break;
            }
            out.push(ch);
            units += w;
        }
        out.push('…');
        return out;
    }
    trimmed.to_string()
}

fn next_nonce() -> String {
    let n = NONCE_COUNTER.fetch_add(1, Ordering::Relaxed);
    let ts = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_nanos())
        .unwrap_or(0);
    format!("{ts:x}-{n:x}")
}

#[cfg(test)]
mod tests {
    use super::{clamp_discord_text, extract_username, serialize_frame, HandshakePayload};

    #[test]
    fn encodes_ipc_frame_little_endian() {
        let frame = serialize_frame(
            0,
            &HandshakePayload {
                v: 1,
                client_id: "123",
            },
        )
        .unwrap();
        let opcode = u32::from_le_bytes(frame[0..4].try_into().unwrap());
        let len = u32::from_le_bytes(frame[4..8].try_into().unwrap()) as usize;
        assert_eq!(opcode, 0);
        assert_eq!(len, frame.len() - 8);
        assert_eq!(&frame[8..], br#"{"v":1,"client_id":"123"}"#);
    }

    #[test]
    fn clamps_short_empty_and_surrogate_boundary_text() {
        assert_eq!(clamp_discord_text("", "Apple Music"), "Apple Music");
        assert_eq!(clamp_discord_text("A", "Apple Music"), "A ");
        assert_eq!(clamp_discord_text("Hello", "Apple Music"), "Hello");

        let long150 = "x".repeat(150);
        let clamped = clamp_discord_text(&long150, "Fallback");
        assert_eq!(clamped.encode_utf16().count(), 128);
        assert!(clamped.ends_with('…'));

        let with_emoji = format!("{}\u{1F525}extra", "a".repeat(126));
        let clamped_emoji = clamp_discord_text(&with_emoji, "Fallback");
        assert_eq!(clamped_emoji.encode_utf16().count(), 127);
        assert!(clamped_emoji.ends_with('…'));
    }

    #[test]
    fn extract_username_falls_back_on_blank_global_name() {
        assert_eq!(
            extract_username(r#"{"data":{"user":{"global_name":"   ","username":"fallbackuser"}}}"#),
            Some("fallbackuser".to_string())
        );
        assert_eq!(
            extract_username(r#"{"data":{"user":{"global_name":"","username":"fallbackuser"}}}"#),
            Some("fallbackuser".to_string())
        );
    }
}
