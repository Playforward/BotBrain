namespace BotBrain.Core;

/// <summary>The jobs a player may give itself in a shooter, on top of what it is there for (<see cref="MatchMotivation"/>).</summary>
internal enum ShooterRole : byte { None, Raider, Watchdog, Fixer, Strategist, BacklineDuelist, VehicleDevotee }

/// <summary>
/// The shooter's six jobs (V2-C; until then six of the fourteen goals the mind drew). Who takes which follows from what the mind
/// shows of a player and what it is there for; what a job does to it goes back as a <see cref="JobLean"/>.
/// </summary>
internal static class ShooterRoles
{
    public const int Count = 7;

    private static readonly JobLean[] Leans =
    [
        new(MatchAgenda.Raider)
        {
            Hunt = 1.25f, Camp = 0.4f, Objective = 0.9f, Heed = 0.65f, RunsPast = 0.45f, Manner = AttackManner.Rush, Band = PostBand.Forward,
            Plans = [(PlanKind.Raid, 5f), (PlanKind.Prowl, 1f), (PlanKind.Wreck, 1.5f)],
        },
        new(MatchAgenda.Watchdog)
        {
            Chase = 1.25f, Camp = 0.6f, Band = PostBand.Off,
            Plans = [(PlanKind.Patrol, 5f), (PlanKind.HuntPlayer, 0.6f), (PlanKind.Fix, 0.5f)],
        },
        new(MatchAgenda.Fixer) { Band = PostBand.On, Plans = [(PlanKind.Fix, 6f), (PlanKind.Patrol, 1.5f), (PlanKind.StickWith, 0.7f)] },
        new(MatchAgenda.Strategist)
        {
            Objective = 1.25f, Chase = 0.7f, Heed = 1.25f, RunsPast = 0.05f, Band = PostBand.On,
            Plans = [(PlanKind.Take, 5f), (PlanKind.Patrol, 1f), (PlanKind.Fix, 1f), (PlanKind.Wreck, 1.5f)],
        },
        new(MatchAgenda.BacklineDuelist)
        {
            Camp = 1.8f, Chase = 0.5f, Hunt = 0.5f, Objective = 0.75f, Heed = 0.7f, Push = 0.6f, CampPatience = 1.5f, Manner = AttackManner.HangBack,
            Band = PostBand.Off, Alone = true, Plans = [(PlanKind.HoldSpot, 5f), (PlanKind.Patrol, 0.5f)],
        },
        new(MatchAgenda.VehicleDevotee) { Vehicles = 2.2f, Plans = [(PlanKind.Patrol, 1f), (PlanKind.Take, 1f), (PlanKind.Fix, 0.7f)] },
    ];

    public static JobLean? LeanOf(ShooterRole role) => role == ShooterRole.None ? null : Leans[(int)role - 1];

    /// <summary>The job that is one of the fourteen goals; null for a motive.</summary>
    public static JobLean? LeanOf(MatchAgenda agenda) => Array.Find(Leans, l => l.Name == agenda);

    public static ShooterRole RoleOf(JobLean? job) => job is null ? ShooterRole.None : (ShooterRole)(1 + Array.IndexOf(Leans, job));

    /// <summary>
    /// How well each job goes with each motive [guess]: nobody who is minding the ratio raids, and whoever plays to win thinks about it.
    /// Rows by role, columns by <see cref="MatchMotivation"/>.
    /// </summary>
    private static ReadOnlySpan<float> FitOf(ShooterRole role) => role switch
    {
        //                               Win   Top   Grind Grudge Stat  Newb  Side  Vibe
        ShooterRole.Raider =>          [0.3f, 2.2f, 0.6f, 1.4f, 0.0f, 0.0f, 0.3f, 1.6f],
        ShooterRole.Watchdog =>        [1.4f, 1.2f, 0.6f, 0.8f, 0.5f, 0.3f, 0.8f, 0.6f],
        ShooterRole.Fixer =>           [1.8f, 0.3f, 1.2f, 0.2f, 1.0f, 0.4f, 1.2f, 0.5f],
        ShooterRole.Strategist =>      [3.0f, 0.2f, 0.3f, 0.1f, 0.3f, 0.0f, 0.3f, 0.0f],
        ShooterRole.BacklineDuelist => [0.3f, 1.0f, 0.6f, 0.8f, 3.0f, 0.1f, 0.2f, 1.0f],
        ShooterRole.VehicleDevotee =>  [1.0f, 0.9f, 1.2f, 0.4f, 0.6f, 0.7f, 0.8f, 1.8f],
        _ =>                           [1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f],
    };

    /// <summary>How much each job is this player's, None first: that weight is all the motives' shares together, so the jobs keep the part of a side they had.</summary>
    /// <param name="marksmanM">Who would rather fight from further off than this likes a duel from the back line.</param>
    public static void Weigh(in MindFrame mind, bool works, bool vehicles, float marksmanM, ReadOnlySpan<float> shares, Span<float> w)
    {
        w.Clear();
        for (int i = 0; i < shares.Length; i++)
            if (LeanOf((MatchAgenda)i) is { } job)
                w[(int)RoleOf(job)] = MathF.Max(0f, shares[i]) * FitOf(RoleOf(job))[(int)mind.Motivation];
            else
                w[0] += MathF.Max(0f, shares[i]);
        w[(int)ShooterRole.Raider] *= (0.3f + 0.8f * mind.Restless + 0.6f * mind.Closeness) * (mind.Archetype == PlayArchetype.Camper ? 0.1f : mind.Cast == CastKind.Rusher ? 1.8f : 1f);
        w[(int)ShooterRole.Watchdog] *= 0.3f + 0.9f * mind.Restless + 0.5f * mind.TeamFocus;
        w[(int)ShooterRole.Fixer] *= works || vehicles ? 0.2f + 2f * mind.KitHabits(0f).Engineer : 0f;
        w[(int)ShooterRole.Strategist] *= (0.3f + 1.6f * mind.Leadership) * (0.5f + mind.TeamFocus) * (mind.Skill < -0.8f ? 0.3f : 1f);
        w[(int)ShooterRole.BacklineDuelist] *= mind.Archetype switch
        {
            PlayArchetype.Camper => 4f,
            PlayArchetype.Rusher => 0f,
            _ => mind.PreferredRange > marksmanM ? 1.4f : 0.35f,
        };
        w[(int)ShooterRole.VehicleDevotee] *= vehicles ? mind.Archetype == PlayArchetype.Gearhead ? 2f : 1f : 0f;
    }
}

internal sealed partial class ShooterModule
{
    /// <summary>Whether a player has taken on one of the shooter's jobs.</summary>
    internal static bool Does(Agent a, ShooterRole role) => ShooterRoles.RoleOf(a.Mind.Job) == role;

    /// <summary>The job a player gives itself for this match; null for none. The mind asks once it knows what the player is there for.</summary>
    internal JobLean? JobFor(Agent a)
    {
        Span<float> w = stackalloc float[ShooterRoles.Count];
        ShooterRoles.Weigh(a.Mind, _repairs.Length > 0, Ctx.VehiclesActive, MindFrame.MarksmanTasteM, Mind.PlansOn ? PlanT.GoalWeights : AgendaT.Weights, w);
        // A side with plenty of one job already has less room for one more.
        int mates = 0;
        Span<int> have = stackalloc int[ShooterRoles.Count];
        foreach (Agent m in _agents)
        {
            if (m == a || m.Team != a.Team)
                continue;
            mates++;
            have[(int)ShooterRoles.RoleOf(m.Mind.Job)]++;
        }
        float total = 0;
        foreach (float x in w)
            total += x;
        if (mates >= 4 && total > 0)
            for (int i = 1; i < w.Length; i++)
                if (have[i] / (float)mates > 1.5f * w[i] / total)
                    w[i] *= 0.4f;
        total = 0;
        foreach (float x in w)
            total += x;
        float roll = Ctx.IndivFloat(a) * total;
        for (int i = 0; i < w.Length; i++)
        {
            if (roll < w[i])
                return ShooterRoles.LeanOf((ShooterRole)i);
            roll -= w[i];
        }
        return null;
    }
}
