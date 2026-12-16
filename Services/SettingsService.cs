using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using AppleMusicDC.Models;
using Microsoft.Win32;

namespace AppleMusicDC.Services;

internal static class StartupLogger
{
    private const long MaxLogBytes = 32 * 1024;
    private static readonly Lock Sync = new();
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "AppleMusicDC",
        "startup.log");

    public static void Log(string message)
    {
        try
        {
            lock (Sync)
            {
                var dir = Path.GetDirectoryName(LogPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                if (File.Exists(LogPath) && new FileInfo(LogPath).Length > MaxLogBytes)
                    File.WriteAllText(LogPath, string.Empty, Encoding.UTF8);

                var line = $"[{DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}] {message}{Environment.NewLine}";
                File.AppendAllText(LogPath, line, Encoding.UTF8);
            }
        }
        catch { }
    }
}

public sealed class SettingsService
{
    private const string RunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupApprovedRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string AppRegistryName = "AppleMusicDC";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _filePath;
    private readonly bool _manageRegistry;

    public SettingsService()
    {
        var folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "AppleMusicDC");
        Directory.CreateDirectory(folder);
        _filePath = Path.Combine(folder, "settings.json");
        _manageRegistry = true;
    }

    internal SettingsService(string filePath)
    {
        _filePath = filePath;
        _manageRegistry = false;
    }

    public AppSettings Load()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_filePath), JsonOptions);
                if (settings is not null)
                {
                    if (_manageRegistry)
                        settings.StartWithWindows = SyncStartupStateOnLoad();
                    return settings;
                }
            }
        }
        catch (Exception ex)
        {
            if (_manageRegistry)
                StartupLogger.Log($"SettingsService.Load failed: {ex.Message}");
        }

        return new AppSettings { StartWithWindows = _manageRegistry && SyncStartupStateOnLoad() };
    }

    public void Save(AppSettings settings)
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tmpPath = _filePath + ".tmp";
        File.WriteAllText(tmpPath, JsonSerializer.Serialize(settings, JsonOptions), Encoding.UTF8);
        File.Move(tmpPath, _filePath, overwrite: true);

        if (_manageRegistry)
            ApplyStartupSetting(settings.StartWithWindows);
    }

    private static string? GetCurrentAppExePath()
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return null;

        if (Path.GetFileName(exePath).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            return null;

        return exePath;
    }

    internal static string ExtractExePathFromRunValue(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.StartsWith('"'))
        {
            var endQuote = trimmed.IndexOf('"', 1);
            if (endQuote > 1)
                return trimmed[1..endQuote];
        }

        if (File.Exists(trimmed))
            return trimmed;

        var firstSpace = trimmed.IndexOf(' ');
        return firstSpace > 0 ? trimmed[..firstSpace] : trimmed;
    }

    internal static bool IsStartupApprovedDisabled(byte[]? bytes) =>
        bytes is { Length: > 0 } && (bytes[0] & 1) != 0;

    private static bool IsStartupDisabledByTaskManager()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupApprovedRegistryKey, false);
            if (key?.GetValue(AppRegistryName) is byte[] bytes)
                return IsStartupApprovedDisabled(bytes);
        }
        catch { }

        return false;
    }

    private static bool SyncStartupStateOnLoad()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, false);
            if (key?.GetValue(AppRegistryName) is not string val || string.IsNullOrWhiteSpace(val))
                return false;

            if (IsStartupDisabledByTaskManager())
                return false;

            var registeredPath = ExtractExePathFromRunValue(val);
            var currentExe = GetCurrentAppExePath();

            if (currentExe is not null)
            {
                if (!string.Equals(registeredPath, currentExe, StringComparison.OrdinalIgnoreCase)
                    || val.Contains("--minimized", StringComparison.OrdinalIgnoreCase))
                {
                    ApplyStartupSetting(true);
                }

                return true;
            }

            return !string.IsNullOrWhiteSpace(registeredPath) && File.Exists(registeredPath);
        }
        catch
        {
            return false;
        }
    }

    private static void ApplyStartupSetting(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunRegistryKey, true);
            if (key is null) return;

            if (enable)
            {
                var exePath = GetCurrentAppExePath();
                if (exePath is null)
                    return;

                key.SetValue(AppRegistryName, $"\"{exePath}\"");

                if (IsStartupDisabledByTaskManager())
                {
                    try
                    {
                        using var approvedKey = Registry.CurrentUser.CreateSubKey(StartupApprovedRegistryKey, true);
                        if (approvedKey is not null)
                        {
                            var enabledBytes = new byte[12];
                            enabledBytes[0] = 2;
                            approvedKey.SetValue(AppRegistryName, enabledBytes, RegistryValueKind.Binary);
                        }
                    }
                    catch
                    {
                        try
                        {
                            using var approvedKey = Registry.CurrentUser.OpenSubKey(StartupApprovedRegistryKey, true);
                            approvedKey?.DeleteValue(AppRegistryName, false);
                        }
                        catch { }
                    }
                }
            }
            else
            {
                key.DeleteValue(AppRegistryName, false);
                try
                {
                    using var approvedKey = Registry.CurrentUser.OpenSubKey(StartupApprovedRegistryKey, true);
                    approvedKey?.DeleteValue(AppRegistryName, false);
                }
                catch { }
            }
        }
        catch { }
    }
}
