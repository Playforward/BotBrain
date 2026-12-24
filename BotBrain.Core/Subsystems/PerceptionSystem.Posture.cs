using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// How tall people are when they are not standing. A crosshair laid on a
/// standing chest passes over someone crouched and far over someone prone, and
/// a bot that is down itself shoots from lower than one on its feet.
/// </summary>
internal sealed partial class PerceptionSystem
{
    /// <summary>
    /// The middle of the target as the agent has it. A new target is taken as
    /// it stands; one that drops or gets up mid-fight is followed at the
    /// agent's own reaction pace, so going down still wins a moment.
    /// </summary>
    internal float FollowAimHeight(Agent a, in Track track, bool newTarget)
    {
        float now = _entityIndex.TryGetValue(track.Entity, out int i) ? Ctx.Body.AimOf(_entities[i].Flags) : ChestHeight;
        if (newTarget || a.Posture.Entity != track.Entity)
            a.Posture.Height = now;
        else
        {
            float elapsed = (float)Math.Clamp(_now - a.Posture.At, 0, 0.25);
            a.Posture.Height += (now - a.Posture.Height) * (1f - MathF.Exp(-elapsed / Math.Clamp(a.P.Reaction, 0.12f, 0.5f)));
        }
        a.Posture.Entity = track.Entity;
        a.Posture.At = _now;
        return a.Posture.Height;
    }

    /// <summary>The middle of a target out of sight: as it was last seen.</summary>
    internal float LastAimHeight(Agent a, in Track track) =>
        a.Posture.Entity == track.Entity ? a.Posture.Height : ChestHeight;
}
