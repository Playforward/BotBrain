using System.Numerics;
using BotBrain.Maps;
using BotBrain.MapTool;
using DotRecast.Core.Numerics;
using DotRecast.Detour;

namespace BotBrain.Tests;

/// <summary>
/// The route search (NavMap.Search.cs) finds the very routes Detour's own finds, which it stands in for because that one
/// sorts its whole open list for nearly every polygon it takes (2026-12-22: 135 ms a route on a big level, now 7).
/// </summary>
public sealed class RouteSearchTests
{
    private static readonly NavMap Nav = MakeNav();

    /// <summary>300 by 200 m of ground with holes here and there, and terraces 2 m up that are walked onto by ramps and dropped off anywhere.</summary>
    private static NavMap MakeNav()
    {
        List<Vector3> v = [];
        List<int> t = [];
        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            int at = v.Count;
            v.AddRange([a, b, c, d]);
            t.AddRange([at, at + 1, at + 2, at, at + 2, at + 3]);
        }
        Random random = new(5);
        const int cell = 10;
        for (int x = 0; x < 300; x += cell)
            for (int y = 0; y < 200; y += cell)
            {
                bool terrace = x / 50 % 2 == 1 && y is >= 40 and < 160;
                if (x > 0 && y > 0 && random.Next(5) == 0)
                    continue; // a hole
                float z = terrace ? 2 : 0, west = terrace && x % 50 == 0 && y / cell % 3 == 0 ? 0 : z; // a ramp up from the west
                Quad(new(x, y, west), new(x + cell, y, z), new(x + cell, y + cell, z), new(x, y + cell, west));
            }
        NavMap nav = NavMeshBuild.Build(new TriangleMesh([.. v], [.. t]), NavMeshBuild.Default, out _);
        nav.KeepReachable([new Vector3(5, 5, 0)]);
        return nav;
    }

    /// <summary>A walker's costs as Detour is given them, with an overlay's marks and one walker's taste.</summary>
    private sealed class Reference(NavOverlaySnapshot overlay, long start, bool breach, Func<Vector2, float>? taste) : IDtQueryFilter
    {
        public bool PassFilter(long polygon, DtMeshTile tile, DtPoly poly) =>
            poly.flags != 0 && (polygon == start || (overlay.Traversal.Allows(poly.GetArea()) && !overlay.IsPolyBlocked(polygon, breach)));

        public float GetCost(RcVec3f pa, RcVec3f pb, long prevRef, DtMeshTile prevTile, DtPoly prevPoly, long curRef, DtMeshTile curTile, DtPoly curPoly,
            long nextRef, DtMeshTile nextTile, DtPoly nextPoly)
        {
            float cost = RcVec3f.Distance(pa, pb) * overlay.Traversal.Cost(curPoly.GetArea());
            if (breach && nextRef != 0 && overlay.PolyArea(nextRef) == NavArea.Breachable)
                cost += 200f;
            return taste is null ? cost : cost * MathF.Max(1f, taste(new Vector2((pa.X + pb.X) * 0.5f, (pa.Z + pb.Z) * 0.5f)));
        }
    }

    private static IEnumerable<(Vector3 From, Vector3 To)> Pairs(int seed, int count)
    {
        Random random = new(seed);
        Vector3 Place() => Nav.PlaceCentre(random.Next(Nav.Places));
        for (int i = 0; i < count; i++)
            yield return (Place(), Place());
    }

    private static NavOverlaySnapshot Barriers()
    {
        TriangleMesh ground = new([new(0, 0, 0), new(300, 0, 0), new(300, 200, 0), new(0, 200, 0)], [0, 1, 2, 0, 2, 3]);
        GridMap map = MeshMapBuilder.Build("field", ground, [new MapSeed(new(5, 5, 0.5f), 0, 1), new MapSeed(new(295, 5, 0.5f), 1, 1)], new MeshMapOptions { CellSize = 2f }, out _).WithNav(Nav);
        NavOverlay overlay = new(map);
        // Walls across most of the level, every other one breachable.
        overlay.RegisterBarriers(Enumerable.Range(0, 8).Select(i => new BarrierDefinition(i, new Vector3(35 + 32 * i, i % 2 == 0 ? 70 : 130, 1), new Vector3(1, 75, 3), 0, true, i % 2 == 0 ? i : null)));
        return overlay.Snapshot;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Walkers_get_the_routes_Detour_finds(bool barriers, bool tasted)
    {
        NavOverlaySnapshot overlay = barriers ? Barriers() : NavOverlaySnapshot.Empty;
        DtNavMeshQuery detour = new(Nav.Mesh);
        long[] polygons = new long[4096];
        DtStraightPath[] straight = new DtStraightPath[1024];
        List<Vector3> corners = [];
        int found = 0, bent = 0, i = 0;
        foreach ((Vector3 from, Vector3 to) in Pairs(11, 150))
        {
            bool breach = i % 2 == 0;
            int own = i++;
            Func<Vector2, float>? taste = tasted ? p => 0.7f + 3f * MathF.Abs(MathF.Sin(p.X * 0.05f + own) * MathF.Cos(p.Y * 0.07f - own)) : null;
            bool ok = Nav.FindPath(from, to, corners, TestContext.Current.CancellationToken, overlay, breach, taste: taste);
            Assert.True(Nav.PolygonAt(from, out long start, out Vector3 a));
            if (!Nav.Floor(to, out long end, out Vector3 b, across: 2f, below: 3f, above: 1.5f) || overlay.IsPolyBlocked(end, breach))
                continue; // its floor there is another, then
            detour.FindPath(start, end, NavMap.ToRecast(a), NavMap.ToRecast(b), new Reference(overlay, start, breach, taste), polygons, out int count, polygons.Length);
            Assert.Equal(count > 0 && polygons[count - 1] == end, ok);
            if (!ok)
                continue;
            detour.FindStraightPath(NavMap.ToRecast(a), NavMap.ToRecast(b), polygons, count, straight, out int n, straight.Length, 0);
            Assert.Equal(straight[1..Math.Max(n, 1)].Select(s => NavMap.FromRecast(s.pos)), n > 1 ? corners : []);
            found++;
            bent += corners.Count > 2 ? 1 : 0;
        }
        Assert.True(found > 40 && bent > 20, $"{found} routes, {bent} of them round something: too few to say");
    }

    /// <summary>The vehicles' search: one with a budget, which gives the best part of the way when that runs out.</summary>
    [Theory]
    [InlineData(40)]
    [InlineData(12000)]
    public void Vehicles_get_the_routes_Detours_sliced_search_finds(int budget)
    {
        DtNavMeshQuery detour = new(Nav.Mesh);
        NavOverlaySnapshot overlay = Barriers();
        long[] polygons = new long[4096];
        int whole = 0, part = 0;
        foreach ((Vector3 from, Vector3 to) in Pairs(23, 150))
        {
            Assert.True(Nav.PolygonAt(from, out long start, out Vector3 a));
            Assert.True(Nav.PolygonAt(to, out long end, out Vector3 b));
            Reference filter = new(overlay, start, true, null);
            detour.InitSlicedFindPath(start, end, NavMap.ToRecast(a), NavMap.ToRecast(b), filter, 0);
            detour.UpdateSlicedFindPath(budget, out _);
            detour.FinalizeSlicedFindPath(polygons, out int count, polygons.Length);
            long[] ours = Nav.SearchPartWay(start, end, a, b, filter, budget, TestContext.Current.CancellationToken).ToArray();
            Assert.Equal(polygons[..count], ours);
            if (ours[^1] == end)
                whole++;
            else
                part++;
        }
        Assert.True(budget == 40 ? part > 20 : whole > 40, $"{whole} whole ways and {part} parts: too few to say");
    }

    [Fact]
    public void Polygons_switched_off_after_a_search_are_not_routed_through()
    {
        NavMap nav = MakeNav();
        Vector3 from = new(5, 5, 0), to = nav.PlaceCentre(Enumerable.Range(0, nav.Places).MaxBy(p => nav.PlaceCentre(p).X));
        Assert.True(float.IsFinite(nav.WalkLength(from, to)));
        nav.KeepWithin([[new(0, 0), new(100, 0), new(100, 200), new(0, 200)]]);
        Assert.False(float.IsFinite(nav.WalkLength(from, to)));
    }
}
