namespace BotBrain.Core;

/// <summary>
/// What a job that a kind of game gave a player does to what it wants (V2-C). The mind keeps the motive, which any game has
/// (<see cref="MatchMotivation"/>); the kind of game may put a job on top (a shooter's raider, watchdog, fixer...) and says here how
/// it leans the player. The mind reads the leans and never which job it is. Multipliers are 1 for no lean.
/// </summary>
/// <param name="Name">What it is called in recordings and reports.</param>
internal sealed record JobLean(MatchAgenda Name)
{
    /// <summary>On the options a player weighs: its objective, going after people seen, after people heard of, settling in a spot.</summary>
    public float Objective { get; init; } = 1f;
    public float Chase { get; init; } = 1f;
    public float Hunt { get; init; } = 1f;
    public float Camp { get; init; } = 1f;
    /// <summary>How far an order is heard, how readily it goes in with a push, how long it sits, how far it goes for a vehicle.</summary>
    public float Heed { get; init; } = 1f;
    public float Push { get; init; } = 1f;
    public float CampPatience { get; init; } = 1f;
    public float Vehicles { get; init; } = 1f;
    /// <summary>How likely it is to run past the first line; null where the job says nothing.</summary>
    public float? RunsPast { get; init; }
    /// <summary>How it attacks and where it stands to defend; null where the job says nothing.</summary>
    public AttackManner? Manner { get; init; }
    public PostBand? Band { get; init; }
    /// <summary>Nobody tags along with one on this job.</summary>
    public bool Alone { get; init; }
    /// <summary>How much it would like each kind of plan.</summary>
    public (PlanKind Kind, float Want)[] Plans { get; init; } = [];
}
