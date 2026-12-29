using NeatWin.App;
using NeatWin.Core;

namespace NeatWin.Tests;

public sealed class AutomationSettingsTests
{
    [Fact]
    public void SettingsPreserveExistingGrantsAndRoundTripStandardMode()
    {
        var dir = Path.Combine(Path.GetTempPath(), "NeatWin-mode-test-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, "{\"AutoTidyEnabled\":true,\"AlgorithmMode\":1,\"RescueOffscreenWindows\":false}");
            var store = new SettingsStore(path);
            Assert.Equal(AutomaticLayoutMode.Standard, store.LoadAutomaticLayoutMode());
            Assert.Equal(LayoutRoute.LocalOpening, AutomaticLayoutPolicy.Route(store.LoadAutomaticLayoutMode(), LayoutTrigger.NewTaskOpening));
            foreach (var mode in Enum.GetValues<AutomaticLayoutMode>())
            {
                store.SaveAutomaticLayoutMode(mode);
                var reloaded = new SettingsStore(path);
                Assert.Equal(mode, reloaded.LoadAutomaticLayoutMode());
                Assert.True(reloaded.LoadTidyOptions().RescueOffscreenWindows);
                using var persisted = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
                Assert.False(persisted.RootElement.GetProperty("RescueOffscreenWindows").GetBoolean());
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData(null, false, AutomaticLayoutMode.Off)]
    [InlineData(null, true, AutomaticLayoutMode.Standard)]
    [InlineData(1, false, AutomaticLayoutMode.Standard)]
    [InlineData(2, false, AutomaticLayoutMode.Standard)]
    [InlineData(3, false, AutomaticLayoutMode.AutoFullAssist)]
    [InlineData(4, false, AutomaticLayoutMode.AutoFullAssist)]
    [InlineData(0, true, AutomaticLayoutMode.Off)]
    [InlineData(999, true, AutomaticLayoutMode.Off)]
    public void SettingsMigrationDoesNotSilentlyEnableAggressiveAutomation(int? mode, bool old, AutomaticLayoutMode expected) =>
        Assert.Equal(expected, AutomaticLayoutPolicy.Read(mode, old));
}
