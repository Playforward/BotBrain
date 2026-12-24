using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BotBrain.Protocol;

/// <summary>
/// The usual numbers for the usual control modes. A body may use any others: what a number means in its game is what
/// <see cref="ControlContract.ModeId"/> says, never this list.
/// </summary>
public enum ControlMode : byte
{
    FootShooter = 0,
    FootMeleeStealth = 1,
    Drive = 2,
    Turret = 3,
    Bike2D = 4,
    Fly = 5,
    /// <summary>A seat with no gun and no wheel: look only, no actions (agreed 2026-11-29).</summary>
    Ride = 6,
}

public enum CommandKind : byte
{
    UseItem = 1,
    Ability = 2,
    Seat = 3,
    /// <summary>
    /// Brain-to-body tactical ping / spot / radio callout (agreed 2026-12-16):
    /// <see cref="CommandRecord.Id"/> is <see cref="CalloutKind"/>,
    /// <see cref="CommandRecord.TargetEntity"/> is target entity (0 none),
    /// and XYZ is world position (<c>NaN</c> none).
    /// </summary>
    Callout = 4,
}

/// <summary>
/// Fixed game-agnostic non-verbal callout vocabulary (agreed 2026-12-16):
/// <see cref="CommandKind.Callout"/> <c>Id</c> and <see cref="EventKind.Callout"/> <c>C</c>.
/// </summary>
public enum CalloutKind : ushort
{
    SpotEnemy = 1,
    NeedHeal = 2,
    NeedRevive = 3,
    NeedRepair = 4,
    NeedAmmo = 5,
    NeedPickup = 6,
    AttackMark = 7,
    DefendMark = 8,
    Thanks = 9,
}

/// <summary>Snake_case names for <see cref="CalloutKind"/> used in <see cref="Manifest.Callouts"/> and recordings.</summary>
public static class CalloutNames
{
    public const string
        SpotEnemy = "spot_enemy",
        NeedHeal = "need_heal",
        NeedRevive = "need_revive",
        NeedRepair = "need_repair",
        NeedAmmo = "need_ammo",
        NeedPickup = "need_pickup",
        AttackMark = "attack_mark",
        DefendMark = "defend_mark",
        Thanks = "thanks";

    public static readonly string[] All =
    [
        SpotEnemy,
        NeedHeal,
        NeedRevive,
        NeedRepair,
        NeedAmmo,
        NeedPickup,
        AttackMark,
        DefendMark,
        Thanks,
    ];

    public static string ToName(CalloutKind kind) => kind switch
    {
        CalloutKind.SpotEnemy => SpotEnemy,
        CalloutKind.NeedHeal => NeedHeal,
        CalloutKind.NeedRevive => NeedRevive,
        CalloutKind.NeedRepair => NeedRepair,
        CalloutKind.NeedAmmo => NeedAmmo,
        CalloutKind.NeedPickup => NeedPickup,
        CalloutKind.AttackMark => AttackMark,
        CalloutKind.DefendMark => DefendMark,
        CalloutKind.Thanks => Thanks,
        _ => "",
    };

    public static bool TryParse(string? name, out CalloutKind kind)
    {
        switch (name?.Trim().ToLowerInvariant())
        {
            case SpotEnemy: kind = CalloutKind.SpotEnemy; return true;
            case NeedHeal: kind = CalloutKind.NeedHeal; return true;
            case NeedRevive: kind = CalloutKind.NeedRevive; return true;
            case NeedRepair: kind = CalloutKind.NeedRepair; return true;
            case NeedAmmo: kind = CalloutKind.NeedAmmo; return true;
            case NeedPickup: kind = CalloutKind.NeedPickup; return true;
            case AttackMark: kind = CalloutKind.AttackMark; return true;
            case DefendMark: kind = CalloutKind.DefendMark; return true;
            case Thanks: kind = CalloutKind.Thanks; return true;
            default: kind = default; return false;
        }
    }
}

/// <summary>
/// Parameters for <see cref="CommandKind.Seat"/> commands (agreed 2026-11-29):
/// a <see cref="CommandRecord"/> with <see cref="CommandRecord.Kind"/> = <see cref="CommandKind.Seat"/>.
/// Its target entity is the vehicle (0: get out of whatever it is in); X is the seat index, or
/// NaN for any free seat of the role in Y (<see cref="AnyGunner"/> or
/// <see cref="AnyPassenger"/>). The body applies the game's own rules (team,
/// free, in reach) and silently refuses what they refuse. Getting out (target 0)
/// of a vehicle with <see cref="VehicleSpec.Doors"/>: X is the door to leave by,
/// NaN for any (2026-12-21). A game that seats people by a door first and then
/// lets them change seats (MAG) may do the same for a bot asking for a gun from
/// on foot: the bot is seated, then moved to the gun, as one person would be.
/// </summary>
public static class SeatCommand
{
    public const float AnyGunner = 0, AnyPassenger = 1;
}

/// <summary>
/// In the <c>turret</c> control mode, byte 0 of <see cref="AgentRecord.Cooldowns"/>
/// is the gun's heat (agreed 2026-11-29): 0 cold to 254 just short of locking,
/// <see cref="Locked"/> overheated and locked. <see cref="AgentRecord.AmmoInMag"/>
/// is the selected weapon's rounds, <see cref="Unlimited"/> for a gun that never runs dry.
/// </summary>
public static class TurretHeat
{
    public const byte Locked = 255;
    public const ushort Unlimited = ushort.MaxValue;
}

public enum EntityKind : byte
{
    Player = 0,
    Npc = 1,
    Vehicle = 2,
    Turret = 3,
    Projectile = 4,
    Deployable = 5,
    Pickup = 6,
    Structure = 7,
    ObjectiveMarker = 8,
    /// <summary>One of a wave that walks a lane by itself.</summary>
    Minion = 9,
    /// <summary>A place or thing that hurts whoever touches it, always or by turns (<see cref="StatusKind.HazardActive"/>).</summary>
    Hazard = 10,
    /// <summary>A plate, lever or button.</summary>
    Switch = 11,
    /// <summary>A thing to pick up for its own sake.</summary>
    Collectable = 12,
}

/// <summary>What a <see cref="ResourceRecord"/> counts.</summary>
public enum ResourceKind : byte { Mana = 1, Energy = 2, Shield = 3, Nitro = 4, Gold = 5, Level = 6, Xp = 7, Heat = 8 }

/// <summary>What a <see cref="StatusRecord"/> says is on something.</summary>
public enum StatusKind : byte
{
    Stunned = 1, Slowed = 2, Silenced = 3, Rooted = 4, Invulnerable = 5,
    /// <summary>Held by somebody; Intensity is not used.</summary>
    Grabbed = 6,
    /// <summary>A hazard hurts now, for RemainingS more; or is about to, in RemainingS, and shows it.</summary>
    HazardActive = 7, HazardTelegraph = 8,
}

[Flags]
public enum EntityFlags : ushort
{
    None = 0,
    Alive = 1,
    Human = 2,
    Downed = 4,
    Crouched = 8,
    Prone = 16,
    Aiming = 32,
    Firing = 64,
    Sprinting = 128,
    Airborne = 256,
    InSeat = 512,
    /// <summary>On a ladder or other climb (agreed 2026-12-16, WO vertical traversal).</summary>
    Climbing = 1024,
    /// <summary>In swimmable water, floating or under (agreed 2026-12-16).</summary>
    Swimming = 2048,
    /// <summary>Coming down under an open canopy or glider (agreed 2026-12-16); a body may set <see cref="Airborne"/> with it.</summary>
    Parachuting = 4096,
}

public enum EventKind : byte
{
    /// <summary>A = victim (a player, or a vehicle), B = attacker (0 if unknown), XYZ = unit direction from victim to the source, Value = amount.</summary>
    Damage = 1,
    /// <summary>A = victim, B = killer, C = item.</summary>
    Death = 2,
    /// <summary>A = shooter, XYZ = where it was fired from.</summary>
    Shot = 3,
    /// <summary>XYZ = position, Value = radius; A = the thrower's entity (0 unknown), C = the kit entry's id (0 unknown).</summary>
    Explosion = 4,
    /// <summary>A = objective id, B = owning team (255 none), C = flags (<see cref="ObjectiveFlags"/>), Value = progress.</summary>
    Objective = 5,
    /// <summary>A = team, Value = score.</summary>
    Score = 6,
    /// <summary>
    /// An order or a reveal (agreed 2026-11-29), from a person or a bot: A = the
    /// issuer's entity (0 the game), B = the squad it is for (the body's squad
    /// number; 0xFFFFFFFF every squad under the issuer), C = the target
    /// (<see cref="OrderKinds.ObjectiveFlag"/> | objective id, or an entity, 0
    /// none), XYZ = a point (NaN none), Value = the kind (<see cref="OrderKinds"/>).
    /// </summary>
    Order = 7,
    Hint = 8,
    /// <summary>A = the patient, B = the medic.</summary>
    Revive = 9,
    /// <summary>Sent for every player (agreed 2026-11-29): A = the player, B = the vehicle (0: got out), C = the seat (255 none).</summary>
    SeatChange = 10,
    /// <summary>Sent for agents (agreed 2026-11-29): A = the agent's entity, B = the new mode's <see cref="ControlContract.ModeId"/>, C = the entity it now controls. The agent record's mode is the truth each tick; this is the edge.</summary>
    ControlMode = 11,
    /// <summary>
    /// Where a player stands in the chain of command (agreed 2026-11-29), sent
    /// for every player when it joins and whenever it changes: A = the player,
    /// B = its squad (the body's number; 0xFFFFFFFF none), C = its rank
    /// (<see cref="Ranks"/>), Value = its platoon (-1 none).
    /// </summary>
    Unit = 12,
    /// <summary>
    /// A strike was called (agreed 2026-11-29): A = the caller, C = the kit
    /// entry's id, XYZ = its centre, Value = its radius. It lands after the ability's
    /// delay as explosion and damage events.
    /// </summary>
    Strike = 13,
    /// <summary>
    /// A non-verbal tactical callout, ping, or context request (agreed 2026-12-16):
    /// A = caller entity (0 game), B = target entity (0 none), C = (<see cref="uint"/>)<see cref="CalloutKind"/>,
    /// XYZ = world position (NaN none), Value = audience scope (0 team, 1 squad, 2 local proximity).
    /// </summary>
    Callout = 14,
    /// <summary>
    /// An agent has something on it that its loadout choice did not say, or has it no longer (2026-12-23):
    /// A = the agent's entity, C = the kit entry's id, Value = 1 has it, 0 does not. For gear that decides what it
    /// can do (<see cref="MoveVerb.Item"/>).
    /// </summary>
    Carries = 15,
    /// <summary>A racer passed a point (2026-12-23): A = its entity (or its vehicle's), B = how many points it has passed since the start, laps and all, C = the objective.</summary>
    Checkpoint = 16,
}

/// <summary>The C field of an objective event. Added 2026-11-17; a body that sends 0 means none of them.</summary>
[Flags]
public enum ObjectiveFlags : uint
{
    None = 0,
    /// <summary>Nobody can work it any more, whoever holds it.</summary>
    Locked = 1,
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct EntityRecord
{
    public uint Id;
    public EntityKind Kind;
    public byte Team;
    public EntityFlags Flags;
    public float X, Y, Z;
    public float Vx, Vy, Vz;
    public float Yaw, Pitch;
    public ushort Appearance;
    public ushort HeldItem;
    public byte Health;
    public uint Parent;
    public byte Seat;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct AgentRecord
{
    public ushort Slot;
    public uint Entity;
    /// <summary>The <see cref="ControlContract.ModeId"/> it is in; <see cref="ControlContract.NoMode"/> for none.</summary>
    public ControlMode ControlMode;
    public ushort AmmoInMag;
    public ushort AmmoReserve;
    /// <summary>
    /// Eight cooldowns, one byte each, in tenths of a second. Byte i is the
    /// i-th gear item (an item with a use) of the seat's loadout, in the
    /// loadout's order; 255 means none of it left. One that waits longer than
    /// 25.4 s, or a ninth, is told of by a <see cref="CooldownRecord"/>.
    /// </summary>
    public ulong Cooldowns;
    public uint LockTarget;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct ObserverRecord
{
    public uint Entity;
    public float X, Y, Z;
    public float Yaw, Pitch, Fov;
    public uint Spectating;
}

/// <summary>How much an entity has of something besides health and ammunition. Sent for whoever the body cares to tell of; no record, no news.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct ResourceRecord
{
    public uint EntityId;
    public ResourceKind Kind;
    /// <summary>Now, and at the most (0: there is no most, as with gold).</summary>
    public float Current, Max;
}

/// <summary>Something that has been done to an entity and wears off. Sent for as long as it lasts: one that is not in a frame is over.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct StatusRecord
{
    public uint EntityId;
    public StatusKind Kind;
    /// <summary>Seconds to its end; NaN when the game does not say.</summary>
    public float RemainingS;
    /// <summary>How strong, 0 to 1 (the share of speed a slow takes); 1 where there are no degrees.</summary>
    public float Intensity;
}

/// <summary>How long until an agent can use a kit entry again, however long that is. Sent while it cannot: one that is not in a frame is ready.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct CooldownRecord
{
    public uint EntityId;
    /// <summary>The <see cref="KitEntrySpec.Id"/>.</summary>
    public ushort CapabilityId;
    public float RemainingS;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct ActRecord
{
    public ushort Slot;
    public uint FromTick;
    /// <summary>On foot: move x (right), move y (forward), look x (right), look y (up). ±32767. Others: <see cref="Locomotions"/> for the first two, <see cref="AimingKinds"/> for the last.</summary>
    public short Axis0, Axis1, Axis2, Axis3;
    public uint Held;
}

/// <summary>
/// Targeted command from brain to body: <see cref="Kind"/> distinguishes item uses
/// (<see cref="CommandKind.UseItem"/>), leader abilities (<see cref="CommandKind.Ability"/>),
/// vehicle seating (<see cref="CommandKind.Seat"/>), and callouts (<see cref="CommandKind.Callout"/>);
/// <see cref="Id"/> is the <see cref="KitEntrySpec.Id"/> or the <see cref="CalloutKind"/> (0 for seat);
/// <see cref="TargetEntity"/> is the target entity (0 none; or flagged objective id);
/// XYZ is the target point or seat parameters (NaN none).
/// The body applies the game's own rules and silently refuses what they refuse.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct CommandRecord
{
    public ushort Slot;
    public CommandKind Kind;
    public ushort Id;
    public uint TargetEntity;
    public float X, Y, Z;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct EventRecord
{
    public EventKind Kind;
    public uint A, B, C;
    public float X, Y, Z;
    public float Value;
}

internal static class Pack
{
    static Pack()
    {
        if (!BitConverter.IsLittleEndian)
            throw new PlatformNotSupportedException("BotBrain.Protocol binary records require a little-endian host");
        if (Unsafe.SizeOf<EntityRecord>() != 50
            || Unsafe.SizeOf<AgentRecord>() != 23
            || Unsafe.SizeOf<ObserverRecord>() != 32
            || Unsafe.SizeOf<ResourceRecord>() != 13
            || Unsafe.SizeOf<StatusRecord>() != 13
            || Unsafe.SizeOf<CooldownRecord>() != 10
            || Unsafe.SizeOf<ActRecord>() != 18
            || Unsafe.SizeOf<CommandRecord>() != 21
            || Unsafe.SizeOf<EventRecord>() != 29)
            throw new InvalidOperationException("BotBrain.Protocol binary record size mismatch");
    }

    public static int Put<T>(ReadOnlySpan<T> source, Span<byte> destination) where T : unmanaged
    {
        ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(source);
        bytes.CopyTo(destination);
        return bytes.Length;
    }

    public static int Get<T>(ReadOnlySpan<byte> source, int count, ref T[] destination) where T : unmanaged
    {
        if (count < 0)
            throw new InvalidDataException($"negative count {count} for {typeof(T).Name}");
        long sizeLong = (long)count * Unsafe.SizeOf<T>();
        if (sizeLong > source.Length)
            throw new InvalidDataException($"frame too short for {count} {typeof(T).Name}");
        int size = (int)sizeLong;
        if (destination.Length < count)
            destination = new T[Math.Max(count, destination.Length * 2)];
        source[..size].CopyTo(MemoryMarshal.AsBytes(destination.AsSpan(0, count)));
        return size;
    }

    public static void Reserve(ref byte[] buffer, int size)
    {
        if (buffer.Length < size)
            buffer = new byte[Math.Max(size, buffer.Length * 2)];
    }
}

/// <summary>
/// One tick of ground truth from a body (spec section 7.1). Reused between ticks. The last three lists are for games that have
/// such things: with all three empty the frame ends after the observers and they cost nothing.
/// </summary>
public sealed class ObserveFrame
{
    public uint Tick;
    public uint TimeMs;
    public EntityRecord[] Entities = new EntityRecord[256];
    public int EntityCount;
    public AgentRecord[] Agents = new AgentRecord[256];
    public int AgentCount;
    public ObserverRecord[] Observers = new ObserverRecord[8];
    public int ObserverCount;
    public ResourceRecord[] Resources = [];
    public int ResourceCount;
    public StatusRecord[] Statuses = [];
    public int StatusCount;
    public CooldownRecord[] Cooldowns = [];
    public int CooldownCount;

    /// <summary>The three counts, u16 each, that stand before the last three lists.</summary>
    private const int SparseHeader = 6;

    public void Add(in ResourceRecord r) => Append(ref Resources, ref ResourceCount, r);
    public void Add(in StatusRecord r) => Append(ref Statuses, ref StatusCount, r);
    public void Add(in CooldownRecord r) => Append(ref Cooldowns, ref CooldownCount, r);

    /// <summary>Empties the last three lists, for a body that fills them anew each tick.</summary>
    public void ClearSparse() => ResourceCount = StatusCount = CooldownCount = 0;

    private static void Append<T>(ref T[] list, ref int count, in T record)
    {
        if (count == list.Length)
            Array.Resize(ref list, Math.Max(16, count * 2));
        list[count++] = record;
    }

    public int Encode(ref byte[] buffer)
    {
        if ((uint)EntityCount > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(EntityCount));
        if ((uint)AgentCount > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(AgentCount));
        if ((uint)ObserverCount > byte.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(ObserverCount));
        if ((uint)ResourceCount > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(ResourceCount));
        if ((uint)StatusCount > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(StatusCount));
        if ((uint)CooldownCount > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(CooldownCount));
        bool sparse = ResourceCount + StatusCount + CooldownCount > 0;
        int size = 13
            + EntityCount * Unsafe.SizeOf<EntityRecord>()
            + AgentCount * Unsafe.SizeOf<AgentRecord>()
            + ObserverCount * Unsafe.SizeOf<ObserverRecord>()
            + (sparse ? SparseHeader + ResourceCount * Unsafe.SizeOf<ResourceRecord>() + StatusCount * Unsafe.SizeOf<StatusRecord>()
                + CooldownCount * Unsafe.SizeOf<CooldownRecord>() : 0);
        Pack.Reserve(ref buffer, size);
        Span<byte> s = buffer;
        BinaryPrimitives.WriteUInt32LittleEndian(s, Tick);
        BinaryPrimitives.WriteUInt32LittleEndian(s[4..], TimeMs);
        BinaryPrimitives.WriteUInt16LittleEndian(s[8..], (ushort)EntityCount);
        BinaryPrimitives.WriteUInt16LittleEndian(s[10..], (ushort)AgentCount);
        s[12] = (byte)ObserverCount;
        int o = 13;
        o += Pack.Put<EntityRecord>(Entities.AsSpan(0, EntityCount), s[o..]);
        o += Pack.Put<AgentRecord>(Agents.AsSpan(0, AgentCount), s[o..]);
        o += Pack.Put<ObserverRecord>(Observers.AsSpan(0, ObserverCount), s[o..]);
        if (!sparse)
            return o;
        BinaryPrimitives.WriteUInt16LittleEndian(s[o..], (ushort)ResourceCount);
        BinaryPrimitives.WriteUInt16LittleEndian(s[(o + 2)..], (ushort)StatusCount);
        BinaryPrimitives.WriteUInt16LittleEndian(s[(o + 4)..], (ushort)CooldownCount);
        o += SparseHeader;
        o += Pack.Put<ResourceRecord>(Resources.AsSpan(0, ResourceCount), s[o..]);
        o += Pack.Put<StatusRecord>(Statuses.AsSpan(0, StatusCount), s[o..]);
        o += Pack.Put<CooldownRecord>(Cooldowns.AsSpan(0, CooldownCount), s[o..]);
        return o;
    }

    public void Decode(ReadOnlySpan<byte> p)
    {
        if (p.Length < 13)
            throw new InvalidDataException("OBSERVE too short");
        Tick = BinaryPrimitives.ReadUInt32LittleEndian(p);
        TimeMs = BinaryPrimitives.ReadUInt32LittleEndian(p[4..]);
        EntityCount = BinaryPrimitives.ReadUInt16LittleEndian(p[8..]);
        AgentCount = BinaryPrimitives.ReadUInt16LittleEndian(p[10..]);
        ObserverCount = p[12];
        int o = 13;
        o += Pack.Get(p[o..], EntityCount, ref Entities);
        o += Pack.Get(p[o..], AgentCount, ref Agents);
        o += Pack.Get(p[o..], ObserverCount, ref Observers);
        ClearSparse();
        if (p.Length - o >= SparseHeader)
        {
            ResourceCount = BinaryPrimitives.ReadUInt16LittleEndian(p[o..]);
            StatusCount = BinaryPrimitives.ReadUInt16LittleEndian(p[(o + 2)..]);
            CooldownCount = BinaryPrimitives.ReadUInt16LittleEndian(p[(o + 4)..]);
            o += SparseHeader;
            o += Pack.Get(p[o..], ResourceCount, ref Resources);
            o += Pack.Get(p[o..], StatusCount, ref Statuses);
            o += Pack.Get(p[o..], CooldownCount, ref Cooldowns);
        }
        if (o != p.Length)
            throw new InvalidDataException($"OBSERVE trailing bytes: expected {o}, got {p.Length}");
    }
}

/// <summary>Controls for the agents on a link (spec section 7.2). Reused between ticks.</summary>
public sealed class ActFrame
{
    /// <summary>The OBSERVE tick this answers.</summary>
    public uint Tick;
    public ActRecord[] Records = new ActRecord[256];
    public int Count;
    public CommandRecord[] Commands = new CommandRecord[16];
    public int CommandCount;

    public void Add(in ActRecord record)
    {
        if (Count == Records.Length)
            Array.Resize(ref Records, Count * 2);
        Records[Count++] = record;
    }

    public void AddCommand(in CommandRecord command)
    {
        if (CommandCount == Commands.Length)
            Array.Resize(ref Commands, CommandCount * 2);
        Commands[CommandCount++] = command;
    }

    public int Encode(ref byte[] buffer)
    {
        if ((uint)Count > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(Count));
        if ((uint)CommandCount > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(CommandCount));
        int size = 8 + Count * Unsafe.SizeOf<ActRecord>() + CommandCount * Unsafe.SizeOf<CommandRecord>();
        Pack.Reserve(ref buffer, size);
        Span<byte> s = buffer;
        BinaryPrimitives.WriteUInt32LittleEndian(s, Tick);
        BinaryPrimitives.WriteUInt16LittleEndian(s[4..], (ushort)Count);
        BinaryPrimitives.WriteUInt16LittleEndian(s[6..], (ushort)CommandCount);
        int o = 8;
        o += Pack.Put<ActRecord>(Records.AsSpan(0, Count), s[o..]);
        o += Pack.Put<CommandRecord>(Commands.AsSpan(0, CommandCount), s[o..]);
        return o;
    }

    public void Decode(ReadOnlySpan<byte> p)
    {
        if (p.Length < 8)
            throw new InvalidDataException("ACT too short");
        Tick = BinaryPrimitives.ReadUInt32LittleEndian(p);
        Count = BinaryPrimitives.ReadUInt16LittleEndian(p[4..]);
        CommandCount = BinaryPrimitives.ReadUInt16LittleEndian(p[6..]);
        int o = 8;
        o += Pack.Get(p[o..], Count, ref Records);
        o += Pack.Get(p[o..], CommandCount, ref Commands);
        if (o != p.Length)
            throw new InvalidDataException($"ACT trailing bytes: expected {o}, got {p.Length}");
    }
}

/// <summary>Events that happened since the last batch (spec section 6.7). Reused between ticks.</summary>
public sealed class EventBatch
{
    public uint Tick;
    public EventRecord[] Events = new EventRecord[256];
    public int Count;

    public void Add(in EventRecord e)
    {
        if (Count == Events.Length)
            Array.Resize(ref Events, Count * 2);
        Events[Count++] = e;
    }

    public int Encode(ref byte[] buffer)
    {
        if ((uint)Count > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(Count));
        int size = 6 + Count * Unsafe.SizeOf<EventRecord>();
        Pack.Reserve(ref buffer, size);
        Span<byte> s = buffer;
        BinaryPrimitives.WriteUInt32LittleEndian(s, Tick);
        BinaryPrimitives.WriteUInt16LittleEndian(s[4..], (ushort)Count);
        return 6 + Pack.Put<EventRecord>(Events.AsSpan(0, Count), s[6..]);
    }

    public void Decode(ReadOnlySpan<byte> p)
    {
        if (p.Length < 6)
            throw new InvalidDataException("EVENT too short");
        Tick = BinaryPrimitives.ReadUInt32LittleEndian(p);
        Count = BinaryPrimitives.ReadUInt16LittleEndian(p[4..]);
        int consumed = Pack.Get(p[6..], Count, ref Events);
        if (6 + consumed != p.Length)
            throw new InvalidDataException($"EVENT trailing bytes: expected {6 + consumed}, got {p.Length}");
    }
}
