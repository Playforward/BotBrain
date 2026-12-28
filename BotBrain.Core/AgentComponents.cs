using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal struct PerceptionState
{
    public readonly Track[] Tracks = new Track[MaxTracks];
    public double NextFootstepAt;
    public Vector3 HeardPoint;
    public double HeardAt;
    public Vector3 ThreatPoint;
    public double ThreatLookFrom;
    public double ThreatLookUntil;
    public double NextHearAt;
    public Vector3 PreAimPoint;
    public double PreAimUntil;
    public double NextPreAimAt;

    /// <summary>Enemy-flow awareness &amp; smart sweep state (ShooterModule.Flow.cs, ShooterModule.Camping.cs, ShooterModule.Objectives.cs).</summary>
    public double LastRearThreatAt = double.NegativeInfinity;
    public bool WatchingHotLane;

    public PerceptionState() { }

    public void ResetForSpawn()
    {
        Array.Clear(Tracks);
        ThreatLookUntil = 0;
        PreAimUntil = 0;
        LastRearThreatAt = double.NegativeInfinity;
        WatchingHotLane = false;
    }
}

internal struct CombatState
{
    public Vector2 AimBias;
    public uint AimBiasEntity;
    public double AimBiasAt;
    public float Overshoot;
    public float LagYawRate;
    public float LagPitchRate;
    public double OvershootCrossedAt;
    public double LagAt;
    public double BurstEnd;
    public double PauseUntil;
    public float StrafeDirection;
    public double StrafeUntil;
    public float Suppression;
    public float CoverDrive;
    public double SuppressionAt;
    public bool HasCover;
    public Vector3 CoverPoint;
    public double CoverMinUntil;
    public double CoverUntil;
    public double CoverSearchAt;
    public uint CoverShooter;
    public Vector3 CoverPeekPoint;
    public int CoverPeeksLeft;
    public bool CoverPeeking;
    public bool CoverPeekExtended;
    public bool CoverRunFacing;
    public double CoverPhaseUntil;
    public double CoverExposedCheckAt;
    public double ShotAtAt;
    public double PostKillUntil;
    public double BreakOffAt;
    public uint LastAttacker;
    public double LastAttackedAt;
    /// <summary>Whose fire, a hit or a near miss, last told it where to look, and when (PerceptionSystem.UnderFire.cs).</summary>
    public uint FiredOnBy;
    public double FiredOnAt;
    public double NumbUntil;

    // Recoil feedback, optional FPS verbs, and 7 combat/movement signatures.
    public float RecoilKickPitch, RecoilKickYaw, RecoilRecoverS;
    public int RecoilShots;
    public double RecoilLastShotAt;
    public double JumpUntil, NextJumpAt;
    public double MeleeUntil, NextMeleeAt;
    public double SwapWeaponUntil, NextSwapAt;
    public bool UsingSidearm;
    public double PostureHoldUntil;
    public byte CombatPosture;
    public double DropShotUntil, NextDropShotAt;
    public double JumpPeekCooldownUntil;
    public double WingmanWaitUntil, NextWingmanWaitAt;
    public double SpawnHopNextAt;
    public int SpawnHopsLeft;
    public double CornerSuppressUntil;
    public uint CornerSuppressEntity;
    public double BushSuppressUntil;
    public uint BushSuppressEntity;
    public Vector3 BushSuppressPoint;
    public int BushSuppressBurstIdx;

    /// <summary>The enemy it last hit, in a match won by kills (ShooterModule.Race.cs).</summary>
    public uint WoundedEntity;
    public double WoundedAt = double.NegativeInfinity;
    /// <summary>Friendly fire (ShooterModule.FriendlyFire.cs): when the line of fire is next looked at, whether a teammate is in it, whether this bot fires through anyway, and when a startle's reflex shot goes.</summary>
    public double MateCheckAt;
    public bool MateBlocked;
    public bool FireThrough;
    /// <summary>A downed enemy it is finishing off (ShooterModule.Finishing.cs), 0 none, and when it gives up on it.</summary>
    public uint FinishEntity;
    public double FinishUntil;
    /// <summary>When it next looks for a downed enemy worth finishing (a scan of everyone, so not every decision).</summary>
    public double NextFinishLookAt;
    /// <summary>Stick-interact threat glance, side-skirmish bypass suppression, and cover-the-planter flag.</summary>
    public Vector3 StickThreatPoint;
    public double StickThreatUntil;
    public uint BypassFireEntity;
    public Vector3 BypassFirePoint;
    public double BypassFireUntil;
    public bool CoveringPlanter;
    public SteadyState Steady;

    public CombatState() { }

    public void ResetForSpawn()
    {
        BurstEnd = 0;
        PauseUntil = 0;
        Suppression = 0;
        HasCover = false;
        CoverPeeking = false;
        CoverPhaseUntil = 0;
        PostKillUntil = 0;
        BreakOffAt = 0;
        LastAttacker = 0;
        FiredOnBy = 0;
        RecoilKickPitch = 0;
        RecoilKickYaw = 0;
        RecoilRecoverS = 0;
        RecoilShots = 0;
        RecoilLastShotAt = 0;
        JumpUntil = 0;
        NextJumpAt = 0;
        MeleeUntil = 0;
        NextMeleeAt = 0;
        SwapWeaponUntil = 0;
        NextSwapAt = 0;
        UsingSidearm = false;
        PostureHoldUntil = 0;
        CombatPosture = 0;
        DropShotUntil = 0;
        NextDropShotAt = 0;
        JumpPeekCooldownUntil = 0;
        WingmanWaitUntil = 0;
        NextWingmanWaitAt = 0;
        SpawnHopNextAt = 0;
        SpawnHopsLeft = 0;
        CornerSuppressUntil = 0;
        CornerSuppressEntity = 0;
        BushSuppressUntil = 0;
        BushSuppressEntity = 0;
        BushSuppressPoint = default;
        FinishEntity = 0;
        FinishUntil = 0;
        NextFinishLookAt = 0;
        StickThreatPoint = default;
        StickThreatUntil = 0;
        BypassFireEntity = 0;
        BypassFirePoint = default;
        BypassFireUntil = 0;
        CoveringPlanter = false;
        MateCheckAt = 0;
        MateBlocked = false;
        FireThrough = false;
    }
}

/// <summary>One bot's last seven half-second steps: where it was and which way it faced.</summary>
[System.Runtime.CompilerServices.InlineArray(Steps)]
internal struct LoopTrail
{
    public const int Steps = 7;
    private (Vector2 At, float Yaw) _first;
}

internal struct NavState
{
    public FlowField? Flow;
    public FlowField? HuntFlow;
    public readonly List<Vector3> Path = [];
    public int PathIndex;
    public Vector2 PathGoal;
    /// <summary>The way round a hull it was held up by (VehicleRacingModule.Clearing.cs), how far along it is, until when it keeps to it, and when it next looks for one.</summary>
    public readonly List<Vector3> HullWay = [];
    public int HullWayAt;
    public double HullWayUntil, HullLookAt, HullMindAt;
    public Vector2 Steer;
    public bool HasSteer;
    public double SteerRefreshAt;
    public Vector2 StuckReference;
    public double StuckCheckAt;
    /// <summary>When the stuck check last ran: after standing about, its clock starts afresh (CheckStuck).</summary>
    public double StuckSeenAt;
    /// <summary>Metres walked since the last look, where from, and how many looks running found it walking about on one spot.</summary>
    public float StuckWalked;
    public Vector2 StuckLast;
    public int StuckCircles;
    /// <summary>Feeling a wall (NavigationSystem.Walls.cs): where and when it last got anywhere, and the step along the wall it takes till when.</summary>
    public Vector2 WedgeAt, WedgeWay, WallStep;
    public double WedgeSince, WallStepUntil;
    public int StuckRun;
    public double SidestepUntil;
    public float SidestepDirection;
    public float PaceDrift;
    public float StepDrift;
    public double StepCheckAt;
    public Vector2 StepCheckDir;
    public bool StepCheckOpen;
    public double StepFixUntil;
    public Vector2 StepFix;
    public double NoWayDecideAt;
    public Vector2 WanderVec;
    public double WanderNextAt;
    public float PauseTravelled;
    public Vector2 SpacingBias;
    public Vector2 Space;
    public bool Tailgating;
    public bool Following;
    public Vector2 HoldPoint;
    public bool HasHoldPoint;
    public double HoldUntil;
    public bool CornerAhead;
    public Vector2 CornerAt;
    public Vector2 CornerFar;
    public double NextLookBackAt;
    public double LookBackUntil;
    public double SprintSince;
    public double SprintRestUntil;
    public float LookBackYaw;
    public float SprintBurst;
    public Vector2? LanesAt;
    public int OpenLanes;
    public float CameFromYaw;
    public bool CameFromSet;
    public Vector2 Drift;
    public double DriftNextAt;
    public float ScanYaw;
    public double ScanUntil;
    public float GazePitch;
    public float GlancePitch;
    public float ScanPitch;
    public float GlanceOffset;
    public double GlanceUntil;
    public double NextGlanceAt;
    public double GazeAt;
    public bool GlanceHigh;
    public Vector3 GlancePoint;
    public double RoamPauseUntil;

    /// <summary>
    /// Route search backoff (ShooterModule.Roaming.cs RouteTo, 2026-12-21): the last leg a search failed
    /// for, from where, until when it is not searched again, and how many searches in a row have
    /// failed (any leg). Three in a row from about the same spot reads as a bot with no way off
    /// it (a scrap of floor, under the map): it searches nothing until it moves or the wait ends.
    /// </summary>
    public Vector2 RouteFailLeg;
    public Vector3 RouteFailFeet;
    public double RouteFailUntil;
    public int RouteFailStreak;

    /// <summary>
    /// Stranded (ShooterModule.Stranded.cs): since when it has had no way on and since when it has not got anywhere, when that
    /// is next looked at, whether its floor itself has no way off, and the place it makes for to get down.
    /// </summary>
    public double StrandedSince, StrandedStill, StrandedLookAt, StrandedPickAt, GiveUpUntil, NoWayAt;
    public Vector2 StrandedFrom;
    public Vector3 StrandedTo;
    public bool StrandedOff, StrandedShut, StrandedHasTo, StrandedCounted;
    public int StrandedTries;

    /// <summary>
    /// Going nowhere (NavigationSystem.Circling.cs): the last three seconds in half-second steps, and when the next step is
    /// taken; when it last turned back the way it came; until when it keeps to what it is on after a loop.
    /// </summary>
    public LoopTrail Loop;
    public int LoopCount, LoopNext;
    public double LoopAt, TurnedBackAt, WentRoundAt, SettledUntil;
    /// <summary>Since when it has been on the job it is on, and the last one it left and when (ShooterModule.Circling.cs).</summary>
    public double JobSince, LeftJobAt;
    public Goal LeftJob;
    /// <summary>How far its glances have carried its eyes round one way, radians, and when that was last reckoned (ShooterModule.Flow.cs).</summary>
    public float GlanceTurn;
    public double GlanceTurnAt;

    public NavState() { }

    public void ResetForSpawn()
    {
        HullWay.Clear();
        HullWayUntil = HullLookAt = HullMindAt = 0;
        Path.Clear();
        HasSteer = false;
        HasHoldPoint = false;
        HuntFlow = null;
        StuckCheckAt = 0;
        StuckCircles = 0;
        WedgeSince = 0;
        WallStepUntil = 0;
        WanderVec = default;
        WanderNextAt = 0;
        PauseTravelled = 0;
        SpacingBias = default;
        Space = default;
        LanesAt = null;
        CameFromSet = false;
        Following = false;
        CornerAhead = false;
        SprintSince = 0;
        SprintRestUntil = 0;
        RouteFailUntil = 0;
        RouteFailStreak = 0;
        StrandedSince = StrandedLookAt = GiveUpUntil = NoWayAt = 0;
        StrandedOff = StrandedShut = StrandedHasTo = StrandedCounted = false;
        StrandedTries = 0;
        LoopCount = LoopNext = 0;
        LoopAt = SettledUntil = GlanceTurnAt = 0;
        JobSince = LeftJobAt = double.NegativeInfinity;
        TurnedBackAt = WentRoundAt = double.NegativeInfinity;
        GlanceTurn = 0;
    }
}

internal struct ObjectiveState
{
    public Role Role;
    public int Site = -1;
    public double SiteReviewAt = double.MaxValue;
    public double SiteRecheckAt;
    public bool Interacting;
    public double InteractSince;
    public double InteractCooldownUntil;
    public Vector2 PostPoint;
    public bool HasPost;
    public double PostUntil;
    public float PostLook;
    public bool PostDeep;
    public float PostZ;
    public double PostPathAt;
    public PostBand Band;
    public bool PostDrift;
    public byte PostFallBack;
    public Vector2 PostShiftAt;
    public double PostShiftUntil;
    public double NextPostShiftAt;
    public Vector2 PeekAt;
    public double PeekUntil;
    public double NextPeekAt;
    public double PostNextDrawAt;
    public double OverrunNextAt;
    public int WayInSite = -1;
    public bool HasWayIn;
    /// <summary>The bearing it went round in circles on, on its way in, and until when it leaves that one alone.</summary>
    public int AvoidWaySite = -1;
    public float AvoidWayBearing;
    public double AvoidWayUntil;
    public Vector3 WayIn;
    public bool WayInLeg;
    public float WayInBearing;
    public int WayInIndex = -1;
    public int KnownWaySite = -1;
    public int KnownWayIndex = -1;
    public int LastWaySite = -1;
    public float LastWayBearing;
    public int WayDeaths;
    public int WayDeathsNeed;
    public bool WaySwitched;
    public bool BackHold;
    public Vector2 BackPoint;
    public float BackZ;
    public Vector3 BackLook;
    public double BackUntil;
    public double BackNextDrawAt;
    public double FunnelStandUntil;
    public byte HoldDuty;
    public int HoldSite = -1;
    /// <summary>When its side last asked something of it that it has acted on; and when it next thinks for itself which zone to play.</summary>
    public double PlanSeenAt = double.NaN, OwnZoneAt;
    public double HoldReviewAt;
    public int HoldRouteFails;
    public int RepairSite = -1;
    public int ChargeSite = -1;
    public bool ChargeDefuse;
    public double ChargeWorkSince = double.NaN;
    public double NextChargeThinkAt;

    /// <summary>A teammate's grenade or smoke went into the objective it attacks: it pushes in until then (ShooterModule.Pushes.cs).</summary>
    public double PushCueUntil;
    /// <summary>Drawn to one of its side's objectives under attack (ShooterModule.Pushes.cs): which (index into the sites, -1 none) and until when.</summary>
    public int FlockSite = -1;
    public double FlockUntil;
    /// <summary>Lent by a quiet objective to one short of men (ShooterModule.Lending.cs): to which (-1: not), from which, when it sets off, and until when once it has (0: not yet).</summary>
    public int LentSite = -1, LentFrom = -1;
    public double LentAt, LentUntil;
    /// <summary>When it next weighs pushing up to the enemy's spawn (ShooterModule.Pushes.cs).</summary>
    public double NextPressThinkAt;
    public int NoRouteObjectiveSite = -1;
    public double NoRouteObjectiveUntil;
    public int Zone = -1;
    public int RoamTarget = -1;

    public ObjectiveState() { }

    public void ResetForSpawn()
    {
        Interacting = false;
        HasPost = false;
        Band = PostBand.None;
        PostDrift = false;
        PostFallBack = 0;
        PostShiftAt = default;
        PostShiftUntil = 0;
        NextPostShiftAt = 0;
        PeekAt = default;
        PeekUntil = 0;
        NextPeekAt = 0;
        PostNextDrawAt = 0;
        WayInSite = -1;
        HasWayIn = false;
        WayInLeg = false;
        WayInIndex = -1;
        WaySwitched = false;
        BackHold = false;
        BackNextDrawAt = 0;
        FunnelStandUntil = 0;
        ChargeSite = -1;
        ChargeWorkSince = double.NaN;
        PushCueUntil = 0;
        FlockSite = -1;
        FlockUntil = 0;
        NoRouteObjectiveSite = -1;
        NoRouteObjectiveUntil = 0;
    }
}

internal struct AgentVehicleState
{
    public ControlMode Mode = ControlMode.FootShooter;
    public int VehicleIndex = -1;
    public int SeatIndex = -1;
    public float GunHeat;
    public bool GunLocked;
    public bool GunCooling;
    public uint MountVehicle;
    public int MountSeat = -1;
    public double MountSince;
    /// <summary>
    /// Getting in to be healed or refilled (VehicleRacingModule.Refill.cs): that is what this walk is for, and what it sits
    /// there for; since when it has been filling up (NaN: it is not); and when it thinks of it, or of ducking in, again.
    /// </summary>
    public bool MountToRefill, SeatedToRefill;
    public double FillingSince = double.NaN;
    public double NextRefillThinkAt, NextDuckInAt;
    public uint SeatVehicleId;
    public Vector2 MountStand;
    public float MountStandZ;
    public double SeatAskedAt = double.NegativeInfinity;
    public double NextGunThinkAt;
    public bool HasSeatCommand;
    public CommandRecord SeatCommandRecord;
    public double SeatedAt;
    public double GunBusyAt;
    public double GunNearAt = double.NegativeInfinity;
    public uint LeftVehicle;
    public double LeftVehicleUntil;
    public double RideMovingAt;
    public float RideBeat;
    public float GunScanYaw;
    public double GunScanUntil;
    public int GunVehicle = -1;
    public DrivePhase DrivePhase;
    public readonly List<Vector3> DrivePath = [];
    public int DrivePathIndex;
    public int DriveSite = -1;
    public Vector3 DrivePark;
    public bool HasDrivePark;
    public double DriveBoardUntil;
    public double DriveParkedAt;
    public double DrivePlannedAt;
    public double DriveStuckSince = double.NaN;
    public double DriveReverseUntil;
    /// <summary>Backing up to bring the nose round (a three-point turn), not only to get free.</summary>
    public bool DriveTurning;
    public double DriveWaitSince = double.NaN;
    public float DriveBest;
    public double DriveBestAt = double.NaN;
    public int DrivePassSide;
    public int DriveStucks;
    /// <summary>When it last got stuck, and how far it then was from its goal: well past that, the count starts again.</summary>
    public double DriveStuckAt = double.NegativeInfinity;
    public float DriveStuckLeft = float.MaxValue;
    public Vector2 DriveStick;
    /// <summary>Backing out of a narrow place (VehicleRacingModule.Clearing.cs): since when, whether it drives on after, for whom it makes room, and whether it is out.</summary>
    public double DriveBackingSince;
    public bool DriveBackThenGo, DriveBackThere;
    public uint DriveBackFor;
    /// <summary>The hull that shuts it in on foot, whose wheel it is after, and until when.</summary>
    public uint ShutInBy;
    public double ShutInUntil;
    /// <summary>When it gets out of a vehicle being shot to pieces (VehicleRacingModule.BailOut.cs); NaN while it does not mean to.</summary>
    public double BailAt = double.NaN;
    public bool WheelDecided;
    public Task<DrivePlan?>? DriveJob;
    public uint DriveJobTick;
    public long DriveJobStartedAt;
    public bool DriveJobReroute;
    public int DriveJobOverlayVersion;
    public bool DriveNeedsReroute;
    public bool DriveNoPlan;
    public bool DriveBuddyWaitExtended;
    public float MountBestDist;
    public double MountBestAt;
    /// <summary>What a driver or pilot shoots at (VehicleRacingModule.WheelGun.cs), the race it is in (VehicleRacingModule.Racing.cs), and its flight (FlightModule.Flying.cs).</summary>
    public readonly WheelGunState Gun = new();
    public readonly RacerState Racer = new();
    public readonly PilotState Pilot = new();

    public AgentVehicleState() { }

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
        DriveStuckAt = double.NegativeInfinity;
        DriveStuckLeft = float.MaxValue;
        DriveStick = default;
        WheelDecided = false;
        DriveBuddyWaitExtended = false;
        MountBestDist = float.MaxValue;
        MountBestAt = 0;
        if (DriveJob is { } pending)
        {
            if (pending.IsFaulted)
                _ = pending.Exception;
            else if (!pending.IsCompleted)
                _ = pending.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            DriveJob = null;
        }
        DriveJobStartedAt = 0;
        DriveJobOverlayVersion = 0;
        DriveNeedsReroute = false;
        DriveNoPlan = false;
        Gun.Clear();
        Racer.ClearHands();
        Pilot.Clear();
    }

    public void ResetForSpawn()
    {
        ShutInBy = 0;
        BailAt = double.NaN;
        MountVehicle = 0;
        MountSeat = -1;
        HasSeatCommand = false;
        GunCooling = false;
        GunScanUntil = 0;
        GunVehicle = -1;
        ClearDrive();
    }
}

internal enum GestureKind : byte
{
    None,
    ThankYou,
    MirrorCrouch,
    MirrorJump,
    NemesisTaunt,
}

internal struct SocialState
{
    public int Squad;
    public int Party = -1;
    public bool LoneWolf;
    public string? ClanTag;
    public Vector2 CompanyDrift;
    public double CompanyNextAt, CompanyWaitUntil, CompanyWaitNextAt;
    public Vector2 CompanySeenAt;
    /// <summary>Where it means to come back in, and when it said so (ShooterModule.SpawnChoice.cs): its friends pick by it.</summary>
    public Vector2 SpawnPickAt;
    public double SpawnPickedAt = double.NegativeInfinity;
    public bool CompanyEases;
    /// <summary>What it does when it gets to a fight with its friends, whether it is at one now, and since when (SocialGroupSystem.cs, ShooterModule.FriendRoles.cs).</summary>
    public PartyRole PartRole = PartyRole.Member;
    public PartyRole PlaysPart;
    public WorldContext.Party? PartyRef;
    /// <summary>The life it is off on its own in, and the last one it thought about that.</summary>
    public int GoneOffLife, GoOffThoughtLife;
    /// <summary>The way round it takes: for which objective and life, where to, until when.</summary>
    public int WrapSite = -1, WrapLife;
    public Vector2 WrapPoint;
    public float WrapZ;
    public double WrapUntil;
    public double RegroupUntil;
    public bool VengeancePending;
    public Vector2 VengeancePoint;
    public float VengeanceZ;
    public uint RevengeEntity;
    public uint VengeanceEntity;
    public bool RevengePending;
    public Vector2 RevengePoint;
    public float RevengeZ;
    public int Rank;
    public double LeadThinkAt;
    public double TagThinkAt;
    public double ScanThinkAt;
    public double StrikeThinkAt;
    /// <summary>The strike last asked for: which ability, when (0 once answered), where; and the ground a refused one shut, until when (ShooterModule.Leaders.cs).</summary>
    public int StrikeAsked;
    public double StrikeAskedAt, StrikeShutUntil;
    public Vector2 StrikeAskedPoint, StrikeShutPoint;
    public double StrategicThinkAt;
    public double[] AbilityReadyAt = [];
    public double OrderWeighedAt = double.NaN;
    public bool HeedsOrder;
    public Vector2 StrikeFrom;
    public float StrikeRadius;
    public double StrikeUntil;
    public readonly MindSystem.RelationEdge[] Edges = new MindSystem.RelationEdge[MindSystem.MaxEdges];
    public int EdgeCount;
    public readonly double[] EdgeRecordedAt = new double[MindSystem.RecordSlots];
    public int EdgeRecordIndex;
    public readonly (uint Entity, double At)[] RecentDamage = new (uint, double)[RecentDamageSlots];
    public int RecentDamageIndex;
    public Mood Mood;
    public double MoodStarted;
    public double MoodUntil;
    public float MoodStrength = 1f;
    public double SpawnedAt;
    public double QuietSince;
    public double LastKillAt;
    public double MoodDeath1At;
    public double MoodDeath2At;
    public double MoodDeath3At;
    public int KillStreak;
    public int FastDeaths;
    public int LifeKills;
    public int SulkyKillsToBreak;
    public int BoredRollStep;
    public readonly MindSystem.PlaceNote[] DeathNotes = new MindSystem.PlaceNote[MindSystem.MaxDeathNotes];
    public int DeathNoteCount;
    public readonly MindSystem.PlaceNote[] GoodNotes = new MindSystem.PlaceNote[MindSystem.MaxGoodNotes];
    public int GoodNoteCount;
    public double ReloadIntentAt;
    public double ReloadWaryUntil;
    public GestureKind Gesture;
    public uint GestureTarget;
    public Vector3 GesturePoint;
    public double GestureStartedAt, GestureUntil;
    public bool GestureShootGround;
    public uint TagAlongHuman;
    public double TagAlongUntil;
    public uint WatchHumanEntity;
    public bool WatchHumanWasCrouched;
    public int WatchHumanCrouchToggles;
    public double WatchHumanWindowStart;
    public double NextHumanScanAt;
    public double LastMirrorEchoAt = double.NegativeInfinity;
    public uint LastReviverEntity;
    public double LastRepairBondAt = double.NegativeInfinity;
    public double LastCrewBondAt = double.NegativeInfinity;
    public uint NemesisCounterEntity;
    public int NemesisLongRangeKills;
    public int NemesisVehicleKills;
    public string AccountId = "";
    public int? CliqueId;
    public int MatchKills, MatchDeaths, MatchAssists, MatchRevives, MatchObjectives;
    public int RageQuitDeaths;
    public double LastKillOrStartAt;
    public readonly HashSet<uint> SeededEntities = [];

    /// <summary>In a 3–6 player clan stack (SocialGroupSystem.cs).</summary>
    public bool ClanStack;

    public SocialState() { }

    public void ResetForSpawn()
    {
        CompanyDrift = default;
        CompanyNextAt = CompanyWaitUntil = CompanyWaitNextAt = 0;
        CompanyEases = false;
        RegroupUntil = 0;
        Gesture = GestureKind.None;
        GestureTarget = 0;
        GestureUntil = 0;
        GestureShootGround = false;
        TagAlongHuman = 0;
        TagAlongUntil = 0;
        WatchHumanEntity = 0;
        WatchHumanCrouchToggles = 0;
    }
}

internal struct MotorState
{
    public Vector2 LookStick;
    public Vector2 LookVelocity;
    public Vector2 LookTarget;
    public Vector2 MoveStick;
    public float PushCap;
    public double PushHoldUntil;
    public double NextPlanAt;
    public bool FireWanted;
    public bool FireHeld;
    public double FireChangeAt;
    public bool SentNeutral;
    public ActRecord Sent;

    /// <summary>The aim's judging error multiplier this tick (session, panic); exactly 1 when nothing applies.</summary>
    public float AimNoiseMult = 1f;
    /// <summary>The left-stick aimer's strafe weave: which way, and until when (HumanMotor).</summary>
    public float WeaveSign;
    /// <summary>The overflicker's latched aim point past the target, radians of yaw (0 when none).</summary>
    public float FlickPast;
    /// <summary>The share of the game's top turn the hand may use this plan: its sensitivity, or a whip's (0 before the first plan).</summary>
    public float WhipSens;
    public double WeaveUntil;

    public MotorState() { }

    public void ResetForSpawn()
    {
        LookStick = default;
        LookVelocity = default;
        LookTarget = default;
        MoveStick = default;
        PushCap = 0;
        PushHoldUntil = 0;
        FireWanted = false;
        FireHeld = false;
        SentNeutral = false;
        Sent = default;
        AimNoiseMult = 1f;
        FlickPast = 0;
    }
}

/// <summary>The middle of its target's body above the floor, as the hands follow it (PerceptionSystem.Posture.cs).</summary>
internal struct AimPostureState
{
    /// <summary>The middle of the target's body above its floor, as the hands follow it (PerceptionSystem.Posture.cs).</summary>
    public float Height;
    public uint Entity;
    public double At;

    public AimPostureState() { }
}

/// <summary>How many keyed draws each habit has made: hashes of their own, not streams, so no other draw moves.</summary>
internal struct DrawCounts
{
    /// <summary>How many draws the 2026-12-10 habits (pushes, flocking, resupply, spawn choice) have made: a keyed hash, not a third stream (World.HabitFloat), so no older draw moves.</summary>
    public int Habit;
    public int Individuality;
    /// <summary>Keyed draw counter for match-lifecycle decisions (MindSystem.Lifecycle.cs).</summary>
    public int Lifecycle;
    /// <summary>Keyed draw counter for flow smart-sweep and quirk look-back glances (ShooterModule.Flow.cs).</summary>
    public int Flow;
    /// <summary>Non-verbal callout &amp; ping state (CalloutSystem.cs): keyed draw counter, cooldowns, active claimed request/mark, and pickup pauses.</summary>
    public int Callouts;

    public DrawCounts() { }

    public void ResetForSpawn()
    {
        Flow = 0;
    }
}

/// <summary>The night it is having and its hands on the pad (MindSystem.Session.cs).</summary>
internal struct TonightState
{
    /// <summary>Whether the individuality layers were drawn for it (off: every layer neutral).</summary>
    public bool Individual;
    /// <summary>Layer 2: how it feels tonight, and how far into its night it is.</summary>
    public SessionCondition Session;
    public int Matches;
    public float AgeMin;
    /// <summary>Tired: extra seconds before it notices something new (drawn at seating).</summary>
    public float TiredReaction;
    public double DistractedUntil;
    public double NextDistractedAt;
    public float DistractedYaw;
    /// <summary>Why it is standing still right now, for the inspector ("distracted pause", "checking the scoreboard"); null when nothing.</summary>
    public string? Note;
    /// <summary>Matches played on this map, as the game said (LOADOUT_STATE map_matches); null until it does.</summary>
    public int? MapMatches;
    /// <summary>Layer 1: its hands on the pad, and how well it knows this map (0..1).</summary>
    public AimHandStyle Hand;
    public float Familiarity;
    public LeaderCadence Cadence;

    public TonightState() { }

    public void ResetForSpawn()
    {
        DistractedUntil = 0;
        Note = null;
    }
}

/// <summary>What it wants from this match (MindSystem.Agendas.cs).</summary>
internal struct WantState
{
    /// <summary>What it is there for (V2-C), and the job the kind of game gave it on top; null for none.</summary>
    public MatchMotivation Motive;
    public JobLean? Job;
    /// <summary>The job took the motive's place, as before V2-C, when a player had one goal of fourteen: the motive says nothing.</summary>
    public bool JobOnly;

    /// <summary>Whether it is there for that, and it tells.</summary>
    public readonly bool After(MatchMotivation m) => Motive == m && !JobOnly;

    /// <summary>
    /// Layer 3, as one of the fourteen that recordings and reports go by: the job where it has one, else the motive. Set, it is that and
    /// nothing else.
    /// </summary>
    public MatchAgenda Agenda
    {
        readonly get => Job?.Name ?? AgendaSystem.AgendaOf(Motive);
        set
        {
            Job = ShooterRoles.LeanOf(value);
            JobOnly = Job is not null;
            Motive = AgendaSystem.MotiveOf(value) ?? MatchMotivation.PlayToWin;
        }
    }
    public GrindFocus Grind;
    /// <summary>The weapon tag a <see cref="GrindFocus.Weapon"/> grind is for (or launcher/frag/mines for explosives), and the award picked.</summary>
    public string? GrindTag;
    public string? GrindAward;
    public int GrudgeLivesLeft;
    public uint GrudgeEntity;
    public CollapseResponse Collapse;
    public string? Note;

    public WantState() { }
}

/// <summary>Its feelings (MindSystem.Feelings.cs).</summary>
internal struct FeltState
{
    /// <summary>Feelings (MindSystem.Feelings.cs): three levels, 0 to 1, as of <see cref="At"/>; how it takes things; and the step they move it by now (-1 back, 1 forward).</summary>
    public float Anger;
    public float Fear;
    public float Pride;
    /// <summary>How much it wants something to happen, 0 to 1, and when that was last looked at (EmotionEngine.cs only).</summary>
    public float Restlessness;
    public double RestlessAt;
    public double At;
    public double OwnWanderAt;
    public double ErrandUntil;
    public double ErrandThinkAt;
    public MindSystem.Temperament Temper;
    public int Shift;

    public FeltState() { }
}

/// <summary>The plan it is on (ShooterModule.Plans.cs).</summary>
internal struct PlanState
{
    public PlanKind Kind;
    public PlanKind Last;
    public double Until;
    public double ThinkAt;
    public double LegAt;
    public double SeenAt;
    public int Site = -1;
    public int Deaths;
    public int Legs;
    public uint Entity;
    public Vector2 Point;
    public float Z;
    public string? Note;
    public Vector2 KilledFrom;
    public float KilledFromZ;
    /// <summary>On a walk round its objective, or at the end of one (ShooterModule.Plans.cs TryPatrol).</summary>
    public bool Patrolling;
    public double PatrolRestUntil;

    public PlanState() { }

    public void ResetForSpawn()
    {
        Patrolling = false;
        LegAt = 0;
    }
}

/// <summary>Its own way on a far walk (NavigationSystem.Routes.cs).</summary>
internal struct OwnWayState
{
    /// <summary>Its own way on a far walk, and its place at the line before its objective (NavigationSystem.Routes.cs).</summary>
    public readonly List<Vector3> Points = [];
    public System.Threading.Tasks.Task<List<Vector3>?>? Job;
    public uint JobTick;
    public int Index;
    public int Losses;
    public Vector2 To;
    public double RetryAt;
    public double ThinkAt;

    public OwnWayState() { }

    public void ResetForSpawn()
    {
        Points.Clear();
        Job = null;
        Index = 0;
        Losses = 0;
        RetryAt = 0;
        ThinkAt = 0;
    }
}

/// <summary>Its place at the line before its objective (NavigationSystem.Routes.cs).</summary>
internal struct FirstLineState
{
    public int Site = -1;
    public Vector2 Place;
    public Vector2 By;
    public float PlaceZ;
    public float Spent;
    public double Until;
    public double SeenAt;
    public bool There;
    public bool Arrived;
    public bool Done;

    public FirstLineState() { }

    public void ResetForSpawn()
    {
        Until = 0;
        There = false;
        Arrived = false;
        Site = -1;
    }
}

/// <summary>How it fights the enemy it is on now (ShooterModule.FightStyles.cs).</summary>
internal struct StyleState
{
    /// <summary>How it fights the enemy it is on now (ShooterModule.FightStyles.cs).</summary>
    public FightStyle Kind;
    public uint Entity;
    public double Since;
    public double Until;
    public double FlipAt;
    public double TurnAt;
    public int Side;
    public bool Back;
    public bool Hurt;
    /// <summary>Which rule has its feet, since when, and whether it is closing in to its range (ShooterModule.Footwork.cs).</summary>
    public FeetBy By;
    public double BySince;
    public bool Closing;

    public StyleState() { }

    public void ResetForSpawn()
    {
        Entity = 0;
    }
}

/// <summary>What it does because of how it thinks (ShooterModule.Thinking.cs), what it is new to (ShooterModule.Tiers.cs) and what it has not taken in yet (ShooterModule.Timing.cs).</summary>
internal struct WaysState
{
    /// <summary>The blind corner it last made up its mind at, when, how long it stands there, and whether it goes round it without slowing.</summary>
    public Vector2 CornerAt;
    public double CornerDecidedAt = double.NegativeInfinity;
    public double CornerUntil;
    public bool CornerRuns;
    /// <summary>The hit it last weighed getting out of the way of; the enemy it last reloaded in front of, and until when that goes on.</summary>
    public double HitWeighed;
    public uint SnapEntity;
    public double SnapUntil;
    /// <summary>Hurt and going at them all the same, or giving ground, until then.</summary>
    public double RushUntil;
    public double BackUntil;
    /// <summary>Whether it has another edge to come out at, and the hit that sent it there.</summary>
    public bool OtherEdge;
    /// <summary>In cover until it has patched itself up and reloaded, at the latest then.</summary>
    public double SettleUntil;
    /// <summary>A call to push in, and an objective of its side under attack, that it has not noticed yet: when it does, and which.</summary>
    public double CueAt = double.PositiveInfinity;
    public int CueSite;
    public byte CueTrigger;
    public double FlockAt = double.PositiveInfinity;
    public int FlockSite;
    /// <summary>The kill it last thought about its magazine after.</summary>
    public double KillWeighed;
    /// <summary>For each kind of moment (<see cref="Moment"/>): until when its answer to "does it slip from its habit" stands, and whether it does.</summary>
    public readonly double[] SlipAskedUntil = new double[Moments];
    public readonly bool[] Slipping = new bool[Moments];
    private const int Moments = (int)Moment.AfterAKill + 1;
    /// <summary>What it made of the last such moment, for the inspector, and until when that is news.</summary>
    public string? Note;
    public double NoteUntil;

    public WaysState() { }

    public void ResetForSpawn()
    {
        CornerDecidedAt = double.NegativeInfinity;
        CornerUntil = HitWeighed = SnapUntil = RushUntil = BackUntil = SettleUntil = KillWeighed = NoteUntil = 0;
        CornerRuns = OtherEdge = false;
        SnapEntity = 0;
        CueAt = FlockAt = double.PositiveInfinity;
        Array.Clear(SlipAskedUntil);
        Array.Clear(Slipping);
        Note = null;
    }
}

/// <summary>The carried thing it is busy with (ShooterModule.HandCarry.cs).</summary>
internal struct CarryState
{
    /// <summary>The carried thing it is busy with, and where that takes it (ShooterModule.HandCarry.cs).</summary>
    public int Index = -1;
    public Vector2 Point;
    public double RestUntil;

    public CarryState() { }
}

/// <summary>Panics, startles, glances and fidgets (MindSystem.Tells.cs).</summary>
internal struct TellState
{
    /// <summary>Layer 4 tells: a panic spray, a startle double-take, a rubberneck glance, an aim-button fidget, a newbie's orienting beat.</summary>
    public double PanicUntil;
    public double StartleUntil;
    public double NextStartleAt;
    public double StartleCheckAt;
    public Vector3 StartlePoint;
    public uint StartleEntity;
    public double StartleShotAt = -1;
    public double RubberneckUntil;
    public Vector3 RubberneckPoint;
    public double RubberneckNextAt;
    public double FidgetUntil;
    public double NextFidgetAt;
    public double OrientUntil;
    public int OrientSite = -1;

    public TellState() { }

    public void ResetForSpawn()
    {
        PanicUntil = 0;
        StartleUntil = 0;
        RubberneckUntil = 0;
        FidgetUntil = 0;
        OrientUntil = 0;
        StartleEntity = 0;
        StartleShotAt = -1;
        RubberneckNextAt = 0;
    }
}

/// <summary>Rounds, and going for more (ShooterModule.Supply.cs).</summary>
internal struct SupplyState
{
    /// <summary>The most reserve it has carried on the primary this life: what "full" is (ShooterModule.Supply.cs).</summary>
    public int ReserveFull;
    /// <summary>When the gun in its hands last read no rounds at all (magazine and reserve); NaN while it has some (ShooterModule.Supply.cs).</summary>
    public double DryAt = double.NaN;
    /// <summary>The sidearm has been seen with no rounds at all this life, so swapping to it is no way out (ShooterModule.Supply.cs).</summary>
    public bool SidearmDry;
    /// <summary>Going to a resupply point (ShooterModule.Supply.cs): its entity (0 none), when it arrived (NaN not yet), when it next weighs going.</summary>
    public uint Entity;
    public double AtSince = double.NaN;
    public double NextThinkAt;

    public SupplyState() { }

    public void ResetForSpawn()
    {
        Entity = 0;
        ReserveFull = 0;
        DryAt = double.NaN;
        SidearmDry = false;
        AtSince = double.NaN;
        NextThinkAt = 0;
    }
}

/// <summary>Going after someone (ShooterModule.Roaming.cs).</summary>
internal struct HuntState
{
    public HuntReason Reason;
    public Vector2 Point;
    public Vector2 Via;
    public float Z;
    public float ViaZ;
    public bool HasVia;
    public double Started;
    public double Until;
    public double ArsNextAt;
    public double ArsUntil;
    public Vector2 ArsPoint;
    public uint Vehicle;
    public double NextVehicleAt;

    public HuntState() { }

    public void ResetForSpawn()
    {
        Reason = HuntReason.None;
        ArsUntil = 0;
        HasVia = false;
        Vehicle = 0;
    }
}

/// <summary>A spot with a long view (ShooterModule.Camping.cs).</summary>
internal struct CampState
{
    public int Spot = -1;
    public int Avoid = -1;
    public bool There;
    public bool StaySet;
    public double Until;
    public double LookUntil;
    public double CooldownUntil;
    public double AvoidUntil;
    public float Watch;
    public float Look;
    public double SawAt;
    public bool ReLooked;
    public int OverwatchKills;
    public bool OverwatchHit;
    public double OverwatchRescoreAt;
    public float OverwatchLastBearing;

    public CampState() { }

    public void ResetForSpawn()
    {
        OverwatchKills = 0;
        OverwatchHit = false;
        OverwatchRescoreAt = 0;
        OverwatchLastBearing = 0;
    }
}

/// <summary>Getting ready after a spawn (ShooterModule.Roaming.cs, ShooterModule.SpawnChoice.cs).</summary>
internal struct SpawnState
{
    public double ReadyUntil;
    public float Beat;
    public float LastZ;
    public float Yaw;
    public float LookYaw;
    public float LookPitch;
    public int FallingUpdates;
    public double LookUntil;
    public double BeatUntil;
    /// <summary>Recent deaths soon after a spawn, by where it spawned (ShooterModule.SpawnChoice.cs): the spawn position and when.</summary>
    public readonly List<(System.Numerics.Vector2 At, double When)> Deaths = [];
    /// <summary>Where it spawned this life (for <see cref="Deaths"/>; the time is <see cref="SpawnedAt"/>), and whether it is known.</summary>
    public System.Numerics.Vector2 Point;
    public bool HasPoint;
    public int Lives;
    public ulong LifeNoiseSeed;
    public float LifeNoiseSigma;

    public SpawnState() { }
}

/// <summary>Signature quirks (ShooterModule.Quirks.cs).</summary>
internal struct QuirkState
{
    public double NextLookBackAt;
    public double LookBackUntil;
    public float WallSide;
    public bool ZigOpen;
    public double WanderSampleAt;
    public float ZigPhase;
    public double NextPrefireAt;
    public double PrefireUntil;
    public bool GazerPause;
    public double GazerUntil;
    public double GazerTurnUntil;
    public float GazerYaw;
    public float GazerTurnYaw;
    public double NextGazerAt;
    public int FavouriteRoam = -1;

    public QuirkState() { }

    public void ResetForSpawn()
    {
        NextLookBackAt = 0;
        LookBackUntil = 0;
        WallSide = 0;
        ZigPhase = 0;
        ZigOpen = false;
        WanderSampleAt = 0;
        NextPrefireAt = 0;
        PrefireUntil = 0;
        GazerPause = false;
        GazerUntil = 0;
        GazerTurnUntil = 0;
        GazerYaw = 0;
        GazerTurnYaw = 0;
        NextGazerAt = 0;
    }
}

/// <summary>Helping, repairing, charges, and being down (ShooterModule.Gear.cs, ShooterModule.Armour.cs).</summary>
internal struct WorkState
{
    /// <summary>The teammate it is going to revive or heal (Goal.Assist), and when it got within reach of them.</summary>
    public uint AssistEntity;
    public double AssistAtSince = double.NaN;
    /// <summary>A revive event named this agent: its next coming back to life is a revive, not a spawn.</summary>
    public bool RevivePending;
    /// <summary>Downed (give_up): when it went down, when its team's next wave comes (NaN unknown), when it next thinks, and whether it has given up.</summary>
    public double DownedAt = double.NaN;
    public double WaveAt = double.NaN;
    public double DownedThinkAt;
    public bool GaveUp;
    /// <summary>It has once decided to lie and wait (counted once a down).</summary>
    public bool WaitedForMedic;
    public double JobAt = double.NegativeInfinity;
    public double RepairWorkAt = double.NegativeInfinity;
    public int RepairWatchSite = -1;
    public float RepairWatchHealth;
    public double RepairWatchAt;
    public uint NoRouteEntity;
    public int NoRouteSite = -1;
    public double NoRouteUntil;
    /// <summary>
    /// Repair sites it found no way to (2026-12-21, ShooterModule.Gear.cs NoteRepairNoRoute): a few at once,
    /// each with when it may be tried again and how many times running it had no route, so the wait
    /// grows (10, 30, 90 s). The single <see cref="NoRouteSite"/> slot let a bot alternate between
    /// two unreachable vehicles every 10 s (about 3,600 repair trips a match on two large levels).
    /// </summary>
    public readonly int[] RepairNoRouteSite = [-1, -1, -1, -1];
    public readonly double[] RepairNoRouteUntil = new double[4];
    public readonly byte[] RepairNoRouteStrikes = new byte[4];
    /// <summary>The stand worked out for repairing a vehicle (ShooterModule.Armour.cs VehicleStand): which vehicle, where it stood then, and the spot, kept while the vehicle stays put so the route is not searched anew at every step.</summary>
    public uint RepairStandFor;
    public Vector2 RepairStandFrom;
    public Vector2 RepairStand;
    public float RepairStandZ;
    public bool RepairStandOk;
    /// <summary>When it next lays an anti-vehicle mine on a route enemy vehicles use (ShooterModule.Gear.Throw.cs).</summary>
    public double NextTrailMineAt;
    /// <summary>On the way to a charge: where it has stood and since when, and the last tick it was on its way (World.Armour).</summary>
    public Vector2 ChargeStoodAt;
    public double ChargeStoodSince;
    public double ChargeTravelAt = double.NegativeInfinity;

    public WorkState() { }
}

/// <summary>Callouts and pings (CalloutSystem.cs).</summary>
internal struct CalloutState
{
    public double NextAt;
    public double NextThinkAt;
    public double LastThanksSentAt;
    public bool DownedSent;
    public double DownedAt = double.NaN;
    public byte LastObservedHealth = 255;
    public uint PendingThanksTarget;
    public double PendingThanksAt = double.NaN;
    public int ClaimedId;
    public double ReadyAt;
    public double GlanceAt;
    public double GlanceUntil;
    public Vector3 GlancePoint;
    public double MarkUntil;
    public CalloutKind MarkKind;
    public Vector2 MarkPoint;
    public float MarkZ;
    public uint PickupCallerEntity;
    public double PickupPauseUntil;
    public double PickupPauseCooldownUntil;
    public string? Note;

    public CalloutState() { }

    public void ResetForSpawn()
    {
        DownedSent = false;
        DownedAt = double.NaN;
        LastObservedHealth = 255;
        PendingThanksTarget = 0;
        PendingThanksAt = double.NaN;
        ClaimedId = 0;
        GlanceAt = 0;
        GlanceUntil = 0;
        MarkUntil = 0;
        MarkKind = default;
        MarkPoint = default;
        MarkZ = 0;
        PickupCallerEntity = 0;
        PickupPauseUntil = 0;
        Note = null;
    }
}

/// <summary>Its last decision, for the inspector and the recording.</summary>
internal struct DecisionTrace
{
    /// <summary>The last decision, for the live inspector: when, which rule settled it, and the options' scores when weighed.</summary>
    public double DecidedAt;
    public string Why = "";
    public readonly Goal[] ScoreGoals = new Goal[10];
    public readonly float[] Scores = new float[10];
    public byte ScoreCount;
    public GazeSource LastGazeSource;
    public MoveSource LastMoveSource;

    public DecisionTrace() { }

    public void ResetForSpawn()
    {
        LastGazeSource = GazeSource.None;
        LastMoveSource = MoveSource.None;
    }
}

/// <summary>Something of its own a player is up to for a minute, a step at a time.</summary>
internal struct SideQuest
{
    public SideQuestKind Kind;
    public SideQuestStage Stage;
    public uint TargetEntity;
    public Vector3 Waypoint;
    public double ExpiresAt;
}

/// <summary>The one side-quest a player has, and what its steps need to remember. There is never a second.</summary>
internal struct QuestState
{
    public SideQuest Now;
    /// <summary>Where it waits, and what it watches from there; until when it waits (0: not there yet).</summary>
    public Vector3 Hide, Watch;
    public double WaitUntil;
    /// <summary>When it may think of another, and look for a corner by its spawn or a vehicle.</summary>
    public double NextAt, ThinkAt;
    /// <summary>Whose back it last thought about, and when it sat down at a wheel.</summary>
    public uint BackAsked;
    public double SeatedAt;
    public int Legs;
    public string? Note;
    /// <summary>Going up behind somebody: the nearest it has been, and when.</summary>
    public float Nearest;
    public double NearerAt;
    public double NoteUntil;

    public QuestState() { }

    public readonly bool Active => Now.Kind != SideQuestKind.None && Now.Stage is SideQuestStage.Setup or SideQuestStage.Execute;

    public readonly bool On(SideQuestKind kind) => Active && Now.Kind == kind;
}
