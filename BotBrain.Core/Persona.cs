namespace BotBrain.Core;

/// <summary>Small, fast, seedable random source. A struct: keep it in a field, not a property.</summary>
public struct Rng(ulong seed)
{
    private ulong _state = seed * 0x9E3779B97F4A7C15UL + 0x632BE59BD9B4E019UL;

    public ulong NextU64()
    {
        ulong z = _state += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    /// <summary>Uniform in [0, 1).</summary>
    public float NextFloat() => (NextU64() >> 40) * (1f / (1 << 24));

    public float Range(float low, float high) => low + (high - low) * NextFloat();

    public int NextInt(int exclusiveMax) => (int)(NextU64() % (ulong)exclusiveMax);

    public float Gaussian()
    {
        float u = MathF.Max(NextFloat(), 1e-7f), v = NextFloat();
        return MathF.Sqrt(-2 * MathF.Log(u)) * MathF.Cos(2 * MathF.PI * v);
    }

    public float LogNormal(float median, float sigma) => median * MathF.Exp(sigma * Gaussian());
}

/// <summary>
/// A persistent bot identity: who it is and how it plays. Everything here is
/// game-independent; the same persona can be seated in any title.
/// </summary>
public sealed class Persona
{
    private static readonly string[] First =
    [
        "Shadow", "Toxic", "Silent", "Dark", "Mad", "Lucky", "Cyber", "Rogue", "Iron", "Ghost", "Frosty", "Crazy",
        "Sneaky", "Lazy", "Angry", "Salty", "Epic", "Rusty", "Turbo", "Grim", "Neon", "Hyper", "Dusty", "Lone",
    ];

    private static readonly string[] Second =
    [
        "Sniper", "Wolf", "Reaper", "Ninja", "Panda", "Killer", "Hawk", "Viper", "Pirate", "Wizard", "Tiger",
        "Bandit", "Noob", "Legend", "Camper", "Monkey", "Raptor", "Soldier", "Dragon", "Taco", "Hunter", "Mango",
    ];

    public ulong Seed { get; private init; }
    public string Name { get; private init; } = "";

    /// <summary>
    /// Phase 1b: the play style the bot drew before its temperament —
    /// "all-rounder", "slayer", "overwatch", "anchor", "objective" or
    /// "wanderer". Serializes with the persona JSON (the viewer and the
    /// fingerprint tool read it).
    /// </summary>
    public string Style { get; private init; } = "";

    /// <summary>Overall ability, roughly -2 (poor) to +2 (very good).</summary>
    public float Skill { get; private init; }

    /// <summary>Latent temperament: how willing it is to run at danger. Hidden; the visible traits derive from it.</summary>
    public float Boldness { get; private init; }

    /// <summary>Latent temperament: how long it will wait before it acts.</summary>
    public float Patience { get; private init; }

    /// <summary>Latent temperament: how tightly it keeps to habits and orders.</summary>
    public float Discipline { get; private init; }

    /// <summary>Latent temperament: how much it wants to look about and go and see.</summary>
    public float Curiosity { get; private init; }

    /// <summary>Latent temperament: how little fire and setbacks rattle it.</summary>
    public float Composure { get; private init; }

    /// <summary>Median time to notice something new in view, seconds.</summary>
    public float Reaction { get; private init; }

    /// <summary>How often the aim is re-planned, seconds. Between plans the thumb carries on as it was.</summary>
    public float PlanInterval { get; private init; }

    /// <summary>Time the hand aims to close an aiming error in, seconds. Lower is more forceful.</summary>
    public float AimTimeConstant { get; private init; }

    /// <summary>Error in judging how far to turn, as a fraction of the turn.</summary>
    public float AimNoise { get; private init; }

    /// <summary>Constant small aiming error, radians.</summary>
    public float AimJitter { get; private init; }

    /// <summary>Thumb unsteadiness, in stick units.</summary>
    public float Tremor { get; private init; }

    /// <summary>How quickly the thumb reaches where it is going, rad/s.</summary>
    public float ThumbSpeed { get; private init; }

    /// <summary>How much of a moving target's motion is anticipated, 0 to 1.</summary>
    public float Pursuit { get; private init; }

    /// <summary>How far off target the crosshair may be when the trigger is pulled; 1 is on the body.</summary>
    public float TriggerSlop { get; private init; }

    public float Aggression { get; private init; }
    public float Obedience { get; private init; }
    public float StrafeHabit { get; private init; }
    public float BurstDiscipline { get; private init; }
    public float ScanHabit { get; private init; }
    public float MemorySeconds { get; private init; }
    public float FovHalfAngle { get; private init; }
    public float PreferredRange { get; private init; }

    /// <summary>Chance, after being killed, of going back for whoever did it.</summary>
    public float Grudge { get; private init; }

    /// <summary>Chance of heading straight for gunfire heard in the distance.</summary>
    public float Rush { get; private init; }

    /// <summary>Chance of coming at a known fight from the side rather than head on.</summary>
    public float Flank { get; private init; }

    /// <summary>Where it likes to roam, from 0 (near its own spawn) to 1 (the enemy's). Middle of the map is 0.5.</summary>
    public float FrontLine { get; private init; }

    /// <summary>
    /// How far away a person is still easy to pick out, metres: at this
    /// distance noticing takes twice as long as up close, at twice it five
    /// times. Eyesight, screen and attention together.
    /// </summary>
    public float SpotDistance { get; private init; }

    /// <summary>Chance of settling at a vantage point and waiting there instead of roaming on.</summary>
    public float Camper { get; private init; }

    /// <summary>
    /// How far off, radians (one sigma, each way), the player's idea is of
    /// where a target's middle is. It stays off until the player sees the
    /// shots land and walks them in; a small, far figure makes it count.
    /// </summary>
    public float AimBias { get; private init; }

    /// <summary>
    /// The trigger is pulled once the crosshair is this close, radians, even
    /// if the target is smaller than that: people do not wait for a perfect
    /// line-up on someone far away.
    /// </summary>
    public float TriggerFloor { get; private init; }

    /// <summary>Beyond this, metres, the player does not open fire (moves closer instead) unless camping or being shot.</summary>
    public float HoldFireRange { get; private init; }

    /// <summary>
    /// When the objective it plays is lost (or won), the chance it goes to
    /// the team's other objective of the same kind rather than simply the
    /// nearest objective there is to play (World.Objectives.cs).
    /// </summary>
    public float Rotate { get; private init; }

    /// <summary>
    /// How well it keeps its head under fire, 0 to 1: near misses rattle a
    /// low-nerve player up to about twice as much as a high-nerve one
    /// (World.Suppression.cs). Bolder players tend to have more [guess].
    /// </summary>
    public float Nerve { get; private init; }

    /// <summary>
    /// How strongly its roam choices lean to this bot's own lanes, the sigma
    /// of a lognormal multiplier per roam point, stable for the bot's whole
    /// life in the match (cycle 03 item 2).
    /// </summary>
    public float LaneSigma { get; private init; }

    /// <summary>
    /// 0 picks the shortest way when roam points compete, 1 the way with the
    /// fewest turns (46% of real walkers prefer fewer turns; cycle 03 item 2).
    /// </summary>
    public float RouteTilt { get; private init; }

    /// <summary>
    /// How far off, metres (one sigma, each way), its hunt destinations
    /// scatter from the guessed place — not everyone to the same cell
    /// (cycle 03 item 2).
    /// </summary>
    public float HuntScatter { get; private init; }

    /// <summary>
    /// How strongly its camp spot choice leans to this bot's own windows, the
    /// sigma of a lognormal multiplier per vantage point (cycle 03 item 2).
    /// </summary>
    public float CampSector { get; private init; }

    /// <summary>
    /// Its own walking pace, a multiplier on the body's speeds: drawn
    /// lognormal (σ 0.16 around 1.0, clamped 0.76 to 1.02 — widened
    /// 2026-11-18, phase 1, from σ 0.13 clamped 0.8–1.0; the research's 2:1
    /// is compressed by the body's binary walk/sprint), fixed for the bot
    /// (cycle 03 item 3).
    /// </summary>
    public float SpeedMult { get; private init; }

    /// <summary>
    /// Its preferred passing side when meeting a teammate head on: +1 right
    /// (about 65%), −1 left (about 30%), 0 indifferent (cycle 03 item 3).
    /// </summary>
    public float PassingSide { get; private init; }

    /// <summary>
    /// How long it holds a steering point before refreshing it, seconds:
    /// slow repathers overshoot corners (cycle 03 item 3).
    /// </summary>
    public float RepathTau { get; private init; }

    /// <summary>
    /// Amplitude of its heading wobble while traveling, rad per √second —
    /// heavy-tailed, so a few bots weave and most barely drift
    /// (cycle 03 item 3).
    /// </summary>
    public float HeadingNoise { get; private init; }

    /// <summary>
    /// How far its line wanders off the straight way, as a fraction of the
    /// steer direction, evolving slowly through a life (cycle 03 item 3).
    /// </summary>
    public float Wander { get; private init; }

    /// <summary>
    /// Cycle 04 (M13 trait): the habitual height of the crosshair outside a
    /// fight, radians above level (negative: carried a little low, watching
    /// the ground ahead), −2.5° to +0.5°. [guess] No human reference yet.
    /// </summary>
    public float EyeLine { get; private init; }

    /// <summary>
    /// Cycle 05 (M13 trait): the look sensitivity the player set in the
    /// options, as a share of the game's top turn rate, 0.5 to 1.0 [guess —
    /// the range was widened 2026-11-18, phase 1, from cycle 05's own guess
    /// of 0.6–1.0: turn95 is the strongest identity axis and the real MAG
    /// population's spread is unmeasured]. The bot never turns faster than
    /// its own top, even with the stick over.
    /// </summary>
    public float Sensitivity { get; private init; }

    /// <summary>
    /// Cycle 06 (M13 trait): reload habit, 0 to 1 [guess at the spread].
    /// 0 runs dry: outside a fight it tops up only below about 4 rounds.
    /// 1 tops up compulsively, after every fight, even with 25 left.
    /// </summary>
    public float ReloadHabit { get; private init; }

    /// <summary>
    /// Phase 1a: how long its pauses at roam points run, seconds — drawn
    /// around per life in World.Skills.cs. Bold bots rest too little,
    /// patient ones too long.
    /// </summary>
    public float RestLength { get; private init; }

    /// <summary>
    /// Phase 1 (2026-11-18, texture work order): how much more or less often
    /// than the average player it stops at a roam arrival at all — a
    /// multiplier on the roam-pause chance (World.Skills.cs), not on the
    /// pauses' length (that is <see cref="RestLength"/>). Drawn at seating in
    /// the <see cref="Constant"/> pattern (World.cs), Patience raising it and
    /// Boldness lowering it, about 0.6 to 1.6 around a mean of 1 so the
    /// population's stops/min keeps its median while the spread across bots
    /// widens.
    /// </summary>
    public float RestRate { get; private init; }

    /// <summary>
    /// Phase 1a: how much room it keeps from a co-traveler, a multiplier on
    /// the soft spacing band in World.Decision.cs. Disciplined bots keep
    /// more room. The hard 1.5 m give-way rule does not scale with it.
    /// </summary>
    public float SpaceKeep { get; private init; }

    /// <summary>
    /// A stable per-(seed, index) preference multiplier, lognormal around 1:
    /// the same draw for this persona at this index for the whole match — the
    /// habit half of per-bot lane diversity (cycle 03 item 2).
    /// </summary>
    public static float Affinity(ulong seed, int index, float sigma)
    {
        Rng r = new(seed ^ ((ulong)index + 1) * 0x9E3779B97F4A7C15UL ^ 0x2545F4914F6CDD1DUL);
        return MathF.Exp(sigma * r.Gaussian());
    }

    /// <summary>
    /// A stable per-(seed, index) constant in [lo, hi): a quirk's cadence or
    /// amplitude, derived once from the persona seed at first need, in the
    /// pattern of <see cref="Affinity"/> (phase 1c). Callers use distinct
    /// indices, so one quirk's constants never shift another's.
    /// </summary>
    public static float Constant(ulong seed, int index, float lo, float hi)
    {
        Rng r = new(seed ^ ((ulong)index + 1) * 0x9E3779B97F4A7C15UL ^ 0x5157A1E5UL);
        return lo + (hi - lo) * (r.NextU64() >> 40) * (1f / (1 << 24));
    }

    /// <summary>The nine signature quirks (phase 1c), drawn from uniformly, never twice on one bot:</summary>
    private static readonly string[] QuirkNames =
    [
        "reload_after_kill", // tops the magazine up after every kill, whatever was left (the post-kill beat, World.Skills.cs).
        "checks_behind",     // looks fully round on ordinary roam legs and held posts, every few seconds of quiet (Travel, Post).
        "wall_hugger",       // travel wander leans toward the nearer wall, so it skims wall lines and building edges (Travel).
        "zigzag_open",       // sways side to side on purpose across open ground; walks normally in corridors (Travel).
        "favourite_spot",    // keeps coming back, life after life, to one roam point it picked (PickRoamTarget).
        "high_ground",       // camp spots, posts and roam points that stand well above their surroundings get extra weight (Camping, Post, Roaming).
        "prefire_corners",   // fires a short burst just before a blind corner the team lately met an enemy behind (Travel).
        "follows_mate",      // most roam picks land 8–15 m off the nearest living teammate instead of by weight (PickRoamTarget).
        "map_gazer",         // about once a minute of quiet roaming it stops, eyes down and still, then turns sharply to a fresh heading (Travel's roam pause).
    ];

    /// <summary>
    /// Phase 1c: rare, recognisable habits — none for most bots, at most two,
    /// never the same one twice; each shared by about 8% of bots, so a person
    /// can say "that's the guy who…". Drawn last on the primary stream (the
    /// quirk draw shifts no earlier trait). Consumed where CHANGING-BEHAVIOUR
    /// 2.1's "Signature quirks" table says. Serializes into the recording's
    /// persona JSON.
    /// </summary>
    public string[] Quirks { get; private init; } = [];

    /// <summary>Whether this persona carries a named signature quirk (phase 1c).</summary>
    public bool Has(string quirk) => Array.IndexOf(Quirks, quirk) >= 0;

    /// <summary>
    /// The six latent dimensions every visible trait derives from, in draw
    /// order. Phase 1b: the style layer shifts the centres here and nowhere
    /// else.
    /// </summary>
    private readonly record struct Temperament(
        float Skill, float Boldness, float Patience, float Discipline, float Curiosity, float Composure);

    /// <summary>
    /// Phase 1b: the six play styles, drawn before the temperament. Share is
    /// the population share; the five latents are each dimension's centre for
    /// the style; RangeLo/Hi are the metres the style likes to fight at
    /// (PreferredRange draws uniformly between them). The centres are weighted
    /// so every latent's population mean stays near 0 (see the style test).
    /// </summary>
    private static readonly (string Name, float Share, float Boldness, float Patience, float Discipline,
        float Curiosity, float Composure, float Skill, float RangeLo, float RangeHi)[] Styles =
    [
        ("all-rounder", 0.35f, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f, 12f, 35f),
        ("slayer", 0.15f, 1.1f, -0.8f, -0.3f, 0.5f, 0.2f, 0.3f, 8f, 18f),
        ("overwatch", 0.15f, -0.7f, 1.0f, 0.3f, -0.4f, 0.4f, 0.0f, 22f, 45f),
        ("anchor", 0.15f, 0.0f, 0.4f, 1.0f, -0.2f, 0.0f, 0.0f, 14f, 32f),
        ("objective", 0.10f, -0.2f, 0.1f, 0.8f, -0.3f, 0.0f, 0.0f, 12f, 30f),
        ("wanderer", 0.10f, -0.2f, -0.4f, -0.3f, 1.2f, 0.0f, -0.8f, 12f, 35f),
    ];

    /// <summary>
    /// How much of its own noise a style adds to each latent. The work
    /// order's ~0.85, raised to 0.95 (2026-11-18): with the styles' centres
    /// mixed in, 0.85 left Composure's population sd at 0.86 and this test's
    /// 400 seeds landed under the 0.85–1.15 band, while 0.95 puts every
    /// latent at a population sd of about 1 — which the 60/40 trait
    /// derivations and phase 1a's "population ~N(0,1)" assume.
    /// </summary>
    private const float StyleSpread = 0.95f;

    private static Temperament DrawTemperament(ref Rng rng, out int styleIndex)
    {
        // Phase 1b (2026-11-18): the style comes first — one draw against the
        // cumulative shares — then the six latents are drawn around that
        // style's centre, each with StyleSpread of its own Gaussian noise.
        // The clamps are the phase-1a ones (Skill ±2, the rest ±2.5).
        float roll = rng.NextFloat();
        styleIndex = Styles.Length - 1;
        float upto = 0;
        for (int i = 0; i < Styles.Length; i++)
        {
            if (roll < (upto += Styles[i].Share))
            {
                styleIndex = i;
                break;
            }
        }
        (float skill, float boldness, float patience, float discipline, float curiosity, float composure) =
            (Styles[styleIndex].Skill, Styles[styleIndex].Boldness, Styles[styleIndex].Patience,
                Styles[styleIndex].Discipline, Styles[styleIndex].Curiosity, Styles[styleIndex].Composure);
        skill = Math.Clamp(skill + StyleSpread * rng.Gaussian(), -2f, 2f);
        boldness = Math.Clamp(boldness + StyleSpread * rng.Gaussian(), -2.5f, 2.5f);
        patience = Math.Clamp(patience + StyleSpread * rng.Gaussian(), -2.5f, 2.5f);
        discipline = Math.Clamp(discipline + StyleSpread * rng.Gaussian(), -2.5f, 2.5f);
        curiosity = Math.Clamp(curiosity + StyleSpread * rng.Gaussian(), -2.5f, 2.5f);
        composure = Math.Clamp(composure + StyleSpread * rng.Gaussian(), -2.5f, 2.5f);
        return new Temperament(skill, boldness, patience, discipline, curiosity, composure);
    }

    public static Persona Generate(ulong seed)
    {
        // Draw order (phase 1a, 2026-11-18; styles added in phase 1b the same
        // day): the play style first, then the six latent dimensions around
        // the style's centre, then the name, then the visible traits. Every
        // re-derived trait is about 60% its latent temperament plus 40% its
        // own noise, so a bot is a character, not a bag of independent rolls.
        // The styles re-rolled every seed's persona again on 2026-11-18 (a new
        // baseline was taken).
        Rng rng = new(seed);
        Temperament t = DrawTemperament(ref rng, out int styleIndex);
        string styleName = Styles[styleIndex].Name;
        string name = First[rng.NextInt(First.Length)] + Second[rng.NextInt(Second.Length)];
        name = rng.NextInt(3) switch
        {
            0 => name + rng.NextInt(100),
            1 => "xX" + name + "Xx",
            _ => name,
        };
        // The second stream keeps the texture traits that stay independent
        // (their own noise, no temperament) and the bimodal levels.
        Rng style = new(seed ^ 0x5157A1E5UL);

        // Re-derived traits, drawn from the primary stream in this fixed
        // order. Each comment shows the split: weight × latent carries about
        // 60% of the trait's spread, its own Gaussian noise about 40%.
        float aggression = Math.Clamp(0.55f + 0.157f * t.Boldness + 0.128f * rng.Gaussian(), 0.2f, 0.9f);
        float obedience = Math.Clamp(0.65f + 0.157f * t.Discipline + 0.128f * rng.Gaussian(), 0.3f, 1f);
        float burstDiscipline = Math.Clamp(0.5f + 0.224f * t.Discipline + 0.183f * rng.Gaussian(), 0f, 1f);
        float scanHabit = Math.Clamp(0.65f + 0.157f * t.Curiosity + 0.128f * rng.Gaussian(), 0.3f, 1f);
        float memorySeconds = Math.Clamp(10f + 1.79f * t.Composure + 1.46f * rng.Gaussian(), 6f, 14f);
        float holdFireRange = Math.Clamp(82.5f + 12.3f * t.Patience + 10f * rng.Gaussian(), 55f, 110f);
        float rotate = Math.Clamp(0.5f + 0.089f * t.Discipline + 0.073f * rng.Gaussian(), 0.3f, 0.7f);
        float routeTilt = Math.Clamp(0.5f + 0.2f * t.Discipline + 0.165f * rng.Gaussian(), 0.05f, 0.95f);
        float laneSigma = Math.Clamp(0.85f + 0.112f * t.Curiosity + 0.091f * rng.Gaussian(), 0.6f, 1.1f);
        float huntScatter = Math.Clamp(6f + 1.79f * t.Curiosity + 1.46f * rng.Gaussian(), 2f, 10f);
        // Cycle 03's heavy tail, restored in phase 1b (2026-11-18): the
        // re-derivation had left Wander a symmetric Gaussian; it is lognormal
        // again around a Curiosity-scaled median (σ 0.7), so a few bots weave
        // hard and most barely drift. Draw order: it keeps its place in the
        // re-derived block, after huntScatter and before reloadHabit.
        float wander = Math.Clamp(rng.LogNormal(0.15f + 0.06f * t.Curiosity, 0.7f), 0.05f, 0.6f);
        float reloadHabit = Math.Clamp(0.5f + 0.224f * t.Patience + 0.183f * rng.Gaussian(), 0f, 1f);
        // Two latents meet here: bold bots rest too little, patient ones too long.
        float restLength = Math.Clamp(1.15f + 0.19f * t.Patience - 0.19f * t.Boldness + 0.22f * rng.Gaussian(), 0.5f, 2.5f);
        // Phase 1 texture (2026-11-18): how much more or less often than the
        // average player it stops at a roam arrival at all — a multiplier on
        // the roam-pause chance (World.Skills.cs), not on the pauses' length
        // (RestLength's job). Drawn in the Persona.Constant pattern (index
        // 11, distinct from the quirks' and CoverDrive's), Patience raising
        // it and Boldness lowering it, so it serializes with the persona and
        // never reshuffles another draw. Mean 1: the population's stops/min
        // median holds while the spread across bots widens.
        float restRate = Math.Clamp(1f + 0.18f * t.Patience - 0.18f * t.Boldness
            + 0.35f * Persona.Constant(seed, 11, -1f, 1f), 0.6f, 1.6f);
        float spaceKeep = Math.Clamp(1f + 0.09f * t.Discipline + 0.075f * rng.Gaussian(), 0.6f, 1.4f);
        // Curiosity raises the flanker roll; the levels keep their old draws.
        float flank = rng.NextFloat() < Math.Clamp(0.3f + 0.08f * t.Curiosity, 0.05f, 0.55f)
            ? style.Range(0.5f, 0.9f) : style.Range(0f, 0.2f);
        // Patience raises the camper roll, boldness lowers it a little; the
        // share stays about one in four. Patient campers sit tighter.
        float camper = rng.NextFloat() < Math.Clamp(0.25f + 0.12f * t.Patience - 0.05f * t.Boldness, 0.03f, 0.6f)
            ? Math.Clamp(0.775f + 0.05f * t.Patience + 0.065f * rng.Gaussian(), 0.6f, 0.95f)
            : style.Range(0f, 0.1f);
        // ~60% Boldness + 40% own noise, with −0.5 × Flank kept: flankers
        // rarely run straight at gunfire (the base carries the flank term's
        // −0.14 so the population mean stays 0.43).
        float rush = Math.Clamp(0.57f + 0.15f * t.Boldness + 0.12f * rng.Gaussian() - 0.5f * flank, 0f, 1f);
        // Nerve is shared: Boldness and Composure carry it together, and
        // suppression reaches it only through Nerve (no second path).
        float nerve = Math.Clamp(0.52f + 0.09f * (t.Boldness + t.Composure) + 0.104f * rng.Gaussian(), 0.05f, 0.95f);

        // The four initializer draws that come from the primary stream,
        // hoisted here so the quirk draw (below) stays the last primary draw
        // of the whole generation — the initializer itself only reads the
        // second stream after this point. Same draws, same order, same
        // values for every seed.
        float strafeHabit = Math.Clamp(rng.Range(0.3f, 1f) + 0.1f * t.Skill, 0f, 1f);
        // What the screen shows plus a little: people do not notice much at its edges anyway.
        float fovHalfAngle = 0.7f + rng.Range(-0.08f, 0.08f);
        // Phase 1b: the style's fighting distance, plus its own noise —
        // the overall range is now 8 to 45 m (CHANGING-BEHAVIOUR 2.1).
        float preferredRange = rng.Range(Styles[styleIndex].RangeLo, Styles[styleIndex].RangeHi);
        float frontLine = Math.Clamp(0.52f + 0.072f * t.Boldness + 0.059f * rng.Gaussian(), 0.2f, 0.8f);

        // Phase 1c (2026-11-18): signature quirks, drawn last on the primary
        // stream so no earlier trait is re-rolled for any seed. Count: 0
        // quirks 45%, 1 quirk 40%, 2 quirks 15% [guess at the spread]; each
        // quirk uniform over the nine, never twice on one bot. Expected share
        // per quirk ≈ (0.40 + 2×0.15) / 9 ≈ 7.8%.
        string[] quirks = [];
        float quirkRoll = rng.NextFloat();
        int quirkCount = quirkRoll < 0.45f ? 0 : quirkRoll < 0.85f ? 1 : 2;
        if (quirkCount > 0)
        {
            string[] picked = new string[quirkCount];
            int have = 0;
            while (have < quirkCount)
            {
                string quirk = QuirkNames[rng.NextInt(QuirkNames.Length)];
                bool seen = false;
                for (int i = 0; i < have; i++)
                    seen |= picked[i] == quirk;
                if (!seen)
                    picked[have++] = quirk;
            }
            quirks = picked;
        }

        return new Persona
        {
            Seed = seed,
            Name = name,
            Style = styleName,
            Quirks = quirks,
            Skill = t.Skill,
            Boldness = t.Boldness,
            Patience = t.Patience,
            Discipline = t.Discipline,
            Curiosity = t.Curiosity,
            Composure = t.Composure,
            Reaction = 0.26f - 0.035f * t.Skill,
            PlanInterval = 0.12f - 0.015f * t.Skill,
            AimTimeConstant = 0.20f - 0.03f * t.Skill,
            AimNoise = 0.18f - 0.05f * t.Skill,
            AimJitter = 0.004f - 0.001f * t.Skill,
            Tremor = 0.015f - 0.004f * t.Skill,
            ThumbSpeed = 26f + 3f * t.Skill,
            Pursuit = 0.6f + 0.12f * t.Skill,
            TriggerSlop = 1.6f - 0.3f * t.Skill,
            Aggression = aggression,
            Obedience = obedience,
            StrafeHabit = strafeHabit,
            BurstDiscipline = burstDiscipline,
            ScanHabit = scanHabit,
            MemorySeconds = memorySeconds,
            FovHalfAngle = fovHalfAngle,
            PreferredRange = preferredRange,
            Grudge = Math.Clamp(style.Range(0.05f, 0.7f) + 0.2f * aggression, 0f, 1f),
            Rush = rush,
            Flank = flank,
            FrontLine = frontLine,
            SpotDistance = Math.Clamp(45f + 7f * t.Skill + style.Range(-7f, 7f), 26f, 64f),
            Camper = camper,
            AimBias = Math.Clamp(0.007f - 0.0015f * t.Skill + style.Range(-0.0012f, 0.0012f), 0.003f, 0.011f),
            TriggerFloor = Math.Clamp(0.012f - 0.002f * t.Skill + style.Range(-0.002f, 0.002f), 0.006f, 0.018f),
            HoldFireRange = holdFireRange,
            Rotate = rotate,
            Nerve = nerve,
            LaneSigma = laneSigma,
            RouteTilt = routeTilt,
            HuntScatter = huntScatter,
            CampSector = style.Range(0.4f, 1f),
            SpeedMult = Math.Clamp(style.LogNormal(1f, 0.16f), 0.76f, 1.02f),
            PassingSide = style.NextFloat() < 0.65f ? 1f : style.NextFloat() < 0.86f ? -1f : 0f,
            RepathTau = style.Range(0.25f, 0.8f),
            HeadingNoise = Math.Clamp(style.LogNormal(0.04f, 0.9f), 0.005f, 0.3f),
            Wander = wander,
            EyeLine = style.Range(-2.5f, 0.5f) * MathF.PI / 180f,
            // Phase 1 (2026-11-18, texture work order): the range widens from
            // cycle 05's own guess of 0.6–1.0 — turn95 is the strongest
            // identity axis and the real spread is unmeasured [guess].
            // Phase 1 (2026-11-18, texture work order): the range widens from
            // cycle 05's own guess of 0.6–1.0 — turn95 is the strongest
            // identity axis and the real spread is unmeasured [guess].
            Sensitivity = style.Range(0.6f, 1f),
            ReloadHabit = reloadHabit,
            RestLength = restLength,
            RestRate = restRate,
            SpaceKeep = spaceKeep,
        };
    }
}
