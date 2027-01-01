using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;

namespace WinWindow;

internal sealed class StateStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, IncludeFields = true };
    public string DirectoryPath { get; }
    public Preferences Preferences { get; }
    public string LoadWarning { get; private set; } = "";
    public event Action<string>? Error;
    private readonly DispatcherTimer _saveTimer;
    private bool _settingsReadBlocked, _recoveryReadBlocked;

    public static bool RequestAdministratorOnLaunch(string directory)
    {
        // Leave invalid or momentarily locked settings for the running instance to recover and report.
        try { return ReadJson<Preferences>(Path.Combine(directory, "settings.json"))?.RunAsAdministrator ?? true; }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return true; }
    }

    public StateStore(string directory)
    {
        DirectoryPath = directory;
        Directory.CreateDirectory(directory);
        Preferences = Read<Preferences>("settings.json", protectOnLock: true) ?? new();
        Preferences.QuickOpacity = Math.Clamp(Preferences.QuickOpacity, 1, 99);
        Preferences.Rules ??= new();
        Preferences.Hotkeys ??= WinWindow.Preferences.DefaultHotkeys();
        // 旧键还原的是全部受管窗口，不是撤销最近整理。升级不把旧组合键解释成新动作。
        Preferences.Hotkeys.Remove("recover");
        foreach (var pair in WinWindow.Preferences.DefaultHotkeys()) Preferences.Hotkeys.TryAdd(pair.Key, pair.Value);
        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); SavePreferences(); };
    }

    private T? Read<T>(string name, bool protectOnLock = false)
    {
        string path = Path.Combine(DirectoryPath, name);
        try { return ReadJson<T>(path); }
        catch (JsonException)
        {
            try { PreserveInvalidFile(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (protectOnLock) _settingsReadBlocked = true;
            }
            LoadWarning = UiText.Format("InvalidSettings", name);
            return default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 文件暂时被锁或权限受阻时保留磁盘原文件，禁止后续用内存默认空配置将其覆盖。
            if (protectOnLock) _settingsReadBlocked = true;
            LoadWarning = UiText.Format("InvalidSettings", name);
            return default;
        }
    }

    private static void PreserveInvalidFile(string path) =>
        File.Move(path, $"{path}.invalid-{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}");

    private static T? ReadJson<T>(string path)
    {
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json); }
        catch (FileNotFoundException) { return default; }
        catch (DirectoryNotFoundException) { return default; }
    }

    private void Write<T>(string name, T value)
    {
        string path = Path.Combine(DirectoryPath, name);
        string temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            // 序列化和写入期间保留旧文件。独立临时文件写完才原子替换，避免并发或中断留下半截文件。
            File.WriteAllText(temp, JsonSerializer.Serialize(value, Json));
            File.Move(temp, path, true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    public List<WindowSnapshot> ReadRecovery() => TryReadRecovery() ?? [];

    internal List<WindowSnapshot>? TryReadRecovery()
    {
        string path = Path.Combine(DirectoryPath, "recovery.json");
        try
        {
            List<WindowSnapshot> snapshots;
            try { snapshots = ReadJson<List<WindowSnapshot>>(path) ?? []; }
            catch (JsonException)
            {
                // 只有坏文件已单独保存，才允许初始化新日志。暂时无法移动时继续保留原件和写保护。
                PreserveInvalidFile(path);
                LoadWarning = UiText.Format("InvalidSettings", "recovery.json");
                snapshots = [];
            }
            _recoveryReadBlocked = false;
            return snapshots;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _recoveryReadBlocked = true;
            LoadWarning = UiText.Format("InvalidSettings", "recovery.json");
            return null;
        }
    }

    // 读盘失败后的空内存视图不具备覆盖旧恢复记录的权限，即使锁已释放。
    public void WriteRecovery(IEnumerable<WindowSnapshot> snapshots)
    {
        if (_recoveryReadBlocked) throw new IOException(UiText.Format("InvalidSettings", "recovery.json"));
        Write("recovery.json", snapshots);
    }
    public void SaveSoon() { _saveTimer.Stop(); _saveTimer.Start(); }

    public void SavePreferences()
    {
        _saveTimer.Stop();
        if (_settingsReadBlocked)
        {
            Error?.Invoke(UiText.Format("InvalidSettings", "settings.json"));
            return;
        }
        try { Write("settings.json", Preferences); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Error?.Invoke(UiText.Get("SaveFailed") + e.Message); }
    }
}
