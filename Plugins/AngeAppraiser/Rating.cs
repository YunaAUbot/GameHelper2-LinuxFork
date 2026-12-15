namespace AngeAppraiser;

internal enum Build { Defensive, Physical, Elemental, Caster, Minion, Shield, Attributes, Rarity, Projectile, Trap }

internal sealed class Rating
{
    private static readonly string[] Names = ["Defensive", "Physischer Angriff", "Elementarangriff", "Zauber", "Diener", "Energieschild", "Attribute", "Item Rarity", "Projektile", "Fallen"];
    private readonly double[] points = new double[Names.Length];
    private readonly int[] core = new int[Names.Length];
    private int support;
    private int bestSkill;

    public void Add(Affix mod, double roll)
    {
        if (mod.Rank == 0) return; // No comparable natural rank for desecration.
        var f = mod.Family;
        double strength = (0.85 + roll * 0.15) * (mod.Rank switch { 1 => 1, 2 => .84, 3 => .68, 4 => .48, _ => .25 });
        bool level = f.Contains("SkillGemLevel");
        if (level && mod.Rank == 1) bestSkill = 60;
        bool resist = f.EndsWith("Resistance") || f == "AllResistances";
        bool life = f == "IncreasedLife";
        bool attribute = f is "Strength" or "Intelligence" or "Dexterity" or "AllAttributes";
        bool speed = f == "MovementVelocity";
        bool attack = f.Contains("AttackSpeed") && !f.StartsWith("Allies");
        bool crit = f.Contains("Critical") && !f.StartsWith("Allies");
        bool physical = f is "PhysicalDamage" or "LocalPhysicalDamage" or "LocalPhysicalDamagePercent" or "LocalIncreasedPhysicalDamagePercentAndAccuracyRating";
        bool elemental = f is "LocalFireDamage" or "LocalColdDamage" or "LocalLightningDamage" or "FireDamage" or "ColdDamage" or "LightningDamage" or "IncreasedWeaponElementalDamagePercent";
        bool es = f.Contains("EnergyShield");
        bool defensive = es || f.Contains("Armour") || f.Contains("Evasion") || f.Contains("PhysicalDamageReductionRating") || f.Contains("Block");
        bool utility = life || resist || speed || f == "BaseSpirit";
        if (utility && mod.Rank <= 3) support++;
        for (int i = 0; i < points.Length; i++)
        {
            var build = (Build)i;
            bool primary = build switch
            {
                Build.Defensive => life || resist || speed || defensive,
                Build.Physical => physical || attack || crit || f.Contains("MeleeSkill"),
                Build.Elemental => elemental || attack || crit || f.Contains("MeleeSkill"),
                Build.Caster => !f.Contains("Minion") && (f.Contains("Spell") || f.Contains("CastSpeed") && !f.StartsWith("Allies") || f is "CriticalStrikeChance" or "CriticalStrikeMultiplier"),
                Build.Minion => f.Contains("Minion") || f.StartsWith("AlliesInPresence") || f == "BaseSpirit",
                Build.Shield => es,
                Build.Attributes => attribute,
                Build.Rarity => f.StartsWith("ItemFoundRarity"),
                Build.Projectile => f.Contains("Projectile") || f.Contains("BowSkills") || f.Contains("AdditionalArrow"),
                Build.Trap => f.Contains("Trap"),
                _ => false
            };
            if (primary) core[i]++;
            var weight = primary ? (level ? 34 : speed ? 24 : 18) : utility && !(life && build == Build.Shield) ? 13 : attribute ? 6 : 0;
            if (build == Build.Shield && f is "Intelligence" or "IncreasedMana") weight = 10;
            points[i] += strength * weight;
        }
    }

    public (int Score, string Profile) Best()
    {
        int best = 0, winner = -1;
        for (int i = 0; i < points.Length; i++)
        {
            if (core[i] == 0) continue;
            int bonus = core[i] >= 3 ? 15 : core[i] >= 2 ? 9 : support >= 2 ? 5 : 0;
            int score = Math.Min(100, (int)Math.Round(points[i]) + bonus);
            if (score > best) { best = score; winner = i; }
        }
        return (Math.Max(bestSkill, best), winner < 0 ? "Kein Profil" : Names[winner]);
    }
}
