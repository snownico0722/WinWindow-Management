using System.Text.Json;
using NeatWin.Core;
using NeatWin.Windows;

namespace NeatWin.App;

internal sealed class SettingsStore
{
    private static readonly Lock WriteLock = new();
    private readonly string _settingsPath;

    internal SettingsStore(string settingsPath) => _settingsPath = Path.GetFullPath(settingsPath);

    internal AutomaticLayoutMode LoadAutomaticLayoutMode()
    {
        var settings = LoadStoredSettings();
        return AutomaticLayoutPolicy.Read(settings.AutomaticLayoutMode, settings.AutoTidyEnabled);
    }

    internal void SaveAutomaticLayoutMode(AutomaticLayoutMode mode)
    {
        var savedMode = AutomaticLayoutPolicy.Read((int)mode, false);
        UpdateStoredSettings(settings =>
        {
            settings.AutomaticLayoutMode = (int)savedMode;
            settings.AutoTidyEnabled = savedMode != AutomaticLayoutMode.Off; // Older versions keep their toggle.
        });
    }

    internal TidyOptions LoadTidyOptions()
    {
        var stored = LoadStoredSettings();
        var defaults = new TidyOptions();

        return defaults with
        {
            SmartStrength = ReadEnum(stored.SmartStrength, defaults.SmartStrength),
            RescueOffscreenWindows = stored.RescueOffscreenWindows ?? defaults.RescueOffscreenWindows,
        };
    }

    internal SmartBehaviorOptions LoadSmartBehaviorOptions()
    {
        var stored = LoadStoredSettings();
        var defaults = new SmartBehaviorOptions();
        return defaults with
        {
            PreferReversibleVerticalFill = stored.PreferReversibleVerticalFill ?? defaults.PreferReversibleVerticalFill,
            RemoveVideoBlackBars = stored.RemoveVideoBlackBars ?? defaults.RemoveVideoBlackBars,
            VideoBlackBarTendency = ReadEnum(stored.VideoBlackBarTendency, defaults.VideoBlackBarTendency),
        };
    }

    internal BehaviorConfiguration LoadBehaviorConfiguration() => LoadStoredSettings().Behavior ?? new();

    internal bool SaveBehaviorConfiguration(BehaviorConfiguration behavior) =>
        UpdateStoredSettings(settings => settings.Behavior = behavior);

    internal bool UseImportedPlacement
    {
        get => LoadStoredSettings().UseImportedPlacement ?? true;
        set => UpdateStoredSettings(settings => settings.UseImportedPlacement = value);
    }

    internal bool VisualSampling
    {
        get => LoadStoredSettings().VisualSampling;
        set => UpdateStoredSettings(settings => settings.VisualSampling = value);
    }

    internal bool RecordingEnabled
    {
        get => LoadStoredSettings().RecordingEnabled;
        set => UpdateStoredSettings(settings => settings.RecordingEnabled = value);
    }

    internal bool SaveLayoutOptions(TidyOptions options, SmartBehaviorOptions behavior) =>
        UpdateStoredSettings(settings =>
        {
            settings.SmartStrength = (int)options.SmartStrength;
            settings.RescueOffscreenWindows = options.RescueOffscreenWindows;
            settings.PreferReversibleVerticalFill = behavior.PreferReversibleVerticalFill;
            settings.RemoveVideoBlackBars = behavior.RemoveVideoBlackBars;
            settings.VideoBlackBarTendency = (int)behavior.VideoBlackBarTendency;
        });

    private bool UpdateStoredSettings(Action<StoredSettings> update)
    {
        // 多个实例也要以最近保存的内容为基线，避免不同设置的更新互相覆盖。
        lock (WriteLock)
        {
            if (ReadStoredSettings() is not { } settings) return false;
            update(settings);
            WriteStoredSettings(settings);
            return true;
        }
    }

    private StoredSettings LoadStoredSettings() => ReadStoredSettings() ?? StoredSettings.CreateDefault();

    // 只有文件确实不存在才从默认值开始写。读失败时界面可以用默认值，但不能用它覆盖原文件。
    private StoredSettings? ReadStoredSettings()
    {
        try
        {
            // 读取已打开的版本，并允许使用支持共享删除的原子替换。
            using var stream = new FileStream(_settingsPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return JsonSerializer.Deserialize<StoredSettings>(reader.ReadToEnd());
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        { return StoredSettings.CreateDefault(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Trace.TraceWarning($"Layout settings unavailable: {e.Message}");
            return null;
        }
    }

    private void WriteStoredSettings(StoredSettings settings)
    {
        var directory = Path.GetDirectoryName(_settingsPath)!;
        Directory.CreateDirectory(directory);

        var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions
        {
            WriteIndented = true,
        });
        string temporary = $"{_settingsPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, json);
            try
            {
                File.Move(temporary, _settingsPath, overwrite: true);
            }
            catch (Exception ex) when (ex.HResult is unchecked((int)0x80070005) or unchecked((int)0x80070020))
            {
                // Windows 的普通覆盖重命名可能拒绝替换仍打开的目标，即使读取方允许共享删除。
                if (!NativeMethods.TryReplaceOpenFile(temporary, _settingsPath)) throw;
            }
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static TEnum ReadEnum<TEnum>(int? raw, TEnum fallback)
        where TEnum : struct, Enum
    {
        return raw is int value && Enum.IsDefined(typeof(TEnum), value)
            ? (TEnum)Enum.ToObject(typeof(TEnum), value)
            : fallback;
    }

    private sealed class StoredSettings
    {
        public bool RecordingEnabled { get; set; }
        public bool? UseImportedPlacement { get; set; }
        public BehaviorConfiguration? Behavior { get; set; }
        public bool VisualSampling { get; set; }
        public bool? AutoTidyEnabled { get; set; }
        public int? AutomaticLayoutMode { get; set; }

        public int? SmartStrength { get; set; }
        public bool? PreferReversibleVerticalFill { get; set; }
        public bool? RemoveVideoBlackBars { get; set; }
        public int? VideoBlackBarTendency { get; set; }

        public bool? RescueOffscreenWindows { get; set; }

        internal static StoredSettings CreateDefault() => new() { AutoTidyEnabled = false };
    }
}
