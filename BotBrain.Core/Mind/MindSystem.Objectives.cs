using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class MindSystem
{
    /// <summary>The patient, watching styles that prefer the defender seat (as <see cref="ShooterModule.BalanceRoles"/> reads them).</summary>
    internal static bool WantsDefendSeat(Agent a) =>
        a.P.Cast == CastKind.Holder
        || a.P.Archetype is PlayArchetype.Camper or PlayArchetype.Gearhead or PlayArchetype.Medic;

    // ---- the attackers' mix (2026-11-24) ----
    // The before (a live match and the sandbox alike): 0 rushers,
    // 7 middle, 56 hang-backs by median distance, 3% of attacker time within
    // 10 m of the target — every attacker approached the same way, 60–150 m
    // out, poking. Three groups drawn by persona, the shares settings checked
    // by a test over drawn personas (the bands' pattern, static over the
    // persona so it is checkable):
    //   rush     ~a fifth [guess]  — high Rush and bold: straight back at the
    //     objective after every death, by the route it knows, to within ~13 m
    //     of the stand; dies a lot, and that is the point;
    //   hang-back ~a quarter [guess] — the overwatch style and the timid
    //     slayers: holds 45–85 m out on its approach way, at a spot with a
    //     sight line to the objective, picking at defenders with the
    //     existing engage;
    //   middle   — the rest: closer than 45 m way in, fights its
    //     way in as now.

    /// <summary>
    /// Which of the three attackers' manners this persona plays. Static over
    /// the persona, so the share test can check it over drawn personas. Each
    /// manner is a lean with a stable per-persona draw on top (the
    /// Persona.Affinity pattern — the share is a drawn setting, not a
    /// threshold accident):
    ///   rush — how ready it is to run at gunfire (Rush) carried by how bold
    ///     it is, [guess weights];
    ///   hang-back — the overwatch style outright, the slayer's own pull,
    ///     and the timid of any style leaning out, [guess weights]. The two
    ///     styles the plan names top out at about 18% of personas, so
    ///     the very timid make up the rest of the quarter.
    /// </summary>
    private const float RusherScoreNeed = 0.85f;
    private const float HangBackScoreNeed = 0.55f;

    internal static AttackManner MannerOf(Persona p)
    {
        if (p.Cast == CastKind.Rusher || p.Archetype == PlayArchetype.Rusher)
            return AttackManner.Rush;
        if (p.Cast == CastKind.StatPadder || p.Archetype == PlayArchetype.Camper)
            return AttackManner.HangBack;
        float roll = PersonaHash.Float(p.Seed, "approach_band", -1f, 1f);
        float back = (p.Archetype == PlayArchetype.Gearhead ? 0.8f : 0f)
            + (p.Archetype == PlayArchetype.Duelist ? 0.35f : 0f)
            - 0.45f * Math.Clamp(p.Boldness, -2f, 2f);
        if (back + 0.25f * roll >= HangBackScoreNeed)
            return AttackManner.HangBack;
        float rush = p.Rush + 0.3f * Math.Clamp(p.Boldness, -2f, 2f);
        if (rush + 0.25f * roll >= RusherScoreNeed)
            return AttackManner.Rush;
        return AttackManner.Middle;
    }

    // ---- the three standing bands (2026-11-24) ----
    //  CloseCap (8) and CloseSoft (4) are retired here: the ring
    // filling up decided who went deep, and the live match showed what that
    // built — 2.7% of defender time on the objective, 37.9% forward. Now the
    // persona draws one of three bands and the shares are the knob:
    //   on the objective  ~55% [guess] — anchor and
    //     objective styles, posts around the stand spot itself;
    //   just off it       ~30% [guess] — overwatch and the patient, facing a
    //     way in (ThreatYaw's approaches);
    //   forward           ~15% [guess] — slayer and the bold, out along the
    //     ApproachRoutes (deep posts).
    // The styles' population shares fix 25/15/15 of it; the rest (all-rounder,
    // wanderer) lean by temperament, and the two thresholds below set the
    // shares (population arithmetic, 2026-11-24: about 51 on / 27 off / 21
    // forward [guess, checked by the bands test]). Crowd-driven deep posting
    // survives as the band draw's fallback: a band with no free post is
    // served by the next one out, so a genuinely crowded site still spreads.

    /// <summary>[guess] A neutral player this bold (temperament, about 1 sigma) prefers a forward post.</summary>
    private const float BandForwardBold = 1.0f;
    /// <summary>[guess] A neutral player this patient prefers a just-off post.</summary>
    private const float BandOffPatience = 0.5f;

    /// <summary>Which band this player's posts are drawn in: the style where it fixes one, temperament otherwise, one lean per persona for the whole match. Static over the persona, so the shares are checkable over drawn personas.</summary>
    internal static PostBand BandOf(Persona p)
    {
        // The Holder's lane is just off the objective, not on the console
        // crowd: the off band covers a way in without standing in it.
        if (p.Cast == CastKind.Holder)
            return PostBand.Off;
        switch (p.Archetype)
        {
            case PlayArchetype.Breacher or PlayArchetype.Medic or PlayArchetype.Gearhead: return PostBand.On;
            case PlayArchetype.Camper or PlayArchetype.Menace: return PostBand.Off;
            case PlayArchetype.Rusher or PlayArchetype.Duelist: return PostBand.Forward;
        }
        if (p.Boldness >= BandForwardBold)
            return PostBand.Forward;   // the bold
        if (p.Patience >= BandOffPatience)
            return PostBand.Off;       // the patient
        return PostBand.On;            // the rest crowd the objective, as people did
    }
}
