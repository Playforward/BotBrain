using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Non-verbal tactical communication:
/// outbound bot callouts/spots/requests/thanks and inbound reactions to
/// human and teammate pings with responder caps, human-priority weighting, and
/// APC pickup pauses. Strictly game-agnostic (<see cref="CalloutKind"/>);
/// bodies opt in via <see cref="Manifest.Callouts"/> and enforce their own rules.
/// </summary>
internal sealed partial class CalloutSystem(BrainParts parts) : BrainPart(parts)
{
    private const int CalloutLedgerCapacity = 64;
    private const int CalloutDedupCapacity = 64;
    private const int MaxStoredResponders = 3;

    internal struct CalloutEntry
    {
        public int Id;
        public CalloutKind Kind;
        public byte Team;
        public int Squad;
        public uint CallerEntity;
        public bool CallerHuman;
        public uint TargetEntity;
        public int TargetSite;
        public Vector3 Point;
        public byte Scope;
        public double CreatedAt;
        public double ExpiresAt;
        public int MaxResponders;
        public int ResponderCount;
        public uint Responder0;
        public uint Responder1;
        public uint Responder2;
        public bool Answered;
        public bool Expired;

        public readonly bool ContainsResponder(uint entityId) =>
            entityId != 0 && (Responder0 == entityId || Responder1 == entityId || Responder2 == entityId);

        public void AddResponder(uint entityId)
        {
            if (entityId == 0 || ContainsResponder(entityId))
                return;
            switch (ResponderCount)
            {
                case 0: Responder0 = entityId; ResponderCount = 1; break;
                case 1: Responder1 = entityId; ResponderCount = 2; break;
                case 2: Responder2 = entityId; ResponderCount = 3; break;
            }
        }
    }

    internal struct SpotDedupEntry
    {
        public byte Team;
        public uint Target;
        public double At;
    }

    internal struct BubbleEntry
    {
        public byte Team;
        public Vector2 Position;
        public double At;
    }

    private uint _supportedCallouts;
    private int _nextCalloutId = 1;
    private readonly CalloutEntry[] _calloutLedger = new CalloutEntry[CalloutLedgerCapacity];
    private int _calloutCursor;
    private readonly SpotDedupEntry[] _spotDedup = new SpotDedupEntry[CalloutDedupCapacity];
    private int _spotDedupCursor;
    private readonly BubbleEntry[] _bubbleDedup = new BubbleEntry[CalloutDedupCapacity];
    private int _bubbleDedupCursor;
    private readonly List<CommandRecord> _calloutCommands = [];

    internal void InitCallouts(Manifest manifest)
    {
        uint mask = 0;
        if (manifest.Callouts is { Count: > 0 } names)
        {
            foreach (string raw in names)
            {
                if (CalloutNames.TryParse(raw, out CalloutKind kind))
                    mask |= 1u << (int)kind;
            }
        }
        _supportedCallouts = mask;
    }

    private bool SupportsCallout(CalloutKind kind) => (_supportedCallouts & (1u << (int)kind)) != 0;

    internal void EmitCalloutCommands(ActFrame act)
    {
        if (_calloutCommands.Count == 0)
            return;
        for (int i = 0; i < _calloutCommands.Count; i++)
            act.AddCommand(_calloutCommands[i]);
        _calloutCommands.Clear();
    }

    private static float CalloutFloat(Agent a) =>
        PersonaHash.Unit(a.P.Seed ^ ((ulong)a.Draws.Callouts++ * 0x9E3779B97F4A7C15UL), "callout");

    private static float CalloutRange(Agent a, float lo, float hi) => lo + (hi - lo) * CalloutFloat(a);

    private static float CalloutTeamplay(Agent a)
    {
        if (a.Social.LoneWolf)
            return 0.12f;
        float t = 0.38f + 0.18f * Math.Clamp(a.P.Obedience, 0f, 1f)
            + 0.15f * Math.Clamp(a.P.Follows, 0f, 1f)
            + 0.08f * Math.Clamp(a.P.Discipline, -1f, 1f);
        if (a.P.Archetype is PlayArchetype.Medic or PlayArchetype.Gearhead or PlayArchetype.Breacher)
            t += 0.18f;
        if (a.Social.Rank >= Ranks.SquadLeader)
            t += 0.16f;
        return Math.Clamp(t, 0.05f, 1f);
    }

    private byte CallerTeamOf(uint entityId, out int entityIdx, out int squad, out bool isHuman, out Vector3 pos)
    {
        squad = -1;
        isHuman = false;
        pos = new Vector3(float.NaN, float.NaN, float.NaN);
        entityIdx = _entityIndex.TryGetValue(entityId, out int idx) ? idx : -1;
        if (entityIdx >= 0)
        {
            ref EntityRecord e = ref _entities[entityIdx];
            isHuman = (e.Flags & EntityFlags.Human) != 0;
            pos = new Vector3(e.X, e.Y, e.Z);
            if (_agentOfEntity[entityIdx] >= 0)
                squad = _agents[_agentOfEntity[entityIdx]].Social.Squad;
            else if (Ctx.Units.TryGetValue(entityId, out UnitInfo ui) && ui.Squad >= 0)
                squad = SquadIndexForBodyId(e.Team, ui.Squad);
            return e.Team;
        }
        if (Ctx.Players.TryGetValue(entityId, out PlayerIdentity pi) && pi.Team is int pt)
        {
            isHuman = true;
            return (byte)pt;
        }
        return NoTeam;
    }

    private int SquadIndexForBodyId(byte team, int bodySquadId)
    {
        for (int i = 0; i < _squads.Count; i++)
        {
            if (_squads[i].Team == team && _squads[i].BodyId == bodySquadId)
                return i;
        }
        return -1;
    }

    private bool SameCalloutAudience(byte scope, byte team, int callerSquad, Agent candidate, float distanceSq, float maxRange)
    {
        if (candidate.Team != team)
            return false;
        if (distanceSq > maxRange * maxRange)
            return false;
        if (scope == 1 && callerSquad >= 0 && candidate.Social.Squad != callerSquad)
            return false;
        if (scope == 2 && distanceSq > Scaled(35f) * Scaled(35f))
            return false;
        return true;
    }

    private void RecordTeamSpot(byte team, uint target)
    {
        if (target == 0)
            return;
        for (int i = 0; i < _spotDedup.Length; i++)
        {
            if (_spotDedup[i].Team == team && _spotDedup[i].Target == target)
            {
                _spotDedup[i].At = _now;
                return;
            }
        }
        _spotDedup[_spotDedupCursor++ % _spotDedup.Length] = new SpotDedupEntry { Team = team, Target = target, At = _now };
    }

    private bool RecentlySpottedByTeam(byte team, uint target)
    {
        if (target == 0)
            return false;
        double window = CalloutT.SpotDedupS;
        for (int i = 0; i < _spotDedup.Length; i++)
        {
            if (_spotDedup[i].Team == team && _spotDedup[i].Target == target && _now - _spotDedup[i].At < window)
                return true;
        }
        return false;
    }

    private void RecordBubbleChatter(byte team, Vector2 pos)
    {
        _bubbleDedup[_bubbleDedupCursor++ % _bubbleDedup.Length] = new BubbleEntry { Team = team, Position = pos, At = _now };
    }

    private bool BubbleChatterBusy(byte team, Vector2 pos)
    {
        float r2 = CalloutT.BubbleRadiusM * CalloutT.BubbleRadiusM;
        double interval = CalloutT.BubbleIntervalS;
        for (int i = 0; i < _bubbleDedup.Length; i++)
        {
            ref BubbleEntry b = ref _bubbleDedup[i];
            if (b.At > 0 && b.Team == team && _now - b.At < interval && Vector2.DistanceSquared(b.Position, pos) <= r2)
                return true;
        }
        return false;
    }

    // ---- Inbound Event Handling ----

    internal void OnCalloutEvent(ref EventRecord e) => TakeCallout(ref e, silent: false);

    /// <param name="silent">Nobody called: a downed person, seen to need a hand as a downed bot that calls does (<see cref="NoticeDownedPeople"/>).</param>
    private void TakeCallout(ref EventRecord e, bool silent)
    {
        CalloutKind kind = (CalloutKind)e.C;
        if (kind < CalloutKind.SpotEnemy || kind > CalloutKind.Thanks)
            return;
        if (!silent)
            Stats.CalloutsReceived++;

        byte team = CallerTeamOf(e.A, out int callerIdx, out int callerSquad, out bool callerHuman, out Vector3 callerPos);
        if (team == NoTeam)
            return;
        callerHuman &= !silent; // the extra a person's own call gets is for calling

        byte scope = float.IsFinite(e.Value) ? (byte)Math.Clamp((int)e.Value, 0, 2) : (byte)0;
        Vector3 point = new(e.X, e.Y, e.Z);
        if (!float.IsFinite(point.X) || !float.IsFinite(point.Y))
        {
            if (e.B != 0 && _entityIndex.TryGetValue(e.B, out int tidx))
            {
                ref EntityRecord te = ref _entities[tidx];
                point = new Vector3(te.X, te.Y, te.Z);
            }
            else if (float.IsFinite(callerPos.X) && float.IsFinite(callerPos.Y))
            {
                point = callerPos;
            }
        }
        else if (!float.IsFinite(point.Z))
        {
            point.Z = _map.HasGround ? _map.GroundAt(Flat(point)) : (float.IsFinite(callerPos.Z) ? callerPos.Z : 0f);
        }

        if (kind == CalloutKind.SpotEnemy)
        {
            HandleInboundSpot(team, callerIdx, callerSquad, callerHuman, e.A, e.B, point, scope);
            return;
        }

        if (kind == CalloutKind.Thanks)
        {
            HandleInboundThanks(team, callerIdx, e.A, e.B, callerPos);
            return;
        }

        if (kind == CalloutKind.NeedRevive)
        {
            for (int i = 0; i < _calloutLedger.Length; i++)
            {
                ref CalloutEntry cur = ref _calloutLedger[i];
                if (cur.Id != 0 && !cur.Expired && !cur.Answered && cur.Team == team && cur.Kind == CalloutKind.NeedHeal && cur.CallerEntity == e.A)
                {
                    cur.Expired = true;
                    ClearClaimsForEntry(cur.Id);
                }
            }
        }
        else if (kind is CalloutKind.AttackMark or CalloutKind.DefendMark)
        {
            // A fresh attack/defend mark from the same caller supersedes their previous mark.
            for (int i = 0; i < _calloutLedger.Length; i++)
            {
                ref CalloutEntry cur = ref _calloutLedger[i];
                if (cur.Id != 0 && !cur.Expired && !cur.Answered && cur.Team == team && cur.CallerEntity == e.A
                    && cur.Kind is CalloutKind.AttackMark or CalloutKind.DefendMark)
                {
                    cur.Expired = true;
                    ClearClaimsForEntry(cur.Id);
                }
            }
        }

        if (!float.IsFinite(point.X) || !float.IsFinite(point.Y))
            return;

        // Refresh existing open entry of same caller + kind if present; otherwise allocate in ring buffer.
        int slotIdx = -1;
        for (int i = 0; i < _calloutLedger.Length; i++)
        {
            ref CalloutEntry cur = ref _calloutLedger[i];
            if (cur.Id != 0 && !cur.Expired && !cur.Answered && cur.Team == team && cur.Kind == kind && cur.CallerEntity == e.A
                && (cur.TargetEntity == e.B || kind == CalloutKind.NeedRevive)) // whoever calls for a revive is who needs it
            {
                slotIdx = i;
                break;
            }
        }
        bool isNew = slotIdx < 0;
        if (isNew)
        {
            slotIdx = _calloutCursor++ % _calloutLedger.Length;
            ClearClaimsForEntry(_calloutLedger[slotIdx].Id);
            _calloutLedger[slotIdx] = default;
            _calloutLedger[slotIdx].Id = _nextCalloutId++;
        }

        ref CalloutEntry entry = ref _calloutLedger[slotIdx];
        entry.Kind = kind;
        entry.Team = team;
        entry.Squad = callerSquad;
        entry.CallerEntity = e.A;
        entry.CallerHuman = callerHuman;
        entry.TargetEntity = ResolveRequestTargetEntity(kind, e.A, e.B, team, point, out int repairSite);
        entry.TargetSite = repairSite;
        entry.Point = point;
        entry.Scope = scope;
        entry.CreatedAt = _now;
        entry.Answered = false;
        entry.Expired = false;
        entry.ExpiresAt = _now + (kind switch
        {
            CalloutKind.NeedHeal or CalloutKind.NeedRevive => CalloutT.HealReviveTtlS,
            CalloutKind.NeedRepair => CalloutT.RepairTtlS,
            CalloutKind.NeedPickup => CalloutT.PickupPauseMaxS + 4f,
            CalloutKind.NeedAmmo => CalloutT.AmmoTtlS,
            CalloutKind.AttackMark or CalloutKind.DefendMark => CalloutT.MarkTtlMaxS,
            _ => 12.0,
        });
        entry.MaxResponders = kind switch
        {
            CalloutKind.NeedPickup or CalloutKind.NeedAmmo => 1,
            CalloutKind.AttackMark or CalloutKind.DefendMark => Math.Clamp(CalloutT.MaxMarkResponders, 1, MaxStoredResponders),
            _ => Math.Clamp(CalloutT.MaxRequestResponders, 1, MaxStoredResponders),
        };

        if (isNew || entry.ResponderCount == 0)
            AssignCalloutResponders(ref entry);

        if (silent)
            return;
        Span<uint> resp = stackalloc uint[MaxStoredResponders];
        int respLen = CopyResponders(in entry, resp);
        Ctx.RecordCallout("in", kind, e.A, callerIdx >= 0 && _agentOfEntity[callerIdx] >= 0 ? _agents[_agentOfEntity[callerIdx]].Slot : -1,
            entry.TargetEntity, point, scope, resp[..respLen]);
    }

    private void HandleInboundSpot(byte team, int callerIdx, int callerSquad, bool callerHuman, uint callerEntity, uint targetEntity, Vector3 point, byte scope)
    {
        if (targetEntity != 0)
            RecordTeamSpot(team, targetEntity);

        // Freeze the spotted point at the time of the callout: never track a relocated target after the spot.
        Vector3 spotPoint = point;
        if (targetEntity != 0 && _entityIndex.TryGetValue(targetEntity, out int ti))
        {
            ref EntityRecord te = ref _entities[ti];
            if ((te.Flags & EntityFlags.Alive) == 0 && (te.Flags & EntityFlags.Downed) == 0)
                return;
            spotPoint = new Vector3(te.X, te.Y, te.Z);
        }
        if (!float.IsFinite(spotPoint.X) || !float.IsFinite(spotPoint.Y))
            return;

        Vector2 spot2 = Flat(spotPoint);
        float spotZ = float.IsFinite(spotPoint.Z) ? spotPoint.Z : (_map.HasGround ? _map.GroundAt(spot2) : 0f);
        Shooter.ReportFlow(team, spot2, spotZ, CalloutT.SpotFlowWeight, alsoHabit: true);
        Shooter.AddContact(team, spot2, seen: true, fire: 0f, z: spotZ, flowWeight: 0f);

        int idx = _calloutCursor++ % _calloutLedger.Length;
        ClearClaimsForEntry(_calloutLedger[idx].Id);
        _calloutLedger[idx] = new CalloutEntry
        {
            Id = _nextCalloutId++,
            Kind = CalloutKind.SpotEnemy,
            Team = team,
            Squad = callerSquad,
            CallerEntity = callerEntity,
            CallerHuman = callerHuman,
            TargetEntity = targetEntity,
            TargetSite = -1,
            Point = new Vector3(spot2, spotZ),
            Scope = scope,
            CreatedAt = _now,
            ExpiresAt = _now + CalloutT.SpotTtlS,
            MaxResponders = 0,
        };

        float glanceR2 = CalloutT.SpotGlanceRangeM * CalloutT.SpotGlanceRangeM;
        Vector3 lookTarget = new(spot2, spotZ + ChestHeight);
        foreach (Agent mate in _agents)
        {
            if (!mate.Alive || mate.EntityIndex < 0 || mate.EntityId == callerEntity)
                continue;
            float d2 = Vector2.DistanceSquared(PositionOf(mate.EntityIndex), spot2);
            if (!SameCalloutAudience(scope, team, callerSquad, mate, d2, CalloutT.SpotGlanceRangeM))
                continue;
            Mind.WasTold(mate, new Vector3(spot2, spotZ)); // Mind/PrivateBeliefSystem.cs
            if (d2 > glanceR2 || !Nav.MapLineOfSight(new Vector3(PositionOf(mate.EntityIndex), _entities[mate.EntityIndex].Z + EyeHeight), lookTarget))
                continue;
            // Lone wolves sometimes ignore distant spots unless very close or from a friend.
            if (mate.Social.LoneWolf && d2 > Scaled(22f) * Scaled(22f) && MindSystem.EdgeOf(mate, callerEntity, RelationKind.Friend) < 0.25f)
                continue;
            float delay = CalloutRange(mate, CalloutT.ReactionDelayMinS, CalloutT.ReactionDelayMaxS) * (callerHuman ? 0.8f : 1f);
            mate.Callout.GlanceAt = _now + delay;
            mate.Callout.GlanceUntil = mate.Callout.GlanceAt + CalloutT.SpotGlanceDurationS;
            mate.Callout.GlancePoint = lookTarget;
        }

        int callerSlot = callerIdx >= 0 && _agentOfEntity[callerIdx] >= 0 ? _agents[_agentOfEntity[callerIdx]].Slot : -1;
        Ctx.RecordCallout("in", CalloutKind.SpotEnemy, callerEntity, callerSlot, targetEntity, new Vector3(spot2, spotZ), scope, default);
    }

    private void HandleInboundThanks(byte team, int callerIdx, uint callerEntity, uint targetEntity, Vector3 callerPos)
    {
        Agent? thanked = null;
        if (targetEntity != 0 && _entityIndex.TryGetValue(targetEntity, out int ti) && _agentOfEntity[ti] >= 0)
            thanked = _agents[_agentOfEntity[ti]];
        else if (float.IsFinite(callerPos.X) && float.IsFinite(callerPos.Y))
        {
            float bestD2 = 15f * 15f;
            Vector2 c2 = Flat(callerPos);
            foreach (Agent a in _agents)
            {
                if (!a.Alive || a.EntityIndex < 0 || a.Team != team || a.EntityId == callerEntity)
                    continue;
                float d2 = Vector2.DistanceSquared(PositionOf(a.EntityIndex), c2);
                if (d2 < bestD2)
                {
                    bestD2 = d2;
                    thanked = a;
                }
            }
        }
        if (thanked is not null)
        {
            Vector2 pos2 = float.IsFinite(callerPos.X) && float.IsFinite(callerPos.Y) ? Flat(callerPos) : default;
            float posZ = float.IsFinite(callerPos.Z) ? callerPos.Z : 0f;
            Mind.Relate(thanked, callerEntity, CalloutT.ThanksFriend, 0f, CalloutT.ThanksRespect, pos2, posZ);
            if (CalloutFloat(thanked) < CalloutT.ThanksNodChance)
                Mind.TriggerThankYou(thanked, callerEntity);
        }
        int callerSlot = callerIdx >= 0 && _agentOfEntity[callerIdx] >= 0 ? _agents[_agentOfEntity[callerIdx]].Slot : -1;
        Ctx.RecordCallout("in", CalloutKind.Thanks, callerEntity, callerSlot, targetEntity, callerPos, 0, default);
    }

    private uint ResolveRequestTargetEntity(CalloutKind kind, uint callerEntity, uint rawTarget, byte team, Vector3 point, out int repairSite)
    {
        repairSite = -1;
        if (kind == CalloutKind.NeedRepair)
        {
            if (rawTarget != 0 && Ctx.VehicleOf.TryGetValue(rawTarget, out int vk) && Ctx.VehicleAlive(_vehicleList[vk]))
            {
                repairSite = VehicleSiteBase + vk;
                return rawTarget;
            }
            if (_entityIndex.TryGetValue(callerEntity, out int ci) && _entities[ci].Parent != 0
                && Ctx.VehicleOf.TryGetValue(_entities[ci].Parent, out int pv) && Ctx.VehicleAlive(_vehicleList[pv]))
            {
                repairSite = VehicleSiteBase + pv;
                return _vehicleList[pv].Id;
            }
            float bestD2 = Scaled(25f) * Scaled(25f);
            Vector2 p2 = Flat(point);
            for (int k = 0; k < _vehicleList.Count; k++)
            {
                VehicleState v = _vehicleList[k];
                if (!Ctx.VehicleAlive(v) || _entities[v.EntityIndex].Team != team)
                    continue;
                float d2 = Vector2.DistanceSquared(PositionOf(v.EntityIndex), p2);
                if (d2 < bestD2)
                {
                    float h = Ctx.VehicleHealth(v);
                    if (float.IsNaN(h) || h < 0.99f)
                    {
                        bestD2 = d2;
                        repairSite = VehicleSiteBase + k;
                        rawTarget = v.Id;
                    }
                }
            }
            if (repairSite < 0)
            {
                for (int i = 0; i < _repairs.Length; i++)
                {
                    ref RepairSiteState r = ref _repairs[i];
                    if (r.Owner != team || r.Integrity >= 1f || !r.Reachable)
                        continue;
                    float d2 = Vector2.DistanceSquared(r.Position, p2);
                    if (d2 < bestD2)
                    {
                        bestD2 = d2;
                        repairSite = i;
                    }
                }
            }
            return rawTarget;
        }
        return rawTarget != 0 ? rawTarget : callerEntity;
    }

    private void AssignCalloutResponders(ref CalloutEntry entry)
    {
        Vector2 p2 = Flat(entry.Point);
        float maxRange = entry.Kind switch
        {
            CalloutKind.NeedHeal or CalloutKind.NeedRevive => CalloutT.HealReviveRangeM,
            CalloutKind.NeedRepair => CalloutT.RepairRangeM,
            CalloutKind.NeedPickup => CalloutT.PickupRangeM,
            CalloutKind.NeedAmmo => CalloutT.AmmoRangeM,
            CalloutKind.AttackMark or CalloutKind.DefendMark => CalloutT.MarkRangeM,
            _ => 0f,
        };
        if (maxRange <= 0f)
            return;

        // Stack-allocated top-3 selection (zero allocations even at 256 players).
        int cap = Math.Clamp(entry.MaxResponders, 1, MaxStoredResponders);
        Span<int> bestIdx = stackalloc int[MaxStoredResponders];
        Span<float> bestScore = stackalloc float[MaxStoredResponders];
        bestIdx.Fill(-1);
        bestScore.Fill(float.NegativeInfinity);

        for (int i = 0; i < _agents.Count; i++)
        {
            Agent a = _agents[i];
            if (!a.Alive || a.EntityIndex < 0 || a.EntityId == entry.CallerEntity)
                continue;
            float d2 = Vector2.DistanceSquared(PositionOf(a.EntityIndex), p2);
            if (!SameCalloutAudience(entry.Scope, entry.Team, entry.Squad, a, d2, maxRange))
                continue;
            if (!EligibleResponder(a, in entry, MathF.Sqrt(d2), out float score))
                continue;

            int insertAt = -1;
            for (int j = 0; j < cap; j++)
            {
                if (score > bestScore[j])
                {
                    insertAt = j;
                    break;
                }
            }
            if (insertAt < 0)
                continue;
            for (int j = cap - 1; j > insertAt; j--)
            {
                bestScore[j] = bestScore[j - 1];
                bestIdx[j] = bestIdx[j - 1];
            }
            bestScore[insertAt] = score;
            bestIdx[insertAt] = i;
        }

        string label = entry.CallerHuman ? $"human {CalloutNames.ToName(entry.Kind)}" : $"mate {CalloutNames.ToName(entry.Kind)}";
        for (int j = 0; j < cap; j++)
        {
            if (bestIdx[j] < 0)
                continue;
            Agent chosen = _agents[bestIdx[j]];
            entry.AddResponder(chosen.EntityId);
            chosen.Callout.ClaimedId = entry.Id;
            double delay = CalloutRange(chosen, CalloutT.ReactionDelayMinS, CalloutT.ReactionDelayMaxS)
                * (entry.CallerHuman ? 0.85 : 1.0) * (Mind.GoodFriends(chosen, entry.CallerEntity) ? 0.6 : 1.0);
            chosen.Callout.ReadyAt = _now + delay;
            chosen.Callout.Note = label;
            if (entry.Kind is CalloutKind.AttackMark or CalloutKind.DefendMark)
            {
                chosen.Callout.MarkKind = entry.Kind;
                chosen.Callout.MarkPoint = Flat(entry.Point);
                chosen.Callout.MarkZ = float.IsFinite(entry.Point.Z) ? entry.Point.Z : (_map.HasGround ? _map.GroundAt(chosen.Callout.MarkPoint) : 0f);
                chosen.Callout.MarkUntil = _now + CalloutRange(chosen, CalloutT.MarkTtlMinS, CalloutT.MarkTtlMaxS);
            }
            else if (entry.Kind == CalloutKind.NeedPickup && chosen.Vehicle.Mode == ControlMode.Drive)
            {
                chosen.Callout.PickupCallerEntity = entry.CallerEntity;
            }
        }
    }

    private bool EligibleResponder(Agent a, in CalloutEntry entry, float dist, out float score)
    {
        score = 0f;
        // A bot already answering another urgent callout finishes or waits before switching.
        if (a.Callout.ClaimedId != 0 && FindCalloutById(a.Callout.ClaimedId) >= 0)
            return false;

        float relationWeight = 1f + 0.6f * MindSystem.EdgeOf(a, entry.CallerEntity, RelationKind.Friend)
            + 0.35f * MindSystem.EdgeOf(a, entry.CallerEntity, RelationKind.Respect);
        float squadWeight = entry.Squad >= 0 && a.Social.Squad == entry.Squad ? 1.35f : 1f;
        float humanWeight = entry.CallerHuman ? CalloutT.HumanPriority : 1f;
        float teamplay = CalloutTeamplay(a);

        switch (entry.Kind)
        {
            case CalloutKind.NeedHeal or CalloutKind.NeedRevive:
            {
                if (a.Vehicle.Mode != ControlMode.FootShooter || a.Gear is not { Forgot: false } g)
                    return false;
                int k = Ctx.AllyKit(g, ready: false);
                if (k < 0)
                    return false;
                GearEffect fx = g.Carried[k].Item.Effects & ~g.Without;
                if (entry.Kind == CalloutKind.NeedRevive && (fx & GearEffect.Revive) == 0)
                    return false;
                if (entry.Kind == CalloutKind.NeedHeal && (fx & GearEffect.Heal) == 0)
                    return false;
                // A tilter/lone-wolf far away may ignore non-emergency heals; emergency revives pull more reliably.
                if (a.Social.LoneWolf && entry.Kind == CalloutKind.NeedHeal && dist > Scaled(20f) && CalloutFloat(a) > 0.35f)
                    return false;
                float prox = 1f - dist / (CalloutT.HealReviveRangeM + 5f);
                score = MathF.Max(0.05f, prox) * (0.6f + 0.8f * g.Habits.Medic) * humanWeight * squadWeight * relationWeight;
                return score > 0f;
            }
            case CalloutKind.NeedRepair:
            {
                if (a.Vehicle.Mode != ControlMode.FootShooter || a.Gear is not { Forgot: false } g || ToolIndex(g, GearEffect.Repair) < 0)
                    return false;
                if (entry.TargetSite < 0)
                    return false;
                if (a.Social.LoneWolf && dist > Scaled(18f) && CalloutFloat(a) > 0.35f)
                    return false;
                float prox = 1f - dist / (CalloutT.RepairRangeM + 5f);
                score = MathF.Max(0.05f, prox) * (0.6f + 0.8f * g.Habits.Engineer) * humanWeight * squadWeight * relationWeight;
                return score > 0f;
            }
            case CalloutKind.NeedPickup:
            {
                if (a.Vehicle.Mode != ControlMode.Drive || (uint)a.Vehicle.VehicleIndex >= (uint)_vehicleList.Count)
                    return false;
                VehicleState v = _vehicleList[a.Vehicle.VehicleIndex];
                if (!Ctx.VehicleAlive(v) || !AnyFreeSeat(v) || VehicleUnderLethalAtFire(v) || _now < a.Callout.PickupPauseCooldownUntil)
                    return false;
                float prox = 1f - dist / (CalloutT.PickupRangeM + 5f);
                score = MathF.Max(0.05f, prox) * humanWeight * squadWeight * relationWeight * (0.5f + 0.5f * teamplay);
                return score > 0f;
            }
            case CalloutKind.NeedAmmo:
            {
                if (a.Vehicle.Mode != ControlMode.FootShooter || a.Gear is not { Forgot: false } g || ReadyResupplyGear(g) < 0)
                    return false;
                float prox = 1f - dist / (CalloutT.AmmoRangeM + 5f);
                score = MathF.Max(0.05f, prox) * humanWeight * squadWeight * relationWeight * (0.5f + 0.6f * teamplay);
                return score > 0f;
            }
            case CalloutKind.AttackMark or CalloutKind.DefendMark:
            {
                if (a.Vehicle.Mode != ControlMode.FootShooter || a.Goal is Goal.Engage or Goal.Cover or Goal.Assist)
                    return false;
                // Only same squad or buddies, unless the caller has no assigned squad (e.g. a body without Unit events) or is nearby.
                bool sameSquad = entry.Squad >= 0 && a.Social.Squad == entry.Squad;
                bool buddy = MindSystem.EdgeOf(a, entry.CallerEntity, RelationKind.Friend) >= 0.30f;
                if (entry.Squad >= 0 ? (!sameSquad && !buddy && dist > Scaled(25f)) : (!buddy && !entry.CallerHuman && dist > Scaled(25f)))
                    return false;
                if (HasActiveLeadOrder(a))
                    return false; // subordinate to formal commander/SL orders
                // Lone wolves ignore distant non-emergency tactical pings most of the time.
                if (a.Social.LoneWolf && CalloutFloat(a) > 0.15f)
                    return false;
                if (CalloutFloat(a) > Math.Clamp(0.35f + 0.60f * teamplay + (entry.CallerHuman ? 0.20f : 0f), 0.10f, 0.96f))
                    return false;
                float prox = 1f - dist / (CalloutT.MarkRangeM + 5f);
                score = MathF.Max(0.05f, prox) * humanWeight * squadWeight * relationWeight * teamplay;
                return score > 0f;
            }
            default:
                return false;
        }
    }

    private int FindCalloutById(int id)
    {
        if (id == 0)
            return -1;
        for (int i = 0; i < _calloutLedger.Length; i++)
        {
            if (_calloutLedger[i].Id == id && !_calloutLedger[i].Expired && !_calloutLedger[i].Answered && _now < _calloutLedger[i].ExpiresAt)
                return i;
        }
        return -1;
    }

    private void ClearClaimsForEntry(int calloutId)
    {
        if (calloutId == 0)
            return;
        foreach (Agent a in _agents)
        {
            if (a.Callout.ClaimedId == calloutId)
            {
                a.Callout.ClaimedId = 0;
                a.Callout.Note = null;
                a.Callout.PickupCallerEntity = 0;
            }
        }
    }

    private static int CopyResponders(in CalloutEntry e, Span<uint> dest)
    {
        int n = 0;
        if (e.Responder0 != 0 && n < dest.Length) dest[n++] = e.Responder0;
        if (e.Responder1 != 0 && n < dest.Length) dest[n++] = e.Responder1;
        if (e.Responder2 != 0 && n < dest.Length) dest[n++] = e.Responder2;
        return n;
    }

    private static bool AnyFreeSeat(VehicleState v)
    {
        for (int s = 0; s < v.Occupant.Length; s++)
            if (v.Occupant[s] < 0 && v.Class.Role[s] is "passenger" or "gunner")
                return true;
        return false;
    }

    internal bool VehicleUnderLethalAtFire(VehicleState v)
    {
        if (v.EntityIndex < 0)
            return false;
        if (_now - v.HeavyHurtAt < 4.5)
            return true;
        float health = Ctx.VehicleHealth(v);
        return !float.IsNaN(health) && health < CalloutT.PickupAbortHealthBelow && _now - v.HurtAt < 4.0;
    }

    private int ReadyResupplyGear(GearState g)
    {
        for (int i = 0; i < g.Carried.Count; i++)
        {
            CarriedGear c = g.Carried[i];
            if ((c.Item.Effects & ~g.Without & GearEffect.Resupply) != 0 && c.Left != 0 && _now >= c.ReadyAt
                && c.Item.Use is GearUse.Place or GearUse.Throw or GearUse.Ally)
                return i;
        }
        return -1;
    }

    private bool HasActiveLeadOrder(Agent a)
    {
        if (!Ctx.ChainKnown || (uint)a.Social.Squad >= (uint)_squads.Count)
            return false;
        return Ctx.OrderOf(_squads[a.Social.Squad]).Active;
    }

    // ---- Tick Maintenance & Outbound Bot Callouts ----

    internal void UpdateCallouts()
    {
        // 1. Expire completed/stale ledger entries and wake ready responders for decision.
        for (int i = 0; i < _calloutLedger.Length; i++)
        {
            ref CalloutEntry entry = ref _calloutLedger[i];
            if (entry.Id == 0 || entry.Expired || entry.Answered)
                continue;
            if (_now >= entry.ExpiresAt || CalloutConditionResolved(in entry))
            {
                entry.Expired = true;
                ClearClaimsForEntry(entry.Id);
            }
        }

        NoticeDownedPeople();

        for (int i = 0; i < _agents.Count; i++)
        {
            Agent a = _agents[i];
            if (a.Callout.ClaimedId != 0)
            {
                if (FindCalloutById(a.Callout.ClaimedId) < 0)
                {
                    a.Callout.ClaimedId = 0;
                    a.Callout.Note = null;
                    a.Callout.PickupCallerEntity = 0;
                }
                else if (a.Alive && _now >= a.Callout.ReadyAt && _now - a.Callout.ReadyAt < 0.25)
                {
                    a.NeedsDecision = true;
                }
            }
            if (a.Callout.MarkUntil > 0 && _now >= a.Callout.MarkUntil)
            {
                a.Callout.MarkUntil = 0;
                a.Callout.MarkKind = default;
            }
            if (_supportedCallouts == 0)
                continue;

            // 2. Outbound delayed Thanks (Revive/Heal/Repair/Pickup).
            if (a.Alive && a.Callout.PendingThanksTarget != 0 && !double.IsNaN(a.Callout.PendingThanksAt) && _now >= a.Callout.PendingThanksAt)
            {
                uint helper = a.Callout.PendingThanksTarget;
                a.Callout.PendingThanksTarget = 0;
                a.Callout.PendingThanksAt = double.NaN;
                TryEmitThanksCallout(a, helper);
            }

            if (a.EntityIndex < 0)
                continue;

            // 3. Downed agent NeedRevive callout (works regardless of whether game sets give_up).
            ref EntityRecord body = ref _entities[a.EntityIndex];
            if (!a.Alive && (body.Flags & EntityFlags.Downed) != 0)
            {
                CheckDownedCallout(a, ref body);
                continue;
            }
            if (!a.Alive || _now < a.Callout.NextThinkAt)
                continue;
            a.Callout.NextThinkAt = _now + 0.25;
            EvaluateOutboundCallouts(a, ref body);
        }
    }

    /// <summary>When each downed person's need is noticed; infinite once it has been.</summary>
    private readonly Dictionary<uint, double> _peopleDown = [];

    /// <summary>
    /// A downed bot calls for a medic by itself after a moment, and medics are
    /// asked to go; a person who has no key for it, or is busy looking at the
    /// screen, was left to whoever happened by. In a game with that call, a
    /// downed person is noticed after the same moment and medics are asked in
    /// the same way. A call of their own still counts for more
    /// (<see cref="CalloutTuning.HumanPriority"/>).
    /// </summary>
    private void NoticeDownedPeople()
    {
        if (!SupportsCallout(CalloutKind.NeedRevive))
            return;
        for (int i = 0; i < Ctx.EntityCount; i++)
        {
            if (Ctx.EntitySeenTick[i] != _tick || _agentOfEntity[i] >= 0)
                continue;
            ref EntityRecord e = ref _entities[i];
            if (e.Kind != EntityKind.Player || (e.Flags & EntityFlags.Human) == 0)
                continue;
            if ((e.Flags & EntityFlags.Downed) == 0)
            {
                if (_peopleDown.Count > 0)
                    _peopleDown.Remove(e.Id);
                continue;
            }
            if (!_peopleDown.TryGetValue(e.Id, out double due))
                _peopleDown[e.Id] = _now + CalloutT.NeedReviveDelayMinS
                    + (CalloutT.NeedReviveDelayMaxS - CalloutT.NeedReviveDelayMinS) * PersonaHash.Unit(Ctx.Options.Seed ^ (e.Id + ((ulong)_tick << 32)) * 0x9E3779B97F4A7C15UL, "person_down");
            else if (_now >= due)
            {
                _peopleDown[e.Id] = double.PositiveInfinity;
                EventRecord call = new() { Kind = EventKind.Callout, A = e.Id, B = e.Id, C = (uint)CalloutKind.NeedRevive, X = e.X, Y = e.Y, Z = e.Z };
                TakeCallout(ref call, silent: true);
            }
        }
    }

    private bool CalloutConditionResolved(in CalloutEntry entry)
    {
        if (entry.Kind == CalloutKind.SpotEnemy)
        {
            if (entry.TargetEntity == 0)
                return false;
            if (!_entityIndex.TryGetValue(entry.TargetEntity, out int ti))
                return false;
            ref EntityRecord te = ref _entities[ti];
            return (te.Flags & EntityFlags.Alive) == 0 && (te.Flags & EntityFlags.Downed) == 0;
        }
        if (!_entityIndex.TryGetValue(entry.CallerEntity, out int ci))
            return true;
        ref EntityRecord caller = ref _entities[ci];
        switch (entry.Kind)
        {
            case CalloutKind.NeedRevive:
                return (caller.Flags & EntityFlags.Downed) == 0;
            case CalloutKind.NeedHeal:
                return (caller.Flags & EntityFlags.Alive) == 0 || (caller.Health != 255 && caller.Health >= 240);
            case CalloutKind.NeedRepair:
                if (entry.TargetSite >= VehicleSiteBase)
                {
                    int vk = entry.TargetSite - VehicleSiteBase;
                    return (uint)vk >= (uint)_vehicleList.Count || !Ctx.VehicleAlive(_vehicleList[vk])
                        || (Ctx.VehicleHealth(_vehicleList[vk]) is float h && !float.IsNaN(h) && h >= 0.98f);
                }
                if ((uint)entry.TargetSite < (uint)_repairs.Length)
                    return _repairs[entry.TargetSite].Integrity >= 0.99f;
                return true;
            case CalloutKind.NeedPickup:
                return (caller.Flags & EntityFlags.Alive) == 0 || (caller.Flags & EntityFlags.InSeat) != 0;
            default:
                return false;
        }
    }

    private void CheckDownedCallout(Agent a, ref EntityRecord body)
    {
        if (a.Callout.DownedSent || !SupportsCallout(CalloutKind.NeedRevive))
            return;
        if (double.IsNaN(a.Callout.DownedAt))
        {
            a.Callout.DownedAt = _now + CalloutRange(a, CalloutT.NeedReviveDelayMinS, CalloutT.NeedReviveDelayMaxS);
            return;
        }
        if (_now < a.Callout.DownedAt)
            return;
        a.Callout.DownedSent = true;
        Vector2 pos = new(body.X, body.Y);
        if (!HasFriendlyMedicOrHumanWithin(a, pos, CalloutT.NeedReviveRangeM))
            return;
        if (BubbleChatterBusy(a.Team, pos))
            return;
        EmitBotCallout(a, CalloutKind.NeedRevive, a.EntityId, new Vector3(body.X, body.Y, body.Z), pos, isSpot: false);
    }

    private void EvaluateOutboundCallouts(Agent a, ref EntityRecord body)
    {
        if (_now < a.Callout.NextAt)
            return;

        Vector2 pos = new(body.X, body.Y);
        // 1. SpotEnemy (most informative for human & bot teammates).
        if (SupportsCallout(CalloutKind.SpotEnemy) && TryFindSpotCandidate(a, pos, out uint targetId, out Vector3 targetPos))
        {
            EmitBotCallout(a, CalloutKind.SpotEnemy, targetId, targetPos, pos, isSpot: true);
            return;
        }

        // 2. Context requests share the local radio bubble cap.
        if (BubbleChatterBusy(a.Team, pos))
            return;

        // NeedRepair (when seated in damaged friendly vehicle, or standing beside damaged structure).
        if (SupportsCallout(CalloutKind.NeedRepair) && TryFindRepairNeed(a, pos, out uint repairTarget, out Vector3 repairPos))
        {
            EmitBotCallout(a, CalloutKind.NeedRepair, repairTarget, repairPos, pos, isSpot: false);
            return;
        }

        // NeedHeal (hurt below threshold, not in active < 10 m firefight).
        if (SupportsCallout(CalloutKind.NeedHeal) && body.Health != 255
            && body.Health / 254f < CalloutT.NeedHealBelow
            && !InPointBlankDuel(a)
            && HasFriendlyMedicOrHumanWithin(a, pos, CalloutT.NeedHealRangeM))
        {
            EmitBotCallout(a, CalloutKind.NeedHeal, a.EntityId, new Vector3(body.X, body.Y, body.Z), pos, isSpot: false);
            return;
        }

        // NeedAmmo (dry weapon with teammate nearby).
        if (SupportsCallout(CalloutKind.NeedAmmo) && Ctx.OutOfRounds(a) && HasFriendlyTeammateWithin(a, pos, CalloutT.NeedAmmoRangeM))
        {
            EmitBotCallout(a, CalloutKind.NeedAmmo, a.EntityId, new Vector3(body.X, body.Y, body.Z), pos, isSpot: false);
            return;
        }

        // NeedPickup (far on foot from objective/front with moving friendly transport nearby).
        if (SupportsCallout(CalloutKind.NeedPickup) && a.Vehicle.Mode == ControlMode.FootShooter && ShouldHailPickup(a, pos, out uint vehicleId, out Vector3 vehPos))
        {
            EmitBotCallout(a, CalloutKind.NeedPickup, vehicleId, vehPos, pos, isSpot: false);
        }
    }

    private bool InPointBlankDuel(Agent a)
    {
        for (int t = 0; t < MaxTracks; t++)
        {
            if (a.Perception.Tracks[t].State == TrackState.Visible && a.Perception.Tracks[t].Distance < CalloutT.SpotPointBlankM)
                return true;
        }
        return false;
    }

    private bool TryFindSpotCandidate(Agent a, Vector2 pos, out uint targetId, out Vector3 targetPos)
    {
        targetId = 0;
        targetPos = default;
        if (InPointBlankDuel(a))
            return false;

        // Quiet personas ping less often.
        float spotChance = Math.Clamp(0.35f + 0.60f * CalloutTeamplay(a) + (a.Gear?.Kit.Role == KitRole.Marksman ? 0.25f : 0f), 0.12f, 0.98f);
        if (CalloutFloat(a) > spotChance)
            return false;

        // Check legally visible/noticed tracks first (never wallhack!).
        float bestPriority = 0f;
        for (int t = 0; t < MaxTracks; t++)
        {
            ref Track track = ref a.Perception.Tracks[t];
            bool qualified = track.State == TrackState.Visible
                || (track.State == TrackState.Noticing && track.Awareness >= CalloutT.SpotAwarenessMin);
            if (!qualified || track.Entity == 0 || RecentlySpottedByTeam(a.Team, track.Entity))
                continue;
            if (!_entityIndex.TryGetValue(track.Entity, out int ti))
                continue;
            ref EntityRecord te = ref _entities[ti];
            if ((te.Flags & EntityFlags.Alive) == 0)
                continue;

            bool isHeavy = te.Kind is EntityKind.Vehicle or EntityKind.Turret;
            bool isSniper = track.Distance >= CalloutT.SpotSniperMinM;
            bool isFlank = track.Distance >= CalloutT.SpotFlankMinM;
            if (!isHeavy && !isSniper && !isFlank)
                continue;

            float priority = isHeavy ? 3f : isSniper ? 2f : 1.2f;
            if (priority > bestPriority)
            {
                bestPriority = priority;
                targetId = track.Entity;
                targetPos = new Vector3(track.Position.X, track.Position.Y, track.Height);
            }
        }

        // Also legally spot enemy vehicles/turrets the agent personally has LOS on.
        if (targetId == 0 && _vehicleList.Count > 0)
        {
            foreach (VehicleState v in _vehicleList)
            {
                if (!Ctx.VehicleAlive(v) || !Ctx.HostileTo(a.Team, _entities[v.EntityIndex].Team) || RecentlySpottedByTeam(a.Team, v.Id))
                    continue;
                if (!Senses.SeesVehicle(a, v, Senses.VehicleSpotRange))
                    continue;
                targetId = v.Id;
                targetPos = VehicleAt(v);
                break;
            }
        }
        return targetId != 0;
    }

    private bool TryFindRepairNeed(Agent a, Vector2 pos, out uint targetId, out Vector3 targetPos)
    {
        targetId = 0;
        targetPos = default;
        if ((uint)a.Vehicle.VehicleIndex < (uint)_vehicleList.Count)
        {
            VehicleState v = _vehicleList[a.Vehicle.VehicleIndex];
            if (Ctx.VehicleAlive(v) && _entities[v.EntityIndex].Team == a.Team)
            {
                float health = Ctx.VehicleHealth(v);
                if (!float.IsNaN(health) && health < CalloutT.NeedRepairVehicleBelow && HasFriendlyEngineerOrHumanWithin(a, pos, CalloutT.NeedRepairRangeM))
                {
                    targetId = v.Id;
                    targetPos = VehicleAt(v);
                    return true;
                }
            }
        }
        for (int i = 0; i < _repairs.Length; i++)
        {
            ref RepairSiteState r = ref _repairs[i];
            if (r.Owner != a.Team || r.Integrity >= 0.85f)
                continue;
            if (Vector2.DistanceSquared(pos, r.Position) <= 18f * 18f && HasFriendlyEngineerOrHumanWithin(a, pos, CalloutT.NeedRepairRangeM))
            {
                targetId = 0;
                targetPos = new Vector3(r.Position, r.Height);
                return true;
            }
        }
        return false;
    }

    private bool ShouldHailPickup(Agent a, Vector2 pos, out uint vehicleId, out Vector3 vehPos)
    {
        vehicleId = 0;
        vehPos = default;
        if (_vehicleList.Count == 0 || _sites.Length == 0 && _zones.Length == 0)
            return false;

        float objDist = float.PositiveInfinity;
        if ((uint)a.Objectives.Site < (uint)_sites.Length)
            objDist = Vector2.Distance(pos, _sites[a.Objectives.Site].Stand);
        else if ((uint)a.Objectives.Zone < (uint)_zones.Length)
            objDist = Vector2.Distance(pos, _zones[a.Objectives.Zone].Position);
        if (objDist < CalloutT.NeedPickupObjectiveMinM)
            return false;

        float bestD2 = CalloutT.NeedPickupTransportRangeM * CalloutT.NeedPickupTransportRangeM;
        foreach (VehicleState v in _vehicleList)
        {
            if (!Ctx.VehicleAlive(v) || _entities[v.EntityIndex].Team != a.Team || !v.Class.Spec.Moves || !Ctx.HasDriver(v) || !AnyFreeSeat(v))
                continue;
            Vector3 va = VehicleAt(v);
            float d2 = Vector2.DistanceSquared(pos, Flat(va));
            if (d2 < bestD2 && Ctx.VehicleSpeed(v) >= 1.0f)
            {
                bestD2 = d2;
                vehicleId = v.Id;
                vehPos = va;
            }
        }
        return vehicleId != 0;
    }

    private bool HasFriendlyMedicOrHumanWithin(Agent a, Vector2 pos, float range)
    {
        float r2 = range * range;
        for (int i = 0; i < Ctx.EntityCount; i++)
        {
            if (Ctx.EntitySeenTick[i] != _tick || i == a.EntityIndex)
                continue;
            ref EntityRecord e = ref _entities[i];
            if (e.Kind != EntityKind.Player || e.Team != a.Team || (e.Flags & EntityFlags.Alive) == 0)
                continue;
            if (Vector2.DistanceSquared(pos, new Vector2(e.X, e.Y)) > r2)
                continue;
            if ((e.Flags & EntityFlags.Human) != 0)
                return true;
            if (_agentOfEntity[i] >= 0 && _agents[_agentOfEntity[i]].Gear is { Forgot: false } g && Ctx.AllyKit(g, ready: false) >= 0)
                return true;
        }
        return false;
    }

    private bool HasFriendlyEngineerOrHumanWithin(Agent a, Vector2 pos, float range)
    {
        float r2 = range * range;
        for (int i = 0; i < Ctx.EntityCount; i++)
        {
            if (Ctx.EntitySeenTick[i] != _tick || i == a.EntityIndex)
                continue;
            ref EntityRecord e = ref _entities[i];
            if (e.Kind != EntityKind.Player || e.Team != a.Team || (e.Flags & EntityFlags.Alive) == 0)
                continue;
            if (Vector2.DistanceSquared(pos, new Vector2(e.X, e.Y)) > r2)
                continue;
            if ((e.Flags & EntityFlags.Human) != 0)
                return true;
            if (_agentOfEntity[i] >= 0 && _agents[_agentOfEntity[i]].Gear is { Forgot: false } g && ToolIndex(g, GearEffect.Repair) >= 0)
                return true;
        }
        return false;
    }

    private bool HasFriendlyTeammateWithin(Agent a, Vector2 pos, float range)
    {
        float r2 = range * range;
        for (int i = 0; i < Ctx.EntityCount; i++)
        {
            if (Ctx.EntitySeenTick[i] != _tick || i == a.EntityIndex)
                continue;
            ref EntityRecord e = ref _entities[i];
            if (e.Kind != EntityKind.Player || e.Team != a.Team || (e.Flags & EntityFlags.Alive) == 0)
                continue;
            if (Vector2.DistanceSquared(pos, new Vector2(e.X, e.Y)) <= r2)
                return true;
        }
        return false;
    }

    private void EmitBotCallout(Agent a, CalloutKind kind, uint targetEntity, Vector3 point, Vector2 callerPos, bool isSpot)
    {
        if (!SupportsCallout(kind))
            return;

        float teamplay = CalloutTeamplay(a);
        float cd = CalloutT.CooldownMaxS + (CalloutT.CooldownMinS - CalloutT.CooldownMaxS) * teamplay;
        a.Callout.NextAt = _now + cd * CalloutRange(a, 0.85f, 1.15f);

        if (isSpot && targetEntity != 0)
            RecordTeamSpot(a.Team, targetEntity);
        else
            RecordBubbleChatter(a.Team, callerPos);

        Stats.CalloutsSent[(int)kind]++;
        _calloutCommands.Add(new CommandRecord
        {
            Slot = (ushort)a.Slot,
            Kind = CommandKind.Callout,
            Id = (ushort)kind,
            TargetEntity = targetEntity,
            X = point.X,
            Y = point.Y,
            Z = point.Z,
        });
        Ctx.RecordCallout("out", kind, a.EntityId, a.Slot, targetEntity, point, 0, default);
    }

    internal void ScheduleThanks(Agent a, uint helperEntity)
    {
        if (helperEntity == 0 || helperEntity == a.EntityId || !SupportsCallout(CalloutKind.Thanks))
            return;
        if (_now - a.Callout.LastThanksSentAt < 4.0)
            return;
        bool helperHuman = _entityIndex.TryGetValue(helperEntity, out int hi) && (_entities[hi].Flags & EntityFlags.Human) != 0;
        float chance = helperHuman ? CalloutT.ThanksChanceHuman : CalloutT.ThanksChanceBot;
        if (a.Social.LoneWolf)
            chance *= 0.45f;
        if (CalloutFloat(a) >= chance)
            return;
        a.Callout.PendingThanksTarget = helperEntity;
        a.Callout.PendingThanksAt = _now + CalloutRange(a, CalloutT.ThanksDelayMinS, CalloutT.ThanksDelayMaxS);
    }

    private void TryEmitThanksCallout(Agent a, uint helperEntity)
    {
        if (!SupportsCallout(CalloutKind.Thanks) || !a.Alive || a.EntityIndex < 0)
            return;
        if (_now - a.Callout.LastThanksSentAt < 3.0)
            return;
        ref EntityRecord me = ref _entities[a.EntityIndex];
        Vector2 pos = new(me.X, me.Y);
        bool helperHuman = _entityIndex.TryGetValue(helperEntity, out int hi) && (_entities[hi].Flags & EntityFlags.Human) != 0;
        if (!helperHuman && BubbleChatterBusy(a.Team, pos))
            return;

        a.Callout.LastThanksSentAt = _now;
        RecordBubbleChatter(a.Team, pos);
        Stats.CalloutsSent[(int)CalloutKind.Thanks]++;
        _calloutCommands.Add(new CommandRecord
        {
            Slot = (ushort)a.Slot,
            Kind = CommandKind.Callout,
            Id = (ushort)CalloutKind.Thanks,
            TargetEntity = helperEntity,
            X = float.NaN,
            Y = float.NaN,
            Z = float.NaN,
        });
        Ctx.RecordCallout("out", CalloutKind.Thanks, a.EntityId, a.Slot, helperEntity, new Vector3(float.NaN), 0, default);
    }

    internal void CheckHealthJumpThanks(Agent a, byte prevHealth, byte newHealth)
    {
        if (prevHealth == 255 || newHealth == 255 || !a.Alive || a.EntityIndex < 0)
            return;
        float delta = (newHealth - prevHealth) / 254f;
        if (delta < CalloutT.ThanksHealDelta)
            return;
        if (!double.IsNaN(a.Callout.PendingThanksAt))
            return;
        // Find nearest friendly human (or bot) within 8 m who could have healed this agent.
        Vector2 pos = PositionOf(a.EntityIndex);
        float bestD2 = 8f * 8f;
        uint helper = 0;
        for (int i = 0; i < Ctx.EntityCount; i++)
        {
            if (Ctx.EntitySeenTick[i] != _tick || i == a.EntityIndex)
                continue;
            ref EntityRecord e = ref _entities[i];
            if (e.Kind != EntityKind.Player || e.Team != a.Team || (e.Flags & EntityFlags.Alive) == 0)
                continue;
            float d2 = Vector2.DistanceSquared(pos, new Vector2(e.X, e.Y));
            if (d2 < bestD2 && ((e.Flags & EntityFlags.Human) != 0 || (_agentOfEntity[i] >= 0 && _agents[_agentOfEntity[i]].Gear is { Forgot: false } g && Ctx.AllyKit(g, ready: false) >= 0)))
            {
                bestD2 = d2;
                helper = e.Id;
            }
        }
        if (helper != 0)
        {
            Mind.Relate(a, helper, CalloutT.AnswerFriend, 0f, 0f, pos, _entities[a.EntityIndex].Z);
            ScheduleThanks(a, helper);
            Mind.TriggerThankYou(a, helper);
        }
    }

    // ---- Subsystem Queries (called from Perception, ShooterModule.Execute, Gear, Armour, Driving, Decision) ----

    internal bool IsActiveSpottedTarget(byte team, uint targetId, Vector2 livePos)
    {
        float tol2 = CalloutT.SpotRelocateToleranceM * CalloutT.SpotRelocateToleranceM;
        for (int i = 0; i < _calloutLedger.Length; i++)
        {
            ref CalloutEntry e = ref _calloutLedger[i];
            if (e.Id == 0 || e.Expired || e.Kind != CalloutKind.SpotEnemy || e.Team != team || e.TargetEntity != targetId || _now >= e.ExpiresAt)
                continue;
            if (Vector2.DistanceSquared(Flat(e.Point), livePos) <= tol2)
                return true;
        }
        return false;
    }

    internal void RunCalloutGaze(Agent a, ref EntityRecord me, Vector2 position, ref GazeArbitrator gaze)
    {
        if (_now >= a.Callout.GlanceUntil || _now < a.Callout.GlanceAt)
            return;
        if (a.Goal is Goal.Engage or Goal.Cover || a.Objectives.Interacting)
            return;
        gaze.Submit(GazePriority.TaskLook, GazeSource.CalloutGlance, a.Callout.GlancePoint);
    }

    internal float GetAssistCalloutFactor(Agent a, uint patientEntity, float distance, out bool bypassLosRange, out float maxHealthShare)
    {
        bypassLosRange = false;
        maxHealthShare = 0f;
        for (int i = 0; i < _calloutLedger.Length; i++)
        {
            ref CalloutEntry e = ref _calloutLedger[i];
            if (e.Id == 0 || e.Expired || e.Answered || e.Team != a.Team || _now >= e.ExpiresAt)
                continue;
            if (e.Kind is not (CalloutKind.NeedHeal or CalloutKind.NeedRevive))
                continue;
            if (e.TargetEntity != patientEntity && e.CallerEntity != patientEntity)
                continue;

            if (e.ContainsResponder(a.EntityId))
            {
                if (_now < a.Callout.ReadyAt)
                    return 1f;
                bypassLosRange = true;
                maxHealthShare = 0.85f;
                return CalloutT.AssistBoost * (e.CallerHuman ? CalloutT.HumanPriority : 1f);
            }
            if (e.ResponderCount >= e.MaxResponders)
                return distance > 4f ? 0f : CalloutT.AssistOverflowDampen;
        }
        return 1f;
    }

    internal float GetRepairCalloutFactor(Agent a, int siteId, out bool bypassNotice)
    {
        bypassNotice = false;
        for (int i = 0; i < _calloutLedger.Length; i++)
        {
            ref CalloutEntry e = ref _calloutLedger[i];
            if (e.Id == 0 || e.Expired || e.Answered || e.Team != a.Team || e.Kind != CalloutKind.NeedRepair || _now >= e.ExpiresAt)
                continue;
            if (e.TargetSite != siteId)
                continue;

            if (e.ContainsResponder(a.EntityId))
            {
                if (_now < a.Callout.ReadyAt)
                    return 1f;
                bypassNotice = true;
                return CalloutT.RepairBoost * (e.CallerHuman ? CalloutT.HumanPriority : 1f);
            }
            if (e.ResponderCount >= e.MaxResponders)
                return CalloutT.RepairOverflowDampen;
        }
        return 1f;
    }

    internal void MarkCalloutAnswered(Agent responder, uint callerOrTarget, CalloutKind kind)
    {
        for (int i = 0; i < _calloutLedger.Length; i++)
        {
            ref CalloutEntry e = ref _calloutLedger[i];
            if (e.Id == 0 || e.Expired || e.Answered || e.Team != responder.Team || e.Kind != kind)
                continue;
            if (e.CallerEntity != callerOrTarget && e.TargetEntity != callerOrTarget)
                continue;
            e.Answered = true;
            Stats.CalloutsAnswered++;
            if (e.CallerEntity != 0 && e.CallerEntity != responder.EntityId)
            {
                Vector2 pos = responder.EntityIndex >= 0 ? PositionOf(responder.EntityIndex) : default;
                float z = responder.EntityIndex >= 0 ? _entities[responder.EntityIndex].Z : 0f;
                Mind.Relate(responder, e.CallerEntity, CalloutT.AnswerFriend, 0f, CalloutT.AnswerRespect, pos, z);
                if (_entityIndex.TryGetValue(e.CallerEntity, out int ci) && _agentOfEntity[ci] >= 0)
                    Mind.Relate(_agents[_agentOfEntity[ci]], responder.EntityId, CalloutT.AnswerFriend, 0f, CalloutT.AnswerRespect, pos, z);
            }
            ClearClaimsForEntry(e.Id);
            return;
        }
    }

    internal void OnPlayerBoardedVehicle(uint playerEntity, uint vehicleEntity)
    {
        for (int i = 0; i < _calloutLedger.Length; i++)
        {
            ref CalloutEntry e = ref _calloutLedger[i];
            if (e.Id == 0 || e.Expired || e.Answered || e.Kind != CalloutKind.NeedPickup || e.CallerEntity != playerEntity)
                continue;
            e.Answered = true;
            Stats.CalloutsAnswered++;
            if (Ctx.VehicleOf.TryGetValue(vehicleEntity, out int vk))
            {
                VehicleState v = _vehicleList[vk];
                for (int s = 0; s < v.Occupant.Length; s++)
                {
                    if (v.Occupant[s] >= 0 && v.Class.Role[s] == "driver" && _agentOfEntity[v.Occupant[s]] >= 0)
                    {
                        Agent driver = _agents[_agentOfEntity[v.Occupant[s]]];
                        driver.Callout.PickupPauseUntil = 0;
                        driver.Callout.PickupCallerEntity = 0;
                        driver.Callout.PickupPauseCooldownUntil = _now + 4.0;
                        Mind.Relate(driver, playerEntity, CalloutT.AnswerFriend, 0f, CalloutT.AnswerRespect, Flat(VehicleAt(v)), VehicleAt(v).Z);
                    }
                }
            }
            ClearClaimsForEntry(e.Id);
            return;
        }
    }

    internal bool UpdateDriverPickupPause(Agent driver, VehicleState v, Vector2 at, float yaw, float speed, out Vector2 pauseStick)
    {
        pauseStick = default;
        if (driver.Callout.PickupCallerEntity == 0 && driver.Callout.PickupPauseUntil <= _now)
            return false;

        if (VehicleUnderLethalAtFire(v) || !AnyFreeSeat(v))
        {
            CancelDriverPickupPause(driver, cooldown: true);
            return false;
        }

        if (!_entityIndex.TryGetValue(driver.Callout.PickupCallerEntity, out int ci))
        {
            CancelDriverPickupPause(driver, cooldown: false);
            return false;
        }
        ref EntityRecord caller = ref _entities[ci];
        if ((caller.Flags & EntityFlags.Alive) == 0 || (caller.Flags & EntityFlags.InSeat) != 0)
        {
            if ((caller.Flags & EntityFlags.InSeat) != 0 && caller.Parent == v.Id)
                OnPlayerBoardedVehicle(caller.Id, v.Id);
            else
                CancelDriverPickupPause(driver, cooldown: false);
            return false;
        }

        if (_now < driver.Callout.ReadyAt && driver.Callout.PickupPauseUntil <= _now)
            return false;

        float dist = Vector2.Distance(at, new Vector2(caller.X, caller.Y));
        if (dist > CalloutT.PickupRangeM + 10f)
        {
            CancelDriverPickupPause(driver, cooldown: false);
            return false;
        }

        if (driver.Callout.PickupPauseUntil <= 0)
        {
            driver.Callout.PickupPauseUntil = _now + CalloutRange(driver, CalloutT.PickupPauseMinS, CalloutT.PickupPauseMaxS);
            driver.Callout.Note = "pausing for pickup";
            Stats.PickupPauses++;
        }
        else if (_now >= driver.Callout.PickupPauseUntil)
        {
            CancelDriverPickupPause(driver, cooldown: true);
            return false;
        }

        driver.Intent.HasLook = true;
        driver.Intent.LookPoint = new Vector3(caller.X, caller.Y, caller.Z + EyeHeight);
        driver.Trace.LastGazeSource = GazeSource.CalloutGlance;
        driver.Vehicle.DriveStuckSince = double.NaN;
        driver.Vehicle.DriveBestAt = double.NaN;

        // Turn slightly while decelerating smoothly, then hold brake.
        float toCallerYaw = WrapAngle(MathF.Atan2(caller.Y - at.Y, caller.X - at.X) - yaw);
        float steer = Math.Abs(speed) > 1.2f ? Math.Clamp(toCallerYaw * 0.4f, -0.45f, 0.45f) : 0f;
        float pedal = speed > 0.3f ? -0.8f : speed < -0.3f ? 0.6f : 0f;
        pauseStick = new Vector2(steer, pedal);
        return true;
    }

    private void CancelDriverPickupPause(Agent driver, bool cooldown)
    {
        driver.Callout.PickupPauseUntil = 0;
        driver.Callout.PickupCallerEntity = 0;
        driver.Callout.Note = null;
        if (cooldown)
            driver.Callout.PickupPauseCooldownUntil = _now + 8.0;
        if (driver.Callout.ClaimedId != 0)
        {
            int idx = FindCalloutById(driver.Callout.ClaimedId);
            if (idx >= 0 && _calloutLedger[idx].Kind == CalloutKind.NeedPickup)
                _calloutLedger[idx].Expired = true;
            driver.Callout.ClaimedId = 0;
        }
    }

    internal void TryRunAmmoCalloutResponse(Agent a, ref EntityRecord me, Vector2 position)
    {
        if (a.Callout.ClaimedId == 0 || _now < a.Callout.ReadyAt || a.Goal is Goal.Engage or Goal.Cover or Goal.Assist)
            return;
        int idx = FindCalloutById(a.Callout.ClaimedId);
        if (idx < 0 || _calloutLedger[idx].Kind != CalloutKind.NeedAmmo)
            return;
        if (a.Gear is not { Forgot: false } g || g.HasCommand || g.Busy(_now))
            return;
        int k = ReadyResupplyGear(g);
        if (k < 0)
            return;
        if (!_entityIndex.TryGetValue(_calloutLedger[idx].CallerEntity, out int ci))
            return;
        ref EntityRecord caller = ref _entities[ci];
        if ((caller.Flags & EntityFlags.Alive) == 0)
            return;

        Vector3 callerAt = new(caller.X, caller.Y, caller.Z);
        float reach = MathF.Max(2f, g.Carried[k].Item.Spec.ReachM > 0 ? g.Carried[k].Item.Spec.ReachM : 3.5f);
        float d = Vector2.Distance(position, Flat(callerAt));
        if (d <= reach)
        {
            a.Intent.Move = default;
            a.Intent.Speed = 0f;
            a.Intent.HasLook = true;
            a.Intent.LookPoint = callerAt + new Vector3(0, 0, ChestHeight);
            Shooter.Use(a, g, k, caller.Id, callerAt);
            MarkCalloutAnswered(a, caller.Id, CalloutKind.NeedAmmo);
        }
    }

    internal void ApplyCalloutMark(Agent a, Vector2 position)
    {
        if (_now >= a.Callout.MarkUntil || HasActiveLeadOrder(a))
            return;
        if (a.Callout.MarkKind == CalloutKind.AttackMark)
        {
            float d = Vector2.Distance(position, a.Callout.MarkPoint);
            if (d > 6f && (a.Hunting.Reason == HuntReason.None || a.Hunting.Reason == HuntReason.Gunfire))
            {
                float left = Math.Max(4f, (float)(a.Callout.MarkUntil - _now));
                Shooter.StartHunt(a, HuntReason.Gunfire, a.Callout.MarkPoint, a.Callout.MarkZ, left);
                a.Trace.Why = "pushing squad attack mark";
            }
        }
        else if (a.Callout.MarkKind == CalloutKind.DefendMark)
        {
            float d = Vector2.Distance(position, a.Callout.MarkPoint);
            if (d > 10f && a.Hunting.Reason == HuntReason.None)
            {
                float left = Math.Max(4f, (float)(a.Callout.MarkUntil - _now));
                Shooter.StartHunt(a, HuntReason.Gunfire, a.Callout.MarkPoint, a.Callout.MarkZ, left);
                a.Trace.Why = "watching squad defend mark";
            }
        }
    }
}
