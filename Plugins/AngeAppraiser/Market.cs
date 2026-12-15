using System.Text.Json;

namespace AngeAppraiser;

internal sealed record Market(string Schema, string League, string Patch, long Created, Market.Profile[] Profiles)
{
    internal sealed record Profile(string Name, string State, long Started, Summary? NormalizedEx,
        Dictionary<string, Summary?>? ByCurrency);
    internal sealed record Rates(string League, long Updated, decimal ChaosPerExalted, decimal ChaosPerDivine);
    internal sealed record Summary(int Sellers, string Confidence, Range? Band, string[] Warnings);
    internal sealed record Range(decimal P25, decimal P50, decimal P75);
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static Market Read(Stream stream)
    {
        var market = JsonSerializer.Deserialize<Market>(stream, Options);
        if (market is not { Schema: "ange.rare-market.v1", Profiles: not null } ||
            string.IsNullOrWhiteSpace(market.League) || string.IsNullOrWhiteSpace(market.Patch) ||
            market.Profiles.Any(p => p == null || string.IsNullOrWhiteSpace(p.Name)))
            throw new JsonException("Ungültiger Hermes-Export");
        return market;
    }

    private static bool Reliable(Summary? s) =>
        s is { Sellers: >= 5, Confidence: "medium" or "higher", Warnings.Length: 0, Band: { } b }
        && b.P25 > 0 && b.P25 <= b.P50 && b.P50 <= b.P75;

    private static string Format(string name, Summary summary, decimal factor)
    {
        var b = summary.Band!;
        return $"{name}: {b.P25 * factor:0.##}–{b.P75 * factor:0.##} Ex · Median {b.P50 * factor:0.##} · {summary.Sellers} Verkäufer";
    }

    public IEnumerable<string> Lines(long now, Rates? rates)
    {
        yield return $"{League} · Patch {Patch} · Angebote, keine Verkäufe";
        if (rates != null && rates.League != League)
        {
            yield return "Andere Liga im Preisprovider – keine Vergleiche";
            yield break;
        }
        bool fresh = rates is { ChaosPerExalted: > 0 } && rates.Updated <= now && rates.Updated >= now - 3600;
        yield return fresh
            ? $"Aktueller Kurs: 1 Chaos = {1 / rates!.ChaosPerExalted:0.##} Ex · getrennte Währungsgruppen"
            : "Kein aktueller Wechselkurs – nur vorhandene Ex-Werte";
        foreach (var p in Profiles)
        {
            bool shown = false;
            if (p.State == "complete" && p.Started <= Created && Created <= now && p.Started >= now - 86400)
            {
                if (Reliable(p.NormalizedEx))
                {
                    yield return Format(p.Name, p.NormalizedEx!, 1);
                    continue;
                }
                // Quantiles of different seller populations cannot be merged.
                if (p.ByCurrency != null)
                {
                    foreach (var (unit, summary) in p.ByCurrency)
                    {
                        if (!Reliable(summary)) continue;
                        decimal factor = unit switch
                        {
                            "exalted" => 1,
                            "chaos" when fresh => 1 / rates!.ChaosPerExalted,
                            "divine" when fresh && rates!.ChaosPerDivine > 0 => rates.ChaosPerDivine / rates.ChaosPerExalted,
                            _ => 0
                        };
                        if (factor <= 0) continue;
                        yield return Format($"{p.Name} [{unit}]", summary!, factor);
                        shown = true;
                    }
                }
            }
            if (!shown) yield return $"{p.Name}: kein belastbares Ex-Band";
        }
    }
}
