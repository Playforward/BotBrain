using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using BotBrain.BodyKit;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>Protocol 1 on the wire: what is turned away and how it is said, goals by their kind, what an entity may carry besides its body, and that nothing of a kit is lost on the way in.</summary>
public sealed class ProtocolV1Tests
{
    private static readonly GridMap Map = MapGenerator.Generate(3, 96, buildings: false);

    private static Manifest Foot(Action<Manifest>? change = null)
    {
        Manifest m = new()
        {
            Title = "wire", Space = new SpaceSpec { Map = new MapRef { Id = Map.Id, Hash = Map.Hash() } },
            Controls = [new ControlContract { ModeId = 0, Name = "on_foot", Actions = ["fire", "sprint", "aim", "reload"] }],
            Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
            KitCatalog = [new ItemSheet { Id = 1, Class = "rifle", Fire = "auto", Mag = 30, ReloadS = 2, RoundsPerS = 10, RangeM = [5, 60] }.ToKit()],
        };
        change?.Invoke(m);
        return m;
    }

    private static ObserveFrame TwoPeople(uint tick, byte mode = 0)
    {
        ObserveFrame f = new() { Tick = tick, TimeMs = tick * 33, EntityCount = 2, AgentCount = 1 };
        f.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 30, Y = 48, Z = Map.GroundAt(new Vector2(30, 48)), Health = 200 };
        f.Entities[1] = new EntityRecord { Id = 2, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = 45, Y = 48, Z = Map.GroundAt(new Vector2(45, 48)), Health = 200 };
        f.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = (ControlMode)mode, AmmoInMag = 30 };
        return f;
    }

    // ---- What is turned away, and how it is said

    [Fact]
    public void A_body_of_the_old_protocol_is_told_so_and_the_link_stays_up()
    {
        using WireLink link = new(Map);
        Welcome no = link.Hello(Encoding.UTF8.GetBytes($$"""
            { "protocol": 0, "title": "old", "control_modes": { "foot_shooter": { "actions": ["fire"] } }, "teams": { "ids": [0, 1] },
              "items": [ { "id": 1, "class": "rifle" } ], "objectives": ["interact"], "map": { "id": "{{Map.Id}}", "hash": "{{Map.Hash()}}" } }
            """));
        Assert.Equal(1, no.Protocol);
        Assert.False(no.MapLoaded);
        Assert.Contains("protocol 0", Assert.Single(no.Errors!));
        // Nothing is played, and nothing falls over: a frame is answered with nobody's controls, and a right HELLO then opens a match.
        Assert.Equal(0, link.Play(TwoPeople(1)).Count);
        Welcome yes = link.Hello(Foot());
        Assert.True(yes.MapLoaded);
        Assert.Null(yes.Errors);
    }

    [Fact]
    public void A_body_that_names_no_protocol_and_speaks_the_old_one_is_not_half_read()
    {
        using WireLink link = new(Map);
        Welcome no = link.Hello("""{ "title": "older", "control_modes": { "foot_shooter": { "actions": ["fire"] } }, "items": [ { "id": 1 } ] }"""u8);
        Assert.False(no.MapLoaded);
        Assert.NotEmpty(no.Errors!);
    }

    public static TheoryData<string, string> Wrong => new()
    {
        { "same id", "kit id 7 is used twice" }, { "id 0", "id 0" }, { "same mode", "share mode_id 3" }, { "same name", "two controls are named" },
        { "mode 255", "mode_id 255" }, { "no name", "no name" }, { "leaderless", "says nothing under \"leader\"" }, { "no map", "no map" }, { "other map", "no map package" }, { "no controls", "no control mode" },
    };

    [Theory, MemberData(nameof(Wrong))]
    public void A_manifest_that_cannot_be_meant_is_refused_with_the_reason(string what, string said)
    {
        using WireLink link = new(Map);
        Welcome no = link.Hello(Foot(m =>
        {
            switch (what)
            {
                // An ability with an item's number: the one mistake the old layout, with a list for each, could not show.
                case "same id": m.KitCatalog.AddRange([new KitEntrySpec { Id = 7, SlotKind = SlotKinds.Gear }, KitEntrySpec.ForLeader(7, EffectKinds.Reveal, "point", 1)]); break;
                case "id 0": m.KitCatalog.Add(new KitEntrySpec()); break;
                case "same mode": m.Controls.AddRange([new() { ModeId = 3, Name = "a" }, new() { ModeId = 3, Name = "b" }]); break;
                case "same name": m.Controls.Add(new() { ModeId = 9, Name = "on_foot" }); break;
                case "mode 255": m.Controls.Add(new() { ModeId = 255, Name = "last" }); break;
                case "no name": m.Controls.Add(new() { ModeId = 9 }); break;
                case "leaderless": m.KitCatalog.Add(new KitEntrySpec { Id = 9, SlotKind = SlotKinds.LeaderAbility }); break;
                case "no map": m.Space.Map = null; break;
                case "other map": m.Space.Map!.Hash = "0"; break;
                case "no controls": m.Controls.Clear(); break;
            }
        }));
        Assert.False(no.MapLoaded);
        Assert.Contains(no.Errors!, e => e.Contains(said));
    }

    [Fact]
    public void Welcome_says_what_is_played_and_what_is_not()
    {
        using WireLink link = new(Map);
        Welcome w = link.Hello(Foot(m =>
        {
            m.Controls.AddRange([
                new() { ModeId = 12, Name = "god", Locomotion = Locomotions.Foot, Aiming = AimingKinds.GroundCursor2D, PerceptionMode = PerceptionModes.ThirdPersonLos },
                new() { ModeId = 14, Name = "ghost", Locomotion = "hover" },
                new() { ModeId = 13, Name = "cart", Locomotion = Locomotions.Wheeled, PerceptionMode = PerceptionModes.TrackRadar }]);
            m.GoalKinds = [GoalKinds.CaptureZone, GoalKinds.LanePush, "sing"];
            m.Capabilities = ["los_hint", "staggered_joins"];
        }));
        Assert.True(w.MapLoaded);
        Assert.Equal(["control_mode:on_foot", "control_mode:god", "control_mode:cart", "goal:capture_zone", "goal:lane_push", "capability:staggered_joins"], w.Accepted);
        Assert.Equal(["control_mode:ghost", "perception:cart:track_radar", "goal:sing", "capability:los_hint"], w.Rejected);
    }

    /// <summary>The example of ATTACH-PROTOCOL.md is what it says: no field in it is unknown, and a brain would take it.</summary>
    [Fact]
    public void The_example_in_the_document_is_a_manifest()
    {
        string doc = File.ReadAllText(Path.Combine(Here(), "..", "docs", "ATTACH-PROTOCOL.md"));
        int from = doc.IndexOf("```json", doc.IndexOf("## 5. Manifest", StringComparison.Ordinal), StringComparison.Ordinal) + 7;
        JsonSerializerOptions strict = new(Json.Options) { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };
        Manifest example = JsonSerializer.Deserialize<Manifest>(doc[from..doc.IndexOf("```", from, StringComparison.Ordinal)], strict)!;
        Assert.Empty(example.Problems());
        Assert.True(new ControlIntake(example).Any);
        Assert.Equal([5, 60], example.KitCatalog[0].Delivery.RangeM);
        // And every field its tables name is one that goes over the wire.
        string section = doc[doc.IndexOf("## 5. Manifest", StringComparison.Ordinal)..doc.IndexOf("### 5.4 Custom", StringComparison.Ordinal)];
        HashSet<string> wire = [.. typeof(Manifest).Assembly.GetTypes().SelectMany(t => t.GetProperties()).Select(p => JsonNamingPolicy.SnakeCaseLower.ConvertName(p.Name))];
        string[] named = [.. section.Split('\n').Where(l => l.StartsWith("| `", StringComparison.Ordinal)).SelectMany(l => l.Split('|')[1].Split('`').Where((_, i) => i % 2 == 1))];
        Assert.True(named.Length > 40);
        Assert.All(named, n => Assert.Contains(n, wire));
    }

    private static string Here([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    // ---- The game's own mode numbers

    [Theory, InlineData(0), InlineData(77), InlineData(254)]
    public void A_mode_is_played_under_whatever_number_the_game_gives_it(byte number)
    {
        World world = new(1, Foot(m => m.Controls[0].ModeId = number), Map, new BrainOptions { ForceFullFidelity = true, Seed = 14 });
        world.AddAgent(0, 0);
        bool fired = false, moved = false;
        new PlainBodies(Map, 2, number).Play(world, 300, r => (fired, moved) = (fired || (r.Held & 1) != 0, moved || r.Axis1 != 0));
        Assert.Equal(ControlMode.FootShooter, world.Agents[0].Vehicle.Mode);
        Assert.True(fired && moved, $"an enemy 13 m off in the open: fired {fired}, moved {moved}");
        world.Close();
    }

    [Fact]
    public void In_a_mode_nobody_declared_a_bot_presses_nothing()
    {
        World world = new(1, Foot(), Map, new BrainOptions { ForceFullFidelity = true, Seed = 5 });
        world.AddAgent(0, 0);
        ActFrame act = new();
        for (uint t = 1; t < 200; t++)
        {
            (act.Count, act.CommandCount) = (0, 0);
            world.Tick(TwoPeople(t, 9), act);
            for (int i = 0; i < act.Count; i++)
                Assert.Equal(0u, act.Records[i].Held);
            Assert.Equal(0, act.CommandCount);
        }
        Assert.Equal(0, world.Stats.Faults);
        world.Close();
    }

    // ---- Goals

    [Fact]
    public void A_goal_is_read_wherever_its_kind_stands_and_kinds_are_not_mixed_up()
    {
        GoalsMessage read = Json.Decode<GoalsMessage>("""
            { "goals": [ { "id": 4, "x": 1.5, "tool": "repair", "radius": 3, "requires": [2], "owner_team": 1, "kind": "interact_target" },
                         { "kind": "capture_zone", "id": 5, "y": -2, "value": 0.5 }, { "squads": [1], "kind": "score_race", "target": 75, "id": 6, "time_left_s": 30 } ] }
            """u8);
        InteractTargetGoal a = Assert.IsType<InteractTargetGoal>(read.Goals[0]);
        Assert.Equal((4, 1.5f, "repair", 3f, 1), (a.Id, a.X, a.Tool, a.Radius, a.OwnerTeam));
        Assert.Equal([2], a.Requires);
        CaptureZoneGoal b = Assert.IsType<CaptureZoneGoal>(read.Goals[1]);
        Assert.Equal((5, -2f, 0.5f, 255), (b.Id, b.Y, b.Value, b.OwnerTeam));
        ScoreRaceGoal c = Assert.IsType<ScoreRaceGoal>(read.Goals[2]);
        Assert.Equal((75f, 30f), (c.Target, c.TimeLeftS));
        Assert.Equal([1], c.Squads!);
    }

    [Fact]
    public void Every_kind_of_goal_says_its_kind_first_and_once_and_nothing_of_the_code()
    {
        List<GoalSpec> all = [.. typeof(GoalSpec).Assembly.GetTypes().Where(t => t.IsSubclassOf(typeof(GoalSpec)) && !t.IsAbstract && t != typeof(UnknownGoal)).Select(t => (GoalSpec)Activator.CreateInstance(t)!)];
        string[] named = [.. typeof(GoalKinds).GetFields().Select(f => (string)f.GetValue(null)!)];
        Assert.Equal(named.Order(), all.Select(g => g.WireKind).Order());
        foreach (GoalSpec goal in all)
        {
            JsonElement o = JsonDocument.Parse(Json.Encode(new GoalsMessage { Goals = [goal] })).RootElement.GetProperty("goals")[0];
            string[] names = [.. o.EnumerateObject().Select(p => p.Name)];
            Assert.Equal("kind", names[0]);
            Assert.Equal(names.Length, names.Distinct().Count());
            Assert.DoesNotContain(names, n => n.Contains("wire") || n.Contains("raw"));
            Assert.IsType(goal.GetType(), Json.Decode<GoalsMessage>(Json.Encode(new GoalsMessage { Goals = [goal] })).Goals[0]);
        }
    }

    [Theory]
    [InlineData("""{ "kind": "tame_the_dragon", "id": 9, "fire": { "deep": [1, 2] } }""", "tame_the_dragon", 9)]
    [InlineData("""{ "id": 9 }""", "", 9)]
    [InlineData("""{ "kind": 7, "id": "x" }""", "7", 0)]
    public void A_kind_nobody_knows_is_kept_by_name(string json, string kind, int id)
    {
        UnknownGoal goal = Assert.IsType<UnknownGoal>(Json.Decode<GoalsMessage>(Encoding.UTF8.GetBytes($$"""{ "goals": [ {{json}} ] }""")).Goals[0]);
        Assert.Equal((kind, id), (goal.RawKind, goal.Id));
    }

    [Fact]
    public void Goals_not_played_are_left_alone_and_the_match_goes_on()
    {
        using WireLink link = new(Map);
        Assert.True(link.Hello(Foot(m => m.GoalKinds = [GoalKinds.InteractTarget, "tame_the_dragon"])).MapLoaded);
        link.Frames.WriteJson(MessageType.Seats, new SeatsMessage { Slots = [new SeatInfo { Slot = 0, Team = 0 }] });
        link.Frames.Write(MessageType.Objectives, """
            { "goals": [ { "kind": "tame_the_dragon", "id": 1 }, { "kind": "lane_push", "id": 2, "waypoints": [[1, 2]] },
                         { "kind": "interact_target", "id": 3, "x": 60, "y": 48, "radius": 3, "owner_team": 1, "progress": 1 } ] }
            """u8);
        int answered = 0;
        for (uint t = 1; t <= 90; t++)
            answered += link.Play(TwoPeople(t)).Count;
        Assert.True(answered > 10, $"{answered} answers with controls in them in 90 frames");
        lock (link.Log)
        {
            Assert.Contains(link.Log, l => l.Contains("tame_the_dragon, lane_push"));
            Assert.DoesNotContain(link.Log, l => l.Contains("fault") || l.Contains("failed"));
        }
    }

    // ---- What an entity has besides its body

    [Fact]
    public void Nothing_is_added_to_a_frame_that_has_no_resources_statuses_or_cooldowns()
    {
        ObserveFrame f = TwoPeople(7);
        byte[] buffer = [];
        Assert.Equal(13 + 2 * 50 + 23, f.Encode(ref buffer));
        f.Add(new ResourceRecord { EntityId = 1, Kind = ResourceKind.Mana, Current = 80, Max = 100 });
        Assert.Equal(13 + 2 * 50 + 23 + 6 + 13, f.Encode(ref buffer));
        f.ClearSparse();
        Assert.Equal(13 + 2 * 50 + 23, f.Encode(ref buffer));
        Assert.Equal((13, 13, 10), (Unsafe.SizeOf<ResourceRecord>(), Unsafe.SizeOf<StatusRecord>(), Unsafe.SizeOf<CooldownRecord>()));
    }

    [Fact]
    public void A_frame_read_after_another_keeps_nothing_of_the_first()
    {
        ObserveFrame full = TwoPeople(1), bare = TwoPeople(2), got = new();
        for (uint i = 0; i < 40; i++) // more than the lists start with
        {
            full.Add(new ResourceRecord { EntityId = i, Kind = ResourceKind.Gold, Current = i });
            full.Add(new StatusRecord { EntityId = i, Kind = StatusKind.Stunned, RemainingS = i / 2f, Intensity = 1 });
            full.Add(new CooldownRecord { EntityId = i, CapabilityId = (ushort)(60_000 + i), RemainingS = 60 });
        }
        byte[] a = [], b = [];
        int la = full.Encode(ref a), lb = bare.Encode(ref b);
        got.Decode(a.AsSpan(0, la));
        Assert.Equal((40, 40, 40), (got.ResourceCount, got.StatusCount, got.CooldownCount));
        Assert.Equal(full.Resources[..40], got.Resources[..40]);
        Assert.Equal(full.Statuses[..40], got.Statuses[..40]);
        Assert.Equal(full.Cooldowns[..40], got.Cooldowns[..40]);
        got.Decode(b.AsSpan(0, lb));
        Assert.Equal((0, 0, 0), (got.ResourceCount, got.StatusCount, got.CooldownCount));
        // Cut short, or with something left over, it is refused, not guessed at.
        Assert.Throws<InvalidDataException>(() => got.Decode(a.AsSpan(0, la - 1)));
        Assert.Throws<InvalidDataException>(() => got.Decode(a.AsSpan(0, lb + 3)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ObserveFrame { StatusCount = 70_000 }.Encode(ref a));
    }

    // ---- The kit, from a game's data file to what the brain asks of it

    [Theory]
    [InlineData(null), InlineData("throw"), InlineData("aim_fire"), InlineData("self"), InlineData("ally"), InlineData("place"), InlineData("structure"), InlineData("passive")]
    public void No_number_of_an_item_is_lost_between_the_file_and_the_brain(string? use)
    {
        // Every field a number of its own, so that two swapped would show.
        ItemSheet sheet = new() { Id = 5, Class = "thing", Use = use, Fire = "semi", Effects = use is null ? null : ["blast", "heal"], Targets = ["person"], RangeM = [3, 44] };
        int next = 10;
        foreach (System.Reflection.PropertyInfo p in typeof(ItemSheet).GetProperties().Where(p => p.Name != "Id"))
            if (p.PropertyType == typeof(int))
                p.SetValue(sheet, ++next);
            else if (p.PropertyType == typeof(float))
                p.SetValue(sheet, ++next + 0.5f);
        Manifest sent = Json.Decode<Manifest>(Json.Encode(new Manifest { KitCatalog = [sheet.ToKit()] }));
        Core.ItemSpec read = Assert.Single(KitIntake.Of(sent).Items);
        foreach (System.Reflection.PropertyInfo from in typeof(ItemSheet).GetProperties())
        {
            if (from.Name == nameof(ItemSheet.Fire) || (use is null && from.Name is nameof(ItemSheet.EffectS) or nameof(ItemSheet.HealShare)))
                continue; // how a gun fires is not asked, and a gun has no lasting effect
            object? was = from.GetValue(sheet), now = typeof(Core.ItemSpec).GetField(from.Name)?.GetValue(read) ?? typeof(Core.ItemSpec).GetProperty(from.Name)?.GetValue(read);
            Assert.True(JsonSerializer.Serialize(was) == JsonSerializer.Serialize(now), $"{from.Name}: {JsonSerializer.Serialize(was)} came out as {JsonSerializer.Serialize(now)}");
        }
        Assert.Equal("semi", sent.KitCatalog[0].Delivery.Fire);
    }

    [Fact]
    public void A_leaders_ability_is_read_whole_and_is_no_item()
    {
        KitEntrySpec strike = KitEntrySpec.ForLeader(50_007, EffectKinds.Damage, "point", 2, cooldownS: 300, delayS: 9, durationS: 4, radiusM: 30, damage: 150, targets: ["person"], teams: [1], label: "rain");
        KitIntake kit = KitIntake.Of(Json.Decode<Manifest>(Json.Encode(new Manifest { KitCatalog = [strike, new ItemSheet { Id = 1, Class = "rifle" }.ToKit()] })));
        Assert.Equal(1, Assert.Single(kit.Items).Id);
        Core.AbilitySpec a = Assert.Single(kit.Abilities);
        Assert.Equal((50_007, 2, "strike", "point", "rain"), (a.Id, a.Rank, a.Effect, a.Target, a.Label));
        Assert.Equal((300f, 9f, 4f, 30f, 150f), (a.CooldownS, a.DelayS, a.DurationS, a.RadiusM, a.Damage));
        Assert.Equal([1], a.Teams!);
        Assert.Equal(["person"], a.Targets!);
    }

    // ---- Sprinting forward only

    [Theory, InlineData(false), InlineData(true)]
    public void Where_a_game_sprints_only_forward_the_button_waits_for_the_stick(bool forwardOnly)
    {
        World world = new(1, Foot(m => m.Controls[0].Move.SprintForwardOnly = forwardOnly), Map, new BrainOptions { ForceFullFidelity = true, Seed = 5 });
        for (int s = 0; s < 6; s++)
            world.AddAgent(s, s % 2);
        const uint sprint = 1u << 1; // the second of the contract's actions
        int forward = 0, sideways = 0;
        new PlainBodies(Map, 6).Play(world, 1200, r =>
        {
            if ((r.Held & sprint) != 0)
                _ = r.Axis1 >= Math.Abs((int)r.Axis0) - 300 ? forward++ : sideways++;
        });
        Assert.True(forward > 50, $"sprinted {forward} ticks forward");
        if (forwardOnly)
            Assert.Equal(0, sideways);
        else
            Assert.True(sideways > 0, "and in a game that lets them, some sprint aslant: else the test shows nothing");
        world.Close();
    }

    /// <summary>Bodies of the plainest kind, in two teams by turns: they turn as told and walk where the stick says, through anything.</summary>
    private sealed class PlainBodies(GridMap map, int count, byte mode = 0)
    {
        private readonly Vector2[] _at = [.. Enumerable.Range(0, count).Select(i => new Vector2(20 + 11 * i, 30 + 7 * i))];
        private readonly float[] _yaw = new float[count];

        public void Play(World world, int ticks, Action<ActRecord> each)
        {
            ActFrame act = new();
            ObserveFrame f = new() { EntityCount = count, AgentCount = world.Agents.Count(a => a is not null) };
            for (int t = 1; t <= ticks; t++)
            {
                (f.Tick, f.TimeMs) = ((uint)t, (uint)t * 33);
                for (int i = 0; i < count; i++)
                {
                    f.Entities[i] = new EntityRecord { Id = (uint)i + 1, Kind = EntityKind.Player, Team = (byte)(i % 2), Flags = EntityFlags.Alive, X = _at[i].X, Y = _at[i].Y, Z = map.GroundAt(_at[i]), Yaw = _yaw[i], Health = 200 };
                    f.Agents[i] = new AgentRecord { Slot = (ushort)i, Entity = (uint)i + 1, ControlMode = (ControlMode)mode, AmmoInMag = 30 };
                }
                (act.Count, act.CommandCount) = (0, 0);
                world.Tick(f, act);
                for (int i = 0; i < act.Count; i++)
                {
                    ActRecord r = act.Records[i];
                    each(r);
                    float x = r.Axis0 / 32767f, y = r.Axis1 / 32767f;
                    _yaw[r.Slot] -= r.Axis2 / 32767f * 4 / 30f;
                    Vector2 ahead = new(MathF.Cos(_yaw[r.Slot]), MathF.Sin(_yaw[r.Slot])), right = new(ahead.Y, -ahead.X);
                    _at[r.Slot] = Vector2.Clamp(_at[r.Slot] + (ahead * y + right * x) * 5 / 30f, new Vector2(3), new Vector2(93));
                }
            }
        }
    }
}
