using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace StudyCafe.Companion.Core;

public sealed class AppSettings
{
    public const string DefaultSupabaseUrl = "https://plwewyogjhipdazuyftq.supabase.co";
    public const string DefaultSupabaseAnonKey = "sb_publishable_lKkRKD19BqcYnzeVGbT2rw_cDP8dAlu";
    public const string DefaultWebUrl = "https://thestudycafe.vercel.app";
    public const int DefaultAuthCallbackPort = 47800;

    private const string AppName = "StudyCafeCompanion";
    private static readonly string SettingsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        AppName);
    private static readonly string SettingsFilePath = Path.Combine(SettingsDir, "settings.json");

    public string SupabaseUrl { get; set; } = DefaultSupabaseUrl;
    public string SupabaseAnonKey { get; set; } = DefaultSupabaseAnonKey;
    public string WebUrl { get; set; } = DefaultWebUrl;
    public int AuthCallbackPort { get; set; } = DefaultAuthCallbackPort;

    // Focus Reminder Settings
    public bool FocusReminderEnabled { get; set; } = true;
    public int FocusReminderInitialMinutes { get; set; } = 5;
    public int FocusReminderRepeatMinutes { get; set; } = 12;
    public int[] FocusReminderBackoffMinutes { get; set; } = [12, 20, 30];
    public int FocusReminderPreCommitMinutes { get; set; } = 10;
    public int FocusReminderBreakpointPauseSeconds { get; set; } = 6;
    public int FocusReminderBreakpointMaxWaitSeconds { get; set; } = 90;
    public int FocusReminderIdleThresholdSeconds { get; set; } = 60;

    public static string AppDataDirectory => SettingsDir;

    private static AppSettings? _current;
    public static AppSettings Current => _current ??= Load();

    public static event Action<AppSettings>? SettingsChanged;
    private static FileSystemWatcher? _watcher;
    private static DateTime _lastReload = DateTime.MinValue;

    public bool Normalize()
    {
        bool changed = false;

        if (string.IsNullOrWhiteSpace(SupabaseUrl))
        {
            SupabaseUrl = DefaultSupabaseUrl;
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(SupabaseAnonKey))
        {
            SupabaseAnonKey = DefaultSupabaseAnonKey;
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(WebUrl) || WebUrl.Contains("localhost"))
        {
            WebUrl = DefaultWebUrl;
            changed = true;
        }

        if (AuthCallbackPort <= 0 || AuthCallbackPort > 65535)
        {
            AuthCallbackPort = DefaultAuthCallbackPort;
            changed = true;
        }

        if (FocusReminderInitialMinutes <= 0)
        {
            FocusReminderInitialMinutes = 5;
            changed = true;
        }

        if (FocusReminderRepeatMinutes <= 0)
        {
            FocusReminderRepeatMinutes = 12;
            changed = true;
        }

        if (FocusReminderBackoffMinutes == null || FocusReminderBackoffMinutes.Length == 0 ||
            FocusReminderBackoffMinutes.Any(m => m <= 0))
        {
            FocusReminderBackoffMinutes = [12, 20, 30];
            changed = true;
        }

        if (FocusReminderPreCommitMinutes <= 0)
        {
            FocusReminderPreCommitMinutes = 10;
            changed = true;
        }

        if (FocusReminderBreakpointPauseSeconds < 0)
        {
            FocusReminderBreakpointPauseSeconds = 6;
            changed = true;
        }

        if (FocusReminderBreakpointMaxWaitSeconds <= 0)
        {
            FocusReminderBreakpointMaxWaitSeconds = 90;
            changed = true;
        }

        if (FocusReminderIdleThresholdSeconds <= 0)
        {
            FocusReminderIdleThresholdSeconds = 60;
            changed = true;
        }

        return changed;
    }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                var json = File.ReadAllText(SettingsFilePath);
                var settings = JsonSerializer.Deserialize<AppSettings>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    ReadCommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                });
                if (settings != null)
                {
                    if (settings.Normalize())
                    {
                        settings.Save();
                    }

                    return settings;
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to load settings: {ex.Message}");
        }

        var defaults = new AppSettings();
        defaults.Normalize();
        defaults.Save();
        return defaults;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(SettingsDir);
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsFilePath, json);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to save settings: {ex.Message}");
        }
    }

    public static void StartWatching()
    {
        try
        {
            if (_watcher != null) return;
            Directory.CreateDirectory(SettingsDir);

            _watcher = new FileSystemWatcher(SettingsDir, "settings.json")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                EnableRaisingEvents = true,
            };

            _watcher.Changed += OnSettingsFileChanged;
            _watcher.Created += OnSettingsFileChanged;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to watch settings file: {ex.Message}");
        }
    }

    private static void OnSettingsFileChanged(object sender, FileSystemEventArgs e)
    {
        if ((DateTime.UtcNow - _lastReload).TotalMilliseconds < 500) return;
        _lastReload = DateTime.UtcNow;

        Task.Delay(200).ContinueWith(_ =>
        {
            try
            {
                var newSettings = Load();
                _current = newSettings;
                SettingsChanged?.Invoke(newSettings);
            }
            catch { }
        });
    }

    public static void OpenConfigFileInEditor()
    {
        try
        {
            Directory.CreateDirectory(SettingsDir);
            Current.Normalize();
            Current.Save();

            App.Log($"OpenConfigFileInEditor: Opening {SettingsFilePath}");

            Process.Start(new ProcessStartInfo
            {
                FileName = "openwith.exe",
                Arguments = $"\"{SettingsFilePath}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            App.Log($"OpenConfigFileInEditor openwith failed ({ex.Message}), falling back to default shell handler...");
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = SettingsFilePath,
                    UseShellExecute = true,
                });
            }
            catch (Exception ex2)
            {
                App.Log($"OpenConfigFileInEditor fallback failed: {ex2.Message}");
            }
        }
    }
}

public static class AutostartHelper
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "StudyCafeCompanion";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            return key?.GetValue(ValueName) != null;
        }
        catch
        {
            return false;
        }
    }

    public static void SetEnabled(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
            if (key == null) return;

            if (enable)
            {
                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exePath))
                {
                    key.SetValue(ValueName, $"\"{exePath}\"");
                }
            }
            else
            {
                key.DeleteValue(ValueName, false);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to set autostart: {ex.Message}");
        }
    }
}
