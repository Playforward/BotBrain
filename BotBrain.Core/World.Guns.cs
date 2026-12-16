using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Mounted guns and seats (the <c>turret</c> and <c>ride</c> control modes,
/// ATTACH-PROTOCOL 6.1 and 6.4). The body says which vehicle classes exist
/// (the manifest's <c>vehicles</c>), where each vehicle is (entities of kind
/// vehicle) and who sits where (a player's parent and seat); the brain decides
/// who gets on a gun and when to get off, and aims and fires a gun with the
/// same hands it aims on foot, through the gun's own turn curve and arc.
/// A game without vehicles never reaches any of this.
/// </summary>
public sealed partial class World
{
    /// <summary>A vehicle class with its seats laid out one by one.</summary>
    private sealed class VehicleClass(VehicleSpec spec)
    {
        public readonly VehicleSpec Spec = spec;
        public readonly List<string> Role = [];
        public readonly List<ControlMode> Mode = [];
        /// <summary>Index into the spec's guns, -1 none.</summary>
        public readonly List<int> Gun = [];
        /// <summary>Per seat: out of sight and fire inside the vehicle (a passenger's, or a seat the manifest calls shielded).</summary>
        public readonly List<bool> Inside = [];
    }

    /// <summary>One vehicle of the match, as last reported.</summary>
    private sealed class VehicleState
    {
        public uint Id;
        public int EntityIndex = -1;
        public VehicleClass Class = null!;
        /// <summary>Entity index of whoever is in each seat, -1 for nobody.</summary>
        public int[] Occupant = [];
        public double HurtAt = double.NegativeInfinity, HeavyHurtAt = double.NegativeInfinity, MovingAt = double.NegativeInfinity;
        /// <summary>When a bot last asked for its wheel (World.Driving.cs), and the objective (site) its last drive went for, -1 none.</summary>
        public double WheelClaimAt = double.NegativeInfinity;
        public int DriveSite = -1;
    }

    private readonly Dictionary<int, VehicleClass> _vehicleClasses = [];
    private readonly Dictionary<uint, int> _vehicleOf = [];
    private readonly List<VehicleState> _vehicleList = [];
    private readonly Dictionary<int, ItemSpec> _gunItems = [];

    /// <summary>A look curve: top yaw and pitch rates (rad/s), deadzone and the inverse of the curve's exponent.</summary>
    private LookTuning _footLook, _gunLook;
    private uint _gunBitFire;

    /// <summary>How far from a gun a bot on foot thinks of getting on it, metres [guess].</summary>
    private const float MountSearchRange = 30f;
    /// <summary>A gun's reach when its weapon names none, and the most any gun is fought out to, metres [guess].</summary>
    private const float GunReachDefault = 150f, GunReachMost = 150f;
    /// <summary>An enemy this close that the gun cannot be brought onto makes the gunner get off, metres [guess].</summary>
    private const float FlankRange = 12f;
    /// <summary>A vehicle moving faster than this is under way, m/s.</summary>
    private const float MovingSpeed = 1f;

    /// <summary>The manifest's turret mode and vehicle classes; nothing when the game has none.</summary>
    private void ReadVehicles(Manifest manifest, ControlModeSpec? foot)
    {
        _footLook = LookTuning.Of(foot?.Look ?? new LookSpec());
        _gunLook = _footLook;
        if (manifest.ControlModes.TryGetValue("turret", out ControlModeSpec? turret))
        {
            _gunLook = LookTuning.Of(turret.Look);
            _gunBitFire = BitOf(turret, "fire");
        }
        _driveMode = manifest.ControlModes.ContainsKey("drive");
        foreach (VehicleSpec spec in manifest.Vehicles)
        {
            VehicleClass c = new(spec);
            foreach (SeatSpec seat in spec.Seats)
            {
                ControlMode mode = seat.Mode switch { "turret" => ControlMode.Turret, "drive" => ControlMode.Drive, _ => ControlMode.Ride };
                // A gun seat is only one the brain takes when the gun has numbers and the game has the mode.
                int gun = seat.Gun is { } g && g >= 0 && g < spec.Guns.Count && turret is not null ? g : -1;
                for (int i = 0; i < Math.Max(1, seat.Count); i++)
                {
                    c.Role.Add(seat.Role);
                    c.Mode.Add(mode);
                    c.Gun.Add(gun);
                    c.Inside.Add(seat.Shielded || seat.Role == "passenger");
                }
            }
            _vehicleClasses[spec.Id] = c;
        }
        foreach (ItemSpec item in manifest.Items)
            _gunItems[item.Id] = item;
    }

    /// <summary>The look curve the agent's hands go through now: the gun's at a gun, else on foot's.</summary>
    private LookTuning LookOf(Agent a) => a.Mode == ControlMode.Turret ? _gunLook : _footLook;

    /// <summary>This tick's vehicles and who sits where. Runs after the entities are in, before the agents.</summary>
    private void IngestVehicles()
    {
        if (_vehicleClasses.Count == 0)
            return;
        foreach (VehicleState v in _vehicleList)
            v.EntityIndex = -1;
        for (int i = 0; i < _entityCount; i++)
        {
            if (_entitySeenTick[i] != _tick || _entities[i].Kind != EntityKind.Vehicle)
                continue;
            ref EntityRecord e = ref _entities[i];
            if (!_vehicleOf.TryGetValue(e.Id, out int k))
            {
                if (!_vehicleClasses.TryGetValue(e.Appearance, out VehicleClass? c))
                    continue;
                k = _vehicleList.Count;
                _vehicleOf[e.Id] = k;
                _vehicleList.Add(new VehicleState { Id = e.Id, Class = c, Occupant = new int[c.Role.Count] });
            }
            VehicleState v = _vehicleList[k];
            v.EntityIndex = i;
            Array.Fill(v.Occupant, -1);
            if ((e.Flags & EntityFlags.Alive) == 0)
                v.DriveSite = -1; // destroyed: back home when it comes back
            if (e.Vx * e.Vx + e.Vy * e.Vy > MovingSpeed * MovingSpeed)
                v.MovingAt = _now;
        }
        for (int i = 0; i < _entityCount; i++)
        {
            ref EntityRecord e = ref _entities[i];
            if (_entitySeenTick[i] != _tick || e.Kind != EntityKind.Player || (e.Flags & EntityFlags.InSeat) == 0
                || !_vehicleOf.TryGetValue(e.Parent, out int k))
                continue;
            VehicleState v = _vehicleList[k];
            if (e.Seat < v.Occupant.Length)
            {
                v.Occupant[e.Seat] = i;
                if ((e.Flags & EntityFlags.Human) != 0)
                    OnPlayerBoardedVehicle(e.Id, v.Id);
            }
        }
    }

    /// <summary>The agent's mode, seat and gun heat from its record; a change of mode starts or ends a seat.</summary>
    private void UpdateSeat(Agent a, ref AgentRecord record, bool alive)
    {
        ref EntityRecord me = ref _entities[a.EntityIndex];
        bool seated = (me.Flags & EntityFlags.InSeat) != 0 && me.Parent != 0;
        a.VehicleIndex = seated && _vehicleOf.TryGetValue(me.Parent, out int k) ? k : -1;
        a.SeatIndex = seated ? me.Seat : -1;
        if (record.ControlMode == ControlMode.Turret)
        {
            byte heat = (byte)(record.Cooldowns & 0xFF);
            bool locked = heat == TurretHeat.Locked;
            if (locked && !a.GunLocked)
                Stats.GunOverheats++;
            a.GunLocked = locked;
            a.GunHeat = locked ? 1f : heat / 254f;
        }
        if (record.ControlMode != a.Mode)
            OnModeChanged(a, record.ControlMode, seated ? me.Parent : 0, alive);
    }

    private void OnModeChanged(Agent a, ControlMode to, uint vehicle, bool alive)
    {
        ControlMode from = a.Mode;
        a.Mode = to;
        if (from == ControlMode.Drive)
            a.ClearDrive();
        a.NextPlanAt = 0;
        a.Path.Clear();
        a.HasSteer = false;
        a.HuntFlow = null;
        a.HasSeatCommand = false;
        a.Interacting = false;
        a.NeedsDecision = true;
        EndCamp(a);
        if (to == ControlMode.Turret)
        {
            Stats.GunnerSeats++;
            a.SeatedAt = a.GunBusyAt = _now;
            SetGoal(a, Goal.Gun);
            a.GunCooling = false;
            a.GunScanUntil = 0;
            a.SeatVehicleId = vehicle;
            a.MountVehicle = 0;
        }
        else if (to == ControlMode.Drive)
            StartDriving(a, vehicle); // World.Driving.cs
        else if (to == ControlMode.Ride)
        {
            Stats.RideSeats++;
            a.SeatedAt = _now;
            SetGoal(a, Goal.Ride);
            a.SeatVehicleId = vehicle;
            a.MountVehicle = 0;
            // How long it sits in a vehicle that is going nowhere before getting out [guess].
            a.RideBeat = a.SimRng.Range(0.6f, 2.5f);
        }
        if (to is ControlMode.Turret or ControlMode.Ride && vehicle != 0)
        {
            OnPlayerBoardedVehicle(a.EntityId, vehicle);
            if (_vehicleOf.TryGetValue(vehicle, out int vk))
            {
                VehicleState veh = _vehicleList[vk];
                for (int s = 0; s < veh.Occupant.Length; s++)
                {
                    if (veh.Occupant[s] >= 0 && veh.Class.Role[s] == "driver" && _entities[veh.Occupant[s]].Id != a.EntityId)
                        ScheduleThanks(a, _entities[veh.Occupant[s]].Id);
                }
            }
        }
        if (to is not (ControlMode.Turret or ControlMode.Drive or ControlMode.Ride))
        {
            if (alive && from is ControlMode.Turret or ControlMode.Ride or ControlMode.Drive && a.SeatVehicleId != 0)
            {
                // Not straight back on the thing it just left [guess].
                a.LeftVehicle = a.SeatVehicleId;
                a.LeftVehicleUntil = _now + a.SimRng.Range(20f, 40f);
            }
            a.SeatVehicleId = 0;
            a.GunLocked = false;
            a.GunHeat = 0;
            if (a.Goal is Goal.Gun or Goal.Ride or Goal.Engage or Goal.Drive)
                SetGoal(a, Goal.None);
            a.ClearDrive();
        }
    }

    /// <summary>A hit on a vehicle: remembered for its gunner's getting off. True when it was a vehicle.</summary>
    private bool OnVehicleDamage(ref EventRecord e)
    {
        if (!_vehicleOf.TryGetValue(e.A, out int k))
            return false;
        VehicleState v = _vehicleList[k];
        v.HurtAt = _now;
        float health = VehicleHealth(v);
        if (e.Value >= CalloutT.PickupAbortDamage || (!float.IsNaN(health) && health < CalloutT.PickupAbortHealthBelow))
            v.HeavyHurtAt = _now;
        return true;
    }

    /// <summary>A player in a passenger seat or a shielded one: inside the vehicle, out of anyone's sight and fire.</summary>
    private bool Riding(int index)
    {
        ref EntityRecord e = ref _entities[index];
        return _vehicleOf.TryGetValue(e.Parent, out int k) && e.Seat < _vehicleList[k].Class.Inside.Count
            && _vehicleList[k].Class.Inside[e.Seat];
    }

    private Vector3 VehicleAt(VehicleState v) => new(_entities[v.EntityIndex].X, _entities[v.EntityIndex].Y, _entities[v.EntityIndex].Z);

    private bool VehicleAlive(VehicleState v) => v.EntityIndex >= 0 && (_entities[v.EntityIndex].Flags & EntityFlags.Alive) != 0;

    private bool HasDriver(VehicleState v)
    {
        for (int s = 0; s < v.Occupant.Length; s++)
            if (v.Occupant[s] >= 0 && v.Class.Role[s] == "driver")
                return true;
        return false;
    }

    private bool HasHumanDriver(VehicleState v)
    {
        for (int s = 0; s < v.Occupant.Length; s++)
            if (v.Occupant[s] >= 0 && v.Class.Role[s] == "driver" && (_entities[v.Occupant[s]].Flags & EntityFlags.Human) != 0)
                return true;
        return false;
    }

    private bool HasBuddyOrRespectedDriver(Agent a, VehicleState v)
    {
        for (int s = 0; s < v.Occupant.Length; s++)
        {
            int occ = v.Occupant[s];
            if (occ < 0 || v.Class.Role[s] != "driver")
                continue;
            if (_entities[occ].Team != a.Team)
                continue;
            if (a.Party >= 0 && _agentOfEntity[occ] >= 0 && _agents[_agentOfEntity[occ]].Party == a.Party)
                return true;
            uint driverId = _entities[occ].Id;
            if (EdgeOf(a, driverId, RelationKind.Friend) >= 0.4f || EdgeOf(a, driverId, RelationKind.Respect) >= 0.35f)
                return true;
        }
        return false;
    }

    /// <summary>Whether a passenger seat is free.</summary>
    private static bool FreeRide(VehicleState v)
    {
        for (int s = 0; s < v.Occupant.Length; s++)
            if (v.Occupant[s] < 0 && v.Class.Role[s] == "passenger")
                return true;
        return false;
    }

    /// <summary>The first free seat with a gun the brain can work, -1 none.</summary>
    private static int FreeGunSeat(VehicleState v)
    {
        for (int s = 0; s < v.Occupant.Length; s++)
            if (v.Occupant[s] < 0 && v.Class.Gun[s] >= 0 && v.Class.Mode[s] == ControlMode.Turret)
                return s;
        return -1;
    }

    private GunSpec? GunOf(Agent a) =>
        (uint)a.VehicleIndex < (uint)_vehicleList.Count && _vehicleList[a.VehicleIndex].Class is { } c
            && (uint)a.SeatIndex < (uint)c.Gun.Count && c.Gun[a.SeatIndex] >= 0 ? c.Spec.Guns[c.Gun[a.SeatIndex]] : null;

    /// <summary>How far a gun is worth fighting with: its weapon's range band, capped [guess].</summary>
    private float GunReach(GunSpec? gun)
    {
        if (gun is null || gun.Items.Count == 0 || !_gunItems.TryGetValue(gun.Items[0], out ItemSpec? item) || item.RangeM.Length < 2)
            return GunReachDefault;
        return MathF.Min(item.RangeM[1], GunReachMost);
    }

    /// <summary>Whether the team has met the enemy within a gun's reach of a place lately.</summary>
    private bool FightNear(byte team, Vector2 at, float reach, double within)
    {
        foreach (Contact c in _contacts)
            if (c.Team == team && _now - c.At < within && Vector2.DistanceSquared(c.Position, at) < reach * reach)
                return true;
        return false;
    }

    /// <summary>
    /// Whether a site its team defends lies near a place: its own and still
    /// in play (being guarded, held, or calm). Not a site locked for good,
    /// nor one of the enemy's: until 2026-12-15 anything but "take it"
    /// counted, so an attacking side's defender seats manned every fixed gun
    /// near the sites they had already taken (locked, nothing to defend) and
    /// near enemy sites not yet open. Live, 2026-12-15: the attackers
    /// had 15–25 bots on guns at a time, the defenders 3–5, and the attack
    /// stalled at the last pair for 24 minutes.
    /// </summary>
    private bool DefendsNear(Agent a, Vector2 at, float range)
    {
        if (a.Role != Role.Defender)
            return false;
        for (int i = 0; i < _sites.Length; i++)
            if (StanceOf(i, a.Team) is Stance.Guard or Stance.Hold or Stance.Calm
                && Vector2.DistanceSquared(_sites[i].Position, at) < range * range)
                return true;
        return false;
    }

    private void AskSeat(Agent a, uint vehicle, float seat, float role = float.NaN)
    {
        a.HasSeatCommand = true;
        a.SeatCommandRecord = new CommandRecord { Slot = (ushort)a.Slot, Kind = CommandKind.Seat, Id = 0, TargetEntity = vehicle, X = seat, Y = role, Z = float.NaN };
        a.SeatAskedAt = _now;
        Stats.SeatAsks++;
    }

    private void GetOff(Agent a, GunLeave why)
    {
        if (_now - a.SeatAskedAt < 1.5)
            return;
        AskSeat(a, 0, float.NaN);
        Stats.GunLeaves[(int)why]++;
    }

    // ---- on foot: getting on a gun --------------------------------------

    /// <summary>
    /// On foot and not fighting: a free gun of its own team close by is taken
    /// when it is worth it — a person is driving the vehicle (riding along),
    /// the team has met the enemy within the gun's reach lately, or it is a
    /// fixed gun by an objective the bot defends — and the player likes guns
    /// (<see cref="Persona.GunLove"/>). True while it is walking to one.
    /// </summary>
    private bool ConsiderGun(Agent a, Vector2 position)
    {
        if (_vehicleList.Count == 0 || (_gunBitFire == 0 && !_driveMode))
            return false;
        if (a.Goal == Goal.Mount)
        {
            if (MountStillGood(a))
                return true;
            EndMount(a, ban: false);
        }
        if (_now < a.NextGunThinkAt || a.Interacting)
            return false;
        a.NextGunThinkAt = _now + a.SimRng.Range(4f, 8f);
        VehicleState? best = null;
        int bestSeat = -1;
        float bestWant = 0;
        foreach (VehicleState v in _vehicleList)
        {
            if (!VehicleAlive(v) || _entities[v.EntityIndex].Team != a.Team || (v.Id == a.LeftVehicle && _now < a.LeftVehicleUntil))
                continue;
            // A vehicle to bring in that its side cannot bring in yet (or any more) is shut to everyone (2026-12-02: the game refuses its seats).
            if (CarrySiteOf(v) >= 0 && !Deliverable(v, out _))
                continue;
            Vector2 at = Flat(VehicleAt(v));
            float d = Vector2.Distance(position, at);
            if (d > MountSearchRange)
                continue;
            // A free wheel far from the fight (World.Driving.cs).
            float wheel = WheelWant(a, v, d);
            if (wheel > bestWant)
            {
                bestWant = wheel;
                best = v;
                bestSeat = DriverSeat(v.Class);
            }
            if (_gunBitFire == 0)
                continue;
            int seat = FreeGunSeat(v);
            bool buddyDriver = v.Class.Spec.Moves && HasBuddyOrRespectedDriver(a, v);
            bool rideAlong = v.Class.Spec.Moves && (HasHumanDriver(v) || buddyDriver);
            float want;
            if (seat < 0)
            {
                // No gun free: a person or buddy driving its side's vehicle close by still gets a passenger.
                float maxPassDist = buddyDriver ? 35f : 15f;
                if (!rideAlong || d > maxPassDist || !FreeRide(v))
                    continue;
                want = (0.25f + 0.2f * a.P.Obedience) * (buddyDriver ? 1.8f : 1f);
            }
            else
            {
                float reach = GunReach(v.Class.Spec.Guns[v.Class.Gun[seat]]);
                // A fixed gun by an objective it defends, or by the structure it holds (World.Front.cs: a bunker's gun, 2026-12-05).
                bool holds = !v.Class.Spec.Moves && (uint)a.HoldSite < (uint)_repairs.Length && Vector2.Distance(_repairs[a.HoldSite].Position, at) < 30f;
                bool defend = !v.Class.Spec.Moves && (DefendsNear(a, at, 60f) || holds);
                bool useful = FightNear(a.Team, at, reach, 30);
                if (!rideAlong && !defend && !useful)
                    continue;
                // [guess throughout] riding with a person/buddy is the strongest pull, then a gun by its own objective.
                float gunLove = Math.Clamp(a.P.GunLove + (a.Mood == Mood.Sulky ? 0.35f : 0f) + (a.P.Archetype == PlayArchetype.Gearhead ? 0.2f : 0f)
                    + (TurretGrind(a) ? 0.6f : 0f), 0f, 1.25f); // grinding gun kills (World.Challenges.cs)
                want = gunLove * (rideAlong ? (buddyDriver ? 1.8f : 1.4f) : holds ? 1.6f : defend ? 1.1f : 0.8f) * (1f - 0.5f * d / MountSearchRange)
                    * (v.Class.Spec.Moves ? VehicleDevoteeMult(a) : 1f);
            }
            if (want > bestWant)
            {
                bestWant = want;
                best = v;
                bestSeat = seat;
            }
        }
        if (best is null || a.SimRng.NextFloat() >= bestWant)
            return false;
        Vector3 place = VehicleAt(best);
        (Vector2 stand, float standZ, _) = StandFor(Flat(place), place.Z, best.Class.Spec.ReachM);
        // A fixed gun up on a structure (a bunker's, 4.5 m up, the structure solid on the map): manned from the
        // floor below it that joins the map, within its reach across and 6 m down [guess], as the body allows.
        for (float down = 1.5f; !best.Class.Spec.Moves && down <= FixedGunBelow
             && (Vector2.Distance(stand, Flat(place)) > best.Class.Spec.ReachM || !Connected(new Vector3(stand, standZ))); down += 1.5f)
            (stand, standZ, _) = StandFor(Flat(place), place.Z - down, best.Class.Spec.ReachM);
        if (Vector2.Distance(stand, Flat(place)) > best.Class.Spec.ReachM)
            return false; // nowhere to stand within reach of it
        if (bestSeat >= 0 && best.Class.Role[bestSeat] == "driver")
        {
            best.WheelClaimAt = _now;
            Stats.WheelAsksOnFoot++;
        }
        SetGoal(a, Goal.Mount);
        a.MountVehicle = best.Id;
        a.MountSeat = bestSeat;
        a.MountStand = stand;
        a.MountStandZ = standZ;
        a.MountSince = _now;
        a.Vehicle.MountBestDist = float.MaxValue;
        a.Vehicle.MountBestAt = _now;
        a.HasSteer = false;
        a.Path.Clear();
        a.HuntFlow = null;
        EndCamp(a);
        Stats.MountsStarted++;
        return true;
    }

    private bool MountStillGood(Agent a)
    {
        if (!_vehicleOf.TryGetValue(a.MountVehicle, out int k))
            return false;
        VehicleState v = _vehicleList[k];
        if (!VehicleAlive(v) || _now - a.MountSince >= 30)
            return false;
        if (a.MountSeat < 0)
            return FreeRide(v); // any passenger seat
        return (uint)a.MountSeat < (uint)v.Occupant.Length && (v.Occupant[a.MountSeat] < 0 || v.Occupant[a.MountSeat] == a.EntityIndex);
    }

    private void EndMount(Agent a, bool ban)
    {
        if (ban && a.MountVehicle != 0)
        {
            a.LeftVehicle = a.MountVehicle;
            a.LeftVehicleUntil = _now + FlowT.MountBanS;
        }
        a.MountVehicle = 0;
        a.MountSeat = -1;
        if (a.Goal == Goal.Mount)
            SetGoal(a, Goal.None);
        a.HasSteer = false;
        a.Path.Clear();
        a.NeedsDecision = true;
    }

    /// <summary>The walk to a gun's stand (Travel), then the ask for the seat, eyes on the gun.</summary>
    internal void MountSkill(Agent a, ref EntityRecord me, Vector2 position)
    {
        if (!MountStillGood(a))
        {
            if (a.MountSeat >= 0 && _vehicleOf.TryGetValue(a.MountVehicle, out int vk))
            {
                VehicleState stolen = _vehicleList[vk];
                if (VehicleAlive(stolen) && a.MountSeat < stolen.Occupant.Length)
                {
                    int thief = stolen.Occupant[a.MountSeat];
                    if (thief >= 0 && thief != a.EntityIndex && _entities[thief].Team == a.Team
                        && Vector2.Distance(position, Flat(VehicleAt(stolen))) <= 12f)
                    {
                        Relate(a, _entities[thief].Id, -VehicleStealFriend, VehicleStealAnger, 0, default, 0);
                        LookToward(a, VehicleAt(stolen) + new Vector3(0, 0, 1.2f));
                    }
                }
            }
            EndMount(a, ban: false);
            return;
        }
        VehicleState v = _vehicleList[_vehicleOf[a.MountVehicle]];
        Vector3 place = VehicleAt(v);
        float d = Vector2.Distance(position, Flat(place));
        float reach = v.Class.Spec.ReachM;
        if (d < a.Vehicle.MountBestDist - FlowT.MountProgressDeltaM)
        {
            a.Vehicle.MountBestDist = d;
            a.Vehicle.MountBestAt = _now;
        }
        else if (d > reach && _now - a.Vehicle.MountBestAt >= FlowT.MountStallTimeoutS)
        {
            Stats.MountStalls++;
            EndMount(a, ban: true);
            return;
        }
        if (d <= reach * 0.85f || (d <= reach && Vector2.Distance(position, a.MountStand) < 0.8f))
        {
            a.Intent.Move = default;
            a.Intent.Speed = 0;
            a.Intent.Sprint = false;
            a.Intent.HasLook = true;
            a.Intent.LookPoint = place + new Vector3(0, 0, 1f);
            a.StuckReference = position;
            a.StuckCheckAt = _now + 1;
            if (_now - a.SeatAskedAt > 1.2)
            {
                if (a.MountSeat >= 0)
                    AskSeat(a, v.Id, a.MountSeat);
                else
                    AskSeat(a, v.Id, float.NaN, SeatCommand.AnyPassenger);
            }
            // Asked three times or so and still on foot: the body says no.
            if (_now - a.MountSince > 6 && _now - a.SeatAskedAt < 0.1 && a.SimRng.NextFloat() < 0.3f)
                EndMount(a, ban: true);
            return;
        }
        // A vehicle that has moved off its stand: a new stand by where it is now.
        if (Vector2.Distance(a.MountStand, Flat(place)) > reach + 2f)
        {
            (Vector2 stand, float standZ, _) = StandFor(Flat(place), place.Z, reach);
            a.MountStand = stand;
            a.MountStandZ = standZ;
            a.HasSteer = false;
            a.Path.Clear();
        }
        Travel(a, ref me, position);
        if (d < 10f)
            a.Intent.Sprint = false;
    }

    private bool MountSteer(Agent a, Vector2 position)
    {
        if (RouteTo(a, position, a.MountStand, a.MountStandZ))
            return true;
        EndMount(a, ban: true);
        return false;
    }

    // ---- seated: staying, fighting, getting off -------------------------

    /// <summary>
    /// The decision of an agent in a seat. Riding: stay while the vehicle is
    /// under way; in one going nowhere, take its free gun if it likes guns,
    /// else get out after a beat. At a gun: fight what is in its arc and
    /// reach; get off when the gun is useless (nothing for a while), about to
    /// go (hurt badly and still being hit), or flanked (an enemy close by the
    /// gun cannot be brought onto).
    /// </summary>
    private void DecideSeated(Agent a, Vector2 position)
    {
        if ((uint)a.VehicleIndex >= (uint)_vehicleList.Count)
        {
            SetGoal(a, a.Mode switch { ControlMode.Turret => Goal.Gun, ControlMode.Drive => Goal.Drive, _ => Goal.Ride });
            return; // the body has not placed it yet
        }
        VehicleState v = _vehicleList[a.VehicleIndex];
        if (v.EntityIndex < 0)
            return;
        RelateVehicleCrew(a, v);
        if (a.Mode == ControlMode.Drive)
        {
            DecideDriving(a, v, position); // World.Driving.cs
            return;
        }
        bool underWay = _now - v.MovingAt < 1.0 && HasDriver(v);
        if (a.Mode != ControlMode.Turret)
        {
            SetGoal(a, Goal.Ride);
            if (underWay)
            {
                a.RideMovingAt = _now;
                return;
            }
            if (_now - a.SeatAskedAt < 1.5)
                return;
            // Nobody at the wheel of a vehicle far from the fight: perhaps this rider drives (World.Driving.cs).
            if (RiderTakesWheel(a, v))
                return;
            // A gun free right there: the gun-lovers and the defenders take it [guess at the shares].
            int seat = FreeGunSeat(v);
            if (seat >= 0 && _now - a.SeatedAt > 0.4 && a.RideBeat > 0)
            {
                Vector2 at = Flat(VehicleAt(v));
                bool defend = !v.Class.Spec.Moves && DefendsNear(a, at, 60f);
                float want = Math.Clamp(0.25f + 0.7f * a.P.GunLove + (defend ? 0.25f : 0f), 0f, 0.95f);
                // One roll per seat: a no stands.
                bool take = a.SimRng.NextFloat() < want;
                if (take)
                {
                    AskSeat(a, v.Id, seat);
                    return;
                }
                a.RideBeat = -a.RideBeat; // decided: not the gun this time
            }
            double since = Math.Max(a.SeatedAt, a.RideMovingAt);
            // With a driver aboard, or one climbing in, it waits a while for the vehicle to go [guess].
            float beat = MathF.Abs(a.RideBeat) + (DriverComing(v) ? 10f : 0f);
            // If a moving vehicle has been stalled in front of an enemy roadblock/gate, get out to clear it.
            if (v.Class.Spec.Moves && _now - since > 4 && BlockingEnemyStructure(a.Team, Flat(VehicleAt(v)), 20f) >= 0)
            {
                a.NextChargeThinkAt = _now;
                GetOff(a, GunLeave.Stopped);
                return;
            }
            // Seated in something that never goes (MAG's bunker, where one spawns): out by an exit at once, as a
            // person picks one (2026-12-05: sandbox riders sat 14% of their time) [guess: 1.5 s at most].
            if (!v.Class.Spec.Moves)
                beat = MathF.Min(beat, 1.5f);
            if (_now - since > beat)
                GetOff(a, GunLeave.Stopped);
            return;
        }

        GunSpec? gun = GunOf(a);
        float reach = GunReach(gun);
        ref EntityRecord vehicle = ref _entities[v.EntityIndex];
        // About to go: badly hurt and still being hit. The steadier stay longer [guess].
        float health = vehicle.Health / 254f;
        if (vehicle.Health != 255 && health < 0.3f + 0.3f * (0.5f - a.P.Nerve) && _now - v.HurtAt < 3)
        {
            GetOff(a, GunLeave.Losing);
            return;
        }
        int target = -1;
        float nearest = float.MaxValue;
        bool flanked = false;
        for (int t = 0; t < MaxTracks; t++)
        {
            ref Track track = ref a.Tracks[t];
            if (track.State is not (TrackState.Visible or TrackState.Lost) || (track.State == TrackState.Lost && _now - track.SeenAt > 3))
                continue;
            Vector3 at = new(track.Position, track.Height + ChestHeight);
            float d = Vector2.Distance(track.Position, position);
            bool aimable = gun is not null && InArc(a, gun, at, 0.05f);
            if (!aimable && d < FlankRange)
                flanked = true;
            if (track.State != TrackState.Visible || !aimable || d > reach)
                continue;
            if (d < nearest)
            {
                nearest = d;
                target = t;
            }
            a.GunBusyAt = _now;
        }
        // An enemy vehicle for a gun meant for them: laid on unless a person is close in the arc (World.Armour.cs).
        if (gun is not null && GunHurtsVehicles(gun) && (target < 0 || nearest > GunPersonFirst)
            && GunVehicleTarget(a, gun, reach, position) is int vehicleTarget and >= 0)
        {
            a.GunVehicle = vehicleTarget;
            SetGoal(a, Goal.Gun);
            a.GunBusyAt = _now;
            return;
        }
        a.GunVehicle = -1;
        if (target >= 0)
        {
            AddContact(a.Team, a.Tracks[target].Position);
            SetGoal(a, Goal.Engage);
            a.TargetTrack = target;
            a.TargetEntity = a.Tracks[target].Entity;
            return;
        }
        // Someone too close under the gun: off to fight on foot, unless a person is
        // driving or the vehicle is going: the driver gets it clear, and a bot that
        // jumped off would be left behind (a gunner once left a person's moving
        // APC 4.7 s after getting on).
        if (flanked && !underWay && !HasHumanDriver(v))
        {
            GetOff(a, GunLeave.Flanked);
            return;
        }
        if (underWay || FightNear(a.Team, position, reach, 10))
            a.GunBusyAt = _now;
        // Useless: nothing to shoot at or hear for a while. Campers and gun-lovers sit longer [guess].
        double quiet = 20 + 40 * a.P.Camper + 25 * a.P.GunLove;
        if (_now - a.GunBusyAt > quiet)
        {
            GetOff(a, GunLeave.Quiet);
            return;
        }
        // A fight held through a blink, as on foot.
        if (a.Goal == Goal.Engage && FindTrack(a, a.TargetEntity) is int held && held >= 0
            && a.Tracks[held].State == TrackState.Lost && _now - a.Tracks[held].SeenAt < 1.5)
        {
            a.TargetTrack = held;
            return;
        }
        SetGoal(a, Goal.Gun);
    }

    /// <summary>Whether the gun can be brought onto a point: inside its yaw and pitch arc, with a little slack (radians).</summary>
    private bool InArc(Agent a, GunSpec gun, Vector3 point, float slack)
    {
        ref EntityRecord me = ref _entities[a.EntityIndex];
        Vector3 d = point - new Vector3(me.X, me.Y, me.Z + EyeHeight);
        float yaw = MathF.Atan2(d.Y, d.X);
        float pitch = MathF.Atan2(d.Z, MathF.Sqrt(d.X * d.X + d.Y * d.Y));
        if (pitch < gun.PitchDeg[0] * MathF.PI / 180f - slack || pitch > gun.PitchDeg[^1] * MathF.PI / 180f + slack)
            return false;
        if (gun.YawDeg is not [float lo, .., float hi] || (uint)a.VehicleIndex >= (uint)_vehicleList.Count)
            return true;
        int vi = _vehicleList[a.VehicleIndex].EntityIndex;
        float rel = vi < 0 ? 0 : WrapAngle(yaw - _entities[vi].Yaw);
        return rel >= lo * MathF.PI / 180f - slack && rel <= hi * MathF.PI / 180f + slack;
    }

    /// <summary>
    /// The skill of an agent in a seat: no feet. At a gun, the on-foot fight's
    /// aim and trigger (Engage) or a watch over the arc, the look kept inside
    /// the gun's arc, and fire held back to let the gun cool, by discipline: a
    /// rookie fires on into the lockout.
    /// </summary>
    internal void SeatedSkill(Agent a, ref EntityRecord me, Vector2 position, float dt)
    {
        a.Interacting = false;
        if (a.Mode == ControlMode.Drive)
        {
            DriveSkill(a, ref me, position, dt); // World.Driving.cs
            return;
        }
        if (a.Mode != ControlMode.Turret)
        {
            Stats.RideSeconds += dt;
            LookAround(a, ref me, position);
            return;
        }
        Stats.GunSeconds += dt;
        if (a.Goal == Goal.Engage)
        {
            Stats.GunFightSeconds += dt;
            Engage(a, ref me, position);
        }
        else if (a.GunVehicle >= 0)
            GunAtVehicle(a, ref me, position, dt); // World.Armour.cs
        else
            GunScan(a, ref me, position);
        a.Intent.Move = default;
        a.Intent.Speed = 0;
        a.Intent.Sprint = a.Intent.Reload = a.Intent.Interact = a.Intent.UseItem = false;
        if (GunOf(a) is { } gun && a.Intent.HasLook)
            a.Intent.LookPoint = IntoArc(a, gun, a.Intent.LookPoint);
        // Heat: a careful gunner stops short of the lock and lets it cool; a rookie runs into it [guess].
        float stopAt = a.P.Savvy < 0.3f ? 2f : 0.95f - 0.3f * a.P.BurstDiscipline;
        float resumeAt = MathF.Max(0.05f, stopAt - 0.45f);
        if (a.GunHeat >= stopAt)
            a.GunCooling = true;
        else if (a.GunCooling && a.GunHeat <= resumeAt)
            a.GunCooling = false;
        if (a.GunLocked || a.GunCooling)
            a.Intent.Fire = false;
        if (a.Intent.Fire)
            Stats.GunFireSeconds += dt;
    }

    /// <summary>Watching the arc: rests on where the team last met the enemy within reach, else sweeps about the gun's facing.</summary>
    private void GunScan(Agent a, ref EntityRecord me, Vector2 position)
    {
        if (a.GunScanUntil == 0)
        {
            a.GunScanYaw = me.Yaw;
            a.GunScanUntil = _now + a.SimRng.Range(1.5f, 3f);
        }
        else if (_now >= a.GunScanUntil)
        {
            GunSpec? gun = GunOf(a);
            float reach = GunReach(gun);
            float center = me.Yaw;
            double freshest = double.NegativeInfinity;
            foreach (Contact c in _contacts)
            {
                if (c.Team != a.Team || _now - c.At > 30 || c.At <= freshest || Vector2.DistanceSquared(c.Position, position) > reach * reach)
                    continue;
                freshest = c.At;
                center = MathF.Atan2(c.Position.Y - position.Y, c.Position.X - position.X);
            }
            if (double.IsNegativeInfinity(freshest) && gun?.YawDeg is [float lo, .., float hi] && (uint)a.VehicleIndex < (uint)_vehicleList.Count
                && _vehicleList[a.VehicleIndex].EntityIndex is int vi and >= 0)
                center = _entities[vi].Yaw + (lo + hi) * 0.5f * MathF.PI / 180f;
            a.GunScanYaw = center + a.SimRng.Gaussian() * (double.IsNegativeInfinity(freshest) ? 0.7f : 0.25f);
            a.GunScanUntil = _now + a.SimRng.Range(1.5f, 4f) * (1.3f - 0.6f * a.P.ScanHabit);
        }
        Vector2 drift = EyeDrift(a);
        a.Intent.HasLook = true;
        a.Intent.LookPoint = LookAlong(position, me.Z, a.GunScanYaw + drift.X, a.P.EyeLine + drift.Y);
    }

    /// <summary>A look point brought inside the gun's arc, at the same distance.</summary>
    private Vector3 IntoArc(Agent a, GunSpec gun, Vector3 point)
    {
        ref EntityRecord me = ref _entities[a.EntityIndex];
        Vector3 eye = new(me.X, me.Y, me.Z + EyeHeight);
        Vector3 d = point - eye;
        float flat = MathF.Sqrt(d.X * d.X + d.Y * d.Y);
        float range = MathF.Max(1f, d.Length());
        float yaw = MathF.Atan2(d.Y, d.X);
        float pitch = Math.Clamp(MathF.Atan2(d.Z, flat), gun.PitchDeg[0] * MathF.PI / 180f, gun.PitchDeg[^1] * MathF.PI / 180f);
        if (gun.YawDeg is [float lo, .., float hi] && (uint)a.VehicleIndex < (uint)_vehicleList.Count && _vehicleList[a.VehicleIndex].EntityIndex is int vi and >= 0)
        {
            float facing = _entities[vi].Yaw;
            yaw = facing + Math.Clamp(WrapAngle(yaw - facing), lo * MathF.PI / 180f, hi * MathF.PI / 180f);
        }
        return eye + new Vector3(MathF.Cos(yaw) * MathF.Cos(pitch), MathF.Sin(yaw) * MathF.Cos(pitch), MathF.Sin(pitch)) * range;
    }

    /// <summary>Puts this tick's seat command, if any, beside the controls.</summary>
    private static void EmitSeat(Agent a, ActFrame act)
    {
        if (!a.HasSeatCommand)
            return;
        act.AddCommand(a.SeatCommandRecord);
        a.HasSeatCommand = false;
    }
}

/// <summary>Why a bot got off a gun or out of a seat (BrainStats.GunLeaves).</summary>
internal enum GunLeave : byte
{
    None,
    /// <summary>Nothing to shoot at or hear for a while.</summary>
    Quiet,
    /// <summary>The gun was badly hurt and still being hit.</summary>
    Losing,
    /// <summary>An enemy close by that the gun could not be brought onto.</summary>
    Flanked,
    /// <summary>A passenger in a vehicle that went nowhere.</summary>
    Stopped,
}
