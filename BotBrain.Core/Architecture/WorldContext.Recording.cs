using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    internal const byte BlockAgent = 1, BlockObjectives = 2, BlockFrame = 3, BlockEvents = 4, BlockContacts = 5, BlockHunt = 6, BlockCamp = 7, BlockRole = 8, BlockMood = 10, BlockEdge = 11, BlockGear = 12, BlockLead = 13, BlockPlayer = 14, BlockBarriers = 17, BlockLifecycle = 18, BlockPlayAreas = 23;

    internal void RecordJson(byte kind, object value) => Recorder.WriteJson(kind, value);

    internal void RecordGear(Agent a, string what, int item, uint target, System.Numerics.Vector3? at, List<int>? items, string? label)
    {
        if (!Recorder.IsActive)
            return;
        if (what == "loadout")
            RecordJson(BlockGear, new { tick = Tick, slot = a.Slot, what, items, label });
        else
            RecordJson(BlockGear, new { tick = Tick, slot = a.Slot, what, item, target, x = at?.X, y = at?.Y, z = at?.Z });
    }

    /// <summary>Leadership (kind 13): an order a squad now has, or a strike called.</summary>
    internal void RecordOrder(Squad s, LeadOrder o, bool own)
    {
        if (!Recorder.IsActive)
            return;
        int leader = -1;
        foreach (Agent a in Agents)
            if (a.EntityId == o.Issuer && o.Issuer != 0)
                leader = a.Slot;
        int[] members = new int[s.Members.Count];
        for (int i = 0; i < members.Length; i++)
            members[i] = s.Members[i].Slot;
        RecordJson(BlockLead, new
        {
            tick = Tick, what = own ? "order" : "platoon_order", team = (int)s.Team, squad = s.BodyId >= 0 ? s.BodyId : s.Index,
            issuer = o.Issuer, slot = leader, kind = o.Kind, site = o.Site >= 0 ? Sites[o.Site].Id : -1,
            structure = o.Structure >= 0 && o.Structure < Repairs.Length ? Repairs[o.Structure].Id : -1, x = o.Point.X, y = o.Point.Y,
            members,
        });
    }

    internal void RecordStrike(Agent a, AbilitySpec spec, Vector2 at, float z, float radius)
    {
        if (!Recorder.IsActive)
            return;
        RecordJson(BlockLead, new { tick = Tick, what = "strike", team = (int)a.Team, slot = a.Slot, label = spec.Label, x = at.X, y = at.Y, z, radius });
    }

    internal void RecordCallout(string direction, CalloutKind kind, uint caller, int slot, uint target, Vector3 point, byte scope, ReadOnlySpan<uint> responders)
    {
        if (!Recorder.IsActive)
            return;
        uint[] resp = responders.Length > 0 ? responders.ToArray() : [];
        RecordJson(MatchRecorder.BlockCallout, new
        {
            tick = Tick,
            dir = direction,
            kind = CalloutNames.ToName(kind),
            caller,
            slot,
            target,
            x = float.IsFinite(point.X) ? MathF.Round(point.X, 2) : (float?)null,
            y = float.IsFinite(point.Y) ? MathF.Round(point.Y, 2) : (float?)null,
            z = float.IsFinite(point.Z) ? MathF.Round(point.Z, 2) : (float?)null,
            scope,
            responders = resp,
        });
    }

    internal void RecordContacts()
    {
        if (!Recorder.IsActive)
            return;
        System.Text.Json.Utf8JsonWriter w = Recorder.StartJson();
        w.WriteStartObject();
        w.WriteNumber("tick"u8, Tick);
        w.WriteStartArray("contacts"u8);
        foreach (Contact c in Contacts)
        {
            w.WriteStartObject();
            w.WriteNumber("team"u8, (int)c.Team);
            w.WriteNumber("x"u8, c.Position.X);
            w.WriteNumber("y"u8, c.Position.Y);
            w.WriteNumber("age"u8, MathF.Round((float)(Now - c.At), 1));
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
        Recorder.EndJson(BlockContacts);
    }

    internal void RecordHunt(Agent a)
    {
        if (!Recorder.IsActive)
            return;
        RecordJson(BlockHunt, new
        {
            tick = Tick,
            slot = a.Slot,
            reason = a.Hunting.Reason.ToString(),
            x = a.Hunting.Point.X,
            y = a.Hunting.Point.Y,
            via = a.Hunting.HasVia ? new[] { a.Hunting.Via.X, a.Hunting.Via.Y } : null,
        });
    }

    internal void RecordCamp(Agent a)
    {
        if (!Recorder.IsActive || a.Camping.Spot < 0)
            return;
        Vector2 at = CampPoints![a.Camping.Spot].Position;
        RecordJson(BlockCamp, new { tick = Tick, slot = a.Slot, x = at.X, y = at.Y, watch = a.Camping.Watch });
    }

    internal void RecordRole(Agent a)
    {
        if (!Recorder.IsActive)
            return;
        bool has = (uint)a.Objectives.Site < (uint)Sites.Length;
        Vector2 at = has ? Sites[a.Objectives.Site].Stand : default;
        RecordJson(BlockRole, new { tick = Tick, slot = a.Slot, role = a.Objectives.Role.ToString(), site = has ? Sites[a.Objectives.Site].Id : -1, x = at.X, y = at.Y });
    }

    internal void RecordPlayer(PlayerIdentity player)
    {
        if (!Recorder.IsActive)
            return;
        RecordJson(BlockPlayer, new { entity = player.Entity, name = player.Name, account_id = player.AccountId, team = player.Team });
    }

    internal void RecordEvents(EventBatch batch)
    {
        if (!Recorder.IsActive || batch.Count == 0)
            return;
        int size = 5 + 6 + batch.Count * Marshal.SizeOf<EventRecord>();
        Span<byte> s = Recorder.GetBuffer(size);
        s[0] = BlockEvents;
        BinaryPrimitives.WriteInt32LittleEndian(s[1..], size - 5);
        // Events carry the tick the brain last saw, so they line up with its frames.
        BinaryPrimitives.WriteUInt32LittleEndian(s[5..], Tick);
        BinaryPrimitives.WriteUInt16LittleEndian(s[9..], (ushort)batch.Count);
        MemoryMarshal.AsBytes(batch.Events.AsSpan(0, batch.Count)).CopyTo(s[11..]);
        Recorder.WriteBlock(size);
    }
}
