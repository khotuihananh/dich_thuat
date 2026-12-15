using System.IO;
using System.Text.Json;
using LumiTrans.Models;
using Microsoft.Win32;

namespace LumiTrans.Services;

public sealed class SettingsService
{
    private const string RunRegistryPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string AppRegistryName = "LumiTrans";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _appDataDir;
    private readonly string _settingsPath;

    public AppSettings Current { get; private set; }

    public event Action<AppSettings>? SettingsChanged;

    public SettingsService()
    {
        _appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "LumiTrans");
        Directory.CreateDirectory(_appDataDir);
        _settingsPath = Path.Combine(_appDataDir, "settings.json");

        Current = LoadSettings();
        Current.StartWithWindows = IsStartupEnabledInRegistry();
    }

    public string TessdataUserDir
    {
        get
        {
            string dir = Path.Combine(_appDataDir, "tessdata");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    private AppSettings LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                string json = File.ReadAllText(_settingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded != null) return loaded;
            }
        }
        catch { /* fallback to defaults */ }

        return new AppSettings();
    }

    public void SaveSettings(AppSettings? updated = null)
    {
        if (updated != null)
            Current = updated;

        try
        {
            string json = JsonSerializer.Serialize(Current, JsonOptions);
            File.WriteAllText(_settingsPath, json);
        }
        catch { /* ignore transient IO lock */ }

        SettingsChanged?.Invoke(Current);
    }

    public static bool IsStartupEnabledInRegistry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: false);
            return key?.GetValue(AppRegistryName) != null;
        }
        catch
        {
            return false;
        }
    }

    public static void SetStartupWithWindows(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: true);
            if (key == null) return;

            if (enable)
            {
                string? exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    key.SetValue(AppRegistryName, $"\"{exePath}\" --minimized");
                }
            }
            else
            {
                key.DeleteValue(AppRegistryName, throwOnMissingValue: false);
            }
        }
        catch { /* ignore registry permission issues */ }
    }
}
