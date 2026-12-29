using System.Diagnostics;
using System.Text;

namespace BotBrain.Core;

/// <summary>What the tick's own thread is busy with (<see cref="BrainStats.Turn"/>).</summary>
public enum TickPart : byte { Ingest, Perception, Mind, Navigation, Modules, Motor, CalloutRecord }

/// <summary>Where the brain's time goes, per world.</summary>
public sealed class BrainStats
{
    private readonly List<float> _tickMs = new(16384);
    private double _worstTotal;
    private string _worst = "";

    public double IngestMs, PerceptionMs, DecisionMs, MotorMs, CodecMs, EventsMs, FlowFieldMs, RecordMs;
    public long Rays, PathRequests, PathFailures, NoRouteSteps, PocketVetoes, Alerts, Noticed, StuckEvents, WallsFelt, Plants, SteadyWaits, FullAgentTicks, ReducedAgentTicks;
    /// <summary>
    /// ShooterModule.Roaming.cs RouteTo's searches (2026-12-21), by the asking bot's goal and team, asked
    /// and failed; searches it wanted with the tick's budget spent; searches held back after a
    /// failure (the backoff); objective searches skipped because the objective's field has no
    /// walk from where the bot stands.
    /// </summary>
    public readonly long[] RouteAsks = new long[GoalCount], RouteFails = new long[GoalCount];
    public const int RouteTeams = 4;
    public readonly long[] RouteAsksTeam = new long[RouteTeams], RouteFailsTeam = new long[RouteTeams];
    public long RouteStarved, RouteHeldBack, RouteNoWalk;
    /// <summary>Bots with no way on that made for the nearest place to get down to, that dropped what they could not reach, and that gave up there and came back in.</summary>
    public long StrandedEscapes, StrandedDrops, StrandedRedeploys;
    /// <summary>Loops of three seconds that got nowhere, by goal; own ways not taken up because they led back; ways in passed by because they lay behind.</summary>
    public readonly long[] CirclingRecoveries = new long[Enum.GetValues<Goal>().Length];
    public long OwnWayWaits, WaysInPassed, TurnedBack;
    /// <summary>Smoke put over a downed teammate before the rescue.</summary>
    public long RescueSmokes;
    /// <summary>Times a player in the middle of a rescue looked again with an enemy in sight, and went on.</summary>
    public long RescuesSeenThrough;
    /// <summary>Those who went in behind a blast or smoke because too few would have alone.</summary>
    public long PushTogethers;
    /// <summary>Repair trips given up for no way to the site (ShooterModule.Gear.cs NoteRepairNoRoute, 2026-12-21).</summary>
    public long RepairNoRoutes;
    /// <summary>Trips to a structure or vehicle to mend or to a charge left after getting stuck three times running.</summary>
    public long WorkTripsGivenUp;
    /// <summary>Hunts started, by reason (index = HuntReason), and how many of them went round the side.</summary>
    public readonly long[] Hunts = new long[10];
    /// <summary>Stops of a party's lead for a friend behind it (ShooterModule.Company.cs).</summary>
    public long CompanyWaits;
    /// <summary>Friends who took up a part at a fight, by part (Point, Flanker, Overwatch, Support); ways round taken; and who went off on their own (ShooterModule.FriendRoles.cs).</summary>
    public readonly long[] FriendParts = new long[4];
    public long FriendWraps;
    public long FriendsGoneOff;
    public long Flanks, Camps, AgentsLeft;
    /// <summary>Agent updates that threw: the agent is reset and the world carries on (see World.Tick).</summary>
    public long Faults;
    /// <summary>Custom loadouts (MindSystem.Loadouts.cs): states answered, and purchases asked for in them.</summary>
    public long LoadoutPlans, LoadoutBuys;

    /// <summary>Agent updates spent on each goal, and how many of those the agent was standing still.</summary>
    public readonly long[] GoalTicks = new long[GoalCount], GoalStill = new long[GoalCount], GoalStuck = new long[GoalCount];
    private static readonly int GoalCount = Enum.GetValues<Goal>().Length;

    /// <summary>Roles given (index = Role: none, seeker, defender, attacker), objective changes heard, objectives switched (and of those, because the one played was lost or won), hands put to work, and refusals given up on.</summary>
    public readonly long[] Roles = new long[4];
    public long SiteChanges, SiteSwitches, SiteLosses, Interacts, Refusals;
    /// <summary>Reviews after news about another objective where the bot kept its own (no more urgent one came up; 2026-12-21).</summary>
    public long SiteStays;
    /// <summary>2026-11-24: defending posts drawn per band (1 on, 2 off, 3 forward) and quiet drifts, for the bench log.</summary>
    public readonly long[] BandDraws = new long[4];
    public long DriftDraws;
    /// <summary>Being shot at (ShooterModule.Suppression.cs): bullets past within the near-miss and miss distances, times pinned down and sent to cover, times pinned with no cover in reach.</summary>
    public long NearMisses, Misses, CoverTaken, CoverNone;
    /// <summary>K3 (2026-11-29): veteran fight break-offs, pre-aim looks, rookie mistakes.</summary>
    public long BreakOffs, PreAims, Mistakes;
    /// <summary>pinned with the shooter in view, it shot back instead; and cover spots left because an enemy in view could see it there.</summary>
    public long CoverAnswered, CoverExposed;
    /// <summary>Diagnostic (PerceptionSystem.Looking.cs CountCloseSight): perception ticks with an enemy within 15 m; of them, seeing someone; seeing no one with that enemy behind a wall; in the open but still being noticed.</summary>
    public long CloseChecks, CloseSeeing, CloseWalled, CloseNoticing, CloseSmoked, CloseOutOfView;
    /// <summary>ways in to an objective chosen by attackers coming from far off.</summary>
    public long WaysIn;
    /// <summary>2026-11-24: approach ways switched after repeated deaths (and of those, kept by the switcher on getting in alive), the hang-backs' holds drawn, and the funnel beats stood.</summary>
    public long WayInSwitches, WayInKeeps, BackHolds, FunnelStands;
    /// <summary>diagnostic: deaths while taking an objective, by manner (rush/middle/hang-back) and by how near the stand they fell (within 10 / 25 / 60 m, or out).</summary>
    public readonly long[] MannerDeaths = new long[12];
    /// <summary>Gear (ShooterModule.Gear.cs): uses by kind ("self heal" and so on), loadout changes, lives the gear was forgotten, heals taken in the fight.</summary>
    public readonly SortedDictionary<string, long> GearUses = [];
    public long LoadoutChanges, GearForgottenLives, GearHealsInFight, CoverHeals;
    /// <summary>Assists (item 2): set off to a teammate, revived one, healed one; and revives the agents got.</summary>
    public long AssistsStarted, Revives, AllyHeals, RevivesReceived;
    /// <summary>Repairs (item 3): set off to a structure, and agent updates spent holding the repair tool at one.</summary>
    public long RepairsStarted, RepairTicks;
    /// <summary>Vehicles and structures fought over (ShooterModule.Armour.cs): repairs of vehicles set off and updates at work; rockets at vehicles; seconds a gun was laid on an enemy vehicle, and of those firing; charges set off for and pulled, and updates holding interact at one; strikes called on a structure.</summary>
    public long RepairsStalled;
    /// <summary>Front-line holding (ShooterModule.Front.cs): structures picked to hold, and updates spent holding one.</summary>
    public long HoldPicks, GuardTicks;
    public long VehicleRepairsStarted, VehicleRepairTicks, RocketsAtVehicles, ChargesStarted, ChargesUnreached, DefusesStarted, ChargeTicks, StructureStrikes;
    public double GunVehicleSeconds, GunVehicleFireSeconds;
    /// <summary>Items 4–8: agents blinded by a flash; times a bot decided to get clear of a grenade, gas or a mine, and the updates spent running that step.</summary>
    public long Blinded, Dodges, DodgeTicks, RocketsFired, GaveUp, GaveUpForWave, WaitedForMedic;
    /// <summary>ShooterModule.Finishing.cs: downed enemies a bot set about finishing; parachutists taken as a target.</summary>
    public long FinishesStarted, ChuteTargets;
    /// <summary>NavigationSystem.Traversal.cs: canopy landings and the metres steered across under them; ladder climbs, bail-outs, give-ups and ticks queued; vaults and cautious holds before one; ticks swimming and escapes to shore under fire.</summary>
    public long ParachuteLandings, LadderClimbs, LadderBails, LadderGiveUps, LadderWaitTicks, Vaults, VaultHesitations, SwimTicks, SwimShoreEscapes;
    public double ParachuteSteeredM;
    /// <summary>ShooterModule.Pushes.cs: pushes in on a teammate's grenade or smoke, bots drawn to a contested objective of their own, enemy-spawn pushes; ShooterModule.Gear.Passive.cs: enemies revealed by sensors.</summary>
    public long PushCues, PushOrdnance, PushSmoke, PushKill, PushWave, Flocks, Lent, OwnWaysBack, JobsKept, SpawnPushes, SensorReveals;
    /// <summary>Attack commitment: stuck plant/defuse under distant fire, bailed to fight, and assault-advance ticks.</summary>
    public long InteractStuck, InteractBailed, AssaultAdvanceTicks;
    /// <summary>ShooterModule.Supply.cs: walks to a resupply point, arrivals; ShooterModule.SpawnChoice.cs: spawn choices answered, of them away from the spawn the body offered first.</summary>
    /// <summary>Walks to a vehicle to be healed or refilled in it, those of them with an enemy in sight, how many got in for it, and stays that ended full (VehicleRacingModule.Refill.cs).</summary>
    public long RefillTrips, DuckedIn, RefillsBoarded, RefillsFull;
    public long SupplyTrips, SupplyArrivals, SpawnChoices, SpawnMoves;
    /// <summary>ShooterModule.Supply.cs: out of rounds with no sidearm left and an enemy in sight, broke off for a resupply point, or for cover when none was known.</summary>
    public long DryToSupply, DryToCover;
    /// <summary>NavigationSystem.Barriers.cs: times every walking field was worked out again, the worker's time for it, and what that held up the match's own thread for.</summary>
    public long WaysRebuilds;
    public double WaysRebuildMs, WaysRebuildMsMax, WaysHeldMs, WaysHeldMsMax;
    public void AddWaysHeld(double ms)
    {
        WaysHeldMs += ms;
        WaysHeldMsMax = Math.Max(WaysHeldMsMax, ms);
    }
    /// <summary>NavigationSystem.Barriers.cs &amp; MindSystem.Lifecycle.cs: dynamic nav barriers and match-lifecycle choices/phases.</summary>
    public long BarrierUpdates, BarrierRepaths, BarrierDriveReroutes, PhaseTransitions, VoteChoices, ReadyChoices, RematchChoices, RematchDeclines;
    /// <summary>ShooterModule.Flow.cs: team flow cache stats, rest awareness, wall-glance rejections, mount stalls, and objective fallbacks.</summary>
    public long FlowViewHits, FlowViewMisses, FlowRays, RestSamples, RestFacingEnemy, RestLookingBehind, GlanceWallBlocked, RubberneckWallBlocked, MountStalls, ObjectiveNoRouteFallbacks;
    /// <summary>Seats an attacking side moved between defence and attack as its stake changed (ShooterModule.Objectives.cs RebalanceStakes).</summary>
    public long StakeRoleSwitches;
    /// <summary>Soft concealment &amp; foliage occlusion: sight rays blocked by opaque foliage, muzzle-flash breakthroughs, and loose suppressive bursts into bushes.</summary>
    public long ConcealmentBlockedLooks, ConcealmentMuzzleBreaks, ConcealmentSuppressBursts;
    /// <summary>Non-verbal tactical callouts: outbound callouts sent by <see cref="BotBrain.Protocol.CalloutKind"/>, inbound received, answered, and APC pickup pauses.</summary>
    public readonly long[] CalloutsSent = new long[10];
    public long CalloutsReceived, CalloutsAnswered, PickupPauses;
    /// <summary>ShooterModule.Gear.Throw.cs: anti-vehicle mines laid on a route enemy vehicles use.</summary>
    public long TrailMines;
    /// <summary>The individuality layers: tonight's conditions, agendas and hands as seated, and the tells.</summary>
    /// <summary>Plans taken up by kind, seen through and given up; walks round an objective; fights by style (ShooterModule.Plans.cs, ShooterModule.FightStyles.cs).</summary>
    public readonly long[] Plans = new long[PlanKinds], FightStyles = new long[ShooterModule.FightStyles];
    /// <summary>ShooterModule.Race.cs: times a side went level, ahead, behind. ShooterModule.HandCarry.cs: times a player set about a carried thing.</summary>
    public readonly long[] RacePostures = new long[3];
    public long CarryStarts;
    /// <summary>V2-E: times another rule took the feet over in a fight, a newcomer's slow walking and stops at corners (ShooterModule.Footwork.cs, ShooterModule.Tiers.cs).</summary>
    public long FeetChanges, NewcomerTicks, CornerStops;
    /// <summary>In the same moment, who did what (ShooterModule.Thinking.cs): by moment, habit of mind and act.</summary>
    public readonly SortedDictionary<(string Moment, string Habit, string What), long> Choices = [];

    public void NoteChoice(string moment, string habit, string what) =>
        Choices[(moment, habit, what)] = Choices.GetValueOrDefault((moment, habit, what)) + 1;
    /// <summary>V2-F: what players learned for themselves, by how (seen or heard, told, off the map), and beliefs pushed out by others; episodes kept, and lost to eight lasting ones; side-quests
    /// by kind: begun, got to the second step, done; places known from other nights, and nods at a spawn.</summary>
    public readonly long[] Beliefs = new long[3], Quests = new long[5], QuestsExecuted = new long[5], QuestsDone = new long[5];
    public long BeliefsDropped, Episodes, EpisodesLost, FavoritesKnown, SpawnNods;
    /// <summary>V2-J: players or parties asked by their side who went along and who did not, requests given, calls from one place to another; ticks behind a teammate's car (TeamPlanner.cs, VehicleRacingModule.TeamRacing.cs).</summary>
    public long TeamAsked, TeamIgnored, TeamAssignments, TeamMoves, RaceEscortTicks;
    public long PlansDone, PlansGivenUp, PatrolLegs, LetBe;
    public readonly long[] Sessions = new long[6], Agendas = new long[MindSystem.AgendaKinds], Hands = new long[4], CollapseResponses = new long[4];
    /// <summary>Friendly fire (ShooterModule.FriendlyFire.cs): times a teammate was seen in the line of fire, of those fired through, ticks spent holding for one, hits taken from teammates, startle reflex shots.</summary>
    public long MateInLine, FiredThrough, MateHoldTicks, FriendlyHits, StartleShots;
    /// <summary>Feelings (MindSystem.Feelings.cs): times a strong one moved a bot a step forward or back, and stops to look about on the walk to an objective.</summary>
    public long FeltForward, FeltBack, OwnWalkStops, OwnWalkTicks, OwnErrands;
    /// <summary>NavigationSystem.Routes.cs: own ways searched, dropped for the enemy on them, lost; stays at the line before an objective, how long, and those who had enough of it.</summary>
    public long OwnWays, OwnWayFails, OwnWayNews, OwnWayLost, FirstLineStays, FirstLineTicks, FirstLineFedUp, CarriedStays, CarriedTicks;
    public long DistractedPauses, ScoreboardChecks, VoluntaryLeaves, Startles, StartleTicks, Rubbernecks, Fidgets, PanicSprays,
        OrientBeats, CrowdLeanTicks, FriendTagAlongs, Grudges, GrudgesSettled, Collapses, AgendaBreakOffs, ClanStacks;

    /// <summary>
    /// Leadership (ShooterModule.Leaders.cs): squad orders set (anyone's), of them
    /// bots' own, followers' weighings (heeded or not), platoon and commander
    /// thinks, tags, and strikes called, landed, and what was under them.
    /// </summary>
    public long Orders, BotOrders, OrdersHeeded, OrdersIgnored, PlatoonThinks, CommanderOrders, Tags;
    /// <summary>Squad orders by bot leaders that marked a structure to repair or destroy (ShooterModule.Structures.cs).</summary>
    public long StructureMarks;
    public long Strikes, StrikesRefused, StrikesLanded, StrikeEnemies, StrikeFriends, StrikesEmpty, StrikesOnOwn, StrikesOnObjectives, StrikeEscapeTicks;

    /// <summary>Frag aims (2026-11-26): at a seen clump or a covered enemy (and of those, in an objective's area), at our own objective's area, at an objective the bot was taking.</summary>

    /// <summary>
    /// The tick by what it is busy with (V2-G), ms, each on its own: a route asked for by a skill counts as navigation, not as
    /// the skill. <see cref="Turn"/> says what comes next and gives back what was on, to be handed in again after. Only on the
    /// tick's own thread.
    /// </summary>
    private readonly long[] _partTicks = new long[Enum.GetValues<TickPart>().Length];
    private TickPart _part;
    private long _partSince;
    private bool _inTick;

    internal TickPart Turn(TickPart to)
    {
        if (!_inTick)
            return to; // set up before the match, or between two ticks
        long now = Stopwatch.GetTimestamp();
        _partTicks[(int)_part] += now - _partSince;
        _partSince = now;
        TickPart was = _part;
        _part = to;
        return was;
    }

    public double PartMs(TickPart part) => _partTicks[(int)part] * 1000.0 / Stopwatch.Frequency;

    /// <summary>Bytes the ticks left for the garbage collector: on the tick's own thread, and in the whole process while they ran; and the collections meanwhile.</summary>
    public long TickBytes, ProcessBytes;
    public long Gen0, Gen1, Gen2;
    public double BytesPerTick => Ticks == 0 ? 0 : (double)TickBytes / Ticks;
    private long _bytes0, _processBytes0 = -1;
    private int _gen0, _gen1, _gen2;

    internal void TickStarts()
    {
        _inTick = true;
        _part = TickPart.Ingest;
        _partSince = Stopwatch.GetTimestamp();
        _bytes0 = GC.GetAllocatedBytesForCurrentThread();
        if (_processBytes0 >= 0)
            return;
        (_processBytes0, _gen0, _gen1, _gen2) = (GC.GetTotalAllocatedBytes(false), GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
    }

    internal void TickEnds()
    {
        Turn(TickPart.Ingest);
        _inTick = false;
        TickBytes += GC.GetAllocatedBytesForCurrentThread() - _bytes0;
        // From the first tick to this one, the body's share too where it lives in the same process.
        ProcessBytes = GC.GetTotalAllocatedBytes(false) - _processBytes0;
        (Gen0, Gen1, Gen2) = (GC.CollectionCount(0) - _gen0, GC.CollectionCount(1) - _gen1, GC.CollectionCount(2) - _gen2);
    }

    public long FragsAtClump, FragsAtClumpNearObjective, FragsAtOurObjective, FragsAtPushObjective;

    /// <summary>
    /// Guns and seats (VehicleRacingModule.Guns.cs): walks to a gun set off, seat asks
    /// sent, seats taken (gunner, passenger), agent-seconds at a gun and
    /// riding, kills made from a gun, times a gun locked from overheating
    /// while held, and getting off by reason (index = GunLeave).
    /// </summary>
    public long MountsStarted, SeatAsks, GunnerSeats, RideSeats, GunKills, GunOverheats;
    /// <summary>Guns not walked to: the only floor within reach of one was too far above or below it (VehicleRacingModule.Guns.cs, 2026-12-21).</summary>
    public long MountsOtherFloor;
    /// <summary>Guns not walked to because their vehicle has doors and none joins the map (2026-12-21).</summary>
    public long MountsNoDoor;
    /// <summary>Exits by a door the bot picked (2026-12-21).</summary>
    public long DoorExits;
    /// <summary>Driving (VehicleRacingModule.Driving.cs): asks for the wheel (from a seat, from on foot), seats at the wheel, drives planned, parked where meant, stuck backing-offs, drives given up, got out after parking or moved to the gun.</summary>
    public long WheelAsksRiding, WheelAsksOnFoot, DriverSeats, DrivesPlanned, DrivesParked, DriveStucks, DriveStalls, DrivesGivenUp, DriversOut, DriversToGun;
    /// <summary>Solid things on a planned vehicle route that the route was searched round (GridMap.VehicleRoute, 2026-12-21).</summary>
    public long DriveSolidReroutes;
    /// <summary>Keeping narrow ways open (VehicleRacingModule.Clearing.cs): drivers backing out of one, players on foot walking round a hull in their way, and shut in by hulls; and players out of a vehicle being shot to pieces.</summary>
    public long DriveBackOuts, WaysRoundHulls, ShutInByHulls, BailOuts;
    public double DriveSeconds, DriveMeters, ParkDistanceSum;
    /// <summary>Time spent planning drives and at the wheel, all and the longest one call, ms.</summary>
    public double DrivePlanMs, DrivePlanMsMax, DriveSkillMs, DriveSkillMsMax;
    /// <summary>Updates at the wheel while driving, by the rule that set the speed wanted (VehicleRacingModule.Driving.cs Limit).</summary>
    public readonly long[] DriveLimits = new long[8];
    public double GunSeconds, RideSeconds, GunFightSeconds, GunFireSeconds;
    public readonly long[] GunLeaves = new long[8];
    /// <summary>Of those that left for quiet: from a parked vehicle, and from a wedged one; vehicles found wedged; and rockets not raised, and raised and not fired, for a friend in the way.</summary>
    public long LeftParked, LeftWedged, VehiclesWedged, RocketsWithheld, RocketsHeld, RocketsBlockedByWall, RocketsHeldByWall;

    internal void CountGearUse(GearUse use, GearEffect effects)
    {
        string key = $"{use.ToString().ToLowerInvariant()} {effects.ToString().ToLowerInvariant().Replace(", ", "+")}";
        GearUses[key] = GearUses.GetValueOrDefault(key) + 1;
    }

    /// <summary>Drives asked for to bring a carried vehicle (a carry objective's) in.</summary>
    public int CarryDrives;
    public int Ticks => _tickMs.Count;

    /// <summary>The process's GC pauses during ticks, ms; ticks of 100 ms or more, and how many of them paused for GC or waited on the disk.</summary>
    public double GcPauseMs;
    /// <summary>Time the runtime spent compiling code during ticks, ms (any thread; 2026-12-21), and slow ticks that were mostly that.</summary>
    public double JitMs;
    public long SlowTicksJit;
    public long SlowTicks, SlowTicksGc, SlowTicksPaging, MajorFaults;

    /// <summary>OBSERVE frames not played because a newer one had already arrived (<see cref="BrainOptions.DropStaleObserve"/>).</summary>
    public long DroppedObserveFrames;
    /// <summary>The slowest tick so far, ms, and how many took longer than a frame at 30 Hz and than 100 ms.</summary>
    public double TickMaxMs => _worstTotal;
    public long TicksOver33Ms;
    public long TicksOver100Ms => SlowTicks;

    internal void AddTick(double ingest, double perception, double decision, double motor, double gcMs = 0, long majorFaults = -1, double jitMs = 0)
    {
        JitMs += jitMs;
        GcPauseMs += gcMs;
        if (majorFaults > 0)
            MajorFaults += majorFaults;
        IngestMs += ingest;
        PerceptionMs += perception;
        DecisionMs += decision;
        MotorMs += motor;
        double total = ingest + perception + decision + motor;
        if (total > 1000.0 / 30)
            TicksOver33Ms++;
        if (total >= 100)
        {
            SlowTicks++;
            if (gcMs >= 0.3 * total)
                SlowTicksGc++;
            if (majorFaults > 0)
                SlowTicksPaging++;
            if (jitMs >= 0.3 * total)
                SlowTicksJit++;
        }
        if (total > _worstTotal)
        {
            _worstTotal = total;
            string faults = majorFaults < 0 ? "" : $", page faults from disk {majorFaults}";
            _worst = $"ingest {ingest:F2}, perception {perception:F2}, decision {decision:F2}, skills+motor {motor:F2}; GC pause {gcMs:F1}, compiling code {jitMs:F1}{faults}";
        }
        _tickMs.Add((float)total);
    }

    /// <summary>Mean cost of everything the brain does for one tick, in milliseconds.</summary>
    public double MeanMs => Ticks == 0 ? 0 : (IngestMs + PerceptionMs + DecisionMs + MotorMs + CodecMs + EventsMs) / Ticks;

    public double Percentile(double p)
    {
        if (_tickMs.Count == 0)
            return 0;
        float[] sorted = [.. _tickMs];
        Array.Sort(sorted);
        return sorted[Math.Clamp((int)(p * sorted.Length), 0, sorted.Length - 1)];
    }

    /// <summary>Share of one CPU core the brain needs to keep up at a tick rate.</summary>
    public double CoreShare(int tickHz) => MeanMs * tickHz / 1000.0;

    public string Report(int agents, int tickHz)
    {
        StringBuilder s = new();
        double n = Math.Max(1, Ticks);
        double seconds = n / tickHz;
        s.AppendLine($"brain: {agents} agents, {Ticks} ticks ({seconds:F0} s of match at {tickHz} Hz)");
        int worst = 0, over = 0;
        for (int i = 0; i < _tickMs.Count; i++)
        {
            if (_tickMs[i] > _tickMs[worst])
                worst = i;
            if (_tickMs[i] > 5f)
                over++;
        }
        s.AppendLine($"  per tick   mean {MeanMs:F3} ms   p50 {Percentile(0.5):F3}   p99 {Percentile(0.99):F3}   max {Percentile(1.0):F3} (tick {worst + 1}; {over} ticks over 5 ms)");
        s.AppendLine($"  worst tick {_worst}");
        s.AppendLine($"  stalls     {SlowTicks} ticks of 100 ms+ ({SlowTicksGc} mostly a GC pause, {SlowTicksPaging} waited on paged-out memory, {SlowTicksJit} mostly compiling code); GC paused {GcPauseMs:F0} ms in ticks, compiling {JitMs:F0} ms; {MajorFaults} page faults from disk");
        if (DroppedObserveFrames > 0)
            s.AppendLine($"  late       {DroppedObserveFrames} OBSERVE frames dropped for a newer one ({100.0 * DroppedObserveFrames / (DroppedObserveFrames + n):F1}% of those sent); {TicksOver33Ms} ticks over 33 ms, slowest {TickMaxMs:F0} ms");
        s.AppendLine($"  one core   {CoreShare(tickHz) * 100:F1}% at {tickHz} Hz (tick budget {1000.0 / tickHz:F1} ms)");
        s.AppendLine($"  phases     ingest {IngestMs / n:F3}  perception {PerceptionMs / n:F3}  decision {DecisionMs / n:F3}  skills+motor {MotorMs / n:F3}  codec {CodecMs / n:F3}  events {EventsMs / n:F3}  (ms per tick)");
        s.AppendLine($"  parts      ingest {PartMs(TickPart.Ingest) / n:F3}  perception {PartMs(TickPart.Perception) / n:F3}  mind {PartMs(TickPart.Mind) / n:F3}  navigation {PartMs(TickPart.Navigation) / n:F3}  "
            + $"modules {PartMs(TickPart.Modules) / n:F3}  motor {PartMs(TickPart.Motor) / n:F3}  callouts+recording {PartMs(TickPart.CalloutRecord) / n:F3}  (ms per tick, on the tick's own thread)");
        s.AppendLine($"  memory     {BytesPerTick / 1024:F1} KB a tick on the tick's own thread, {ProcessBytes / n / 1024:F1} KB in the whole process; collections {Gen0} small, {Gen1} middle, {Gen2} full");
        if (RecordMs > 0)
            s.AppendLine($"  recording  {RecordMs / n:F3} ms per tick, not counted above");
        s.AppendLine($"  fidelity   full {FullAgentTicks / n:F1}  reduced {ReducedAgentTicks / n:F1}  (agent updates per tick)");
        s.AppendLine($"  rays       {Rays / seconds:F0} per second");
        s.AppendLine($"  paths      {PathRequests} requested, {PathFailures} failed, {NoRouteSteps} steps off a spot with no route; {PocketVetoes} steps kept out of one-way pockets; flow fields built in {FlowFieldMs:F0} ms");
        if (RouteAsks.Sum() + RouteHeldBack + RouteNoWalk > 0)
            s.AppendLine("  routes     failed/asked by goal: " + string.Join(" ", RouteAsks.Select((c, i) => c == 0 ? null : $"{(Goal)i} {RouteFails[i]}/{c}").Where(x => x is not null))
                + "; by team: " + string.Join(" ", RouteAsksTeam.Select((c, i) => c == 0 ? null : $"{i} {RouteFailsTeam[i]}/{c}").Where(x => x is not null))
                + $"; {RouteStarved} waits for the tick's budget, {RouteHeldBack} held back after failing, {RouteNoWalk} objective searches skipped (no walk on its field)");
        if (StrandedEscapes + StrandedDrops + StrandedRedeploys > 0)
            s.AppendLine($"  stranded   {StrandedEscapes} made for the nearest way down, {StrandedRedeploys} times gave up and came back in, {StrandedDrops} dropped what they had no way to");
        if (OwnWaysBack + JobsKept > 0)
            s.AppendLine($"  its way    {OwnWaysBack} own ways left because they led back, {JobsKept} times kept at what it was on");
        if (CirclingRecoveries.Sum() + WaysInPassed > 0)
            s.AppendLine($"  circling   {CirclingRecoveries.Sum()} second loops running broken ("
                + string.Join(", ", CirclingRecoveries.Select((c, i) => c == 0 ? null : $"{c} {(Goal)i}").Where(x => x is not null))
                + $"), {TurnedBack} times turned back, {WaysInPassed} ways in left because they led back, {OwnWayWaits} looks walking on while its own way was worked out");
        s.AppendLine($"  belief     {Noticed} enemies noticed, {Alerts} alerts from hits and gunfire, {WallsFelt} walls felt and slid along, {StuckEvents} stuck recoveries ("
            + string.Join(", ", GoalStuck.Select((c, i) => c == 0 ? null : $"{c} {(Goal)i}").Where(x => x is not null)) + ")");
        s.AppendLine($"  hunting    {Hunts[1]} revenge, {Hunts[2]} toward gunfire, {Hunts[3]} avenging a mate or friend, {Hunts[4]} after an enemy vehicle, {Hunts[5]} to a contested objective, {Hunts[6]} to the enemy spawn, {Hunts[8]} catching up with a friend ({CompanyWaits} waits for one); {Flanks} of them round the side; {Camps} camps");
        if (Beliefs.Sum() + Episodes + FavoritesKnown + SpawnNods > 0)
            s.AppendLine($"  knows      {Beliefs[0]} times met the enemy, {Beliefs[1]} told of it, {Beliefs[2]} off the map, {BeliefsDropped} pushed out; {Episodes} episodes, {EpisodesLost} not kept; {FavoritesKnown} places from other nights, {SpawnNods} nods at a spawn");
        if (Quests.Sum() > 0)
            s.AppendLine("  on the side " + string.Join(", ", Quests.Select((c, i) => c == 0 ? null : $"{c} {(SideQuestKind)i} ({QuestsExecuted[i]} got to it, {QuestsDone[i]} done)").Where(x => x is not null)) + $"; {Hunts[9]} legs");
        if (TeamAsked + TeamIgnored > 0)
            s.AppendLine($"  team plan  {TeamAsked} went along, {TeamIgnored} did as they liked; {TeamAssignments} requests, {TeamMoves} called away" + (RaceEscortTicks > 0 ? $"; {RaceEscortTicks} ticks covering a teammate's car" : ""));
        if (FriendParts.Sum() > 0 || FriendsGoneOff > 0)
            s.AppendLine($"  friends    at a fight {FriendParts[0]} went in, {FriendParts[1]} round ({FriendWraps} ways round), {FriendParts[2]} covered, {FriendParts[3]} stayed by; {FriendsGoneOff} went off on their own");
        if (VehicleRepairsStarted + RocketsAtVehicles + ChargesStarted + DefusesStarted + StructureStrikes > 0 || GunVehicleSeconds > 0)
            s.AppendLine($"  armour     {RocketsAtVehicles} rockets at vehicles; guns on vehicles {GunVehicleSeconds:F0} s ({GunVehicleFireSeconds:F0} s firing); "
                + $"{VehicleRepairsStarted} vehicle repairs set off ({VehicleRepairTicks} updates at work, {RepairsStalled} given up with no progress, {RepairNoRoutes} repair trips with no way there, {WorkTripsGivenUp} trips to work given up stuck); {HoldPicks} structures taken to hold ({GuardTicks} updates holding); {ChargesStarted} charges set off for ({ChargesUnreached} left standing short of it), {DefusesStarted} pulls, {ChargeTicks} updates at a charge; {StructureStrikes} strikes on structures");
        s.AppendLine($"  K3         {BreakOffs} veteran break-offs, {PreAims} pre-aim looks, {Mistakes} rookie mistakes");
        s.AppendLine($"  under fire {NearMisses} near misses, {Misses} misses; pinned down {CoverTaken + CoverNone} times, {CoverTaken} took cover, {CoverNone} had none in reach, {CoverAnswered} shot back instead; {CoverExposed} cover spots left as exposed");
        if (CloseChecks > 0)
            s.AppendLine($"  close up   enemy within 15 m in {CloseChecks} perception ticks: seeing someone {100.0 * CloseSeeing / CloseChecks:F1}%, no one with that enemy behind a wall {100.0 * CloseWalled / CloseChecks:F1}%, in the open but still being noticed {100.0 * CloseNoticing / CloseChecks:F1}%, in the open but smoke cuts it off {100.0 * CloseSmoked / CloseChecks:F1}%, out of the field of view {100.0 * CloseOutOfView / CloseChecks:F1}%, other {100.0 * (CloseChecks - CloseSeeing - CloseWalled - CloseNoticing - CloseSmoked - CloseOutOfView) / CloseChecks:F1}%");
        if (Roles.Sum() > 0)
            s.AppendLine($"  objectives {Roles[1]} seekers, {Roles[2]} defenders, {Roles[3]} attackers; {SiteChanges} changes, {SiteSwitches} switches ({SiteLosses} after a loss or win; {SiteStays} kept their own over news or a recheck), {Interacts} times at work, {Refusals} refused, {StakeRoleSwitches} seats moved with the stake"
                + (BandDraws.Sum() > 0 ? $"; posts drawn on {BandDraws[1]}, just off {BandDraws[2]}, forward {BandDraws[3]}, drifts {DriftDraws}" : "")
                + (WaysIn > 0 ? $"; ways in {WaysIn}, switched {WayInSwitches} (kept {WayInKeeps}), hang-back holds {BackHolds}, funnel stands {FunnelStands}" : "")
                + (MannerDeaths.Any(c => c > 0) ? "; deaths taking an objective by manner (rush/middle/hang-back, <10/<25/<60m/out): "
                    + string.Join("/", Enumerable.Range(0, 3).Select(m => $"{MannerDeaths[m * 4]}/{MannerDeaths[m * 4 + 1]}/{MannerDeaths[m * 4 + 2]}/{MannerDeaths[m * 4 + 3]}")) : ""));
        if (GearUses.Count > 0 || LoadoutChanges > 0)
            s.AppendLine($"  gear       {string.Join(", ", GearUses.Select(u => $"{u.Value} {u.Key}"))}; {LoadoutChanges} loadout picks, {GearForgottenLives} lives with the gear forgotten, {GearHealsInFight} heals in the fight, {CoverHeals} healed down in cover"
                + (AssistsStarted > 0 || RevivesReceived > 0 ? $"; {AssistsStarted} assists set off, {Revives} revives ({RescueSmokes} smokes for one, gone on with {RescuesSeenThrough} times in sight of the enemy) and {AllyHeals} heals given, {RevivesReceived} revives received" : "")
                + (RepairsStarted > 0 ? $"; {RepairsStarted} repairs set off, {RepairTicks} updates at work" : "")
                + (Blinded > 0 || Dodges > 0 ? $"; {Blinded} blinded, {Dodges} times getting clear ({DodgeTicks} updates)" : "")
                + (RocketsFired > 0 ? $"; {RocketsFired} rockets" + (RocketsWithheld + RocketsHeld > 0 ? $" (friends in the way: {RocketsWithheld} not raised, {RocketsHeld} not fired)" : "")
                + (RocketsBlockedByWall + RocketsHeldByWall > 0 ? $" (a wall in the way: {RocketsBlockedByWall} not raised, {RocketsHeldByWall} not fired)" : "") : "")
                + (FragsAtClump + FragsAtOurObjective + FragsAtPushObjective > 0
                    ? $"; frag aims {FragsAtClump} clump ({FragsAtClumpNearObjective} in an objective's area), {FragsAtOurObjective} our objective, {FragsAtPushObjective} push objective" : "")
                + (GaveUp + WaitedForMedic > 0 ? $"; downed: {GaveUp} gave up ({GaveUpForWave} with the next wave close), {WaitedForMedic} waited for a medic" : ""));
        if (GunnerSeats + RideSeats + MountsStarted > 0)
            s.AppendLine($"  guns       {MountsStarted} walks to a gun ({MountsOtherFloor} left for floor too far up or down, {MountsNoDoor} for no door to walk to), {DoorExits} exits by a chosen door, {SeatAsks} seat asks, {GunnerSeats} gunner and {RideSeats} passenger seats taken; "
                + $"{GunSeconds:F0} s at guns ({GunFightSeconds:F0} s fighting, {GunFireSeconds:F0} s wanting to fire), {RideSeconds:F0} s riding (agent-seconds); {GunKills} kills from guns, {GunOverheats} overheats; left: "
                + string.Join(", ", GunLeaves.Select((c, i) => c == 0 ? null : $"{c} {(GunLeave)i}".ToLowerInvariant()).Where(x => x is not null))
                + (LeftParked + LeftWedged > 0 ? $" (quiet: {LeftParked} from a parked vehicle, {LeftWedged} from a wedged one)" : "")
                + (VehiclesWedged > 0 ? $"; {VehiclesWedged} vehicles found wedged" : "")
                + (RefillTrips > 0 ? $"; {RefillTrips} walks to be healed or refilled aboard ({DuckedIn} with an enemy in sight), {RefillsBoarded} got in, {RefillsFull} stays ended full" : ""));
        if (DriverSeats + WheelAsksRiding + WheelAsksOnFoot > 0)
            s.AppendLine($"  driving    {WheelAsksRiding} asks for the wheel from a seat and {WheelAsksOnFoot} from on foot, {DriverSeats} at the wheel; {DrivesPlanned} drives planned ({CarryDrives} to bring a vehicle in), "
                + $"{DrivesParked} parked where meant (on average {(DrivesParked > 0 ? ParkDistanceSum / DrivesParked : 0):F0} m short of the objective), {DrivesGivenUp} given up; "
                + $"{DriveSeconds:F0} s at the wheel, {DriveMeters / 1000:F1} km driven, {DriveStucks} backing-offs, {DriveStalls} stalls, {DriveSolidReroutes} solid things routed round, {DriveBackOuts} backed out of a narrow place ({WaysRoundHulls} times someone on foot went round a hull, {ShutInByHulls} shut in), {BailOuts} bailed out; after parking {DriversOut} got out, {DriversToGun} took the gun; "
                + $"planning {DrivePlanMs:F0} ms (longest {DrivePlanMsMax:F1}), at the wheel {DriveSkillMs:F0} ms (longest {DriveSkillMsMax:F1}); speed set by "
                + string.Join(", ", new[] { "cruise", "following", "going round", "turning about", "the wheel", "a bend", "the stop", "a teammate" }
                    .Select((n, i) => $"{n} {100.0 * DriveLimits[i] / Math.Max(1, DriveLimits.Sum()):F0}%")));
        if (Orders + Strikes + Tags > 0)
            s.AppendLine($"  leaders    {Orders} squad orders set ({BotOrders} by bot leaders, {StructureMarks} marking a structure), followers heeded {OrdersHeeded} and ignored {OrdersIgnored}; "
                + $"{PlatoonThinks} platoon and {CommanderOrders} commander orders; {Tags} tags; {Strikes} strikes called ({StrikesRefused} refused), {StrikesLanded} landed: "
                + $"{StrikeEnemies} enemies and {StrikeFriends} own men under them, {StrikesEmpty} on nobody, {StrikesOnOwn} with own men under, {StrikesOnObjectives} on an objective; {StrikeEscapeTicks} updates getting clear");
        if (FinishesStarted + ChuteTargets + PushCues + Flocks + Lent + SpawnPushes + SensorReveals + SupplyTrips + SpawnChoices + TrailMines > 0)
            s.AppendLine($"  habits     {FinishesStarted} downed enemies finished off (set about), {ChuteTargets} parachutists shot at; {PushCues} pushes ({PushOrdnance} ordnance, {PushSmoke} smoke, {PushKill} kill, {PushWave} wave, {PushTogethers} of them so that nobody goes alone), {Flocks} drawn to a contested objective, {Lent} lent by a quiet one, {SpawnPushes} enemy-spawn pushes; "
                + $"{SensorReveals} sensor reveals; {SupplyTrips} resupply walks ({SupplyArrivals} arrived; out of rounds in a fight: {DryToSupply} broke off for one, {DryToCover} for cover); {SpawnChoices} spawn choices ({SpawnMoves} away from the first offered); {TrailMines} mines on vehicle routes");
        if (InteractStuck + InteractBailed + AssaultAdvanceTicks > 0)
            s.AppendLine($"  commit     {InteractStuck} times stayed at work with an enemy in sight, {InteractBailed} let go to fight, {AssaultAdvanceTicks} assault-advance ticks");
        if (Sessions.Sum() > 0)
            s.AppendLine($"  people     tonight {string.Join(", ", Sessions.Select((c, i) => c == 0 ? null : $"{c} {(SessionCondition)i}").Where(x => x is not null))}; "
                + $"agendas {string.Join(", ", Agendas.Select((c, i) => c == 0 ? null : $"{c} {(MatchAgenda)i}").Where(x => x is not null))}; "
                + $"hands {string.Join(", ", Hands.Select((c, i) => c == 0 ? null : $"{c} {(AimHandStyle)i}").Where(x => x is not null))}");
        if (Sessions.Sum() > 0)
            if (MateInLine + FriendlyHits + StartleShots > 0)
                s.AppendLine($"  friendly   a teammate in the line of fire {MateInLine} times ({FiredThrough} fired through, {MateHoldTicks / 30} s held), {FriendlyHits} hits from teammates, {StartleShots} startle reflex shots");
            s.AppendLine($"  tells      {DistractedPauses} distracted pauses, {ScoreboardChecks} scoreboard looks, {Startles} startle double-takes ({StartleTicks} ticks), {Rubbernecks} rubbernecks, {Fidgets} fidgets, "
                + $"{PanicSprays} panic sprays, {OrientBeats} orienting beats, {CrowdLeanTicks} crowd-lean ticks, {FriendTagAlongs} friend tag-alongs; {Grudges} grudges ({GrudgesSettled} settled), {AgendaBreakOffs} ratio break-offs; "
                + $"{Collapses} collapses ({CollapseResponses[1]} desperate, {CollapseResponses[2]} pull back, {CollapseResponses[3]} chaos); {ClanStacks} clan stacks; {VoluntaryLeaves} left of their own accord");
        if (FeltForward + FeltBack + OwnWalkTicks > 0)
            s.AppendLine($"  feelings   {FeltForward} pushed on, {FeltBack} shrank back; {OwnWalkTicks / 30} s of walking to work their own way, {OwnWalkStops} stops to look about; {OwnErrands} went off on their own business");
        if (OwnWays + FirstLineStays > 0)
            s.AppendLine($"  own ways   {OwnWays} chosen, {OwnWayFails} not found, {OwnWayNews} changed for the enemy on them, {OwnWayLost} lost; {FirstLineStays} stays at the line before an objective ({FirstLineTicks / 30} s), {FirstLineFedUp} had enough of it; {CarriedStays} went with a vehicle to bring in ({CarriedTicks / 30} s)");
        if (Plans.Sum() + PatrolLegs > 0)
        {
            s.AppendLine($"  plans      {string.Join(", ", Plans.Select((c, i) => c == 0 ? null : $"{c} {(PlanKind)i}").Where(x => x is not null))}; {PlansDone} came off, {PlansGivenUp} given up after dying at it; {PatrolLegs} walks round an objective");
            if (Plants + SteadyWaits > 0)
            s.AppendLine($"  steady     {Plants} times the feet were planted for a long shot, {SteadyWaits} updates waiting for the sight or the feet");
        s.AppendLine($"  fights     {string.Join(", ", FightStyles.Select((c, i) => c == 0 ? null : $"{c} {(FightStyle)i}").Where(x => x is not null))}; {LetBe} far enemies let be");
        }
        if (FeetChanges + NewcomerTicks > 0)
            s.AppendLine($"  feet       {FeetChanges} times another rule took over in a fight; newcomers {NewcomerTicks / 30} s of slow walking, {CornerStops} stops at a corner");
        foreach (var moment in Choices.GroupBy(x => x.Key.Moment))
            s.AppendLine($"  moment     {moment.Key}: " + string.Join("; ", moment.GroupBy(x => x.Key.Habit).Select(h =>
                $"{h.Key} ({h.Sum(x => x.Value)}) " + string.Join(", ", h.OrderByDescending(x => x.Value).Select(x => $"{100.0 * x.Value / h.Sum(y => y.Value):F0}% {x.Key.What}")))));
        if (RacePostures.Sum() + CarryStarts > 0)
            s.AppendLine($"  race       sides went ahead {RacePostures[1]} times, behind {RacePostures[2]}, level again {RacePostures[0]}; {CarryStarts} times set about a carried thing");
        if (WaysRebuilds > 0)
            s.AppendLine($"  new ways   {WaysRebuilds} times after a structure fell or shut: {WaysRebuildMs / WaysRebuilds:F0} ms each on a worker, slowest {WaysRebuildMsMax:F0}; the match itself held up for {WaysHeldMs:F1} ms in all, {WaysHeldMsMax:F1} at most");
        if (BarrierUpdates + BarrierRepaths + BarrierDriveReroutes + PhaseTransitions + VoteChoices + ReadyChoices + RematchChoices > 0)
            s.AppendLine($"  lifecycle  {BarrierUpdates} barrier updates ({BarrierRepaths} foot repaths, {BarrierDriveReroutes} drive reroutes); "
                + $"{PhaseTransitions} phase transitions; choices: {VoteChoices} votes, {ReadyChoices} ready, {RematchChoices} rematch ({RematchDeclines} declined)");
        if (FlowViewHits + FlowViewMisses + FlowRays + RestSamples + GlanceWallBlocked + RubberneckWallBlocked + MountStalls + ObjectiveNoRouteFallbacks > 0)
            s.AppendLine($"  flow       views {FlowViewHits} hits / {FlowViewMisses} misses ({FlowRays} rays); rest facing enemy "
                + $"{(RestSamples > 0 ? 100.0 * RestFacingEnemy / RestSamples : 0):F1}%, behind {(RestSamples > 0 ? 100.0 * RestLookingBehind / RestSamples : 0):F1}%; "
                + $"wall-blocked: {GlanceWallBlocked} glances, {RubberneckWallBlocked} rubbernecks; stalls: {MountStalls} mounts, {ObjectiveNoRouteFallbacks} objective fallbacks");
        if (ParachuteLandings + LadderClimbs + Vaults + SwimTicks > 0)
            s.AppendLine($"  traversal  {ParachuteLandings} canopy landings ({ParachuteSteeredM:F0} m steered); {LadderClimbs} ladder climbs ({LadderBails} bailed, {LadderGiveUps} given up, {LadderWaitTicks} ticks queued); "
                + $"{Vaults} vaults ({VaultHesitations} hesitant ticks); {SwimTicks} ticks swimming ({SwimShoreEscapes} shore escapes)");
        if (ConcealmentBlockedLooks + ConcealmentMuzzleBreaks + ConcealmentSuppressBursts > 0)
            s.AppendLine($"  conceal    {ConcealmentBlockedLooks} blocked looks, {ConcealmentMuzzleBreaks} muzzle breaks, {ConcealmentSuppressBursts} bush suppress bursts");
        long totalSent = CalloutsSent.Sum();
        if (totalSent + CalloutsReceived + CalloutsAnswered + PickupPauses > 0)
        {
            string sentKinds = totalSent == 0 ? "0 sent"
                : $"{totalSent} sent (" + string.Join(", ", CalloutsSent.Select((c, i) => c == 0 ? null : $"{c} {BotBrain.Protocol.CalloutNames.ToName((BotBrain.Protocol.CalloutKind)i)}").Where(x => x is not null)) + ")";
            s.AppendLine($"  callouts   {sentKinds}; {CalloutsReceived} received, {CalloutsAnswered} answered, {PickupPauses} pickup pauses");
        }
        if (MovesTried + MoveBursts > 0)
            s.AppendLine($"  moves      {MovesTried} special moves set out for, {MovesLanded} landed where they lead, {MovesMissed} gone wrong; {MoveBursts} dashes");
        if (ErrandDrives + WheelGunS > 0)
            s.AppendLine($"  wheels     {ErrandDrives} drives with no objective ({ErrandHunts} after an enemy); drivers' and pilots' guns fired {WheelGunS:F0} s");
        if (RacePasses > 0)
            s.AppendLine($"  racing     {RacePasses} checkpoints passed, {RaceFinishes} finished; {RaceOvertakes} went to pass, {RaceMistakes} braked late, {RaceBacks} went back for a missed one{(RaceDives > 0 ? $", {RaceDives} dived in late on purpose" : "")}");
        if (FlySeconds > 0)
            s.AppendLine($"  flying     {FlySeconds:F0} s, {TakeOffs} took off, {FlightPlans} ways planned, {AttackRuns} attack runs ({RunsBrokenOff} broken off), {FlyLandings} landed to get out");
        if (Faults > 0)
            s.AppendLine($"  FAULTS    {Faults} agent updates threw and were reset (a bug: read the link log)");
        string[] goals = ["none", "engage", "investigate", "go to zone", "hold", "roam", "hunt", "camp", "objective", "cover", "assist", "repair", "mount", "gun", "ride", "drive", "charge", "guard", "resupply", "carry"];
        long all = Math.Max(1, GoalTicks.Sum());
        s.Append("  goals      " + string.Join("  ", goals.Select((g, i) => GoalTicks[i] == 0 ? null
            : $"{g} {100.0 * GoalTicks[i] / all:F0}% (still {100.0 * GoalStill[i] / GoalTicks[i]:F0}%)").Where(x => x is not null)));
        return s.ToString();
    }

    /// <summary>VehicleRacingModule.DriveReasons.cs, VehicleRacingModule.WheelGun.cs.</summary>
    public long ErrandDrives, ErrandHunts;
    public double WheelGunS;
    /// <summary>VehicleRacingModule.Racing.cs.</summary>
    public long RacePasses, RaceFinishes, RaceOvertakes, RaceMistakes, RaceBacks, RaceDives;
    /// <summary>FlightModule.Flying.cs.</summary>
    public double FlySeconds;
    public long TakeOffs, FlightPlans, AttackRuns, RunsBrokenOff, FlyLandings;

    /// <summary>NavigationSystem.Moves.cs: special moves set out for, landed where they lead, gone wrong; dashes.</summary>
    public long MovesTried, MovesLanded, MovesMissed, MoveBursts;
}
