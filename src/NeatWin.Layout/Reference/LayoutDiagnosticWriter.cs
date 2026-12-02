using System.Diagnostics;
using System.Text.Json;
using NeatWin.Core;

namespace NeatWin.Reference;

// 生产者只入队，序列化、文件打开与轮换由单一后台写入者完成。导出和清空等待已入队的数据。
internal sealed class LayoutDiagnosticWriter(IntentReferenceStore store) : IDisposable
{
    private const int Capacity = 256;
    private readonly object _gate = new();
    private readonly Queue<(string Stream, object Row)> _pending = new();
    private Task? _worker;
    private bool _disposed;
    private int _dropped, _writeFailures, _written, _batches;
    private long _serializeTicks, _writeTicks;

    internal bool Enqueue(string stream, object row)
    {
        lock (_gate)
        {
            if (_disposed || _pending.Count >= Capacity) { _dropped++; return false; }
            _pending.Enqueue((stream, row));
            _worker ??= Task.Run(Write);
            return true;
        }
    }

    private async Task Write()
    {
        // 合并同一轮调度、提交与验证附近产生的记录，避免为每个阶段打开文件。
        await Task.Delay(100).ConfigureAwait(false);
        while (true)
        {
            (string Stream, object Row)[] batch;
            lock (_gate)
            {
                if (_pending.Count == 0) { _worker = null; return; }
                batch = _pending.ToArray();
                _pending.Clear();
            }
            foreach (var group in batch.GroupBy(row => row.Stream))
            {
                if (group.Key == "workspace-timing")
                {
                    try { store.SaveTiming((WorkspaceTimingProfile)group.Last().Row); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { Interlocked.Increment(ref _writeFailures); }
                    continue;
                }
                long started = Stopwatch.GetTimestamp();
                var rows = new List<string>();
                foreach (var (_, row) in group)
                {
                    try { rows.Add(JsonSerializer.Serialize(row is Func<object> materialize ? materialize() : row)); }
                    catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or InvalidCastException or ArgumentException)
                    {
                        Interlocked.Increment(ref _writeFailures);
                        Trace.TraceWarning($"Layout diagnostic row unavailable: {ex.Message}");
                    }
                }
                Interlocked.Add(ref _serializeTicks, Stopwatch.GetTimestamp() - started);
                if (rows.Count == 0) continue;
                started = Stopwatch.GetTimestamp();
                try { store.AppendDiagnosticBatch(group.Key, rows); Interlocked.Add(ref _written, rows.Count); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Interlocked.Add(ref _writeFailures, rows.Count);
                    Trace.TraceWarning($"Layout diagnostics unavailable: {ex.Message}");
                }
                finally
                {
                    Interlocked.Increment(ref _batches);
                    Interlocked.Add(ref _writeTicks, Stopwatch.GetTimestamp() - started);
                }
            }
        }
    }

    internal void Flush()
    {
        Task? worker;
        lock (_gate) worker = _worker;
        worker?.GetAwaiter().GetResult();
    }

    internal void Reset()
    {
        Flush();
        lock (_gate)
        {
            _dropped = _writeFailures = _written = _batches = 0;
            _serializeTicks = _writeTicks = 0;
        }
    }
    internal object Coverage() => new { Written = Volatile.Read(ref _written), QueueDropped = Volatile.Read(ref _dropped),
        WriteFailures = Volatile.Read(ref _writeFailures), Batches = Volatile.Read(ref _batches),
        BackgroundPrepareMs = Volatile.Read(ref _serializeTicks) * 1000d / Stopwatch.Frequency,
        BackgroundWriteMs = Volatile.Read(ref _writeTicks) * 1000d / Stopwatch.Frequency };

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        Flush();
    }
}
