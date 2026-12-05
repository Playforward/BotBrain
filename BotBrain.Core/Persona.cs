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
/// The cast lean of, a small axis on
/// top of the six styles: the patient Holder, the committed Rusher and the
/// ratio-protecting Stat-padder, with most bots Regular. It is a lean, not a
/// cage — a Rusher can be an anchor's style, and the role/kit still speak.
/// </summary>
public enum CastKind : byte
{
    Regular,
    /// <summary>Long life by never taking a bad fight: a post, a lane, early cover, mines on the way in.</summary>
    Holder,
    /// <summary>Commits every life and dies for it: the drive is the point.</summary>
    Rusher,
    /// <summary>Plays the ratio: hangs back, covers the objective from outside, will not push.</summary>
    StatPadder,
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
    /// the play style the bot drew before its temperament —
    /// "all-rounder", "slayer", "overwatch", "anchor", "objective" or
    /// "wanderer". Serializes with the persona JSON (the viewer and the
    /// fingerprint tool read it).
    /// </summary>
    public string Style { get; private init; } = "";

    /// <summary>
    /// The cast lean. Drawn on its own
    /// stream so the six styles and every older trait keep their values. Since
    /// 2026-11-27 the lean roll is weighted by the person already drawn
    /// (Holder from Patience and low Boldness, Rusher from Boldness and
    /// Aggression, Stat-padder never for the objective style); the shares are
    /// audited, never targeted. Population shares [guess, one 20,000-persona
    /// draw]: Regular about 67%, Holder about 12%, Rusher about 12%,
    /// Stat-padder about 9%.
    /// </summary>
    public CastKind Cast { get; private init; }

    /// <summary>
    /// Follows ↔ sticks, 0..1 [guess]: how strongly objective choice leans to
    /// the team's freshest contact and the objective being taken (the FRAGO
    /// crowd) rather than the lane it was given (the lane loyalist).
    /// </summary>
    public float Follows { get; private init; }

    /// <summary>
    /// Overall ability, roughly -2.6 (poor) to +2.6 (very good). Widened
    /// 2026-11-26: N(0, 1) clamped at ±2.6,
    /// so about 1% sit beyond ±2.33 at each end [guess].
    /// </summary>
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
    /// life in the match.
    /// </summary>
    public float LaneSigma { get; private init; }

    /// <summary>
    /// 0 picks the shortest way when roam points compete, 1 the way with the
    /// fewest turns (46% of real walkers prefer fewer turns).
    /// </summary>
    public float RouteTilt { get; private init; }

    /// <summary>
    /// How far off, metres (one sigma, each way), its hunt destinations
    /// scatter from the guessed place — not everyone to the same cell.
    /// </summary>
    public float HuntScatter { get; private init; }

    /// <summary>
    /// How strongly its camp spot choice leans to this bot's own windows, the
    /// sigma of a lognormal multiplier per vantage point.
    /// </summary>
    public float CampSector { get; private init; }

    /// <summary>
    /// Its own walking pace, a multiplier on the body's speeds: drawn
    /// lognormal (σ 0.16 around 1.0, clamped 0.76 to 1.02 — widened
    /// 2026-11-18 from σ 0.13 clamped 0.8–1.0; the research's 2:1
    /// is compressed by the body's binary walk/sprint), fixed for the bot.
    /// </summary>
    public float SpeedMult { get; private init; }

    /// <summary>
    /// Its preferred passing side when meeting a teammate head on: +1 right
    /// (about 65%), −1 left (about 30%), 0 indifferent.
    /// </summary>
    public float PassingSide { get; private init; }

    /// <summary>
    /// How long it holds a steering point before refreshing it, seconds:
    /// slow repathers overshoot corners.
    /// </summary>
    public float RepathTau { get; private init; }

    /// <summary>
    /// Amplitude of its heading wobble while traveling, rad per √second —
    /// heavy-tailed, so a few bots weave and most barely drift.
    /// </summary>
    public float HeadingNoise { get; private init; }

    /// <summary>
    /// How far its line wanders off the straight way, as a fraction of the
    /// steer direction, evolving slowly through a life.
    /// </summary>
    public float Wander { get; private init; }

    /// <summary>
    /// The habitual height of the crosshair outside a
    /// fight, radians above level (negative: carried a little low, watching
    /// the ground ahead), −2.5° to +0.5°. [guess] No human reference yet.
    /// </summary>
    public float EyeLine { get; private init; }

    /// <summary>
    /// The look sensitivity the player set in the
    /// options, as a share of the game's top turn rate, 0.5 to 1.0 [guess —
    /// the range was widened 2026-11-18 from the first guess
    /// of 0.6–1.0: turn95 is the strongest identity axis and the real MAG
    /// population's spread is unmeasured]. The bot never turns faster than
    /// its own top, even with the stick over.
    /// </summary>
    public float Sensitivity { get; private init; }

    /// <summary>
    /// The persona as it was before K3 (2026-11-29): no decision skill (4 enemy
    /// slots, notice scale 1, no mistakes). For worlds run with
    /// <see cref="BrainOptions.DecisionSkill"/> off, so the older mechanisms'
    /// fixtures keep the conditions they were pinned under.
    /// </summary>
    internal Persona WithoutDecisionSkill()
    {
        Persona copy = (Persona)MemberwiseClone();
        copy.TrackSlots = 4;
        copy.NoticeScale = 1f;
        copy.MistakeRate = 0f;
        return copy;
    }

    /// <summary>
    /// K3 (2026-11-29): how much of the tactical game this player has, 0 to 1
    /// [guess throughout]. A logistic of Skill plus a personal wobble, centred
    /// at Skill +0.9, so the median player sits near 0.2 and only the top
    /// tenth or so passes 0.8: the median MAG player was tactically poor and
    /// veterans were the exception, while the hands
    /// (K2) stay symmetric. The wobble comes from the player's own stream
    /// (<c>savvyRng</c>), so no older trait re-rolls. Decisions read this,
    /// never Skill directly.
    /// </summary>
    public float Savvy { get; private set; }

    /// <summary>
    /// How much this player likes being on a mounted gun, 0 to 1 [guess
    /// throughout]: overwatch and anchor players lean high, the bold and
    /// rushers low, patient players a little higher. Its own stream, so no
    /// older trait re-rolls. Read in World.Guns.cs.
    /// </summary>
    public float GunLove { get; private set; }

    /// <summary>
    /// How much this player wants the wheel of a vehicle, 0 to 1 [guess
    /// throughout]: the bold and the objective-minded lean high, campers and
    /// gun-lovers lower. Its own stream, so no older trait re-rolls. Read in
    /// World.Driving.cs.
    /// </summary>
    public float DriveLove { get; private set; }

    /// <summary>
    /// How carefully it drives, 0 (foot down, corners fast, parks close) to
    /// 1 (slow round corners, parks well back) [guess]. Patience and
    /// Discipline lean it up, Boldness down. Its own stream, with DriveLove.
    /// </summary>
    public float DriveCare { get; private set; }

    /// <summary>
    /// Leadership standing, 0 to 1 [guess throughout]: how good a leader this
    /// player is, which a body that appoints leaders weighs its picks by. Tied
    /// only loosely to <see cref="Savvy"/> (correlation about 0.3 in a 20,000
    /// draw): plenty of veterans lead badly and a few middling players lead
    /// well. Its own stream, so no older trait re-rolls. Read in World.Leaders.cs.
    /// </summary>
    public float Leadership { get; private set; }

    /// <summary>
    /// Reading the fight, 0 to 1 [guess]: where the enemy is weak, which
    /// objective opens the next, when to switch. Mostly Savvy, plus Leadership.
    /// A poor reader orders the objective nearest itself.
    /// </summary>
    public float ReadsFight { get; private set; }

    /// <summary>
    /// Initiative, 0 to 1 [guess]: how often a leader gives orders at all and
    /// how soon it changes them. About a third of players sit near 0 and as
    /// leaders never set an order; a middling one sets it and lets it go stale.
    /// </summary>
    public float Initiative { get; private set; }

    /// <summary>
    /// Strike timing, 0 to 1 [guess]: calling a strike on a fresh cluster or a
    /// defended objective, not empty ground, an old contact or its own men.
    /// </summary>
    public float StrikeSense { get; private set; }

    /// <summary>K3: how many enemies a player keeps in mind at once, 2 to 4 (rookies tunnel on one and miss the second) [guess].</summary>
    public int TrackSlots { get; private set; }

    /// <summary>K3: multiplier on how hard an enemy is to notice, 1.35 for a rookie to 0.75 for a veteran [guess].</summary>
    public float NoticeScale { get; private set; }

    /// <summary>K3: combat-side mistakes per minute of play, from about 1.5 for a rookie to about 0.1 for a veteran, times a personal factor [guess].</summary>
    public float MistakeRate { get; private set; }

    /// <summary>
    /// Reload habit, 0 to 1 [guess at the spread].
    /// 0 runs dry: outside a fight it tops up only below about 4 rounds.
    /// 1 tops up compulsively, after every fight, even with 25 left.
    /// </summary>
    public float ReloadHabit { get; private init; }

    /// <summary>
    /// how long its pauses at roam points run, seconds — drawn
    /// around per life in World.Skills.cs. Bold bots rest too little,
    /// patient ones too long.
    /// </summary>
    public float RestLength { get; private init; }

    /// <summary>
    /// 2026-11-18: how much more or less often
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
    /// how much room it keeps from a co-traveler, a multiplier on
    /// the soft spacing band in World.Decision.cs. Disciplined bots keep
    /// more room. The hard 1.5 m give-way rule does not scale with it.
    /// </summary>
    public float SpaceKeep { get; private init; }

    /// <summary>
    /// A stable per-(seed, index) preference multiplier, lognormal around 1:
    /// the same draw for this persona at this index for the whole match — the
    /// habit half of per-bot lane diversity.
    /// </summary>
    public static float Affinity(ulong seed, int index, float sigma)
    {
        Rng r = new(seed ^ ((ulong)index + 1) * 0x9E3779B97F4A7C15UL ^ 0x2545F4914F6CDD1DUL);
        return MathF.Exp(sigma * r.Gaussian());
    }

    /// <summary>
    /// A stable per-(seed, index) constant in [lo, hi): a quirk's cadence or
    /// amplitude, derived once from the persona seed at first need, in the
    /// pattern of <see cref="Affinity"/> . Callers use distinct
    /// indices, so one quirk's constants never shift another's.
    /// </summary>
    public static float Constant(ulong seed, int index, float lo, float hi)
    {
        Rng r = new(seed ^ ((ulong)index + 1) * 0x9E3779B97F4A7C15UL ^ 0x5157A1E5UL);
        return lo + (hi - lo) * (r.NextU64() >> 40) * (1f / (1 << 24));
    }

    /// <summary>The nine signature quirks, drawn from uniformly, never twice on one bot:</summary>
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
    /// rare, recognisable habits — none for most bots, at most two,
    /// never the same one twice; each shared by about 8% of bots, so a person
    /// can say "that's the guy who…". Drawn last on the primary stream (the
    /// quirk draw shifts no earlier trait). Consumed where CHANGING-BEHAVIOUR
    /// 2.1's "Signature quirks" table says. Serializes into the recording's
    /// persona JSON.
    /// </summary>
    public string[] Quirks { get; private init; } = [];

    /// <summary>Whether this persona carries a named signature quirk.</summary>
    public bool Has(string quirk) => Array.IndexOf(Quirks, quirk) >= 0;

    /// <summary>
    /// The six latent dimensions every visible trait derives from, in draw
    /// order. : the style layer shifts the centres here and nowhere
    /// else.
    /// </summary>
    private readonly record struct Temperament(
        float Skill, float Boldness, float Patience, float Discipline, float Curiosity, float Composure);

    /// <summary>
    /// the six play styles, drawn before the temperament. Share is
    /// the population share; the five latents are each dimension's centre for
    /// the style; RangeLo/Hi are the metres the style likes to fight at
    /// (PreferredRange draws uniformly between them). The centres are weighted
    /// so every latent's population mean stays near 0 (see the style test).
    /// </summary>
    private static readonly (string Name, float Share, float Boldness, float Patience, float Discipline,
        float Curiosity, float Composure, float Skill, float RangeLo, float RangeHi)[] Styles =
    [
        ("all-rounder", 0.35f, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f, 12f, 35f),
        // K1 (2026-11-26): the style's Skill centre is a small tilt only —
        // slayer +0.15, wanderer −0.30 [guess] — so skill is mostly its own
        // axis and every style has rookies and veterans. It was +0.3/−0.8.
        ("slayer", 0.15f, 1.1f, -0.8f, -0.3f, 0.5f, 0.2f, 0.15f, 8f, 18f),
        ("overwatch", 0.15f, -0.7f, 1.0f, 0.3f, -0.4f, 0.4f, 0.0f, 22f, 45f),
        ("anchor", 0.15f, 0.0f, 0.4f, 1.0f, -0.2f, 0.0f, 0.0f, 14f, 32f),
        ("objective", 0.10f, -0.2f, 0.1f, 0.8f, -0.3f, 0.0f, 0.0f, 12f, 30f),
        ("wanderer", 0.10f, -0.2f, -0.4f, -0.3f, 1.2f, 0.0f, -0.30f, 12f, 35f),
    ];

    /// <summary>
    /// How much of its own noise a style adds to each latent. The work
    /// order's ~0.85, raised to 0.95 (2026-11-18): with the styles' centres
    /// mixed in, 0.85 left Composure's population sd at 0.86 and this test's
    /// 400 seeds landed under the 0.85–1.15 band, while 0.95 puts every
    /// latent at a population sd of about 1 — which the 60/40 trait
    /// derivations and "population ~N(0,1)" assume.
    /// </summary>
    private const float StyleSpread = 0.95f;

    /// <summary>
    /// K1 (2026-11-26): Skill is N(0, 1) around its style tilt, clamped at
    /// ±2.6 (about 1% beyond ±2.33 at each end [guess]). The other latents
    /// keep <see cref="StyleSpread"/>; this is the one axis the order asked
    /// to widen.
    /// </summary>
    private const float SkillSpread = 1f, SkillClamp = 2.6f;

    /// <summary>
    /// K2 (2026-11-26): one hand or eye number through the three points the
    /// plan sets — its value at Skill −2.3, 0 and +2.3 — with the
    /// piecewise slope continuing a little beyond ±2.3 for the 1% tails.
    /// Every point is a [guess] until K5 calibrates them.
    /// </summary>
    private static float BySkill(float skill, float atMinus, float atZero, float atPlus)
    {
        const float at = 2.3f;
        return skill < 0
            ? atZero + (atMinus - atZero) * (-skill / at)
            : atZero + (atPlus - atZero) * (skill / at);
    }

    private static Temperament DrawTemperament(ref Rng rng, out int styleIndex)
    {
        // 2026-11-18: the style comes first — one draw against the
        // cumulative shares — then the six latents are drawn around that
        // style's centre, each with its own Gaussian noise. K1 (2026-11-26):
        // Skill is N(0, 1) and clamped at ±2.6; the rest keep StyleSpread 0.95
        // and the phase-1a ±2.5 clamp.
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
        skill = Math.Clamp(skill + SkillSpread * rng.Gaussian(), -SkillClamp, SkillClamp);
        boldness = Math.Clamp(boldness + StyleSpread * rng.Gaussian(), -2.5f, 2.5f);
        patience = Math.Clamp(patience + StyleSpread * rng.Gaussian(), -2.5f, 2.5f);
        discipline = Math.Clamp(discipline + StyleSpread * rng.Gaussian(), -2.5f, 2.5f);
        curiosity = Math.Clamp(curiosity + StyleSpread * rng.Gaussian(), -2.5f, 2.5f);
        composure = Math.Clamp(composure + StyleSpread * rng.Gaussian(), -2.5f, 2.5f);
        return new Temperament(skill, boldness, patience, discipline, curiosity, composure);
    }

    public static Persona Generate(ulong seed)
    {
        // Draw order (2026-11-18; styles added the same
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
        // K2 (2026-11-26): burst control follows Skill first (the order's
        // "worst sprays the whole magazine, middle bursts, best taps"), with
        // Discipline and its own noise keeping some identity [guess].
        float burstDiscipline = Math.Clamp(0.5f + 0.30f * t.Skill + 0.10f * t.Discipline + 0.08f * rng.Gaussian(), 0f, 1f);
        float scanHabit = Math.Clamp(0.65f + 0.157f * t.Curiosity + 0.128f * rng.Gaussian(), 0.3f, 1f);
        float memorySeconds = Math.Clamp(10f + 1.79f * t.Composure + 1.46f * rng.Gaussian(), 6f, 14f);
        float holdFireRange = Math.Clamp(82.5f + 12.3f * t.Patience + 10f * rng.Gaussian(), 55f, 110f);
        float rotate = Math.Clamp(0.5f + 0.089f * t.Discipline + 0.073f * rng.Gaussian(), 0.3f, 0.7f);
        float routeTilt = Math.Clamp(0.5f + 0.2f * t.Discipline + 0.165f * rng.Gaussian(), 0.05f, 0.95f);
        float laneSigma = Math.Clamp(0.85f + 0.112f * t.Curiosity + 0.091f * rng.Gaussian(), 0.6f, 1.1f);
        float huntScatter = Math.Clamp(6f + 1.79f * t.Curiosity + 1.46f * rng.Gaussian(), 2f, 10f);
        //  heavy tail, restored (2026-11-18): the
        // re-derivation had left Wander a symmetric Gaussian; it is lognormal
        // again around a Curiosity-scaled median (σ 0.7), so a few bots weave
        // hard and most barely drift. Draw order: it keeps its place in the
        // re-derived block, after huntScatter and before reloadHabit.
        float wander = Math.Clamp(rng.LogNormal(0.15f + 0.06f * t.Curiosity, 0.7f), 0.05f, 0.6f);
        float reloadHabit = Math.Clamp(0.5f + 0.224f * t.Patience + 0.183f * rng.Gaussian(), 0f, 1f);
        // Two latents meet here: bold bots rest too little, patient ones too long.
        float restLength = Math.Clamp(1.15f + 0.19f * t.Patience - 0.19f * t.Boldness + 0.22f * rng.Gaussian(), 0.5f, 2.5f);
        //  texture (2026-11-18): how much more or less often than the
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
        // the style's fighting distance, plus its own noise —
        // the overall range is now 8 to 45 m (CHANGING-BEHAVIOUR 2.1).
        float preferredRange = rng.Range(Styles[styleIndex].RangeLo, Styles[styleIndex].RangeHi);
        float frontLine = Math.Clamp(0.52f + 0.072f * t.Boldness + 0.059f * rng.Gaussian(), 0.2f, 0.8f);

        // 2026-11-18: signature quirks, drawn last on the primary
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

        // The cast is its own stream:
        // adding it must not re-roll a single older trait, and the six styles
        // stay exactly the six. Shares and the Follows axis are [guess] until
        // the population audit has real MAG data.
        //
        // 2026-11-27 (review of the first pass): the lean is no longer
        // an independent roll — a cautious anchor must not come out a Rusher,
        // and an objective player must not come out a Stat-padder. The same
        // one uniform draw is now read against trait-weighted pulls, so the
        // stream still advances exactly as before and Follows keeps its old
        // value. Holder is pulled by Patience and low Boldness, Rusher by
        // Boldness and Aggression, and the Stat-padder is banned outright for
        // the objective style (a hard design rule). The pull centres divide
        // out the population's average pull, so weighting the person does not
        // by itself inflate the cast; all coefficients and centres are [guess]
        // until the audit has several seeds. The Stat-padder's mild
        // low-Boldness lean is beyond the named design rules [guess].
        Rng castRng = new(seed ^ 0xCA57F0110A11BEEFUL);
        float castRoll = castRng.NextFloat();
        float holderPull = 0.19f * MathF.Exp(1.2f * t.Patience - 1.5f * t.Boldness - 1.836f);
        float rusherPull = 0.16f * MathF.Exp(1.0f * t.Boldness + 3.0f * (aggression - 0.55f) - 1.195f);
        float statPadderPull = styleName == "objective" ? 0f
            : 0.10f * MathF.Exp(-0.4f * t.Boldness - 0.067f);
        float castTotal = holderPull + rusherPull + statPadderPull + 0.68f;
        float castPick = castRoll * castTotal;
        CastKind castKind = castPick < holderPull ? CastKind.Holder
            : castPick < holderPull + rusherPull ? CastKind.Rusher
            : castPick < holderPull + rusherPull + statPadderPull ? CastKind.StatPadder
            : CastKind.Regular;
        float follows = castRng.NextFloat();

        // K3 (2026-11-29): the decision-side skill. Its own stream, as the
        // cast's: nothing older is re-rolled.
        Rng savvyRng = new(seed ^ 0x5A77C0DE4B1D0001UL);
        float savvy = 1f / (1f + MathF.Exp(-1.7f * (t.Skill + 0.45f * savvyRng.Gaussian() - 0.9f)));
        float mistakeMult = MathF.Exp(0.45f * savvyRng.Gaussian());

        // Guns (2026-11-29): its own stream, as the cast's and K3's.
        Rng gunRng = new(seed ^ 0x6A7E70FF1CE0D00DUL);
        float styleLean = styleName is "overwatch" or "anchor" ? 0.15f : styleName is "slayer" ? -0.05f : 0f;
        float castLean = castKind == CastKind.Holder ? 0.1f : castKind == CastKind.Rusher ? -0.2f : 0f;
        float gunLove = Math.Clamp(0.4f + styleLean + castLean + 0.08f * t.Patience - 0.08f * t.Boldness + 0.2f * gunRng.Gaussian(), 0f, 1f);

        // Driving (2026-11-30): its own stream, as the guns' and the leaders'.
        Rng driveRng = new(seed ^ 0xD21FE5C0A7B0A7EDUL);
        float driveLove = Math.Clamp(0.4f + 0.1f * t.Boldness + (styleName == "objective" ? 0.1f : 0f) - 0.25f * (gunLove - 0.4f)
            - (castKind == CastKind.Holder ? 0.1f : 0f) + 0.2f * driveRng.Gaussian(), 0f, 1f);
        float driveCare = Math.Clamp(0.5f + 0.1f * t.Patience + 0.08f * t.Discipline - 0.12f * t.Boldness + 0.18f * driveRng.Gaussian(), 0f, 1f);

        // Leadership (2026-11-29): its own stream, as the cast's, K3's and the
        // guns'. Savvy carries a little of it, Discipline and Composure a
        // little; most of it is the player's own [guess throughout].
        Rng leadRng = new(seed ^ 0x1EAD5C0FFEE0B055UL);
        float leadership = Math.Clamp(0.4f + 0.3f * (savvy - 0.3f) + 0.05f * t.Discipline + 0.04f * t.Composure
            + 0.2f * leadRng.Gaussian(), 0f, 1f);
        float readsFight = Math.Clamp(0.55f * savvy + 0.4f * leadership + 0.1f * leadRng.Gaussian(), 0f, 1f);
        // Many real leaders never set an order: a third or so sit near zero.
        float initiativeRoll = leadRng.NextFloat();
        float initiative = initiativeRoll < 0.2f + 0.25f * (1f - leadership)
            ? 0.05f * leadRng.NextFloat()
            : Math.Clamp(0.25f + 0.6f * leadership + 0.1f * t.Boldness + 0.15f * leadRng.Gaussian(), 0.1f, 1f);
        float strikeSense = Math.Clamp(0.45f * savvy + 0.45f * leadership + 0.15f * leadRng.Gaussian(), 0f, 1f);

        return new Persona
        {
            Seed = seed,
            Name = name,
            Style = styleName,
            Quirks = quirks,
            Cast = castKind,
            Follows = follows,
            Skill = t.Skill,
            Boldness = t.Boldness,
            Patience = t.Patience,
            Discipline = t.Discipline,
            Curiosity = t.Curiosity,
            Composure = t.Composure,
            // K2 (2026-11-26): the order's hands table. At Skill −2.3 / 0 /
            // +2.3: reaction 0.55 / 0.30 / 0.18 s, aim noise 3× / 1× / ⅓,
            // settle time 2× / 1× / 0.5×. The other motor knobs widen in the
            // same direction; their end points are [guess] until K5. The
            // clamps only catch the 1% tails beyond ±2.3.
            Reaction = BySkill(t.Skill, 0.55f, 0.30f, 0.18f),
            PlanInterval = Math.Clamp(BySkill(t.Skill, 0.22f, 0.12f, 0.07f), 0.04f, 0.30f),
            AimTimeConstant = Math.Clamp(BySkill(t.Skill, 0.40f, 0.20f, 0.10f), 0.05f, 0.60f),
            AimNoise = Math.Clamp(BySkill(t.Skill, 0.54f, 0.18f, 0.06f), 0.02f, 0.70f),
            AimJitter = Math.Clamp(BySkill(t.Skill, 0.007f, 0.004f, 0.0015f), 0.0008f, 0.009f),
            Tremor = Math.Clamp(BySkill(t.Skill, 0.045f, 0.015f, 0.005f), 0.001f, 0.06f),
            ThumbSpeed = Math.Clamp(BySkill(t.Skill, 15f, 26f, 38f), 10f, 44f),
            Pursuit = Math.Clamp(BySkill(t.Skill, 0.35f, 0.60f, 0.85f), 0.15f, 0.95f),
            TriggerSlop = Math.Clamp(BySkill(t.Skill, 2.6f, 1.6f, 0.6f), 0.35f, 2.8f),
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
            SpotDistance = Math.Clamp(BySkill(t.Skill, 28f, 45f, 62f) + style.Range(-7f, 7f), 20f, 70f),
            Camper = camper,
            AimBias = Math.Clamp(BySkill(t.Skill, 0.012f, 0.007f, 0.003f) + style.Range(-0.0012f, 0.0012f), 0.0015f, 0.014f),
            TriggerFloor = Math.Clamp(BySkill(t.Skill, 0.018f, 0.012f, 0.006f) + style.Range(-0.002f, 0.002f), 0.004f, 0.020f),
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
            Sensitivity = style.Range(0.6f, 1f),
            Savvy = savvy,
            GunLove = gunLove,
            DriveLove = driveLove,
            DriveCare = driveCare,
            Leadership = leadership,
            ReadsFight = readsFight,
            Initiative = initiative,
            StrikeSense = strikeSense,
            TrackSlots = savvy < 0.12f ? 2 : savvy < 0.5f ? 3 : 4,
            NoticeScale = 1.35f - 0.6f * savvy,
            MistakeRate = (1.5f * MathF.Pow(1f - savvy, 2f) + 0.1f) * mistakeMult,
            ReloadHabit = reloadHabit,
            RestLength = restLength,
            RestRate = restRate,
            SpaceKeep = spaceKeep,
        };
    }
}
