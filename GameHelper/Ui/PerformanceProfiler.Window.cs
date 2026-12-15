// <copyright file="PerformanceProfiler.Window.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>

namespace GameHelper.Ui;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using Coroutine;
using CoroutineEvents;
using ImGuiNET;

public static partial class PerformanceProfiler
{
    private static readonly List<ProfileRow> CachedRows = new();
    private static bool showCurrentFrameOnly = true;
    private static long nextRefresh;
    private static string frameSummary = string.Empty;
    private static bool sortNeeded;

    internal static void InitializeCoroutines()
    {
        CoroutineHandler.Start(RenderWindow());
    }

    private static IEnumerator<Wait> RenderWindow()
    {
        while (true)
        {
            yield return new Wait(GameHelperEvents.OnPostRender);
            if (!Core.GHSettings.ShowPerfProfiler)
            {
                continue;
            }

            ImGui.SetNextWindowSize(new Vector2(700, 500), ImGuiCond.FirstUseEver);
            if (ImGui.Begin("Performance Profiler", ref Core.GHSettings.ShowPerfProfiler, ImGuiWindowFlags.MenuBar))
            {
                if (ImGui.BeginMenuBar())
                {
                    if (ImGui.MenuItem("Reset"))
                    {
                        // Drop the whole in-flight frame instead of recording a partial one.
                        resetRequested = true;
                        nextRefresh = 0;
                    }

                    if (ImGui.Checkbox("Current Frame Only", ref showCurrentFrameOnly))
                    {
                        nextRefresh = 0;
                    }

                    ImGui.EndMenuBar();
                }

                var now = Stopwatch.GetTimestamp();
                if (now >= nextRefresh && !resetRequested)
                {
                    RefreshRows();
                    nextRefresh = now + Stopwatch.Frequency / 2;
                }

                ImGui.TextUnformatted(frameSummary);
                DrawTable();
            }

            ImGui.End();
        }
    }

    private static void RefreshRows()
    {
        CachedRows.Clear();
        Span<Frame> samples = stackalloc Frame[FrameWindow];
        long count;
        lock (Gate)
        {
            count = CopyFrames(samples);
            foreach (var (key, profile) in Profiles)
            {
                var sample = showCurrentFrameOnly ? profile.Current : profile.Total;
                if (sample.Calls == 0)
                {
                    continue;
                }

                var name = $"{(key.Worker ? "[worker] " : string.Empty)}{key.Namespace}.{key.Method}";
                CachedRows.Add(new ProfileRow(name, showCurrentFrameOnly ? sample.Calls : profile.Calls,
                    sample.Ticks * MsPerTick / sample.Calls,
                    showCurrentFrameOnly ? sample.Ticks * MsPerTick : profile.AverageMs,
                    showCurrentFrameOnly ? sample.Bytes : profile.AverageBytes));
            }
        }

        var stats = Summarize(count, samples);
        var frame = stats.Render;
        frameSummary = $"Render ({frame.Samples} frames): p50 {frame.P50:F2}  p95 {frame.P95:F2}  p99 {frame.P99:F2}  max {frame.Max:F2} ms\n" +
            $"Last frame: {frame.Last:F2} ms, {stats.Allocations.Last:N0} B. Worker rows show completions only.";
        sortNeeded = true;
    }

    private static void DrawTable()
    {
        if (!ImGui.BeginTable("profilerTable", 5,
                ImGuiTableFlags.Sortable | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp,
                ImGui.GetContentRegionAvail()))
        {
            return;
        }

        ImGui.TableSetupColumn("Count");
        ImGui.TableSetupColumn("Name");
        ImGui.TableSetupColumn("Avg (Call)");
        ImGui.TableSetupColumn("Avg (Frame)", ImGuiTableColumnFlags.DefaultSort);
        ImGui.TableSetupColumn("B (Frame)");
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableHeadersRow();

        var specs = ImGui.TableGetSortSpecs();
        if (sortNeeded || specs.SpecsDirty)
        {
            var column = specs.SpecsCount == 0 ? 3 : specs.Specs.ColumnIndex;
            var ascending = specs.SpecsCount > 0 && specs.Specs.SortDirection == ImGuiSortDirection.Ascending;
            SortRows(column, ascending);
            specs.SpecsDirty = false;
            sortNeeded = false;
        }

        foreach (var row in CachedRows)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.CountText);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.Name);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.CallText);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.FrameText);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.BytesText);
        }

        ImGui.EndTable();
    }

    private static void SortRows(int column, bool ascending)
    {
        CachedRows.Sort((left, right) =>
        {
            var order = column switch
            {
                0 => left.Count.CompareTo(right.Count),
                1 => string.CompareOrdinal(left.Name, right.Name),
                2 => left.CallMs.CompareTo(right.CallMs),
                4 => Nullable.Compare(left.Bytes, right.Bytes),
                _ => left.FrameMs.CompareTo(right.FrameMs),
            };
            return ascending ? order : -order;
        });
    }

    private static string FormatTime(double ms) => ms switch
    {
        >= 1000 => $"{ms / 1000:F2} s",
        >= 1 => $"{ms:F2} ms",
        >= 0.001 => $"{ms * 1000:F2} us",
        _ => $"{ms * 1000000:F2} ns",
    };

    private sealed record ProfileRow(string Name, long Count, double CallMs, double FrameMs, double? Bytes)
    {
        public string CountText { get; } = Count.ToString();
        public string CallText { get; } = FormatTime(CallMs);
        public string FrameText { get; } = FormatTime(FrameMs);
        public string BytesText { get; } = Bytes?.ToString("N0") ?? "n/a";
    }
}
