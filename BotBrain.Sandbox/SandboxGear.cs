using BotBrain.BodyKit;
using System.Numerics;
using System.Text;
using BotBrain.Protocol;

namespace BotBrain.Sandbox;

/// <summary>
/// The sandbox's gear, from a <c>--gear</c> file: the
/// items as the manifest declares them, the loadouts a seat is offered, and
/// whether health comes back by itself. Without the option the sandbox has
/// no gear and plays exactly as before.
/// <code>
/// { "regen": false,
///   "items": [ ItemSheet, ... ],            // guns (no use) and gear, by the manifest's vocabulary
///   "names": { "10": "first aid", ... },   // for the summary only; the brain never sees them
///   "loadouts": [ { "label": "rifleman", "items": [1, 12, 10] }, ... ] }
/// </code>
/// Built: self (heal). Other uses are refused (counted) until their item is built.
/// </summary>
internal sealed class SandboxGear
{
    public sealed class GearFile
    {
        public bool Regen { get; set; } = true;
        public List<ItemSheet> Items { get; set; } = [];
        public Dictionary<string, string> Names { get; set; } = [];
        public List<ChoiceOption> Loadouts { get; set; } = [];
        /// <summary>Players go down before they die (the reference game's incapacitation), or null for straight to dead.</summary>
        public DownedRules? Downed { get; set; }
        /// <summary>Structures their team repairs (item 3), broken at set times.</summary>
        public List<StructureSpec> Structures { get; set; } = [];
        /// <summary>The sandbox's own numbers the brain is not told: a blast's damage at its centre, a gas cloud's damage a second, by item id.</summary>
        public Dictionary<string, float> Damage { get; set; } = [];
        /// <summary>How close an enemy sets a mine off, by item id (the reference game's claymore 6 m in a 30° arc [data]).</summary>
        public Dictionary<string, float> TriggerM { get; set; } = [];
        /// <summary>A teammate's share of a blast (the reference game's FriendlyFireDamageMultiplier 0.5 [data]).</summary>
        public float FriendlyFire { get; set; } = 0.5f;
        /// <summary>
        /// Throws fly their arc with no walls in the way, as the reference game's server flies
        /// them (gravity and the fuse,
        /// down at the thrower's ground height). Off by default: the sandbox's
        /// own throws stop at a wall. On for runs that must match live
        /// (live smoke went off 2.3 m from where it
        /// was aimed, the sandbox's 8.7 m, short at walls).
        /// </summary>
        public bool ThrowsIgnoreWalls { get; set; }
    }

    /// <summary>A thrown item in the air or on the ground with its fuse running.</summary>
    public sealed class SimThrown
    {
        public uint Id;
        public required ItemSheet Spec;
        public required SimPlayer By;
        public Vector3 From, To;
        public float ThrownAt, LandAt, GoesOffAt;
    }

    /// <summary>A cloud (smoke, gas) or a laid mine.</summary>
    public sealed class SimArea
    {
        public uint Id;
        public required ItemSheet Spec;
        public required SimPlayer By;
        public Vector3 At;
        public float Yaw, Until, ArmedAt;
        public bool Mine;
    }

    public readonly List<SimThrown> Thrown = [];
    public readonly List<SimArea> Areas = [];
    private uint _nextObjectId = 50_000;
    public int Throws, Explosions, MinesLaid, MinesSetOff, Casualties;
    /// <summary>Downed or killed by a thrown frag (class "thrown", effect "blast"): the thrower itself, own side caught in it, and the other side [for the bench].</summary>
    public int FragCasualtiesSelf, FragCasualtiesOwn, FragCasualtiesEnemy;

    /// <summary>
    /// A structure: whose, where, how close a repairer stands, and the reference game's
    /// repair rule: one repairer takes <see cref="RepairS"/>, more go faster,
    /// never under <see cref="MinRepairS"/> (the level's TimeToRepairMs and
    /// MinTimeToRepairMs [data]). The sandbox breaks it at <see cref="BreakAt"/>
    /// (seconds into the match) in place of an enemy's charge.
    /// </summary>
    public sealed class StructureSpec
    {
        public int Id { get; set; }
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        public int Team { get; set; }
        public float Radius { get; set; } = 2.5f;
        public float RepairS { get; set; } = 30;
        public float MinRepairS { get; set; } = 10;
        public List<float> BreakAt { get; set; } = [];
    }

    public sealed class StructureState(StructureSpec spec)
    {
        public readonly StructureSpec Spec = spec;
        public float Integrity = 1, SentIntegrity = 1;
        public int Breaks, Repairs;
        public float RepairSeconds, BrokenSeconds;
    }

    public readonly List<StructureState> Structures = [];

    /// <summary>
    /// the reference game's downed state: a killing hit under
    /// <see cref="FinishDamage"/> downs instead of kills; the downed bleed out
    /// after <see cref="BleedS"/>; damage while down adds up to the same
    /// threshold and finishes them; a revive brings them back with
    /// <see cref="ReviveShare"/> of their health (the reference game: the medic's skill).
    /// </summary>
    public sealed class DownedRules
    {
        public float BleedS { get; set; } = 30;
        public float FinishDamage { get; set; } = 100;
        public float ReviveShare { get; set; } = 0.5f;
    }

    public int Revives, AllyHeals, Downs, BledOut;

    public readonly GearFile File;
    private readonly Dictionary<int, ItemSheet> _byId;
    /// <summary>Uses carried out, refused, and health given back, by item id.</summary>
    public readonly SortedDictionary<int, (int Used, int Refused, float Healed)> Tally = [];
    public int ChoicesSent, ChoicesAnswered;
    public readonly int[] LoadoutLives;

    public SandboxGear(string path)
    {
        File = Json.Decode<GearFile>(System.IO.File.ReadAllBytes(path));
        _byId = File.Items.ToDictionary(i => i.Id);
        if (File.Loadouts.Count == 0)
            throw new InvalidDataException($"{path}: no loadouts");
        LoadoutLives = new int[File.Loadouts.Count];
        Structures.AddRange(File.Structures.Select(s => new StructureState(s)));
    }

    /// <summary>The structures as objectives the brain is told about (Tool "repair", progress = integrity).</summary>
    public IEnumerable<PlaceGoal> StructureInfos() => Structures.Select(s => new InteractTargetGoal
    {
        Id = s.Spec.Id, Tool = "repair", X = s.Spec.X, Y = s.Spec.Y, Z = s.Spec.Z,
        Radius = s.Spec.Radius, OwnerTeam = s.Spec.Team, Progress = s.Integrity,
    });

    /// <summary>
    /// One tick of the structures: the scheduled breaks, and repairs by
    /// every living player of the team within reach holding use_item with a
    /// repair item. An objective event at each tenth and when whole.
    /// </summary>
    public void StepStructures(IReadOnlyList<SimPlayer> players, float now, uint useItemBit, List<EventRecord> events)
    {
        foreach (StructureState s in Structures)
        {
            StructureSpec spec = s.Spec;
            foreach (float at in spec.BreakAt)
            {
                if (at > now - Simulation.Dt && at <= now && s.Integrity > 0)
                {
                    s.Integrity = 0;
                    s.Breaks++;
                }
            }
            if (s.Integrity < 1)
            {
                s.BrokenSeconds += Simulation.Dt;
                int working = 0;
                foreach (SimPlayer p in players)
                {
                    if (p.Alive && p.Team == spec.Team && (p.Held & useItemBit) != 0 && now >= p.BusyUntil
                        && Vector2.Distance(p.Position, new Vector2(spec.X, spec.Y)) <= spec.Radius + 0.5f
                        && p.Gear.Any(g => g.Spec.Use == "structure" && g.Spec.Effects?.Contains("repair") == true))
                        working++;
                }
                if (working > 0)
                {
                    s.RepairSeconds += Simulation.Dt;
                    s.Integrity = MathF.Min(1f, s.Integrity + MathF.Min(working / spec.RepairS, 1f / spec.MinRepairS) * Simulation.Dt);
                    if (s.Integrity >= 1)
                        s.Repairs++;
                }
            }
            if (MathF.Floor(s.Integrity * 10) != MathF.Floor(s.SentIntegrity * 10) || (s.Integrity >= 1) != (s.SentIntegrity >= 1))
            {
                s.SentIntegrity = s.Integrity;
                events.Add(new EventRecord { Kind = EventKind.Objective, A = (uint)spec.Id, B = (uint)spec.Team, Value = s.Integrity });
            }
        }
    }

    public ItemSheet? Item(int id) => _byId.GetValueOrDefault(id);

    public ChoiceMessage Choice(SimPlayer p) => new() { Slot = p.Slot, Kind = "loadout", Options = File.Loadouts, Current = p.Loadout };

    /// <summary>A new life: the loadout's gear with full counts.</summary>
    public void Equip(SimPlayer p)
    {
        p.Gear.Clear();
        if (p.Kind != PlayerKind.Bot)
            return;
        int loadout = p.Loadout >= 0 && p.Loadout < File.Loadouts.Count ? p.Loadout : 0;
        LoadoutLives[loadout]++;
        p.Worn = loadout;
        foreach (int id in File.Loadouts[loadout].Items)
        {
            if (_byId.TryGetValue(id, out ItemSheet? spec) && spec.Use is not null)
                p.Gear.Add(new SimGear { Spec = spec, Left = spec.Count > 0 ? spec.Count : -1 });
        }
    }

    /// <summary>The cooldown bytes of AgentRecord: per gear item, tenths of a second to wait, 255 for none left.</summary>
    public static ulong Cooldowns(SimPlayer p, float now)
    {
        ulong bytes = 0;
        for (int i = 0; i < p.Gear.Count && i < 8; i++)
        {
            SimGear g = p.Gear[i];
            ulong b = g.Left == 0 ? 255UL : (ulong)Math.Clamp((int)MathF.Ceiling((g.ReadyAt - now) * 10f), 0, 254);
            bytes |= b << (8 * i);
        }
        return bytes;
    }

    /// <summary>
    /// A "use item" command. The sandbox's rules, as a game's would be: the
    /// item must be carried, have uses left and be off cooldown, and the
    /// hands must be free. Refusals are silent to the brain.
    /// </summary>
    public void Use(SimPlayer p, in CommandRecord command, float now, IReadOnlyList<SimPlayer> players, List<EventRecord> events, BotBrain.Maps.GridMap map)
    {
        ushort id = command.Id;
        int k = p.Gear.FindIndex(g => g.Spec.Id == id);
        if (!p.Alive || k < 0 || p.Gear[k].Left == 0 || now < p.Gear[k].ReadyAt || now < p.BusyUntil)
        {
            Count(command.Id, refused: true);
            return;
        }
        SimGear gear = p.Gear[k];
        ItemSheet spec = gear.Spec;
        bool done = false;
        if (spec.Use is "self" or "ally" && spec.Effects?.Contains("heal") == true && command.TargetEntity == p.Id)
        {
            // A heal given over its time, as the reference game's server does; a new heal replaces one still running.
            p.HealLeft = spec.HealShare * 100f;
            p.HealRate = p.HealLeft / MathF.Max(spec.EffectS, Simulation.Dt);
            p.HealItem = spec.Id;
            done = true;
        }
        else if (spec.Use == "aim_fire" && !float.IsFinite(command.X))
        {
            // Brought up; the held fire fires it (Launcher).
            p.LauncherId = spec.Id;
            p.LauncherRaisedAt = now;
            p.LauncherUntil = now + 6f;
            p.LauncherFired = false;
            Count(command.Id, refused: false);
            return;
        }
        else if (spec.Use == "throw" && float.IsFinite(command.X))
        {
            Throw(p, spec, new Vector3(command.X, command.Y, command.Z), now, map);
            done = true;
        }
        else if (spec.Use == "place" && float.IsFinite(command.X)
            && Vector2.Distance(p.Position, new Vector2(command.X, command.Y)) <= MathF.Max(1f, spec.ReachM) + 0.5f)
        {
            // At most so many down at once: a new one takes the oldest's place [wiki].
            List<SimArea> mine = [.. Areas.Where(a => a.Mine && a.By == p && a.Spec.Id == spec.Id)];
            if (spec.MaxPlaced > 0 && mine.Count >= spec.MaxPlaced)
                Areas.Remove(mine[0]);
            Areas.Add(new SimArea { Id = _nextObjectId++, Spec = spec, By = p, At = new Vector3(command.X, command.Y, command.Z), Yaw = p.Yaw,
                Until = float.PositiveInfinity, ArmedAt = now + 2f, Mine = true });
            MinesLaid++;
            done = true;
        }
        else if (spec.Use == "ally" && command.TargetEntity != p.Id)
        {
            // Another player: a teammate within the kit's reach, in sight (the reference game wants sight [wiki]).
            uint target = command.TargetEntity;
            SimPlayer? q = null;
            foreach (SimPlayer o in players)
                if (o.Id == target)
                    q = o;
            bool near = q is not null && q.Team == p.Team && Vector2.Distance(q.Position, p.Position) <= MathF.Max(1f, spec.ReachM) + 0.5f
                && map.LineOfSight(new Vector3(p.Position, p.Z + Simulation.Eye), new Vector3(q.Position, q.Z + (q.Downed ? 0.3f : 1.2f)));
            if (near && q!.Downed && spec.Effects?.Contains("revive") == true && File.Downed is { } rules)
            {
                q.Downed = false;
                q.Alive = true;
                q.Health = MathF.Max(1f, 100f * rules.ReviveShare);
                q.SinceDamage = 0;
                q.HealLeft = 0;
                q.BusyUntil = 0;
                events.Add(new EventRecord { Kind = EventKind.Revive, A = q.Id, B = p.Id });
                Revives++;
                done = true;
            }
            else if (near && q!.Alive && spec.Effects?.Contains("heal") == true)
            {
                q.HealLeft = spec.HealShare * 100f;
                q.HealRate = q.HealLeft / MathF.Max(spec.EffectS, Simulation.Dt);
                q.HealItem = spec.Id;
                AllyHeals++;
                done = true;
            }
        }
        if (!done)
        {
            Count(command.Id, refused: true);
            return;
        }
        if (gear.Left > 0)
            gear.Left--;
        gear.ReadyAt = now + spec.CooldownS;
        p.Gear[k] = gear;
        p.BusyUntil = now + spec.UseS;
        Count(command.Id, refused: false);
    }

    private BotBrain.Core.Rng _rng = new(0x5EEDF00DUL);
    public int RocketsFired;

    /// <summary>The first vehicle hull along a ray, shortening the reach (SandboxVehicles.HullAlong); null with no vehicles.</summary>
    public HullRay? HullAlong;
    public delegate SandboxVehicles.SimVehicle? HullRay(Vector3 from, Vector3 dir, ref float reach, SandboxVehicles.SimVehicle? own);
    /// <summary>Called for every blast that goes off, after the people are hurt: vehicles take theirs (SandboxVehicles.Blast).</summary>
    public Action<SimPlayer, ItemSheet, Vector3>? OnBlast;

    /// <summary>
    /// A raised launcher (item 5): held up until fired or put away; the
    /// held fire, once the raise is done (0.6 s [guess]), sends a rocket
    /// along the aim with a little scatter. It flies straight at the item's
    /// speed to the first wall or body and goes off there. True while it is
    /// up (the rifle does not fire meanwhile).
    /// </summary>
    public bool Launcher(SimPlayer p, float now, BotBrain.Maps.GridMap map, IReadOnlyList<SimPlayer> players, bool fire)
    {
        if (p.LauncherId < 0)
            return false;
        if (now > p.LauncherUntil)
        {
            p.LauncherId = -1;
            return false;
        }
        int k = p.Gear.FindIndex(g => g.Spec.Id == p.LauncherId);
        if (!fire || p.LauncherFired || now - p.LauncherRaisedAt < 0.6f || k < 0 || p.Gear[k].Left == 0 || now < p.Gear[k].ReadyAt)
            return true;
        SimGear gear = p.Gear[k];
        float yaw = p.Yaw + _rng.Gaussian() * 0.01f, pitch = p.Pitch + _rng.Gaussian() * 0.01f;
        Vector3 eye = new(p.Position, p.Z + Simulation.Eye);
        Vector3 dir = Vector3.Normalize(new Vector3(MathF.Cos(yaw) * MathF.Cos(pitch), MathF.Sin(yaw) * MathF.Cos(pitch), MathF.Sin(pitch)));
        float reach = map.Mesh is { } mesh ? mesh.Raycast(eye, dir, 150f) : map.Raycast(p.Position, Vector2.Normalize(new Vector2(dir.X, dir.Y)), 150f);
        // The ground stops it too (a grid map's raycast is flat).
        for (float s = 0.5f; s < reach; s += 0.5f)
        {
            Vector3 at = eye + dir * s;
            if (at.Z <= map.GroundAt(new Vector2(at.X, at.Y)))
            {
                reach = s;
                break;
            }
        }
        // A vehicle's hull stops it (not the firer's own).
        HullAlong?.Invoke(eye, dir, ref reach, p.Vehicle);
        // A body anywhere from its feet to its head.
        Vector2 flatDir = new(dir.X, dir.Y);
        float flatLen = flatDir.Length();
        foreach (SimPlayer q in players)
        {
            if (!q.Alive || q == p || flatLen < 1e-4f || SandboxVehicles.Enclosed(q))
                continue;
            float along = Vector2.Dot(q.Position - p.Position, flatDir / flatLen) / flatLen;
            if (along <= 0 || along >= reach)
                continue;
            Vector3 at = eye + dir * along;
            if (Vector2.DistanceSquared(new Vector2(at.X, at.Y), q.Position) < 0.5f * 0.5f && at.Z >= q.Z && at.Z <= q.Z + Simulation.TallOf(q))
                reach = along;
        }
        float speed = MathF.Max(gear.Spec.ProjectileMS, 10f);
        Thrown.Add(new SimThrown { Id = _nextObjectId++, Spec = gear.Spec, By = p, From = eye, To = eye + dir * reach,
            ThrownAt = now, LandAt = now + reach / speed, GoesOffAt = now + reach / speed });
        if (gear.Left > 0)
            gear.Left--;
        gear.ReadyAt = now + 3f;
        p.Gear[k] = gear;
        p.LauncherFired = true;
        p.LauncherUntil = now + 1f; // put away a moment after
        RocketsFired++;
        return true;
    }

    /// <summary>The farthest a throw goes on flat ground, within its fuse: the sandbox's physics (gravity 9.81).</summary>
    public static float Reach(ItemSheet spec)
    {
        float best = 0;
        for (int pitch = -10; pitch <= 60; pitch += 5)
        {
            float a = (pitch + spec.LoftDeg) * MathF.PI / 180f;
            float t = MathF.Max(0, 2 * spec.ThrowMS * MathF.Sin(a) / 9.81f);
            if (spec.FuseS > 0)
                t = MathF.Min(t, spec.FuseS);
            best = MathF.Max(best, spec.ThrowMS * MathF.Cos(a) * t);
        }
        return best;
    }

    /// <summary>
    /// A throw toward a point: as far as the hand can send it; a wall in
    /// the way stops it short (it drops back off the wall [guess]); it lands
    /// on the floor there and goes off when its fuse runs out.
    /// </summary>
    private void Throw(SimPlayer p, ItemSheet spec, Vector3 target, float now, BotBrain.Maps.GridMap map)
    {
        Vector3 hand = new(p.Position, p.Z + 1.5f);
        Vector2 flat = new Vector2(target.X, target.Y) - p.Position;
        float d = MathF.Min(flat.Length(), Reach(spec));
        Vector2 dir = flat.LengthSquared() > 1e-4f ? Vector2.Normalize(flat) : new Vector2(MathF.Cos(p.Yaw), MathF.Sin(p.Yaw));
        Vector2 land = p.Position + dir * d;
        float landZ = map.GroundAt(land);
        if (!File.ThrowsIgnoreWalls && !map.LineOfSight(hand, new Vector3(land, landZ + 0.5f)))
        {
            float lo = 0, hi = d;
            for (int i = 0; i < 8; i++)
            {
                float mid = (lo + hi) / 2;
                Vector2 at = p.Position + dir * mid;
                if (map.LineOfSight(hand, new Vector3(at, map.GroundAt(at) + 0.5f)))
                    lo = mid;
                else
                    hi = mid;
            }
            land = p.Position + dir * (lo * 0.85f);
            landZ = map.GroundAt(land);
        }
        if (map.SnapToFloor(new Vector3(land, landZ + 0.5f), out Vector3 floor))
            (land, landZ) = (new Vector2(floor.X, floor.Y), floor.Z);
        float flight = d / MathF.Max(1f, spec.ThrowMS * MathF.Cos(spec.LoftDeg * MathF.PI / 180f));
        Thrown.Add(new SimThrown
        {
            Id = _nextObjectId++, Spec = spec, By = p, From = hand, To = new Vector3(land, landZ),
            ThrownAt = now, LandAt = now + MathF.Min(flight, MathF.Max(spec.FuseS, 0.1f)), GoesOffAt = now + MathF.Max(spec.FuseS, 0.1f),
        });
        Throws++;
    }

    /// <summary>
    /// One tick of what was thrown and laid: fuses that run out (a blast
    /// hurts whoever it reaches in the open, a teammate at the friendly-fire
    /// share; smoke and gas become clouds; a flash just goes off, and the
    /// brain blinds whoever saw it), gas hurting those inside, mines an enemy
    /// walks into. An explosion event (A thrower, C item) for each.
    /// </summary>
    public void StepThrown(IReadOnlyList<SimPlayer> players, float now, BotBrain.Maps.GridMap map, List<EventRecord> events, Action<SimPlayer, SimPlayer, float> hurt)
    {
        for (int i = Thrown.Count - 1; i >= 0; i--)
        {
            SimThrown t = Thrown[i];
            if (now < t.GoesOffAt)
                continue;
            Thrown.RemoveAt(i);
            ItemSheet spec = t.Spec;
            List<string> fx = spec.Effects ?? [];
            if (fx.Contains("smoke") || fx.Contains("gas"))
                Areas.Add(new SimArea { Id = _nextObjectId++, Spec = spec, By = t.By, At = t.To, Until = now + MathF.Max(spec.EffectS, 1f) });
            if (fx.Contains("blast"))
            {
                Blast(t.By, spec, t.To, players, map, hurt, frontYaw: null);
                OnBlast?.Invoke(t.By, spec, t.To);
            }
            Explosions++;
            events.Add(new EventRecord { Kind = EventKind.Explosion, A = t.By.Id, C = (uint)spec.Id, X = t.To.X, Y = t.To.Y, Z = t.To.Z,
                Value = MathF.Max(spec.BlastM, spec.AreaM) });
        }
        for (int i = Areas.Count - 1; i >= 0; i--)
        {
            SimArea a = Areas[i];
            if (now >= a.Until)
            {
                Areas.RemoveAt(i);
                continue;
            }
            if (!a.Mine && a.Spec.Effects?.Contains("gas") == true && File.Damage.TryGetValue(a.Spec.Id.ToString(), out float perSecond))
            {
                foreach (SimPlayer q in players)
                    if (q.Alive && Vector2.Distance(q.Position, new Vector2(a.At.X, a.At.Y)) < a.Spec.AreaM)
                        hurt(q, a.By, perSecond * Simulation.Dt * (q.Team == a.By.Team && q != a.By ? File.FriendlyFire : 1f));
                continue;
            }
            if (!a.Mine || now < a.ArmedAt || !File.TriggerM.TryGetValue(a.Spec.Id.ToString(), out float trigger))
                continue;
            Vector2 facing = new(MathF.Cos(a.Yaw), MathF.Sin(a.Yaw));
            foreach (SimPlayer q in players)
            {
                Vector2 to = q.Position - new Vector2(a.At.X, a.At.Y);
                float d = to.Length();
                if (!q.Alive || q.Team == a.By.Team || d > trigger || d > 0.5f && Vector2.Dot(to / d, facing) < 0.5f)
                    continue;
                Areas.RemoveAt(i);
                Blast(a.By, a.Spec, a.At, players, map, hurt, frontYaw: a.Yaw);
                MinesSetOff++;
                events.Add(new EventRecord { Kind = EventKind.Explosion, A = a.By.Id, C = (uint)a.Spec.Id, X = a.At.X, Y = a.At.Y, Z = a.At.Z, Value = a.Spec.BlastM });
                break;
            }
        }
    }

    /// <summary>A blast: full damage at the middle, half at the half radius, none at the edge (the reference game's falloff as the server models it [guess]); walls shelter; a mine's only forward.</summary>
    private void Blast(SimPlayer by, ItemSheet spec, Vector3 at, IReadOnlyList<SimPlayer> players, BotBrain.Maps.GridMap map, Action<SimPlayer, SimPlayer, float> hurt, float? frontYaw)
    {
        if (!File.Damage.TryGetValue(spec.Id.ToString(), out float damage) || spec.BlastM <= 0)
            return;
        Vector3 middle = at + new Vector3(0, 0, 0.3f);
        foreach (SimPlayer q in players)
        {
            if (!q.Alive || SandboxVehicles.Enclosed(q))
                continue;
            Vector3 chest = new(q.Position, q.Z + 1.2f);
            float d = Vector3.Distance(middle, chest);
            if (d >= spec.BlastM || !map.LineOfSight(middle, chest))
                continue;
            if (frontYaw is { } yaw && Vector2.Dot(Vector2.Normalize(q.Position - new Vector2(at.X, at.Y) + new Vector2(1e-4f, 0)), new Vector2(MathF.Cos(yaw), MathF.Sin(yaw))) < 0)
                continue;
            float half = MathF.Min(spec.BlastHalfM > 0 ? spec.BlastHalfM : spec.BlastM / 2, spec.BlastM);
            float share = d <= half ? 1 - 0.5f * d / MathF.Max(half, 1e-3f) : 0.5f * (spec.BlastM - d) / MathF.Max(spec.BlastM - half, 1e-3f);
            float amount = damage * share * (q.Team == by.Team && q != by ? File.FriendlyFire : 1f);
            if (amount <= 0)
                continue;
            if (amount >= q.Health)
            {
                Casualties++;
                if (spec.Class == "thrown" && HasBlast(spec))
                {
                    if (q == by)
                        FragCasualtiesSelf++;
                    else if (q.Team == by.Team)
                        FragCasualtiesOwn++;
                    else
                        FragCasualtiesEnemy++;
                }
            }
            hurt(q, by, amount);
        }
    }

    private static bool HasBlast(ItemSheet spec) => spec.Effects?.Contains("blast") == true;

    /// <summary>What was thrown and laid, as entities the brain is told about: projectiles in flight, clouds and mines on the ground.</summary>
    public void FillEntities(ObserveFrame frame, float now)
    {
        void Add(EntityRecord e)
        {
            if (frame.EntityCount == frame.Entities.Length)
                Array.Resize(ref frame.Entities, frame.EntityCount * 2);
            frame.Entities[frame.EntityCount++] = e;
        }
        foreach (SimThrown t in Thrown)
        {
            float k = t.LandAt > t.ThrownAt ? Math.Clamp((now - t.ThrownAt) / (t.LandAt - t.ThrownAt), 0f, 1f) : 1f;
            Vector3 at = Vector3.Lerp(t.From, t.To, k);
            Add(new EntityRecord { Id = t.Id, Kind = EntityKind.Projectile, Team = t.By.Team, Flags = EntityFlags.Alive, X = at.X, Y = at.Y, Z = at.Z,
                HeldItem = (ushort)t.Spec.Id, Parent = t.By.Id, Health = 255 });
        }
        foreach (SimArea a in Areas)
            Add(new EntityRecord { Id = a.Id, Kind = EntityKind.Deployable, Team = a.By.Team, Flags = EntityFlags.Alive, X = a.At.X, Y = a.At.Y, Z = a.At.Z,
                Yaw = a.Yaw, HeldItem = (ushort)a.Spec.Id, Parent = a.By.Id, Health = 255 });
    }

    /// <summary>A running heal's share for this tick, up to full health.</summary>
    public void StepHeal(SimPlayer p)
    {
        if (p.HealLeft <= 0)
            return;
        float given = MathF.Min(MathF.Min(p.HealLeft, p.HealRate * Simulation.Dt), 100f - p.Health);
        p.Health += given;
        p.HealLeft -= given;
        if (given > 0)
        {
            (int used, int refused, float healed) = Tally.GetValueOrDefault(p.HealItem);
            Tally[p.HealItem] = (used, refused, healed + given);
        }
        if (p.Health >= 100f)
            p.HealLeft = 0;
    }

    private void Count(int id, bool refused)
    {
        (int used, int refusedCount, float healed) = Tally.GetValueOrDefault(id);
        Tally[id] = refused ? (used, refusedCount + 1, healed) : (used + 1, refusedCount, healed);
    }

    public string Summary(float botMinutes)
    {
        StringBuilder s = new();
        s.Append($"  gear       loadouts {string.Join(", ", File.Loadouts.Select((l, i) => $"{l.Label ?? i.ToString()} {LoadoutLives[i]}"))} (lives); "
            + $"{ChoicesAnswered} of {ChoicesSent} choices answered"
            + (File.Downed is not null ? $"; {Downs} downed, {Revives} revived, {BledOut} bled out; {AllyHeals} teammates healed" : "")
            + (Throws + MinesLaid + RocketsFired > 0 ? $"\n             rockets {RocketsFired}, thrown {Throws}, went off {Explosions}, mines laid {MinesLaid}, set off {MinesSetOff}; {Casualties} downed or killed by them"
                + (FragCasualtiesSelf + FragCasualtiesOwn + FragCasualtiesEnemy > 0
                    ? $" (frags: {FragCasualtiesSelf} self, {FragCasualtiesOwn} own side, {FragCasualtiesEnemy} enemy)" : "") : "")
            + (Structures.Count > 0 ? $"\n             structures: {string.Join(", ", Structures.Select(st => $"{st.Spec.Id} broke {st.Breaks}x, repaired {st.Repairs}x, broken {st.BrokenSeconds:F0} s, worked on {st.RepairSeconds:F0} s"))}" : ""));
        foreach ((int id, (int used, int refused, float healed)) in Tally)
        {
            string name = File.Names.GetValueOrDefault(id.ToString()) ?? $"item {id}";
            s.Append($"\n             {name}: {used} used ({used / MathF.Max(botMinutes, 1e-3f):F2} per bot-minute), {refused} refused"
                + (healed > 0 ? $", {healed:F0} health given back" : ""));
        }
        return s.ToString();
    }
}

/// <summary>One item a sandbox player carries this life.</summary>
internal struct SimGear
{
    public ItemSheet Spec;
    public int Left;
    public float ReadyAt;
}
