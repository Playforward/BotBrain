using System.Text.Json.Serialization;

namespace BotBrain.Core;

/// <summary>
/// Who a player is, in twelve traits (V2-C): one skill, and eleven that run from 0 to 1 and are more often near an end than in
/// the middle, so that nearly everyone is far out in a few things. All else about a <see cref="Persona"/> that is a matter of
/// character follows from these; the rest is hands, eyes and small habits. It holds for any game: nothing here is about guns.
/// <para>Every number is a [guess]. The table of what became of each older trait is in the V2-C work order.</para>
/// </summary>
public sealed record PlayerProfile
{
    /// <summary>Overall ability, about -2.6 to +2.6.</summary>
    public float Skill { get; init; }
    /// <summary>Goes for people, and at danger, rather than waiting it out.</summary>
    public float Aggression { get; init; }
    /// <summary>Likes to be near whom it is up against.</summary>
    public float Closeness { get; init; }
    /// <summary>Waits before it acts.</summary>
    public float Patience { get; init; }
    /// <summary>Keeps to its habits and to what it was told.</summary>
    public float Discipline { get; init; }
    /// <summary>Plays for the others: friends and side before itself.</summary>
    public float Teamplay { get; init; }
    /// <summary>Keeps its head when things get hot.</summary>
    public float Nerve { get; init; }
    /// <summary>Holds it against people.</summary>
    public float Spite { get; init; }
    /// <summary>Wants to go and see.</summary>
    public float Curiosity { get; init; }
    /// <summary>Its feet are busy.</summary>
    public float Footwork { get; init; }
    /// <summary>Goes on with what does not work.</summary>
    public float Stubbornness { get; init; }
    /// <summary>Its temper moves fast and far.</summary>
    public float Volatility { get; init; }

    /// <summary>How it thinks. Worked out here, read on <see cref="MindFrame"/>, acted on in the modules (ShooterModule.Thinking.cs).</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<FocusStyle>))]
    public FocusStyle Focus { get; init; } = FocusStyle.Balanced;
    [JsonConverter(typeof(JsonStringEnumConverter<DuelMentality>))]
    public DuelMentality Duel { get; init; } = DuelMentality.Balanced;
    [JsonConverter(typeof(JsonStringEnumConverter<PushTempo>))]
    public PushTempo Tempo { get; init; } = PushTempo.Balanced;
    [JsonConverter(typeof(JsonStringEnumConverter<PressureResponse>))]
    public PressureResponse Pressure { get; init; } = PressureResponse.Balanced;
    [JsonConverter(typeof(JsonStringEnumConverter<ResourceHabit>))]
    public ResourceHabit Resources { get; init; } = ResourceHabit.Normal;
    /// <summary>How late it takes in what its screen says, s, 0.3 to 5.</summary>
    public float HudAttentionDelayS { get; init; }

    /// <summary>The eleven that run from 0 to 1, in the order they are drawn.</summary>
    [JsonIgnore]
    public float[] Core => [Aggression, Closeness, Patience, Discipline, Teamplay, Nerve, Spite, Curiosity, Footwork, Stubbornness, Volatility];

    /// <summary>What each kind of player leans to, in the order of <see cref="Core"/>. [guess]: about a sixth of the older bell curves' centres.</summary>
    private static ReadOnlySpan<float> LeansOf(PlayArchetype archetype) => archetype switch
    {
        //                          Aggr   Close  Pat    Disc   Team   Nerve  Spite  Cur    Foot   Stub   Vol
        PlayArchetype.Rusher =>   [+0.30f, +0.30f, -0.30f, -0.12f, -0.05f, +0.05f, 0f, +0.08f, +0.15f, +0.10f, +0.10f],
        PlayArchetype.Duelist =>  [+0.15f, +0.05f, -0.05f, +0.12f, -0.10f, +0.20f, +0.10f, +0.04f, +0.25f, +0.05f, -0.10f],
        PlayArchetype.Camper =>   [-0.25f, -0.30f, +0.35f, +0.08f, -0.05f, +0.10f, +0.05f, -0.22f, -0.15f, +0.10f, -0.15f],
        PlayArchetype.Flanker =>  [+0.06f, +0.05f, +0.04f, -0.10f, -0.10f, +0.05f, 0f, +0.35f, +0.10f, 0f, 0f],
        PlayArchetype.Medic =>    [-0.10f, -0.05f, +0.12f, +0.20f, +0.35f, +0.15f, -0.15f, -0.05f, -0.05f, 0f, -0.15f],
        PlayArchetype.Breacher => [+0.12f, +0.15f, -0.06f, +0.28f, +0.15f, +0.05f, 0f, -0.06f, 0f, +0.15f, 0f],
        PlayArchetype.Gearhead => [-0.05f, -0.15f, +0.14f, +0.18f, +0.10f, +0.05f, -0.05f, +0.04f, -0.10f, +0.10f, -0.05f],
        PlayArchetype.Menace =>   [+0.18f, 0f, -0.10f, -0.12f, -0.20f, -0.15f, +0.30f, +0.02f, 0f, +0.15f, +0.25f],
        PlayArchetype.Casual =>   [-0.14f, -0.05f, -0.07f, -0.22f, -0.05f, -0.20f, -0.05f, +0.12f, -0.15f, -0.10f, +0.10f],
        _ =>                      [0f, 0f, 0f, 0f, 0f, 0f, 0f, +0.05f, 0f, 0f, +0.15f],
    };

    /// <summary>
    /// The same player for the same seed, always. Each trait has a hash of its own, so none of the persona's streams moves: with
    /// the switch off (<see cref="IndividualityTuning.UnifiedProfile"/>) the same seed gives the same archetype, skill and name.
    /// </summary>
    public static PlayerProfile Draw(ulong seed, PlayArchetype archetype, float skill)
    {
        ReadOnlySpan<float> lean = LeansOf(archetype);
        float aggression = Trait(seed, "profile_aggression", lean[0]), closeness = Trait(seed, "profile_closeness", lean[1]),
            patience = Trait(seed, "profile_patience", lean[2]), teamplay = Trait(seed, "profile_teamplay", lean[4]);
        // What a kind of player cannot be and still be that kind.
        switch (archetype)
        {
            case PlayArchetype.Camper:
                aggression = MathF.Min(aggression, 0.60f);
                closeness = MathF.Min(closeness, 0.45f);
                patience = MathF.Max(patience, 0.40f);
                break;
            case PlayArchetype.Rusher:
                aggression = MathF.Max(aggression, 0.45f);
                closeness = MathF.Max(closeness, 0.55f);
                patience = MathF.Min(patience, 0.60f);
                break;
            case PlayArchetype.Medic:
                teamplay = MathF.Max(teamplay, 0.50f);
                break;
        }
        PlayerProfile p = new()
        {
            Aggression = aggression,
            Closeness = closeness,
            Patience = patience,
            Discipline = Trait(seed, "profile_discipline", lean[3]),
            Teamplay = teamplay,
            Nerve = Trait(seed, "profile_nerve", lean[5]),
            Spite = Trait(seed, "profile_spite", lean[6]),
            Curiosity = Trait(seed, "profile_curiosity", lean[7]),
            Footwork = Trait(seed, "profile_footwork", lean[8]),
            Stubbornness = Trait(seed, "profile_stubbornness", lean[9]),
            Volatility = Trait(seed, "profile_volatility", lean[10]),
        };
        return (p with
        {
            Duel = Pick(0.40f * C(p.Aggression) + 0.30f * C(p.Stubbornness) + 0.30f * C(p.Spite) - 0.40f * C(p.Discipline) + Own(seed, "style_duel"),
                DuelMentality.Pragmatist, DuelMentality.Balanced, DuelMentality.EgoDuelist),
            Tempo = Pick(0.45f * C(p.Aggression) + 0.25f * C(p.Closeness) + 0.15f * C(p.Teamplay) - 0.40f * C(p.Patience) + Own(seed, "style_tempo"),
                PushTempo.Baiter, PushTempo.Balanced, PushTempo.EntryFragger),
            Pressure = Pick(0.45f * C(p.Volatility) - 0.45f * C(p.Nerve) - 0.25f * C(p.Patience) + Own(seed, "style_pressure"),
                PressureResponse.Deliberate, PressureResponse.Balanced, PressureResponse.Impulsive),
            Resources = Pick(p.ReloadLean(seed), ResourceHabit.Forgetful, ResourceHabit.Normal, ResourceHabit.Compulsive),
        }).AtSkill(seed, skill);
    }

    /// <summary>The same player, this good: what it attends to and how soon it reads its screen go with that.</summary>
    internal PlayerProfile AtSkill(ulong seed, float skill)
    {
        float share = Math.Clamp(skill / 2f, -1f, 1f);
        FocusStyle focus = Pick(0.35f * C(Curiosity) + 0.25f * C(Discipline) - 0.35f * C(Volatility) + 0.25f * share + Own(seed, "style_focus"),
            FocusStyle.TunnelVision, FocusStyle.Balanced, FocusStyle.Scanner);
        float delay = 1.6f * MathF.Exp(-0.35f * skill) * (focus switch { FocusStyle.TunnelVision => 1.6f, FocusStyle.Scanner => 0.6f, _ => 1f })
            * PersonaHash.Float(seed, "hud_delay", 0.8f, 1.25f);
        return this with { Skill = skill, Focus = focus, HudAttentionDelayS = Math.Clamp(delay, 0.3f, 5f) };
    }

    // ---- What follows from the twelve ----

    /// <summary>A trait from 0 to 1 as one of the bell curves the older formulas are written for: half is 0, an end about 1.4 of its spread.</summary>
    internal static float Bell(float trait) => 2.8f * (trait - 0.5f);

    /// <summary>The same with a little of the player's own, so that those at the very end of a trait are not all one person, and a few go past it.</summary>
    internal static float Bell(float trait, ulong seed, string name) => Bell(trait) + PersonaHash.Float(seed, name, -0.35f, 0.35f);

    /// <summary>Two or three traits taken together sit nearer the middle than any one of them: out to the ends again, the more of them the harder.</summary>
    internal static float Spread(float mixed, float power = 0.7f)
    {
        float u = Math.Clamp(2f * mixed - 1f, -1f, 1f);
        return 0.5f + 0.5f * MathF.Sign(u) * MathF.Pow(MathF.Abs(u), power);
    }

    internal float Boldness => 0.75f * Aggression + 0.25f * Nerve;
    internal float Composure => Spread(0.65f * Nerve + 0.35f * (1f - Volatility));
    /// <summary>Does as its side asks.</summary>
    internal float Heeds => 0.6f * Teamplay + 0.4f * Discipline;

    /// <summary>The ten traits the plans and the fights read, from the twelve.</summary>
    internal Character Character => new(
        Restless: Spread(0.6f * (1f - Patience) + 0.25f * Volatility + 0.15f * Curiosity, 0.6f),
        Stubborn: Stubbornness,
        Loyal: Teamplay,
        Greedy: Spread(0.6f * (1f - Teamplay) + 0.4f * Aggression),
        Spiteful: Spite,
        Nosy: Curiosity,
        Dutiful: Spread(Heeds),
        Footwork: Footwork,
        Closeness: Closeness,
        Sly: Spread(0.4f * Curiosity + 0.35f * Patience + 0.25f * (1f - Aggression), 0.5f));

    /// <summary>Below 0 runs its magazine dry, above 0 tops up all the time. <see cref="ResourceHabit"/> and <see cref="Persona.ReloadHabit"/> both go by it, so they cannot disagree.</summary>
    internal float ReloadLean(ulong seed) =>
        0.35f * C(Patience) + 0.35f * C(Discipline) + 0.20f * C(1f - Nerve) - 0.20f * C(Aggression) + Own(seed, "style_resources");

    // ---- Drawing ----

    private static float Trait(ulong seed, string name, float lean)
    {
        float u = PersonaHash.Float(seed, name, -1f, 1f);
        return Math.Clamp(0.5f + 0.5f * MathF.Sign(u) * MathF.Pow(MathF.Abs(u), 0.6f) + lean, 0f, 1f);
    }

    /// <summary>A trait about its middle, -1 to 1.</summary>
    private static float C(float trait) => 2f * trait - 1f;

    /// <summary>What no trait explains.</summary>
    private static float Own(ulong seed, string name) => PersonaHash.Float(seed, name, -0.35f, 0.35f);

    /// <summary>[guess] Past this either way a style is marked: about a third of players each way.</summary>
    internal const float Marked = 0.25f;

    private static T Pick<T>(float lean, T low, T middle, T high) => lean < -Marked ? low : lean > Marked ? high : middle;
}
