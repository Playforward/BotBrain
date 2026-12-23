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
    /// <summary>Going to, or standing at, a resupply point to refill its ammunition (World.Supply.cs).</summary>
    Resupply,
    /// <summary>Busy with a thing carried on foot: fetching it, bringing it home, going with or after whoever has it (World.HandCarry.cs).</summary>
    Carry,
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
    /// <summary>To one of its side's objectives the enemy is taking: where the action is (World.Pushes.cs).</summary>
    Flock,
    /// <summary>Its side is winning: right up to the losing side's spawn edge (World.Pushes.cs).</summary>
    SpawnPress,
    /// <summary>Where its own plan takes it next (World.Plans.cs).</summary>
    Plan,
    /// <summary>After the friend it goes about with (World.Company.cs).</summary>
    Company,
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
    /// <summary>How fast they were going up (+) or down, m/s, and whether they fall as things do (in the air, not on a ladder or a canopy).</summary>
    public float Rise;
    public bool Falls;
    public double SeenAt;
    /// <summary>
    /// While Noticing: continuous 0..1 detection progress updated each perception
    /// beat, per-sighting reaction jitter factor, and whether this is a
    /// re-acquisition from TrackState.Lost.
    /// </summary>
    public float Awareness, NoticeFactor, BestDifficulty;
    public bool Reacquiring;
    /// <summary>When the current unbroken stretch of being Visible began; firing waits on this.</summary>
    public double VisibleSince;
    public float Distance;
    public bool Touched;
    /// <summary>Lost behind opaque soft concealment while solid LOS stayed clear.</summary>
    public bool ConcealedLost;
}

/// <summary>What a skill wants the hands to do. The motor model decides how.</summary>
internal struct Intent
{
    public bool HasLook;
    public Vector3 LookPoint;
    /// <summary>How fast the look point is sweeping across the view, rad/s, for anticipation.</summary>
    public float LookYawRate;
    /// <summary>The same up and down, rad/s.</summary>
    public float LookPitchRate;
    public Vector2 Move;
    public float Speed;
    public bool Fire, Sprint, Reload, Interact, UseItem;
    public bool Aim, Crouch, Prone, Jump, Melee, SwapWeapon;
    /// <summary>Traversal presses: over low cover, onto a ladder.</summary>
    public bool Vault, Climb;
    /// <summary>The buttons of the game's special moves pressed this tick (World.Moves.cs), as they go on the wire.</summary>
    public uint Special;
}

internal sealed class Agent(int slot, byte team, Persona persona)
{
    public readonly int Slot = slot;
    public readonly byte Team = team;
    public readonly Persona P = persona;
    /// <summary>Ladders, vaults, swimming and the canopy (World.Traversal.cs).</summary>
    public readonly TraversalMind Traversal = new();
    /// <summary>The game's special moves (World.Moves.cs).</summary>
    public readonly MoveMind Moves = new();
    /// <summary>The middle of the target's body above its floor, as the hands follow it (World.Posture.cs).</summary>
    public float AimPosture;
    public uint AimPostureEntity;
    public double AimPostureAt;
    public Rng PersonaRng = new(persona.Seed ^ 0x5157A1E5UL);
    public Rng SimRng = new(persona.Seed ^ 0xA5A5A5A5UL);
    /// <summary>How many draws the 2026-12-10 habits (pushes, flocking, resupply, spawn choice) have made: a keyed hash, not a third stream (World.HabitFloat), so no older draw moves.</summary>
    public int HabitDraws;

    // The four individuality layers (World.Session.cs,
    // World.Agendas.cs, World.Tells.cs). Draws go through World.IndivFloat, a
    // keyed hash of its own, so no older stream moves.
    public int IndivDraws;
    /// <summary>Whether the individuality layers were drawn for it (off: every layer neutral).</summary>
    public bool Individual;
    /// <summary>Layer 2: how it feels tonight, and how far into its night it is.</summary>
    public SessionCondition Session;
    public int SessionMatches;
    public float SessionAgeMin;
    /// <summary>Tired: extra seconds before it notices something new (drawn at seating).</summary>
    public float TiredReaction;
    public double DistractedUntil, NextDistractedAt;
    public float DistractedYaw;
    /// <summary>Why it is standing still right now, for the inspector ("distracted pause", "checking the scoreboard"); null when nothing.</summary>
    public string? SessionNote;
    /// <summary>Layer 3: what it wants this match.</summary>
    public MatchAgenda Agenda;
    public GrindFocus Grind;
    /// <summary>The weapon tag a <see cref="GrindFocus.Weapon"/> grind is for (or launcher/frag/mines for explosives), and the award picked.</summary>
    public string? GrindTag, GrindAward;
    /// <summary>Matches played on this map, as the game said (LOADOUT_STATE map_matches); null until it does.</summary>
    public int? MapMatches;
    public int GrudgeLivesLeft;
    public uint GrudgeEntity;
    public CollapseResponse Collapse;
    public string? AgendaNote;
    /// <summary>Layer 1: its hands on the pad, and how well it knows this map (0..1).</summary>
    public AimHandStyle Hand;
    /// <summary>Feelings (World.Feelings.cs): three levels, 0 to 1, as of <see cref="FeltAt"/>; how it takes things; and the step they move it by now (-1 back, 1 forward).</summary>
    public float Anger, Fear, Pride;
    /// <summary>Its own way on a far walk, and its place at the line before its objective (World.Routes.cs).</summary>
    public readonly List<Vector3> OwnWay = [];
    public System.Threading.Tasks.Task<List<Vector3>?>? OwnWayJob;
    public uint OwnWayJobTick;
    public int OwnWayIndex, OwnWayLosses, LineSite = -1;
    public Vector2 OwnWayTo, LinePlace, LineBy;
    public float LinePlaceZ, FirstLineSpent;
    public double OwnWayRetryAt, OwnWayThinkAt, LinePlaceUntil, LineSeenAt;
    public bool AtLine, LineArrived, FirstLineDone;
    public double FeltAt, OwnWanderAt, ErrandUntil, ErrandThinkAt;
    public World.Temperament Temper;
    public int FeltShift;
    /// <summary>What it is like beyond the persona's own traits (Character.cs), and the plan it is on (World.Plans.cs).</summary>
    public Character Char;
    public PlanKind Plan, LastPlan;
    public double PlanUntil, PlanThinkAt, PlanLegAt, PlanSeenAt;
    public int PlanSite = -1, PlanDeaths, PlanLegs;
    public uint PlanEntity;
    public Vector2 PlanPoint, KilledFrom;
    public float PlanZ, KilledFromZ;
    public string? PlanNote;
    /// <summary>The enemy it last hit, in a match won by kills (World.Race.cs).</summary>
    public uint WoundedEntity;
    public double WoundedAt = double.NegativeInfinity;
    /// <summary>The carried thing it is busy with, and where that takes it (World.HandCarry.cs).</summary>
    public int CarryIndex = -1;
    public Vector2 CarryPoint;
    public double CarryRestUntil;
    /// <summary>On a walk round its objective, or at the end of one (World.Plans.cs TryPatrol).</summary>
    public bool Patrolling;
    public double PatrolRestUntil;
    /// <summary>How it fights the enemy it is on now (World.FightStyles.cs).</summary>
    public FightStyle Style;
    public uint StyleEntity;
    public double StyleSince, StyleUntil, StyleFlipAt, StyleTurnAt;
    public int StyleSide;
    public bool StyleBack, StyleHurt;
    public float Familiarity;
    public LeaderCadence Cadence;
    /// <summary>The aim's judging error multiplier this tick (session, panic); exactly 1 when nothing applies.</summary>
    public float AimNoiseMult = 1f;
    /// <summary>The left-stick aimer's strafe weave: which way, and until when (HumanMotor).</summary>
    public float WeaveSign;
    /// <summary>The overflicker's latched aim point past the target, radians of yaw (0 when none).</summary>
    public float FlickPast;
    /// <summary>The share of the game's top turn the hand may use this plan: its sensitivity, or a whip's (0 before the first plan).</summary>
    public float WhipSens;
    public double WeaveUntil;
    /// <summary>Layer 4 tells: a panic spray, a startle double-take, a rubberneck glance, an aim-button fidget, a newbie's orienting beat.</summary>
    public double PanicUntil;
    public double StartleUntil, NextStartleAt, StartleCheckAt;
    public Vector3 StartlePoint;
    public uint StartleEntity;
    /// <summary>Friendly fire (World.FriendlyFire.cs): when the line of fire is next looked at, whether a teammate is in it, whether this bot fires through anyway, and when a startle's reflex shot goes.</summary>
    public double MateCheckAt, StartleShotAt = -1;
    public bool MateBlocked, FireThrough;
    public double RubberneckUntil;
    public Vector3 RubberneckPoint;
    public double FidgetUntil, NextFidgetAt;
    public double OrientUntil;
    public int OrientSite = -1;
    /// <summary>In a 3–6 player clan stack (World.Parties.cs).</summary>
    public bool ClanStack;

    public PerceptionState Perception = new();
    public CombatState Combat = new();
    public NavState Nav = new();
    public ObjectiveState Objectives = new();
    public AgentVehicleState Vehicle = new();
    public SocialState Social = new();
    public MotorState Motor = new();
    public AgentBias Bias;
    public SocialBias SocialBias = SocialBias.Identity;
    public GazeSource LastGazeSource;
    public MoveSource LastMoveSource;

    // Body state, from OBSERVE.
    public uint EntityId;
    public int EntityIndex = -1;
    public bool Alive;
    public int Ammo, Reserve;
    /// <summary>The most reserve it has carried on the primary this life: what "full" is (World.Supply.cs).</summary>
    public int ReserveFull;
    /// <summary>When the gun in its hands last read no rounds at all (magazine and reserve); NaN while it has some (World.Supply.cs).</summary>
    public double DryAt = double.NaN;
    /// <summary>The sidearm has been seen with no rounds at all this life, so swapping to it is no way out (World.Supply.cs).</summary>
    public bool SidearmDry;

    public Tier Tier = Tier.Full;
    public double TierHoldUntil;

    // Goal.
    public Goal Goal;
    public int TargetTrack = -1;
    public uint TargetEntity;
    public bool NeedsDecision = true;
    /// <summary>The last decision, for the live inspector: when, which rule settled it, and the options' scores when weighed.</summary>
    public double DecidedAt;
    public string Why = "";
    public readonly Goal[] ScoreGoals = new Goal[9];
    public readonly float[] Scores = new float[9];
    public byte ScoreCount;
    public int Zone = -1;
    public int RoamTarget = -1;

    // Hunting a place (see World.Roaming.cs).
    public HuntReason Hunt;
    public Vector2 HuntPoint, HuntVia;
    public float HuntZ, HuntViaZ;
    public bool HasHuntVia;
    public double HuntStarted, HuntUntil;
    public double ArsNextAt, HuntArsUntil;
    public Vector2 ArsPoint;
    public uint HuntVehicle;
    public double NextVehicleHuntAt;

    // Camping (see World.Camping.cs).
    public int CampSpot = -1, CampAvoid = -1;
    public bool AtCamp, CampStaySet;
    public double CampUntil, CampLookUntil, CampCooldownUntil, CampAvoidUntil;
    public float CampWatch, CampLook;
    public double CampSawAt;
    public bool CampReLooked;

    // Getting ready after a spawn (World.Roaming.cs).
    public double SpawnReadyUntil;
    public float SpawnBeat, SpawnLastZ, SpawnYaw, SpawnLookYaw, SpawnLookPitch;
    public int FallingUpdates;
    public double SpawnLookUntil, SpawnBeatUntil;
    public ulong LifeNoiseSeed;
    public float LifeNoiseSigma;

    // Signature quirks. FavouriteRoam and Lives survive a respawn.
    public int Lives;
    public int FavouriteRoam = -1;
    public double NextQuirkLookBackAt, QuirkLookBackUntil;
    public float WallSide;
    public bool ZigOpen;
    public double WanderSampleAt;
    public float ZigPhase;
    public double NextPrefireAt, PrefireUntil;
    public bool GazerPause;
    public double GazerUntil, GazerTurnUntil;
    public float GazerYaw, GazerTurnYaw;
    public double NextGazerAt;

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
    public double JobAt = double.NegativeInfinity;
    public double RepairWorkAt = double.NegativeInfinity;
    public int RepairWatchSite = -1;
    public float RepairWatchHealth;
    public double RepairWatchAt;
    public uint NoRouteEntity;
    public int NoRouteSite = -1;
    public double NoRouteUntil;
    /// <summary>
    /// Repair sites it found no way to (2026-12-21, World.Gear.cs NoteRepairNoRoute): a few at once,
    /// each with when it may be tried again and how many times running it had no route, so the wait
    /// grows (10, 30, 90 s). The single <see cref="NoRouteSite"/> slot let a bot alternate between
    /// two unreachable vehicles every 10 s (about 3,600 repair trips a match on Panama and Baku).
    /// </summary>
    public readonly int[] RepairNoRouteSite = [-1, -1, -1, -1];
    public readonly double[] RepairNoRouteUntil = new double[4];
    public readonly byte[] RepairNoRouteStrikes = new byte[4];
    /// <summary>The stand worked out for repairing a vehicle (World.Armour.cs VehicleStand): which vehicle, where it stood then, and the spot, kept while the vehicle stays put so the route is not searched anew at every step.</summary>
    public uint RepairStandFor;
    public Vector2 RepairStandFrom, RepairStand;
    public float RepairStandZ;
    public bool RepairStandOk;

    /// <summary>A downed enemy it is finishing off (World.Finishing.cs), 0 none, and when it gives up on it.</summary>
    public uint FinishEntity;
    public double FinishUntil;
    /// <summary>When it next looks for a downed enemy worth finishing (a scan of everyone, so not every decision).</summary>
    public double NextFinishLookAt;
    /// <summary>A teammate's grenade or smoke went into the objective it attacks: it pushes in until then (World.Pushes.cs).</summary>
    public double PushCueUntil;
    /// <summary>Stick-interact threat glance, side-skirmish bypass suppression, and cover-the-planter flag.</summary>
    public Vector3 StickThreatPoint;
    public double StickThreatUntil;
    public uint BypassFireEntity;
    public Vector3 BypassFirePoint;
    public double BypassFireUntil;
    public bool CoveringPlanter;
    /// <summary>Drawn to one of its side's objectives under attack (World.Pushes.cs): which (index into the sites, -1 none) and until when.</summary>
    public int FlockSite = -1;
    public double FlockUntil;
    /// <summary>Going to a resupply point (World.Supply.cs): its entity (0 none), when it arrived (NaN not yet), when it next weighs going.</summary>
    public uint SupplyEntity;
    public double SupplyAtSince = double.NaN, NextSupplyThinkAt;
    /// <summary>Recent deaths soon after a spawn, by where it spawned (World.SpawnChoice.cs): the spawn position and when.</summary>
    public readonly List<(System.Numerics.Vector2 At, double When)> SpawnDeaths = [];
    /// <summary>Where it spawned this life (for <see cref="SpawnDeaths"/>; the time is <see cref="SpawnedAt"/>), and whether it is known.</summary>
    public System.Numerics.Vector2 SpawnPoint;
    public bool HasSpawnPoint;
    /// <summary>When it next lays an anti-vehicle mine on a route enemy vehicles use (World.Gear.Throw.cs).</summary>
    public double NextTrailMineAt;
    /// <summary>When it next weighs pushing up to the enemy's spawn (World.Pushes.cs).</summary>
    public double NextPressThinkAt;
    /// <summary>Keyed draw counter for match-lifecycle decisions (World.Lifecycle.cs).</summary>
    public int LifecycleDraws;
    /// <summary>Enemy-flow awareness &amp; smart sweep state (World.Flow.cs, World.Camping.cs, World.Objectives.cs).</summary>
    public double LastRearThreatAt = double.NegativeInfinity, RubberneckNextAt;
    public bool WatchingHotLane;
    public int OverwatchKills;
    public bool OverwatchHit;
    public double OverwatchRescoreAt;
    public float OverwatchLastBearing;
    public int NoRouteObjectiveSite = -1;
    public double NoRouteObjectiveUntil;
    /// <summary>
    /// Route search backoff (World.Roaming.cs RouteTo, 2026-12-21): the last leg a search failed
    /// for, from where, until when it is not searched again, and how many searches in a row have
    /// failed (any leg). Three in a row from about the same spot reads as a bot with no way off
    /// it (a scrap of floor, under the map): it searches nothing until it moves or the wait ends.
    /// </summary>
    public Vector2 RouteFailLeg;
    public Vector3 RouteFailFeet;
    public double RouteFailUntil;
    public int RouteFailStreak;
    /// <summary>Keyed draw counter for flow smart-sweep and quirk look-back glances (World.Flow.cs).</summary>
    public int FlowDraws;
    /// <summary>Non-verbal callout &amp; ping state (World.Callouts.cs): keyed draw counter, cooldowns, active claimed request/mark, and pickup pauses.</summary>
    public int CalloutDraws;
    public double NextCalloutAt, NextCalloutThinkAt, LastThanksSentAt;
    public bool DownedCalloutSent;
    public double DownedCalloutAt = double.NaN;
    public byte LastObservedHealth = 255;
    public uint PendingThanksTarget;
    public double PendingThanksAt = double.NaN;
    public int ClaimedCalloutId;
    public double CalloutReadyAt, CalloutGlanceAt, CalloutGlanceUntil;
    public Vector3 CalloutGlancePoint;
    public double CalloutMarkUntil;
    public CalloutKind CalloutMarkKind;
    public Vector2 CalloutMarkPoint;
    public float CalloutMarkZ;
    public uint PickupCallerEntity;
    public double PickupPauseUntil, PickupPauseCooldownUntil;
    public string? CalloutNote;

    // ---- Zero-overhead ref forwarding properties into components ----

    // PerceptionState
    public Track[] Tracks => Perception.Tracks;
    public ref double NextFootstepAt => ref Perception.NextFootstepAt;
    public ref Vector3 HeardPoint => ref Perception.HeardPoint;
    public ref double HeardAt => ref Perception.HeardAt;
    public ref Vector3 ThreatPoint => ref Perception.ThreatPoint;
    public ref double ThreatLookFrom => ref Perception.ThreatLookFrom;
    public ref double ThreatLookUntil => ref Perception.ThreatLookUntil;
    public ref double NextHearAt => ref Perception.NextHearAt;
    public ref Vector3 PreAimPoint => ref Perception.PreAimPoint;
    public ref double PreAimUntil => ref Perception.PreAimUntil;
    public ref double NextPreAimAt => ref Perception.NextPreAimAt;

    // CombatState
    public ref Vector2 AimBias => ref Combat.AimBias;
    public SteadyState Steady;
    public ref uint AimBiasEntity => ref Combat.AimBiasEntity;
    public ref double AimBiasAt => ref Combat.AimBiasAt;
    public ref float Overshoot => ref Combat.Overshoot;
    public ref float LagYawRate => ref Combat.LagYawRate;
    public ref float LagPitchRate => ref Combat.LagPitchRate;
    public ref double OvershootCrossedAt => ref Combat.OvershootCrossedAt;
    public ref double LagAt => ref Combat.LagAt;
    public ref double BurstEnd => ref Combat.BurstEnd;
    public ref double PauseUntil => ref Combat.PauseUntil;
    public ref float StrafeDirection => ref Combat.StrafeDirection;
    public ref double StrafeUntil => ref Combat.StrafeUntil;
    public ref float Suppression => ref Combat.Suppression;
    public ref float CoverDrive => ref Combat.CoverDrive;
    public ref double SuppressionAt => ref Combat.SuppressionAt;
    public ref bool HasCover => ref Combat.HasCover;
    public ref Vector3 CoverPoint => ref Combat.CoverPoint;
    public ref double CoverMinUntil => ref Combat.CoverMinUntil;
    public ref double CoverUntil => ref Combat.CoverUntil;
    public ref double CoverSearchAt => ref Combat.CoverSearchAt;
    public ref uint CoverShooter => ref Combat.CoverShooter;
    public ref Vector3 CoverPeekPoint => ref Combat.CoverPeekPoint;
    public ref int CoverPeeksLeft => ref Combat.CoverPeeksLeft;
    public ref bool CoverPeeking => ref Combat.CoverPeeking;
    public ref bool CoverPeekExtended => ref Combat.CoverPeekExtended;
    public ref bool CoverRunFacing => ref Combat.CoverRunFacing;
    public ref double CoverPhaseUntil => ref Combat.CoverPhaseUntil;
    public ref double CoverExposedCheckAt => ref Combat.CoverExposedCheckAt;
    public ref double ShotAtAt => ref Combat.ShotAtAt;
    public ref double PostKillUntil => ref Combat.PostKillUntil;
    public ref double BreakOffAt => ref Combat.BreakOffAt;
    public ref uint LastAttacker => ref Combat.LastAttacker;
    public ref double LastAttackedAt => ref Combat.LastAttackedAt;
    public ref uint FiredOnBy => ref Combat.FiredOnBy;
    public ref double FiredOnAt => ref Combat.FiredOnAt;
    public ref double NumbUntil => ref Combat.NumbUntil;
    public ref float RecoilKickPitch => ref Combat.RecoilKickPitch;
    public ref float RecoilKickYaw => ref Combat.RecoilKickYaw;
    public ref float RecoilRecoverS => ref Combat.RecoilRecoverS;
    public ref int RecoilShots => ref Combat.RecoilShots;
    public ref double RecoilLastShotAt => ref Combat.RecoilLastShotAt;
    public ref double JumpUntil => ref Combat.JumpUntil;
    public ref double NextJumpAt => ref Combat.NextJumpAt;
    public ref double MeleeUntil => ref Combat.MeleeUntil;
    public ref double NextMeleeAt => ref Combat.NextMeleeAt;
    public ref double SwapWeaponUntil => ref Combat.SwapWeaponUntil;
    public ref double NextSwapAt => ref Combat.NextSwapAt;
    public ref bool UsingSidearm => ref Combat.UsingSidearm;
    public ref double PostureHoldUntil => ref Combat.PostureHoldUntil;
    public ref byte CombatPosture => ref Combat.CombatPosture;
    public ref double DropShotUntil => ref Combat.DropShotUntil;
    public ref double NextDropShotAt => ref Combat.NextDropShotAt;
    public ref double JumpPeekCooldownUntil => ref Combat.JumpPeekCooldownUntil;
    public ref double WingmanWaitUntil => ref Combat.WingmanWaitUntil;
    public ref double NextWingmanWaitAt => ref Combat.NextWingmanWaitAt;
    public ref double SpawnHopNextAt => ref Combat.SpawnHopNextAt;
    public ref int SpawnHopsLeft => ref Combat.SpawnHopsLeft;
    public ref double CornerSuppressUntil => ref Combat.CornerSuppressUntil;
    public ref uint CornerSuppressEntity => ref Combat.CornerSuppressEntity;
    public ref double BushSuppressUntil => ref Combat.BushSuppressUntil;
    public ref uint BushSuppressEntity => ref Combat.BushSuppressEntity;
    public ref Vector3 BushSuppressPoint => ref Combat.BushSuppressPoint;
    public ref int BushSuppressBurstIdx => ref Combat.BushSuppressBurstIdx;

    // NavState
    public ref FlowField? Flow => ref Nav.Flow;
    public ref FlowField? HuntFlow => ref Nav.HuntFlow;
    public List<Vector3> Path => Nav.Path;
    public ref int PathIndex => ref Nav.PathIndex;
    public ref Vector2 PathGoal => ref Nav.PathGoal;
    public ref Vector2 Steer => ref Nav.Steer;
    public ref bool HasSteer => ref Nav.HasSteer;
    public ref double SteerRefreshAt => ref Nav.SteerRefreshAt;
    public ref Vector2 StuckReference => ref Nav.StuckReference;
    public ref double StuckCheckAt => ref Nav.StuckCheckAt;
    public ref double StuckSeenAt => ref Nav.StuckSeenAt;
    public ref int StuckRun => ref Nav.StuckRun;
    public ref double SidestepUntil => ref Nav.SidestepUntil;
    public ref float SidestepDirection => ref Nav.SidestepDirection;
    public ref float PaceDrift => ref Nav.PaceDrift;
    public ref float StepDrift => ref Nav.StepDrift;
    public ref double StepCheckAt => ref Nav.StepCheckAt;
    public ref Vector2 StepCheckDir => ref Nav.StepCheckDir;
    public ref bool StepCheckOpen => ref Nav.StepCheckOpen;
    public ref double StepFixUntil => ref Nav.StepFixUntil;
    public ref Vector2 StepFix => ref Nav.StepFix;
    public ref double NoWayDecideAt => ref Nav.NoWayDecideAt;
    public ref Vector2 WanderVec => ref Nav.WanderVec;
    public ref double WanderNextAt => ref Nav.WanderNextAt;
    public ref float PauseTravelled => ref Nav.PauseTravelled;
    public ref Vector2 SpacingBias => ref Nav.SpacingBias;
    public ref Vector2 Space => ref Nav.Space;
    public ref bool Tailgating => ref Nav.Tailgating;
    public ref bool Following => ref Nav.Following;
    public ref Vector2 HoldPoint => ref Nav.HoldPoint;
    public ref bool HasHoldPoint => ref Nav.HasHoldPoint;
    public ref double HoldUntil => ref Nav.HoldUntil;
    public ref bool CornerAhead => ref Nav.CornerAhead;
    public ref Vector2 CornerAt => ref Nav.CornerAt;
    public ref Vector2 CornerFar => ref Nav.CornerFar;
    public ref double NextLookBackAt => ref Nav.NextLookBackAt;
    public ref double LookBackUntil => ref Nav.LookBackUntil;
    public ref double SprintSince => ref Nav.SprintSince;
    public ref double SprintRestUntil => ref Nav.SprintRestUntil;
    public ref float LookBackYaw => ref Nav.LookBackYaw;
    public ref float SprintBurst => ref Nav.SprintBurst;
    public ref Vector2? LanesAt => ref Nav.LanesAt;
    public ref int OpenLanes => ref Nav.OpenLanes;
    public ref float CameFromYaw => ref Nav.CameFromYaw;
    public ref bool CameFromSet => ref Nav.CameFromSet;
    public ref Vector2 Drift => ref Nav.Drift;
    public ref double DriftNextAt => ref Nav.DriftNextAt;
    public ref float ScanYaw => ref Nav.ScanYaw;
    public ref double ScanUntil => ref Nav.ScanUntil;
    public ref float GazePitch => ref Nav.GazePitch;
    public ref float GlancePitch => ref Nav.GlancePitch;
    public ref float ScanPitch => ref Nav.ScanPitch;
    public ref float GlanceOffset => ref Nav.GlanceOffset;
    public ref double GlanceUntil => ref Nav.GlanceUntil;
    public ref double NextGlanceAt => ref Nav.NextGlanceAt;
    public ref double GazeAt => ref Nav.GazeAt;
    public ref bool GlanceHigh => ref Nav.GlanceHigh;
    public ref Vector3 GlancePoint => ref Nav.GlancePoint;
    public ref double RoamPauseUntil => ref Nav.RoamPauseUntil;

    // ObjectiveState
    public ref Role Role => ref Objectives.Role;
    public ref int Site => ref Objectives.Site;
    public ref double SiteReviewAt => ref Objectives.SiteReviewAt;
    public ref double SiteRecheckAt => ref Objectives.SiteRecheckAt;
    public ref bool Interacting => ref Objectives.Interacting;
    public ref double InteractSince => ref Objectives.InteractSince;
    public ref double InteractCooldownUntil => ref Objectives.InteractCooldownUntil;
    public ref Vector2 PostPoint => ref Objectives.PostPoint;
    public ref bool HasPost => ref Objectives.HasPost;
    public ref double PostUntil => ref Objectives.PostUntil;
    public ref float PostLook => ref Objectives.PostLook;
    public ref bool PostDeep => ref Objectives.PostDeep;
    public ref float PostZ => ref Objectives.PostZ;
    public ref double PostPathAt => ref Objectives.PostPathAt;
    public ref PostBand Band => ref Objectives.Band;
    public ref bool PostDrift => ref Objectives.PostDrift;
    public ref byte PostFallBack => ref Objectives.PostFallBack;
    public ref Vector2 PostShiftAt => ref Objectives.PostShiftAt;
    public ref double PostShiftUntil => ref Objectives.PostShiftUntil;
    public ref double NextPostShiftAt => ref Objectives.NextPostShiftAt;
    public ref Vector2 PeekAt => ref Objectives.PeekAt;
    public ref double PeekUntil => ref Objectives.PeekUntil;
    public ref double NextPeekAt => ref Objectives.NextPeekAt;
    public ref double PostNextDrawAt => ref Objectives.PostNextDrawAt;
    public ref double OverrunNextAt => ref Objectives.OverrunNextAt;
    public ref int WayInSite => ref Objectives.WayInSite;
    public ref bool HasWayIn => ref Objectives.HasWayIn;
    public ref Vector3 WayIn => ref Objectives.WayIn;
    public ref bool WayInLeg => ref Objectives.WayInLeg;
    public ref float WayInBearing => ref Objectives.WayInBearing;
    public ref int WayInIndex => ref Objectives.WayInIndex;
    public ref int KnownWaySite => ref Objectives.KnownWaySite;
    public ref int KnownWayIndex => ref Objectives.KnownWayIndex;
    public ref int LastWaySite => ref Objectives.LastWaySite;
    public ref float LastWayBearing => ref Objectives.LastWayBearing;
    public ref int WayDeaths => ref Objectives.WayDeaths;
    public ref int WayDeathsNeed => ref Objectives.WayDeathsNeed;
    public ref bool WaySwitched => ref Objectives.WaySwitched;
    public ref bool BackHold => ref Objectives.BackHold;
    public ref Vector2 BackPoint => ref Objectives.BackPoint;
    public ref float BackZ => ref Objectives.BackZ;
    public ref Vector3 BackLook => ref Objectives.BackLook;
    public ref double BackUntil => ref Objectives.BackUntil;
    public ref double BackNextDrawAt => ref Objectives.BackNextDrawAt;
    public ref double FunnelStandUntil => ref Objectives.FunnelStandUntil;
    public ref byte HoldDuty => ref Objectives.HoldDuty;
    public ref int HoldSite => ref Objectives.HoldSite;
    public ref double HoldReviewAt => ref Objectives.HoldReviewAt;
    public ref int HoldRouteFails => ref Objectives.HoldRouteFails;
    public ref int RepairSite => ref Objectives.RepairSite;
    public ref int ChargeSite => ref Objectives.ChargeSite;
    public ref bool ChargeDefuse => ref Objectives.ChargeDefuse;
    public ref double ChargeWorkSince => ref Objectives.ChargeWorkSince;
    /// <summary>On the way to a charge: where it has stood and since when, and the last tick it was on its way (World.Armour).</summary>
    public Vector2 ChargeStoodAt;
    public double ChargeStoodSince, ChargeTravelAt = double.NegativeInfinity;
    public ref double NextChargeThinkAt => ref Objectives.NextChargeThinkAt;

    // AgentVehicleState
    public ref ControlMode Mode => ref Vehicle.Mode;
    public ref int VehicleIndex => ref Vehicle.VehicleIndex;
    public ref int SeatIndex => ref Vehicle.SeatIndex;
    public ref float GunHeat => ref Vehicle.GunHeat;
    public ref bool GunLocked => ref Vehicle.GunLocked;
    public ref bool GunCooling => ref Vehicle.GunCooling;
    public ref uint MountVehicle => ref Vehicle.MountVehicle;
    public ref int MountSeat => ref Vehicle.MountSeat;
    public ref double MountSince => ref Vehicle.MountSince;
    public ref uint SeatVehicleId => ref Vehicle.SeatVehicleId;
    public ref Vector2 MountStand => ref Vehicle.MountStand;
    public ref float MountStandZ => ref Vehicle.MountStandZ;
    public ref double SeatAskedAt => ref Vehicle.SeatAskedAt;
    public ref double NextGunThinkAt => ref Vehicle.NextGunThinkAt;
    public ref bool HasSeatCommand => ref Vehicle.HasSeatCommand;
    public ref CommandRecord SeatCommandRecord => ref Vehicle.SeatCommandRecord;
    public ref double SeatedAt => ref Vehicle.SeatedAt;
    public ref double GunBusyAt => ref Vehicle.GunBusyAt;
    public ref double GunNearAt => ref Vehicle.GunNearAt;
    public ref uint LeftVehicle => ref Vehicle.LeftVehicle;
    public ref double LeftVehicleUntil => ref Vehicle.LeftVehicleUntil;
    public ref double RideMovingAt => ref Vehicle.RideMovingAt;
    public ref float RideBeat => ref Vehicle.RideBeat;
    public ref float GunScanYaw => ref Vehicle.GunScanYaw;
    public ref double GunScanUntil => ref Vehicle.GunScanUntil;
    public ref int GunVehicle => ref Vehicle.GunVehicle;
    public ref DrivePhase DrivePhase => ref Vehicle.DrivePhase;
    public List<Vector3> DrivePath => Vehicle.DrivePath;
    public ref int DrivePathIndex => ref Vehicle.DrivePathIndex;
    public ref int DriveSite => ref Vehicle.DriveSite;
    public ref Vector3 DrivePark => ref Vehicle.DrivePark;
    public ref bool HasDrivePark => ref Vehicle.HasDrivePark;
    public ref double DriveBoardUntil => ref Vehicle.DriveBoardUntil;
    public ref double DriveParkedAt => ref Vehicle.DriveParkedAt;
    public ref double DrivePlannedAt => ref Vehicle.DrivePlannedAt;
    public ref double DriveStuckSince => ref Vehicle.DriveStuckSince;
    public ref bool DriveTurning => ref Vehicle.DriveTurning;
    public ref double DriveReverseUntil => ref Vehicle.DriveReverseUntil;
    public ref double DriveWaitSince => ref Vehicle.DriveWaitSince;
    public ref float DriveBest => ref Vehicle.DriveBest;
    public ref double DriveBestAt => ref Vehicle.DriveBestAt;
    public ref int DrivePassSide => ref Vehicle.DrivePassSide;
    public ref int DriveStucks => ref Vehicle.DriveStucks;
    public ref double DriveStuckAt => ref Vehicle.DriveStuckAt;
    public ref float DriveStuckLeft => ref Vehicle.DriveStuckLeft;
    public ref Vector2 DriveStick => ref Vehicle.DriveStick;
    public ref bool WheelDecided => ref Vehicle.WheelDecided;
    public ref System.Threading.Tasks.Task<DrivePlan?>? DriveJob => ref Vehicle.DriveJob;
    public ref uint DriveJobTick => ref Vehicle.DriveJobTick;
    public ref long DriveJobStartedAt => ref Vehicle.DriveJobStartedAt;
    public ref bool DriveJobReroute => ref Vehicle.DriveJobReroute;
    public ref int DriveJobOverlayVersion => ref Vehicle.DriveJobOverlayVersion;
    public ref bool DriveNeedsReroute => ref Vehicle.DriveNeedsReroute;
    public ref bool DriveNoPlan => ref Vehicle.DriveNoPlan;
    public ref bool DriveBuddyWaitExtended => ref Vehicle.DriveBuddyWaitExtended;

    // SocialState
    public ref int Squad => ref Social.Squad;
    public ref int Party => ref Social.Party;
    public ref bool LoneWolf => ref Social.LoneWolf;
    public ref string? ClanTag => ref Social.ClanTag;
    public ref Vector2 CompanyDrift => ref Social.CompanyDrift;
    public ref double RegroupUntil => ref Social.RegroupUntil;
    public ref bool VengeancePending => ref Social.VengeancePending;
    public ref Vector2 VengeancePoint => ref Social.VengeancePoint;
    public ref float VengeanceZ => ref Social.VengeanceZ;
    public ref uint RevengeEntity => ref Social.RevengeEntity;
    public ref uint VengeanceEntity => ref Social.VengeanceEntity;
    public ref bool RevengePending => ref Social.RevengePending;
    public ref Vector2 RevengePoint => ref Social.RevengePoint;
    public ref float RevengeZ => ref Social.RevengeZ;
    public ref int Rank => ref Social.Rank;
    public ref double LeadThinkAt => ref Social.LeadThinkAt;
    public ref double TagThinkAt => ref Social.TagThinkAt;
    public ref double ScanThinkAt => ref Social.ScanThinkAt;
    public ref double StrikeThinkAt => ref Social.StrikeThinkAt;
    public ref int StrikeAsked => ref Social.StrikeAsked;
    public ref double StrikeAskedAt => ref Social.StrikeAskedAt;
    public ref double StrikeShutUntil => ref Social.StrikeShutUntil;
    public ref Vector2 StrikeAskedPoint => ref Social.StrikeAskedPoint;
    public ref Vector2 StrikeShutPoint => ref Social.StrikeShutPoint;
    public ref double StrategicThinkAt => ref Social.StrategicThinkAt;
    public ref double[] AbilityReadyAt => ref Social.AbilityReadyAt;
    public ref double OrderWeighedAt => ref Social.OrderWeighedAt;
    public ref bool HeedsOrder => ref Social.HeedsOrder;
    public ref Vector2 StrikeFrom => ref Social.StrikeFrom;
    public ref float StrikeRadius => ref Social.StrikeRadius;
    public ref double StrikeUntil => ref Social.StrikeUntil;
    public World.RelationEdge[] Edges => Social.Edges;
    public ref int EdgeCount => ref Social.EdgeCount;
    public double[] EdgeRecordedAt => Social.EdgeRecordedAt;
    public ref int EdgeRecordIndex => ref Social.EdgeRecordIndex;
    public (uint Entity, double At)[] RecentDamage => Social.RecentDamage;
    public ref int RecentDamageIndex => ref Social.RecentDamageIndex;
    public ref Mood Mood => ref Social.Mood;
    public ref double MoodStarted => ref Social.MoodStarted;
    public ref double MoodUntil => ref Social.MoodUntil;
    public ref float MoodStrength => ref Social.MoodStrength;
    public ref double SpawnedAt => ref Social.SpawnedAt;
    // Going about with friends (World.Company.cs).
    public ref double CompanyNextAt => ref Social.CompanyNextAt;
    public ref Vector2 CompanySeenAt => ref Social.CompanySeenAt;
    public ref Vector2 SpawnPickAt => ref Social.SpawnPickAt;
    public ref double SpawnPickedAt => ref Social.SpawnPickedAt;
    public ref bool CompanyEases => ref Social.CompanyEases;
    public ref double CompanyWaitUntil => ref Social.CompanyWaitUntil;
    public ref double CompanyWaitNextAt => ref Social.CompanyWaitNextAt;
    public ref double QuietSince => ref Social.QuietSince;
    public ref double LastKillAt => ref Social.LastKillAt;
    public ref double MoodDeath1At => ref Social.MoodDeath1At;
    public ref double MoodDeath2At => ref Social.MoodDeath2At;
    public ref double MoodDeath3At => ref Social.MoodDeath3At;
    public ref int KillStreak => ref Social.KillStreak;
    public ref int FastDeaths => ref Social.FastDeaths;
    public ref int LifeKills => ref Social.LifeKills;
    public ref int SulkyKillsToBreak => ref Social.SulkyKillsToBreak;
    public ref int BoredRollStep => ref Social.BoredRollStep;
    public ref GestureKind Gesture => ref Social.Gesture;
    public ref uint GestureTarget => ref Social.GestureTarget;
    public ref Vector3 GesturePoint => ref Social.GesturePoint;
    public ref double GestureStartedAt => ref Social.GestureStartedAt;
    public ref double GestureUntil => ref Social.GestureUntil;
    public ref bool GestureShootGround => ref Social.GestureShootGround;
    public ref uint TagAlongHuman => ref Social.TagAlongHuman;
    public ref double TagAlongUntil => ref Social.TagAlongUntil;
    public ref uint WatchHumanEntity => ref Social.WatchHumanEntity;
    public ref bool WatchHumanWasCrouched => ref Social.WatchHumanWasCrouched;
    public ref double LastRepairBondAt => ref Social.LastRepairBondAt;
    public ref double LastCrewBondAt => ref Social.LastCrewBondAt;
    public ref uint NemesisCounterEntity => ref Social.NemesisCounterEntity;
    public ref int NemesisLongRangeKills => ref Social.NemesisLongRangeKills;
    public ref int NemesisVehicleKills => ref Social.NemesisVehicleKills;
    public ref string AccountId => ref Social.AccountId;
    public ref int? CliqueId => ref Social.CliqueId;
    public ref int MatchKills => ref Social.MatchKills;
    public ref int MatchDeaths => ref Social.MatchDeaths;
    public ref int MatchAssists => ref Social.MatchAssists;
    public ref int MatchRevives => ref Social.MatchRevives;
    public ref int MatchObjectives => ref Social.MatchObjectives;
    public ref int RageQuitDeaths => ref Social.RageQuitDeaths;
    public ref double LastKillOrStartAt => ref Social.LastKillOrStartAt;
    public HashSet<uint> SeededEntities => Social.SeededEntities;
    public ref int WatchHumanCrouchToggles => ref Social.WatchHumanCrouchToggles;
    public ref double WatchHumanWindowStart => ref Social.WatchHumanWindowStart;
    public ref double NextHumanScanAt => ref Social.NextHumanScanAt;
    public ref double LastMirrorEchoAt => ref Social.LastMirrorEchoAt;
    public ref uint LastReviverEntity => ref Social.LastReviverEntity;
    public World.PlaceNote[] DeathNotes => Social.DeathNotes;
    public ref int DeathNoteCount => ref Social.DeathNoteCount;
    public World.PlaceNote[] GoodNotes => Social.GoodNotes;
    public ref int GoodNoteCount => ref Social.GoodNoteCount;
    public ref double ReloadIntentAt => ref Social.ReloadIntentAt;
    public ref double ReloadWaryUntil => ref Social.ReloadWaryUntil;

    // MotorState
    public ref Vector2 LookStick => ref Motor.LookStick;
    public ref Vector2 LookVelocity => ref Motor.LookVelocity;
    public ref Vector2 LookTarget => ref Motor.LookTarget;
    public ref Vector2 MoveStick => ref Motor.MoveStick;
    public ref float PushCap => ref Motor.PushCap;
    public ref double PushHoldUntil => ref Motor.PushHoldUntil;
    public ref double NextPlanAt => ref Motor.NextPlanAt;
    public ref bool FireWanted => ref Motor.FireWanted;
    public ref bool FireHeld => ref Motor.FireHeld;
    public ref double FireChangeAt => ref Motor.FireChangeAt;
    public ref bool SentNeutral => ref Motor.SentNeutral;
    public ref ActRecord Sent => ref Motor.Sent;

    /// <summary>Forgets the drive (World.Driving.cs): out of the seat, or dead.</summary>
    public void ClearDrive() => Vehicle.ClearDrive();

    public void ResetForSpawn()
    {
        Perception.ResetForSpawn();
        Combat.ResetForSpawn();
        Nav.ResetForSpawn();
        Objectives.ResetForSpawn();
        Vehicle.ResetForSpawn();
        Social.ResetForSpawn();
        Motor.ResetForSpawn();

        Goal = Goal.None;
        TargetTrack = -1;
        NeedsDecision = true;
        Hunt = HuntReason.None;
        HuntArsUntil = 0;
        HasHuntVia = false;
        HuntVehicle = 0;
        Patrolling = false;
        StyleEntity = 0;
        PlanLegAt = 0;
        Bias = default;
        Moves.Reset();
        OwnWay.Clear();
        OwnWayJob = null;
        OwnWayIndex = OwnWayLosses = 0;
        OwnWayRetryAt = OwnWayThinkAt = LinePlaceUntil = 0;
        AtLine = LineArrived = false;
        LineSite = -1;
        LastGazeSource = GazeSource.None;
        LastMoveSource = MoveSource.None;

        NextQuirkLookBackAt = QuirkLookBackUntil = 0;
        WallSide = ZigPhase = 0;
        ZigOpen = false;
        WanderSampleAt = 0;
        NextPrefireAt = PrefireUntil = 0;
        GazerPause = false;
        GazerUntil = GazerTurnUntil = 0;
        GazerYaw = GazerTurnYaw = 0;
        NextGazerAt = 0;
        FinishEntity = 0;
        FinishUntil = NextFinishLookAt = 0;
        PushCueUntil = 0;
        StickThreatPoint = default;
        StickThreatUntil = 0;
        BypassFireEntity = 0;
        BypassFirePoint = default;
        BypassFireUntil = 0;
        CoveringPlanter = false;
        FlockSite = -1;
        FlockUntil = 0;
        SupplyEntity = 0;
        ReserveFull = 0;
        DryAt = double.NaN;
        SidearmDry = false;
        SupplyAtSince = double.NaN;
        NextSupplyThinkAt = 0;
        DistractedUntil = 0;
        SessionNote = null;
        PanicUntil = StartleUntil = RubberneckUntil = FidgetUntil = OrientUntil = 0;
        StartleEntity = 0;
        MateCheckAt = 0;
        StartleShotAt = -1;
        MateBlocked = FireThrough = false;
        AimNoiseMult = 1f;
        LastRearThreatAt = double.NegativeInfinity;
        RubberneckNextAt = 0;
        WatchingHotLane = false;
        OverwatchKills = 0;
        OverwatchHit = false;
        OverwatchRescoreAt = 0;
        OverwatchLastBearing = 0;
        NoRouteObjectiveSite = -1;
        NoRouteObjectiveUntil = 0;
        RouteFailUntil = 0;
        RouteFailStreak = 0;
        FlowDraws = 0;
        FlickPast = 0;
        DownedCalloutSent = false;
        DownedCalloutAt = double.NaN;
        LastObservedHealth = 255;
        PendingThanksTarget = 0;
        PendingThanksAt = double.NaN;
        ClaimedCalloutId = 0;
        CalloutGlanceAt = CalloutGlanceUntil = 0;
        CalloutMarkUntil = 0;
        CalloutMarkKind = default;
        CalloutMarkPoint = default;
        CalloutMarkZ = 0;
        PickupCallerEntity = 0;
        PickupPauseUntil = 0;
        CalloutNote = null;
    }
}
