using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    internal const byte NoTeam = 255;
    /// <summary>Progress at or above this is settled.</summary>
    internal const float Settled = 0.999f;

    /// <summary>What an objective is to one team.</summary>
    internal enum Stance : byte
    {
        /// <summary>The other side's, and this team cannot work it yet (or the game refused).</summary>
        Locked,
        /// <summary>The other side's (or nobody's), settled, and this team can work it: take it.</summary>
        Take,
        /// <summary>The other side's claim is running down: stop it.</summary>
        Stop,
        /// <summary>This team's claim is running down: guard it until it settles.</summary>
        Guard,
        /// <summary>This team's, settled, and the other side can work it now: defend it.</summary>
        Hold,
        /// <summary>This team's, settled, and nobody can work it yet: nobody's business (T12, 2026-11-19 — no one waits at a chain end before it opens).</summary>
        Calm,
        /// <summary>Locked for good: nobody's business any more.</summary>
        Done,
    }

    internal struct Site
    {
        public int Id;
        /// <summary>The squads whose area it is (ObjectiveInfo.Squads, ShooterModule.Lanes.cs); null for everyone's.</summary>
        public int[]? Squads;
        /// <summary>Where the thing is, and the nearest walkable spot to it.</summary>
        public Vector2 Position, Stand;
        /// <summary>The thing's height, and the height of the floor at the stand spot.</summary>
        public float Height, StandZ, Radius;
        /// <summary>Whether a body can stand within reach of it: if not (on a floor the map does not have), bots fight round it but cannot work it.</summary>
        public bool Reachable;
        public int Owner;
        public float Progress;
        /// <summary>Nobody can work it any more (the body says so): it needs neither taking nor keeping.</summary>
        public bool Locked;
        /// <summary>Indices of the sites a team must hold, settled, to work this one.</summary>
        public int[] Requires;
        public FlowField Flow;
        /// <summary>The agent (slot) at work on it, and when it last was — and whose team it is, so an enemy at it reads as something to stop, not to wait out. Only read while <c>Worker</c> is set, so the default 0 is never wrong.</summary>
        public int Worker;
        public int WorkerTeam;
        public double WorkerAt;
        /// <summary>
        /// A <c>carry</c> objective (2026-12-02): the entity to bring here (a
        /// vehicle), 0 for an ordinary one. Nobody works it by hand: the side
        /// bringing it in clears and holds the place (a guard's ring), its
        /// owners defend it, and a driver takes the vehicle in (VehicleRacingModule.Driving.cs).
        /// </summary>
        public uint Carry;
        /// <summary>
        /// The team it belonged to when first described (255 for nobody's;
        /// 2026-12-02). Its <see cref="Requires"/> bind only the others: its
        /// first owners may take it back whatever the chain says, as where
        /// defenders may retake a lost station after the two smaller posts beside it
        /// have fallen and locked.
        /// </summary>
        public int FirstOwner;
    }

    internal Site[] Sites = [];
    /// <summary>Until when each team leaves a site alone after the game refused it (team * sites + site).</summary>
    internal readonly Dictionary<int, double> Refused = [];
    internal readonly List<byte> TeamIds = [];

    /// <summary>
    /// Each side's spawn points as floors (2026-12-21): the mesh within 4 m of the point's own
    /// height, else the first floor under it (a drop zone in the air); NaN height for a point with
    /// no floor at all. Worked out once per map for <see cref="ShooterModule.SideReach"/>.
    /// </summary>
    private Dictionary<int, List<Vector3>>? _spawnFloors;

    internal Dictionary<int, List<Vector3>> SpawnFloors()
    {
        if (_spawnFloors is { } known)
            return known;
        Dictionary<int, List<Vector3>> floors = [];
        foreach (MapPoint p in Map.PointsOf(MapPointKind.Spawn))
        {
            Vector3 at = Map.PointAt(p), floor = new(p.Position, float.NaN);
            if (Map.Nav is not { } nav)
                floor = at;
            else if (nav.Snap(at, 4f, out Vector3 near))
                floor = near;
            else if (Map.LandingUnder(at + new Vector3(0, 0, 1.5f), out float land, out long polygon) && polygon != 0)
                floor = new Vector3(p.Position, land);
            if (!floors.TryGetValue(p.Team, out List<Vector3>? list))
                floors[p.Team] = list = [];
            list.Add(floor);
        }
        return _spawnFloors = floors;
    }

    internal Stance StanceOf(int site, byte team)
    {
        ref Site s = ref Sites[site];
        if (s.Locked)
            return Stance.Done;
        bool settled = s.Progress >= Settled;
        if (s.Owner == team || (s.Owner != NoTeam && !Hostile[team * 256 + s.Owner]))
            return !settled ? Stance.Guard : Threatened(site, team) ? Stance.Hold
                : NearlyOpening(site) ? Stance.Hold : Stance.Calm;
        Stance stance = !settled && s.Owner != NoTeam ? Stance.Stop : Workable(site, team) ? Stance.Take : Stance.Locked;
        if (stance != Stance.Locked && Refused.TryGetValue(team * Sites.Length + site, out double until) && Now < until)
            return Stance.Locked;
        return stance;
    }

    private bool Workable(int site, int team)
    {
        if (team == Sites[site].FirstOwner)
            return true; // its first owners take it back whatever the chain says
        foreach (int r in Sites[site].Requires)
        {
            if (Sites[r].Owner != team || Sites[r].Progress < Settled)
                return false;
        }
        return true;
    }

    private bool Threatened(int site, byte team)
    {
        foreach (byte other in TeamIds)
        {
            if (other != team && Hostile[team * 256 + other] && Workable(site, other))
                return true;
        }
        return false;
    }

    /// <summary>
    /// a design rule (2026-11-19): a chain end whose requirements have not
    /// fallen is nobody's business (see RoleWeight's T12 note) — with one
    /// exception. When the LAST of its requirements is almost captured — the
    /// other side already holds the claim and it is most of the way to
    /// settling — the team holding the chain end may start defending it
    /// early, the way real defenders rotate a couple of players back as the
    /// last outer objective's claim runs. A requirement still in the holder's hands, or
    /// a claim only just started, does not open the door; both requirements
    /// fallen never reaches here (that is Threatened's Hold). [guess at the
    /// threshold: the last 40% of a claim.]
    /// </summary>
    internal const float PreemptProgress = 0.6f;

    private bool NearlyOpening(int site)
    {
        if (Sites[site].Requires.Length == 0)
            return false;
        foreach (int r in Sites[site].Requires)
        {
            ref Site req = ref Sites[r];
            if (req.Owner == Sites[site].Owner || req.Progress < PreemptProgress)
                return false;
        }
        return true;
    }

    /// <summary>Whether an agent plays objectives in this match, and has one to play.</summary>
    internal bool PlaysSite(Agent a) => Sites.Length > 0 && a.Objectives.Role is Role.Defender or Role.Attacker && (uint)a.Objectives.Site < (uint)Sites.Length;

    /// <summary>One band inward (away from the attackers): where a post gives ground to.</summary>
    internal static PostBand BandInward(PostBand band) => band switch
    {
        PostBand.Forward => PostBand.Off,
        _ => PostBand.On,
    };

    /// <summary>A band one step further out; nothing beyond forward.</summary>
    internal static PostBand BandOutward(PostBand band) => band switch
    {
        PostBand.On => PostBand.Off,
        PostBand.Off => PostBand.Forward,
        _ => PostBand.Forward,
    };
}
