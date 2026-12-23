using System.Numerics;

namespace BotBrain.Maps;

/// <summary>One place a special move leads from and to; <see cref="Move"/> indexes <see cref="MoveLinkMap.Moves"/>.</summary>
public readonly record struct MoveLink(int Move, Vector3 From, Vector3 To);

/// <summary>
/// Where a game's special moves lead on one map. Apart from the navigation mesh on purpose: a body that cannot do the
/// move must never be walked onto its link, and a hook may cross more of the map than the mesh's own links can.
/// </summary>
public sealed class MoveLinkMap
{
    /// <summary>The side of a lookup cell, metres.</summary>
    private const float Cell = 8f;

    private readonly Dictionary<(int, int), List<int>> _cells = [];

    public IReadOnlyList<string> Moves { get; }
    public IReadOnlyList<MoveLink> Links { get; }

    public MoveLinkMap(IReadOnlyList<string> moves, IReadOnlyList<MoveLink> links)
    {
        Moves = moves;
        Links = links;
        for (int i = 0; i < links.Count; i++)
        {
            (int, int) key = CellOf(links[i].From.X, links[i].From.Y);
            if (!_cells.TryGetValue(key, out List<int>? list))
                _cells[key] = list = [];
            list.Add(i);
        }
    }

    private static (int, int) CellOf(float x, float y) => ((int)MathF.Floor(x / Cell), (int)MathF.Floor(y / Cell));

    /// <summary>The links that start within <paramref name="reach"/> of a place, across, as indexes into <see cref="Links"/>.</summary>
    public IEnumerable<int> Near(Vector3 at, float reach)
    {
        (int x0, int y0) = CellOf(at.X - reach, at.Y - reach);
        (int x1, int y1) = CellOf(at.X + reach, at.Y + reach);
        for (int x = x0; x <= x1; x++)
            for (int y = y0; y <= y1; y++)
                if (_cells.TryGetValue((x, y), out List<int>? list))
                    foreach (int i in list)
                        if (Vector2.DistanceSquared(new(Links[i].From.X, Links[i].From.Y), new(at.X, at.Y)) <= reach * reach)
                            yield return i;
    }

    internal void Write(BinaryWriter w)
    {
        w.Write(Moves.Count);
        foreach (string name in Moves)
            w.Write(name);
        w.Write(Links.Count);
        foreach (MoveLink l in Links)
        {
            w.Write((byte)l.Move);
            foreach (float f in (ReadOnlySpan<float>)[l.From.X, l.From.Y, l.From.Z, l.To.X, l.To.Y, l.To.Z])
                w.Write(f);
        }
    }

    internal static MoveLinkMap Read(BinaryReader r)
    {
        string[] names = new string[r.ReadInt32()];
        for (int i = 0; i < names.Length; i++)
            names[i] = r.ReadString();
        MoveLink[] links = new MoveLink[r.ReadInt32()];
        for (int i = 0; i < links.Length; i++)
            links[i] = new MoveLink(r.ReadByte(), new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()), new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()));
        return new MoveLinkMap(names, links);
    }
}
