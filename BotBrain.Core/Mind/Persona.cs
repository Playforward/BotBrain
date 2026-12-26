namespace BotBrain.Core;

/// <summary>
/// How a player likes to look (custom loadouts, 2026-12-11): what
/// they wear, which emblem and calling card they show, whether they flaunt a
/// fresh award. Drawn from the persona's own keyed hash (<see cref="Persona.Aesthetic"/>),
/// so no older trait moves. Shares are a [guess].
/// </summary>
public enum AestheticStyle : byte
{
    /// <summary>Grounded, soldierly gear, dark camouflage, nothing loud.</summary>
    Tactical,
    /// <summary>Wears the rarest, highest-tier things they have and shows every new medal.</summary>
    ShowOff,
    /// <summary>Skulls, masks, dark themes: the 2010 lobby's edgelord.</summary>
    Edgy2010,
    /// <summary>Odd hats, loud colours, a joke callsign.</summary>
    Goofy,
    /// <summary>Keeps the starter face, icon and calling card on purpose.</summary>
    DefaultPurist,
}

/// <summary>
/// A persistent bot identity: who it is and how it plays. Everything here is
/// game-independent; the same persona can be seated in any title.
/// </summary>
public sealed class Persona
{
    internal Persona WithName(string name)
    {
        Persona copy = (Persona)MemberwiseClone();
        copy.Name = name;
        return copy;
    }

    internal Persona WithSkillOffset(float delta)
    {
        if (MathF.Abs(delta) < 1e-6f)
            return this;
        Persona copy = (Persona)MemberwiseClone();
        copy.Skill = Math.Clamp(Skill + delta, -SkillClamp, SkillClamp);
        copy.Profile = Profile?.AtSkill(Seed, copy.Skill);
        return copy;
    }

    private static readonly string[] ClassicAdjectives =
    [
        "Shadow", "Toxic", "Silent", "Dark", "Mad", "Lucky", "Cyber", "Rogue", "Iron", "Ghost", "Frost", "Crazy",
        "Sneaky", "Lazy", "Angry", "Salty", "Epic", "Rusty", "Turbo", "Grim", "Neon", "Hyper", "Dusty", "Lone",
        "Apex", "Cold", "Swift", "Steel", "Crimson", "Cobalt", "Wild", "Slick", "Sharp", "Hollow", "Fierce", "Rapid",
        "Delta", "Static", "Zero", "Red", "Blue", "Black", "Silver", "Golden", "Prime", "Phantom", "Storm", "Night",
    ];

    private static readonly string[] ClassicNouns =
    [
        "Sniper", "Wolf", "Reaper", "Ninja", "Panda", "Killer", "Hawk", "Viper", "Pirate", "Wizard", "Tiger",
        "Bandit", "Scout", "Legend", "Hunter", "Raptor", "Soldier", "Dragon", "Falcon", "Ranger", "Fox", "Raven",
        "Cobra", "Spartan", "Knight", "Valkyrie", "Spectre", "Jackal", "Outlaw", "Raider", "Merc", "Warden",
        "Trooper", "Striker", "Gunner", "Drifter", "Pilot", "Viking", "Ghost", "Blade", "Trigger", "Bullet",
        "Comet", "Titan", "Lynx", "Jaguar", "Panther", "Bear",
    ];

    private static readonly string[] EverydayNames =
    [
        "mike", "danny", "chris", "alex", "tyler", "kevin", "josh", "brandon", "ryan", "matt", "sarah", "lauren",
        "emily", "jason", "eric", "nick", "david", "sam", "nate", "sean", "cody", "derek", "travis", "jordan",
        "kyle", "adam", "zach", "ben", "luke", "jake", "ashley", "megan", "jess", "hannah", "chloe", "rachel",
        "bryan", "shane", "brett", "cole", "evan", "owen", "ian", "liam", "noah", "troy", "grant", "wade",
        "craig", "scott", "greg", "paul", "mark", "carl", "tony", "vince", "omar", "tariq", "devon", "marcus",
        "connor", "austin", "dylan", "ethan", "justin", "trevor", "logan", "blake", "chase", "gavin", "mason", "nolan",
        "katie", "kelly", "nicole", "amanda", "natalie", "brooke", "taylor", "paige", "jenna", "amber", "claire", "grace",
        "carlos", "luis", "diego", "mateo", "andres", "gabriel", "rafael", "hector", "ivan", "victor", "stuart", "keith",
    ];

    private static readonly string[] EverydaySuffixes =
    [
        "tx", "ny", "ca", "fl", "oh", "az", "pa", "wa", "il", "ga", "nc", "va",
        "uk", "j", "k", "m", "b", "d", "dog", "man", "fox", "guy", "boy", "kid", "pro", "2k", "hd", "ops",
    ];

    private static readonly string[] IntlRoots =
    [
        "kazu", "ryu", "takumi", "kenji", "haruto", "ren", "sora", "yuto", "daiki", "kenta", "sho", "hiro",
        "yuki", "akira", "tatsuya", "masato", "naoki", "shin", "kota", "ryota", "mika", "yui", "hana", "rei",
        "haru", "jun", "taro", "sota", "kai", "jin", "kou", "ritsu",
        "lukas", "felix", "max", "tobi", "jan", "timo", "hugo", "theo", "enzo", "leo", "pierre", "lucas",
        "mateo", "diego", "carlos", "javi", "pablo", "miguel", "marco", "luca", "matteo", "piotr", "kuba", "marek",
        "sven", "erik", "lars", "anders", "thiago", "rafa", "bruno", "joao", "seb", "callum", "fin", "declan",
        "lachlan", "hamish", "niklas", "henrik", "mikkel", "patrik", "andre", "tomas", "antoine", "bastien", "niko", "emil",
        "alvaro", "sergio", "ruben", "oscar", "davide", "simone", "kieran", "ciaran", "milo", "jules", "soren", "filip",
    ];

    private static readonly string[] IntlTags =
    [
        "_jp", "_de", "_fr", "_es", "_mx", "_it", "_pl", "_se", "_no", "_nl", "_br", "_au", "_nz", "_uk", "_be", "_ch",
        "_eu", "_ca", "_kr", "_tw", "_fi", "_dk", "_at", "_pt", "_ar", "_cl", "_ie", "_sg",
    ];

    private static readonly string[] CasualPrefixes =
    [
        "Taco", "Toast", "Waffle", "Biscuit", "Noodle", "Pickle", "Muffin", "Nacho", "Potato", "Bacon",
        "Coffee", "Pizza", "Donut", "Pretzel", "Cheese", "Couch", "Lag", "Ping", "Respawn", "Camping",
        "NoScope", "Bunker", "Frag", "Flank", "Pixel", "Glitch", "Soggy", "Grumpy", "Sleepy", "Clumsy",
        "Dizzy", "Spicy", "Crispy", "Funky", "Chunky", "Wobbly", "Sneaky", "Pebble", "Mango", "Burrito",
    ];

    private static readonly string[] CasualNouns =
    [
        "Bandit", "King", "Boi", "Guy", "Dude", "Chief", "Boss", "Rat", "Goat", "Duck",
        "Cat", "Dog", "Bear", "Moose", "Fox", "Crab", "Medic", "Pilot", "Scout", "Ops",
        "Goblin", "Gremlin", "Machine", "Master", "Lord", "Jr", "Kid", "Pro", "Dad", "Squad",
        "Crew", "Cart", "Soup", "Sauce", "Box", "Duckling", "Sloth", "Otter", "Badger", "Llama",
    ];

    private static readonly string[] Callsigns =
    [
        "Kestrel", "Vexil", "Riptide", "Kodiak", "Stryker", "Cinder", "Maverick", "Drifter", "Skylark", "Zephyr",
        "Banshee", "Cobalt", "Onyx", "Halcyon", "Valkyrie", "Nomad", "Spectre", "Corsair", "Warden", "Vanguard",
        "Bulwark", "Tempest", "Aegis", "Talon", "Mirage", "Apex", "Vertex", "Vector", "Pulse", "Nova",
        "Quasar", "Orion", "Helios", "Atlas", "Titan", "Prowler", "Jackal", "Lynx", "Falcon", "Osprey",
        "Condor", "Harrier", "Sabre", "Lancer", "Paladin", "Sentinel", "Ranger", "Stalker", "Wraith", "Revenant",
        "Cipher", "Echo", "Delta", "Sigma", "Omega", "Kilo", "Bravo", "Tango", "Sierra", "Zulu",
    ];

    private static readonly string[] ClassicNumbers =
    [
        "01", "07", "08", "09", "10", "13", "21", "24", "42", "64", "77", "86", "88", "89", "91", "93", "94", "95", "99", "101", "210", "360", "404", "777",
    ];

    /// <summary>Generates a realistic global 2010 PSN/XBL style handle without touching temperament RNG.</summary>
    public static string GenerateName(ulong seed, int attempt = 0)
    {
        Rng r = new(seed ^ 0x4E414D452010UL ^ ((ulong)attempt * 0x9E3779B97F4A7C15UL));
        float roll = r.NextFloat();
        string raw;
        if (roll < 0.05f)
        {
            // ~5% classic 2010 clan-kid xX...Xx / oO...Oo / iTz_... handle
            string root = r.NextFloat() < 0.5f
                ? ClassicAdjectives[r.NextInt(ClassicAdjectives.Length)] + ClassicNouns[r.NextInt(ClassicNouns.Length)]
                : Callsigns[r.NextInt(Callsigns.Length)] + ClassicNumbers[r.NextInt(ClassicNumbers.Length)];
            if (root.Length > 12)
                root = root[..12];
            raw = r.NextInt(3) switch
            {
                0 => $"xX{root}Xx",
                1 => $"oO{root}Oo",
                _ => $"iTz_{root}",
            };
        }
        else if (roll < 0.33f)
        {
            // Classic two-word / compound handle (~28%)
            string a = ClassicAdjectives[r.NextInt(ClassicAdjectives.Length)];
            string b = ClassicNouns[r.NextInt(ClassicNouns.Length)];
            string sep = r.NextInt(4) switch { 0 => "_", 1 => "-", _ => "" };
            string num = r.NextFloat() < 0.45f ? ClassicNumbers[r.NextInt(ClassicNumbers.Length)] : "";
            raw = a + sep + b + num;
        }
        else if (roll < 0.57f)
        {
            // Everyday first-name / nickname + suffix (~24%)
            string baseName = EverydayNames[r.NextInt(EverydayNames.Length)];
            if (r.NextFloat() < 0.35f)
                baseName = char.ToUpperInvariant(baseName[0]) + baseName[1..];
            string suffix = EverydaySuffixes[r.NextInt(EverydaySuffixes.Length)];
            string sep = r.NextFloat() < 0.35f ? "_" : "";
            string num = r.NextFloat() < 0.78f ? r.NextInt(1000).ToString() : "";
            raw = r.NextFloat() < 0.55f ? $"{baseName}{sep}{suffix}{num}" : $"{baseName}{sep}{r.NextInt(10000)}";
        }
        else if (roll < 0.77f)
        {
            // International 2010 lobby handles (~20%)
            string root = IntlRoots[r.NextInt(IntlRoots.Length)];
            if (r.NextFloat() < 0.40f)
                root = char.ToUpperInvariant(root[0]) + root[1..];
            string tag = IntlTags[r.NextInt(IntlTags.Length)];
            string num = r.NextFloat() < 0.70f ? r.NextInt(1000).ToString() : "";
            raw = r.NextFloat() < 0.45f ? $"{root}{num}{tag}" : $"{root}{tag}{num}";
        }
        else if (roll < 0.92f)
        {
            // Casual / playful everyday noun handles (~15%)
            string a = CasualPrefixes[r.NextInt(CasualPrefixes.Length)];
            string b = CasualNouns[r.NextInt(CasualNouns.Length)];
            string sep = r.NextInt(3) switch { 0 => "_", 1 => "", _ => "" };
            string num = r.NextFloat() < 0.55f ? r.NextInt(1000).ToString() : "";
            raw = a + sep + b + num;
        }
        else
        {
            // Crisp callsign / single-word handles (~8%)
            string call = Callsigns[r.NextInt(Callsigns.Length)];
            raw = r.NextInt(5) switch
            {
                0 => call + r.NextInt(10000),
                1 => call + "_" + r.NextInt(1000),
                2 => call + "-" + r.NextInt(100),
                3 => call + "V" + (1 + r.NextInt(9)),
                _ => call + (r.NextFloat() < 0.5f ? "" : ClassicNumbers[r.NextInt(ClassicNumbers.Length)]),
            };
        }
        if (raw.Length > 16)
            raw = raw[..16].TrimEnd('_', '-');
        return raw.Length >= 3 ? raw : $"Player{r.NextInt(900) + 100}";
    }

    internal static string GenerateUniqueName(ulong seed, ISet<string> used)
    {
        for (int attempt = 0; attempt < 128; attempt++)
        {
            string candidate = GenerateName(seed, attempt);
            if (!used.Contains(candidate))
                return candidate;
        }
        return $"P{(seed % 90000) + 10000}";
    }

    public ulong Seed { get; private init; }

    /// <summary>
    /// The twelve traits that all that is a matter of character here follows from (V2-C). Null for a persona drawn the older way
    /// (<see cref="IndividualityTuning.UnifiedProfile"/> off).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PlayerProfile? Profile { get; private set; }

    public string Name { get; private set; } = "";

    /// <summary>
    /// the play style the bot drew before its temperament —
    /// "all-rounder", "slayer", "overwatch", "anchor", "objective" or
    /// "wanderer". Serializes with the persona JSON (the viewer and the
    /// fingerprint tool read it).
    /// </summary>
    public string Style { get; private init; } = "";

    /// <summary>The sharp archetype corner corresponding to <see cref="Style"/>.</summary>
    public PlayArchetype Archetype { get; private init; }

    /// <summary>
    /// How the player likes to look (<see cref="AestheticStyle"/>), from a keyed
    /// hash of the seed leaning on the archetype [guess at every share]:
    /// campers lean edgy, casuals and wildcards goofy or purist. Not part of
    /// the persona's JSON, so recordings are unchanged.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public AestheticStyle Aesthetic => AestheticOf(Seed, Archetype);

    internal static AestheticStyle AestheticOf(ulong seed, PlayArchetype archetype)
    {
        // Tactical, ShowOff, Edgy2010, Goofy, DefaultPurist [guess: about 35/20/15/12/18 overall].
        Span<float> w = [0.35f, 0.20f, 0.15f, 0.12f, 0.18f];
        switch (archetype)
        {
            case PlayArchetype.Camper: w[2] += 0.15f; w[0] += 0.05f; break;
            case PlayArchetype.Casual: w[4] += 0.15f; w[3] += 0.08f; break;
            case PlayArchetype.Wildcard: w[3] += 0.20f; break;
            case PlayArchetype.Duelist: w[1] += 0.12f; break;
            case PlayArchetype.Menace: w[2] += 0.08f; w[1] += 0.06f; break;
            case PlayArchetype.Medic or PlayArchetype.Gearhead: w[0] += 0.12f; break;
        }
        float total = 0;
        foreach (float x in w)
            total += x;
        float roll = PersonaHash.Unit(seed, "aesthetic_style") * total;
        for (int i = 0; i < w.Length; i++)
        {
            if (roll < w[i])
                return (AestheticStyle)i;
            roll -= w[i];
        }
        return AestheticStyle.Tactical;
    }

    /// <summary>
    /// How its thumbs work the pad (<see cref="AimHandStyle"/>), at the default
    /// shares. The world draws it with the tuning's shares
    /// (<see cref="AimHandOf"/>). Not part of the persona's JSON.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public AimHandStyle AimHand => AimHandOf(Seed, null);

    internal static AimHandStyle AimHandOf(ulong seed, float[]? shares)
    {
        ReadOnlySpan<float> w = shares is { Length: >= 4 } ? shares : [0.55f, 0.15f, 0.18f, 0.12f];
        float total = 0;
        for (int i = 0; i < 4; i++)
            total += MathF.Max(0f, w[i]);
        if (total <= 0)
            return AimHandStyle.MeasuredTracker;
        float roll = PersonaHash.Unit(seed, "aim_hand_style") * total;
        for (int i = 0; i < 4; i++)
        {
            float x = MathF.Max(0f, w[i]);
            if (roll < x)
                return (AimHandStyle)i;
            roll -= x;
        }
        return AimHandStyle.MeasuredTracker;
    }

    /// <summary>1–2 unmistakable combat/movement signatures drawn from archetype-weighted habits.</summary>
    public string[] Signatures { get; private init; } = [];

    /// <summary>Whether this persona carries a named combat/movement signature.</summary>
    public bool HasSignature(string signature) => Array.IndexOf(Signatures, signature) >= 0;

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
    /// the team's freshest contact and the objective being taken (the crowd that
    /// goes where it is ordered) rather than the lane it was given (the lane loyalist).
    /// </summary>
    public float Follows { get; private init; }

    /// <summary>
    /// Overall ability, roughly -2.6 (poor) to +2.6 (very good). Widened
    /// 2026-11-26: N(0, 1) clamped at ±2.6,
    /// so about 1% sit beyond ±2.33 at each end [guess].
    /// </summary>
    public float Skill { get; private set; }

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
    /// nearest objective there is to play (ShooterModule.Objectives.cs).
    /// </summary>
    public float Rotate { get; private init; }

    /// <summary>
    /// How well it keeps its head under fire, 0 to 1: near misses rattle a
    /// low-nerve player up to about twice as much as a high-nerve one
    /// (ShooterModule.Suppression.cs). Bolder players tend to have more [guess].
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
    /// of 0.6–1.0: turn95 is the strongest identity axis and a real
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
    /// tenth or so passes 0.8: the median player of a large team game was tactically poor and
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
    /// older trait re-rolls. Read in VehicleRacingModule.Guns.cs.
    /// </summary>
    public float GunLove { get; private set; }

    /// <summary>
    /// How much this player wants the wheel of a vehicle, 0 to 1 [guess
    /// throughout]: the bold and the objective-minded lean high, campers and
    /// gun-lovers lower. Its own stream, so no older trait re-rolls. Read in
    /// VehicleRacingModule.Driving.cs.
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
    /// well. Its own stream, so no older trait re-rolls. Read in ShooterModule.Leaders.cs.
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
    /// around per life in ShooterModule.Skills.cs. Bold bots rest too little,
    /// patient ones too long.
    /// </summary>
    public float RestLength { get; private init; }

    /// <summary>
    /// 2026-11-18: how much more or less often
    /// than the average player it stops at a roam arrival at all — a
    /// multiplier on the roam-pause chance (ShooterModule.Skills.cs), not on the
    /// pauses' length (that is <see cref="RestLength"/>). Drawn at seating in
    /// the <see cref="Constant"/> pattern (World.cs), Patience raising it and
    /// Boldness lowering it, about 0.6 to 1.6 around a mean of 1 so the
    /// population's stops/min keeps its median while the spread across bots
    /// widens.
    /// </summary>
    public float RestRate { get; private init; }

    /// <summary>
    /// how much room it keeps from a co-traveler, a multiplier on
    /// the soft spacing band in ShooterModule.Decision.cs. Disciplined bots keep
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
    [Obsolete("Use PersonaHash.Float with a descriptive name instead.")]
    public static float Constant(ulong seed, int index, float lo, float hi)
    {
        Rng r = new(seed ^ ((ulong)index + 1) * 0x9E3779B97F4A7C15UL ^ 0x5157A1E5UL);
        return lo + (hi - lo) * (r.NextU64() >> 40) * (1f / (1 << 24));
    }

    /// <summary>The nine signature quirks, drawn from uniformly, never twice on one bot:</summary>
    private static readonly string[] QuirkNames =
    [
        "reload_after_kill", // tops the magazine up after every kill, whatever was left (the post-kill beat, ShooterModule.Skills.cs).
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
    /// 10 sharp archetype-corner Play-Personas with tight intra-archetype
    /// spread (~0.40) so individuals occupy clear extremes instead of a gray Gaussian cloud.
    /// </summary>
    private static readonly (string Name, PlayArchetype Archetype, float Share, float Boldness, float Patience, float Discipline,
        float Curiosity, float Composure, float Skill, float RangeLo, float RangeHi)[] Archetypes =
    [
        ("rusher",   PlayArchetype.Rusher,   0.12f, +1.55f, -1.35f, -0.65f, +0.45f, -0.65f, +0.05f,  5f, 14f),
        ("duelist",  PlayArchetype.Duelist,  0.08f, +0.85f, -0.25f, +0.65f, +0.25f, +0.85f, +1.15f, 10f, 26f),
        ("camper",   PlayArchetype.Camper,   0.12f, -1.20f, +1.60f, +0.35f, -1.10f, +0.80f, +0.15f, 26f, 52f),
        ("flanker",  PlayArchetype.Flanker,  0.10f, +0.35f, +0.15f, -0.45f, +1.70f, +0.20f, +0.25f, 10f, 22f),
        ("medic",    PlayArchetype.Medic,    0.10f, -0.35f, +0.55f, +1.05f, -0.25f, +0.70f, -0.05f, 12f, 28f),
        ("breacher", PlayArchetype.Breacher, 0.14f, +0.55f, -0.30f, +1.35f, -0.30f, +0.10f, +0.05f,  8f, 20f),
        ("gearhead", PlayArchetype.Gearhead, 0.08f, -0.15f, +0.65f, +0.80f, +0.15f, +0.35f,  0.00f, 16f, 36f),
        ("menace",   PlayArchetype.Menace,   0.06f, +0.80f, -0.45f, -0.50f, +0.10f, -0.95f, -0.10f, 14f, 32f),
        ("casual",   PlayArchetype.Casual,   0.12f, -0.65f, -0.35f, -0.95f, +0.55f, -0.85f, -1.05f, 12f, 34f),
        ("wildcard", PlayArchetype.Wildcard, 0.08f,  0.00f,  0.00f,  0.00f, +0.25f,  0.00f, +0.05f, 12f, 32f),
    ];

    /// <summary>[guess] Tight intra-archetype spread so behavioral corners stay sharp.</summary>
    private const float StyleSpread = 0.40f;

    /// <summary>Skill spread inside each archetype (~0.85 around the archetype's Skill center, clamped ±2.6).</summary>
    private const float SkillSpread = 0.85f, SkillClamp = 2.6f;

    private static readonly string[] SignatureNames =
    [
        "spawn_hopper",
        "drop_shotter",
        "jump_peeker",
        "corner_suppressor",
        "nade_opener",
        "pistol_swapper",
        "wingman_waiter",
    ];

    private static string[] DrawSignatures(ulong seed, PlayArchetype archetype)
    {
        Rng r = new(seed ^ 0x5167A702E001UL);
        // [guess] Signature weights per archetype in SignatureNames order:
        // spawn_hopper, drop_shotter, jump_peeker, corner_suppressor, nade_opener, pistol_swapper, wingman_waiter
        ReadOnlySpan<float> w = archetype switch
        {
            PlayArchetype.Rusher   => [3.5f, 2.5f, 3.2f, 0.4f, 1.0f, 1.2f, 0.2f],
            PlayArchetype.Duelist  => [1.2f, 3.4f, 2.6f, 1.0f, 0.4f, 3.2f, 0.4f],
            PlayArchetype.Camper   => [0.2f, 1.2f, 0.2f, 3.2f, 0.4f, 2.2f, 0.5f],
            PlayArchetype.Flanker  => [1.5f, 2.2f, 1.5f, 0.6f, 2.2f, 2.8f, 0.3f],
            PlayArchetype.Medic    => [0.8f, 0.5f, 0.4f, 0.6f, 0.8f, 1.8f, 3.8f],
            PlayArchetype.Breacher => [1.0f, 0.8f, 2.4f, 1.2f, 4.0f, 1.4f, 2.2f],
            PlayArchetype.Gearhead => [0.5f, 0.4f, 0.4f, 2.4f, 1.2f, 1.4f, 2.8f],
            PlayArchetype.Menace   => [0.6f, 0.4f, 0.6f, 5.0f, 4.2f, 0.6f, 0.4f],
            PlayArchetype.Casual   => [2.2f, 0.3f, 0.4f, 0.8f, 0.5f, 0.3f, 2.6f],
            _                      => [1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f],
        };
        int count = archetype == PlayArchetype.Casual ? 1 : r.NextFloat() < 0.45f ? 2 : 1;
        string[] picked = new string[count];
        int have = 0;
        if (archetype == PlayArchetype.Menace)
            picked[have++] = "corner_suppressor";
        else if (archetype == PlayArchetype.Breacher && r.NextFloat() < 0.65f)
            picked[have++] = "nade_opener";

        while (have < count)
        {
            float total = 0f;
            for (int i = 0; i < SignatureNames.Length; i++)
            {
                if (Array.IndexOf(picked, SignatureNames[i], 0, have) < 0)
                    total += w[i];
            }
            float pick = r.NextFloat() * total;
            string chosen = SignatureNames[^1];
            for (int i = 0; i < SignatureNames.Length; i++)
            {
                if (Array.IndexOf(picked, SignatureNames[i], 0, have) >= 0)
                    continue;
                pick -= w[i];
                if (pick <= 0f)
                {
                    chosen = SignatureNames[i];
                    break;
                }
            }
            picked[have++] = chosen;
        }
        return picked;
    }

    private static float CampChance(Temperament t) => Math.Clamp(0.25f + 0.12f * t.Patience - 0.05f * t.Boldness, 0.03f, 0.6f);

    private static float Grudging(float drawn, PlayerProfile? profile) => profile is null ? drawn : 0.05f + 0.65f * profile.Spite;

    private static float BySkill(float skill, float atMinus, float atZero, float atPlus)
    {
        const float at = 2.3f;
        return skill < 0
            ? atZero + (atMinus - atZero) * (-skill / at)
            : atZero + (atPlus - atZero) * (skill / at);
    }

    private static Temperament DrawTemperament(ref Rng rng, ArchetypeTuning? tuning, out int styleIndex)
    {
        Span<float> weights = stackalloc float[Archetypes.Length];
        float total = 0f;
        Dictionary<string, float>? custom = tuning?.Shares;
        bool hasPositiveCustom = custom is { Count: > 0 } && custom.Values.Any(v => v > 0f);
        for (int i = 0; i < Archetypes.Length; i++)
        {
            float w = hasPositiveCustom
                ? (custom!.TryGetValue(Archetypes[i].Name, out float v) && v > 0f ? v : 0f)
                : Archetypes[i].Share;
            weights[i] = w;
            total += w;
        }
        if (total <= 0f)
        {
            for (int i = 0; i < Archetypes.Length; i++)
            {
                weights[i] = Archetypes[i].Share;
                total += weights[i];
            }
        }
        float roll = rng.NextFloat() * total;
        styleIndex = Archetypes.Length - 1;
        for (int i = 0; i < Archetypes.Length; i++)
        {
            roll -= weights[i];
            if (roll <= 0f && weights[i] > 0f)
            {
                styleIndex = i;
                break;
            }
        }
        float spread = tuning is { StyleSpread: > 0.05f } ? tuning.StyleSpread : StyleSpread;
        if (Archetypes[styleIndex].Archetype == PlayArchetype.Wildcard)
            spread = MathF.Max(spread, 0.70f);
        (float skill, float boldness, float patience, float discipline, float curiosity, float composure) =
            (Archetypes[styleIndex].Skill, Archetypes[styleIndex].Boldness, Archetypes[styleIndex].Patience,
                Archetypes[styleIndex].Discipline, Archetypes[styleIndex].Curiosity, Archetypes[styleIndex].Composure);
        skill = Math.Clamp(skill + SkillSpread * rng.Gaussian(), -SkillClamp, SkillClamp);
        boldness = Math.Clamp(boldness + spread * rng.Gaussian(), -2.5f, 2.5f);
        patience = Math.Clamp(patience + spread * rng.Gaussian(), -2.5f, 2.5f);
        discipline = Math.Clamp(discipline + spread * rng.Gaussian(), -2.5f, 2.5f);
        curiosity = Math.Clamp(curiosity + spread * rng.Gaussian(), -2.5f, 2.5f);
        composure = Math.Clamp(composure + spread * rng.Gaussian(), -2.5f, 2.5f);
        return new Temperament(skill, boldness, patience, discipline, curiosity, composure);
    }

    /// <param name="unified">
    /// The character from a <see cref="PlayerProfile"/>. Off, every trait is drawn by itself, as before V2-C. Either way each stream
    /// is drawn from the same number of times, so a seed keeps its archetype, skill, name, quirks and hands.
    /// </param>
    public static Persona Generate(ulong seed, ArchetypeTuning? tuning = null, bool unified = true)
    {
        Rng rng = new(seed);
        Temperament t = DrawTemperament(ref rng, tuning, out int styleIndex);
        Temperament drawn = t;
        PlayerProfile? profile = unified ? PlayerProfile.Draw(seed, Archetypes[styleIndex].Archetype, t.Skill) : null;
        if (profile is not null)
            t = new Temperament(t.Skill, PlayerProfile.Bell(profile.Boldness, seed, "own_boldness"), PlayerProfile.Bell(profile.Patience, seed, "own_patience"),
                PlayerProfile.Bell(profile.Discipline, seed, "own_discipline"), PlayerProfile.Bell(profile.Curiosity, seed, "own_curiosity"),
                PlayerProfile.Bell(profile.Composure, seed, "own_composure"));
        string styleName = Archetypes[styleIndex].Name;
        PlayArchetype archetype = Archetypes[styleIndex].Archetype;
        string name = GenerateName(seed);
        Rng style = new(seed ^ 0x5157A1E5UL);

        float aggression = Math.Clamp(0.55f + 0.157f * t.Boldness + 0.128f * rng.Gaussian(), 0.2f, 0.9f);
        float obedience = Math.Clamp(0.65f + 0.157f * t.Discipline + 0.128f * rng.Gaussian(), 0.3f, 1f);
        float burstDiscipline = Math.Clamp(0.5f + 0.30f * t.Skill + 0.10f * t.Discipline + 0.08f * rng.Gaussian(), 0f, 1f);
        float scanHabit = Math.Clamp(0.65f + 0.157f * t.Curiosity + 0.128f * rng.Gaussian(), 0.3f, 1f);
        float memorySeconds = Math.Clamp(10f + 1.79f * t.Composure + 1.46f * rng.Gaussian(), 6f, 14f);
        float holdFireRange = Math.Clamp(82.5f + 12.3f * t.Patience + 10f * rng.Gaussian(), 55f, 110f);
        float rotate = Math.Clamp(0.5f + 0.089f * t.Discipline + 0.073f * rng.Gaussian(), 0.3f, 0.7f);
        float routeTilt = Math.Clamp(0.5f + 0.2f * t.Discipline + 0.165f * rng.Gaussian(), 0.05f, 0.95f);
        float laneSigma = Math.Clamp(0.85f + 0.112f * t.Curiosity + 0.091f * rng.Gaussian(), 0.6f, 1.1f);
        float huntScatter = Math.Clamp(6f + 1.79f * t.Curiosity + 1.46f * rng.Gaussian(), 2f, 10f);
        float wander = Math.Clamp(rng.LogNormal(0.15f + 0.06f * t.Curiosity, 0.7f), 0.05f, 0.6f);
        float reloadHabit = Math.Clamp(0.5f + 0.224f * t.Patience + 0.183f * rng.Gaussian(), 0f, 1f);
        float restLength = Math.Clamp(1.15f + 0.19f * t.Patience - 0.19f * t.Boldness + 0.22f * rng.Gaussian(), 0.5f, 2.5f);
        float restRate = Math.Clamp(1f + 0.18f * t.Patience - 0.18f * t.Boldness
            + 0.35f * PersonaHash.Float(seed, "rest_rate", -1f, 1f), 0.6f, 1.6f);
        float spaceKeep = Math.Clamp(1f + 0.09f * t.Discipline + 0.075f * rng.Gaussian(), 0.6f, 1.4f);
        float flank = rng.NextFloat() < Math.Clamp(0.3f + 0.08f * t.Curiosity, 0.05f, 0.55f)
            ? style.Range(0.5f, 0.9f) : style.Range(0f, 0.2f);
        // Which stream the next number comes from goes by the temperament as it was drawn, profile or none: else both would be out of step from here on.
        float campRoll = rng.NextFloat();
        bool camps = campRoll < CampChance(t), campsAsDrawn = campRoll < CampChance(drawn);
        float campDraw = campsAsDrawn ? rng.Gaussian() : style.Range(0f, 0.1f);
        float camper = camps
            ? Math.Clamp(0.775f + 0.05f * t.Patience + 0.065f * (campsAsDrawn ? campDraw : PersonaHash.Float(seed, "camper_high", -1.7f, 1.7f)), 0.6f, 0.95f)
            : campsAsDrawn ? PersonaHash.Float(seed, "camper_low", 0f, 0.1f) : campDraw;
        float rush = Math.Clamp(0.57f + 0.15f * t.Boldness + 0.12f * rng.Gaussian() - 0.5f * flank, 0f, 1f);
        float nerve = Math.Clamp(0.52f + 0.09f * (t.Boldness + t.Composure) + 0.104f * rng.Gaussian(), 0.05f, 0.95f);

        float strafeHabit = Math.Clamp(rng.Range(0.3f, 1f) + 0.1f * t.Skill, 0f, 1f);
        float fovHalfAngle = 0.7f + rng.Range(-0.08f, 0.08f);
        float preferredRange = rng.Range(Archetypes[styleIndex].RangeLo, Archetypes[styleIndex].RangeHi);
        float frontLine = Math.Clamp(0.52f + 0.072f * t.Boldness + 0.059f * rng.Gaussian(), 0.2f, 0.8f);

        // What is one of the twelve is not drawn a second time: the same ranges and middles, no wobble of its own.
        if (profile is not null)
        {
            aggression = 0.2f + 0.7f * profile.Aggression;
            obedience = Math.Clamp(0.665f + 0.6f * (profile.Heeds - 0.5f) + PersonaHash.Float(seed, "own_obedience", -0.12f, 0.12f), 0.3f, 1f);
            nerve = 0.12f + 0.8f * profile.Nerve;
            strafeHabit = Math.Clamp(0.3f + 0.7f * profile.Footwork + 0.1f * t.Skill, 0f, 1f);
            reloadHabit = Math.Clamp(0.5f + 0.6f * profile.ReloadLean(seed), 0f, 1f);
            // Its kind's range, nearer or further off by how close it likes to be; a third of it still its own.
            (float near, float far) = (Archetypes[styleIndex].RangeLo, Archetypes[styleIndex].RangeHi);
            preferredRange = 0.35f * preferredRange + 0.65f * (far + (near - far) * profile.Closeness);
        }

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

        // Sharp archetype shaping on visible traits [guess].
        float campSector = style.Range(0.4f, 1f);
        float speedMult = Math.Clamp(style.LogNormal(1f, 0.16f), 0.76f, 1.02f);
        switch (archetype)
        {
            case PlayArchetype.Camper:
                camper = MathF.Max(camper, style.Range(0.75f, 0.96f));
                campSector = style.Range(0.75f, 1.25f);
                rush = MathF.Min(rush, 0.15f);
                break;
            case PlayArchetype.Flanker:
                flank = MathF.Max(flank, style.Range(0.72f, 0.89f));
                routeTilt = MathF.Max(routeTilt, 0.65f);
                camper = MathF.Min(camper, 0.12f);
                break;
            case PlayArchetype.Rusher:
                rush = MathF.Max(rush, style.Range(0.75f, 0.98f));
                camper = MathF.Min(camper, 0.08f);
                speedMult = MathF.Max(speedMult, 0.96f);
                break;
            case PlayArchetype.Duelist:
                strafeHabit = MathF.Max(strafeHabit, 0.75f);
                camper = MathF.Min(camper, 0.15f);
                break;
            case PlayArchetype.Menace:
                burstDiscipline = MathF.Min(burstDiscipline, 0.25f);
                break;
            case PlayArchetype.Casual:
                burstDiscipline = MathF.Min(burstDiscipline, 0.35f);
                break;
        }

        Rng castRng = new(seed ^ 0xCA57F0110A11BEEFUL);
        float castRoll = castRng.NextFloat();
        // The ends of the profile's traits are nearer the middle than a bell curve's: the same step for "very" is a longer one here, and as many hold as before.
        float very = profile is null ? 1f : 1.2f;
        float holderPull = 0.19f * MathF.Exp(very * (1.2f * t.Patience - 1.5f * t.Boldness) - 1.836f);
        float rusherPull = 0.16f * MathF.Exp(1.0f * t.Boldness + 3.0f * (aggression - 0.55f) - 1.195f);
        float statPadderPull = archetype is PlayArchetype.Breacher or PlayArchetype.Medic ? 0f
            : 0.10f * MathF.Exp(-0.4f * t.Boldness - 0.067f);
        // A camper who commits every life is no camper, nor a rusher who never takes a bad fight a rusher.
        if (profile is not null && archetype == PlayArchetype.Camper)
            rusherPull = 0f;
        if (profile is not null && archetype == PlayArchetype.Rusher)
            holderPull = 0f;
        float castTotal = holderPull + rusherPull + statPadderPull + 0.68f;
        float castPick = castRoll * castTotal;
        CastKind castKind = castPick < holderPull ? CastKind.Holder
            : castPick < holderPull + rusherPull ? CastKind.Rusher
            : castPick < holderPull + rusherPull + statPadderPull ? CastKind.StatPadder
            : CastKind.Regular;
        float follows = castRng.NextFloat();
        if (profile is not null)
            follows = 0.65f * profile.Teamplay + 0.35f * (1f - profile.Stubbornness);

        Rng savvyRng = new(seed ^ 0x5A77C0DE4B1D0001UL);
        float savvy = 1f / (1f + MathF.Exp(-1.7f * (t.Skill + 0.45f * savvyRng.Gaussian() - 0.9f)));
        float mistakeMult = MathF.Exp(0.45f * savvyRng.Gaussian());

        Rng gunRng = new(seed ^ 0x6A7E70FF1CE0D00DUL);
        float styleLean = archetype is PlayArchetype.Gearhead ? 0.35f
            : archetype is PlayArchetype.Camper or PlayArchetype.Menace ? 0.15f
            : archetype is PlayArchetype.Rusher ? -0.10f : 0f;
        float castLean = castKind == CastKind.Holder ? 0.1f : castKind == CastKind.Rusher ? -0.2f : 0f;
        float gunLove = Math.Clamp(0.4f + styleLean + castLean + 0.08f * t.Patience - 0.08f * t.Boldness + 0.2f * gunRng.Gaussian(), 0f, 1f);
        if (archetype == PlayArchetype.Gearhead)
            gunLove = MathF.Max(gunLove, 0.72f);

        Rng driveRng = new(seed ^ 0xD21FE5C0A7B0A7EDUL);
        float driveLean = archetype == PlayArchetype.Gearhead ? 0.35f
            : archetype == PlayArchetype.Rusher ? -0.10f
            : archetype == PlayArchetype.Breacher ? 0.1f : 0f;
        float driveLove = Math.Clamp(0.4f + 0.1f * t.Boldness + driveLean - 0.25f * (gunLove - 0.4f)
            - (castKind == CastKind.Holder ? 0.1f : 0f) + 0.2f * driveRng.Gaussian(), 0f, 1f);
        if (archetype == PlayArchetype.Gearhead)
            driveLove = MathF.Max(driveLove, 0.78f);
        float driveCare = Math.Clamp(0.5f + 0.1f * t.Patience + 0.08f * t.Discipline - 0.12f * t.Boldness + 0.18f * driveRng.Gaussian(), 0f, 1f);

        Rng leadRng = new(seed ^ 0x1EAD5C0FFEE0B055UL);
        float leadership = Math.Clamp(0.4f + 0.3f * (savvy - 0.3f) + 0.05f * t.Discipline + 0.04f * t.Composure
            + 0.2f * leadRng.Gaussian(), 0f, 1f);
        float readsFight = Math.Clamp(0.55f * savvy + 0.4f * leadership + 0.1f * leadRng.Gaussian(), 0f, 1f);
        float initiativeRoll = leadRng.NextFloat();
        float initiative = initiativeRoll < 0.2f + 0.25f * (1f - leadership)
            ? 0.05f * leadRng.NextFloat()
            : Math.Clamp(0.25f + 0.6f * leadership + 0.1f * t.Boldness + 0.15f * leadRng.Gaussian(), 0.1f, 1f);
        float strikeSense = Math.Clamp(0.45f * savvy + 0.45f * leadership + 0.15f * leadRng.Gaussian(), 0f, 1f);

        // [guess] Causal crosshair height & turn sensitivity: rookies carry crosshair lower and turn slower.
        float eyeLineDeg = archetype == PlayArchetype.Casual
            ? style.Range(-4.5f, -1.5f)
            : Math.Clamp(BySkill(t.Skill, -3.5f, -1.2f, -0.1f) + style.Range(-0.6f, 0.6f), -5f, 0.8f);
        float sensitivity = archetype == PlayArchetype.Casual
            ? Math.Clamp(BySkill(t.Skill, 0.48f, 0.66f, 0.80f), 0.45f, 0.72f)
            : Math.Clamp(BySkill(t.Skill, 0.52f, 0.78f, 0.96f) + style.Range(-0.08f, 0.08f), 0.48f, 1.0f);

        string[] signatures = DrawSignatures(seed, archetype);

        return new Persona
        {
            Seed = seed,
            Profile = profile,
            Name = name,
            Style = styleName,
            Archetype = archetype,
            Quirks = quirks,
            Signatures = signatures,
            Cast = castKind,
            Follows = follows,
            Skill = t.Skill,
            Boldness = t.Boldness,
            Patience = t.Patience,
            Discipline = t.Discipline,
            Curiosity = t.Curiosity,
            Composure = t.Composure,
            Reaction = BySkill(t.Skill, 0.50f, 0.28f, 0.16f),
            PlanInterval = Math.Clamp(BySkill(t.Skill, 0.22f, 0.12f, 0.07f), 0.04f, 0.30f),
            AimTimeConstant = Math.Clamp(BySkill(t.Skill, 0.40f, 0.20f, 0.10f), 0.05f, 0.60f),
            AimNoise = Math.Clamp(BySkill(t.Skill, 0.54f, 0.18f, 0.06f), 0.02f, 0.70f),
            AimJitter = Math.Clamp(BySkill(t.Skill, 0.011f, 0.004f, 0.0015f), 0.0008f, 0.013f),
            Tremor = Math.Clamp(BySkill(t.Skill, 0.045f, 0.015f, 0.005f), 0.001f, 0.06f),
            ThumbSpeed = Math.Clamp(BySkill(t.Skill, 15f, 26f, 38f), 10f, 44f),
            Pursuit = Math.Clamp(BySkill(t.Skill, 0.25f, 0.60f, 0.90f), 0.15f, 0.95f),
            TriggerSlop = Math.Clamp(BySkill(t.Skill, 2.6f, 1.6f, 0.6f), 0.35f, 2.8f),
            Aggression = aggression,
            Obedience = obedience,
            StrafeHabit = strafeHabit,
            BurstDiscipline = burstDiscipline,
            ScanHabit = scanHabit,
            MemorySeconds = memorySeconds,
            FovHalfAngle = fovHalfAngle,
            PreferredRange = preferredRange,
            Grudge = Math.Clamp(Grudging(style.Range(0.05f, 0.7f), profile) + 0.2f * aggression, 0f, 1f),
            Rush = rush,
            Flank = flank,
            FrontLine = frontLine,
            SpotDistance = Math.Clamp(BySkill(t.Skill, 28f, 45f, 62f) + style.Range(-7f, 7f), 20f, 70f),
            Camper = camper,
            AimBias = Math.Clamp(BySkill(t.Skill, 0.018f, 0.007f, 0.0025f) + style.Range(-0.0012f, 0.0012f), 0.0015f, 0.022f),
            TriggerFloor = Math.Clamp(BySkill(t.Skill, 0.018f, 0.012f, 0.006f) + style.Range(-0.002f, 0.002f), 0.004f, 0.020f),
            HoldFireRange = holdFireRange,
            Rotate = rotate,
            Nerve = nerve,
            LaneSigma = laneSigma,
            RouteTilt = routeTilt,
            HuntScatter = huntScatter,
            CampSector = campSector,
            SpeedMult = speedMult,
            PassingSide = style.NextFloat() < 0.65f ? 1f : style.NextFloat() < 0.86f ? -1f : 0f,
            RepathTau = style.Range(0.25f, 0.8f),
            HeadingNoise = Math.Clamp(style.LogNormal(0.04f, 0.9f), 0.005f, 0.3f),
            Wander = wander,
            EyeLine = eyeLineDeg * MathF.PI / 180f,
            Sensitivity = sensitivity,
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
