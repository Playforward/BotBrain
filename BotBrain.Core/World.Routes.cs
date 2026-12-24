using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Everybody's own way across the map, and the line that comes before the
/// objective.
/// <para><b>Own ways.</b> A field gives everyone who goes to one place the one
/// shortest way, so a side ran it in single file. A far walk is now searched for
/// the player itself, over ground it likes more or less: a taste for places that
/// is its own (part habit, part this life), ground its teammates have lately
/// taken counted against, places the enemy was lately met avoided by the careful
/// and hardly by the bold. A party shares its taste, so friends go together;
/// someone on their own branches out. The way found is then bent, so nobody
/// walks a ruled line over open ground. The shared field remains for the last
/// stretch, for grid maps and whenever a way is lost.</para>
/// <para><b>The first line.</b> An attacker's objective often lies behind the
/// valuable structures the other side holds (bunkers, air defence), on the way
/// there from its spawns. Most
/// attackers fight round those first, moving from place to place, and go on once
/// enough of them are down, or they are fed up with waiting. A few run past.</para>
/// <para>Draws are keyed hashes, never SimRng. All sizes [guess]. With
/// <c>individuality.routes.enabled</c> off nothing here runs.</para>
/// </summary>
public sealed partial class World
{
    private RoutesTuning RouteT => _tuning.Individuality.Routes;
    private bool RoutesOn => IndividualityOn && RouteT.Enabled && _map.Nav is not null;
    private bool FirstLineOn => IndividualityOn && RouteT.Enabled && RouteT.FirstLine;

    // ---- Own ways. ----

    private const float WayCell = 8f;
    /// <summary>Where each side's players have lately set out to walk: a count per cell, fading.</summary>
    private readonly Dictionary<(byte Team, int X, int Y), (float Count, double At)> _waysTaken = [];

    private static (int, int) WayCellOf(Vector2 p) => ((int)MathF.Floor(p.X / WayCell), (int)MathF.Floor(p.Y / WayCell));

    private float WayTaken(byte team, Vector2 p)
    {
        (int x, int y) = WayCellOf(p);
        return _waysTaken.TryGetValue((team, x, y), out var c) ? c.Count * MathF.Exp(-(float)(_now - c.At) / RouteT.CrowdFadeS) : 0f;
    }

    /// <summary>Smooth noise over the ground, 0 to 1, its own for every seed.</summary>
    internal static float GroundTaste(ulong seed, Vector2 p, float cell)
    {
        float fx = p.X / cell, fy = p.Y / cell;
        int x = (int)MathF.Floor(fx), y = (int)MathF.Floor(fy);
        float tx = fx - x, ty = fy - y;
        tx = tx * tx * (3 - 2 * tx);
        ty = ty * ty * (3 - 2 * ty);
        static float At(ulong s, int x, int y)
        {
            ulong h = s ^ ((ulong)(uint)x * 0x9E3779B97F4A7C15UL) ^ ((ulong)(uint)y * 0xC2B2AE3D27D4EB4FUL);
            h = (h ^ (h >> 30)) * 0xBF58476D1CE4E5B9UL;
            h = (h ^ (h >> 27)) * 0x94D049BB133111EBUL;
            return (h >> 40) / (float)(1 << 24);
        }
        float low = At(seed, x, y) * (1 - tx) + At(seed, x + 1, y) * tx, high = At(seed, x, y + 1) * (1 - tx) + At(seed, x + 1, y + 1) * tx;
        return low * (1 - ty) + high * ty;
    }

    /// <summary>How far from the shortest way this player strays, 0.2 to 3: the nosy, the sly, flankers and loners most.</summary>
    internal float Strays(Agent a)
    {
        float s = 0.5f + 0.8f * a.Char.Nosy + 0.6f * a.Char.Sly + PersonaHash.Float(a.P.Seed, "way_strays", -0.2f, 0.6f);
        if (a.P.Archetype == PlayArchetype.Flanker)
            s += 1f;
        else if (a.P.Archetype == PlayArchetype.Rusher)
            s *= 0.6f;
        if (a.LoneWolf)
            s += 0.8f;
        else if (a.Party < 0)
            s += 0.3f;
        return Math.Clamp(s * RouteT.Stray, 0.2f, 3f);
    }

    /// <summary>How much it minds going where the enemy was lately met: 0 for the bold, about 2 for the timid and the sly.</summary>
    private float MindsDanger(Agent a) =>
        Math.Clamp(1.5f * (1f - a.P.Nerve) + 0.8f * a.Char.Sly - 0.6f * a.P.Aggression - 0.5f * FeltDrive(a), 0f, 2f);

    /// <summary>
    /// Steers a far walk along the player's own way, asking for one first. False
    /// while it has none (close by, still being worked out, no way): the caller
    /// steers as it did before.
    /// </summary>
    private bool OwnWaySteer(Agent a, Vector2 position, Vector2 to, float toZ, float direct = 0f, bool hurried = false, bool breach = false)
    {
        if (!RoutesOn)
            return false;
        float left = Vector2.Distance(position, to);
        if (a.OwnWay.Count > 0)
        {
            if (Vector2.DistanceSquared(a.OwnWayTo, to) > 6f * 6f || left < RouteT.HandOverM || a.StuckRun >= 2)
                DropOwnWay(a, a.StuckRun >= 2 ? 10f : 0f);
            else if (FollowOwnWay(a, position))
            {
                if (!hurried && a.OwnWayJob is null && EnemyOnTheWay(a, position))
                {
                    // It walks on along the old one until the new one is there.
                    Stats.OwnWayNews++;
                    AskOwnWay(a, position, to, toZ, direct, false, breach);
                }
                CollectOwnWay(a, to);
                return true;
            }
            else
            {
                Stats.OwnWayLost++;
                DropOwnWay(a, 1f * (1 << Math.Min(a.OwnWayLosses++, 4)));
            }
        }
        if (a.OwnWayJob is not null)
            return CollectOwnWay(a, to) && FollowOwnWay(a, position);
        if (left >= RouteT.FromM && _now >= a.OwnWayRetryAt)
            AskOwnWay(a, position, to, toZ, direct, hurried, breach); // sets off the usual way meanwhile
        return false;
    }

    private static void DropOwnWay(Agent a, float waitS, double now)
    {
        a.OwnWay.Clear();
        a.OwnWayIndex = 0;
        a.OwnWayJob = null;
        a.OwnWayRetryAt = now + waitS;
    }

    private void DropOwnWay(Agent a, float waitS) => DropOwnWay(a, waitS, _now);

    /// <summary>[guess] Ticks from asking to taking up an own way (half a second), and the most asked for at once.</summary>
    private const uint OwnWayTicks = 15;
    private const int OwnWaysAtOnce = 8;
    private readonly Queue<uint> _ownWaysDue = [];

    /// <summary>What one search needs to know, copied when it is asked for: the worker must not look at the world.</summary>
    private sealed record WayTaste(ulong Habit, ulong Life, float Strays, float Crowd, float Minds, Vector2 KilledFrom, bool Sore,
        Dictionary<(int, int), float> Taken, (Vector2 At, float Weight)[] Heat, float HeatReach, float SoreReach)
    {
        /// <summary>The level in 4 m squares, row by row, 0 where not worked out yet (a cost is 1 or more). One a thread: a search asks for tens of thousands.</summary>
        [ThreadStatic] private static float[]? _cells;

        /// <summary>How many times its length a stretch counts, worked out once per 4 m of ground.</summary>
        public Func<Vector2, float> Cost(GridMap map, float scale)
        {
            int left = (int)MathF.Floor(map.Origin.X / 4f), low = (int)MathF.Floor(map.Origin.Y / 4f);
            int wide = (int)(map.WorldWidth / 4f) + 2, size = wide * ((int)(map.WorldHeight / 4f) + 2);
            if (_cells is null || _cells.Length < size)
                _cells = new float[size];
            else
                Array.Clear(_cells, 0, size);
            float[] cells = _cells;
            return p =>
            {
                int x = (int)MathF.Floor(p.X / 4f), y = (int)MathF.Floor(p.Y / 4f), column = x - left, i = (y - low) * wide + column;
                bool kept = (uint)column < (uint)wide && (uint)i < (uint)size; // floor beyond the map's edge is worked out each time
                if (kept && cells[i] > 0)
                    return cells[i];
                Vector2 at = new(x * 4f + 2f, y * 4f + 2f);
                float taste = 0.6f * GroundTaste(Habit, at, 45f) + 0.4f * GroundTaste(Life, at, 28f);
                float cost = 1f + Strays * scale * 2f * Math.Clamp((taste - 0.25f) * 2f, 0f, 1f)
                    + Crowd * MathF.Min(Taken.GetValueOrDefault(WayCellOf(at)), 6f) * 0.35f;
                float heat = 0;
                foreach ((Vector2 h, float w) in Heat)
                    heat += w * MathF.Exp(-Vector2.DistanceSquared(h, at) / (HeatReach * HeatReach));
                cost += Minds * MathF.Min(heat, 2f);
                if (Sore)
                    cost += 1.5f * MathF.Exp(-Vector2.DistanceSquared(at, KilledFrom) / (SoreReach * SoreReach));
                if (kept)
                    cells[i] = cost;
                return cost;
            };
        }
    }

    private void AskOwnWay(Agent a, Vector2 position, Vector2 to, float toZ, float direct, bool hurried, bool breach)
    {
        while (_ownWaysDue.Count > 0 && _ownWaysDue.Peek() <= _tick)
            _ownWaysDue.Dequeue();
        if (_closed || _ownWaysDue.Count >= OwnWaysAtOnce)
            return;
        CancellationToken ct;
        try
        {
            ct = _cts.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        bool together = a.Party >= 0 && !a.LoneWolf;
        // Friends share a taste, so they set out the same way; its own is half habit, half this life.
        ulong habit = PersonaHash.Hash(together ? (ulong)a.Party * 7919UL + _options.Seed : a.P.Seed, "way_habit");
        Dictionary<(int, int), float> taken = [];
        foreach (((byte team, int x, int y), (float count, double at)) in _waysTaken)
            if (team == a.Team && _now - at < 3 * RouteT.CrowdFadeS)
                taken[(x, y)] = count * MathF.Exp(-(float)(_now - at) / RouteT.CrowdFadeS);
        float minds = hurried ? 0f : MindsDanger(a);
        List<(Vector2, float)> heat = [];
        if (minds > 0.05f)
            foreach (Contact c in _contacts)
                if (c.Team == a.Team && _now - c.At < 3 * ContactFade)
                    heat.Add((c.Position, MathF.Exp(-(float)(_now - c.At) / ContactFade)));
        if (minds > 0.05f)
            AddFallHeat(a, heat); // World.UnderFire.cs
        float strays = Strays(a) * (hurried ? 0.25f : 1f);
        WayTaste taste = new(habit, PersonaHash.Hash(habit, "way_life", together ? (int)(_now / 90) : a.Lives), strays,
            RouteT.Crowd * (together ? 0.5f : a.LoneWolf ? 1.6f : 1f), minds, a.KilledFrom,
            a.KilledFrom != default && !hurried && a.Char.Stubborn < 0.6f && a.Char.Spiteful < 0.7f, taken, [.. heat], ContactReach, Scaled(25f));
        if (!(direct > 0) || !float.IsFinite(direct))
            direct = 1.3f * Vector2.Distance(position, to);
        // Out of the way, not the grand tour.
        float longest = direct * (1.3f + 0.25f * strays) + 15f;
        float wave = PersonaHash.Float(a.P.Seed, "way_wave", 35f, 80f);
        float swing = RouteT.BendM * (0.25f + PersonaHash.Unit(a.P.Seed, "way_swing")), phase = IndivRange(a, 0f, wave);
        Vector3 feet = Feet(a), end = new(to, toZ);
        GridMap map = _map;
        NavOverlaySnapshot? overlay = OverlayOf(a.Team, feet);
        Stats.PathRequests++;
        a.OwnWayTo = to;
        a.OwnWayJobTick = _tick + OwnWayTicks;
        _ownWaysDue.Enqueue(a.OwnWayJobTick);
        a.OwnWayJob = System.Threading.Tasks.Task.Run(() => SearchOwnWay(map, overlay, feet, end, breach, taste, longest, swing, wave, phase, ct), ct);
    }

    /// <summary>On a worker thread: the way by this taste, a tamer one if that is too long, bent.</summary>
    private static List<Vector3>? SearchOwnWay(GridMap map, NavOverlaySnapshot? overlay, Vector3 feet, Vector3 end, bool breach, WayTaste taste,
        float longest, float swing, float wave, float phase, CancellationToken ct)
    {
        List<Vector3> corners = [];
        NavMap nav = map.Nav!;
        if (!nav.FindPath(feet, end, corners, ct, overlay, breach, taste: taste.Cost(map, 1f)))
        {
            // A structure's own place can be floor that joins nothing (inside it): beside it does, on this side first.
            // Asking about floor that joins nothing costs no search.
            Vector3 beside = default;
            float yaw = MathF.Atan2(feet.Y - end.Y, feet.X - end.X);
            for (int k = 0; k < 24 && beside == default; k++)
            {
                float turn = yaw + (k % 8 + 1) / 2 * (k % 2 == 0 ? 1 : -1) * MathF.PI / 4;
                Vector3 want = end + new Vector3(MathF.Cos(turn), MathF.Sin(turn), 0) * (4f + 4f * (k / 8));
                if (map.SnapToFloor(want, out Vector3 floor, overlay) && Vector3.DistanceSquared(floor, want) < 4f * 4f
                    && nav.FindPath(feet, floor, corners, ct, overlay, breach, taste: taste.Cost(map, 1f)))
                    beside = floor;
            }
            if (beside == default)
                return null;
            end = beside;
        }
        float length = 0;
        Vector3 at = feet;
        foreach (Vector3 c in corners)
        {
            length += Vector3.Distance(at, c);
            at = c;
        }
        // Too long a way round: a tamer one.
        if (length > longest && !nav.FindPath(feet, end, corners, ct, overlay, breach, taste: taste.Cost(map, 0.35f)))
            return null;
        KeepOffCorners(map, overlay, corners, feet);
        List<Vector3> way = BendWay(map, overlay, corners, feet, swing, wave, phase);
        overlay?.KeepInside(feet, way); // a bend by the border of its side's ground may lean over it
        return way;
    }

    /// <summary>
    /// The mesh turns a route exactly at the edge of what can be walked, where a
    /// step to the side is a wall. A person takes the corner wide: about a metre
    /// off it where there is room.
    /// </summary>
    private static void KeepOffCorners(GridMap map, NavOverlaySnapshot? overlay, List<Vector3> corners, Vector3 feet)
    {
        if (corners.Count < 2)
            return;
        Vector3[] was = [.. corners];
        // A corner's place that far to the outside of its turn, by the route as it was (a corner cut at a slant is two, close
        // together); itself when there is no turn or no room, or at a ledge or ladder.
        Vector3 Off(int i, float d)
        {
            Vector3 at = was[i];
            if (i + 1 >= was.Length || map.Nav!.TraversalLinkAt(at, 1f, out _))
                return at;
            Vector2 come = Flat(at) - Flat(i > 0 ? was[i - 1] : feet), go = Flat(was[i + 1]) - Flat(at);
            if (come.LengthSquared() < 0.01f || go.LengthSquared() < 0.01f)
                return at;
            Vector2 off = Vector2.Normalize(come) - Vector2.Normalize(go);
            if (off.LengthSquared() < 1e-4f)
                return at;
            Vector2 want = Flat(at) + Vector2.Normalize(off) * d;
            return map.SnapToFloor(new Vector3(want, at.Z), out Vector3 floor, overlay) && Vector2.DistanceSquared(Flat(floor), want) <= 0.01f ? floor : at;
        }
        // A corner stands on its wall's edge, where a straight walk right up to it just fails: to a hand's breadth short of it.
        bool Walk(Vector3 from, Vector3 to)
        {
            float far = Vector2.Distance(Flat(from), Flat(to));
            return far < 0.2f || map.ClearPath(from, Vector3.Lerp(from, to, 1 - 0.15f / far), overlay);
        }
        for (int i = 0; i + 1 < was.Length; i++)
        {
            Vector3 before = i > 0 ? corners[i - 1] : feet;
            for (float d = 1.2f; d > 0.3f; d -= 0.4f)
            {
                Vector3 floor = Off(i, d);
                if (floor == was[i])
                    continue;
                if (MathF.Abs(floor.Z - was[i].Z) < 0.5f && Walk(before, floor) && Walk(floor, was[i + 1]))
                {
                    corners[i] = floor;
                    break;
                }
            }
        }
        // Those it can now walk straight past go.
        for (int i = corners.Count - 2; i >= 0; i--)
            if (!map.Nav!.TraversalLinkAt(corners[i], 1f, out _) && map.ClearPath(i > 0 ? corners[i - 1] : feet, corners[i + 1], overlay))
                corners.RemoveAt(i);
    }

    /// <summary>Takes up the way asked for once its tick has come; true when it now has one to the place it wants.</summary>
    private bool CollectOwnWay(Agent a, Vector2 to)
    {
        if (a.OwnWayJob is not { } job || _tick < a.OwnWayJobTick)
            return false;
        if (!job.IsCompleted && _options.WaitForDriveRoutes)
            System.Threading.Tasks.Task.WaitAny([job], 5000);
        if (!job.IsCompleted)
            return false;
        a.OwnWayJob = null;
        List<Vector3>? way = job.IsCompletedSuccessfully ? job.Result : null;
        _ = job.Exception;
        if (way is not { Count: > 1 })
        {
            Stats.PathFailures++;
            Stats.OwnWayFails++;
            a.OwnWayRetryAt = _now + 20;
            return false;
        }
        if (Vector2.DistanceSquared(a.OwnWayTo, to) > 6f * 6f)
            return false; // wants to be elsewhere by now
        a.OwnWay.Clear();
        a.OwnWay.AddRange(way);
        // It has walked on since it asked: joined where it is by now, not back at the start.
        Vector2 here = Flat(Feet(a));
        float close = float.MaxValue, walked = 0;
        for (int k = 1; k < way.Count && walked < 25f; k++)
        {
            Vector2 start = Flat(way[k - 1]), leg = Flat(way[k]) - start;
            float t = leg.LengthSquared() < 0.01f ? 1 : Math.Clamp(Vector2.Dot(here - start, leg) / leg.LengthSquared(), 0, 1);
            float d = Vector2.Distance(here, start + leg * t);
            if (d < close - 0.5f)
                (close, a.OwnWayIndex) = (d, k);
            walked += leg.Length();
        }
        a.OwnWayThinkAt = _now + IndivRange(a, 4f, 9f);
        Stats.OwnWays++;
        // It counts as taken from now on.
        (int, int) last = (int.MinValue, 0);
        Vector3 from = Feet(a);
        foreach (Vector3 p in way)
        {
            int steps = Math.Max(1, (int)(Vector3.Distance(from, p) / (WayCell * 0.5f)));
            for (int i = 1; i <= steps; i++)
            {
                Vector2 on = Flat(Vector3.Lerp(from, p, i / (float)steps));
                (int X, int Y) cell = WayCellOf(on);
                if (cell == last)
                    continue;
                last = cell;
                _waysTaken[(a.Team, cell.X, cell.Y)] = (WayTaken(a.Team, on) + 1f, _now);
            }
            from = p;
        }
        return true;
    }

    /// <summary>
    /// The route's corners with places between them on the long straights,
    /// swung to one side and the other, as wide as this player's habit. Only
    /// where the floor allows; the corners themselves stay.
    /// </summary>
    private static List<Vector3> BendWay(GridMap map, NavOverlaySnapshot? overlay, List<Vector3> corners, Vector3 feet, float swing, float wave, float walked)
    {
        List<Vector3> way = [feet];
        Vector3 from = feet, previous = feet;
        foreach (Vector3 corner in corners)
        {
            Vector2 along = Flat(corner) - Flat(from);
            float length = along.Length();
            int parts = (int)(length / 9f);
            Vector2 side = length > 0.1f ? new Vector2(-along.Y, along.X) / length : default;
            int kept = way.Count;
            for (int k = 1; k < parts; k++)
            {
                float t = k / (float)parts;
                Vector3 straight = Vector3.Lerp(from, corner, t);
                float room = MathF.Min(1f, MathF.Min(t, 1 - t) * length / 14f);
                float off = swing * room * MathF.Sin((walked + t * length) * MathF.Tau / wave);
                for (int half = 0; half < 2; half++, off *= 0.45f)
                {
                    Vector2 want = Flat(straight) + side * off;
                    if (!map.SnapToFloor(new Vector3(want, straight.Z), out Vector3 floor, overlay) || Vector2.DistanceSquared(Flat(floor), want) > 1f
                        || !map.ClearPath(previous, floor, overlay))
                        continue;
                    way.Add(floor);
                    previous = floor;
                    break;
                }
            }
            // The corner must be in reach from the last bend; bends that spoil that go.
            while (way.Count > kept && !map.ClearPath(way[^1], corner, overlay))
                way.RemoveAt(way.Count - 1);
            way.Add(corner);
            walked += length;
            from = previous = corner;
        }
        return way;
    }

    /// <summary>
    /// On along the way; the place it has got to on it never goes back. The
    /// first entry is where it was asked from, so every place has a leg to it.
    /// </summary>
    private bool FollowOwnWay(Agent a, Vector2 position)
    {
        Vector3 feet = Feet(a);
        List<Vector3> way = a.OwnWay;
        a.OwnWayIndex = Math.Max(1, a.OwnWayIndex);
        if (way.Count < 2)
            return false;
        while (a.OwnWayIndex < way.Count - 1)
        {
            float d2 = Vector2.DistanceSquared(position, Flat(way[a.OwnWayIndex]));
            Vector3 next = way[a.OwnWayIndex + 1];
            // Down off the ledge this was the edge of: behind it, though it is right beside.
            if (d2 < 3f * 3f && way[a.OwnWayIndex].Z - feet.Z > 0.4f && next.Z < feet.Z + 0.4f && Vector2.DistanceSquared(position, Flat(next)) < 3f * 3f)
            {
                a.OwnWayIndex++;
                continue;
            }
            // Round the corner before it counts as passed: what lies behind it is in reach from here, or it is right on it.
            if (d2 >= 0.2f && !(d2 < 5f * 5f && MapClearPath(feet, way[a.OwnWayIndex + 1], team: a.Team)))
                break;
            a.OwnWayIndex++;
        }
        if (MapOpenLine(feet, way[a.OwnWayIndex]))
        {
            a.Steer = Flat(way[a.OwnWayIndex]);
            return true;
        }
        // On a leg it is on the way, whatever a straight look says (an edge to step down, a gate to open, a slope): on to its
        // end. A little beside one, back onto it just ahead.
        int leg = -1;
        float beside = 6f, along = 0, off = 0;
        Vector3 nearestOn = default;
        for (int k = a.OwnWayIndex; k < Math.Min(way.Count, a.OwnWayIndex + 5); k++)
        {
            Vector2 from = Flat(way[k - 1]), to = Flat(way[k]) - from;
            float length = to.Length(), t = length < 0.1f ? 1 : Math.Clamp(Vector2.Dot(position - from, to) / (length * length), 0, 1);
            Vector3 on = Vector3.Lerp(way[k - 1], way[k], t);
            float d = Vector2.Distance(position, Flat(on));
            if (d < beside && MathF.Abs(on.Z - feet.Z) < 2.5f)
                (leg, beside, nearestOn, along, off) = (k, d, on, length < 0.1f ? 1 : MathF.Min(1, t + 2f / length), MathF.Abs(on.Z - feet.Z));
        }
        // On a shelf below or above the way it is not beside it, however near it looks from above.
        if (leg > 0 && (off < 0.5f || beside >= 0.8f))
        {
            bool onIt = beside < 0.8f && a.StuckRun == 0; // stuck there once: the straight look was right
            // Over a ledge it goes down where the way does: in line with it first.
            Vector3 edge = way[leg - 1];
            if (onIt && Vector2.DistanceSquared(position, Flat(edge)) is > 0.36f and < 3f * 3f && MathF.Abs(edge.Z - feet.Z) < 1f
                && edge.Z - way[leg].Z > 0.4f && _map.Nav!.TraversalLinkAt(edge, 0.3f, out _, NavMap.IsWalkOffLink))
            {
                if (!MapOpenLine(feet, edge))
                    return false; // cannot get to where it goes down: another way from here
                a.OwnWayIndex = leg;
                a.Steer = Flat(edge);
                return true;
            }
            Vector3 ahead = onIt ? way[leg] : Vector3.Lerp(way[leg - 1], way[leg], along);
            bool reach = onIt || MapOpenLine(feet, ahead);
            if (!reach)
            {
                ahead = nearestOn;
                reach = beside > 0.3f && MapOpenLine(feet, ahead);
            }
            if (reach)
            {
                a.OwnWayIndex = leg;
                a.Steer = Flat(ahead);
                return true;
            }
        }
        // Knocked wide (a fight, a push): the nearest place further on that it can walk straight to.
        int best = -1;
        float nearest = 40f;
        for (int k = a.OwnWayIndex + 1; k < Math.Min(way.Count, a.OwnWayIndex + 8); k++)
        {
            float d = Vector2.Distance(position, Flat(way[k]));
            if (d < nearest && MapOpenLine(feet, way[k]))
                (best, nearest) = (k, d);
        }
        if (best < 0)
            return false;
        a.OwnWayIndex = best;
        a.Steer = Flat(way[best]);
        return true;
    }

    /// <summary>Now and then, for those who mind: the enemy has been met on the way ahead since it was chosen, so another is looked for.</summary>
    private bool EnemyOnTheWay(Agent a, Vector2 position)
    {
        if (_now < a.OwnWayThinkAt)
            return false;
        a.OwnWayThinkAt = _now + IndivRange(a, 5f, 12f);
        if (IndivFloat(a) >= 0.5f * MindsDanger(a))
            return false;
        for (int i = a.OwnWayIndex + 1; i < Math.Min(a.OwnWay.Count, a.OwnWayIndex + 10); i++)
        {
            Vector2 p = Flat(a.OwnWay[i]);
            if (Vector2.DistanceSquared(p, position) < Scaled(30f) * Scaled(30f))
                continue; // too late to go round
            foreach (Contact c in _contacts)
                if (c.Team == a.Team && _now - c.At < 8 && Vector2.DistanceSquared(c.Position, p) < Scaled(20f) * Scaled(20f))
                    return true;
        }
        return false;
    }

    /// <summary>The walk to its objective, its own way: to its way in if it has one, else to the thing itself.</summary>
    private bool OwnWayToSite(Agent a, Vector2 position, float z)
    {
        if (!RoutesOn || !PlaysSite(a))
            return false;
        ref Site s = ref _sites[a.Site];
        if (!s.Reachable)
            return false;
        PickWayInOnce(a, position, z);
        bool hurried = StanceOf(a.Site, a.Team) == Stance.Stop || Pushing(a);
        float direct = SiteFlow(a.Site, a.Team).DistanceFrom(new Vector3(position, z));
        return float.IsFinite(direct) && (a.HasWayIn
            ? OwnWaySteer(a, position, Flat(a.WayIn), a.WayIn.Z, direct, hurried)
            : OwnWaySteer(a, position, s.Stand, s.StandZ, direct, hurried));
    }

    // ---- The first line. ----

    /// <summary>Per objective and attacking side, the structures that come before it; worked out again with every objectives message and every gate that opens or shuts.</summary>
    private readonly Dictionary<(int Site, int Team), int[]> _firstLine = [];
    /// <summary>Per side and structure (its index), a place by it and how far the walk there is from each of the side's spawns, in the order of <see cref="SpawnFloors"/>.</summary>
    private Dictionary<(int Team, int Repair), (Vector3 Place, float[] FromSpawn)> _lineWalks = [];
    /// <summary>[guess] Going by a structure may make the walk from spawn to objective this many times longer before it no longer lies on the way.</summary>
    private const float LineDetour = 1.35f;

    /// <summary>
    /// How far every side walks from its spawns to each structure valuable enough to come before an objective. A walk
    /// over the whole map for each, so done when the objectives come, one per core, not on some bot's tick.
    /// </summary>
    private void MeasureLineWalks()
    {
        _firstLine.Clear();
        _lineWalks = FirstLineOn
            ? LineWalksOf(_repairs, [.. _sites.Select(s => s.Flow)], NavOverlay, _sideFields.Keys.ToDictionary(t => t, t => _navOverlay!.SnapshotFor(t)), new ParallelOptions())
            : [];
    }

    /// <summary>The walks themselves, from what is given and nothing the match changes: any thread, once <see cref="SpawnFloors"/> is known.</summary>
    private Dictionary<(int Team, int Repair), (Vector3 Place, float[] FromSpawn)> LineWalksOf(RepairSiteState[] structures, FlowField[] toSites,
        NavOverlaySnapshot? everyone, Dictionary<int, NavOverlaySnapshot> sides, ParallelOptions cores)
    {
        Dictionary<(int Team, int Repair), (Vector3 Place, float[] FromSpawn)> found = [];
        if (toSites.Length == 0)
            return found;
        List<(int Team, int Repair, Vector3 Place)> walks = [];
        foreach (int team in SpawnFloors().Keys)
            for (int i = 0; i < structures.Length; i++)
            {
                ref RepairSiteState r = ref structures[i];
                if (r.Value >= RouteT.LineValue && FloorBy(r, toSites, everyone) is { } place)
                    walks.Add((team, i, place));
            }
        (Vector3 Place, float[] FromSpawn)[] measured = new (Vector3, float[])[walks.Count];
        Parallel.For(0, walks.Count, cores, k =>
        {
            (int team, _, Vector3 place) = walks[k];
            if (sides.TryGetValue(team, out NavOverlaySnapshot? view))
                place = OwnSideOf(team, place, view);
            FlowField to = _map.BuildFlowField(place, view ?? everyone);
            measured[k] = (place, [.. SpawnFloors()[team].Select(p => float.IsNaN(p.Z) ? float.PositiveInfinity : to.DistanceFrom(p))]);
        });
        for (int k = 0; k < walks.Count; k++)
            found[(walks[k].Team, walks[k].Repair)] = measured[k];
        return found;
    }

    /// <summary>Floor by a structure that joins the map: where it is worked from, or further out for one that cannot be (it is fought round all the same); null when there is none near.</summary>
    private Vector3? FloorBy(in RepairSiteState r, FlowField[] toSites, NavOverlaySnapshot? overlay)
    {
        if (r.Round is { Length: > 0 } round)
            return round[0];
        Vector3 stand = new(r.Stand, r.StandZ);
        if (Joins(toSites, stand))
            return stand;
        for (int k = 0; k < 24; k++)
        {
            (float sin, float cos) = MathF.SinCos(k % 8 * MathF.PI / 4);
            Vector3 want = new(r.Position + new Vector2(cos, sin) * (r.Radius + 4f * (k / 8)), r.Height);
            if (_map.SnapToFloor(want, out Vector3 floor, overlay) && Vector2.DistanceSquared(Flat(floor), Flat(want)) < 4f * 4f && Joins(toSites, floor))
                return floor;
        }
        return null;
    }

    /// <summary>Whether some objective can be walked to from a place.</summary>
    private static bool Joins(FlowField[] toSites, Vector3 p) => toSites.Any(f => float.IsFinite(f.DistanceFrom(p)));

    /// <summary>
    /// Whether a structure lies on a side's way to an objective: from one of its spawns at least, it is nearer than the
    /// objective and going by it is no great detour. One spawn is enough, as a side's spawns can lie far apart, some
    /// already past the line.
    /// </summary>
    private bool OnTheApproach(int repair, FlowField toSite, List<Vector3> spawns, int team)
    {
        if (!_lineWalks.TryGetValue((team, repair), out (Vector3 Place, float[] FromSpawn) walk))
            return false;
        float onward = toSite.DistanceFrom(walk.Place);
        for (int p = 0; p < spawns.Count; p++)
        {
            float direct = WalkFrom(toSite, spawns[p]);
            if (float.IsFinite(direct) && walk.FromSpawn[p] < direct && walk.FromSpawn[p] + onward <= LineDetour * direct)
                return true;
        }
        return false;
    }

    private static float WalkFrom(FlowField to, Vector3 spawn) => float.IsNaN(spawn.Z) ? float.PositiveInfinity : to.DistanceFrom(spawn);

    /// <summary>
    /// The valuable structures of the side that holds an objective, in its
    /// area, that stand well out from it on this side's way there: what its
    /// attack meets first. Which way it comes is not known for a side with no
    /// spawn it can walk there from: then any that stand well out.
    /// </summary>
    internal int[] FirstLineOf(int site, int team)
    {
        if (_firstLine.TryGetValue((site, team), out int[]? known))
            return known;
        FlowField toSite = SiteFlow(site, team);
        List<Vector3> spawns = SpawnFloors().GetValueOrDefault(team) ?? [];
        bool comes = spawns.Any(p => float.IsFinite(WalkFrom(toSite, p)));
        Site s = _sites[site];
        List<(int I, float Out)> found = [];
        for (int i = 0; i < _repairs.Length; i++)
        {
            ref RepairSiteState r = ref _repairs[i];
            if (r.Home != s.FirstOwner || r.Value < RouteT.LineValue
                || r.Squads is { } mine && s.Squads is { } its && !mine.Intersect(its).Any())
                continue;
            float d = Vector2.Distance(r.Position, s.Position);
            if (d >= Scaled(40f) && (!comes || OnTheApproach(i, toSite, spawns, team)))
                found.Add((i, d));
        }
        float furthest = found.Count > 0 ? found.Max(f => f.Out) : 0;
        int[] line = [.. found.Where(f => f.Out >= 0.5f * furthest).Select(f => f.I)];
        return _firstLine[(site, team)] = line;
    }

    /// <summary>Still up and theirs, whether or not there is a place to work on it: it can be fought round all the same.</summary>
    private static bool InPlace(in RepairSiteState r, byte home) => r.Home == home && r.Owner == home && r.Integrity > 0.05f;

    /// <summary>Whether this player bothers with the first line at all: most do; those out for the enemy's rear, loners and flankers often run past.</summary>
    internal bool HeedsFirstLine(Agent a)
    {
        float past = a.Agenda switch
        {
            MatchAgenda.Raider => 0.45f,
            MatchAgenda.Strategist or MatchAgenda.PlayToWin => 0.05f,
            MatchAgenda.LostNewbie => 0.25f,
            _ => 0.1f,
        };
        if (a.LoneWolf || a.P.Archetype == PlayArchetype.Flanker)
            past += 0.2f;
        return PersonaHash.Unit(a.P.Seed, "first_line") >= past;
    }

    /// <summary>
    /// An attacker at the first line in front of its objective: to a place by
    /// one of the structures still standing, a look about there, on to the
    /// next. The fights, the charges and the rockets are decided above this.
    /// False once the way is open (enough of the line down for this player),
    /// it has had enough, is past it already, or never cared.
    /// </summary>
    private bool AtFirstLine(Agent a, ref EntityRecord me, Vector2 position)
    {
        bool on = FirstLineOn && !a.FirstLineDone && StanceOf(a.Site, a.Team) == Stance.Take && !Pushing(a) && !a.Interacting && HeedsFirstLine(a);
        int[] line = on ? FirstLineOf(a.Site, a.Team) : [];
        int up = 0;
        float nearest = float.MaxValue, meanOut = 0;
        ref Site s = ref _sites[a.Site];
        foreach (int i in line)
        {
            ref RepairSiteState r = ref _repairs[i];
            if (InPlace(r, (byte)s.FirstOwner))
                up++;
            nearest = MathF.Min(nearest, Vector2.Distance(position, r.Position));
            meanOut += Vector2.Distance(r.Position, s.Position) / line.Length;
        }
        // How much of it has to be down before it goes on: a third for the hasty, most of it for the thorough.
        float need = 0.3f + 0.3f * a.Char.Dutiful + 0.2f * PersonaHash.Unit(a.P.Seed, "first_line_need");
        if (up == 0 || line.Length - up >= need * line.Length || Vector2.Distance(position, s.Position) < 0.65f * meanOut)
        {
            LeaveFirstLine(a);
            return false;
        }
        if (nearest < Scaled(70f))
        {
            // Time spent there counts, over all its lives; the stubborn hold on longest.
            a.FirstLineSpent += _tickDt;
            if (a.FirstLineSpent > RouteT.LineMinS + (RouteT.LineMaxS - RouteT.LineMinS) * (0.6f * a.Char.Stubborn + 0.4f * PersonaHash.Unit(a.P.Seed, "first_line_wait")))
            {
                a.FirstLineDone = true;
                Stats.FirstLineFedUp++;
                LeaveFirstLine(a);
                return false;
            }
        }
        bool valid = (uint)a.LineSite < (uint)_repairs.Length && Array.IndexOf(line, a.LineSite) >= 0 && InPlace(_repairs[a.LineSite], (byte)s.FirstOwner);
        if (!valid || _now >= a.LinePlaceUntil)
        {
            if (!valid || IndivFloat(a) < 0.15f + 0.35f * a.Char.Restless)
                a.LineSite = PickLineSite(a, line, (byte)s.FirstOwner, position);
            if (a.LineSite < 0 || !PickLinePlace(a, position))
            {
                // Nowhere to stand by it: the objective for now.
                LeaveFirstLine(a);
                a.LinePlaceUntil = _now + 5;
                return false;
            }
            if (!a.AtLine)
                Stats.FirstLineStays++;
            a.AtLine = true;
            a.HasSteer = false;
        }
        if (!a.AtLine)
            return false; // none found a moment ago
        Stats.FirstLineTicks++;
        return AtItsPlace(a, ref me, position, _repairs[a.LineSite].Position, nearest);
    }

    /// <summary>Walks to the place it picked (<c>LinePlace</c>), stands there a moment and looks about, toward <paramref name="watch"/> when nothing is known.</summary>
    private bool AtItsPlace(Agent a, ref EntityRecord me, Vector2 position, Vector2 watch, float nearest)
    {
        a.LineSeenAt = _now;
        if (Vector2.DistanceSquared(position, a.LinePlace) > 2.25f)
        {
            if (a.StuckRun >= 3)
            {
                a.LinePlaceUntil = 0;
                a.StuckRun = 0;
            }
            Travel(a, ref me, position);
            if (nearest < Scaled(30f) && MannerNow(a) != AttackManner.Rush)
                a.Intent.Sprint = false;
            return true;
        }
        // There: a look about, over at the structure and where they come from.
        if (!a.LineArrived)
        {
            a.LineArrived = true;
            a.LinePlaceUntil = _now + IndivRange(a, 2.5f, 9f) * DwellMult(a);
        }
        a.StuckReference = position;
        a.StuckCheckAt = _now + 1;
        a.Intent.Move = default;
        a.Intent.Speed = 0;
        a.Intent.Sprint = false;
        if (_bitCrouch != 0 && PersonaHash.Unit(a.P.Seed, "line_crouch") > a.P.Aggression)
            a.Intent.Crouch = true;
        if (_now >= a.ScanUntil)
        {
            Vector2 at = watch - position;
            float reach = AgentFlowReach(a);
            float centre = FlowBearing(a.Team, new Vector3(position, me.Z + EyeHeight), 0f, reach, out float yaw, out float strength) && strength > 0.05f
                ? yaw : MathF.Atan2(at.Y, at.X);
            a.ScanYaw = PickFlowGlance(a, ref me, position, centre, 0f, reach);
            a.ScanUntil = _now + IndivRange(a, 0.8f, 2.4f) / (0.5f + a.P.ScanHabit);
            NewScanPitch(a, position, me.Z, 20f);
        }
        Vector2 drift = EyeDrift(a);
        a.Intent.HasLook = true;
        a.Intent.LookPoint = LookAlong(position, me.Z, a.ScanYaw + drift.X, a.ScanPitch + drift.Y);
        return true;
    }

    /// <summary>At the line, or away from it for a moment (a fight, a charge); not someone who has gone on to other things.</summary>
    internal bool StaysAtLine(Agent a) => a.AtLine && a.Alive && _now - a.LineSeenAt < 20;

    private void LeaveFirstLine(Agent a)
    {
        if (!a.AtLine)
            return;
        a.AtLine = false;
        a.LineSite = -1;
        a.LinePlaceUntil = 0;
        a.HasSteer = false;
        a.Path.Clear();
        a.HuntFlow = null;
        DropOwnWay(a, 0f);
    }

    /// <summary>Which structure of the line: near, not already swarmed by its side, to its taste, and where its friends are.</summary>
    private int PickLineSite(Agent a, int[] line, byte home, Vector2 position)
    {
        int best = -1;
        float bestScore = 0;
        foreach (int i in line)
        {
            ref RepairSiteState r = ref _repairs[i];
            if (!InPlace(r, home))
                continue;
            int there = 0, friends = 0;
            foreach (Agent o in _agents)
                if (o != a && o.Alive && o.Team == a.Team && StaysAtLine(o) && o.LineSite == i)
                {
                    there++;
                    if (a.Party >= 0 && o.Party == a.Party)
                        friends++;
                }
            float score = Taste(a, "taste_line", 0.5f, r.Id) * LaneWeight(a, r.Squads) * (0.7f + 0.6f * IndivFloat(a))
                * (1f + 1.5f * friends) / (1f + 0.25f * there) / (1f + Vector2.Distance(position, r.Position) / Scaled(90f));
            if (score > bestScore)
                (best, bestScore) = (i, score);
        }
        return best;
    }

    /// <summary>A place to fight from by that structure: in close for those who rush, well off for those who hang back, on this side of it or round the side.</summary>
    private bool PickLinePlace(Agent a, Vector2 position)
    {
        ref RepairSiteState r = ref _repairs[a.LineSite];
        (float low, float high) = MannerNow(a) switch
        {
            AttackManner.Rush => (6f, 18f),
            AttackManner.HangBack => (Scaled(32f), Scaled(60f)),
            _ => (Scaled(14f), Scaled(34f)),
        };
        Vector2 here = position - r.Position;
        return PickPlaceBy(a, position, new Vector3(r.Position, r.Reachable ? r.StandZ : r.Height), r.Height, low, high,
            MathF.Atan2(here.Y, here.X), 0.5f + 0.7f * a.Char.Sly);
    }

    /// <summary>A free place to stand between two distances of something, about a direction from it, that joins the objective.</summary>
    private bool PickPlaceBy(Agent a, Vector2 position, Vector3 by, float otherZ, float low, float high, float toward, float wide)
    {
        for (int attempt = 0; attempt < 14; attempt++)
        {
            float yaw = toward + (IndivFloat(a) + IndivFloat(a) - 1f) * 2f * wide;
            Vector2 want = Flat(by) + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * IndivRange(a, low, high);
            float z = (attempt % 3) switch { 0 => by.Z, 1 => Feet(a).Z, _ => otherZ };
            if (!MapSnapToFloor(new Vector3(want, z), out Vector3 floor) || Vector2.DistanceSquared(Flat(floor), want) > 3f * 3f
                || !MapStandable(floor, team: a.Team) || InVehicleHull(Flat(floor)) || !float.IsFinite(SiteFlow(a.Site, a.Team).DistanceFrom(floor)))
                continue;
            bool taken = false;
            foreach (Agent o in _agents)
                taken |= o != a && StaysAtLine(o) && o.Team == a.Team && Vector2.DistanceSquared(o.LinePlace, Flat(floor)) < 4f * 4f;
            if (taken)
                continue;
            a.LinePlace = Flat(floor);
            a.LinePlaceZ = floor.Z;
            a.LineArrived = false;
            // Given up if it takes much longer than the walk.
            a.LinePlaceUntil = _now + 10 + Vector2.Distance(position, a.LinePlace) / 2f;
            return true;
        }
        return false;
    }

    // ---- Something to be brought in. ----

    /// <summary>The vehicle a side is bringing to an objective, while there is one and it is not there yet.</summary>
    private bool CarriedFor(int site, byte team, out Vector3 at)
    {
        at = default;
        if ((uint)site >= (uint)_sites.Length || _sites[site].Carry == 0 || !FirstLineOn || StanceOf(site, team) != Stance.Take)
            return false;
        foreach (VehicleState v in _vehicleList)
            if (v.Id == _sites[site].Carry && v.EntityIndex >= 0) // a wreck too: it is put right where it lies
            {
                at = VehicleAt(v);
                return Vector2.Distance(Flat(at), _sites[site].Position) > _sites[site].Radius + 4f;
            }
        return false;
    }

    /// <summary>
    /// Its objective is where a vehicle is to be brought: it goes with the
    /// vehicle, not to the place it is to arrive at, where a crowd of its side
    /// used to stand and wait, far from the fight the vehicle has to come
    /// through. False when there is none to go with.
    /// </summary>
    private bool GoesWithCarried(Agent a, ref EntityRecord me, Vector2 position)
    {
        if (!CarriedFor(a.Site, a.Team, out Vector3 at))
        {
            LeaveFirstLine(a);
            return false;
        }
        ref Site s = ref _sites[a.Site];
        if (!a.AtLine || a.LineSite >= 0 || _now >= a.LinePlaceUntil || Vector2.DistanceSquared(a.LineBy, Flat(at)) > Scaled(20f) * Scaled(20f))
        {
            if (_now < a.LinePlaceUntil && !a.AtLine)
                return false; // found nowhere a moment ago
            // To either side of it, out of its way; the bold further out.
            Vector2 way = s.Position - Flat(at);
            float side = MathF.Atan2(way.Y, way.X) + (IndivFloat(a) < 0.5f ? 1.4f : -1.4f);
            if (!PickPlaceBy(a, position, at, Feet(a).Z, 7f, Scaled(16f + 18f * a.P.Aggression), side, 0.35f + 0.25f * a.Char.Restless))
            {
                LeaveFirstLine(a);
                a.LinePlaceUntil = _now + 5;
                return false;
            }
            if (!a.AtLine || a.LineSite >= 0)
                Stats.CarriedStays++;
            a.AtLine = true;
            a.LineSite = -1;
            a.LineBy = Flat(at);
            a.HasSteer = false;
        }
        Stats.CarriedTicks++;
        return AtItsPlace(a, ref me, position, s.Position, Vector2.Distance(position, Flat(at)));
    }
}
