using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Things carried on foot: a flag, a battery, a bomb. The body lists each as a
/// <c>carry</c> objective with <c>by_hand</c>: the entity, where it goes and for
/// which team; the entity's own position and <see cref="EntityRecord.Parent"/>
/// say where it is and who has it. It is taken by walking onto it.
/// <para>What there is to do about one: whoever has it runs it home; some of
/// its side go with it; the other side goes after it; and a loose one is
/// fetched by the nearest few. How many: <see cref="HandCarryTuning"/>.</para>
/// </summary>
public sealed partial class World
{
    private HandCarryTuning HandCarryT => _tuning.HandCarry;

    private readonly record struct Carryable(int Id, uint Entity, byte ForTeam, Vector2 Home, float HomeZ, float Radius);

    private Carryable[] _handCarry = [];

    /// <summary>What one player can do about a thing.</summary>
    internal enum CarryJob : byte { None, Fetch, RunHome, Escort, Chase }

    /// <summary>[guess] How near its carrier an escort keeps, metres; and how far a moving end may drift before the way there is worked out again.</summary>
    private const float EscortM = 5f, CarryRerouteM = 5f;

    private void SetHandCarry(ObjectivesMessage message)
    {
        _handCarry = !HandCarryT.Enabled ? [] : [.. message.Objectives
            .Where(o => o.Primitive == "carry" && o.ByHand && !o.Locked)
            .Select(o => new Carryable(o.Id, o.AttachedEntity, (byte)(o.ForTeam ?? NoTeam), new Vector2(o.X, o.Y), o.Z, MathF.Max(0.5f, o.Radius)))];
    }

    private static bool CarriesFor(in Carryable c, byte team) => c.ForTeam == NoTeam || c.ForTeam == team;

    /// <summary>Where the thing is now and who has it (-1: nobody); false when the body has not shown it lately.</summary>
    private bool WhereCarried(in Carryable c, out Vector3 at, out int holder)
    {
        at = default;
        holder = -1;
        if (!_entityIndex.TryGetValue(c.Entity, out int i))
            return false;
        ref EntityRecord e = ref _entities[i];
        at = new Vector3(e.X, e.Y, e.Z);
        if (e.Parent != 0 && _entityIndex.TryGetValue(e.Parent, out int h))
        {
            holder = h;
            at = new Vector3(PositionOf(h), _entities[h].Z);
        }
        return true;
    }

    /// <summary>What it has to do about each thing, and how much that counts beside the other goals (Decide).</summary>
    private float HandCarryScore(Agent a, Vector2 position, out int which)
    {
        which = -1;
        float best = 0;
        for (int i = 0; i < _handCarry.Length; i++)
        {
            ref readonly Carryable c = ref _handCarry[i];
            CarryJob job = CarryJobFor(a, c, position, out Vector3 at);
            if (job == CarryJob.None)
                continue;
            float score = job switch
            {
                CarryJob.RunHome => 3f,
                CarryJob.Chase => 1.15f,
                CarryJob.Fetch => 1.1f,
                _ => 0.95f, // an escort may still go after somebody it has just hurt
            } / (1f + Vector2.Distance(position, Flat(at)) / Scaled(400f)); // the nearer of two
            if (a.Goal == Goal.Carry && a.CarryIndex == i)
                score *= 1.15f;
            if (score > best)
                (best, which) = (score, i);
        }
        return best;
    }

    /// <summary>One player's job for one thing: by who has it, and by how many of its side are nearer to it.</summary>
    private CarryJob CarryJobFor(Agent a, in Carryable c, Vector2 position, out Vector3 at)
    {
        if (!WhereCarried(c, out at, out int holder) || _now < a.CarryRestUntil && holder != a.EntityIndex)
            return CarryJob.None;
        bool ours = CarriesFor(c, a.Team);
        if (holder < 0)
            return ours && Among(a, at, position, HandCarryT.FetchShare) ? CarryJob.Fetch : CarryJob.None;
        if (holder == a.EntityIndex)
            return ours ? CarryJob.RunHome : CarryJob.None;
        byte side = _entities[holder].Team;
        if (!CarriesFor(c, side))
            return CarryJob.None; // the same thing is listed once for each side
        if (side == a.Team)
            return Among(a, at, position, HandCarryT.EscortShare, holder) ? CarryJob.Escort : CarryJob.None;
        return HostileTo(a.Team, side) && Among(a, at, position, HandCarryT.ChaseShare) ? CarryJob.Chase : CarryJob.None;
    }

    /// <summary>Whether it is one of the share of its side nearest to a place. Those at it already count as nearer, so nobody swaps back and forth.</summary>
    private bool Among(Agent a, Vector3 at, Vector2 position, float share, int leaveOut = -1)
    {
        static float Eager(Agent x) => x.Goal == Goal.Carry ? 0.6f : 1f;
        float own = Vector2.Distance(position, Flat(at)) * Eager(a);
        int side = 0, nearer = 0;
        foreach (Agent m in _agents)
        {
            if (m.Team != a.Team || !m.Alive || m.EntityIndex < 0 || m.EntityIndex == leaveOut)
                continue;
            side++;
            if (m != a && Vector2.Distance(PositionOf(m.EntityIndex), Flat(at)) * Eager(m) < own)
                nearer++;
        }
        return nearer < Math.Max(1, (int)MathF.Round(share * side));
    }

    /// <summary>It has the thing on it and somewhere to bring it.</summary>
    private bool RunsHome(Agent a)
    {
        foreach (ref readonly Carryable c in _handCarry.AsSpan())
            if (CarriesFor(c, a.Team) && WhereCarried(c, out _, out int holder) && holder == a.EntityIndex)
                return true;
        return false;
    }

    /// <summary>With the thing on it, an enemy that is not right on top of it is run past, not fought.</summary>
    private bool CarrierRunsOn(Agent a, Vector2 position, ref Track enemy)
    {
        if (_handCarry.Length == 0 || enemy.Distance <= HandCarryT.CarrierFightsM || !RunsHome(a))
            return false;
        float score = HandCarryScore(a, position, out int which);
        if (score <= 0)
            return false;
        StartCarry(a, which);
        a.Why = "enemy in sight, but it is running something home";
        return true;
    }

    private void StartCarry(Agent a, int which)
    {
        if (a.Goal != Goal.Carry || a.CarryIndex != which)
        {
            a.Path.Clear();
            a.HuntFlow = null;
            Stats.CarryStarts++;
        }
        a.CarryIndex = which;
        SetGoal(a, Goal.Carry);
    }

    /// <summary>Where its job takes it now; false when there is none left.</summary>
    private bool CarryDestination(Agent a, Vector2 position, out Vector2 to, out float z, out float near)
    {
        (to, z, near) = (default, 0, 0);
        if ((uint)a.CarryIndex >= (uint)_handCarry.Length)
            return false;
        ref readonly Carryable c = ref _handCarry[a.CarryIndex];
        CarryJob job = CarryJobFor(a, c, position, out Vector3 at);
        (to, z) = (Flat(at), at.Z);
        switch (job)
        {
            case CarryJob.RunHome:
                (to, z, near) = (c.Home, c.HomeZ, c.Radius * 0.5f);
                return true;
            case CarryJob.Escort:
                near = EscortM;
                return true;
            case CarryJob.Chase:
                // Ahead of them, on the way to where they must bring it, unless they are close by.
                float gap = Vector2.Distance(position, to), left = Vector2.Distance(to, c.Home);
                if (gap > EscortM && left > 1f)
                {
                    Vector2 ahead = Vector2.Lerp(to, c.Home, Math.Clamp(0.5f * gap / left, 0f, 0.8f));
                    if (MapSnapToFloor(new Vector3(ahead, z), out Vector3 floor))
                        (to, z) = (Flat(floor), floor.Z);
                }
                return true;
            default:
                return job != CarryJob.None;
        }
    }

    /// <summary>The steering for the way there (World.Skills.cs Travel): the end of it moves, so the route is worked out again as it does.</summary>
    private bool CarrySteer(Agent a, Vector2 position)
    {
        if (!CarryDestination(a, position, out Vector2 to, out float z, out _))
            return false;
        if (Vector2.DistanceSquared(a.CarryPoint, to) > CarryRerouteM * CarryRerouteM)
        {
            a.Path.Clear();
            a.HuntFlow = null;
            a.CarryPoint = to;
        }
        return RouteTo(a, position, a.CarryPoint, z);
    }

    /// <summary>
    /// Held up on the way: the route is worked out again from here. Three times running, whoever has the thing takes the
    /// shortest way instead of its own, and anybody else leaves it to the others for a while.
    /// </summary>
    private void CarryStuck(Agent a)
    {
        a.Path.Clear();
        if (a.StuckRun < 3)
            return;
        a.HuntFlow = null;
        DropOwnWay(a, CarryRestS);
        if (!RunsHome(a))
            a.CarryRestUntil = _now + CarryRestS;
        a.NeedsDecision = true;
    }

    /// <summary>[guess] How long a player held up on its way to a thing leaves it alone, seconds.</summary>
    private const float CarryRestS = 8f;

    /// <summary>The skill: go there; an escort at its carrier's side looks about.</summary>
    internal void CarrySkill(Agent a, ref EntityRecord me, Vector2 position)
    {
        if (!CarryDestination(a, position, out Vector2 to, out _, out float near))
        {
            SetGoal(a, Goal.None);
            a.NeedsDecision = true;
            return;
        }
        if (near > 0 && Vector2.DistanceSquared(position, to) < near * near)
        {
            a.StuckReference = position;
            a.StuckCheckAt = _now + 1;
            a.Intent.Move = default;
            a.Intent.Speed = 0;
            LookAround(a, ref me, position);
            return;
        }
        Travel(a, ref me, position);
    }
}
