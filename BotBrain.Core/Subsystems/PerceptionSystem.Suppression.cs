using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class PerceptionSystem
{
    /// <summary>Turn to a point after a reaction time, for a moment (skills apply it in <see cref="ShooterModule.TurnToFire"/>).</summary>
    internal void LookToward(Agent a, Vector3 point)
    {
        // Already reacting to fire: a new marker updates where to look, and keeps the eyes there a
        // little longer, but does not start the reaction over (steady fire would hold the turn off).
        if (_now < a.Perception.ThreatLookUntil)
        {
            a.Perception.ThreatPoint = point;
            a.Perception.ThreatLookUntil = Math.Max(a.Perception.ThreatLookUntil, Math.Max(a.Perception.ThreatLookFrom, _now) + 0.8);
            return;
        }
        a.Perception.ThreatPoint = point;
        a.Perception.ThreatLookFrom = _now + a.SimRng.LogNormal(a.P.Reaction, 0.3f);
        a.Perception.ThreatLookUntil = a.Perception.ThreatLookFrom + a.SimRng.Range(0.8f, 1.8f);
    }
}
