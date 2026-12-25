using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>One bend of a track, as a car of one kind meets it: where it begins, is tightest and ends, by index along the track.</summary>
/// <param name="Side">+1 for a left-hander, −1 for a right-hander.</param>
/// <param name="RadiusM">How tight the quick way round it is.</param>
/// <param name="TurnRad">How far round it goes, always above 0.</param>
internal readonly record struct TrackCorner(int From, int Apex, int To, int Side, float RadiusM, float TurnRad);

/// <summary>The quick way round for one kind of car, with what it takes to drive it: how fast each point can be taken, and the bends.</summary>
internal sealed class TrackLine
{
    public required RacingLine Line { get; init; }
    public required DriveSpec Car { get; init; }
    /// <summary>The fastest each point can be held at with all the grip there is, m/s, whatever comes after; the car's top speed where nothing limits it.</summary>
    public required float[] Limit { get; init; }
    public required TrackCorner[] Corners { get; init; }
    /// <summary>For each point the bend it is in, or the next one there is; -1 where none is left.</summary>
    public required int[] CornerAt { get; init; }
    public required float Grip { get; init; }

    /// <summary>In a bend, rather than on the way to one.</summary>
    public bool InCorner(int i) => CornerAt[i] is >= 0 and var c && Line.Ahead(Corners[c].From, i) >= 0 && Line.Ahead(i, Corners[c].To) >= 0;
}

/// <summary>
/// The way along a track the game tells of in full (V2-K): where a car is on it, the quick way round, and the bends. A place on a track is
/// how far along it and how far to the left of its middle; from the start line, behind which a grid stands, that is less than nothing.
/// </summary>
internal sealed class TrackNavigator : ISpatialNavigator
{
    /// <summary>The side pull a car holds when the game does not say, m/s². [guess: an ordinary road car's]</summary>
    private const float UsualGrip = 8f;

    public SplineTrackMap Map { get; }
    /// <summary>The middle of the road at even steps, the way along it and to its left (unit), half its width, and how it bends (+ left, 1/m).</summary>
    public readonly Vector3[] Middle;
    public readonly Vector2[] Along, Side;
    public readonly float[] Half, Bend;
    public readonly float StepM, LengthM;
    public readonly bool Closed;
    public int Count => Middle.Length;

    private readonly List<Vector3> _road;
    private readonly Dictionary<(float, float, float, float, float, float), TrackLine> _lines = [];
    private Vector3[] _gates = [];
    private float[] _wide = [];

    public TrackNavigator(SplineTrackMap map)
    {
        (Map, Closed, _road) = (map, map.Closed, [.. map.Middle]);
        RacingLine line = Build(new DriveSpec());
        (Middle, Side, StepM) = (line.Middle, line.Side, line.StepM);
        LengthM = StepM * (Closed ? Count : Count - 1);
        Along = [.. Side.Select(s => new Vector2(s.Y, -s.X))];
        Half = [.. Enumerable.Range(0, Count).Select(HalfAt)];
        Bend = [.. Enumerable.Range(0, Count).Select(i => WrapAngle(Angle(Along[Wrap(i + 1)]) - Angle(Along[Wrap(i - 1)])) / (2 * StepM))];
    }

    public int Wrap(int i) => Closed ? (i % Count + Count) % Count : Math.Clamp(i, 0, Count - 1);
    private static float Angle(Vector2 v) => MathF.Atan2(v.Y, v.X);
    private static float WrapAngle(float a) => MathF.IEEERemainder(a, 2 * MathF.PI);
    private float HalfAt(int i) => Map.Half[Math.Clamp((int)MathF.Round(i * StepM / Map.StepM), 0, Map.Half.Length - 1)];

    /// <summary>What a race asks for: the points it must be driven through, each with half the width it may be passed in. The lines are worked out again.</summary>
    public void SetGates(IReadOnlyList<float[]> points)
    {
        Vector3[] gates = [.. points.Select(p => new Vector3(p[0], p[1], p.Length > 2 ? p[2] : 0))];
        float[] wide = [.. points.Select((p, i) => p.Length > 3 && p[3] > 0 ? p[3] : Half[Locate(new Vector2(gates[i].X, gates[i].Y), -1).At])];
        if (gates.AsSpan().SequenceEqual(_gates) && wide.AsSpan().SequenceEqual(_wide))
            return;
        (_gates, _wide) = (gates, wide);
        _lines.Clear();
    }

    /// <summary>The quick way round for a car, worked out the first time it is asked for.</summary>
    public TrackLine For(DriveSpec car)
    {
        var key = (car.TopSpeedMs, car.BrakeMs2, car.TurnRadiusM, car.MaxYawDegS, car.WidthM, car.LateralMs2 ?? 0);
        if (_lines.TryGetValue(key, out TrackLine? known))
            return known;
        RacingLine line = Build(car);
        float grip = car.LateralMs2 is > 0 and var g ? g : UsualGrip, yaw = MathF.Max(0.1f, car.MaxYawDegS * MathF.PI / 180f);
        float[] limit = [.. line.Bend.Select(b => MathF.Abs(b) is var k && k < 1e-4f ? car.TopSpeedMs : MathF.Min(car.TopSpeedMs, MathF.Min(MathF.Sqrt(grip / k), yaw / k)))];
        TrackCorner[] corners = CornersOf(line, limit, car.TopSpeedMs);
        int[] at = new int[Count];
        Array.Fill(at, -1);
        for (int c = 0; c < corners.Length; c++)
        {
            // Back from its end to the end of the one before it.
            int before = corners.Length > 1 && (Closed || c > 0) ? corners[(c + corners.Length - 1) % corners.Length].To : -1;
            for (int k = 0; k < Count && (Closed || corners[c].To - k >= 0) && (k == 0 || Wrap(corners[c].To - k) != before); k++)
                at[Wrap(corners[c].To - k)] = c;
        }
        return _lines[key] = new TrackLine { Line = line, Car = car, Limit = limit, Corners = corners, CornerAt = at, Grip = grip };
    }

    private RacingLine Build(DriveSpec car)
    {
        // One gate more, as wide as the road is anywhere, so that narrow gates do not narrow the road between them.
        Vector3[] gates = [.. _gates, _road[0]];
        float[] wide = [.. _wide, Map.Half.Max()];
        RacingLine.Car can = new(car.WidthM / 2, car.TopSpeedMs, car.LateralMs2 ?? UsualGrip, car.BrakeMs2, car.TurnRadiusM, car.MaxYawDegS * MathF.PI / 180f, false);
        return RacingLine.Build(_road, gates, wide, Closed, can, OnRoad) ?? throw new ArgumentException("a track too short to race on");
    }

    /// <summary>Whether somewhere abreast of a point on the middle is still on the road.</summary>
    private bool OnRoad(Vector3 middle, Vector3 to)
    {
        int nearest = 0;
        float best = float.MaxValue;
        for (int i = 0; i < Map.Middle.Length; i++)
            if (Vector3.DistanceSquared(Map.Middle[i], middle) is var d && d < best)
                (nearest, best) = (i, d);
        return Vector2.DistanceSquared(new(middle.X, middle.Y), new(to.X, to.Y)) <= Map.Half[nearest] * Map.Half[nearest];
    }

    /// <summary>Where the quick way bends enough to have to slow for it, or would if the car were any quicker; short breaks between two bends the same way are part of them.</summary>
    private TrackCorner[] CornersOf(RacingLine line, float[] limit, float top)
    {
        const float slows = 0.92f; // of the top speed
        int n = Count, start = 0;
        if (Closed)
        {
            while (start < n && limit[start] < slows * top)
                start++; // not in the middle of a bend
            if (start == n)
                start = 0;
        }
        List<TrackCorner> found = [];
        for (int k = 0; k < n; k++)
        {
            int i = Wrap(start + k);
            if (limit[i] >= slows * top || !Closed && start + k >= n)
                continue;
            int side = line.Bend[i] > 0 ? 1 : -1, from = start + k, apex = from, to = from;
            float turn = 0;
            for (; k < n && limit[Wrap(start + k)] < slows * top && line.Bend[Wrap(start + k)] * side > 0; k++)
            {
                to = start + k;
                turn += MathF.Abs(line.Bend[Wrap(to)]) * StepM;
                if (limit[Wrap(to)] < limit[Wrap(apex)])
                    apex = to;
            }
            k--;
            TrackCorner c = new(Wrap(from), Wrap(apex), Wrap(to), side, 1f / MathF.Max(1e-4f, MathF.Abs(line.Bend[Wrap(apex)])), turn);
            if (found.Count > 0 && found[^1] is var last && last.Side == side && line.Ahead(last.To, c.From) is >= 0 and var gap && gap < 4 * StepM)
                found[^1] = new(last.From, limit[last.Apex] <= limit[c.Apex] ? last.Apex : c.Apex, c.To, side, MathF.Min(last.RadiusM, c.RadiusM), last.TurnRad + turn);
            else if (turn > 0.1f)
                found.Add(c);
        }
        return [.. found];
    }

    /// <summary>
    /// Where on the track a place is: the point beside it, how far along the track that is, and how far to the left of the middle. Looked for
    /// near where it was (<paramref name="was"/>), so that a road passing close by is not taken for this one; everywhere for -1, or when it is
    /// nowhere near any more.
    /// </summary>
    public (int At, float AlongM, float Off) Locate(Vector2 at, int was)
    {
        int best = -1;
        float near = float.MaxValue;
        if (was >= 0)
        {
            const int about = 12;
            for (int k = -about; k <= about; k++)
                Try(Wrap(was + k));
            if (near > 16 * Half[best] * Half[best])
                best = -1;
        }
        if (best < 0)
        {
            near = float.MaxValue;
            for (int i = 0; i < Count; i++)
                Try(i);
        }
        Vector2 off = at - new Vector2(Middle[best].X, Middle[best].Y);
        return (best, best * StepM + Math.Clamp(Vector2.Dot(off, Along[best]), -StepM, StepM), Vector2.Dot(off, Side[best]));

        void Try(int i)
        {
            float d = Vector2.DistanceSquared(at, new Vector2(Middle[i].X, Middle[i].Y));
            if (d < near)
                (best, near) = (i, d);
        }
    }

    /// <summary>From one distance along the track to another, m; on a circuit the shorter way.</summary>
    public float Between(float fromM, float toM) => Closed ? MathF.IEEERemainder(toM - fromM, LengthM) : toM - fromM;

    // ---- What the rest of the brain asks of ground ----

    public FlowField MapBuildFlowField(Vector3 target) => Map.Ground.BuildFlowField(target);

    public bool MapFindPath(Vector3 from, Vector3 to, List<Vector3> path, int maxNodes, bool allowBreachable = false, int team = WorldContext.NoTeam)
    {
        path.Clear();
        int a = Locate(new(from.X, from.Y), -1).At, b = Locate(new(to.X, to.Y), -1).At;
        if (!Closed && b < a)
            return false; // there is no way back
        for (int i = a; i != b; i = Wrap(i + 1))
            path.Add(Middle[i]);
        path.Add(to);
        return true;
    }

    public bool MapClearPath(Vector3 a, Vector3 b, int team = WorldContext.NoTeam) => MapStandable(a) && MapStandable(b) && MapStandable((a + b) / 2);
    public bool MapLineOfSight(Vector3 a, Vector3 b) => true; // it is told of the road, not of what stands beside it
    public float MapRaycast(Vector3 origin, Vector3 direction, float maxDistance) => maxDistance;
    public bool MapOpenLine(Vector3 a, Vector3 b) => true;
    public bool MapStandable(Vector3 feet, int team = WorldContext.NoTeam) => Locate(new(feet.X, feet.Y), -1) is var on && MathF.Abs(on.Off) <= Half[on.At];
    public bool MapOnFloor(Vector3 feet) => true;

    public bool MapSnapToFloor(Vector3 point, out Vector3 floor)
    {
        floor = point with { Z = Middle[Locate(new(point.X, point.Y), -1).At].Z };
        return true;
    }
}
