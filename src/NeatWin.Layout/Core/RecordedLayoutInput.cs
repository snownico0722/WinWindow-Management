using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace NeatWin.Core;

[JsonConverter(typeof(RecordedLayoutInput.Converter))]
public sealed record RecordedLayoutInput(LayoutRoute Route, TidyOptions Options, IntentReferenceDocument? Reference,
    WindowSnapshot[] Desktop, RecordedWorkingWindow[] WorkingSet, TaskLayoutContext? Context,
    string Build, string Model)
{
    private static readonly string BuildVersion =
        typeof(RecordedLayoutInput).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    public int[]? WindowIds { get; init; }
    public BrowserLayoutEvidence[]? BrowserEvidence { get; init; }
    internal static RecordedLayoutInput Capture(LayoutRoute route, TidyOptions options, IntentReferenceDocument? reference,
        IReadOnlyList<WindowSnapshot> desktop, IReadOnlyList<VisibleWindow> visible, TaskLayoutContext? context)
    {
        var indexes = desktop.Select((window, index) => (window.Handle, index)).ToDictionary(pair => pair.Handle, pair => pair.index);
        return new(route, options, reference, desktop.ToArray(), visible.Select(v => new RecordedWorkingWindow(
            indexes[v.Window.Handle], v.VisibleArea, v.LargestVisibleFragmentArea, v.VisibleRatio,
            v.Window == desktop[indexes[v.Window.Handle]] ? null : v.Window)).ToArray(), context, BuildVersion,
            LayoutDispatch.ModelVersion);
    }

    internal IReadOnlyList<VisibleWindow> Visible() => WorkingSet.Select(w => new VisibleWindow(
        w.Window ?? Desktop[w.Index], w.VisibleArea, w.LargestFragment, w.VisibleRatio)).ToArray();

    // The app retired the old single-window and full-tiling routes. Replay uses the
    // current solver, with the recorded single-window constraint still in Context.
    private static LayoutRoute CurrentRoute(LayoutRoute route) =>
        (int)route is 1 or 3 ? LayoutRoute.Smart : route;

    internal sealed class Converter : JsonConverter<RecordedLayoutInput>
    {
        private static readonly JsonSerializerOptions Options = new()
        {
            IgnoreReadOnlyProperties = true,
            Converters = { new NativeIntegerConverter() },
            TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { IncludeRuntimeInputs } },
        };

        // 保留运行时输入，包括默认日志会省略的内部状态。探针和回放专属开关不是实际求解输入。
        private static void IncludeRuntimeInputs(JsonTypeInfo info)
        {
            string[] names = info.Type == typeof(WindowSnapshot)
                ? ["LocalRoot", "IsTransientMenu", "IsPassiveBrowserTool", "NativeUtility", "HasCaption", "IndependentFrame"]
                : info.Type == typeof(LayoutScene) ? ["SessionSize"]
                : info.Type == typeof(TaskLayoutContext)
                    ? ["InstanceUses", "AppKeys", "SolverRatings", "ShadowAxes", "ShadowTime", "AllowGestureAssist",
                        "VideoFits", "OriginSide", "IsWorkspaceObservation", "VerifiedTaskRepeat", "VerifiedTaskMembers",
                        "FirstPlacementWindow", "LocalPlacementWindow", "StandardWorkspace", "ReadingInput", "WorkspaceCause",
                        "NavigationObservedAt", "ObservedChangeEvents", "OmittedChanges", "InteractionCells", "HandoffScorePeer",
                        "MouseFeatures", "MousePhase", "MousePoint", "MouseProfile", "BehaviorHints", "ReturnAnchors", "DetachedHeights"]
                    : [];
            foreach (string name in names)
            {
                var property = info.Type.GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
                var json = info.CreateJsonPropertyInfo(property.PropertyType, name);
                json.Get = property.GetValue;
                json.Set = property.SetValue;
                if (name == "SessionSize") json.ShouldSerialize = (_, value) => value is int size && size > 0;
                if (name == "HandoffScorePeer") json.ShouldSerialize = (_, value) => value is nint peer && peer != 0;
                if (name.StartsWith("Mouse", StringComparison.Ordinal) || name is "BehaviorHints" or "ReturnAnchors" or "DetachedHeights") json.ShouldSerialize = (_, value) => value != null;
                info.Properties.Add(json);
            }
        }

        private sealed class NativeIntegerConverter : JsonConverter<nint>
        {
            public override nint Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => (nint)reader.GetInt64();
            public override void Write(Utf8JsonWriter writer, nint value, JsonSerializerOptions options) => writer.WriteNumberValue(value.ToInt64());
            public override nint ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
                nint.Parse(reader.GetString()!, System.Globalization.CultureInfo.InvariantCulture);
            public override void WriteAsPropertyName(Utf8JsonWriter writer, nint value, JsonSerializerOptions options) =>
                writer.WritePropertyName(value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        // 单独序列化载荷避免转换器递归，并使旧的 plans 记录可按原格式读取。
        public override RecordedLayoutInput? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            JsonSerializer.Deserialize<Payload>(ref reader, Options) is { } p
                ? new(CurrentRoute(p.Route), p.Options, p.Reference, p.Desktop, p.WorkingSet, p.Context, p.Build, p.Model)
                    { WindowIds = p.WindowIds, BrowserEvidence = p.BrowserEvidence } : null;

        public override void Write(Utf8JsonWriter writer, RecordedLayoutInput value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, new Payload(value.Route, value.Options, value.Reference, value.Desktop,
                value.WorkingSet, value.Context, value.Build, value.Model, value.WindowIds, value.BrowserEvidence), Options);

        private sealed record Payload(LayoutRoute Route, TidyOptions Options, IntentReferenceDocument? Reference,
            WindowSnapshot[] Desktop, RecordedWorkingWindow[] WorkingSet, TaskLayoutContext? Context, string Build, string Model,
            int[]? WindowIds, BrowserLayoutEvidence[]? BrowserEvidence);
    }
}

public sealed record BrowserLayoutEvidence(long Handle, long? NativeAgeMs, long? ExtensionAgeMs, string? ReadingSource,
    string? EditingSource, bool ExtensionViewportMatched, RectI Viewport);
public sealed record RecordedWorkingWindow(int Index, long VisibleArea, long LargestFragment, double VisibleRatio,
    WindowSnapshot? Window = null);
public sealed record LayoutDiagnostic(string Session, long Tick, DateTimeOffset Time, string Stage,
    Guid? LayoutId = null, int? Attempt = null, object? Detail = null);
public sealed record LayoutStageTiming(double? SnapshotMs, double? EvidenceMs, double? SolveMs, double? SubmitMs,
    double? BaselineMs, double? SnapshotObservationMs, long? ScheduleWaitMs)
{
    public RecordedGesturePreview? Preview { get; init; }
    public RecordedReleaseTiming? Release { get; init; }
    public RecordedEvidenceTiming? EvidenceParts { get; init; }
}
// WinEvent 自带时间使用系统步进时钟，其余区间用 Stopwatch。松手采集可能与最终快照相同，不可累加。
public sealed record RecordedReleaseTiming(long? EventToCallbackMs, double? CallbackToMessageMs,
    double MessageToCaptureMs, double CaptureMs, double AfterCaptureMs, long? QueuedToDispatchMs = null);
public sealed record RecordedEvidenceTiming(double WorkspaceMs, double IdentityMs, double PreferencesMs, double ContextMs);
public sealed record RecordedGesturePreview(string Outcome, double? QueueMs = null, double? ComputeMs = null,
    bool Reused = false, int Replaced = 0);
public sealed record RecordedWindowExecution(int Id, string? Geometry, string? Layer, int? Win32Error = null,
    RectI? Actual = null, int? ActualOrder = null, int? LayerWin32Error = null, bool? SizeLimited = null);
