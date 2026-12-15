using System.Text.Json;
using GameHelper;
using GameHelper.Plugin;
using GameHelper.Ui;

var live = new ProbeProvider();
var disabled = new ProbeProvider();
PManager.LoadedSnapshot = [new("live", live, true), new("disabled", disabled, false)];
var path = Path.Join(AppContext.BaseDirectory, "local-build-manifest.json");
using (var manifest = new FileStream(path, FileMode.CreateNew))
    JsonSerializer.Serialize(manifest, new { schema = 1, assemblies = new[]
    {
        new { name = "GameHelper", mvid = typeof(Core).Module.ModuleVersionId },
        new { name = "live", mvid = Guid.NewGuid() },
    } });
try
{
    PluginDiagnostics.LoadBuildManifest();
    var overview = Capture();
    var compatibility = overview.GetProperty("compatibility");
    if (compatibility.GetProperty("manifestHost").GetString() != "matches-manifest" ||
        compatibility.GetProperty("plugins")[0].GetProperty("manifest").GetString() != "different-build")
        throw new Exception("Build drift not distinguished from matched modules.");
    if (live.Calls != 0 || disabled.Calls != 0)
        throw new Exception("Overview evaluated a provider.");

    var selected = Capture("LiVe").GetProperty("plugins");
    if (selected.GetArrayLength() != 1 || selected[0].GetProperty("diagnostics").GetProperty("calls").GetInt32() != 1)
        throw new Exception("Name-filtered capture is not usable.");
    var all = Capture("*").GetProperty("plugins");
    if (all[1].GetProperty("diagnostics").ValueKind != JsonValueKind.Null || disabled.Calls != 0)
        throw new Exception("Disabled provider was queried.");

    var worker = new Thread(() => { using var scope = PerformanceProfiler.Profile("live", "Compute"); });
    worker.Start();
    worker.Join();
    PerformanceProfiler.StartFrame();
    using (PerformanceProfiler.Profile("live", "DrawUI")) { }
    using (PerformanceProfiler.Profile("live", "Update")) { }
    PerformanceProfiler.EndFrame();
    PerformanceProfiler.StartFrame();
    PerformanceProfiler.EndFrame();
    var performance = Capture().GetProperty("performance");
    if (performance.GetProperty("frameMs").GetProperty("samples").GetInt32() != 2 ||
        performance.GetProperty("frameIntervalMs").GetProperty("samples").GetInt32() != 1 ||
        performance.GetProperty("plugins").GetArrayLength() != 2 ||
        performance.GetProperty("plugins")[0].GetProperty("frameCalls").GetInt32() != 0 ||
        performance.GetProperty("workers").GetArrayLength() != 1)
        throw new Exception("Frame samples, worker lane or idle plugin accounting are incorrect.");
    Console.WriteLine("PASS: detached plugin diagnostics, manifest drift, frame windows and worker separation.");
}
finally
{
    File.Delete(path);
}

static JsonElement Capture(string? name = null) => JsonSerializer.SerializeToElement(PluginDiagnostics.Capture(name),
    new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

internal sealed class ProbeProvider : IDiagnosticProvider
{
    internal int Calls { get; private set; }
    public object GetDiagnostics() => new { calls = ++this.Calls };
}

namespace GameHelper
{
    internal static class Core
    {
        internal static Settings GHSettings { get; } = new();
        internal static Preloads CurrentAreaLoadedFiles { get; } = new();
        internal static Renderer? Overlay => null;
        internal static string GetVersion() => "v3.0.2";
    }
    internal sealed class Settings { internal bool ShowPerfProfiler => false; }
    internal sealed class Preloads
    {
        public bool Ready => false;
        public int FailedReads => 0;
        public string ScannedArea => "";
        public DateTimeOffset? ScannedAtUtc => null;
    }
    internal sealed class Renderer
    {
        internal long NativeBytesSent => 0;
        internal long NativeFramesSent => 0;
        internal long NativeFramesSkipped => 0;
    }
}

namespace GameHelper.Plugin
{
    internal static class PManager
    {
        internal static Container[] LoadedSnapshot = [];
    }
    internal sealed class Container(string name, IDiagnosticProvider plugin, bool enabled)
    {
        internal string Name => name;
        internal IDiagnosticProvider Plugin => plugin;
        internal Metadata Metadata { get; } = new(enabled);
        internal long FailureCount;
        internal string? FailedPhase, LastFailure;
        internal DateTimeOffset? LastFailureAt;
    }
    internal sealed record Metadata(bool Enable);
}
