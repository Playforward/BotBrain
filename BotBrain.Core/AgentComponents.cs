using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal struct PerceptionState
{
    public readonly Track[] Tracks = new Track[World.MaxTracks];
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

    public PerceptionState() { }

    public void ResetForSpawn()
    {
        Array.Clear(Tracks);
        ThreatLookUntil = 0;
        PreAimUntil = 0;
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
    /// <summary>Whose fire, a hit or a near miss, last told it where to look, and when (World.UnderFire.cs).</summary>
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
    }
}

internal struct NavState
{
    public FlowField? Flow;
    public FlowField? HuntFlow;
    public readonly List<Vector3> Path = [];
    public int PathIndex;
    public Vector2 PathGoal;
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
    /// <summary>Feeling a wall (World.Walls.cs): where and when it last got anywhere, and the step along the wall it takes till when.</summary>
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

    public NavState() { }

    public void ResetForSpawn()
    {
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
    public double HoldReviewAt;
    public int HoldRouteFails;
    public int RepairSite = -1;
    public int ChargeSite = -1;
    public bool ChargeDefuse;
    public double ChargeWorkSince = double.NaN;
    public double NextChargeThinkAt;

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
    /// <summary>What a driver or pilot shoots at (World.WheelGun.cs), the race it is in (World.Racing.cs), and its flight (World.Flying.cs).</summary>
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
    /// <summary>Where it means to come back in, and when it said so (World.SpawnChoice.cs): its friends pick by it.</summary>
    public Vector2 SpawnPickAt;
    public double SpawnPickedAt = double.NegativeInfinity;
    public bool CompanyEases;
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
    /// <summary>The strike last asked for: which ability, when (0 once answered), where; and the ground a refused one shut, until when (World.Leaders.cs).</summary>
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
    public readonly World.RelationEdge[] Edges = new World.RelationEdge[World.MaxEdges];
    public int EdgeCount;
    public readonly double[] EdgeRecordedAt = new double[World.RecordSlots];
    public int EdgeRecordIndex;
    public readonly (uint Entity, double At)[] RecentDamage = new (uint, double)[World.RecentDamageSlots];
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
    public readonly World.PlaceNote[] DeathNotes = new World.PlaceNote[World.MaxDeathNotes];
    public int DeathNoteCount;
    public readonly World.PlaceNote[] GoodNotes = new World.PlaceNote[World.MaxGoodNotes];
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
    }
}
