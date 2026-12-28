using BotBrain.Protocol;
using System.Numerics;

namespace BotBrain.Core;

/// <summary>
/// What a structure is worth and when (2026-12-03, after a lost
/// match: the defence "sucks at making repairs especially to important
/// things", wants scouts that go beyond the line "to target repairs on
/// defending and blowing things up on attacking", and leaders "marking things
/// that should be repaired or destroyed"). Nothing here names a game:
/// <list type="bullet">
/// <item>A structure's <c>value</c> (ObjectiveInfo.Value, 0-1, from the body)
/// weighs its repair, its charge and a leader's mark; absent, 0.5 weighs as
/// before.</item>
/// <item>A structure near where its team is fighting now counts more than a
/// far one: the front is where a spawn, a gate or a gun decides the fight.</item>
/// <item>Scouts: a per-bot habit (about 15-20% of bots, from playtests)
/// that goes for the other side's structures from further off and for its own
/// side's downed ones under fire; everyone else sets a charge only when their
/// leader marks the structure.</item>
/// <item>A leader marks the structure its squad should repair or destroy when
/// it outweighs the objective (ShooterModule.Leaders.cs).</item>
/// </list>
/// Every number is a [guess] unless marked.
/// </summary>
internal sealed partial class ShooterModule
{
    /// <summary>A structure's value as a weight: 0.5 (or none sent) is 1, the most valuable 1.6, the least 0.4.</summary>
    internal static float ValueWeight(float value) => 0.4f + 1.2f * Math.Clamp(value, 0f, 1f);

    /// <summary>Contacts of the team this near a structure, this recent, make it part of the front (m, s).</summary>
    private const float FrontAge = 30f;
    private float FrontReach => Scaled(80f);
    /// <summary>How much more a structure at the front counts, at three contacts or more.</summary>
    private const float FrontBoost = 0.4f;
    /// <summary>How often the front is worked out again (s).</summary>
    private const double FrontEvery = 2;
    /// <summary>A heeded leader's mark on a structure multiplies its repair or charge by this.</summary>
    private const float MarkedBoost = 3f;
    /// <summary>A scout goes this much further for a structure, and minds fire this much less (its under-fire habit at least this).</summary>
    private const float ScoutReach = 1.5f, ScoutNerve = 0.75f;

    private readonly Dictionary<byte, float[]> _front = [];
    private double _frontAt = double.NegativeInfinity;

    /// <summary>1 for a structure away from the fighting, up to 1 + <see cref="FrontBoost"/> where the team meets the enemy.</summary>
    private float FrontWeight(byte team, int structure)
    {
        if (_now - _frontAt >= FrontEvery)
        {
            _frontAt = _now;
            _front.Clear();
        }
        if (!_front.TryGetValue(team, out float[]? weights) || weights.Length != _repairs.Length)
        {
            weights = new float[_repairs.Length];
            for (int i = 0; i < _repairs.Length; i++)
                weights[i] = 1f + FrontBoost * Math.Min(ContactsNear(team, _repairs[i].Position, FrontReach, FrontAge), 3) / 3f;
            _front[team] = weights;
        }
        return (uint)structure < (uint)weights.Length ? weights[structure] : 1f;
    }

    /// <summary>
    /// Whether a bot is a scout: a fixed habit, likelier for an engineer at
    /// heart, the savvy and the objective-minded, about 15-20% of a team
    /// (from playtests, 2026-12-03; was about a quarter as "saboteurs").
    /// </summary>
    internal static bool IsScout(Agent a) => IsScout(a.Mind);

    internal static bool IsScout(MindFrame p) => p.Own("scout_roll", 0f, 1f) < ScoutChance(p);

    internal static float ScoutChance(MindFrame p) =>
        0.055f + 0.16f * p.KitHabits(p.Savvy).Engineer + 0.05f * p.Savvy
        + (p.Archetype == PlayArchetype.Flanker ? 0.06f : p.Archetype == PlayArchetype.Breacher ? 0.03f : 0f);

    /// <summary>How much a structure must need doing before a squad leader marks it instead of the objective.</summary>
    private const float MarkNeed = 0.65f;
    /// <summary>Distance over which a structure's pull on a leader halves (m).</summary>
    private float MarkReach => Scaled(250f);

    /// <summary>
    /// The structure a squad leader marks for its squad, or null: a charge
    /// running on its own side's (pull it), its own side's down (repair it),
    /// the other side's standing (destroy it: the defenders' answer to a
    /// bridge, the attackers' to the AA). A good reader weighs what it is
    /// worth and whether it is at the front; a poor one mostly what is near.
    /// A mark kept is favoured until the job is done.
    /// </summary>
    private LeadOrder? StructureMark(Agent a, Squad own)
    {
        if (_repairs.Length == 0)
            return null;
        float reads = a.Mind.ReadsFight;
        Vector2 from = Flat(Feet(a));
        int best = -1;
        float bestNeed = 0;
        int lane = LaneOf(own);
        for (int i = 0; i < _repairs.Length; i++)
        {
            ref RepairSiteState r = ref _repairs[i];
            // A squad with an area marks only in it (ShooterModule.Lanes.cs).
            if (!r.Reachable || !InLane(lane, r.Squads))
                continue;
            float need;
            if (r.Home == a.Team && Armed(r))
                need = 1.5f;
            else if (r.Home == a.Team && r.Owner == a.Team && r.Integrity < 1f)
                need = 1f + 0.5f * Math.Clamp((float)(_now - r.BrokeAt) / 120f, 0f, 1f);
            else if (r.Home != NoTeam && Ctx.HostileTo(a.Team, (byte)r.Home) && r.Owner == r.Home && r.Integrity >= 1f)
            {
                if (!GateWorthAMark(a, r))
                    continue;
                need = r.Value >= 0.85f ? 1.25f : 1f;
                if (FriendlyVehicleBlockedNear(a.Team, r.Position, VehicleBlockReach(r)))
                    need *= 1.8f;
                // Rebuilt by the other side after it was down: taken care of again (owner, 2026-12-21).
                if (!double.IsNaN(r.BrokeAt) && !(_tuning.Objectives.GatesOnlyInTheWay && Nav.IsBarrierObjective(r.Id)))
                    need *= RebuiltChargeBoost;
            }
            else
                continue;
            need *= 1f + reads * (ValueWeight(r.Value) * FrontWeight(a.Team, i) - 1f);
            if (Nav.IsBarrierObjective(r.Id))
                need *= 1.25f;
            // A post that guards nothing: only a leader who does not see that sends the squad (VehicleRacingModule.Guns.cs).
            if (!Armed(r) && Vehicles.IdlePost(r))
                need *= GunT.IdleWork + (1f - GunT.IdleWork) * 0.6f * (1f - reads);
            need /= 1f + Vector2.Distance(from, r.Stand) / MarkReach;
            if (own.Order.Structure == i)
                need *= KeepOrder;
            if (need > bestNeed)
            {
                bestNeed = need;
                best = i;
            }
        }
        if (best < 0 || bestNeed < MarkNeed)
            return null;
        return new LeadOrder
        {
            Kind = OrderKinds.Objective, Site = -1, Zone = -1, StructurePlusOne = best + 1,
            Point = _repairs[best].Stand, Z = _repairs[best].StandZ, At = _now, Issuer = a.EntityId,
        };
    }

    internal ref RepairSiteState Structure(int objectiveId) => ref _repairs[RepairSiteByObjectiveId(objectiveId)];

    /// <summary>
    /// Whether a structure of the other side is one a leader sends the squad to: a gate only if it stops them, on the way to the
    /// leader's own objective or in front of a vehicle of theirs. Until 2026-12-27 any gate within some 230 m would do, and 40%
    /// of the time attackers spent on gates was at their leader's word.
    /// </summary>
    internal bool GateWorthAMark(Agent a, in RepairSiteState r)
    {
        if (!_tuning.Objectives.GatesOnlyInTheWay || !Nav.IsBarrierObjective(r.Id) || FriendlyVehicleBlockedNear(a.Team, r.Position, VehicleBlockReach(r)))
            return true;
        Vector2 from = Flat(Feet(a));
        return InWayToSite(a, from, r.Position) && ShutsTheWay(a, r.Position, Vector2.Distance(from, r.Stand));
    }

    /// <summary>
    /// How much more a bot takes a repair kit at respawn while its side has
    /// structures down: people switched kits when things were down (2026-12-03,
    /// in the sandbox: with value, the attack took the AA and bunkers
    /// down far longer, and only the bots that happened to spawn with the
    /// engineer's kit could answer). By the value down, up to 3 times; a scout
    /// more. 1 with nothing down.
    /// </summary>
    private float RepairKitPull(Agent a)
    {
        float down = 0;
        foreach (RepairSiteState r in _repairs)
            if (r.Home == a.Team && r.Integrity < 1f)
                down += r.Value * (Vehicles.IdlePost(r) ? GunT.IdleWork : 1f);
        if (down <= 0)
            return 1f;
        return 1f + Math.Min(down, 2f) * (IsScout(a) ? 1.5f : 1f);
    }

    /// <summary>
    /// A charge was just set on one of a side's structures: its bots take it
    /// in after a beat of reaction (0.3-1.5 s, by persona) and weigh pulling it,
    /// instead of at their next routine look for charge work (3-6 s later: a
    /// third of a bunker's 15 s fuse). Said by a player, 2026-12-03: "the
    /// defenders suck at disarming bombs".
    /// </summary>
    private void HearArmed(int team)
    {
        foreach (Agent a in _agents)
        {
            if (a.Team != team || !a.Alive)
                continue;
            double at = _now + a.Mind.Own("structure_react", 0.3f, 1.5f);
            if (at < a.Objectives.NextChargeThinkAt)
                a.Objectives.NextChargeThinkAt = at;
        }
    }

    /// <summary>The structure a heeding follower's leader has marked, -1 for none.</summary>
    private int MarkedStructureFor(Agent a)
    {
        if (!Ctx.ChainKnown || (uint)a.Social.Squad >= (uint)_squads.Count)
            return -1;
        LeadOrder o = Ctx.OrderOf(_squads[a.Social.Squad]);
        return o.Structure >= 0 && o.Structure < _repairs.Length && Heeds(a, o) ? o.Structure : -1;
    }
}
