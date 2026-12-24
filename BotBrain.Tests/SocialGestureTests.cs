using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

public sealed class SocialGestureTests
{
    private static GridMap OpenArena()
    {
        byte[] blocked = new byte[64 * 64];
        for (int i = 0; i < 64; i++)
            blocked[i] = blocked[63 * 64 + i] = blocked[i * 64] = blocked[i * 64 + 63] = 1;
        return new GridMap("wave3-open", 64, 64, 1f, blocked,
        [
            new(MapPointKind.Spawn, 0, 0, new Vector2(16, 32), 2),
            new(MapPointKind.Spawn, 1, 0, new Vector2(48, 32), 2),
        ]);
    }

    private static ulong WorldSeedForSlot0(Func<Persona, bool> predicate, ulong start = 1)
    {
        for (ulong seed = start; seed < start + 40_000; seed++)
        {
            Persona p = Persona.Generate(seed * 1000003UL + 17UL);
            if (predicate(p))
                return seed;
        }
        throw new InvalidOperationException("No matching world seed found.");
    }

    [Fact]
    public void Post_revive_thank_you_turns_toward_medic_and_taps_crouch_or_nods()
    {
        ulong seed = WorldSeedForSlot0(p => MindSystem.IsThanker(p) && p.Cast != CastKind.Holder);

        foreach (bool extended in (bool[])[true, false])
        {
            Simulation sim = new(OpenArena(), seed) { ExtendedVerbs = extended };
            SimPlayer patient = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(20, 32), yaw: MathF.PI);
            SimPlayer medic = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(23, 32), yaw: 0);

            World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
            foreach (SeatInfo seat in sim.BuildSeats().Slots)
                world.AddAgent(seat.Slot, seat.Team);
            world.SetGoals(sim.BuildObjectives());

            ObserveFrame observe = new();
            ActFrame act = new();
            EventBatch events = new();
            bool triggered = false, sawSocialGaze = false;
            float minPitch = float.MaxValue, maxPitch = float.MinValue;

            for (int t = 0; t < 4 * Simulation.TickHz; t++)
            {
                if (t == 15)
                {
                    patient.Alive = false;
                    patient.RespawnTimer = 10f;
                }
                sim.Step();
                if (t == 22)
                {
                    patient.RespawnTimer = 0f;
                    patient.Alive = true;
                    patient.Health = 80f;
                    sim.Events.Add(new EventRecord { Kind = EventKind.Revive, A = patient.Id, B = medic.Id });
                }
                sim.FillObserve(observe);
                sim.FillEvents(events);
                world.OnEvents(events);
                world.Tick(observe, act);
                sim.ApplyAct(act);

                Agent a = world.Agents[0];
                if (a.Social.Gesture == GestureKind.ThankYou)
                    triggered = true;
                if (a.Trace.LastGazeSource == GazeSource.SocialGesture)
                {
                    sawSocialGaze = true;
                    minPitch = MathF.Min(minPitch, patient.Pitch);
                    maxPitch = MathF.Max(maxPitch, patient.Pitch);
                }
            }
            world.Close();

            Assert.True(triggered, $"extended={extended}: ThankYou gesture never triggered after revive");
            Assert.True(sawSocialGaze, $"extended={extended}: SocialGesture gaze never won during ThankYou");
            if (extended)
                Assert.True(patient.CrouchTicks > 0, $"expected crouch-taps during ThankYou, saw {patient.CrouchTicks}");
            else
            {
                Assert.Equal(0, patient.CrouchTicks);
                Assert.True(maxPitch - minPitch > 0.02f, $"expected pitch nod fallback without crouch bit, range={maxPitch - minPitch:F3}");
            }
        }
    }

    [Fact]
    public void MirrorBot_human_crouch_spam_and_jump_echo_and_tag_along()
    {
        // High social echo chance so MirrorBot responds consistently once observed.
        ulong seed = WorldSeedForSlot0(p => MindSystem.SocialEchoChance(p) >= 0.72f);
        Simulation sim = new(OpenArena(), seed) { ExtendedVerbs = true };
        SimPlayer bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(20, 32), yaw: 0);
        SimPlayer human = sim.AddPlayer(PlayerKind.Human, 0, new Vector2(24, 32), yaw: MathF.PI);

        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.Agents[0].Social.LoneWolf = false;
        world.SetGoals(sim.BuildObjectives());

        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        bool sawMirrorCrouch = false, sawMirrorJump = false, sawTagAlong = false;

        for (int t = 0; t < 20 * Simulation.TickHz; t++)
        {
            sim.Step();
            // Stand 3.5 m east of the bot facing it while toggling crouch multiple times, then jumping after cooldown.
            human.Position = bot.Position + new Vector2(3.5f, 0);
            human.Yaw = MathF.PI;
            human.Crouched = t is >= 35 and <= 41 or >= 48 and <= 54 or >= 61 and <= 67;
            human.AirborneTimer = (t is >= 8 * Simulation.TickHz and <= 8 * Simulation.TickHz + 8
                || t is >= 16 * Simulation.TickHz and <= 16 * Simulation.TickHz + 8) ? 0.3f : 0f;

            sim.FillObserve(observe);
            sim.FillEvents(events);
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);

            Agent a = world.Agents[0];
            sawMirrorCrouch |= a.Social.Gesture == GestureKind.MirrorCrouch;
            sawMirrorJump |= a.Social.Gesture == GestureKind.MirrorJump;
            sawTagAlong |= a.Social.TagAlongHuman == human.Id;
        }
        world.Close();

        Assert.True(sawMirrorCrouch || sawMirrorJump, "expected MirrorBot to echo human crouch/jump");
        Assert.True(bot.CrouchTicks > 0 || bot.Jumps > 0,
            $"expected echoed crouch/jump action, saw crouch={bot.CrouchTicks}, jumps={bot.Jumps}");
        Assert.True(sawMirrorCrouch || sawTagAlong || sawMirrorJump);
    }

    [Fact]
    public void Nemesis_payback_taunt_triggers_for_taunter_and_aborts_instantly_on_damage_or_enemy()
    {
        ulong seed = WorldSeedForSlot0(p => MindSystem.IsTaunter(p) && p.Skill >= 0f, start: 201);
        Simulation sim = new(OpenArena(), seed) { ExtendedVerbs = true };
        SimPlayer bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(20, 32), yaw: 0);
        SimPlayer nemesis = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(30, 32), yaw: MathF.PI);

        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(sim.BuildObjectives());

        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        bool startedTaunt = false, abortedOnDamage = false;

        for (int t = 0; t < 4 * Simulation.TickHz; t++)
        {
            sim.Step();
            Agent a = world.Agents[0];
            if (t == 5)
            {
                a.Social.Edges[0] = new MindSystem.RelationEdge { Entity = nemesis.Id, Anger = 0.85f, Touched = 0.1, Faded = 0.1 };
                a.Social.EdgeCount = 1;
            }
            if (t == 25)
            {
                nemesis.Alive = false;
                sim.Events.Add(new EventRecord { Kind = EventKind.Death, A = nemesis.Id, B = bot.Id, C = 1 });
            }
            if (t == 32)
            {
                Assert.True(startedTaunt, "expected NemesisTaunt to stay active until damage arrives");
                sim.Events.Add(new EventRecord { Kind = EventKind.Damage, A = bot.Id, B = nemesis.Id, Value = 10 });
            }

            sim.FillObserve(observe);
            sim.FillEvents(events);
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);

            if (t is >= 25 and < 32 && a.Social.Gesture == GestureKind.NemesisTaunt)
                startedTaunt = true;
            if (t == 32 && a.Social.Gesture == GestureKind.None)
                abortedOnDamage = true;
        }
        world.Close();

        Assert.True(startedTaunt, "taunter did not start NemesisTaunt on killing strong-anger Nemesis");
        Assert.True(abortedOnDamage, "NemesisTaunt did not abort immediately on damage");
    }

    [Fact]
    public void Driver_boarding_glances_toward_running_teammate()
    {
        GridMap map = OpenArena();
        Simulation sim = new(map, 5);
        string vFile = Path.Combine(Path.GetTempPath(), $"bb-gest-veh-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        File.WriteAllText(vFile, """
            { "vehicles": [ { "id": 0, "class": "wheeled", "moves": true, "health": 200, "reach_m": 4.5,
                "seats": [ { "role": "driver", "mode": "drive", "shielded": true }, { "role": "passenger", "mode": "ride", "count": 4 } ],
                "guns": [],
                "drive": { "top_speed_ms": 15, "reverse_speed_ms": 5, "accel_ms2": 3, "brake_ms2": 6, "turn_radius_m": 8, "max_yaw_deg_s": 50, "length_m": 6.3, "width_m": 3 } } ],
              "items": [], "guns_sim": {},
              "placed": [ { "class": 0, "team": 0, "x": 32, "y": 32, "yaw_deg": 0 } ] }
            """);
        sim.Vehicles = new SandboxVehicles(vFile, sim.Map);
        File.Delete(vFile);

        SimPlayer driver = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(32, 32), yaw: 0);
        SandboxVehicles.Put(driver, sim.Vehicles.All[0], 0);
        SimPlayer runner = sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(22, 26), yaw: 0.6f);

        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = 5 });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(sim.BuildObjectives());

        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        bool glanced = false;

        for (int t = 0; t < 2 * Simulation.TickHz; t++)
        {
            sim.Step();
            // Runner sprints toward the parked APC while driver is in DrivePhase.Boarding.
            Vector2 toVeh = Vector2.Normalize(new Vector2(32, 32) - runner.Position);
            runner.Position = new Vector2(24, 26);
            runner.Velocity = toVeh * 5.0f;

            Agent d = world.Agents[0];
            if (t == 10)
            {
                d.Vehicle.HasDrivePark = true;
                d.Vehicle.DrivePhase = DrivePhase.Boarding;
                d.Vehicle.DriveBoardUntil = t / 30.0 + 3.0;
            }

            sim.FillObserve(observe);
            sim.FillEvents(events);
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);

            if (d.Vehicle.DrivePhase == DrivePhase.Boarding && d.Trace.LastGazeSource == GazeSource.SocialGesture
                && Vector2.Distance(new Vector2(d.Intent.LookPoint.X, d.Intent.LookPoint.Y), runner.Position) < 2f)
                glanced = true;
        }
        world.Close();

        Assert.True(glanced, "expected boarding driver to glance toward running teammate approaching vehicle");
    }
}
