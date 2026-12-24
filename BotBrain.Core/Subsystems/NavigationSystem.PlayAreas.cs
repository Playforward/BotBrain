using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class NavigationSystem
{
    internal readonly Dictionary<int, PlayArea> PlayAreas = [];

    /// <summary>One side's walking fields, in the order of <c>_sites</c>, <c>_zones</c> and <c>_roamPoints</c>.</summary>
    internal sealed class SideFields
    {
        public FlowField[] Sites = [], Zones = [];
        public FlowField[]? Roam;
        public FlowField? Home;
    }

    /// <summary>By team; empty when no side has ground of its own.</summary>
    internal readonly Dictionary<int, SideFields> SideFieldSets = [];

    internal void InitPlayAreas(List<PlayAreaSpec>? areas)
    {
        foreach (PlayAreaSpec spec in areas ?? [])
            if (spec.Outline.Count >= 3 && spec.Outline.All(p => p is { Length: >= 2 } && float.IsFinite(p[0]) && float.IsFinite(p[1])))
                PlayAreas[spec.Team] = new PlayArea(spec.Outline.Select(p => new Vector2(p[0], p[1])));
        if (PlayAreas.Count == 0)
            return;
        BarrierOverlay ??= new NavOverlay(_map);
        BarrierOverlay.SetPlayAreas(PlayAreas);
        foreach (int team in BarrierOverlay.Sides)
            SideFieldSets[team] = new SideFields();
        Ctx.RecordJson(BlockPlayAreas, new { areas });
    }

    /// <summary>Whether a side's players may stand at a place.</summary>
    internal bool InPlayArea(int team, Vector2 at) => !PlayAreas.TryGetValue(team, out PlayArea? area) || area.Inside(at);

    /// <summary>What a side's ways go by; everyone's for a body that stands outside its ground (thrown there, or let out of a vehicle), so that it finds the way back.</summary>
    private NavOverlaySnapshot? OverlayOf(int team, Vector2 from) =>
        SideFieldSets.Count == 0 || !SideFieldSets.ContainsKey(team) || !InPlayArea(team, from) ? NavOverlay : BarrierOverlay!.SnapshotFor(team);

    internal NavOverlaySnapshot? OverlayOf(int team, Vector3 from) => OverlayOf(team, Flat(from));

    /// <summary>A side's walking field to an objective.</summary>
    internal FlowField SiteFlow(int site, int team) => SideFieldSets.TryGetValue(team, out SideFields? own) && (uint)site < (uint)own.Sites.Length ? own.Sites[site] : _sites[site].Flow;

    internal FlowField ZoneFlow(int zone, int team) => SideFieldSets.TryGetValue(team, out SideFields? own) && (uint)zone < (uint)own.Zones.Length ? own.Zones[zone] : Ctx.ZoneFlow[zone];

    /// <summary>A side's walking fields to the roam points; <see cref="EnsureRoamFields"/> first.</summary>
    internal FlowField[] RoamFlow(int team) => SideFieldSets.TryGetValue(team, out SideFields? own) && own.Roam is { } roam ? roam : Ctx.RoamFlow!;

    /// <summary>Every side's own fields of one kind, one a core.</summary>
    private void BuildSideFields(int count, Func<int, Vector3> target, Action<SideFields, FlowField[]> keep)
    {
        if (SideFieldSets.Count == 0 || count == 0)
            return;
        (int Team, SideFields Fields, FlowField[] Built)[] sides = [.. SideFieldSets.Select(s => (s.Key, s.Value, new FlowField[count]))];
        NavOverlaySnapshot[] views = [.. sides.Select(s => BarrierOverlay!.SnapshotFor(s.Team))];
        Parallel.For(0, sides.Length * count, k => sides[k / count].Built[k % count] = _map.BuildFlowField(OwnSideOf(sides[k / count].Team, target(k % count), views[k / count]), views[k / count]));
        foreach ((int _, SideFields fields, FlowField[] built) in sides)
            keep(fields, built);
    }

    /// <summary>
    /// A place itself, or for one outside a side's ground (an enemy's delivery point it guards from its own side) the
    /// nearest floor its players can walk to: not merely the nearest inside the border, which may be a cliff's foot.
    /// <paramref name="view"/>: the side's own view of the floor. Any thread.
    /// </summary>
    private Vector3 OwnSideOf(int team, Vector3 at, NavOverlaySnapshot view)
    {
        if (InPlayArea(team, Flat(at)))
            return at;
        Vector3 inside = new(PlayAreas[team].PullInside(Flat(at), 2.5f), at.Z);
        if (_map.Nav is not { } nav || WalkedBy(team, view) is not { } walked)
            return inside;
        Vector3 best = inside;
        float bestD = float.MaxValue;
        for (int i = 0; i < nav.Places; i++)
        {
            Vector3 p = nav.PlaceCentre(i);
            float d = Vector2.DistanceSquared(Flat(p), Flat(at));
            if (d < bestD && InPlayArea(team, Flat(p)) && float.IsFinite(walked.DistanceFrom(p))
                && _map.Standable(p, view))
                (best, bestD) = (p, d);
        }
        return best;
    }

    /// <summary>A walking field home for a side, from which to tell the floors it can walk to: to the spawn of its own that most of its others join; null without spawns.</summary>
    private FlowField? WalkedBy(int team, NavOverlaySnapshot view)
    {
        SideFields side = SideFieldSets[team];
        lock (side)
        {
            if (side.Home is not null || !Ctx.SpawnFloors().TryGetValue(team, out List<Vector3>? spawns))
                return side.Home;
            int most = 0;
            foreach (Vector3 home in spawns.Where(p => !float.IsNaN(p.Z)).Take(6))
            {
                FlowField field = _map.BuildFlowField(home, view);
                int joined = spawns.Count(p => !float.IsNaN(p.Z) && float.IsFinite(field.DistanceFrom(p)));
                if (joined > most)
                    (side.Home, most) = (field, joined);
                if (joined > spawns.Count / 2)
                    break;
            }
            return side.Home;
        }
    }

    internal void BuildSideSites() => BuildSideFields(_sites.Length, i => new Vector3(_sites[i].Stand, _sites[i].StandZ), (s, f) => s.Sites = f);
    internal void BuildSideZones() => BuildSideFields(_zones.Length, i => new Vector3(_zones[i].Position, _zones[i].Height), (s, f) => s.Zones = f);
    private void BuildSideRoams() => BuildSideFields(_roamPoints.Length, i => _map.PointAt(_roamPoints[i]), (s, f) => s.Roam = f);
}
