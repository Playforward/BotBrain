using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>What a player wants out of this match (individuality, layer 3).</summary>
public enum MatchAgenda : byte
{
    /// <summary>Plays the objective and the role: the default.</summary>
    PlayToWin,
    /// <summary>Grinding a self-set challenge (<see cref="GrindFocus"/>), even at some risk.</summary>
    ChallengeGrinder,
    /// <summary>New and lost: sticks to the crowd, keeps off side ways, hesitates at objectives.</summary>
    LostNewbie,
    /// <summary>Killed from cover or the side, goes back for that killer for several lives.</summary>
    GrudgeHunter,
    /// <summary>Holds a long lane and duels whoever holds the other end of it.</summary>
    BacklineDuelist,
    /// <summary>Lives in vehicles: takes them, keeps them, ferries people.</summary>
    VehicleDevotee,
    /// <summary>Protects the ratio: backs off early, never solo-plants.</summary>
    StatProtector,
    /// <summary>Hanging out: skirmishes, goofy flanks, ignores orders.</summary>
    JustVibing,
    /// <summary>Wants to top the board: goes where the fighting is.</summary>
    TopScorer,
    /// <summary>Plays to win and thinks about it: takes objectives properly, one after another, and hears orders.</summary>
    Strategist,
    /// <summary>Lives up by the enemy's spawn.</summary>
    Raider,
    /// <summary>Keeps round its objective and runs down whoever comes sniffing.</summary>
    Watchdog,
    /// <summary>Mends whatever its side has lost.</summary>
    Fixer,
    /// <summary>Goes about with one teammate.</summary>
    Sidekick,
}

/// <summary>A challenge grinder's self-set focus.</summary>
public enum GrindFocus : byte
{
    None,
    Medic,
    Repair,
    Explosives,
    /// <summary>Kills with one kind of weapon (<see cref="Agent.GrindTag"/>: sidearm, sniper, melee …).</summary>
    Weapon,
    Headshots,
    LongRange,
    Vehicles,
    Turrets,
    /// <summary>Planting or defusing charges.</summary>
    Objective,
    /// <summary>Kills or assists of any kind.</summary>
    Fighting,
}

/// <summary>How a bot on a side losing late reacts (the scoreboard collapse).</summary>
public enum CollapseResponse : byte
{
    None,
    /// <summary>Veterans who play to win: one last hard push.</summary>
    DesperatePush,
    /// <summary>Ratio protectors: back to safe cover near spawn.</summary>
    PullBack,
    /// <summary>The bored and the wild: grenades and close-quarters chaos.</summary>
    Chaos,
}

/// <summary>How promptly a leader gives orders.</summary>
public enum LeaderCadence : byte
{
    Balanced,
    Hyperactive,
    Distracted,
}

/// <summary>
/// Layer 3 of individuality: a personal
/// agenda drawn per bot at match start from its persona, tonight's session
/// and what its team already has; the late-match scoreboard collapse; and
/// uneven leaders. Game-agnostic: the score is read from kills, the body's
/// score events and objective ownership, all already in the world. Every
/// number is a [guess] (<see cref="AgendaTuning"/>).
/// </summary>
public sealed partial class World
{
    /// <summary>[guess] Somebody who would rather fight from further off than this, metres, likes a duel from the back line: a taste, the same in every game.</summary>
    private const float MarksmanTasteM = 35f;
    internal const int AgendaKinds = 14;
    private AgendaTuning AgendaT => _tuning.Individuality.Agenda;

    /// <summary>Kills over the whole match, per team (the kill feed): a scoreboard every body has.</summary>
    private readonly int[] _matchKills = new int[256];
    /// <summary>Which teams are collapsing (trailing decisively, late).</summary>
    private readonly bool[] _collapsing = new bool[256];

    private void DrawAgenda(Agent a)
    {
        Span<float> w = stackalloc float[AgendaKinds];
        float[] base_ = PlansOn ? PlanT.GoalWeights : AgendaT.Weights;
        for (int i = 0; i < w.Length; i++)
            w[i] = i < base_.Length ? MathF.Max(0f, base_[i]) : 0f;
        Persona p = a.P;
        // Persona: who would want what.
        w[(int)MatchAgenda.LostNewbie] *= (p.Skill < -0.6f ? 3f : p.Skill < 0f ? 1f : 0.15f) * (a.Familiarity < 0.3f ? 2f : a.Familiarity > 0.6f ? 0.2f : 1f);
        w[(int)MatchAgenda.GrudgeHunter] *= 0.6f + 1.8f * p.Grudge + (p.Composure < 0 ? 0.5f : 0f)
            + (p.Archetype is PlayArchetype.Duelist or PlayArchetype.Flanker ? 0.6f : 0f);
        w[(int)MatchAgenda.BacklineDuelist] *= p.Archetype == PlayArchetype.Camper ? 4f : p.PreferredRange > MarksmanTasteM ? 1.4f : 0.35f;
        w[(int)MatchAgenda.VehicleDevotee] *= VehiclesActive ? (p.Archetype == PlayArchetype.Gearhead ? 2f : 1f) : 0f;
        w[(int)MatchAgenda.StatProtector] *= p.Cast switch { CastKind.StatPadder => 5f, CastKind.Holder => 1.5f, CastKind.Rusher => 0.15f, _ => 1f };
        w[(int)MatchAgenda.JustVibing] *= p.Archetype is PlayArchetype.Casual or PlayArchetype.Wildcard ? 2.5f : 1f;
        w[(int)MatchAgenda.ChallengeGrinder] *= p.Archetype is PlayArchetype.Gearhead or PlayArchetype.Medic ? 1.8f : 1f;
        w[(int)MatchAgenda.PlayToWin] *= (p.Obedience > 0.6f ? 1.3f : 1f) * (p.Archetype is PlayArchetype.Breacher or PlayArchetype.Medic ? 1.3f : 1f);
        a.Char = Character.Of(p);
        Character c = a.Char;
        w[(int)MatchAgenda.TopScorer] *= 0.3f + 1.4f * c.Greedy;
        w[(int)MatchAgenda.Strategist] *= (0.3f + 1.6f * p.Leadership) * (0.5f + c.Dutiful) * (p.Skill < -0.8f ? 0.3f : 1f);
        w[(int)MatchAgenda.Raider] *= (0.3f + 0.8f * c.Restless + 0.6f * c.Closeness) * (p.Archetype == PlayArchetype.Camper ? 0.2f : p.Cast == CastKind.Rusher ? 1.8f : 1f);
        w[(int)MatchAgenda.Watchdog] *= 0.3f + 0.9f * c.Restless + 0.5f * c.Dutiful;
        w[(int)MatchAgenda.Fixer] *= _repairs.Length > 0 || VehiclesActive ? 0.2f + 2f * GearHabits.Of(p).Engineer : 0f;
        w[(int)MatchAgenda.Sidekick] *= a.LoneWolf ? 0f : (0.2f + 1.6f * c.Loyal) * (a.Party >= 0 ? 1.6f : 1f);
        // Tonight.
        switch (a.Session)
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
            have[(int)m.Agenda]++;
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
        if (PartyMateOf(a) is { } partyMate && IndivFloat(a) < PartyShareChance)
            w[(int)partyMate.Agenda] *= 6f;
        float total = 0;
        foreach (float x in w)
            total += x;
        float roll = IndivFloat(a) * total;
        a.Agenda = MatchAgenda.PlayToWin;
        for (int i = 0; i < w.Length; i++)
        {
            if (roll < w[i])
            {
                a.Agenda = (MatchAgenda)i;
                break;
            }
            roll -= w[i];
        }
        a.Grind = GrindFocus.None;
        a.GrindTag = a.GrindAward = null;
        if (a.Agenda == MatchAgenda.ChallengeGrinder)
        {
            GearHabits habits = GearHabits.Of(p);
            float medic = 0.4f + habits.Medic + (p.Archetype == PlayArchetype.Medic ? 0.8f : 0f);
            float repair = _repairs.Length > 0 || VehiclesActive ? 0.4f + habits.Engineer : 0f;
            float boom = 0.6f + (p.Archetype is PlayArchetype.Menace or PlayArchetype.Gearhead ? 0.8f : 0f);
            float r = IndivFloat(a) * (medic + repair + boom);
            a.Grind = r < medic ? GrindFocus.Medic : r < medic + repair ? GrindFocus.Repair : GrindFocus.Explosives;
        }
        Stats.Agendas[(int)a.Agenda]++;
    }

    private LeaderCadence CadenceOf(Agent a)
    {
        float hyper = 0.25f + 0.5f * a.P.Initiative;
        float distracted = 0.2f + (a.Session is SessionCondition.Distracted or SessionCondition.Chilling ? 0.3f : 0f)
            + (a.P.Archetype == PlayArchetype.Casual ? 0.2f : 0f);
        float roll = PersonaHash.Unit(a.P.Seed ^ _options.Seed, "leader_cadence") * (hyper + distracted + 0.6f);
        return roll < hyper ? LeaderCadence.Hyperactive : roll < hyper + distracted ? LeaderCadence.Distracted : LeaderCadence.Balanced;
    }

    /// <summary>A leader's think interval multiplier (World.Leaders.cs NextLeadThink).</summary>
    private float CadenceMult(Agent a) => !IndividualityOn ? 1f : a.Cadence switch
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
    internal static float AgendaHeedMult(Agent a) => a.Agenda switch
    {
        MatchAgenda.PlayToWin => 1.15f,
        MatchAgenda.LostNewbie => 1.1f,
        MatchAgenda.JustVibing => 0.5f,
        MatchAgenda.GrudgeHunter => a.GrudgeLivesLeft > 0 ? 0.4f : 0.9f,
        MatchAgenda.StatProtector => 0.8f,
        MatchAgenda.BacklineDuelist => 0.7f,
        MatchAgenda.Strategist => 1.25f,
        MatchAgenda.TopScorer or MatchAgenda.Raider => 0.65f,
        _ => 1f,
    };

    /// <summary>The agenda's and the night's lean on the options Decide weighs (after DecisionEngine.ComputeBias).</summary>
    internal void ApplyIndividualityBias(Agent a, ref AgentBias bias)
    {
        if (!IndividualityOn)
            return;
        bias.ObjectiveMult *= SessionObjectiveMult(a);
        // What it likes doing, and what it feels like doing (World.Feelings.cs).
        float taste = FeelT.TasteSpread;
        bias.ChaseMult *= Taste(a, "taste_chase", taste);
        bias.HuntMult *= Taste(a, "taste_hunt", taste);
        bias.CampMult *= Taste(a, "taste_camp", taste) * FeelCampMult(a);
        bias.ObjectiveMult *= Taste(a, "taste_objective", 0.4f * taste);
        switch (a.Agenda)
        {
            case MatchAgenda.PlayToWin:
                bias.ObjectiveMult *= 1.1f;
                break;
            case MatchAgenda.LostNewbie:
                bias.HuntMult *= 0.5f;
                bias.ChaseMult *= 0.8f;
                bias.CampMult *= 0.6f;
                break;
            case MatchAgenda.GrudgeHunter when a.GrudgeLivesLeft > 0:
                bias.HuntMult *= 1.9f;
                bias.ObjectiveMult *= 0.7f;
                break;
            case MatchAgenda.BacklineDuelist:
                bias.CampMult *= 1.8f;
                bias.ChaseMult *= 0.5f;
                bias.HuntMult *= 0.5f;
                bias.ObjectiveMult *= 0.75f;
                break;
            case MatchAgenda.StatProtector:
                bias.ObjectiveMult *= 0.7f;
                bias.CampMult *= 1.3f;
                bias.ChaseMult *= 0.7f;
                break;
            case MatchAgenda.JustVibing:
                bias.ObjectiveMult *= 0.75f;
                bias.ChaseMult *= 1.15f;
                bias.HuntMult *= 1.1f;
                break;
            case MatchAgenda.TopScorer:
                bias.ChaseMult *= 1.35f;
                bias.HuntMult *= 1.3f;
                bias.ObjectiveMult *= 0.8f;
                break;
            case MatchAgenda.Strategist:
                bias.ObjectiveMult *= 1.25f;
                bias.ChaseMult *= 0.7f;
                break;
            case MatchAgenda.Raider:
                bias.HuntMult *= 1.25f;
                bias.CampMult *= 0.4f;
                bias.ObjectiveMult *= 0.9f;
                break;
            case MatchAgenda.Watchdog:
                bias.ChaseMult *= 1.25f;
                bias.CampMult *= 0.6f;
                break;
        }
        if (a.Familiarity > 0.7f)
            bias.CampMult *= 1.15f; // knows the good spots
        switch (a.Collapse)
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

    // ---- Individuality's share of the mood multipliers (World.Moods.cs). 1 when nothing applies. ----

    private float IndivChaseMult(Agent a) => !IndividualityOn ? 1f : SessionChaseMult(a)
        * (a.Collapse == CollapseResponse.Chaos ? 1.2f : 1f);

    private float IndivHuntMult(Agent a) => !IndividualityOn ? 1f
        : (a.GrudgeLivesLeft > 0 && a.Hunt == HuntReason.Revenge ? 1.5f : 1f) * (a.Session == SessionCondition.Tired ? 0.9f : 1f);

    private float IndivHoldMult(Agent a) => !IndividualityOn ? 1f : SessionHoldMult(a)
        * (a.Agenda == MatchAgenda.StatProtector ? 0.85f : 1f)
        * (a.Collapse == CollapseResponse.DesperatePush ? 1.2f : 1f);

    internal float IndivPushMult(Agent a) => !IndividualityOn ? 1f
        : (a.Grind is GrindFocus.Objective or GrindFocus.Fighting ? 1.25f : 1f) * (a.Agenda switch { MatchAgenda.BacklineDuelist => 0.6f, MatchAgenda.StatProtector => 0.7f, MatchAgenda.LostNewbie => 0.85f, _ => 1f })
        * a.Collapse switch { CollapseResponse.DesperatePush => 1.3f, CollapseResponse.PullBack => 0.6f, CollapseResponse.Chaos => 1.2f, _ => 1f };

    private float IndivPauseMult(Agent a) => !IndividualityOn ? 1f : SessionPauseMult(a)
        * (a.Agenda == MatchAgenda.JustVibing ? 1.2f : 1f) * (a.Collapse == CollapseResponse.DesperatePush ? 0.6f : 1f);

    private float IndivCampPatienceMult(Agent a) => !IndividualityOn ? 1f
        : a.Agenda == MatchAgenda.BacklineDuelist ? 1.5f : a.Session == SessionCondition.Chilling ? 0.85f : 1f;

    /// <summary>Gear's throw chance (World.Gear.Throw.cs): an explosives grinder and a collapsing wild side throw more.</summary>
    internal float IndivThrowMult(Agent a) => !IndividualityOn ? 1f
        : (a.Grind == GrindFocus.Explosives && a.GrindTag is null or "frag" ? 1.5f : 1f) * (a.Collapse == CollapseResponse.Chaos ? 1.6f : 1f);

    /// <summary>A throw's scatter: a rattled, low-composure or tired hand misses wider.</summary>
    internal float IndivThrowScatter(Agent a) => !IndividualityOn ? 1f
        : a.P.Composure < -0.3f || a.Session == SessionCondition.Tired ? _tuning.Individuality.Tells.ShakyThrowMult : 1f;

    /// <summary>Assist and repair scores (World.Gear.cs): a grinder at its own challenge, even at some risk.</summary>
    internal float GrindAssistMult(Agent a) => IndividualityOn && a.Grind == GrindFocus.Medic ? 1.6f : 1f;
    internal float GrindRepairMult(Agent a) => IndividualityOn && a.Grind == GrindFocus.Repair ? 1.6f : 1f;

    /// <summary>Walking to a vehicle (World.Guns.cs): a devotee goes further for one and keeps it.</summary>
    internal float VehicleDevoteeMult(Agent a) => IndividualityOn && (a.Agenda == MatchAgenda.VehicleDevotee || a.Grind == GrindFocus.Vehicles) ? 2.2f : 1f;

    /// <summary>
    /// A stat protector backs off a fight early when hurt (Decide's
    /// visible-enemy branch): low health and the enemy not on top of it.
    /// </summary>
    private bool StatProtectorBreakOff(Agent a, float nearest)
    {
        if (!IndividualityOn || a.Agenda != MatchAgenda.StatProtector || a.EntityIndex < 0 || nearest < 12f)
            return false;
        ref EntityRecord me = ref _entities[a.EntityIndex];
        if (me.Health == 255 || me.Health > 0.4f * 254)
            return false;
        if (_now < a.BreakOffAt)
            return true;
        a.BreakOffAt = _now + 2.5;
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
    private void AgendaDeath(Agent a, int killer, Vector2 at)
    {
        if (!IndividualityOn || a.Agenda != MatchAgenda.GrudgeHunter)
            return;
        uint killerId = _entities[killer].Id;
        if (a.GrudgeLivesLeft <= 0 || a.GrudgeEntity == killerId)
        {
            int t = FindTrack(a, killerId);
            bool unseen = t < 0 || a.Tracks[t].State != TrackState.Visible;
            if (a.GrudgeEntity != killerId && !unseen)
                return;
            if (a.GrudgeEntity != killerId)
            {
                a.GrudgeEntity = killerId;
                a.GrudgeLivesLeft = AgendaT.GrudgeLivesMin + (int)(IndivFloat(a) * (AgendaT.GrudgeLivesMax - AgendaT.GrudgeLivesMin + 1));
                Stats.Grudges++;
                a.AgendaNote = "grudge: hunting its killer";
                RecordIndividual(a, "grudge", killerId.ToString(), $"{a.GrudgeLivesLeft} lives");
            }
        }
        if (a.GrudgeEntity != killerId)
            return;
        a.RevengePending = true;
        a.RevengeEntity = killerId;
        a.RevengePoint = at;
        a.RevengeZ = _entities[killer].Z;
    }

    /// <summary>At a spawn: one life of the grudge spent; while it lasts the revenge hunt is owed.</summary>
    private void AgendaSpawned(Agent a)
    {
        if (a.GrudgeLivesLeft <= 0)
            return;
        a.GrudgeLivesLeft--;
        if (a.GrudgeLivesLeft <= 0)
        {
            a.GrudgeEntity = 0;
            a.AgendaNote = null;
            RecordIndividual(a, "grudge_end", "gave up", null);
        }
    }

    /// <summary>The kill feed: a grudge hunter that gets its killer is avenged.</summary>
    private void AgendaKill(Agent a, uint victimId)
    {
        if (a.GrudgeLivesLeft > 0 && a.GrudgeEntity == victimId)
        {
            a.GrudgeLivesLeft = 0;
            a.GrudgeEntity = 0;
            a.AgendaNote = null;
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
        if (!IndividualityOn || _teamIds.Count < 2)
            return;
        // A race says how far along it is; other matches go by the clock alone.
        bool late = _race ? RaceDone() >= RaceT.CollapseFrom : _now - _startedAt >= AgendaT.CollapseAfterS;
        foreach (byte team in _teamIds)
        {
            bool now = late && Deficit(team) >= AgendaT.CollapseDeficit;
            if (now == _collapsing[team])
                continue;
            _collapsing[team] = now;
            if (now)
                Stats.Collapses++;
            foreach (Agent a in _agents)
            {
                if (a.Team != team)
                    continue;
                CollapseResponse r = now ? CollapseOf(a) : CollapseResponse.None;
                if (r == a.Collapse)
                    continue;
                a.Collapse = r;
                a.AgendaNote = r switch
                {
                    CollapseResponse.DesperatePush => "late-match collapse: desperate push",
                    CollapseResponse.PullBack => "late-match collapse: pulling back to save its ratio",
                    CollapseResponse.Chaos => "late-match collapse: reckless chaos",
                    _ => a.GrudgeLivesLeft > 0 ? "grudge: hunting its killer" : null,
                };
                if (r != CollapseResponse.None)
                    Stats.CollapseResponses[(int)r]++;
                RecordIndividual(a, "collapse", r.ToString(), now ? $"team {team} trailing by {Deficit(team):F2}" : "no longer trailing");
                a.NeedsDecision = true;
            }
        }
    }

    internal bool TeamCollapsing(byte team) => _collapsing[team];

    /// <summary>How far behind a team is, 0 (level or ahead) to 1.</summary>
    internal float Deficit(byte team)
    {
        float worst = 0;
        int ours = _matchKills[team], theirs = 0;
        foreach (byte other in _teamIds)
            if (other != team && _hostile[team * 256 + other])
                theirs = Math.Max(theirs, _matchKills[other]);
        if (ours + theirs >= 20)
            worst = MathF.Max(worst, (theirs - ours) / (float)(ours + theirs));
        if (_teamScores.TryGetValue(team, out float own))
        {
            float best = 0;
            foreach ((byte t, float sc) in _teamScores)
                if (t != team && _hostile[team * 256 + t])
                    best = MathF.Max(best, sc);
            float top = MathF.Max(MathF.Abs(best), MathF.Abs(own));
            if (top > 0)
                worst = MathF.Max(worst, (best - own) / top);
        }
        if (_sites.Length > 0)
        {
            int mine = 0, lost = 0;
            foreach (ref readonly var s in _sites.AsSpan())
            {
                if (s.Owner == team)
                    mine++;
                else if (s.Owner is >= 0 and < 255 && _hostile[team * 256 + (byte)s.Owner])
                    lost++;
            }
            worst = MathF.Max(worst, (lost - mine) / (float)_sites.Length);
        }
        return Math.Clamp(worst, 0f, 1f);
    }

    private static CollapseResponse CollapseOf(Agent a)
    {
        if (a.Agenda == MatchAgenda.StatProtector || a.P.Cast == CastKind.StatPadder)
            return CollapseResponse.PullBack;
        if (a.Session == SessionCondition.Chilling || a.Agenda == MatchAgenda.JustVibing
            || a.P.Archetype is PlayArchetype.Wildcard or PlayArchetype.Menace)
            return CollapseResponse.Chaos;
        if ((a.Agenda == MatchAgenda.PlayToWin && a.P.Composure > 0) || a.Session == SessionCondition.LockedIn)
            return CollapseResponse.DesperatePush;
        return CollapseResponse.None;
    }

    /// <summary>
    /// A death on a collapsing side: a tilted player there may rage quit, so
    /// a fresh join can take the seat (with the body's brain_seat_leave).
    /// </summary>
    private bool CollapseDeath(Agent a)
    {
        if (!IndividualityOn || !_collapsing[a.Team] || !_canBrainSeatLeave || !_options.EnableRageQuits)
            return false;
        if (a.Session != SessionCondition.AlreadyTilted && a.P.Composure > -0.2f)
            return false;
        if (_lastTeamRageQuitAt.TryGetValue(a.Team, out double last) && _now - last < 90.0)
            return false;
        if (IndivFloat(a) >= AgendaT.CollapseQuitChance)
            return false;
        _lastTeamRageQuitAt[a.Team] = _now;
        LeaveVoluntarily(a, "rage_quit");
        return true;
    }
}
