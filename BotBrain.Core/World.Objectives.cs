using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Objectives worked by hand (the <c>interact</c> primitive): stand at one
/// and hold the interact action to take it from the other side, or to stop
/// them taking it. A game's whole objective mode can be built from these
/// with <c>requires</c> (spec section 6.3): Sabotage is two of them, then a
/// third that needs both.
/// <para>What the brain reads from each, and nothing else: its owner (the
/// team whose it is now, 255 for nobody's) and its progress, which for this
/// primitive says how firmly the owner holds it: 1 when settled, below 1
/// while a claim is still running down (a hack holding, a charge armed),
/// when the other side can still undo it. Its <c>requires</c> are the
/// objectives a team must hold, settled, before it can work this one.</para>
/// <para>Roles. Per team: a few <see cref="Role.Seeker"/>s who play for
/// kills and ignore objectives, and the rest split between
/// <see cref="Role.Defender"/>s, who keep the team's objectives, and
/// <see cref="Role.Attacker"/>s, who take the other side's. Never half and
/// half: the team's natural side (defending, for the team that starts
/// owning more) gets 51 to 57% (design numbers, 2026-11-17); a team that
/// starts owning every objective defends with 80% (2026-12-03). Losing an
/// objective, a player goes either to the team's other objective of its
/// kind or to whichever objective is nearest (persona <c>Rotate</c>).</para>
/// </summary>
public sealed partial class World
{
    private const byte NoTeam = 255;
    /// <summary>Share of each team that ignores objectives. [guess] "A small number"; no study measures it.</summary>
    private const float SeekerShareLow = 0.06f, SeekerShareHigh = 0.14f;
    /// <summary>The natural side's share of the rest (design numbers).</summary>
    private const float MajorShareLow = 0.51f, MajorShareHigh = 0.57f;
    /// <summary>[guess] The defending share of a team that starts owning every objective (Domination's and Sabotage's defenders; 2026-12-03).</summary>
    private const float AllOwnedDefendShare = 0.8f;
    /// <summary>
    /// Holding interact this long with nothing happening means the game is
    /// refusing (MAG locks Sabotage's uplinks once C opens): let go, and the
    /// team leaves it until it next changes, or for a few minutes at most.
    /// </summary>
    private const float GiveUpWorkSeconds = 12f;
    private float RefusedSeconds => ByMatch(240f);
    /// <summary>Progress at or above this is settled.</summary>
    private const float Settled = 0.999f;
    /// <summary>[guess] Share of an on-objective post's scans that go back to the console while the site is under attack: a rifle on the console is where the defenders looked, because that is where the enemy must come (a person spent 43% of one match facing it; 0.7 in the second revision bench bought the console bucket with the fighting — 15% → 8–9% — because the lanes went unwatched against attackers who hang back, so the bench settled at 0.35).</summary>
    private const float ConsoleWatch = 0.35f;
    /// <summary>[guess] Suppression at or above this gives ground: the post is dropped for the next band in.</summary>
    private const float BackOffSuppression = 6f;
    /// <summary>[guess] A peek (2026-11-24): a step this far toward a believed attacker to gain a sight line to it.</summary>
    private const float PeekNear = 2f, PeekFar = 5f;
    /// <summary>[guess] A peek is held this long, then the post walk-back has it.</summary>
    private const float PeekHold = 3f, PeekHoldMax = 5f;
    /// <summary>[guess] One peek at most in this span, from one peek's end to the next (s). Tightened in the merge's second pass: at 2–4 s held, 4–9 s apart, the peek was only about a fifth of the under-attack time and the fight never grew past the manager's bar.</summary>
    private const float PeekEvery = 3f, PeekEveryMax = 6f;
    /// <summary>[guess] At most this many route searches buy one post draw (2026-11-24): a spot with no route is rejected and the next candidate is tried, but a draw is never a search storm.</summary>
    private const int PostRouteChecks = 2;
    /// <summary>[guess] The on-objective ring keeps this much clearance off the console collider itself (2026-11-24): the ring was measured from the stand spot, which sometimes sits off the thing, and posts slid onto the workers' floor.</summary>
    private const float OnColliderClear = 0.8f;
    /// <summary>[guess] A live worker's stand spot at the console is not a post (2026-11-24): the attackers' work spot and the defenders' ring were the same floor in the stuck runs.</summary>
    private const float WorkerStandSpacing = 2.5f;
    /// <summary>A hunt that leads further than this from the objective an agent plays pulls it much less.</summary>
    private float FarFromSite => Scaled(60f);
    /// <summary>How far out a player stands guard over a teammate at work, metres.</summary>
    private const float GuardInner = 3f, GuardOuter = 10f;

    /// <summary>What an objective is to one team.</summary>
    private enum Stance : byte
    {
        /// <summary>The other side's, and this team cannot work it yet (or the game refused).</summary>
        Locked,
        /// <summary>The other side's (or nobody's), settled, and this team can work it: take it.</summary>
        Take,
        /// <summary>The other side's claim is running down: stop it.</summary>
        Stop,
        /// <summary>This team's claim is running down: guard it until it settles.</summary>
        Guard,
        /// <summary>This team's, settled, and the other side can work it now: defend it.</summary>
        Hold,
        /// <summary>This team's, settled, and nobody can work it yet: nobody's business (T12, 2026-11-19 — no one waits at a chain end before it opens).</summary>
        Calm,
        /// <summary>Locked for good: nobody's business any more.</summary>
        Done,
    }

    private struct Site
    {
        public int Id;
        /// <summary>The squads whose area it is (ObjectiveInfo.Squads, World.Lanes.cs); null for everyone's.</summary>
        public int[]? Squads;
        /// <summary>Where the thing is, and the nearest walkable spot to it.</summary>
        public Vector2 Position, Stand;
        /// <summary>The thing's height, and the height of the floor at the stand spot.</summary>
        public float Height, StandZ, Radius;
        /// <summary>Whether a body can stand within reach of it: if not (on a floor the map does not have), bots fight round it but cannot work it.</summary>
        public bool Reachable;
        public int Owner;
        public float Progress;
        /// <summary>Nobody can work it any more (the body says so): it needs neither taking nor keeping.</summary>
        public bool Locked;
        /// <summary>Indices of the sites a team must hold, settled, to work this one.</summary>
        public int[] Requires;
        public FlowField Flow;
        /// <summary>The agent (slot) at work on it, and when it last was — and whose team it is, so an enemy at it reads as something to stop, not to wait out. Only read while <c>Worker</c> is set, so the default 0 is never wrong.</summary>
        public int Worker;
        public int WorkerTeam;
        public double WorkerAt;
        /// <summary>
        /// A <c>carry</c> objective (2026-12-02): the entity to bring here (a
        /// vehicle), 0 for an ordinary one. Nobody works it by hand: the side
        /// bringing it in clears and holds the place (a guard's ring), its
        /// owners defend it, and a driver takes the vehicle in (World.Driving.cs).
        /// </summary>
        public uint Carry;
        /// <summary>
        /// The team it belonged to when first described (255 for nobody's;
        /// 2026-12-02). Its <see cref="Requires"/> bind only the others: its
        /// first owners may take it back whatever the chain says, as MAG's
        /// Domination defenders retake a lettered station after its cooling
        /// towers have fallen and locked.
        /// </summary>
        public int FirstOwner;
    }

    private sealed class TeamPlan(float seekers, float major, Role majorRole)
    {
        public readonly float Seekers = seekers, Major = major;
        public readonly Role MajorRole = majorRole;
    }

    private Site[] _sites = [];
    private readonly Dictionary<byte, TeamPlan> _teamPlans = [];
    /// <summary>Until when each team leaves a site alone after the game refused it (team * sites + site).</summary>
    private readonly Dictionary<int, double> _refused = [];
    /// <summary>First worker to hit GiveUpWorkSeconds on a site (team * sites + site), so a single wedged bot never locks out the team.</summary>
    private readonly Dictionary<int, (int FirstSlot, double FirstAt)> _refusePending = [];
    private readonly List<byte> _teamIds = [];
    private Rng _roleRng;

    private void SetSites(ObjectivesMessage message)
    {
        _roleRng = new Rng(_options.Seed * 0x9E3779B97F4A7C15UL + 0x5173UL);
        // Structures to repair (Tool "repair") are gear work, kept apart (World.Gear.cs SetRepairs).
        List<ObjectiveInfo> infos = [.. message.Objectives.Where(o => (o.Primitive == "interact" && o.Tool is null) || (o.Primitive == "carry" && !o.ByHand))]; // by hand: World.HandCarry.cs
        Site[] sites = new Site[infos.Count];
        for (int i = 0; i < infos.Count; i++)
        {
            ObjectiveInfo o = infos[i];
            Vector2 at = new(o.X, o.Y);
            float radius = MathF.Max(0.5f, o.Radius);
            (Vector2 stand, float standZ, bool reachable) = StandFor(at, o.Z, radius);
            sites[i] = new Site
            {
                Id = o.Id,
                Position = at,
                Stand = stand,
                StandZ = standZ,
                Reachable = reachable,
                Height = o.Z,
                Radius = radius,
                Owner = o.OwnerTeam,
                Progress = o.Progress,
                Locked = o.Locked,
                Requires = [.. o.Requires.Select(r => infos.FindIndex(x => x.Id == r)).Where(r => r >= 0)],
                Worker = -1,
                Carry = o.Primitive == "carry" ? Math.Max(1u, o.AttachedEntity) : 0,
                FirstOwner = o.OwnerTeam,
                Squads = o.Squads is { } squads ? [.. squads] : null,
            };
        }
        // Each objective's field is a walk over the whole map, independent of the others: one per core
        // (2026-12-03; 28 of them on a Domination level). Each writes only its own slot.
        NavOverlaySnapshot? snap = NavOverlay;
        Parallel.For(0, sites.Length, i => sites[i].Flow = _map.BuildFlowField(new Vector3(sites[i].Stand, sites[i].StandZ), snap));
        _sites = sites;
        BuildSideSites();
        _waysIn.Clear();
        _bearingWays.Clear();
        _wayInWins.Clear();
        _siteAttackedAt = new double[sites.Length];
        SiteReport = sites.Length == 0 ? null : string.Join("; ", sites.Select((s, i) =>
            $"objective {s.Id} at ({s.Position.X:F0}, {s.Position.Y:F0}, {s.Height:F0}): "
            + (s.Reachable ? $"workable from {Vector2.Distance(s.Position, s.Stand):F1} m" : $"NOT workable, nearest ground {Vector2.Distance(s.Position, s.Stand):F1} m off at height {s.StandZ:F0}")
            + $", {(float.IsFinite(s.Flow.DistanceFrom(SpawnOf(s.Owner))) ? "reached" : "NOT reached")} from its owner's spawn"
            + SideReach(s)
            + $", {WaysIn(i).Length} ways in ({string.Join(" ", WaysIn(i).Select(w => $"{w.Bearing * 180f / MathF.PI:F0}°"))})"
            + (WaysIn(i).Length == 0 ? $", {BearingWays(i).Length} fallback bearings ({string.Join(" ", BearingWays(i).Select(w => $"{w.Bearing * 180f / MathF.PI:F0}°"))})" : "")));
        _teamPlans.Clear();
        _refused.Clear();
        _refusePending.Clear();
        ResetPushState();
        _approaches.Clear();
        _firstLine.Clear();
        _approachRoutes.Clear();
        foreach (Agent a in _agents)
        {
            a.Site = -1;
            a.SiteReviewAt = _now;
        }
    }

    /// <summary>What the brain made of the interact objectives, for the host's log: where bots can stand to work each.</summary>
    public string? SiteReport { get; private set; }

    /// <summary>How far above a thing's own height its floor may lie, metres [measured: 0.31-0.54 m on MAG's levels; the margin a guess].</summary>
    private const float StandAbove = 0.8f;

    /// <summary>
    /// Where to stand to work something at <paramref name="at"/>, height
    /// <paramref name="height"/>: the nearest walkable cell within 12 m whose
    /// ground is near the thing's own height (a console on a floor the map
    /// does not have is not worked from the street below it). Reachable when
    /// that cell is within the reach the game gave.
    /// </summary>
    private (Vector2 Stand, float Z, bool Reachable) StandFor(Vector2 at, float height, float reach)
    {
        if (_map.Nav is { } nav)
        {
            // On the mesh: the floor under the thing, from 2.6 m below it to a little above, within 12 m.
            // 0.8 m above, not 0.3 (2026-12-21): the mesh's floor lies up to 0.54 m over a thing's own height on MAG's
            // levels, and with 0.3 nine objectives (both of Voz's first transports, Cosmodrome's uplink A) had no
            // stand spot within reach, so no bot ever worked them. Below 1 m, so never the top of a console or crate.
            if (nav.Floor(new Vector3(at, height), out _, out Vector3 floor, across: 12f, below: 2.6f, above: StandAbove))
                return (Flat(floor), floor.Z, Vector2.Distance(Flat(floor), at) <= reach);
            return _map.SnapToFloor(new Vector3(at, height), out Vector3 near) ? (Flat(near), near.Z, false) : (at, height, false);
        }
        Vector2 best = at, any = at;
        float bestScore = float.PositiveInfinity, anyDistance = float.PositiveInfinity;
        int cx = _map.CellX(at.X), cy = _map.CellY(at.Y), r = (int)MathF.Ceiling(12f / _map.CellSize);
        for (int y = cy - r; y <= cy + r; y++)
        {
            for (int x = cx - r; x <= cx + r; x++)
            {
                if (_map.IsBlockedCell(x, y))
                    continue;
                Vector2 c = _map.CellCenter(x, y);
                float d = Vector2.Distance(c, at);
                if (d > 12f)
                    continue;
                if (d < anyDistance)
                {
                    anyDistance = d;
                    any = c;
                }
                // Feet a little below the thing worked, at most a step or two off.
                float rise = _map.HasGround ? MathF.Abs(_map.GroundAt(c) + 1f - height) : 0;
                if (rise > 2.5f || d >= bestScore)
                    continue;
                bestScore = d;
                best = c;
            }
        }
        if (float.IsFinite(bestScore))
            return (best, _map.HasGround ? _map.GroundAt(best) : 0, bestScore <= reach);
        return (any, _map.HasGround ? _map.GroundAt(any) : 0, false);
    }

    /// <summary>
    /// Each side's spawn points as floors (2026-12-21): the mesh within 4 m of the point's own
    /// height, else the first floor under it (a drop zone in the air); NaN height for a point with
    /// no floor at all. Worked out once per map for <see cref="SideReach"/>.
    /// </summary>
    private Dictionary<int, List<Vector3>>? _spawnFloors;

    private Dictionary<int, List<Vector3>> SpawnFloors()
    {
        if (_spawnFloors is { } known)
            return known;
        Dictionary<int, List<Vector3>> floors = [];
        foreach (MapPoint p in _map.PointsOf(MapPointKind.Spawn))
        {
            Vector3 at = _map.PointAt(p), floor = new(p.Position, float.NaN);
            if (_map.Nav is not { } nav)
                floor = at;
            else if (nav.Snap(at, 4f, out Vector3 near))
                floor = near;
            else if (_map.LandingUnder(at + new Vector3(0, 0, 1.5f), out float land, out long polygon) && polygon != 0)
                floor = new Vector3(p.Position, land);
            if (!floors.TryGetValue(p.Team, out List<Vector3>? list))
                floors[p.Team] = list = [];
            list.Add(floor);
        }
        return _spawnFloors = floors;
    }

    /// <summary>
    /// For the host's log (2026-12-21): from how many of each side's spawn points the objective can
    /// be walked to. A side cut off from an objective sends its bots' route searches there in vain
    /// (Canal's and Baku's route storms of the 2026-12-21 round came from the sandbox putting a
    /// side's bunker spawns under the map; this line shows such a thing at a glance).
    /// </summary>
    private string SideReach(Site s)
    {
        int site = Array.FindIndex(_sites, x => x.Id == s.Id);
        var parts = new List<string>();
        foreach ((int team, List<Vector3> floors) in SpawnFloors().OrderBy(kv => kv.Key))
        {
            int reached = floors.Count(f => !float.IsNaN(f.Z) && float.IsFinite(SiteFlow(site, team).DistanceFrom(f)));
            int none = floors.Count(f => float.IsNaN(f.Z));
            parts.Add($"team {team} {reached}/{floors.Count}" + (none > 0 ? $" ({none} with no floor)" : ""));
        }
        return parts.Count == 0 ? "" : $", walked to from spawns: {string.Join(", ", parts)}";
    }

    private Vector2 SpawnOf(int team)
    {
        foreach (MapPoint p in _map.PointsOf(MapPointKind.Spawn))
            if (p.Team == team)
                return p.Position;
        return default;
    }

    /// <summary>An objective event for an interact objective: a change of owner, or of whether it is settled, has everyone playing objectives think again.</summary>
    private void OnSiteEvent(int id, int owner, float progress, ObjectiveFlags flags)
    {
        for (int i = 0; i < _sites.Length; i++)
        {
            ref Site s = ref _sites[i];
            if (s.Id != id)
                continue;
            bool locked = (flags & ObjectiveFlags.Locked) != 0;
            int was = s.Owner;
            // The pre-empt rule (2026-11-19, kept 2026-11-22): the
            // claim on a chain requirement deepening past PreemptProgress is
            // itself news — it is the moment a couple of defenders fall back
            // to the chain end (NearlyOpening turns true) — so it wakes the
            // reviews like any other change. Without this the window between
            // a claim starting and settling passes silently.
            bool changed = s.Owner != owner || (s.Progress >= Settled) != (progress >= Settled) || s.Locked != locked
                || (progress >= PreemptProgress) != (s.Progress >= PreemptProgress);
            s.Owner = owner;
            s.Progress = progress;
            s.Locked = locked;
            if (changed)
            {
                SiteChanged(i);
                Flock(i); // a few head for their side's objective under attack (World.Pushes.cs)
            }
            if (locked)
                CallEveryoneToTheEnd();
            if (changed)
                if (RebalanceStakes())
                    AlignPartyRoles(); // friends in one kind of seat again (World.Company.cs); an attacking side's rear guard follows what it can lose (owner, 2026-12-21)
            // Relationship web (World.Relations.cs): a team took the
            // objective — the bots that were playing it won together.
            if (owner != was && owner != 255)
            {
                OnFlowObjectiveFlip((byte)owner, s.Position);
                RelateObjectiveWin(i, (byte)owner);
                FeelObjective(i, was, owner); // World.Feelings.cs
                PlanObjective(i, owner); // World.Plans.cs
                TrackObjectiveWinStats(i, (byte)owner);
            }
        }
    }

    /// <summary>
    /// Everyone playing objectives hears of it (the game tells its players;
    /// MAG's HUD does), each after a moment, and thinks again. Whatever the
    /// game refused before may be open now.
    /// </summary>
    private void SiteChanged(int site)
    {
        Stats.SiteChanges++;
        LeadersHearSiteChange(); // leadership (World.Leaders.cs)
        foreach (byte team in _teamIds)
        {
            int key = team * _sites.Length + site;
            _refused.Remove(key);
            _refusePending.Remove(key);
        }
        foreach (Agent a in _agents)
        {
            if (a.Role is not (Role.Defender or Role.Attacker))
                continue;
            // [guess] Taking in a HUD change and deciding: half a second to a few.
            double at = _now + a.SimRng.Range(0.4f, 2.5f);
            if (at < a.SiteReviewAt)
                a.SiteReviewAt = at;
        }
    }

    private TeamPlan PlanFor(byte team)
    {
        if (_teamPlans.TryGetValue(team, out TeamPlan? plan))
            return plan;
        int owned = 0, others = 0;
        foreach (Site s in _sites)
        {
            if (s.Owner == team)
                owned++;
            else
                others++;
        }
        Role major = owned > others ? Role.Defender
            : owned < others ? Role.Attacker
            : _roleRng.NextFloat() < 0.5f ? Role.Defender : Role.Attacker;
        float seekers = _roleRng.Range(SeekerShareLow, SeekerShareHigh), share = _roleRng.Range(MajorShareLow, MajorShareHigh);
        // A team that starts owning every objective has nothing to take: its "attackers" only kept
        // what was already theirs, attacker style, hanging back along their own approach toward the
        // middle (owner, live Domination 2026-12-03: "too many bots hanging out in the middle of the
        // map not defending the 4 entry points"; 43-49% of the defending side). It defends with
        // most of them now [guess: 80%]; all of them held Sabotage too well (cosmodrome, one seed: C never
        // opened, against at 200 s), so a few still push out. A defender still goes back for what it
        // loses (FallbackWeight).
        if (others == 0 && owned > 0)
            share = AllOwnedDefendShare;
        plan = new TeamPlan(seekers, share, major);
        _teamPlans[team] = plan;
        return plan;
    }

    /// <summary>Gives a new agent the role its team is shortest of, against the team's plan.</summary>
    private void EnsureRole(Agent a)
    {
        if (a.Role != Role.None || _sites.Length == 0)
            return;
        TeamPlan plan = PlanFor(a.Team);
        Role minorRole = plan.MajorRole == Role.Defender ? Role.Attacker : Role.Defender;
        int seekers = 0, major = 0, minor = 0;
        foreach (Agent o in _agents)
        {
            if (o == a || o.Team != a.Team)
                continue;
            if (o.Role == Role.Seeker)
                seekers++;
            else if (o.Role == plan.MajorRole)
                major++;
            else if (o.Role == minorRole)
                minor++;
        }
        // Whole-number targets for the team with this agent in it: the natural
        // side always more than half of those playing objectives, never level.
        int n = seekers + major + minor + 1;
        int wantSeekers = EndInPlay(out _) ? 0 : (int)MathF.Round(n * plan.Seekers);
        int playing = n - wantSeekers;
        int wantMajor = Math.Min(playing, Math.Max(playing / 2 + 1, (int)MathF.Round(playing * plan.Major)));
        int wantMinor = playing - wantMajor;
        // An attacking side with nothing it can lose keeps no rear guard (owner, 2026-12-21; RebalanceStakes).
        if (plan.MajorRole == Role.Attacker)
        {
            wantMinor = (int)MathF.Round(wantMinor * StakeShare(a.Team));
            wantMajor = playing - wantMinor;
        }
        int shortMajor = wantMajor - major, shortMinor = wantMinor - minor, shortSeekers = wantSeekers - seekers;
        // 2026-11-18: slayers take the seeker role whenever the
        // team can still take one (they play for kills), while the watching
        // styles — overwatch, anchor, objective — never take it while an
        // objective seat is open. The number of seekers is unchanged: only
        // who fills it.
        // 2026-11-18): when both objective seats are
        // short, styles pick the side that fits them — the patient, watching
        // styles take the defend seat, slayers and wanderers the attack seat
        // — so the attackers are not mostly the two patient styles (measured:
        // 77% of attacker seats went to all-rounder+overwatch, while the
        // objective-style bots drew 19 defenders and 3 attackers). The
        // shortage math still fixes how many of each seat exist: only who
        // fills them changes, and a style always fills a short seat.
        int shortDefend = plan.MajorRole == Role.Defender ? shortMajor : shortMinor;
        int shortAttack = plan.MajorRole == Role.Attacker ? shortMajor : shortMinor;
        // The cast joins the lean before the style
        // does: a Holder wants the defending seat, a Rusher or
        // Stat-padder the attacking one. A style still fills a short seat if
        // its cast has no preference or its side is full.
        Role? prefer = a.P.Cast switch
        {
            CastKind.Holder => shortDefend > 0 ? Role.Defender : shortAttack > 0 ? Role.Attacker : null,
            CastKind.Rusher or CastKind.StatPadder => shortAttack > 0 ? Role.Attacker
                : shortDefend > 0 ? Role.Defender : null,
            _ => null,
        };
        prefer ??= a.P.Archetype switch
        {
            PlayArchetype.Camper or PlayArchetype.Gearhead or PlayArchetype.Medic => shortDefend > 0 ? Role.Defender
                : shortAttack > 0 ? Role.Attacker : null,
            PlayArchetype.Breacher or PlayArchetype.Rusher or PlayArchetype.Flanker or PlayArchetype.Menace => shortAttack > 0 ? Role.Attacker
                : shortDefend > 0 ? Role.Defender : null,
            _ => null,
        };
        a.Role = a.P.Archetype switch
        {
            PlayArchetype.Duelist or PlayArchetype.Rusher or PlayArchetype.Flanker when shortSeekers > 0 => Role.Seeker,
            _ when prefer is Role want => want,
            _ => shortMajor >= shortMinor && shortMajor >= shortSeekers ? plan.MajorRole
                : shortMinor >= shortSeekers ? minorRole
                : Role.Seeker,
        };
        Stats.Roles[(int)a.Role]++;
        a.Site = -1;
        a.SiteReviewAt = _now;
        a.SiteRecheckAt = _now + a.SimRng.Range(35f, 70f);
        RecordRole(a);
    }

    // ---- an attacking side's rear guard (owner, 2026-12-21) -------------
    // Live Unalaska Domination 2026-12-20: the attacking side (owning nothing
    // at the start) kept 43-49% of its objective players as defenders. Its
    // captures lock for good, so they had nothing to defend: they stood a
    // median 151 m from their objective, 66 m from their own spawn. The
    // owner: "if all bunkers are destroyed there is no need to defend the
    // back unless the enemies managed to repair a bunker then that should be
    // taken care of". A rebuilt structure is charge work (World.Armour.cs
    // ChargeScore, World.Structures.cs StructureMark), not a defender seat.
    // So: a side whose natural role is attack holds defender seats only while
    // it holds a settled objective an enemy can still work (Hold, the Sabotage
    // pre-empt included). Otherwise every
    // objective player attacks; seats come back when it takes something it
    // can lose (the chain guard: a held uplink the other side can undo).

    /// <summary>
    /// True when <paramref name="team"/> holds a settled objective an enemy can work (stance Hold, the
    /// Sabotage pre-empt included). A claim still running (Guard) is not one: both roles already guard
    /// their own claims (RoleWeight), and counting it swung half the side to defence and back on every
    /// 20 s capture (sandbox Unalaska, 2026-12-21).
    /// </summary>
    /// <summary>
    /// How much of its usual defence an attacking side wants: the share of the objectives it plays that
    /// are held at risk (Hold) against those it can take (Take). 0 with nothing at risk, 1 with nothing
    /// left to take. Measured in the sandbox (Unalaska, 2026-12-21): with one captured Burnoff waiting
    /// for its pair, the whole usual defence (53 of the side) went to it and came back when it locked.
    /// </summary>
    private float StakeShare(byte team)
    {
        int hold = 0, take = 0;
        for (int i = 0; i < _sites.Length; i++)
        {
            Stance stance = StanceOf(i, team);
            if (stance == Stance.Hold)
                hold++;
            else if (stance == Stance.Take)
                take++;
        }
        return hold == 0 ? 0f : (float)hold / (hold + take);
    }

    /// <summary>
    /// Moves an attacking side's seats to match its stake (see above): with
    /// nothing to lose its defenders become attackers, a patient style last;
    /// with something to lose again, attackers take the defender seats back
    /// up to the team's plan scaled by <see cref="StakeShare"/>, a patient style first. A side whose natural
    /// role is defence is left as it is.
    /// </summary>
    /// <returns>Whether any seat moved.</returns>
    private bool RebalanceStakes()
    {
        long moved = Stats.StakeRoleSwitches;
        foreach ((byte team, TeamPlan plan) in _teamPlans)
        {
            if (plan.MajorRole != Role.Attacker)
                continue;
            List<Agent> attackers = [], defenders = [];
            foreach (Agent a in _agents)
            {
                if (a.Team != team)
                    continue;
                if (a.Role == Role.Attacker)
                    attackers.Add(a);
                else if (a.Role == Role.Defender)
                    defenders.Add(a);
            }
            int playing = attackers.Count + defenders.Count;
            if (playing == 0)
                continue;
            int wantDefend = (int)MathF.Round(
                (playing - Math.Min(playing, Math.Max(playing / 2 + 1, (int)MathF.Round(playing * plan.Major)))) * StakeShare(team));
            if (defenders.Count > wantDefend)
            {
                // The eager styles leave the defence first, the patient ones last; by slot after that.
                defenders.Sort((x, y) => WantsDefendSeat(x).CompareTo(WantsDefendSeat(y)) is int c and not 0 ? c : x.Slot.CompareTo(y.Slot));
                for (int i = 0; i < defenders.Count - wantDefend; i++)
                    SwitchRole(defenders[i], Role.Attacker);
            }
            else if (defenders.Count < wantDefend)
            {
                attackers.Sort((x, y) => WantsDefendSeat(y).CompareTo(WantsDefendSeat(x)) is int c and not 0 ? c : x.Slot.CompareTo(y.Slot));
                for (int i = 0; i < wantDefend - defenders.Count && i < attackers.Count; i++)
                    SwitchRole(attackers[i], Role.Defender);
            }
        }
        return Stats.StakeRoleSwitches != moved;
    }

    /// <summary>The patient, watching styles that prefer the defender seat (as <see cref="BalanceRoles"/> reads them).</summary>
    private static bool WantsDefendSeat(Agent a) =>
        a.P.Cast == CastKind.Holder
        || a.P.Archetype is PlayArchetype.Camper or PlayArchetype.Gearhead or PlayArchetype.Medic;

    private void SwitchRole(Agent a, Role role)
    {
        Stats.Roles[(int)a.Role]--;
        a.Role = role;
        Stats.Roles[(int)a.Role]++;
        Stats.StakeRoleSwitches++;
        a.Site = -1;
        a.HasPost = false;
        a.BackHold = false;
        a.Interacting = false;
        // [guess] Taking in a HUD change and deciding, as SiteChanged's beat (keyed draw: no SimRng in a new path).
        a.SiteReviewAt = _now + HabitRange(a, 0.4f, 2.5f);
        a.NeedsDecision = true;
        RecordRole(a);
    }

    private bool _rolesBalanced;

    /// <summary>
    /// One-time, once every agent has a role (2026-11-18):
    /// swap roles within a team so the seats match the styles — a patient,
    /// watching style (overwatch, anchor, objective) that drew the attack
    /// seat trades with an eager style (slayer, wanderer) that drew the
    /// defend seat. Counts are untouched — a swap is a swap — but the seats
    /// had to be balanced after the fact: with seats filled in arrival order
    /// against the shortage math, exactly one seat is short at a time, so
    /// there is no choice to make at assignment and the attack seats simply
    /// fill with whoever comes next (measured: 77% of them the two patient
    /// styles, which then camp and cover instead of pushing a console).
    /// All-rounders are neutral and never traded.
    /// </summary>
    private void BalanceRoles()
    {
        _rolesBalanced = true;
        foreach (byte team in _agents.Select(x => x.Team).Distinct())
        {
            List<Agent> nonHunterSeekers = [], hunterObjectives = [];
            foreach (Agent a in _agents)
            {
                if (a.Team != team)
                    continue;
                bool hunter = a.P.Archetype is PlayArchetype.Duelist or PlayArchetype.Rusher or PlayArchetype.Flanker;
                if (a.Role == Role.Seeker && !hunter)
                    nonHunterSeekers.Add(a);
                else if (a.Role is (Role.Attacker or Role.Defender) && hunter)
                    hunterObjectives.Add(a);
            }
            for (int i = 0; i < nonHunterSeekers.Count && i < hunterObjectives.Count; i++)
            {
                Agent from = nonHunterSeekers[i], to = hunterObjectives[i];
                Role oldFrom = from.Role, oldTo = to.Role;
                (from.Role, to.Role) = (to.Role, from.Role);
                Stats.Roles[(int)oldFrom]--; Stats.Roles[(int)from.Role]++;
                Stats.Roles[(int)oldTo]--; Stats.Roles[(int)to.Role]++;
                foreach (Agent x in new[] { from, to })
                {
                    x.Site = -1;
                    x.SiteReviewAt = _now;
                    x.Interacting = false;
                    x.HasPost = false;
                    x.BackHold = false;
                    x.HasSteer = false;
                    x.NeedsDecision = true;
                    RecordRole(x);
                }
            }

            List<Agent> misplaced = [], wanted = [];
            foreach (Agent a in _agents)
            {
                if (a.Team != team || a.Role is not (Role.Attacker or Role.Defender))
                    continue;
                bool wantsDefend = a.P.Cast == CastKind.Holder
                    || a.P.Archetype is PlayArchetype.Camper or PlayArchetype.Gearhead or PlayArchetype.Medic;
                bool wantsAttack = a.P.Cast is CastKind.Rusher or CastKind.StatPadder
                    || a.P.Archetype is PlayArchetype.Rusher or PlayArchetype.Duelist or PlayArchetype.Flanker or PlayArchetype.Breacher or PlayArchetype.Menace;
                if (wantsDefend && a.Role == Role.Attacker)
                    misplaced.Add(a);
                else if (wantsAttack && a.Role == Role.Defender)
                    wanted.Add(a);
            }
            for (int i = 0; i < misplaced.Count && i < wanted.Count; i++)
            {
                Agent from = misplaced[i], to = wanted[i];
                Role oldFrom = from.Role, oldTo = to.Role;
                (from.Role, to.Role) = (to.Role, from.Role);
                Stats.Roles[(int)oldFrom]--; Stats.Roles[(int)from.Role]++;
                Stats.Roles[(int)oldTo]--; Stats.Roles[(int)to.Role]++;
                foreach (Agent x in new[] { from, to })
                {
                    x.Site = -1;
                    x.SiteReviewAt = _now;
                    x.Interacting = false;
                    x.HasPost = false;
                    x.BackHold = false;
                    x.HasSteer = false;
                    x.NeedsDecision = true;
                    RecordRole(x);
                }
            }
        }
    }

    private Stance StanceOf(int site, byte team)
    {
        ref Site s = ref _sites[site];
        if (s.Locked)
            return Stance.Done;
        bool settled = s.Progress >= Settled;
        if (s.Owner == team || (s.Owner != NoTeam && !_hostile[team * 256 + s.Owner]))
            return !settled ? Stance.Guard : Threatened(site, team) ? Stance.Hold
                : NearlyOpening(site) ? Stance.Hold : Stance.Calm;
        Stance stance = !settled && s.Owner != NoTeam ? Stance.Stop : Workable(site, team) ? Stance.Take : Stance.Locked;
        if (stance != Stance.Locked && _refused.TryGetValue(team * _sites.Length + site, out double until) && _now < until)
            return Stance.Locked;
        return stance;
    }

    private bool Workable(int site, int team)
    {
        if (team == _sites[site].FirstOwner)
            return true; // its first owners take it back whatever the chain says
        foreach (int r in _sites[site].Requires)
        {
            if (_sites[r].Owner != team || _sites[r].Progress < Settled)
                return false;
        }
        return true;
    }

    private bool Threatened(int site, byte team)
    {
        foreach (byte other in _teamIds)
        {
            if (other != team && _hostile[team * 256 + other] && Workable(site, other))
                return true;
        }
        return false;
    }

    /// <summary>
    /// a design rule (2026-11-19): a chain end whose requirements have not
    /// fallen is nobody's business (see RoleWeight's T12 note) — with one
    /// exception. When the LAST of its requirements is almost captured — the
    /// other side already holds the claim and it is most of the way to
    /// settling — the team holding the chain end may start defending it
    /// early, the way real defenders rotate a couple of players back as the
    /// last uplink's hack runs. A requirement still in the holder's hands, or
    /// a claim only just started, does not open the door; both requirements
    /// fallen never reaches here (that is Threatened's Hold). [guess at the
    /// threshold: the last 40% of a claim.]
    /// </summary>
    private const float PreemptProgress = 0.6f;

    private bool NearlyOpening(int site)
    {
        if (_sites[site].Requires.Length == 0)
            return false;
        foreach (int r in _sites[site].Requires)
        {
            ref Site req = ref _sites[r];
            if (req.Owner == _sites[site].Owner || req.Progress < PreemptProgress)
                return false;
        }
        return true;
    }

    /// <summary>
    /// a design rule (2026-11-22): once a chain end's requirements have
    /// all locked, everyone plays it. In Sabotage: after A and B lock, every
    /// player of both sides, seekers included, plays C, and nobody plays A
    /// or B; before the lock nobody plays C, but for the pre-empt above (a
    /// couple of defenders falling back as the last uplink's claim runs
    /// down), kept on purpose as thinking ahead.
    /// </summary>
    private bool EndInPlay(out int end)
    {
        for (end = 0; end < _sites.Length; end++)
        {
            int[] req = _sites[end].Requires;
            if (req.Length == 0 || _sites[end].Locked)
                continue;
            bool all = true;
            foreach (int r in req)
                all &= _sites[r].Locked;
            if (all)
                return true;
        }
        end = -1;
        return false;
    }

    /// <summary>Once a chain end's requirements have locked, the seekers on
    /// every side join the objective play for good: the chain end's owner
    /// defends it, everyone else attacks it (locks never undo in a match).</summary>
    private void CallEveryoneToTheEnd()
    {
        if (!EndInPlay(out int end))
            return;
        int owner = _sites[end].Owner;
        foreach (Agent a in _agents)
        {
            if (a.Role != Role.Seeker)
                continue;
            Stats.Roles[(int)a.Role]--;
            a.Role = a.Team == owner ? Role.Defender : Role.Attacker;
            Stats.Roles[(int)a.Role]++;
            a.Site = -1;
            a.HasPost = false;
            a.BackHold = false;
            a.SiteReviewAt = _now + a.SimRng.Range(0.4f, 2.5f); // as SiteChanged's HUD beat
            a.NeedsDecision = true;
            RecordRole(a);
        }
    }

    /// <summary>
    /// How much a role wants an objective in a stance; 0 for not its business.
    /// <para>T12 fix (2026-11-19, design rule): a Calm site — settled, this
    /// team's, and nobody able to work it — is nobody's business at all. The
    /// old 0.25 for a defender sent a few bots to wait at a chain end (C)
    /// before its requirements fell, which in Sabotage means standing at the
    /// data centre while the uplinks are still contested. Nobody waits there
    /// now, attacker or defender; the stance only ever arises for a chain
    /// end, so no other site loses a guard to this.</para>
    /// </summary>
    /// <summary>How much a defender wants back a chain end its side lost (2026-12-02) [guess].</summary>
    private const float RetakeEndWeight = 0.6f;

    private static float RoleWeight(Role role, Stance stance) => (role, stance) switch
    {
        (Role.Defender or Role.Attacker, Stance.Stop) => 3f,
        (Role.Defender or Role.Attacker, Stance.Guard) => 1.6f,
        (Role.Defender, Stance.Hold) => 1f,
        (Role.Attacker, Stance.Take) => 1f,
        _ => 0f,
    };

    /// <summary>The other role's business, for when there is none of its own: a defender retakes, an attacker keeps what it took.</summary>
    private static float FallbackWeight(Role role, Stance stance) => (role, stance) switch
    {
        (Role.Defender, Stance.Take) => 1f,
        (Role.Attacker, Stance.Hold) => 1f,
        _ => 0f,
    };

    /// <summary>
    /// Picks an objective for an agent. By need: its own kind of business
    /// (the other kind if there is none), the urgent first, spread so a team
    /// does not all go to one, nearer ones likelier, and the current one
    /// favoured. Nearest: the closest objective it has any business at.
    /// </summary>
    internal int ChooseSite(Agent a, Vector2 position, bool nearest, int avoid)
    {
        Vector3 feet = new(position, _entities[a.EntityIndex].Z);
        int n = _sites.Length;
        // Moving on from the only objective in its squad's area is not a reason to leave the area (World.Lanes.cs).
        if ((uint)avoid < (uint)n && LaneOf(a) is int lane and >= 0 && InLane(lane, _sites[avoid].Squads)
            && !Enumerable.Range(0, n).Any(i => i != avoid && _sites[i].Squads is not null && InLane(lane, _sites[i].Squads)))
            avoid = -1;
        Span<float> own = stackalloc float[n];
        Span<float> other = stackalloc float[n];
        bool anyOwn = false, anyOther = false;
        // Chain guard: a hold an attacker can still take
        // something through is worth guarding — otherwise the whole team
        // walks off the uplink it just armed and the other side undoes it
        // before the data-center claim can run (measured: A taken 5 times,
        // undone 4, C never open long enough to arm).
        Span<bool> chainNeeded = stackalloc bool[n];
        for (int i = 0; i < n; i++)
        {
            if (StanceOf(i, a.Team) != Stance.Take)
                continue;
            foreach (int r in _sites[i].Requires)
                chainNeeded[r] = true;
        }
        for (int i = 0; i < n; i++)
        {
            if (i == avoid || (i == a.NoRouteObjectiveSite && _now < a.NoRouteObjectiveUntil))
                continue;
            Stance stance = StanceOf(i, a.Team);
            // The end of a chain (what the others were taken for) counts double once it is in play.
            float chain = _sites[i].Requires.Length > 0 && stance is Stance.Take or Stance.Hold ? 2f : 1f;
            own[i] = RoleWeight(a.Role, stance) * chain;
            // 2026-12-02: a lost chain end is the defence's own business, not a last resort: a held station
            // bleeds the side that lost it (MAG's Domination), and its defenders go back for it [guess: 0.6].
            if (a.Role == Role.Defender && stance == Stance.Take && _sites[i].Requires.Length > 0 && _sites[i].FirstOwner == a.Team)
                own[i] = MathF.Max(own[i], RetakeEndWeight * chain);
            if (a.Role == Role.Attacker && stance == Stance.Hold && chainNeeded[i])
                own[i] = MathF.Max(own[i], 0.25f * chain);
            other[i] = FallbackWeight(a.Role, stance) * chain;
            anyOwn |= own[i] > 0;
            anyOther |= other[i] > 0;
        }
        // A heeded order (World.Leaders.cs) is where it goes, whatever its role:
        // whether to heed it was the follower's choice, made once per order.
        int ordered = OrderedSiteFor(a);
        if (ordered >= 0 && ordered != avoid)
            return ordered;
        if (!anyOwn && !anyOther)
            return -1;
        Vector2 buddyPos = default;
        float buddyPull = 0f;
        int buddySite = -1;
        bool hasBuddySite = !a.LoneWolf
            && StrongBuddyPos(a, position, out buddyPos, out buddyPull, out buddySite)
            && buddySite >= 0 && buddySite != avoid
            && Vector2.Distance(position, buddyPos) <= Scaled(60f);
        if (nearest)
        {
            int best = -1;
            float bestDistance = float.PositiveInfinity;
            for (int i = 0; i < n; i++)
            {
                if (own[i] <= 0 && other[i] <= 0)
                    continue;
                float d = SiteFlow(i, a.Team).DistanceFrom(feet);
                if (!float.IsFinite(d))
                    d = 10000 + Vector2.Distance(position, _sites[i].Stand);
                if (CarriedFor(i, a.Team, out Vector3 carried))
                    d = MathF.Min(d, 1.3f * Vector2.Distance(position, Flat(carried))); // it is played where the vehicle is
                d /= LaneWeight(a, _sites[i].Squads); // its own squad's area first (World.Lanes.cs)
                if (hasBuddySite && i == buddySite)
                    d /= 1f + 1.8f * buddyPull;
                if (d < bestDistance)
                {
                    bestDistance = d;
                    best = i;
                }
            }
            return best;
        }
        Span<float> weight = anyOwn ? own : other;
        // How many teammates already play each, and how many there would be if they were spread evenly.
        Span<int> playing = stackalloc int[n];
        int players = 0, candidates = 0;
        foreach (Agent o in _agents)
        {
            if (o == a || o.Team != a.Team || o.Role is not (Role.Defender or Role.Attacker))
                continue;
            players++;
            if ((uint)o.Site < (uint)n)
                playing[o.Site]++;
        }
        // Each objective's fair share of the team: in proportion to how much it matters. (A
        // quiet chain end before it opens carries no weight at all now — T12, 2026-11-19 —
        // so the share sentence only divides the sites in play.)
        float sum = 0;
        for (int i = 0; i < n; i++)
        {
            if (weight[i] > 0)
            {
                candidates++;
                sum += weight[i];
            }
        }
        float total = 0;
        for (int i = 0; i < n; i++)
        {
            if (weight[i] <= 0)
                continue;
            float share = MathF.Max(1f, players * weight[i] / sum);
            float d = SiteFlow(i, a.Team).DistanceFrom(feet);
            float far = float.IsFinite(d) ? d : 1000f;
            weight[i] *= 1f / (1f + playing[i] / share) / (1f + far / Scaled(150f));
            // Its own squad's area first (World.Lanes.cs).
            weight[i] *= LaneWeight(a, _sites[i].Squads);
            // The one this player likes to play, match after match (World.Feelings.cs).
            weight[i] *= Taste(a, "taste_site", FeelT.SiteTasteSpread, _sites[i].Id);
            if (hasBuddySite && i == buddySite)
                weight[i] *= 1f + 3.5f * buddyPull;
            // One the map cannot stand anyone at: fought round, never worked. Rather one that can be.
            if (!_sites[i].Reachable && StanceOf(i, a.Team) is Stance.Take or Stance.Stop)
                weight[i] *= 0.3f;
            // People stick with what they are doing unless there is a reason.
            // The follows↔sticks axis
            // leans that stick, and pulls the FRAGO crowd toward the team's
            // freshest contact: HeatAt is the same contact field roam uses.
            if (i == a.Site)
                weight[i] *= 4f - 2f * a.P.Follows; // the loyalist holds, the follower may move
            if (a.P.Follows > 0)
                weight[i] *= 1f + a.P.Follows * 3.0f * HeatAt(a.Team, _sites[i].Position, _sites[i].StandZ);
            total += weight[i];
        }
        float pick = a.SimRng.NextFloat() * total;
        int last = -1;
        for (int i = 0; i < n; i++)
        {
            if (weight[i] <= 0)
                continue;
            last = i;
            pick -= weight[i];
            if (pick <= 0)
                return i;
        }
        return last;
    }

    /// <summary>
    /// Thinks again about which objective to play: after a change in the
    /// match (noticed a moment later), and every half minute or so anyway.
    /// The one it plays no longer its business (lost, or won): by persona,
    /// to the team's other one of its kind, or to the nearest it has any
    /// business at (a defender's lost objective is usually that: it goes to
    /// retake it).
    /// </summary>
    /// <summary>[guess] The share of half-minute rechecks that move a bot still busy with its objective to another no more urgent one, and how much a follower adds.</summary>
    private const float SiteDriftShare = 0.25f, SiteDriftFollows = 0.3f;

    private void ReviewSite(Agent a, Vector2 position)
    {
        a.SiteReviewAt = double.MaxValue;
        bool periodic = _now >= a.SiteRecheckAt;
        if (periodic)
            a.SiteRecheckAt = _now + a.SimRng.Range(35f, 70f);
        int before = a.Site;
        if (CompanySite(a) is var with and >= 0)
            a.Site = with; // what its friend plays, it plays (World.Company.cs)
        else if ((uint)a.Site >= (uint)_sites.Length)
            a.Site = ChooseSite(a, position, nearest: false, avoid: -1);
        else if (!StillItsBusiness(a))
        {
            bool rotate = a.SimRng.NextFloat() < a.P.Rotate;
            // An attacker's objective stops being its business by being won: it moves on, not back.
            int next = ChooseSite(a, position, nearest: !rotate, avoid: rotate || a.Role == Role.Attacker ? a.Site : -1);
            a.Site = next >= 0 ? next : ChooseSite(a, position, nearest: true, avoid: -1);
            if (a.Site != before)
                Stats.SiteLosses++;
        }
        else
        {
            int pick = ChooseSite(a, position, nearest: false, avoid: -1);
            // News about another objective (2026-12-21): a player who is still busy with its own moves
            // for a more urgent one (a claim to stop, a claim of its own side to guard) or an order, not
            // for any change anywhere. Every objective event made every bot draw again, and on a
            // 24-objective Domination level 8,000-8,900 switches in 600 s came of it (one every 15-20 s
            // per bot). The half-minute recheck still draws freely [guess: the urgency bar].
            // The half-minute recheck moves it to one no more urgent only now and then (a quarter of the time, up
            // to over half for a follower) [guess]: a free draw among a Domination level's two dozen moved four in
            // five of them each time.
            if (pick >= 0 && pick != a.Site && pick != OrderedSiteFor(a)
                && RoleWeight(a.Role, StanceOf(pick, a.Team)) <= RoleWeight(a.Role, StanceOf(a.Site, a.Team))
                && (!periodic || HabitFloat(a) >= SiteDriftShare + SiteDriftFollows * MathF.Max(0f, a.P.Follows)))
            {
                pick = a.Site;
                Stats.SiteStays++;
            }
            a.Site = pick;
        }
        if (a.Site == before)
            return;
        if (before >= 0)
            Stats.SiteSwitches++; // a first pick (a new role, a fresh seat) is not a switch
        a.HasPost = false;
        a.BackHold = false;
        a.Interacting = false;
        a.HasSteer = false;
        a.NeedsDecision = true;
        // Sitting on a camp spot while the objective is being taken: up and go.
        if (a.CampSpot >= 0 && a.Site >= 0 && StanceOf(a.Site, a.Team) == Stance.Stop)
            EndCamp(a);
        RecordRole(a);
    }

    /// <summary>
    /// Whether the objective it plays is still its business: its role's, or,
    /// when the role has nothing anywhere (the attacking team's defenders
    /// before anything is taken), the other role's.
    /// </summary>
    private bool StillItsBusiness(Agent a)
    {
        if (a.Site >= 0 && a.Site == OrderedSiteFor(a))
            return true; // what it was ordered to (World.Leaders.cs)
        if (RoleWeight(a.Role, StanceOf(a.Site, a.Team)) > 0)
            return true;
        if (FallbackWeight(a.Role, StanceOf(a.Site, a.Team)) <= 0)
            return false;
        for (int i = 0; i < _sites.Length; i++)
        {
            if (RoleWeight(a.Role, StanceOf(i, a.Team)) > 0)
                return false; // its own kind of business has come up: go to that
        }
        return true;
    }

    /// <summary>How much an agent wants to play its objective, compared like the other goals in Decide.</summary>
    private float SitePull(Agent a)
    {
        float urgency = StanceOf(a.Site, a.Team) switch
        {
            Stance.Stop => 1.6f,
            Stance.Guard => 1.25f,
            Stance.Calm => 0.8f,
            _ => 1f,
        };
        // The kit leans it too: a marksman covers from outside, a breacher
        // and a supporter go to the work.
        float kit = a.Gear?.Kit.Objective ?? 1f;
        // A push that stalls is a push nobody feeds: attackers weight their
        // own taking a little higher (the B-claim audit, 2026-11-27 [guess]).
        float push = a.Role == Role.Attacker ? 1.25f : 1f;
        float lowSkill = StanceOf(a.Site, a.Team) is Stance.Take or Stance.Stop && a.P.Skill <= -0.5f
            ? 1f + CommitT.LowSkillSitePullBonus : 1f;
        float noRoute = a.Site == a.NoRouteObjectiveSite && _now < a.NoRouteObjectiveUntil ? 0.05f : 1f;
        // The vehicle they fought for is out: what the attack is about for as long as it is on its way (World.Routes.cs).
        float carried = CarriedFor(a.Site, a.Team, out _) ? RouteT.CarriedPull : 1f;
        return (0.5f + 0.3f * a.P.Obedience) * urgency * kit * push * lowSkill * noRoute * carried;
    }

    /// <summary>Whether an agent plays objectives in this match, and has one to play.</summary>
    private bool PlaysSite(Agent a) => _sites.Length > 0 && a.Role is Role.Defender or Role.Attacker && (uint)a.Site < (uint)_sites.Length;

    /// <summary>
    /// Whether the bot owes its assigned objective its feet right now (T12,
    /// 2026-11-19): its stance is live business — a claim to work (Take), an
    /// enemy claim to stop (Stop), a claim to guard (Guard), or a held site
    /// the other side can still contest (Hold) — so it does not peel off to
    /// avenge a death. A Calm site (nobody can contest it), a Done one, or a
    /// refused one release it to the hunt. The avenging gate in
    /// <see cref="CallTheParty"/> reads this.
    /// </summary>
    internal bool OwesItsSite(Agent a) =>
        PlaysSite(a) && StanceOf(a.Site, a.Team) is not (Stance.Calm or Stance.Done or Stance.Locked);

    /// <summary>
    /// The objective skill. Something to work and nobody at it: go there and
    /// hold interact until it changes (or the game plainly refuses). Someone
    /// already at it: stand guard close by. Nothing to work: defenders keep a
    /// post out from it, looking the way the enemy comes; guards stay closer.
    /// </summary>
    private int CountCoveringMates(Agent a, Vector2 sitePos, float radius)
    {
        int n = 0;
        float r2 = radius * radius;
        for (int i = 0; i < _agents.Count; i++)
        {
            Agent o = _agents[i];
            if (o == a || !o.Alive || o.EntityIndex < 0 || o.Team != a.Team)
                continue;
            if (Vector2.DistanceSquared(PositionOf(o.EntityIndex), sitePos) <= r2)
                n++;
        }
        return n;
    }

    /// <summary>
    /// While actively planting/defusing on a Take/Stop site, stick the work against
    /// distant/occluded/covered threats and only bail to fight when a close danger, fresh heavy hit,
    /// or exposed StatProtector demands it.
    /// </summary>
    private bool StickInteract(Agent a, Vector2 position, ref Track nearestEnemy)
    {
        if (!a.Interacting || a.Goal != Goal.Objective || !PlaysSite(a))
            return false;
        Stance stance = StanceOf(a.Site, a.Team);
        if (stance is not (Stance.Take or Stance.Stop))
            return false;
        ref Site s = ref _sites[a.Site];
        float workReach = s.Radius + 0.5f;
        if (Vector2.DistanceSquared(position, s.Position) > workReach * workReach)
            return false;

        CommitTuning ct = CommitT;
        byte hp = _entities[a.EntityIndex].Health;
        float health = hp == 255 ? 1f : hp / 254f;
        int coveringMates = CountCoveringMates(a, s.Position, ct.StickCoverRadiusM);
        float enemyDist = nearestEnemy.Distance;

        Vector3 myEye = new(position, _entities[a.EntityIndex].Z + EyeHeight);
        Vector3 myChest = new(position, _entities[a.EntityIndex].Z + ChestHeight);
        Vector3 enemyEye = new(nearestEnemy.Position, nearestEnemy.Height + EyeHeight);
        Vector3 enemyChest = new(nearestEnemy.Position, nearestEnemy.Height + ChestHeight);
        bool clearLof = MapLineOfSight(enemyEye, myChest) && GearSight(a, myEye, enemyChest) >= 0.5f;
        bool recentHit = _now - a.LastAttackedAt <= ct.StickRecentHitWindowS;
        bool enemyFiring = _entityIndex.TryGetValue(nearestEnemy.Entity, out int ei)
            && ((_entities[ei].Flags & EntityFlags.Firing) != 0 || _now - _shotAt[ei] < 0.8);

        if ((a.P.Cast == CastKind.StatPadder || (IndividualityOn && a.Agenda == MatchAgenda.StatProtector)) && coveringMates == 0)
            return false;

        bool boldRole = a.P.Cast == CastKind.Rusher
            || a.P.Archetype is PlayArchetype.Rusher or PlayArchetype.Breacher
            || (IndividualityOn && a.Agenda == MatchAgenda.PlayToWin);
        float bailRange = Math.Clamp(
            ct.StickBailRangeM
            - ct.StickBailRangeBoldDeltaM * Math.Clamp(a.P.Boldness, -1.5f, 1.5f)
            - (boldRole ? 1f : 0f)
            - (coveringMates > 0 ? 1f : 0f),
            ct.StickBailRangeMinM, ct.StickBailRangeMaxM);

        if (enemyDist < ct.StickBailRangeMinM || (clearLof && enemyDist < bailRange))
            return false;
        if (recentHit && health < ct.StickBailHealth)
            return false;
        if (recentHit && enemyFiring && clearLof && coveringMates == 0 && enemyDist < bailRange * 1.8f)
            return false;

        AddContact(a.Team, nearestEnemy.Position, seen: true, z: nearestEnemy.Height);
        a.StickThreatPoint = enemyChest;
        a.StickThreatUntil = _now + 1.5;
        Stats.InteractStuck++;
        a.Why = "sticking objective under distant fire";
        return true;
    }

    /// <summary>
    /// A pushing Rusher/Breacher right outside an unworked Take console bypasses distant
    /// side skirmishes to step onto the console while laying suppressing hip-fire.
    /// </summary>
    private bool ShouldBypassSideSkirmish(Agent a, Vector2 position, ref Track nearestEnemy)
    {
        if (!Pushing(a) || !PlaysSite(a) || a.Role != Role.Attacker || IsOverwatchOnly(a))
            return false;
        if (MannerNow(a) != AttackManner.Rush && a.P.Archetype is not (PlayArchetype.Rusher or PlayArchetype.Breacher))
            return false;
        if (StanceOf(a.Site, a.Team) != Stance.Take)
            return false;
        ref Site s = ref _sites[a.Site];
        if (!s.Reachable || s.Carry != 0)
            return false;
        if (s.Worker >= 0 && s.WorkerTeam == a.Team && _now - s.WorkerAt < 0.6)
            return false;
        CommitTuning ct = CommitT;
        float distToStand = Vector2.Distance(position, s.Stand);
        if (distToStand >= ct.AssaultBypassSiteDistM || Vector2.DistanceSquared(position, s.Position) <= s.Radius * s.Radius)
            return false;
        if (nearestEnemy.Distance <= ct.StickBailRangeM)
            return false;

        Vector2 seg = s.Stand - position;
        float segLen2 = seg.LengthSquared();
        if (segLen2 < 1e-4f)
            return false;
        float t = Math.Clamp(Vector2.Dot(nearestEnemy.Position - position, seg) / segLen2, 0f, 1f);
        Vector2 proj = position + seg * t;
        float sideDist = Vector2.Distance(nearestEnemy.Position, proj);
        if (sideDist <= ct.AssaultBypassSideDistM)
            return false;

        a.BypassFireEntity = nearestEnemy.Entity;
        a.BypassFirePoint = new Vector3(nearestEnemy.Position, nearestEnemy.Height
            + (_entityIndex.TryGetValue(nearestEnemy.Entity, out int low) ? _body.AimOf(_entities[low].Flags) : ChestHeight));
        a.BypassFireUntil = _now + 0.5;
        SetGoal(a, Goal.Objective);
        a.Flow = SiteFlow(a.Site, a.Team);
        a.Why = "bypassing side skirmish onto console";
        return true;
    }

    internal void PlaySite(Agent a, ref EntityRecord me, Vector2 position)
    {
        if (!PlaysSite(a))
        {
            SetGoal(a, Goal.None);
            a.NeedsDecision = true;
            LookAround(a, ref me, position);
            return;
        }
        ref Site s = ref _sites[a.Site];
        a.Flow = SiteFlow(a.Site, a.Team);
        Stance stance = StanceOf(a.Site, a.Team);
        float straight = Vector2.Distance(position, s.Stand);
        // First things first: the line they hold in front of it (World.Routes.cs).
        if (HoldsBorder(a, ref me, position) || (s.Carry != 0 ? GoesWithCarried(a, ref me, position) : AtFirstLine(a, ref me, position)))
            return;
        bool work = s.Carry == 0 && stance is Stance.Take or Stance.Stop && s.Reachable && _now >= a.InteractCooldownUntil;
        // A teammate already working stands this bot down (the body takes one
        // worker); an enemy at it is a reason to work, not to wait — stopping
        // the other side's claim is this bot's job (with
        // the old check, the whole opposing side stood and watched a claim
        // run, and nothing was ever undone).
        bool someoneElse = s.Worker >= 0 && s.Worker != a.Slot && _now - s.WorkerAt < 0.6
            && s.WorkerTeam == a.Team;
        // 2026-11-24: TRIED AND REVERTED — a console crowd of
        // up to ConsoleWorkers holding the undo left the ways in empty and
        // both test matches lost A and B by 130–170 s with the claims never
        // undone. The console bucket comes from WATCHING the console (below),
        // not from working it six at a time; the body takes one worker.

        if (work && !someoneElse)
        {
            a.CoveringPlanter = false;
            // 2026-11-24: a switched way that got its bot in alive is
            // kept by it (the per-agent route memory) and, from now on,
            // weighed higher for its squadmates (the win the pick reads).
            if (a.WaySwitched && a.KnownWaySite != a.Site
                && Vector2.DistanceSquared(position, s.Stand) < WayKeepDistance * WayKeepDistance)
            {
                a.KnownWaySite = a.Site;
                a.KnownWayIndex = Math.Max(0, a.WayInIndex);
                int key = a.Squad * 4096 + a.Site * 32 + Math.Max(0, a.WayInIndex);
                _wayInWins[key] = Math.Min(_wayInWins.GetValueOrDefault(key) + 1, WayWinCap + 2);
                Stats.WayInKeeps++;
            }
            // 2026-11-24: the hang-back (overwatch, the timid slayers)
            // stops pushing once in range and holds 45–85 m out on its own
            // way in, at a spot with a sight line to the objective when the
            // ground offers one, picking at defenders with the engage it
            // already has. Everything else pushes as before.
            if (stance == Stance.Take && (CompanyAtSite(a) is { } friend ? friend.BackHold : MannerNow(a) == AttackManner.HangBack || a.Mood == Mood.Sulky) && !Pushing(a)
                && HoldBack(a, ref me, ref s, position, me.Z))
            {
                a.Interacting = false;
                return;
            }
            // The body's own reach, not the stand cell:
            // the stand point often lies at the thing itself (a console), and
            // the body cannot stand inside its collider, so bots hovered just
            // outside the old 1.5 m gate — within reach, on the Objective
            // goal, and never asking to work (diagnosis: 600 s syr sim, C
            // reachable, bots within 1.6 m of the stand for up to 10 s each,
            // zero interact held, nothing armed in 500 s). Work from
            // anywhere the body says counts.
            if (Vector2.DistanceSquared(position, s.Position) > s.Radius * s.Radius)
            {
                a.Interacting = false;
                Travel(a, ref me, position);
                float sprintStop = Pushing(a) || InSmokeSurge(a, position) ? CommitT.PushSprintStopM : 12f;
                if (straight < sprintStop)
                    a.Intent.Sprint = false;
                if (_now < a.BypassFireUntil && a.Ammo > 0)
                {
                    a.Intent.HasLook = true;
                    a.Intent.LookPoint = a.BypassFirePoint;
                    Vector2 toThreat = Flat(a.BypassFirePoint) - position;
                    float distThreat = toThreat.Length();
                    float yawErr = MathF.Abs(WrapAngle(MathF.Atan2(toThreat.Y, toThreat.X) - me.Yaw));
                    if (yawErr < 0.35f && !HoldForMate(a, me.Z + EyeHeight, position, Flat(a.BypassFirePoint), a.BypassFirePoint.Z, distThreat))
                        a.Intent.Fire = true;
                }
                return;
            }
            s.Worker = a.Slot;
            s.WorkerTeam = a.Team;
            s.WorkerAt = _now;
            if (!a.Interacting)
            {
                a.Interacting = true;
                a.InteractSince = _now;
                a.Hunt = HuntReason.None;
                Stats.Interacts++;
            }
            else if (_now - a.InteractSince > GiveUpWorkSeconds)
            {
                // Single-bot refusal sets only a personal cooldown; require RefuseDistinctWorkers
                // distinct bots within RefuseWindowS before locking out the entire team.
                a.Interacting = false;
                a.InteractCooldownUntil = _now + a.SimRng.Range(4f, 8f);
                s.Worker = -1;
                int key = a.Team * _sites.Length + a.Site;
                CommitTuning ct = CommitT;
                if (ct.RefuseDistinctWorkers <= 1
                    || (_refusePending.TryGetValue(key, out (int FirstSlot, double FirstAt) prev)
                        && prev.FirstSlot != a.Slot && _now - prev.FirstAt <= ct.RefuseWindowS))
                {
                    _refused[key] = _now + RefusedSeconds;
                    _refusePending.Remove(key);
                    Stats.Refusals++;
                    a.SiteReviewAt = _now;
                }
                else
                    _refusePending[key] = (a.Slot, _now);
                return;
            }
            a.Intent.Interact = true;
            if (_now < a.StickThreatUntil && _bitProne != 0 && Vector2.Distance(position, s.Position) <= s.Radius * 0.85f)
                a.Intent.Prone = true;
            else if (_bitCrouch != 0)
                a.Intent.Crouch = true;
            // Creep up on the thing itself, stopping near it — never at the
            // unreachable stand cell.
            if (Vector2.Distance(position, s.Position) > s.Radius * 0.5f)
            {
                a.Intent.Move = Vector2.Normalize(s.Position - position);
                a.Intent.Speed = 0.3f;
            }
            if (_now < a.StickThreatUntil)
            {
                a.Intent.HasLook = true;
                a.Intent.LookPoint = a.StickThreatPoint;
                return;
            }
            // Eyes on the work, now and then a glance up and round.
            if (_now >= a.ScanUntil)
            {
                bool glance = a.SimRng.NextFloat() < 0.3f * a.P.ScanHabit;
                Vector2 toWork = s.Position - position;
                float yaw = toWork.LengthSquared() > 0.01f ? MathF.Atan2(toWork.Y, toWork.X) : me.Yaw;
                a.ScanYaw = glance ? yaw + a.SimRng.Range(-2f, 2f) : yaw + a.SimRng.Gaussian() * 0.15f;
                a.ScanUntil = _now + (glance ? a.SimRng.Range(0.4f, 0.9f) : a.SimRng.Range(1f, 2.5f));
            }
            a.Intent.HasLook = true;
            a.Intent.LookPoint = new Vector3(position + new Vector2(MathF.Cos(a.ScanYaw), MathF.Sin(a.ScanYaw)) * 3f, me.Z + 0.9f);
            return;
        }
        a.Interacting = false;
        if (work && someoneElse && straight <= CommitT.CoverPlanterRangeM && !IsOverwatchOnly(a))
        {
            int coverCount = 0;
            foreach (Agent o in _agents)
            {
                if (o != a && o.Alive && o.Team == a.Team && o.Site == a.Site && o.Slot != s.Worker && o.CoveringPlanter)
                    coverCount++;
            }
            if (a.CoveringPlanter || coverCount < CommitT.CoverPlanterMax)
            {
                a.CoveringPlanter = true;
                float cInner = CommitT.CoverPlanterInnerM, cOuter = CommitT.CoverPlanterOuterM;
                if (!a.HasPost || Vector2.Distance(a.PostPoint, s.Stand) > cOuter + 1f || _now >= a.PostUntil)
                {
                    float threat = FlowBearing(a.Team, new Vector3(s.Stand, s.StandZ + EyeHeight), 0f, AgentFlowReach(a), out float fy, out float fs) && fs > 0.05f
                        ? fy : ThreatYaw(a.Team, a.Site, s.Stand);
                    for (int attempt = 0; attempt < 12; attempt++)
                    {
                        float yaw = threat + (HabitFloat(a) - 0.5f) * 1.6f;
                        float r = HabitRange(a, cInner, cOuter);
                        Vector2 candidate = s.Stand + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * r;
                        if (!MapStandable(new Vector3(candidate, s.StandZ), team: a.Team) || PostTaken(a, candidate))
                            continue;
                        if (!MapClearPath(new Vector3(s.Stand, s.StandZ), new Vector3(candidate, s.StandZ), team: a.Team))
                            continue;
                        a.PostPoint = candidate;
                        a.PostLook = ThreatYaw(a.Team, a.Site, candidate);
                        a.PostZ = s.StandZ;
                        a.HasPost = true;
                        a.PostDeep = false;
                        a.PeekUntil = 0;
                        a.PostUntil = _now + HabitRange(a, 4f, 8f);
                        break;
                    }
                }
                Post(a, ref me, position, ref s, cInner, cOuter, defending: false);
                return;
            }
        }
        a.CoveringPlanter = false;
        bool defending = stance is Stance.Hold or Stance.Calm;
        bool guarding = stance == Stance.Guard; // a teammate's claim runs: guard posts stay 3–10 m, whatever the bands say
        // [guess] Defenders hang 6 to 22 m out, the bolder further; MAG's developers
        // warned of fights 100 m out, so nobody plays it from that far.
        float inner = defending ? 6f : GuardInner;
        float outer = defending ? 10f + 12f * a.P.Aggression : GuardOuter;
        // 2026-11-24: a drifted post snaps back the moment the quiet
        // ends — contact or heard fire near the objective touches the site's
        // attack clock (NoteSiteAttack).
        if (defending && a.PostDrift && !SiteQuiet(a.Site))
        {
            a.PostDrift = false;
            a.HasPost = false;
            a.PostUntil = 0;
        }
        // 2026-11-24: an overrun post gives ground, it does not keep
        // looking — a defender's or a guard's alike. A believed attacker this
        // near the post (own belief or the team's contacts — the contact
        // callout is that belief, already shared by whoever saw or heard
        // them) retires the post and draws the next one a band toward the
        // objective (a guard re-draws its close ring, nearer what it
        // guards). Being shot at is cover work (World.Suppression.cs), not
        // this — but suppression that will not drain (≥ BackOffSuppression
        // while standing at the post) gives ground too: backing off is a
        // response, standing rattled in one spot is not. Judged only at a post already reached, and at most once in a
        // few seconds: a crush of contacts near the console (Sabotage's C
        // after the lock) otherwise redrew every post every tick — 1,257
        // Objective stuck recoveries and doubled brain time in the first
        // 2026-11-24.
        // A Holder gives ground earlier: its life is the post, and an
        // overrun at the ordinary bar is later than it will wait [guess].
        float backOffAt = a.P.Cast == CastKind.Holder ? BackOffSuppression * 0.6f : BackOffSuppression;
        if ((defending || guarding) && a.HasPost && _now >= a.OverrunNextAt
            && Vector2.DistanceSquared(position, a.PostPoint) < 1f
            && (PostOverrun(a) || a.Suppression >= backOffAt))
        {
            if (defending)
                a.PostFallBack = Math.Min((byte)2, (byte)(a.PostFallBack + 1));
            a.HasPost = false;
            a.OverrunNextAt = _now + a.SimRng.Range(4f, 8f); // [guess]
            a.PostUntil = 0;
        }
        // 2026-11-24: the next post is drawn in the player's band
        // once the bot is within DeepChooseWalk of the objective (as
        // chose deep posts), so a forward defender heads straight out to it;
        // from further off (a fresh spawn) it comes in on the objective's own
        // field, as before. Post() draws the band's post on its due date.
        float walk = SiteFlow(a.Site, a.Team).DistanceFrom(new Vector3(position, me.Z));
        // 2026-11-24: the site under believed attack is not a
        // place to stand still — the repositioning is the sidesteps and the
        // peeks (Post), not re-draws; the keep chance no longer halves under
        // attack (see the peek, below). The alert state itself is read where
        // it is used: Post's underAttack and DrawDefencePost's hop.
        // Out on a walk round it when somebody comes: back to a proper post (World.Plans.cs).
        if (defending && a.Patrolling && (BelievedEnemyNear(a, s.Position, AttackReach, 4f) || ContactNear(a.Team, s.Position, AttackReach, s.StandZ)))
        {
            a.Patrolling = false;
            a.HasPost = false;
            a.PostDeep = false;
            a.Path.Clear();
        }
        if (defending && (!a.HasPost || _now >= a.PostUntil) && _now >= a.PostNextDrawAt && walk <= DeepChooseWalk)
        {
            // 2026-11-24: a post the bot stands on (or is a step or two
            // from) and that is still valid in its band is mostly kept, quiet
            // or attacked alike (the shift habit is the sidesteps; re-posting
            // everyone every 6–18 s made the crowd walk between posts
            // instead of holding them, and re-routing mid-walk jammed the
            // rooms). (2026-11-24): the attacked half-keep is gone —
            // halving it made the under-attack crowd redraw every few
            // seconds into the crush (Objective stucks 158 → 572–706, the
            // second bench); under attack the movement is the sidesteps and
            // the peeks below, and a redraw keeps the keep chance. The
            // retired attacked dwell's constants (AttackedDwell) stay
            // retired.
            a.Patrolling = false;
            if (TryPatrol(a, ref s, position, me.Z))
            {
                Post(a, ref me, position, ref s, inner, outer, defending: true);
                return;
            }
            float keepChance = a.P.Cast == CastKind.Holder ? 0.92f : PostKeepChance;
            if (a.HasPost && Vector2.DistanceSquared(position, a.PostPoint) < 2.5f * 2.5f && !a.PostDrift
                && a.SimRng.NextFloat() < keepChance
                && BandForPost(a, a.PostDeep, Vector2.Distance(a.PostPoint, s.Stand)) == a.Band)
            {
                a.PostUntil = _now + a.SimRng.Range(6f, 18f) * DwellMult(a)
                    + (a.P.Cast == CastKind.Holder ? a.SimRng.Range(6f, 12f) : 0f);
            }
            else if (DrawDefencePost(a, ref s, position, me.Z))
                // A crowded site that pushed this player out a band holds the
                // new post a while before trying its own band again (
                // 2026-11-24): a re-draw every few seconds turned the
                // fallback into cross-traffic. The repositioning under attack
                // is the sidesteps (below), not re-draws: 2026-11-24's second
                // bench tried a 3–9 s attacked dwell and the Objective-goal
                // stucks went 158 → 572–706 — the crowd walked through itself.
                a.PostUntil = _now + (a.PostDeep || a.Band != BandNow(a)
                    ? a.SimRng.Range(15f, 40f) : a.SimRng.Range(6f, 18f)) * DwellMult(a); // [guess] a deep post is held longer than a close one
        }
        if (defending && a.HasPost && a.PostDeep)
        {
            Post(a, ref me, position, ref s, inner, outer, defending: true);
            return;
        }
        if (!float.IsFinite(walk) || walk > outer + 10f)
        {
            Travel(a, ref me, position);
            if (straight < 15f)
                a.Intent.Sprint = false;
            return;
        }
        Post(a, ref me, position, ref s, inner, outer, defending);
    }

    /// <summary>The way out to a deep post: a route searched once from where
    /// the bot sets off (the path budget allowing; it stands a tick if not)
    /// and followed as hunts follow theirs. A post no route reaches is given
    /// up, and the next pick is made at once.</summary>
    private bool DeepWay(Agent a, Vector3 feet, Vector2 position, out Vector2 toward)
    {
        toward = default;
        if (a.Path.Count == 0 || a.PathGoal != a.PostPoint)
        {
            if (_pathBudget <= 0 || _now < a.PostPathAt)
                return false;
            a.PostPathAt = _now + 2; // [guess] at most one search every 2 s per bot
            _pathBudget--;
            Stats.PathRequests++;
            if (!MapFindPath(feet, new Vector3(a.PostPoint, a.PostZ), a.Path, _options.MaxPathNodes, team: a.Team) || a.Path.Count == 0)
            {
                Stats.PathFailures++;
                a.Path.Clear();
                a.HasPost = false;
                a.PostDeep = false;
                return false;
            }
            a.PathIndex = 0;
            a.PathGoal = a.PostPoint;
        }
        // Out of sight of the next waypoint (a corner cut wide): keep on at
        // it, and search again from here only once the last search is 2 s
        // old (searching on every lost sight cost 15–20 thousand searches a
        // match); the stuck check sidesteps it meanwhile.
        if (!FollowPath(a, position) && (_now >= a.PostPathAt || a.StuckRun > 0))
        {
            a.Path.Clear();
            a.PostPathAt = Math.Min(a.PostPathAt, _now + 0.3);
        }
        toward = a.Steer - position;
        return toward.LengthSquared() > 1e-4f;
    }

    /// <summary>A spot near an objective to hold for a while, facing out the way the enemy comes; moved every few seconds, as people shift. For a defender the spot comes from the band draw; a guard keeps its close ring.</summary>
    private void Post(Agent a, ref EntityRecord me, Vector2 position, ref Site s, float inner, float outer, bool defending)
    {
        // 2026-11-24: a defender's postless draw waits out the beat
        // the wedged walk set (PostNextDrawAt); a held post renews on its own
        // dwell as before. A guard draws whenever.
        if ((!a.HasPost || _now >= a.PostUntil) && (a.HasPost || !defending || _now >= a.PostNextDrawAt))
        {
            if (defending && !DrawDefencePost(a, ref s, position, me.Z))
            {
                // No band post fitted (and none fell back out): the old close
                // post, so a defender never stands with nothing.
                Post(a, ref me, position, ref s, inner, outer, defending: false);
                return;
            }
            // Mostly on the side the enemy comes from, between them and the
            // objective, and never on a post a teammate holds (
            // defenders were a ball round C). Slices of the threat side per
            // defender were tried and dropped: no spacing gained, twice the
            // stuck recoveries walking to flank and back posts.
            float toward = ThreatYaw(a.Team, a.Site, s.Stand);
            for (int attempt = 0; attempt < 16; attempt++)
            {
                float yaw = toward + a.SimRng.Gaussian() * 0.8f;
                float r = a.SimRng.Range(inner, outer);
                Vector2 candidate = s.Stand + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * r;
                if (!MapStandable(new Vector3(candidate, s.StandZ), team: a.Team) || PostTaken(a, candidate))
                    continue;
                // In plain sight of it and a straight walk out from it, so the way there is: to it, then out.
                if (!MapClearPath(new Vector3(s.Stand, s.StandZ), new Vector3(candidate, s.StandZ), team: a.Team))
                    continue;
                a.PostPoint = candidate;
                // Facing the way the enemy comes, from where it stands (not merely away from the objective).
                a.PostLook = ThreatYaw(a.Team, a.Site, candidate);
                a.PostZ = s.StandZ;
                a.HasPost = true;
                a.PostDeep = false;
                a.PeekUntil = 0; // a fresh spot ends a peek that was still stepping out
                break;
            }
            // 2026-11-24: the close post is a route's spot too —
            // the same draw-time rejection the band draws got. Guards and
            // the fallback draw had only the straight line from the stand.
            if (a.HasPost && !PostRoute(a, new Vector3(position, me.Z), a.PostPoint, s.StandZ))
                a.HasPost = false;
            a.PostUntil = _now + a.SimRng.Range(6f, 18f) * DwellMult(a);
        }
        // 2026-11-24: a believed attacker within AttackReach of the
        // objective puts the post on alert. Nothing here fires; it is what
        // turns the standing post into the Engage the moment the attacker
        // shows: eyes on the way that attacker comes (the freshest belief or
        // team contact, not a soft average), pre-aimed, and a sidestep now
        // and then. Decided above everything (World.Decision.cs), a visible
        // enemy is Engaged whatever the site pull says — measured 2026-11-24:
        // the 72% idle under attack was this alert state missing, not the
        // engagement (the recording's own belief tracks: under attack the
        // bots held the post 67% of the time and only 7.6% of their idle time
        // had the attacker in view; the rest was standing at a post that did
        // not work the way in).
        bool underAttack = BelievedEnemyNear(a, s.Position, AttackReach, 4f) || ContactNear(a.Team, s.Position, AttackReach, s.StandZ);
        // high_ground: a bot with the quirk that did not draw a
        // high post tries a few more spots on ground at least 3 m over the
        // objective's floor (per-life draws from LifeRng: the main stream's
        // draw count is untouched). A post in the on band (the console
        // crowd) is not re-drawn out from under the crowd for it.
        if (a.P.Has("high_ground") && a.HasPost && !a.PostDeep && a.Band != PostBand.On)
        {
            float toward = ThreatYaw(a.Team, a.Site, s.Stand);
            for (int attempt = 0; attempt < 6; attempt++)
            {
                float yaw = toward + a.SimRng.Gaussian() * 0.8f;
                float r = a.SimRng.Range(inner, outer);
                Vector2 candidate = s.Stand + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * r;
                if (!MapStandable(new Vector3(candidate, s.StandZ), team: a.Team) || PostTaken(a, candidate)
                    || !MapClearPath(new Vector3(s.Stand, s.StandZ), new Vector3(candidate, s.StandZ), team: a.Team))
                    continue;
                if (!FloorAbout(candidate, s.StandZ, out float floor) || floor < s.StandZ + HighGroundAbove)
                    continue;
                a.PostPoint = candidate;
                a.PostLook = ThreatYaw(a.Team, a.Site, candidate);
                break;
            }
        }
        if (a.HasPost)
        {
            Vector2 to = a.PostPoint - position;
            float length = to.Length();
            // 2026-11-24: at the post under believed attack, a
            // sidestep — a metre or two off it, either side of the way the
            // attacker comes, eyes staying out. [guess at the span and beat]
            // 2026-11-24: and a peek — a step toward the
            // believed attacker to gain the sight line to it, on its own
            // cadence, before a shift is drawn. The idle band was staring at
            // a way in the attacker is behind: the bots already know where
            // the threat lies; the peek is how they go and look.
            // A step aside takes it further than a metre off its post: it is not walked back before the step is over, or it
            // went to and fro between the two.
            bool aside = underAttack && _now < a.PostShiftUntil && length <= 3f;
            if (aside || underAttack && length <= 1f)
            {
                if (TryPeek(a, ref s, position, me.Z))
                {
                    // The hold below walks the step out (a.PeekUntil). The
                    // post is kept; nothing here re-draws.
                }
                else if (_now < a.PeekUntil)
                {
                    Vector2 toPeek = a.PeekAt - position;
                    if (toPeek.LengthSquared() > 0.04f)
                    {
                        // No stuck check, as for a sidestep: a step a
                        // teammate's body blocks is dropped, not recovered.
                        a.Intent.Move = Vector2.Normalize(toPeek);
                        a.Intent.Speed = 0.6f;
                    }
                }
                else if (_now < a.PostShiftUntil)
                {
                    Vector2 shift = a.PostShiftAt - position;
                    if (shift.LengthSquared() > 0.04f)
                    {
                        // No stuck check here: a sidestep a teammate's body
                        // blocks is dropped, not recovered (2026-11-24 —
                        // in the C crush it counted thousands of stucks).
                        a.Intent.Move = Vector2.Normalize(shift);
                        a.Intent.Speed = 0.5f;
                    }
                }
                else if (_now >= a.NextPostShiftAt
                    && ThreatBearing(a, position, s.Position, AttackReach, out float threatYaw))
                {
                    Vector2 side = new(-MathF.Sin(threatYaw), MathF.Cos(threatYaw));
                    // Under attack the shift is a real repositioning step, not
                    // a shuffle (the attacked re-draw dwell
                    // re-jammed the ring, so the movement moved here).
                    float span = a.SimRng.Range(1f, 2f);
                    Vector2 at = position + side * (a.SimRng.NextFloat() < 0.5f ? 1f : -1f) * span;
                    if (MapStandable(new Vector3(at, me.Z), team: a.Team) && MapClearPath(new Vector3(position, me.Z), new Vector3(at, me.Z), team: a.Team)
                        && !PostTaken(a, at))
                    {
                        a.PostShiftAt = at;
                        a.PostShiftUntil = _now + a.SimRng.Range(1.5f, 3f);
                    }
                    a.NextPostShiftAt = _now + a.SimRng.Range(3.5f, 6f); // [guess] a shift every few seconds, drawn or not
                }
            }
            if (length > 1f && !aside)
            {
                Vector3 feet = new(position, me.Z);
                // 2026-11-24: a peek holds its ground to its
                // end — the step out is the point; the post walk-back has the
                // bot when it is over. The way out was a straight walk at
                // draw time, so no route work here; a blocked step stands.
                if (_now < a.PeekUntil)
                {
                    Vector2 toPeek = a.PeekAt - position;
                    if (toPeek.LengthSquared() > 0.04f)
                    {
                        // No stuck check and no re-check of the way (it was a
                        // straight walk at draw time), as for a sidestep: a
                        // step a teammate's body blocks is dropped, not
                        // recovered.
                        a.Intent.Move = Vector2.Normalize(toPeek);
                        a.Intent.Speed = 0.6f;
                    }
                }
                else
                {
                Vector2 toward;
                // 2026-11-24: a close post walks out on a searched
                // route when the straight line will not have it, exactly as a
                // deep post does — the field alone wedged bots whose own cell
                // has no route out (the 566–703 no-route steps of the second
                // bench). The route was searched and kept at draw time.
                if (!a.PostDeep && MapClearPath(feet, new Vector3(a.PostPoint, s.StandZ), team: a.Team))
                    toward = to;
                else if (!DeepWay(a, feet, position, out toward))
                    return;
                if (toward.LengthSquared() > 1e-4f)
                {
                    Vector2 direction = Vector2.Normalize(toward);
                    CheckStuck(a, position, ref direction);
                    // A post it keeps sticking on the way to (a spot the body
                    // cannot quite stand on, a corridor full of teammates) is
                    // let go; the next tick picks another. Close posts too since
                    // four attackers guarding the uplink they took
                    // twitched 1-2 m from posts they could not reach for 400 s
                    // each (an unseen Sabotage bench run).
                    // 2026-11-24: wedged in a crowd, the drop-and-
                    // redraw re-walked the same jam at once — C's floor fired
                    // ~130 Objective stucks a match at it, the walkers stuck
                    // 6–7 m short of their own posts. The post is still let
                    // go, but a wedged holder stands a beat and lets the room
                    // open before the next draw (the sidestep already stepped;
                    // the beat is drawn wide enough to see it land).
                    if (a.StuckRun >= 2)
                    {
                        a.HasPost = false;
                        a.PostDeep = false;
                        a.Path.Clear();
                        a.StuckRun = 0;
                        if (a.Space.Length() >= 0.5f) // [guess] the push that means wedged in the crowd
                            a.PostNextDrawAt = _now + a.SimRng.Range(2f, 5f); // [guess] one beat of the room
                    }
                    a.Intent.Move = direction;
                    a.Intent.Speed = length > 8f ? 1f : Math.Clamp(0.55f + a.PaceDrift, 0.3f, 1f);
                }
                }
            }
        }
        bool hasActiveFlow = FlowBearing(a.Team, new Vector3(position, me.Z + EyeHeight), 0f, AgentFlowReach(a), out _, out float flowStr) && flowStr > 0.05f;
        if (_now >= a.ScanUntil)
        {
            if (underAttack && ThreatBearing(a, position, s.Position, AttackReach, out float threatYaw))
            {
                bool onObj = Vector2.DistanceSquared(position, s.Position) < 8f * 8f; // [guess]
                if (onObj && a.SimRng.NextFloat() < ConsoleWatch)
                {
                    Vector2 toIt = s.Position - position;
                    a.ScanYaw = WrapAngle(MathF.Atan2(toIt.Y, toIt.X) + a.SimRng.Gaussian() * 0.15f);
                }
                else
                    a.ScanYaw = WrapAngle(threatYaw + a.SimRng.Gaussian() * FlowT.GlanceSaccadeRad);
                a.ScanUntil = _now + a.SimRng.Range(0.8f, 2f) / (0.5f + a.P.ScanHabit);
                if (a.SimRng.NextFloat() < 0.25f)
                    a.ScanYaw = PickFlowGlance(a, ref me, position, threatYaw, 0f, AgentFlowReach(a));
                NewScanPitch(a, position, me.Z, 20f);
            }
            else
            {
                float center = ThreatYaw(a, position, me.Z);
                float jitterYaw = WrapAngle(center + Math.Clamp(a.SimRng.Gaussian() * 0.6f * a.P.ScanHabit, -1.4f, 1.4f));
                _ = a.SimRng.NextFloat();
                a.ScanYaw = PickFlowGlance(a, ref me, position, center, 0f, AgentFlowReach(a), fallbackYaw: jitterYaw);
                a.ScanUntil = _now + a.SimRng.Range(1f, 3f) / (0.5f + a.P.ScanHabit);
                // A guard looks back at what it guards now and then: the enemy must come to the console.
                float pick = a.SimRng.NextFloat();
                if (pick >= 0.25f && pick < 0.25f + ObjectiveGlance && Vector2.DistanceSquared(s.Position, position) < BySite(s, 40f) * BySite(s, 40f)
                    && Vector2.DistanceSquared(s.Position, position) > 1f)
                {
                    Vector2 toIt = s.Position - position;
                    a.ScanYaw = MathF.Atan2(toIt.Y, toIt.X) + a.SimRng.Gaussian() * 0.1f;
                }
                NewScanPitch(a, position, me.Z, 20f);
            }
        }
        a.WatchingHotLane = underAttack || hasActiveFlow;
        Vector2 drift = EyeDrift(a);
        a.Intent.HasLook = true;
        a.Intent.LookPoint = LookAlong(position, me.Z, a.ScanYaw + drift.X, a.ScanPitch + drift.Y);
        if (Vector2.DistanceSquared(position, a.PostPoint) <= 1f && a.Gear?.Kit.Role == KitRole.Marksman)
            ApplyOverwatchStance(a, position, me.Z, a.PostLook);
    }

    private float ThreatYaw(Agent a, Vector2 at, float z)
    {
        if (FlowBearing(a.Team, new Vector3(at, z + EyeHeight), 0f, AgentFlowReach(a), out float flowYaw, out float str) && str > 0.05f)
            return flowYaw;
        return ThreatYaw(a.Team, a.Site, at);
    }

    /// <summary>
    /// Which way the enemy comes to an objective from, looking from
    /// <paramref name="at"/>: visible enemy flow when active, falling back to
    /// spawn approaches and recent local contacts.
    /// </summary>
    private float ThreatYaw(byte team, int site, Vector2 at)
    {
        float z = (uint)site < (uint)_sites.Length ? _sites[site].StandZ : (_map.HasGround ? _map.GroundAt(at) : 0f);
        if (FlowBearing(team, new Vector3(at, z + EyeHeight), 0f, FlowT.DefaultReachMaxM, out float flowYaw, out float str) && str > 0.1f)
            return flowYaw;
        Vector2 sum = default;
        foreach (Vector2 p in Approaches(team, site))
        {
            Vector2 d = p - at;
            float distance = d.Length();
            if (distance > 1f)
                sum += d / distance;
        }
        foreach (Contact c in _contacts)
        {
            if (c.Team != team)
                continue;
            Vector2 d = c.Position - at;
            float distance = d.Length();
            float age = (float)(_now - c.At);
            if (distance < 2f || distance > Scaled(60f) || age > 20f)
                continue;
            sum += d / distance * (1f - age / 20f) * 1.5f;
        }
        return sum.LengthSquared() > 1e-6f ? MathF.Atan2(sum.Y, sum.X) : 0f;
    }

    private const float BelievedFresh = 4f; // [guess] a belief older than this is not someone coming at you now

    /// <summary>
    /// Where the freshest believed attacker is: this bot's own belief (a
    /// position seen or remembered no longer than <see cref="BelievedFresh"/>
    /// ago) or its team's contacts, whichever is freshest, within <paramref
    /// name="reach"/> of <paramref name="near"/>. The facing of a post under
    /// believed attack and the peek's target. False when
    /// nothing is believed there. A track's height is its own; a contact's
    /// height is <paramref name="flatZ"/> (a callout carries no height).
    /// </summary>
    private bool ThreatPoint(Agent a, Vector2 from, Vector2 near, float reach, float flatZ, out Vector2 point, out float z)
    {
        point = default;
        z = flatZ;
        double best = 0;
        bool found = false;
        for (int t = 0; t < MaxTracks; t++)
        {
            ref Track track = ref a.Tracks[t];
            if (track.State is not (TrackState.Visible or TrackState.Lost))
                continue;
            if (track.State == TrackState.Lost && _now - track.SeenAt >= BelievedFresh)
                continue;
            if (Vector2.DistanceSquared(track.Position, near) > reach * reach)
                continue;
            Vector2 d = track.Position - from;
            if (d.LengthSquared() < 1f)
                continue;
            if (found && track.SeenAt <= best)
                continue;
            best = track.SeenAt;
            point = track.Position;
            z = track.Height;
            found = true;
        }
        foreach (Contact c in _contacts)
        {
            if (c.Team != a.Team || _now - c.At > 8f) // [guess] a callout this old is not someone coming now
                continue;
            if (Vector2.DistanceSquared(c.Position, near) > reach * reach)
                continue;
            Vector2 d = c.Position - from;
            if (d.LengthSquared() < 1f)
                continue;
            if (found && c.At <= best)
                continue;
            best = c.At;
            point = c.Position;
            z = flatZ;
            found = true;
        }
        return found;
    }

    /// <summary>
    /// Where the freshest believed attacker is, as a bearing from <paramref
    /// name="from"/> (see <see cref="ThreatPoint"/>). False when nothing is
    /// believed there.
    /// </summary>
    private bool ThreatBearing(Agent a, Vector2 from, Vector2 near, float reach, out float yaw)
    {
        yaw = 0;
        if (!ThreatPoint(a, from, near, reach, from.Y, out Vector2 point, out _))
            return false;
        Vector2 d = point - from;
        yaw = MathF.Atan2(d.Y, d.X);
        return true;
    }

    /// <summary>[guess] A believed attacker this near the objective puts its defenders' posts on alert (the defence attack test uses 40 m).</summary>
    private float AttackReach => Scaled(40f);

    private readonly Dictionary<int, Vector2[]> _approaches = [];

    /// <summary>
    /// Where the enemy's routes reach an objective: for each group of their
    /// spawns, the point about 15 m out along the walk from there to the
    /// objective. Found once per team and objective, all of them when the
    /// objectives arrive (<see cref="SetApproaches"/>).
    /// </summary>
    private Vector2[] Approaches(byte team, int site)
    {
        int key = team * 4096 + site;
        if (_approaches.TryGetValue(key, out Vector2[]? known))
            return known;
        (Vector2[] points, Vector3[][] routes) = FindApproaches(team, site);
        _approaches[key] = points;
        _approachRoutes[key] = routes;
        return points;
    }

    /// <summary>
    /// Every team's approaches to every objective, one objective per core,
    /// each into its own slot and stored in team-then-objective order, so
    /// the result does not depend on which finished first.
    /// </summary>
    private void SetApproaches(byte[] teams)
    {
        int sites = _sites.Length, count = teams.Length * sites;
        if (count == 0)
            return;
        var found = new (Vector2[] Points, Vector3[][] Routes)[count];
        Parallel.For(0, count, k => found[k] = FindApproaches(teams[k / sites], k % sites));
        for (int k = 0; k < count; k++)
        {
            int key = teams[k / sites] * 4096 + k % sites;
            _approaches[key] = found[k].Points;
            _approachRoutes[key] = found[k].Routes;
        }
    }

    /// <summary>
    /// The approaches themselves. Each group of enemy spawns (30 m squares)
    /// reads its whole route back from the objective's own flow field (one
    /// walk outward from the stand, built with the site) instead of searching
    /// for it: on a Domination level that was 1,500 long searches and a 41 s
    /// first tick, then capped to the 9 nearest groups (~5 s), all on one
    /// core (2026-12-03). Reads only the map and the sites, so any thread may
    /// call it.
    /// </summary>
    private (Vector2[] Points, Vector3[][] Routes) FindApproaches(byte team, int site)
    {
        Site s = _sites[site];
        Vector3 stand = new(s.Stand, s.StandZ);
        float approachM = BySite(s, 15f);
        List<Vector2> points = [];
        List<Vector3> route = [];
        List<Vector3[]> routes = [];
        HashSet<long> groups = [];
        foreach (MapPoint p in _map.PointsOf(MapPointKind.Spawn))
        {
            if (p.Team == team || !_hostile[team * 256 + p.Team])
                continue;
            // One route per group of spawns (30 m squares).
            if (!groups.Add(((long)MathF.Floor(p.Position.X / 30f) << 32) ^ (uint)(int)MathF.Floor(p.Position.Y / 30f)))
                continue;
            if (!SiteFlow(site, p.Team).Route(_map.PointAt(p), route) || route.Count == 0)
                continue;
            // Back along the route from the objective until 15 m out.
            Vector2 last = s.Stand, approach = new(route[0].X, route[0].Y);
            for (int k = route.Count - 1; k >= 0; k--)
            {
                Vector2 c = new(route[k].X, route[k].Y);
                if (Vector2.Distance(c, s.Stand) >= approachM)
                {
                    Vector2 dir = c - last;
                    float need = approachM - Vector2.Distance(last, s.Stand);
                    approach = dir.LengthSquared() > 1e-6f && need > 0 ? last + Vector2.Normalize(dir) * MathF.Min(need, dir.Length()) : c;
                    break;
                }
                last = c;
            }
            points.Add(approach);
            // The whole way in, from the objective outward, for deep posts.
            Vector3[] outward = new Vector3[route.Count + 1];
            outward[0] = stand;
            for (int k = 0; k < route.Count; k++)
                outward[k + 1] = route[route.Count - 1 - k];
            routes.Add(outward);
        }
        if (points.Count == 0)
        {
            // No route found: straight toward their spawns.
            foreach (MapPoint p in _map.PointsOf(MapPointKind.Spawn))
                if (p.Team != team && _hostile[team * 256 + p.Team])
                    points.Add(p.Position);
        }
        return ([.. points], [.. routes]);
    }

    private readonly Dictionary<int, Vector3[][]> _approachRoutes = [];

    // ---- the ways in  -------------------------
    // Measured before this change: from 20 s after the final
    // objective opened, attackers spent 27-33% of their approach 1.5-8 m
    // straight behind a teammate and 64-81% of it in one 30-degree sector:
    // every attacker walked the objective's one flow field, so all of them
    // took the same shortest way, one behind another (a column of 12 on Syr
    // Darya at 400 s). Now each attacker coming from far off first heads
    // for one of several points round the objective, chosen by its own
    // habits and away from the ways teammates are already on, and walks the
    // field in from there.

    /// <summary>How far out from the objective the ways in are, metres [guess].</summary>
    private float WayInRadius => Scaled(45f);
    /// <summary>Bearings round the objective tried for ways in.</summary>
    private const int WayInBearings = 16;
    /// <summary>Only an attacker further than this from its objective (walking, metres) takes a way in.</summary>
    private float WayInFrom => WayInRadius + Scaled(25f);
    /// <summary>Within this of its way in, metres, it is reached and the field takes over.</summary>
    private const float WayInReached = 8f;

    private readonly Dictionary<int, (Vector3 At, float Bearing, float Walk)[]> _waysIn = [];

    /// <summary>
    /// The points round an objective an attacker can come in by: on the
    /// floor, about <see cref="WayInRadius"/> out at each bearing, from which
    /// the objective's own field leads in without a long way round. Found
    /// once per objective.
    /// </summary>
    private (Vector3 At, float Bearing, float Walk)[] WaysIn(int site)
    {
        if (_waysIn.TryGetValue(site, out var known))
            return known;
        Site s = _sites[site];
        List<(Vector3, float, float)> found = [];
        for (int k = 0; k < WayInBearings; k++)
        {
            float bearing = k * MathF.Tau / WayInBearings;
            Vector2 at = s.Stand + new Vector2(MathF.Cos(bearing), MathF.Sin(bearing)) * WayInRadius;
            if (!MapSnapToFloor(new Vector3(at, s.StandZ), out Vector3 floor) || !MapStandable(floor))
                continue;
            float walk = s.Flow.DistanceFrom(floor);
            if (!float.IsFinite(walk) || walk > 2.2f * WayInRadius)
                continue; // no way in from there, or only the long way round
            found.Add((floor, bearing, walk));
        }
        var result = found.ToArray();
        _waysIn[site] = result;
        return result;
    }

    /// <summary>Its way in to the objective it plays, chosen once for each it is sent to.</summary>
    private void PickWayInOnce(Agent a, Vector2 position, float z)
    {
        if (a.WayInSite == a.Site)
            return;
        a.WayInSite = a.Site;
        a.HasWayIn = PickWayIn(a, position, z);
        a.WayInLeg = false;
        if (a.HasWayIn)
        {
            a.Path.Clear();
            a.HuntFlow = null;
        }
    }

    /// <summary>
    /// Steers an attacker along its way in, choosing it first if it has none
    /// for this objective. False when it has none (close already, nothing to
    /// choose, or reached): the objective's field steers it.
    /// </summary>
    private bool WayInSteer(Agent a, Vector2 position, float z)
    {
        PickWayInOnce(a, position, z);
        if (!a.HasWayIn)
            return false;
        Vector2 at = new(a.WayIn.X, a.WayIn.Y);
        // The press fix (2026-11-24 review). Two carriers, by manner:
        //   rush — the leg is the drive: the route it knows IS the point, so
        //     it steers at its route from the start, to
        //     <see cref="RusherApproach"/>, the stand itself. h2-manner's 15
        //     player-seconds on C came from that drive; the field alone gave 3.
        //   everyone else — the objective's own field carries the approach
        //     (the earlier carrier; the leg's roam-flow detours were
        //     cutting the approach down: leg steering off
        //     alone moved fighting at objectives 2.3% → 6.5% and within-10 m
        //     0.4% → 1.9% of the review's regression), and the leg takes over
        //     for the last stretch, so the bot's own bearing still shapes how
        //     the ring is entered. Tried field-only for them too (h2-press-d,
        //     seed 1): fighting at objectives 2.0% and within-10 m 0.5%
        //     against 5.0%/1.7% — the last stretch on its own bearing is kept.
        // Once the leg has taken over it keeps the bot: the hand-over is
        // measured straight, and where the route there first leads away
        // from the way in, the bot walked back out past the line, the field
        // took it in again, and it went to and fro for minutes (Valor, one
        // walker, 137 stuck seconds).
        if (MannerNow(a) != AttackManner.Rush && !a.WayInLeg && Vector2.Distance(position, at) > WayInFromFor(a))
            return false;
        a.WayInLeg = true;
        if (Vector2.DistanceSquared(position, at) < WayInReached * WayInReached
            || !RouteTo(a, position, at, a.WayIn.Z))
        {
            a.HasWayIn = false;
            a.Path.Clear();
            a.HuntFlow = null;
            return false;
        }
        return true;
    }

    /// <summary>
    /// Which way in, by manner. A rusher takes the route it knows —
    /// drawn once per persona and objective, stable for the match, never
    /// re-drawn, never switched — and its approach destination is pulled in
    /// to <see cref="RusherApproach"/> off the stand, the objective's ground
    /// rather than a firing line. Everyone else: one not much longer than
    /// the straight way (how much longer is RouteTilt), leaning to its own
    /// lanes (LaneSigma, stable per bot and objective), away from the ways
    /// teammates have already taken, toward the ways a squadmate's switched
    /// approach won with, and keeping a way that got it in before
    /// (<see cref="KnownWayKeep"/>); a switch-capable one (high Discipline or
    /// Curiosity) that has died on its way often enough tries a different
    /// bearing outright. Where an objective has no ways (darien's C reports
    /// none), the ways are a bearing split round the stand
    /// (<see cref="BearingWays"/>): the funnel mitigation as much as the mix.
    /// </summary>
    private bool PickWayIn(Agent a, Vector2 position, float z)
    {
        // Whoever is sent to take it, whatever its role (at the end everyone is).
        if (!PlaysSite(a) || StanceOf(a.Site, a.Team) != Stance.Take)
            return false;
        ref Site s = ref _sites[a.Site];
        float direct = SiteFlow(a.Site, a.Team).DistanceFrom(new Vector3(position, z));
        if (!float.IsFinite(direct) || direct < WayInFrom)
            return false;
        var ways = WaysIn(a.Site);
        bool synthetic = false;
        if (ways.Length == 0)
        {
            // [guess] C's zero-ways fallback: a bearing split around the stand.
            ways = BearingWays(a.Site);
            synthetic = true;
        }
        if (_playAreas.Count > 0)
            ways = Array.FindAll(ways, w => InPlayArea(a.Team, Flat(w.At)));
        if (ways.Length == 0)
            return false;
        AttackManner manner = MannerNow(a);
        float radius = manner switch
        {
            AttackManner.Rush => RusherApproach,
            AttackManner.HangBack => WayInRadius,
            _ => MiddleWayInRadius,
        };
        if (manner == AttackManner.Rush)
            return PickKnownWayIn(a, ref s, ways, radius, synthetic, position, z, direct);
        float maxDetour = 1.15f + 0.4f * a.P.RouteTilt + (a.P.Archetype is PlayArchetype.Flanker or PlayArchetype.Breacher ? 0.25f : 0f);
        // The switcher: enough deaths on one way, and the temperament to try
        // something else. The route it dies on is the bearing it came in on.
        bool switchAway = a.LastWaySite == a.Site
            && a.WayDeaths >= WayDeathsNeeded(a)
            && (a.P.Discipline >= SwitchTraitNeed || a.P.Curiosity >= SwitchTraitNeed);
        int squadKey = a.Squad * 4096 + a.Site * 32;
        Span<float> weight = stackalloc float[ways.Length];
        float total = 0;
        for (int k = 0; k < ways.Length; k++)
        {
            weight[k] = 0; // excluded ways stay out of the pick, not at stack garbage
            Vector2 at = new(ways[k].At.X, ways[k].At.Y);
            // Straight there, then the field's walk in, against the field's walk
            // from here: about 1 for a way on the bot's own line. The fallback
            // bearings are not flow-checked, so no detour filter for them.
            float detour = synthetic ? 1f : (Vector2.Distance(position, at) + ways[k].Walk) / direct;
            if (!synthetic && detour > maxDetour)
                continue;
            // A switch tries a different way in: the bearing it died on is out.
            if (switchAway && MathF.Abs(WrapAngle(ways[k].Bearing - a.LastWayBearing)) < SameWaySector)
                continue;
            int taken = 0;
            foreach (Agent other in _agents)
            {
                if (other != a && other.Alive && other.Team == a.Team && other.HasWayIn && other.WayInSite == a.Site
                    && MathF.Abs(WrapAngle(other.WayInBearing - ways[k].Bearing)) < MathF.PI / 6)
                    taken++;
            }
            float lane = MathF.Exp(a.P.LaneSigma * PersonaHash.Float(a.P.Seed, "way_in_lane", -1.5f, 1.5f, a.Site * WayInBearings + k));
            int wins = Math.Min(WayWinCap, _wayInWins.GetValueOrDefault(squadKey + k));
            weight[k] = (synthetic ? lane : MathF.Exp(-(detour - 1f) / 0.12f) * lane)
                / (1f + 3.2f * taken) * (1f + WayWinBonus * wins);
            // A way that got this bot in alive before is kept (the switcher's
            // keep, and any bot's habit): not forever against a crowd, but felt.
            if (a.KnownWaySite == a.Site && k == a.KnownWayIndex)
                weight[k] *= KnownWayKeep;
            total += weight[k];
        }
        if (total <= 0)
            return false;
        float pick = a.SimRng.NextFloat() * total;
        for (int k = 0; k < ways.Length; k++)
        {
            pick -= weight[k];
            if (pick > 0 || weight[k] <= 0)
                continue;
            if (switchAway)
            {
                Stats.WayInSwitches++;
                a.WaySwitched = true;
                a.WayDeaths = 0;
            }
            return SetWayIn(a, ref s, ways[k], k, radius, position, z);
        }
        return false;
    }

    /// <summary>
    /// The rusher's way: the route it knows. Drawn once per persona and
    /// objective (a stable Persona.Constant roll over the lane weights — its
    /// own lanes, not the crowd: the route it knows is its own), then kept
    /// through every death. Rushers never switch; the route they know IS the
    /// point.
    /// </summary>
    private bool PickKnownWayIn(Agent a, ref Site s, (Vector3 At, float Bearing, float Walk)[] ways,
        float radius, bool synthetic, Vector2 position, float z, float direct)
    {
        // The way its friend goes in (World.Company.cs).
        if (CompanyAtSite(a) is { HasWayIn: true } friend && friend.WayInSite == a.Site && (uint)friend.WayInIndex < (uint)ways.Length)
            return SetWayIn(a, ref s, ways[friend.WayInIndex], friend.WayInIndex, radius, position, z);
        if (a.KnownWaySite == a.Site && (uint)a.KnownWayIndex < (uint)ways.Length)
            return SetWayIn(a, ref s, ways[a.KnownWayIndex], a.KnownWayIndex, radius, position, z);
        float roll = PersonaHash.Float(a.P.Seed, "way_in_roll", 0f, 1f, a.Site);
        Span<float> weight = stackalloc float[ways.Length];
        float total = 0;
        for (int k = 0; k < ways.Length; k++)
        {
            Vector2 at = new(ways[k].At.X, ways[k].At.Y);
            float detour = synthetic ? 1f : (Vector2.Distance(position, at) + ways[k].Walk) / direct;
            float lane = MathF.Exp(a.P.LaneSigma * PersonaHash.Float(a.P.Seed, "way_in_lane", -1.5f, 1.5f, a.Site * WayInBearings + k));
            weight[k] = (synthetic ? 1f : MathF.Exp(-(detour - 1f) / 0.12f)) * lane;
            total += weight[k];
        }
        int pick = -1;
        float upto = roll * total;
        for (int k = 0; k < ways.Length; k++)
        {
            upto -= weight[k];
            if (upto <= 0)
            {
                pick = k;
                break;
            }
        }
        if (pick < 0)
            pick = ways.Length - 1;
        a.KnownWaySite = a.Site;
        a.KnownWayIndex = pick;
        return SetWayIn(a, ref s, ways[pick], pick, radius, position, z);
    }

    /// <summary>
    /// Records a chosen way, with the manner's approach radius: a rusher's
    /// and a middle's destination point is pulled in along the way's own
    /// bearing when the ground there takes a stander, so the approach ends on
    /// the objective's ground. False never (the caller has picked already).
    /// </summary>
    private bool SetWayIn(Agent a, ref Site s, (Vector3 At, float Bearing, float Walk) way, int index, float radius, Vector2 position, float z)
    {
        Vector3 at = way.At;
        if (radius != WayInRadius)
        {
            Vector2 flat = new(at.X, at.Y);
            Vector2 dir = flat - s.Stand;
            if (dir.LengthSquared() > 1f)
            {
                dir /= dir.Length();
                // The pulled point must be the objective's own floor band: on
                // a fortress (darien's C) a point this far in on another
                // floor sent the rusher under the objective (2026-11-24).
                // The manner's radius first, then a step further out at a
                // time: the console's own collider and the cover round it
                // refuse the last metres on some objectives, and a pull that
                // fails everywhere falls back to the whole ring — the
                // press review's C (4 m refused all round the console fell
                // back to 20 m and the drive's reach onto the floor went
                // 15 → 1 player-second, 2026-11-25).
                for (float r = radius; r <= WayInRadius + 0.1f; r += 2.5f)
                {
                    if (MapSnapToFloor(new Vector3(s.Stand + dir * r, s.StandZ), out Vector3 floor)
                        && MapStandable(floor, team: a.Team) && MathF.Abs(floor.Z - s.StandZ) <= 3f)
                    {
                        at = floor;
                        break;
                    }
                }
            }
        }
        a.WayIn = at;
        a.WayInBearing = way.Bearing;
        a.WayInIndex = index;
        Stats.WaysIn++;
        return true;
    }

    /// <summary>Deaths on one way before a switch-capable attacker tries another: 2–3 [guess], drawn once per persona.</summary>
    private int WayDeathsNeeded(Agent a)
    {
        if (a.WayDeathsNeed <= 0)
            a.WayDeathsNeed = Math.Max(2, (int)MathF.Round(PersonaHash.Float(a.P.Seed, "way_deaths_need", 2f, 3f)));
        return a.WayDeathsNeed;
    }

    /// <summary>
    /// A death on an approach (World.Roaming.cs OnAgentDied): consecutive
    /// deaths on the same way (its own 30° sector) are what the switcher
    /// counts; a death on another way starts the count over. Also the
    /// manner diagnostic: where each manner falls while taking the site.
    /// </summary>
    private void NoteWayDeath(Agent a)
    {
        if ((uint)a.WayInSite < (uint)_sites.Length && StanceOf(a.WayInSite, a.Team) == Stance.Take)
        {
            Vector2 at = PositionOf(a.EntityIndex);
            float d = Vector2.Distance(at, _sites[a.WayInSite].Stand);
            int m = (int)MannerNow(a) * 4 + (d < 10f ? 0 : d < 25f ? 1 : d < 60f ? 2 : 3);
            Stats.MannerDeaths[m]++;
        }
        if ((uint)a.WayInSite >= (uint)_sites.Length)
            return; // no approach way this life (spawned close, or a seeker's life)
        if (a.WayInSite == a.LastWaySite && MathF.Abs(WrapAngle(a.WayInBearing - a.LastWayBearing)) < SameWaySector)
            a.WayDeaths++;
        else
            a.WayDeaths = 1;
        a.LastWaySite = a.WayInSite;
        a.LastWayBearing = a.WayInBearing;
        if (a.WayDeathsNeed <= 0)
            WayDeathsNeeded(a); // drawn on first need, in the Persona.Constant pattern
    }

    /// <summary>
    /// [guess] : the fallback ways for an objective that reports none
    /// (darien's C: from every bearing, the flow's walk in runs over the cap).
    /// A bearing split round the stand — the spread is the funnel mitigation
    /// as much as the mix. Strict about the floor: a bearing only counts when
    /// its point snaps to standable ground within 3 m of the stand's own
    /// height (a fortress objective's ring is mostly air and lower floors —
    /// the first build snapped points 13 m below C and wedged the attackers'
    /// stream in the pocket under it, 2026-11-24 h2-final). Fewer than two
    /// such bearings and the objective has no fallback ways: the field
    /// carries the approach as it did before.
    /// </summary>
    private (Vector3 At, float Bearing, float Walk)[] BearingWays(int site)
    {
        if (_bearingWays.TryGetValue(site, out var known))
            return known;
        ref Site s = ref _sites[site];
        float bearingRadius = BySite(s, 20f); // [guess] tighter than the ways-in ring: a fortress's own floor is what counts
        List<(Vector3, float, float)> found = new(BearingWayCount);
        for (int k = 0; k < BearingWayCount; k++)
        {
            float bearing = k * MathF.Tau / BearingWayCount;
            Vector2 at = s.Stand + new Vector2(MathF.Cos(bearing), MathF.Sin(bearing)) * bearingRadius;
            if (!MapSnapToFloor(new Vector3(at, s.StandZ), out Vector3 floor) || !MapStandable(floor))
                continue;
            if (MathF.Abs(floor.Z - s.StandZ) > 3f)
                continue; // another floor entirely: not a way round the stand
            found.Add((floor, bearing, 0f));
        }
        var result = found.Count >= 2 ? found.ToArray() : [];
        _bearingWays[site] = result;
        return result;
    }

    /// <summary>The enemy's routes in to an objective, each from the objective outward.</summary>
    private Vector3[][] ApproachRoutes(byte team, int site)
    {
        Approaches(team, site);
        return _approachRoutes.TryGetValue(team * 4096 + site, out Vector3[][]? r) ? r : [];
    }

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

    /// <summary>[guess] A rusher's approach destination: the stand spot itself
    /// (the objective's ground — the review of 2026-11-24: 13 m off the stand
    /// had nobody on the objective, and the plan's rusher dies ON it, a
    /// lot). 4 m keeps it inside the body's work reach of the console the
    /// stand serves and off the console's own collider.</summary>
    private const float RusherApproach = 4f;
    /// <summary>[guess] The press fix (2026-11-24 review): a non-rusher's
    /// way-in leg steers only when it is this near; further out the objective's
    /// field carries the approach (the earlier carrier).
    /// spread still shapes the ring: the last stretch comes in on the bot's
    /// own bearing. A rusher's leg always steers: it is the drive.</summary>
    private float WayInSteerFrom => Scaled(70f);
    /// <summary>[guess] A middle attacker's way in: nearer than 45 m, so more of the approach is the objective's ground.</summary>
    private float MiddleWayInRadius => Scaled(30f);
    /// <summary>[guess] The hang-back's hold band (the plan's 40–80 m, drawn a little wide so its median clears the 60 m line), and how long the one hold of a life runs before it pushes on with the wave.</summary>
    private float HangBackInner => Scaled(45f);
    private float HangBackOuter => Scaled(85f);
    /// <summary>[guess] The hold runs this long, and a draw that found nothing retries after this (once; the next life draws again).</summary>
    private const float BackHoldMin = 20f, BackHoldMax = 45f, BackRetryIn = 30f;
    /// <summary>[guess] "High" Discipline or Curiosity: a switch-capable attacker.</summary>
    private const float SwitchTraitNeed = 0.6f;
    /// <summary>The switcher's own sector: consecutive approaches within this of each other are the same way in.</summary>
    private const float SameWaySector = MathF.PI / 6f;
    /// <summary>[guess] A way a squadmate's switched approach won with weighs this much more, per win, capped — the companion term to the away-from-crowded-ways division.</summary>
    private const float WayWinBonus = 0.6f;
    private const int WayWinCap = 4;
    /// <summary>[guess] Getting this near the stand alive on a switched way keeps it (the per-agent route memory).</summary>
    private float WayKeepDistance => Scaled(12f);
    /// <summary>[guess] A way that got its bot in before weighs this much more for that bot afterwards.</summary>
    private const float KnownWayKeep = 3f;
    /// <summary>[guess] The fallback ways for an objective that reports none (darien's C): bearings round the stand.</summary>
    private const int BearingWayCount = 8;

    /// <summary>
    /// Whether an attacker is in assault-advance mode (fighting its way onto a Take site
    /// instead of stalling at PreferredRange): active push cue, smoke surge, or Rush manner within
    /// <see cref="CommitTuning.AssaultEngageRadiusM"/> of the site (excluding overwatch/marksman personas).
    /// </summary>
    internal bool AssaultAdvancing(Agent a, Vector2 position) =>
        PlaysSite(a)
        && a.Role == Role.Attacker
        && StanceOf(a.Site, a.Team) == Stance.Take
        && !IsOverwatchOnly(a)
        && (Pushing(a) || InSmokeSurge(a, position)
            || (MannerNow(a) == AttackManner.Rush
                && Vector2.DistanceSquared(position, _sites[a.Site].Stand) <= CommitT.AssaultEngageRadiusM * CommitT.AssaultEngageRadiusM));

    /// <summary>[guess] The funnel beat: a bot wedged twice while pressed on the way to its objective stands this long and lets the room open (World.Skills.cs CheckStuck; the wedged-holder beat, extended to the funnel).</summary>
    internal const float FunnelStandMin = 2f, FunnelStandMax = 5f;

    /// <summary>The hang-back hold's draw, and the switchers' wins, per squad and way.</summary>
    private readonly Dictionary<int, (Vector3 At, float Bearing, float Walk)[]> _bearingWays = [];
    private readonly Dictionary<int, int> _wayInWins = [];

    // ---- the hang-back's hold (2026-11-24) ------------------------------
    // The overwatch style and the timid slayers, as attackers with a site to
    // take: once within HangBackOuter of the stand they stop pushing and
    // hold a spot HangBackInner–HangBackOuter out on their own way in, one
    // with a sight line to the objective's ground when the ground offers one
    // (the fallback drops the sight line, never the hold: a spot nobody can
    // see the objective from is still a spot defenders must come round).
    // Their existing fight does the picking: a defender in view is Engaged
    // (Decide, before any of this), aim and fire unchanged; a fight that
    // walked them off is walked back to. Draws are event-cadenced (a draw
    // when the hold starts or expires, a retry a minute later when nothing
    // fitted), never per tick.

    /// <summary>
    /// The hang-back's tick: true when this tick was spent holding or walking
    /// to the held spot. False when the bot is not in hold range yet (it
    /// pushes as an ordinary attacker), when the last draw found nothing
    /// before its retry is due, or when the spot has no route (it fights its
    /// way in).
    /// </summary>
    private bool HoldBack(Agent a, ref EntityRecord me, ref Site s, Vector2 position, float z)
    {
        if (!a.BackHold && Vector2.Distance(position, s.Stand) > HangBackOuter)
            return false; // still on the way in; the hold starts in range
        if (a.BackHold && _now >= a.BackUntil)
        {
            // The hold is once a life: hang back early, then push with the
            // wave — a hang-back that re-held forever starved the push (the
            // 2026-11-24 bench: A and B never fell, C never opened, the
            // match ran 19% over the kill rail). The next draw is the next
            // life's.
            a.BackHold = false;
            a.BackNextDrawAt = double.MaxValue;
        }
        if (!a.BackHold)
        {
            if (_now < a.BackNextDrawAt)
                return false; // the last draw found nothing: it pushes meanwhile (a life that already held never draws again)
            DrawBackHold(a, ref s, position, z);
            if (!a.BackHold)
            {
                a.BackNextDrawAt = _now + BackRetryIn; // [guess] one retry this life; the next life draws first thing
                return false;
            }
        }
        Vector2 to = a.BackPoint - position;
        float length = to.Length();
        if (length > 1.5f)
        {
            if (!RouteTo(a, position, a.BackPoint, a.BackZ))
            {
                a.BackHold = false; // no way to the spot: it fights its way in as an ordinary attacker
                return false;
            }
            // By the route, not straight at the spot through whatever is between.
            Vector2 step = a.Steer - position;
            if (step.LengthSquared() < 1e-4f)
                step = to;
            Vector2 direction = Vector2.Normalize(step);
            CheckStuck(a, position, ref direction);
            a.Intent.Move = direction;
            a.Intent.Speed = 1f;
        }
        // Eyes on the fight the hold watches (flow bearing or console), swept smartly.
        float reach = AgentFlowReach(a);
        bool hasFlow = FlowBearing(a.Team, new Vector3(position, me.Z + EyeHeight), 0f, reach, out float flowYaw, out float flowStr) && flowStr > 0.08f;
        Vector2 lookAt = new(a.BackLook.X, a.BackLook.Y);
        Vector2 toIt = lookAt - position;
        float baseLook = hasFlow ? flowYaw : toIt.LengthSquared() > 1f ? MathF.Atan2(toIt.Y, toIt.X) : me.Yaw;
        if (_now >= a.ScanUntil)
        {
            a.ScanYaw = PickFlowGlance(a, ref me, position, baseLook, 0f, reach,
                fallbackYaw: WrapAngle(baseLook + FlowGaussian(a) * 0.18f), maxSpreadRad: 0.65f);
            a.ScanUntil = _now + FlowRange(a, 1f, 3f) / (0.5f + a.P.ScanHabit);
            a.ScanPitch = ScanPitchFor(a, position, me.Z, a.ScanYaw, 20f);
        }
        a.WatchingHotLane = true;
        if (length <= 1.5f)
            ApplyOverwatchStance(a, position, me.Z, baseLook, a.BackLook);
        Vector2 drift = EyeDrift(a);
        a.Intent.HasLook = true;
        a.Intent.LookPoint = LookAlong(position, me.Z, a.ScanYaw + drift.X, a.ScanPitch + drift.Y);
        return true;
    }

    /// <summary>
    /// Draws the held spot: HangBackInner–HangBackOuter out from the stand,
    /// on the bot's own way-in bearing when it has one (else the way it is
    /// walking in), on standable ground no teammate's post holds, and with a
    /// sight line to the stand — the brief's holding is picking at defenders,
    /// not staring at a wall, so a hold with no sight line is refused and the
    /// bot pushes as an ordinary attacker (the plain-spot fallback tried in
    /// the first build read idle and was dropped, 2026-11-24).
    /// </summary>
    private void DrawBackHold(Agent a, ref Site s, Vector2 position, float z)
    {
        float baseBearing = a.HasWayIn && a.WayInSite == a.Site
            ? a.WayInBearing
            : MathF.Atan2(position.Y - s.Stand.Y, position.X - s.Stand.X);
        for (int attempt = 0; attempt < 16; attempt++)
        {
            float bearing = baseBearing + a.SimRng.Gaussian() * 0.5f;
            float r = a.SimRng.Range(HangBackInner, HangBackOuter);
            Vector2 candidate = s.Stand + new Vector2(MathF.Cos(bearing), MathF.Sin(bearing)) * r;
            if (attempt < 10 && CompanyAtSite(a) is { BackHold: true } friend) // by its friend, if there is room (World.Company.cs)
                candidate = friend.BackPoint + new Vector2(MathF.Cos(2.4f * attempt), MathF.Sin(2.4f * attempt)) * (4f + attempt);
            if (!MapSnapToFloor(new Vector3(candidate, z), out Vector3 floor) || !MapStandable(floor, team: a.Team))
                continue;
            if (PostTaken(a, Flat(floor)))
                continue;
            // A sight line, not a walk line (the first build walked it and
            // drew no holds on darien at all, 2026-11-24). The line is to the
            // objective's ground when the map offers one — and otherwise to
            // its approaches: on an indoor or upstairs stand (darien's every
            // objective) nothing at 45–85 m sees the console, but the deep
            // defenders the hold exists to pick at stand out along the
            // approaches, and a spot that sees them is a spot that picks.
            if (!SeesTheFight(a, new Vector3(Flat(floor), floor.Z + EyeHeight), ref s, out Vector3 look))
                continue;
            a.BackPoint = Flat(floor);
            a.BackZ = floor.Z;
            a.BackLook = look;
            a.BackHold = true;
            a.BackUntil = _now + a.SimRng.Range(BackHoldMin, BackHoldMax);
            a.Path.Clear();
            a.HuntFlow = null;
            a.HasSteer = false;
            Stats.BackHolds++;
            return;
        }
    }

    /// <summary>
    /// Whether a spot sees the fight it would hold against: the objective's
    /// stand, or a point out along one of the attackers' routes where the
    /// deep defenders stand (their deep band is 25–70 m from the stand). The
    /// place that passed is left in <paramref name="look"/>: the hold watches
    /// the fight, not a wall.
    /// </summary>
    private bool SeesTheFight(Agent a, Vector3 eye, ref Site s, out Vector3 look)
    {
        look = default;
        if (MapLineOfSight(eye, new Vector3(s.Stand, s.StandZ + EyeHeight)))
        {
            look = new Vector3(s.Stand, s.StandZ);
            return true;
        }
        foreach (Vector2 approach in Approaches(a.Team, a.Site))
        {
            Vector3 at = new(approach, s.StandZ);
            if (_map.SnapToFloor(at, out Vector3 floor)
                && MathF.Abs(floor.Z - s.StandZ) <= 3f
                && MapLineOfSight(eye, new Vector3(Flat(floor), floor.Z + EyeHeight)))
            {
                look = new Vector3(floor.X, floor.Y, floor.Z);
                return true;
            }
        }
        return false;
    }

    /// <summary>Share of a guard's new looks that go back to the objective it guards (2026-11-23). [guess]</summary>
    // 2026-11-24: an enemy at the objective is now noticed
    // whichever way a guard faces, so guards look out along the ways in and
    // only now and then back at the console. Was 0.3.
    private const float ObjectiveGlance = 0.1f;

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
    /// <summary>How near the objective (straight line) a deep (forward) post stands at least, metres [guess].</summary>
    private float DeepNear => Scaled(25f);
    /// <summary>The on-objective band's posts reach this far from the stand spot, metres [guess].</summary>
    private const float OnPostReach = 5f;
    /// <summary>[guess] The kill-bonus crowd stands tighter than the ordinary 4 m post spacing; personal space still gives way at 1.5 m.</summary>
    private const float OnPostSpacing = 2.5f;
    /// <summary>The just-off band's posts: 5 m out, to this much by aggression, metres.</summary>
    private const float OffPostInner = 5f;
    private float OffPostOuterBase => Scaled(10f);
    private float OffPostOuterGain => Scaled(15f);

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

    /// <summary>One band inward (away from the attackers): where a post gives ground to.</summary>
    private static PostBand BandInward(PostBand band) => band switch
    {
        PostBand.Forward => PostBand.Off,
        _ => PostBand.On,
    };

    /// <summary>A band one step further out; nothing beyond forward.</summary>
    private static PostBand BandOutward(PostBand band) => band switch
    {
        PostBand.On => PostBand.Off,
        PostBand.Off => PostBand.Forward,
        _ => PostBand.Forward,
    };

    /// <summary>
    /// Draws the defending post in the player's band, falling back a band out
    /// when none of its posts is free (a crowded site spreads). On a long-
    /// quiet objective, an on-objective defender's draw goes forward instead
    /// — the quiet drift, bold players first and furthest. True when a
    /// post was drawn.
    /// </summary>
    private bool DrawDefencePost(Agent a, ref Site s, Vector2 position, float z)
    {
        PostBand band = CompanyAtSite(a) is { HasPost: true } friend ? friend.Band : BandNow(a);
        // A Holder that gave ground after a hit draws its next post a band
        // toward the objective (the fallback lane), not the same exposed
        // spot [guess].
        if (a.P.Cast == CastKind.Holder && a.PostFallBack > 0)
        {
            for (int step = 0; step < a.PostFallBack; step++)
                band = BandInward(band);
            a.PostFallBack = 0;
        }
        // 2026-11-24: no attacker seen or heard near the objective
        // for QuietDriftAfter [guess] — the boredom mood's defence expression:
        // the on-objective band drifts forward along the ways in, toward the
        // attackers' spawn edge, the bold first and furthest. The just-off and
        // forward bands hold their posts; someone stays.
        bool quiet = SiteQuiet(a.Site);
        // The repositioning rule: under believed attack a fresh
        // draw is a hop to a new spot.
        bool hop = BelievedEnemyNear(a, s.Position, AttackReach, 4f) || ContactNear(a.Team, s.Position, AttackReach, s.StandZ);
        float bold01 = Math.Clamp(0.5f + 0.25f * a.P.Boldness, 0f, 1f);
        double quietFor = _now - SiteAttackedAt(a.Site);
        float walk = SiteFlow(a.Site, a.Team).DistanceFrom(new Vector3(position, z));
        bool inReach = walk <= DeepChooseWalk;
        // The bold half of the on band drifts (2026-11-24): the
        // patient and low-bold stay with the crowd — "drift least" — or a
        // long quiet leaves the objective standing empty (measured: a 30-min
        // quiet spell sent the whole on band out and the crowd vanished).
        // How far: merely bold to the mid-ways, the boldest toward the spawn
        // edge. A thin defence does not drift at all: a claimed site needs
        // its people back inside a claim's run, and a drifter 60 m out is
        // 15 s late.
        int defenders = 0;
        foreach (Agent o in _agents)
            if (o.Alive && o.Team == a.Team && o.Site == a.Site)
                defenders++;
        if (quiet && band == PostBand.On && inReach && a.P.Boldness >= 0f && defenders >= QuietDriftMinDefenders
            && quietFor >= QuietDriftAfter + (1f - bold01) * QuietDriftStagger
            && TryDeepPost(a, ref s, QuietDriftNear,
                MathF.Max(QuietDriftNear + 10f, QuietDriftNear
                    + (QuietDriftFar - QuietDriftNear) * Math.Clamp(0.55f + 0.35f * a.P.Boldness, 0.55f, 1f))))
        {
            a.PostDrift = true;
            a.Band = PostBand.On;
            a.PostFallBack = 0;
            Stats.DriftDraws++;
            if (a.Mood != Mood.Bored)
                SetMood(a, Mood.Bored, $"the objective has been quiet {(int)quietFor} s");
            return true;
        }
        a.PostDrift = false; // any ordinary draw ends a drift (a failed drift draw included)
        for (int step = 0; step < 3; step++)
        {
            // A deep (forward) post is only chosen within walking reach of the
            // objective, as chose them: further off the searched path
            // out doubled the stucks. The other bands draw from anywhere.
            bool drawn = band switch
            {
                PostBand.On => TryBandPost(a, ref s, PostBand.On, position, z, hop) || TryBandPost(a, ref s, PostBand.Off, position, z, hop) || inReach && TryDeepPost(a, ref s, DeepNear, 40f + 30f * a.P.Aggression),
                PostBand.Off => TryBandPost(a, ref s, PostBand.Off, position, z, hop) || inReach && TryDeepPost(a, ref s, DeepNear, 40f + 30f * a.P.Aggression) || TryBandPost(a, ref s, PostBand.On, position, z, hop),
                _ => inReach && TryDeepPost(a, ref s, DeepNear, 40f + 30f * a.P.Aggression) || TryBandPost(a, ref s, PostBand.Off, position, z, hop) || TryBandPost(a, ref s, PostBand.On, position, z, hop),
            };
            if (drawn)
            {
                a.Band = band;
                a.PostFallBack = 0;
                Stats.BandDraws[(int)band]++;
                return true;
            }
            band = BandOutward(band); // the band is full: try the next one out
        }
        return false;
    }

    // ---- the site attack clock (2026-11-24) -----------------------------
    // "No attacker seen or heard near the site" as one double per objective:
    // the last moment a team contact or heard gunfire (both already
    // event-driven, no new per-tick scan) lay within SiteAttackReach of it.

    /// <summary>[guess] Seconds of quiet before the on-objective band drifts forward (the plan's ~60 s).</summary>
    private float QuietDriftAfter => ByMatch(60f);
    /// <summary>[guess] The least bold defenders start their drift up to this much later.</summary>
    private float QuietDriftStagger => ByMatch(40f);
    /// <summary>[guess] Drift posts: this far out at least, to this far at most, along the ways in (the bold go further). Capped short of the spawn edge in the bench: a drifter 90 m out cannot be back inside a 20 s claim, and the defence lost two uplinks to it.</summary>
    private float QuietDriftNear => Scaled(30f);
    private float QuietDriftFar => Scaled(60f);
    /// <summary>[guess] A site plays the drift only with at least this many of its own defenders on it — the fortress phase (the whole team on one objective), which is when the 2010 defences drifted to the red line. Bench 2026-11-24: at 6 it also stripped A and B mid-match and the claims ran unmet (C opened at 119–360 s).</summary>
    private int QuietDriftMinDefenders => BySide(12);

    private double[] _siteAttackedAt = [];

    /// <summary>When the objective was last believed under attack (a contact or gunfire near it). 0: never in this match.</summary>
    internal double SiteAttackedAt(int site) => (uint)site < (uint)_siteAttackedAt.Length ? _siteAttackedAt[site] : 0;

    /// <summary>Whether the objective has been quiet long enough for its on-objective defenders to drift.</summary>
    private bool SiteQuiet(int site) => _sites.Length > 0 && _now - SiteAttackedAt(site) >= QuietDriftAfter;

    /// <summary>An enemy was just seen or heard by <paramref name="team"/> at a place: touch the clock of every objective <paramref name="team"/> owns that it is near. Only the owner's own knowledge of the enemy ends the quiet (2026-11-24): the attackers' contacts about the defenders — they hear our fire and place us near the objective — kept the first clock running, and so did our own fire from inside the quiet radius.</summary>
    private void NoteSiteEnemyKnown(byte team, Vector2 at)
    {
        for (int i = 0; i < _sites.Length; i++)
        {
            ref Site s = ref _sites[i];
            if (team == s.Owner && Vector2.DistanceSquared(at, s.Position) < FireAttackReach * FireAttackReach)
                _siteAttackedAt[i] = _now;
        }
    }

    /// <summary><paramref name="team"/> fired at a place: the enemy's business near an objective, which ends its quiet. Fire counts within <see cref="FireAttackReach"/> only: a picket fight 60–100 m out is the forward band holding, not an attack on the site [guess — the plan's quiet test is "no attacker within 60 m", but their fire heard far off kept the first clock running].</summary>
    private float FireAttackReach => Scaled(40f);

    private void NoteSiteFire(byte team, Vector2 at)
    {
        for (int i = 0; i < _sites.Length; i++)
        {
            ref Site s = ref _sites[i];
            if (team != s.Owner && Vector2.DistanceSquared(at, s.Position) < FireAttackReach * FireAttackReach)
                _siteAttackedAt[i] = _now;
        }
    }

    /// <summary>Whether the post this bot holds is overrun: an attacker is believed
    /// within <see cref="OverrunReach"/> of the post itself — its own belief
    /// (seen or freshly remembered) or its team's contacts (the callout: the
    /// sighting already went to the team). [guess at the reach]</summary>
    private float OverrunReach => Scaled(12f);

    /// <summary>
    /// [guess] Share of due re-draws that keep the post the bot already
    /// stands on, when it is still valid in its band (2026-11-24): the
    /// first version re-posted everyone every 6–18 s and the crowd spent its
    /// time walking between posts, not holding them. The rest of the shift
    /// habit is the sidesteps and the scans.
    /// </summary>
    private const float PostKeepChance = 0.65f;

    /// <summary>Which band a held post sits in, from its distance to the stand spot (the off band's outer reach is the bot's own, as drawn).</summary>
    private PostBand BandForPost(Agent a, bool deep, float distance) => deep ? PostBand.Forward
        : distance < OnPostReach ? PostBand.On
        : distance < OffPostOuterBase + OffPostOuterGain * (0.5f + 0.25f * Math.Clamp(a.P.Aggression, -2f, 2f)) ? PostBand.Off
        : PostBand.Forward;

    private bool PostOverrun(Agent a)
    {
        return BelievedEnemyNear(a, a.PostPoint, OverrunReach, 3f)
            || ContactNear(a.Team, a.PostPoint, OverrunReach, a.PostZ);
    }

    /// <summary>
    /// A post in the on or off band: around the stand spot (<see
    /// cref="OnPostReach"/>) or 5–25 m out facing a way in, always on ground
    /// the body can stand, no teammate's post within the band's spacing, and
    /// a straight walk out from the stand. False when nothing fitted.
    /// </summary>
    /// <summary>[guess] Concurrent on-objective posts one site holds (sized to a 5 m ring at 2.5 m spacing): past it the draw serves the next band, so the crowd wedging into the objective room — 1,257 Objective stuck recoveries in the first bench — has a number. Counted from the ring's real occupancy (2026-11-24): every teammate's post inside it, however its band label fell, not only the on band's.</summary>
    private const int OnPostCap = 8;

    /// <summary>
    /// 2026-11-24: whether a post spot can be walked to from where
    /// the bot stands — one budgeted route search, the deep posts' own
    /// pattern (<see cref="DeepWay"/>), at draw time and never per tick. The
    /// ring draws had only the stand spot's straight line and the
    /// objective's field as their way in; spots the field does not reach
    /// wedged the crowd (Objective stucks 158 → 572–706 with 566–703
    /// no-route steps, 2026-11-24's second bench). When the search budget is
    /// dry the draw is trusted rather than lost: a dry budget means other
    /// routing is queuing, and a postless defender is no defence. On success
    /// the route is kept as the bot's way out (its <c>Path</c>, as a deep
    /// post's is).
    /// </summary>
    private bool PostRoute(Agent a, Vector3 feet, Vector2 point, float z)
    {
        if (_pathBudget <= 0)
            return true; // [guess] a dry budget trusts the draw: better a spot the field may miss than no post at all
        _pathBudget--;
        Stats.PathRequests++;
        if (!MapFindPath(feet, new Vector3(point, z), a.Path, _options.MaxPathNodes, team: a.Team) || a.Path.Count == 0)
        {
            Stats.PathFailures++;
            a.Path.Clear();
            return false;
        }
        a.PathIndex = 0;
        a.PathGoal = point;
        return true;
    }

    private bool TryBandPost(Agent a, ref Site s, PostBand band, Vector2 position, float z, bool hop = false)
    {
        bool on = band == PostBand.On;
        // The cap counts the ring's real occupancy (2026-11-24):
        // any teammate's post inside it, however its band label fell — a
        // fallback draw or a drifted post holds the floor just the same. A
        // headcount of the on band alone let the same floor fill twice.
        if (on)
        {
            float ring = OnPostReach + 2f; // [guess] the ring's footprint, a little past its own reach
            int held = 0;
            foreach (Agent o in _agents)
                if (o != a && o.Alive && o.Team == a.Team && o.Site == a.Site
                    && o.HasPost && !o.PostDeep
                    && Vector2.DistanceSquared(o.PostPoint, s.Stand) < ring * ring)
                    held++;
            if (held >= OnPostCap)
                return false;
        }
        // The persona lean inside the band: the patient crowd the console
        // itself, the aggressive hold further off it; the off band's outer
        // reach and the forward band's depth do the same by aggression. No
        // post nearer the thing than its own reach: the body cannot stand
        // inside the console's collider, and hugging it wedged the crowd.
        float inner = on ? MathF.Max(Math.Clamp(1.2f + 0.4f * a.P.Patience, 0.8f, 2.4f), s.Radius + 0.5f) : OffPostInner;
        float outer = on ? OnPostReach : OffPostOuterBase + OffPostOuterGain * (0.5f + 0.25f * Math.Clamp(a.P.Aggression, -2f, 2f));
        if (inner >= outer)
            return false;
        float spacing = on ? OnPostSpacing : PostSpacing;
        // Mostly on the side the enemy comes from; the on band roams wider
        // (it is a crowd round the console, not a picket line).
        float toward = ThreatYaw(a.Team, a.Site, s.Stand);
        float spread = on ? 2.2f : 0.8f;
        // Among the valid candidates, the nearest to where the bot already
        // stands wins (2026-11-24): a re-post is a short shift, not a
        // trek across a crowded room — the first-valid pick sent bots
        // through the crowd and the crowd jammed. A hop under attack
        // excludes the spot it stands on: a fresh spot means a fresh spot.
        // 2026-11-24: the ring also stays off the console
        // collider itself (the inner bound is measured from the stand spot,
        // which is not always the thing) and off a live worker's stand spot.
        float collider = s.Radius + OnColliderClear;
        bool worked = s.Worker >= 0 && _now - s.WorkerAt < 0.6;
        Vector2 workerAt = default;
        if (worked)
            foreach (Agent o in _agents)
                if (o.Slot == s.Worker && o.Alive && o.EntityIndex >= 0)
                {
                    workerAt = PositionOf(o.EntityIndex);
                    break;
                }
        // The nearest candidates are kept — as many as the draw may buy
        // route checks for — and tried in distance order (
        // 2026-11-24): a spot with no route to it is rejected, the
        // next-nearest taken, the route kept as the way out.
        Span<(float Dist, Vector2 Point)> bests = stackalloc (float, Vector2)[PostRouteChecks];
        for (int i = 0; i < bests.Length; i++)
            bests[i] = (float.MaxValue, default);
        Vector2 by = PostBy(a, position); // near its friend's post, or a short shift from here
        for (int attempt = 0; attempt < 16; attempt++)
        {
            float yaw = toward + a.SimRng.Gaussian() * spread;
            float r = a.SimRng.Range(inner, outer);
            Vector2 candidate = s.Stand + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * r;
            if (hop && Vector2.DistanceSquared(candidate, position) < 1f)
                continue;
            if (Vector2.DistanceSquared(candidate, s.Position) < collider * collider)
                continue;
            if (worked && Vector2.DistanceSquared(candidate, workerAt) < WorkerStandSpacing * WorkerStandSpacing)
                continue;
            if (!MapStandable(new Vector3(candidate, s.StandZ), team: a.Team) || PostTaken(a, candidate, spacing))
                continue;
            // In plain sight of it and a straight walk out from it, so the way there is: to it, then out.
            if (!MapClearPath(new Vector3(s.Stand, s.StandZ), new Vector3(candidate, s.StandZ), team: a.Team))
                continue;
            // Route checks in distance order, unless a marksman wants long sight over the lane.
            float score = a.Gear?.Kit.Role == KitRole.Marksman && !on
                ? Vector2.DistanceSquared(candidate, by) / MathF.Max(0.25f, OverwatchSpotScore(a, new Vector3(candidate, s.StandZ), s.Position))
                : Vector2.DistanceSquared(candidate, by) / (1f + (!on ? ConcealmentSpotBonus(a, new Vector3(candidate, s.StandZ), yaw) : 0f));
            for (int k = 0; k < bests.Length; k++)
            {
                if (score < bests[k].Dist)
                    (bests[k], score, candidate) = ((score, candidate), bests[k].Dist, bests[k].Point);
            }
        }
        // Route checks in distance order (2026-11-24): a post spot
        // is drawn only when a route reaches it from where the bot stands.
        for (int k = 0; k < bests.Length; k++)
        {
            if (bests[k].Dist == float.MaxValue)
                return false;
            if (!PostRoute(a, new Vector3(position, z), bests[k].Point, s.StandZ))
                continue;
            a.PostPoint = bests[k].Point;
            a.PostLook = ThreatYaw(a.Team, a.Site, bests[k].Point);
            a.HasPost = true;
            a.PostDeep = false;
            a.PostZ = s.StandZ;
            a.PeekUntil = 0; // a fresh spot ends a peek that was still stepping out
            return true;
        }
        return false;
    }

    /// <summary>A deep post: 25 to 40 + 30 × Aggression m along one of the enemy's routes in, facing out along it. False when there are no routes or no free spot.</summary>
    private bool TryDeepPost(Agent a, ref Site s, float near, float far) => PickDeepPost(a, ref s, near, far);

    /// <summary>
    /// [guess] Suppression at or above this kills the peek: a rattled player
    /// keeps behind the post, it does not lean out (2026-11-24).
    /// The pinned threshold itself, so cover stays cover.
    /// </summary>
    private const float PeekSuppression = SuppressionPinned;

    /// <summary>
    /// (2026-11-24, from a withdrawn design the manager held):
    /// while holding a post under believed attack, a step toward the believed
    /// attacker to gain a sight line to it. Idle was staring at a way in the
    /// attacker stands behind — the bots already know where the threat lies;
    /// the peek is how they go and look, and seeing it is the Engage they
    /// already take. Gated: one peek in a while; never while pinned by fire;
    /// the step must be walkable out and back, must see the believed spot,
    /// and must gain the line (none from the post now, or a real step closer
    /// along the one there is); never off the bot's band — a deep post is out
    /// along a route, its threat ahead, so its edge is not measured. The post
    /// is kept: the peek steps out and the post walk-back has it. False when
    /// nothing peeked; the cadence advances either way, so a refused peek is
    /// not retried a tick later.
    /// </summary>
    private bool TryPeek(Agent a, ref Site s, Vector2 position, float z)
    {
        if (_now < a.NextPeekAt)
            return false;
        a.NextPeekAt = _now + a.SimRng.Range(PeekEvery, PeekEveryMax); // [guess] drawn whether it peeks or not
        if (a.Suppression >= PeekSuppression)
            return false;
        // A body pressed by the crowd does not step out: the give-way is
        // already pushing it, and a peek's step and walk-back through a full
        // ring churned the Objective stucks in the C crush (measured,
        // merge, 2026-11-24). [guess at the push that means crowded]
        if (a.Space.Length() >= 0.5f)
            return false;
        if (!ThreatPoint(a, position, s.Position, AttackReach, z, out Vector2 threat, out float threatZ))
            return false;
        float toThreat = Vector2.Distance(position, threat);
        if (toThreat < 1f)
            return false;
        // The step is toward the believed spot, straight or leaning — a
        // person leans around a doorframe, they do not walk into the wall
        // the threat stands behind. The straight step first, then a lean to
        // either side; the first that gains the line wins. [guess at the
        // lean] (The merge's first cut stepped straight only: on darien the
        // believed spot is nearly always behind an edge off that line, the
        // gate refused nearly every draw, and idle barely moved — 66% on
        // seed 1 with fighting 14%.)
        float yaw0 = MathF.Atan2(threat.Y - position.Y, threat.X - position.X);
        Span<float> leans = [0f, 0.6f, -0.6f]; // [guess] about 35°
        for (int k = 0; k < leans.Length; k++)
        {
            Vector2 dir = new(MathF.Cos(yaw0 + leans[k]), MathF.Sin(yaw0 + leans[k]));
            Vector2 step = position + dir * a.SimRng.Range(PeekNear, PeekFar);
            if (!MapStandable(new Vector3(step, z), team: a.Team)
                || !MapClearPath(new Vector3(position, z), new Vector3(step, z), team: a.Team))
                continue;
            if (!MapClearPath(new Vector3(step, z), new Vector3(threat, threatZ), team: a.Team))
                continue;
            // The gain: no line from the post now, or the step closes on the
            // believed spot by a real margin along the line there is.
            bool lineNow = MapClearPath(new Vector3(position, z), new Vector3(threat, threatZ), team: a.Team);
            if (lineNow && Vector2.Distance(step, threat) > toThreat - 1.5f) // [guess] a peek worth taking closes on the spot
                continue;
            // Never off the bot's band: the on and off rings have an edge the
            // peek stays inside (a deep post is out along a route; the threat
            // is ahead of it).
            if (!a.PostDeep)
            {
                float edge = a.Band == PostBand.On ? OnPostReach + 0.5f
                    : OffPostOuterBase + OffPostOuterGain * (0.5f + 0.25f * Math.Clamp(a.P.Aggression, -2f, 2f)) + 0.5f;
                if (Vector2.DistanceSquared(step, s.Stand) > edge * edge)
                    continue;
            }
            a.PeekAt = step;
            a.PeekUntil = _now + a.SimRng.Range(PeekHold, PeekHoldMax); // [guess]
            return true;
        }
        return false;
    }

    /// <summary>[guess] How near the objective (walking) a defender must be to choose a deep post.</summary>
    private float DeepChooseWalk => Scaled(80f);

    /// <summary>A deep post where no whole route exists (an objective the
    /// mesh cannot route round — Sabotage's data centres): straight out from
    /// the stand toward where the enemy comes from, on the objective's own
    /// field, same distance span and checks (2026-11-24 — without it the
    /// quiet drift and the forward band could never post at such an
    /// objective, and a 7-minute quiet spell at C drifted nobody).</summary>
    private bool PickOpenDeepPost(Agent a, ref Site s, float near, float far)
    {
        Vector2[] approaches = Approaches(a.Team, a.Site); // raw spawn points when no route was found
        if (approaches.Length == 0)
            return false;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            Vector2 to = approaches[a.SimRng.NextInt(approaches.Length)] - s.Stand;
            if (to.LengthSquared() < 1f)
                continue;
            Vector2 dir = Vector2.Normalize(to);
            float want = a.SimRng.Range(near, far);
            Vector2 candidate = s.Stand + dir * want;
            if (!MapStandable(new Vector3(candidate, s.StandZ), team: a.Team) || PostTaken(a, candidate)
                || !MapClearPath(new Vector3(s.Stand, s.StandZ), new Vector3(candidate, s.StandZ), team: a.Team))
                continue;
            a.PostPoint = candidate;
            a.PostLook = MathF.Atan2(dir.Y, dir.X);
            a.HasPost = true;
            a.PostDeep = true;
            a.PostZ = s.StandZ;
            a.Path.Clear();
            return true;
        }
        return false;
    }

    /// <summary>A deep post: a spot beside one of the enemy's routes in,
    /// <paramref name="near"/> to <paramref name="far"/> m along it from the
    /// objective [guess at the span], facing out along the route. A route the
    /// walk runs out of before <paramref name="near"/> is still taken at its
    /// end when the quiet drift rides it toward the attackers' spawn edge
    /// . False when there are no routes or no free spot.</summary>
    private bool PickDeepPost(Agent a, ref Site s, float near, float far)
    {
        Vector3[][] routes = ApproachRoutes(a.Team, a.Site);
        if (routes.Length == 0)
            return PickOpenDeepPost(a, ref s, near, far);
        if (CompanyAtSite(a) is { HasPost: true, PostDeep: true } friend && PostBeside(a, friend))
            return true;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            int ri = a.SimRng.NextInt(routes.Length);
            Vector3[] route = routes[ri];
            float want = a.SimRng.Range(near, far);
            // Walk out along the route to that distance.
            float walked = 0;
            int k = 0;
            Vector2 at = Flat(route[0]);
            Vector2 heading = default;
            for (; k + 1 < route.Length; k++)
            {
                Vector2 b = Flat(route[k + 1]);
                float leg = Vector2.Distance(at, b);
                if (leg > 1e-3f)
                    heading = (b - at) / leg;
                if (walked + leg >= want)
                {
                    at += heading * (want - walked);
                    walked = want;
                    break;
                }
                walked += leg;
                at = b;
            }
            if (walked < DeepNear || Vector2.DistanceSquared(at, s.Stand) < BySite(s, 20f) * BySite(s, 20f))
                continue;
            float z = route[Math.Min(k + 1, route.Length - 1)].Z;
            Vector2 side = new(-heading.Y, heading.X);
            Vector2 candidate = at + side * a.SimRng.Gaussian() * 2.5f;
            if (!MapStandable(new Vector3(candidate, z), team: a.Team) || PostTaken(a, candidate)
                || !MapClearPath(new Vector3(at, z), new Vector3(candidate, z), team: a.Team))
                continue;
            a.PostPoint = candidate;
            a.PostLook = MathF.Atan2(heading.Y, heading.X);
            a.HasPost = true;
            a.PostDeep = true;
            a.PostZ = z;
            a.Path.Clear(); // the way out is searched when it sets off (Post)
            return true;
        }
        return false;
    }
}
