namespace Radar;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

// Shared across all key types: at most one Radar path batch consumes CPU at a time.
internal static class PathWorkLimiter
{
    internal static readonly SemaphoreSlim Gate = new(1, 1);
}

internal readonly record struct ComputedPath(List<Vector2>? Points, string Reason);

/// <summary>Render-thread-owned cache with cancellable, immutable worker snapshots.</summary>
internal sealed class PathWorkCache<TKey> where TKey : notnull
{
    private readonly record struct Entry(Vector2 Target, Vector2 Origin, int Doors,
        List<Vector2>? Path, long Attempt, long Full);
    private readonly record struct Work(TKey Key, Vector2 Target, Entry Old, bool Full, float Distance);
    private sealed class Batch
    {
        public readonly List<(TKey Key, Entry Value)> Updates = new(4);
        public string Reason = "";
        public double Milliseconds;
    }

    private readonly Dictionary<TKey, Entry> entries = new();
    private readonly HashSet<TKey> seen = new();
    private List<Work> due = new();
    private CancellationTokenSource cancellation = new();
    private Task<Batch>? pending;
    private long hits, suppressedRetries, attempts, failures, canceled, lastAttempt;
    private string lastReason = "idle";
    private double lastBatchMs;
    public bool IsBusy => pending != null && !pending.IsCompleted;
    public Dictionary<TKey, List<Vector2>?> Paths { get; } = new();

    public object GetDiagnostics() => new
    {
        cached = entries.Count, busy = IsBusy, hits, suppressedRetries, attempts, failures,
        canceled, lastReason, lastBatchMs, ageMs = lastAttempt == 0 ? -1 : Environment.TickCount64 - lastAttempt,
    };

    public void Pump()
    {
        if (pending == null || !pending.IsCompleted) return;
        if (pending.IsCompletedSuccessfully)
        {
            var batch = pending.Result;
            foreach (var (key, value) in batch.Updates)
            {
                entries[key] = value;
                Paths[key] = value.Path;
                lastAttempt = value.Attempt;
                attempts++;
                if (value.Path == null) failures++;
            }
            lastBatchMs = batch.Milliseconds;
            lastReason = batch.Reason;
        }
        else
        {
            _ = pending.Exception;
            lastReason = "worker-failed";
            failures++;
        }
        pending = null;
        due.Clear();
    }

    public void Reset()
    {
        if (pending is { } task)
        {
            var previous = cancellation;
            previous.Cancel();
            _ = task.ContinueWith(t => { _ = t.Exception; previous.Dispose(); }, TaskScheduler.Default);
            cancellation = new();
            pending = null;
            due = new(); // detached task owns the previous work list
            canceled++;
        }
        lastAttempt = 0;
        lastReason = "idle";
        lastBatchMs = 0;
        entries.Clear();
        Paths.Clear();
        seen.Clear();
    }

    public void Schedule(IEnumerable<(TKey Key, Vector2 Position)> targets, Vector2 origin,
        int doors, int segments, int fullInterval,
        Func<TKey, Vector2, List<Vector2>?, int, CancellationToken, ComputedPath> compute)
    {
        Pump();
        if (pending != null) return;
        seen.Clear();
        long now = Environment.TickCount64;
        foreach (var (key, target) in targets)
        {
            if (!seen.Add(key)) continue;
            bool changed = !entries.TryGetValue(key, out var old) || old.Target != target || old.Doors != doors;
            if (changed)
            {
                // Never display an old route under a new target or through a closed door.
                Paths.Remove(key);
                entries.Remove(key);
                old = old with { Path = null };
            }
            else if (old.Path == null && now - old.Attempt < 3000 && Vector2.DistanceSquared(origin, old.Origin) < 2500)
            {
                suppressedRetries++;
                continue;
            }
            bool full = changed || now - old.Full >= Math.Max(1000, fullInterval);
            if (!full && old.Path != null && old.Origin == origin)
            {
                hits++;
                continue;
            }
            due.Add(new(key, target, old, full, Vector2.DistanceSquared(origin, target)));
        }
        foreach (var key in entries.Keys)
        {
            if (seen.Contains(key)) continue;
            entries.Remove(key);
            Paths.Remove(key);
        }
        if (due.Count != 0) pending = RunBatch(due, origin, doors, segments, compute, cancellation.Token);
    }

    private static Task<Batch> RunBatch(List<Work> jobs, Vector2 origin, int doors, int segments,
        Func<TKey, Vector2, List<Vector2>?, int, CancellationToken, ComputedPath> compute, CancellationToken token)
        => Task.Run(async () =>
        {
            await PathWorkLimiter.Gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                // Oldest attempted first prevents distant targets starving behind nearby ones.
                jobs.Sort(static (a, b) => a.Old.Attempt != b.Old.Attempt
                    ? a.Old.Attempt.CompareTo(b.Old.Attempt) : a.Distance.CompareTo(b.Distance));
                var batch = new Batch();
                long start = Stopwatch.GetTimestamp();
                foreach (var job in jobs)
                {
                    token.ThrowIfCancellationRequested();
                    long now = Environment.TickCount64;
                    var result = compute(job.Key, job.Target, job.Old.Path, job.Full ? 0 : segments, token);
                    batch.Updates.Add((job.Key, new(job.Target, origin, doors, result.Points, now, job.Full ? now : job.Old.Full)));
                    batch.Reason = result.Reason;
                    batch.Milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    if (batch.Updates.Count >= 4 || batch.Milliseconds >= 40) break;
                }
                return batch;
            }
            finally { PathWorkLimiter.Gate.Release(); }
        }, token);
}
