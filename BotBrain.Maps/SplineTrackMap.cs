using System.Numerics;

namespace BotBrain.Maps;

/// <summary>
/// A road told of in full by the points along its middle and how wide it is at each (V2-K): a circuit that leads back to its start, or a
/// way from one place to another. It needs no package: the curve through the points is the ground.
/// </summary>
public sealed class SplineTrackMap
{
    /// <summary>The middle at even steps, and half the road's width there.</summary>
    public Vector3[] Middle { get; }
    public float[] Half { get; }
    public bool Closed { get; }
    public float StepM { get; }
    public float LengthM => StepM * (Closed ? Middle.Length : Middle.Length - 1);
    /// <summary>The same from above, for the parts of the brain that want a map: open ground, as big as the track.</summary>
    public GridMap Ground { get; }

    /// <summary>A point about every so many metres, and no more points than this. [guess]</summary>
    private const float AboutM = 2.5f;
    private const int MostPoints = 2400, MostCells = 512;

    /// <param name="centre">Each [x, y, z, half the width], in driving order.</param>
    public SplineTrackMap(IReadOnlyList<float[]> centre, bool closed)
    {
        List<Vector4> p = [];
        foreach (float[] c in centre)
        {
            Vector4 v = new(c[0], c[1], c.Length > 2 ? c[2] : 0, c.Length > 3 && c[3] > 0 ? c[3] : p.Count > 0 ? p[^1].W : AboutM);
            if (p.Count == 0 || Apart(p[^1], v) > 0.01f)
                p.Add(v);
        }
        if (closed && p.Count > 1 && Apart(p[0], p[^1]) <= 0.01f)
            p.RemoveAt(p.Count - 1); // the first told twice
        if (p.Count < (closed ? 3 : 2))
            throw new ArgumentException("a track of too few points");
        Closed = closed;
        Vector4[] even = Even(p, closed, AboutM, 8, MostPoints, out float step, out _);
        (StepM, Middle, Half) = (step, [.. even.Select(e => new Vector3(e.X, e.Y, e.Z))], [.. even.Select(e => MathF.Max(0.5f, e.W))]);
        Ground = FromAbove();
    }

    /// <summary>
    /// Points at even steps along the smooth curve through these (place, and half the width): on a circuit the first is not told again at the
    /// end. No two in a row may be in one place.
    /// </summary>
    /// <param name="aboutM">How far apart they should be; the length seldom divides evenly, so they are a little further.</param>
    /// <param name="from">Where each lies among those given: 2.25 is a quarter of the way from the third to the fourth.</param>
    internal static Vector4[] Even(IReadOnlyList<Vector4> p, bool closed, float aboutM, int least, int most, out float stepM, out float[] from)
    {
        // The curve in small pieces, then points at even steps along those.
        List<Vector4> fine = [p[0]];
        List<float> place = [0];
        int legs = closed ? p.Count : p.Count - 1;
        for (int i = 0; i < legs; i++)
        {
            Vector4 a = At(i - 1), b = At(i), c = At(i + 1), d = At(i + 2);
            int pieces = Math.Clamp((int)Apart(b, c), 1, 200);
            for (int k = 1; k <= pieces; k++)
            {
                fine.Add(Curve(a, b, c, d, k / (float)pieces));
                place.Add(i + k / (float)pieces);
            }
        }
        float length = 0;
        for (int i = 1; i < fine.Count; i++)
            length += Apart(fine[i - 1], fine[i]);
        int steps = Math.Clamp((int)(length / aboutM), least, most);
        stepM = length / steps;
        Vector4[] even = new Vector4[closed ? steps : steps + 1];
        from = new float[even.Length];
        int leg = 1;
        float before = 0;
        for (int i = 0; i < even.Length; i++)
        {
            float s = i * stepM;
            while (leg < fine.Count - 1 && before + Apart(fine[leg - 1], fine[leg]) < s)
                before += Apart(fine[leg - 1], fine[leg++]);
            float share = Math.Clamp((s - before) / MathF.Max(1e-4f, Apart(fine[leg - 1], fine[leg])), 0, 1);
            (even[i], from[i]) = (Vector4.Lerp(fine[leg - 1], fine[leg], share), float.Lerp(place[leg - 1], place[leg], share));
        }
        return even;

        Vector4 At(int i) => closed ? p[(i % p.Count + p.Count) % p.Count]
            : i < 0 ? 2 * p[0] - p[1] : i >= p.Count ? 2 * p[^1] - p[^2] : p[i];
    }

    private static float Apart(Vector4 a, Vector4 b) => Vector3.Distance(new(a.X, a.Y, a.Z), new(b.X, b.Y, b.Z));

    /// <summary>
    /// From b to c on the curve that goes through all four: the centripetal Catmull-Rom one, which neither loops nor overshoots where the
    /// points lie unevenly.
    /// </summary>
    private static Vector4 Curve(Vector4 a, Vector4 b, Vector4 c, Vector4 d, float share)
    {
        float t1 = Knot(a, b), t2 = t1 + Knot(b, c), t3 = t2 + Knot(c, d), t = t1 + share * (t2 - t1);
        Vector4 ab = Mix(a, b, 0, t1), bc = Mix(b, c, t1, t2), cd = Mix(c, d, t2, t3);
        Vector4 on = Mix(Mix(ab, bc, 0, t2), Mix(bc, cd, t1, t3), t1, t2);
        on.W = float.Lerp(b.W, c.W, share);
        return on;

        static float Knot(Vector4 p, Vector4 q) => MathF.Sqrt(MathF.Max(1e-4f, Apart(p, q)));
        Vector4 Mix(Vector4 p, Vector4 q, float from, float to) => Vector4.Lerp(p, q, (t - from) / (to - from));
    }

    private GridMap FromAbove()
    {
        float around = Half.Max() * 3;
        Vector2 low = new(Middle.Min(m => m.X) - around, Middle.Min(m => m.Y) - around), high = new(Middle.Max(m => m.X) + around, Middle.Max(m => m.Y) + around);
        float cell = MathF.Max(1f, MathF.Max(high.X - low.X, high.Y - low.Y) / MostCells);
        int width = (int)MathF.Ceiling((high.X - low.X) / cell), height = (int)MathF.Ceiling((high.Y - low.Y) / cell);
        uint sum = 2166136261; // the same track has the same name in every run (FNV)
        for (int i = 0; i < Middle.Length; i++)
            foreach (float f in (ReadOnlySpan<float>)[Middle[i].X, Middle[i].Y, Middle[i].Z, Half[i]])
                sum = (sum ^ BitConverter.SingleToUInt32Bits(f)) * 16777619;
        return new GridMap($"track-{sum:x8}", width, height, cell, new byte[width * height], [new MapPoint(MapPointKind.Spawn, 0, 1, new Vector2(Middle[0].X, Middle[0].Y), 1f, Middle[0].Z)], low);
    }
}
