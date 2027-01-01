using System.Windows.Threading;
using System.Diagnostics;
using System.Text;
using NeatWin.Core;
using NeatWin.Recording;
using NeatWin.Reference;
using NeatWin.Windows;

namespace NeatWin.App;

internal sealed record BehaviorConfiguration(bool Learn = false, string[]? Enabled = null, bool AutoEnableNewRules = false);
internal sealed record BehaviorRuleStatus(WindowBehaviorRule Rule, bool Enabled, WindowBehaviorFit Fit, bool NeedsEvidence = false, BehaviorHistory? Evidence = null);
internal sealed record BehaviorSettings(bool Learn, BehaviorRuleStatus[] Rules, bool AutoEnableNewRules = false);

internal sealed class WindowBehaviorMonitor : IDisposable
{
    private sealed record ProcessIdentity(string App, long Started);
    private sealed record Observed(WindowSnapshot Window, BehaviorWindow Behavior, string Class);
    private sealed record Entry(WindowBehaviorRule Rule, WindowBehaviorSequence Sequence)
    {
        internal string? Key { get; } = WindowBehaviorDiscovery.PatternKey(Rule);
        internal string FitKey { get; } = Rule.FitKey;
        internal WindowBehaviorFit Initial { get; } = new(DelayMilliseconds: Rule.InitialDelay);
    }

    private readonly WindowManager _windows;
    private readonly IntentReferenceStore _store;
    private readonly SettingsStore _settings;
    private readonly RecorderSession _recorder;
    private readonly Func<bool> _busy;
    private readonly Func<bool> _automaticDismissalAllowed;
    private readonly Func<nint, uint, long, string, bool>? _keepRunning;
    private readonly ForegroundHistory _focus;
    private readonly Action<string, object?>? _diagnostic;
    private readonly Dictionary<string, BehaviorDecision?> _lastDecisions = [];
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(550) };
    private readonly Dictionary<uint, ProcessIdentity> _processes = [];
    private Dictionary<int, Observed> _previous = [];
    private Guid _currentDesktopId;
    private bool _desktopInterrupted;
    private readonly WindowBehaviorDiscovery _discovery = new();
    private readonly Dictionary<string, WindowBehaviorFit> _fits;
    private readonly Dictionary<string, WindowBehaviorRule> _candidates;
    private readonly IdleWindowReclaim _idle = new();
    private readonly Dictionary<int, long> _idleRequests = [];
    private readonly NativeMethods.WinEventProc _restoreCallback;
    private (Observed Source, nint Stamp, long Requested)? _reclaimUndo;
    private nint _restoreHook;
    private int _traceSegment;
    private long _lastTraceTick, _lastSample, _lastSaved;
    private HashSet<int> _lastNavigationSources = [];
    private bool _profileDirty;
    private readonly HashSet<string> _pendingAutoEnable = new(StringComparer.Ordinal);
    private BehaviorConfiguration _configuration;
    private Entry[] _entries;

    internal WindowBehaviorMonitor(WindowManager windows, IntentReferenceStore store, SettingsStore settings,
        RecorderSession recorder, Func<bool> busy, ForegroundHistory focus, Func<nint, uint, long, string, bool>? keepRunning,
        Func<bool> automaticDismissalAllowed, Action<string, object?>? diagnostic = null)
    {
        _windows = windows;
        _store = store;
        _settings = settings;
        _recorder = recorder;
        _busy = busy;
        _automaticDismissalAllowed = automaticDismissalAllowed;
        _keepRunning = keepRunning;
        _focus = focus; _diagnostic = diagnostic;
        _restoreCallback = (hook, _, hwnd, _, _, _, _) =>
        {
            // A user restore ends ownership, even if they minimize the window again before undo.
            if (hook == _restoreHook && _reclaimUndo is { } receipt && receipt.Source.Window.Handle == hwnd)
            {
                _idle.Used(receipt.Source.Behavior.Id, Environment.TickCount64);
                ForgetReclaimUndo();
            }
        };
        _configuration = settings.LoadBehaviorConfiguration();
        var profile = store.ReadBehaviorProfile();
        _fits = profile.Fits ?? [];
        foreach (var pair in profile.History ?? []) _discovery.History.Add(pair.Key, pair.Value);
        _candidates = (profile.Candidates ?? []).ToDictionary(rule => rule.Id);
        _entries = [];
        SyncRules();
        _timer.Tick += OnTick;
        RefreshTimer();
    }

    private bool Supported(Entry e) => !e.Rule.IsLocal ||
        e.Key != null && _discovery.History.GetValueOrDefault(e.Key)?.Supports(e.Rule.Action) == true;

    internal bool Learning => _configuration.Learn;
    internal BehaviorSettings Status => new(_configuration.Learn, _entries
        .Select(e => new BehaviorRuleStatus(e.Rule, IsEnabled(e.FitKey), Fit(e.Rule), !Supported(e),
            e.Key == null ? null : _discovery.History.GetValueOrDefault(e.Key))).ToArray(), _configuration.AutoEnableNewRules);

    // 求解不等待下一次采样，也不额外查询进程或模拟前台事件。
    internal Dictionary<nint, WindowBehaviorHint>? LayoutHints(IReadOnlyList<WindowSnapshot> desktop)
    {
        long tick = Environment.TickCount64;
        if (!_configuration.Learn || _discovery.History.Count == 0 || tick - _lastSample > 1500 ||
            desktop.FirstOrDefault(w => w.IsForeground) is not { } front) return null;
        int id = _recorder.Identity.Id(front);
        if (!_previous.TryGetValue(id, out var target) || !Independent(front) ||
            target.Window.Handle != front.Handle || target.Window.ProcessId != front.ProcessId) return null;

        Dictionary<nint, WindowBehaviorHint>? result = null;
        void Add(int source, WindowBehaviorHint hint)
        {
            if (_previous.TryGetValue(source, out var item) && desktop.Any(w => w.Handle == item.Window.Handle &&
                w.ProcessId == item.Window.ProcessId && !w.IsForeground && Independent(w) && _recorder.Identity.Id(w) == source))
                (result ??= [])[item.Window.Handle] = hint;
        }

        if (target.Behavior.Foreground)
        {
            foreach (var (source, hint) in _discovery.Hints(id)) Add(source, hint);
        }
        else if (_discovery.Preview(target.Behavior, tick, _previous.Values.Select(w => w.Behavior)) is { } preview)
            Add(preview.Source, preview.Hint);
        return result;
    }

    internal void SetLearning(bool value)
    {
        Apply(_configuration with { Learn = value });
        _lastDecisions.Clear();
        _discovery.Reset();
        if (!value) _pendingAutoEnable.Clear();
    }

    internal void SetAutoEnableNewRules(bool value)
    {
        Apply(_configuration with { AutoEnableNewRules = value });
        if (!value) _pendingAutoEnable.Clear();
    }

    internal void SetEnabled(string id, bool enabled)
    {
        var rule = _entries.FirstOrDefault(e => e.Rule.Id == id)?.Rule
            ?? throw new ArgumentException(nameof(id));
        var values = new HashSet<string>(_configuration.Enabled ?? [], StringComparer.Ordinal);
        if (enabled) values.Add(rule.FitKey);
        else values.Remove(rule.FitKey);
        Apply(_configuration with { Enabled = values.ToArray() });
        _pendingAutoEnable.Remove(rule.FitKey);
        if (enabled && Fit(rule) is { Suppressed: true } paused)
        {
            _fits[rule.FitKey] = paused with { Reopens = 0 };
            SaveProfile(Environment.TickCount64);
        }
        _entries.First(e => e.Rule.Id == id).Sequence.Reset();
    }

    internal void ImportRules(string source)
    {
        _store.ImportBehaviorRules(source);
        SyncRules();
        // Only a matching rule signature retains an existing opt-in.
        var active = _entries.Where(e => IsEnabled(e.FitKey)).Select(e => e.FitKey).ToArray();
        Apply(_configuration with { Enabled = active });
    }

    internal (WindowBehaviorRule[] Rules, int Skipped) ExportableRules() =>
        WindowBehaviorRules.PrepareExport(_entries.Select(e => (e.Rule, Fit(e.Rule), Supported(e))));

    internal void ClearLearning()
    {
        _fits.Clear();
        _candidates.Clear();
        _discovery.History.Clear();
        _pendingAutoEnable.Clear();
        _profileDirty = false;
        SyncRules();
        Apply(_configuration with { Enabled = _entries.Where(e => IsEnabled(e.FitKey)).Select(e => e.FitKey).ToArray() });
        RecordingChanged();
    }

    internal void RefreshTimer()
    {
        _timer.IsEnabled = _recorder.CanWriteDiagnostics || _configuration.Learn || _entries.Any(e => IsEnabled(e.FitKey));
        if (!_timer.IsEnabled) ResetObservation();
    }

    private void Apply(BehaviorConfiguration configuration)
    {
        if (!_settings.SaveBehaviorConfiguration(configuration))
            throw new IOException("Unable to read the existing layout settings.");
        _configuration = configuration;
        RefreshTimer();
    }

    internal void RecordingChanged()
    {
        ++_traceSegment;
        _lastTraceTick = _lastSample = 0;
        _lastNavigationSources.Clear();
        ResetObservation();
        RefreshTimer();
    }

    private void SyncRules()
    {
        var entries = _entries.ToDictionary(e => e.FitKey);
        _entries = (_store.ReadBehaviorRules().Rules ?? [])
            .Concat(_candidates.Values.Where(r => Fit(r).Visible))
            .Select(rule => new Entry(rule,
                entries.GetValueOrDefault(rule.FitKey) is { } existing && existing.Rule.DelayMilliseconds == rule.DelayMilliseconds
                    ? existing.Sequence : new(rule)))
            .ToArray();
    }

    private void Learn(IEnumerable<DiscoveredBehavior> observations)
    {
        bool promoted = false;
        _profileDirty |= _discovery.Changed;
        foreach (var sample in observations)
        {
            var rule = sample.Rule;
            if (!_candidates.ContainsKey(rule.Id) && _candidates.Count >= 48)
            {
                var discarded = _candidates.Values.FirstOrDefault(r => !Fit(r).Visible && !IsEnabled(r.FitKey));
                if (discarded is null) continue;
                _candidates.Remove(discarded.Id);
                _fits.Remove(discarded.FitKey);
            }
            _candidates[rule.Id] = rule;
            var previous = Fit(rule);
            var history = _discovery.Evidence(rule) ?? new BehaviorHistory();
            var next = history.FitLocal(previous, rule.Action, sample.DelayMilliseconds);
            _fits[rule.FitKey] = next;
            if (!previous.Visible && next.Visible)
            {
                promoted = true;
                // 自动启用只审一次。以后追加样本不能覆盖用户手动关闭的规则。
                if (_configuration.AutoEnableNewRules && rule.Action == WindowBehaviorAction.Minimize &&
                    history.Supports(rule.Action))
                    _pendingAutoEnable.Add(rule.FitKey);
            }
            _profileDirty = true;
        }
        if (promoted) SyncRules();
    }

    internal void ResetIdleHistory() => _idle.Reset();

    internal nint TryReclaim(IReadOnlyList<WindowSnapshot> snapshot, IntentLayoutPlan applied,
        TaskLayoutContext context, SmartTidyStrength strength, nint foreground, ForegroundHistory history,
        Func<WindowSnapshot, bool>? protectPointer = null)
    {
        long now = Environment.TickCount64;
        var candidate = _idle.Choose(snapshot, applied, context, strength, now, _recorder.Identity.Id, history);
        if (candidate is null || foreground == 0 || NativeWindowActivity.PointerBusy ||
            NativeMethods.GetForegroundWindow() != foreground || !DesktopActivity.Interactive()) return 0;
        NativeMethods.GetWindowThreadProcessId(foreground, out var frontPid);
        if (foreground != context.Focus?.Main && !(context.ExplicitArrange && frontPid == Environment.ProcessId)) return 0;
        var current = _windows.Capture().FirstOrDefault(w => w.Handle == candidate.Handle &&
            w.ProcessId == candidate.ProcessId && w.IsManageable && !w.IsForeground && !w.IsTopmost);
        if (current is null || protectPointer?.Invoke(current) == true || ReadProcess(current.ProcessId) is not { } process ||
            NativeMethods.IsHungAppWindow(current.Handle)) return 0;
        int id = _recorder.Identity.Id(current);
        var source = new Observed(current, new(id, process.App, process.Started, false), ClassName(current.Handle));
        var restoreHook = NativeMethods.SetWinEventHook(0x0017, 0x0017, 0, _restoreCallback,
            current.ProcessId, 0, NativeMethods.WinEventOutOfContext | NativeMethods.WinEventSkipOwnProcess);
        if (restoreHook == 0) return 0;

        AutomationGuard.Mark(current.Handle);
        var stamp = AutomationGuard.Stamp(current.Handle);
        if (stamp == 0 || !TryDismiss(source, foreground, WindowBehaviorAction.Minimize, protectPointer))
        {
            NativeMethods.UnhookWinEvent(restoreHook);
            return 0;
        }
        ForgetReclaimUndo();
        _restoreHook = restoreHook;
        _reclaimUndo = (source, stamp, now);
        _idle.Used(id, now);
        foreach (var old in _idleRequests.Where(p => now - p.Value > 5_000).Select(p => p.Key).ToArray())
            _idleRequests.Remove(old);
        _idleRequests[id] = now;
        return current.Handle;
    }

    internal void ForgetReclaimUndo()
    {
        _reclaimUndo = null;
        if (_restoreHook != 0) NativeMethods.UnhookWinEvent(_restoreHook);
        _restoreHook = 0;
    }

    internal bool UndoReclaim()
    {
        var undo = _reclaimUndo;
        ForgetReclaimUndo();
        if (undo is not { } token) return false;
        var source = token.Source;
        var hwnd = source.Window.Handle;
        if (!NativeMethods.IsWindowVisible(hwnd) || AutomationGuard.Stamp(hwnd) != token.Stamp ||
            !NativeIdentityMatches(source)) return false;
        // ShowWindowAsync requests are queued. An immediate Undo can precede the minimize.
        if (!NativeMethods.IsIconic(hwnd) && Environment.TickCount64 - token.Requested > 1000) return false;
        _idle.Used(source.Behavior.Id, Environment.TickCount64);
        return NativeMethods.ShowWindowAsync(hwnd, 4); // SW_SHOWNOACTIVATE
    }

    private bool IsEnabled(string key) => _configuration.Enabled?.Contains(key) == true;

    private WindowBehaviorFit Fit(WindowBehaviorRule rule) =>
        _fits.GetValueOrDefault(rule.FitKey) ?? new(DelayMilliseconds: rule.InitialDelay);

    private void OnTick(object? sender, EventArgs args)
    {
        try
        {
            if (!DesktopActivity.Interactive())
            {
                if (_previous.Count > 0) RecordingChanged();
                return;
            }

            var tick = Environment.TickCount64;
            var now = DateTimeOffset.UtcNow;
            var current = Capture(out var desktopId);
            // 超过四个常规采样周期视为中断。暂停或阻塞不能让旧交接直接跨过等待期。
            if (_lastSample != 0 && tick - _lastSample > 2500) RecordingChanged();
            _lastSample = tick;
            bool switchedDesktop = desktopId != Guid.Empty && desktopId != _currentDesktopId && (_currentDesktopId != Guid.Empty || _desktopInterrupted) ||
                _previous.Values.Any(old => !current.ContainsKey(old.Behavior.Id) &&
                    NativeMethods.GetWindowThreadProcessId(old.Window.Handle, out var livePid) != 0 &&
                    livePid == old.Window.ProcessId && WindowManager.IsOnInactiveVirtualDesktop(old.Window.Handle));
            if (switchedDesktop)
            {
                ++_traceSegment;
                _currentDesktopId = desktopId;
                _desktopInterrupted = desktopId == Guid.Empty;
                _discovery.Reset();
                foreach (var entry in _entries) entry.Sequence.Reset();
                // 导出新片段须重新记录所有已在场的实例，不能将相邻桌面的稀疏增量混用。
                _previous = [];
            }
            else if (desktopId != Guid.Empty && _currentDesktopId == Guid.Empty)
            {
                _currentDesktopId = desktopId;
            }
            var foreground = current.Values.FirstOrDefault(w => w.Behavior.Foreground);
            var departures = new Dictionary<int, BehaviorDeparture>();
            foreach (var (id, old) in _previous)
            {
                if (current.ContainsKey(id)) continue;
                var hwnd = old.Window.Handle;
                NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
                if (pid == old.Window.ProcessId && WindowManager.IsOnInactiveVirtualDesktop(hwnd)) continue;
                BehaviorDeparture? departure = pid != old.Window.ProcessId ? BehaviorDeparture.Closed :
                    NativeMethods.IsIconic(hwnd) ? BehaviorDeparture.Minimized :
                    !NativeMethods.IsWindowVisible(hwnd) ? BehaviorDeparture.Hidden : null;
                if (departure is { } kind) departures[id] = kind;
            }

            var automaticDepartures = departures.Keys.Where(id => _entries.Any(e => e.Sequence.IsAutomatic(id)) ||
                _idleRequests.TryGetValue(id, out var time) && tick - time <= 5_000).ToHashSet();

            var trace = _recorder.CanWriteDiagnostics ? new List<WindowBehaviorEvent>() : null;
            if (trace is not null)
            {
                foreach (var (id, previous) in _previous)
                {
                    if (current.ContainsKey(id)) continue;
                    var cause = automaticDepartures.Contains(id) ? "winwindow" : "observed";
                    var type = departures.TryGetValue(id, out var result) ? result.ToString().ToLowerInvariant() : "unavailable";
                    trace.Add(Event(previous, type, cause));
                }
                foreach (var (id, w) in current)
                    if (!_previous.ContainsKey(id)) trace.Add(Event(w, "appeared", "observed"));
                var previousForeground = _previous.Values.FirstOrDefault(w => w.Behavior.Foreground);
                if (previousForeground?.Behavior.Id != foreground?.Behavior.Id)
                {
                    if (foreground is not null) trace.Add(Event(foreground, "foreground", "observed"));
                    else if (previousForeground is not null) trace.Add(Event(previousForeground, "focus-cleared", "observed"));
                }
            }

            var handled = new HashSet<int>();
            BehaviorWindow[] observations = current.Values.Select(w => w.Behavior).ToArray();
            if (_configuration.Learn)
                Learn(_discovery.Observe(tick, now.UtcTicks, observations, departures, automaticDepartures));
            // 单条规则授权某种动作。只有完整模式授权这轮自动执行，观察和学习始终按自身开关运行。
            bool canAct = _automaticDismissalAllowed() && !_busy();
            var navigation = trace != null || canAct && _entries.Any(e => IsEnabled(e.FitKey))
                ? _focus.NavigationFor(current.Values.Select(w => w.Window).ToArray(), tick) : null;
            HashSet<int> preserved = navigation == null ? [] : current.Values
                .Where(w => navigation.ProtectsAction(w.Window.Handle, tick)).Select(w => w.Behavior.Id).ToHashSet();
            // 每次采样只查一遍当前前台匹配的已授权导入规则，避免本机规则逐条重扫、重拼键名。
            HashSet<string>? reserved = null;
            if (foreground != null && _configuration.Enabled is { Length: > 0 })
                foreach (var imported in _entries)
                    if (!imported.Rule.IsLocal && IsEnabled(imported.FitKey) && imported.Rule.MatchesTarget(foreground.Behavior.App))
                        (reserved ??= new(StringComparer.OrdinalIgnoreCase)).Add(imported.Rule.SourceApp);
            foreach (var entry in _entries)
            {
                bool enabled = IsEnabled(entry.FitKey);
                if (!enabled && !_configuration.Learn) continue;
                var previousFit = _fits.GetValueOrDefault(entry.FitKey, entry.Initial);
                bool supported = !entry.Rule.IsLocal || Supported(entry) && reserved?.Contains(entry.Rule.SourceApp) != true;
                var update = entry.Sequence.Observe(tick, now.UtcTicks, observations, departures, previousFit,
                    _configuration.Learn, enabled && canAct && supported, automaticDepartures, preserved);
                var decision = entry.Sequence.Decision;
                if (_lastDecisions.GetValueOrDefault(entry.Rule.Id) != decision)
                {
                    _lastDecisions[entry.Rule.Id] = decision;
                    _diagnostic?.Invoke("behavior-decision", new { Rule = entry.Rule.Id, Decision = decision, Enabled = enabled, CanAct = canAct, Supported = supported,
                        DelayMs = previousFit.DelayFor(entry.Rule) });
                }
                if (entry.Rule.IsLocal && update.Reopened is null) update = update with { Fit = null };
                if (update.Fit is { } fit)
                {
                    if (_configuration.Learn && update.Reopened != null) _discovery.Correct(entry.Rule);
                    _fits[entry.FitKey] = fit;
                    _diagnostic?.Invoke("behavior-fit-updated", new { Rule = entry.Rule.Id, Before = previousFit, After = fit, update.Reopened });
                    _profileDirty = true;
                }
                if (update.Reopened is not null && foreground is not null)
                    trace?.Add(Event(foreground, "reopened", "observed", entry.Rule.Id));
                if (update.Dismiss is not int id) continue;
                if (handled.Contains(id) || foreground is null || !current.TryGetValue(id, out var target))
                {
                    entry.Sequence.SubmissionFailed(id);
                    continue;
                }
                if (KeepProtects(target, entry.Rule.Action))
                {
                    entry.Sequence.SubmissionFailed(id);
                    trace?.Add(Event(target, "dismiss-skipped", "background-keep", entry.Rule.Id));
                    continue;
                }
                handled.Add(id);
                bool applied = TryDismiss(target, foreground.Window.Handle, entry.Rule.Action);
                if (!applied) entry.Sequence.SubmissionFailed(id);
                trace?.Add(Event(target, applied ? "dismiss-requested" : "dismiss-failed", "winwindow", entry.Rule.Id));
            }
            _previous = current;
            // 切换也会产生证据，合并短时间内的保存。产生新授权前仍要先确保对应档案已写入。
            if (_profileDirty && (_pendingAutoEnable.Count > 0 || tick - _lastSaved >= 10_000))
                SaveProfile(tick);
            if (_pendingAutoEnable.Count > 0)
            {
                // Publish authorization after the associated evidence can be reloaded.
                var keys = (_configuration.Enabled ?? []).Union(_pendingAutoEnable, StringComparer.Ordinal).ToArray();
                Apply(_configuration with { Enabled = keys });
                _pendingAutoEnable.Clear();
            }
            if (trace is not null && (trace.Count > 0 || tick - _lastTraceTick >= 5_000 || !_lastNavigationSources.SetEquals(preserved)))
            {
                _store.AppendBehavior(new(_recorder.SessionId, tick, now, trace.ToArray(), _traceSegment,
                    preserved.Count == 0 ? null : preserved.Order().ToArray()));
                _lastNavigationSources = preserved;
                _lastTraceTick = tick;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Trace.TraceWarning($"Window behavior observation failed: {ex.Message}");
        }

        static WindowBehaviorEvent Event(Observed w, string type, string cause, string? rule = null) =>
            new(w.Behavior.Id, w.Behavior.App, w.Behavior.ProcessStartedUtc, type, cause, rule, w.Class, w.Behavior.Independent);
    }

    private static bool Independent(WindowSnapshot window) =>
        window.Owner == 0 && window.LocalRoot == 0 && !window.IsTransientMenu && !window.IsPassiveBrowserTool;

    private Dictionary<int, Observed> Capture(out Guid desktopId)
    {
        var captured = _windows.CaptureCoalesced();
        desktopId = WindowManager.ResolveActiveVirtualDesktopId(captured);
        var windows = captured.Where(w => w.SurfaceState is not null && _recorder.IsLocalSurface?.Invoke(w) != true).ToArray();
        var active = windows.Select(window => window.ProcessId).ToHashSet();
        foreach (var pid in _processes.Keys.Where(pid => !active.Contains(pid)).ToArray())
            _processes.Remove(pid);

        var observed = new Dictionary<int, Observed>();
        foreach (var window in windows)
        {
            if (!_processes.TryGetValue(window.ProcessId, out var process))
            {
                process = ReadProcess(window.ProcessId);
                if (process is null) continue;
                _processes[window.ProcessId] = process;
            }
            var id = _recorder.Identity.Id(window);
            var windowClass = _previous.GetValueOrDefault(id)?.Class ?? ClassName(window.Handle);
            var item = new BehaviorWindow(id, process.App, process.Started, window.IsForeground, windowClass, Independent(window));
            observed[id] = new(window, item, windowClass);
        }
        return observed;
    }

    // 用户给某一扇窗开启后台保持后，过去学到的关闭习惯要让步。核对实例身份，避免句柄复用后把保护带给另一扇窗。
    private bool KeepProtects(Observed source, WindowBehaviorAction action) =>
        action == WindowBehaviorAction.Close && _keepRunning?.Invoke(source.Window.Handle, source.Window.ProcessId,
            source.Behavior.ProcessStartedUtc, source.Class) == true;

    private bool TryDismiss(Observed source, nint foreground, WindowBehaviorAction action,
        Func<WindowSnapshot, bool>? protectPointer = null)
    {
        nint hwnd = source.Window.Handle;
        if (!NativeWindowActivity.AllowsAutomaticPlacement(foreground)) return false;
        if (source.Window.IsTopmost || hwnd == foreground ||
            NativeMethods.GetForegroundWindow() != foreground ||
            !NativeMethods.IsWindowEnabled(hwnd) || !NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsIconic(hwnd))
            return false;
        if (!NativeIdentityMatches(source) ||
            (NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GwlExStyle).ToInt64() & NativeMethods.WsExTopmost) != 0 ||
            NativeMethods.GetForegroundWindow() != foreground)
            return false;
        if (KeepProtects(source, action) || protectPointer?.Invoke(source.Window) == true) return false;
        return action == WindowBehaviorAction.Close
            ? NativeMethods.PostMessage(hwnd, 0x0010, 0, 0)
            : NativeMethods.ShowWindowAsync(hwnd, 7); // SW_SHOWMINNOACTIVE
    }

    private static bool NativeIdentityMatches(Observed source)
    {
        var hwnd = source.Window.Handle;
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        return pid == source.Window.ProcessId && ReadProcess(pid) is { } process &&
            process.Started == source.Behavior.ProcessStartedUtc &&
            StringComparer.OrdinalIgnoreCase.Equals(process.App, source.Behavior.App) && ClassName(hwnd) == source.Class;
    }

    private static ProcessIdentity? ReadProcess(uint pid)
    {
        try
        {
            using var process = Process.GetProcessById((int)pid);
            var name = process.ProcessName;
            return new(name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : name + ".exe",
                process.StartTime.ToUniversalTime().Ticks);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return null; }
    }

    private static string ClassName(nint hwnd)
    {
        var text = new StringBuilder(256);
        NativeMethods.GetClassName(hwnd, text, text.Capacity);
        return text.ToString();
    }

    private void ResetObservation()
    {
        _previous.Clear();
        _currentDesktopId = Guid.Empty;
        _desktopInterrupted = false;
        _processes.Clear();
        _lastDecisions.Clear();
        _discovery.Reset();
        foreach (var entry in _entries) entry.Sequence.Reset();
    }

    private void SaveProfile(long tick)
    {
        _store.SaveBehaviorProfile(new(_fits, _candidates.Values.ToArray(), _discovery.History));
        _lastSaved = tick;
        _profileDirty = false;
    }

    public void Dispose()
    {
        if (_profileDirty)
        {
            try { SaveProfile(Environment.TickCount64); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning($"Window behavior save failed: {ex.Message}");
            }
        }
        _timer.Stop();
        _timer.Tick -= OnTick;
        ForgetReclaimUndo();
    }
}
