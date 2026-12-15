using System.IO.Compression;
using System.Text.Json;

namespace AngeAppraiser;

internal sealed record Affix(string Family, bool Prefix, int Rank, int Count, int[] Min, int[] Max, string[] Stats);
internal sealed record Weapon(int Low, int High, int Time);
internal sealed record Data(Pool[] Pools, Dictionary<string, Affix> Abyss, Dictionary<string, Weapon> Weapons);

internal struct Damage
{
    private double physical, elemental, increase, speed;
    public void Add(string id, float value)
    {
        switch (id)
        {
            case "local_attack_speed_+%": speed += value; break;
            case "local_physical_damage_+%": increase += value; break;
            case "local_minimum_added_physical_damage":
            case "local_maximum_added_physical_damage": physical += value; break;
            case "local_minimum_added_fire_damage":
            case "local_maximum_added_fire_damage":
            case "local_minimum_added_cold_damage":
            case "local_maximum_added_cold_damage":
            case "local_minimum_added_lightning_damage":
            case "local_maximum_added_lightning_damage": elemental += value; break;
        }
    }

    public (double Physical, double Elemental) Calculate(Weapon weapon)
    {
        double aps = 1000.0 / weapon.Time * (1 + speed / 100);
        return ((weapon.Low + weapon.High + physical) * 0.5 * (1 + increase / 100) * aps, elemental * 0.5 * aps);
    }
}
internal sealed record Pool(string Category, string[] Bases, Dictionary<string, Affix> Affixes);
internal sealed record Appraisal(string Title, string[] Lines, bool Interesting, bool Incomplete, string Badge = "?");

internal sealed class Catalogue
{
    private readonly Dictionary<string, Pool> pools = new(StringComparer.Ordinal);
    public int Count => pools.Count;
    private readonly Data data;

    public Catalogue()
    {
        using var resource = typeof(Catalogue).Assembly.GetManifestResourceStream("catalog.json.gz")!;
        using var stream = new GZipStream(resource, CompressionMode.Decompress);
        data = JsonSerializer.Deserialize<Data>(stream)!;
        foreach (var pool in data.Pools)
            foreach (var path in pool.Bases) pools.Add(path, pool);
    }

    public Appraisal? Evaluate(string path, List<(string name, (float value0, float value1) values)> mods)
    {
        if (!pools.TryGetValue(path, out var pool)) return null;
        if (mods.Count == 0) return new(pool.Category + " · keine sichtbaren Affixe", [], false, true);
        var lines = new List<string>(mods.Count + 3);
        var damage = new Damage();
        var rating = new Rating();
        int prefixes = 0, suffixes = 0;
        int strong = 0, resists = 0, attributes = 0, flat = 0, energy = 0;
        bool life = false, speed = false, skill = false, incomplete = false;
        bool attacks = false, spells = false, cast = false, crit = false, physical = false, addedPhysical = false;
        bool minion = false, minionLevel = false;
        for (int i = 0; i < mods.Count; i++)
        {
            var (id, (a, b)) = mods[i];
            if (!pool.Affixes.TryGetValue(id, out var mod) && !data.Abyss.TryGetValue(id, out mod))
            {
                incomplete = true;
                lines.Add($"? {id}");
                continue;
            }
            var rolls = "";
            if (mod.Prefix) prefixes++; else suffixes++;
            double sum = 0;
            int variable = 0;
            bool valid = mod.Min.Length <= 2;
            for (int j = 0; j < Math.Min(mod.Min.Length, 2); j++)
            {
                float value = j == 0 ? a : b;
                bool fits = value >= mod.Min[j] && value <= mod.Max[j];
                valid &= fits;
                if (fits && mod.Max[j] > mod.Min[j])
                {
                    sum += (value - mod.Min[j]) / (mod.Max[j] - mod.Min[j]);
                    variable++;
                }
                if (fits) damage.Add(mod.Stats[j], value);
                rolls += $"  {(fits ? value.ToString("0.##") : "?")} [{mod.Min[j]}–{mod.Max[j]}]";
            }
            incomplete |= !valid;
            var rank = mod.Rank == 0 ? "Abyss" : $"Rang {mod.Rank}/{mod.Count}";
            lines.Add($"{(mod.Prefix ? 'P' : 'S')} {id}  {rank}{rolls}");
            if (!valid || mod.Rank == 0) continue;
            rating.Add(mod, variable == 0 ? 1 : sum / variable);
            var family = mod.Family;
            if (mod.Rank <= 3)
            {
                if (family is "FireResistance" or "ColdResistance" or "LightningResistance" or "ChaosResistance" or "AllResistances") resists++;
                if (family is "Strength" or "Intelligence" or "Dexterity" or "AllAttributes") attributes++;
                if (family.Contains("EnergyShield")) energy++;
                life |= family == "IncreasedLife";
                speed |= family == "MovementVelocity";
                attacks |= family.Contains("AttackSpeed");
                spells |= family.Contains("SpellDamage");
                cast |= family.Contains("CastSpeed");
                crit |= family.Contains("Critical");
                minion |= family.Contains("MinionDamage");
                physical |= mod.Stats.Contains("local_physical_damage_+%");
                addedPhysical |= mod.Stats.Contains("local_minimum_added_physical_damage");
                minionLevel |= mod.Stats.Contains("minion_skill_gem_level_+");
                if (mod.Stats.Any(s => s.Contains("minimum_added_"))) flat++;
            }
            if (mod.Count > 1 && mod.Rank == 1) strong++;
            skill |= mod.Rank == 1 && mod.Stats.Any(s => s.EndsWith("skill_gem_level_+", StringComparison.Ordinal));
        }
        if (!incomplete && data.Weapons.TryGetValue(path, out var weapon))
        {
            var (p, e) = damage.Calculate(weapon);
            lines.Add(FormattableString.Invariant($"Basis + explizit: {p:F1} pDPS + {e:F1} eDPS = {p+e:F1} | Q20: {p*1.2+e:F1} (ohne Runen)"));
        }
        var signals = new List<string>();
        if (skill) signals.Add("Höchster Skill-Rang");
        if (life && resists >= 2) signals.Add("Leben + Resistenzen");
        if (speed && life) signals.Add("Tempo + Leben");
        if (energy >= 2) signals.Add("ES-Kombination");
        if (attributes >= 2 && (life || resists > 0)) signals.Add("Attribute + Defensive");
        if (spells && (cast || crit)) signals.Add("Zauberschaden + Tempo/Krit");
        if (minion && minionLevel) signals.Add("Dienerschaden + Skill-Rang");
        if ((flat > 0 && attacks) || (physical && addedPhysical) || flat >= 2) signals.Add("Angriffsschaden + Skalierung");
        if (strong >= 3) signals.Add("Mehrere Spitzenränge");
        var (score, profile) = rating.Best();
        var grade = score switch { >= 90 => "S", >= 75 => "A", >= 60 => "B", >= 40 => "C", _ => "D" };
        bool unknown = incomplete || score == 0;
        var badge = unknown ? "?" : grade;
        var title = $"{pool.Category} · {profile} · " + (unknown ? "Manuell prüfen" : $"{grade} {score}/100 lokal");
        if (signals.Count > 0) lines.Insert(0, string.Join(" · ", signals));
        if (!incomplete && prefixes <= 3 && suffixes <= 3)
            lines.Add($"Standardlimit: {3-prefixes} freie Präfixe, {3-suffixes} freie Suffixe · keine Craft-Garantie");
        if (mods.Any(m => data.Abyss.ContainsKey(m.name))) lines.Add("Abyss vorhanden · nicht im Score enthalten");
        return new(title, lines.ToArray(), score >= 60 || signals.Count > 0, unknown, badge);
    }
}
