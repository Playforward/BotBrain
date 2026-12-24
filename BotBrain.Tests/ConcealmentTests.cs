using System.IO.Compression;
using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.MapTool;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>
/// Soft concealment and foliage occlusion:
/// optical attenuation volumes, posture-aware tall grass, muzzle-flash &amp; sprint
/// breakthroughs, loose bush suppression without wallhack tracking, hard-cover
/// bailout under fire, and `.bbmap` v5 / `.bbrec` block 22 serialization.
/// </summary>
public sealed class ConcealmentTests
{
    private sealed class Rig
    {
        public required Simulation Sim;
        public required World World;
        public readonly ObserveFrame Observe = new();
        public readonly ActFrame Act = new();
        public readonly EventBatch Events = new();
        public Action<Rig>? BeforeTick;
        public Action<Rig>? AfterTick;

        public void Run(int ticks, Func<Rig, bool>? until = null)
        {
            for (int t = 0; t < ticks; t++)
            {
                Sim.Step();
                Sim.FillObserve(Observe);
                Sim.FillEvents(Events);
                BeforeTick?.Invoke(this);
                World.OnEvents(Events);
                World.Tick(Observe, Act);
                Sim.ApplyAct(Act);
                AfterTick?.Invoke(this);
                if (until?.Invoke(this) == true)
                    return;
            }
        }
    }

    private static GridMap FlatOpenMap(ConcealmentMap? concealment = null, bool withWall = false)
    {
        const int size = 128;
        byte[] blocked = new byte[size * size];
        for (int i = 0; i < size; i++)
            blocked[i] = blocked[(size - 1) * size + i] = blocked[i * size] = blocked[i * size + size - 1] = 1;

        List<Vector3> verts = [];
        List<int> tris = [];
        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            int idx = verts.Count;
            verts.AddRange([a, b, c, d]);
            tris.AddRange([idx, idx + 1, idx + 2, idx, idx + 2, idx + 3]);
        }
        Quad(new(0, 0, 0), new(size, 0, 0), new(size, size, 0), new(0, size, 0));
        if (withWall)
        {
            // Solid 1 m wall at x = 66..67, y = 60..72, height = 2.5 m (cover around corner from bush)
            float x0 = 66f, x1 = 67f, y0 = 60f, y1 = 72f, z0 = 0f, z1 = 2.5f;
            Quad(new(x0, y0, z1), new(x1, y0, z1), new(x1, y1, z1), new(x0, y1, z1));
            Quad(new(x0, y0, z0), new(x1, y0, z0), new(x1, y0, z1), new(x0, y0, z1));
            Quad(new(x0, y1, z0), new(x1, y1, z0), new(x1, y1, z1), new(x0, y1, z1));
            Quad(new(x0, y0, z0), new(x0, y1, z0), new(x0, y1, z1), new(x0, y0, z1));
            Quad(new(x1, y0, z0), new(x1, y1, z0), new(x1, y1, z1), new(x1, y0, z1));
            for (int y = 60; y <= 71; y++)
                blocked[y * size + 66] = 1;
        }
        TriangleMesh mesh = new([.. verts], [.. tris]);
        float[] ground = new float[size * size];
        List<MapPoint> points =
        [
            new MapPoint(MapPointKind.Spawn, 0, 0, new Vector2(20, 64), 2f, 0f),
            new MapPoint(MapPointKind.Spawn, 1, 1, new Vector2(108, 64), 2f, 0f),
        ];
        return new GridMap("test-conceal", size, size, 1f, blocked, points, default, ground, null, mesh, null, concealment);
    }

    private static Rig Build(GridMap map, ulong seed, Action<Simulation> seat, bool extendedVerbs = true, string? recordDir = null)
    {
        Simulation sim = new(map, seed) { ExtendedVerbs = extendedVerbs };
        seat(sim);
        World world = new(1, sim.BuildManifest(), map, new BrainOptions
        {
            ForceFullFidelity = true,
            Seed = seed,
            Tuning = Fixtures.WithoutIndividuality(),
            RecordDirectory = recordDir,
        });
        foreach (SimPlayer p in sim.Players.Where(p => p.Kind == PlayerKind.Bot))
            world.AddAgent(p.Slot, p.Team);
        return new Rig { Sim = sim, World = world };
    }

    /// <summary>Test 1: Dense hedgerow (transmittance &lt; 0.15) blocks passive sight at 25 m for 5 s.</summary>
    [Fact]
    public void Dense_hedge_blocks_passive_sight()
    {
        ConcealmentMap cm = new(
        [
            new ConcealmentVolume(ConcealmentShape.Box, new Vector3(52.5f, 64f, 1.0f), new Vector3(1.0f, 12f, 1.0f), 0f, 1.6f, ConcealmentKind.Brush),
        ]);
        GridMap map = FlatOpenMap(cm);
        SimPlayer bot = null!, enemy = null!;
        Rig rig = Build(map, 1, sim =>
        {
            bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(40f, 64f), 0f);
            enemy = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(65f, 64f), MathF.PI);
        });

        bool everVisible = false;
        rig.BeforeTick = r =>
        {
            bot.MoveX = bot.MoveY = 0;
            bot.Yaw = 0f;
            bot.Pitch = 0f;
            r.Observe.Entities[0].Yaw = 0f;
            for (int i = 0; i < r.Observe.EntityCount; i++)
                if (r.Observe.Entities[i].Id == bot.Id)
                    r.Observe.Entities[i].Yaw = 0f;
        };
        rig.AfterTick = r =>
        {
            Agent a = r.World.Agents.First(x => x.Slot == bot.Slot);
            if (a.Perception.Tracks.Any(t => t.State == TrackState.Visible && t.Entity == enemy.Id))
                everVisible = true;
        };

        rig.Run(30 * 5);
        Assert.False(everVisible);
        Assert.True(rig.World.Stats.ConcealmentBlockedLooks > 0);
    }

    /// <summary>Test 2: In 1.0 m tall grass, standing enemies are spotted while prone enemies remain hidden beyond 4.5 m.</summary>
    [Fact]
    public void Tall_grass_hides_prone_but_not_standing()
    {
        ConcealmentMap cm = new(
        [
            new ConcealmentVolume(ConcealmentShape.Box, new Vector3(60f, 64f, 0.5f), new Vector3(6f, 6f, 0.5f), 0f, 1.8f, ConcealmentKind.TallGrass),
        ]);
        GridMap map = FlatOpenMap(cm);

        bool SpotCheck(bool prone, float distance)
        {
            SimPlayer bot = null!, enemy = null!;
            Rig rig = Build(map, 2, sim =>
            {
                bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(60f - distance, 64f), 0f);
                enemy = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(60f, 64f), MathF.PI);
            });
            bool spotted = false;
            rig.BeforeTick = r =>
            {
                bot.MoveX = bot.MoveY = 0;
                for (int i = 0; i < r.Observe.EntityCount; i++)
                {
                    ref EntityRecord er = ref r.Observe.Entities[i];
                    if (er.Id == enemy.Id && prone)
                        er.Flags |= EntityFlags.Prone;
                    if (er.Id == bot.Id)
                    {
                        er.Yaw = 0f;
                        er.X = 60f - distance;
                        er.Y = 64f;
                    }
                }
            };
            rig.AfterTick = r =>
            {
                Agent a = r.World.Agents.First(x => x.Slot == bot.Slot);
                if (a.Perception.Tracks.Any(t => t.State == TrackState.Visible && t.Entity == enemy.Id))
                    spotted = true;
            };
            rig.Run(30 * 10, _ => spotted);
            return spotted;
        }

        Assert.True(SpotCheck(prone: false, distance: 15f), "standing enemy in 1.0 m grass should be visible");
        Assert.False(SpotCheck(prone: true, distance: 15f), "prone enemy in 1.0 m grass should remain concealed at 15 m");
        Assert.True(SpotCheck(prone: true, distance: 2.5f), "prone enemy inside CloseRevealM (4.5 m) should be revealed");
    }

    /// <summary>
    /// Test 3: Firing inside an opaque hedge (or sprinting across brush) breaks concealment;
    /// once the enemy stops firing and crawls 6 m sideways inside the hedge, the bot fires
    /// only at the last-seen flash point (zero wallhack tracking of the new position).
    /// </summary>
    [Fact]
    public void Muzzle_flash_and_sprinting_break_concealment_and_suppress_last_seen_spot()
    {
        ConcealmentMap cm = new(
        [
            // Long opaque hedge along y = 40..90 at x = 60..63, height 2.0 m
            new ConcealmentVolume(ConcealmentShape.Box, new Vector3(61.5f, 65f, 1.0f), new Vector3(1.5f, 25f, 1.0f), 0f, 1.5f, ConcealmentKind.Brush),
        ]);
        GridMap map = FlatOpenMap(cm);

        // Muzzle flash reveals, then crawling sideways triggers loose suppression at the OLD spot only.
        SimPlayer bot = null!, enemy = null!;
        Rig rig = null!;
        Agent botAgent = null!;
        for (ulong s = 1; s < 100; s++)
        {
            rig = Build(map, s, sim =>
            {
                bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(40f, 64f), 0f);
                enemy = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(61.5f, 64f), MathF.PI);
            });
            botAgent = rig.World.Agents.First(a => a.Slot == bot.Slot);
            if (botAgent.P.Aggression >= 0.40f
                || botAgent.P.Archetype is PlayArchetype.Menace or PlayArchetype.Rusher or PlayArchetype.Flanker)
                break;
        }
        Assert.True(botAgent.P.Aggression >= 0.40f
            || botAgent.P.Archetype is PlayArchetype.Menace or PlayArchetype.Rusher or PlayArchetype.Flanker);

        bool spottedFlash = false;
        bool moved = false;
        List<Vector3> suppressedLookPoints = [];
        rig.BeforeTick = r =>
        {
            enemy.Health = 100f;
            if (r.Sim.Tick <= 30)
            {
                // Enemy fires inside the hedge at y=64 for 1.0 s.
                for (int i = 0; i < r.Observe.EntityCount; i++)
                {
                    if (r.Observe.Entities[i].Id == enemy.Id)
                        r.Observe.Entities[i].Flags |= EntityFlags.Firing;
                }
                if (r.Sim.Tick % 5 == 1)
                {
                    r.Events.Events[r.Events.Count++] = new EventRecord
                    {
                        Kind = EventKind.Shot,
                        A = enemy.Id,
                        X = enemy.Position.X,
                        Y = enemy.Position.Y,
                        Z = 1.2f,
                    };
                }
            }
            else if (r.Sim.Tick < 80)
            {
                // Stops firing and ducks prone at y=64 until MuzzleRevealS (1.4 s) fades.
                for (int i = 0; i < r.Observe.EntityCount; i++)
                {
                    ref EntityRecord er = ref r.Observe.Entities[i];
                    if (er.Id == enemy.Id)
                        er.Flags |= EntityFlags.Prone;
                }
            }
            else
            {
                // Once concealed again, crawl 6 m north inside the opaque hedge to y=70.
                if (!moved)
                {
                    enemy.Position = new Vector2(61.5f, 70f);
                    moved = true;
                }
                for (int i = 0; i < r.Observe.EntityCount; i++)
                {
                    ref EntityRecord er = ref r.Observe.Entities[i];
                    if (er.Id == enemy.Id)
                    {
                        er.X = 61.5f;
                        er.Y = 70f;
                        er.Flags |= EntityFlags.Prone;
                    }
                }
            }
        };
        rig.AfterTick = r =>
        {
            Agent a = r.World.Agents.First(x => x.Slot == bot.Slot);
            if (a.Perception.Tracks.Any(t => t.State == TrackState.Visible && t.Entity == enemy.Id))
                spottedFlash = true;
            if (moved && a.Intent.Fire && a.Intent.HasLook)
                suppressedLookPoints.Add(a.Intent.LookPoint);
        };

        rig.Run(30 * 6);
        Assert.True(spottedFlash, "muzzle flash inside opaque hedge should reveal the shooter");
        Assert.True(rig.World.Stats.ConcealmentMuzzleBreaks > 0);
        // After crawling 6 m sideways inside the hedge, the bot must never see the new y=70 position as Visible.
        Assert.DoesNotContain(botAgent.Perception.Tracks, t => t.State == TrackState.Visible && t.Entity == enemy.Id);
        // Loose suppressive fire after the crawl must occur and aim near the old flash point (y ≈ 64), NOT y = 70.
        Assert.NotEmpty(suppressedLookPoints);
        Assert.True(rig.World.Stats.ConcealmentSuppressBursts > 0);
        Assert.True(suppressedLookPoints.All(pt => MathF.Abs(pt.Y - 64f) < 3.5f),
            $"expected loose suppression near y=64, saw y={suppressedLookPoints[0].Y:F2}");

        // Sprinting (> 2.2 m/s) across moderate brush (transmittance e^-1.95 ≈ 0.142 < 0.15 stationary,
        // but e^(-1.95*0.55) ≈ 0.342 > 0.15 when sprinting) breaks concealment.
        ConcealmentMap brushMap = new(
        [
            new ConcealmentVolume(ConcealmentShape.Box, new Vector3(54f, 64f, 1.0f), new Vector3(1.5f, 12f, 1.0f), 0f, 0.65f, ConcealmentKind.Brush),
        ]);
        GridMap sprintMap = FlatOpenMap(brushMap);
        SimPlayer sBot = null!, sEnemy = null!;
        Rig sRig = Build(sprintMap, 4, sim =>
        {
            sBot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(40f, 64f), 0f);
            sEnemy = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(62f, 64f), MathF.PI);
        });
        bool sprintSpotted = false;
        sRig.BeforeTick = r =>
        {
            for (int i = 0; i < r.Observe.EntityCount; i++)
            {
                ref EntityRecord er = ref r.Observe.Entities[i];
                if (er.Id == sEnemy.Id)
                {
                    er.Vy = 4.5f;
                    er.Flags |= EntityFlags.Sprinting;
                }
                if (er.Id == sBot.Id)
                    er.Yaw = 0f;
            }
        };
        sRig.AfterTick = r =>
        {
            Agent a = r.World.Agents.First(x => x.Slot == sBot.Slot);
            if (a.Perception.Tracks.Any(t => t.State == TrackState.Visible && t.Entity == sEnemy.Id))
                sprintSpotted = true;
        };
        sRig.Run(30 * 4, _ => sprintSpotted);
        Assert.True(sprintSpotted, "sprinting > 2.2 m/s behind brush should break soft concealment");
    }

    /// <summary>Test 4: Partial brush (transmittance ~0.45) slows noticing smoothly compared to open ground.</summary>
    [Fact]
    public void Partial_brush_slows_awareness_without_blocking()
    {
        int TicksToSpot(ConcealmentMap? cm)
        {
            GridMap map = FlatOpenMap(cm);
            SimPlayer bot = null!, enemy = null!;
            Rig rig = Build(map, 5, sim =>
            {
                bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(36f, 64f), 0f);
                enemy = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(64f, 64f), MathF.PI);
            });
            int spottedAt = -1;
            rig.BeforeTick = r =>
            {
                for (int i = 0; i < r.Observe.EntityCount; i++)
                    if (r.Observe.Entities[i].Id == bot.Id)
                        r.Observe.Entities[i].Yaw = 0f;
            };
            rig.AfterTick = r =>
            {
                Agent a = r.World.Agents.First(x => x.Slot == bot.Slot);
                if (spottedAt < 0 && a.Perception.Tracks.Any(t => t.State == TrackState.Visible && t.Entity == enemy.Id))
                    spottedAt = (int)r.Sim.Tick;
            };
            rig.Run(30 * 8, _ => spottedAt >= 0);
            return spottedAt;
        }

        int openTicks = TicksToSpot(null);
        // 2 m thick light brush with density 0.40 => transmittance exp(-0.80) ≈ 0.449
        ConcealmentMap lightBrush = new(
        [
            new ConcealmentVolume(ConcealmentShape.Box, new Vector3(50f, 64f, 1.0f), new Vector3(1.0f, 10f, 1.0f), 0f, 0.40f, ConcealmentKind.Brush),
        ]);
        int brushTicks = TicksToSpot(lightBrush);

        Assert.True(openTicks > 0, "open target should be spotted");
        Assert.True(brushTicks > 0, "target behind light brush should still be spotted");
        Assert.True(brushTicks > openTicks, $"expected partial brush ({brushTicks} ticks) to take longer than open ({openTicks} ticks)");
    }

    /// <summary>Test 5: Soft cover is not bullet cover; a bot taking hits inside a bush breaks to nearby solid wall cover.</summary>
    [Fact]
    public void Soft_cover_is_not_bullet_cover_bot_relocates_to_hard_cover()
    {
        ConcealmentMap cm = new(
        [
            // Bush at (63.5, 59) beside solid wall at x=66..67, y=60..72
            new ConcealmentVolume(ConcealmentShape.Cylinder, new Vector3(63.5f, 59f, 1.0f), new Vector3(2.2f, 0f, 1.0f), 0f, 1.2f, ConcealmentKind.Brush),
        ]);
        GridMap map = FlatOpenMap(cm, withWall: true);
        SimPlayer bot = null!, shooter = null!;
        Rig rig = Build(map, 6, sim =>
        {
            bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(63.5f, 59f), 0f);
            shooter = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(40f, 64f), 0f);
        });

        // Deliver damage event while bot is standing inside the bush facing west shooter.
        rig.BeforeTick = r =>
        {
            if (r.Sim.Tick == 3)
            {
                r.Events.Events[r.Events.Count++] = new EventRecord
                {
                    Kind = EventKind.Damage,
                    A = bot.Id,
                    B = shooter.Id,
                    X = -1f,
                    Y = 0f,
                    Value = 25f,
                };
            }
        };

        bool reachedHardCover = false;
        rig.AfterTick = r =>
        {
            Agent a = r.World.Agents.First(x => x.Slot == bot.Slot);
            if (a.Combat.HasCover)
            {
                Vector3 shooterEye = new(shooter.Position, BodyHeights.Usual.Eye);
                Vector3 coverChest = a.Combat.CoverPoint + new Vector3(0f, 0f, BodyHeights.Usual.Chest);
                if (!map.LineOfSight(shooterEye, coverChest))
                    reachedHardCover = true;
            }
        };

        rig.Run(30 * 4);
        Agent finalAgent = rig.World.Agents.First(x => x.Slot == bot.Slot);
        Assert.True(reachedHardCover, "bot hit inside bush must pick solid wall cover that blocks solid LOS");
        Assert.True(finalAgent.Combat.CoverPoint.X > 66f || !map.LineOfSight(new(shooter.Position, BodyHeights.Usual.Eye), finalAgent.Combat.CoverPoint + new Vector3(0, 0, BodyHeights.Usual.Chest)));
    }

    /// <summary>
    /// Test 6: Maps without concealment serialize as version 2/4 byte-for-byte; maps with
    /// concealment serialize/deserialize as version 5 losslessly; `.bbrec` emits block 22 and passes gzip -t.
    /// </summary>
    [Fact]
    public void Bbmap_version5_roundtrip_and_v2_v4_backwards_compat()
    {
        GridMap noConceal = FlatOpenMap(concealment: null);
        byte[] rawV2 = noConceal.Serialize();
        Assert.Equal(2, BitConverter.ToInt32(rawV2, 4));
        GridMap reloadedV2 = GridMap.Deserialize(rawV2);
        Assert.Null(reloadedV2.Concealment);
        Assert.Equal(rawV2, reloadedV2.Serialize());

        // NavMap v4 byte-for-byte without concealment, and v5 roundtrip with concealment.
        NavMap nav = NavMeshBuild.Build(noConceal.Mesh!, NavMeshBuild.Default, out _);
        GridMap navV4 = noConceal.WithNav(nav);
        byte[] rawV4 = navV4.Serialize();
        Assert.Equal(4, BitConverter.ToInt32(rawV4, 4));
        Assert.Equal(rawV4, GridMap.Deserialize(rawV4).Serialize());

        ConcealmentMap cm = new(
        [
            new ConcealmentVolume(ConcealmentShape.Box, new Vector3(30, 40, 1), new Vector3(2, 5, 1), 0.4f, 1.5f, ConcealmentKind.Brush),
            new ConcealmentVolume(ConcealmentShape.Cylinder, new Vector3(50, 60, 0.5f), new Vector3(3, 0, 0.5f), 0f, 2.2f, ConcealmentKind.TallGrass),
            new ConcealmentVolume(ConcealmentShape.Sphere, new Vector3(70, 80, 3), new Vector3(4, 0, 0), 0f, 0.9f, ConcealmentKind.Canopy),
        ]);
        GridMap withConcealGrid = noConceal.WithConcealment(cm);
        byte[] rawV5Grid = withConcealGrid.Serialize();
        Assert.Equal(5, BitConverter.ToInt32(rawV5Grid, 4));
        GridMap roundGrid = GridMap.Deserialize(rawV5Grid);
        Assert.NotNull(roundGrid.Concealment);
        Assert.Equal(3, roundGrid.Concealment!.Count);
        Assert.Equal(rawV5Grid, roundGrid.Serialize());

        GridMap withConcealNav = navV4.WithConcealment(cm);
        byte[] rawV5Nav = withConcealNav.Serialize();
        Assert.Equal(5, BitConverter.ToInt32(rawV5Nav, 4));
        GridMap roundNav = GridMap.Deserialize(rawV5Nav);
        Assert.NotNull(roundNav.Nav);
        Assert.NotNull(roundNav.Concealment);
        Assert.Equal(3, roundNav.Concealment!.Count);
        Assert.Equal(rawV5Nav, roundNav.Serialize());

        // Recording block 22 check.
        string tempDir = Path.Combine(Path.GetTempPath(), $"bb_conceal_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            Rig rig = Build(FoliageArena.Build(), 11, sim =>
            {
                sim.AddPlayer(PlayerKind.Bot, 0);
                sim.AddPlayer(PlayerKind.Bot, 1);
            }, recordDir: tempDir);
            rig.Run(5);
            rig.World.Close();
            string recPath = rig.World.RecordingPath!;
            Assert.True(File.Exists(recPath));
            using FileStream fs = File.OpenRead(recPath);
            using GZipStream gz = new(fs, CompressionMode.Decompress);
            using MemoryStream ms = new();
            gz.CopyTo(ms);
            byte[] raw = ms.ToArray();
            using BinaryReader br = new(new MemoryStream(raw));
            Assert.Equal(0x43524242u, br.ReadUInt32());
            Assert.Equal(1u, br.ReadUInt32());
            int hl = br.ReadInt32();
            br.ReadBytes(hl);
            br.ReadBytes(128 * 128);
            bool sawBlock22 = false;
            while (br.BaseStream.Position + 5 <= br.BaseStream.Length)
            {
                byte kind = br.ReadByte();
                int len = br.ReadInt32();
                byte[] payload = br.ReadBytes(len);
                if (kind == 22)
                {
                    sawBlock22 = true;
                    Assert.Contains("volumes", System.Text.Encoding.UTF8.GetString(payload));
                }
            }
            Assert.True(sawBlock22, "recording must contain block 22 (concealment)");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    /// <summary>Unit tests for ConcealmentMap rotated boxes, cylinders, spheres, bucket deduplication, and MapTool JSON.</summary>
    [Fact]
    public void ConcealmentMap_shapes_dedup_and_MapTool_json()
    {
        string json = """
        {
          "volumes": [
            { "shape": "box", "kind": "brush", "center": [10, 10, 1], "half_extents": [6, 1, 1], "yaw": 0.78539816, "density": 1.2 },
            { "shape": "cylinder", "kind": "tall_grass", "center": [30, 10, 0.5], "radius": 2.5, "half_height": 0.5, "density": 2.0 },
            { "shape": "sphere", "kind": "canopy", "center": [50, 10, 3.0], "radius": 3.0, "density": 0.8 }
          ]
        }
        """;
        ConcealmentMap cm = ConcealmentFile.Read(json);
        Assert.Equal(3, cm.Count);

        // Multi-bucket rotated box chord should be identical regardless of bucket boundaries.
        float tBox = cm.RayTransmittance(new Vector3(10, 0, 1), new Vector3(10, 20, 1));
        Assert.InRange(tBox, 0.01f, 0.25f);
        Assert.True(cm.ConcealmentAt(new Vector3(10, 10, 1)) > 0.6f);
        Assert.Equal(0f, cm.ConcealmentAt(new Vector3(10, 10, 3.5f)));

        // Cylinder chord through center = 5 m at density 2.0 => optical depth 10 clamped at OpaqueOpticalDepth (4.0)
        float tCyl = cm.RayTransmittance(new Vector3(24, 10, 0.5f), new Vector3(36, 10, 0.5f));
        Assert.True(tCyl < 0.02f);
        // Ray above tall grass cylinder (z = 1.2 m) misses completely
        Assert.Equal(1f, cm.RayTransmittance(new Vector3(24, 10, 1.2f), new Vector3(36, 10, 1.2f)));

        // Sphere chord through center = 6 m at density 0.8 => exp(-4.8) ≈ 0.0082
        float tSph = cm.RayTransmittance(new Vector3(44, 10, 3.0f), new Vector3(56, 10, 3.0f));
        Assert.InRange(tSph, 0.005f, 0.015f);
    }
}
