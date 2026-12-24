using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal enum FlightPhase : byte { None, Boarding, Cruise, Attack, Away, Landing }

/// <summary>One pilot's flight.</summary>
internal sealed class PilotState
{
    public FlightPhase Phase;
    public double PhaseAt, UntilAt;
    public readonly List<Vector3> Path = [];
    public int Index;
    public int Site = -1;
    /// <summary>Turn, throttle, slide, climb: what the hands do now.</summary>
    public Vector4 Stick;
    public Vector3 AwayTo;
    public bool WasAirborne, Hurt;

    public void Clear()
    {
        Phase = FlightPhase.None;
        Path.Clear();
        (Index, Site, Stick, WasAirborne, Hurt) = (0, -1, default, false, false);
    }
}

/// <summary>
/// Flying (2026-12-23): the <c>fly</c> control mode. A pilot takes off, goes where its side has business or news of the
/// enemy, over what is low and round what is high (<see cref="AirMap"/>), each as low as its nerve allows. One with a gun
/// under its thumb makes runs: lines up, comes in with its nose on the target, breaks off before it hits it or the ground,
/// and goes round again. One without sets its passengers down by the objective. Badly hurt, it leaves the fight.
/// </summary>
internal sealed partial class FlightModule
{
    private static readonly FlySpec UsualFlight = new();

    internal void StartAirMap()
    {
        float hull = Ctx.VehicleClasses.Values.Select(c => c.Spec.Fly).OfType<FlySpec>().Select(f => MathF.Max(f.LengthM, f.WidthM)).DefaultIfEmpty(UsualFlight.WidthM).Max();
        GridMap map = _map;
        Ctx.AirMap = Task.Run(() => AirMap.Build(map, hull));
    }

    /// <summary>The air over the level, or null while it is still being looked over.</summary>
    private AirMap? Air()
    {
        if (Ctx.AirMap is { IsCompleted: false } && Ctx.Options.WaitForDriveRoutes)
            Task.WaitAny([Ctx.AirMap], 60000);
        return Ctx.AirMap is { IsCompletedSuccessfully: true } done ? done.Result : null;
    }

    private static FlySpec FlightOf(VehicleState v) => v.Class.Spec.Fly ?? UsualFlight;

    /// <summary>How far over everything this pilot flies, metres: by the aircraft's size and the pilot's care.</summary>
    private float ClearanceOf(Agent a, FlySpec fly) =>
        MathF.Max(fly.LengthM, fly.WidthM) * (FlyT.LowLengths + (FlyT.HighLengths - FlyT.LowLengths) * Math.Clamp(0.5f * a.Mind.DriveCare + 0.5f * (1f - a.Mind.Aggression), 0f, 1f)) * (fly.Hover ? 1f : 1.5f);

    private float OverGround(VehicleState v) => VehicleAt(v).Z - _map.GroundAt(Flat(VehicleAt(v)));

    // ---- deciding ----------------------------------------------------------

    internal void DecideFlying(Agent a, VehicleState v)
    {
        SetGoal(a, Goal.Drive);
        PilotState pilot = a.Vehicle.Pilot;
        ref EntityRecord body = ref _entities[v.EntityIndex];
        bool armed = VehicleRacingModule.ArmedAtWheel(v);
        if (!pilot.Hurt && body.Health != 255 && body.Health / 254f < FlyT.RetreatBelow && _now - v.HurtAt < 3)
        {
            pilot.Hurt = true; // home, or at least out of here
            PlanFlight(a, v);
        }
        switch (pilot.Phase)
        {
            case FlightPhase.None:
                if (_now - a.Vehicle.SeatedAt < 0.5)
                    return;
                Enter(pilot, FlightPhase.Boarding);
                pilot.UntilAt = _now + (v.Occupant.Length > 1 ? 1.5 + 6 * VehicleRacingModule.PatienceShare(a) * a.SimRng.NextFloat() : 0.3);
                return;
            case FlightPhase.Boarding:
                if (_now >= pilot.UntilAt || Vehicles.Aboard(v) == v.Occupant.Length)
                    PlanFlight(a, v);
                return;
            case FlightPhase.Cruise:
                if (armed && !pilot.Hurt && a.Vehicle.Gun.Target != 0 && pilot.WasAirborne)
                {
                    Enter(pilot, FlightPhase.Attack);
                    Stats.AttackRuns++;
                    return;
                }
                if (pilot.Index < pilot.Path.Count && _now - pilot.PhaseAt < 120)
                    return;
                bool setsDown = FlightOf(v).Hover && Vehicles.FootMode && (pilot.Hurt || (!armed && pilot.Site >= 0));
                if (setsDown)
                    Enter(pilot, FlightPhase.Landing);
                else
                    PlanFlight(a, v);
                return;
            case FlightPhase.Attack:
                if (a.Vehicle.Gun.Target == 0)
                    PlanFlight(a, v);
                return;
            case FlightPhase.Away:
                if (_now >= pilot.UntilAt || Vector2.Distance(Flat(VehicleAt(v)), Flat(pilot.AwayTo)) < 2f * FlightOf(v).LengthM)
                    PlanFlight(a, v); // round again: with a target still in mind the plan leads back to it
                return;
            case FlightPhase.Landing:
                if (OverGround(v) < 1f && Ctx.VehicleSpeed(v) < 1.5f)
                {
                    Stats.FlyLandings++;
                    Vehicles.LeaveWheel(a, v);
                }
                else if (_now - pilot.PhaseAt > 30)
                    PlanFlight(a, v); // nowhere to set down here
                return;
        }
    }

    private void Enter(PilotState pilot, FlightPhase phase) => (pilot.Phase, pilot.PhaseAt) = (phase, _now);

    /// <summary>Where to, and the way there: home when hurt, else the enemy (armed), the side's business, or a look round.</summary>
    private void PlanFlight(Agent a, VehicleState v)
    {
        if (Air() is not { } air)
            return;
        PilotState pilot = a.Vehicle.Pilot;
        FlySpec fly = FlightOf(v);
        Vector3 from = VehicleAt(v);
        pilot.Site = -1;
        Vector3? to = null;
        if (pilot.Hurt)
            to = _map.PointsOf(MapPointKind.Spawn).Where(p => p.Team == a.Team).Select(p => (Vector3?)_map.PointAt(p)).FirstOrDefault();
        else if (VehicleRacingModule.ArmedAtWheel(v))
            to = _now - a.Vehicle.Gun.SeenAt < DriveT.NewsS ? a.Vehicle.Gun.At : Vehicles.News(a.Team, Flat(from));
        if (to is null && Vehicles.NearestBusiness(a.Team, Flat(from)) is int site and >= 0)
            (to, pilot.Site) = (new Vector3(_sites[site].Stand, _sites[site].StandZ), site);
        to ??= Vehicles.SomewhereElse(a, Flat(from));
        if (to is not { } goal)
            return;
        float ceiling = fly.CeilingZ ?? float.PositiveInfinity;
        if (!air.Route(from, goal, ClearanceOf(a, fly), ceiling, FlyT.ClimbCost, pilot.Path))
            pilot.Path.Add(goal with { Z = MathF.Min(ceiling, air.Highest + ClearanceOf(a, fly)) });
        pilot.Index = 0;
        Stats.FlightPlans++;
        Enter(pilot, FlightPhase.Cruise);
    }

    // ---- the hands ---------------------------------------------------------

    internal void FlySkill(Agent a, ref EntityRecord me, float dt)
    {
        PilotState pilot = a.Vehicle.Pilot;
        Vector4 want = default;
        if ((uint)a.Vehicle.VehicleIndex < (uint)_vehicleList.Count && _vehicleList[a.Vehicle.VehicleIndex] is { EntityIndex: >= 0 } v)
        {
            FlySpec fly = FlightOf(v);
            bool airborne = OverGround(v) > MathF.Max(3f, fly.HeightM);
            if (airborne)
                Stats.FlySeconds += dt;
            if (airborne && !pilot.WasAirborne)
                Stats.TakeOffs++;
            pilot.WasAirborne = airborne;
            want = Fly(a, v, fly, dt);
            Vehicles.WheelGun(a, v, ref me, dt); // VehicleRacingModule.WheelGun.cs
            if (Vehicles.FlyBits.Boost != 0 && pilot.Phase == FlightPhase.Away && a.Mind.Savvy > 0.4f)
                a.Intent.Special |= Vehicles.FlyBits.Boost;
        }
        a.Intent.HasLook = false;
        pilot.Stick += (want - pilot.Stick) * VehicleRacingModule.HandsShare(a, dt);
        pilot.Stick += new Vector4(a.SimRng.Gaussian(), 0, a.SimRng.Gaussian(), a.SimRng.Gaussian()) * 0.5f * a.Hands.Tremor;
        pilot.Stick = Vector4.Clamp(pilot.Stick, new Vector4(-1), Vector4.One);
    }

    private Vector4 Fly(Agent a, VehicleState v, FlySpec fly, float dt)
    {
        PilotState pilot = a.Vehicle.Pilot;
        if (pilot.Phase is FlightPhase.None or FlightPhase.Boarding || Air() is not { } air)
            return new Vector4(0, fly.Hover ? 0 : -1, 0, -1);
        ref EntityRecord body = ref _entities[v.EntityIndex];
        Vector3 at = VehicleAt(v), velocity = new(body.Vx, body.Vy, body.Vz);
        float clear = ClearanceOf(a, fly), speed = new Vector2(velocity.X, velocity.Y).Length();
        // A wing gathers speed straight ahead, and climbs out before it turns.
        if (!fly.Hover && !pilot.WasAirborne)
            return new Vector4(0, 1, 0, speed > 1.05f * fly.MinSpeedMs ? 1 : 0);
        // Nothing in the next seconds may stand higher than it flies.
        float seconds = 1.5f + speed / MathF.Max(1f, fly.AccelMs2);
        Vector2 soon = Flat(at) + new Vector2(velocity.X, velocity.Y) * seconds;
        float floor = air.TopAlong(Flat(at), soon) + 0.5f * clear;
        Vector4 stick = pilot.Phase switch
        {
            FlightPhase.Attack => Run(a, v, fly, at, velocity, speed, ref floor),
            FlightPhase.Away => Toward(fly, body.Yaw, at, pilot.AwayTo, speed, stop: false),
            FlightPhase.Landing => SetDown(fly, at, velocity, ref floor),
            _ => Along(pilot, fly, body.Yaw, at, speed),
        };
        if (!fly.Hover && speed > 1f)
            ClimbOrTurn(air, fly, body.Yaw, at, speed, clear, ref stick);
        KeepApart(v, fly, at, velocity, ref stick);
        if (at.Z < floor && pilot.Phase != FlightPhase.Landing)
        {
            // Up first: one that hovers waits below what it cannot clear, a wing pulls.
            stick.W = 1;
            if (fly.Hover)
                stick.Y = MathF.Min(stick.Y, Math.Clamp(1f - (floor - at.Z) / clear, -0.3f, 1f));
        }
        return stick;
    }

    /// <summary>
    /// A wing cannot wait below what it cannot clear: of the ways it could turn, the nearest to the one it wants that it can
    /// climb over in the distance there is.
    /// </summary>
    private static void ClimbOrTurn(AirMap air, FlySpec fly, float yaw, Vector3 at, float speed, float clear, ref Vector4 stick)
    {
        const float lookS = 4f, climbShare = 0.7f; // [guess] so far ahead, and so much of its best climb counted on
        float climb = climbShare * MathF.Min(fly.ClimbMs, speed * MathF.Sin(fly.PitchDeg * MathF.PI / 180f));
        float wanted = -stick.X, best = 0, most = float.NegativeInfinity;
        foreach (float off in (ReadOnlySpan<float>)[0f, 0.45f, -0.45f, 0.9f, -0.9f, 1.5f, -1.5f, 2.3f, -2.3f])
        {
            Vector2 way = new(MathF.Cos(yaw + off), MathF.Sin(yaw + off));
            float spare = float.PositiveInfinity;
            for (float s = 1f; s <= lookS; s += 1f)
                spare = MathF.Min(spare, at.Z + climb * s - air.TopAlong(Flat(at) + way * speed * (s - 1f), Flat(at) + way * speed * s) - 0.3f * clear);
            // Enough is enough; past that, the way it wants to go.
            float worth = MathF.Min(0, spare) - 0.5f * MathF.Abs(off) - (MathF.Sign(off) != MathF.Sign(wanted) ? 0.1f : 0);
            if (worth > most)
                (most, best) = (worth, off);
            if (off == 0 && spare >= 0)
                return; // nothing in the way
        }
        stick.X = best == 0 ? stick.X : -MathF.Sign(best);
        stick.Y = -1; // slower turns tighter and climbs steeper
        stick.W = 1;
    }

    private static float TurnTo(FlySpec fly, float yaw, Vector2 way) =>
        way.LengthSquared() < 1f ? 0 : Math.Clamp(-WrapAngle(MathF.Atan2(way.Y, way.X) - yaw) / MathF.Max(0.15f, 0.5f * fly.TurnDegS * MathF.PI / 180f), -1f, 1f);

    private static float ClimbTo(FlySpec fly, float from, float to) => Math.Clamp((to - from) / MathF.Max(1f, 0.8f * fly.ClimbMs), -1f, 1f);

    private Vector4 Along(PilotState pilot, FlySpec fly, float yaw, Vector3 at, float speed)
    {
        // A wing passes a point within what it can turn in; one that hovers comes to it.
        float near = fly.Hover ? 1.5f * fly.LengthM : MathF.Max(2f * fly.LengthM, speed / MathF.Max(0.1f, fly.TurnDegS * MathF.PI / 180f));
        while (pilot.Index < pilot.Path.Count && Vector2.Distance(Flat(at), Flat(pilot.Path[pilot.Index])) < near)
            pilot.Index++;
        Vector3 to = pilot.Path.Count == 0 ? at : pilot.Path[Math.Min(pilot.Index, pilot.Path.Count - 1)];
        return Toward(fly, yaw, at, to, speed, stop: pilot.Index >= pilot.Path.Count - 1);
    }

    private static Vector4 Toward(FlySpec fly, float yaw, Vector3 at, Vector3 to, float speed, bool stop)
    {
        Vector2 way = Flat(to) - Flat(at);
        float off = MathF.Abs(WrapAngle(MathF.Atan2(way.Y, way.X) - yaw));
        float throttle = !fly.Hover ? (off > 1f ? 0f : 0.7f)
            : off > 1.2f ? 0 : MathF.Cos(off) * (stop ? MathF.Min(1f, MathF.Sqrt(fly.AccelMs2 * way.Length()) / fly.TopSpeedMs) : 1f);
        return new Vector4(TurnTo(fly, yaw, way), throttle, 0, ClimbTo(fly, at.Z, to.Z));
    }

    /// <summary>An attack: the nose on where the target will be, in until it is time to break off.</summary>
    private Vector4 Run(Agent a, VehicleState v, FlySpec fly, Vector3 at, Vector3 velocity, float speed, ref float floor)
    {
        PilotState pilot = a.Vehicle.Pilot;
        if (Vehicles.GunOf(a) is not { } gun)
            return default;
        float yaw = _entities[v.EntityIndex].Yaw, reach = Vehicles.GunReach(gun);
        Vector3 aim = Vehicles.LeadOf(a, gun, at, a.Vehicle.Gun), d = aim - at;
        Vector2 way = Flat(d);
        float across = way.Length(), down = MathF.Atan2(d.Z, MathF.Max(1f, across)), steepest = fly.PitchDeg * MathF.PI / 180f;
        // How long until it is on top of the target, or in the ground beside it.
        float inTime = d.Length() / MathF.Max(1f, speed);
        bool breaks = fly.Hover ? across < FlyT.BreakShare * reach * (1.3f - 0.6f * a.Mind.Aggression)
            : inTime < FlyT.BreakS * (1.3f - 0.6f * a.Mind.Aggression) || (_now - pilot.PhaseAt > 20);
        if (breaks)
        {
            Stats.RunsBrokenOff++;
            // Past it and off to one side, far enough to come round on it again.
            Vector2 on = across > 1f ? way / across : new Vector2(MathF.Cos(yaw), MathF.Sin(yaw));
            Vector2 side = new Vector2(-on.Y, on.X) * (a.SimRng.NextFloat() < 0.5f ? -1 : 1) * a.SimRng.Range(0.3f, 1f);
            float out1 = MathF.Max(0.9f * reach, 3f * speed);
            pilot.AwayTo = new Vector3(Flat(aim) + (on + side) * out1, at.Z + (fly.Hover ? 0.3f : 0.5f) * out1 * MathF.Sin(steepest));
            pilot.UntilAt = _now + 3 + 1.3 * out1 / MathF.Max(fly.MinSpeedMs, 0.7f * fly.TopSpeedMs);
            Enter(pilot, FlightPhase.Away);
            return Toward(fly, yaw, at, pilot.AwayTo, speed, stop: false);
        }
        float turn = TurnTo(fly, yaw, way), off = MathF.Abs(WrapAngle(MathF.Atan2(way.Y, way.X) - yaw));
        if (!fly.Hover)
        {
            // It goes where it points: down the line to the target once it is ahead.
            if (off < 0.5f)
                floor -= MathF.Min(0.4f * ClearanceOf(a, fly), MathF.Max(0, -d.Z)); // a run goes lower than a cruise
            return new Vector4(turn, off > 1f ? -0.2f : 0.1f, 0, off < 0.5f ? Math.Clamp(speed * MathF.Tan(Math.Clamp(down, -steepest, steepest)) / MathF.Max(1f, fly.ClimbMs), -1f, 1f) : 0);
        }
        // One that hovers dips its nose by going forward: as fast as lays it on the target, faster while out of reach.
        float dip = Math.Clamp(-down / MathF.Max(0.05f, steepest), -0.3f, 1f);
        float throttle = off > 0.6f ? 0 : across > 0.85f * reach ? 1f : dip;
        float over = Math.Clamp(0.35f * across * MathF.Tan(steepest), ClearanceOf(a, fly), 0.5f * reach);
        float weave = 0.5f * (1f - a.Mind.DriveCare) * MathF.Sin((float)_now * 0.8f + a.Slot);
        return new Vector4(turn, throttle, weave, ClimbTo(fly, at.Z, aim.Z + over));
    }

    /// <summary>Straight down, slower the lower.</summary>
    private Vector4 SetDown(FlySpec fly, Vector3 at, Vector3 velocity, ref float floor)
    {
        float high = MathF.Max(0, at.Z - _map.GroundAt(Flat(at)));
        floor = float.NegativeInfinity;
        float sink = MathF.Min(fly.ClimbMs, 1f + 0.4f * high);
        return new Vector4(0, 0, 0, -sink / MathF.Max(1f, fly.ClimbMs));
    }

    /// <summary>Not into another aircraft: the one that is higher goes higher, the other lower.</summary>
    private void KeepApart(VehicleState v, FlySpec fly, Vector3 at, Vector3 velocity, ref Vector4 stick)
    {
        foreach (VehicleState o in _vehicleList)
        {
            if (o == v || !VehicleRacingModule.Flies(o) || !Ctx.VehicleAlive(o) || OverGround(o) < 1f)
                continue;
            ref EntityRecord e = ref _entities[o.EntityIndex];
            Vector3 d = VehicleAt(o) - at, closing = velocity - new Vector3(e.Vx, e.Vy, e.Vz);
            float when = Math.Clamp(Vector3.Dot(d, closing) / MathF.Max(1f, closing.LengthSquared()), 0f, 2.5f);
            if ((d - closing * when).Length() > fly.WidthM + VehicleRacingModule.WidthOf(o))
                continue;
            stick.W = d.Z > 0 || (d.Z == 0 && v.Id > o.Id) ? -0.7f : 1f;
            stick.X = Math.Clamp(stick.X + (o.Id > v.Id ? 0.6f : -0.6f), -1f, 1f);
        }
    }
}
