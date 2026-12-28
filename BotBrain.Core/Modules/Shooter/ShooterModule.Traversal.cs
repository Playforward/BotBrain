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
/// <item><b>Canopy</b> (<see cref="ShooterModule.RunParachute"/>): under a chute (<see cref="EntityFlags.Parachuting"/>),
/// a landing zone within the glide footprint, picked once per drop for safety (the team's
/// enemy flow, known enemies' sightlines, hard cover beside it) and the role's fit, steered
/// to, and in the last seconds a turn toward where the enemy is likely to be.</item>
/// <item><b>Ladders</b> (<see cref="NavigationSystem.RunLadder"/>): a route that climbs (a <see cref="NavMap.LadderArea"/>
/// link) is queued for, mounted, climbed and left at the far end; hit low on it or badly hurt, the
/// bot lets go and makes for cover.</item>
/// <item><b>Vaults</b> (<see cref="NavigationSystem.ConsiderVault"/>): a route over low cover (<see cref="NavMap.VaultArea"/>)
/// presses <c>vault</c> at the wall; the cautious hold behind it a moment when the far side is hot.</item>
/// <item><b>Swimming</b> (<see cref="NavigationSystem.RunSwim"/>): no gun, no crouch or sprint in the water; shot at, it
/// makes for the nearest shore away from the shooter.</item>
/// </list>
/// Routes weigh the areas by <see cref="TraversalTuning"/> (and leave vaults out for a game without
/// the action) through the world's nav overlay, so the map's shared mesh is never changed.
/// </summary>
internal sealed partial class ShooterModule
{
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
            Nav.Landed(a, m, position);
        if (m.OnLadder && !climbing)
        {
            m.OnLadder = false;
            m.LadderLink = m.ApproachLink = -1;
        }
        if (m.CoverAfterBail && !climbing && !chute)
        {
            m.CoverAfterBail = false;
            if (a.Combat.LastAttacker != 0 && _entityIndex.TryGetValue(a.Combat.LastAttacker, out int shooter))
            {
                Vector3 from = new(PositionOf(shooter), _entities[shooter].Z + EyeHeight);
                if (TakeCoverFrom(a, from, a.Combat.LastAttacker))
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
            Nav.RunLadder(a, ref me, position);
            return true;
        }
        return RunStranded(a, ref me, position); // ShooterModule.Stranded.cs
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
        bool landable = _map.OpenLanding(feet, out _, out _, out float surface);
        float landZ = float.IsNaN(surface) ? me.Z - 40f : surface;
        float altitude = MathF.Max(0f, me.Z - landZ);
        float descent = Nav.MoveSpec.ParachuteDescentMS > 0 ? Nav.MoveSpec.ParachuteDescentMS : me.Vz < -0.5f ? -me.Vz : t.FallbackDescentMS;
        float glide = Nav.MoveSpec.ParachuteGlideMS > 0 ? Nav.MoveSpec.ParachuteGlideMS : descent * t.FallbackGlideRatio;
        float timeLeft = altitude / MathF.Max(0.5f, descent);
        float reach = glide * timeLeft;

        if (!m.HasLz)
            PickLandingZone(a, position, me.Z, reach);
        // Over a roof or a ledge, and the place it was making for is out of reach: another at once.
        else if (!landable && Vector2.Distance(position, Flat(m.Lz)) > reach + 2f && _now >= m.LzReviewAt - t.LzReviewS + LzRepickS)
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
            float turn = error / MathF.Max(0.5f, a.Hands.TurnScale * Ctx.MaxTurn) + 0.25f;
            if (timeLeft <= t.LandReadyS + turn)
                look = ready;
        }
        a.Intent.HasLook = true;
        a.Intent.LookPoint = look;
        a.Nav.StuckReference = position;
        a.Nav.StuckCheckAt = _now + 1;
    }

    /// <summary>Where to face on touching down at the landing zone: the team's enemy flow from there, else the nearest known enemy, else the objective; null for nowhere in particular.</summary>
    private Vector3? ReadyLook(Agent a, TraversalMind m, float z, Vector2 position, TraversalTuning t)
    {
        Vector3 eye = new(m.Lz.X, m.Lz.Y, m.Lz.Z + EyeHeight);
        if (FlowBearing(a.Team, eye, 5f, 90f, out float yaw, out _))
            return Ctx.LookAlong(Flat(m.Lz), z, yaw, 0f);
        if (Nav.NearestContact(a.Team, Flat(m.Lz), t.LzEnemyRangeM) is { } enemy)
            return new Vector3(enemy, m.Lz.Z + EyeHeight); // behind cover the flow is out of sight: the enemy last known is still the way to face
        if (LandingAnchor(a, position, out float az) is { } anchor && Vector2.DistanceSquared(anchor, Flat(m.Lz)) > 4f)
            return new Vector3(anchor, az + EyeHeight);
        return null;
    }

    /// <summary>
    /// Where a drop is for: the agent's objective, else the nearest objective its side
    /// has business at, else its squad on the ground; null for none (it lands where it can).
    /// </summary>
    private Vector2? LandingAnchor(Agent a, Vector2 position, out float z)
    {
        z = 0;
        if ((uint)a.Objectives.Site < (uint)_sites.Length)
        {
            z = _sites[a.Objectives.Site].StandZ;
            return _sites[a.Objectives.Site].Stand;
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
            if (o == a || o.Team != a.Team || !o.Alive || o.EntityIndex < 0 || o.Social.Squad != a.Social.Squad
                || (_entities[o.EntityIndex].Flags & EntityFlags.Parachuting) != 0)
                continue;
            sum += PositionOf(o.EntityIndex);
            sumZ += _entities[o.EntityIndex].Z;
            mates++;
        }
        if (Ctx.ChainKnown) // people of its squad
            foreach (uint id in Ctx.Units.Keys)
                if (_entityIndex.TryGetValue(id, out int i) && _agentOfEntity[i] < 0 && (_entities[i].Flags & (EntityFlags.Alive | EntityFlags.Parachuting)) == EntityFlags.Alive
                    && SameSquad(a, id))
                {
                    sum += PositionOf(i);
                    sumZ += _entities[i].Z;
                    mates++;
                }
        if (mates == 0)
            return null;
        z = sumZ / mates;
        return sum / mates;
    }

    /// <summary>A landing zone has room round it, so that a gust or a late hand does not put the bot beside it: this much, metres, on four sides, each short one costing this.</summary>
    private const float LzMarginM = 1.75f, LzEdgeCost = 0.25f;
    /// <summary>At least this between two picks while over ground it cannot land on, seconds [guess].</summary>
    private const double LzRepickS = 0.5;
    private static readonly Vector2[] LzSides = [new(1, 0), new(0, 1), new(-1, 0), new(0, -1)];

    /// <summary>Samples the glide footprint (and the role's ring round the objective inside it) and keeps the best landing zone.</summary>
    private void PickLandingZone(Agent a, Vector2 position, float z, float reach)
    {
        TraversalMind m = a.Traversal;
        Vector2? anchor = LandingAnchor(a, position, out float anchorZ);
        List<Vector2> candidates = [position];
        float r = MathF.Max(0f, reach * 0.95f);
        // A per-bot turn of the sample rings, so a stick of twelve does not pick one metre (keyed draw: no stream moves).
        float spin = a.Mind.Own("lz_spin" + m.LzPicks, 0f, MathF.Tau);
        foreach (float f in (ReadOnlySpan<float>)[0.33f, 0.66f, 1f])
            for (int k = 0; k < 12; k++)
            {
                float yaw = spin + k * MathF.Tau / 12f;
                candidates.Add(position + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * r * f);
            }
        if (anchor is { } at)
        {
            (float lo, float hi) = Nav.BandFor(NavigationSystem.RoleForLanding(a));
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
            // Under the open sky, on floor with a way on to the main ground: never a roof, a ledge or a room below one.
            if (!_map.OpenLanding(new Vector3(c, z), out Vector3 lz, out _) || lz.Z > z - 1f || !Nav.MapStandable(lz, team: a.Team))
                continue;
            float score = ScoreLandingZone(a, lz, position, z, anchor, anchorZ);
            foreach (Vector2 side in LzSides)
                if (!Nav.MapStandable(new Vector3(Flat(lz) + side * LzMarginM, lz.Z), team: a.Team))
                    score -= LzEdgeCost;
            if (score > best)
            {
                best = score;
                bestAt = lz;
            }
        }
        if (best == float.MinValue && _map.NearestOpenLanding(new Vector3(position, z), r, default, null, out Vector3 near, out _))
            bestAt = near;
        else if (best == float.MinValue && _map.LandingUnder(new Vector3(position, z), out float straightDown, out _))
            bestAt = new Vector3(position, straightDown);
        m.Lz = bestAt;
        m.LzScore = best == float.MinValue ? 0f : best;
        m.HasLz = true;
        m.LzPicks++;
        m.LzReviewAt = _now + TraversalT.LzReviewS;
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
        foreach (Contact c in Ctx.Contacts)
        {
            if (c.Team != a.Team || counted >= 6)
                continue;
            float d = Vector2.Distance(c.Position, at);
            if (d > t.LzEnemyRangeM)
                continue;
            counted++;
            Vector3 eye = new(c.Position, _map.GroundAt(c.Position) + EyeHeight);
            if (Nav.MapSnapToFloor(new Vector3(c.Position, lz.Z), out Vector3 floor))
                eye = new Vector3(floor.X, floor.Y, floor.Z + EyeHeight);
            if (Nav.MapLineOfSight(eye, chest))
                score -= t.LzSeenWeight;
            if (d < nearestThreat)
            {
                nearestThreat = d;
                threat = eye;
            }
        }
        if (threat is null && FlowBearing(a.Team, new Vector3(at, lz.Z + EyeHeight), 5f, 90f, out float yaw, out _))
            threat = new Vector3(at + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * 40f, lz.Z + EyeHeight);
        if (threat is { } from3 && Nav.HasCoverNear(lz, from3, t.LzCoverRadiusM))
            score += t.LzCoverBonus;
        if (anchor is { } target)
        {
            NavigationSystem.LandingRole role = NavigationSystem.RoleForLanding(a);
            (float lo, float hi) = Nav.BandFor(role);
            float d = Vector2.Distance(at, target);
            float misfit = d < lo ? lo - d : d > hi ? d - hi : 0f;
            score -= t.LzRoleWeight * misfit / 10f;
            if (role == NavigationSystem.LandingRole.Marksman)
                score += t.LzRoleWeight * Math.Clamp((lz.Z - anchorZ) * 0.1f, 0f, 1f);
        }
        if (NavigationSystem.RoleForLanding(a) == NavigationSystem.LandingRole.Support)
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
}
