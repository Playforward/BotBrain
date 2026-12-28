using BotBrain.BodyKit;
using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Sandbox;

/// <summary>
/// Two things a body can offer the brain that the plain sandbox didn't:
///
/// <para><b>Resupply points</b> (<c>--supply</c>): one pickup by each of a
/// team's first few spawn points, described to the brain by an item with the
/// effect <c>resupply</c> and its <c>area_m</c>. Standing within it refills a
/// tenth of a full reserve a second, primary and sidearm, as the reference game's supply
/// points do (percentRefreshRate 10, tickRate 1 [data]); anyone of the team
/// may use it.</para>
///
/// <para><b>Spawn choice</b> (<c>--spawn-choice</c>): when a bot dies and its
/// side has forward spawns open (the parachute drops), the body offers a
/// <c>spawn_point</c> CHOICE: each open forward spawn and the main spawn, with
/// their positions, the one the sandbox would have drawn as the current. The
/// brain's pick is used at the respawn.</para>
/// </summary>
internal sealed partial class Simulation
{
    /// <summary>Resupply points on (--supply).</summary>
    public bool SupplyOn;
    /// <summary>Spawn choices offered (--spawn-choice).</summary>
    public bool SpawnChoiceOn;

    public const int SupplyItemId = 90;
    private const float SupplyAreaM = 6f, SupplyShare = 0.1f;
    private const uint SupplyEntityBase = 0x61000000; // not 0x60000000: SandboxVehicles.IdBase (2026-12-21: bunker riders found a supply point under their vehicle's id and never got off)
    private const int SuppliesPerTeam = 3;

    private readonly List<(uint Id, int Team, Vector3 At)> _supplies = [];
    private float _supplyClock;
    /// <summary>Supply refills given (seconds a player stood in one and took rounds), and spawn choices offered and answered.</summary>
    public int SupplyRefills, SpawnChoicesOffered, SpawnChoicesAnswered, SpawnChoicesMoved;

    public static ItemSheet SupplyItem() => new() { Id = SupplyItemId, Class = "", Effects = ["resupply"], AreaM = SupplyAreaM };

    private void EnsureSupplies()
    {
        if (!SupplyOn || _supplies.Count > 0)
            return;
        for (int team = 0; team < TeamCount; team++)
        {
            int n = 0;
            foreach (MapPoint p in OpenSpawns(Math.Min(team, TeamCount - 1)))
            {
                Vector3 at = Map.PointAt(p);
                if (_supplies.Any(s => s.Team == team && Vector2.Distance(Flat(s.At), Flat(at)) < 25f))
                    continue;
                _supplies.Add((SupplyEntityBase + (uint)_supplies.Count, team, at));
                if (++n >= SuppliesPerTeam)
                    break;
            }
        }
    }

    private static Vector2 Flat(Vector3 v) => new(v.X, v.Y);

    /// <summary>The pickups in the observation.</summary>
    private void FillSupplies(ObserveFrame frame)
    {
        EnsureSupplies();
        foreach ((uint id, int team, Vector3 at) in _supplies)
        {
            if (frame.EntityCount >= frame.Entities.Length)
                Array.Resize(ref frame.Entities, frame.Entities.Length * 2);
            frame.Entities[frame.EntityCount++] = new EntityRecord
            {
                Id = id, Kind = EntityKind.Pickup, Team = (byte)team, Flags = EntityFlags.Alive,
                X = at.X, Y = at.Y, Z = at.Z, HeldItem = SupplyItemId, Parent = 0, Seat = 255,
            };
        }
    }

    private float _aboardClock;

    /// <summary>Once a second: whoever is aboard a vehicle that heals or refills (its manifest's <c>occupant_effects</c>) gets a tenth, as in the reference game.</summary>
    private void RunAboard()
    {
        if (Vehicles is null || (_aboardClock += Dt) < 1f)
            return;
        _aboardClock -= 1f;
        foreach (SimPlayer p in Players)
        {
            if (!p.Alive || p.Downed || p.Vehicle is not { Alive: true } v || v.Spec.OccupantEffects is not { } effects)
                continue;
            if (effects.Contains(EffectKinds.Heal))
                p.Health = MathF.Min(100, p.Health + 10);
            if (effects.Contains(EffectKinds.Resupply) && FullReserve(p) is int full && p.Reserve < full)
                p.Reserve = Math.Min(full, p.Reserve + Math.Max(1, (int)(full * SupplyShare)));
        }
    }

    /// <summary>Once a second: everyone standing in one of their team's points takes a tenth of a full reserve.</summary>
    private void RunSupplies()
    {
        if (!SupplyOn)
            return;
        _supplyClock += Dt;
        if (_supplyClock < 1f)
            return;
        _supplyClock -= 1f;
        EnsureSupplies();
        foreach (SimPlayer p in Players)
        {
            if (!p.Alive || p.Downed || p.Vehicle is not null)
                continue;
            foreach ((uint _, int team, Vector3 at) in _supplies)
            {
                if (team != p.Team || Vector2.DistanceSquared(p.Position, Flat(at)) > SupplyAreaM * SupplyAreaM || MathF.Abs(p.Z - at.Z) > 3f)
                    continue;
                int full = FullReserve(p);
                bool took = false;
                if (p.Reserve < full)
                {
                    p.Reserve = Math.Min(full, p.Reserve + Math.Max(1, (int)(full * SupplyShare)));
                    took = true;
                }
                if (p.SidearmReserve < 36)
                {
                    p.SidearmReserve = Math.Min(36, p.SidearmReserve + 4);
                    took = true;
                }
                if (took)
                    SupplyRefills++;
                break;
            }
        }
    }

    private int FullReserve(SimPlayer p) =>
        Profile is not null ? Profile.File.Guns[p.Gun].Item.Mag * Profile.File.Guns[p.Gun].ReserveMags : ReserveAmmo;

    // ---- spawn choice ----

    /// <summary>The choice offered to each bot for its next spawn: the forward spawn picked (null: the main spawn), once answered.</summary>
    private readonly Dictionary<int, List<(ForwardSpawnSpec? Drop, SandboxVehicles.SimVehicle? Vehicle)>> _spawnOffers = [];

    /// <summary>A bot died: if its side has forward spawns open, it chooses where it comes back.</summary>
    private void OfferSpawn(SimPlayer p)
    {
        if (!SpawnChoiceOn || p.Kind != PlayerKind.Bot)
            return;
        List<ForwardSpawnSpec> open = Interacts?.OpenForwardSpawns(p.Team) ?? [];
        List<SandboxVehicles.SimVehicle> vehicles = Vehicles?.ForwardFor(p) ?? [];
        if (open.Count == 0 && vehicles.Count == 0)
            return;
        List<(ForwardSpawnSpec? Drop, SandboxVehicles.SimVehicle? Vehicle)> offer = [(null, null), .. open.Select(f => ((ForwardSpawnSpec?)f, (SandboxVehicles.SimVehicle?)null)), .. vehicles.Select(v => ((ForwardSpawnSpec?)null, (SandboxVehicles.SimVehicle?)v))];
        List<MapPoint> main = OpenSpawns(Math.Min((int)p.Team, TeamCount - 1));
        Vector3 home = main.Count > 0 ? Map.PointAt(main[0]) : default;
        // Drawn as the reference game's body draws it: a vehicle at the front by its share, else a drop.
        int current;
        if (vehicles.Count > 0 && _rng.NextFloat() < Vehicles!.File.ForwardSpawnShare)
            current = 1 + open.Count + _rng.NextInt(vehicles.Count);
        else
            current = Interacts?.PickForwardSpawn(p.Team, ref _rng) is { } drawn ? 1 + open.IndexOf(drawn) : 0;
        _spawnOffers[p.Slot] = offer;
        p.SpawnPick = -1;
        p.SpawnDefault = current;
        PendingChoices.Add(new ChoiceMessage
        {
            Slot = p.Slot,
            Kind = "spawn_point",
            Current = current,
            Options = [.. offer.Select(o =>
            {
                ForwardSpawnSpec? f = o.Drop;
                Vector3 pos = o.Vehicle is { } at ? at.Position : f is null ? home : new Vector3(f.X, f.Y, f.Z);
                bool contested = Players.Any(q => q.Alive && q.Team != p.Team && Vector2.DistanceSquared(q.Position, new Vector2(pos.X, pos.Y)) < 35f * 35f);
                return new ChoiceOption
                {
                    Position = [pos.X, pos.Y, pos.Z],
                    X = pos.X,
                    Y = pos.Y,
                    Z = pos.Z,
                    Kind = o.Vehicle is not null ? "vehicle" : f is null ? "base" : "forward",
                    Contested = contested,
                    DelayS = Waves is null ? null : MathF.Max(0f, _nextWave[Math.Min((int)p.Team, _nextWave.Length - 1)] - Now),
                    Label = o.Vehicle is { } v ? $"vehicle {v.Id}" : f is null ? "main" : $"drop {f.OpensWith}",
                };
            })],
        });
        SpawnChoicesOffered++;
    }

    private void ApplySpawnChoice(ChoiceReply reply)
    {
        if (reply.Slot >= _bots.Count || !_spawnOffers.ContainsKey(reply.Slot))
            return;
        SimPlayer p = _bots[reply.Slot];
        p.SpawnPick = reply.Option;
        SpawnChoicesAnswered++;
        if (reply.Option != p.SpawnDefault)
            SpawnChoicesMoved++;
    }

    /// <summary>At the respawn: whether a choice was answered, and the forward spawn it named (null for the main spawn).</summary>
    private bool ChosenSpawn(SimPlayer p, out ForwardSpawnSpec? forward, out SandboxVehicles.SimVehicle? vehicle)
    {
        forward = null;
        vehicle = null;
        if (p.SpawnPick < 0 || !_spawnOffers.TryGetValue(p.Slot, out List<(ForwardSpawnSpec? Drop, SandboxVehicles.SimVehicle? Vehicle)>? offer) || p.SpawnPick >= offer.Count)
            return false;
        (forward, vehicle) = offer[p.SpawnPick];
        p.SpawnPick = -1;
        _spawnOffers.Remove(p.Slot);
        // A drop that has closed since is not there any more: the main spawn.
        if (forward is not null && Interacts?.OpenForwardSpawns(p.Team).Contains(forward) != true)
            forward = null;
        return true;
    }
}
