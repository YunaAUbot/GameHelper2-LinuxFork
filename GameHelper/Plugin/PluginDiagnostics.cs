namespace GameHelper.Plugin;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Ui;

/// <summary>Optional local diagnostics. Return detached data, not live host objects or handles.</summary>
public interface IDiagnosticProvider
{
    /// <summary>Read already computed state on the host frame thread. Do not trigger work or perform I/O.</summary>
    object GetDiagnostics();
}

/// <summary>Versioned, read-only host and plugin diagnostics for local tools.</summary>
public static class PluginDiagnostics
{
    /// <summary>Identifies this host process independently of player and plugin lifecycles.</summary>
    public static readonly string HostLoadId = Guid.NewGuid().ToString("N");
    private static readonly string HostMvid = typeof(Core).Module.ModuleVersionId.ToString("D");
    private static readonly Dictionary<string, Guid> ExpectedModules = new(StringComparer.OrdinalIgnoreCase);
    private static string manifestStatus = "not-available";

    internal static void LoadBuildManifest()
    {
        try
        {
            var path = Path.Join(AppContext.BaseDirectory, "local-build-manifest.json");
            if (!File.Exists(path)) return;
            using var file = File.OpenRead(path);
            if (file.Length > 4 * 1024 * 1024)
            {
                manifestStatus = "too-large";
                return;
            }
            using var manifest = JsonDocument.Parse(file);
            var root = manifest.RootElement;
            if (root.GetProperty("schema").GetInt32() != 1)
            {
                manifestStatus = "unsupported-schema";
                return;
            }
            foreach (var assembly in root.GetProperty("assemblies").EnumerateArray())
            {
                if (assembly.GetProperty("name").GetString() is not { Length: > 0 } name ||
                    !assembly.GetProperty("mvid").TryGetGuid(out var mvid) ||
                    !ExpectedModules.TryAdd(name, mvid))
                    throw new FormatException("Invalid build manifest entry.");
            }
            manifestStatus = "available";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or FormatException or KeyNotFoundException)
        {
            ExpectedModules.Clear();
            manifestStatus = "unreadable";
        }
    }

    private static string CompareBuild(string name, Guid mvid) =>
        !ExpectedModules.TryGetValue(name, out var expected) ? "not-recorded" :
        expected == mvid ? "matches-manifest" : "different-build";

    /// <summary>Capture on the host frame thread. Select a name, or "*" for all enabled diagnostic providers.</summary>
    public static object Capture(string? name = null)
    {
        var plugins = new List<object>();
        var errors = new List<object>();
        var builds = new List<object>();
        var captureAll = name == "*";
        foreach (var container in PManager.LoadedSnapshot)
        {
            var assembly = container.Plugin.GetType().Assembly;
            var version = assembly.GetName().Version?.ToString();
            var moduleId = assembly.ManifestModule.ModuleVersionId;
            var mvid = moduleId.ToString("D");
            builds.Add(new { container.Name, version, mvid, manifest = CompareBuild(container.Name, moduleId) });
            if (container.FailureCount != 0)
                errors.Add(new { source = container.Name, count = container.FailureCount,
                    reason = container.LastFailure, updatedAtUtc = container.LastFailureAt });
            if (name is not null && !captureAll && !string.Equals(name, container.Name, StringComparison.OrdinalIgnoreCase))
                continue;

            var provider = container.Plugin as IDiagnosticProvider;
            var enabled = container.Metadata.Enable;
            object? diagnostics = null;
            string? reason = container.FailedPhase is not null ? container.LastFailure : null;
            if (name is not null && enabled && provider is not null)
            {
                try { diagnostics = provider.GetDiagnostics(); }
                catch (Exception error) { reason = $"Diagnostic capture failed: {error.GetType().Name}"; }
            }
            var health = reason is not null ? "degraded" : enabled ? "enabled" : "disabled";
            plugins.Add(new { container.Name, enabled, health, reason, version, mvid,
                hasDiagnostics = provider is not null, diagnostics });
        }

        var hostVersion = Core.GetVersion();
        var preloads = Core.CurrentAreaLoadedFiles;
        return new { schemaVersion = 1, hostLoadId = HostLoadId, hostVersion, hostMvid = HostMvid,
            capturedAtUtc = DateTimeOffset.UtcNow, plugins, performance = PerformanceProfiler.Capture(), errors,
            compatibility = new { hostVersion, hostMvid = HostMvid, manifestStatus,
                manifestHost = CompareBuild("GameHelper", typeof(Core).Module.ModuleVersionId), plugins = builds,
                preloads = new { preloads.Ready, preloads.FailedReads, preloads.ScannedArea, preloads.ScannedAtUtc } } };
    }
}
