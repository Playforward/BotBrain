using System.Globalization;
using System.Numerics;
using BotBrain.Maps;

namespace BotBrain.MapTool;

/// <summary><c>track</c> makes a track package of what a game's exporter wrote, <c>track-inspect</c> says what is in one.</summary>
internal static class TrackCommand
{
    public const string Usage = """
        usage: track <input.json|input.csv> <out dir> [--id name] [--closed|--sprint] [--resample metres (4; 0 leaves the samples alone)]
               track-inspect <file.bbtrack>
        """;

    /// <returns>0 when it went well, 1 when the track is no good, 2 when it was asked wrongly.</returns>
    public static int Run(string[] args, TextWriter say, TextWriter complain)
    {
        try
        {
            return args[0] == "track-inspect" ? Inspect(args, say, complain) : Build(args, say, complain);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            complain.WriteLine($"no track: {e.Message}");
            return 1;
        }
    }

    private static int Build(string[] args, TextWriter say, TextWriter complain)
    {
        List<string> plain = [];
        string? id = null;
        bool? closed = null;
        float step = TrackFile.UsualStepM;
        for (int i = 1; i < args.Length; i++)
        {
            string? value = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "--closed" or "--sprint" when closed is null:
                    closed = args[i] == "--closed";
                    break;
                case "--id" when value is not null:
                    id = args[++i];
                    break;
                case "--resample" when float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out step) && step is 0 or >= 0.5f and <= 100:
                    i++;
                    break;
                case var other when !other.StartsWith("--", StringComparison.Ordinal):
                    plain.Add(other);
                    break;
                default:
                    complain.WriteLine($"{args[i]}: not here, or not like that\n{Usage}");
                    return 2;
            }
        }
        if (plain.Count != 2)
        {
            complain.WriteLine(Usage);
            return 2;
        }
        List<string> notes = [];
        TrackPackage track = TrackFile.Read(plain[0], id, closed, step, notes);
        string path = new DirectoryMapStore(plain[1]).Save(track);
        foreach (string note in notes)
            say.WriteLine(note);
        Sum(track, TrackCheck.Of(track), say);
        string picture = Path.Combine(plain[1], track.Id + ".png");
        Draw(track, picture);
        say.WriteLine($"wrote {path}\n      {picture}");
        return 0;
    }

    private static int Inspect(string[] args, TextWriter say, TextWriter complain)
    {
        if (args.Length != 2)
        {
            complain.WriteLine(Usage);
            return 2;
        }
        TrackPackage track = TrackPackage.Deserialize(File.ReadAllBytes(args[1]));
        TrackCheck check = TrackCheck.Of(track);
        Sum(track, check, say);
        foreach (string w in check.Warnings)
            say.WriteLine("look at this: " + w);
        List<string> wrong = [.. check.Errors];
        if (Path.GetFileName(args[1]) != DirectoryMapStore.TrackFileName(track.Id, track.Hash()))
            wrong.Add($"the file's name is not what is in it, so no store finds it: {DirectoryMapStore.TrackFileName(track.Id, track.Hash())}");
        foreach (string e in wrong)
            complain.WriteLine("wrong: " + e);
        say.WriteLine(wrong.Count == 0 ? "good to race on" : "not good to race on");
        return wrong.Count == 0 ? 0 : 1;
    }

    private static void Sum(TrackPackage t, TrackCheck c, TextWriter say)
    {
        say.WriteLine(Text($"{t.Id}: a {(t.Closed ? "circuit" : "sprint")} of {c.LengthM:0} m, {t.Samples.Count} samples, hash {t.Hash()}"));
        if (c.Errors.Count > 0)
            return;
        say.WriteLine(Text($"  road {c.NarrowestM:0.#} to {c.WidestM:0.#} m wide; climbs {c.ClimbM:0.#} m from its lowest to its highest, {c.SteepestGrade * 100:0}% at the steepest"));
        say.WriteLine(float.IsFinite(c.SharpestM) ? Text($"  sharpest bend {c.SharpestM:0.#} m in radius, {c.SharpestAtM:0} m along") : "  no bend in it");
        say.WriteLine(Text($"  {(t.Checkpoints.Count > 0 ? $"{t.Checkpoints.Count} checkpoints" : $"no checkpoints: a race gets {t.Gates().Count} even ones")}; {t.Pits.Count} pits; surfaces: {string.Join(", ", t.Surfaces.Select(s => s.Length > 0 ? s : "not told"))}"));

        static string Text(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>The road from above, north up: grey, lighter the higher; the first hundred metres green, going to where it is driven; checkpoints yellow, the finish red.</summary>
    private static void Draw(TrackPackage t, string path)
    {
        SplineTrackMap m = t.Map;
        float around = m.Half.Max() + 10;
        Vector2 low = new(m.Middle.Min(p => p.X) - around, m.Middle.Min(p => p.Y) - around), high = new(m.Middle.Max(p => p.X) + around, m.Middle.Max(p => p.Y) + around);
        float cell = MathF.Max(0.5f, MathF.Max(high.X - low.X, high.Y - low.Y) / 1200), floor = m.Middle.Min(p => p.Z), tall = MathF.Max(1f, m.Middle.Max(p => p.Z) - floor);
        int w = (int)MathF.Ceiling((high.X - low.X) / cell), h = (int)MathF.Ceiling((high.Y - low.Y) / cell);
        byte[] rgb = new byte[w * h * 3];
        int steps = Math.Max(1, (int)MathF.Ceiling(m.StepM / cell));
        for (int i = 0; i < m.Middle.Length - (t.Closed ? 0 : 1); i++)
            for (int k = 0; k < steps; k++)
            {
                Vector3 at = Vector3.Lerp(m.Middle[i], m.Middle[(i + 1) % m.Middle.Length], k / (float)steps);
                byte grey = (byte)(90 + 140 * (at.Z - floor) / tall);
                Dot(at, m.Half[i], i * m.StepM < 100 ? ((byte)60, (byte)(120 + i * m.StepM), (byte)60) : (grey, grey, grey));
            }
        foreach (TrackGate g in t.Checkpoints)
            Dot(g.At, 3 * cell, (240, 210, 40));
        Vector3 end = t.Checkpoints.Count > 0 ? t.Checkpoints[^1].At : t.Closed ? m.Middle[0] : m.Middle[^1];
        Dot(end, 4 * cell, (230, 50, 40));
        Picture.Write(path, rgb, w, h);

        void Dot(Vector3 at, float r, (byte R, byte G, byte B) c)
        {
            int x0 = (int)((at.X - r - low.X) / cell), x1 = (int)((at.X + r - low.X) / cell), y0 = (int)((at.Y - r - low.Y) / cell), y1 = (int)((at.Y + r - low.Y) / cell);
            for (int y = Math.Max(0, y0); y <= Math.Min(h - 1, y1); y++)
                for (int x = Math.Max(0, x0); x <= Math.Min(w - 1, x1); x++)
                    if (Vector2.DistanceSquared(low + new Vector2(x + 0.5f, y + 0.5f) * cell, new Vector2(at.X, at.Y)) <= r * r)
                        (rgb[((h - 1 - y) * w + x) * 3], rgb[((h - 1 - y) * w + x) * 3 + 1], rgb[((h - 1 - y) * w + x) * 3 + 2]) = c;
        }
    }
}
