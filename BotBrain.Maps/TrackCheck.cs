using System.Numerics;

namespace BotBrain.Maps;

/// <summary>What a track comes to, in numbers, and what is wrong with it. All limits [guess].</summary>
public sealed class TrackCheck
{
    /// <summary>What it cannot be raced on with, and what somebody should look at.</summary>
    public List<string> Errors { get; } = [];
    public List<string> Warnings { get; } = [];

    public float LengthM { get; private set; }
    /// <summary>The whole width of the road at its narrowest and widest.</summary>
    public float NarrowestM { get; private set; } = float.NaN;
    public float WidestM { get; private set; } = float.NaN;
    /// <summary>How tight the middle of the road is in its tightest bend, and how far along that is; infinite on a straight road.</summary>
    public float SharpestM { get; private set; } = float.PositiveInfinity;
    public float SharpestAtM { get; private set; }
    /// <summary>From its lowest point to its highest, and its steepest ten metres, as a share.</summary>
    public float ClimbM { get; private set; }
    public float SteepestGrade { get; private set; }

    /// <summary>Two stretches this near in height are on one level, m: nothing drives under that.</summary>
    private const float OneLevelM = 2.5f;
    /// <summary>A way that meets itself again within this many metres is a knot in the points, not a road.</summary>
    private const float KnotM = 40f;
    /// <summary>A turn at one point beyond this leads back the way it came.</summary>
    private const float BackDeg = 150f;

    public static TrackCheck Of(TrackPackage t)
    {
        TrackCheck c = new();
        if (t.Id.Length == 0 || t.Id.AsSpan().IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            c.Errors.Add($"\"{t.Id}\" cannot be part of a file's name: give it an id");
        c.Points(t);
        if (c.Errors.Count > 0)
            return c; // the rest needs a road
        c.Shape(t);
        if (c.Errors.Count > 0)
            return c;
        c.Measure(t);
        c.Gates(t);
        return c;
    }

    private void Points(TrackPackage t)
    {
        if (t.Samples.Count < 4)
            Errors.Add($"{t.Samples.Count} samples: a track takes 4 or more");
        if (t.Samples.Count > TrackPackage.MostSamples)
            Errors.Add($"{t.Samples.Count} samples: a track takes {TrackPackage.MostSamples} at most");
        for (int i = 0; i < t.Samples.Count && Errors.Count < 10; i++)
        {
            TrackSample s = t.Samples[i];
            if (!float.IsFinite(s.At.X + s.At.Y + s.At.Z) || !float.IsFinite(s.HalfM + s.BankDeg + s.SpeedHintMs))
                Errors.Add($"sample {i} has something that is no number: {s.At}, half the width {s.HalfM}");
            else if (s.HalfM <= 0)
                Errors.Add($"sample {i} is {2 * s.HalfM:0.##} m wide");
            else if (s.Surface >= t.Surfaces.Count)
                Errors.Add($"sample {i} has surface {s.Surface} of {t.Surfaces.Count}");
        }
        foreach ((string what, IReadOnlyList<TrackGate> gates) in ((string, IReadOnlyList<TrackGate>)[])[("checkpoint", t.Checkpoints), ("pit", t.Pits)])
            for (int i = 0; i < gates.Count; i++)
                if (!float.IsFinite(gates[i].At.X + gates[i].At.Y + gates[i].At.Z) || !(gates[i].HalfM > 0) || !float.IsFinite(gates[i].HalfM))
                    Errors.Add($"{what} {i} is no place of any width: {gates[i].At}, half the width {gates[i].HalfM}");
    }

    private static Vector2 Flat(Vector3 v) => new(v.X, v.Y);

    private void Shape(TrackPackage t)
    {
        IReadOnlyList<TrackSample> s = t.Samples;
        int n = s.Count, legs = t.Closed ? n : n - 1;
        float[] along = new float[legs + 1];
        for (int i = 0; i < legs; i++)
        {
            float leg = Vector3.Distance(s[i].At, s[(i + 1) % n].At);
            if (leg <= 0.01f)
                Errors.Add($"samples {i} and {(i + 1) % n} are in one place");
            along[i + 1] = along[i] + leg;
        }
        if (Errors.Count > 0)
            return;
        if (t.Closed && GapIsOpen(s, out float gap, out float most))
            Errors.Add($"a circuit whose last sample is {gap:0.#} m from its first, where {most:0.#} m would do: points are missing, or it is a sprint");
        for (int i = t.Closed ? 0 : 1; i < legs; i++)
        {
            Vector2 a = Flat(s[(i + n - 1) % n].At), b = Flat(s[i].At), c = Flat(s[(i + 1) % n].At);
            float turn = MathF.Abs(MathF.IEEERemainder(Angle(c - b) - Angle(b - a), 2 * MathF.PI)) * 180f / MathF.PI;
            if (turn > BackDeg && (b - a).Length() > 0.01f && (c - b).Length() > 0.01f)
                Errors.Add($"at sample {i} the road turns {turn:0}° in one point: the samples are out of order, or a bend needs more of them");
        }
        float all = along[legs];
        if (!float.IsFinite(all))
            Errors.Add("it is longer than can be told in metres");
        if (Errors.Count > 0)
            return; // samples out of order cross all over: said already
        int crossings = 0;
        foreach ((int i, int j) in Crossings(s, t.Closed))
        {
            Vector3 a = s[i].At, b = s[(i + 1) % n].At, c = s[j].At, d = s[(j + 1) % n].At;
            Cross(Flat(a), Flat(b), Flat(c), Flat(d), out float u, out float v);
            if (MathF.Abs(float.Lerp(a.Z, b.Z, u) - float.Lerp(c.Z, d.Z, v)) > OneLevelM)
                continue;
            float from = float.Lerp(along[i], along[i + 1], u), way = float.Lerp(along[j], along[j + 1], v) - from;
            bool near = j - i <= 2;
            if (t.Closed)
                (way, near) = (MathF.Min(way, all - way), near || i + legs - j <= 2);
            if (near || way < KnotM)
                Errors.Add($"the road crosses itself between samples {i} and {j}, {way:0} m further on: samples out of order, or too far from the middle in a tight bend");
            else if (crossings++ == 0)
                Warnings.Add($"the road crosses itself on one level between samples {i} and {j}: right for a figure of eight, wrong for a bridge (check the heights)");
            if (Errors.Count >= 10)
                break;
        }
    }

    /// <summary>
    /// Which legs of a road cross, seen from above: each pair once, by the sample they begin at, in order. Neighbours meet and do not count.
    /// Only legs that come by the same square of a grid are held against each other. A square is as wide as a leg is long on average, and a leg
    /// goes into those it passes over, so there are no more than a few squares to a leg however long some of them are.
    /// </summary>
    internal static List<(int I, int J)> Crossings(IReadOnlyList<TrackSample> s, bool closed)
    {
        int n = s.Count, legs = closed ? n : n - 1;
        // In doubles: a square's number may be as big as there are legs, and a crossing on its edge must not fall between two.
        double length = 0, lowX = double.MaxValue, lowY = double.MaxValue;
        for (int i = 0; i < n; i++)
        {
            (lowX, lowY) = (Math.Min(lowX, s[i].At.X), Math.Min(lowY, s[i].At.Y));
            if (i < legs)
                length += Vector2.Distance(Flat(s[i].At), Flat(s[(i + 1) % n].At));
        }
        double wide = Math.Max(length / legs, 1e-3);
        const double Edge = 1e-3; // of a square
        List<(long Square, int Leg)> over = new(4 * legs);
        for (int i = 0; i < legs; i++)
        {
            Vector2 p = Flat(s[i].At), q = Flat(s[(i + 1) % n].At);
            if (p.X > q.X)
                (p, q) = (q, p);
            double x0 = (p.X - lowX) / wide, x1 = (q.X - lowX) / wide, y0 = (p.Y - lowY) / wide, y1 = (q.Y - lowY) / wide, climb = x1 - x0 > 1e-9 ? (y1 - y0) / (x1 - x0) : 0;
            for (long x = (long)Math.Floor(x0 - Edge); x <= (long)Math.Floor(x1 + Edge); x++)
            {
                // The part of it over this column, a little more to be sure.
                double from = climb == 0 ? y0 : y0 + climb * (Math.Clamp(x - Edge, x0, x1) - x0), to = climb == 0 ? y1 : y0 + climb * (Math.Clamp(x + 1 + Edge, x0, x1) - x0);
                for (long y = (long)Math.Floor(Math.Min(from, to) - Edge); y <= (long)Math.Floor(Math.Max(from, to) + Edge); y++)
                    over.Add(((x + 1) << 32 | (y + 1), i));
            }
        }
        over.Sort();
        HashSet<(int, int)> found = [];
        for (int first = 0, end; first < over.Count; first = end)
        {
            for (end = first + 1; end < over.Count && over[end].Square == over[first].Square;)
                end++;
            for (int k = first; k < end; k++)
                for (int m = k + 1; m < end; m++)
                {
                    int i = over[k].Leg, j = over[m].Leg;
                    if (j - i >= 2 && !(closed && i == 0 && j == legs - 1) && Cross(Flat(s[i].At), Flat(s[(i + 1) % n].At), Flat(s[j].At), Flat(s[(j + 1) % n].At), out _, out _))
                        found.Add((i, j));
                }
        }
        return [.. found.Order()];
    }

    /// <summary>Whether a circuit's ends are too far apart to be joined: beyond three of its usual steps, and twenty metres.</summary>
    public static bool GapIsOpen(IReadOnlyList<TrackSample> s, out float gap, out float most)
    {
        float[] steps = [.. Enumerable.Range(1, s.Count - 1).Select(i => Vector3.Distance(s[i - 1].At, s[i].At)).Order()];
        (gap, most) = (Vector3.Distance(s[^1].At, s[0].At), MathF.Max(20f, 3 * steps[steps.Length / 2]));
        return gap > most;
    }

    private static float Angle(Vector2 v) => MathF.Atan2(v.Y, v.X);

    internal static bool Cross(Vector2 a, Vector2 b, Vector2 c, Vector2 d, out float u, out float v)
    {
        Vector2 p = b - a, q = d - c, r = c - a;
        float across = p.X * q.Y - p.Y * q.X;
        (u, v) = ((r.X * q.Y - r.Y * q.X) / across, (r.X * p.Y - r.Y * p.X) / across);
        return MathF.Abs(across) > 1e-3f * p.Length() * q.Length() && u is >= 0 and <= 1 && v is >= 0 and <= 1;
    }

    private void Measure(TrackPackage t)
    {
        SplineTrackMap m = t.Map;
        int n = m.Middle.Length;
        LengthM = m.LengthM;
        (NarrowestM, WidestM) = (2 * t.Samples.Min(s => s.HalfM), 2 * t.Samples.Max(s => s.HalfM));
        ClimbM = m.Middle.Max(p => p.Z) - m.Middle.Min(p => p.Z);
        const int w = 2; // five metres either way
        int folds = 0;
        for (int i = t.Closed ? 0 : w; i < (t.Closed ? n : n - w); i++)
        {
            Vector3 a = m.Middle[(i + n - w) % n], b = m.Middle[i], c = m.Middle[(i + w) % n];
            float radius = w * m.StepM / MathF.Max(1e-6f, MathF.Abs(MathF.IEEERemainder(Angle(Flat(c - b)) - Angle(Flat(b - a)), 2 * MathF.PI)));
            folds += radius < m.Half[i] ? 1 : 0;
            if (radius < SharpestM && radius < 2000)
                (SharpestM, SharpestAtM) = (radius, i * m.StepM);
            SteepestGrade = MathF.Max(SteepestGrade, MathF.Abs(c.Z - a.Z) / MathF.Max(1f, Vector2.Distance(Flat(a), Flat(c))));
        }
        if (folds > 0)
            Warnings.Add($"{folds * m.StepM:0} m of road are wider than their bend is round: the inner edge folds over (sharpest at {SharpestAtM:0} m). Are the widths right?");
        if (SteepestGrade > 0.5f)
            Warnings.Add($"it climbs {SteepestGrade:P0} somewhere: is z up, and in metres?");
        if (LengthM is < 100 or > 60_000 || WidestM > 100)
            Warnings.Add($"{LengthM:0} m long and up to {WidestM:0.#} m wide: are these metres?");
        if (!t.Closed && Vector3.Distance(t.Samples[0].At, t.Samples[^1].At) < 20f)
            Warnings.Add("a sprint that ends where it starts: is it a circuit?");
    }

    /// <summary>Whether a race can be driven through the checkpoints in the order they come.</summary>
    private void Gates(TrackPackage t)
    {
        SplineTrackMap m = t.Map;
        int at = 0;
        for (int k = 0; k < t.Checkpoints.Count; k++)
        {
            int here = Next(m, t.Checkpoints[k], at);
            if (here < 0)
            {
                Errors.Add(Next(m, t.Checkpoints[k], 0) >= 0
                    ? $"checkpoint {k} comes before the one it follows: they must be in driving order, the finish last"
                    : $"checkpoint {k} at {t.Checkpoints[k].At} is not on the road");
                return;
            }
            at = here;
        }
        if (!t.Closed && t.Checkpoints.Count > 0 && m.LengthM - at * m.StepM < 60)
            Warnings.Add($"only {m.LengthM - at * m.StepM:0} m of road after the finish: who has finished stops on it, before the road ends");
    }

    /// <summary>Where along the road, from there on, a place is: by index, a round further on past the start line; -1 where the road does not come by it.</summary>
    internal static int Next(SplineTrackMap m, TrackGate gate, int from)
    {
        int n = m.Middle.Length, last = m.Closed ? n + 3 : n - 1;
        for (int i = from; i <= last; i++)
        {
            if (Off(i) > m.Half[i % n] + 2)
                continue;
            while (i < last && Off(i + 1) < Off(i))
                i++;
            return i;
        }
        return -1;

        float Off(int i) => Vector3.Distance(m.Middle[i % n], gate.At);
    }
}
