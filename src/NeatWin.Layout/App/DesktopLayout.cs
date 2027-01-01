using System.Windows.Threading;
using static NeatWin.App.LayoutStrings;
using NeatWin.Core;
using NeatWin.Recording;

namespace NeatWin.App;

internal sealed record LearningCoverage(int Requests, int Verified, int Corrections, int Votes, int Excluded,
    int SameChoice, int Unmatched, int Gestures, int Ambiguous, int Confirmations, int Proposals, int Applied);

internal sealed record LayoutPreferences(AutomaticLayoutMode Mode, TidyOptions Options,
    SmartBehaviorOptions Behavior, bool UseReference, bool VisualSampling = false, bool UseImportedPlacement = true);

// 独立消息线程接收窗口事件与输入采样，避免整理求解和外部窗口调用阻塞工作台。
internal sealed class DesktopLayout : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource<NeatWinApplicationContext> _ready =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal DesktopLayout(string directory, Action<string> report, Action<RecorderStatus>? recorderChanged = null,
        Action<bool>? undoChanged = null, ForegroundHistory? focus = null, Action<LayoutRunObservation>? snapshotObserver = null, Action<string, GestureEvent>? gestureObserver = null,
        Func<bool>? snapshotWantsGestures = null, Func<nint, uint, long, string, bool>? keepRunning = null,
        Action<SurfaceEvent>? surfaceObserver = null, Func<bool>? snapshotWantsSurfaces = null,
        Action<DesktopInteraction>? interactionObserver = null, Action<SolverFeedback>? feedbackObserver = null,
        Action<LayoutDiagnostic>? diagnosticObserver = null)
    {
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            try
            {
                using var context = new NeatWinApplicationContext(directory, report, recorderChanged, undoChanged, _stop.Token, focus, snapshotObserver, gestureObserver, snapshotWantsGestures, keepRunning, surfaceObserver, snapshotWantsSurfaces, interactionObserver, feedbackObserver, diagnosticObserver);
                _ready.SetResult(context);
                // Dispose the native listeners on this thread while their message windows are still alive.
                Dispatcher.PushFrame(new DispatcherFrame());
            }
            catch (Exception ex)
            {
                if (!_ready.TrySetException(ex)) report(LayoutText.Format("LayoutStopped", ex.Message));
            }
            finally { dispatcher.InvokeShutdown(); }
        }) { Name = "WinWindow desktop layout", IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    internal static bool NeedsBackgroundSession(string directory)
    {
        var settings = new SettingsStore(Path.Combine(directory, "settings.json"));
        var behavior = settings.LoadBehaviorConfiguration();
        return settings.RecordingEnabled || settings.LoadAutomaticLayoutMode() != AutomaticLayoutMode.Off ||
            behavior.Learn || behavior.Enabled is { Length: > 0 } || BrowserBridge.IsConfigured(directory);
    }

    private async Task RunAsync(Action<NeatWinApplicationContext> action)
    {
        var context = await _ready.Task.ConfigureAwait(false);
        if (!_stop.IsCancellationRequested)
            await context.DispatchAsync(() => { if (!_stop.IsCancellationRequested) action(context); }).ConfigureAwait(false);
    }

    internal Task RefreshPointerObservationAsync() => RunAsync(context => context.RefreshPointerObservation());
    internal Task ArrangeAsync() => RunAsync(context => context.RunTidy());
    internal Task UndoAsync() => RunAsync(context => context.UndoTidy());
    internal async Task<(LayoutPreferences Preferences, RecorderStatus Recorder, BehaviorSettings Behavior, LayoutScene[] Suggestions, LearningCoverage Coverage)> ReadSettingsAsync()
    {
        var context = await _ready.Task.ConfigureAwait(false);
        return await context.ReadAsync(() => (context.Preferences, context.Recorder, context.Behavior, context.Suggestions, context.Coverage)).ConfigureAwait(false);
    }
    internal Task ApplyAsync(LayoutPreferences value) => RunAsync(context => context.ApplyPreferences(value));
    internal Task SetRecordingAsync(bool value) => RunAsync(context => context.SetRecording(value));
    internal Task SetBehaviorLearningAsync(bool enabled) => RunAsync(context => context.SetBehaviorLearning(enabled));
    internal Task SetAutoEnableBehaviorAsync(bool enabled) => RunAsync(context => context.SetAutoEnableBehavior(enabled));
    internal Task SetBehaviorEnabledAsync(string id, bool enabled) => RunAsync(context => context.SetBehaviorEnabled(id, enabled));
    internal Task ImportBehaviorRulesAsync(string path) => RunAsync(context => context.ImportBehaviorRules(path));
    internal async Task<(WindowBehaviorRule[] Rules, int Skipped)> ReadBehaviorExportAsync()
    {
        var context = await _ready.Task.ConfigureAwait(false);
        return await context.ReadAsync(() => context.BehaviorExport).ConfigureAwait(false);
    }
    internal Task ExportBehaviorRulesAsync(string path, WindowBehaviorRule[] rules) =>
        RunAsync(context => context.ExportBehaviorRules(path, rules));
    internal Task ImportPlacementRulesAsync(string path) => RunAsync(context => context.ImportPlacementRules(path));
    internal Task OpenDataAsync() => RunAsync(context => context.OpenRecorderData());
    internal Task ExportAsync(string path) => RunAsync(context => context.ExportRecorderData(path));
    internal Task ClearRecordsAsync() => RunAsync(context => context.ClearRecorderData());
    internal Task ClearPersonalizationAsync() => RunAsync(context => context.ClearPersonalizationData());

    public void Dispose()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        _ = CloseAsync();
    }

    private async Task CloseAsync()
    {
        try
        {
            var context = await _ready.Task.ConfigureAwait(false);
            await context.StopAsync().ConfigureAwait(false);
        }
        // Initialization can fail, or shutdown can win the race with the message loop.
        catch (Exception) when (_stop.IsCancellationRequested) { }
    }
}
