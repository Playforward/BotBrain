using System.Diagnostics;
using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;
using DotRecast.Core.Numerics;
using DotRecast.Detour;

namespace BotBrain.Core;

public static partial class BrainWarmup
{
    internal const int Ticks = 4 * Hz, AtLeast = 10;
    private const int Hz = 30, Side = 64, Car = 100, SpareCar = 101;
    private const double AtMostMs = 150;

    /// <summary>
    /// Six players on a small field for four seconds of a match, as fast as it goes: four on foot who meet over a zone and shoot,
    /// one at a wheel and one at its gun. The body here is the least that keeps them busy, not a game.
    /// What it returns says whether they were.
    /// </summary>
    internal static (int Ticks, int Faults, float WalkedM, int Shots) Play(double atMostMs = AtMostMs)
    {
        Manifest manifest = Game();
        using MemoryStream nowhere = new();
        World world = new(0, manifest, Field(), new BrainOptions
        {
            Seed = 1,
            RecordDirectory = AppContext.BaseDirectory, // a folder that is there; nothing is put in it
            OpenRecording = _ => nowhere,
        });
        Body[] bodies = new Body[6];
        for (int i = 0; i < bodies.Length; i++)
        {
            int team = TeamOf(i);
            world.AddAgent(i, team);
            bodies[i] = new Body { At = new Vector2(team == 0 ? 22 : 42, 27 + 3 * i), Yaw = team == 0 ? 0 : MathF.PI, Health = 100, Seat = i < 4 ? -1 : i - 4 };
        }
        world.OnPhase(new PhaseMessage { Phase = "live" });
        Vector2 car = new(12, 40);
        float carYaw = 0;
        ObserveFrame seen = new();
        ActFrame act = new();
        EventBatch events = new();
        byte[] wire = [];
        int ticks = 0, shots = 0;
        float walked = 0;
        long started = Stopwatch.GetTimestamp(); // of the ticks alone: what goes before is slow the first time, and is part of what this is for
        for (uint t = 1; t <= Ticks && (t <= AtLeast || Stopwatch.GetElapsedTime(started).TotalMilliseconds < atMostMs); t++)
        {
            if (t % (4 * Hz) == 1)
                world.SetGoals(new GoalsMessage { Goals = [new CaptureZoneGoal { Id = 1, X = 32, Y = 32, Radius = 6 }, new InteractTargetGoal { Id = 2, X = 50, Y = 40, Radius = 2, OwnerTeam = 1 }] });
            See(seen, t, bodies, car, carYaw);
            // By way of the wire, so that reading it is ready too.
            int length = seen.Encode(ref wire);
            ObserveFrame read = new();
            read.Decode(wire.AsSpan(0, length));
            if (events.Count > 0)
                world.OnEvents(events);
            events.Count = 0;
            events.Tick = t;
            act.Count = act.CommandCount = 0;
            world.Tick(read, act);
            act.Encode(ref wire);
            Vector2[] was = [.. bodies.Select(b => b.At)];
            Move(act, bodies, ref car, ref carYaw, events, t);
            ticks++;
            for (int i = 0; i < bodies.Length; i++)
                walked += Math.Min(1, Vector2.Distance(was[i], bodies[i].At));
            shots += events.Events.Take(events.Count).Count(e => e.Kind == EventKind.Shot);
        }
        world.Close();
        return (ticks, (int)world.Stats.Faults, walked, shots);
    }

    private static byte TeamOf(int slot) => (byte)(slot < 4 ? slot % 2 : 0); // both in the car are of one side

    private struct Body
    {
        public Vector2 At;
        public float Yaw, Pitch, Health;
        public int Seat;
        public bool Firing;
    }

    private static Manifest Game() => new()
    {
        Title = "warmup", Build = "0", BodyKind = "server_side", TickHz = Hz, Truth = "full", LookOutput = "stick",
        Space = new SpaceSpec { Kinds = [SpaceKinds.NavMesh3D], Map = new MapRef { Id = "warmup" } },
        Controls =
        [
            new ControlContract
            {
                ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter",
                Actions = ["fire", "reload", "sprint", "interact", "use_item", "give_up", "aim", "crouch", "prone", "jump", "melee", "swap_weapon"],
            },
            new ControlContract { ModeId = (byte)ControlMode.Drive, Name = "drive", Locomotion = Locomotions.Wheeled, Aiming = AimingKinds.None, Actions = ["leave"] },
            new ControlContract { ModeId = (byte)ControlMode.Turret, Name = "turret", Locomotion = Locomotions.Turret, Actions = ["fire", "leave"] },
        ],
        Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
        KitCatalog =
        [
            Gun(1, "rifle", 30, 2.4f, 10, 80), Gun(2, "machine_gun", 200, 5, 12, 120),
            new KitEntrySpec
            {
                Id = 3, SlotKind = SlotKinds.Gear, Class = "frag", Delivery = new DeliverySpec { Kind = DeliveryKinds.ArcThrow, RangeM = [8, 30], BlastM = 7, FuseS = 3, ThrowMS = 16 },
                Resource = new ResourceCostSpec { Kind = CostKinds.Charges, Count = 2 }, Effects = [new EffectSpec { Kind = EffectKinds.Damage, Amount = 100 }],
            },
        ],
        GoalKinds = [GoalKinds.CaptureZone, GoalKinds.InteractTarget],
        Vehicles =
        [
            new VehicleSpec
            {
                Id = 1, Class = "wheeled", Health = 500, ReachM = 4, Drive = new DriveSpec(), Guns = [new GunSpec { Items = [2], ShotsToOverheat = 60, CoolS = 3, OverheatS = 4 }],
                Seats = [new SeatSpec { Role = "driver", Mode = "drive" }, new SeatSpec { Role = "gunner", Mode = "turret", Gun = 0 }],
            },
        ],
    };

    private static KitEntrySpec Gun(ushort id, string kind, int mag, float reload, float perS, float far) => new()
    {
        Id = id, Class = kind, Delivery = new DeliverySpec { Fire = "auto", RangeM = [5, far] },
        Resource = new ResourceCostSpec { Mag = mag, ReloadS = reload, RoundsPerS = perS, RecoilPitchDeg = 0.3f, RecoilYawDeg = 0.1f, RecoilRecoverS = 0.2f },
        Effects = [new EffectSpec { Kind = EffectKinds.Damage, Amount = 25 }],
    };

    /// <summary>An eighth of the field's side: the floor's polygons, and the four blocks that stand on it, are squares of this.</summary>
    private const int Square = 8, Across = Side / Square;

    private static bool Block(int x, int y) => x is 2 or 5 && y is 2 or 5;

    /// <summary>Flat ground with four blocks on it: the raster, the solid geometry and a nav mesh, as a baked map has them.</summary>
    private static GridMap Field()
    {
        byte[] blocked = new byte[Side * Side];
        for (int i = 0; i < blocked.Length; i++)
            blocked[i] = (byte)(Block(i % Side / Square, i / Side / Square) ? 1 : 0);
        List<Vector3> corners = [new(0, 0, 0), new(Side, 0, 0), new(Side, Side, 0), new(0, Side, 0)];
        List<int> triangles = [0, 1, 2, 0, 2, 3];
        for (int y = 0; y < Across; y++)
            for (int x = 0; x < Across; x++)
                if (Block(x, y))
                    for (int side = 0; side < 4; side++)
                    {
                        Vector3 Corner(int k) => new((x + (k is 1 or 2 ? 1 : 0)) * Square, (y + (k is 2 or 3 ? 1 : 0)) * Square, 0);
                        int first = corners.Count;
                        Vector3 up = new(0, 0, 3), a = Corner(side), b = Corner((side + 1) % 4);
                        corners.AddRange([a, b, b + up, a + up]);
                        triangles.AddRange([first, first + 1, first + 2, first, first + 2, first + 3]);
                    }
        return new GridMap("warmup", Side, Side, 1, blocked,
        [
            new MapPoint(MapPointKind.Spawn, 0, 0, new Vector2(6, 32), 4), new MapPoint(MapPointKind.Spawn, 1, 1, new Vector2(58, 32), 4),
            new MapPoint(MapPointKind.Zone, 255, 1, new Vector2(32, 32), 6), new MapPoint(MapPointKind.Interest, 255, 2, new Vector2(32, 10), 3),
            new MapPoint(MapPointKind.Vantage, 255, 3, new Vector2(50, 50), 2),
        ], ground: new float[blocked.Length], mesh: new TriangleMesh([.. corners], [.. triangles]), nav: Floor());
    }

    private static NavMap Floor()
    {
        const int Corners = 4, None = 0xffff;
        int[] number = new int[Across * Across]; // of each square's polygon
        int count = 0;
        for (int i = 0; i < number.Length; i++)
            number[i] = Block(i % Across, i / Across) ? None : count++;
        int At(int x, int y) => x < 0 || y < 0 || x >= Across || y >= Across ? None : number[y * Across + x];
        int[] vertices = new int[(Across + 1) * (Across + 1) * 3], polygons = new int[count * Corners * 2];
        for (int i = 0; i < vertices.Length / 3; i++)
            (vertices[3 * i], vertices[3 * i + 2]) = (i % (Across + 1) * Square, i / (Across + 1) * Square);
        for (int i = 0; i < number.Length; i++)
        {
            if (number[i] == None)
                continue;
            int x = i % Across, y = i / Across, v = y * (Across + 1) + x;
            // Round by way of y first, as Detour has them; after the corners, who is over each edge.
            int[] polygon = [v, v + Across + 1, v + Across + 2, v + 1, At(x - 1, y), At(x, y + 1), At(x + 1, y), At(x, y - 1)];
            polygon.CopyTo(polygons, number[i] * Corners * 2);
        }
        NavMap.Body body = new(0.4f, 1.8f, 0.4f, 3, 1);
        DtNavMesh mesh = new();
        mesh.Init(DtNavMeshBuilder.CreateNavMeshData(new DtNavMeshCreateParams
        {
            verts = vertices, vertCount = vertices.Length / 3, polys = polygons, polyCount = count, nvp = Corners,
            polyFlags = [.. Enumerable.Repeat(NavMap.Walkable, count)], polyAreas = new int[count],
            // One drop, past a block.
            offMeshConVerts = [20, 0, 14, 20, 0, 26], offMeshConRad = [0.4f], offMeshConDir = [0], offMeshConAreas = [NavMap.DropArea], offMeshConFlags = [NavMap.Walkable], offMeshConUserID = [1], offMeshConCount = 1,
            bmin = default, bmax = new RcVec3f(Side, 4, Side), cs = 1, ch = 0.2f, buildBvTree = true,
            walkableHeight = body.Height, walkableRadius = body.Radius, walkableClimb = body.Climb,
        }), Corners, 0);
        return new NavMap(mesh, body);
    }

    private static void See(ObserveFrame f, uint tick, Body[] bodies, Vector2 car, float carYaw)
    {
        f.Tick = tick;
        f.TimeMs = tick * 1000 / Hz;
        f.EntityCount = f.AgentCount = 0;
        f.Entities[f.EntityCount++] = new EntityRecord { Id = Car, Kind = EntityKind.Vehicle, Team = 0, Flags = EntityFlags.Alive, X = car.X, Y = car.Y, Yaw = carYaw, Appearance = 1, Health = 254 };
        f.Entities[f.EntityCount++] = new EntityRecord { Id = SpareCar, Kind = EntityKind.Vehicle, Team = 1, Flags = EntityFlags.Alive, X = 54, Y = 26, Yaw = MathF.PI, Appearance = 1, Health = 254 };
        for (int i = 0; i < bodies.Length; i++)
        {
            ref Body b = ref bodies[i];
            bool seated = b.Seat >= 0;
            f.Entities[f.EntityCount++] = new EntityRecord
            {
                Id = (uint)(i + 1), Kind = EntityKind.Player, Team = TeamOf(i), X = seated ? car.X : b.At.X, Y = seated ? car.Y : b.At.Y, Yaw = b.Yaw, Pitch = b.Pitch, HeldItem = 1,
                Flags = (b.Health > 0 ? EntityFlags.Alive : EntityFlags.None) | (seated ? EntityFlags.InSeat : EntityFlags.None) | (b.Firing ? EntityFlags.Firing : EntityFlags.None),
                Health = (byte)(Math.Max(0, b.Health) * 2.54f), Parent = seated ? Car : 0u, Seat = seated ? (byte)b.Seat : (byte)255,
            };
            f.Agents[f.AgentCount++] = new AgentRecord
            {
                Slot = (ushort)i, Entity = (uint)(i + 1), AmmoInMag = (ushort)(30 - tick % 30), AmmoReserve = 120,
                ControlMode = b.Seat switch { 0 => ControlMode.Drive, 1 => ControlMode.Turret, _ => ControlMode.FootShooter },
            };
        }
    }

    private static void Move(ActFrame act, Body[] bodies, ref Vector2 car, ref float carYaw, EventBatch events, uint tick)
    {
        const float Dt = 1f / Hz, Full = short.MaxValue;
        for (int i = 0; i < act.Count; i++)
        {
            ref readonly ActRecord r = ref act.Records[i];
            ref Body b = ref bodies[r.Slot];
            if (b.Health <= 0)
            {
                if (tick % (2 * Hz) == 0)
                    (b.Health, b.At) = (100, new Vector2(TeamOf(r.Slot) == 0 ? 6 : 58, 32));
                continue;
            }
            if (b.Seat == 0)
            {
                float speed = r.Axis1 / Full * 10;
                carYaw -= r.Axis0 / Full * speed / 8 * Dt;
                car = Vector2.Clamp(car + speed * Dt * new Vector2(MathF.Cos(carYaw), MathF.Sin(carYaw)), new Vector2(3), new Vector2(Side - 3));
                b.Yaw = carYaw;
                continue;
            }
            b.Yaw -= r.Axis2 / Full * 3.5f * Dt;
            b.Pitch = Math.Clamp(b.Pitch + r.Axis3 / Full * 2 * Dt, -1, 1);
            b.Firing = (r.Held & 1) != 0;
            Vector2 ahead = new(MathF.Cos(b.Yaw), MathF.Sin(b.Yaw)), from = b.Seat > 0 ? car : b.At;
            if (b.Seat < 0)
                b.At = Vector2.Clamp(b.At + 5 * Dt * (r.Axis1 / Full * ahead + r.Axis0 / Full * new Vector2(ahead.Y, -ahead.X)), new Vector2(2), new Vector2(Side - 2));
            if (!b.Firing || tick % 3 != 0)
                continue;
            events.Add(new EventRecord { Kind = EventKind.Shot, A = (uint)(r.Slot + 1), X = from.X, Y = from.Y, Z = 1.6f });
            for (int v = 0; v < 4; v++)
            {
                Vector2 to = bodies[v].At - from;
                if (TeamOf(v) == TeamOf(r.Slot) || bodies[v].Health <= 0 || Vector2.Dot(Vector2.Normalize(to), ahead) < 0.995f)
                    continue;
                bodies[v].Health -= 15;
                events.Add(new EventRecord { Kind = EventKind.Damage, A = (uint)(v + 1), B = (uint)(r.Slot + 1), X = -to.X / to.Length(), Y = -to.Y / to.Length(), Value = 15 });
                if (bodies[v].Health <= 0)
                    events.Add(new EventRecord { Kind = EventKind.Death, A = (uint)(v + 1), B = (uint)(r.Slot + 1), C = 1 });
                break;
            }
        }
    }
}
