using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Friendly fire (2026-12-15, from a playtest: "adds a great touch of realism if
/// bots accidentally fire at teammates at various moments"). Only in a game
/// that says teammates can be hurt (<see cref="TeamsSpec.FriendlyFireShare"/>);
/// elsewhere nothing here runs.
/// <list type="bullet">
/// <item>A teammate in the line of fire holds the trigger, but the bot looks
/// again only at its own reaction pace, so a friend who steps in mid-burst
/// takes rounds; and a careless or rattled bot sometimes fires through.</item>
/// <item>A startle (World.Tells.cs) sometimes lets off a reflex shot.</item>
/// <item>A hit from a teammate is no enemy: no alert, a glance at the friend,
/// and the friendship stings (World.Perception.cs).</item>
/// </list>
/// The body decides what a shot hits; the brain only decides when it fires.
/// </summary>
public sealed partial class World
{
    private readonly bool _friendlyFire;
    private readonly int[] _mateNear = new int[1024];

    /// <summary>Whether the game lets teammates hurt each other.</summary>
    public bool FriendlyFireOn => _friendlyFire;

    /// <summary>
    /// Whether the trigger is held for a teammate in the line of fire. Looked
    /// at again every reaction time; a newly blocked line is fired through by
    /// some bots (the chance below) until it clears.
    /// </summary>
    private bool HoldForMate(Agent a, ref EntityRecord me, Vector2 position, Vector2 aimAt, float aimHeight, float distance)
    {
        if (!_friendlyFire)
            return false;
        if (_now >= a.MateCheckAt)
        {
            a.MateCheckAt = _now + Math.Clamp(a.P.Reaction, 0.12f, 0.6f); // a friend stepping in is seen at the bot's own reaction pace
            bool blocked = MateInLine(a, position, me.Z + EyeHeight, aimAt, aimHeight, distance);
            if (blocked && !a.MateBlocked)
            {
                Stats.MateInLine++;
                a.FireThrough = HabitFloat(a) < FireThroughChance(a);
                if (a.FireThrough)
                    Stats.FiredThrough++;
            }
            a.MateBlocked = blocked;
        }
        if (!a.MateBlocked || a.FireThrough)
            return false;
        Stats.MateHoldTicks++;
        return true;
    }

    /// <summary>
    /// How likely a bot fires on with a teammate in the way: a sprayer more
    /// than a tapper, and much more while panicking, reckless or on a tilted
    /// night [guess, all].
    /// </summary>
    private float FireThroughChance(Agent a)
    {
        float chance = 0.03f + 0.3f * MathF.Max(0f, 0.5f - a.P.BurstDiscipline);
        if (_now < a.PanicUntil || a.Mood == Mood.Reckless || (IndividualityOn && a.Session == SessionCondition.AlreadyTilted))
            chance *= 2.5f;
        return MathF.Min(chance, 0.6f);
    }

    /// <summary>Whether a living teammate on foot stands in the line from the eye to the aim point, short of it.</summary>
    internal bool MateInLine(Agent a, Vector2 position, float eyeZ, Vector2 aimAt, float aimHeight, float distance)
    {
        Vector2 to = aimAt - position;
        float length = to.Length();
        if (length < 1f)
            return false;
        Vector2 dir = to / length;
        int count = QueryNear(position, MathF.Min(length, 120f), _mateNear);
        for (int i = 0; i < count; i++)
        {
            int idx = _mateNear[i];
            if (idx == a.EntityIndex)
                continue;
            ref EntityRecord mate = ref _entities[idx];
            if (mate.Team != a.Team || (mate.Flags & EntityFlags.Alive) == 0 || (mate.Flags & EntityFlags.InSeat) != 0)
                continue;
            Vector2 rel = new Vector2(mate.X, mate.Y) - position;
            float along = Vector2.Dot(rel, dir);
            if (along < 0.6f || along > length - 0.5f)
                continue;
            if ((rel - dir * along).LengthSquared() > 0.65f * 0.65f)
                continue;
            float lineZ = eyeZ + (aimHeight - eyeZ) * along / length;
            float tall = (mate.Flags & EntityFlags.Prone) != 0 ? 0.5f : (mate.Flags & EntityFlags.Crouched) != 0 ? 1.2f : 1.8f;
            if (lineZ < mate.Z - 0.2f || lineZ > mate.Z + tall)
                continue; // over a crouched or prone friend
            return true;
        }
        return false;
    }
}
