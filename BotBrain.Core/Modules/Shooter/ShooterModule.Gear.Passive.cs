using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Passive gear (use <c>passive</c>): nothing is pressed, it changes what the
/// carrier's side knows. In one game the acoustic locator, the motion tracker and
/// the explosive detector send no message at all; they change what the
/// player's own radar shows. So this is the brain's alone, game-agnostic:
///
/// <list type="bullet">
/// <item><b>reveal</b>: an enemy within the item's reach that is moving or
/// firing shows up on the carrier's side's picture (a team contact, as the
/// minimap's dots are), about where it is. Enemy mines within reach are
/// already known to a carrier (ShooterModule.Gear.Throw.cs KnowsMine).</item>
/// <item><b>jam</b>: the carrier's side is hidden from the other side's
/// reveal gear within the jammer's reach. Only a bot's jammer is known to the
/// brain; a person's is not reported by any body.</item>
/// </list>
/// The item's <c>reach_m</c> is the radius; with none, a default [guess].
/// </summary>
internal sealed partial class ShooterModule
{
    /// <summary>How often each side's sensors are read, seconds (a radar sweep) [guess].</summary>
    private const float SensorEvery = 2f;
    /// <summary>The radius of reveal or jam gear that states none, metres [guess].</summary>
    private const float DefaultSensorReachM = 40f;
    /// <summary>Slower than this does not trip a motion sensor, m/s [guess].</summary>
    private const float SensorMoveMs = 1.2f;

    private double _nextSensorAt;
    /// <summary>The blips' own scatter: its own stream, so no other draw moves.</summary>
    private Rng _sensorRng = new(4242);
    /// <summary>The reveal and jam gear of this sweep: where, whose, how far.</summary>
    private readonly List<(Vector2 At, byte Team, float Reach)> _sensors = [], _jammers = [];

    /// <summary>Once a sweep: every bot's reveal gear tells its side about enemies moving or firing near it.</summary>
    internal void SweepSensors()
    {
        if (_now < _nextSensorAt || Ctx.Gear.Count == 0)
            return;
        _nextSensorAt = _now + SensorEvery;
        _sensors.Clear();
        _jammers.Clear();
        foreach (Agent a in _agents)
        {
            if (!a.Alive || a.EntityIndex < 0 || a.Gear is not { Forgot: false } g)
                continue;
            foreach (CarriedGear c in g.Carried)
            {
                if (c.Item.Use != GearUse.Passive || c.Left == 0)
                    continue;
                float reach = c.Item.Spec.ReachM > 0 ? c.Item.Spec.ReachM : DefaultSensorReachM;
                // An item whose targets leave out people (an explosive detector) shows mines only.
                if ((c.Item.Effects & GearEffect.Reveal) != 0 && (c.Item.Spec.Targets is not { } targets || targets.Contains("person")))
                    _sensors.Add((PositionOf(a.EntityIndex), a.Team, reach));
                if ((c.Item.Effects & GearEffect.Jam) != 0)
                    _jammers.Add((PositionOf(a.EntityIndex), a.Team, reach));
            }
        }
        if (_sensors.Count == 0)
            return;
        Span<byte> told = stackalloc byte[256];
        for (int i = 0; i < Ctx.EntityCount; i++)
        {
            ref EntityRecord e = ref _entities[i];
            if (!Ctx.IsLivePlayer(i))
                continue;
            bool moving = e.Vx * e.Vx + e.Vy * e.Vy > SensorMoveMs * SensorMoveMs;
            bool firing = (e.Flags & EntityFlags.Firing) != 0 || _now - Ctx.ShotAt[i] < SensorEvery;
            if (!moving && !firing)
                continue;
            Vector2 at = new(e.X, e.Y);
            if (Jammed(e.Team, at))
                continue;
            told.Clear();
            foreach ((Vector2 sensor, byte team, float reach) in _sensors)
            {
                if (told[team] != 0 || !Ctx.Hostile[team * 256 + e.Team] || Vector2.DistanceSquared(sensor, at) > reach * reach)
                    continue;
                told[team] = 1;
                // A blip, not a sighting: a couple of metres off, and not "seen" (it opens no fight on its own).
                AddContact(team, at + new Vector2(_sensorRng.Gaussian(), _sensorRng.Gaussian()) * 3f, seen: false, fire: firing ? 1f : 0f, z: e.Z, flowWeight: FlowT.SensorWeight);
                Stats.SensorReveals++;
            }
        }
    }

    /// <summary>Whether a jammer of this side covers a place.</summary>
    private bool Jammed(byte team, Vector2 at)
    {
        foreach ((Vector2 jammer, byte t, float reach) in _jammers)
            if (t == team && Vector2.DistanceSquared(jammer, at) <= reach * reach)
                return true;
        return false;
    }
}
