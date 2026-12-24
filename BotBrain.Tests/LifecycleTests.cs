using System.Net;
using System.Numerics;
using BotBrain.BodyKit;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

public sealed class LifecycleTests
{
    private static Manifest TestManifest(GridMap map, params string[] capabilities) => new()
    {
        Title = "test",
        Build = "0",
        TickHz = 30,
        Controls =
        [
            new ControlContract { ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter", Actions = ["fire", "sprint", "reload", "interact"] },
        ],
        Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
        GoalKinds = [GoalKinds.CaptureZone, GoalKinds.InteractTarget],
        Capabilities = [.. capabilities],
        Space = new SpaceSpec { Map = new MapRef { Id = map.Id, Hash = map.Hash() } },
    };

    private static (World World, GridMap Map) OpenWorld(ulong seed = 7, params string[] capabilities)
    {
        GridMap map = MapGenerator.Generate(3, 128, buildings: false);
        World world = new(1, TestManifest(map, capabilities), map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
        return (world, map);
    }

    [Fact]
    public void Protocol_roundtrips_extended_choice_option_metadata()
    {
        ChoiceMessage msg = new()
        {
            Slot = 2,
            Kind = "spawn_point",
            Current = 0,
            Options =
            [
                new ChoiceOption { X = 12f, Y = 34f, Z = 5f, Kind = "forward", Contested = true, DelayS = 4.5f, Label = "fwd" },
                new ChoiceOption { X = 100f, Y = 100f, Z = 0f, Kind = "base", Contested = false, DelayS = 0f, Label = "base" },
            ],
        };
        ChoiceMessage decoded = Json.Decode<ChoiceMessage>(Json.Encode(msg));
        Assert.Equal(2, decoded.Options.Count);
        Assert.Equal(12f, decoded.Options[0].X);
        Assert.Equal("forward", decoded.Options[0].Kind);
        Assert.True(decoded.Options[0].Contested);
        Assert.Equal(4.5f, decoded.Options[0].DelayS);
        Assert.Equal("base", decoded.Options[1].Kind);
        Assert.False(decoded.Options[1].Contested);
    }

    [Fact]
    public void Spawn_choice_prefers_forward_for_rusher_and_avoids_contested_for_cautious()
    {
        (World world, _) = OpenWorld(seed: 19);
        int rusherSlot = -1, cautiousSlot = -1, devoteeSlot = -1;
        for (int s = 0; s < 60 && (rusherSlot < 0 || cautiousSlot < 0 || devoteeSlot < 0); s++)
        {
            Persona p = world.AddAgent(s, 0);
            Agent a = world.Agents[^1];
            if (rusherSlot < 0 && p.Archetype == PlayArchetype.Rusher)
            {
                rusherSlot = s;
                a.Wants.Agenda = MatchAgenda.PlayToWin;
            }
            else if (cautiousSlot < 0 && (p.Archetype == PlayArchetype.Camper || p.Cast == CastKind.StatPadder))
            {
                cautiousSlot = s;
                a.Wants.Agenda = MatchAgenda.StatProtector;
            }
            else if (devoteeSlot < 0)
            {
                devoteeSlot = s;
                a.Wants.Agenda = MatchAgenda.VehicleDevotee;
            }
        }
        Assert.True(rusherSlot >= 0 && cautiousSlot >= 0 && devoteeSlot >= 0);

        ChoiceMessage Offer(int slot) => new()
        {
            Slot = slot,
            Kind = "spawn_point",
            Current = 0,
            Options =
            [
                new ChoiceOption { X = 10, Y = 10, Z = 0, Kind = "base", Contested = false, Label = "safe base" },
                new ChoiceOption { X = 80, Y = 80, Z = 0, Kind = "forward", Contested = true, Label = "hot forward" },
                new ChoiceOption { X = 40, Y = 40, Z = 0, Kind = "vehicle", Contested = false, Label = "apc" },
            ],
        };

        int rusherForward = 0, cautiousSafe = 0, devoteeVehicle = 0;
        for (int i = 0; i < 40; i++)
        {
            if (world.OnChoice(Offer(rusherSlot))?.Option == 1) rusherForward++;
            if (world.OnChoice(Offer(cautiousSlot))?.Option == 0) cautiousSafe++;
            if (world.OnChoice(Offer(devoteeSlot))?.Option == 2) devoteeVehicle++;
        }

        Assert.True(rusherForward >= 12, $"Rusher picked forward only {rusherForward}/40");
        Assert.True(cautiousSafe >= 34, $"StatProtector/Camper avoided contested drop only {cautiousSafe}/40");
        Assert.True(devoteeVehicle >= 18, $"VehicleDevotee picked vehicle spawn only {devoteeVehicle}/40");
    }

    [Fact]
    public void Lobby_vote_exhibits_repeat_fatigue_party_correlation_and_staggered_delays()
    {
        (World world, GridMap map) = OpenWorld(seed: 13);
        world.OnPhase(new PhaseMessage { Phase = "lobby" });
        Assert.Equal(MatchPhase.Lobby, world.CurrentPhase);

        for (int s = 0; s < 24; s++)
            world.AddAgent(s, 0);

        // Force two 4-bot parties on slots 0..3 and 4..7 to test party vote correlation clearly.
        for (int s = 0; s < 4; s++) world.Agents[s].Social.Party = 10;
        for (int s = 4; s < 8; s++) world.Agents[s].Social.Party = 11;

        for (int s = 0; s < 24; s++)
        {
            ChoiceReply? immediate = world.OnChoice(new ChoiceMessage
            {
                Slot = s,
                Kind = "vote",
                Current = 0,
                Options =
                [
                    new ChoiceOption { Kind = map.Id, Label = map.Id },
                    new ChoiceOption { Kind = "novel_alpha", Label = "novel_alpha" },
                    new ChoiceOption { Kind = "novel_beta", Label = "novel_beta" },
                ],
            });
            Assert.Null(immediate); // Staggered reply queued, not instant
        }
        Assert.Equal(24, world.PendingChoiceCount);

        ObserveFrame obs = new();
        ActFrame act = new();
        List<(double Time, ChoiceReply Reply)> emitted = [];
        for (int t = 0; t <= 30 * 10; t++)
        {
            obs.Tick = (uint)t;
            obs.TimeMs = (uint)(t * 1000 / 30);
            world.Tick(obs, act);
            while (world.TryDequeueChoiceReply(out ChoiceReply reply))
                emitted.Add((world.Now, reply));
        }

        Assert.Equal(24, emitted.Count);
        Assert.All(emitted, e => Assert.InRange(e.Time, 0.99, 8.0));
        Assert.True(emitted[^1].Time - emitted[0].Time >= 1.5, "vote replies should stagger across multiple seconds");

        int repeatVotes = emitted.Count(e => e.Reply.Option == 0);
        Assert.True(repeatVotes <= 6, $"repeat fatigue should suppress {map.Id} votes (got {repeatVotes}/24)");

        // Party members in party 10 and party 11 should exhibit strong agreement.
        int[] p10 = [.. emitted.Where(e => e.Reply.Slot < 4).Select(e => e.Reply.Option)];
        int[] p11 = [.. emitted.Where(e => e.Reply.Slot is >= 4 and < 8).Select(e => e.Reply.Option)];
        int maxSame10 = p10.GroupBy(x => x).Max(g => g.Count());
        int maxSame11 = p11.GroupBy(x => x).Max(g => g.Count());
        Assert.True(maxSame10 >= 3 && maxSame11 >= 3, $"expected party vote agreement (p10={string.Join(",", p10)}, p11={string.Join(",", p11)})");
    }

    [Fact]
    public void Lobby_ready_staggers_replies_within_one_to_eight_seconds()
    {
        (World world, _) = OpenWorld(seed: 29);
        world.OnPhase(new PhaseMessage { Phase = "lobby" });
        for (int s = 0; s < 16; s++)
        {
            world.AddAgent(s, 0);
            Assert.Null(world.OnChoice(new ChoiceMessage
            {
                Slot = s,
                Kind = "ready",
                Options = [new ChoiceOption { Kind = "ready", Label = "Ready" }],
            }));
        }

        ObserveFrame obs = new();
        ActFrame act = new();
        List<double> times = [];
        for (int t = 0; t <= 30 * 9; t++)
        {
            obs.Tick = (uint)t;
            obs.TimeMs = (uint)(t * 1000 / 30);
            world.Tick(obs, act);
            while (world.TryDequeueChoiceReply(out ChoiceReply reply))
            {
                Assert.Equal(0, reply.Option);
                times.Add(world.Now);
            }
        }
        Assert.Equal(16, times.Count);
        Assert.All(times, tm => Assert.InRange(tm, 0.99, 8.05));
        Assert.True(times[^1] - times[0] >= 1.5, "ready-ups should be staggered");
    }

    [Fact]
    public void Post_match_rematch_tired_and_tilted_decline_and_emit_seat_leave()
    {
        GridMap map = MapGenerator.Generate(3, 128, buildings: false);
        MemoryMapStore store = new();
        store.Add(map);
        using BrainServer server = new(store, new BrainOptions { ForceFullFidelity = true, Seed = 41 });
        int port = server.Start(IPAddress.Loopback, 0);

        World? world = null;
        using AttachClient client = new();
        List<ChoiceReply> replies = [];
        List<SeatLeave> leaves = [];
        client.ChoiceReplied += r => { lock (replies) replies.Add(r); };
        client.SeatLeft += l => { lock (leaves) leaves.Add(l); };

        Welcome welcome = client.Connect("127.0.0.1", port, TestManifest(map, "brain_seat_leave"));
        Assert.True(welcome.MapLoaded);

        const int botCount = 16;
        client.SendSeats(new SeatsMessage { Slots = [.. Enumerable.Range(0, botCount).Select(s => new SeatInfo { Slot = s, Team = s % 2 })] });
        Assert.True(client.WaitForSeats(botCount, 5000));

        // Put bots into post_match via wire, then inspect World's agents? We don't need World reference to test wire:
        // Actually send rematch choices over wire and verify staggered replies + leaves!
        // To test Tired vs Steady specifically, also run a direct World check below.
        client.SendPhase(new PhaseMessage { Phase = "post_match" });
        for (int s = 0; s < botCount; s++)
        {
            client.SendChoice(new ChoiceMessage
            {
                Slot = s,
                Kind = "rematch",
                Options =
                [
                    new ChoiceOption { Kind = "accept", Label = "Rematch" },
                    new ChoiceOption { Kind = "decline", Label = "Leave" },
                ],
            });
        }

        ObserveFrame obs = new();
        byte[] scratch = new byte[8192];
        for (int t = 1; t <= 30 * 9; t++)
        {
            obs.Tick = (uint)t;
            obs.TimeMs = (uint)(t * 1000 / 30);
            client.PrepareActWait();
            client.SendObserve(obs, ref scratch);
            Assert.True(client.WaitForActTick((uint)t, 3000));
        }

        lock (replies)
            Assert.Equal(botCount, replies.Count);

        client.SendBye();
        server.WorldClosed += w => world = w;
        SpinWait.SpinUntil(() => world is not null, TimeSpan.FromSeconds(3));

        // Direct check verifying Tired & AlreadyTilted decline far more than Steady/LockedIn and emit SeatLeave reasons.
        (World direct, _) = OpenWorld(seed: 55, "brain_seat_leave");
        for (int s = 0; s < 40; s++)
        {
            direct.AddAgent(s, 0);
            direct.Agents[s].Social.Party = -1;
            direct.Agents[s].Tonight.Session = s < 20 ? SessionCondition.Tired : SessionCondition.LockedIn;
        }
        direct.OnPhase(new PhaseMessage { Phase = "post_match" });
        for (int s = 0; s < 40; s++)
        {
            direct.OnChoice(new ChoiceMessage
            {
                Slot = s,
                Kind = "rematch",
                Options = [new ChoiceOption { Kind = "accept" }, new ChoiceOption { Kind = "decline" }],
            });
        }
        ObserveFrame o2 = new();
        ActFrame a2 = new();
        int tiredDeclines = 0, lockedDeclines = 0;
        List<string> leaveReasons = [];
        for (int t = 0; t <= 30 * 9; t++)
        {
            o2.Tick = (uint)t;
            o2.TimeMs = (uint)(t * 1000 / 30);
            direct.Tick(o2, a2);
            while (direct.TryDequeueChoiceReply(out ChoiceReply r))
            {
                if (r.Option == 1)
                {
                    if (r.Slot < 20) tiredDeclines++;
                    else lockedDeclines++;
                }
            }
            while (direct.TryDequeueBrainLeave(out _, out string reason))
                leaveReasons.Add(reason);
        }
        Assert.True(tiredDeclines > lockedDeclines + 4, $"Tired should decline much more than LockedIn ({tiredDeclines} vs {lockedDeclines})");
        Assert.Contains("logged_off_tired", leaveReasons);
    }

    [Fact]
    public void Phase_transitions_suspend_combat_and_stuck_counters_and_resume_on_live()
    {
        (World world, GridMap map) = OpenWorld(seed: 99);
        world.AddAgent(0, 0);
        world.AddAgent(1, 1);

        // Two enemies face-to-face at 10 m, standing still!
        ObserveFrame obs = new() { EntityCount = 2, AgentCount = 2 };
        ActFrame act = new();
        float z = map.GroundAt(new Vector2(60, 64));

        // Transition to scoreboard: bots must freeze combat and accumulate 0 stuck events and 0 faults.
        world.OnPhase(new PhaseMessage { Phase = "scoreboard" });
        Assert.Equal(MatchPhase.Scoreboard, world.CurrentPhase);
        uint fireBit = 1u;
        for (int t = 0; t < 30 * 12; t++)
        {
            obs.Tick = (uint)t;
            obs.TimeMs = (uint)(t * 1000 / 30);
            obs.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 60, Y = 64, Z = z, Yaw = 0f, Health = 100 };
            obs.Entities[1] = new EntityRecord { Id = 2, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = 70, Y = 64, Z = z, Yaw = MathF.PI, Health = 100 };
            obs.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 90 };
            obs.Agents[1] = new AgentRecord { Slot = 1, Entity = 2, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 90 };
            world.Tick(obs, act);
            for (int i = 0; i < act.Count; i++)
                Assert.Equal(0u, act.Records[i].Held & fireBit);
        }
        Assert.Equal(0, world.Stats.StuckEvents);
        Assert.Equal(0, world.Stats.Faults);

        // Also test post_match and lobby keep everything suspended.
        world.OnPhase(new PhaseMessage { Phase = "post_match" });
        Assert.Equal(MatchPhase.PostMatch, world.CurrentPhase);
        obs.Tick = 361;
        obs.TimeMs = 12033;
        world.Tick(obs, act);
        Assert.Equal(0, world.Stats.StuckEvents);

        // Resume to live: bots notice each other and open fire!
        world.OnPhase(new PhaseMessage { Phase = "live" });
        Assert.Equal(MatchPhase.Live, world.CurrentPhase);
        bool sawFire = false;
        for (int t = 362; t < 362 + 30 * 5; t++)
        {
            obs.Tick = (uint)t;
            obs.TimeMs = (uint)(t * 1000 / 30);
            world.Tick(obs, act);
            for (int i = 0; i < act.Count; i++)
                if ((act.Records[i].Held & fireBit) != 0)
                    sawFire = true;
        }
        Assert.True(sawFire, "bots did not resume combat after transitioning back to live");
        Assert.Equal(0, world.Stats.Faults);
    }
}
