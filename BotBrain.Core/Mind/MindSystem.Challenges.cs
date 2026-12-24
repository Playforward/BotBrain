using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Challenge grinders chase the game's own awards (2026-12-15, from a playtest:
/// "make sure all the challenge grinders go for all medals and ribbons, even
/// using the pistol"). A bot whose agenda this match is
/// <see cref="MatchAgenda.ChallengeGrinder"/> reads the awards its soldier
/// can still earn (<see cref="LoadoutStateMessage.Challenges"/>), picks one
/// and plays for it: the loadout slot that serves it (LoadoutMind.GrindSlot),
/// the sidearm drawn and kept for sidearm kills, the knife sought up close,
/// grenades and rockets more, the head aimed at, long shots taken, guns and
/// vehicles taken, charges planted or defused. Without a list (a game that
/// sends none) the persona's own focus from <see cref="MindSystem.DrawAgenda"/> stays.
/// </summary>
internal sealed partial class MindSystem
{
    /// <summary>
    /// Picks the award to grind: a career medal more as it nears done, a
    /// one-match ribbon more the smaller its target, by what this player
    /// likes doing, and a keyed draw so two grinders differ [guess, all].
    /// </summary>
    internal void ChooseChallenge(Agent a, IReadOnlyList<ChallengeSpec> challenges)
    {
        float total = 0;
        Span<float> w = challenges.Count <= 256 ? stackalloc float[challenges.Count] : new float[challenges.Count];
        for (int i = 0; i < challenges.Count; i++)
        {
            ChallengeSpec c = challenges[i];
            if (c.Target <= 0 || c.Progress >= c.Target || FocusOf(c) == GrindFocus.None)
                continue;
            float done = Math.Clamp(c.Progress / (float)c.Target, 0f, 1f);
            float reach = c.Career ? 0.25f + 2f * done * done : 1f / (1f + c.Target / 8f);
            w[i] = reach * Fit(a, c);
            total += w[i];
        }
        if (total <= 0)
            return;
        float roll = Ctx.IndivFloat(a) * total;
        for (int i = 0; i < challenges.Count; i++)
        {
            if (roll < w[i])
            {
                ChallengeSpec c = challenges[i];
                a.Wants.Grind = FocusOf(c);
                a.Wants.GrindTag = c.Kind switch
                {
                    ChallengeKinds.KillsWith => c.Tag,
                    ChallengeKinds.Mines => "mines",
                    ChallengeKinds.PlantCharges => "plant",
                    ChallengeKinds.DefuseCharges => "defuse",
                    _ => null,
                };
                a.Wants.GrindAward = c.Id;
                RecordIndividual(a, "grind", c.Id, $"{c.Kind}{(c.Tag is { } tag ? " " + tag : "")} {c.Progress}/{c.Target}{(c.Career ? " career" : " this match")}");
                return;
            }
            roll -= w[i];
        }
    }

    /// <summary>What a challenge asks this bot to play for.</summary>
    private static GrindFocus FocusOf(ChallengeSpec c) => c.Kind switch
    {
        ChallengeKinds.KillsWith => c.Tag switch
        {
            "frag" or "launcher" => GrindFocus.Explosives,
            null or "" => GrindFocus.Fighting,
            _ => GrindFocus.Weapon,
        },
        ChallengeKinds.Heals or ChallengeKinds.Revives => GrindFocus.Medic,
        ChallengeKinds.Repairs => GrindFocus.Repair,
        ChallengeKinds.Mines or ChallengeKinds.DestroyStructures => GrindFocus.Explosives,
        ChallengeKinds.PlantCharges or ChallengeKinds.DefuseCharges => GrindFocus.Objective,
        ChallengeKinds.Headshots => GrindFocus.Headshots,
        ChallengeKinds.LongKills => GrindFocus.LongRange,
        ChallengeKinds.VehicleKills => GrindFocus.Vehicles,
        ChallengeKinds.TurretKills => GrindFocus.Turrets,
        ChallengeKinds.Kills or ChallengeKinds.Assists => GrindFocus.Fighting,
        _ => GrindFocus.None,
    };

    /// <summary>How much this player is drawn to a kind of challenge, by who they are [guess].</summary>
    private static float Fit(Agent a, ChallengeSpec c)
    {
        PlayArchetype t = a.P.Archetype;
        return FocusOf(c) switch
        {
            GrindFocus.Medic => t == PlayArchetype.Medic ? 3f : 0.6f,
            GrindFocus.Repair => t == PlayArchetype.Gearhead ? 3f : 0.6f,
            GrindFocus.Explosives => t is PlayArchetype.Menace or PlayArchetype.Gearhead or PlayArchetype.Breacher ? 2f : 0.8f,
            GrindFocus.LongRange or GrindFocus.Headshots => t is PlayArchetype.Camper or PlayArchetype.Duelist ? 2f : 0.7f,
            GrindFocus.Vehicles or GrindFocus.Turrets => t == PlayArchetype.Gearhead ? 1.6f : 0.6f,
            GrindFocus.Weapon => c.Tag switch
            {
                "sniper" => t == PlayArchetype.Camper ? 2.5f : 0.7f,
                "smg" or "shotgun" or "melee" => t is PlayArchetype.Rusher or PlayArchetype.Breacher or PlayArchetype.Flanker ? 2f : 0.8f,
                "lmg" => t == PlayArchetype.Menace ? 2.5f : 0.8f,
                "sidearm" => t == PlayArchetype.Duelist || a.P.HasSignature("pistol_swapper") ? 2.5f : 1f,
                _ => 1f,
            },
            GrindFocus.Objective => t is PlayArchetype.Breacher or PlayArchetype.Flanker ? 1.6f : 1f,
            _ => 1f,
        };
    }

    private bool Grinds(Agent a, GrindFocus focus, string? tag = null) =>
        IndividualityOn && a.Wants.Grind == focus && (tag is null || string.Equals(a.Wants.GrindTag, tag, StringComparison.Ordinal));

    /// <summary>Grinding sidearm kills: the sidearm comes out and stays out while it has rounds.</summary>
    internal bool SidearmGrind(Agent a) => Grinds(a, GrindFocus.Weapon, "sidearm");
    internal bool KnifeGrind(Agent a) => Grinds(a, GrindFocus.Weapon, "melee") && Ctx.BitMelee != 0;
    internal bool HeadshotGrind(Agent a) => Grinds(a, GrindFocus.Headshots);
    internal bool LongRangeGrind(Agent a) => Grinds(a, GrindFocus.LongRange);
    internal bool TurretGrind(Agent a) => Grinds(a, GrindFocus.Turrets);
    internal bool RocketGrind(Agent a) => Grinds(a, GrindFocus.Explosives, "launcher");

    /// <summary>Charge scores (ShooterModule.Armour.cs): planting for a plant or structure grinder, defusing for a defuse grinder [guess].</summary>
    internal float GrindChargeMult(Agent a, bool defuse) =>
        defuse ? (Grinds(a, GrindFocus.Objective, "defuse") ? 1.8f : 1f)
        : Grinds(a, GrindFocus.Objective, "plant") || (Grinds(a, GrindFocus.Explosives) && a.Wants.GrindTag is null) ? 1.8f : 1f;
}
