using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// How tall people are when they are not standing. A crosshair laid on a
/// standing chest passes over someone crouched and far over someone prone, and
/// a bot that is down itself shoots from lower than one on its feet.
/// </summary>
public sealed partial class World
{
    /// <summary>
    /// The middle of the target as the agent has it. A new target is taken as
    /// it stands; one that drops or gets up mid-fight is followed at the
    /// agent's own reaction pace, so going down still wins a moment.
    /// </summary>
    private float FollowAimHeight(Agent a, in Track track, bool newTarget)
    {
        float now = _entityIndex.TryGetValue(track.Entity, out int i) ? _body.AimOf(_entities[i].Flags) : ChestHeight;
        if (newTarget || a.AimPostureEntity != track.Entity)
            a.AimPosture = now;
        else
        {
            float elapsed = (float)Math.Clamp(_now - a.AimPostureAt, 0, 0.25);
            a.AimPosture += (now - a.AimPosture) * (1f - MathF.Exp(-elapsed / Math.Clamp(a.P.Reaction, 0.12f, 0.5f)));
        }
        a.AimPostureEntity = track.Entity;
        a.AimPostureAt = _now;
        return a.AimPosture;
    }

    /// <summary>The middle of a target out of sight: as it was last seen.</summary>
    private float LastAimHeight(Agent a, in Track track) =>
        a.AimPostureEntity == track.Entity ? a.AimPosture : ChestHeight;
}
