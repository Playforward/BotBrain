namespace BotBrain.Core;

/// <summary>
/// One piece of the brain of a match: a sense, a way of getting about, the mind, or a kind of game (V2-B). Every piece
/// works on the same <see cref="WorldContext"/>, what is known of the match, and asks the others by name. What nearly all
/// of them ask of the context has a short name here (BrainPart.Context.cs); the rest is asked of <see cref="Ctx"/>.
/// </summary>
public abstract partial class BrainPart
{
    private readonly BrainParts _parts;

    private protected BrainPart(BrainParts parts)
    {
        _parts = parts;
        if (this is World world)
            parts.World = world;
    }

    /// <summary>What is known of the match.</summary>
    internal WorldContext Ctx => _parts.Ctx;
    internal World World => _parts.World;
    internal CalloutSystem Callouts => _parts.Callouts;
    internal PerceptionSystem Senses => _parts.Senses;
    internal NavigationSystem Nav => _parts.Nav;
    internal MindSystem Mind => _parts.Mind;
    internal VehicleRacingModule Vehicles => _parts.Vehicles;
    internal FlightModule Flight => _parts.Flight;
    internal ShooterModule Shooter => _parts.Shooter;
}

/// <summary>The pieces of one match's brain, made once with it.</summary>
internal sealed class BrainParts
{
    public readonly WorldContext Ctx;
    public World World = null!; // it makes them, and says so itself
    public readonly CalloutSystem Callouts;
    public readonly PerceptionSystem Senses;
    public readonly NavigationSystem Nav;
    public readonly MindSystem Mind;
    public readonly VehicleRacingModule Vehicles;
    public readonly FlightModule Flight;
    public readonly ShooterModule Shooter;

    public BrainParts(WorldContext ctx)
    {
        Ctx = ctx;
        Callouts = new CalloutSystem(this);
        Senses = new PerceptionSystem(this);
        Nav = new NavigationSystem(this);
        Mind = new MindSystem(this);
        Vehicles = new VehicleRacingModule(this);
        Flight = new FlightModule(this);
        Shooter = new ShooterModule(this);
    }
}
