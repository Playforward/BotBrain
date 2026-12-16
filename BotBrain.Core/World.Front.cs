using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Holding the front line (2026-12-05, the owner: "My defending team just
/// immediately gave up the defending front line and sat with the hands in
/// pocket in the back by the target cars. We need to build in a better
/// defensive"; work order WO-2026-12-05-front-line-defence). A defender's
/// posts were drawn only round its objective, which in a mode like MAG's
/// Acquisition stands deep in the rear, so the whole defence stood there and
/// the structures out front (its spawn bunkers, gates, the AA) were only
/// repair and charge work.
///
/// Now each defender has a duty, by persona: the front (most), another of
/// its side's structures, or the objective itself (the owner: 60% at the
/// front; the other 40% "defending the other objectives like AA bridges and
/// gates, making repairs, or ignoring everything and only hunting for kills":
/// the hunters are the team's seekers, and repairing is done by anyone with
/// a kit whatever its duty). The front is, in each squad's area (World.Lanes.cs)
/// or over the whole side, the side's standing structures worth holding that
/// lie within <see cref="FrontDepth"/> of the one nearest the enemy's spawn:
/// when they fall the next line becomes the front by itself. A holder posts a
/// few metres off its structure on the enemy's side, facing the way they come,
/// and moves now and then; fighting, repairing, pulling charges and hunting
/// come before holding, as they come before playing an objective.
/// </summary>
public sealed partial class World
{
    /// <summary>A defender's duty: the front (about 60% of the side with the seekers), another structure, the objective [guess at the split of the rest].</summary>
    private const float FrontShare = 0.67f, GuardShare = 0.22f;
    /// <summary>The front line's depth behind its outermost structure, metres [guess].</summary>
    private const float FrontDepth = 40f;
    /// <summary>Structures worth holding at the front: bunkers, gates, the AA... not a roadblock [guess: value 0.5 and up].</summary>
    private const float FrontMinValue = 0.5f, GuardMinValue = 0.3f;
    /// <summary>A holder's post: this far from the structure, metres [guess].</summary>
    private const float HoldInner = 3f, HoldOuter = 12f;

    private const byte DutyFront = 1, DutyGuard = 2, DutyObjective = 3;
    /// <summary>How far below a fixed gun its gunner may stand (a bunker's gun on the bunker) [guess]; the MAG body allows the same.</summary>
    private const float FixedGunBelow = 6f;
    /// <summary>How much more a holder of an armed structure wants to pull the charge than anyone else near (the owner: defenders "should be trying to kill bomb planters and disarming bombs fast") [guess].</summary>
    private const float HolderDefuse = 3f;

    private readonly Dictionary<byte, (double At, bool[] Front)> _frontLines = [];

    /// <summary>A defender's duty for the match, by persona (one draw per persona; holders lean to the front, anchors and objective players back).</summary>
    private byte DutyOf(Persona p)
    {
        float u = PersonaHash.Float(p.Seed, "front_duty", 0f, 1f);
        if (p.Cast == CastKind.Holder || p.Archetype == PlayArchetype.Gearhead)
            u *= 0.5f;
        else if (p.Archetype == PlayArchetype.Medic)
            u = 0.45f + 0.55f * u;
        return u < _tuning.Objectives.FrontShare ? DutyFront : u < _tuning.Objectives.FrontShare + _tuning.Objectives.GuardShare ? DutyGuard : DutyObjective;
    }

    /// <summary>Whether a structure stands for its own side: theirs, not down, not under the other side's charge.</summary>
    private static bool Standing(in RepairSiteState r, byte team) => r.Home == team && r.Owner == team && r.Integrity > 0.05f && r.Reachable;

    /// <summary>How near the nearest of the enemy's spawn points is to a point, straight [guess: straight, not walked].</summary>
    private float EnemyDistance(byte team, Vector2 at) => Vector2.Distance(at, NearestEnemySpawn(team, at));

    /// <summary>Which structures are a side's front now, per squad area (or the whole side); worked out at most every 2 s.</summary>
    private bool[] FrontOf(byte team)
    {
        if (_frontLines.TryGetValue(team, out var cached) && _now - cached.At < 2 && cached.Front.Length == _repairs.Length)
            return cached.Front;
        bool[] front = new bool[_repairs.Length];
        // How far out each structure stands: from what the side defends (its objectives, a carried
        // objective's vehicle), the farther the more forward. Without one, how near the enemy's spawns
        // are (a side's spawn points include drop zones and forward points deep in the other side's
        // ground, 2026-12-05 Panama: so the enemy's spawns alone picked rear motor pools).
        List<Vector2> anchors = DefendedPlaces(team);
        float Out(int i) => anchors.Count > 0 ? anchors.Min(p => Vector2.Distance(p, _repairs[i].Position)) : -EnemyDistance(team, _repairs[i].Position);
        Dictionary<string, float> outermost = [];
        string Lane(int i) => _repairs[i].Squads is { } s ? string.Join(",", s) : "";
        for (int i = 0; i < _repairs.Length; i++)
        {
            if (!Standing(_repairs[i], team) || _repairs[i].Value < _tuning.Objectives.FrontMinValue)
                continue;
            float d = Out(i);
            string lane = Lane(i);
            if (!outermost.TryGetValue(lane, out float n) || d > n)
                outermost[lane] = d;
        }
        for (int i = 0; i < _repairs.Length; i++)
            if (Standing(_repairs[i], team) && _repairs[i].Value >= _tuning.Objectives.FrontMinValue && outermost.TryGetValue(Lane(i), out float n)
                && Out(i) >= n - _tuning.Objectives.FrontDepth)
                front[i] = true;
        _frontLines[team] = (_now, front);
        return front;
    }

    /// <summary>
    /// Whether this defender holds a structure now instead of playing its
    /// objective, choosing (again) which when it has none, it fell, it is no
    /// longer the front, or every half minute or so.
    /// </summary>
    private bool HoldsStructure(Agent a)
    {
        if (_repairs.Length == 0)
            return false;
        if (a.HoldDuty == 0)
            a.HoldDuty = DutyOf(a.P);
        if (a.HoldDuty == DutyObjective)
            return false;
        bool[] front = FrontOf(a.Team);
        // Nothing to hold, or no post found at the last one: the objective until it thinks again.
        if (a.HoldSite < 0 && _now < a.HoldReviewAt)
            return false;
        bool valid = (uint)a.HoldSite < (uint)_repairs.Length && Standing(_repairs[a.HoldSite], a.Team)
            && (a.HoldDuty != DutyFront || front[a.HoldSite]);
        if (!valid || _now >= a.HoldReviewAt)
        {
            int before = a.HoldSite;
            a.HoldSite = PickHold(a, front);
            a.HoldReviewAt = _now + (a.HoldSite >= 0 ? a.SimRng.Range(25f, 50f) : 10f);
            if (a.HoldSite != before)
            {
                a.HasPost = false;
                a.HasSteer = false;
                if (a.HoldSite >= 0)
                    Stats.HoldPicks++;
            }
        }
        return a.HoldSite >= 0;
    }

    /// <summary>The structure to hold: a front one (its own squad's area first), or another worth keeping; spread over holders, nearer ones likelier.</summary>
    private int PickHold(Agent a, bool[] front)
    {
        bool hasNonFront = false;
        if (a.HoldDuty == DutyGuard)
        {
            for (int i = 0; i < _repairs.Length; i++)
            {
                ref RepairSiteState r = ref _repairs[i];
                if (Standing(r, a.Team) && !front[i] && r.Value >= _tuning.Objectives.GuardMinValue
                    && !(i == a.NoRouteSite && _now < a.NoRouteUntil))
                {
                    hasNonFront = true;
                    break;
                }
            }
        }
        Vector2 from = Flat(Feet(a));
        int best = -1;
        float bestScore = 0;
        for (int i = 0; i < _repairs.Length; i++)
        {
            ref RepairSiteState r = ref _repairs[i];
            if (!Standing(r, a.Team) || i == a.NoRouteSite && _now < a.NoRouteUntil)
                continue;
            bool wanted = (a.HoldDuty == DutyFront || !hasNonFront) ? front[i] : !front[i] && r.Value >= _tuning.Objectives.GuardMinValue;
            if (!wanted)
                continue;
            int holders = 0;
            foreach (Agent o in _agents)
                if (o != a && o.Alive && o.Team == a.Team && o.HoldSite == i)
                    holders++;
            float score = (a.HoldDuty == DutyFront ? 1f : ValueWeight(r.Value)) * LaneWeight(a, r.Squads)
                / (1f + holders) / (1f + Vector2.Distance(from, r.Stand) / 200f) * a.SimRng.Range(0.8f, 1.2f);
            if (i == a.HoldSite)
                score *= 1.5f; // keeps what it holds unless something is clearly better
            if (score > bestScore)
            {
                bestScore = score;
                best = i;
            }
        }
        return best;
    }

    /// <summary>
    /// Holding a structure: to a post a few metres off it on the enemy's side
    /// (a fresh one every 8-20 s), then standing it, eyes on the way the enemy
    /// comes. A fight, a charge to pull or a repair is decided above this.
    /// </summary>
    internal void GuardSkill(Agent a, ref EntityRecord me, Vector2 position)
    {
        if ((uint)a.HoldSite >= (uint)_repairs.Length || !Standing(_repairs[a.HoldSite], a.Team))
        {
            a.HoldSite = -1;
            a.HasPost = false;
            SetGoal(a, Goal.None);
            a.NeedsDecision = true;
            return;
        }
        ref RepairSiteState r = ref _repairs[a.HoldSite];
        Vector2 enemy = NearestEnemySpawn(a.Team, r.Position);
        float toward = MathF.Atan2(enemy.Y - r.Stand.Y, enemy.X - r.Stand.X);
        if (!a.HasPost || _now >= a.PostUntil)
        {
            a.HasPost = false;
            // From the structure's stand spot when the map walks from it; from the structure itself when
            // the spot is sealed (a bunker's floor inside its walls, solid on the maps since 2026-12-05).
            Vector2 centre = Connected(new Vector3(r.Stand, r.StandZ)) ? r.Stand : r.Position;
            bool fromStand = centre == r.Stand;
            for (int attempt = 0; attempt < 20 && !a.HasPost; attempt++)
            {
                float yaw = toward + a.SimRng.Gaussian() * 0.9f;
                Vector2 candidate = centre + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * a.SimRng.Range(fromStand ? _tuning.Objectives.HoldInner : _tuning.Objectives.HoldInner + 4f, _tuning.Objectives.HoldOuter + (fromStand ? 0f : 4f));
                if (!MapSnapToFloor(new Vector3(candidate, r.StandZ + 1f), out Vector3 floor) || MathF.Abs(floor.Z - r.StandZ) > 3f
                    || !MapStandable(floor) || PostTaken(a, candidate) || !Connected(floor)
                    || fromStand && !MapClearPath(new Vector3(r.Stand, r.StandZ), floor))
                    continue;
                a.PostPoint = new Vector2(floor.X, floor.Y);
                a.PostZ = floor.Z;
                float spawnYaw = MathF.Atan2(enemy.Y - floor.Y, enemy.X - floor.X);
                a.PostLook = FlowBearing(a.Team, new Vector3(a.PostPoint, a.PostZ + EyeHeight), 0f, AgentFlowReach(a), out float postFlowYaw, out float str) && str > 0.05f
                    ? postFlowYaw : spawnYaw;
                a.HasPost = true;
                a.PostDeep = false;
            }
            if (!a.HasPost)
            {
                // Nowhere to stand by it: this structure is left a while, and the bot thinks again.
                a.NoRouteSite = a.HoldSite;
                a.NoRouteUntil = _now + 30;
                a.HoldReviewAt = _now + 10;
                a.HoldSite = -1;
                SetGoal(a, Goal.None);
                a.NeedsDecision = true;
                return;
            }
            a.PostUntil = _now + a.SimRng.Range(8f, 20f);
            a.HasSteer = false;
        }
        if (Vector2.Distance(position, a.PostPoint) > 1.2f)
        {
            // A post it keeps sticking on the way to is let go; another is drawn.
            if (a.StuckRun >= 2)
            {
                a.HasPost = false;
                a.StuckRun = 0;
                a.Path.Clear();
                return;
            }
            Travel(a, ref me, position);
            if (Vector2.Distance(position, r.Position) < 25f)
                a.Intent.Sprint = false;
            return;
        }
        a.Intent.Move = default;
        a.Intent.Speed = 0;
        a.Intent.Sprint = false;
        float reach = AgentFlowReach(a);
        Vector3 eye = new(position, me.Z + EyeHeight);
        bool hasFlow = FlowBearing(a.Team, eye, 0f, reach, out float flowYaw, out float flowStr) && flowStr > 0.05f;
        if (_now >= a.ScanUntil)
        {
            float center = hasFlow ? flowYaw : a.PostLook;
            a.ScanYaw = PickFlowGlance(a, ref me, position, center, 0f, reach);
            a.ScanUntil = _now + a.SimRng.Range(1f, 3f) / (0.5f + a.P.ScanHabit);
            NewScanPitch(a, position, me.Z, 20f);
        }
        a.WatchingHotLane = hasFlow;
        Vector2 drift = EyeDrift(a);
        a.Intent.HasLook = true;
        a.Intent.LookPoint = LookAlong(position, me.Z, a.ScanYaw + drift.X, a.ScanPitch + drift.Y);
        Stats.GuardTicks++;
    }

    /// <summary>Whether a point's floor joins the rest of the map: an objective's walking field reaches it.</summary>
    private bool Connected(Vector3 p)
    {
        if (_sites.Length == 0)
            return true;
        foreach (Site s in _sites)
            if (float.IsFinite(s.Flow.DistanceFrom(p)))
                return true;
        return false;
    }

    /// <summary>Where a side's defended things are: the objectives it holds, a carried objective's vehicle where it is now.</summary>
    private List<Vector2> DefendedPlaces(byte team)
    {
        List<Vector2> places = [];
        foreach (Site s in _sites)
        {
            if (s.Owner != team)
                continue;
            if (s.Carry != 0)
            {
                if (_entityIndex.TryGetValue(s.Carry, out int e))
                    places.Add(new Vector2(_entities[e].X, _entities[e].Y));
            }
            else
                places.Add(s.Position);
        }
        return places;
    }

    /// <summary>The enemy's spawn point nearest a point (every one of every hostile side's).</summary>
    private Vector2 NearestEnemySpawn(byte team, Vector2 at)
    {
        Vector2 best = at;
        float bestDistance = float.MaxValue;
        foreach (MapPoint p in _map.PointsOf(MapPointKind.Spawn))
        {
            if (p.Team == team || !HostileTo(team, p.Team))
                continue;
            float d = Vector2.DistanceSquared(at, p.Position);
            if (d < bestDistance)
            {
                bestDistance = d;
                best = p.Position;
            }
        }
        return best;
    }
}
