using System.Globalization;
using System.Numerics;
using System.Text.Json;
using BotBrain.Maps;

namespace BotBrain.MapTool;

/// <summary>
/// A game's road as its exporter writes it, JSON or CSV, turned into a <see cref="TrackPackage"/>. Metres, z up, in driving order.
/// <code>
/// { "id": "harbour", "closed": true,
///   "samples": [ { "x": 0, "y": 0, "z": 1.5, "widthLeft": 6, "widthRight": 6, "surface": "asphalt", "bankDeg": 2, "speedHint": 55 }, ... ],
///   "checkpoints": [ { "x": 210, "y": 0, "z": 1, "halfWidth": 11 }, ... ], "pits": [ { "x": 40, "y": -14, "z": 1.5 } ] }
///
/// x,y,z,width_left,width_right,surface
/// 0,0,1.5,6,6,asphalt
/// </code>
/// </summary>
internal static class TrackFile
{
    /// <summary>Metres between two samples of a package, unless asked otherwise. [guess]</summary>
    public const float UsualStepM = 4f;

    /// <summary>What stands in a file, before anything is made of it.</summary>
    internal sealed class Told
    {
        public string? Id;
        public bool? Closed;
        public readonly List<Row> Samples = [];
        /// <summary>The width is not a number where the file gives none.</summary>
        public readonly List<TrackGate> Checkpoints = [], Pits = [];
    }

    internal readonly record struct Row(Vector3 At, float Left, float Right, string Surface = "", float BankDeg = 0, float SpeedHint = 0);

    /// <param name="closed">A circuit or a sprint; null: as the file says, or as its ends lie.</param>
    /// <param name="stepM">Metres between the samples of the package; 0 leaves them as they are.</param>
    /// <param name="notes">What was done to the points that whoever exported them should know.</param>
    /// <exception cref="InvalidDataException">No road can be made of it; the message says why.</exception>
    public static TrackPackage Read(string path, string? id = null, bool? closed = null, float stepM = UsualStepM, List<string>? notes = null)
    {
        string text = File.ReadAllText(path);
        Told told = Path.GetExtension(path).Equals(".csv", StringComparison.OrdinalIgnoreCase) ? Csv(text) : FromJson(text);
        return Build(told, id ?? told.Id ?? Path.GetFileNameWithoutExtension(path), closed, stepM, notes ?? []);
    }

    // ---- What the file says

    internal static Told FromJson(string text)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"not JSON: {e.Message}", e);
        }
        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("samples", out JsonElement samples) || samples.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("no \"samples\": a track is { \"id\", \"closed\", \"samples\": [...] }");
            Told told = new()
            {
                Id = root.TryGetProperty("id", out JsonElement name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null,
                Closed = root.TryGetProperty("closed", out JsonElement round) ? round.ValueKind switch
                {
                    JsonValueKind.True => true, JsonValueKind.False => false, JsonValueKind.Null => null,
                    _ => throw new InvalidDataException("\"closed\" is true or false"),
                } : null,
            };
            foreach (JsonElement s in samples.EnumerateArray())
            {
                string what = $"sample {told.Samples.Count}";
                if (s.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException($"{what} is no object");
                told.Samples.Add(new Row(new Vector3(Must(s, "x", what), Must(s, "y", what), Must(s, "z", what)), Must(s, "widthLeft", what), Must(s, "widthRight", what),
                    s.TryGetProperty("surface", out JsonElement of) && of.ValueKind != JsonValueKind.Null ? of.ToString() : "", May(s, "bankDeg", what), May(s, "speedHint", what)));
            }
            Places("checkpoints", told.Checkpoints);
            Places("pits", told.Pits);
            return told;

            void Places(string key, List<TrackGate> to)
            {
                if (!root.TryGetProperty(key, out JsonElement list) || list.ValueKind == JsonValueKind.Null)
                    return;
                if (list.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException($"\"{key}\" is a list");
                foreach (JsonElement p in list.EnumerateArray())
                {
                    string what = $"{key} {to.Count}";
                    if (p.ValueKind != JsonValueKind.Object)
                        throw new InvalidDataException($"{what} is no object");
                    to.Add(new TrackGate(new Vector3(Must(p, "x", what), Must(p, "y", what), Must(p, "z", what)), May(p, "halfWidth", what, float.NaN)));
                }
            }
        }
    }

    private static float Must(JsonElement of, string key, string what) =>
        of.TryGetProperty(key, out JsonElement v) ? Number(v, key, what) : throw new InvalidDataException($"{what} has no \"{key}\"");

    private static float May(JsonElement of, string key, string what, float otherwise = 0) =>
        of.TryGetProperty(key, out JsonElement v) && v.ValueKind != JsonValueKind.Null ? Number(v, key, what) : otherwise;

    private static float Number(JsonElement v, string key, string what) =>
        v.ValueKind == JsonValueKind.Number && v.GetDouble() is var d && float.IsFinite((float)d) ? (float)d : throw new InvalidDataException($"{what}: \"{key}\" is {v.GetRawText()}, no number of metres");

    /// <summary>A line for each sample. The first may name the columns, in any order; blank lines and those that begin with # are passed over.</summary>
    internal static Told Csv(string text)
    {
        Told told = new();
        string[] columns = ["x", "y", "z", "width_left", "width_right", "surface"];
        int[] place = [0, 1, 2, 3, 4, 5];
        int number = 0;
        bool first = true;
        foreach (string raw in text.Split('\n'))
        {
            number++;
            string line = raw.Trim().TrimStart('\uFEFF');
            if (line.Length == 0 || line[0] == '#')
                continue;
            string[] cells = [.. line.Split(',').Select(c => c.Trim().Trim('"'))];
            if (first && Array.Exists(cells, c => c.Equals("x", StringComparison.OrdinalIgnoreCase)))
            {
                place = [.. columns.Select(name => Array.FindIndex(cells, c => c.Equals(name, StringComparison.OrdinalIgnoreCase)))];
                if (Array.FindIndex(place, 0, 5, p => p < 0) is >= 0 and var missing)
                    throw new InvalidDataException($"line {number}: no column \"{columns[missing]}\"; it takes x,y,z,width_left,width_right and may have surface");
                first = false;
                continue;
            }
            first = false;
            float[] v = new float[5];
            for (int k = 0; k < 5; k++)
                if (place[k] >= cells.Length || !float.TryParse(cells[place[k]], NumberStyles.Float, CultureInfo.InvariantCulture, out v[k]) || !float.IsFinite(v[k]))
                    throw new InvalidDataException($"line {number}: {columns[k]} is {(place[k] < cells.Length ? $"\"{cells[place[k]]}\"" : "missing")}, no number of metres");
            told.Samples.Add(new Row(new Vector3(v[0], v[1], v[2]), v[3], v[4], place[5] >= 0 && place[5] < cells.Length ? cells[place[5]] : ""));
        }
        return told;
    }

    // ---- What is made of it

    internal static TrackPackage Build(Told told, string id, bool? closed, float stepM, List<string> notes)
    {
        for (int i = 0; i < told.Samples.Count; i++)
            if (told.Samples[i] is var (at, left, right, _, _, _) && !(left > 0 && right > 0))
                throw new InvalidDataException($"sample {i} at {at} is {left} m wide to the left and {right} to the right: both must be above 0");
        List<Row> rows = [];
        foreach (Row r in told.Samples)
            if (rows.Count == 0 || Vector3.Distance(rows[^1].At, r.At) > 0.01f)
                rows.Add(r);
        if (rows.Count < told.Samples.Count)
            notes.Add($"left out {told.Samples.Count - rows.Count} samples that were in the same place as the one before");
        bool same = rows.Count > 1 && Vector3.Distance(rows[0].At, rows[^1].At) <= 0.01f;
        bool? asked = closed ?? told.Closed;
        List<string> surfaces = [.. rows.Select(r => r.Surface).Distinct()];
        if (surfaces.Count > 255)
            throw new InvalidDataException($"{surfaces.Count} different surfaces: a package keeps 255");
        if (surfaces.Count == 0)
            surfaces.Add("");
        if (asked != false && same)
            rows.RemoveAt(rows.Count - 1); // the first told twice
        if (rows.Count < 4)
            throw new InvalidDataException($"{rows.Count} samples: a track takes 4 or more");
        bool open = TrackCheck.GapIsOpen([.. rows.Select(r => new TrackSample(r.At, 1))], out float gap, out float most);
        bool round = asked ?? !open;
        if (asked is null)
            notes.Add($"nobody said whether it is a circuit: its ends are {(same ? 0 : gap):0.#} m apart, so it is taken for a {(round ? "circuit (--sprint if not)" : "sprint (--closed if not)")}");
        if (round && open)
            throw new InvalidDataException($"a circuit whose last sample is {gap:0.#} m from its first, where {most:0.#} m would do: points are missing, or it is a sprint (--sprint)");
        if (round && !same)
            notes.Add($"closed the circuit over the {gap:0.#} m between its last sample and its first");
        TrackPackage t = new() { Id = id, Closed = round, Surfaces = surfaces, Samples = Middle(rows, round, surfaces, notes), Pits = [.. told.Pits.Select(p => p with { HalfM = float.IsNaN(p.HalfM) ? 5f : p.HalfM })] };
        Must(t); // as it was told, before a curve through it hides what is wrong
        if (stepM > 0)
        {
            double length = Enumerable.Range(0, round ? t.Samples.Count : t.Samples.Count - 1).Sum(i => (double)Vector3.Distance(t.Samples[i].At, t.Samples[(i + 1) % t.Samples.Count].At));
            if (length / stepM > TrackPackage.MostSamples - 1)
                throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"a road of {length / 1000:0} km, a sample every {stepM:0.##} m, is {length / stepM:0} samples, and a track takes {TrackPackage.MostSamples} at most: are these metres? (If so, --resample further apart)"));
            Must(t = t.Resampled(stepM));
        }
        if (told.Checkpoints.Count > 0)
        {
            t = Gated(t, told.Checkpoints, notes);
            Must(t);
        }
        notes.AddRange(TrackCheck.Of(t).Warnings.Select(w => "look at this: " + w));
        return t;
    }

    private static void Must(TrackPackage t)
    {
        if (TrackCheck.Of(t).Errors is { Count: > 0 } wrong)
            throw new InvalidDataException(string.Join("\n", wrong));
    }

    /// <summary>The line in a game's files need not run down the middle: it is moved there, half way between the edges.</summary>
    private static TrackSample[] Middle(List<Row> rows, bool closed, List<string> surfaces, List<string> notes)
    {
        int n = rows.Count;
        TrackSample[] middle = new TrackSample[n];
        float furthest = 0;
        for (int i = 0; i < n; i++)
        {
            Row r = rows[i];
            Vector3 way = rows[closed ? (i + 1) % n : Math.Min(i + 1, n - 1)].At - rows[closed ? (i + n - 1) % n : Math.Max(i - 1, 0)].At;
            Vector2 left = new(-way.Y, way.X);
            float over = (r.Left - r.Right) / 2;
            left = left.Length() > 1e-3f ? Vector2.Normalize(left) * over : default;
            middle[i] = new TrackSample(r.At + new Vector3(left, 0), (r.Left + r.Right) / 2, r.BankDeg, r.SpeedHint, (byte)surfaces.IndexOf(r.Surface));
            furthest = MathF.Max(furthest, MathF.Abs(over));
        }
        if (furthest > 0.05f)
            notes.Add($"moved the line to the middle of the road, by up to {furthest:0.##} m");
        return middle;
    }

    /// <summary>
    /// The checkpoints as the brain wants them: the finish last, and a circuit's samples from the finish on, since the first of them is where it
    /// counts its laps from.
    /// </summary>
    private static TrackPackage Gated(TrackPackage t, List<TrackGate> told, List<string> notes)
    {
        SplineTrackMap m = t.Map;
        List<TrackGate> gates = [.. told.Select(g => g with { HalfM = float.IsNaN(g.HalfM) ? HalfAt(g.At) + 5f : g.HalfM })];
        if (!t.Closed)
            return t.With(t.Samples, gates);
        const float onIt = 10f; // m
        if (gates.Count > 1 && Vector3.Distance(gates[0].At, m.Middle[0]) < onIt && Vector3.Distance(gates[^1].At, m.Middle[0]) >= onIt)
        {
            gates.Add(gates[0]);
            gates.RemoveAt(0);
            notes.Add("the first checkpoint is on the start line: put it last, where the finish is");
        }
        int at = Enumerable.Range(0, t.Samples.Count).MinBy(i => Vector3.DistanceSquared(t.Samples[i].At, gates[^1].At));
        if (at == 0 || Vector3.Distance(t.Samples[0].At, gates[^1].At) < onIt)
            return t.With(t.Samples, gates);
        notes.Add($"the last checkpoint, the finish, is {Vector3.Distance(t.Samples[0].At, gates[^1].At):0} m from the first sample: the track now starts there");
        return t.With([.. t.Samples.Skip(at), .. t.Samples.Take(at)], gates);

        float HalfAt(Vector3 p) => m.Half[Enumerable.Range(0, m.Middle.Length).MinBy(i => Vector3.DistanceSquared(m.Middle[i], p))];
    }
}
