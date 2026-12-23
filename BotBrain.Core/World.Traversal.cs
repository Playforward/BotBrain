using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// One agent's ladders, vaults, swimming and canopy: what it is on, where it means to land, when it may press again.
/// </summary>
internal sealed class TraversalMind
{
    // Canopy.
    public bool Chuting;
    public Vector2 ChuteFrom;
    public bool HasLz;
    public Vector3 Lz;
    public float LzScore;
    public double LzReviewAt;
    public int LzPicks;
    // Ladder.
    public bool OnLadder;
    public int LadderLink = -1;
    public bool ClimbUp = true;
    public double MountedAt;
    public int ApproachLink = -1;
    public bool ApproachUp = true;
    public double WaitSince;
    public double AvoidUntil;
    public double BailUntil;
    public bool CoverAfterBail;
    // Vault.
    public double VaultCooldownUntil, VaultPressUntil, VaultBusyUntil, HesitateSince;
    // Swimming.
    public bool Swimming;
    public Vector3 Shore;
    public double ShoreReviewAt;
    public bool ShoreEscape;
}

/// <summary>
/// Vertical and non-walk traversal: four persona-aware
/// controllers on top of the ordinary goals.
/// <list type="bullet">
/// <item><b>Canopy</b> (<see cref="RunParachute"/>): under a chute (<see cref="EntityFlags.Parachuting"/>),
/// a landing zone within the glide footprint, picked once per drop for safety (the team's
/// enemy flow, known enemies' sightlines, hard cover beside it) and the role's fit, steered
/// to, and in the last seconds a turn toward where the enemy is likely to be.</item>
/// <item><b>Ladders</b> (<see cref="RunLadder"/>): a route that climbs (a <see cref="NavMap.LadderArea"/>
/// link) is queued for, mounted, climbed and left at the far end; hit low on it or badly hurt, the
/// bot lets go and makes for cover.</item>
/// <item><b>Vaults</b> (<see cref="ConsiderVault"/>): a route over low cover (<see cref="NavMap.VaultArea"/>)
/// presses <c>vault</c> at the wall; the cautious hold behind it a moment when the far side is hot.</item>
/// <item><b>Swimming</b> (<see cref="RunSwim"/>): no gun, no crouch or sprint in the water; shot at, it
/// makes for the nearest shore away from the shooter.</item>
/// </list>
/// Routes weigh the areas by <see cref="TraversalTuning"/> (and leave vaults out for a game without
/// the action) through the world's nav overlay, so the map's shared mesh is never changed.
/// </summary>
public sealed partial class World
{
    private MoveSpec _moveSpec = new();
    private TraversalTuning TraversalT => _tuning.Traversal;
    private bool _hasLadders, _hasVaults, _hasSwim;
    private TraversalLink[] _ladderLinks = [];
    private double _traversalRecordAt;

    /// <summary>Whether the game lets a bot vault (manifest action "vault").</summary>
    internal bool HasVaultBit => _bitVault != 0;

    /// <summary>
    /// Reads the map's typed areas and sets this world's route costs and gates:
    /// the tuning's costs, no vault links for a game without the action, ladders
    /// or swimming off when the tuning says so. Only a world whose costs or gates
    /// differ from the map's own gets an overlay filter.
    /// </summary>
    private void InitTraversal(MoveSpec move)
    {
        _moveSpec = move;
        if (_map.Nav is not { } nav)
            return;
        _hasLadders = nav.HasArea(NavMap.LadderArea);
        _hasVaults = nav.HasArea(NavMap.VaultArea);
        _hasSwim = nav.HasArea(NavMap.SwimArea);
        _ladderLinks = _hasLadders ? [.. nav.Links(NavMap.LadderArea)] : [];
        RecordTraversalLinks();
        TraversalTuning t = TraversalT;
        ulong excluded = 0;
        if (_bitVault == 0)
            excluded |= NavTraversal.Bit(NavMap.VaultArea);
        if (!t.AllowLadders)
            excluded |= NavTraversal.Bit(NavMap.LadderArea);
        if (!t.AllowSwimming)
            excluded |= NavTraversal.Bit(NavMap.SwimArea);
        NavTraversal traversal = new(t.DropCost, t.JumpCost, t.LadderCost, t.VaultCost, t.SwimCost, excluded);
        // An excluded area the map does not have changes nothing: keep the map's own filter where it can be kept.
        if (!_hasVaults)
            excluded &= ~NavTraversal.Bit(NavMap.VaultArea);
        if (!_hasLadders)
            excluded &= ~NavTraversal.Bit(NavMap.LadderArea);
        if (!_hasSwim)
            excluded &= ~NavTraversal.Bit(NavMap.SwimArea);
        traversal = new NavTraversal(t.DropCost, t.JumpCost, t.LadderCost, t.VaultCost, t.SwimCost, excluded);
        if (traversal.IsDefault)
            return;
        _navOverlay ??= new NavOverlay(_map);
        _navOverlay.SetTraversal(traversal);
    }

    /// <summary>Whether an agent is in the air under a canopy or on a ladder: it makes no new decisions until it is down or off.</summary>
    internal bool InTransit(Agent a) =>
        a.EntityIndex >= 0 && (_entities[a.EntityIndex].Flags & (EntityFlags.Parachuting | EntityFlags.Climbing)) != 0;

    /// <summary>
    /// Before the goal's skill: under a canopy or on a ladder, the traversal owns
    /// the stick and the goal waits (returns true). Also notices a landing and
    /// getting off a ladder.
    /// </summary>
    internal bool RunTraversal(Agent a, ref EntityRecord me, Vector2 position, float dt)
    {
        TraversalMind m = a.Traversal;
        bool chute = (me.Flags & EntityFlags.Parachuting) != 0;
        bool climbing = (me.Flags & EntityFlags.Climbing) != 0;
        if (m.Chuting && !chute)
            Landed(a, m, position);
        if (m.OnLadder && !climbing)
        {
            m.OnLadder = false;
            m.LadderLink = m.ApproachLink = -1;
        }
        if (m.CoverAfterBail && !climbing && !chute)
        {
            m.CoverAfterBail = false;
            if (a.LastAttacker != 0 && _entityIndex.TryGetValue(a.LastAttacker, out int shooter))
            {
                Vector3 from = new(PositionOf(shooter), _entities[shooter].Z + EyeHeight);
                if (TakeCoverFrom(a, from, a.LastAttacker))
                    SetGoal(a, Goal.Cover);
            }
        }
        if (chute)
        {
            RunParachute(a, ref me, position, dt);
            return true;
        }
        if (climbing)
        {
            RunLadder(a, ref me, position);
            return true;
        }
        return false;
    }

    /// <summary>After the goal's skill and every other pass: the ladder queue and mount, the vault press, and the swimmer's limits.</summary>
    internal void TraversalPostPass(Agent a, ref EntityRecord me, Vector2 position)
    {
        RunMoves(a, ref me, position); // World.Moves.cs
        if (_map.Nav is not { } nav)
            return;
        Vector3 feet = new(position, me.Z);
        if (_hasLadders)
            ApproachLadder(a, nav, feet, position);
        if (_hasVaults && _bitVault != 0)
            ConsiderVault(a, nav, feet, position);
        RunSwim(a, ref me, nav, feet, position);
    }

    // ---- Canopy ----

    /// <summary>Under a canopy: picks a landing zone within reach, steers to it, and turns to the likely threat before touchdown.</summary>
    private void RunParachute(Agent a, ref EntityRecord me, Vector2 position, float dt)
    {
        TraversalMind m = a.Traversal;
        TraversalTuning t = TraversalT;
        if (!m.Chuting)
        {
            m.Chuting = true;
            m.ChuteFrom = position;
            m.HasLz = false;
            m.LzPicks = 0;
        }
        Vector3 feet = new(position, me.Z);
        float landZ = _map.LandingUnder(feet, out float under, out _) ? under : me.Z - 40f;
        float altitude = MathF.Max(0f, me.Z - landZ);
        float descent = _moveSpec.ParachuteDescentMS > 0 ? _moveSpec.ParachuteDescentMS : me.Vz < -0.5f ? -me.Vz : t.FallbackDescentMS;
        float glide = _moveSpec.ParachuteGlideMS > 0 ? _moveSpec.ParachuteGlideMS : descent * t.FallbackGlideRatio;
        float timeLeft = altitude / MathF.Max(0.5f, descent);
        float reach = glide * timeLeft;

        if (!m.HasLz)
            PickLandingZone(a, position, me.Z, reach);
        else if (_now >= m.LzReviewAt)
        {
            m.LzReviewAt = _now + t.LzReviewS;
            float now = ScoreLandingZone(a, m.Lz, position, me.Z, LandingAnchor(a, position, out float anchorZ), anchorZ);
            if (now < m.LzScore - t.LzCompromisedDrop || Vector2.Distance(position, Flat(m.Lz)) > reach + 2f)
                PickLandingZone(a, position, me.Z, reach);
        }

        Vector2 to = Flat(m.Lz) - position;
        float distance = to.Length();
        if (distance > 0.3f)
        {
            float needed = distance / MathF.Max(0.3f, timeLeft);
            a.Intent.Move = to / distance;
            a.Intent.Speed = Math.Clamp(needed / MathF.Max(0.5f, glide), 0.2f, 1f);
        }
        // Eyes: where it is going, and before touchdown where the enemy is likely to be, turned in
        // time to be facing it for the last LandReadyS (the turn takes as long as its hands make it).
        Vector3 look = new(m.Lz.X, m.Lz.Y, m.Lz.Z + 1f);
        if (timeLeft <= t.LandReadyS + 2.5f && ReadyLook(a, m, me.Z, position, t) is { } ready)
        {
            Vector2 toReady = Flat(ready) - position;
            float error = toReady.LengthSquared() > 1e-4f ? MathF.Abs(WrapAngle(MathF.Atan2(toReady.Y, toReady.X) - me.Yaw)) : 0f;
            float turn = error / MathF.Max(0.5f, a.P.Sensitivity * _maxTurn) + 0.25f;
            if (timeLeft <= t.LandReadyS + turn)
                look = ready;
        }
        a.Intent.HasLook = true;
        a.Intent.LookPoint = look;
        a.StuckReference = position;
        a.StuckCheckAt = _now + 1;
    }

    /// <summary>Where to face on touching down at the landing zone: the team's enemy flow from there, else the nearest known enemy, else the objective; null for nowhere in particular.</summary>
    private Vector3? ReadyLook(Agent a, TraversalMind m, float z, Vector2 position, TraversalTuning t)
    {
        Vector3 eye = new(m.Lz.X, m.Lz.Y, m.Lz.Z + EyeHeight);
        if (FlowBearing(a.Team, eye, 5f, 90f, out float yaw, out _))
            return LookAlong(Flat(m.Lz), z, yaw, 0f);
        if (NearestContact(a.Team, Flat(m.Lz), t.LzEnemyRangeM) is { } enemy)
            return new Vector3(enemy, m.Lz.Z + EyeHeight); // behind cover the flow is out of sight: the enemy last known is still the way to face
        if (LandingAnchor(a, position, out float az) is { } anchor && Vector2.DistanceSquared(anchor, Flat(m.Lz)) > 4f)
            return new Vector3(anchor, az + EyeHeight);
        return null;
    }

    /// <summary>Where the nearest enemy the team knows of was, within <paramref name="range"/> of a point.</summary>
    private Vector2? NearestContact(byte team, Vector2 at, float range)
    {
        float best = range * range;
        Vector2? found = null;
        foreach (Contact c in _contacts)
        {
            if (c.Team != team)
                continue;
            float d = Vector2.DistanceSquared(c.Position, at);
            if (d < best)
            {
                best = d;
                found = c.Position;
            }
        }
        return found;
    }

    private void Landed(Agent a, TraversalMind m, Vector2 position)
    {
        m.Chuting = false;
        m.HasLz = false;
        Stats.ParachuteLandings++;
        Stats.ParachuteSteeredM += Vector2.Distance(m.ChuteFrom, position);
        a.NeedsDecision = true;
        a.StuckReference = position;
        a.StuckCheckAt = _now + 1;
    }

    /// <summary>
    /// Where a drop is for: the agent's objective, else the nearest objective its side
    /// has business at, else its squad on the ground; null for none (it lands where it can).
    /// </summary>
    private Vector2? LandingAnchor(Agent a, Vector2 position, out float z)
    {
        z = 0;
        if ((uint)a.Site < (uint)_sites.Length)
        {
            z = _sites[a.Site].StandZ;
            return _sites[a.Site].Stand;
        }
        float best = float.MaxValue;
        Vector2? anchor = null;
        for (int i = 0; i < _sites.Length; i++)
        {
            if (_sites[i].Locked || StanceOf(i, a.Team) is Stance.Done or Stance.Calm)
                continue;
            float d = Vector2.DistanceSquared(position, _sites[i].Stand);
            if (d < best)
            {
                best = d;
                anchor = _sites[i].Stand;
                z = _sites[i].StandZ;
            }
        }
        if (anchor is not null)
            return anchor;
        Vector2 sum = default;
        float sumZ = 0;
        int mates = 0;
        foreach (Agent o in _agents)
        {
            if (o == a || o.Team != a.Team || !o.Alive || o.EntityIndex < 0 || o.Squad != a.Squad
                || (_entities[o.EntityIndex].Flags & EntityFlags.Parachuting) != 0)
                continue;
            sum += PositionOf(o.EntityIndex);
            sumZ += _entities[o.EntityIndex].Z;
            mates++;
        }
        if (mates == 0)
            return null;
        z = sumZ / mates;
        return sum / mates;
    }

    private enum LandingRole : byte { Default, Rusher, Marksman, Support }

    private static LandingRole RoleForLanding(Agent a)
    {
        KitRole? kit = a.Gear is { Kit: { } k } ? k.Role : null;
        if (kit == KitRole.Marksman || a.P.Archetype == PlayArchetype.Camper)
            return LandingRole.Marksman;
        if (kit is KitRole.Breacher or KitRole.Brawler || a.P.Archetype is PlayArchetype.Rusher or PlayArchetype.Breacher)
            return LandingRole.Rusher;
        if (kit == KitRole.Supporter || a.P.Archetype == PlayArchetype.Medic)
            return LandingRole.Support;
        return LandingRole.Default;
    }

    /// <summary>Samples the glide footprint (and the role's ring round the objective inside it) and keeps the best landing zone.</summary>
    private void PickLandingZone(Agent a, Vector2 position, float z, float reach)
    {
        TraversalMind m = a.Traversal;
        Vector2? anchor = LandingAnchor(a, position, out float anchorZ);
        List<Vector2> candidates = [position];
        float r = MathF.Max(0f, reach * 0.95f);
        // A per-bot turn of the sample rings, so a stick of twelve does not pick one metre (keyed draw: no stream moves).
        float spin = PersonaHash.Float(a.P.Seed, "lz_spin" + m.LzPicks, 0f, MathF.Tau);
        foreach (float f in (ReadOnlySpan<float>)[0.33f, 0.66f, 1f])
            for (int k = 0; k < 12; k++)
            {
                float yaw = spin + k * MathF.Tau / 12f;
                candidates.Add(position + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * r * f);
            }
        if (anchor is { } at)
        {
            (float lo, float hi) = BandFor(RoleForLanding(a));
            foreach (float ring in (ReadOnlySpan<float>)[lo, (lo + hi) / 2, hi])
                for (int k = 0; k < 8; k++)
                {
                    float yaw = spin + k * MathF.Tau / 8f;
                    Vector2 p = at + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * ring;
                    if (Vector2.Distance(p, position) <= r)
                        candidates.Add(p);
                }
        }
        float best = float.MinValue;
        Vector3 bestAt = new(position, z - 10f);
        foreach (Vector2 c in candidates)
        {
            if (!_map.LandingUnder(new Vector3(c, z), out float floorZ, out _) || floorZ > z - 1f)
                continue;
            Vector3 lz = new(c, floorZ);
            if (!MapStandable(lz, team: a.Team))
                continue;
            float score = ScoreLandingZone(a, lz, position, z, anchor, anchorZ);
            if (score > best)
            {
                best = score;
                bestAt = lz;
            }
        }
        if (best == float.MinValue && _map.LandingUnder(new Vector3(position, z), out float straightDown, out _))
            bestAt = new Vector3(position, straightDown);
        m.Lz = bestAt;
        m.LzScore = best == float.MinValue ? 0f : best;
        m.HasLz = true;
        m.LzPicks++;
        m.LzReviewAt = _now + TraversalT.LzReviewS;
    }

    private (float Lo, float Hi) BandFor(LandingRole role)
    {
        TraversalTuning t = TraversalT;
        return role switch
        {
            LandingRole.Rusher => (t.RusherLandMinM, t.RusherLandMaxM),
            LandingRole.Marksman => (t.MarksmanLandMinM, t.MarksmanLandMaxM),
            _ => (t.DefaultLandMinM, t.DefaultLandMaxM),
        };
    }

    /// <summary>
    /// How good a landing zone is (higher better): minus the team's enemy-flow heat there,
    /// minus each known enemy within range that sees it, plus hard cover beside it, minus the
    /// role's misfit (its distance band round the objective; a marksman likes height, a support
    /// its mates), minus a little per metre of steering.
    /// </summary>
    private float ScoreLandingZone(Agent a, Vector3 lz, Vector2 from, float z, Vector2? anchor, float anchorZ)
    {
        TraversalTuning t = TraversalT;
        Vector2 at = Flat(lz);
        float heat = FlowHeat(a.Team, at, lz.Z);
        float score = -t.LzHeatWeight * heat / (1f + heat);
        Vector3 chest = new(lz.X, lz.Y, lz.Z + ChestHeight);
        Vector3? threat = null;
        float nearestThreat = float.MaxValue;
        int counted = 0;
        foreach (Contact c in _contacts)
        {
            if (c.Team != a.Team || counted >= 6)
                continue;
            float d = Vector2.Distance(c.Position, at);
            if (d > t.LzEnemyRangeM)
                continue;
            counted++;
            Vector3 eye = new(c.Position, _map.GroundAt(c.Position) + EyeHeight);
            if (MapSnapToFloor(new Vector3(c.Position, lz.Z), out Vector3 floor))
                eye = new Vector3(floor.X, floor.Y, floor.Z + EyeHeight);
            if (MapLineOfSight(eye, chest))
                score -= t.LzSeenWeight;
            if (d < nearestThreat)
            {
                nearestThreat = d;
                threat = eye;
            }
        }
        if (threat is null && FlowBearing(a.Team, new Vector3(at, lz.Z + EyeHeight), 5f, 90f, out float yaw, out _))
            threat = new Vector3(at + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * 40f, lz.Z + EyeHeight);
        if (threat is { } from3 && HasCoverNear(lz, from3, t.LzCoverRadiusM))
            score += t.LzCoverBonus;
        if (anchor is { } target)
        {
            LandingRole role = RoleForLanding(a);
            (float lo, float hi) = BandFor(role);
            float d = Vector2.Distance(at, target);
            float misfit = d < lo ? lo - d : d > hi ? d - hi : 0f;
            score -= t.LzRoleWeight * misfit / 10f;
            if (role == LandingRole.Marksman)
                score += t.LzRoleWeight * Math.Clamp((lz.Z - anchorZ) * 0.1f, 0f, 1f);
        }
        if (RoleForLanding(a) == LandingRole.Support)
        {
            float nearestMate = float.MaxValue;
            foreach (Agent o in _agents)
                if (o != a && o.Team == a.Team && o.Alive && o.EntityIndex >= 0 && (_entities[o.EntityIndex].Flags & EntityFlags.Parachuting) == 0)
                    nearestMate = MathF.Min(nearestMate, Vector2.Distance(PositionOf(o.EntityIndex), at));
            if (nearestMate < float.MaxValue)
                score -= t.LzMatesWeight * MathF.Max(0f, nearestMate - 15f) / 15f;
        }
        score -= t.LzSteerCostPerM * Vector2.Distance(from, at);
        return score;
    }

    /// <summary>Whether a spot within <paramref name="radius"/> of a landing zone stands out of <paramref name="threat"/>'s sight at chest height.</summary>
    private bool HasCoverNear(Vector3 lz, Vector3 threat, float radius)
    {
        Vector2 at = Flat(lz);
        Vector2 away = at - Flat(threat);
        float baseYaw = away.LengthSquared() > 1e-4f ? MathF.Atan2(away.Y, away.X) : 0f;
        foreach (float ring in (ReadOnlySpan<float>)[radius * 0.4f, radius])
            for (int k = 0; k < 8; k++)
            {
                float yaw = baseYaw + k * MathF.Tau / 8f;
                Vector3 q = new(at + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * ring, lz.Z);
                if (!MapSnapToFloor(q, out Vector3 floor) || MathF.Abs(floor.Z - lz.Z) > 1.5f)
                    continue;
                if (!MapLineOfSight(threat, new Vector3(floor.X, floor.Y, floor.Z + ChestHeight)))
                    return true;
            }
        return false;
    }

    // ---- Ladders ----

    /// <summary>The ladder link a climber at <paramref name="feet"/> is on: within a metre of its line and between its ends' heights.</summary>
    private int LadderNear(Vector3 feet)
    {
        int best = -1;
        float bestD = 1.5f * 1.5f;
        foreach (TraversalLink l in _ladderLinks)
        {
            float lo = MathF.Min(l.Start.Z, l.End.Z) - 0.6f, hi = MathF.Max(l.Start.Z, l.End.Z) + 0.6f;
            if (feet.Z < lo || feet.Z > hi)
                continue;
            float d = MathF.Min(Vector2.DistanceSquared(Flat(l.Start), Flat(feet)), Vector2.DistanceSquared(Flat(l.End), Flat(feet)));
            if (d < bestD)
            {
                bestD = d;
                best = l.Index;
            }
        }
        return best;
    }

    /// <summary>
    /// Whether the agent's route goes over <paramref name="link"/>: its steer point or one of its
    /// next corners at the link's far end, or, steering at its near end along a flow field, the
    /// far end nearer the target by the field than the near end (a flow field aims at a link's
    /// start until the last step, so the steer point alone says it late).
    /// </summary>
    private static bool RouteUses(Agent a, TraversalLink link)
    {
        Vector2 end = Flat(link.End);
        if (a.HasSteer && Vector2.DistanceSquared(a.Steer, end) < 1.5f * 1.5f && Vector2.DistanceSquared(a.Steer, Flat(link.Start)) > 0.04f)
            return true;
        if (a.Flow is { } flow && a.HasSteer && Vector2.DistanceSquared(a.Steer, Flat(link.Start)) < 2f * 2f)
        {
            float near = flow.DistanceFrom(link.Start), far = flow.DistanceFrom(link.End);
            if (float.IsFinite(far) && far < near - 0.5f)
                return true;
        }
        int from = Math.Max(0, a.PathIndex - 1), to = Math.Min(a.Path.Count - 1, a.PathIndex + 3);
        for (int k = from; k <= to; k++)
            if (Vector3.DistanceSquared(a.Path[k], link.End) < 1.5f * 1.5f)
                return true;
        return false;
    }

    /// <summary>On a ladder: up or down at the stick, facing the rungs, no gun; shot low on it or badly hurt, it lets go.</summary>
    private void RunLadder(Agent a, ref EntityRecord me, Vector2 position)
    {
        TraversalMind m = a.Traversal;
        TraversalTuning t = TraversalT;
        Vector3 feet = new(position, me.Z);
        if (!m.OnLadder)
        {
            m.OnLadder = true;
            m.MountedAt = _now;
            m.LadderLink = m.ApproachLink >= 0 ? m.ApproachLink : LadderNear(feet);
            m.ClimbUp = m.ApproachLink >= 0 ? m.ApproachUp : ClimbsUp(a, me.Z);
            Stats.LadderClimbs++;
        }
        a.StuckReference = position;
        a.StuckCheckAt = _now + 1;
        if (m.LadderLink < 0 || _map.Nav is not { } nav)
        {
            // A ladder the map does not have: carry on the way the stick was going.
            a.Intent.Move = new Vector2(MathF.Cos(me.Yaw), MathF.Sin(me.Yaw)) * (m.ClimbUp ? 1f : -1f);
            a.Intent.Speed = 1f;
            return;
        }
        TraversalLink link = nav.Link(m.LadderLink);
        Vector3 low = link.Up ? link.Start : link.End, high = link.Up ? link.End : link.Start;
        Vector2 across = Flat(high) - Flat(low);
        Vector2 facing = across.LengthSquared() > 0.01f ? Vector2.Normalize(across) : new Vector2(MathF.Cos(me.Yaw), MathF.Sin(me.Yaw));

        // Shot on the rungs: low enough to drop, or hurt enough that climbing on is dying slowly.
        if (_now >= m.BailUntil && a.LastAttackedAt > m.MountedAt && _now - a.LastAttackedAt < 0.6)
        {
            float health = me.Health == 255 ? 1f : me.Health / 254f;
            if (me.Z - low.Z < t.LadderBailNearFootM || health < t.LadderBailHealth)
            {
                m.BailUntil = _now + t.LadderBailCooldownS;
                m.CoverAfterBail = true;
                Stats.LadderBails++;
                if (_bitJump != 0)
                    a.JumpUntil = _now + 0.15;
                m.ClimbUp = false;
            }
        }
        if (_now < a.JumpUntil && _bitJump != 0)
        {
            a.Intent.Jump = true;
            a.Intent.Move = -facing;
            a.Intent.Speed = 1f;
            return;
        }
        // The stick: forward is up the rungs, back is down; the body turns to them.
        Vector2 forward = new(MathF.Cos(me.Yaw), MathF.Sin(me.Yaw));
        a.Intent.Move = forward * (m.ClimbUp ? 1f : -1f);
        a.Intent.Speed = 1f;
        a.Intent.HasLook = true;
        a.Intent.LookPoint = new Vector3(Flat(low) + facing * 1.5f, me.Z + (m.ClimbUp ? EyeHeight + 1.2f : EyeHeight - 0.8f));
    }

    /// <summary>Which way a bot found on a ladder means to go: toward its route's next corners, else up.</summary>
    private static bool ClimbsUp(Agent a, float z)
    {
        int from = Math.Max(0, a.PathIndex), to = Math.Min(a.Path.Count - 1, a.PathIndex + 3);
        for (int k = from; k <= to; k++)
        {
            if (a.Path[k].Z > z + 1f)
                return true;
            if (a.Path[k].Z < z - 1f)
                return false;
        }
        return true;
    }

    /// <summary>
    /// A route about to climb: waits its turn at a busy ladder (one climber each way at once,
    /// a second only 2.2 m behind the first [guess]), gives it up after a few seconds, and at
    /// the foot faces the rungs and pushes on (pressing <c>climb</c> for a game that needs it).
    /// </summary>
    private void ApproachLadder(Agent a, NavMap nav, Vector3 feet, Vector2 position)
    {
        TraversalMind m = a.Traversal;
        TraversalTuning t = TraversalT;
        if (m.OnLadder || _now < m.BailUntil || _now < m.AvoidUntil)
            return;
        if (!nav.TraversalLinkAt(feet, t.LadderQueueM, out TraversalLink link, area => area == NavMap.LadderArea, heightTolerance: 1f) || !RouteUses(a, link))
        {
            m.ApproachLink = -1;
            m.WaitSince = 0;
            return;
        }
        // Who is on it now, and which way.
        int same = 0;
        bool opposite = false;
        float nearestSame = float.MaxValue;
        float myDistance = Vector2.Distance(position, Flat(link.Start));
        foreach (Agent o in _agents)
        {
            if (o == a || o.EntityIndex < 0 || !o.Alive)
                continue;
            // One about to mount from this end, nearer its foot (the nearer goes first): the ladder is its.
            if (!o.Traversal.OnLadder && o.Traversal.ApproachLink == link.Index && o.Traversal.ApproachUp == link.Up)
            {
                float theirs = Vector2.Distance(PositionOf(o.EntityIndex), Flat(link.Start));
                if (theirs < 1.6f && (theirs < myDistance - 0.05f || (MathF.Abs(theirs - myDistance) <= 0.05f && o.Slot < a.Slot)))
                {
                    same++;
                    nearestSame = 0;
                }
                continue;
            }
            if (!o.Traversal.OnLadder || o.Traversal.LadderLink != link.Index)
                continue;
            if (o.Traversal.ClimbUp != link.Up)
                opposite = true;
            else
            {
                same++;
                nearestSame = MathF.Min(nearestSame, MathF.Abs(_entities[o.EntityIndex].Z - link.Start.Z));
            }
        }
        // People on it count too (no mind to read: their fall speed says which way).
        for (int i = 0; i < _entityCount; i++)
        {
            ref EntityRecord e = ref _entities[i];
            if ((e.Flags & (EntityFlags.Climbing | EntityFlags.Alive)) != (EntityFlags.Climbing | EntityFlags.Alive) || _agentOfEntity[i] >= 0)
                continue;
            if (LadderNear(new Vector3(e.X, e.Y, e.Z)) != link.Index)
                continue;
            bool up = e.Vz > 0.1f || (MathF.Abs(e.Vz) <= 0.1f && link.Up);
            if (up != link.Up)
                opposite = true;
            else
            {
                same++;
                nearestSame = MathF.Min(nearestSame, MathF.Abs(e.Z - link.Start.Z));
            }
        }
        bool busy = opposite || same >= Math.Max(1, t.LadderMaxClimbers) || (same > 0 && nearestSame < t.LadderSpacingM);
        if (busy)
        {
            if (m.WaitSince == 0)
                m.WaitSince = _now;
            if (_now - m.WaitSince > t.LadderWaitMaxS)
            {
                // Long enough: somewhere else to be (the next decision picks it).
                m.AvoidUntil = _now + t.LadderAvoidS;
                m.WaitSince = 0;
                m.ApproachLink = -1;
                a.Path.Clear();
                a.HasSteer = false;
                a.NeedsDecision = true;
                Stats.LadderGiveUps++;
                return;
            }
            Stats.LadderWaitTicks++;
            a.Intent.Move = default;
            a.Intent.Speed = 0;
            a.Intent.Sprint = false;
            a.Intent.HasLook = true;
            a.Intent.LookPoint = new Vector3(link.End.X, link.End.Y, link.End.Z + EyeHeight);
            a.StuckReference = position;
            a.StuckCheckAt = _now + 1;
            return;
        }
        m.WaitSince = 0;
        m.ApproachLink = link.Index;
        m.ApproachUp = link.Up;
        float d = Vector2.Distance(position, Flat(link.Start));
        if (d > 1.2f)
            return; // on its way to the foot
        Vector2 across = link.Across;
        Vector2 toFoot = Flat(link.Start) - position;
        Vector2 into = across.LengthSquared() > 0.01f ? Vector2.Normalize(across) : toFoot.LengthSquared() > 0.01f ? Vector2.Normalize(toFoot) : new Vector2(MathF.Cos(_entities[a.EntityIndex].Yaw), MathF.Sin(_entities[a.EntityIndex].Yaw));
        // To the foot first (beside it, pushing into the rungs walks into the wall), then into the rungs.
        a.Intent.Move = toFoot.LengthSquared() > 0.4f * 0.4f ? Vector2.Normalize(toFoot) : into;
        a.Intent.Speed = 0.7f;
        a.Intent.Sprint = false;
        a.Intent.Fire = false;
        a.Intent.Aim = false;
        a.Intent.Crouch = a.Intent.Prone = false;
        a.Intent.HasLook = true;
        a.Intent.LookPoint = new Vector3(Flat(link.Start) + into * 2f, feet.Z + EyeHeight + (link.Up ? 0.5f : -0.5f));
        if (_bitClimb != 0)
            a.Intent.Climb = true;
        a.StuckReference = position;
        a.StuckCheckAt = _now + 1;
    }

    // ---- Vaults ----

    /// <summary>
    /// A route over low cover: at the wall, facing it, a press of <c>vault</c> (once per
    /// 1.5 s [guess]); no aim or prone through the arc. A cautious bot holds behind it a
    /// moment while the far side is hot; a rusher or flanker goes straight over.
    /// </summary>
    private void ConsiderVault(Agent a, NavMap nav, Vector3 feet, Vector2 position)
    {
        TraversalMind m = a.Traversal;
        TraversalTuning t = TraversalT;
        if (_now < m.VaultBusyUntil)
        {
            a.Intent.Aim = a.Intent.Prone = a.Intent.Crouch = false;
            if (_now < m.VaultPressUntil)
                a.Intent.Vault = true;
            return;
        }
        if (_now < m.VaultCooldownUntil || a.Intent.Speed < 0.2f || a.Intent.Move.LengthSquared() < 0.01f)
            return;
        float minDot = MathF.Cos(t.VaultFacingDeg * MathF.PI / 180f);
        if (!nav.TraversalLinkAt(feet, t.VaultReachM, out TraversalLink link, area => area == NavMap.VaultArea, a.Intent.Move, minDot, heightTolerance: 0.6f)
            || !RouteUses(a, link))
        {
            m.HesitateSince = 0;
            return;
        }
        bool bold = a.P.Archetype is PlayArchetype.Rusher or PlayArchetype.Flanker or PlayArchetype.Breacher;
        bool cautious = !bold && (a.P.Archetype == PlayArchetype.Camper || (a.Gear is { Kit: { } kp } && kp.Role == KitRole.Marksman) || a.P.Aggression < 0.35f);
        if (cautious && FlowHeat(a.Team, Flat(link.End), link.End.Z) >= t.VaultHotHeat)
        {
            if (m.HesitateSince == 0)
                m.HesitateSince = _now;
            if (_now - m.HesitateSince < t.VaultHesitateMaxS)
            {
                Stats.VaultHesitations++;
                a.Intent.Move = default;
                a.Intent.Speed = 0;
                a.Intent.Sprint = false;
                a.Intent.Crouch = _bitCrouch != 0;
                a.StuckReference = position;
                a.StuckCheckAt = _now + 1;
                return;
            }
        }
        m.HesitateSince = 0;
        m.VaultPressUntil = _now + 0.12;
        m.VaultCooldownUntil = _now + t.VaultCooldownS;
        m.VaultBusyUntil = _now + t.VaultBusyS;
        a.Intent.Vault = true;
        a.Intent.Aim = a.Intent.Prone = a.Intent.Crouch = false;
        a.StuckReference = position;
        a.StuckCheckAt = _now + 1;
        Stats.Vaults++;
    }

    // ---- Swimming ----

    /// <summary>In the water: no gun, no aim, no reload, no crouch, prone or sprint; shot at, for the nearest shore away from the shooter.</summary>
    private void RunSwim(Agent a, ref EntityRecord me, NavMap nav, Vector3 feet, Vector2 position)
    {
        TraversalMind m = a.Traversal;
        TraversalTuning t = TraversalT;
        bool swimming = (me.Flags & EntityFlags.Swimming) != 0 || (_hasSwim && nav.InWater(feet));
        if (!swimming)
        {
            m.Swimming = false;
            m.ShoreEscape = false;
            return;
        }
        if (!m.Swimming)
            m.Swimming = true;
        Stats.SwimTicks++;
        ref Intent intent = ref a.Intent;
        intent.Fire = intent.Aim = intent.Reload = intent.Crouch = intent.Prone = intent.Sprint = false;
        intent.Melee = intent.UseItem = intent.Interact = false;
        if (_now - a.LastAttackedAt < t.SwimUnderFireS && a.LastAttackedAt > 0)
        {
            if (_now >= m.ShoreReviewAt)
            {
                m.ShoreReviewAt = _now + 1;
                Vector2 away = default;
                if (_entityIndex.TryGetValue(a.LastAttacker, out int shooter))
                    away = position - PositionOf(shooter);
                if (nav.NearestShore(feet, t.SwimShoreSearchM, out Vector3 shore, away))
                {
                    m.Shore = shore;
                    if (!m.ShoreEscape)
                        Stats.SwimShoreEscapes++;
                    m.ShoreEscape = true;
                }
            }
            if (m.ShoreEscape)
            {
                Vector2 to = Flat(m.Shore) - position;
                if (to.LengthSquared() > 0.04f)
                {
                    intent.Move = Vector2.Normalize(to);
                    intent.Speed = 1f;
                    intent.HasLook = true;
                    intent.LookPoint = new Vector3(m.Shore.X, m.Shore.Y, m.Shore.Z + EyeHeight);
                }
                a.StuckReference = position;
                a.StuckCheckAt = _now + 1;
            }
        }
        else
            m.ShoreEscape = false;
    }

    // ---- Recording ----

    /// <summary>
    /// Block 20 (<c>traversal</c>) once a second while anyone is in transit: each chute's
    /// landing zone, each climber's ladder and way, each swimmer, each vault in flight.
    /// </summary>
    private void RecordTraversal()
    {
        if (!_recorder.IsActive || _now < _traversalRecordAt)
            return;
        _traversalRecordAt = _now + MathF.Max(0.1f, TraversalT.RecordIntervalS);
        List<object> rows = [];
        foreach (Agent a in _agents)
        {
            if (!a.Alive || a.EntityIndex < 0)
                continue;
            TraversalMind m = a.Traversal;
            ref EntityRecord e = ref _entities[a.EntityIndex];
            if (m.Chuting && m.HasLz)
                rows.Add(new { id = e.Id, kind = "chute", x = MathF.Round(e.X, 1), y = MathF.Round(e.Y, 1), z = MathF.Round(e.Z, 1), lx = MathF.Round(m.Lz.X, 1), ly = MathF.Round(m.Lz.Y, 1), lz = MathF.Round(m.Lz.Z, 1) });
            else if (m.OnLadder)
                rows.Add(new { id = e.Id, kind = "ladder", x = MathF.Round(e.X, 1), y = MathF.Round(e.Y, 1), z = MathF.Round(e.Z, 1), link = m.LadderLink, up = m.ClimbUp });
            else if (m.Swimming)
                rows.Add(new { id = e.Id, kind = m.ShoreEscape ? "swim_escape" : "swim", x = MathF.Round(e.X, 1), y = MathF.Round(e.Y, 1), z = MathF.Round(e.Z, 1) });
            else if (_now < m.VaultBusyUntil)
                rows.Add(new { id = e.Id, kind = "vault", x = MathF.Round(e.X, 1), y = MathF.Round(e.Y, 1), z = MathF.Round(e.Z, 1) });
        }
        if (rows.Count == 0)
            return;
        RecordJson(MatchRecorder.BlockTraversal, new { tick = _tick, rows });
    }

    /// <summary>The map's ladder and vault links, once at the start of a recording, for the viewer to draw (block 20, <c>links</c>).</summary>
    private void RecordTraversalLinks()
    {
        if (!_recorder.IsActive || _map.Nav is not { } nav || (!_hasLadders && !_hasVaults))
            return;
        var ladders = nav.Links(NavMap.LadderArea).Select(l => new[] { MathF.Round(l.Start.X, 1), MathF.Round(l.Start.Y, 1), MathF.Round(l.Start.Z, 1), MathF.Round(l.End.X, 1), MathF.Round(l.End.Y, 1), MathF.Round(l.End.Z, 1) }).ToArray();
        var vaults = nav.Links(NavMap.VaultArea).Select(l => new[] { MathF.Round(l.Start.X, 1), MathF.Round(l.Start.Y, 1), MathF.Round(l.Start.Z, 1), MathF.Round(l.End.X, 1), MathF.Round(l.End.Y, 1), MathF.Round(l.End.Z, 1) }).ToArray();
        RecordJson(MatchRecorder.BlockTraversal, new { tick = _tick, links = new { ladders, vaults } });
    }
}
