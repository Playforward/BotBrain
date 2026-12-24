using System.Net;
using System.Net.Sockets;
using System.Numerics;
using BotBrain.BodyKit;
using BotBrain.MapTool;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Tests;

public sealed class BodyKitTests
{
    private static GridMap FlatNavMap(string id = "arena", float size = 64f)
    {
        TriangleMesh mesh = new(
            [new(0, 0, 0), new(size, 0, 0), new(size, size, 0), new(0, size, 0)],
            [0, 1, 2, 0, 2, 3]);
        GridMap map = MeshMapBuilder.Build(id, mesh, [new MapSeed(new(size / 2, size / 2, 0.5f), 0, 1)], new MeshMapOptions { CellSize = 2f }, out _);
        return map.WithNav(NavMeshBuild.Build(mesh, NavMeshBuild.Default, out _));
    }

    private sealed class LoopbackBrain : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private FrameStream? _frames;
        private Thread? _thread;
        private volatile bool _stop;

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public List<(MessageType Type, byte[] Payload)> Received { get; } = [];
        public ManualResetEventSlim ByeReceived { get; } = new(false);

        public void Start(Func<FrameStream, MessageType, ReadOnlyMemory<byte>, bool>? onFrame = null)
        {
            _listener.Start();
            _thread = new Thread(() =>
            {
                using TcpClient client = _listener.AcceptTcpClient();
                client.NoDelay = true;
                using FrameStream frames = new(client.GetStream());
                _frames = frames;
                while (!_stop && frames.Read(out MessageType type, out ReadOnlyMemory<byte> payload))
                {
                    byte[] copy = payload.ToArray();
                    lock (Received)
                        Received.Add((type, copy));
                    if (type == MessageType.Bye)
                    {
                        ByeReceived.Set();
                        break;
                    }
                    if (onFrame is not null && onFrame(frames, type, payload))
                        continue;
                    if (type == MessageType.Hello)
                        frames.WriteJson(MessageType.Welcome, new Welcome { WorldId = 7, MapLoaded = true });
                }
            })
            { IsBackground = true };
            _thread.Start();
        }

        public void Send<T>(MessageType type, T value) => _frames!.WriteJson(type, value);

        public void SendAct(uint tick, ushort slot, float moveY, float lookX = 0, uint held = 0)
        {
            ActFrame act = new() { Tick = tick };
            act.Add(new ActRecord
            {
                Slot = slot,
                FromTick = tick,
                Axis0 = 0,
                Axis1 = (short)Math.Clamp((int)(moveY * 32767f), -32767, 32767),
                Axis2 = (short)Math.Clamp((int)(lookX * 32767f), -32767, 32767),
                Axis3 = 0,
                Held = held,
            });
            byte[] buf = new byte[1024];
            int len = act.Encode(ref buf);
            _frames!.Write(MessageType.Act, buf.AsSpan(0, len));
        }

        public void Dispose()
        {
            _stop = true;
            try { _listener.Stop(); } catch { }
            _thread?.Join(2000);
        }
    }

    [Fact]
    public void AttachClient_handles_staggered_seats_stale_control_watchdog_and_clean_bye()
    {
        using LoopbackBrain server = new();
        ManualResetEventSlim seatsAsked = new(false);
        server.Start((frames, type, _) =>
        {
            if (type == MessageType.Seats)
            {
                seatsAsked.Set();
                return true;
            }
            return false;
        });

        List<SeatTake> takes = [];
        List<SeatLeave> leaves = [];
        using AttachClient client = new() { StaleControlMs = 80 };
        client.SeatTaken += t => { lock (takes) takes.Add(t); };
        client.SeatLeft += l => { lock (leaves) leaves.Add(l); };

        Welcome welcome = client.Connect("127.0.0.1", server.Port, new Manifest { Title = "test", Space = new SpaceSpec { Map = new MapRef { Id = "arena", Hash = "h" } } });
        Assert.True(welcome.MapLoaded);
        Assert.Equal(7, welcome.WorldId);

        client.SendSeats(new SeatsMessage { Slots = [new SeatInfo { Slot = 0, Team = 0 }, new SeatInfo { Slot = 1, Team = 1 }] });
        Assert.True(seatsAsked.Wait(2000, TestContext.Current.CancellationToken));

        // Staggered seat takes + mid-match leave arrive asynchronously on the reader thread.
        server.Send(MessageType.SeatTake, new SeatTake { Slot = 0, Name = "Alpha", AccountId = "a0", PartyId = 3 });
        Thread.Sleep(25);
        server.Send(MessageType.SeatTake, new SeatTake { Slot = 1, Name = "Bravo", AccountId = "a1" });
        Assert.True(client.WaitForSeats(2, 2000));
        Assert.Equal(2, takes.Count);
        Assert.Equal(3, takes[0].PartyId);

        server.SendAct(1, 0, moveY: 0.9f, held: 1);
        Assert.True(client.WaitForActTick(1, 2000));
        long now = Environment.TickCount64;
        Assert.True(client.TryGetControl(0, now, out SlotControl fresh));
        Assert.True(fresh.MoveY > 0.8f);
        Assert.Equal(1u, fresh.Held);

        // Once older than StaleControlMs, TryGetControl returns false and GetControlOrNeutral zeroes inputs.
        Thread.Sleep(110);
        Assert.False(client.TryGetControl(0, Environment.TickCount64, out SlotControl stale));
        Assert.Equal(0f, stale.MoveY);
        Assert.Equal(0u, stale.Held);

        server.Send(MessageType.SeatLeave, new SeatLeave { Slot = 1, Reason = "human_joined" });
        SpinWait.SpinUntil(() => { lock (leaves) return leaves.Count == 1; }, 2000);
        Assert.Single(leaves);
        Assert.Equal((1, "human_joined"), (leaves[0].Slot, leaves[0].Reason));

        client.Dispose();
        client.Dispose(); // idempotent
        Assert.True(server.ByeReceived.Wait(2000, TestContext.Current.CancellationToken));
        lock (server.Received)
        {
            (MessageType t, byte[] p) = server.Received.Last(x => x.Type == MessageType.Bye);
            Assert.Empty(p);
        }
    }

    [Fact]
    public void FootBodyMotor_walks_on_navmesh_turns_by_curve_and_applies_posture_speeds()
    {
        GridMap map = FlatNavMap();
        NavMap nav = map.Nav!;
        FootBodyMotor motor = new(new FootMotorConfig
        {
            WalkSpeed = 4f,
            SprintSpeed = 6.5f,
            CrouchSpeed = 2f,
            ProneSpeed = 1f,
            Look = new LookSpec { MaxTurnDegS = 180f, Deadzone = 0.1f, CurveExponent = 2f, AimScale = 0.5f },
        });

        Assert.Equal(0f, motor.StickCurve(0.05f));
        Assert.Equal(2f, motor.ComputeSpeed(0, 1, sprinting: false, crouched: true, prone: false, aiming: false));
        Assert.Equal(1f, motor.ComputeSpeed(0, 1, sprinting: false, crouched: false, prone: true, aiming: false));
        Assert.Equal(6.5f, motor.ComputeSpeed(0, 1, sprinting: true, crouched: false, prone: false, aiming: true));

        Assert.True(nav.Floor(new Vector3(16, 16, 0), out long poly, out Vector3 start));
        FootBodyState state = new()
        {
            Position = new Vector2(start.X, start.Y),
            Height = start.Z,
            Polygon = poly,
            Grounded = true,
        };

        float dt = 1f / 30f;
        for (int i = 0; i < 30; i++)
            motor.Step(map, ref state, moveX: 0f, moveY: 1f, lookX: 0f, lookY: 0.5f,
                sprintHeld: true, crouched: false, prone: false, aiming: false, dt: dt);

        Assert.True(state.Position.X > start.X + 4f, $"expected forward X progress, got {state.Position}");
        Assert.True(state.Sprinting);
        Assert.True(state.Pitch > 0f);
        Assert.True(motor.StepJump(ref state));
        Assert.False(state.Grounded);
        motor.Step(map, ref state, 0, 1, 0, 0, false, false, false, false, dt);
        Assert.True(state.Height > start.Z);
    }

    [Fact]
    public void VelocityEstimator_and_TrappedTracker_handle_teleports_holds_and_isolated_points()
    {
        VelocityEstimator vel = new() { TeleportThresholdM = 12f, MaxSpeedMs = 25f, HoldVelocityMs = 300 };
        Assert.Equal(Vector2.Zero, vel.Update(1, new Vector3(0, 0, 0), 1000));
        Vector2 v = vel.Update(1, new Vector3(0.5f, 0, 0), 1100);
        Assert.InRange(v.X, 4.9f, 5.1f);
        // Still holds briefly when sample timestamp repeats position within 300 ms
        Vector2 held = vel.Update(1, new Vector3(0.5f, 0, 0), 1200);
        Assert.Equal(v, held);
        // Drops velocity after hold window
        Assert.Equal(Vector2.Zero, vel.Update(1, new Vector3(0.5f, 0, 0), 1550));
        // Teleport > 12 m zeroes velocity
        Assert.Equal(Vector2.Zero, vel.Update(1, new Vector3(40f, 0, 0), 1600));
        // Death zeroes velocity and prevents carryover on respawn
        vel.Update(1, new Vector3(40.5f, 0, 0), 1700);
        Assert.Equal(Vector2.Zero, vel.Update(1, new Vector3(40.5f, 0, 0), 1800, alive: false));
        Assert.Equal(Vector2.Zero, vel.Update(1, new Vector3(41f, 0, 0), 1900, alive: true));

        // Build map with two islands: huge quad [0..60, 0..60] and tiny disconnected quad [70..76, 0..6]
        TriangleMesh twoIslands = new(
            [
                new(0, 0, 0), new(60, 0, 0), new(60, 60, 0), new(0, 60, 0),
                new(70, 0, 0), new(76, 0, 0), new(76, 6, 0), new(70, 6, 0),
            ],
            [0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7]);
        GridMap splitMap = MeshMapBuilder.Build("split", twoIslands,
            [new MapSeed(new(30, 30, 0.5f), 0, 1), new MapSeed(new(73, 3, 0.5f), 1, 1)],
            new MeshMapOptions { CellSize = 2f }, out _);
        splitMap = splitMap.WithNav(NavMeshBuild.Build(twoIslands, NavMeshBuild.Default, out _));
        HashSet<int> trapped = TrappedTracker.FindTrappedIndices(splitMap.Nav!, [new Vector3(30, 30, 0), new Vector3(73, 3, 0)]);
        Assert.DoesNotContain(0, trapped);
        Assert.Contains(1, trapped);

        TrappedTracker tracker = new() { StuckRadiusM = 0.5f, StuckDurationMs = 100 };
        Assert.False(tracker.RecordPosition(9, new Vector2(30, 30), 1000));
        Assert.True(tracker.RecordPosition(9, new Vector2(30.1f, 30), 1150));
        Assert.True(TrappedTracker.TryFindRecoveryPoint(splitMap.Nav!, new Vector3(30, 30, 1), out Vector3 rec));
        Assert.InRange(rec.Z, -0.3f, 0.3f);
    }

    [Fact]
    public void CoordSpace_round_trips_y_up_and_z_up_spaces()
    {
        CoordSpace yCm = CoordSpace.YUpCentimetres;
        Vector3 gamePt = new(1250f, 300f, -450f);
        Vector3 brainPt = yCm.ToBrain(gamePt);
        Assert.Equal(new Vector3(12.5f, -4.5f, 3f), brainPt);
        Assert.Equal(gamePt, yCm.ToGame(brainPt));

        foreach (float yaw in new[] { 0f, 0.7f, -1.9f, MathF.PI / 2f })
        {
            Quaternion r = yCm.GameRotation(yaw, 0.25f);
            Assert.Equal(yaw, yCm.BrainYaw(r), 4);
            Assert.Equal(0.25f, yCm.BrainPitch(r), 4);
        }

        CoordSpace zM = CoordSpace.ZUpMetres;
        Vector3 zPt = new(10f, -4f, 2.5f);
        Assert.Equal(zPt, zM.ToGame(zM.ToBrain(zPt)));
        foreach (float yaw in new[] { 0f, 0.9f, -2.1f })
        {
            Quaternion r = zM.GameRotation(yaw, -0.3f);
            Assert.Equal(yaw, zM.BrainYaw(r), 4);
            Assert.Equal(-0.3f, zM.BrainPitch(r), 4);
        }
    }

    [Fact]
    public void GameProfile_and_MapPackageResolver_load_profile_json_and_maps()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"bb-bodykit-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string profilePath = Path.Combine(dir, "profile.json");
            File.WriteAllText(profilePath, """
                {
                  "game": "sample",
                  "look": { "max_turn_deg_s": 240, "max_pitch_deg_s": 130, "deadzone": 0.12, "curve_exponent": 1.8 },
                  "move": { "walk_ms": 4.4, "sprint_ms": 6.2, "crouch_ms": 2.1 },
                  "guns": [ { "label": "Rifle", "item": { "id": 1, "class": "rifle", "fire": "auto", "mag": 30, "reload_s": 2.1, "rounds_per_s": 9, "range_m": [0, 80] } } ]
                }
                """);
            GameProfile p = GameProfile.Load(profilePath);
            Assert.Equal("sample", p.Game);
            Assert.Single(p.Guns);
            Assert.Equal("Rifle", p.Guns[0].Label);
            FootMotorConfig cfg = p.ToFootMotorConfig();
            Assert.Equal(4.4f, cfg.WalkSpeed);
            Assert.Equal(240f, cfg.Look.MaxTurnDegS);

            GridMap map = FlatNavMap("sample_level");
            string mapFile = Path.Combine(dir, "sample_level-1.bbmap");
            File.WriteAllBytes(mapFile, map.Serialize());

            GridMap? loaded = MapPackageResolver.LoadFromDirectory(dir, "sample_level*.bbmap");
            Assert.NotNull(loaded);
            Assert.Equal("sample_level", loaded.Id);
            Assert.Single(MapPackageResolver.LoadAllFromDirectory(dir, "*.bbmap"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SeatTake_roundtrips_playstyle_hints_and_omits_when_null()
    {
        SeatTake full = new()
        {
            Slot = 2,
            Name = "Doc",
            AccountId = "bot-p1234",
            Archetype = "medic",
            Skill = 1.5f,
            Affinities = new Dictionary<string, float> { ["medic"] = 0.85f, ["engineer"] = 0.2f },
        };
        byte[] encoded = Json.Encode(full);
        string raw = System.Text.Encoding.UTF8.GetString(encoded);
        Assert.Contains("\"archetype\":\"medic\"", raw);
        Assert.Contains("\"skill\":1.5", raw);
        Assert.Contains("\"affinities\":", raw);

        SeatTake decoded = Json.Decode<SeatTake>(encoded);
        Assert.Equal("medic", decoded.Archetype);
        Assert.Equal(1.5f, decoded.Skill);
        Assert.NotNull(decoded.Affinities);
        Assert.Equal(0.85f, decoded.Affinities["medic"], 3);
        Assert.Equal(0.2f, decoded.Affinities["engineer"], 3);

        SeatTake bare = new() { Slot = 0, Name = "Plain", AccountId = "p0" };
        string bareJson = System.Text.Encoding.UTF8.GetString(Json.Encode(bare));
        Assert.DoesNotContain("archetype", bareJson);
        Assert.DoesNotContain("skill", bareJson);
        Assert.DoesNotContain("affinities", bareJson);
    }
}
