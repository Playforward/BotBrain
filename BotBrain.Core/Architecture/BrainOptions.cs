using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>How the host runs the brain.</summary>
public sealed class BrainOptions
{
    /// <summary>Run every agent at full fidelity whether or not a human can see it (the worst case).</summary>
    public bool ForceFullFidelity { get; set; }
    public ulong Seed { get; set; } = 1;
    /// <summary>A due vehicle route is waited for, and so are the new ways after a structure falls (a simulation running faster than real time, where a search would seem to take far longer than it does). Never in a live match.</summary>
    public bool WaitForDriveRoutes { get; set; }

    /// <summary>
    /// K3/N4 (2026-11-29): skill reaches decisions (awareness, fight picking,
    /// pre-aim, reloading, rookie mistakes, the minimap). On by default; off
    /// reproduces the brain as it was before K3 (the environment variable
    /// BB_K3OFF turns it off for before/after sandbox runs, and the older
    /// mechanisms' test fixtures run with it off).
    /// </summary>
    public bool DecisionSkill { get; set; } = Environment.GetEnvironmentVariable("BB_K3OFF") is null;

    /// <summary>
    /// V2-0b (2026-12-23): when the brain has fallen behind and a newer OBSERVE has already arrived, the older one is not
    /// played or answered, so it does not spend its time on where people were. Every other message is still taken, in
    /// order. Only a <see cref="BrainServer"/> reads it. Off answers every OBSERVE in turn, as before (the environment
    /// variable BB_KEEPSTALE turns it off for a brain already deployed).
    /// </summary>
    public bool DropStaleObserve { get; set; } = Environment.GetEnvironmentVariable("BB_KEEPSTALE") is null;

    /// <summary>Individual route searches allowed per tick; the rest wait a tick.</summary>
    public int MaxPathRequestsPerTick { get; set; } = 2;

    /// <summary>
    /// Cells one route search may expand before giving up. Bounds the cost of
    /// a single search: chasing something far away across the map is not
    /// worth a slow tick, and the agent goes back to its objective instead.
    /// </summary>
    public int MaxPathNodes { get; set; } = 6000;

    /// <summary>Folder to record each match into for the replay viewer; null or empty for no recording.</summary>
    public string? RecordDirectory { get; set; }

    /// <summary>Opens a recording's file, given its path; null for an ordinary one. For tests of a slow or a broken disk.</summary>
    internal Func<string, Stream>? OpenRecording { get; set; }

    /// <summary>Record one tick in this many. 0 chooses: every tick up to 64 players, every third above.</summary>
    public int RecordEveryTicks { get; set; }

    /// <summary>
    /// Port for the live inspector (<see cref="LiveInspector"/>): watch each match in
    /// <c>viewer/index.html</c> while it is played. Null for none, 0 for any free port.
    /// Only a <see cref="BrainServer"/> reads it.
    /// </summary>
    public int? InspectPort { get; set; }

    /// <summary>Address the live inspector listens on. Loopback by default: it shows every player's position.</summary>
    public System.Net.IPAddress InspectAddress { get; set; } = System.Net.IPAddress.Loopback;

    /// <summary>Seconds of frames the live inspector keeps for a viewer that joins late (and can rewind through).</summary>
    public double InspectWindowSeconds { get; set; } = 120;
    /// <summary>The license the inspector shows. It has no say in how anything plays.</summary>
    public Licensing.LicenseState License { get; set; } = new(Licensing.LicenseInfo.Unlicensed);

    /// <summary>The world's live stream, set by the server for each world it opens.</summary>
    internal LiveFeed? Live { get; set; }

    /// <summary>One of <see cref="TuningPresets"/> by name, beneath the file at <see cref="TuningPath"/>: what that file sets wins. Null for the brain's own numbers.</summary>
    public string? Preset { get; set; }

    /// <summary>Optional path to a JSON <see cref="TuningProfile"/> file (M6).</summary>
    public string? TuningPath { get; set; }

    /// <summary>Optional in-memory <see cref="TuningProfile"/> (takes precedence over <see cref="TuningPath"/> and <see cref="Preset"/>).</summary>
    public TuningProfile? Tuning { get; set; }

    /// <summary>Optional shared cross-title SQLite roster path (null/empty keeps matches stateless).</summary>
    public string? RosterPath { get; set; }

    /// <summary>Target bot pool size when initializing a new SQLite <see cref="RosterStore"/>.</summary>
    public int RosterSize { get; set; } = 600;

    /// <summary>Seed for initializing a new SQLite <see cref="RosterStore"/>.</summary>
    public ulong RosterSeed { get; set; } = 2010;

    /// <summary>Optional caller-owned shared <see cref="RosterStore"/> instance (takes precedence over <see cref="RosterPath"/>).</summary>
    public RosterStore? SharedRoster { get; set; }

    /// <summary>Enable clique-aware seating and lobby continuity when a roster store is configured.</summary>
    public bool UsePopulationDirector { get; set; } = true;

    /// <summary>Release offered seats in natural 2–4 player bursts over time (or when body advertises "staggered_joins").</summary>
    public bool StaggeredJoins { get; set; }

    /// <summary>Allow rare rage-quit <see cref="SeatLeave"/> emissions when the body advertises "brain_seat_leave".</summary>
    public bool EnableRageQuits { get; set; } = true;

    /// <summary>The brain server's nights (SessionState.cs), so a player's tiredness carries across matches; null in a bare world.</summary>
    internal SessionDirector? Sessions { get; set; }

    /// <summary>Kinds of game besides the brain's own (<see cref="IGenreModule"/>), made anew for each match.</summary>
    internal List<Func<IGenreModule>> Modules { get; } = [() => new MobaModule(), () => new Platformer25DModule(), () => new SplineRacingModule()];

    /// <summary>Those of <see cref="Modules"/> that a game is for: HELLO is answered by them and the match is played by them, so neither may ask its own way.</summary>
    internal IGenreModule[] ModulesFor(Manifest manifest) => [.. Modules.Select(make => make()).Where(m => m.Matches(manifest))];

    /// <summary>
    /// Everyone in a vehicle being shot to pieces gets out before it goes, each at its own moment (VehicleRacingModule.BailOut.cs,
    /// <see cref="ShooterModule.GoalBailOut"/>). Off: drivers and gunners leave at one fixed share of its health, passengers never.
    /// </summary>
    public bool BailOutUnderFire { get; set; } = true;

    internal BrainOptions CloneForServerWorld(RosterStore? sharedRoster, SessionDirector? sessions = null)
    {
        BrainOptions copy = (BrainOptions)MemberwiseClone();
        copy.SharedRoster = sharedRoster;
        copy.Sessions = sessions;
        copy.Live = null;
        return copy;
    }
}
