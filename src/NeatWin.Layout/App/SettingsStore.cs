using System.Text.Json;
using NeatWin.Core;

namespace NeatWin.App;

internal sealed class SettingsStore
{
    private readonly string _settingsPath;

    internal SettingsStore(string settingsPath) => _settingsPath = settingsPath;

    internal AutomaticLayoutMode LoadAutomaticLayoutMode()
    {
        var settings = LoadStoredSettings();
        return AutomaticLayoutPolicy.Read(settings.AutomaticLayoutMode, settings.AutoTidyEnabled);
    }

    internal void SaveAutomaticLayoutMode(AutomaticLayoutMode mode)
    {
        if (ReadStoredSettings() is not { } settings) return;
        mode = AutomaticLayoutPolicy.Read((int)mode, false);
        settings.AutomaticLayoutMode = (int)mode;
        settings.AutoTidyEnabled = mode != AutomaticLayoutMode.Off; // Older versions keep their toggle.
        WriteStoredSettings(settings);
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

    internal bool SaveBehaviorConfiguration(BehaviorConfiguration behavior)
    {
        if (ReadStoredSettings() is not { } settings) return false;
        settings.Behavior = behavior;
        WriteStoredSettings(settings);
        return true;
    }

    internal bool UseImportedPlacement
    {
        get => LoadStoredSettings().UseImportedPlacement ?? true;
        set { if (ReadStoredSettings() is not { } settings) return; settings.UseImportedPlacement = value; WriteStoredSettings(settings); }
    }

    internal bool VisualSampling
    {
        get => LoadStoredSettings().VisualSampling;
        set { if (ReadStoredSettings() is not { } settings) return; settings.VisualSampling = value; WriteStoredSettings(settings); }
    }

    internal bool RecordingEnabled
    {
        get => LoadStoredSettings().RecordingEnabled;
        set
        {
            if (ReadStoredSettings() is not { } settings) return;
            settings.RecordingEnabled = value;
            WriteStoredSettings(settings);
        }
    }

    internal void SaveLayoutOptions(TidyOptions options, SmartBehaviorOptions behavior)
    {
        if (ReadStoredSettings() is not { } settings) return;
        settings.SmartStrength = (int)options.SmartStrength;
        settings.RescueOffscreenWindows = options.RescueOffscreenWindows;
        settings.PreferReversibleVerticalFill = behavior.PreferReversibleVerticalFill;
        settings.RemoveVideoBlackBars = behavior.RemoveVideoBlackBars;
        settings.VideoBlackBarTendency = (int)behavior.VideoBlackBarTendency;
        WriteStoredSettings(settings);
    }

    private StoredSettings LoadStoredSettings() => ReadStoredSettings() ?? StoredSettings.CreateDefault();

    // 只有文件确实不存在才从默认值开始写。读失败时界面可以用默认值，但不能用它覆盖原文件。
    private StoredSettings? ReadStoredSettings()
    {
        try
        {
            // 读取保留已打开的版本，同时允许设置线程原子替换同一路径。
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
        var temporary = _settingsPath + ".tmp";
        File.WriteAllText(temporary, json);
        File.Move(temporary, _settingsPath, overwrite: true);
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
