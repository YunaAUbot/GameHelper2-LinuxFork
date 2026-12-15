// <copyright file="PerformanceProfiler.Reports.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>

namespace GameHelper.Ui;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

public static partial class PerformanceProfiler
{
    // Trigger on work inside Render, not a long idle interval caused by an FPS cap.
    private const int SlowFrameThresholdMs = 50;
    private const int ReportCooldownSeconds = 15;
    private const int ReportSlots = 8;
    private static long slowFrameCount;
    private static long reportsQueued;
    private static long reportsWritten;
    private static long reportsFailed;
    private static long lastReportTime;
    private static double lastSlowFrameMs;
    private static Task reportWriter = Task.CompletedTask;

    private static object CaptureReportStatus() => new
    {
        thresholdMs = SlowFrameThresholdMs,
        count = slowFrameCount,
        lastMs = lastSlowFrameMs,
        reportsWritten,
        reportsFailed,
        suppressed = slowFrameCount - reportsQueued,
    };

    private static void ReportSlowFrame(long now, Frame frame)
    {
        slowFrameCount++;
        lastSlowFrameMs = frame.Ticks * MsPerTick;
        if (!reportWriter.IsCompleted ||
            (reportsQueued != 0 && now - lastReportTime < ReportCooldownSeconds * Stopwatch.Frequency))
        {
            return;
        }

        // Copy only this completed frame. The writer must not query live profiler state
        // after another frame (or Reset) has replaced the offending samples.
        var renderScopes = new List<Contribution>();
        var workerCompletions = new List<Contribution>();
        foreach (var (key, profile) in Profiles)
        {
            var sample = profile.Current;
            if (sample.Calls != 0)
            {
                var lane = key.Worker ? workerCompletions : renderScopes;
                lane.Add(new Contribution(key.Namespace, key.Method, sample.Calls, sample.Ticks * MsPerTick, sample.Bytes));
            }
        }

        var report = new
        {
            capturedAtUtc = DateTime.UtcNow,
            frame = completedFrames,
            frameMs = lastSlowFrameMs,
            frameAllocatedBytes = frame.Allocated,
            renderScopes,
            workerCompletions,
        };
        lastReportTime = now;
        var slot = reportsQueued++ % ReportSlots;
        reportWriter = Task.Run(() => WriteReport(slot, report));
    }

    private static void WriteReport(long slot, object report)
    {
        try
        {
            var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "Diagnostics"));
            var path = Path.Combine(directory.FullName, $"slow-frame-{slot}.json");
            var temporary = path + ".tmp";
            using (var stream = File.Create(temporary))
            {
                JsonSerializer.Serialize(stream, report);
            }

            File.Move(temporary, path, overwrite: true);
            lock (Gate)
            {
                reportsWritten++;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            lock (Gate)
            {
                reportsFailed++;
            }
        }
    }

    private readonly record struct Contribution(string Name, string Method, int Calls, double ElapsedMs, long? AllocatedBytes);
}
