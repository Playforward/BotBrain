using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class PerceptionSystem
{
    /// <summary>Height of a body lying on the ground, for the aim and the sight line, metres [guess].</summary>
    internal const float DownedHeight = 0.35f;

    /// <summary>
    /// Perception's part (PerceptionSystem.Looking.cs): the downed are not in the
    /// spatial grid of the living, so the one being finished is kept in view
    /// here while it is still down and in the line of sight, and let go
    /// otherwise.
    /// </summary>
    private void KeepFinishTrack(Agent a)
    {
        if (a.Combat.FinishEntity == 0)
            return;
        int slot = FindTrack(a, a.Combat.FinishEntity);
        int i = -1;
        bool keep = slot >= 0 && _now < a.Combat.FinishUntil && _entityIndex.TryGetValue(a.Combat.FinishEntity, out i)
            && Ctx.EntitySeenTick[i] == _tick && (_entities[i].Flags & EntityFlags.Downed) != 0;
        if (keep)
        {
            ref EntityRecord e = ref _entities[i];
            ref EntityRecord me = ref _entities[a.EntityIndex];
            keep = Nav.MapLineOfSight(new Vector3(me.X, me.Y, me.Z + EyeHeight), new Vector3(e.X, e.Y, e.Z + DownedHeight));
            if (keep)
            {
                ref Track track = ref a.Perception.Tracks[slot];
                track.State = TrackState.Visible;
                track.Touched = true;
                track.Position = new Vector2(e.X, e.Y);
                track.Height = e.Z;
                track.Velocity = default;
                track.SeenAt = _now;
                track.Distance = Vector2.Distance(new Vector2(me.X, me.Y), track.Position);
                return;
            }
        }
        if (slot >= 0)
        {
            a.Perception.Tracks[slot].State = TrackState.Free;
            a.Perception.Tracks[slot].Awareness = 0f;
        }
        a.Combat.FinishEntity = 0;
        a.NeedsDecision = true;
    }
}
