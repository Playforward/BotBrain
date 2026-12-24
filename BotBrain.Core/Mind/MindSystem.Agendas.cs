using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class MindSystem
{
    internal const int AgendaKinds = 14;

    /// <summary>Asks the kind of game being played for a job for a player whose motive is settled; null, or null back, for none.</summary>
    internal Func<Agent, JobLean?>? JobFor;

    /// <summary>[guess] How much of a motive's lean is left when there is a job as well: both show, and neither twice over.</summary>
    private const float BesideJob = 0.5f;

    /// <summary>A motive's multiplier: all of it, some of it beside a job, none of it where the job took its place.</summary>
    private static float Lean(Agent a, float mult) => a.Wants.Job is null ? mult : a.Wants.JobOnly ? 1f : MathF.Pow(mult, BesideJob);

    /// <summary>
    /// What a player is there for (<see cref="AgendaSystem"/>), then the job the kind of game gives it. Before V2-C's profile, one
    /// goal of fourteen (<see cref="DrawOneAgenda"/>).
    /// </summary>
    private void DrawAgenda(Agent a)
    {
        a.Char = Character.Of(a.P);
        if (a.P.Profile is not { } profile)
            DrawOneAgenda(a);
        else
        {
            Span<float> w = stackalloc float[AgendaSystem.Motives];
            AgendaSystem.Weigh(profile, a.P.Archetype, a.P.Cast, a.Tonight.Familiarity, a.Social.LoneWolf, a.Social.Party >= 0, PlansOn ? PlanT.GoalWeights : AgendaT.Weights, w);
            switch (a.Tonight.Session)
            {
                case SessionCondition.LockedIn: w[(int)MatchMotivation.PlayToWin] *= 1.6f; w[(int)MatchMotivation.JustVibing] *= 0.4f; break;
                case SessionCondition.Chilling: w[(int)MatchMotivation.JustVibing] *= 1.8f; w[(int)MatchMotivation.PlayToWin] *= 0.7f; break;
                case SessionCondition.AlreadyTilted: w[(int)MatchMotivation.GrudgeHunter] *= 1.8f; break;
                case SessionCondition.Tired: w[(int)MatchMotivation.StatProtector] *= 1.3f; w[(int)MatchMotivation.JustVibing] *= 1.3f; break;
            }
            // A lobby where everyone already grinds or vibes has less room for one more.
            int mates = 0;
            Span<int> have = stackalloc int[AgendaSystem.Motives];
            foreach (Agent m in _agents)
            {
                if (m == a || m.Team != a.Team)
                    continue;
                mates++;
                have[(int)m.Wants.Motive]++;
            }
            float total = 0;
            foreach (float x in w)
                total += x;
            if (mates >= 4 && total > 0)
                for (int i = 1; i < w.Length; i++)
                    if (have[i] / (float)mates > 1.5f * w[i] / total)
                        w[i] *= 0.4f;
            // Friends in a party mostly want the same thing out of the match [guess].
            if (PartyMateOf(a) is { } mate && Ctx.IndivFloat(a) < PartyShareChance)
                w[(int)mate.Wants.Motive] *= 6f;
            total = 0;
            foreach (float x in w)
                total += x;
            float roll = Ctx.IndivFloat(a) * total;
            a.Wants.Motive = MatchMotivation.PlayToWin;
            for (int i = 0; i < w.Length; i++)
            {
                if (roll < w[i])
                {
                    a.Wants.Motive = (MatchMotivation)i;
                    break;
                }
                roll -= w[i];
            }
            a.Wants.JobOnly = false;
            a.Wants.Job = null;
            a.Wants.Job = JobFor?.Invoke(a);
        }
        DrawGrind(a);
        Stats.Agendas[(int)a.Wants.Agenda]++;
    }

    /// <summary>The older way: one goal of fourteen, motives and a shooter's jobs alike (<see cref="IndividualityTuning.UnifiedProfile"/> off).</summary>
    private void DrawOneAgenda(Agent a)
    {
        Span<float> w = stackalloc float[AgendaKinds];
        float[] base_ = PlansOn ? PlanT.GoalWeights : AgendaT.Weights;
        for (int i = 0; i < w.Length; i++)
            w[i] = i < base_.Length ? MathF.Max(0f, base_[i]) : 0f;
        Persona p = a.P;
        // Persona: who would want what.
        w[(int)MatchAgenda.LostNewbie] *= (p.Skill < -0.6f ? 3f : p.Skill < 0f ? 1f : 0.15f) * (a.Tonight.Familiarity < 0.3f ? 2f : a.Tonight.Familiarity > 0.6f ? 0.2f : 1f);
        w[(int)MatchAgenda.GrudgeHunter] *= 0.6f + 1.8f * p.Grudge + (p.Composure < 0 ? 0.5f : 0f)
            + (p.Archetype is PlayArchetype.Duelist or PlayArchetype.Flanker ? 0.6f : 0f);
        w[(int)MatchAgenda.BacklineDuelist] *= p.Archetype == PlayArchetype.Camper ? 4f : p.PreferredRange > MindFrame.MarksmanTasteM ? 1.4f : 0.35f;
        w[(int)MatchAgenda.VehicleDevotee] *= Ctx.VehiclesActive ? (p.Archetype == PlayArchetype.Gearhead ? 2f : 1f) : 0f;
        w[(int)MatchAgenda.StatProtector] *= p.Cast switch { CastKind.StatPadder => 5f, CastKind.Holder => 1.5f, CastKind.Rusher => 0.15f, _ => 1f };
        w[(int)MatchAgenda.JustVibing] *= p.Archetype is PlayArchetype.Casual or PlayArchetype.Wildcard ? 2.5f : 1f;
        w[(int)MatchAgenda.ChallengeGrinder] *= p.Archetype is PlayArchetype.Gearhead or PlayArchetype.Medic ? 1.8f : 1f;
        w[(int)MatchAgenda.PlayToWin] *= (p.Obedience > 0.6f ? 1.3f : 1f) * (p.Archetype is PlayArchetype.Breacher or PlayArchetype.Medic ? 1.3f : 1f);
        Character c = a.Char;
        w[(int)MatchAgenda.TopScorer] *= 0.3f + 1.4f * c.Greedy;
        w[(int)MatchAgenda.Strategist] *= (0.3f + 1.6f * p.Leadership) * (0.5f + c.Dutiful) * (p.Skill < -0.8f ? 0.3f : 1f);
        w[(int)MatchAgenda.Raider] *= (0.3f + 0.8f * c.Restless + 0.6f * c.Closeness) * (p.Archetype == PlayArchetype.Camper ? 0.2f : p.Cast == CastKind.Rusher ? 1.8f : 1f);
        w[(int)MatchAgenda.Watchdog] *= 0.3f + 0.9f * c.Restless + 0.5f * c.Dutiful;
        w[(int)MatchAgenda.Fixer] *= _repairs.Length > 0 || Ctx.VehiclesActive ? 0.2f + 2f * GearHabits.Of(p).Engineer : 0f;
        w[(int)MatchAgenda.Sidekick] *= a.Social.LoneWolf ? 0f : (0.2f + 1.6f * c.Loyal) * (a.Social.Party >= 0 ? 1.6f : 1f);
        // Tonight.
        switch (a.Tonight.Session)
        {
            case SessionCondition.LockedIn: w[(int)MatchAgenda.PlayToWin] *= 1.6f; w[(int)MatchAgenda.JustVibing] *= 0.4f; break;
            case SessionCondition.Chilling: w[(int)MatchAgenda.JustVibing] *= 1.8f; w[(int)MatchAgenda.PlayToWin] *= 0.7f; break;
            case SessionCondition.AlreadyTilted: w[(int)MatchAgenda.GrudgeHunter] *= 1.8f; break;
            case SessionCondition.Tired: w[(int)MatchAgenda.StatProtector] *= 1.3f; w[(int)MatchAgenda.JustVibing] *= 1.3f; break;
        }
        // The team: a lobby where everyone already grinds or vibes has less room for one more.
        int mates = 0;
        Span<int> have = stackalloc int[AgendaKinds];
        foreach (Agent m in _agents)
        {
            if (m == a || m.Team != a.Team)
                continue;
            mates++;
            have[(int)m.Wants.Agenda]++;
        }
        if (mates >= 4)
        {
            float total0 = 0;
            foreach (float x in w)
                total0 += x;
            for (int i = 1; i < w.Length; i++)
            {
                float expected = total0 > 0 ? w[i] / total0 : 0;
                float share = have[i] / (float)mates;
                if (share > expected * 1.5f)
                    w[i] *= 0.4f;
            }
        }
        // Friends in a party mostly want the same thing out of the match [guess].
        if (PartyMateOf(a) is { } partyMate && Ctx.IndivFloat(a) < PartyShareChance)
            w[(int)partyMate.Wants.Agenda] *= 6f;
        float total = 0;
        foreach (float x in w)
            total += x;
        float roll = Ctx.IndivFloat(a) * total;
        a.Wants.Agenda = MatchAgenda.PlayToWin;
        for (int i = 0; i < w.Length; i++)
        {
            if (roll < w[i])
            {
                a.Wants.Agenda = (MatchAgenda)i;
                break;
            }
            roll -= w[i];
        }
    }

    /// <summary>What someone out for a challenge grinds, until the game's own awards say (MindSystem.Challenges.cs).</summary>
    private void DrawGrind(Agent a)
    {
        Persona p = a.P;
        a.Wants.Grind = GrindFocus.None;
        a.Wants.GrindTag = a.Wants.GrindAward = null;
        if (a.Wants.After(MatchMotivation.ChallengeGrinder))
        {
            GearHabits habits = GearHabits.Of(p);
            float medic = 0.4f + habits.Medic + (p.Archetype == PlayArchetype.Medic ? 0.8f : 0f);
            float repair = _repairs.Length > 0 || Ctx.VehiclesActive ? 0.4f + habits.Engineer : 0f;
            float boom = 0.6f + (p.Archetype is PlayArchetype.Menace or PlayArchetype.Gearhead ? 0.8f : 0f);
            float r = Ctx.IndivFloat(a) * (medic + repair + boom);
            a.Wants.Grind = r < medic ? GrindFocus.Medic : r < medic + repair ? GrindFocus.Repair : GrindFocus.Explosives;
        }
    }

    private LeaderCadence CadenceOf(Agent a)
    {
        float hyper = 0.25f + 0.5f * a.P.Initiative;
        float distracted = 0.2f + (a.Tonight.Session is SessionCondition.Distracted or SessionCondition.Chilling ? 0.3f : 0f)
            + (a.P.Archetype == PlayArchetype.Casual ? 0.2f : 0f);
        float roll = PersonaHash.Unit(a.P.Seed ^ Ctx.Options.Seed, "leader_cadence") * (hyper + distracted + 0.6f);
        return roll < hyper ? LeaderCadence.Hyperactive : roll < hyper + distracted ? LeaderCadence.Distracted : LeaderCadence.Balanced;
    }

    /// <summary>A leader's think interval multiplier (ShooterModule.Leaders.cs NextLeadThink).</summary>
    internal float CadenceMult(Agent a) => !IndividualityOn ? 1f : a.Tonight.Cadence switch
    {
        LeaderCadence.Hyperactive => AgendaT.HyperactiveLeadMult,
        LeaderCadence.Distracted => AgendaT.DistractedLeadMult,
        _ => 1f,
    };

    /// <summary>
    /// The squad layer's messiness: an order is weighed through the
    /// follower's agenda — a player out for a grudge, vibing or guarding its
    /// ratio hears it less; a play-to-win player and a lost newbie (who
    /// wants telling) more.
    /// </summary>
    internal static float AgendaHeedMult(Agent a) => (a.Wants.Job?.Heed ?? 1f) * Lean(a, a.Wants.Motive switch
    {
        MatchMotivation.PlayToWin => 1.15f,
        MatchMotivation.LostNewbie => 1.1f,
        MatchMotivation.JustVibing => 0.5f,
        MatchMotivation.GrudgeHunter => a.Wants.GrudgeLivesLeft > 0 ? 0.4f : 0.9f,
        MatchMotivation.StatProtector => 0.8f,
        MatchMotivation.TopScorer => 0.65f,
        _ => 1f,
    });

    /// <summary>The agenda's and the night's lean on the options Decide weighs (after DecisionEngine.ComputeBias).</summary>
    public void ApplyIndividualityBias(Agent a, ref AgentBias bias)
    {
        if (!IndividualityOn)
            return;
        bias.ObjectiveMult *= SessionObjectiveMult(a);
        // What it likes doing, and what it feels like doing (MindSystem.Feelings.cs).
        float taste = FeelT.TasteSpread;
        bias.ChaseMult *= Taste(a, "taste_chase", taste);
        bias.HuntMult *= Taste(a, "taste_hunt", taste);
        bias.CampMult *= Taste(a, "taste_camp", taste) * FeelCampMult(a);
        bias.ObjectiveMult *= Taste(a, "taste_objective", 0.4f * taste);
        (float objective, float chase, float hunt, float camp) = a.Wants.Motive switch
        {
            MatchMotivation.PlayToWin => (1.1f, 1f, 1f, 1f),
            MatchMotivation.LostNewbie => (1f, 0.8f, 0.5f, 0.6f),
            MatchMotivation.GrudgeHunter when a.Wants.GrudgeLivesLeft > 0 => (0.7f, 1f, 1.9f, 1f),
            MatchMotivation.StatProtector => (0.7f, 0.7f, 1f, 1.3f),
            MatchMotivation.JustVibing => (0.75f, 1.15f, 1.1f, 1f),
            MatchMotivation.TopScorer => (0.8f, 1.35f, 1.3f, 1f),
            _ => (1f, 1f, 1f, 1f),
        };
        bias.ObjectiveMult *= Lean(a, objective);
        bias.ChaseMult *= Lean(a, chase);
        bias.HuntMult *= Lean(a, hunt);
        bias.CampMult *= Lean(a, camp);
        if (a.Wants.Job is { } job)
        {
            bias.ObjectiveMult *= job.Objective;
            bias.ChaseMult *= job.Chase;
            bias.HuntMult *= job.Hunt;
            bias.CampMult *= job.Camp;
        }
        if (a.Tonight.Familiarity > 0.7f)
            bias.CampMult *= 1.15f; // knows the good spots
        switch (a.Wants.Collapse)
        {
            case CollapseResponse.DesperatePush:
                bias.ObjectiveMult *= 1.35f;
                bias.CampMult *= 0.5f;
                break;
            case CollapseResponse.PullBack:
                bias.ObjectiveMult *= 0.6f;
                bias.CampMult *= 1.6f;
                bias.ChaseMult *= 0.6f;
                break;
            case CollapseResponse.Chaos:
                bias.ChaseMult *= 1.3f;
                bias.HuntMult *= 1.3f;
                bias.ObjectiveMult *= 0.85f;
                break;
        }
    }

    // ---- Individuality's share of the mood multipliers (MindSystem.Moods.cs). 1 when nothing applies. ----

    private float IndivChaseMult(Agent a) => !IndividualityOn ? 1f : SessionChaseMult(a)
        * (a.Wants.Collapse == CollapseResponse.Chaos ? 1.2f : 1f);

    private float IndivHuntMult(Agent a) => !IndividualityOn ? 1f
        : (a.Wants.GrudgeLivesLeft > 0 && a.Hunting.Reason == HuntReason.Revenge ? 1.5f : 1f) * (a.Tonight.Session == SessionCondition.Tired ? 0.9f : 1f);

    private float IndivHoldMult(Agent a) => !IndividualityOn ? 1f : SessionHoldMult(a)
        * (a.Wants.After(MatchMotivation.StatProtector) ? 0.85f : 1f)
        * (a.Wants.Collapse == CollapseResponse.DesperatePush ? 1.2f : 1f);

    internal float IndivPushMult(Agent a) => !IndividualityOn ? 1f
        : (a.Wants.Grind is GrindFocus.Objective or GrindFocus.Fighting ? 1.25f : 1f) * ((a.Wants.Job?.Push ?? 1f) * Lean(a, a.Wants.Motive switch { MatchMotivation.StatProtector => 0.7f, MatchMotivation.LostNewbie => 0.85f, _ => 1f }))
        * a.Wants.Collapse switch { CollapseResponse.DesperatePush => 1.3f, CollapseResponse.PullBack => 0.6f, CollapseResponse.Chaos => 1.2f, _ => 1f };

    private float IndivPauseMult(Agent a) => !IndividualityOn ? 1f : SessionPauseMult(a)
        * (a.Wants.After(MatchMotivation.JustVibing) ? 1.2f : 1f) * (a.Wants.Collapse == CollapseResponse.DesperatePush ? 0.6f : 1f);

    private float IndivCampPatienceMult(Agent a) => !IndividualityOn ? 1f
        : a.Wants.Job is { CampPatience: not 1f and var patience } ? patience : a.Tonight.Session == SessionCondition.Chilling ? 0.85f : 1f;

    /// <summary>Gear's throw chance (ShooterModule.Gear.Throw.cs): an explosives grinder and a collapsing wild side throw more.</summary>
    internal float IndivThrowMult(Agent a) => !IndividualityOn ? 1f
        : (a.Wants.Grind == GrindFocus.Explosives && a.Wants.GrindTag is null or "frag" ? 1.5f : 1f) * (a.Wants.Collapse == CollapseResponse.Chaos ? 1.6f : 1f);

    /// <summary>A throw's scatter: a rattled, low-composure or tired hand misses wider.</summary>
    internal float IndivThrowScatter(Agent a) => !IndividualityOn ? 1f
        : a.P.Composure < -0.3f || a.Tonight.Session == SessionCondition.Tired ? _tuning.Individuality.Tells.ShakyThrowMult : 1f;

    /// <summary>Assist and repair scores (ShooterModule.Gear.cs): a grinder at its own challenge, even at some risk.</summary>
    internal float GrindAssistMult(Agent a) => IndividualityOn && a.Wants.Grind == GrindFocus.Medic ? 1.6f : 1f;
    internal float GrindRepairMult(Agent a) => IndividualityOn && a.Wants.Grind == GrindFocus.Repair ? 1.6f : 1f;

    /// <summary>Walking to a vehicle (VehicleRacingModule.Guns.cs): a devotee goes further for one and keeps it.</summary>
    internal float VehicleDevoteeMult(Agent a) => !IndividualityOn ? 1f
        : a.Wants.Job is { Vehicles: not 1f and var keen } ? keen : a.Wants.Grind == GrindFocus.Vehicles ? 2.2f : 1f;

    /// <summary>
    /// A stat protector backs off a fight early when hurt (Decide's
    /// visible-enemy branch): low health and the enemy not on top of it.
    /// </summary>
    public bool StatProtectorBreakOff(Agent a, float nearest)
    {
        if (!IndividualityOn || !a.Wants.After(MatchMotivation.StatProtector) || a.EntityIndex < 0 || nearest < 12f)
            return false;
        ref EntityRecord me = ref _entities[a.EntityIndex];
        if (me.Health == 255 || me.Health > 0.4f * 254)
            return false;
        if (_now < a.Combat.BreakOffAt)
            return true;
        a.Combat.BreakOffAt = _now + 2.5;
        Stats.AgendaBreakOffs++;
        return true;
    }

    // ---- The grudge ----

    /// <summary>
    /// A death (OnAgentDied, after the relationship web had its say): a
    /// grudge hunter killed by someone it did not see (from cover or the
    /// side) locks onto that killer's area for 3–5 lives, whatever the web
    /// decided. A new grudge needs the old one spent.
    /// </summary>
    public void AgendaDeath(Agent a, int killer, Vector2 at)
    {
        if (!IndividualityOn || !a.Wants.After(MatchMotivation.GrudgeHunter))
            return;
        uint killerId = _entities[killer].Id;
        if (a.Wants.GrudgeLivesLeft <= 0 || a.Wants.GrudgeEntity == killerId)
        {
            int t = FindTrack(a, killerId);
            bool unseen = t < 0 || a.Perception.Tracks[t].State != TrackState.Visible;
            if (a.Wants.GrudgeEntity != killerId && !unseen)
                return;
            if (a.Wants.GrudgeEntity != killerId)
            {
                a.Wants.GrudgeEntity = killerId;
                a.Wants.GrudgeLivesLeft = AgendaT.GrudgeLivesMin + (int)(Ctx.IndivFloat(a) * (AgendaT.GrudgeLivesMax - AgendaT.GrudgeLivesMin + 1));
                Stats.Grudges++;
                a.Wants.Note = "grudge: hunting its killer";
                RecordIndividual(a, "grudge", killerId.ToString(), $"{a.Wants.GrudgeLivesLeft} lives");
            }
        }
        if (a.Wants.GrudgeEntity != killerId)
            return;
        a.Social.RevengePending = true;
        a.Social.RevengeEntity = killerId;
        a.Social.RevengePoint = at;
        a.Social.RevengeZ = _entities[killer].Z;
    }

    /// <summary>At a spawn: one life of the grudge spent; while it lasts the revenge hunt is owed.</summary>
    public void AgendaSpawned(Agent a)
    {
        if (a.Wants.GrudgeLivesLeft <= 0)
            return;
        a.Wants.GrudgeLivesLeft--;
        if (a.Wants.GrudgeLivesLeft <= 0)
        {
            a.Wants.GrudgeEntity = 0;
            a.Wants.Note = null;
            RecordIndividual(a, "grudge_end", "gave up", null);
        }
    }

    /// <summary>The kill feed: a grudge hunter that gets its killer is avenged.</summary>
    public void AgendaKill(Agent a, uint victimId)
    {
        if (a.Wants.GrudgeLivesLeft > 0 && a.Wants.GrudgeEntity == victimId)
        {
            a.Wants.GrudgeLivesLeft = 0;
            a.Wants.GrudgeEntity = 0;
            a.Wants.Note = null;
            Stats.GrudgesSettled++;
            RecordIndividual(a, "grudge_end", "avenged", null);
        }
    }

    // ---- The scoreboard collapse ----

    /// <summary>
    /// Once a second: is any side trailing decisively, late? The deficit is
    /// the largest of three game-agnostic readings: the whole match's kill
    /// share (20+ kills), the body's team scores, and objective ownership. A
    /// side that starts or stops collapsing re-reads each of its bots'
    /// response, by who they are and what they came for.
    /// </summary>
    internal void UpdateScoreboard()
    {
        if (!IndividualityOn || Ctx.TeamIds.Count < 2)
            return;
        // A race says how far along it is; other matches go by the clock alone.
        bool late = Ctx.Race ? Ctx.RaceDone() >= RaceT.CollapseFrom : _now - Ctx.StartedAt >= AgendaT.CollapseAfterS;
        foreach (byte team in Ctx.TeamIds)
        {
            bool now = late && Ctx.Deficit(team) >= AgendaT.CollapseDeficit;
            if (now == Ctx.Collapsing[team])
                continue;
            Ctx.Collapsing[team] = now;
            if (now)
                Stats.Collapses++;
            foreach (Agent a in _agents)
            {
                if (a.Team != team)
                    continue;
                CollapseResponse r = now ? CollapseOf(a) : CollapseResponse.None;
                if (r == a.Wants.Collapse)
                    continue;
                a.Wants.Collapse = r;
                a.Wants.Note = r switch
                {
                    CollapseResponse.DesperatePush => "late-match collapse: desperate push",
                    CollapseResponse.PullBack => "late-match collapse: pulling back to save its ratio",
                    CollapseResponse.Chaos => "late-match collapse: reckless chaos",
                    _ => a.Wants.GrudgeLivesLeft > 0 ? "grudge: hunting its killer" : null,
                };
                if (r != CollapseResponse.None)
                    Stats.CollapseResponses[(int)r]++;
                RecordIndividual(a, "collapse", r.ToString(), now ? $"team {team} trailing by {Ctx.Deficit(team):F2}" : "no longer trailing");
                a.NeedsDecision = true;
            }
        }
    }

    private static CollapseResponse CollapseOf(Agent a)
    {
        if (a.Wants.After(MatchMotivation.StatProtector) || a.P.Cast == CastKind.StatPadder)
            return CollapseResponse.PullBack;
        if (a.Tonight.Session == SessionCondition.Chilling || a.Wants.After(MatchMotivation.JustVibing)
            || a.P.Archetype is PlayArchetype.Wildcard or PlayArchetype.Menace)
            return CollapseResponse.Chaos;
        if ((a.Wants.After(MatchMotivation.PlayToWin) && a.P.Composure > 0) || a.Tonight.Session == SessionCondition.LockedIn)
            return CollapseResponse.DesperatePush;
        return CollapseResponse.None;
    }

    /// <summary>
    /// A death on a collapsing side: a tilted player there may rage quit, so
    /// a fresh join can take the seat (with the body's brain_seat_leave).
    /// </summary>
    public bool CollapseDeath(Agent a)
    {
        if (!IndividualityOn || !Ctx.Collapsing[a.Team] || !Ctx.CanBrainSeatLeave || !Ctx.Options.EnableRageQuits)
            return false;
        if (a.Tonight.Session != SessionCondition.AlreadyTilted && a.P.Composure > -0.2f)
            return false;
        if (Ctx.LastTeamRageQuitAt.TryGetValue(a.Team, out double last) && _now - last < 90.0)
            return false;
        if (Ctx.IndivFloat(a) >= AgendaT.CollapseQuitChance)
            return false;
        Ctx.LastTeamRageQuitAt[a.Team] = _now;
        LeaveVoluntarily(a, "rage_quit");
        return true;
    }
}
