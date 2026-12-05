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
    /// <summary>Going to a downed or hurt teammate to revive or heal them with its gear (World.Gear.cs).</summary>
    Assist,
    /// <summary>Going to, or repairing, one of its team's broken structures (World.Gear.cs).</summary>
    Repair,
    /// <summary>Going to a vehicle or a fixed gun to get on it (World.Guns.cs).</summary>
    Mount,
    /// <summary>At a gun with nothing to shoot: watching its arc (a fight from the gun is Engage).</summary>
    Gun,
    /// <summary>In a seat with no gun: riding, or about to get out.</summary>
    Ride,
    /// <summary>At the wheel: waiting for passengers, driving to a spot short of the team's objective, or parked (World.Driving.cs).</summary>
    Drive,
    /// <summary>Going to an enemy structure to set a charge on it, or to its own armed one to pull the charge (World.Armour.cs).</summary>
    Charge,
    /// <summary>Holding one of its side's structures: the front line, or another worth keeping (World.Front.cs).</summary>
    Guard,
}

/// <summary>Where a driver is in its drive (World.Driving.cs).</summary>
internal enum DrivePhase : byte
{
    /// <summary>Not planned yet.</summary>
    None,
    /// <summary>Waiting a moment for passengers to climb in.</summary>
    Boarding,
    Going,
    /// <summary>Stopped where it meant to, or given up on the way.</summary>
    Parked,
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
    /// <summary>After the killer of a party mate (World.Parties.cs).</summary>
    Avenge,
    /// <summary>Into launcher reach of an enemy vehicle its team has seen (World.Armour.cs).</summary>
    Vehicle,
}

/// <summary>
/// Which of a defence's three standing bands a defender's post is drawn in
/// 2026-11-24: on the objective (a few
/// metres of it), just off it covering a way in, or forward on the
/// attackers' approaches. Replaces CloseCap/CloseSoft.
/// </summary>
internal enum PostBand : byte
{
    None,
    /// <summary>On the objective's ground, around the stand spot.</summary>
    On,
    /// <summary>Just off it, facing a way in.</summary>
    Off,
    /// <summary>Out toward the attackers' approaches.</summary>
    Forward,
}

/// <summary>
/// Which of the three attackers' manners a persona plays (
/// 2026-11-24): the mix the 2010 crowd was — a few
/// rushing the same way in again and again, some holding out and picking,
/// most fighting their way in.
/// </summary>
internal enum AttackManner : byte
{
    /// <summary>High Rush and bold: the route it knows is the point.</summary>
    Rush,
    /// <summary>Fights its way in as now, from a nearer way in.</summary>
    Middle,
    /// <summary>Overwatch and the timid slayers: holds out and picks.</summary>
    HangBack,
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
    /// <summary>
    /// While Noticing: when it began, and the notice time before the
    /// difficulty (the hands' reaction, mood and smoke), so a gunner's notice
    /// can be brought forward when the target comes into the middle of its view.
    /// </summary>
    public double NoticeStart;
    public float NoticeBase;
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
    public bool Fire, Sprint, Reload, Interact, UseItem;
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
    /// every call a fresh copy, so the stream never advanced (until 2026-11-18:
    /// every life of a bot drew the same dawdle, the same wobble, the same
    /// scatter). Fixed.
    /// </summary>
    public Rng LifeRng = new(persona.Seed ^ 0x5EED1A7EUL);
    /// <summary>
    /// A third stream for the signature quirks (2026-11-18):
    /// per-life quirk draws must not shift the LifeRng sequence the other
    /// skills read — with the quirks firing every few seconds, that drift
    /// changed fights and tests. Seeded from the persona, like Rng and
    /// LifeRng; cleared nowhere (its sequence runs on through respawns,
    /// which is per-life noise enough for a look's 0.3 rad of slack).
    /// </summary>
    public Rng QuirkRng = new(persona.Seed ^ 0x0DD1A5C05UL);
    /// <summary>
    /// The pace's own stream: the stick's slow drift is
    /// drawn every tick, so it must not shift LifeRng's sequence.
    /// </summary>
    public Rng PaceRng = new(persona.Seed ^ 0x9ACE5EEDUL);
    /// <summary>K3 (2026-11-29): the decision-skill draws (mistakes, pre-aim) on their own stream, so none of the older ones shift.</summary>
    public Rng SavvyRng = new(persona.Seed ^ 0x5A77C0DE4B1D0002UL);
    /// <summary>Leadership's own stream (World.Leaders.cs): a leader's choices and a follower's heeding, so no older stream moves.</summary>
    public Rng LeadRng = new(persona.Seed ^ 0x1EAD5C0FFEE0B056UL);

    // Leadership (World.Leaders.cs). Who the bot is in the chain of command is
    // the body's to say (a unit event); none of it is cleared at a respawn.
    /// <summary>Its rank (<see cref="BotBrain.Protocol.Ranks"/>), as the body appointed it.</summary>
    public int Rank;
    /// <summary>As a leader: when it next thinks about its orders, its tags and its strikes.</summary>
    public double LeadThinkAt, TagThinkAt, StrikeThinkAt;
    /// <summary>As a leader: when each of its abilities is ready again (by ability index).</summary>
    public double[] AbilityReadyAt = [];
    /// <summary>As a follower: the order (its <c>At</c>) it last weighed, and whether it heeds it.</summary>
    public double OrderWeighedAt = double.NaN;
    public bool HeedsOrder;
    /// <summary>A strike it knows is coming down where it stands: get out from its centre until then.</summary>
    public Vector2 StrikeFrom;
    public float StrikeRadius;
    public double StrikeUntil;
    /// <summary>K3 mistakes: enemies in view are ignored until; being shot is ignored until; a stall in the open until; next mistake roll at.</summary>
    public double IgnoreFoesUntil, NumbUntil, StallUntil, NextMistakeAt;
    /// <summary>K3 pre-aim: where the eyes rest while travelling, until when; where fire was last heard from, and when.</summary>
    public Vector3 PreAimPoint, HeardPoint;
    public double PreAimUntil, NextPreAimAt, HeardAt;
    /// <summary>K3: no fight break-off before this (so one does not repeat every tick).</summary>
    public double BreakOffAt;
    /// <summary>The fight step's own stream: its drift is drawn every tick, so it must not shift PaceRng's.</summary>
    public Rng StepRng = new(persona.Seed ^ 0x57E9D1F7UL);
    /// <summary>When Travel, finding no way on from here, may next ask for a new decision.</summary>
    public double NoWayDecideAt;
    /// <summary>How far the travelling stick has drifted from <see cref="Persona.SpeedMult"/> .</summary>
    public float PaceDrift;
    // The fight's feet (World.Skills.cs FightMove). The
    // move's angle drifts as the pace does (an angle, radians), drawn from
    // StepRng; a step that is blocked is checked at most every StepRecheck
    // and, once blocked, worked round the same way for a moment.
    public float StepDrift;
    public double StepCheckAt;
    public Vector2 StepCheckDir;
    public bool StepCheckOpen;
    public double StepFixUntil;
    public Vector2 StepFix;
    /// <summary>When a bot in cover next checks the enemies it sees cannot see it there.</summary>
    public double CoverExposedCheckAt;
    public int Squad;

    // Parties and lone wolves (World.Parties.cs). Who the bot is
    // for the match, drawn once at seating: <see cref="ResetForSpawn"/>
    // clears neither. <see cref="Party"/> is the world's small party id, -1
    // for a solo; it is the hook the later relationship web (recording
    // block kind 11) and the fingerprint's nearest-party-member measure
    // read. VengeancePending is one-shot, spent at the next spawn like
    // RevengePending.
    public int Party = -1;
    public bool LoneWolf;
    /// <summary>
    /// Ambient company (World.Parties.cs): the gentle drift toward
    /// a distant living party mate, read off the members' positions on the
    /// steering-refresh cadence (Travel, never per tick) and applied as a few
    /// degrees of lean on the steer direction. Zero when the nearest living
    /// mate is inside the drift band, out of reach, or this bot is not just
    /// traveling.
    /// </summary>
    public Vector2 CompanyDrift;
    /// <summary>
    /// Until when this life's opening roam pick regroups to the party
    /// set at every spawn that leaves living mates behind,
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
    /// <summary>A deep post: out along one of the enemy's
    /// routes in, not in the ring round the objective. Meaningful only while
    /// <see cref="HasPost"/>; with the height of the floor it is on.</summary>
    public bool PostDeep;
    public float PostZ;
    public double PostPathAt;
    /// <summary>
    /// The band the current post was drawn in (2026-11-24): on the
    /// objective, just off it, or forward. The persona fixes it for the
    /// match; crowding or an overrun post moves the served post a band
    /// without moving the persona. Cleared with the post at a respawn.
    /// </summary>
    public PostBand Band;
    /// <summary>2026-11-24: this post was drifted forward on a
    /// long-quiet objective; it is dropped the moment the quiet ends.</summary>
    public bool PostDrift;
    /// <summary>2026-11-24: how many bands inward the next post
    /// draw falls back because the post it held was overrun. Spent by the
    /// draw that uses it.</summary>
    public byte PostFallBack;
    /// <summary>2026-11-24: a sidestep taken while holding a post
    /// under believed attack — a metre or two off the post and back, eyes
    /// staying on the way the attacker comes.</summary>
    public Vector2 PostShiftAt;
    public double PostShiftUntil, NextPostShiftAt;
    /// <summary>2026-11-24: a peek while holding a post under
    /// believed attack — a step toward the believed attacker to gain a sight
    /// line to it, held briefly, then the post walk-back. Meaningful only
    /// while <see cref="HasPost"/>.</summary>
    public Vector2 PeekAt;
    public double PeekUntil, NextPeekAt;
    /// <summary>2026-11-24: a post wedged on twice in a crowd is
    /// not redrawn before this — the holder stands a beat and lets the room
    /// open, instead of the drop-and-redraw that walked the crowd through
    /// itself (C's floor fired ~130 Objective stucks a match at it).</summary>
    public double PostNextDrawAt;
    /// <summary>2026-11-24: an overrun post may not be judged again
    /// before this — one give-ground per few seconds, not a redraw a tick.</summary>
    public double OverrunNextAt;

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
    /// Thumb-like aim: a flick onto a new target goes past
    /// it by this angle (radians, signed) until the crosshair crosses it,
    /// then comes back; and the target's sideways sweep as the bot reads it,
    /// a beat late.
    /// </summary>
    public float Overshoot, LagYawRate;
    /// <summary>
    /// Corners and long runs (World.Skills.cs Travel): a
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
    /// Eyes that use height (World.Gaze.cs): the travelling
    /// gaze's pitch and when it is next refreshed; a glance's own pitch, or
    /// the high place it goes to; the pitch of the current resting look.
    /// </summary>
    public float GazePitch, GlancePitch, ScanPitch;
    /// <summary>
    /// Restless eyes when still (World.Watch.cs): the open
    /// lanes round where it stopped (a bit per 30°), the way it came, and the
    /// small drift of eyes at rest.
    /// </summary>
    public Vector2? LanesAt;
    public int OpenLanes;
    public float CameFromYaw;
    public bool CameFromSet;
    public Vector2 Drift;
    public double DriftNextAt;
    /// <summary>Footsteps: not heard again before this.</summary>
    public double NextFootstepAt;
    public double GazeAt;
    public bool GlanceHigh;
    public Vector3 GlancePoint;

    /// <summary>Just killed someone: stands a short, persona-scaled beat before moving on (World.Skills.cs).</summary>
    public double PostKillUntil;
    /// <summary>A short pause on a quiet way to look over a corner or vantage (Travel, Roam only).</summary>
    public double RoamPauseUntil;

    // Signature quirks. FavouriteRoam and Lives survive a respawn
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

    // Moods over a match (World.Moods.cs). These survive a respawn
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
    /// A fifth stream for the party layer's per-agent draws (
    /// World.Parties.cs): the callout roll on a roam pick and the vengeance
    /// roll on a party mate's death, in the pattern of MoodRng and QuirkRng
    /// — the party draws must not shift the sequences the older skills
    /// read. A few draws a match.
    /// </summary>
    public Rng PartyRng = new(persona.Seed ^ 0x0AA7E5E5UL);
    /// <summary>
    /// A sixth stream for the relationship web's own draws (
    /// World.Relations.cs), in the MoodRng/PartyRng pattern: today only the
    /// non-party friend's avenge roll and its hunt scatter draw on it, so
    /// the party and mood streams keep their sequences.
    /// </summary>
    public Rng RelateRng = new(persona.Seed ^ 0x2E1A71E5UL);
    /// <summary>Who the pending revenge hunt is about (the nemesis's entity id) — the hunt fires only while they still live.</summary>
    public uint RevengeEntity;
    /// <summary>Who the pending vengeance hunt is about (the fallen friend's entity id) — the hunt's want scales with the friendship.</summary>
    public uint VengeanceEntity;

    // The relationship web (World.Relations.cs). A sparse edge list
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

    // Memory within the match (World.Memory.cs). These survive a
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

    // Getting ready after a spawn (World.Roaming.cs): a
    // persona-scaled dawdle beat before moving off, and this life's
    // execution noise on roam choices. The beat ends the moment
    // anything needs the player: something spotted (Perceive), fire (the
    // ThreatLook check in RunSkill), a fight (Decide).
    public double SpawnReadyUntil;
    /// <summary>
    /// this life's own beat, seconds, and the body's height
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

    // Hunting (World.Roaming.cs): the area-restricted search
    // after arriving at the place — a few seconds of tight turns before the
    // hunt lets go.
    public double HuntArsUntil, ArsNextAt;
    public Vector2 ArsPoint;

    // Travel texture (World.Skills.cs): per-life wandering
    // line, distance travelled since the last pause, and the soft spacing
    // offset worked out once per decision (never per tick).
    public Vector2 WanderVec;
    public double WanderNextAt;
    public float PauseTravelled;
    public Vector2 SpacingBias;
    /// <summary>Personal space (World.Space.cs): the give-way push from anyone within 1.5 m, worked out on the perception beat.</summary>
    public Vector2 Space;
    /// <summary>A teammate is just ahead, going the same way, within 4 m: the bot does not sprint up their back.</summary>
    public bool Tailgating;
    /// <summary>On the way in to its objective, within its following gap behind a teammate going the same way.</summary>
    public bool Following;
    // The way in (World.Objectives.cs WayInSteer): a point
    // about 45 m out from the objective the attacker heads for first, chosen
    // once per life and objective. WayInSite is the objective it was chosen
    // for (-1: none yet); HasWayIn is false once it is reached or given up.
    public int WayInSite = -1;
    public bool HasWayIn;
    public Vector3 WayIn;
    /// <summary>The way in's own route has taken over from the objective's field (inside WayInSteerFrom once); kept until the way in is reached or given up.</summary>
    public bool WayInLeg;
    public float WayInBearing;
    /// <summary>Which of the objective's ways the current pick is (keep-success bookkeeping).</summary>
    public int WayInIndex = -1;
    // 2026-11-24: the attackers' mix state.
    // KnownWay (a rusher's route, and a switcher's kept way — the
    // Persona.Affinity pattern, the way FavouriteRoam works) and the
    // way-death count survive a respawn on purpose: they are the player's
    // route memory of the match, not one life's. The hang-back's hold and
    // the funnel beat are one life's state, cleared in ResetForSpawn.
    /// <summary>The objective whose way this player keeps coming in by, and which way it is. -1 none yet.</summary>
    public int KnownWaySite = -1;
    public int KnownWayIndex = -1;
    /// <summary>The way the last death on an approach was taken on: consecutive deaths on one way drive the switcher.</summary>
    public int LastWaySite = -1;
    public float LastWayBearing;
    /// <summary>Consecutive deaths on the same approach way.</summary>
    public int WayDeaths;
    /// <summary>[guess] Deaths on one way before a switcher tries another: 2–3, drawn once per persona (World.Objectives.cs WayDeathsNeeded).</summary>
    public int WayDeathsNeed;
    /// <summary>This life came in on a way chosen as a switch.</summary>
    public bool WaySwitched;
    /// <summary>the hang-back's held spot (45–85 m out, a sight line to the objective when the ground offers one), when the spot is dropped, and when the next draw is due.</summary>
    public bool BackHold;
    public Vector2 BackPoint;
    public float BackZ;
    /// <summary>where the held spot looks — the objective's ground when it can, else the approach the fight comes down.</summary>
    public Vector3 BackLook;
    public double BackUntil, BackNextDrawAt;
    /// <summary>the funnel beat — a bot wedged on the way to its objective stands 2–5 s and lets the room open before pushing on (the wedged-holder pattern, extended to the way in).</summary>
    public double FunnelStandUntil;

    // Being shot at (World.Suppression.cs).
    /// <summary>How rattled it is by fire, 0 to 10; drains with time.</summary>
    public float Suppression;
    /// <summary>
    /// ): how readily it gives ground under fire, 0 to 1 —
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
    /// Fighting from cover: who pinned it; where it was
    /// pinned (where it steps back out to see them); peeks left; whether it
    /// is out on a peek and until when the peek or the duck lasts; and
    /// whether the run there is long enough to turn and run facing it.
    /// </summary>
    public uint CoverShooter;
    public Vector3 CoverPeekPoint;
    public int CoverPeeksLeft;
    public bool CoverPeeking, CoverPeekExtended, CoverRunFacing;
    public double CoverPhaseUntil;
    /// <summary>When a bullet last came past or into it (a cover spot the fire still reaches is fought from).</summary>
    public double ShotAtAt;

    public Intent Intent;

    /// <summary>Gear (World.Gear.cs): null until the body offers a loadout, so a match without gear never touches it.</summary>
    public GearState? Gear;
    /// <summary>The teammate it is going to revive or heal (Goal.Assist), and when it got within reach of them.</summary>
    public uint AssistEntity;
    public double AssistAtSince = double.NaN;
    /// <summary>A revive event named this agent: its next coming back to life is a revive, not a spawn.</summary>
    public bool RevivePending;
    /// <summary>Downed (give_up): when it went down, when its team's next wave comes (NaN unknown), when it next thinks, and whether it has given up.</summary>
    public double DownedAt = double.NaN, WaveAt = double.NaN, DownedThinkAt;
    public bool GaveUp;
    /// <summary>The structure (index into the world's repairs) it is going to repair (Goal.Repair), -1 none.</summary>
    public int RepairSite = -1;
    /// <summary>A defender's duty (World.Front.cs): 0 none yet, 1 the front, 2 another structure, 3 the objective; the structure it holds (-1 none) and when it thinks again.</summary>
    public byte HoldDuty;
    public int HoldSite = -1;
    public double HoldReviewAt;
    /// <summary>Route searches to its hold post that failed in a row.</summary>
    public int HoldRouteFails;
    /// <summary>When it last held its assist or repair job (the job is remembered through a fight on the way).</summary>
    public double JobAt = double.NegativeInfinity;
    /// <summary>When it last held the repair tool on its structure.</summary>
    public double RepairWorkAt = double.NegativeInfinity;
    /// <summary>The repair at work: which, how whole it was when it last gained, and when that was (World.Gear.cs RepairStalled).</summary>
    public int RepairWatchSite = -1;
    public float RepairWatchHealth;
    public double RepairWatchAt;
    /// <summary>A patient or structure it found no way to, left alone until then.</summary>
    public uint NoRouteEntity;
    public int NoRouteSite = -1;
    public double NoRouteUntil;

    // Vehicles and structures fought over (World.Armour.cs).
    /// <summary>The structure (index into the world's repairs) it is setting a charge on or pulling one from (Goal.Charge), -1 none; whether it is pulling one; since when it has held interact at it (NaN: not yet there).</summary>
    public int ChargeSite = -1;
    public bool ChargeDefuse;
    public double ChargeWorkSince = double.NaN;
    /// <summary>When it may next think of setting a charge on an enemy structure.</summary>
    public double NextChargeThinkAt;
    /// <summary>At a gun: the enemy vehicle (index into the world's vehicles) it is shooting at, -1 none.</summary>
    public int GunVehicle = -1;
    /// <summary>The enemy vehicle (entity id) it is hunting with its launcher (HuntReason.Vehicle), and when it may next look for one.</summary>
    public uint HuntVehicle;
    public double NextVehicleHuntAt;

    // Guns and seats (World.Guns.cs).
    /// <summary>How it is steering now, from its agent record: on foot, at a gun, riding.</summary>
    public ControlMode Mode = ControlMode.FootShooter;
    /// <summary>The vehicle it is aboard (entity index, -1 none) and its seat there.</summary>
    public int VehicleIndex = -1;
    public int SeatIndex = -1;
    /// <summary>The gun's heat, 0 to 1, and whether it is locked from overheating (turret mode only).</summary>
    public float GunHeat;
    public bool GunLocked;
    /// <summary>Holding fire to let the gun cool, until the heat falls to its resume point.</summary>
    public bool GunCooling;
    /// <summary>The vehicle it is walking to (entity id; Goal.Mount), the seat it wants there, and where it stands to get in.</summary>
    public uint MountVehicle;
    public int MountSeat = -1;
    public double MountSince;
    /// <summary>The entity id of the vehicle it is aboard (0 none), kept so getting out knows what it left.</summary>
    public uint SeatVehicleId;
    public Vector2 MountStand;
    public float MountStandZ;
    /// <summary>When it last asked the body for a seat, and when it may next think of getting on a gun.</summary>
    public double SeatAskedAt = double.NegativeInfinity, NextGunThinkAt;
    /// <summary>A seat command waiting to go out with this tick's controls.</summary>
    public bool HasSeatCommand;
    public CommandRecord SeatCommandRecord;
    /// <summary>When it took the seat it is in, and when it last had something to shoot at or hear from it.</summary>
    public double SeatedAt, GunBusyAt;
    /// <summary>At a gun: when the aim was last close enough to fire (World.Skills.cs, GunTrigger).</summary>
    public double GunNearAt = double.NegativeInfinity;
    /// <summary>A vehicle it got off, not taken again until then.</summary>
    public uint LeftVehicle;
    public double LeftVehicleUntil;
    /// <summary>Riding: when the vehicle was last moving, and how long it sits after it stops before getting out.</summary>
    public double RideMovingAt;
    public float RideBeat;
    /// <summary>Where the idle gun looks, and until when.</summary>
    public float GunScanYaw;
    public double GunScanUntil;

    // At the wheel (World.Driving.cs).
    public DrivePhase DrivePhase;
    /// <summary>The route its vehicle follows (corners, the last is where it parks), and the next corner.</summary>
    public readonly List<Vector3> DrivePath = [];
    public int DrivePathIndex;
    /// <summary>The objective (site index) it drives toward, -1 none, and where it parks short of it.</summary>
    public int DriveSite = -1;
    public Vector3 DrivePark;
    public bool HasDrivePark;
    /// <summary>Until when it waits for passengers; when it parked; when it last planned.</summary>
    public double DriveBoardUntil, DriveParkedAt, DrivePlannedAt;
    /// <summary>Since when it has been pushing without moving (NaN: it is moving), until when it backs off, and how many times it has stuck this drive.</summary>
    public double DriveStuckSince = double.NaN, DriveReverseUntil;
    /// <summary>Waiting behind a vehicle with no way round since (NaN not waiting), and which side it passes one on (−1 left, 1 right, 0 none chosen).</summary>
    public double DriveWaitSince = double.NaN;
    /// <summary>The nearest it has been to its parking spot this drive, and when (progress, for the stall check).</summary>
    public float DriveBest;
    public double DriveBestAt = double.NaN;
    public int DrivePassSide;
    public int DriveStucks;
    /// <summary>The pedals and wheel as the hands hold them: x steering (+ right), y pedal (+ throttle).</summary>
    public Vector2 DriveStick;
    /// <summary>Whether it has decided about the wheel of the vehicle it rides in (one roll per seat).</summary>
    public bool WheelDecided;
    /// <summary>A plan being worked out on a worker thread (World.Driving.cs), the tick it is taken up at, whether it is only a fresh route, and whether the last asked-for drive found none.</summary>
    public System.Threading.Tasks.Task<DrivePlan?>? DriveJob;
    public uint DriveJobTick;
    public bool DriveJobReroute, DriveNoPlan;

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

    /// <summary>Forgets the drive (World.Driving.cs): out of the seat, or dead.</summary>
    public void ClearDrive()
    {
        DrivePhase = DrivePhase.None;
        DrivePath.Clear();
        DrivePathIndex = 0;
        DriveSite = -1;
        HasDrivePark = false;
        DriveStuckSince = double.NaN;
        DriveWaitSince = double.NaN;
        DriveBestAt = double.NaN;
        DrivePassSide = 0;
        DriveReverseUntil = 0;
        DriveStucks = 0;
        DriveStick = default;
        WheelDecided = false;
        DriveJob = null; // a plan still being worked out is let go
        DriveNoPlan = false;
    }

    public void ResetForSpawn()
    {
        Array.Clear(Tracks);
        Goal = Goal.None;
        MountVehicle = 0;
        MountSeat = -1;
        HasSeatCommand = false;
        GunCooling = false;
        GunScanUntil = 0;
        ClearDrive();
        ChargeSite = -1;
        ChargeWorkSince = double.NaN;
        GunVehicle = -1;
        HuntVehicle = 0;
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
        IgnoreFoesUntil = StallUntil = PreAimUntil = BreakOffAt = 0; // K3: nothing carries over a life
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
        Band = PostBand.None;
        PostDrift = false;
        PostFallBack = 0;
        PostShiftAt = default;
        PostShiftUntil = NextPostShiftAt = 0;
        PeekAt = default;
        PeekUntil = NextPeekAt = 0;
        PostNextDrawAt = 0;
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
        WayInSite = -1;
        HasWayIn = false;
        WayInLeg = false;
        WayInIndex = -1;
        WaySwitched = false;
        BackHold = false;
        BackNextDrawAt = 0;
        FunnelStandUntil = 0;
        Following = false;
        // Signature quirks: per-life quirk state; FavouriteRoam
        // and Lives survive the respawn. So do the moods (
        // World.Moods.cs) — a mood is the player's, not one life's — and
        // are cleared only on their own events; nothing here touches them.
        // Party membership and LoneWolf survive too: they are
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
