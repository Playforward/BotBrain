using System.Numerics;
using System.Runtime.CompilerServices;

namespace BotBrain.Core;

/// <summary>
/// What a kind of game may know of the mind of the player it moves (V2-B): what it wants and how much, how it feels, who it
/// is with. With <see cref="PlayerHands"/> it is all a module reads of a player; what happened to the player it tells the mind
/// through <see cref="IPlayerMind"/>. A view, not a copy: it always says what is so now, and making one costs nothing.
/// <para>Here is what every kind of game reads; MindFrame.Traits.cs has the finer habits, MindFrame.Social.cs what the mind
/// makes of the moment.</para>
/// </summary>
internal readonly partial struct MindFrame
{
    private readonly Agent? _a;
    private readonly Persona _p;

    public MindFrame(Agent a)
    {
        _a = a;
        _p = a.P;
    }

    private MindFrame(Persona p) => _p = p;

    /// <summary>A player on paper, not in a match: its traits, and nothing of the moment.</summary>
    public static implicit operator MindFrame(Persona p) => new(p);

    private MindSystem Self => _a!.Self;

    /// <summary>A trait drawn as a bell curve, as the share of players below it: 0 to 1, half at the middle [guess: the logistic curve nearest the bell].</summary>
    private static float Share(float bell) => 1f / (1f + MathF.Exp(-1.7f * bell));

    // ---- Drives, 0 to 1 ----

    /// <summary>How willing it is to run at danger.</summary>
    public float RiskAppetite => Share(_p.Boldness);
    /// <summary>How much it goes for people.</summary>
    public float Aggression => _p.Aggression;
    /// <summary>How long it will wait before it acts.</summary>
    public float Patience => Share(_p.Patience);
    /// <summary>How far the job its side gave it comes first.</summary>
    public float TeamFocus => _a!.Char.Dutiful;
    /// <summary>How much it wants the points, the kills and the good things.</summary>
    public float Greed => _a!.Char.Greedy;
    /// <summary>How much it wants to go and see.</summary>
    public float Curiosity => _a!.Char.Nosy;
    /// <summary>How long it goes on with what does not work.</summary>
    public float Stubbornness => _a!.Char.Stubborn;
    /// <summary>Taking its time and hitting (1) against being quick about it (0) [guess: the patient and the disciplined].</summary>
    public float PrecisionVsSpeed => Share(0.7f * (_p.Patience + _p.Discipline));
    /// <summary>How near it likes to be to whom it fights.</summary>
    public float Closeness => _a!.Char.Closeness;
    /// <summary>How much its feet do in a fight.</summary>
    public float Footwork => _a!.Char.Footwork;

    // ---- Levels ----

    /// <summary>Which way its feelings push it now: -1 back, +1 forward.</summary>
    public float TiltDrive => FeltDrive;
    /// <summary>Overall ability, about -2.6 (poor) to +2.6 (very good).</summary>
    public float Skill => _p.Skill;

    // ---- How it thinks: middling for everyone with the profile off ----

    public FocusStyle FocusStyle => _p.Profile?.Focus ?? FocusStyle.Balanced;
    public DuelMentality DuelMentality => _p.Profile?.Duel ?? DuelMentality.Balanced;
    public PushTempo PushTempo => _p.Profile?.Tempo ?? PushTempo.Balanced;
    public PressureResponse PressureResponse => _p.Profile?.Pressure ?? PressureResponse.Balanced;
    public ResourceHabit ResourceHabit => _p.Profile?.Resources ?? ResourceHabit.Normal;
    /// <summary>Its marked habits of mind in a few words; null for none.</summary>
    public string? ThinksLike => Habits.GetOrAdd((FocusStyle, DuelMentality, PushTempo, PressureResponse, ResourceHabit), static h =>
    {
        string all = string.Join(", ", new[] { h.Item1.ToString(), h.Item2.ToString(), h.Item3.ToString(), h.Item4.ToString(), h.Item5.ToString() }
            .Where(x => x is not ("Balanced" or "Normal")));
        return all.Length > 0 ? all : null;
    });

    /// <summary>Those words for each mixture of habits there is: the recording asks for them twice a second for everybody.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(FocusStyle, DuelMentality, PushTempo, PressureResponse, ResourceHabit), string?> Habits = new();

    /// <summary>How late it takes in what its screen says, s.</summary>
    public float HudAttentionDelayS => _p.Profile?.HudAttentionDelayS ?? 0f;

    // ---- Friends, the side, and what it remembers ----

    public PartyRole PartyRole => _a!.Social.Party < 0 ? PartyRole.Solo : _a!.Social.PlaysPart != PartyRole.Solo ? _a!.Social.PlaysPart : CompanyLead is null ? PartyRole.Member : PartyRole.Follower;
    /// <summary>Where a friend wants it; null for nowhere (nobody says yet).</summary>
    public Vector3? FriendSectorTarget => null;
    /// <summary>What its side has asked of it, once it has noticed; null for nothing, and for whoever does as it likes (TeamPlanner.cs).</summary>
    public TeamAssignment? TeamAssignment => Self.Teams.AssignmentOf(_a!);
    /// <summary>It was asked for something and does as it likes for now.</summary>
    public bool GoesItsOwnWay => Self.Now < _a!.Task.OwnWayUntil;
    /// <summary>Something of its own it is up to; null for nothing (SideQuestSystem.cs).</summary>
    public SideQuestView? SideQuest => _a!.Quest.Active ? new(_a.Quest.Now.Kind.ToString(), _a.Quest.Now.Waypoint, 1f) : null;
    /// <summary>How dangerous it believes a place to be, 0 to 1 (PrivateBeliefSystem.cs).</summary>
    public float PrivateDangerAt(Vector3 at) => Self.BeliefsOn ? MathF.Min(1f, Self.DangerAt(_a!, new Vector2(at.X, at.Y), at.Z)) : 0f;
    /// <summary>How it remembers a place, -1 badly to +1 well (EpisodicMemorySystem.cs).</summary>
    public float EpisodicValenceAt(Vector3 at) => Self.ValenceAt(_a!, at);
}
