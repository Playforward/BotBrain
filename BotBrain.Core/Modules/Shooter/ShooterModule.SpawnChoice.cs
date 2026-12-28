using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Where to spawn (a <c>spawn_point</c> CHOICE). Combines spawn-trap avoidance
/// with universal tactical scoring from persona, <see cref="MatchAgenda"/>,
/// order/objective proximity, enemy threat heat, and party/squad proximity.
/// All tactical weights are [guess] in <see cref="LifecycleTuning"/>.
/// </summary>
internal sealed partial class ShooterModule
{
    /// <summary>A death this soon after spawning counts against the spawn, seconds; deaths older than the second are forgotten [guess, both].</summary>
    private const float SpawnDeathSoonS = 15f;
    private float SpawnDeathMemoryS => Ctx.ByMatch(240f);
    /// <summary>A death counts against a spawn option within this of where the bot spawned, metres [guess].</summary>
    private float SpawnDeathNearM => Scaled(30f);

    /// <summary>The bot is up (World.cs Ingest): where it spawned, for the next death.</summary>
    internal void NoteSpawn(Agent a)
    {
        if (a.EntityIndex < 0)
            return;
        a.Spawn.Point = PositionOf(a.EntityIndex);
        a.Spawn.HasPoint = true;
    }

    /// <summary>The bot died (World.cs Ingest): a quick death counts against where it spawned.</summary>
    internal void NoteSpawnDeath(Agent a)
    {
        a.Spawn.Deaths.RemoveAll(d => _now - d.When > SpawnDeathMemoryS);
        if (a.Spawn.HasPoint && _now - a.Social.SpawnedAt < SpawnDeathSoonS)
            a.Spawn.Deaths.Add((a.Spawn.Point, _now));
        a.Spawn.HasPoint = false;
    }

    /// <summary>Whether this persona keeps going back to a spawn that keeps killing it [guess: about one in four].</summary>
    private static bool StubbornSpawner(MindFrame p) =>
        p.OwnUnit("spawn_stubborn") < Math.Clamp(0.2f + 0.1f * p.Grudge - 0.08f * p.DisciplineTrait, 0.05f, 0.45f);

    private static bool TryGetOptionPosition(ChoiceOption opt, out Vector3 pos)
    {
        if (opt.X is float x && opt.Y is float y)
        {
            pos = new Vector3(x, y, opt.Z ?? 0f);
            return true;
        }
        if (opt.Position is { Length: >= 2 } p)
        {
            pos = new Vector3(p[0], p[1], p.Length >= 3 ? p[2] : 0f);
            return true;
        }
        pos = default;
        return false;
    }

    private Vector2? SpawnGoalPoint(Agent a)
    {
        if ((uint)a.Social.Squad < (uint)_squads.Count)
        {
            Squad s = _squads[a.Social.Squad];
            LeadOrder order = s.Order.Active ? s.Order : s.PlatoonOrder;
            if (order.Active)
            {
                if (order.Kind == OrderKinds.Point)
                    return order.Point;
                if (order.Kind == OrderKinds.Objective)
                {
                    if ((uint)order.Site < (uint)_sites.Length)
                        return _sites[order.Site].Position;
                    if ((uint)order.Zone < (uint)_zones.Length)
                        return _zones[order.Zone].Position;
                    if ((uint)order.Structure < (uint)_repairs.Length)
                        return _repairs[order.Structure].Position;
                }
                if (order.Kind == OrderKinds.Entity && _entityIndex.TryGetValue(order.Entity, out int ei))
                    return PositionOf(ei);
            }
        }
        if ((uint)a.Objectives.Site < (uint)_sites.Length)
            return _sites[a.Objectives.Site].Position;
        if ((uint)a.Objectives.Zone < (uint)_zones.Length)
            return _zones[a.Objectives.Zone].Position;
        return null;
    }

    private float SpawnThreatHeat(Agent a, Vector2 at)
    {
        float heat = 0f;
        float rSq = Scaled(40f) * Scaled(40f);
        for (int i = 0; i < Ctx.EntityCount; i++)
        {
            if (Ctx.EntitySeenTick[i] != _tick)
                continue;
            ref EntityRecord e = ref _entities[i];
            if (e.Kind != EntityKind.Player || (e.Flags & EntityFlags.Alive) == 0 || !Ctx.HostileTo(a.Team, e.Team))
                continue;
            if (Vector2.DistanceSquared(new Vector2(e.X, e.Y), at) <= rSq)
                heat += 1f;
        }
        if (Ctx.ContactNear(a.Team, at, Scaled(45f)))
            heat += 0.75f;
        return heat;
    }

    /// <summary>Picks a spawn point from persona, agenda, threat heat, objective/order proximity, and party/squadmates.</summary>
    private ChoiceReply? OnSpawnChoice(ChoiceMessage choice)
    {
        Agent? a = choice.Slot >= 0 && choice.Slot < Ctx.AgentBySlot.Length ? Ctx.AgentBySlot[choice.Slot] : null;
        if (a is null || choice.Options.Count == 0)
            return null;
        a.Spawn.Deaths.RemoveAll(d => _now - d.When > SpawnDeathMemoryS);
        bool stubborn = StubbornSpawner(a.Mind);
        LifecycleTuning lt = _tuning.Lifecycle;
        int first = choice.Current >= 0 && choice.Current < choice.Options.Count ? choice.Current : 0;

        bool rusher = a.Mind.Archetype is PlayArchetype.Rusher or PlayArchetype.Breacher or PlayArchetype.Flanker
            || a.Mind.Cast == CastKind.Rusher;
        bool cautious = a.Mind.After(MatchMotivation.StatProtector) || Does(a, ShooterRole.BacklineDuelist)
            || a.Mind.Archetype == PlayArchetype.Camper || a.Mind.Cast == CastKind.StatPadder;
        bool vehicleDevotee = Does(a, ShooterRole.VehicleDevotee)
            || a.Mind.Archetype == PlayArchetype.Gearhead || a.Mind.DriveLove > 0.65f;
        Vector2? objectiveTarget = SpawnGoalPoint(a);

        Span<float> weights = choice.Options.Count <= 32 ? stackalloc float[choice.Options.Count] : new float[choice.Options.Count];
        float total = 0;
        for (int i = 0; i < choice.Options.Count; i++)
        {
            ChoiceOption opt = choice.Options[i];
            float w = i == first ? lt.SpawnDefaultWeight : 1f;

            // Spawn kind preference [guess]
            if (!string.IsNullOrEmpty(opt.Kind))
            {
                w *= opt.Kind switch
                {
                    "vehicle" => vehicleDevotee ? lt.SpawnVehicleDevoteeMult : rusher ? 1.5f : 0.85f,
                    "forward" or "parachute" => rusher
                        ? 2.4f
                        : cautious ? 0.35f : Math.Clamp(1.0f + 0.4f * a.Mind.BoldnessTrait + 0.3f * a.Mind.Aggression, 0.45f, 2.0f),
                    "base" => cautious ? 1.6f : rusher ? 0.65f : 1.0f,
                    _ => 1f,
                };
            }

            if (TryGetOptionPosition(opt, out Vector3 pos3))
            {
                Vector2 at = new(pos3.X, pos3.Y);

                // Recent quick-death trap avoidance
                int deaths = 0;
                foreach ((Vector2 spawn, double _) in a.Spawn.Deaths)
                    if (Vector2.DistanceSquared(spawn, at) < SpawnDeathNearM * SpawnDeathNearM)
                        deaths++;
                if (deaths >= 2 && !stubborn)
                    w *= MathF.Pow(0.08f, deaths - 1);

                // Contested / enemy threat heat [guess]
                float heat = SpawnThreatHeat(a, at);
                if (opt.Contested == true)
                    heat += 2f;
                if (heat > 0f)
                {
                    if (cautious || a.Mind.BoldnessTrait < 0f)
                        w *= opt.Contested == true ? lt.SpawnContestedCautiousMult : MathF.Max(lt.SpawnContestedCautiousMult, 1f / (1f + heat * 1.5f));
                    else if (rusher || a.Mind.Aggression > 0.5f)
                        w *= opt.Contested == true ? 0.75f : 0.9f;
                    else
                        w *= opt.Contested == true ? 0.45f : 1f / (1f + heat * 0.4f);
                }

                // How near its order or objective [guess]
                if (objectiveTarget is { } target)
                {
                    float dist = Vector2.Distance(at, target);
                    float prox = 1f / (1f + dist / Scaled(120f));
                    float objScale = a.Mind.After(MatchMotivation.PlayToWin) || a.Mind.Obedience > 0.4f || rusher ? 1.3f : 0.8f;
                    w *= 1f + lt.SpawnObjectiveProximityBoost * prox * objScale;
                }

                // Party & squadmate proximity [guess]
                if (!a.Social.LoneWolf)
                {
                    float bestParty = float.MaxValue;
                    float bestSquad = float.MaxValue;
                    foreach (Agent m in _agents)
                    {
                        // A friend waiting to come back too: where they have just picked, so that they come back in together.
                        if (CompanyT.Enabled && m != a && !m.Alive && a.Social.Party >= 0 && m.Social.Party == a.Social.Party && m.Team == a.Team && _now - m.Social.SpawnPickedAt < 60)
                        {
                            bestParty = MathF.Min(bestParty, Vector2.Distance(at, m.Social.SpawnPickAt));
                            continue;
                        }
                        if (m == a || !m.Alive || m.EntityIndex < 0 || m.Team != a.Team)
                            continue;
                        float d = Vector2.Distance(at, PositionOf(m.EntityIndex));
                        if (a.Social.Party >= 0 && m.Social.Party == a.Social.Party && d < bestParty)
                            bestParty = d;
                        else if (m.Social.Squad == a.Social.Squad && d < bestSquad)
                            bestSquad = d;
                    }
                    if (Ctx.ChainKnown) // people of its squad
                        foreach (uint id in Ctx.Units.Keys)
                            if (_entityIndex.TryGetValue(id, out int pi) && _agentOfEntity[pi] < 0 && (_entities[pi].Flags & EntityFlags.Alive) != 0 && SameSquad(a, id))
                                bestSquad = MathF.Min(bestSquad, Vector2.Distance(at, PositionOf(pi)));
                    // Friends come back in by their friends (ShooterModule.Company.cs).
                    float reach = CompanyT.Enabled ? CompanyT.ReachM : Scaled(50f);
                    if (bestParty < reach)
                        w *= 1f + (CompanyT.Enabled ? CompanyT.SpawnTogether : lt.SpawnPartyProximityBoost) * (1f - bestParty / reach);
                    else if (bestSquad < 40f)
                        w *= 1f + lt.SpawnSquadProximityBoost * (1f - bestSquad / 40f);
                }
            }
            else if (opt.Contested == true)
            {
                w *= cautious || a.Mind.BoldnessTrait < 0f ? lt.SpawnContestedCautiousMult : rusher ? 0.75f : 0.45f;
            }

            // Delay penalty [guess]
            if (opt.DelayS is > 0f)
                w *= 1f / (1f + opt.DelayS.Value * 0.04f * (1.2f - VehicleRacingModule.PatienceShare(a)));

            w = MathF.Max(0.001f, w);
            total += weights[i] = w;
        }

        float roll = HabitFloat(a) * total;
        int pick = choice.Options.Count - 1;
        for (int i = 0; i < choice.Options.Count; i++)
        {
            roll -= weights[i];
            if (roll < 0)
            {
                pick = i;
                break;
            }
        }
        if (TryGetOptionPosition(choice.Options[pick], out Vector3 picked))
            (a.Social.SpawnPickAt, a.Social.SpawnPickedAt) = (new(picked.X, picked.Y), _now);
        Stats.SpawnChoices++;
        if (pick != first)
            Stats.SpawnMoves++;
        return new ChoiceReply { Slot = choice.Slot, Kind = choice.Kind, Option = pick };
    }
}
