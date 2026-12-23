using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Sandbox;

/// <summary>The kinds of match a small, quick game plays, with one thing to win by (<c>--mode</c>).</summary>
internal enum SmallMode : byte { None, Race, Zone, Carry }

/// <summary>
/// One objective a match, on any map with spawns for two sides:
/// <para><b>race</b>: a kill is a point; first to <c>--score-target</c>, or the most when the time is up.</para>
/// <para><b>zone</b>: one zone in the middle; its holder scores a point a second.</para>
/// <para><b>carry</b>: one thing in the middle, taken by walking onto it and dropped on death; bringing it to
/// one's own end scores a point.</para>
/// The body tells the brain what a game would: the objectives, the target and the time left, and the score as it changes.
/// </summary>
internal sealed partial class Simulation
{
    public SmallMode Mode { get; private set; }
    public float ScoreTarget { get; private set; }
    private float _timeLimit;
    private readonly int[] _told = [-1, -1];

    private const int RaceId = 900, ZoneId = 901, CarryId = 910; // carry: one for each side
    private const uint CarriedEntity = 0x62000000; // clear of the supply points and vehicles (SimSupply.cs)
    private const float ZoneRadiusM = 7f, GrabM = 1.6f, BringM = 4f, LooseS = 20f;

    /// <summary>The carried thing.</summary>
    private Vector3 _thingHome, _thingAt;
    private SimPlayer? _holder;
    private float _looseSince;
    private readonly Vector3[] _bringTo = new Vector3[2];
    /// <summary>Times it was picked up, dropped by a death, and brought in; and seconds it was carried.</summary>
    public int Pickups, Drops, Brought;
    public float CarriedS;

    public void SetMode(SmallMode mode, float target, float timeLimit)
    {
        Mode = mode;
        if (mode == SmallMode.None)
            return;
        ScoreTarget = target;
        _timeLimit = timeLimit;
        Zones.Clear();
        Vector3 middle = Middle();
        if (mode == SmallMode.Zone)
            Zones.Add(new ZoneState { Id = ZoneId, Position = Flat(middle), Height = middle.Z, Radius = ZoneRadiusM });
        _thingHome = _thingAt = middle;
        for (int team = 0; team < 2; team++)
            _bringTo[team] = Map.PointAt(_spawns[team][0]);
    }

    /// <summary>
    /// The interest point as far from one side's spawns as from the other's, and not far from either. On the map's
    /// ground: a ledge above it may be reached only by a jump, which bodies here do not make without <c>--traversal</c>.
    /// </summary>
    private Vector3 Middle()
    {
        FlowField[] from = [.. _spawns.Take(2).Select(s => Map.BuildFlowField(Map.PointAt(s[0])))];
        return _interest.Select(Map.PointAt)
            .Where(p => MathF.Abs(Map.GroundAt(Flat(p)) - p.Z) < 1f && from.All(f => float.IsFinite(f.DistanceFrom(p))))
            .MinBy(p => 2f * MathF.Abs(from[0].DistanceFrom(p) - from[1].DistanceFrom(p)) + from[0].DistanceFrom(p) + from[1].DistanceFrom(p));
    }

    private bool ModeWon => Mode != SmallMode.None && (Score.Max() >= ScoreTarget || Now >= _timeLimit);

    private IEnumerable<ObjectiveInfo> ModeObjectives()
    {
        if (Mode == SmallMode.None)
            yield break;
        yield return new ObjectiveInfo { Id = RaceId, Primitive = "score_race", Target = ScoreTarget, TimeLeftS = _timeLimit - Now };
        for (int team = 0; Mode == SmallMode.Carry && team < 2; team++)
        {
            Vector3 to = _bringTo[team];
            yield return new ObjectiveInfo
            {
                Id = CarryId + team, Primitive = "carry", ByHand = true, ForTeam = team, AttachedEntity = CarriedEntity,
                X = to.X, Y = to.Y, Z = to.Z, Radius = BringM,
            };
        }
    }

    private void StepMode()
    {
        if (Mode == SmallMode.None)
            return;
        if (Mode == SmallMode.Race)
            for (int team = 0; team < 2; team++)
                Score[team] = Players.Where(p => p.Team == team).Sum(p => p.Kills);
        if (Mode == SmallMode.Carry)
            StepCarried();
        for (int team = 0; team < 2; team++)
        {
            if (_told[team] == Score[team])
                continue;
            _told[team] = Score[team];
            Events.Add(new EventRecord { Kind = EventKind.Score, A = (uint)team, Value = Score[team] });
        }
    }

    private void StepCarried()
    {
        if (_holder is { Alive: false })
        {
            _holder = null;
            _looseSince = Now;
            Drops++;
        }
        if (_holder is { } holder)
        {
            CarriedS += Dt;
            _thingAt = new Vector3(holder.Position, holder.Z);
            if (Near(_thingAt, _bringTo[holder.Team], BringM))
            {
                Score[holder.Team]++;
                Brought++;
                _holder = null;
                _thingAt = _thingHome;
            }
            return;
        }
        if (_thingAt != _thingHome && Now - _looseSince > LooseS)
            _thingAt = _thingHome;
        _holder = Players.Find(p => p.Alive && !p.Downed && p.Team < 2 && Near(new Vector3(p.Position, p.Z), _thingAt, GrabM));
        if (_holder is not null)
            Pickups++;
    }

    private static bool Near(Vector3 a, Vector3 b, float reach) => Vector2.DistanceSquared(Flat(a), Flat(b)) < reach * reach && MathF.Abs(a.Z - b.Z) < 2.5f;

    private void FillCarried(ObserveFrame frame)
    {
        if (Mode != SmallMode.Carry)
            return;
        if (frame.EntityCount >= frame.Entities.Length)
            Array.Resize(ref frame.Entities, frame.Entities.Length * 2);
        frame.Entities[frame.EntityCount++] = new EntityRecord
        {
            Id = CarriedEntity, Kind = EntityKind.Pickup, Team = 255, Flags = EntityFlags.Alive,
            X = _thingAt.X, Y = _thingAt.Y, Z = _thingAt.Z, Parent = _holder?.Id ?? 0, Seat = 255,
        };
    }

    private string ModeSummary() => $"  mode       {Mode}, to {ScoreTarget:F0} in {_timeLimit:F0} s: {Score[0]} to {Score[1]} after {Now:F0} s"
        + (Mode == SmallMode.Carry ? $"; picked up {Pickups} times, dropped {Drops}, brought in {Brought}, carried {CarriedS:F0} s" : "");
}
