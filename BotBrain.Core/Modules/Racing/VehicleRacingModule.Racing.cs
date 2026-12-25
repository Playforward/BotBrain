using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>One racer's race.</summary>
internal sealed class RacerState
{
    /// <summary>How many gates it has passed, laps and all; when it reacts to the start.</summary>
    public int Passed;
    public double GoAt = double.NaN, FinishedAt = double.NaN;
    /// <summary>The side it is passing on (−1 right, 1 left, 0 not passing) and until when it sticks to that.</summary>
    public int PassSide;
    public double PassUntil;
    /// <summary>The car it last set out to pass, and when: one thought about a car, not one a tick.</summary>
    public uint Passing;
    public double PassingSince = double.NegativeInfinity;
    /// <summary>The bend a mistake was last thought about (its index on the line), and how much too fast this one is taken.</summary>
    public int BendSeen = -1;
    public float TooFast = 1;
    public bool WentBack;
    public double StuckSince = double.NaN, ReverseUntil;

    public void ClearHands()
    {
        PassSide = 0;
        TooFast = 1;
        BendSeen = -1;
        StuckSince = double.NaN;
        ReverseUntil = 0;
    }

    public void NewRace()
    {
        ClearHands();
        (Passed, GoAt, FinishedAt, WentBack) = (0, double.NaN, double.NaN, false);
    }
}

/// <summary>
/// Racing (2026-12-23): the <c>checkpoints</c> objective at the wheel. Everyone knows the quick way round
/// (<see cref="RacingLine"/>); what differs is the hands. A quick driver uses nearly all the grip there is and a careful one
/// leaves some; each brakes late now and then, oftener with somebody close behind; each holds its own line within a metre or
/// so. A slower car ahead is passed on the side with room, the inside of the next bend for choice, and followed when there is
/// none; two abreast leave each other a car's width.
/// </summary>
internal sealed partial class VehicleRacingModule
{
    internal sealed class Course
    {
        public int Id;
        public Vector3[] Gates = [];
        public float[] Wide = [];
        public int Laps;
        public bool Locked;
        /// <summary>The quick way round for each class of car (vehicle class id), being worked out or ready.</summary>
        public readonly Dictionary<int, Task<RacingLine?>> Lines = [];
        public int ToPass => Math.Max(1, Laps) * Gates.Length;
    }

    private Course? _course;

    internal void SetCourse(ObjectivesMessage message)
    {
        ObjectiveInfo? race = RacingT.Enabled ? message.Objectives.Find(o => o.Primitive == "checkpoints" && o.Points is { Count: > 0 }) : null;
        if (race is null)
        {
            _course = null;
            return;
        }
        Vector3[] gates = [.. race.Points!.Select(p => new Vector3(p[0], p[1], p.Length > 2 ? p[2] : _map.GroundAt(new Vector2(p[0], p[1]))))];
        if (_course is { } same && same.Id == race.Id && same.Gates.SequenceEqual(gates) && same.Laps == (race.Laps ?? 0))
        {
            same.Locked = race.Locked; // the same race told again
            return;
        }
        _course = new Course
        {
            Id = race.Id, Gates = gates, Laps = race.Laps ?? 0, Locked = race.Locked,
            Wide = [.. race.Points!.Select(p => p.Length > 3 && p[3] > 0 ? p[3] : race.Radius > 0 ? race.Radius : RacingT.UsualGateM)],
        };
        foreach (Agent a in _agents)
            a.Vehicle.Racer.NewRace();
    }

    internal void OnCourseEvent(int id, ObjectiveFlags flags)
    {
        if (_course is { } course && course.Id == id)
            course.Locked = (flags & ObjectiveFlags.Locked) != 0;
    }

    /// <summary>The body's own count of who has passed what: a racer's, or its vehicle's.</summary>
    internal void OnCheckpoint(ref EventRecord e)
    {
        if (_course is null || !_entityIndex.TryGetValue(e.A, out int who))
            return;
        if (Ctx.VehicleOf.TryGetValue(e.A, out int k))
            who = _vehicleList[k].Occupant.Length > 0 && DriverSeat(_vehicleList[k].Class) is int seat and >= 0 ? _vehicleList[k].Occupant[seat] : -1;
        if (who >= 0 && _agentOfEntity[who] >= 0)
            Pass(_agents[_agentOfEntity[who]], (int)e.B);
    }

    private void Pass(Agent a, int passed)
    {
        RacerState racer = a.Vehicle.Racer;
        if (passed <= racer.Passed)
            return;
        Stats.RacePasses += passed - racer.Passed;
        racer.Passed = passed;
        racer.WentBack = false;
        if (passed < _course!.ToPass || !double.IsNaN(racer.FinishedAt))
            return;
        racer.FinishedAt = _now;
        Stats.RaceFinishes++;
    }

    private bool Racing(Agent a) => _course is not null && a.Vehicle.Mode == ControlMode.Drive;

    /// <summary>The quick way round for this car, or null while it is still being worked out.</summary>
    private RacingLine? LineFor(VehicleState v, Vector3 at)
    {
        Course course = _course!;
        if (!course.Lines.TryGetValue(v.Class.Spec.Id, out Task<RacingLine?>? line))
        {
            DriveSpec d = Ctx.DriveOf(v.Class);
            RacingLine.Car car = new(d.WidthM / 2, d.TopSpeedMs, d.LateralMs2 ?? RacingT.UsualGripMs2, d.BrakeMs2 * RacingT.BrakeShare,
                d.TurnRadiusM, d.MaxYawDegS * MathF.PI / 180f, Floats(v));
            CancellationToken ct = Ctx.Cts.Token;
            course.Lines[v.Class.Spec.Id] = line = Ctx.InBackground(() => RacingLine.Build(_map, at, course.Gates, course.Wide, course.Laps > 0, car, ct), ct);
        }
        if (!line.IsCompleted && Ctx.Options.WaitForDriveRoutes)
            Task.WaitAny([line], 20000);
        return line.IsCompletedSuccessfully ? line.Result : null;
    }

    /// <summary>Where every car is on the quick way round: the point beside it, and how far left of the road's middle it is.</summary>
    internal void UpdateCourse()
    {
        if (_course is not { } course)
            return;
        foreach (VehicleState v in _vehicleList)
        {
            if (!Ctx.VehicleAlive(v) || !Ctx.HasDriver(v) || !course.Lines.TryGetValue(v.Class.Spec.Id, out Task<RacingLine?>? line) || !line.IsCompletedSuccessfully || line.Result is not { } way)
            {
                v.CourseAt = -1;
                continue;
            }
            Vector2 at = Flat(VehicleAt(v));
            const int around = 24;
            int best = v.CourseAt;
            float near = float.MaxValue;
            if (best >= 0)
                Search(best - around, best + around);
            float wide = 2f * (way.Left[Math.Max(0, best)] + way.Right[Math.Max(0, best)]) + 10f;
            if (best < 0 || near > wide * wide)
                Search(0, way.Count - 1); // new to the race, or thrown off it
            v.CourseAt = best;
            v.CourseSide = Vector2.Dot(at - Flat(way.Middle[best]), way.Side[best]);

            void Search(int from, int to)
            {
                for (int i = from; i <= to; i++)
                {
                    int k = way.Wrap(i);
                    float d = Vector2.DistanceSquared(Flat(way.Middle[k]), at);
                    if (d < near)
                        (near, best) = (d, k);
                }
            }
        }
    }

    /// <summary>How well this player drives, 0 to 1, about a half in the middle.</summary>
    private static float RaceCraft(Agent a) => Math.Clamp(1f / (1f + MathF.Exp(-1.1f * a.Mind.Skill)) + 0.1f * (a.Mind.DriveLove - 0.5f), 0f, 1f);

    internal static float RaceCraftForTest(Agent a) => RaceCraft(a);
    internal RacingLine? CourseLineForTest(int cls) => _course?.Lines.TryGetValue(cls, out Task<RacingLine?>? line) == true ? line.Result : null;

    private static readonly Vector2 OnTheBrake = new(0, -1);

    /// <summary>Wheel and pedals of a race for this tick.</summary>
    private Vector2 RaceSkill(Agent a, VehicleState v, Vector2 at, float z, float yaw, float speed, DriveSpec drive, float dt)
    {
        Course course = _course!;
        RacerState racer = a.Vehicle.Racer;
        RacingLine? way = LineFor(v, new Vector3(at, z));
        if (course.Locked)
        {
            racer.GoAt = double.NaN;
            return OnTheBrake with { Y = speed > 0.3f ? -1 : 0 };
        }
        if (double.IsNaN(racer.GoAt))
            racer.GoAt = _now + RacingT.StartMinS + (RacingT.StartMaxS - RacingT.StartMinS) * (1f - RaceCraft(a)) * a.SimRng.NextFloat();
        if (_now < racer.GoAt)
            return default;
        int next = racer.Passed % course.Gates.Length;
        if (racer.Passed < course.ToPass && Vector2.Distance(at, Flat(course.Gates[next])) < course.Wide[next] + drive.WidthM / 2)
        {
            Pass(a, racer.Passed + 1);
            next = racer.Passed % course.Gates.Length;
        }
        if (way is null || v.CourseAt < 0)
            return SteerFor(a, Flat(course.Gates[next]), at, yaw, speed, drive, 0.5f * drive.TopSpeedMs);
        if (Unstick(a, way, v, at, yaw, speed) is { } back)
            return back;
        // A gate missed (pushed off, cut too fine): back for it, as whoever wants to finish does.
        float beyond = way.Ahead(way.Gate[next], v.CourseAt);
        if (racer.Passed < course.ToPass && beyond > 2f * course.Wide[next] + drive.LengthM && beyond < 0.25f * way.Count * way.StepM && racer.Passed > 0)
        {
            if (!racer.WentBack)
                Stats.RaceBacks++;
            racer.WentBack = true;
            return SteerFor(a, Flat(course.Gates[next]), at, yaw, speed, drive, 0.35f * drive.TopSpeedMs);
        }
        return AlongTheLine(a, v, way, at, yaw, speed, drive);
    }

    private Vector2 AlongTheLine(Agent a, VehicleState v, RacingLine way, Vector2 at, float yaw, float speed, DriveSpec drive)
    {
        RacerState racer = a.Vehicle.Racer;
        float craft = RaceCraft(a), half = drive.WidthM / 2;
        int here = v.CourseAt;
        int Ahead(float metres) => way.Wrap(here + (int)MathF.Round(metres / way.StepM));
        float look = Math.Clamp(3f + (0.32f + 0.1f * (1f - craft)) * speed, 5f, SteerAheadMost(drive)) + drive.DriftS * speed;
        int to = Ahead(look);
        // Its own idea of the line: a slow drift about it, wider in poor hands.
        float want = way.Offset[to] + (0.15f + 0.6f * (1f - craft)) * MathF.Sin((float)_now * 0.37f + 1.7f * a.Slot);
        float target = way.Speed[Ahead(0.12f * speed)] * (RacingT.SlowPace + (RacingT.QuickPace - RacingT.SlowPace) * craft) * Mistake(a, v, way, speed);
        Traffic(a, v, way, here, to, half, speed, ref want, ref target);
        want = Math.Clamp(want, -way.Right[to], way.Left[to]);
        // Well off the road (a mistake, a shove): ease back onto it rather than dive.
        float off = MathF.Max(0, MathF.Max(v.CourseSide - way.Left[here], -way.Right[here] - v.CourseSide));
        if (off > 1f)
            target = MathF.Min(target, 0.6f * drive.TopSpeedMs);
        if (!double.IsNaN(racer.FinishedAt))
            target *= (float)Math.Clamp(1 - (_now - racer.FinishedAt) / 8, 0, 0.7); // over the line: off the throttle, and to a stop
        return SteerFor(a, way.At(to, want), at, yaw, speed, drive, target);
    }

    /// <summary>One thought per bend: this one is braked for too late, or not.</summary>
    private float Mistake(Agent a, VehicleState v, RacingLine way, float speed)
    {
        RacerState racer = a.Vehicle.Racer;
        int ahead = way.Wrap(v.CourseAt + (int)(1.5f * speed / way.StepM));
        bool braking = way.Speed[ahead] < 0.85f * way.Speed[v.CourseAt];
        if (!braking)
        {
            if (racer.BendSeen >= 0 && way.Ahead(racer.BendSeen, v.CourseAt) > 0.5f * speed)
                (racer.BendSeen, racer.TooFast) = (-1, 1); // through it
            return racer.TooFast;
        }
        if (racer.BendSeen >= 0)
            return racer.TooFast;
        racer.BendSeen = ahead;
        float wild = 0.6f * (1f - RaceCraft(a)) + 0.4f * (1f - a.Mind.DriveCare);
        float chance = (RacingT.LeastMistake + (RacingT.MostMistake - RacingT.LeastMistake) * wild) * (SomebodyBehind(v, way, speed) ? 2f : 1f);
        if (a.SimRng.NextFloat() < chance * CleanLine(a))
        {
            racer.TooFast = a.SimRng.Range(1.08f, 1.22f);
            Stats.RaceMistakes++;
        }
        else if (DivesIn(a, v, way, speed))
        {
            racer.TooFast = a.SimRng.Range(1.05f, 1.12f); // on purpose
            Stats.RaceDives++;
        }
        return racer.TooFast;
    }

    private bool SomebodyBehind(VehicleState v, RacingLine way, float speed)
    {
        foreach (VehicleState o in _vehicleList)
            if (o != v && o.CourseAt >= 0 && way.Ahead(o.CourseAt, v.CourseAt) is > 0 and float gap && gap < speed)
                return true;
        return false;
    }

    /// <summary>The cars around: past the slower one ahead, behind it when there is no way by, and never into the one alongside.</summary>
    private void Traffic(Agent a, VehicleState v, RacingLine way, int here, int to, float half, float speed, ref float want, ref float target)
    {
        RacerState racer = a.Vehicle.Racer;
        float length = Ctx.DriveOf(v.Class).LengthM, reach = MathF.Max(3f * length, speed), spare = 0.5f + 0.7f * a.Mind.DriveCare + RoomToSpare(a);
        VehicleState? front = null;
        float gap = reach;
        foreach (VehicleState o in _vehicleList)
        {
            if (o == v || o.CourseAt < 0 || o.Class.Spec.Id != v.Class.Spec.Id && way.Count <= o.CourseAt)
                continue;
            float ahead = way.Ahead(here, o.CourseAt), room = half + 0.5f * WidthOf(o) + spare;
            if (MathF.Abs(ahead) < length + 1f)
            {
                // Abreast: leave each other room.
                float side = v.CourseSide - o.CourseSide;
                if (MathF.Abs(want - o.CourseSide) < room || MathF.Sign(want - o.CourseSide) != MathF.Sign(side))
                    want = o.CourseSide + (side >= 0 ? room : -room);
            }
            else if (ahead > 0 && ahead < gap)
                (front, gap) = (o, ahead);
        }
        if (front is null || _now > racer.PassUntil && racer.PassSide != 0)
            racer.PassSide = 0;
        if (front is null)
            return;
        if (CoverIt(a, v, front, gap, length, speed, ref want, ref target))
        {
            racer.PassSide = 0; // its side's first car: not past it (VehicleRacingModule.TeamRacing.cs)
            return;
        }
        float theirs = Ctx.VehicleSpeed(front), clear = half + 0.5f * WidthOf(front) + spare;
        if (target < theirs + 0.5f || MathF.Abs(want - front.CourseSide) >= clear)
            return; // no quicker than they are, or already going by
        float left = way.Left[to] - front.CourseSide - clear, right = front.CourseSide - clear + way.Right[to];
        if (racer.PassSide == 0 && MathF.Max(left, right) > 0)
        {
            // The inside of the next bend for choice, for whoever thinks that far.
            float bend = way.Bend[way.Wrap(to + (int)(speed / way.StepM))];
            float inside = MathF.Abs(bend) > 0.004f ? MathF.Sign(bend) * 1.5f * a.Mind.Savvy : 0;
            racer.PassSide = left + inside >= right - inside && left > 0 || right <= 0 ? 1 : -1;
            racer.PassUntil = _now + a.SimRng.Range(3f, 6f);
            if (racer.Passing != front.Id || _now - racer.PassingSince > 10)
                Stats.RaceOvertakes++;
            (racer.Passing, racer.PassingSince) = (front.Id, _now);
        }
        if (racer.PassSide != 0 && (racer.PassSide > 0 ? left : right) > 0)
        {
            want = front.CourseSide + racer.PassSide * clear;
            if (gap < 1.5f * length && MathF.Abs(v.CourseSide - front.CourseSide) < 0.7f * clear)
                target = MathF.Min(target, theirs + 1f); // not out from behind it yet
            return;
        }
        target = MathF.Min(target, theirs + 0.6f * (gap - length - 1f - 0.12f * speed)); // tucked in behind
    }

    /// <summary>Against something and getting nowhere: back off with the wheel over, then on.</summary>
    private Vector2? Unstick(Agent a, RacingLine way, VehicleState v, Vector2 at, float yaw, float speed)
    {
        RacerState racer = a.Vehicle.Racer;
        Vector2 on = Flat(way.Middle[way.Wrap(v.CourseAt + (int)(8f / way.StepM))]) - at;
        float off = WrapAngle(MathF.Atan2(on.Y, on.X) - yaw);
        if (_now < racer.ReverseUntil)
            return new Vector2(MathF.Sign(off), -0.9f);
        if (MathF.Abs(speed) > 1f || a.Vehicle.DriveStick.Y < 0.3f)
            racer.StuckSince = double.NaN;
        else if (double.IsNaN(racer.StuckSince))
            racer.StuckSince = _now;
        else if (_now - racer.StuckSince > 1)
        {
            racer.StuckSince = double.NaN;
            racer.ReverseUntil = _now + a.SimRng.Range(1f, 2f);
            Stats.DriveStucks++;
        }
        return null;
    }

    /// <summary>The wheel toward a point and the pedals toward a speed.</summary>
    private Vector2 SteerFor(Agent a, Vector2 to, Vector2 at, float yaw, float speed, DriveSpec drive, float target)
    {
        Vector2 d = to - at;
        float off = WrapAngle(MathF.Atan2(d.Y, d.X) - yaw);
        // The turn that ends on the point; the wheel asks for it by the radius, and by the most the vehicle can be turned.
        float bend = 2f * MathF.Sin(Math.Clamp(off, -MathF.PI / 2, MathF.PI / 2)) / MathF.Max(1f, d.Length());
        float steer = MathF.Abs(off) > MathF.PI / 2 ? -MathF.Sign(off) : Math.Clamp(-bend * MathF.Max(1f, drive.TurnRadiusM), -1f, 1f);
        if (MathF.Abs(off) > MathF.PI / 2)
            target = MathF.Min(target, MathF.Sqrt(drive.LateralMs2 ?? RacingT.UsualGripMs2) * MathF.Sqrt(drive.TurnRadiusM));
        PressForSpeed(a, target - speed, off, speed);
        return new Vector2(steer, Math.Clamp((target - speed) * 0.7f + (target > speed ? 0.3f : 0f), -1f, 1f));
    }
}
