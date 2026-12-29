using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>An order a squad has: what it points at, who gave it and when.</summary>
internal struct LeadOrder
{
    /// <summary><see cref="OrderKinds"/>: Cancel (none), Objective, Entity or Point.</summary>
    public int Kind;
    /// <summary>For an objective order: the site (interact) or zone (hold_zone) index, -1 for neither.</summary>
    public int Site, Zone;
    public uint Entity;
    public Vector2 Point;
    public float Z;
    public double At;
    public uint Issuer;
    /// <summary>For an objective order on a structure (ShooterModule.Structures.cs): its index in the repair list plus one, 0 for none (so a new order has none).</summary>
    public int StructurePlusOne;
    public readonly int Structure => StructurePlusOne - 1;
    public readonly bool Active => Kind != OrderKinds.Cancel;
}

/// <summary>
/// Leadership: squad leaders, platoon leaders and a commander, as the body
/// appoints them (unit events), and what a leader does — orders a unit to an
/// objective or a point, reveals an enemy to its squad, calls a strike — and
/// how followers take an order. Every number is [guess].
/// <para>One path for everyone's orders: a person's arrives as an order event,
/// and a bot leader's goes to the body as an ability command and is applied
/// here at once (the body's echo is the same order again, which changes
/// nothing). A game with no order ability still gets the bots' orders inside
/// the brain; only people's HUDs miss them.</para>
/// <para>Who follows: a follower weighs each new order once, by Obedience. A
/// lone wolf and a seeker never take one; most others do. Heeding pulls its
/// objective choice hard toward the order and keeps it there; it does not
/// make the bot leave a fight, a chase or a revive.</para>
/// <para>Leaders are uneven on purpose: a poor reader orders
/// the objective nearest itself and keeps an order after it went stale; a
/// poor platoon leader sends every squad to one place; a poor striker calls a
/// strike on an old contact or near its own men. About a third of leaders
/// never order at all (<see cref="Persona.Initiative"/>).</para>
/// </summary>
internal sealed partial class ShooterModule
{
    /// <summary>Unit event B for "no squad", and an order event's B for "every squad under the issuer".</summary>
    private const uint NoUnit = 0xFFFFFFFF;
    /// <summary>How long a leader thinks between orders at the top and the bottom of initiative, seconds.</summary>
    private const float LeadThinkFast = 18f, LeadThinkSlow = 75f;
    /// <summary>How much a leader's standing order counts over a new pick: a new order needs to look about twice as good [guess].</summary>
    private const float KeepOrder = 2f;
    /// <summary>A platoon leader or commander reading the fight worse than this sends every unit to one place [guess].</summary>
    private const float PoorReader = 0.35f;
    /// <summary>Below this strike sense a leader may call a strike where its own men are [guess].</summary>
    private const float CarelessStriker = 0.3f;
    /// <summary>Below this initiative a leader never sets an order.</summary>
    private const float NoInitiative = 0.1f;
    /// <summary>How near an objective counts as at it, for a leader's count of enemies and friends there, metres.</summary>
    private float SiteWatch => Scaled(40f);
    /// <summary>A contact older than this does not count as an enemy at an objective, seconds.</summary>
    private const float SiteContactAge = 25f;
    /// <summary>Squadmates lean back toward their leader beyond this, up to LeaderDriftFar (how far a leader's buffs reach, some 30 m, is a game fact the body may know; the brain's lean is its own).</summary>
    private const float LeaderDriftLean = 0.3f;
    private float LeaderDriftNear => Scaled(30f);
    private float LeaderDriftFar => Scaled(110f);
    private readonly Dictionary<byte, uint> _commanders = [];
    private bool _unitsDirty;
    private int _orderAbility = -1, _platoonOrderAbility = -1, _commandOrderAbility = -1;
    private float _strikeShared;
    /// <summary>When the next strike or sweep may come, by who shares the wait (<see cref="StrikeUnit"/>).</summary>
    private readonly Dictionary<(byte Team, int Platoon), double> _strikeReadyAt = [];
    private readonly List<CommandRecord> _leadCommands = [];

    internal struct PendingStrike
    {
        public double LandAt;
        public Vector2 Point;
        public float Z, Radius;
        public byte Team;
        public float Sense;
    }

    private readonly List<PendingStrike> _pendingStrikes = [];

    /// <summary>
    /// What a team knows of its enemies right now: each enemy any of its bots
    /// sees or remembers, at the freshest place one of them has it (the team
    /// shares sightings as people do by map and callout). Built once a second
    /// for the leaders, per team.
    /// </summary>
    private readonly Dictionary<byte, Dictionary<uint, (Vector2 At, double SeenAt, float Speed)>> _known = [];
    private double _knownAt = double.NegativeInfinity;

    private Dictionary<uint, (Vector2 At, double SeenAt, float Speed)> KnownEnemies(byte team)
    {
        if (_knownAt != _now)
        {
            foreach (var d in _known.Values)
                d.Clear();
            _knownAt = _now;
            foreach (Agent a in _agents)
            {
                if (!_known.TryGetValue(a.Team, out var d))
                    _known[a.Team] = d = [];
                for (int t = 0; t < MaxTracks; t++)
                {
                    ref Track tr = ref a.Perception.Tracks[t];
                    if (tr.State is not (TrackState.Visible or TrackState.Lost) || tr.Entity == 0)
                        continue;
                    if (!d.TryGetValue(tr.Entity, out var have) || have.SeenAt < tr.SeenAt)
                        d[tr.Entity] = (tr.Position, tr.SeenAt, tr.Velocity.Length());
                }
            }
        }
        return _known.TryGetValue(team, out var known) ? known : [];
    }

    internal void ReadAbilities(Manifest manifest, List<AbilitySpec> abilities)
    {
        Ctx.Abilities = [.. abilities];
        _strikeShared = manifest.StrikeSharedCooldownS;
        for (int i = 0; i < Ctx.Abilities.Length; i++)
        {
            AbilitySpec s = Ctx.Abilities[i];
            if (s.Effect != "order")
                continue;
            if (s.Rank <= Ranks.SquadLeader && _orderAbility < 0)
                _orderAbility = i;
            else if (s.Rank == Ranks.PlatoonLeader && _platoonOrderAbility < 0)
                _platoonOrderAbility = i;
            else if (s.Rank >= Ranks.Commander && _commandOrderAbility < 0)
                _commandOrderAbility = i;
        }
    }

    // ---- The chain of command, as the body tells it ----

    /// <summary>A unit event: where one player stands. Resolved into squads on the next once-a-second pass.</summary>
    internal void OnUnit(ref EventRecord e)
    {
        if (e.A == 0)
            return;
        Ctx.Units[e.A] = new UnitInfo
        {
            Squad = e.B == NoUnit ? -1 : (int)e.B,
            Platoon = float.IsFinite(e.Value) ? (int)e.Value : -1,
            Rank = (int)Math.Min(e.C, (uint)Ranks.Commander),
        };
        Ctx.ChainKnown = true;
        _unitsDirty = true;
    }

    /// <summary>
    /// Whether a player is in this one's squad, a person as well as a bot
    /// (2026-12-28; only bots were asked before, so no medic counted a downed
    /// person as its own squad's): by the units the game tells of, else, in a
    /// game that tells of none, by the brain's own squads, which hold only bots.
    /// </summary>
    internal bool SameSquad(Agent a, uint entityId)
    {
        if (!_entityIndex.TryGetValue(entityId, out int i) || _entities[i].Team != a.Team)
            return false;
        if (_agentOfEntity[i] >= 0)
            return _agents[_agentOfEntity[i]].Social.Squad == a.Social.Squad;
        return UnitsOf(a, entityId, out UnitInfo mine, out UnitInfo theirs) && mine.Squad >= 0 && mine.Squad == theirs.Squad;
    }

    /// <summary>The same for the platoon; false in a game without them.</summary>
    internal bool SamePlatoon(Agent a, uint entityId) =>
        _entityIndex.TryGetValue(entityId, out int i) && _entities[i].Team == a.Team
        && UnitsOf(a, entityId, out UnitInfo mine, out UnitInfo theirs) && mine.Platoon >= 0 && mine.Platoon == theirs.Platoon;

    private bool UnitsOf(Agent a, uint entityId, out UnitInfo mine, out UnitInfo theirs)
    {
        theirs = default;
        return Ctx.Units.TryGetValue(a.EntityId, out mine) && Ctx.Units.TryGetValue(entityId, out theirs);
    }

    /// <summary>The team of a player the brain has seen, or 255.</summary>
    private byte TeamOfEntity(uint id) => _entityIndex.TryGetValue(id, out int i) ? _entities[i].Team : NoTeam;

    /// <summary>
    /// Puts the brain's squads where the body's are: each agent into the
    /// squad with its body number, and each squad's, platoon's and team's
    /// leader read off the ranks. People are leaders as readily as bots.
    /// </summary>
    private void ResolveUnits()
    {
        if (!_unitsDirty)
            return;
        bool unresolved = false;
        foreach (Squad s in _squads)
            s.Leader = 0;
        foreach (PlatoonState p in Ctx.Platoons)
            p.Leader = 0;
        _commanders.Clear();
        foreach ((uint id, UnitInfo u) in Ctx.Units)
        {
            byte team = TeamOfEntity(id);
            Agent? agent = null;
            foreach (Agent a in _agents)
            {
                if (a.EntityId == id && a.EntityIndex >= 0)
                {
                    agent = a;
                    team = a.Team;
                    break;
                }
            }
            if (team == NoTeam)
            {
                unresolved = true;
                continue;
            }
            Squad? squad = u.Squad < 0 ? null : SquadByBodyId(team, u.Squad, u.Platoon);
            if (agent is not null)
            {
                agent.Social.Rank = u.Rank;
                if (squad is not null && agent.Social.Squad != _squads.IndexOf(squad))
                {
                    if ((uint)agent.Social.Squad < (uint)_squads.Count)
                        _squads[agent.Social.Squad].Members.Remove(agent);
                    squad.Members.Add(agent);
                    agent.Social.Squad = _squads.IndexOf(squad);
                    agent.Social.OrderWeighedAt = double.NaN;
                    // A squad with an area: what to play is thought again now that the area is known (ShooterModule.Lanes.cs).
                    if (LaneOf(squad) >= 0)
                        agent.Objectives.SiteReviewAt = _now;
                }
            }
            // The squad's own squad leader leads it; a platoon leader or the commander in it only when it has none
            // (the body appoints a squad leader beside them, as some games do).
            if (squad is not null && u.Rank >= Ranks.SquadLeader
                && (squad.Leader == 0 || u.Rank == Ranks.SquadLeader || (RankOf(squad.Leader) > Ranks.SquadLeader && RankOf(squad.Leader) < u.Rank)))
                squad.Leader = id;
            if (u.Platoon >= 0 && u.Rank >= Ranks.PlatoonLeader)
                PlatoonOf(team, u.Platoon).Leader = id;
            if (u.Rank >= Ranks.Commander)
                _commanders[team] = id;
        }
        _unitsDirty = unresolved;
    }

    private int RankOf(uint id) => Ctx.Units.TryGetValue(id, out UnitInfo u) ? u.Rank : Ranks.Member;

    private Squad SquadByBodyId(byte team, int bodyId, int platoon)
    {
        foreach (Squad s in _squads)
        {
            if (s.Team == team && s.BodyId == bodyId)
            {
                if (platoon >= 0)
                    s.Platoon = platoon;
                return s;
            }
        }
        // A brain squad nobody has been put in by the body yet takes the number.
        foreach (Squad s in _squads)
        {
            if (s.Team == team && s.BodyId < 0 && s.Members.Count == 0)
            {
                s.BodyId = bodyId;
                s.Platoon = platoon;
                return s;
            }
        }
        Squad made = new(team, _squads.Count(x => x.Team == team)) { BodyId = bodyId, Platoon = platoon };
        _squads.Add(made);
        return made;
    }

    private PlatoonState PlatoonOf(byte team, int number)
    {
        foreach (PlatoonState p in Ctx.Platoons)
            if (p.Team == team && p.Number == number)
                return p;
        PlatoonState made = new(team, number);
        Ctx.Platoons.Add(made);
        return made;
    }

    // ---- Orders arriving (a person's, or the echo of a bot's) ----

    /// <summary>An order event: applied to the squads it addresses, as their own leader's or their platoon leader's order.</summary>
    internal void OnOrderEvent(ref EventRecord e)
    {
        ResolveUnits();
        uint issuer = e.A;
        byte team = TeamOfEntity(issuer);
        if (team == NoTeam)
        {
            foreach (Squad s in _squads)
                if (s.BodyId >= 0 && (uint)s.BodyId == e.B)
                    team = s.Team;
        }
        if (team == NoTeam)
            return;
        LeadOrder order = MakeOrder((int)e.Value, e.C, new Vector3(e.X, e.Y, e.Z), issuer, team);
        // An entity named is a reveal: news for the squad, not a new place to go
        // (the squad keeps the order it has; seeing the enemy draws who can fight it).
        if ((int)e.Value == OrderKinds.Entity)
        {
            if (order.Kind == OrderKinds.Entity)
                RevealTo(team, order.Entity, issuer);
            return;
        }
        // A bot's own order was applied when it gave it (IssueOrder): its echo from the body changes nothing,
        // and one arriving late put an older order back over a newer one (2026-12-03: a leader's mark on a
        // structure, wiped by the echo of its zone order a moment before).
        if (_entityIndex.TryGetValue(issuer, out int issuerIndex) && _agentOfEntity[issuerIndex] >= 0)
            return;
        int rank = RankOf(issuer);
        if (rank >= Ranks.Commander && e.B == NoUnit)
        {
            foreach (PlatoonState p in Ctx.Platoons)
                if (p.Team == team)
                    p.Order = order;
            Stats.CommanderOrders++;
            return;
        }
        foreach (Squad s in _squads)
        {
            if (s.Team != team)
                continue;
            bool addressed = e.B == NoUnit
                ? s.Leader == issuer || rank >= Ranks.PlatoonLeader && s.Platoon >= 0 && Ctx.Units.TryGetValue(issuer, out UnitInfo u) && u.Platoon == s.Platoon
                : s.BodyId >= 0 && (uint)s.BodyId == e.B;
            if (!addressed)
                continue;
            bool own = s.Leader == issuer || s.Leader == 0 && rank <= Ranks.SquadLeader;
            SetOrder(s, order, own);
        }
    }

    private LeadOrder MakeOrder(int kind, uint target, Vector3 point, uint issuer, byte team)
    {
        LeadOrder o = new() { Kind = kind, Site = -1, Zone = -1, At = _now, Issuer = issuer, Point = new Vector2(point.X, point.Y), Z = point.Z };
        if (kind == OrderKinds.Objective)
        {
            int id = (int)(target & ~OrderKinds.ObjectiveFlag);
            for (int i = 0; i < _sites.Length; i++)
                if (_sites[i].Id == id)
                {
                    o.Site = i;
                    o.Point = _sites[i].Stand;
                    o.Z = _sites[i].StandZ;
                }
            for (int i = 0; i < _zones.Length && o.Site < 0; i++)
                if (_zones[i].Id == id)
                {
                    o.Zone = i;
                    o.Point = _zones[i].Position;
                    o.Z = _zones[i].Height;
                }
            // A structure marked to repair or destroy (ShooterModule.Structures.cs): a person's order on a bunker or a gate.
            for (int i = 0; i < _repairs.Length && o.Site < 0 && o.Zone < 0; i++)
                if (_repairs[i].Id == id)
                {
                    o.StructurePlusOne = i + 1;
                    o.Point = _repairs[i].Stand;
                    o.Z = _repairs[i].StandZ;
                }
            if (o.Site < 0 && o.Zone < 0 && o.Structure < 0)
                o.Kind = OrderKinds.Cancel;
        }
        else if (kind == OrderKinds.Entity)
        {
            o.Entity = target;
            if (_entityIndex.TryGetValue(target, out int i))
            {
                o.Point = PositionOf(i);
                o.Z = _entities[i].Z;
            }
            else
                o.Kind = OrderKinds.Cancel;
        }
        else if (kind == OrderKinds.Point && !float.IsFinite(point.X))
            o.Kind = OrderKinds.Cancel;
        // An order taken back names no place, and a body says so with NaN. Kept, it could not be recorded (2026-12-27: a
        // person cleared their squad's mark and the whole match lost its bots), and no such order was ever the same as the last.
        if (!float.IsFinite(o.Point.X) || !float.IsFinite(o.Point.Y) || !float.IsFinite(o.Z))
            (o.Point, o.Z) = (default, 0);
        return o;
    }

    /// <summary>A squad's order changes: its members weigh it afresh and think again about where they are going.</summary>
    private void SetOrder(Squad s, LeadOrder order, bool own)
    {
        ref LeadOrder slot = ref own ? ref s.Order : ref s.PlatoonOrder;
        if (slot.Kind == order.Kind && slot.Site == order.Site && slot.Zone == order.Zone && slot.Entity == order.Entity && slot.StructurePlusOne == order.StructurePlusOne
            && Vector2.DistanceSquared(slot.Point, order.Point) < 1f)
            return; // the same order again: the body's echo of a bot's, or a repeat
        slot = order;
        Stats.Orders++;
        Ctx.RecordOrder(s, order, own);
        if (!own && order.Active && s.Leader != 0 && _entityIndex.TryGetValue(s.Leader, out int li) && _agentOfEntity[li] is int lai and >= 0)
        {
            // Wake the squad leader quickly so the platoon's orders turn into the squad's on the HUD.
            Agent sqLeader = _agents[lai];
            sqLeader.Social.LeadThinkAt = Math.Min(sqLeader.Social.LeadThinkAt, _now + sqLeader.SimRng.Range(1.5f, 4f));
        }
        foreach (Agent a in s.Members)
        {
            a.Social.OrderWeighedAt = double.NaN;
            // [guess] Taking in a HUD marker and acting on it: a couple of seconds.
            double at = TimingOn ? _now + 0.5 + TakesItInAfter(a) : _now + a.SimRng.Range(0.8f, 4f);
            if (at < a.Objectives.SiteReviewAt)
                a.Objectives.SiteReviewAt = at;
            if (a.Goal == Goal.Roam)
                a.Objectives.RoamTarget = -1;
            a.NeedsDecision = true;
        }
        if (order.Zone >= 0 && order.Zone != s.Zone)
            SetSquadZone(s, order.Zone);
        if (_zones.Length == 0 && _sites.Length == 0 && order.Active && Nav.EnsureRoamFields())
        {
            int near = NearestRoamPoint(order.Point, new Vector3(order.Point, order.Z), -1, s.Team);
            if (near >= 0)
            {
                s.RoamTarget = near;
                s.RoamSince = _now;
                s.RoamUntil = _now + 600;
            }
        }
    }

    /// <summary>Whether this follower heeds its squad's order: weighed once per order, by Obedience. A leader follows its own.</summary>
    private bool Heeds(Agent a, in LeadOrder o)
    {
        if (!o.Active)
            return false;
        if ((uint)a.Social.Squad < (uint)_squads.Count && _squads[a.Social.Squad].Leader == a.EntityId && a.EntityId != 0)
            return true;
        if (a.Social.OrderWeighedAt != o.At)
        {
            a.Social.OrderWeighedAt = o.At;
            a.Social.HeedsOrder = a.SimRng.NextFloat() < HeedChance(a);
            if (a.Social.HeedsOrder)
                Stats.OrdersHeeded++;
            else
                Stats.OrdersIgnored++;
        }
        return a.Social.HeedsOrder;
    }

    /// <summary>
    /// How likely a follower takes an order [guess]: none for a lone wolf or a
    /// seeker ("some will just ignore"), about three in four at
    /// the middle of Obedience, nearly all of the most obedient.
    /// </summary>
    internal static float HeedChance(Agent a) =>
        a.Social.LoneWolf || a.Objectives.Role == Role.Seeker ? 0f
        : Math.Clamp((0.5f + 1.2f * (a.Mind.Obedience - 0.45f)) * (a.Mind.Individual ? a.Mind.AgendaHeedMult : 1f), 0.05f, 0.97f);

    /// <summary>The objective a heeding follower's order points at, -1 for none. Read by ChooseSite and ReviewSite.</summary>
    private int OrderedSiteFor(Agent a)
    {
        if (!Ctx.ChainKnown || (uint)a.Social.Squad >= (uint)_squads.Count)
            return -1;
        LeadOrder o = Ctx.OrderOf(_squads[a.Social.Squad]);
        if (o.Site < 0 || !Heeds(a, o))
            return -1;
        Stance stance = StanceOf(o.Site, a.Team);
        return stance is Stance.Done or Stance.Locked ? -1 : o.Site;
    }

    /// <summary>
    /// The lean a squadmate adds while just travelling back toward a living
    /// leader who is too far away (the same shape as the party's company
    /// drift). Only with a known leader and an order heeded.
    /// </summary>
    private Vector2 LeaderDrift(Agent a, Vector2 position)
    {
        if (!Ctx.ChainKnown || a.Social.LoneWolf || (uint)a.Social.Squad >= (uint)_squads.Count)
            return default;
        Squad s = _squads[a.Social.Squad];
        if (s.Leader == 0 || s.Leader == a.EntityId || !_entityIndex.TryGetValue(s.Leader, out int li)
            || (_entities[li].Flags & EntityFlags.Alive) == 0)
            return default;
        LeadOrder o = Ctx.OrderOf(s);
        if (!o.Active || !Heeds(a, o))
            return default;
        Vector2 to = PositionOf(li) - position;
        float d = to.Length();
        if (d <= LeaderDriftNear || d >= LeaderDriftFar)
            return default;
        return to / d * (LeaderDriftLean * MathF.Min(1f, (d - LeaderDriftNear) / Scaled(30f)));
    }

    // ---- What leaders do ----

    /// <summary>Once a second: the body's chain read in, every bot leader's orders, tags and strikes, and strikes landing.</summary>
    internal void UpdateLeaders()
    {
        if (!Ctx.ChainKnown)
            return;
        ResolveUnits();
        LandStrikes();
        foreach (Agent a in _agents)
        {
            NoteStrikeRefused(a);
            if (a.Social.Rank < Ranks.SquadLeader || a.EntityIndex < 0)
                continue;
            try
            {
                if (_now >= a.Social.LeadThinkAt)
                    LeadThink(a);
                if (a.Alive && _now >= a.Social.TagThinkAt)
                    TagThink(a);
                if (_now >= a.Social.ScanThinkAt)
                    ScanThink(a);
                if (_now >= a.Social.StrikeThinkAt)
                    StrikeThink(a);
                if (a.Social.Rank >= Ranks.Commander && _now >= a.Social.StrategicThinkAt)
                    StrategicThink(a);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Ctx.Fault(a, "lead", e);
            }
        }
    }

    /// <summary>The next think, by initiative: an eager leader every 18-30 s, a quiet appointed leader slower but never mute.</summary>
    private void NextLeadThink(Agent a) =>
        a.Social.LeadThinkAt = a.Mind.Initiative < NoInitiative
            ? double.PositiveInfinity
            : _now + (LeadThinkSlow + (LeadThinkFast - LeadThinkSlow) * a.Mind.Initiative) * a.SimRng.Range(0.7f, 1.3f) * a.Mind.CadenceMult;

    /// <summary>
    /// A leader's turn to think about its orders. The commander points each
    /// platoon; a platoon leader points each squad of its platoon; a squad
    /// leader points its own squad, and takes its platoon leader's order by
    /// its own Obedience (forwarding it as the squad's own so squadmates see it).
    /// </summary>
    private void LeadThink(Agent a)
    {
        bool first = a.Social.LeadThinkAt == 0;
        NextLeadThink(a);
        if (first)
        {
            // A first look at the match a few seconds in, not at the very first second;
            // quiet appointed leaders in objective modes still wake once for a first order.
            if (a.Mind.Initiative >= NoInitiative || _sites.Length > 0 || _zones.Length > 0)
                a.Social.LeadThinkAt = _now + a.SimRng.Range(3f, 8f);
            return;
        }
        if ((uint)a.Social.Squad >= (uint)_squads.Count)
            return;
        Squad own = _squads[a.Social.Squad];
        if (a.Social.Rank >= Ranks.Commander)
            CommandPlatoons(a);
        bool orderedOwn = false;
        if (a.Social.Rank >= Ranks.PlatoonLeader && own.Platoon >= 0)
            orderedOwn = OrderPlatoon(a, own.Platoon, own);
        if (own.Leader != a.EntityId)
            return;
        // A platoon leader's order to this squad: forwarded as the squad's own so squadmates get HUD callouts/XP.
        if (own.PlatoonOrder.Active && own.PlatoonOrder.Issuer != a.EntityId && own.PlatoonOrder.At > own.Order.At
            && (a.Mind.Initiative < NoInitiative && !own.Order.Active
                || a.SimRng.NextFloat() < (!own.Order.Active ? MathF.Max(HeedChance(a), 0.7f) : HeedChance(a))))
        {
            IssueOrder(a, own, own.PlatoonOrder);
            return;
        }
        if (a.Mind.Initiative < NoInitiative)
        {
            if (!own.Order.Active && (_sites.Length > 0 || _zones.Length > 0)
                && PickObjective(a, Flat(Feet(a)), avoid: Span<int>.Empty, keep: -1, lane: LaneOf(own)) is { } initial)
                IssueOrder(a, own, initial);
            return;
        }
        // A structure that matters more than the objective now: marked for the squad to repair or destroy (ShooterModule.Structures.cs).
        if (StructureMark(a, own) is { } mark)
        {
            if (own.Order.StructurePlusOne != mark.StructurePlusOne)
                Stats.StructureMarks++;
            IssueOrder(a, own, mark);
            return;
        }
        if (orderedOwn)
            return;
        if (PickObjective(a, Flat(Feet(a)), avoid: Span<int>.Empty, keep: own.Order.Active ? Math.Max(own.Order.Site, own.Order.Zone) : -1, lane: LaneOf(own)) is { } pick)
            IssueOrder(a, own, pick);
    }

    /// <summary>
    /// The objective (or, with none, the place) a leader would send a unit to.
    /// A good reader weighs what the match needs and where the enemy is weak;
    /// a poor one takes what is near itself.
    /// </summary>
    private LeadOrder? PickObjective(Agent a, Vector2 from, ReadOnlySpan<int> avoid, float spread = 0, int keep = -1, int lane = -1)
    {
        float reads = a.Mind.ReadsFight;
        if (_sites.Length > 0)
        {
            int best = -1;
            float bestScore = 0;
            for (int i = 0; i < _sites.Length; i++)
            {
                Stance stance = StanceOf(i, a.Team);
                float value = stance switch
                {
                    Stance.Stop => 3f,
                    Stance.Take => 1.6f,
                    Stance.Guard => 1.3f,
                    Stance.Hold => 1f,
                    Stance.Calm => 0.25f,
                    _ => 0f,
                };
                if (value <= 0)
                    continue;
                // What a good reader sees: the end of a chain in play counts double,
                // a requirement of something it is taking counts more.
                if (_sites[i].Requires.Length > 0 && stance is Stance.Take or Stance.Hold)
                    value *= 1f + reads;
                Vector2 at = _sites[i].Stand;
                int enemies = ContactsNear(a.Team, at, SiteWatch, SiteContactAge);
                int friends = FriendsNear(a.Team, at, SiteWatch);
                float smart = value
                    * (stance == Stance.Take ? 1f / (1f + 0.35f * enemies) / (1f + friends / 10f)
                        : stance is Stance.Stop or Stance.Hold or Stance.Guard ? 1f + 0.25f * enemies : 1f)
                    / (1f + Vector2.Distance(from, at) / Scaled(400f));
                float naive = value / (1f + Vector2.Distance(Flat(Feet(a)), at) / Scaled(60f));
                float score = MathF.Exp((1f - reads) * MathF.Log(MathF.Max(naive, 1e-4f)) + reads * MathF.Log(MathF.Max(smart, 1e-4f))
                    + 0.6f * (1f - reads) * a.SimRng.Gaussian());
                foreach (int taken in avoid)
                    if (taken == i)
                        score /= 1f + spread;
                // People keep the order they gave unless something is clearly better.
                if (i == keep)
                    score *= KeepOrder;
                // A squad with an area is sent elsewhere only when nothing there needs it (ShooterModule.Lanes.cs).
                if (!InLane(lane, _sites[i].Squads))
                    score *= LeaderOutOfLane;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = i;
                }
            }
            return best < 0 ? null : new LeadOrder
            {
                Kind = OrderKinds.Objective, Site = best, Zone = -1, Point = _sites[best].Stand, Z = _sites[best].StandZ,
                At = _now, Issuer = a.EntityId,
            };
        }
        if (_zones.Length > 0)
        {
            int best = -1;
            float bestScore = 0;
            for (int z = 0; z < _zones.Length; z++)
            {
                float value = _zones[z].Owner == a.Team ? 1f : 2f;
                int enemies = ContactsNear(a.Team, _zones[z].Position, SiteWatch, SiteContactAge);
                float smart = value * (_zones[z].Owner == a.Team ? 1f + 0.25f * enemies : 1f / (1f + 0.35f * enemies));
                float naive = value / (1f + Vector2.Distance(from, _zones[z].Position) / Scaled(60f));
                float score = (1f - reads) * naive + reads * smart + 0.3f * (1f - reads) * a.SimRng.NextFloat();
                foreach (int taken in avoid)
                    if (taken == z)
                        score /= 1f + spread;
                if (z == keep)
                    score *= KeepOrder;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = z;
                }
            }
            return best < 0 ? null : new LeadOrder
            {
                Kind = OrderKinds.Objective, Site = -1, Zone = best, Point = _zones[best].Position, Z = _zones[best].Height,
                At = _now, Issuer = a.EntityId,
            };
        }
        // No objectives: where to go. A good reader goes where the team last met
        // the enemy; a poor one picks somewhere on the way.
        if (!Nav.EnsureRoamFields())
            return null;
        int pick = ChooseRoamPoint(a.Team, 0.3f + 0.4f * reads, ref a.SimRng, Feet(a), -1);
        if (pick < 0)
            return null;
        return new LeadOrder
        {
            Kind = OrderKinds.Point, Site = -1, Zone = -1, Point = _roamPoints[pick].Position, Z = _roamPoints[pick].Height,
            At = _now, Issuer = a.EntityId,
        };
    }

    /// <summary>
    /// A platoon leader points the squads of its platoon. A good reader spreads
    /// them over what the match needs; a poor one sends them all to one place.
    /// </summary>
    private bool OrderPlatoon(Agent a, int platoon, Squad own)
    {
        List<Squad> squads = [];
        foreach (Squad s in _squads)
            if (s.Team == a.Team && s.Platoon == platoon && s.BodyId >= 0)
                squads.Add(s);
        if (squads.Count == 0)
            return false;
        // The commander's order to this platoon, taken by Obedience: the platoon's main effort.
        LeadOrder? main = null;
        foreach (PlatoonState p in Ctx.Platoons)
            if (p.Team == a.Team && p.Number == platoon && p.Order.Active && p.Order.Issuer != a.EntityId
                && a.SimRng.NextFloat() < HeedChance(a))
                main = p.Order;
        Span<int> taken = stackalloc int[squads.Count];
        int count = 0;
        float spread = 3f * a.Mind.ReadsFight;
        // A poor reader thinks once for the whole platoon: everyone to one place.
        bool oneForAll = a.Mind.ReadsFight < PoorReader;
        LeadOrder? first = null;
        bool orderedOwn = false;
        foreach (Squad s in squads)
        {
            Vector2 from = SquadCentre(s) ?? Flat(Feet(a));
            LeadOrder? mark = !oneForAll && a.Mind.ReadsFight >= PoorReader ? StructureMark(a, s) : null;
            LeadOrder? pick = main is { } m && (count == 0 || a.SimRng.NextFloat() < 0.5f) ? m with { Issuer = a.EntityId, At = _now }
                : oneForAll && first is not null ? first
                : mark is { } structMark && a.SimRng.NextFloat() < 0.45f ? structMark
                : PickObjective(a, from, taken[..count], spread,
                    keep: (s.Leader == a.EntityId ? s.Order : s.PlatoonOrder) is { Active: true } held ? Math.Max(held.Site, held.Zone) : -1, lane: LaneOf(s));
            first ??= pick;
            if (pick is not { } o)
                continue;
            if (o.Site >= 0 || o.Zone >= 0)
                taken[count++] = o.Site >= 0 ? o.Site : o.Zone;
            if (s.Leader == a.EntityId)
            {
                IssueOrder(a, s, o);
                if (s == own)
                    orderedOwn = true;
            }
            else
                IssuePlatoonOrder(a, s, o);
        }
        Stats.PlatoonThinks++;
        return orderedOwn;
    }

    /// <summary>The commander points each platoon of its team (the brain's own; on the wire only where the game has a commander's order).</summary>
    private void CommandPlatoons(Agent a)
    {
        List<PlatoonState> platoons = [];
        foreach (PlatoonState p in Ctx.Platoons)
            if (p.Team == a.Team)
                platoons.Add(p);
        Span<int> taken = stackalloc int[Math.Max(1, platoons.Count)];
        int count = 0;
        float spread = 3f * a.Mind.ReadsFight;
        LeadOrder? first = null;
        foreach (PlatoonState p in platoons)
        {
            LeadOrder? pick = a.Mind.ReadsFight < PoorReader && first is not null ? first : PickObjective(a, Flat(Feet(a)), taken[..count], spread);
            first ??= pick;
            if (pick is not { } o)
                continue;
            taken[count++] = o.Site >= 0 ? o.Site : o.Zone;
            p.Order = o;
            if (_commandOrderAbility >= 0)
                QueueAbility(a, _commandOrderAbility, WireTarget(o), new Vector3(float.NaN), float.NaN);
        }
        Stats.CommanderOrders++;
    }

    private Vector2? SquadCentre(Squad s)
    {
        Vector2 sum = default;
        int n = 0;
        foreach (Agent m in s.Members)
        {
            if (!m.Alive || m.EntityIndex < 0)
                continue;
            sum += PositionOf(m.EntityIndex);
            n++;
        }
        return n > 0 ? sum / n : null;
    }

    /// <summary>The wire target of an order: the objective's id with the flag, the entity, or none.</summary>
    private uint WireTarget(in LeadOrder o) => o.Kind switch
    {
        OrderKinds.Objective when o.Site >= 0 => OrderKinds.ObjectiveFlag | (uint)_sites[o.Site].Id,
        OrderKinds.Objective when o.Zone >= 0 => OrderKinds.ObjectiveFlag | (uint)_zones[o.Zone].Id,
        OrderKinds.Objective when o.Structure >= 0 && o.Structure < _repairs.Length => OrderKinds.ObjectiveFlag | (uint)_repairs[o.Structure].Id,
        OrderKinds.Entity => o.Entity,
        _ => 0,
    };

    /// <summary>A squad leader's own order to its squad: applied here, and sent to the body to show.</summary>
    private void IssueOrder(Agent a, Squad s, LeadOrder o)
    {
        o.Issuer = a.EntityId;
        o.At = _now;
        bool same = s.Order.Active && s.Order.Site == o.Site && s.Order.Zone == o.Zone && s.Order.Kind == o.Kind && s.Order.StructurePlusOne == o.StructurePlusOne
            && Vector2.DistanceSquared(s.Order.Point, o.Point) < 1f;
        if (same)
            return;
        SetOrder(s, o, own: true);
        Stats.BotOrders++;
        if (_orderAbility >= 0 && o.Kind != OrderKinds.Point)
            QueueAbility(a, _orderAbility, WireTarget(o), new Vector3(float.NaN), float.NaN);
    }

    /// <summary>A platoon leader's order to one of its squads.</summary>
    private void IssuePlatoonOrder(Agent a, Squad s, LeadOrder o)
    {
        o.Issuer = a.EntityId;
        o.At = _now;
        if (s.PlatoonOrder.Active && s.PlatoonOrder.Site == o.Site && s.PlatoonOrder.Zone == o.Zone && s.PlatoonOrder.Kind == o.Kind
            && s.PlatoonOrder.StructurePlusOne == o.StructurePlusOne)
            return;
        SetOrder(s, o, own: false);
        Stats.BotOrders++;
        if (_platoonOrderAbility >= 0 && o.Kind != OrderKinds.Point)
            QueueAbility(a, _platoonOrderAbility, WireTarget(o), new Vector3(float.NaN), s.BodyId);
    }

    /// <summary>An ability command for this tick's controls. X carries the squad addressed for an order (NaN: the issuer's own).</summary>
    private void QueueAbility(Agent a, int ability, uint target, Vector3 point, float squad)
    {
        AbilitySpec spec = Ctx.Abilities[ability];
        _leadCommands.Add(new CommandRecord
        {
            Slot = (ushort)a.Slot,
            Kind = CommandKind.Ability,
            Id = (ushort)spec.Id,
            TargetEntity = target,
            X = spec.Effect == "order" ? squad : point.X,
            Y = spec.Effect == "order" ? float.NaN : point.Y,
            Z = spec.Effect == "order" ? float.NaN : point.Z,
        });
    }

    /// <summary>The leaders' commands go out with this tick's controls.</summary>
    internal void EmitLeadCommands(ActFrame act)
    {
        foreach (CommandRecord c in _leadCommands)
            act.AddCommand(c);
        _leadCommands.Clear();
    }

    /// <summary>A change of hands is news a good leader acts on soon; a poor one waits for its next look (a stale order).</summary>
    private void LeadersHearSiteChange()
    {
        foreach (Agent a in _agents)
        {
            if (a.Social.Rank < Ranks.SquadLeader || a.Mind.Initiative < NoInitiative)
                continue;
            if (a.SimRng.NextFloat() >= a.Mind.ReadsFight)
                continue;
            double at = _now + a.SimRng.Range(2f, 8f);
            if (at < a.Social.LeadThinkAt)
                a.Social.LeadThinkAt = at;
        }
    }

    // ---- Counting what a leader knows ----

    /// <summary>The team's known enemies near a point, seen more lately than the age.</summary>
    private int ContactsNear(byte team, Vector2 at, float reach, float age)
    {
        int n = 0;
        foreach ((Vector2 p, double seen, _) in KnownEnemies(team).Values)
            if (_now - seen < age && Vector2.DistanceSquared(p, at) < reach * reach)
                n++;
        return n;
    }

    /// <summary>Living teammates (people and bots) near a point.</summary>
    private int FriendsNear(byte team, Vector2 at, float reach)
    {
        int n = 0;
        int count = Ctx.QueryNear(at, reach);
        for (int i = 0; i < count; i++)
            if (_entities[Ctx.Near[i]].Team == team)
                n++;
        return n;
    }

    // ---- Tags: revealing an enemy to the squad ----

    /// <summary>
    /// A leader that sees an enemy of a kind its reveal ability can name marks
    /// it for its squad now and then: the eager more, the quiet never.
    /// </summary>
    private void TagThink(Agent a)
    {
        a.Social.TagThinkAt = _now + a.SimRng.Range(1.5f, 3f);
        if (a.Mind.Initiative < NoInitiative)
            return;
        int ability = ReadyAbility(a, "reveal", "entity");
        if (ability < 0)
            return;
        AbilitySpec spec = Ctx.Abilities[ability];
        bool people = spec.Targets is null || spec.Targets.Contains("person");
        bool vehicles = spec.Targets is not null && spec.Targets.Contains("vehicle");
        uint target = 0;
        Vector2 at = default;
        if (people)
        {
            for (int t = 0; t < MaxTracks && target == 0; t++)
                if (a.Perception.Tracks[t].State == TrackState.Visible)
                {
                    target = a.Perception.Tracks[t].Entity;
                    at = a.Perception.Tracks[t].Position;
                }
        }
        if (target == 0 && vehicles)
        {
            Vector3 eye = Feet(a) + new Vector3(0, 0, EyeHeight);
            for (int i = 0; i < Ctx.EntityCount && target == 0; i++)
            {
                ref EntityRecord v = ref _entities[i];
                if (v.Kind != EntityKind.Vehicle || (v.Flags & EntityFlags.Alive) == 0 || v.Team == a.Team || v.Team == NoTeam
                    || !Ctx.Hostile[a.Team * 256 + v.Team] || Ctx.EntitySeenTick[i] != _tick)
                    continue;
                Vector3 p = new(v.X, v.Y, v.Z + 1.5f);
                if (Vector3.DistanceSquared(eye, p) < Scaled(120f) * Scaled(120f) && Nav.MapLineOfSight(eye, p))
                {
                    target = v.Id;
                    at = new Vector2(v.X, v.Y);
                }
            }
        }
        if (target == 0 || a.SimRng.NextFloat() >= 0.15f + 0.35f * a.Mind.Leadership * a.Mind.Initiative)
            return;
        a.Social.AbilityReadyAt[ability] = _now + MathF.Max(spec.CooldownS, 8f);
        QueueAbility(a, ability, target, new Vector3(at, 0), float.NaN);
        RevealTo(a.Team, target, a.EntityId);
        Stats.Tags++;
    }

    /// <summary>A revealed enemy: its place is known to the team, and squadmates near the revealer turn to it.</summary>
    private void RevealTo(byte team, uint target, uint issuer)
    {
        if (!_entityIndex.TryGetValue(target, out int ti))
            return;
        Vector2 at = PositionOf(ti);
        AddContact(team, at, height: _entities[ti].Z);
        int squad = -1;
        foreach (Agent a in _agents)
            if (a.EntityId == issuer)
                squad = a.Social.Squad;
        foreach (Agent m in _agents)
        {
            if (!m.Alive || m.EntityIndex < 0 || m.Team != team || (squad >= 0 && m.Social.Squad != squad))
                continue;
            if (Vector2.DistanceSquared(PositionOf(m.EntityIndex), at) > Scaled(120f) * Scaled(120f))
                continue;
            Alert(m, target, at);
        }
    }

    // ---- Strikes ----

    /// <summary>The index of an ability of this effect (and optional target) the leader has and can use now, or -1.</summary>
    private int ReadyAbility(Agent a, string effect, string? target = null, int from = 0)
    {
        if (a.Social.AbilityReadyAt.Length != Ctx.Abilities.Length)
            a.Social.AbilityReadyAt = new double[Ctx.Abilities.Length];
        for (int i = from; i < Ctx.Abilities.Length; i++)
        {
            AbilitySpec s = Ctx.Abilities[i];
            if (s.Effect != effect || (target is not null && s.Target != target) || a.Social.Rank < s.Rank || _now < a.Social.AbilityReadyAt[i])
                continue;
            if (s.Teams is { Count: > 0 } teams && !teams.Contains(a.Team))
                continue;
            return i;
        }
        return -1;
    }

    /// <summary>
    /// Whose wait after a strike a leader shares: its platoon's; the whole
    /// side's (-1) in a game without platoons. Until 2026-12-28 always the
    /// side's: eight platoons took turns, and three strikes in four came 20 to
    /// 22 s after the last.
    /// </summary>
    private int StrikeUnit(Agent a)
    {
        if (Ctx.Units.TryGetValue(a.EntityId, out UnitInfo u) && u.Platoon >= 0)
            return u.Platoon;
        return (uint)a.Social.Squad < (uint)_squads.Count ? _squads[a.Social.Squad].Platoon : -1;
    }

    /// <summary>Until when this leader's side of the shared wait runs. A commander's is its own (-1) and that of the platoon it stands in, as a game may count either.</summary>
    private double StrikeSharedUntil(Agent a)
    {
        double until = _strikeReadyAt.GetValueOrDefault((a.Team, StrikeUnit(a)));
        return a.Social.Rank >= Ranks.Commander ? Math.Max(until, _strikeReadyAt.GetValueOrDefault((a.Team, -1))) : until;
    }

    private void StrikeSharedFrom(Agent a)
    {
        if (_strikeShared <= 0)
            return;
        _strikeReadyAt[(a.Team, StrikeUnit(a))] = _now + _strikeShared;
        if (a.Social.Rank >= Ranks.Commander)
            _strikeReadyAt[(a.Team, -1)] = _now + _strikeShared;
    }

    /// <summary>
    /// When a leader waiting on the shared cooldown looks again: some time after
    /// it is over, each its own, and now and then a good while after. Looking
    /// every few seconds all through the wait, the first to look called one the
    /// moment it ended [guess at the times].
    /// </summary>
    private double StrikeLookAgain(Agent a, double shared) =>
        shared + 1.5 + IndivRange(a, 0f, 1f) * IndivRange(a, 4f, 26f) * (1.3f - 0.6f * a.Mind.Initiative);

    /// <summary>
    /// What a leader of any rank has that shows the enemy for a while (a drone, a sensor or a satellite sweep):
    /// point-targeted reveal abilities scanned over contested objectives or known enemy clusters.
    /// </summary>
    private void ScanThink(Agent a)
    {
        a.Social.ScanThinkAt = _now + a.SimRng.Range(4f, 8f);
        if (StrikeSharedUntil(a) is var shared && _now < shared)
        {
            a.Social.ScanThinkAt = StrikeLookAgain(a, shared);
            return;
        }
        if (_now < StrikeAskingUntil(a))
            return;
        int ability = ReadyAbility(a, "reveal", "point");
        if (ability < 0)
            return;
        AbilitySpec spec = Ctx.Abilities[ability];
        Vector2 bestAt = default;
        float bestScore = 0;
        Dictionary<uint, (Vector2 At, double SeenAt, float Speed)> known = KnownEnemies(a.Team);
        foreach ((Vector2 c, double seen, _) in known.Values)
        {
            if (_now - seen > 12)
                continue;
            float score = 1f;
            foreach ((Vector2 o, double oSeen, _) in known.Values)
                if (_now - oSeen <= 12 && Vector2.DistanceSquared(o, c) < Scaled(40f) * Scaled(40f))
                    score += 0.5f;
            if (score > bestScore)
            {
                bestScore = score;
                bestAt = c;
            }
        }
        if (bestScore < 1.5f)
        {
            for (int i = 0; i < _sites.Length; i++)
            {
                if (StanceOf(i, a.Team) is not (Stance.Take or Stance.Stop or Stance.Guard))
                    continue;
                bestAt = _sites[i].Stand;
                bestScore = 1.5f;
                break;
            }
        }
        if (bestScore < 1.5f)
            return;
        float z = Nav.MapSnapToFloor(new Vector3(bestAt, Feet(a).Z), out Vector3 floor) ? floor.Z : Feet(a).Z;
        a.Social.AbilityReadyAt[ability] = _now + MathF.Max(spec.CooldownS, 10f);
        StrikeSharedFrom(a);
        QueueAbility(a, ability, 0, new Vector3(bestAt, z), float.NaN);
    }

    /// <summary>
    /// Officer in Charge strategic commands: Signals Jamming (early/active), Tactical Strike
    /// cooldown refresh (mid-match), and Blockade / Rapid Redeploy respawn modifiers.
    /// </summary>
    private void StrategicThink(Agent a)
    {
        bool first = a.Social.StrategicThinkAt == 0;
        a.Social.StrategicThinkAt = _now + (first ? a.SimRng.Range(5f, 15f) : a.SimRng.Range(8f, 20f));
        if (first)
            return;
        foreach (string effect in new[] { "jam", "refresh", "respawn_slow", "respawn_fast" })
        {
            if (effect == "refresh" && _now - Ctx.StartedAt < 90)
                continue;
            int ability = ReadyAbility(a, effect);
            if (ability < 0)
                continue;
            AbilitySpec spec = Ctx.Abilities[ability];
            a.Social.AbilityReadyAt[ability] = _now + MathF.Max(spec.CooldownS, 60f);
            QueueAbility(a, ability, 0, Feet(a), float.NaN);
            return;
        }
    }

    /// <summary>
    /// A leader with a strike ready looks for somewhere worth it: a cluster of
    /// enemies the team knows of, or enemies on an objective that matters. A
    /// good striker wants a fresh cluster and none of its own men near; a poor
    /// one takes an old contact or a lone one, and now and then its own men's
    /// ground.
    /// </summary>
    private void StrikeThink(Agent a)
    {
        a.Social.StrikeThinkAt = _now + a.SimRng.Range(3f, 6f);
        if (StrikeSharedUntil(a) is var shared && _now < shared)
        {
            a.Social.StrikeThinkAt = StrikeLookAgain(a, shared);
            return;
        }
        // One is asked for, by this leader or one that shares the wait: the answer first.
        if (a.Social.StrikeAskedAt > 0 || _now < StrikeAskingUntil(a))
            return;
        int ability = ReadyAbility(a, "strike");
        if (ability < 0 || a.SimRng.NextFloat() >= 0.3f + 0.6f * a.Mind.Initiative)
            return;
        // Ground shut to one kind of strike may be open to another it has.
        for (; ability >= 0; ability = ReadyAbility(a, "strike", from: ability + 1))
            if (!StrikeAbilityOut(a, ability) && AskForStrike(a, ability))
                return;
    }

    /// <summary>The best place for a strike of this kind, if any is worth it, asked for. Nobody is told and nothing is counted until the game takes it (<see cref="OnStrikeEvent"/>).</summary>
    private bool AskForStrike(Agent a, int ability)
    {
        AbilitySpec spec = Ctx.Abilities[ability];
        float sense = a.Mind.StrikeSense;
        float radius = MathF.Max(5f, spec.RadiusM);
        // How fast a contact stops counting: a good striker only trusts the last
        // few seconds, a poor one a minute-old sighting as much as a fresh one.
        float fade = 4f + 50f * (1f - sense);
        float best = 0;
        Vector2 bestAt = default;
        Dictionary<uint, (Vector2 At, double SeenAt, float Speed)> known = KnownEnemies(a.Team);
        foreach ((Vector2 c, double seen, _) in known.Values)
        {
            if (_now - seen > ContactLife)
                continue;
            float cluster = 0;
            foreach ((Vector2 o, double oSeen, float speed) in known.Values)
            {
                if (Vector2.DistanceSquared(o, c) >= radius * radius * 0.5f)
                    continue;
                // A good striker counts who will still be there when it lands: the
                // ones holding a spot, not the ones running through [guess].
                float stays = MathF.Exp(-sense * speed * spec.DelayS / radius);
                cluster += MathF.Exp(-(float)(_now - oSeen) / fade) * stays;
            }
            // Enemies on an objective the team needs count extra.
            for (int i = 0; i < _sites.Length; i++)
                if (StanceOf(i, a.Team) is Stance.Take or Stance.Stop
                    && Vector2.DistanceSquared(_sites[i].Stand, c) < Ctx.BySite(_sites[i], 30f) * Ctx.BySite(_sites[i], 30f))
                    cluster += 0.5f + sense;
            // Its own men there: only a careless striker calls it anyway, and not always.
            int friends = FriendsNear(a.Team, c, radius + 8f);
            if (friends > 0 && (sense >= CarelessStriker || a.SimRng.NextFloat() < 0.5f))
                continue;
            if (StrikeShut(a.Team, ability, c))
                continue; // the game would not have one there a while ago
            float score = cluster + 0.3f * (1f - sense) * a.SimRng.NextFloat();
            if (score > best)
            {
                best = score;
                bestAt = c;
            }
        }
        // The other side's standing structure: a strike can bring it down (ShooterModule.Armour.cs).
        bool onStructure = false;
        if (StructureStrikeTarget(a, sense, ability) is { } structure && structure.Score > best)
        {
            best = structure.Score;
            bestAt = structure.At;
            onStructure = true;
        }
        float need = 1f + 1.6f * sense;
        if (best < need)
            return false;
        float z = Nav.MapSnapToFloor(new Vector3(bestAt, Feet(a).Z), out Vector3 floor) ? floor.Z : Feet(a).Z;
        if (onStructure)
            Stats.StructureStrikes++;
        Vector2 aim = bestAt + new Vector2(a.SimRng.Gaussian(), a.SimRng.Gaussian()) * (2f + 6f * (1f - sense));
        a.Social.AbilityReadyAt[ability] = _now + StrikeAskingS;
        AskingFrom(a, _now + StrikeAskingS);
        QueueAbility(a, ability, 0, new Vector3(aim, z), float.NaN);
        (a.Social.StrikeAsked, a.Social.StrikeAskedAt, a.Social.StrikeAskedPoint) = (ability, _now, aim);
        Stats.Strikes++;
        return true;
    }

    // ---- What the game says to a strike ----

    /// <summary>
    /// How long after asking no <c>strike</c> event means no, seconds; and how long those who share the
    /// wait hold back meanwhile (over once it is answered: the answers are looked at once a second).
    /// </summary>
    private const float StrikeAnswerS = 1.5f, StrikeAskingS = 3f;
    /// <summary>[guess] How long a refusal is remembered; how far round the place it shuts the ground; how far apart two must be to say the kind of strike itself is out; and how many a side keeps.</summary>
    private const float StrikeShutS = 150f;
    private float StrikeShutM => Scaled(140f);
    private float StrikeOutM => Scaled(100f);
    private const int MaxStrikeRefusals = 16;

    /// <summary>Strikes the game would not have: a side's leaders share it, as people do who see the same map.</summary>
    private readonly List<(byte Team, int Ability, Vector2 Point, double At)> _strikeRefusals = [];
    /// <summary>Until when somebody who shares a wait has asked and has no answer yet.</summary>
    private readonly Dictionary<(byte Team, int Platoon), double> _strikeAsking = [];
    /// <summary>When the game last took a strike of this kind from leaders who share a wait.</summary>
    private readonly Dictionary<(byte Team, int Platoon, int Ability), double> _strikeTook = [];

    private double StrikeAskingUntil(Agent a)
    {
        double until = _strikeAsking.GetValueOrDefault((a.Team, StrikeUnit(a)));
        return a.Social.Rank >= Ranks.Commander ? Math.Max(until, _strikeAsking.GetValueOrDefault((a.Team, -1))) : until;
    }

    private void AskingFrom(Agent a, double until)
    {
        if (_strikeShared <= 0)
            return;
        _strikeAsking[(a.Team, StrikeUnit(a))] = until;
        if (a.Social.Rank >= Ranks.Commander)
            _strikeAsking[(a.Team, -1)] = until;
    }

    /// <summary>Whether the game lately would not have this kind of strike near here from this side.</summary>
    private bool StrikeShut(byte team, int ability, Vector2 at)
    {
        foreach ((byte t, int k, Vector2 p, double since) in _strikeRefusals)
            if (t == team && k == ability && _now - since < StrikeShutS && Vector2.DistanceSquared(p, at) < StrikeShutM * StrikeShutM)
                return true;
        return false;
    }

    /// <summary>
    /// Whether this kind of strike is out for the whole side (what fires it is down): refused at two places
    /// well apart. Not for leaders the game has taken one from since.
    /// </summary>
    private bool StrikeAbilityOut(Agent a, int ability)
    {
        double took = _strikeTook.GetValueOrDefault((a.Team, StrikeUnit(a), ability), double.NegativeInfinity);
        for (int i = 0; i < _strikeRefusals.Count; i++)
        {
            (byte t, int k, Vector2 p, double at) = _strikeRefusals[i];
            if (t != a.Team || k != ability || at <= took || _now - at >= StrikeShutS)
                continue;
            for (int j = i + 1; j < _strikeRefusals.Count; j++)
            {
                (byte t2, int k2, Vector2 p2, double at2) = _strikeRefusals[j];
                if (t2 == t && k2 == k && at2 > took && _now - at2 < StrikeShutS && Vector2.DistanceSquared(p, p2) > StrikeOutM * StrikeOutM)
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// A strike asked for that no event followed. A game announces every strike it takes (ATTACH-PROTOCOL
    /// 6.5), so this one it refused: something shields that ground, or what fires it is down. Nothing was
    /// fired, so nothing is reloading and nobody waits: the leader may try elsewhere, as a person who gets
    /// the "unavailable" buzz does, and the side knows.
    /// </summary>
    private void NoteStrikeRefused(Agent a)
    {
        if (a.Social.StrikeAskedAt <= 0 || _now - a.Social.StrikeAskedAt < StrikeAnswerS)
            return;
        a.Social.StrikeAskedAt = 0;
        AskingFrom(a, 0);
        if ((uint)a.Social.StrikeAsked >= (uint)a.Social.AbilityReadyAt.Length)
            return;
        Stats.StrikesRefused++;
        a.Social.AbilityReadyAt[a.Social.StrikeAsked] = _now + 8;
        _strikeRefusals.RemoveAll(r => _now - r.At >= StrikeShutS);
        if (_strikeRefusals.Count(r => r.Team == a.Team) >= MaxStrikeRefusals)
            _strikeRefusals.RemoveAt(_strikeRefusals.FindIndex(r => r.Team == a.Team));
        _strikeRefusals.Add((a.Team, a.Social.StrikeAsked, a.Social.StrikeAskedPoint, _now));
    }

    /// <summary>
    /// A structure changes: one of the other side's going down may have been what kept strikes off, one of its
    /// own mended may be what fires them. What was refused before is tried again. Gates and the like shield
    /// nothing from above [guess].
    /// </summary>
    private void NoteStrikesReopen(in RepairSiteState r, int owner, float integrity)
    {
        if (_strikeRefusals.Count == 0 || r.Integrity >= 1f == integrity >= 1f || Nav.IsBarrierObjective(r.Id))
            return;
        bool down = integrity < 1f;
        int side = down && r.Home != NoTeam ? r.Home : owner; // while a charge runs on it, its owner is who set it
        if (side == NoTeam)
            return;
        _strikeRefusals.RemoveAll(x => down ? Ctx.HostileTo(x.Team, (byte)side) : x.Team == side);
    }

    /// <summary>A strike the game took: its caller's wait and that of those who share it begin, its side knows where it comes down, and an enemy who can see it coming may run.</summary>
    internal void OnStrikeEvent(ref EventRecord e)
    {
        byte team = TeamOfEntity(e.A);
        float radius = MathF.Max(5f, e.Value);
        AbilitySpec? spec = null;
        int ability = -1;
        for (int i = 0; i < Ctx.Abilities.Length; i++)
            if (Ctx.Abilities[i].Id == (int)e.C)
                (spec, ability) = (Ctx.Abilities[i], i);
        if (spec is not null)
            foreach (Agent caller in _agents)
                if (caller.EntityId == e.A)
                    StrikeTaken(caller, ability, spec, new Vector3(e.X, e.Y, e.Z), radius);
        double until = _now + (spec?.DelayS ?? 5f) + (spec?.DurationS ?? 3f);
        Vector2 at = new(e.X, e.Y);
        if (team != NoTeam)
            WarnOfStrike(team, at, radius, until, own: true);
        foreach (byte other in Ctx.TeamIds)
            if (other != team)
                WarnOfStrike(other, at, radius, until, own: false);
    }

    private void StrikeTaken(Agent a, int ability, AbilitySpec spec, Vector3 at, float radius)
    {
        a.Social.StrikeAskedAt = 0;
        AskingFrom(a, 0);
        if (ability < a.Social.AbilityReadyAt.Length)
            a.Social.AbilityReadyAt[ability] = _now + spec.CooldownS;
        StrikeSharedFrom(a);
        _strikeTook[(a.Team, StrikeUnit(a), ability)] = _now;
        // The ground is open after all; and an answer that came late was no refusal.
        Stats.StrikesRefused -= _strikeRefusals.RemoveAll(r => r.Team == a.Team && r.Ability == ability && _now - r.At < 5 && Vector2.DistanceSquared(r.Point, Flat(at)) < 1f);
        _pendingStrikes.Add(new PendingStrike { LandAt = _now + spec.DelayS, Point = Flat(at), Z = at.Z, Radius = radius, Team = a.Team, Sense = a.Mind.StrikeSense });
        Ctx.RecordStrike(a, spec, Flat(at), at.Z, radius);
    }

    /// <summary>Bots of a side in or near a coming strike get out of it: all of the caller's side, and on the other side those who see the warning, by Savvy [guess].</summary>
    private void WarnOfStrike(byte team, Vector2 at, float radius, double until, bool own)
    {
        foreach (Agent m in _agents)
        {
            if (!m.Alive || m.EntityIndex < 0 || m.Team != team)
                continue;
            if (Vector2.DistanceSquared(PositionOf(m.EntityIndex), at) > (radius + 6f) * (radius + 6f))
                continue;
            if (!own && m.SimRng.NextFloat() >= 0.25f + 0.6f * m.Mind.Savvy)
                continue;
            m.Social.StrikeFrom = at;
            m.Social.StrikeRadius = radius + 4f;
            m.Social.StrikeUntil = until;
        }
    }

    /// <summary>Getting out from under a strike: away from its centre at a run, before anything else the feet were doing. True when it has taken the feet.</summary>
    internal bool TryGetStrikeEscape(Agent a, Vector2 position, float z, out Vector2 dir)
    {
        dir = default;
        if (_now >= a.Social.StrikeUntil)
            return false;
        Vector2 off = position - a.Social.StrikeFrom;
        float d = off.Length();
        if (d >= a.Social.StrikeRadius)
        {
            a.Social.StrikeUntil = 0;
            return false;
        }
        dir = d > 0.1f ? off / d : new Vector2(1, 0);
        for (int k = 0; k < 3 && !Nav.MapOnFloor(new Vector3(position + dir * 2f, z)); k++)
            dir = new Vector2(-dir.Y, dir.X) * (k == 1 ? -1 : 1);
        Stats.StrikeEscapeTicks++;
        return true;
    }

    /// <summary>
    /// Strikes this brain's leaders called, judged where they land from the
    /// ground truth: how many enemies and how many of its own men were under
    /// it. For the summary only; the body does the damage.
    /// </summary>
    private void LandStrikes()
    {
        for (int k = _pendingStrikes.Count - 1; k >= 0; k--)
        {
            PendingStrike s = _pendingStrikes[k];
            if (_now < s.LandAt)
                continue;
            _pendingStrikes.RemoveAt(k);
            int enemies = 0, friends = 0;
            int count = Ctx.QueryNear(s.Point, s.Radius);
            for (int i = 0; i < count; i++)
            {
                byte team = _entities[Ctx.Near[i]].Team;
                if (team == s.Team)
                    friends++;
                else if (Ctx.Hostile[s.Team * 256 + team])
                    enemies++;
            }
            bool onObjective = false;
            for (int i = 0; i < _sites.Length; i++)
                onObjective |= Vector2.DistanceSquared(_sites[i].Stand, s.Point) < (s.Radius + 10f) * (s.Radius + 10f);
            Stats.StrikesLanded++;
            Stats.StrikeEnemies += enemies;
            Stats.StrikeFriends += friends;
            if (enemies == 0)
                Stats.StrikesEmpty++;
            if (friends > 0)
                Stats.StrikesOnOwn++;
            if (onObjective)
                Stats.StrikesOnObjectives++;
            StrikeLog.Add((s.Sense, enemies, friends));
        }
    }

    /// <summary>Every strike judged at landing: the caller's strike sense, enemies and its own men under it (tests and the summary).</summary>
    internal readonly List<(float Sense, int Enemies, int Friends)> StrikeLog = [];

    // ---- Tools and tests ----

    /// <summary>The order the agent's squad works to, as a site index (-1 none): tests and tools.</summary>
    internal int SquadOrderSiteOf(Agent a) =>
        (uint)a.Social.Squad < (uint)_squads.Count && Ctx.OrderOf(_squads[a.Social.Squad]) is { Active: true } o ? o.Site : -1;

    /// <summary>The agent's squad's leader entity (0 none): tests and tools.</summary>
    internal uint SquadLeaderOf(Agent a) => (uint)a.Social.Squad < (uint)_squads.Count ? _squads[a.Social.Squad].Leader : 0;

    /// <summary>The squad's order's point, or null: tests and tools.</summary>
    internal Vector2? SquadOrderPointOf(Agent a) =>
        (uint)a.Social.Squad < (uint)_squads.Count && Ctx.OrderOf(_squads[a.Social.Squad]) is { Active: true } o ? o.Point : null;

    /// <summary>The id of the site at an index: tests and tools.</summary>
    internal int SiteIdOf(int site) => _sites[site].Id;

    internal int SiteCount => _sites.Length;

    internal Vector2 SiteStandOf(int site) => _sites[site].Stand;

    /// <summary>The site an agent is playing: tests and tools.</summary>
    internal static int SiteOf(Agent a) => a.Objectives.Site;
}
