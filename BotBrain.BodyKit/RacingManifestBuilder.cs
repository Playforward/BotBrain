using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.BodyKit;

/// <summary>A push of speed out of a tank that fills as they race (<see cref="ResourceKind.Nitro"/> in OBSERVE says how full it is).</summary>
/// <param name="Cost">What one push takes out of the tank, in the units the body reports it in.</param>
/// <param name="SpeedMult">How many times the car's top speed it goes meanwhile, and for how long.</param>
public sealed record BoostSpec(float Cost, float SpeedMult = 1.2f, float DurationS = 2.5f);

/// <summary>
/// A racing game's manifest from what only the game knows: its road, how its car handles, and which buttons it has. What is left out is left
/// out of the manifest, and the brain does without.
/// <code>
/// RacingManifestBuilder race = new() { Title = "harbour_racer", Track = track, Car = new DriveSpec { TopSpeedMs = 70, AccelMs2 = 9, ... }, Cars = 8, Laps = 3 };
/// client.Connect(host, port, race.Build());
/// client.SendObjectives(race.Race(locked: true));   // and again with false when the lights go out
/// </code>
/// </summary>
public sealed record RacingManifestBuilder
{
    /// <summary>The number and the name of the one way of being in control there is: at the wheel.</summary>
    public const byte Mode = (byte)ControlMode.Drive;
    public const string ModeName = "car";
    /// <summary>The race's id: what <see cref="EventKind.Checkpoint"/> events say in C, and an objective event in A.</summary>
    public const int RaceId = 1;

    public required string Title { get; init; }
    public string GameBuild { get; init; } = "";
    public int TickHz { get; init; } = 60;
    /// <summary>The road, from <see cref="DirectoryMapStore.FindTrack"/> or <see cref="MapPackageResolver.LoadTrack"/>.</summary>
    public required TrackPackage Track { get; init; }
    /// <summary>How the car handles. The brain drives by these numbers: measure them, above all the grip, the brakes and the turning circle.</summary>
    public required DriveSpec Car { get; init; }

    /// <summary>How many cars there are, people's too, and how many to a side: 1 is everybody for himself. Car n is on team n / PerTeam.</summary>
    public int Cars { get; init; } = 8;
    public int PerTeam { get; init; } = 1;
    public int Laps { get; init; } = 3;
    /// <summary>How far round it a driver sees the others, m: the mirror and the map on the screen.</summary>
    public float ViewM { get; init; } = 250;

    /// <summary>It has a handbrake that brings the tail round.</summary>
    public bool Handbrake { get; init; }
    public BoostSpec? Boost { get; init; }
    /// <summary>It has a button that puts a car that is stuck back on the road. Without one they back out.</summary>
    public bool Recover { get; init; }

    public int TeamOf(int car) => car / Math.Max(1, PerTeam);

    /// <exception cref="ArgumentException">The brain could not play it; the message says why.</exception>
    public Manifest Build()
    {
        Check();
        // The brain knows the buttons by these names, and sends the pedals both on their axis and as the first two.
        List<string> actions = ["throttle", "brake"];
        List<MoveVerb> moves = [];
        if (Handbrake)
        {
            actions.Add("handbrake");
            moves.Add(new MoveVerb { Id = "slide", Kind = MoveKinds.Drift, Action = "handbrake", SpeedMult = 0.85f, DurationS = 2 });
        }
        if (Boost is not null)
        {
            actions.Add("nitro");
            moves.Add(new MoveVerb { Id = "boost", Kind = MoveKinds.Burst, Action = "nitro", Item = 1, SpeedMult = Boost.SpeedMult, DurationS = Boost.DurationS });
        }
        if (Recover)
            actions.Add("reset");
        int[] teams = [.. Enumerable.Range(0, Cars).Select(TeamOf).Distinct()];
        return new Manifest
        {
            Title = Title, Build = GameBuild, TickHz = TickHz, BodyKind = "server_side", Genres = ["racing"],
            Space = new SpaceSpec { Kinds = [SpaceKinds.SplineTrack2D], Track = new TrackSpec { Centre = Track.Centre, Closed = Track.Closed } },
            Controls =
            [
                new ControlContract
                {
                    ModeId = Mode, Name = ModeName, Locomotion = Locomotions.Wheeled, Aiming = AimingKinds.None, PerceptionMode = PerceptionModes.TrackRadar, ViewM = [ViewM],
                    Actions = actions, Drive = Car, Moves = moves.Count > 0 ? moves : null,
                },
            ],
            Teams = new TeamsSpec { Ids = [.. teams], Hostile = [.. teams.SelectMany(a => teams.Where(b => b > a).Select(b => new[] { a, b }))] },
            KitCatalog = Boost is null ? [] :
            [
                new KitEntrySpec
                {
                    Id = 1, SlotKind = SlotKinds.Ability, Class = "boost", Delivery = new DeliverySpec { Kind = DeliveryKinds.Self },
                    Resource = new ResourceCostSpec { Kind = CostKinds.Nitro, Cost = Boost.Cost },
                    Effects = [new EffectSpec { Kind = EffectKinds.SpeedBoost, Share = Boost.SpeedMult - 1, DurationS = Boost.DurationS }],
                },
            ],
            GoalKinds = [GoalKinds.CourseRace],
        };
    }

    /// <summary>The race for OBJECTIVES: locked on the grid, and sent again open when the lights go out.</summary>
    public GoalsMessage Race(bool locked, float? timeLeftS = null) => new()
    {
        Goals = [new CourseRaceGoal { Id = RaceId, Points = Track.Gates(), Laps = Track.Closed ? Laps : null, TimeLeftS = timeLeftS, Locked = locked }],
    };

    private void Check()
    {
        TrackCheck track = TrackCheck.Of(Track);
        if (track.Errors.Count > 0)
            throw new ArgumentException($"the track \"{Track.Id}\" is no good: {string.Join("; ", track.Errors)}");
        foreach ((string what, float value) in ((string, float)[])[("top speed", Car.TopSpeedMs), ("acceleration", Car.AccelMs2), ("braking", Car.BrakeMs2), ("turning circle", Car.TurnRadiusM),
            ("turn rate", Car.MaxYawDegS), ("length", Car.LengthM), ("width", Car.WidthM), ("grip", Car.LateralMs2 ?? 1)])
            if (!(value > 0) || !float.IsFinite(value))
                throw new ArgumentException($"the car's {what} is {value}: it must be above 0");
        if (track.NarrowestM <= Car.WidthM)
            throw new ArgumentException($"the road is {track.NarrowestM:0.#} m wide somewhere and the car {Car.WidthM:0.#} m");
        if (Cars < 1 || Laps < 1 || TickHz < 1)
            throw new ArgumentException($"{Cars} cars, {Laps} laps, {TickHz} ticks a second: each must be 1 or more");
    }
}
