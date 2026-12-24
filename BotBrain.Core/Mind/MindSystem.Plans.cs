using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class MindSystem
{
    public bool PlansOn => IndividualityOn && PlanT.Enabled;

    /// <summary>A trait as it is right now: its own, moved by how it feels and by a slow drift of its own through the match.</summary>
    internal float TraitNow(Agent a, float trait, float withDrive = 0f)
    {
        float drift = MathF.Sin((float)(_now - Ctx.StartedAt) / 47f + PersonaHash.Float(a.P.Seed, "char_drift", 0f, 6.28f));
        return Math.Clamp(trait + withDrive * FeltDrive(a) + 0.12f * drift, 0f, 1f);
    }

    /// <summary>How it attacks, by what it wants from the match: over its own nature.</summary>
    private AttackManner GoalManner(Agent a, AttackManner own) => !PlansOn ? own : a.Wants.Job?.Manner
        ?? (a.Wants.After(MatchMotivation.TopScorer) ? AttackManner.Rush : a.Wants.After(MatchMotivation.StatProtector) ? AttackManner.HangBack : own);

    /// <summary>Where it stands when it defends, by what it wants from the match: out where the enemy comes from, or close in.</summary>
    internal PostBand GoalBand(Agent a, PostBand own) => !PlansOn || a.P.Cast == CastKind.Holder ? own : a.Wants.Job?.Band
        ?? (a.Wants.After(MatchMotivation.TopScorer) || a.Wants.After(MatchMotivation.GrudgeHunter) ? PostBand.Forward : own);

    public void EndPlan(Agent a, string why)
    {
        if (a.Plan.Kind == PlanKind.None)
            return;
        RecordIndividual(a, "plan_end", a.Plan.Kind.ToString(), why);
        if (a.Hunting.Reason == HuntReason.Plan)
            a.Hunting.Reason = HuntReason.None;
        a.Plan.Last = a.Plan.Kind;
        a.Plan.Kind = PlanKind.None;
        a.Plan.Entity = 0;
        a.Plan.Note = null;
        a.Plan.ThinkAt = _now + IndivRange(a, 3f, 12f);
        a.NeedsDecision = true;
    }

    /// <summary>A plan came off: it is pleased, and on to the next.</summary>
    public void PlanDone(Agent a, string why)
    {
        Stats.PlansDone++;
        Feel(a, why, pride: 0.2f);
        EndPlan(a, why);
    }

    /// <summary>A death: the stubborn go again, the others think of something else.</summary>
    public void PlanDeath(Agent a)
    {
        if (a.Plan.Kind == PlanKind.None)
            return;
        if (++a.Plan.Deaths <= 1 + (int)(3f * a.Char.Stubborn))
            return;
        Stats.PlansGivenUp++;
        EndPlan(a, $"died {a.Plan.Deaths} times at it");
    }

    internal void PlanDeathForTest(Agent a) => PlanDeath(a);

    /// <summary>A kill: that was the one it wanted.</summary>
    public void PlanKill(Agent a, uint victim)
    {
        if (a.Plan.Kind == PlanKind.HuntPlayer && a.Plan.Entity == victim)
            PlanDone(a, "got them");
    }

    /// <summary>An objective changed hands: done, for those of the side that took it who were set on that.</summary>
    public void PlanObjective(int site, int owner)
    {
        if (!PlansOn)
            return;
        foreach (Agent a in _agents)
            if (a.Plan.Kind == PlanKind.Take && a.Plan.Site == site && a.Team == owner)
                PlanDone(a, "took it");
    }

    /// <summary>The teammate it is set on going about with, or the one it would choose: a friend first, else someone good who is close.</summary>
    internal Agent? MateToStickWith(Agent a)
    {
        if (a.Plan.Kind == PlanKind.StickWith)
        {
            foreach (Agent m in _agents)
                if (m.EntityId == a.Plan.Entity && m.Team == a.Team && m != a)
                    return m; // dead or not: they come back
            return null;
        }
        if (a.EntityIndex < 0)
            return null;
        Vector2 position = PositionOf(a.EntityIndex);
        Agent? best = null;
        float bestScore = 0;
        foreach (Agent m in _agents)
        {
            if (m == a || m.Team != a.Team || !m.Alive || m.EntityIndex < 0 || m.Vehicle.Mode != ControlMode.FootShooter
                || m.Plan.Kind == PlanKind.StickWith || m.Wants.Job is { Alone: true })
                continue;
            float d = Vector2.Distance(position, PositionOf(m.EntityIndex));
            if (d > Scaled(90f))
                continue;
            float score = (1f + 4f * EdgeOf(a, m.EntityId, RelationKind.Friend) + (a.Social.Party >= 0 && a.Social.Party == m.Social.Party ? 2f : 0f)
                + 0.4f * Math.Clamp(m.P.Skill, -1f, 2f)) / (1f + d / Scaled(30f));
            if (score > bestScore)
            {
                bestScore = score;
                best = m;
            }
        }
        return best;
    }

    /// <summary>How much it would like each kind of plan, before what is possible right now.</summary>
    internal void PlanWants(Agent a, Span<float> w)
    {
        w.Clear();
        // With a job as well the motive still says something: what it is there for shows between the jobs.
        void Add(Span<float> to, float share, params ReadOnlySpan<(PlanKind Kind, float Want)> wants)
        {
            foreach ((PlanKind kind, float want) in wants)
                to[(int)kind] += share * want;
        }
        if (a.Wants.Job is { } job)
            Add(w, 1f, job.Plans);
        if (!a.Wants.JobOnly)
        {
            float share = a.Wants.Job is null ? 1f : 0.7f * BesideJob;
            switch (a.Wants.Motive)
            {
                case MatchMotivation.PlayToWin: Add(w, share, (PlanKind.Take, 3f), (PlanKind.Patrol, 1.5f), (PlanKind.Fix, 0.7f), (PlanKind.Wreck, 0.7f)); break;
                case MatchMotivation.TopScorer: Add(w, share, (PlanKind.Prowl, 4f), (PlanKind.HuntPlayer, 1f), (PlanKind.Raid, 1f), (PlanKind.Patrol, 0.5f)); break;
                case MatchMotivation.Sidekick: Add(w, share, (PlanKind.StickWith, 6f), (PlanKind.Patrol, 1f)); break;
                case MatchMotivation.LostNewbie: Add(w, share, (PlanKind.StickWith, 3f), (PlanKind.Wander, 2f), (PlanKind.Patrol, 1f)); break;
                case MatchMotivation.GrudgeHunter: Add(w, share, (PlanKind.HuntPlayer, 6f), (PlanKind.Prowl, 1.5f), (PlanKind.Patrol, 1f)); break;
                case MatchMotivation.StatProtector: Add(w, share, (PlanKind.HoldSpot, 2f), (PlanKind.Patrol, 2f)); break;
                case MatchMotivation.JustVibing: Add(w, share, (PlanKind.Wander, 3f), (PlanKind.Prowl, 1.5f), (PlanKind.Raid, 1f), (PlanKind.StickWith, 1f), (PlanKind.HuntPlayer, 0.7f)); break;
                case MatchMotivation.ChallengeGrinder:
                    switch (a.Wants.Grind)
                    {
                        case GrindFocus.Medic: Add(w, share, (PlanKind.StickWith, 3f), (PlanKind.Patrol, 1f)); break;
                        case GrindFocus.Repair: Add(w, share, (PlanKind.Fix, 6f), (PlanKind.Patrol, 1f)); break;
                        case GrindFocus.Explosives: Add(w, share, (PlanKind.Wreck, 5f), (PlanKind.Prowl, 1f)); break;
                        case GrindFocus.Objective: Add(w, share, (PlanKind.Take, 5f), (PlanKind.Wreck, 2f), (PlanKind.Patrol, 1f)); break;
                        case GrindFocus.LongRange: Add(w, share, (PlanKind.HoldSpot, 4f), (PlanKind.Patrol, 1f)); break;
                        default: Add(w, share, (PlanKind.Prowl, 4f), (PlanKind.Patrol, 1f)); break;
                    }
                    break;
            }
        }
        if (Ctx.KillRace)
            RaceWants(a, w); // ShooterModule.Race.cs
        else if (Ctx.PlaysZone(a))
            w[(int)PlanKind.CutOff] = 0.5f * w[(int)PlanKind.Raid] + 0.2f * w[(int)PlanKind.Take];
        Character c = a.Char;
        float drive = FeltDrive(a);
        w[(int)PlanKind.HuntPlayer] = (w[(int)PlanKind.HuntPlayer] + 1.2f * a.Felt.Anger) * (0.3f + 1.7f * c.Spiteful);
        w[(int)PlanKind.StickWith] *= 0.3f + 1.4f * c.Loyal;
        w[(int)PlanKind.Patrol] *= 0.5f + c.Restless;
        w[(int)PlanKind.Prowl] *= (0.5f + c.Greedy) * MathF.Exp(0.5f * drive);
        w[(int)PlanKind.Raid] *= (0.5f + c.Restless) * MathF.Exp(0.6f * drive);
        w[(int)PlanKind.Take] *= 0.6f + 0.8f * c.Dutiful;
        w[(int)PlanKind.HoldSpot] *= (0.3f + 1.6f * a.P.Camper) * (1.5f - c.Restless) * MathF.Exp(-0.5f * drive);
        w[(int)PlanKind.Wander] *= 0.4f + 1.2f * c.Nosy;
        w[(int)PlanKind.HoldArea] *= 0.6f + 0.8f * c.Dutiful;
        w[(int)PlanKind.CutOff] *= 0.5f + c.Sly;
        if (a.Plan.Last != PlanKind.None)
            w[(int)a.Plan.Last] *= 0.4f + 0.5f * c.Stubborn; // a change is as good as a rest
    }

    // ---- Round the objective. ----

    /// <summary>How long it stays put at a post, against the usual: the restless a third of it, the settled longer.</summary>
    internal float DwellMult(Agent a) => !PlansOn ? 1f
        : a.Plan.Kind == PlanKind.Patrol ? 0.35f
        : a.P.Cast == CastKind.Holder || a.Plan.Kind == PlanKind.HoldSpot ? 1.2f : 1.25f - 0.95f * TraitNow(a, a.Char.Restless, 0.2f);
}
