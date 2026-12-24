use crate::models::AppSettings;
use std::fs;
use std::path::{Path, PathBuf};
use windows::core::{PCWSTR, PWSTR};
use windows::Win32::Foundation::ERROR_SUCCESS;
use windows::Win32::System::Registry::{
    RegCloseKey, RegCreateKeyExW, RegDeleteValueW, RegOpenKeyExW, RegQueryValueExW, RegSetValueExW,
    HKEY, HKEY_CURRENT_USER, KEY_READ, KEY_WRITE, REG_BINARY, REG_OPTION_NON_VOLATILE, REG_SZ,
    REG_VALUE_TYPE,
};

const RUN_KEY_PATH: &str = "Software\\Microsoft\\Windows\\CurrentVersion\\Run";
const STARTUP_APPROVED_KEY_PATH: &str =
    "Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\StartupApproved\\Run";
const APP_REG_NAME: &str = "AppleMusicDC";

pub struct SettingsService {
    file_path: PathBuf,
    manage_registry: bool,
}

impl SettingsService {
    pub fn new() -> Self {
        let base = std::env::var_os("APPDATA")
            .map(PathBuf::from)
            .unwrap_or_else(|| PathBuf::from("."));
        let dir = base.join("AppleMusicDC");
        let _ = fs::create_dir_all(&dir);
        Self {
            file_path: dir.join("settings.json"),
            manage_registry: true,
        }
    }

    #[cfg(test)]
    pub fn with_path(file_path: PathBuf) -> Self {
        Self {
            file_path,
            manage_registry: false,
        }
    }

    pub fn load(&self) -> AppSettings {
        let mut settings = fs::read_to_string(&self.file_path)
            .ok()
            .and_then(|raw| serde_json::from_str::<AppSettings>(&raw).ok())
            .unwrap_or_default();

        if self.manage_registry {
            settings.start_with_windows = sync_startup_state_on_load(true);
        }
        settings
    }

    pub fn save(&self, settings: &AppSettings, apply_startup: bool) -> bool {
        if let Some(parent) = self.file_path.parent() {
            if !parent.as_os_str().is_empty() {
                let _ = fs::create_dir_all(parent);
            }
        }

        let file_ok = if let Ok(json) = serde_json::to_string_pretty(settings) {
            let tmp_path = self.file_path.with_extension("json.tmp");
            if fs::write(&tmp_path, &json).is_ok() {
                if fs::rename(&tmp_path, &self.file_path).is_err() {
                    let _ = fs::remove_file(&tmp_path);
                    fs::write(&self.file_path, &json).is_ok()
                } else {
                    true
                }
            } else {
                let _ = fs::remove_file(&tmp_path);
                fs::write(&self.file_path, &json).is_ok()
            }
        } else {
            false
        };

        if !file_ok {
            return false;
        }

        if self.manage_registry && apply_startup {
            return apply_startup_setting(settings.start_with_windows);
        }

        true
    }

    pub fn is_startup_enabled(&self) -> bool {
        self.manage_registry && sync_startup_state_on_load(false)
    }
}

fn to_wide_null(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

fn get_current_exe_path() -> Option<PathBuf> {
    let exe = std::env::current_exe().ok()?;
    if exe.exists() {
        Some(exe)
    } else {
        None
    }
}

pub fn extract_exe_path_from_run_value(raw: &str) -> String {
    let trimmed = raw.trim();
    if let Some(rest) = trimmed.strip_prefix('"') {
        if let Some(end_quote) = rest.find('"') {
            return rest[..end_quote].to_string();
        }
    }

    if Path::new(trimmed).exists() {
        return trimmed.to_string();
    }

    let lower = trimmed.to_ascii_lowercase();
    let mut search_from = 0usize;
    while let Some(rel_idx) = lower[search_from..].find(".exe") {
        let end_idx = search_from + rel_idx + 4;
        if end_idx == trimmed.len()
            || trimmed[end_idx..].starts_with(|c: char| c.is_whitespace())
        {
            return trimmed[..end_idx].trim().to_string();
        }
        search_from = end_idx;
    }

    match trimmed.find(' ') {
        Some(idx) if idx > 0 => trimmed[..idx].to_string(),
        _ => trimmed.to_string(),
    }
}

pub fn is_canonical_run_value(raw: &str, exe_path: &str) -> bool {
    raw.trim() == format!("\"{exe_path}\"")
}

fn read_reg_string(subkey: &str, name: &str) -> Option<String> {
    let sub_w = to_wide_null(subkey);
    let name_w = to_wide_null(name);
    let mut hkey = HKEY::default();

    unsafe {
        if RegOpenKeyExW(
            HKEY_CURRENT_USER,
            PCWSTR(sub_w.as_ptr()),
            0,
            KEY_READ,
            &mut hkey,
        ) != ERROR_SUCCESS
        {
            return None;
        }

        let mut val_type = REG_VALUE_TYPE::default();
        let mut byte_len: u32 = 0;
        let res = RegQueryValueExW(
            hkey,
            PCWSTR(name_w.as_ptr()),
            None,
            Some(&mut val_type),
            None,
            Some(&mut byte_len),
        );
        if res != ERROR_SUCCESS || val_type != REG_SZ || byte_len < 2 {
            let _ = RegCloseKey(hkey);
            return None;
        }

        let mut buf = vec![0u16; (byte_len as usize).div_ceil(2)];
        let res2 = RegQueryValueExW(
            hkey,
            PCWSTR(name_w.as_ptr()),
            None,
            Some(&mut val_type),
            Some(buf.as_mut_ptr() as *mut u8),
            Some(&mut byte_len),
        );
        let _ = RegCloseKey(hkey);

        if res2 != ERROR_SUCCESS {
            return None;
        }

        let u16_len = (byte_len as usize) / 2;
        let slice = &buf[..u16_len.min(buf.len())];
        let trimmed_end = slice.iter().position(|&c| c == 0).unwrap_or(slice.len());
        Some(String::from_utf16_lossy(&slice[..trimmed_end]))
    }
}

fn read_reg_binary(subkey: &str, name: &str) -> Option<Vec<u8>> {
    let sub_w = to_wide_null(subkey);
    let name_w = to_wide_null(name);
    let mut hkey = HKEY::default();

    unsafe {
        if RegOpenKeyExW(
            HKEY_CURRENT_USER,
            PCWSTR(sub_w.as_ptr()),
            0,
            KEY_READ,
            &mut hkey,
        ) != ERROR_SUCCESS
        {
            return None;
        }

        let mut val_type = REG_VALUE_TYPE::default();
        let mut byte_len: u32 = 0;
        let res = RegQueryValueExW(
            hkey,
            PCWSTR(name_w.as_ptr()),
            None,
            Some(&mut val_type),
            None,
            Some(&mut byte_len),
        );
        if res != ERROR_SUCCESS || val_type != REG_BINARY || byte_len == 0 {
            let _ = RegCloseKey(hkey);
            return None;
        }

        let mut buf = vec![0u8; byte_len as usize];
        let res2 = RegQueryValueExW(
            hkey,
            PCWSTR(name_w.as_ptr()),
            None,
            Some(&mut val_type),
            Some(buf.as_mut_ptr()),
            Some(&mut byte_len),
        );
        let _ = RegCloseKey(hkey);

        if res2 == ERROR_SUCCESS {
            buf.truncate(byte_len as usize);
            Some(buf)
        } else {
            None
        }
    }
}

pub fn is_startup_approved_disabled(bytes: Option<&[u8]>) -> bool {
    bytes.is_some_and(|b| !b.is_empty() && b[0] != 0x02 && b[0] != 0x06)
}

fn is_startup_disabled_by_task_manager() -> bool {
    let bytes = read_reg_binary(STARTUP_APPROVED_KEY_PATH, APP_REG_NAME);
    is_startup_approved_disabled(bytes.as_deref())
}

fn sync_startup_state_on_load(repair_if_needed: bool) -> bool {
    let Some(val) = read_reg_string(RUN_KEY_PATH, APP_REG_NAME) else {
        return false;
    };
    if val.trim().is_empty() {
        return false;
    }

    if is_startup_disabled_by_task_manager() {
        return false;
    }

    let registered_path = extract_exe_path_from_run_value(&val);
    if let Some(current_exe) = get_current_exe_path() {
        let current_str = current_exe.to_string_lossy();
        let path_matches = registered_path.eq_ignore_ascii_case(&current_str);
        if !path_matches || !is_canonical_run_value(&val, &current_str) {
            if repair_if_needed {
                return apply_startup_setting(true);
            }
            return path_matches;
        }
        return true;
    }

    !registered_path.is_empty() && Path::new(&registered_path).exists()
}

fn apply_startup_setting(enable: bool) -> bool {
    let run_w = to_wide_null(RUN_KEY_PATH);
    let name_w = to_wide_null(APP_REG_NAME);
    let mut hkey = HKEY::default();

    unsafe {
        if RegCreateKeyExW(
            HKEY_CURRENT_USER,
            PCWSTR(run_w.as_ptr()),
            0,
            PWSTR::null(),
            REG_OPTION_NON_VOLATILE,
            KEY_WRITE,
            None,
            &mut hkey,
            None,
        ) != ERROR_SUCCESS
        {
            return false;
        }

        let ok = if enable {
            if let Some(exe) = get_current_exe_path() {
                let value = format!("\"{}\"", exe.to_string_lossy());
                let val_w = to_wide_null(&value);
                let byte_len = (val_w.len() * 2) as u32;
                let set_ok = RegSetValueExW(
                    hkey,
                    PCWSTR(name_w.as_ptr()),
                    0,
                    REG_SZ,
                    Some(std::slice::from_raw_parts(
                        val_w.as_ptr() as *const u8,
                        byte_len as usize,
                    )),
                ) == ERROR_SUCCESS;

                if set_ok && is_startup_disabled_by_task_manager() {
                    enable_in_startup_approved(&name_w);
                }

                set_ok && !is_startup_disabled_by_task_manager()
            } else {
                false
            }
        } else {
            let _ = RegDeleteValueW(hkey, PCWSTR(name_w.as_ptr()));
            delete_startup_approved(&name_w);
            true
        };

        let _ = RegCloseKey(hkey);
        ok
    }
}

unsafe fn enable_in_startup_approved(name_w: &[u16]) {
    let sub_w = to_wide_null(STARTUP_APPROVED_KEY_PATH);
    let mut hkey = HKEY::default();
    if RegCreateKeyExW(
        HKEY_CURRENT_USER,
        PCWSTR(sub_w.as_ptr()),
        0,
        PWSTR::null(),
        REG_OPTION_NON_VOLATILE,
        KEY_WRITE,
        None,
        &mut hkey,
        None,
    ) == ERROR_SUCCESS
    {
        let mut enabled = [0u8; 12];
        enabled[0] = 2;
        if RegSetValueExW(
            hkey,
            PCWSTR(name_w.as_ptr()),
            0,
            REG_BINARY,
            Some(&enabled),
        ) != ERROR_SUCCESS
        {
            let _ = RegDeleteValueW(hkey, PCWSTR(name_w.as_ptr()));
        }
        let _ = RegCloseKey(hkey);
    }
}

unsafe fn delete_startup_approved(name_w: &[u16]) {
    let sub_w = to_wide_null(STARTUP_APPROVED_KEY_PATH);
    let mut hkey = HKEY::default();
    if RegOpenKeyExW(
        HKEY_CURRENT_USER,
        PCWSTR(sub_w.as_ptr()),
        0,
        KEY_WRITE,
        &mut hkey,
    ) == ERROR_SUCCESS
    {
        let _ = RegDeleteValueW(hkey, PCWSTR(name_w.as_ptr()));
        let _ = RegCloseKey(hkey);
    }
}

#[cfg(test)]
mod tests {
    use super::{
        extract_exe_path_from_run_value, is_canonical_run_value, is_startup_approved_disabled,
        SettingsService,
    };
    use crate::models::AppSettings;
    use std::fs;
    use std::time::{SystemTime, UNIX_EPOCH};

    #[test]
    fn extracts_quoted_path_with_flags() {
        assert_eq!(
            extract_exe_path_from_run_value(
                r#""C:\Users\Test User\Downloads\AppleMusicDC.exe" --minimized"#
            ),
            r"C:\Users\Test User\Downloads\AppleMusicDC.exe"
        );
    }

    #[test]
    fn extracts_unquoted_paths_with_spaces_and_flags() {
        assert_eq!(
            extract_exe_path_from_run_value(
                r"C:\Program Files\AppleMusicDC\AppleMusicDC.exe --minimized"
            ),
            r"C:\Program Files\AppleMusicDC\AppleMusicDC.exe"
        );
        assert_eq!(
            extract_exe_path_from_run_value(r"C:\Tools\AppleMusicDC.exe --minimized"),
            r"C:\Tools\AppleMusicDC.exe"
        );
    }

    #[test]
    fn detects_canonical_run_value() {
        let exe = r"C:\Program Files\AppleMusicDC\AppleMusicDC.exe";
        assert!(is_canonical_run_value(
            r#""C:\Program Files\AppleMusicDC\AppleMusicDC.exe""#,
            exe
        ));
        assert!(!is_canonical_run_value(exe, exe));
        assert!(!is_canonical_run_value(
            r#""C:\Program Files\AppleMusicDC\AppleMusicDC.exe" --minimized"#,
            exe
        ));
    }

    #[test]
    fn detects_startup_approved_flags() {
        assert!(!is_startup_approved_disabled(Some(&[0x02, 0x00])));
        assert!(is_startup_approved_disabled(Some(&[0x03, 0x00])));
        assert!(!is_startup_approved_disabled(Some(&[0x06, 0x00])));
        assert!(is_startup_approved_disabled(Some(&[0x07, 0x00])));
        assert!(is_startup_approved_disabled(Some(&[0x01, 0x00])));
        assert!(is_startup_approved_disabled(Some(&[0x00, 0x00])));
        assert!(!is_startup_approved_disabled(None));
        assert!(!is_startup_approved_disabled(Some(&[])));
    }

    #[test]
    fn atomic_save_and_load_round_trip() {
        let stamp = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_nanos())
            .unwrap_or(0);
        let dir = std::env::temp_dir().join(format!("applemusicdc-rust-test-{stamp}"));
        let file = dir.join("settings.json");
        let svc = SettingsService::with_path(file.clone());

        let saved = AppSettings {
            enabled: false,
            start_with_windows: true,
            start_minimized: true,
        };
        assert!(svc.save(&saved, false));
        assert!(!file.with_extension("json.tmp").exists());

        let loaded = svc.load();
        assert!(!loaded.enabled);
        assert!(loaded.start_minimized);

        let _ = fs::remove_dir_all(&dir);
    }
}
