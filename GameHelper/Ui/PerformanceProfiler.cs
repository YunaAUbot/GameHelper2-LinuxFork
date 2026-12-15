// <copyright file="PerformanceProfiler.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>

namespace GameHelper.Ui;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

/// <summary>Measures completed overlay frames and inclusive, named scopes.</summary>
public static partial class PerformanceProfiler
{
    private const int FrameWindow = 600;
    private const int ScopeWindow = 100;
    private const int MaxScopes = 512;
    private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;
    private static readonly Lock Gate = new();
    private static readonly Frame[] Frames = new Frame[FrameWindow];
    private static readonly Dictionary<ScopeKey, ProfileData> Profiles = new();
    private static long completedFrames;
    private static long previousStart;
    private static long droppedSamples;
    private static bool resetRequested;

    // Workers may finish between frames. Only synchronous calls on the thread inside
    // GameOverlay.Render belong to the render lane, never tasks running in parallel.
    [ThreadStatic] private static long frameStart;
    [ThreadStatic] private static long frameBytes;

    public static void StartFrame()
    {
        frameBytes = GC.GetAllocatedBytesForCurrentThread();
        frameStart = Stopwatch.GetTimestamp();
    }

    public static void EndFrame()
    {
        var start = frameStart;
        if (start == 0)
        {
            return;
        }

        var end = Stopwatch.GetTimestamp();
        frameStart = 0;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - frameBytes;
        lock (Gate)
        {
            if (resetRequested)
            {
                Profiles.Clear();
                completedFrames = previousStart = droppedSamples = 0;
                resetRequested = false;
                return;
            }

            var sample = new Frame(end - start, previousStart == 0 ? 0 : start - previousStart, allocated);
            previousStart = start;
            Frames[completedFrames++ % FrameWindow] = sample;
            foreach (var profile in Profiles.Values)
            {
                profile.CompleteFrame();
            }

            if (sample.Ticks * MsPerTick >= SlowFrameThresholdMs)
            {
                ReportSlowFrame(end, sample);
            }
        }
    }

    /// <summary>Use stable type and operation names; dispose at the end of the measured block.</summary>
    public static IDisposable? Profile(string namespaceName, string methodName)
    {
        // RemoteObjectBase calls this once per object. Leave detailed entity timing opt-in.
        if (methodName == "UpdateData" && !Core.GHSettings.ShowPerfProfiler)
        {
            return null;
        }

        return Scope.Begin(namespaceName, methodName);
    }

    /// <summary>
    /// Returns detached data. Frame time excludes presentation/pacing; start-to-start interval
    /// includes it. Worker times are grouped by completion, not added to render time.
    /// </summary>
    public static object Capture()
    {
        var plugins = new List<ScopeSummary>();
        var renderScopes = new List<ScopeSummary>();
        var workers = new List<ScopeSummary>();
        long dropped;
        object slowFrames;
        Span<Frame> samples = stackalloc Frame[FrameWindow];
        long count;
        lock (Gate)
        {
            count = CopyFrames(samples);
            dropped = droppedSamples;
            slowFrames = CaptureReportStatus();
            foreach (var (key, profile) in Profiles)
            {
                if (profile.Calls == 0)
                {
                    continue;
                }

                var destination = key.Worker ? workers : key.Method is "DrawUI" or "Update" ? plugins : renderScopes;
                destination.Add(new ScopeSummary(key.Namespace, key.Method, profile.Calls,
                    profile.Current.Calls, profile.Current.Ticks * MsPerTick, profile.Current.Bytes,
                    profile.Total.Ticks * MsPerTick / profile.Total.Calls, profile.AverageMs, profile.AverageBytes));
            }
        }

        var overlay = Core.Overlay;
        var frameStats = Summarize(count, samples);
        return new
        {
            completedFrames = count,
            frameMs = frameStats.Render,
            frameIntervalMs = frameStats.Interval,
            frameAllocatedBytes = frameStats.Allocations,
            activeFrameWindow = ScopeWindow,
            plugins,
            renderScopes,
            workers,
            droppedSamples = dropped,
            slowFrames,
            nativeRenderer = new
            {
                bytesSent = overlay?.NativeBytesSent ?? 0L,
                framesSent = overlay?.NativeFramesSent ?? 0L,
                framesSkipped = overlay?.NativeFramesSkipped ?? 0L,
            },
        };
    }

    private static long CopyFrames(Span<Frame> samples)
    {
        Frames.AsSpan(0, (int)Math.Min(completedFrames, FrameWindow)).CopyTo(samples);
        return completedFrames;
    }

    private static FrameStats Summarize(long count, ReadOnlySpan<Frame> samples)
    {
        var length = (int)Math.Min(count, FrameWindow);
        if (length == 0)
        {
            return default;
        }

        var last = samples[(int)((count - 1) % FrameWindow)];
        Span<long> values = stackalloc long[length];
        for (var i = 0; i < length; i++)
        {
            values[i] = samples[i].Ticks;
        }

        var render = Distribution.Measure(values, last.Ticks, MsPerTick);
        for (var i = 0; i < length; i++)
        {
            values[i] = samples[i].Allocated;
        }

        var allocations = Distribution.Measure(values, last.Allocated, 1);
        var intervals = 0;
        foreach (var frame in samples[..length])
        {
            if (frame.Interval > 0)
            {
                values[intervals++] = frame.Interval;
            }
        }

        return new FrameStats(render, Distribution.Measure(values[..intervals], last.Interval, MsPerTick), allocations);
    }

    private readonly record struct Frame(long Ticks, long Interval, long Allocated);
    private readonly record struct FrameStats(Distribution Render, Distribution Interval, Distribution Allocations);
    private readonly record struct Distribution(int Samples, double Last, double P50, double P95, double P99, double Max)
    {
        public static Distribution Measure(Span<long> values, long last, double scale)
        {
            if (values.IsEmpty)
            {
                return default;
            }

            values.Sort();
            var n = values.Length;
            var median = (values[(n - 1) / 2] + values[n / 2]) * 0.5;
            return new Distribution(n, last * scale, median * scale,
                values[(n * 95 - 1) / 100] * scale, values[(n * 99 - 1) / 100] * scale, values[^1] * scale);
        }
    }

    private readonly record struct ScopeKey(string Namespace, string Method, bool Worker);
    private readonly record struct ScopeSummary(string Name, string Method, long Calls, int FrameCalls,
        double FrameMs, long? FrameAllocatedBytes, double AverageCallMs, double AverageActiveFrameMs,
        double? AverageActiveFrameAllocatedBytes);

    private sealed class Scope : IDisposable
    {
        // Keep the existing IDisposable ABI without allocating a stopwatch, key string or
        // disposable on each DrawUI. Nested scopes must never share an active timer.
        [ThreadStatic] private static Stack<Scope>? pool;
        private ScopeKey key;
        private int thread;
        private long frame;
        private long bytes;
        private long start;

        public static Scope Begin(string name, string method)
        {
            pool ??= new Stack<Scope>(8);
            var scope = pool.TryPop(out var item) ? item : new Scope();
            scope.thread = Environment.CurrentManagedThreadId;
            scope.frame = frameStart;
            scope.key = new ScopeKey(name, method, frameStart == 0);
            scope.bytes = GC.GetAllocatedBytesForCurrentThread();
            scope.start = Stopwatch.GetTimestamp();
            return scope;
        }

        public void Dispose()
        {
            var ticks = Stopwatch.GetTimestamp() - this.start;
            if (this.thread == 0)
            {
                return;
            }

            var local = this.thread == Environment.CurrentManagedThreadId;
            long? allocated = local ? GC.GetAllocatedBytesForCurrentThread() - this.bytes : null;
            var key = local && this.frame == frameStart ? this.key : this.key with { Worker = true };
            this.thread = 0;
            this.key = default;
            if (local && pool is { Count: < 8 })
            {
                pool.Push(this);
            }

            lock (Gate)
            {
                if (!Profiles.TryGetValue(key, out var data))
                {
                    if (Profiles.Count >= MaxScopes || key.Namespace.Length > 256 || key.Method.Length > 256)
                    {
                        droppedSamples++;
                        return;
                    }

                    Profiles.Add(key, data = new ProfileData());
                }

                data.Add(ticks, allocated);
            }
        }
    }

    private struct Sample
    {
        public int Calls;
        public long Ticks;
        public long Allocated;
        public int Unmeasured;
        public readonly long? Bytes => this.Unmeasured == 0 ? this.Allocated : null;
    }

    private sealed class ProfileData
    {
        private readonly Sample[] recent = new Sample[ScopeWindow];
        private int next;
        private int activeFrames;
        private Sample pending;
        public Sample Current;
        public Sample Total;
        public long Calls { get; private set; }
        public double AverageMs => this.Total.Ticks * MsPerTick / this.activeFrames;
        public double? AverageBytes => (double?)this.Total.Bytes / this.activeFrames;

        public void Add(long ticks, long? allocated)
        {
            this.pending.Calls++;
            this.pending.Ticks += ticks;
            this.pending.Allocated += allocated.GetValueOrDefault();
            if (!allocated.HasValue)
            {
                this.pending.Unmeasured++;
            }
        }

        public void CompleteFrame()
        {
            this.Current = this.pending;
            if (this.Current.Calls == 0)
            {
                return;
            }

            this.pending = default;
            this.Calls += this.Current.Calls;
            var old = this.recent[this.next];
            this.recent[this.next] = this.Current;
            this.next = (this.next + 1) % ScopeWindow;
            this.activeFrames = Math.Min(this.activeFrames + 1, ScopeWindow);
            this.Total.Calls += this.Current.Calls - old.Calls;
            this.Total.Ticks += this.Current.Ticks - old.Ticks;
            this.Total.Allocated += this.Current.Allocated - old.Allocated;
            this.Total.Unmeasured += this.Current.Unmeasured - old.Unmeasured;
        }
    }
}
