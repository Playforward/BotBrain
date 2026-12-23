using System.Numerics;
using BotBrain.Maps;
using DotRecast.Core.Numerics;
using DotRecast.Detour;

namespace BotBrain.MapTool;

/// <summary>The outer edges of a navigation mesh's floors: where a drop, a jump, a vault or a hook's ledge can be.</summary>
internal static class FloorEdges
{
    /// <summary>A spot every <paramref name="step"/> metres along every outer edge, just inside it, and the way out over it.</summary>
    /// <param name="swimming">Whether the edges of water count too.</param>
    public static IEnumerable<(Vector3 Edge, Vector2 Outward)> Of(DtNavMesh nav, float step = 0.5f, bool swimming = true)
    {
        for (int t = 0; t < nav.GetMaxTiles(); t++)
        {
            if (nav.GetTile(t)?.data is not { header: not null } data)
                continue;
            for (int p = 0; p < data.header.polyCount; p++)
            {
                DtPoly poly = data.polys[p];
                if (poly.GetPolyType() != DtPolyTypes.DT_POLYTYPE_GROUND || (!swimming && poly.GetArea() == NavMap.SwimArea))
                    continue;
                Vector3 Vert(int k) => NavMap.FromRecast(new RcVec3f(data.verts[poly.verts[k] * 3], data.verts[poly.verts[k] * 3 + 1], data.verts[poly.verts[k] * 3 + 2]));
                Vector3 centre = default;
                for (int k = 0; k < poly.vertCount; k++)
                    centre += Vert(k) / poly.vertCount;
                for (int k = 0; k < poly.vertCount; k++)
                {
                    if (poly.neis[k] != 0)
                        continue; // a neighbour (in this tile or the next): not an outer edge
                    Vector3 a = Vert(k), b = Vert((k + 1) % poly.vertCount);
                    Vector2 along = new(b.X - a.X, b.Y - a.Y);
                    float length = along.Length();
                    if (length < 0.3f)
                        continue;
                    along /= length;
                    Vector2 outward = new(along.Y, -along.X);
                    Vector2 mid = new((a.X + b.X) / 2, (a.Y + b.Y) / 2);
                    if (Vector2.Dot(outward, mid - new Vector2(centre.X, centre.Y)) < 0)
                        outward = -outward;
                    for (float s = Math.Min(0.25f, length / 2); s <= length - 0.1f; s += step)
                        yield return (Vector3.Lerp(a, b, s / length) - new Vector3(outward * 0.05f, 0), outward);
                }
            }
        }
    }
}
