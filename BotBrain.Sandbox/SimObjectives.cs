using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Sandbox;

internal sealed partial class Simulation
{
    public void Queue(EventRecord e) => _actEvents.Add(e);

    public void SetLeadership(int slot, float? leadership) => Leaders?.SetLeadership(slot, leadership);

    public void SetName(int slot, string name)
    {
        if (slot >= 0 && slot < _bots.Count)
            _bots[slot].Name = name;
    }

    public void SetClanTag(int slot, string? clanTag)
    {
        if (slot >= 0 && slot < _bots.Count)
            _bots[slot].ClanTag = clanTag;
    }

    private void UpdateZones()
    {
        foreach (ZoneState zone in Zones)
        {
            int team0 = 0, team1 = 0;
            foreach (SimPlayer p in Players)
            {
                if (!p.Alive || Vector2.DistanceSquared(p.Position, zone.Position) > zone.Radius * zone.Radius)
                    continue;
                if (p.Team == 0)
                    team0++;
                else
                    team1++;
            }
            if (team0 > 0 && team1 == 0)
                zone.Progress = MathF.Min(1f, zone.Progress + Math.Min(team0, 3) * Dt / 6f);
            else if (team1 > 0 && team0 == 0)
                zone.Progress = MathF.Max(-1f, zone.Progress - Math.Min(team1, 3) * Dt / 6f);
            int owner = zone.Progress >= 1f ? 0 : zone.Progress <= -1f ? 1 : zone.Owner;
            if (owner != zone.Owner)
            {
                zone.Owner = owner;
                zone.Captures++;
                Events.Add(new EventRecord { Kind = EventKind.Objective, A = (uint)zone.Id, B = (uint)owner, Value = zone.Progress });
            }
            if (zone.Owner < 2)
            {
                _scoreCarry[zone.Owner] += Dt;
                if (_scoreCarry[zone.Owner] >= 1f)
                {
                    _scoreCarry[zone.Owner] -= 1f;
                    Score[zone.Owner]++;
                }
            }
        }
    }

    public void FillObserve(ObserveFrame frame)
    {
        frame.Tick = Tick;
        frame.TimeMs = (uint)Math.Round(Tick * 1000.0 / TickHz);
        if (SupplyOn)
            EnsureSupplies(); // its points are entities too, filled before the players (SimSupply.cs)
        int entities = Players.Count + (Gear is null ? 0 : Gear.Thrown.Count + Gear.Areas.Count) + (Vehicles?.All.Count ?? 0)
            + (SupplyOn ? _supplies.Count : 0) + (Mode == SmallMode.Carry ? 1 : 0);
        if (frame.Entities.Length < entities)
            frame.Entities = new EntityRecord[entities];
        if (frame.Agents.Length < _bots.Count)
            frame.Agents = new AgentRecord[_bots.Count];
        frame.EntityCount = frame.AgentCount = frame.ObserverCount = 0;
        Gear?.FillEntities(frame, Now);
        Vehicles?.FillEntities(frame);
        if (SupplyOn)
            FillSupplies(frame); // SimSupply.cs
        FillCarried(frame); // SimModes.cs
        foreach (SimPlayer p in Players)
        {
            if (p.LeftSeat)
                continue;
            EntityFlags flags = EntityFlags.None;
            if (p.Alive)
                flags |= EntityFlags.Alive;
            if (p.Kind == PlayerKind.Human)
                flags |= EntityFlags.Human;
            if (p.FiredThisTick)
                flags |= EntityFlags.Firing;
            if (p.Sprinting)
                flags |= EntityFlags.Sprinting;
            if (p.Aiming)
                flags |= EntityFlags.Aiming;
            if (p.Crouched)
                flags |= EntityFlags.Crouched;
            if (p.Prone)
                flags |= EntityFlags.Prone;
            if (p.AirborneTimer > 0 || p.Parachuting || p.Flight is not null)
                flags |= EntityFlags.Airborne;
            if (p.Parachuting)
                flags |= EntityFlags.Parachuting;
            if (p.Step.OnLadder)
                flags |= EntityFlags.Climbing;
            if (p.Swimming)
                flags |= EntityFlags.Swimming;
            if (p.Downed)
                flags |= EntityFlags.Downed;
            if (p.Vehicle is not null)
                flags |= EntityFlags.InSeat;
            frame.Entities[frame.EntityCount++] = new EntityRecord
            {
                Id = p.Id,
                Kind = EntityKind.Player,
                Team = p.Team,
                Flags = flags,
                X = p.Position.X,
                Y = p.Position.Y,
                Z = p.Z,
                Vx = p.Velocity.X,
                Vy = p.Velocity.Y,
                Vz = p.Parachuting ? -ParachuteSpeed : p.Step.OnLadder ? p.LadderVz : p.Flight?.Velocity.Z ?? 0,
                Yaw = p.Yaw,
                Pitch = p.Pitch,
                HeldItem = p.UsingSidearm ? (ushort)SidearmItemId : Profile is null ? (ushort)1
                    : p.Gun < 0 ? (ushort)0 : (ushort)Profile.File.Guns[p.Gun].Item.Id, // nothing in hand before the first spawn wave
                Health = Profile is null ? (byte)Math.Clamp(p.Health * 2.54f, 0, 254) : (byte)Math.Clamp(p.Health / p.MaxHealth * 254f, 0, 254),
                Parent = p.Vehicle?.Id ?? 0,
                Seat = (byte)(p.Vehicle is null ? 255 : p.Seat),
            };
            if (p.Kind == PlayerKind.Bot)
            {
                frame.Agents[frame.AgentCount++] = new AgentRecord
                {
                    Slot = (ushort)p.Slot,
                    Entity = p.Id,
                    ControlMode = Vehicles?.ModeOf(p) ?? ControlMode.FootShooter,
                    AmmoInMag = (ushort)(p.UsingSidearm ? p.SidearmAmmo : p.Ammo),
                    AmmoReserve = (ushort)(p.UsingSidearm ? p.SidearmReserve : p.Reserve),
                    Cooldowns = Gear is null ? 0 : SandboxGear.Cooldowns(p, Now),
                };
                if (frame.Agents[frame.AgentCount - 1].ControlMode == ControlMode.Turret)
                {
                    frame.Agents[frame.AgentCount - 1].AmmoInMag = TurretHeat.Unlimited;
                    frame.Agents[frame.AgentCount - 1].Cooldowns = SandboxVehicles.Heat(p, Now);
                }
            }
            else if (p.Kind == PlayerKind.Human)
            {
                if (frame.ObserverCount == frame.Observers.Length)
                    Array.Resize(ref frame.Observers, frame.ObserverCount * 2);
                frame.Observers[frame.ObserverCount++] = new ObserverRecord
                {
                    Entity = p.Id,
                    X = p.Position.X,
                    Y = p.Position.Y,
                    Z = p.Z + Eye,
                    Yaw = p.Yaw,
                    Pitch = p.Pitch,
                    Fov = 1.4f,
                };
            }
        }
    }

    public void FillEvents(EventBatch batch)
    {
        batch.Tick = Tick;
        batch.Count = 0;
        foreach (EventRecord e in Events)
            batch.Add(e);
    }

    public void FillFinalScoreEvents(EventBatch batch)
    {
        batch.Tick = Tick;
        batch.Count = 0;
        if (Interacts is { } inter)
        {
            float[] scores = inter.FinalTeamScores(TeamCount);
            for (int t = 0; t < scores.Length; t++)
                batch.Add(new EventRecord { Kind = EventKind.Score, A = (uint)t, Value = scores[t] });
            return;
        }
        int teams = Math.Min(TeamCount, Score.Length);
        bool hasZoneMargin = false;
        for (int t = 1; t < teams; t++)
            if (Score[t] != Score[0])
                hasZoneMargin = true;
        for (int t = 0; t < teams; t++)
        {
            float val = hasZoneMargin ? Score[t] : Players.Where(p => p.Team == t).Sum(p => p.Kills);
            batch.Add(new EventRecord { Kind = EventKind.Score, A = (uint)t, Value = val });
        }
    }
}
