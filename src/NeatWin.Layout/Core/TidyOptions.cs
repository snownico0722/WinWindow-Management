namespace NeatWin.Core;

public enum SmartTidyStrength
{
    Gentle,
    Balanced,
    Assertive,
}

public sealed record TidyOptions(
    SmartTidyStrength SmartStrength = SmartTidyStrength.Balanced,
    bool RescueOffscreenWindows = true,
    int MinimumWidth = 320,
    int MinimumHeight = 220);
