using System.Globalization;
using System.Numerics;
using System.Text;
using BotBrain.Maps;
using BotBrain.MapTool;

namespace BotBrain.Tests;

/// <summary>From what a game's exporter writes, JSON or CSV, to a track package a body can load; and what is turned away, with a reason.</summary>
public sealed class TrackPipelineTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("bb-track-").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    /// <summary>Two straights of 200 m and two half circles of 40 m in radius, a sample about every 20 m: 651 m round.</summary>
    internal static List<Vector3> Oval(float r = 40)
    {
        List<Vector3> p = [];
        for (int i = 0; i < 10; i++)
            p.Add(new(20 * i, 0, 0));
        for (int i = 0; i < 6; i++)
            p.Add(new(200 + r * MathF.Sin(MathF.PI * i / 6), r - r * MathF.Cos(MathF.PI * i / 6), 0.5f * i));
        for (int i = 0; i < 10; i++)
            p.Add(new(200 - 20 * i, 2 * r, 3 - 0.3f * i));
        for (int i = 0; i < 6; i++)
            p.Add(new(-r * MathF.Sin(MathF.PI * i / 6), r + r * MathF.Cos(MathF.PI * i / 6), 0));
        return p;
    }

    private static FormattableString Sample(Vector3 p, float left = 6, float right = 6, string more = "") => $$"""{ "x": {{p.X}}, "y": {{p.Y}}, "z": {{p.Z}}, "widthLeft": {{left}}, "widthRight": {{right}}{{more}} }""";

    private static string Track(IEnumerable<Vector3> points, string more = "\"closed\": true", string id = "oval") =>
        $"{{ \"id\": \"{id}\", {more}, \"samples\": [ {string.Join(",\n", points.Select(p => Sample(p).ToString(CultureInfo.InvariantCulture)))} ] }}";

    private static string Csv(IEnumerable<Vector3> points, string head = "x,y,z,width_left,width_right\n") =>
        head + string.Join('\n', points.Select(p => string.Create(CultureInfo.InvariantCulture, $"{p.X},{p.Y},{p.Z},6,6")));

    private string File(string name, string text)
    {
        string path = Path.Combine(_folder, name);
        System.IO.File.WriteAllText(path, text);
        return path;
    }

    private (int Code, string Said, string Complained) Run(params string[] args)
    {
        StringWriter said = new(), complained = new();
        int code = TrackCommand.Run(args, said, complained);
        return (code, said.ToString(), complained.ToString());
    }

    private string Refused(string name, string text, params string[] more)
    {
        (int code, _, string why) = Run(["track", File(name, text), Path.Combine(_folder, "out"), .. more]);
        Assert.Equal(1, code);
        Assert.StartsWith("no track: ", why);
        Assert.False(Directory.Exists(Path.Combine(_folder, "out"))); // nothing half made is left behind
        return why;
    }

    // ---- What comes in

    [Fact]
    public void Json_becomes_a_package_the_store_finds()
    {
        string into = Path.Combine(_folder, "out");
        (int code, string said, string complained) = Run("track", File("in.json", Track(Oval())), into);
        Assert.True(code == 0, complained);
        string path = Assert.Single(Directory.GetFiles(into, "*.bbtrack"));
        Assert.True(System.IO.File.Exists(Path.Combine(into, "oval.png")));
        string hash = Path.GetFileNameWithoutExtension(path)["oval-".Length..];
        Assert.Matches("^[0-9a-f]{64}$", hash);
        TrackPackage t = new DirectoryMapStore(into).FindTrack("oval", hash)!;
        Assert.True(t.Closed);
        Assert.InRange(t.Map.LengthM, 640, 662);
        Assert.InRange(TrackCheck.Of(t).SharpestM, 28, 42); // 40, but a curve through points 20 m apart is tighter in places
        Assert.Contains("a circuit of", said);
        Assert.Contains("road 12 to 12 m wide", said);
        Assert.Contains("sharpest bend", said);
        Assert.Contains(hash, said);

        (code, said, complained) = Run("track-inspect", path);
        Assert.True(code == 0, complained);
        Assert.Contains("good to race on", said);
        // Under another name no store would find it.
        System.IO.File.Move(path, Path.Combine(into, "oval-0.bbtrack"));
        (code, _, complained) = Run("track-inspect", Path.Combine(into, "oval-0.bbtrack"));
        Assert.Equal(1, code);
        Assert.Contains(hash, complained);
        Assert.Null(new DirectoryMapStore(into).FindTrack("oval", "0"));
    }

    [Fact]
    public void Csv_and_json_of_one_road_are_one_track()
    {
        TrackPackage json = TrackFile.Read(File("a.json", Track(Oval())));
        TrackPackage csv = TrackFile.Read(File("b.csv", "# from the game's own files\n\n" + Csv(Oval()).Replace("\n", "\r\n")), "oval", closed: true);
        Assert.Equal(json.Hash(), csv.Hash());
        // Without a line that names the columns; and with one that has them in another order.
        Assert.Equal(json.Hash(), TrackFile.Read(File("c.csv", Csv(Oval(), "")), "oval", closed: true).Hash());
        string turned = "surface,width_right,width_left,z,y,x\n" + string.Join('\n', Oval().Select(p => string.Create(CultureInfo.InvariantCulture, $"wet,6,6,{p.Z},{p.Y},{p.X}")));
        TrackPackage wet = TrackFile.Read(File("d.csv", turned), "oval", closed: true);
        Assert.Equal(json.Centre.SelectMany(c => c), wet.Centre.SelectMany(c => c));
        Assert.Equal(["wet"], wet.Surfaces);
    }

    /// <summary>A comma for the decimal point is what a machine in half of Europe would write and read.</summary>
    [Fact]
    public void The_machines_own_way_of_writing_numbers_does_not_matter()
    {
        CultureInfo was = CultureInfo.CurrentCulture;
        try
        {
            string path = File("a.csv", Csv(Oval()));
            string hash = TrackFile.Read(path, "oval", true).Hash();
            CultureInfo comma = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            (comma.NumberFormat.NumberDecimalSeparator, comma.NumberFormat.NumberGroupSeparator) = (",", ".");
            CultureInfo.CurrentCulture = comma;
            Assert.Equal("0,5", 0.5f.ToString());
            Assert.Equal(hash, TrackFile.Read(path, "oval", true).Hash());
            Assert.Equal(0, Run("track", path, Path.Combine(_folder, "out"), "--closed", "--resample", "2.5").Code);
        }
        finally
        {
            CultureInfo.CurrentCulture = was;
        }
    }

    [Fact]
    public void Everything_the_game_told_is_in_the_package()
    {
        List<Vector3> p = Oval();
        string samples = string.Join(",", p.Select((at, i) => Sample(at, 6, 6, i < 16 ? """, "surface": "asphalt", "bankDeg": 4, "speedHint": 50""" : """, "surface": "gravel" """).ToString(CultureInfo.InvariantCulture)));
        TrackPackage t = TrackFile.Read(File("a.json", $$"""{ "id": "full", "closed": true, "samples": [{{samples}}], "checkpoints": [{ "x": 200, "y": 0, "z": 0 }, { "x": 0, "y": 80, "z": 0, "halfWidth": 9 }, { "x": 0, "y": 0, "z": 0 }], "pits": [{ "x": 40, "y": -14, "z": 0 }] }"""));
        t = TrackPackage.Deserialize(t.Serialize());
        Assert.Equal(["asphalt", "gravel"], t.Surfaces);
        Assert.Equal((4f, 50f, (byte)0), (t.Samples[10].BankDeg, t.Samples[10].SpeedHintMs, t.Samples[10].Surface));
        Assert.Equal((0f, 0f, (byte)1), (t.Samples[^10].BankDeg, t.Samples[^10].SpeedHintMs, t.Samples[^10].Surface));
        Assert.Equal([11f, 9f, 11f], t.Checkpoints.Select(c => c.HalfM)); // the road and five metres where the game does not say
        Assert.Equal(new Vector3(40, -14, 0), Assert.Single(t.Pits).At);
        Assert.Equal(3, t.Gates().Count);
    }

    // ---- What is made of it

    [Theory]
    [InlineData(true, 4f)]
    [InlineData(true, 1.5f)]
    [InlineData(false, 4f)]
    public void Resampling_puts_the_samples_at_even_steps_on_a_smooth_road(bool closed, float step)
    {
        List<Vector3> given = closed ? Oval() : [.. Enumerable.Range(0, 40).Select(i => new Vector3(25 * i, 60 * MathF.Sin(i / 5f), 0.2f * i))];
        TrackPackage t = TrackFile.Read(File("a.csv", Csv(given)), "a", closed, step);
        int n = t.Samples.Count;
        float[] steps = [.. Enumerable.Range(0, closed ? n : n - 1).Select(i => Vector3.Distance(t.Samples[i].At, t.Samples[(i + 1) % n].At))];
        Assert.All(steps, s => Assert.InRange(s, 0.97f * step, 1.05f * step));
        foreach (Vector3 g in given) // it still goes where the game said
            Assert.True(t.Samples.Min(s => Vector3.Distance(s.At, g)) < 0.52f * step);
        for (int i = closed ? 0 : 1; i < (closed ? n : n - 1); i++)
        {
            Vector3 a = t.Samples[i].At - t.Samples[(i + n - 1) % n].At, b = t.Samples[(i + 1) % n].At - t.Samples[i].At;
            Assert.True(Vector3.Dot(Vector3.Normalize(a), Vector3.Normalize(b)) > MathF.Cos(step / 20), $"a kink at sample {i}"); // no tighter than 20 m
        }
    }

    [Fact]
    public void Asked_not_to_it_leaves_the_samples_alone()
    {
        TrackPackage t = TrackFile.Read(File("a.csv", Csv(Oval())), "a", true, 0);
        Assert.Equal(Oval(), t.Samples.Select(s => s.At));
    }

    [Fact]
    public void A_line_beside_the_middle_is_moved_to_it()
    {
        List<string> notes = [];
        string rows = string.Join('\n', Enumerable.Range(0, 20).Select(i => $"{10 * i},0,0,9,3"));
        TrackPackage t = TrackFile.Read(File("a.csv", rows), "a", false, notes: notes);
        Assert.All(t.Samples, s => Assert.Equal((3f, 6f), (s.At.Y, s.HalfM))); // it runs towards +x: left is +y
        Assert.Contains(notes, n => n.Contains("middle of the road"));
    }

    [Theory]
    [InlineData(null, true, true)] // the ends meet
    [InlineData(null, false, false)] // they do not
    [InlineData(false, true, false)] // whoever exported it knows better
    public void Unasked_it_goes_by_how_the_ends_lie(bool? said, bool loop, bool closed)
    {
        List<Vector3> p = loop ? Oval() : [.. Enumerable.Range(0, 30).Select(i => new Vector3(20 * i, 0, 0))];
        List<string> notes = [];
        Assert.Equal(closed, TrackFile.Read(File("a.csv", Csv(p)), "a", said, notes: notes).Closed);
        Assert.Equal(said is null, notes.Exists(n => n.Contains("nobody said")));
    }

    [Fact]
    public void The_command_line_goes_over_the_file()
    {
        string into = Path.Combine(_folder, "out");
        Assert.Equal(0, Run("track", File("in.json", Track(Oval())), into, "--sprint", "--id", "other", "--resample", "2").Code);
        TrackPackage t = TrackPackage.Deserialize(System.IO.File.ReadAllBytes(Assert.Single(Directory.GetFiles(into, "other-*.bbtrack"))));
        Assert.False(t.Closed);
        Assert.Equal(2, Run("track", "in.json").Code);
        Assert.Equal(2, Run("track", "in.json", into, "--resample", "soon").Code);
        Assert.Equal(2, Run("track", "in.json", into, "--closed", "--sprint").Code);
        Assert.Equal(1, Run("track", Path.Combine(_folder, "nowhere.json"), into).Code);
    }

    [Fact]
    public void A_circuit_starts_at_its_finish()
    {
        List<string> notes = [];
        string gates = """ "closed": true, "checkpoints": [{ "x": 0, "y": 80, "z": 0 }, { "x": 60, "y": 0, "z": 0 }, { "x": 200, "y": 0, "z": 0 }] """;
        TrackPackage t = TrackFile.Read(File("a.json", Track(Oval(), gates)), notes: notes);
        Assert.True(Vector3.Distance(t.Samples[0].At, new Vector3(200, 0, 0)) < 3);
        Assert.Contains(notes, n => n.Contains("the finish"));
        // The usual way about, the start line first: that is the finish as well.
        gates = """ "closed": true, "checkpoints": [{ "x": 0, "y": 0, "z": 0 }, { "x": 200, "y": 0, "z": 0 }, { "x": 0, "y": 80, "z": 0 }] """;
        t = TrackFile.Read(File("b.json", Track(Oval(), gates)));
        Assert.Equal([200f, 0f, 0f], t.Checkpoints.Select(c => c.At.X));
        Assert.Equal([0f, 80f, 0f], t.Checkpoints.Select(c => c.At.Y));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Without_checkpoints_a_race_gets_even_ones(bool closed)
    {
        List<Vector3> p = closed ? Oval() : [.. Enumerable.Range(0, 40).Select(i => new Vector3(20 * i, 0, 0))];
        TrackPackage t = TrackFile.Read(File("a.csv", Csv(p)), "a", closed);
        List<float[]> gates = t.Gates();
        Assert.Equal(closed ? 4 : 5, gates.Count);
        Vector3 end = closed ? p[0] : p[^1];
        Assert.True(Vector3.Distance(end, new(gates[^1][0], gates[^1][1], gates[^1][2])) < 1); // the last is the finish
        Assert.All(gates, g => Assert.Equal(11, g[3], 0.01f));
        Assert.Empty(TrackCheck.Of(t.With(t.Samples, [.. gates.Select(g => new TrackGate(new(g[0], g[1], g[2]), g[3]))])).Errors); // and they pass as a game's own
    }

    // ---- What is turned away

    [Fact]
    public void What_is_no_road_is_turned_away_with_a_reason()
    {
        List<Vector3> p = Oval();
        Assert.Contains("4 or more", Refused("a.json", Track(p.Take(3))));
        Assert.Contains("line 3: y is \"NaN\"", Refused("a.csv", "x,y,z,width_left,width_right\n0,0,0,6,6\n10,NaN,0,6,6\n"));
        Assert.Contains("line 1: z is \"Infinity\"", Refused("a.csv", "0,0,Infinity,6,6\n"));
        Assert.Contains("width_right is missing", Refused("a.csv", "0,0,0,6\n"));
        Assert.Contains("no column \"width_left\"", Refused("a.csv", "x,y,z,width_right\n0,0,0,6\n"));
        Assert.Contains("\"x\" is 1e99", Refused("a.json", Track(p).Replace("\"x\": 20,", "\"x\": 1e99,")));
        Assert.Contains("not JSON", Refused("a.json", Track(p).Replace("\"x\": 20,", "\"x\": NaN,")));
        Assert.Contains("sample 1 has no \"x\"", Refused("a.json", Track(p).Replace("\"x\": 20,", "")));
        Assert.Contains("no \"samples\"", Refused("a.json", "{}"));
        foreach (string width in (string[])["0", "-6"])
            Assert.Contains("must be above 0", Refused("a.csv", Csv(p) + $"\n-1,0,0,6,{width}"));
        Assert.Contains("cannot be part of a file's name", Refused("a.json", Track(p, id: "../up")));
    }

    [Fact]
    public void A_circuit_with_a_piece_missing_is_turned_away()
    {
        string half = Track(Oval().Take(20));
        Assert.Contains("m from its first", Refused("a.json", half));
        Assert.Contains("--sprint", Refused("a.json", half, "--closed"));
        Assert.Equal(0, Run("track", File("a.json", half), Path.Combine(_folder, "out"), "--sprint").Code);
    }

    [Fact]
    public void Samples_out_of_order_are_turned_away()
    {
        List<Vector3> p = Oval();
        (p[4], p[5]) = (p[5], p[4]);
        Assert.Contains("turns 180° in one point", Refused("a.json", Track(p)));
        // A knot in a bend: the way meets itself again at once.
        p = Oval();
        (p[12], p[13]) = (p[13], p[12]);
        Assert.Matches("in one point|crosses itself between samples", Refused("a.json", Track(p)));
        // Within one level far apart it may be meant, on two it is a bridge.
        List<Vector3> eight = [.. Enumerable.Range(0, 48).Select(i => 2 * MathF.PI * i / 48).Select(a => new Vector3(200 * MathF.Sin(a), 100 * MathF.Sin(2 * a), 0))];
        List<string> notes = [];
        TrackFile.Read(File("a.json", Track(eight)), notes: notes);
        Assert.Contains(notes, n => n.Contains("figure of eight"));
        notes.Clear();
        TrackFile.Read(File("a.json", Track(eight.Select((v, i) => v with { Z = 4 * MathF.Cos(2 * MathF.PI * i / 48) }))), notes: notes);
        Assert.DoesNotContain(notes, n => n.Contains("crosses"));
    }

    [Fact]
    public void Checkpoints_must_be_on_the_road_and_in_order()
    {
        const string far = """ "closed": true, "checkpoints": [{ "x": 100, "y": 40, "z": 0 }, { "x": 0, "y": 0, "z": 0 }] """;
        Assert.Contains("checkpoint 0", Refused("a.json", Track(Oval(), far)));
        const string turned = """ "closed": true, "checkpoints": [{ "x": 0, "y": 80, "z": 0 }, { "x": 160, "y": 0, "z": 0 }, { "x": 0, "y": 0, "z": 0 }] """;
        Assert.Contains("must be in driving order", Refused("a.json", Track(Oval(), turned)));
    }

    [Fact]
    public void Feet_for_metres_and_a_road_wider_than_its_bend_are_pointed_out()
    {
        List<string> notes = [];
        TrackFile.Read(File("a.json", Track(Oval().Select(v => v * 200))), notes: notes);
        Assert.Contains(notes, n => n.Contains("are these metres?"));
        notes.Clear();
        TrackFile.Read(File("a.json", Track(Oval()).Replace("\"widthLeft\": 6, \"widthRight\": 6", "\"widthLeft\": 45, \"widthRight\": 45")), notes: notes);
        Assert.Contains(notes, n => n.Contains("folds over"));
    }

    // ---- However long it is

    /// <summary>The grid finds what holding every leg against every other finds: on tangles, on legs of very unequal length, and on roads along the axes.</summary>
    [Fact]
    public void Crossings_are_the_same_as_by_trying_every_pair()
    {
        Random dice = new(7);
        int crossed = 0;
        for (int round = 0; round < 300; round++)
        {
            Vector2 at = new(dice.Next(-5000, 5000), dice.Next(-5000, 5000));
            TrackSample[] s = new TrackSample[dice.Next(4, 90)];
            for (int i = 0; i < s.Length; i++)
            {
                s[i] = new TrackSample(new Vector3(at, 0), 5);
                float leg = round % 3 == 0 && dice.Next(8) == 0 ? 400 : 1 + 20 * dice.NextSingle();
                at += round % 4 == 1 ? leg * (dice.Next(4) switch { 0 => Vector2.UnitX, 1 => -Vector2.UnitX, 2 => Vector2.UnitY, _ => -Vector2.UnitY }) // on the grid's own lines
                    : leg * new Vector2(MathF.Cos(6.3f * dice.NextSingle()), MathF.Sin(6.3f * dice.NextSingle()));
            }
            foreach (bool closed in (bool[])[true, false])
            {
                int n = s.Length, legs = closed ? n : n - 1;
                Vector2 P(int i) => new(s[i % n].At.X, s[i % n].At.Y);
                List<(int, int)> all = [];
                for (int i = 0; i < legs; i++)
                    for (int j = i + 2; j < legs; j++)
                        if (!(closed && i == 0 && j == legs - 1) && TrackCheck.Cross(P(i), P(i + 1), P(j), P(j + 1), out _, out _))
                            all.Add((i, j));
                Assert.Equal(all, TrackCheck.Crossings(s, closed));
                crossed += all.Count;
            }
        }
        Assert.True(crossed > 5000, $"{crossed}"); // it was put to the test
    }

    /// <summary>As long as a track may be, on a road that never crosses, one that does all over, and one with a leg a thousand times the others'.</summary>
    [Theory]
    [InlineData("circle")]
    [InlineData("rose")]
    [InlineData("long leg")]
    public void The_longest_track_there_may_be_is_checked_at_once(string shape)
    {
        const int n = TrackPackage.MostSamples;
        TrackSample[] s = [.. Enumerable.Range(0, n).Select(i => (float)(2 * Math.PI * i / n)).Select((a, i) => new TrackSample(shape switch
        {
            "circle" => new Vector3(30_000 * MathF.Cos(a), 30_000 * MathF.Sin(a), 0),
            "rose" => new Vector3(8000 * MathF.Cos(9 * a) * MathF.Cos(4 * a), 8000 * MathF.Cos(9 * a) * MathF.Sin(4 * a), 0),
            _ => new Vector3(i < n / 2 ? 4 * i : 4 * i + 4000, 0, 0),
        }, 5))];
        System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        List<(int, int)> found = TrackCheck.Crossings(s, false);
        output.WriteLine($"{shape}: {found.Count} crossings in {clock.ElapsedMilliseconds} ms");
        Assert.Equal(shape == "rose", found.Count > 0);
        Assert.True(clock.ElapsedMilliseconds < 3000, $"{clock.ElapsedMilliseconds} ms"); // every pair would be over a thousand million
    }

    [Theory]
    [InlineData(1000f)] // millimetres
    [InlineData(1e30f)]
    public void A_road_in_the_wrong_unit_is_refused_and_not_worked_through(float times)
    {
        string why = Refused("a.json", Track(Oval().Select(v => v * times)));
        Assert.Matches("are these metres|longer than can be told", why);
    }

    [Fact]
    public void Too_many_samples_are_refused_whatever_the_step()
    {
        IEnumerable<Vector3> dense = Enumerable.Range(0, TrackPackage.MostSamples + 1).Select(i => new Vector3(0.1f * i, 0, 0));
        Assert.Contains("50000 at most", Refused("a.csv", Csv(dense), "--sprint", "--resample", "0"));
        // At the limit it is written, and can be read again.
        string path = File("b.csv", Csv(dense.Take(TrackPackage.MostSamples)));
        Assert.Equal(0, Run("track", path, Path.Combine(_folder, "out"), "--sprint", "--resample", "0").Code);
        Assert.Equal(0, Run("track-inspect", Assert.Single(Directory.GetFiles(Path.Combine(_folder, "out"), "*.bbtrack"))).Code);
    }

    [Fact]
    public void A_damaged_package_is_turned_away()
    {
        byte[] whole = TrackFile.Read(File("a.json", Track(Oval()))).Serialize();
        foreach (int length in (int[])[0, 3, 7, 40, whole.Length / 2, whole.Length - 1])
            Assert.Throws<InvalidDataException>(() => TrackPackage.Deserialize(whole[..length]));
        Assert.Throws<InvalidDataException>(() => TrackPackage.Deserialize([.. whole, 0]));
        Assert.Throws<InvalidDataException>(() => TrackPackage.Deserialize(new GridMap("m", 8, 8, 1f, new byte[64], []).Serialize()));
        string path = File("cut.bbtrack", "");
        System.IO.File.WriteAllBytes(path, whole[..100]);
        Assert.Equal(1, Run("track-inspect", path).Code);
        Assert.Equal(Encoding.ASCII.GetBytes("BBTR"), whole[..4]);
    }
}
