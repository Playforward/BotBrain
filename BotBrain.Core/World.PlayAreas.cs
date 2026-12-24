using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Each side's own ground (2026-12-23, <see cref="SpaceSpec.PlayAreas"/>). A game may hold a side's players to a part of
/// the level: they cannot step out of it, whatever lies there. Before the brain was told, its routes led across the
/// border and bots pushed at it, on one of MAG's levels for up to 18 minutes. Now a side with ground of its own has its
/// own view of the floor (<see cref="NavOverlay.SnapshotFor"/>) and its own walking fields to every objective, zone and
/// roam point. A game that says nothing of it, and a side whose ground is the whole map, share the map's as before.
/// </summary>
public sealed partial class World
{
    private readonly Dictionary<int, PlayArea> _playAreas = [];

    /// <summary>One side's walking fields, in the order of <c>_sites</c>, <c>_zones</c> and <c>_roamPoints</c>.</summary>
    private sealed class SideFields
    {
        public FlowField[] Sites = [], Zones = [];
        public FlowField[]? Roam;
        public FlowField? Home;
    }

    /// <summary>By team; empty when no side has ground of its own.</summary>
    private readonly Dictionary<int, SideFields> _sideFields = [];

    private void InitPlayAreas(List<PlayAreaSpec>? areas)
    {
        foreach (PlayAreaSpec spec in areas ?? [])
            if (spec.Outline.Count >= 3 && spec.Outline.All(p => p is { Length: >= 2 } && float.IsFinite(p[0]) && float.IsFinite(p[1])))
                _playAreas[spec.Team] = new PlayArea(spec.Outline.Select(p => new Vector2(p[0], p[1])));
        if (_playAreas.Count == 0)
            return;
        _navOverlay ??= new NavOverlay(_map);
        _navOverlay.SetPlayAreas(_playAreas);
        foreach (int team in _navOverlay.Sides)
            _sideFields[team] = new SideFields();
        RecordJson(BlockPlayAreas, new { areas });
    }

    /// <summary>Whether a side's players may stand at a place.</summary>
    internal bool InPlayArea(int team, Vector2 at) => !_playAreas.TryGetValue(team, out PlayArea? area) || area.Inside(at);

    /// <summary>What a side's ways go by; everyone's for a body that stands outside its ground (thrown there, or let out of a vehicle), so that it finds the way back.</summary>
    private NavOverlaySnapshot? OverlayOf(int team, Vector2 from) =>
        _sideFields.Count == 0 || !_sideFields.ContainsKey(team) || !InPlayArea(team, from) ? NavOverlay : _navOverlay!.SnapshotFor(team);

    private NavOverlaySnapshot? OverlayOf(int team, Vector3 from) => OverlayOf(team, Flat(from));

    /// <summary>A side's walking field to an objective.</summary>
    internal FlowField SiteFlow(int site, int team) => _sideFields.TryGetValue(team, out SideFields? own) && (uint)site < (uint)own.Sites.Length ? own.Sites[site] : _sites[site].Flow;

    private FlowField ZoneFlow(int zone, int team) => _sideFields.TryGetValue(team, out SideFields? own) && (uint)zone < (uint)own.Zones.Length ? own.Zones[zone] : _zoneFlow[zone];

    /// <summary>A side's walking fields to the roam points; <see cref="EnsureRoamFields"/> first.</summary>
    private FlowField[] RoamFlow(int team) => _sideFields.TryGetValue(team, out SideFields? own) && own.Roam is { } roam ? roam : _roamFlow!;

    /// <summary>Every side's own fields of one kind, one a core.</summary>
    private void BuildSideFields(int count, Func<int, Vector3> target, Action<SideFields, FlowField[]> keep)
    {
        if (_sideFields.Count == 0 || count == 0)
            return;
        (int Team, SideFields Fields, FlowField[] Built)[] sides = [.. _sideFields.Select(s => (s.Key, s.Value, new FlowField[count]))];
        NavOverlaySnapshot[] views = [.. sides.Select(s => _navOverlay!.SnapshotFor(s.Team))];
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
        Vector3 inside = new(_playAreas[team].PullInside(Flat(at), 2.5f), at.Z);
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
        SideFields side = _sideFields[team];
        lock (side)
        {
            if (side.Home is not null || !SpawnFloors().TryGetValue(team, out List<Vector3>? spawns))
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

    /// <summary>
    /// Its objective lies outside its own ground: it holds the near side of the border, about the nearest place it can
    /// walk to, and looks over at it. False for an objective in its own ground, and where there is nowhere to stand.
    /// </summary>
    private bool HoldsBorder(Agent a, ref EntityRecord me, Vector2 position)
    {
        ref Site s = ref _sites[a.Site];
        if (_sideFields.Count == 0 || !_sideFields.ContainsKey(a.Team) || InPlayArea(a.Team, s.Stand))
            return false;
        FlowField to = SiteFlow(a.Site, a.Team);
        if (!float.IsFinite(to.DistanceFrom(new Vector3(position, me.Z))))
            return false;
        if (!a.AtLine || a.LineSite >= 0 || _now >= a.LinePlaceUntil || Vector2.DistanceSquared(a.LineBy, to.Target) > 1f)
        {
            if (_now < a.LinePlaceUntil && !a.AtLine)
                return false; // found nowhere a moment ago
            Vector3 by = new(to.Target, to.TargetHeight);
            Vector2 back = position - to.Target;
            if (!PickPlaceBy(a, position, by, me.Z, 2f, 14f + 22f * a.Char.Restless, MathF.Atan2(back.Y, back.X), 1.6f))
            {
                LeaveFirstLine(a);
                a.LinePlaceUntil = _now + 5;
                return false;
            }
            a.AtLine = true;
            a.LineSite = -1;
            a.LineBy = to.Target;
            a.HasSteer = false;
        }
        return AtItsPlace(a, ref me, position, s.Position, Vector2.Distance(position, to.Target));
    }

    private void BuildSideSites() => BuildSideFields(_sites.Length, i => new Vector3(_sites[i].Stand, _sites[i].StandZ), (s, f) => s.Sites = f);
    private void BuildSideZones() => BuildSideFields(_zones.Length, i => new Vector3(_zones[i].Position, _zones[i].Height), (s, f) => s.Zones = f);
    private void BuildSideRoams() => BuildSideFields(_roamPoints.Length, i => _map.PointAt(_roamPoints[i]), (s, f) => s.Roam = f);
}
