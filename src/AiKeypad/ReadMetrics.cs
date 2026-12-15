using System.Collections.Concurrent;
using System.Diagnostics;

namespace AiKeypad;

internal sealed class ReadMetrics
{
    internal sealed record Entry(string Source, int Rounds, double Milliseconds);
    internal sealed class Counter { internal long Ticks; internal int Count; }
    private readonly ConcurrentDictionary<string, Counter> _sources = new(StringComparer.Ordinal);
    private int _renders;
    internal int Renders => Volatile.Read(ref _renders);
    internal void Render() => Interlocked.Increment(ref _renders);
    // Startup phases: when each happened and how much processor time the whole process had used by then.
    internal sealed record Phase(string Name, double Milliseconds, double ProcessCpuMilliseconds);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly ConcurrentQueue<Phase> _phases = new();
    private readonly ConcurrentDictionary<string, bool> _marked = new(StringComparer.Ordinal);
    internal void Mark(string phase) => _phases.Enqueue(new(phase, _clock.Elapsed.TotalMilliseconds, ProcessCpu()));
    internal void MarkOnce(string phase) { if (_marked.TryAdd(phase, true)) Mark(phase); }
    internal Phase[] Phases() => _phases.ToArray();
    internal static double ProcessCpu() { using var process = Process.GetCurrentProcess(); return process.TotalProcessorTime.TotalMilliseconds; }
    internal void Register(string source) => _sources.TryAdd(source, new());
    internal Sample Track(string source) => new(_sources.GetOrAdd(source, static _ => new()), Stopwatch.GetTimestamp());
    internal Entry[] Snapshot() => _sources.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s =>
        new Entry(s.Key, Volatile.Read(ref s.Value.Count), Volatile.Read(ref s.Value.Ticks) * 1000d / Stopwatch.Frequency)).ToArray();

    internal readonly struct Sample : IDisposable
    {
        private readonly Counter _counter;
        private readonly long _start;
        internal Sample(Counter counter, long start) { _counter = counter; _start = start; }
        public void Dispose()
        {
            Interlocked.Add(ref _counter.Ticks, Stopwatch.GetTimestamp() - _start);
            Interlocked.Increment(ref _counter.Count);
        }
    }
}
