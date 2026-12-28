using System.Diagnostics;
using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>Player metadata reported by the body (M5): display name and stable account id for non-bot players.</summary>
public readonly record struct PlayerIdentity(uint Entity, string Name, string AccountId, int? Team);

/// <summary>
/// One live match. Everything the brain knows and decides about it happens
/// here, on the thread that delivers its OBSERVE frames.
/// </summary>
public sealed partial class World : BrainPart
{
    public int Id => Ctx.Id;
    public new BrainStats Stats => Ctx.Stats;
    public string TuningHash => Ctx.TuningHash;
    /// <summary>The newest agent fault, for the host's log; see <see cref="BrainStats.Faults"/>.</summary>
    public string? LastFault => Ctx.LastFault;
    public string RulerReport => Ctx.RulerReport;
    public void SetNavBarriers(NavBarriersMessage message) => Nav.SetNavBarriers(message);
    public bool HasLoadoutRules => Mind.HasLoadoutRules;
    /// <summary>What the body would have chosen by a menu: see <see cref="ShooterModule.OnChoice"/>.</summary>
    public ChoiceReply? OnChoice(ChoiceMessage choice) => Shooter.OnChoice(choice);
    public bool FriendlyFireOn => Ctx.FriendlyFire;
    public string? SiteReport => Shooter.SiteReport;
    public LoadoutUpdateMessage? OnLoadoutState(LoadoutStateMessage state) => Mind.OnLoadoutState(state);
    public int PendingChoiceCount => Mind.PendingChoiceCount;
    public bool TryDequeueChoiceReply(out ChoiceReply reply) => Mind.TryDequeueChoiceReply(out reply);
    public int AgentCount => _agents.Count;
    internal int EntityCount => Ctx.EntityCount;
    internal IReadOnlyList<Agent> Agents => _agents;
    internal double Now => _now;
    internal TuningProfile Tuning => _tuning;
    internal bool HasJumpBit => Ctx.BitJump != 0;
    internal bool HasCrouchBit => Ctx.BitCrouch != 0;
    internal bool HasProneBit => Ctx.BitProne != 0;
    internal bool HasSwapWeaponBit => Ctx.BitSwapWeapon != 0;
    internal float MaxTurnRate => Ctx.MaxTurn;
    internal EntityStore Entities => Ctx.EntityStore;
    internal HumanMotor Motor => Ctx.Motor;
    internal SocialSystem Social => Mind.Social;
    internal RosterStore? Roster => Ctx.Roster;
    internal IReadOnlySet<string> ActiveAccounts => Ctx.ActiveAccounts;
    internal bool CanBrainSeatLeave => Ctx.CanBrainSeatLeave;
    internal bool CanStaggerJoins => Ctx.CanStaggerJoins;
    public IReadOnlyDictionary<uint, PlayerIdentity> Players => Ctx.Players;
    public bool TryGetPlayer(uint entityId, out PlayerIdentity player) => Ctx.Players.TryGetValue(entityId, out player);

    public void SetPlayers(PlayersMessage message)
    {
        foreach (PlayerInfo p in message.Players)
        {
            if (p.Entity == 0)
                continue;
            string name = (p.Name ?? "").Trim();
            string accountId = (p.AccountId ?? "").Trim();
            PlayerIdentity identity = new(p.Entity, name, accountId, p.Team);
            if (Ctx.Players.TryGetValue(p.Entity, out PlayerIdentity existing) && existing == identity)
                continue;
            Ctx.Players[p.Entity] = identity;
            Ctx.RecordPlayer(identity);
            if (Ctx.Roster is not null && !string.IsNullOrEmpty(identity.AccountId))
                Mind.SeedPersistedRelationsForTarget(p.Entity, identity.AccountId);
        }
    }

    private readonly Candidate[] _candidates = new Candidate[32];

    /// <summary>A match on ground the game tells of in full (<see cref="SpaceSpec.Course"/>, <see cref="SpaceSpec.Track"/>), with no map package.</summary>
    public World(int id, Manifest manifest, BrainOptions options)
        : this(id, manifest, CourseIntake.Of(manifest.Space)?.Ground ?? TrackIntake.Of(manifest.Space)?.Ground ?? throw new ArgumentException("the game tells of no course and no track: it needs a map package"), options)
    {
    }

    public World(int id, Manifest manifest, GridMap map, BrainOptions options)
        : base(new BrainParts(new WorldContext(id, manifest, map, options)))
    {
        ControlContract? mode = Ctx.Controls.Contract(ControlMode.FootShooter);
        (Ctx.Mind, Ctx.Ground) = (Mind, Nav);
        Mind.LoadoutRules = manifest.Progression;
        // Parties (SocialGroupSystem.cs): their own seeded stream, in
        // the _roleRng pattern (ShooterModule.Objectives.cs) — a seed seats the
        // same parties however the match plays out.
        Ctx.PartyRng = new Rng(Ctx.Options.Seed * 0x9E3779B97F4A7C15UL + 0x0AA7E5UL);
        Ctx.CampLeft = Shooter.RememberGoodCamp; // a camp that survived a fight went well (MindSystem.Memory.cs)
        Shooter.ReadGear();
        Vehicles.ReadVehicles(manifest, mode); // guns and seats (VehicleRacingModule.Guns.cs)
        Shooter.ReadAbilities(manifest, KitIntake.Of(manifest).Abilities); // leaders' orders, tags and strikes (ShooterModule.Leaders.cs)
        Callouts.InitCallouts(manifest);
        StartRecording(manifest);
        Nav.InitBarriers(manifest.Space.Barriers);
        Nav.InitPlayAreas(manifest.Space.PlayAreas); // each side's own ground (NavigationSystem.PlayAreas.cs)
        Nav.InitTraversal(mode?.Move ?? new MoveSpec()); // ladders, vaults, swimming, the canopy (NavigationSystem.Traversal.cs)
        Nav.InitMoves(mode); // the game's own jumps, hooks and dashes (NavigationSystem.Moves.cs)
        Ctx.Modules = [.. new IGenreModule[] { Vehicles, Flight, Shooter }.Where(m => m.Matches(manifest)), .. Ctx.OtherModules];
        if (Array.IndexOf(Ctx.Modules, Shooter) >= 0)
            Mind.JobFor = Shooter.JobFor; // the jobs a shooter has (ShooterModule.Roles.cs): in any other game a player has its motive alone
        foreach (ControlContract c in manifest.Controls) // one the host brought goes before the brain's own
            Ctx.ModuleOfMode[c.ModeId] = Array.FindLast(Ctx.Modules, m => m.OwnsControlMode(c.ModeId, c));
    }

    /// <summary>Seats a new persona in a slot and returns it.</summary>
    public Persona AddAgent(int slot, int team) => AddAgent(slot, team, null);

    public Persona AddAgent(int slot, int team, RosterEntry? regular)
    {
        if (regular is null && Ctx.Roster is not null)
        {
            List<RosterEntry> picked = Ctx.Roster.SelectRegulars(1, Ctx.ActiveAccounts, Ctx.Options.Seed ^ ((ulong)slot * 7919UL + 17));
            if (picked.Count > 0)
                regular = picked[0];
        }

        bool unified = _tuning.Individuality.UnifiedProfile;
        Persona persona;
        if (regular is not null)
        {
            persona = Persona.Generate(regular.Seed, _tuning.Archetypes, unified)
                .WithName(Ctx.UsedNames.Contains(regular.Name) ? Persona.GenerateUniqueName(regular.Seed, Ctx.UsedNames) : regular.Name)
                .WithSkillOffset(regular.SkillOffset);
            Ctx.ActiveAccounts.Add(regular.AccountId);
        }
        else
        {
            persona = Persona.Generate(Ctx.Options.Seed * 1000003UL + (ulong)slot * 7919UL + 17, _tuning.Archetypes, unified);
            if (Ctx.UsedNames.Contains(persona.Name))
                persona = persona.WithName(Persona.GenerateUniqueName(persona.Seed, Ctx.UsedNames));
        }
        Ctx.UsedNames.Add(persona.Name);
        if (!Ctx.Options.DecisionSkill)
            persona = persona.WithoutDecisionSkill();
        Agent agent = new(slot, (byte)team, persona)
        {
            Self = Mind,
            Social = { AccountId = regular?.AccountId ?? BotIds.BotAccountId(persona.Seed), CliqueId = regular?.CliqueId },
        };
        agent.Combat.CoverDrive = Math.Clamp(_tuning.Archetypes.CoverDriveBase + 0.5f * PersonaHash.Float(persona.Seed, "cover_drive", 0f, 1f)
            + 0.9f * (0.5f - persona.Nerve) - 0.3f * persona.Boldness, 0.05f, 0.95f);
        if (persona.Cast == CastKind.Holder || persona.Archetype == PlayArchetype.Camper)
            agent.Combat.CoverDrive = MathF.Max(agent.Combat.CoverDrive, persona.Cast == CastKind.Holder ? 0.78f : 0.72f);
        else if (persona.Cast == CastKind.Rusher || persona.Archetype == PlayArchetype.Rusher)
            agent.Combat.CoverDrive = MathF.Min(agent.Combat.CoverDrive, persona.Archetype == PlayArchetype.Rusher ? 0.15f : 0.2f);
        else if (persona.Archetype == PlayArchetype.Duelist)
            agent.Combat.CoverDrive = Math.Clamp(agent.Combat.CoverDrive, 0.35f, 0.65f);
        // Parties and lone wolves (SocialGroupSystem.cs): persistent cliques map directly to confirmed parties.
        if (regular is { CliqueId: int cid })
            Mind.AssignCliqueParty(agent, cid, regular.ClanTag);
        else if (regular is not null)
            agent.Social.LoneWolf = agent.P.Obedience < _tuning.Social.LoneWolfObedience;
        else
            Mind.DrawParty(agent);
        if (slot >= Ctx.AgentBySlot.Length)
            Array.Resize(ref Ctx.AgentBySlot, Math.Max(slot + 1, Ctx.AgentBySlot.Length * 2));
        Ctx.AgentBySlot[slot] = agent;
        _agents.Add(agent);
        agent.ModuleStates = [.. Ctx.Modules.Select(m => m.CreateAgentState(agent))];
        Shooter.AssignSquad(agent);
        Mind.SeedFavorites(agent, regular?.MapFavorites); // places it liked here before (MindSystem.Chemistry.cs)
        Mind.SeatIndividuality(agent); // the individuality layers (MindSystem.Session.cs): tonight, this match's agenda, hands, the map
        Mind.RecordAgent(agent);
        return persona;
    }

    /// <summary>
    /// The body took a bot out (a person needed its seat, or the match is
    /// shrinking): forget it. Its slot is not reused by the body.
    /// </summary>
    public void RemoveAgent(int slot)
    {
        Agent? agent = slot >= 0 && slot < Ctx.AgentBySlot.Length ? Ctx.AgentBySlot[slot] : null;
        if (agent is null)
            return;
        Ctx.EndCamp(agent);
        Mind.ArchiveLeavingAgent(agent);
        if (!string.IsNullOrEmpty(agent.Social.AccountId))
            Ctx.ActiveAccounts.Remove(agent.Social.AccountId);
        Ctx.UsedNames.Remove(agent.P.Name);
        Ctx.AgentBySlot[slot] = null;
        _agents.Remove(agent);
        foreach (Squad squad in _squads)
            squad.Members.Remove(agent);
        // Parties: the seat leaves its party, and a party that
        // has fallen below two members stops being one — its last member
        // goes back to being a solo.
        if (agent.Social.Party >= 0)
        {
            Party? party = Ctx.Parties.Find(p => p.Id == agent.Social.Party);
            if (party is not null)
            {
                party.Members.Remove(agent);
                party.CurrentLead = null; // looked for again when next asked
                if (party.Members.Count < 2)
                {
                    party.Closed = true;
                    foreach (Agent m in party.Members)
                    {
                        m.Social.Party = -1;
                        m.Social.ClanTag = null;
                        m.Social.ClanStack = false;
                    }
                }
            }
            agent.Social.Party = -1;
        }
        agent.Social.ClanTag = null;
        // Agents are found from entities by their place in the list, which has just shifted.
        Array.Fill(_agentOfEntity, -1, 0, Ctx.EntityCount);
        for (int i = 0; i < _agents.Count; i++)
        {
            if (_agents[i].EntityIndex >= 0)
                _agentOfEntity[_agents[i].EntityIndex] = i;
        }
        Stats.AgentsLeft++;
    }

    internal bool TryDequeueBrainLeave(out int slot, out string reason)
    {
        while (Ctx.PendingBrainLeaves.TryDequeue(out (int Slot, string Reason) item))
        {
            if (item.Slot >= 0 && item.Slot < Ctx.AgentBySlot.Length && Ctx.AgentBySlot[item.Slot] is not null)
            {
                slot = item.Slot;
                reason = item.Reason;
                return true;
            }
        }
        slot = -1;
        reason = "";
        return false;
    }

    /// <summary>
    /// Picks which bot on <paramref name="team"/> should yield when a human takes a seat:
    /// dead solo → living solo → dead party mate → living party mate, avoiding breaking parties.
    /// </summary>
    public int PickYieldSlot(int team)
    {
        Agent? best = null;
        int bestRank = int.MaxValue;
        foreach (Agent a in _agents)
        {
            if (a.Team != team)
                continue;
            int rank = ((a.Social.Party >= 0 ? 2 : 0) + (a.Alive ? 1 : 0));
            if (rank < bestRank || (rank == bestRank && a.Slot > best!.Slot))
            {
                bestRank = rank;
                best = a;
            }
        }
        return best?.Slot ?? -1;
    }

    /// <summary>Runs one tick: takes in ground truth, updates every agent, and fills the controls to send back.</summary>
    public void Tick(ObserveFrame frame, ActFrame act)
    {
        long t0 = Stopwatch.GetTimestamp();
        Stats.TickStarts();
        double gc0 = ProcessStalls.GcPauseMs;
        double jit0 = ProcessStalls.JitMs;
        long faults0 = ProcessStalls.MajorFaults();
        double now = frame.TimeMs / 1000.0;
        float dt = Ctx.Started ? (float)Math.Clamp(now - _now, 0.001, 0.25) : 1f / Ctx.TickHz;
        Ctx.TickBefore = Ctx.Started ? _tick : frame.Tick - 1;
        if (!Ctx.Started)
            Ctx.StartedAt = now;
        Ctx.Started = true;
        _now = now;
        Ctx.TickDt = dt;
        _tick = frame.Tick;
        Ctx.PathBudget = Ctx.Options.MaxPathRequestsPerTick;
        Shooter.FlowRebuildsThisTick = 0;
        long raysBefore = _map.RaysCast + (_map.Mesh?.RaysCast ?? 0);

        Ingest(frame);
        if (Ctx.Phase != MatchPhase.Live)
        {
            long tSuspend = Stopwatch.GetTimestamp();
            act.Tick = frame.Tick;
            act.Count = 0;
            act.CommandCount = 0;
            foreach (Agent a in _agents)
            {
                if (a.EntityIndex < 0 || a.Motor.SentNeutral)
                    continue;
                a.Motor.Sent = new ActRecord { Slot = (ushort)a.Slot, FromTick = frame.Tick };
                act.Add(a.Motor.Sent);
                a.Motor.SentNeutral = true;
            }
            long tRec = Stopwatch.GetTimestamp();
            Stats.Turn(TickPart.CalloutRecord);
            RecordFrame(frame);
            RecordThoughts();
            Stats.RecordMs += Stopwatch.GetElapsedTime(tRec).TotalMilliseconds;
            Stats.AddTick(
                Stopwatch.GetElapsedTime(t0, tSuspend).TotalMilliseconds,
                0, 0,
                Stopwatch.GetElapsedTime(tSuspend, tRec).TotalMilliseconds,
                ProcessStalls.GcPauseMs - gc0,
                faults0 < 0 ? -1 : ProcessStalls.MajorFaults() - faults0,
                ProcessStalls.JitMs - jit0);
            Stats.TickEnds();
            return;
        }
        Stats.Turn(TickPart.Navigation);
        Nav.TakeNewWays(); // after a structure fell or shut (NavigationSystem.Barriers.cs)
        Stats.Turn(TickPart.Modules);
        if (Ctx.Due((uint)Ctx.TickHz))
        {
            if (Ctx.LeadershipActive)
                Shooter.UpdateLeaders();
            Stats.Turn(TickPart.Mind);
            Mind.Teams.Update(); // what each side wants, and who goes (TeamPlanner.cs)
            Stats.Turn(TickPart.Modules);
            Shooter.UpdateSquads();
            Shooter.UpdateContacts();
            Shooter.UpdateLending(); // spare defenders to where they are short (ShooterModule.Lending.cs)
            Shooter.UpdateFlow();
            Shooter.UpdateSmokePushCues();
            Shooter.ConsiderWavePush();
            Shooter.SweepSensors(); // passive gear (ShooterModule.Gear.Passive.cs)
            Ctx.UpdateRulers(); // how long people live and how many they are (WorldContext.Rulers.cs)
            Shooter.UpdateRace(); // who is in front (ShooterModule.Race.cs)
            Stats.Turn(TickPart.Mind);
            Mind.RefreshParties(); // who leads, who does what (SocialGroupSystem.cs)
            Mind.UpdateScoreboard(); // the late-match collapse (MindSystem.Agendas.cs)
        }
        if (Ctx.Due(15))
        {
            Stats.Turn(TickPart.Perception);
            UpdateFidelity();
            Stats.Turn(TickPart.Mind);
            Mind.SnapshotPositions(); // where everyone stood, for the startle (MindSystem.Tells.cs)
        }
        long t1 = Stopwatch.GetTimestamp();

        Stats.Turn(TickPart.Perception);
        Senses.RunTick();
        Stats.Turn(TickPart.CalloutRecord);
        Callouts.UpdateCallouts();
        Stats.Turn(TickPart.Modules);
        long t2 = Stopwatch.GetTimestamp();

        foreach (Agent a in _agents)
        {
            if (a.Alive && (a.NeedsDecision || Ctx.Due(8, (uint)a.Slot * 3)) && !Nav.InTransit(a))
            {
                try
                {
                    Decide(a);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    Ctx.Fault(a, "decide", e);
                    Stats.Turn(TickPart.Modules);
                }
            }
        }
        long t3 = Stopwatch.GetTimestamp();

        act.Tick = frame.Tick;
        act.Count = 0;
        act.CommandCount = 0;
        foreach (Agent a in _agents)
        {
            if (a.EntityIndex < 0)
                continue;
            // Downed (ShooterModule.Gear.cs): a short think, then give up or wait. Only for a game with give_up.
            if (!a.Alive && Ctx.BitGiveUp != 0 && (_entities[a.EntityIndex].Flags & EntityFlags.Downed) != 0)
            {
                Shooter.DownedThink(a, act);
                continue;
            }
            if (!a.Alive)
            {
                if (!a.Motor.SentNeutral)
                {
                    a.Motor.Sent = new ActRecord { Slot = (ushort)a.Slot, FromTick = frame.Tick };
                    act.Add(a.Motor.Sent);
                    a.Motor.SentNeutral = true;
                }
                continue;
            }
            uint period = a.Tier == Tier.Full ? 1u : 3u;
            if (!Ctx.Due(period, (uint)a.Slot))
                continue;
            if (a.Tier == Tier.Full)
                Stats.FullAgentTicks++;
            else
                Stats.ReducedAgentTicks++;
            float step = Ctx.Beat(period);
            Stats.GoalTicks[(int)a.Goal]++;
            ref EntityRecord body = ref _entities[a.EntityIndex];
            if (body.Vx * body.Vx + body.Vy * body.Vy < 0.04f)
                Stats.GoalStill[(int)a.Goal]++;
            try
            {
                Ctx.StepS = step;
                Ctx.Out = act;
                a.Intent = default;
                a.Perception.WatchingHotLane = false;
                ActRecord record = new() { Slot = (ushort)a.Slot, FromTick = frame.Tick };
                IGenreModule owner = OwnerOf(a), does = a.Doing.OverrideControlMode ? ModuleCalled(a.Doing.ModuleId) ?? owner : owner;
                does.Execute(Ctx, a, a.Mind, a.Hands, does.Id == a.Doing.ModuleId ? a.Doing : default, ref record);
                a.Motor.Sent = record;
                act.Add(record);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Ctx.Fault(a, "skill", e);
                Stats.Turn(TickPart.Modules);
            }
        }
        if (Ctx.LeadershipActive)
            Shooter.EmitLeadCommands(act);
        Stats.Turn(TickPart.CalloutRecord);
        Callouts.EmitCalloutCommands(act);
        long t4 = Stopwatch.GetTimestamp();
        RecordFrame(frame);
        RecordThoughts();
        Nav.RecordTraversal();
        Stats.RecordMs += Stopwatch.GetElapsedTime(t4).TotalMilliseconds;

        Stats.Rays += _map.RaysCast + (_map.Mesh?.RaysCast ?? 0) - raysBefore;
        Stats.AddTick(
            Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds,
            Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds,
            Stopwatch.GetElapsedTime(t2, t3).TotalMilliseconds,
            Stopwatch.GetElapsedTime(t3, t4).TotalMilliseconds,
            ProcessStalls.GcPauseMs - gc0,
            faults0 < 0 ? -1 : ProcessStalls.MajorFaults() - faults0,
            ProcessStalls.JitMs - jit0);
        Stats.TickEnds();
    }

    /// <summary>The module of that name, if it is part of this match.</summary>
    private IGenreModule? ModuleCalled(string id)
    {
        foreach (IGenreModule m in Ctx.Modules)
            if (m.Id == id)
                return m;
        return null;
    }

    /// <summary>The module that has an agent's hands: the one whose control mode it is in. A mode nobody plays is a seat to sit in.</summary>
    private IGenreModule OwnerOf(Agent a) => Ctx.ModuleOfMode[a.ModeId] ?? Vehicles;

    /// <summary>
    /// One agent's decision: its mind catches up with the time that has passed, every kind of game being played says what it
    /// could do, and one of those it does until the next.
    /// </summary>
    internal void Decide(Agent a)
    {
        a.NeedsDecision = false;
        if (a.EntityIndex < 0)
            return;
        // The trace the live inspector shows (World.Recording.cs, block 15): when this decision was taken, which rule
        // settled it, and, when the options were weighed, every option's score.
        a.Trace.DecidedAt = _now;
        a.Trace.ScoreCount = 0;
        a.Trace.Why = "";
        TickPart was = Stats.Turn(TickPart.Mind);
        Mind.MoodExpire(a); // an expiry only ends what an event began
        Mind.RelateDecay(a); // edges fade with time apart, on this cadence, never per tick
        // The quiet clock is checked whatever a bot is doing, so long quiet holds and campers get bored too; the SPEND
        // still needs the next roam pick (ShooterModule.Roaming.cs).
        Mind.MoodBoredom(a, PositionOf(a.EntityIndex));
        Stats.Turn(was);
        CandidateBuffer candidates = new(_candidates);
        foreach (IGenreModule m in Ctx.Modules)
            m.Propose(Ctx, a, a.Mind, a.Hands, ref candidates);
        a.Doing = Arbiter.Pick(candidates.All, OwnerOf(a).Id, a.Doing);
    }

    private void Ingest(ObserveFrame frame)
    {
        Ctx.EntityStore.IngestEntities(frame, _now);
        Ctx.TakePools(frame);
        Ctx.Course?.Follow(Ctx);
        Ctx.EntityStore.EvictIfDue(this, _tick, _now, _tuning.Social.EntityEvictInterval, _tuning.Social.EntityEvictSeconds);
        Vehicles.IngestVehicles();
        Vehicles.UpdateCourse(); // who is where in a race (VehicleRacingModule.Racing.cs)
        if (Ctx.VehiclesActive)
            Shooter.SpotVehicles(); // which enemy vehicles each side has in view (ShooterModule.Armour.cs)

        for (int i = 0; i < frame.AgentCount; i++)
        {
            ref AgentRecord record = ref frame.Agents[i];
            Agent? agent = record.Slot < Ctx.AgentBySlot.Length ? Ctx.AgentBySlot[record.Slot] : null;
            if (agent is null || !_entityIndex.TryGetValue(record.Entity, out int index))
                continue;
            if (agent.EntityIndex != index)
            {
                if (agent.EntityIndex >= 0)
                    _agentOfEntity[agent.EntityIndex] = -1;
                agent.EntityIndex = index;
                agent.EntityId = record.Entity;
                _agentOfEntity[index] = _agents.IndexOf(agent);
            }
            agent.Ammo = record.AmmoInMag;
            agent.Reserve = record.AmmoReserve;
            agent.ModeId = (byte)record.ControlMode;
            ControlMode mode = Ctx.Controls.KindOf(record.ControlMode); // the game's number for it, as the brain knows it
            bool alive = (_entities[index].Flags & EntityFlags.Alive) != 0;
            byte newHealth = _entities[index].Health;
            if (!alive && agent.Alive)
            {
                Shooter.NoteSpawnDeath(agent); // a quick death counts against the spawn (ShooterModule.SpawnChoice.cs)
                Shooter.OnAgentDied(agent);
            }
            if (alive && !agent.Alive)
            {
                agent.ResetForSpawn();
                agent.Alive = true;
                agent.Work.DownedAt = agent.Work.WaveAt = double.NaN;
                agent.Work.GaveUp = agent.Work.WaitedForMedic = false;
                if (agent.Work.RevivePending)
                    Shooter.OnAgentRevived(agent); // got up where it fell, its gear as it was (ShooterModule.Gear.cs)
                else
                {
                    Shooter.OnAgentSpawned(agent);
                    Shooter.GearSpawned(agent);
                    Shooter.NoteSpawn(agent);
                }
            }
            else if (alive && agent.Alive)
            {
                Callouts.CheckHealthJumpThanks(agent, agent.Callout.LastObservedHealth, newHealth);
            }
            agent.Callout.LastObservedHealth = alive ? newHealth : (byte)255;
            // In the turret mode the cooldown bytes are the gun's heat (VehicleRacingModule.Guns.cs), not the gear's.
            if (agent.Gear is { } gear && mode == ControlMode.FootShooter)
                ShooterModule.ReadCooldowns(gear, record.Cooldowns, _now);
            Vehicles.UpdateSeat(agent, ref record, mode, alive);
            agent.Alive = alive;
            if (alive)
            {
                if (mode == ControlMode.FootShooter) // at a mounted gun the rounds are the gun's, without end
                    ShooterModule.NoteFullReserve(agent); // what a full reserve is, for resupply (ShooterModule.Supply.cs)
                Shooter.NoteDry(agent, mode); // no rounds at all, for the dry break-off (ShooterModule.Supply.cs)
            }
        }

        Ctx.EntityStore.SetObservers(frame);
        Ctx.EntityStore.RebuildSpatialHash(this);
    }

    internal void OnEntityCompacted(uint movedId, int movedAgent, int oldIndex, int newIndex)
    {
        if (movedAgent >= 0)
            _agents[movedAgent].EntityIndex = newIndex;
        if (Ctx.VehicleOf.TryGetValue(movedId, out int vk) && _vehicleList[vk].EntityIndex == oldIndex)
            _vehicleList[vk].EntityIndex = newIndex;
    }

    /// <summary>
    /// Full fidelity for any agent a human could be looking at within a couple
    /// of seconds: close by, or in line of sight within range. Facing is
    /// ignored because a person can turn faster than a bot can change tier.
    /// </summary>
    private void UpdateFidelity()
    {
        // Who a person has in sight is a line of sight for every bot and person, twice a second (V2-G: 8 ms of one tick with 255
        // bots): worked out on every core first. It only reads.
        int n = Ctx.Options.ForceFullFidelity || Ctx.ObserverCount == 0 ? 0 : _agents.Count;
        if (_watched.Length < n)
            _watched = new bool[Math.Max(n, 2 * _watched.Length)];
        if (n < 32)
            for (int i = 0; i < n; i++)
                _watched[i] = IsWatched(_agents[i]);
        else
            Parallel.For(0, n, _watchOne ??= i => _watched[i] = IsWatched(_agents[i]));
        for (int i = 0; i < _agents.Count; i++)
        {
            Agent a = _agents[i];
            if (a.EntityIndex < 0)
                continue;
            bool full = Ctx.Options.ForceFullFidelity || SteersEveryTick(a) || Ctx.ModuleOfMode[a.ModeId] is { EveryTick: true } || i < n && _watched[i];
            if (!full && a.Goal == Goal.Engage && _entityIndex.TryGetValue(a.TargetEntity, out int target))
                full = (_entities[target].Flags & EntityFlags.Human) != 0;
            if (full)
            {
                a.Tier = Tier.Full;
                a.TierHoldUntil = _now + 2;
            }
            else if (_now >= a.TierHoldUntil)
            {
                a.Tier = Tier.Reduced;
            }
        }
    }

    private bool[] _watched = [];
    private Action<int>? _watchOne;

    private static bool SteersEveryTick(Agent a) => a.Vehicle.Mode is ControlMode.Drive or ControlMode.Fly;

    /// <summary>Whether a person watches it, has it close by, or has it in sight. Runs on any thread.</summary>
    private bool IsWatched(Agent a)
    {
        if (a.EntityIndex < 0 || SteersEveryTick(a))
            return false;
        Vector2 position = PositionOf(a.EntityIndex);
        Vector3 head = new(position, _entities[a.EntityIndex].Z + EyeHeight);
        for (int i = 0; i < Ctx.ObserverCount; i++)
        {
            Vector3 eye = new(Ctx.Observers[i].X, Ctx.Observers[i].Y, Ctx.Observers[i].Z);
            float d2 = Vector2.DistanceSquared(new Vector2(eye.X, eye.Y), position);
            if (Ctx.Observers[i].Spectating == a.EntityId || d2 < 30f * 30f || (d2 < 150f * 150f && Nav.MapLineOfSight(eye, head)))
                return true;
        }
        return false;
    }
}
