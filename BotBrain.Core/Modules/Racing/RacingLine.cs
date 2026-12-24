using System.Numerics;
using BotBrain.Maps;

namespace BotBrain.Core;

/// <summary>
/// The quick way round a course (2026-12-23), worked out from the level and the gates alone: the road's middle from a route
/// fit for the car, how much room there is on either side of it, the line through that room that bends least, and how fast
/// each part of it can be taken with the car's own grip and brakes. Points lie at even steps along the road's middle.
/// </summary>
internal sealed class RacingLine
{
    /// <summary>The road's middle, the way to its left (unit), the room to the left and right of the middle for the car's own middle, and where the line runs (+ left).</summary>
    public required Vector3[] Middle { get; init; }
    public required Vector2[] Side { get; init; }
    public required float[] Left { get; init; }
    public required float[] Right { get; init; }
    public required float[] Offset { get; init; }
    /// <summary>The fastest each point can be taken, m/s, braking for what comes after counted in; and how the line bends there, 1/m (+ left).</summary>
    public required float[] Speed { get; init; }
    public required float[] Bend { get; init; }
    /// <summary>The point nearest each gate.</summary>
    public required int[] Gate { get; init; }
    public required bool Closed { get; init; }
    public required float StepM { get; init; }

    public int Count => Middle.Length;
    public int Wrap(int i) => Closed ? (i % Count + Count) % Count : Math.Clamp(i, 0, Count - 1);
    public Vector2 At(int i, float offset) => new Vector2(Middle[i].X, Middle[i].Y) + Side[i] * offset;
    /// <summary>How far point <paramref name="to"/> lies ahead of <paramref name="from"/>, metres; round the lap the shorter way.</summary>
    public float Ahead(int from, int to)
    {
        int d = to - from;
        if (Closed && d > Count / 2)
            d -= Count;
        else if (Closed && d < -Count / 2)
            d += Count;
        return d * StepM;
    }

    /// <summary>What a car can do, as far as a line cares.</summary>
    public readonly record struct Car(float HalfWidth, float Top, float Grip, float Brake, float TurnRadius, float YawRate, bool Water);

    /// <summary>A point every so many metres, and no more points than this [guess].</summary>
    private const float LeastStepM = 2.5f;
    private const int MostPoints = 2400;

    public static RacingLine? Build(GridMap map, Vector3 start, Vector3[] gates, float[] wide, bool closed, Car car, CancellationToken ct)
    {
        List<Vector3> road = [];
        Vector3 at = closed ? gates[^1] : start;
        foreach (Vector3 gate in gates)
        {
            List<Vector3> leg = [];
            if (!map.VehicleRoute(at, gate, car.HalfWidth, leg, ct, null, water: car.Water) || ct.IsCancellationRequested)
                leg = [gate]; // no road found: straight at it
            road.AddRange(leg);
            at = gate;
        }
        return ct.IsCancellationRequested ? null : Build(road, gates, wide, closed, car, (from, to) => map.ClearPath(from, to));
    }

    /// <param name="open">Whether a car's middle could go straight from one point to another.</param>
    public static RacingLine? Build(List<Vector3> road, Vector3[] gates, float[] wide, bool closed, Car car, Func<Vector3, Vector3, bool> open)
    {
        Vector3[] middle = Even(road, closed, out float step);
        int n = middle.Length;
        if (n < 8)
            return null;
        // The route hugs corners and zigzags; its middle need not.
        for (int pass = 0; pass < 6; pass++)
            middle = [.. middle.Select((p, i) => !closed && (i == 0 || i == n - 1) ? p : 0.25f * (middle[I(i - 1)] + 2 * p + middle[I(i + 1)]))];
        Vector2[] side = new Vector2[n];
        for (int i = 0; i < n; i++)
        {
            Vector3 d = middle[I(i + 1)] - middle[I(i - 1)];
            Vector2 along = new(d.X, d.Y);
            side[i] = along.LengthSquared() > 1e-6f ? Vector2.Normalize(new Vector2(-along.Y, along.X)) : i > 0 ? side[i - 1] : Vector2.UnitY;
        }
        int[] gate = [.. gates.Select(g => Enumerable.Range(0, n).MinBy(i => Vector2.DistanceSquared(new(middle[i].X, middle[i].Y), new(g.X, g.Y))))];
        // The room: out from the middle until something stops the car, a gate's own width at the gate.
        float most = wide.Max(), hull = car.HalfWidth + 0.3f;
        float[] left = new float[n], right = new float[n];
        Parallel.For(0, n, i =>
        {
            left[i] = Room(open, middle[i], side[i], most, hull);
            right[i] = Room(open, middle[i], -side[i], most, hull);
        });
        for (int g = 0; g < gate.Length; g++)
        {
            float off = Vector2.Dot(new Vector2(gates[g].X, gates[g].Y) - new Vector2(middle[gate[g]].X, middle[gate[g]].Y), side[gate[g]]);
            float in1 = MathF.Max(0, wide[g] - car.HalfWidth);
            for (int k = -1; k <= 1; k++)
            {
                int i = I(gate[g] + k);
                left[i] = Math.Clamp(off + in1, -right[i], left[i]);
                right[i] = Math.Clamp(in1 - off, -left[i], right[i]);
            }
        }
        float[] offset = LeastBent(middle, side, left, right, closed);
        // How it bends, over a length that evens out what is left of the steps.
        int span = Math.Max(1, (int)(4f / step));
        float[] bend = new float[n], speed = new float[n];
        Vector2 On(int i) => new Vector2(middle[i].X, middle[i].Y) + side[i] * offset[i];
        for (int i = 0; i < n; i++)
        {
            bend[i] = Curvature(On(I(i - span)), On(i), On(I(i + span)));
            float k = MathF.Max(1e-5f, MathF.Abs(bend[i]));
            speed[i] = MathF.Min(car.Top, MathF.Max(MathF.Min(MathF.Sqrt(car.Grip / k), car.YawRate / k), 3f));
        }
        // Braking for what comes, backwards along the line (twice round a lap, so the last bend knows of the first).
        for (int i = (closed ? 2 * n : n) - 2; i >= 0; i--)
            speed[I(i)] = MathF.Min(speed[I(i)], MathF.Sqrt(speed[I(i + 1)] * speed[I(i + 1)] + 2 * car.Brake * step));
        return new RacingLine { Middle = middle, Side = side, Left = left, Right = right, Offset = offset, Speed = speed, Bend = bend, Gate = gate, Closed = closed, StepM = step };

        int I(int i) => closed ? (i % n + n) % n : Math.Clamp(i, 0, n - 1);
    }

    private static Vector3[] Even(List<Vector3> road, bool closed, out float step)
    {
        List<Vector3> p = [];
        foreach (Vector3 q in road)
            if (p.Count == 0 || Vector2.DistanceSquared(new(q.X, q.Y), new(p[^1].X, p[^1].Y)) > 0.25f)
                p.Add(q);
        if (closed && p.Count > 1)
            p.Add(p[0]);
        float length = 0;
        for (int i = 1; i < p.Count; i++)
            length += Vector3.Distance(p[i - 1], p[i]);
        int n = Math.Clamp((int)(length / LeastStepM), 1, MostPoints);
        step = length / n;
        Vector3[] even = new Vector3[closed ? n : n + 1];
        int leg = 1;
        float before = 0;
        for (int i = 0; i < even.Length && p.Count > 1; i++)
        {
            float s = i * step;
            while (leg < p.Count - 1 && before + Vector3.Distance(p[leg - 1], p[leg]) < s)
                before += Vector3.Distance(p[leg - 1], p[leg++]);
            even[i] = Vector3.Lerp(p[leg - 1], p[leg], Math.Clamp((s - before) / MathF.Max(1e-4f, Vector3.Distance(p[leg - 1], p[leg])), 0, 1));
        }
        return even;
    }

    private static float Room(Func<Vector3, Vector3, bool> open, Vector3 from, Vector2 way, float most, float hull)
    {
        float free = 0, blocked = most + hull;
        if (open(from, from + new Vector3(way * blocked, 0)))
            return most;
        while (blocked - free > 0.25f)
        {
            float half = (free + blocked) / 2;
            if (open(from, from + new Vector3(way * half, 0)))
                free = half;
            else
                blocked = half;
        }
        return MathF.Max(0, free - hull);
    }

    /// <summary>Slides each point across its room until the line bends as little as it can: coarse steps first, so a long bend is seen whole.</summary>
    private static float[] LeastBent(Vector3[] middle, Vector2[] side, float[] left, float[] right, bool closed)
    {
        int n = middle.Length;
        float[] offset = new float[n];
        int I(int i) => closed ? (i % n + n) % n : Math.Clamp(i, 0, n - 1);
        Vector2 On(int i) => new Vector2(middle[i].X, middle[i].Y) + side[i] * offset[i];
        foreach (int s in (ReadOnlySpan<int>)[16, 8, 4, 2, 1])
        {
            if (4 * s >= n)
                continue;
            for (int pass = 0; pass < 60; pass++)
                for (int i = closed ? 0 : 1; i < (closed ? n : n - 1); i++)
                {
                    // Where the least bending energy puts it between its neighbours two each way.
                    Vector2 want = (4 * (On(I(i - s)) + On(I(i + s))) - On(I(i - 2 * s)) - On(I(i + 2 * s))) / 6;
                    float to = Vector2.Dot(want - new Vector2(middle[i].X, middle[i].Y), side[i]);
                    offset[i] = Math.Clamp(offset[i] + 0.6f * (to - offset[i]), -right[i], left[i]);
                }
        }
        return offset;
    }

    private static float Curvature(Vector2 a, Vector2 b, Vector2 c)
    {
        Vector2 u = b - a, v = c - b, w = c - a;
        float sides = u.Length() * v.Length() * w.Length();
        return sides < 1e-4f ? 0 : 2 * (u.X * v.Y - u.Y * v.X) / sides;
    }
}
