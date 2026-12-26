using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace BotBrain.Maps;

/// <summary>One point on the middle of a road.</summary>
/// <param name="HalfM">Half the road's width there.</param>
/// <param name="BankDeg">How far the road leans, + with its left edge down (into a left-hander), as the game tells it.</param>
/// <param name="SpeedHintMs">The game's own idea of how fast to be there, m/s; 0 for none.</param>
/// <param name="Surface">Which of <see cref="TrackPackage.Surfaces"/>.</param>
public readonly record struct TrackSample(Vector3 At, float HalfM, float BankDeg = 0, float SpeedHintMs = 0, byte Surface = 0);

/// <summary>A place on or beside the road, and how far to either side of it counts.</summary>
public readonly record struct TrackGate(Vector3 At, float HalfM);

/// <summary>
/// A track as a file (<c>id-hash.bbtrack</c>, <see cref="DirectoryMapStore"/>): the middle of the road, and what else the game told of it.
/// A body loads it and gives the road to the brain in its manifest (<c>space.track</c>), which needs no more than that: <see cref="Centre"/>
/// and <see cref="Closed"/>. Bank, surface, the game's speeds and the pits are for the body; the brain does not read them.
/// <para>It is not a map package on purpose. A game that names a map has more ground than its road, and is driven as such.</para>
/// </summary>
public sealed class TrackPackage
{
    public const string Extension = ".bbtrack";
    private const uint Magic = 0x52544242; // "BBTR"
    private const int Version = 1, MostGates = 10_000;
    /// <summary>More samples than this are no road but a mistake: 200 km at four metres.</summary>
    public const int MostSamples = 50_000;

    public required string Id { get; init; }
    /// <summary>The last sample leads back to the first. The first is then the start line; a race ends on it.</summary>
    public required bool Closed { get; init; }
    public required IReadOnlyList<TrackSample> Samples { get; init; }
    /// <summary>The surfaces' names in the game's own words; the first is what a sample has that says nothing.</summary>
    public IReadOnlyList<string> Surfaces { get; init; } = [""];
    /// <summary>The points a race must be driven through, in order; the last is the finish. Empty where the game told of none.</summary>
    public IReadOnlyList<TrackGate> Checkpoints { get; init; } = [];
    public IReadOnlyList<TrackGate> Pits { get; init; } = [];

    /// <summary>The road as a manifest and <see cref="SplineTrackMap"/> want it: each [x, y, z, half the width].</summary>
    public List<float[]> Centre => [.. Samples.Select(s => new[] { s.At.X, s.At.Y, s.At.Z, s.HalfM })];

    private SplineTrackMap? _map;
    public SplineTrackMap Map => _map ??= new SplineTrackMap(Centre, Closed);

    /// <summary>
    /// The points of a race, each [x, y, z, half the width it may be passed in]: the game's checkpoints, or where it told of none, even ones
    /// about this far apart, the last on the finish.
    /// </summary>
    /// <param name="wider">How much further than the road's edge a car may be and still have passed the even ones, m.</param>
    public List<float[]> Gates(float everyM = 150f, float wider = 5f)
    {
        if (Checkpoints.Count > 0)
            return [.. Checkpoints.Select(c => new[] { c.At.X, c.At.Y, c.At.Z, c.HalfM })];
        int n = Math.Max(3, (int)MathF.Round(Map.LengthM / everyM)), last = Map.Middle.Length;
        return [.. Enumerable.Range(1, n).Select(k =>
        {
            int i = Closed ? (int)((long)last * k / n) % last : (int)((long)(last - 1) * k / n);
            Vector3 at = Map.Middle[i];
            return new[] { at.X, at.Y, at.Z, Map.Half[i] + wider };
        })];
    }

    /// <summary>The same track with its samples at even steps along a smooth curve through these.</summary>
    /// <param name="aboutM">How far apart; the length seldom divides evenly, so they are a little further. A road too long for <see cref="MostSamples"/> gets that many.</param>
    public TrackPackage Resampled(float aboutM)
    {
        Vector4[] even = SplineTrackMap.Even([.. Samples.Select(s => new Vector4(s.At, s.HalfM))], Closed, aboutM, 8, MostSamples - 1, out _, out float[] from);
        return With([.. even.Select((e, i) =>
        {
            int k = Math.Min((int)from[i], Samples.Count - 1);
            TrackSample a = Samples[k], b = Samples[Closed ? (k + 1) % Samples.Count : Math.Min(k + 1, Samples.Count - 1)];
            float share = from[i] - k;
            return new TrackSample(new Vector3(e.X, e.Y, e.Z), e.W, float.Lerp(a.BankDeg, b.BankDeg, share),
                a.SpeedHintMs > 0 && b.SpeedHintMs > 0 ? float.Lerp(a.SpeedHintMs, b.SpeedHintMs, share) : share < 0.5f ? a.SpeedHintMs : b.SpeedHintMs, a.Surface);
        })], Checkpoints);
    }

    public TrackPackage With(IReadOnlyList<TrackSample> samples, IReadOnlyList<TrackGate> checkpoints) =>
        new() { Id = Id, Closed = Closed, Samples = samples, Surfaces = Surfaces, Checkpoints = checkpoints, Pits = Pits };

    // ---- As a file

    public byte[] Serialize()
    {
        using MemoryStream stream = new();
        using (BinaryWriter w = new(stream, Encoding.UTF8, leaveOpen: true))
        {
            w.Write(Magic);
            w.Write(Version);
            w.Write(Id);
            w.Write(Closed);
            w.Write((byte)Surfaces.Count);
            foreach (string s in Surfaces)
                w.Write(s);
            w.Write(Samples.Count);
            foreach (TrackSample s in Samples)
            {
                Write(w, s.At, s.HalfM);
                w.Write(s.BankDeg);
                w.Write(s.SpeedHintMs);
                w.Write(s.Surface);
            }
            foreach (IReadOnlyList<TrackGate> gates in (IReadOnlyList<TrackGate>[])[Checkpoints, Pits])
            {
                w.Write(gates.Count);
                foreach (TrackGate g in gates)
                    Write(w, g.At, g.HalfM);
            }
        }
        return stream.ToArray();

        static void Write(BinaryWriter w, Vector3 at, float half)
        {
            w.Write(at.X);
            w.Write(at.Y);
            w.Write(at.Z);
            w.Write(half);
        }
    }

    /// <exception cref="InvalidDataException">It is no track package, or a damaged one.</exception>
    public static TrackPackage Deserialize(byte[] data)
    {
        using BinaryReader r = new(new MemoryStream(data), Encoding.UTF8);
        try
        {
            if (r.ReadUInt32() != Magic || r.ReadInt32() is var version && version != Version)
                throw new InvalidDataException($"not a track package of a version this build reads ({Version})");
            string id = r.ReadString();
            bool closed = r.ReadBoolean();
            string[] surfaces = new string[r.ReadByte()];
            for (int i = 0; i < surfaces.Length; i++)
                surfaces[i] = r.ReadString();
            TrackSample[] samples = new TrackSample[Count(MostSamples)];
            for (int i = 0; i < samples.Length; i++)
                samples[i] = new TrackSample(Place(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadByte());
            TrackGate[] checkpoints = Gates(), pits = Gates();
            if (r.BaseStream.Position != r.BaseStream.Length)
                throw new InvalidDataException("a track package with something after its end");
            return new TrackPackage { Id = id, Closed = closed, Surfaces = surfaces, Samples = samples, Checkpoints = checkpoints, Pits = pits };
        }
        catch (Exception e) when (e is EndOfStreamException or FormatException or DecoderFallbackException)
        {
            throw new InvalidDataException("a track package cut short or damaged", e);
        }

        Vector3 Place() => new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        int Count(int most) => r.ReadInt32() is var n && n >= 0 && n <= most ? n : throw new InvalidDataException($"a track package of {n} points");
        TrackGate[] Gates()
        {
            TrackGate[] gates = new TrackGate[Count(MostGates)];
            for (int i = 0; i < gates.Length; i++)
                gates[i] = new TrackGate(Place(), r.ReadSingle());
            return gates;
        }
    }

    private string? _hash;

    public string Hash() => _hash ??= Convert.ToHexStringLower(SHA256.HashData(Serialize()));
}
