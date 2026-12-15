using System.Numerics;
using System.Text.Json;
using GameHelper;
using GameHelper.Plugin;
using GameHelper.Plugin.Price;
using GameHelper.RemoteEnums;
using GameHelper.RemoteObjects.Components;
using GameOffsets.Objects.UiElement;
using ImGuiNET;

namespace AngeAppraiser;

public sealed class AppraiserSettings : IPSettings
{
    public bool ShowNeutral { get; set; } = true;
}

public sealed class AngeAppraiserCore : PCore<AppraiserSettings>
{
    private readonly record struct Mark(nint Element, nint Item, Vector2 Start, Vector2 End, Appraisal Result);
    private readonly Queue<nint> pending = new();
    private readonly HashSet<nint> visited = new();
    private List<Mark> visible = new(), building = new();
    private Catalogue? catalogue;
    private Market? market;
    private string? marketError;
    private long checkedMinute = -1;
    private IPriceSnapshot? lastPrices;
    private string[] marketLines = [];
    private nint panel;
    private long nextScan;
    private readonly List<string> inspection = new();
    private bool inspect;
    private string SettingsPath => Path.Combine(DllDirectory, "settings.json");

    public override string GetDescription() => "Prüft natürliche Affixränge seltener Ausrüstung im Inventar. Keine Marktpreise.";

    public override void OnEnable(bool isGameOpened)
    {
        catalogue = new Catalogue();
        LoadMarket();
        if (File.Exists(SettingsPath))
            Settings = JsonSerializer.Deserialize<AppraiserSettings>(File.ReadAllText(SettingsPath)) ?? new();
    }

    public override void SaveSettings() => File.WriteAllText(SettingsPath, JsonSerializer.Serialize(Settings));

    public override void OnDisable()
    {
        Reset();
        catalogue = null;
    }

    private void Reset()
    {
        visible.Clear();
        building.Clear();
        visited.Clear();
        pending.Clear();
        panel = 0;
        nextScan = 0;
    }

    private void LoadMarket()
    {
        market = null;
        checkedMinute = -1;
        lastPrices = null;
        marketLines = [];
        var path = Path.Combine(DllDirectory, "rare-market.json");
        marketError = null;
        if (!File.Exists(path)) return;
        try
        {
            using var stream = File.OpenRead(path);
            market = Market.Read(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            marketError = ex.Message;
        }
    }

    public override void DrawSettings()
    {
        bool show = Settings.ShowNeutral;
        if (ImGui.Checkbox("Auch Rares ohne klares Signal markieren", ref show)) Settings.ShowNeutral = show;
        ImGui.TextUnformatted($"{catalogue?.Count} Basen | {visible.Count} Rares im rechten Panel");
        ImGui.TextUnformatted("S–D: lokale Einschätzung, kein Preis. Orange: manuell prüfen.");
        if (ImGui.Button("Hermes: rare-market.json laden")) LoadMarket();
        if (market == null) ImGui.TextUnformatted(marketError ?? "Lokaler Betrieb ohne Hermes");
        else
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var prices = (PriceProviderRegistry.Current as IPriceSnapshotProvider)?.CaptureSnapshot();
            if (checkedMinute != now / 60 || !ReferenceEquals(prices, lastPrices))
            {
                checkedMinute = now / 60;
                lastPrices = prices;
                var rates = prices == null ? null : new Market.Rates(prices.Status.League,
                    prices.Status.LastFetchUtc.ToUnixTimeSeconds(), prices.Status.ItemCount > 0 ? prices.ChaosPerExalted : 0,
                    prices.ChaosPerDivine);
                marketLines = market.Lines(now, rates).ToArray();
            }
            foreach (var line in marketLines) ImGui.TextUnformatted(line);
        }
    }

    public override void DrawUI()
    {
        if (catalogue == null || Core.States.GameCurrentState != GameStateTypes.InGameState)
        {
            if (panel != 0) Reset();
            return;
        }
        var ui = Core.States.InGameStateObject.GameUi;
        nint current = ui.Address != 0 && ui.RightPanel.IsVisible ? ui.RightPanel.Address : 0;
        if (current != panel) { Reset(); panel = current; }
        if (panel == 0) return;
        if (pending.Count > 0 || Environment.TickCount64 >= nextScan) Scan(catalogue);
        var draw = ImGui.GetForegroundDrawList();
        var mouse = ImGui.GetMousePos();
        foreach (var mark in visible)
        {
            var result = mark.Result;
            if (!Settings.ShowNeutral && !result.Incomplete && !result.Interesting) continue;
            if (ItemService.ReadSlotCandidate(mark.Element) != mark.Item) continue;
            uint color = result.Incomplete ? 0xff408cffu : result.Interesting ? 0xff74ee5cu : 0xff999999u;
            draw.AddRect(mark.Start, mark.End, color, 2, ImDrawFlags.None, 2);
            draw.AddText(mark.Start + new Vector2(4, 3), color, result.Badge);
            if (mouse.X < mark.Start.X || mouse.Y < mark.Start.Y || mouse.X >= mark.End.X || mouse.Y >= mark.End.Y) continue;
            ImGui.BeginTooltip();
            ImGui.TextUnformatted(result.Title);
            foreach (var line in result.Lines) ImGui.TextUnformatted(line);
            ImGui.EndTooltip();
        }
    }

    private void Scan(Catalogue data)
    {
        var geometry = ItemService.GetSlotGeometry(false);
        if (pending.Count == 0)
        {
            geometry.Refresh();
            inspection.Clear();
            inspect = File.Exists(Path.Combine(DllDirectory, "inspect.once"));
            visited.Clear();
            pending.Enqueue(panel);
            visited.Add(panel);
            building.Clear();
        }
        int candidates = 0;
        for (int n = 0; n < 64 && candidates < 5 && pending.TryDequeue(out var address); n++)
        {
            if (!ItemService.TryReadElement(address, out var element) || !UiElementBaseFuncs.IsVisibleChecker(element.Flags)) continue;
            foreach (var child in ItemService.ReadChildren(element))
                if (child != 0 && visited.Count < 4096 && visited.Add(child)) pending.Enqueue(child);
            var pointer = ItemService.ReadSlotCandidate(address);
            if (pointer == 0) continue;
            candidates++;
            if (!ItemService.TryReadSlotItem(pointer, out var item, out _) ||
                !item.TryGetComponent<Mods>(out var mods) || mods.Rarity != Rarity.Rare ||
                !geometry.TryGetRect(address, element, out var pos, out var size)) continue;
            var result = data.Evaluate(item.Path, mods.ExplicitMods);
            if (inspect)
            {
                inspection.Add($"{item.Path} {pos} {size} {result?.Title}");
                foreach (var mod in mods.ExplicitMods) inspection.Add($"{mod.name}: {mod.values}");
                if (result != null) inspection.AddRange(result.Lines);
            }
            if (result != null) building.Add(new(address, pointer, pos, pos + size, result));
        }
        if (pending.Count != 0) return;
        (visible, building) = (building, visible);
        if (inspect)
        {
            File.WriteAllLines(Path.Combine(DllDirectory, "inspection.txt"), inspection);
            File.Delete(Path.Combine(DllDirectory, "inspect.once"));
            inspection.Clear();
        }
        nextScan = Environment.TickCount64 + 750;
    }
}
