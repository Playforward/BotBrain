namespace BotBrain.Core;

/// <summary>The finer habits: what this player is like, whatever happens. The ones called a trait are bell curves about 0.</summary>
internal readonly partial struct MindFrame
{
    /// <summary>The sharp archetype corner corresponding to <see cref="Style"/>.</summary>
    public PlayArchetype Archetype => _p.Archetype;
    /// <summary>Latent temperament: how willing it is to run at danger. Hidden; the visible traits derive from it.</summary>
    public float BoldnessTrait => _p.Boldness;
    /// <summary>
    /// How strongly its camp spot choice leans to this bot's own windows, the
    /// sigma of a lognormal multiplier per vantage point.
    /// </summary>
    public float CampSector => _p.CampSector;

    /// <summary>Chance of settling at a vantage point and waiting there instead of roaming on.</summary>
    public float Camper => _p.Camper;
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
    public CastKind Cast => _p.Cast;

    /// <summary>Latent temperament: how little fire and setbacks rattle it.</summary>
    public float ComposureTrait => _p.Composure;
    /// <summary>Latent temperament: how much it wants to look about and go and see.</summary>
    public float CuriosityTrait => _p.Curiosity;
    /// <summary>Latent temperament: how tightly it keeps to habits and orders.</summary>
    public float DisciplineTrait => _p.Discipline;
    /// <summary>
    /// How carefully it drives, 0 (foot down, corners fast, parks close) to
    /// 1 (slow round corners, parks well back) [guess]. Patience and
    /// Discipline lean it up, Boldness down. Its own stream, with DriveLove.
    /// </summary>
    public float DriveCare => _p.DriveCare;

    /// <summary>
    /// How much this player wants the wheel of a vehicle, 0 to 1 [guess
    /// throughout]: the bold and the objective-minded lean high, campers and
    /// gun-lovers lower. Its own stream, so no older trait re-rolls. Read in
    /// VehicleRacingModule.Driving.cs.
    /// </summary>
    public float DriveLove => _p.DriveLove;

    /// <summary>Chance of coming at a known fight from the side rather than head on.</summary>
    public float Flank => _p.Flank;
    /// <summary>
    /// Follows ↔ sticks, 0..1 [guess]: how strongly objective choice leans to
    /// the team's freshest contact and the objective being taken (the crowd that
    /// goes where it is ordered) rather than the lane it was given (the lane loyalist).
    /// </summary>
    public float Follows => _p.Follows;

    /// <summary>Where it likes to roam, from 0 (near its own spawn) to 1 (the enemy's). Middle of the map is 0.5.</summary>
    public float FrontLine => _p.FrontLine;
    /// <summary>Chance, after being killed, of going back for whoever did it.</summary>
    public float Grudge => _p.Grudge;
    /// <summary>
    /// How much this player likes being on a mounted gun, 0 to 1 [guess
    /// throughout]: overwatch and anchor players lean high, the bold and
    /// rushers low, patient players a little higher. Its own stream, so no
    /// older trait re-rolls. Read in VehicleRacingModule.Guns.cs.
    /// </summary>
    public float GunLove => _p.GunLove;

    /// <summary>Beyond this, metres, the player does not open fire (moves closer instead) unless camping or being shot.</summary>
    public float HoldFireRange => _p.HoldFireRange;
    /// <summary>
    /// How far off, metres (one sigma, each way), its hunt destinations
    /// scatter from the guessed place — not everyone to the same cell.
    /// </summary>
    public float HuntScatter => _p.HuntScatter;

    /// <summary>
    /// Initiative, 0 to 1 [guess]: how often a leader gives orders at all and
    /// how soon it changes them. About a third of players sit near 0 and as
    /// leaders never set an order; a middling one sets it and lets it go stale.
    /// </summary>
    public float Initiative => _p.Initiative;

    /// <summary>
    /// How strongly its roam choices lean to this bot's own lanes, the sigma
    /// of a lognormal multiplier per roam point, stable for the bot's whole
    /// life in the match.
    /// </summary>
    public float LaneSigma => _p.LaneSigma;

    /// <summary>
    /// Leadership standing, 0 to 1 [guess throughout]: how good a leader this
    /// player is, which a body that appoints leaders weighs its picks by. Tied
    /// only loosely to <see cref="Savvy"/> (correlation about 0.3 in a 20,000
    /// draw): plenty of veterans lead badly and a few middling players lead
    /// well. Its own stream, so no older trait re-rolls. Read in ShooterModule.Leaders.cs.
    /// </summary>
    public float Leadership => _p.Leadership;

    public float MemorySeconds => _p.MemorySeconds;
    /// <summary>K3: combat-side mistakes per minute of play, from about 1.5 for a rookie to about 0.1 for a veteran, times a personal factor [guess].</summary>
    public float MistakeRate => _p.MistakeRate;
    public string Name => _p.Name;
    /// <summary>
    /// How well it keeps its head under fire, 0 to 1: near misses rattle a
    /// low-nerve player up to about twice as much as a high-nerve one
    /// (ShooterModule.Suppression.cs). Bolder players tend to have more [guess].
    /// </summary>
    public float Nerve => _p.Nerve;

    public float Obedience => _p.Obedience;
    /// <summary>
    /// Its preferred passing side when meeting a teammate head on: +1 right
    /// (about 65%), −1 left (about 30%), 0 indifferent.
    /// </summary>
    public float PassingSide => _p.PassingSide;

    /// <summary>Latent temperament: how long it will wait before it acts.</summary>
    public float PatienceTrait => _p.Patience;
    public float PreferredRange => _p.PreferredRange;
    /// <summary>
    /// Reading the fight, 0 to 1 [guess]: where the enemy is weak, which
    /// objective opens the next, when to switch. Mostly Savvy, plus Leadership.
    /// A poor reader orders the objective nearest itself.
    /// </summary>
    public float ReadsFight => _p.ReadsFight;

    /// <summary>
    /// Reload habit, 0 to 1 [guess at the spread].
    /// 0 runs dry: outside a fight it tops up only below about 4 rounds.
    /// 1 tops up compulsively, after every fight, even with 25 left.
    /// </summary>
    public float ReloadHabit => _p.ReloadHabit;

    /// <summary>
    /// How long it holds a steering point before refreshing it, seconds:
    /// slow repathers overshoot corners.
    /// </summary>
    public float RepathTau => _p.RepathTau;

    /// <summary>
    /// how long its pauses at roam points run, seconds — drawn
    /// around per life in ShooterModule.Skills.cs. Bold bots rest too little,
    /// patient ones too long.
    /// </summary>
    public float RestLength => _p.RestLength;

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
    public float RestRate => _p.RestRate;

    /// <summary>Keeps moving, rather than staying put, 0 to 1.</summary>
    public float Restless => _a!.Char.Restless;
    /// <summary>
    /// 0 picks the shortest way when roam points compete, 1 the way with the
    /// fewest turns (46% of real walkers prefer fewer turns).
    /// </summary>
    public float RouteTilt => _p.RouteTilt;

    /// <summary>Chance of heading straight for gunfire heard in the distance.</summary>
    public float Rush => _p.Rush;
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
    public float Savvy => _p.Savvy;

    public float ScanHabit => _p.ScanHabit;
    public ulong Seed => _p.Seed;
    /// <summary>Goes round and waits for them rather than at them, 0 to 1.</summary>
    public float Sly => _a!.Char.Sly;
    /// <summary>
    /// how much room it keeps from a co-traveler, a multiplier on
    /// the soft spacing band in ShooterModule.Decision.cs. Disciplined bots keep
    /// more room. The hard 1.5 m give-way rule does not scale with it.
    /// </summary>
    public float SpaceKeep => _p.SpaceKeep;

    /// <summary>Holds it against people, 0 to 1.</summary>
    public float Spiteful => _a!.Char.Spiteful;
    public float StrafeHabit => _p.StrafeHabit;
    /// <summary>
    /// Strike timing, 0 to 1 [guess]: calling a strike on a fresh cluster or a
    /// defended objective, not empty ground, an old contact or its own men.
    /// </summary>
    public float StrikeSense => _p.StrikeSense;

    /// <summary>
    /// How far its line wanders off the straight way, as a fraction of the
    /// steer direction, evolving slowly through a life.
    /// </summary>
    public float Wander => _p.Wander;

    /// <summary>[guess] Somebody who would rather fight from further off than this, metres, likes a duel from the back line: a taste, the same in every game.</summary>
    public const float MarksmanTasteM = 35f;

    /// <summary>New to this kind of game and careful with it [guess: about one in ten]. The poor and bold are not: they run about like everybody.</summary>
    public bool Newcomer => _p.Skill < -0.7f && _p.Boldness < 0.1f && _p.Archetype is not (PlayArchetype.Rusher or PlayArchetype.Breacher);
    /// <summary>One who gets in close and means it.</summary>
    public bool Rushes => _p.Archetype is PlayArchetype.Rusher or PlayArchetype.Breacher;

    /// <summary>Whether it has a quirk.</summary>
    public bool Has(string quirk) => _p.Has(quirk);
    /// <summary>Whether it has a habit that marks its kind of player.</summary>
    public bool HasSignature(string signature) => _p.HasSignature(signature);

    /// <summary>A constant of this player's own between two values, by name: always the same for the same player.</summary>
    public float Own(string name, float low, float high, int index = 0) => PersonaHash.Float(_p.Seed, name, low, high, index);
    /// <summary>The same, from 0 to 1.</summary>
    public float OwnUnit(string name, int index = 0) => PersonaHash.Unit(_p.Seed, name, index);
    /// <summary>The same, for this player and something else together (a match, another player).</summary>
    public float OwnUnitWith(ulong other, string name, int index = 0) => PersonaHash.Unit(_p.Seed ^ other, name, index);
    /// <summary>How much this player leans to one of several like things: about 1, more spread the larger <paramref name="sigma"/>.</summary>
    public static float Affinity(ulong seed, int index, float sigma) => Persona.Affinity(seed, index, sigma);
    /// <summary>Its habits with its kit, at a level of game sense.</summary>
    public GearHabits KitHabits(float savvy) => GearHabits.Of(_p, savvy);
}
