using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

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

/// <summary>
/// Mounted guns and seats (the <c>turret</c> and <c>ride</c> control modes,
/// ATTACH-PROTOCOL 6.1 and 6.4). The body says which vehicle classes exist
/// (the manifest's <c>vehicles</c>), where each vehicle is (entities of kind
/// vehicle) and who sits where (a player's parent and seat); the brain decides
/// who gets on a gun and when to get off, and aims and fires a gun with the
/// same hands it aims on foot, through the gun's own turn curve and arc.
/// A game without vehicles never reaches any of this.
/// </summary>
internal sealed partial class VehicleRacingModule
{
    internal readonly Dictionary<int, ItemSpec> GunItems = [];

    /// <summary>A look curve: top yaw and pitch rates (rad/s), deadzone and the inverse of the curve's exponent.</summary>
    internal LookTuning FootLook, _gunLook;
    internal uint GunBitFire;

    /// <summary>How far from a gun a bot on foot thinks of getting on it, metres [guess].</summary>
    private float MountSearchRange => Scaled(30f);
    /// <summary>A gun's reach when its weapon names none, and the most any gun is fought out to, metres [guess].</summary>
    private const float GunReachDefault = 150f, GunReachMost = 150f;
    /// <summary>An enemy this close that the gun cannot be brought onto makes the gunner get off, metres [guess].</summary>
    private const float FlankRange = 12f;
    /// <summary>A vehicle moving faster than this is under way, m/s.</summary>
    private const float MovingSpeed = 1f;

    /// <summary>The manifest's turret mode and vehicle classes; nothing when the game has none.</summary>
    internal void ReadVehicles(Manifest manifest, ControlContract? foot)
    {
        FootLook = LookTuning.Of(foot?.Look ?? new LookSpec()) with { AimTime = PaceT.AimTime };
        _gunLook = FootLook;
        ControlContract? turret = Ctx.Controls.Contract(ControlMode.Turret);
        if (turret is not null)
        {
            _gunLook = LookTuning.Of(turret.Look);
            GunBitFire = BitOf(turret, "fire");
        }
        _driveMode = Ctx.Controls.Contract(ControlMode.Drive) is not null;
        foreach (VehicleSpec spec in manifest.Vehicles)
        {
            ReadRefills(spec); // VehicleRacingModule.Refill.cs
            VehicleClass c = new(spec);
            foreach (SeatSpec seat in spec.Seats)
            {
                ControlMode mode = Ctx.Controls.KindOf(seat.Mode);
                // A gun seat is only one the brain takes when the gun has numbers and the game has the mode.
                int gun = seat.Gun is { } g && g >= 0 && g < spec.Guns.Count && (turret is not null || mode is ControlMode.Drive or ControlMode.Fly) ? g : -1;
                for (int i = 0; i < Math.Max(1, seat.Count); i++)
                {
                    c.Role.Add(seat.Role);
                    c.Mode.Add(mode);
                    c.Gun.Add(gun);
                    c.Inside.Add(seat.Shielded || seat.Role == "passenger");
                }
            }
            Ctx.VehicleClasses[spec.Id] = c;
        }
        foreach (ItemSpec item in Ctx.ManifestItems)
            GunItems[item.Id] = item;
        ReadWheels(); // VehicleRacingModule.Handling.cs
    }

    /// <summary>The look curve the agent's hands go through now: the gun's at a gun, else on foot's.</summary>
    internal LookTuning LookOf(Agent a) => a.Vehicle.Mode == ControlMode.Turret ? _gunLook : FootLook;

    /// <summary>This tick's vehicles and who sits where. Runs after the entities are in, before the agents.</summary>
    internal void IngestVehicles()
    {
        if (Ctx.VehicleClasses.Count == 0)
            return;
        foreach (VehicleState v in _vehicleList)
            v.EntityIndex = -1;
        for (int i = 0; i < Ctx.EntityCount; i++)
        {
            if (Ctx.EntitySeenTick[i] != _tick || _entities[i].Kind != EntityKind.Vehicle)
                continue;
            ref EntityRecord e = ref _entities[i];
            if (!Ctx.VehicleOf.TryGetValue(e.Id, out int k))
            {
                if (!Ctx.VehicleClasses.TryGetValue(e.Appearance, out VehicleClass? c))
                    continue;
                k = _vehicleList.Count;
                Ctx.VehicleOf[e.Id] = k;
                _vehicleList.Add(new VehicleState { Id = e.Id, Class = c, Occupant = new int[c.Role.Count] });
            }
            VehicleState v = _vehicleList[k];
            v.EntityIndex = i;
            v.At = new Vector2(e.X, e.Y);
            Array.Fill(v.Occupant, -1);
            if ((e.Flags & EntityFlags.Alive) == 0)
            {
                v.DriveSite = -1; // destroyed: back home when it comes back
                Unwedge(v);
            }
            if (e.Vx * e.Vx + e.Vy * e.Vy > MovingSpeed * MovingSpeed)
                v.MovingAt = _now;
            if (!v.Class.Spec.Moves)
                v.GunOut = (e.Flags & EntityFlags.Alive) != 0 && (e.Health == 0 || (v.GunOut && e.Health < 254));
            NoteLosses(v); // VehicleRacingModule.BailOut.cs
            if (v.Class.Spec.Moves)
                LeaveTrail(v); // VehicleRacingModule.Clearing.cs
        }
        for (int i = 0; i < Ctx.EntityCount; i++)
        {
            ref EntityRecord e = ref _entities[i];
            if (Ctx.EntitySeenTick[i] != _tick || e.Kind != EntityKind.Player || (e.Flags & EntityFlags.InSeat) == 0
                || !Ctx.VehicleOf.TryGetValue(e.Parent, out int k))
                continue;
            VehicleState v = _vehicleList[k];
            if (e.Seat < v.Occupant.Length)
            {
                v.Occupant[e.Seat] = i;
                if ((e.Flags & EntityFlags.Human) != 0)
                    Callouts.OnPlayerBoardedVehicle(e.Id, v.Id);
            }
        }
        foreach (VehicleState v in _vehicleList)
            if (v.EntityIndex >= 0 && v.Class.Spec.Moves)
                NoteStanding(v); // VehicleRacingModule.Wedged.cs
    }

    /// <summary>The agent's mode, seat and gun heat from its record; a change of mode starts or ends a seat.</summary>
    internal void UpdateSeat(Agent a, ref AgentRecord record, ControlMode mode, bool alive)
    {
        ref EntityRecord me = ref _entities[a.EntityIndex];
        bool seated = (me.Flags & EntityFlags.InSeat) != 0 && me.Parent != 0;
        a.Vehicle.VehicleIndex = seated && Ctx.VehicleOf.TryGetValue(me.Parent, out int k) ? k : -1;
        a.Vehicle.SeatIndex = seated ? me.Seat : -1;
        if (mode == ControlMode.Turret || (mode is ControlMode.Drive or ControlMode.Fly && GunOf(a) is not null))
        {
            byte heat = (byte)(record.Cooldowns & 0xFF);
            bool locked = heat == TurretHeat.Locked;
            if (locked && !a.Vehicle.GunLocked)
                Stats.GunOverheats++;
            a.Vehicle.GunLocked = locked;
            a.Vehicle.GunHeat = locked ? 1f : heat / 254f;
        }
        if (mode != a.Vehicle.Mode)
            OnModeChanged(a, mode, seated ? me.Parent : 0, alive);
    }

    private void OnModeChanged(Agent a, ControlMode to, uint vehicle, bool alive)
    {
        ControlMode from = a.Vehicle.Mode;
        a.Vehicle.Mode = to;
        if (from is ControlMode.Drive or ControlMode.Fly)
            a.ClearDrive();
        a.Motor.NextPlanAt = 0;
        a.Nav.Path.Clear();
        a.Nav.HasSteer = false;
        a.Nav.HuntFlow = null;
        a.Vehicle.HasSeatCommand = false;
        a.Objectives.Interacting = false;
        a.NeedsDecision = true;
        a.Vehicle.BailAt = double.NaN;
        NoteBoarded(a, to, vehicle); // VehicleRacingModule.Refill.cs
        Ctx.EndCamp(a);
        if (to == ControlMode.Turret)
        {
            Stats.GunnerSeats++;
            a.Vehicle.SeatedAt = a.Vehicle.GunBusyAt = _now;
            SetGoal(a, Goal.Gun);
            a.Vehicle.GunCooling = false;
            a.Vehicle.GunScanUntil = 0;
            a.Vehicle.SeatVehicleId = vehicle;
            a.Vehicle.MountVehicle = 0;
        }
        else if (to is ControlMode.Drive or ControlMode.Fly)
            StartDriving(a, vehicle); // VehicleRacingModule.Driving.cs, FlightModule.Flying.cs
        else if (to == ControlMode.Ride)
        {
            Stats.RideSeats++;
            a.Vehicle.SeatedAt = _now;
            SetGoal(a, Goal.Ride);
            a.Vehicle.SeatVehicleId = vehicle;
            a.Vehicle.MountVehicle = 0;
            // How long it sits in a vehicle that is going nowhere before getting out [guess].
            a.Vehicle.RideBeat = a.SimRng.Range(0.6f, 2.5f);
        }
        if (to is ControlMode.Turret or ControlMode.Ride && vehicle != 0)
        {
            Callouts.OnPlayerBoardedVehicle(a.EntityId, vehicle);
            if (Ctx.VehicleOf.TryGetValue(vehicle, out int vk))
            {
                VehicleState veh = _vehicleList[vk];
                for (int s = 0; s < veh.Occupant.Length; s++)
                {
                    if (veh.Occupant[s] >= 0 && veh.Class.Role[s] == "driver" && _entities[veh.Occupant[s]].Id != a.EntityId)
                        Callouts.ScheduleThanks(a, _entities[veh.Occupant[s]].Id);
                }
            }
        }
        if (to is not (ControlMode.Turret or ControlMode.Drive or ControlMode.Fly or ControlMode.Ride))
        {
            if (alive && from is ControlMode.Turret or ControlMode.Ride or ControlMode.Fly or ControlMode.Drive && a.Vehicle.SeatVehicleId != 0)
            {
                // Not straight back on the thing it just left [guess].
                a.Vehicle.LeftVehicle = a.Vehicle.SeatVehicleId;
                a.Vehicle.LeftVehicleUntil = _now + a.SimRng.Range(20f, 40f);
            }
            a.Vehicle.SeatVehicleId = 0;
            a.Vehicle.GunLocked = false;
            a.Vehicle.GunHeat = 0;
            if (a.Goal is Goal.Gun or Goal.Ride or Goal.Engage or Goal.Drive)
                SetGoal(a, Goal.None);
            a.ClearDrive();
        }
    }

    /// <summary>A hit on a vehicle: remembered for its gunner's getting off. True when it was a vehicle.</summary>
    internal bool OnVehicleDamage(ref EventRecord e)
    {
        if (!Ctx.VehicleOf.TryGetValue(e.A, out int k))
            return false;
        VehicleState v = _vehicleList[k];
        v.HurtAt = _now;
        float health = Ctx.VehicleHealth(v);
        if (e.Value >= CalloutT.PickupAbortDamage || (!float.IsNaN(health) && health < CalloutT.PickupAbortHealthBelow))
            v.HeavyHurtAt = _now;
        return true;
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
            if (a.Social.Party >= 0 && _agentOfEntity[occ] >= 0 && _agents[_agentOfEntity[occ]].Social.Party == a.Social.Party)
                return true;
            uint driverId = _entities[occ].Id;
            if (a.Mind.EdgeOf(driverId, RelationKind.Friend) >= 0.4f || a.Mind.EdgeOf(driverId, RelationKind.Respect) >= 0.35f)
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
        if (v.GunOut)
            return -1;
        for (int s = 0; s < v.Occupant.Length; s++)
            if (v.Occupant[s] < 0 && v.Class.Gun[s] >= 0 && v.Class.Mode[s] == ControlMode.Turret)
                return s;
        return -1;
    }

    internal GunSpec? GunOf(Agent a) =>
        (uint)a.Vehicle.VehicleIndex < (uint)_vehicleList.Count && _vehicleList[a.Vehicle.VehicleIndex].Class is { } c
            && (uint)a.Vehicle.SeatIndex < (uint)c.Gun.Count && c.Gun[a.Vehicle.SeatIndex] >= 0 ? c.Spec.Guns[c.Gun[a.Vehicle.SeatIndex]] : null;

    /// <summary>How far a gun is worth fighting with: its weapon's range band, capped [guess].</summary>
    internal float GunReach(GunSpec? gun)
    {
        if (gun is null || gun.Items.Count == 0 || !GunItems.TryGetValue(gun.Items[0], out ItemSpec? item) || item.RangeM.Length < 2)
            return GunReachDefault;
        return MathF.Min(item.RangeM[1], GunReachMost);
    }

    /// <summary>Whether the team has met the enemy within a gun's reach of a place lately.</summary>
    private bool FightNear(byte team, Vector2 at, float reach, double within)
    {
        foreach (Contact c in Ctx.Contacts)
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
        if (a.Objectives.Role != Role.Defender)
            return false;
        for (int i = 0; i < _sites.Length; i++)
            if (StanceOf(i, a.Team) is Stance.Guard or Stance.Hold or Stance.Calm
                && Vector2.DistanceSquared(_sites[i].Position, at) < range * range)
                return true;
        return false;
    }

    /// <summary>
    /// A fixed gun that guards nothing (2026-12-22): no objective near it is still in play, and its side has none of
    /// its own to keep the enemy from. Where the objectives start out nobody's, a side that manned every gun by its
    /// spawn played the match short of those players and lost it. A side with something of its own to defend is
    /// another matter: its guns far out are the line in front of it.
    /// </summary>
    private bool GuardsNothing(VehicleState v)
    {
        if (!IndividualityOn || !GunT.Enabled || v.Class.Spec.Moves || _sites.Length == 0)
            return false;
        return NothingToGuard(_entities[v.EntityIndex].Team, Flat(VehicleAt(v)));
    }

    /// <summary>Whether a side has no objective of its own to keep the enemy from, and none is still in play near a place.</summary>
    private bool NothingToGuard(int team, Vector2 at)
    {
        for (int i = 0; i < _sites.Length; i++)
            if (!_sites[i].Locked && (_sites[i].FirstOwner == team || Vector2.DistanceSquared(_sites[i].Position, at) < GunT.NearM * GunT.NearM))
                return false;
        return true;
    }

    /// <summary>
    /// A structure that is only such a gun's post (2026-12-22): blowing it up or mending it wins nothing. A side
    /// whose players went for the others' posts, or kept mending their own, fell behind one that had none. Told by
    /// the fixed gun standing on it: a structure without one (a mortar battery) has some use of its own.
    /// </summary>
    internal bool IdlePost(in RepairSiteState r)
    {
        if (!IndividualityOn || !GunT.Enabled || r.Home == NoTeam || _sites.Length == 0 || !NothingToGuard(r.Home, r.Position))
            return false;
        foreach (VehicleState v in _vehicleList)
            if (!v.Class.Spec.Moves && Vector2.DistanceSquared(v.At, r.Position) < GunT.PostM * GunT.PostM)
                return true;
        return false;
    }

    /// <summary>For tests: <see cref="IdlePost"/> of the structure with this objective id.</summary>
    internal bool IdlePostById(int id) => Shooter.RepairSiteByObjectiveId(id) is int i and >= 0 && IdlePost(_repairs[i]);

    /// <summary>What is left of the wish to work on an idle post: little for most, most of it for engineers at heart and those out to do just that.</summary>
    internal float IdlePostWork(Agent a, PlanKind plan)
    {
        float keen = GunT.IdleKeen * (a.Plan.Kind == plan ? 1f : Math.Clamp(2.5f * ((a.Gear?.Habits.Engineer ?? 0.3f) - 0.5f), 0f, 0.75f));
        return GunT.IdleWork + (1f - GunT.IdleWork) * keen;
    }

    /// <summary>
    /// Whether a gun that guards nothing has something to do: its side has lately met the enemy close by it. What the
    /// gunner sees and can shoot at keeps it there anyway (DecideSeated). A fight further off, seen from the gun or not,
    /// is somewhere to go, and neither is a hit on it from someone nobody sees a reason to sit on.
    /// </summary>
    private bool GunHasWork(VehicleState v)
    {
        if (_now < v.WorkCheckAt)
            return v.HasWork;
        v.WorkCheckAt = _now + 1;
        ref EntityRecord e = ref _entities[v.EntityIndex];
        Vector2 at = new(e.X, e.Y);
        v.HasWork = false;
        foreach (Contact c in Ctx.Contacts)
            v.HasWork |= c.Team == e.Team && _now - c.At <= GunT.WorkS && Vector2.DistanceSquared(c.Position, at) < GunT.CloseM * GunT.CloseM;
        return v.HasWork;
    }

    private void AskSeat(Agent a, uint vehicle, float seat, float role = float.NaN)
    {
        a.Vehicle.HasSeatCommand = true;
        a.Vehicle.SeatCommandRecord = new CommandRecord { Slot = (ushort)a.Slot, Kind = CommandKind.Seat, Id = 0, TargetEntity = vehicle, X = seat, Y = role, Z = float.NaN };
        a.Vehicle.SeatAskedAt = _now;
        Stats.SeatAsks++;
    }

    private void GetOff(Agent a, GunLeave why)
    {
        if (_now - a.Vehicle.SeatAskedAt < 1.5)
            return;
        AskSeat(a, 0, (uint)a.Vehicle.VehicleIndex < (uint)_vehicleList.Count ? ExitDoor(a, _vehicleList[a.Vehicle.VehicleIndex]) : float.NaN);
        Stats.GunLeaves[(int)why]++;
    }

    // ---- doors (2026-12-21) --------------------------------------------------

    /// <summary>A door's place: the vehicle's position plus the door's [forward, left, up] offset, turned by the vehicle's yaw.</summary>
    private Vector3 DoorAt(VehicleState v, int door)
    {
        float[] o = v.Class.Spec.Doors[door];
        Vector3 at = VehicleAt(v);
        float yaw = _entities[v.EntityIndex].Yaw;
        Vector2 forward = new(MathF.Cos(yaw), MathF.Sin(yaw)), left = new(-forward.Y, forward.X);
        Vector2 p = Flat(at) + forward * (o.Length > 0 ? o[0] : 0) + left * (o.Length > 1 ? o[1] : 0);
        return new Vector3(p, at.Z + (o.Length > 2 ? o[2] : 0));
    }

    /// <summary>
    /// The floor a body stands on at a door, if it joins the map: the mesh under the door's point, tried a few
    /// metres down (a bunker's points sit above its floor, as its body is put out there and dropped).
    /// </summary>
    private bool DoorStand(VehicleState v, int door, out Vector2 stand, out float z)
    {
        Vector3 d = DoorAt(v, door);
        float reach = v.Class.Spec.DoorReachM;
        for (float down = 0; down <= 6f; down += 2f)
        {
            (stand, z, bool near) = Shooter.StandFor(Flat(d), d.Z - down, reach);
            if (near && Shooter.Connected(new Vector3(stand, z)))
                return true;
        }
        stand = default;
        z = 0;
        return false;
    }

    /// <summary>The door nearest a place whose floor joins the map; false when the vehicle has none.</summary>
    private bool NearestDoor(VehicleState v, Vector2 from, out int door, out Vector2 stand, out float z)
    {
        door = -1;
        stand = default;
        z = 0;
        float best = float.MaxValue;
        for (int i = 0; i < v.Class.Spec.Doors.Count; i++)
        {
            if (!DoorStand(v, i, out Vector2 s, out float sz))
                continue;
            float d = Vector2.Distance(from, s);
            if (d < best)
            {
                best = d;
                door = i;
                stand = s;
                z = sz;
            }
        }
        return door >= 0;
    }

    /// <summary>[guess] How much a bot's own habit counts for a door, against the way it is going (1) and the threat (up to 1.2).</summary>
    private const float DoorHabit = 0.6f;

    /// <summary>
    /// The door a bot leaves a vehicle by (2026-12-21), as a person picks the side to get out on: toward where it
    /// is going (its objective), away from a believed attacker close by as far as its nerve is low, and otherwise
    /// its own habit: each bot has a door it likes at each vehicle, as a person who always gets out the same
    /// side. NaN (any) for a vehicle without doors or none it could walk off.
    /// </summary>
    private float ExitDoor(Agent a, VehicleState v)
    {
        if (v.Class.Spec.Doors.Count == 0 || v.EntityIndex < 0)
            return float.NaN;
        Vector2 at = Flat(VehicleAt(v));
        Vector2 toward = default;
        if (a.Objectives.Site >= 0 && a.Objectives.Site < _sites.Length && Vector2.DistanceSquared(_sites[a.Objectives.Site].Position, at) > 25f)
            toward = Vector2.Normalize(_sites[a.Objectives.Site].Position - at);
        Vector2 threat = default;
        float shy = 0;
        if (Shooter.ThreatPoint(a, at, at, 40f, VehicleAt(v).Z, out Vector2 enemy, out _))
        {
            threat = Vector2.Normalize(enemy - at);
            shy = 1.2f * (1f - a.Mind.Nerve);
        }
        int best = -1;
        float bestScore = float.MinValue;
        for (int i = 0; i < v.Class.Spec.Doors.Count; i++)
        {
            if (!DoorStand(v, i, out Vector2 stand, out _))
                continue;
            Vector2 side = stand - at;
            if (side.LengthSquared() < 0.01f)
                continue;
            side = Vector2.Normalize(side);
            // Its habit: a fixed number per bot, vehicle and door, 0 to 1.
            uint h = unchecked((uint)a.Slot * 2654435761u ^ v.Id * 40503u ^ (uint)i * 2246822519u);
            h ^= h >> 15;
            h *= 2246822519u;
            h ^= h >> 13;
            float habit = (h & 0xffff) / 65535f;
            float score = Vector2.Dot(side, toward) - shy * Vector2.Dot(side, threat) + DoorHabit * habit;
            if (score > bestScore)
            {
                bestScore = score;
                best = i;
            }
        }
        if (best < 0)
            return float.NaN;
        Stats.DoorExits++;
        return best;
    }

    // ---- on foot: getting on a gun --------------------------------------

    /// <summary>
    /// On foot and not fighting: a free gun of its own team close by is taken
    /// when it is worth it — a person is driving the vehicle (riding along),
    /// the team has met the enemy within the gun's reach lately, or it is a
    /// fixed gun by an objective the bot defends — and the player likes guns
    /// (<see cref="Persona.GunLove"/>). True while it is walking to one.
    /// </summary>
    internal bool ConsiderGun(Agent a, Vector2 position)
    {
        if (_vehicleList.Count == 0 || (GunBitFire == 0 && !_driveMode && !_flyMode))
            return false;
        if (a.Goal == Goal.Mount)
        {
            if (MountStillGood(a))
                return true;
            EndMount(a, ban: false);
        }
        if (_now < a.Vehicle.NextGunThinkAt || a.Objectives.Interacting)
            return false;
        a.Vehicle.NextGunThinkAt = _now + a.SimRng.Range(4f, 8f);
        VehicleState? best = null;
        int bestSeat = -1;
        float bestWant = 0;
        Agent? lead = a.Mind.CompanyLead;
        foreach (VehicleState v in _vehicleList)
        {
            if (!Ctx.VehicleAlive(v) || _entities[v.EntityIndex].Team != a.Team || (v.Id == a.Vehicle.LeftVehicle && _now < a.Vehicle.LeftVehicleUntil && !ShutInBy(a, v)))
                continue;
            if (Ctx.Options.BailOutUnderFire && ShotToPieces(v) && Ctx.VehicleHealth(v) < BailTimid)
                continue; // nobody climbs into what others are getting out of
            // A vehicle to bring in that its side cannot bring in yet (or any more) is shut to everyone (2026-12-02: the game refuses its seats).
            if (CarrySiteOf(v) >= 0 && !Deliverable(v, out _))
                continue;
            Vector2 at = Flat(VehicleAt(v));
            float d = Vector2.Distance(position, at);
            if (!v.Class.Spec.Moves && Ctx.AwayFromFriend(lead, at) < 1f)
                continue; // a gun away from its friend (ShooterModule.Company.cs)
            if (d > (CarrySiteOf(v) >= 0 ? CarryCallRange : MountSearchRange))
                continue;
            // A free wheel far from the fight (VehicleRacingModule.Driving.cs).
            float wheel = WheelWant(a, v, d);
            if (wheel > bestWant)
            {
                bestWant = wheel;
                best = v;
                bestSeat = DriverSeat(v.Class);
            }
            if (GunBitFire == 0 || d > CarryWheelSearchRange || Wedged(v))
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
                want = (0.25f + 0.2f * a.Mind.Obedience) * (buddyDriver ? 1.8f : 1f);
            }
            else
            {
                float reach = GunReach(v.Class.Spec.Guns[v.Class.Gun[seat]]);
                // A fixed gun by an objective it defends, or by the structure it holds (ShooterModule.Front.cs: a bunker's gun, 2026-12-05).
                bool holds = !v.Class.Spec.Moves && (uint)a.Objectives.HoldSite < (uint)_repairs.Length && Vector2.Distance(_repairs[a.Objectives.HoldSite].Position, at) < Scaled(30f);
                bool defend = !v.Class.Spec.Moves && (DefendsNear(a, at, Scaled(60f)) || holds);
                bool useful = FightNear(a.Team, at, reach, 30);
                if (GuardsNothing(v))
                    (holds, defend, useful) = (false, false, GunHasWork(v));
                else if (Parked(v))
                    useful = GunHasWork(v); // a fight it cannot reach from where it stands is somewhere to go
                if (!rideAlong && !defend && !useful)
                    continue;
                // [guess throughout] riding with a person/buddy is the strongest pull, then a gun by its own objective.
                float gunLove = Math.Clamp(a.Mind.GunLove + (a.Mind.IsSulky ? 0.35f : 0f) + (a.Mind.Archetype == PlayArchetype.Gearhead ? 0.2f : 0f)
                    + (a.Mind.TurretGrind ? 0.6f : 0f), 0f, 1.25f); // grinding gun kills (MindSystem.Challenges.cs)
                want = gunLove * (rideAlong ? (buddyDriver ? 1.8f : 1.4f) : holds ? 1.6f : defend ? 1.1f : 0.8f) * (1f - 0.5f * d / MountSearchRange)
                    * (v.Class.Spec.Moves ? a.Mind.VehicleDevoteeMult : 1f);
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
        return StartMount(a, best, bestSeat, position);
    }

    /// <summary>Sets out for a seat (-1: any passenger's); false when there is nowhere to get in from.</summary>
    private bool StartMount(Agent a, VehicleState best, int bestSeat, Vector2 position)
    {
        Vector3 place = VehicleAt(best);
        Vector2 stand;
        float standZ;
        if (best.Class.Spec.Doors.Count > 0)
        {
            // Got into only by a door (2026-12-21): the nearest one whose floor joins the map. Its gun is then manned
            // from inside, as a person does; the body sees to that.
            if (!NearestDoor(best, position, out _, out stand, out standZ))
            {
                Stats.MountsNoDoor++;
                return false;
            }
            goto Chosen;
        }
        (stand, standZ, _) = Shooter.StandFor(Flat(place), place.Z, best.Class.Spec.ReachM);
        // A fixed gun up on a structure (a bunker's, 4.5 m up, the structure solid on the map): manned from the
        // floor below it that joins the map, within its reach across and 6 m down [guess], as the body allows.
        for (float down = 1.5f; !best.Class.Spec.Moves && down <= ShooterModule.FixedGunBelow
             && (Vector2.Distance(stand, Flat(place)) > best.Class.Spec.ReachM || !Shooter.Connected(new Vector3(stand, standZ))); down += 1.5f)
            (stand, standZ, _) = Shooter.StandFor(Flat(place), place.Z - down, best.Class.Spec.ReachM);
        if (Vector2.Distance(stand, Flat(place)) > best.Class.Spec.ReachM)
            return false; // nowhere to stand within reach of it
        // Nor one on another floor (2026-12-21): the last step down could find floor up to 2.6 m under the
        // lowest try, past what a body lets one climb on from [guess: FixedGunBelow for a fixed gun, 3 m else].
        if (MathF.Abs(place.Z - standZ) > (best.Class.Spec.Moves ? ShooterModule.RepairStandBelow : ShooterModule.FixedGunBelow))
        {
            Stats.MountsOtherFloor++;
            return false;
        }
    Chosen:
        if (bestSeat >= 0 && best.Class.Role[bestSeat] == "driver")
        {
            best.WheelClaimAt = _now;
            Stats.WheelAsksOnFoot++;
        }
        SetGoal(a, Goal.Mount);
        a.Vehicle.MountToRefill = false;
        a.Vehicle.MountVehicle = best.Id;
        a.Vehicle.MountSeat = bestSeat;
        a.Vehicle.MountStand = stand;
        a.Vehicle.MountStandZ = standZ;
        a.Vehicle.MountSince = _now;
        a.Vehicle.MountBestDist = float.MaxValue;
        a.Vehicle.MountBestAt = _now;
        a.Nav.HasSteer = false;
        a.Nav.Path.Clear();
        a.Nav.HuntFlow = null;
        Ctx.EndCamp(a);
        Stats.MountsStarted++;
        return true;
    }

    private bool MountStillGood(Agent a)
    {
        if (!Ctx.VehicleOf.TryGetValue(a.Vehicle.MountVehicle, out int k))
            return false;
        VehicleState v = _vehicleList[k];
        if (!Ctx.VehicleAlive(v) || _now - a.Vehicle.MountSince >= (a.Vehicle.MountToRefill ? RefillWalkS : CarrySiteOf(v) >= 0 ? CarryCallWalkS : 30))
            return false;
        if (a.Vehicle.MountToRefill && !StillWorthFilling(a, v))
            return false; // seen to on the way, or it has driven off
        if (a.Vehicle.MountSeat < 0)
            return FreeRide(v); // any passenger seat
        if (v.GunOut)
            return false; // knocked out on the way to it
        return (uint)a.Vehicle.MountSeat < (uint)v.Occupant.Length && (v.Occupant[a.Vehicle.MountSeat] < 0 || v.Occupant[a.Vehicle.MountSeat] == a.EntityIndex);
    }

    private void EndMount(Agent a, bool ban)
    {
        if (ban && a.Vehicle.MountVehicle != 0)
        {
            a.Vehicle.LeftVehicle = a.Vehicle.MountVehicle;
            a.Vehicle.LeftVehicleUntil = _now + FlowT.MountBanS;
        }
        a.Vehicle.MountVehicle = 0;
        a.Vehicle.MountSeat = -1;
        a.Vehicle.MountToRefill = false;
        if (a.Goal == Goal.Mount)
            SetGoal(a, Goal.None);
        a.Nav.HasSteer = false;
        a.Nav.Path.Clear();
        a.NeedsDecision = true;
    }

    /// <summary>The walk to a gun's stand (Travel), then the ask for the seat, eyes on the gun.</summary>
    internal void MountSkill(Agent a, ref EntityRecord me, Vector2 position)
    {
        if (!MountStillGood(a))
        {
            if (a.Vehicle.MountSeat >= 0 && Ctx.VehicleOf.TryGetValue(a.Vehicle.MountVehicle, out int vk))
            {
                VehicleState stolen = _vehicleList[vk];
                if (Ctx.VehicleAlive(stolen) && a.Vehicle.MountSeat < stolen.Occupant.Length)
                {
                    int thief = stolen.Occupant[a.Vehicle.MountSeat];
                    if (thief >= 0 && thief != a.EntityIndex && _entities[thief].Team == a.Team
                        && Vector2.Distance(position, Flat(VehicleAt(stolen))) <= 12f)
                    {
                        Mind.Relate(a, _entities[thief].Id, -VehicleStealFriend, VehicleStealAnger, 0, default, 0);
                        Senses.LookToward(a, VehicleAt(stolen) + new Vector3(0, 0, 1.2f));
                    }
                }
            }
            EndMount(a, ban: false);
            return;
        }
        VehicleState v = _vehicleList[Ctx.VehicleOf[a.Vehicle.MountVehicle]];
        Vector3 place = VehicleAt(v);
        bool byDoor = v.Class.Spec.Doors.Count > 0;
        // By a door: the walk is to the door's floor, and in at it (2026-12-21).
        float d = byDoor ? Vector2.Distance(position, a.Vehicle.MountStand) : Vector2.Distance(position, Flat(place));
        float reach = byDoor ? v.Class.Spec.DoorReachM : v.Class.Spec.ReachM;
        if (d < a.Vehicle.MountBestDist - FlowT.MountProgressDeltaM)
        {
            a.Vehicle.MountBestDist = d;
            a.Vehicle.MountBestAt = _now;
        }
        else if (d > reach && _now - a.Vehicle.MountBestAt >= FlowT.MountStallTimeoutS * (a.Vehicle.MountToRefill ? 2.5f : 1f)) // a longer walk goes round more
        {
            Stats.MountStalls++;
            EndMount(a, ban: true);
            return;
        }
        if (d <= reach * 0.85f || (d <= reach && Vector2.Distance(position, a.Vehicle.MountStand) < 0.8f))
        {
            a.Intent.Move = default;
            a.Intent.Speed = 0;
            a.Intent.Sprint = false;
            a.Intent.HasLook = true;
            a.Intent.LookPoint = place + new Vector3(0, 0, 1f);
            a.Nav.StuckReference = position;
            a.Nav.StuckCheckAt = _now + 1;
            if (_now - a.Vehicle.SeatAskedAt > 1.2)
            {
                if (a.Vehicle.MountSeat >= 0)
                    AskSeat(a, v.Id, a.Vehicle.MountSeat);
                else
                    AskSeat(a, v.Id, float.NaN, SeatCommand.AnyPassenger);
            }
            // Asked three times or so and still on foot: the body says no.
            if (_now - a.Vehicle.MountSince > 6 && _now - a.Vehicle.SeatAskedAt < 0.1 && a.SimRng.NextFloat() < 0.3f)
                EndMount(a, ban: true);
            return;
        }
        // A vehicle that has moved off its stand: a new stand by where it is now.
        if (!byDoor && Vector2.Distance(a.Vehicle.MountStand, Flat(place)) > reach + 2f)
        {
            (Vector2 stand, float standZ, _) = Shooter.StandFor(Flat(place), place.Z, reach);
            a.Vehicle.MountStand = stand;
            a.Vehicle.MountStandZ = standZ;
            a.Nav.HasSteer = false;
            a.Nav.Path.Clear();
        }
        Shooter.Travel(a, ref me, position);
        if (d < 10f)
            a.Intent.Sprint = false;
    }

    internal bool MountSteer(Agent a, Vector2 position)
    {
        if (Shooter.RouteTo(a, position, a.Vehicle.MountStand, a.Vehicle.MountStandZ))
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
    private void DecideSeated(Agent a, VehicleState v, Vector2 position)
    {
        if (a.Vehicle.Mode == ControlMode.Drive)
        {
            DecideDriving(a, v, position); // VehicleRacingModule.Driving.cs
            return;
        }
        if (Ctx.Options.BailOutUnderFire && BailsOut(a, v))
        {
            BailOut(a);
            return;
        }
        bool underWay = _now - v.MovingAt < 1.0 && Ctx.HasDriver(v) && !GoingNowhere(v);
        bool parked = !underWay && Parked(v);
        if (!underWay && TakesWheelToClear(a, v))
            return; // VehicleRacingModule.Clearing.cs
        if (a.Vehicle.Mode != ControlMode.Turret)
        {
            SetGoal(a, Goal.Ride);
            if (underWay)
            {
                a.Vehicle.RideMovingAt = _now;
                return;
            }
            if (Filling(a, v)) // VehicleRacingModule.Refill.cs
            {
                a.Trace.Why = "patching up aboard";
                return;
            }
            if (_now - a.Vehicle.SeatAskedAt < 1.5)
                return;
            // Nobody at the wheel of a vehicle far from the fight: perhaps this rider drives (VehicleRacingModule.Driving.cs).
            if (RiderTakesWheel(a, v))
                return;
            // A gun free right there: the gun-lovers and the defenders take it [guess at the shares].
            int seat = FreeGunSeat(v);
            if (seat >= 0 && _now - a.Vehicle.SeatedAt > 0.4 && a.Vehicle.RideBeat > 0 && (!parked || !Wedged(v) && (DriverComing(v) || GunHasWork(v))))
            {
                Vector2 at = Flat(VehicleAt(v));
                bool defend = !v.Class.Spec.Moves && DefendsNear(a, at, Scaled(60f));
                float want = Math.Clamp(0.25f + 0.7f * a.Mind.GunLove + (defend ? 0.25f : 0f), 0f, 0.95f);
                // A gun that guards nothing, with nothing before it: for those who like to sit and wait.
                if (GuardsNothing(v) && !GunHasWork(v))
                    want *= GunT.IdleTake + (1f - GunT.IdleTake) * a.Mind.Camper;
                // One roll per seat: a no stands.
                bool take = a.SimRng.NextFloat() < want;
                // Asked once: a seat the game will not give it is not asked for again, and it gets out after its beat.
                // (2026-12-26: a wrecked bunker gun was asked for every 1.6 s, one bot 93 times, sat in there all the while.)
                a.Vehicle.RideBeat = -a.Vehicle.RideBeat;
                if (take)
                {
                    AskSeat(a, v.Id, seat);
                    return;
                }
            }
            double since = Math.Max(a.Vehicle.SeatedAt, a.Vehicle.RideMovingAt);
            // With a driver aboard, or one climbing in, it waits a while for the vehicle to go [guess].
            float beat = MathF.Abs(a.Vehicle.RideBeat) + (DriverComing(v) && !Wedged(v) ? 10f : 0f);
            // If a moving vehicle has been stalled in front of an enemy roadblock/gate, get out to clear it.
            if (v.Class.Spec.Moves && _now - since > 4 && Shooter.BlockingEnemyStructure(a.Team, Flat(VehicleAt(v)), 20f) >= 0)
            {
                a.Objectives.NextChargeThinkAt = _now;
                GetOff(a, GunLeave.Stopped);
                return;
            }
            // Seated in something that never goes (a bunker, where one spawns): out by an exit at once, as a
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
        if ((!Ctx.Options.BailOutUnderFire || !v.Class.Spec.Moves) && vehicle.Health != 255 && health < 0.3f + 0.3f * (0.5f - a.Mind.Nerve) && _now - v.HurtAt < 3)
        {
            GetOff(a, GunLeave.Losing);
            return;
        }
        int target = -1;
        float nearest = float.MaxValue;
        bool flanked = false;
        for (int t = 0; t < MaxTracks; t++)
        {
            ref Track track = ref a.Perception.Tracks[t];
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
            a.Vehicle.GunBusyAt = _now;
        }
        // An enemy vehicle for a gun meant for them: laid on unless a person is close in the arc (ShooterModule.Armour.cs).
        if (gun is not null && Shooter.GunHurtsVehicles(gun) && (target < 0 || nearest > Shooter.GunPersonFirst)
            && Shooter.GunVehicleTarget(a, gun, reach, position) is int vehicleTarget and >= 0)
        {
            a.Vehicle.GunVehicle = vehicleTarget;
            SetGoal(a, Goal.Gun);
            a.Vehicle.GunBusyAt = _now;
            return;
        }
        a.Vehicle.GunVehicle = -1;
        if (target >= 0)
        {
            Shooter.AddContact(a.Team, a.Perception.Tracks[target].Position, height: a.Perception.Tracks[target].Height, by: a);
            SetGoal(a, Goal.Engage);
            a.TargetTrack = target;
            a.TargetEntity = a.Perception.Tracks[target].Entity;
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
        bool idle = GuardsNothing(v);
        if (underWay || (!parked && (idle ? GunHasWork(v) : FightNear(a.Team, position, reach, 10))))
            a.Vehicle.GunBusyAt = _now;
        // Useless: nothing to shoot at or hear for a while. Campers and gun-lovers sit longer [guess].
        double quiet = 20 + 40 * a.Mind.Camper + 25 * a.Mind.GunLove;
        if (idle) // the restless sooner, and nobody the same every time
            quiet = (GunT.IdleS + 45 * a.Mind.Camper * a.Mind.Camper + 10 * a.Mind.GunLove) * (1.2f - 0.7f * a.Mind.Restless) * a.Mind.Own("gun_quiet", 0.7f, 1.2f, a.Spawn.Lives);
        if (parked) // VehicleRacingModule.Wedged.cs
            quiet = ParkedQuiet(a, v);
        if (_now - a.Vehicle.GunBusyAt > quiet && !Filling(a, v))
        {
            if (parked && _now - a.Vehicle.SeatAskedAt >= 1.5)
                _ = Wedged(v) ? Stats.LeftWedged++ : Stats.LeftParked++;
            GetOff(a, GunLeave.Quiet);
            return;
        }
        // A fight held through a blink, as on foot.
        if (a.Goal == Goal.Engage && FindTrack(a, a.TargetEntity) is int held && held >= 0
            && a.Perception.Tracks[held].State == TrackState.Lost && _now - a.Perception.Tracks[held].SeenAt < 1.5)
        {
            a.TargetTrack = held;
            return;
        }
        SetGoal(a, Goal.Gun);
    }

    /// <summary>Whether the gun can be brought onto a point: inside its yaw and pitch arc, with a little slack (radians).</summary>
    internal bool InArc(Agent a, GunSpec gun, Vector3 point, float slack)
    {
        ref EntityRecord me = ref _entities[a.EntityIndex];
        Vector3 d = point - new Vector3(me.X, me.Y, me.Z + EyeHeight);
        float yaw = MathF.Atan2(d.Y, d.X);
        float pitch = MathF.Atan2(d.Z, MathF.Sqrt(d.X * d.X + d.Y * d.Y));
        if (pitch < gun.PitchDeg[0] * MathF.PI / 180f - slack || pitch > gun.PitchDeg[^1] * MathF.PI / 180f + slack)
            return false;
        if (gun.YawDeg is not [float lo, .., float hi] || (uint)a.Vehicle.VehicleIndex >= (uint)_vehicleList.Count)
            return true;
        int vi = _vehicleList[a.Vehicle.VehicleIndex].EntityIndex;
        float rel = vi < 0 ? 0 : WrapAngle(yaw - _entities[vi].Yaw);
        return rel >= lo * MathF.PI / 180f - slack && rel <= hi * MathF.PI / 180f + slack;
    }

    /// <summary>
    /// The skill of an agent in a seat: no feet. At a gun, the on-foot fight's
    /// aim and trigger (Engage) or a watch over the arc, the look kept inside
    /// the gun's arc, and fire held back to let the gun cool, by discipline: a
    /// rookie fires on into the lockout.
    /// </summary>
    private void SeatedSkill(Agent a, ref EntityRecord me, Vector2 position, float dt)
    {
        a.Objectives.Interacting = false;
        if (a.Vehicle.Mode == ControlMode.Drive)
        {
            DriveSkill(a, ref me, position, dt); // VehicleRacingModule.Driving.cs
            return;
        }
        if (a.Vehicle.Mode != ControlMode.Turret)
        {
            Stats.RideSeconds += dt;
            Shooter.LookAround(a, ref me, position);
            return;
        }
        Stats.GunSeconds += dt;
        if (a.Goal == Goal.Engage)
        {
            Stats.GunFightSeconds += dt;
            Shooter.Engage(a, ref me, position);
        }
        else if (a.Vehicle.GunVehicle >= 0)
            Shooter.GunAtVehicle(a, ref me, position, dt); // ShooterModule.Armour.cs
        else
            GunScan(a, ref me, position);
        a.Intent.Move = default;
        a.Intent.Speed = 0;
        a.Intent.Sprint = a.Intent.Reload = a.Intent.Interact = a.Intent.UseItem = false;
        if (GunOf(a) is { } gun && a.Intent.HasLook)
            a.Intent.LookPoint = IntoArc(a, gun, a.Intent.LookPoint);
        KeepCool(a);
        if (a.Intent.Fire)
            Stats.GunFireSeconds += dt;
    }

    /// <summary>Heat: a careful gunner stops short of the lock and lets it cool; a rookie runs into it [guess].</summary>
    private static void KeepCool(Agent a)
    {
        float stopAt = a.Mind.Savvy < 0.3f ? 2f : 0.95f - 0.3f * a.Hands.BurstDiscipline;
        float resumeAt = MathF.Max(0.05f, stopAt - 0.45f);
        if (a.Vehicle.GunHeat >= stopAt)
            a.Vehicle.GunCooling = true;
        else if (a.Vehicle.GunCooling && a.Vehicle.GunHeat <= resumeAt)
            a.Vehicle.GunCooling = false;
        if (a.Vehicle.GunLocked || a.Vehicle.GunCooling)
            a.Intent.Fire = false;
    }

    /// <summary>Watching the arc: rests on where the team last met the enemy within reach, else sweeps about the gun's facing.</summary>
    private void GunScan(Agent a, ref EntityRecord me, Vector2 position)
    {
        if (a.Vehicle.GunScanUntil == 0)
        {
            a.Vehicle.GunScanYaw = me.Yaw;
            a.Vehicle.GunScanUntil = _now + a.SimRng.Range(1.5f, 3f);
        }
        else if (_now >= a.Vehicle.GunScanUntil)
        {
            GunSpec? gun = GunOf(a);
            float reach = GunReach(gun);
            float center = me.Yaw;
            double freshest = double.NegativeInfinity;
            foreach (Contact c in Ctx.Contacts)
            {
                if (c.Team != a.Team || _now - c.At > 30 || c.At <= freshest || Vector2.DistanceSquared(c.Position, position) > reach * reach)
                    continue;
                freshest = c.At;
                center = MathF.Atan2(c.Position.Y - position.Y, c.Position.X - position.X);
            }
            if (double.IsNegativeInfinity(freshest) && gun?.YawDeg is [float lo, .., float hi] && (uint)a.Vehicle.VehicleIndex < (uint)_vehicleList.Count
                && _vehicleList[a.Vehicle.VehicleIndex].EntityIndex is int vi and >= 0)
                center = _entities[vi].Yaw + (lo + hi) * 0.5f * MathF.PI / 180f;
            a.Vehicle.GunScanYaw = center + a.SimRng.Gaussian() * (double.IsNegativeInfinity(freshest) ? 0.7f : 0.25f);
            a.Vehicle.GunScanUntil = _now + a.SimRng.Range(1.5f, 4f) * (1.3f - 0.6f * a.Mind.ScanHabit);
        }
        Vector2 drift = Ctx.EyeDrift(a);
        a.Intent.HasLook = true;
        a.Intent.LookPoint = Ctx.LookAlong(position, me.Z, a.Vehicle.GunScanYaw + drift.X, a.Hands.EyeLine + drift.Y);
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
        if (gun.YawDeg is [float lo, .., float hi] && (uint)a.Vehicle.VehicleIndex < (uint)_vehicleList.Count && _vehicleList[a.Vehicle.VehicleIndex].EntityIndex is int vi and >= 0)
        {
            float facing = _entities[vi].Yaw;
            yaw = facing + Math.Clamp(WrapAngle(yaw - facing), lo * MathF.PI / 180f, hi * MathF.PI / 180f);
        }
        return eye + new Vector3(MathF.Cos(yaw) * MathF.Cos(pitch), MathF.Sin(yaw) * MathF.Cos(pitch), MathF.Sin(pitch)) * range;
    }

    /// <summary>Puts this tick's seat command, if any, beside the controls.</summary>
    internal static void EmitSeat(Agent a, ActFrame act)
    {
        if (!a.Vehicle.HasSeatCommand)
            return;
        act.AddCommand(a.Vehicle.SeatCommandRecord);
        a.Vehicle.HasSeatCommand = false;
    }
}
