using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>How much effort an agent gets (spec section 8).</summary>
public enum Tier : byte
{
    Full,
    Reduced,
}

internal enum Goal : byte
{
    None,
    Engage,
    Investigate,
    GoZone,
    Hold,
    /// <summary>Nothing to capture: head for places where a fight is likely.</summary>
    Roam,
    /// <summary>Going after an enemy believed to be at a place: the one who killed it, or gunfire it heard.</summary>
    Hunt,
    /// <summary>Going to, or waiting at, a spot with a long view (see World.Camping.cs).</summary>
    Camp,
    /// <summary>Playing an objective it stands at or works (see World.Objectives.cs): attacking, defending, guarding a teammate at work.</summary>
    Objective,
    /// <summary>Pinned down by fire it cannot answer: out of the shooter's line of sight until it settles (see World.Suppression.cs).</summary>
    Cover,
}

/// <summary>What a player is in the match for (see World.Objectives.cs).</summary>
internal enum Role : byte
{
    /// <summary>Not given one yet: the match has no objectives to play.</summary>
    None,
    /// <summary>Plays for kills and ignores the objectives.</summary>
    Seeker,
    /// <summary>Keeps the team's objectives.</summary>
    Defender,
    /// <summary>Takes the other side's objectives.</summary>
    Attacker,
}

/// <summary>Why an agent is hunting.</summary>
internal enum HuntReason : byte
{
    None,
    /// <summary>Back to where it was killed from.</summary>
    Revenge,
    /// <summary>Toward gunfire heard in the distance.</summary>
    Gunfire,
    /// <summary>After the killer of a party mate (phase 4a, World.Parties.cs).</summary>
    Avenge,
}

internal enum TrackState : byte
{
    Free,
    /// <summary>In view but not yet registered: the reaction time is running.</summary>
    Noticing,
    Visible,
    /// <summary>Remembered at its last known position.</summary>
    Lost,
}

/// <summary>What an agent believes about one other player.</summary>
internal struct Track
{
    public TrackState State;
    public uint Entity;
    public Vector2 Position, Velocity;
    /// <summary>Height of the ground they stand on.</summary>
    public float Height;
    public double SeenAt, NoticeAt;
    /// <summary>When the current unbroken stretch of being Visible began; firing waits on this.</summary>
    public double VisibleSince;
    public float Distance;
    public bool Touched;
}

/// <summary>What a skill wants the hands to do. The motor model decides how.</summary>
internal struct Intent
{
    public bool HasLook;
    public Vector3 LookPoint;
    /// <summary>How fast the look point is sweeping across the view, rad/s, for anticipation.</summary>
    public float LookYawRate;
    public Vector2 Move;
    public float Speed;
    public bool Fire, Sprint, Reload, Interact;
}

internal sealed class Agent(int slot, byte team, Persona persona)
{
    public readonly int Slot = slot;
    public readonly byte Team = team;
    public readonly Persona P = persona;
    public Rng Rng = new(persona.Seed ^ 0xA5A5A5A5UL);
    /// <summary>
    /// A second stream for per-life draws added later (the spawn beat, life
    /// noise), so the ones on <see cref="Rng"/> keep their values for a seed —
    /// the same rule Persona.Generate's style stream follows.
    /// Not readonly: <see cref="Rng"/> is a struct, and a readonly field hands
    /// every call a fresh copy, so the stream never advanced (cycle 03 to 04:
    /// every life of a bot drew the same dawdle, the same wobble, the same
    /// scatter). Fixed in cycle 04.
    /// </summary>
    public Rng LifeRng = new(persona.Seed ^ 0x5EED1A7EUL);
    /// <summary>
    /// A third stream for the signature quirks (cycle 07 repair, 2026-11-18):
    /// per-life quirk draws must not shift the LifeRng sequence the other
    /// skills read — with the quirks firing every few seconds, that drift
    /// changed fights and tests. Seeded from the persona, like Rng and
    /// LifeRng; cleared nowhere (its sequence runs on through respawns,
    /// which is per-life noise enough for a look's 0.3 rad of slack).
    /// </summary>
    public Rng QuirkRng = new(persona.Seed ^ 0x0DD1A5C05UL);
    /// <summary>
    /// The pace's own stream (cycle 08 item 2): the stick's slow drift is
    /// drawn every tick, so it must not shift LifeRng's sequence.
    /// </summary>
    public Rng PaceRng = new(persona.Seed ^ 0x9ACE5EEDUL);
    /// <summary>When Travel, finding no way on from here, may next ask for a new decision (cycle 08 item 3).</summary>
    public double NoWayDecideAt;
    /// <summary>How far the travelling stick has drifted from <see cref="Persona.SpeedMult"/> (cycle 08 item 2).</summary>
    public float PaceDrift;
    public int Squad;

    // Parties and lone wolves (phase 4a, World.Parties.cs). Who the bot is
    // for the match, drawn once at seating: <see cref="ResetForSpawn"/>
    // clears neither. <see cref="Party"/> is the world's small party id, -1
    // for a solo; it is the hook the later relationship web (recording
    // block kind 11) and the fingerprint's nearest-party-member measure
    // read. VengeancePending is one-shot, spent at the next spawn like
    // RevengePending.
    public int Party = -1;
    public bool LoneWolf;
    /// <summary>
    /// Ambient company (phase 4c, World.Parties.cs): the gentle drift toward
    /// a distant living party mate, read off the members' positions on the
    /// steering-refresh cadence (Travel, never per tick) and applied as a few
    /// degrees of lean on the steer direction. Zero when the nearest living
    /// mate is inside the drift band, out of reach, or this bot is not just
    /// traveling.
    /// </summary>
    public Vector2 CompanyDrift;
    /// <summary>
    /// Until when this life's opening roam pick regroups to the party
    /// (phase 4c): set at every spawn that leaves living mates behind,
    /// spent on the first Decide-initiated roam pick, and expired by the
    /// clock otherwise (an objective order or a hunt in between says
    /// otherwise).
    /// </summary>
    public double RegroupUntil;
    /// <summary>A party mate died to a known killer while this bot was dead: it goes back for them when it respawns.</summary>
    public bool VengeancePending;
    public Vector2 VengeancePoint;
    public float VengeanceZ;

    // Body state, from OBSERVE.
    public uint EntityId;
    public int EntityIndex = -1;
    public bool Alive;
    public int Ammo, Reserve;

    public Tier Tier = Tier.Full;
    public double TierHoldUntil;

    // Belief.
    public readonly Track[] Tracks = new Track[World.MaxTracks];

    // Goal.
    public Goal Goal;
    public int TargetTrack = -1;
    public uint TargetEntity;
    public bool NeedsDecision = true;
    public int Zone = -1;
    public int RoamTarget = -1;

    // Hunting a place (see World.Roaming.cs).
    public HuntReason Hunt;
    public Vector2 HuntPoint, HuntVia;
    /// <summary>The floor heights of the hunt's place and of its way round.</summary>
    public float HuntZ, HuntViaZ;
    public bool HasHuntVia;
    public double HuntStarted, HuntUntil;
    public FlowField? HuntFlow;
    public double NextHearAt;

    // Camping (see World.Camping.cs).
    public int CampSpot = -1, CampAvoid = -1;
    public bool AtCamp, CampStaySet;
    public double CampUntil, CampLookUntil, CampCooldownUntil, CampAvoidUntil;
    public float CampWatch, CampLook;
    /// <summary>When the camp last saw an enemy, for the camp's patience; and whether its one re-look was spent.</summary>
    public double CampSawAt;
    public bool CampReLooked;

    // Objectives (see World.Objectives.cs).
    public Role Role;
    /// <summary>The objective it is playing, an index into the world's sites; -1 for none.</summary>
    public int Site = -1;
    public double SiteReviewAt = double.MaxValue, SiteRecheckAt;
    public bool Interacting;
    public double InteractSince, InteractCooldownUntil;
    public Vector2 PostPoint;
    public bool HasPost;
    public double PostUntil;
    public float PostLook;
    /// <summary>A deep post (cycle 08 item 1): out along one of the enemy's
    /// routes in, not in the ring round the objective. Meaningful only while
    /// <see cref="HasPost"/>; with the height of the floor it is on.</summary>
    public bool PostDeep;
    public float PostZ;
    public double PostPathAt;

    // Who hurt it last, to know its killer when it dies.
    public uint LastAttacker;
    public double LastAttackedAt;
    public bool RevengePending;
    public Vector2 RevengePoint;
    public float RevengeZ;

    // Navigation.
    public FlowField? Flow;
    /// <summary>A searched route's waypoints, with the height of the floor at each.</summary>
    public readonly List<Vector3> Path = [];
    public int PathIndex;
    public Vector2 PathGoal;
    public Vector2 Steer;
    public bool HasSteer;
    public double SteerRefreshAt;
    public Vector2 StuckReference;
    public double StuckCheckAt;
    /// <summary>Stuck checks failed in a row.</summary>
    public int StuckRun;
    public double SidestepUntil;
    public float SidestepDirection;

    // Skill state.
    public Vector2 HoldPoint;
    public bool HasHoldPoint;
    public double HoldUntil;
    public float ScanYaw;
    public double ScanUntil;
    public float StrafeDirection;
    public double StrafeUntil;
    public double BurstEnd, PauseUntil;
    /// <summary>Where the agent believes its target's middle is, off the truth, radians (right, up); see Persona.AimBias.</summary>
    public Vector2 AimBias;
    public uint AimBiasEntity;
    public double AimBiasAt;
    /// <summary>
    /// Thumb-like aim (cycle 05 item 1): a flick onto a new target goes past
    /// it by this angle (radians, signed) until the crosshair crosses it,
    /// then comes back; and the target's sideways sweep as the bot reads it,
    /// a beat late.
    /// </summary>
    public float Overshoot, LagYawRate;
    /// <summary>
    /// Corners and long runs (cycle 05 item 2, World.Skills.cs Travel): a
    /// blind bend ahead and the far leg past it; a look behind now and then;
    /// sprinting in bursts with a breather between.
    /// </summary>
    public bool CornerAhead;
    public Vector2 CornerAt, CornerFar;
    public double NextLookBackAt, LookBackUntil, SprintSince, SprintRestUntil;
    public float LookBackYaw, SprintBurst;
    public double OvershootCrossedAt, LagAt;
    public float GlanceOffset;
    public double GlanceUntil, NextGlanceAt;
    /// <summary>
    /// Eyes that use height (cycle 04 item 2, World.Gaze.cs): the travelling
    /// gaze's pitch and when it is next refreshed; a glance's own pitch, or
    /// the high place it goes to; the pitch of the current resting look.
    /// </summary>
    public float GazePitch, GlancePitch, ScanPitch;
    /// <summary>
    /// Restless eyes when still (cycle 06 item 1, World.Watch.cs): the open
    /// lanes round where it stopped (a bit per 30°), the way it came, and the
    /// small drift of eyes at rest.
    /// </summary>
    public Vector2? LanesAt;
    public int OpenLanes;
    public float CameFromYaw;
    public bool CameFromSet;
    public Vector2 Drift;
    public double DriftNextAt;
    /// <summary>Footsteps (cycle 06 item 3): not heard again before this.</summary>
    public double NextFootstepAt;
    public double GazeAt;
    public bool GlanceHigh;
    public Vector3 GlancePoint;

    /// <summary>Just killed someone: stands a short, persona-scaled beat before moving on (World.Skills.cs).</summary>
    public double PostKillUntil;
    /// <summary>A short pause on a quiet way to look over a corner or vantage (Travel, Roam only).</summary>
    public double RoamPauseUntil;

    // Signature quirks (phase 1c). FavouriteRoam and Lives survive a respawn
    // (like CampAvoid); the rest are per-life and cleared in ResetForSpawn.
    /// <summary>Whole lives lived since the match began (1 on the first); favourite_spot's "later lives" read it.</summary>
    public int Lives;
    /// <summary>The roam point this bot fixed as its favourite on its first eligible life (favourite_spot); -1 for none.</summary>
    public int FavouriteRoam = -1;
    /// <summary>checks_behind: when the next quiet-moment look round is due on a roam leg or a held post, and until when the current one lasts.</summary>
    public double NextQuirkLookBackAt, QuirkLookBackUntil;
    /// <summary>wall_hugger / zigzag_open: the side sample taken on the steering-refresh cadence — which side has the nearer wall (+1 right, −1 left, 0 neither), and whether the ground is open at least 8 m both ways.</summary>
    public float WallSide;
    public bool ZigOpen;
    /// <summary>wall_hugger / zigzag_open: when the next side sample is due (the steering-refresh cadence).</summary>
    public double WanderSampleAt;
    /// <summary>zigzag_open: where the deliberate sway stands in its cycle, radians.</summary>
    public float ZigPhase;
    /// <summary>prefire_corners: when the next pre-corner burst is allowed, and until when the current one fires.</summary>
    public double NextPrefireAt, PrefireUntil;
    /// <summary>map_gazer: the stop-and-stare pause (its flag, until when, the yaw it holds), and the sharp turn it makes when it moves on.</summary>
    public bool GazerPause;
    public double GazerUntil, GazerTurnUntil;
    public float GazerYaw, GazerTurnYaw;
    /// <summary>map_gazer: when the next stop-and-stare is due.</summary>
    public double NextGazerAt;

    // Moods over a match (phase 3a, World.Moods.cs). These survive a respawn
    // on purpose — they are the player's state over the match, not one
    // life's — and are cleared only where an event truly resets one (a kill
    // breaks a tilt, a death ends a confidence); ResetForSpawn touches
    // nothing here. Warm-up follows the life count, which also survives.
    /// <summary>
    /// A fourth stream for the moods' own draws (durations, the boredom
    /// entry roll), in the pattern of QuirkRng: per-life mood draws must not
    /// shift the sequences the other skills read. Fired only on mood
    /// events — a few draws a match.
    /// </summary>
    public Rng MoodRng = new(persona.Seed ^ 0x4D00DA5E5UL);
    /// <summary>
    /// A fifth stream for the party layer's per-agent draws (phase 4a,
    /// World.Parties.cs): the callout roll on a roam pick and the vengeance
    /// roll on a party mate's death, in the pattern of MoodRng and QuirkRng
    /// — the party draws must not shift the sequences the older skills
    /// read. A few draws a match.
    /// </summary>
    public Rng PartyRng = new(persona.Seed ^ 0x0AA7E5E5UL);
    /// <summary>
    /// A sixth stream for the relationship web's own draws (phase 5,
    /// World.Relations.cs), in the MoodRng/PartyRng pattern: today only the
    /// non-party friend's avenge roll and its hunt scatter draw on it, so
    /// the party and mood streams keep their sequences.
    /// </summary>
    public Rng RelateRng = new(persona.Seed ^ 0x2E1A71E5UL);
    /// <summary>Who the pending revenge hunt is about (the nemesis's entity id, phase 5) — the hunt fires only while they still live.</summary>
    public uint RevengeEntity;
    /// <summary>Who the pending vengeance hunt is about (the fallen friend's entity id) — the hunt's want scales with the friendship.</summary>
    public uint VengeanceEntity;

    // The relationship web (phase 5, World.Relations.cs). A sparse edge list
    // about entity ids — bots' seats and humans alike — that survives
    // ResetForSpawn on purpose: it is the match's memory of who played with
    // whom, faded on the decision cadence, never cleared. RecordedAs is the
    // rate-limit bookkeeping for block kind 11.
    public readonly World.RelationEdge[] Edges = new World.RelationEdge[World.MaxEdges];
    public int EdgeCount;
    public readonly double[] EdgeRecordedAt = new double[World.RecordSlots];
    public int EdgeRecordIndex;
    /// <summary>The victim's last few seconds of damage, for the assist friendship (the ring is only kept on bots: a human victim has no agent to keep it).</summary>
    public readonly (uint Entity, double At)[] RecentDamage = new (uint, double)[World.RecentDamageSlots];
    public int RecentDamageIndex;

    public Mood Mood;
    public double MoodStarted, MoodUntil;
    /// <summary>Tilt's size, already scaled by Composure (×(1 − 0.5×Composure), clamped).</summary>
    public float MoodStrength = 1f;
    /// <summary>When this life began (tilt's quick-death test), and since when the bot has heard and believed nothing (boredom's clock).</summary>
    public double SpawnedAt, QuietSince;
    /// <summary>The last two kills and the last two deaths of the match so far, for the streak windows.</summary>
    public double LastKillAt, MoodDeath1At, MoodDeath2At, MoodDeath3At;
    public int KillStreak, FastDeaths;
    /// <summary>How many 30 s steps of continued quiet have already had their boredom entry roll.</summary>
    public int BoredRollStep;

    // Memory within the match (phase 3b, World.Memory.cs). These survive a
    // respawn on purpose, like the moods: they are the player's memory of the
    // match so far, and the point of them is that later lives differ from the
    // first. Ages are timestamps, so everything here fades and expires on its
    // own; ResetForSpawn touches none of it.
    /// <summary>The last few places it died — and, flagged, places it was caught crossing open ground (death, or heavily suppressed while moving through the open).</summary>
    public readonly World.PlaceNote[] DeathNotes = new World.PlaceNote[World.MaxDeathNotes];
    public int DeathNoteCount;
    /// <summary>Places that went well this match — a kill earned at a point it chose, a camp that survived a fight — with a strength that rises on success.</summary>
    public readonly World.PlaceNote[] GoodNotes = new World.PlaceNote[World.MaxGoodNotes];
    public int GoodNoteCount;
    /// <summary>When a reload intent last began (the brain's own tell that it was reloading when hit), and until when a hit during one makes it top up earlier.</summary>
    public double ReloadIntentAt, ReloadWaryUntil;

    // Getting ready after a spawn (cycle 03 item 1, World.Roaming.cs): a
    // persona-scaled dawdle beat before moving off, and this life's
    // execution noise on roam choices. The beat ends the moment
    // anything needs the player: something spotted (Perceive), fire (the
    // ThreatLook check in RunSkill), a fight (Decide).
    public double SpawnReadyUntil;
    /// <summary>
    /// Cycle 04 item 3: this life's own beat, seconds, and the body's height
    /// last tick — a body still falling (dropped in from the air) starts the
    /// beat when it lands, not when it appears.
    /// </summary>
    public float SpawnBeat, SpawnLastZ, SpawnYaw, SpawnLookYaw, SpawnLookPitch;
    public int FallingUpdates;
    public double SpawnLookUntil;
    /// <summary>Until when the feet wait out the beat, whatever the goal (the dawdle above holds back only roaming).</summary>
    public double SpawnBeatUntil;
    public ulong LifeNoiseSeed;
    public float LifeNoiseSigma;

    // Hunting (cycle 03 item 2, World.Roaming.cs): the area-restricted search
    // after arriving at the place — a few seconds of tight turns before the
    // hunt lets go.
    public double HuntArsUntil, ArsNextAt;
    public Vector2 ArsPoint;

    // Travel texture (cycle 03 item 3, World.Skills.cs): per-life wandering
    // line, distance travelled since the last pause, and the soft spacing
    // offset worked out once per decision (never per tick).
    public Vector2 WanderVec;
    public double WanderNextAt;
    public float PauseTravelled;
    public Vector2 SpacingBias;
    /// <summary>Personal space (cycle 04 item 1, World.Space.cs): the give-way push from anyone within 1.5 m, worked out on the perception beat.</summary>
    public Vector2 Space;
    /// <summary>A teammate is just ahead, going the same way, within 4 m: the bot does not sprint up their back.</summary>
    public bool Tailgating;

    // Being shot at (World.Suppression.cs).
    /// <summary>How rattled it is by fire, 0 to 10; drains with time.</summary>
    public float Suppression;
    /// <summary>
    /// Cycle 07 repair (B): how readily it gives ground under fire, 0 to 1 —
    /// a stable per-bot propensity, drawn once at seating in the
    /// <see cref="Persona.Constant"/> pattern and crossed with Nerve and
    /// Boldness, so the take-cover rate carries identity across lives. Nervy,
    /// timid bots duck early and often; bold composed ones stand and fight
    /// from the open. Population mean about 0.5.
    /// </summary>
    public float CoverDrive;
    public double SuppressionAt;
    /// <summary>Where it believes the fire came from, and when it turns to look there.</summary>
    public Vector3 ThreatPoint;
    public double ThreatLookFrom, ThreatLookUntil;
    /// <summary>Taking cover: the spot out of the shooter's sight, and how long it stays.</summary>
    public bool HasCover;
    public Vector3 CoverPoint;
    public double CoverMinUntil, CoverUntil, CoverSearchAt;
    /// <summary>
    /// Fighting from cover (cycle 05 item 3): who pinned it; where it was
    /// pinned (where it steps back out to see them); peeks left; whether it
    /// is out on a peek and until when the peek or the duck lasts; and
    /// whether the run there is long enough to turn and run facing it.
    /// </summary>
    public uint CoverShooter;
    public Vector3 CoverPeekPoint;
    public int CoverPeeksLeft;
    public bool CoverPeeking, CoverPeekExtended, CoverRunFacing;
    public double CoverPhaseUntil;
    /// <summary>When a bullet last came past or into it (cycle 06: a cover spot the fire still reaches is fought from).</summary>
    public double ShotAtAt;

    public Intent Intent;

    // Motor state.
    public Vector2 LookStick, LookVelocity, LookTarget, MoveStick;
    /// <summary>How far the thumb is currently allowed to push, for the whip-and-carry top of the range.</summary>
    public float PushCap;
    public double PushHoldUntil;
    public double NextPlanAt;
    public bool FireWanted, FireHeld;
    public double FireChangeAt;
    public bool SentNeutral;
    /// <summary>The controls last sent for this agent.</summary>
    public ActRecord Sent;

    public void ResetForSpawn()
    {
        Array.Clear(Tracks);
        Goal = Goal.None;
        TargetTrack = -1;
        NeedsDecision = true;
        Path.Clear();
        HasSteer = false;
        HasHoldPoint = false;
        LookStick = LookVelocity = LookTarget = MoveStick = default;
        PushCap = 0;
        PushHoldUntil = 0;
        FireWanted = FireHeld = false;
        BurstEnd = PauseUntil = 0;
        SentNeutral = false;
        Sent = default;
        StuckCheckAt = 0;
        Hunt = HuntReason.None;
        HuntArsUntil = 0;
        HasHuntVia = false;
        HuntFlow = null;
        LastAttacker = 0;
        Interacting = false;
        HasPost = false;
        Suppression = 0;
        ThreatLookUntil = 0;
        HasCover = false;
        CoverPeeking = false;
        CoverPhaseUntil = 0;
        PostKillUntil = 0;
        WanderVec = default;
        WanderNextAt = 0;
        PauseTravelled = 0;
        SpacingBias = default;
        CompanyDrift = default;
        RegroupUntil = 0;
        Space = default;
        LanesAt = null;
        CameFromSet = false;
        // Signature quirks (phase 1c): per-life quirk state; FavouriteRoam
        // and Lives survive the respawn. So do the moods (phase 3a,
        // World.Moods.cs) — a mood is the player's, not one life's — and
        // are cleared only on their own events; nothing here touches them.
        // Party membership and LoneWolf (phase 4a) survive too: they are
        // who the bot is for the match, not one life's state.
        NextQuirkLookBackAt = QuirkLookBackUntil = 0;
        WallSide = ZigPhase = 0;
        ZigOpen = false;
        WanderSampleAt = 0;
        NextPrefireAt = PrefireUntil = 0;
        GazerPause = false;
        GazerUntil = GazerTurnUntil = 0;
        GazerYaw = GazerTurnYaw = 0;
        NextGazerAt = 0;
    }
}
