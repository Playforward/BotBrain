using BotBrain.BodyKit;
using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Tests;

/// <summary>Up and down (WorldContext.Height.cs): floors over each other are not one place, and somebody in the air is led.</summary>
public sealed class HeightTests
{
    private const int Size = 200;

    private static World Game(bool on = true, float gravity = 0, ulong seed = 4)
    {
        GridMap map = new("height", Size, Size, 1f, new byte[Size * Size], [new MapPoint(MapPointKind.Spawn, 0, 1, new Vector2(10, 10), 2)]);
        Manifest m = new()
        {
            Title = "t",
            Controls = [new ControlContract { ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter", Actions = ["fire", "sprint", "aim"] }],
            Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
            KitCatalog = [new ItemSheet { Id = 1, Class = "rifle", RangeM = [5, 80], RoundsPerS = 10, Mag = 30 }.ToKit()],
            Space = new SpaceSpec { GravityMS2 = gravity, Map = new MapRef { Id = map.Id, Hash = map.Hash() } },
        };
        return new World(1, m, map, new BrainOptions { ForceFullFidelity = true, Seed = seed, Tuning = new TuningProfile { Height = new HeightTuning { Enabled = on } } });
    }

    [Fact]
    public void The_floor_above_is_not_here()
    {
        World world = Game(), before = Game(on: false);
        Vector2 a = new(50, 50), b = new(53, 50);
        Assert.Equal(9, before.Ctx.ApartSquared(a, 0, b, 8));
        Assert.True(world.Ctx.ApartSquared(a, 0, b, 8) > 15 * 15);
        Assert.Equal(9, world.Ctx.ApartSquared(a, 0, b, 1.2f)); // a step or a kerb
        Assert.Equal(900, world.Ctx.ApartSquared(a, 0, new Vector2(80, 50), 12), 0); // up a hillside
        Assert.Equal(9, world.Ctx.ApartSquared(a, float.NaN, b, 8)); // nobody said how high
    }

    [Fact]
    public void Enemies_upstairs_and_down_are_two_reports_and_two_hot_places()
    {
        foreach (bool on in new[] { true, false })
        {
            World world = Game(on);
            world.Shooter.AddContact(0, new Vector2(60, 60), z: 0);
            world.Shooter.AddContact(0, new Vector2(61, 60), z: 8);
            Assert.Equal(on ? 2 : 1, world.Ctx.ContactCount);
            float up = world.Shooter.FlowHeat(0, new Vector2(60, 60), 8), down = world.Shooter.FlowHeat(0, new Vector2(60, 60), 0), roof = world.Shooter.FlowHeat(0, new Vector2(60, 60), 20);
            Assert.True(up > 0.5f && down > 0.5f);
            Assert.Equal(on, roof == 0);
        }
    }

    /// <summary>
    /// Bots shooting at somebody bounding along in high jumps: how far off in height the gun points while they are in the
    /// air, on average, in metres at the target.
    /// </summary>
    private static float MissedHeight(bool on, ulong seed)
    {
        World world = Game(on, gravity: 18, seed);
        for (int i = 0; i < 6; i++)
            world.AddAgent(i, 0);
        const float Up = 13f, G = 18f, Flight = 2 * Up / G;
        ObserveFrame f = new() { EntityCount = 7, AgentCount = 6 };
        float[] yaw = new float[6], pitch = new float[6];
        ActFrame act = new();
        double sum = 0;
        int count = 0;
        for (int t = 0; t < 20 * 30; t++)
        {
            float s = t / 30f % (Flight + 0.4f);
            bool air = s < Flight;
            float z = air ? Up * s - G / 2 * s * s : 0;
            f.Entities[6] = new EntityRecord { Id = 7, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive | (air ? EntityFlags.Airborne : 0), X = 60, Y = 60, Z = z, Vz = air ? Up - G * s : 0, Health = 254, HeldItem = 1 };
            for (int i = 0; i < 6; i++)
            {
                f.Entities[i] = new EntityRecord { Id = (uint)i + 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 35, Y = 50 + 4 * i, Yaw = yaw[i], Pitch = pitch[i], Health = 254, HeldItem = 1 };
                f.Agents[i] = new AgentRecord { Slot = (ushort)i, Entity = (uint)i + 1, AmmoInMag = 30, AmmoReserve = 90 };
            }
            f.Tick = (uint)t;
            f.TimeMs = (uint)(t * 1000 / 30);
            world.Tick(f, act);
            for (int k = 0; k < act.Count; k++)
            {
                ActRecord r = act.Records[k];
                yaw[r.Slot] -= Turn(r.Axis2, 220) / 30;
                pitch[r.Slot] += Turn(r.Axis3, 140) / 30;
            }
            if (!air || t < 5 * 30)
                continue;
            for (int i = 0; i < 6; i++)
            {
                Vector2 to = new(25, 10 - 4 * i);
                if (MathF.Abs(WorldContext.WrapAngle(MathF.Atan2(to.Y, to.X) - yaw[i])) > 0.1f)
                    continue;
                sum += MathF.Abs(1.6f + MathF.Tan(pitch[i]) * to.Length() - (z + 1.2f));
                count++;
            }
        }
        Assert.True(count > 500, $"only {count} looks at them");
        return (float)(sum / count);
    }

    private static float Turn(short axis, float maxDegS)
    {
        LookSpec look = new();
        float d = axis / 32767f, a = MathF.Abs(d);
        return a <= look.Deadzone ? 0 : MathF.Sign(d) * maxDegS * MathF.PI / 180f * MathF.Pow((a - look.Deadzone) / (1 - look.Deadzone), look.CurveExponent);
    }

    [Fact]
    public void Somebody_in_the_air_is_followed_up_and_down_but_not_perfectly()
    {
        float led = Enumerable.Range(1, 4).Average(s => MissedHeight(true, (ulong)s * 100)), chased = Enumerable.Range(1, 4).Average(s => MissedHeight(false, (ulong)s * 100));
        Assert.True(led < 0.8f * chased, $"{led:F2} m off, {chased:F2} m without leading");
        Assert.True(led > 0.15f, $"{led:F2} m off: no person is that good");
    }
}
