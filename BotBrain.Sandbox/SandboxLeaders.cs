using System.Numerics;
using System.Text;
using BotBrain.Core;
using BotBrain.Protocol;

namespace BotBrain.Sandbox;

/// <summary>
/// The sandbox's chain of command (only with <c>--leaders</c>), as a body
/// that appoints leaders does it: squads of eight per team (a party kept
/// together when the brain says who is partied), four squads to a platoon,
/// and in each squad a leader picked at random weighted by the leadership the
/// brain reported at seating. Platoon leaders are picked the same way from
/// their squad leaders, and a commander from the platoon leaders when a team
/// has three platoons or more [guess at the rule]. Every player's place goes
/// to the brain as a unit event.
/// <para>It also carries out what leaders do: an order or a reveal command is
/// sent back as an order event (as a game shows it on the HUD); a strike is
/// announced with a strike event and lands after its delay, hurting the other
/// side within its radius (the brain is told by explosion and damage events).
/// The abilities are the reference game-shaped [guess at their fit outside the reference game]: two orders,
/// a reveal, and strikes with the reference game's radii, delays and cooldowns.</para>
/// </summary>
internal sealed class SandboxLeaders
{
    public const int SquadSize = 8, SquadsPerPlatoon = 4, SquadsPerTeam = 16;
    /// <summary>A stand-in person's leadership weight [guess: people put themselves forward more often than the average bot is picked].</summary>
    public float HumanLeadership = 0.6f;

    private const int Base = KitEntrySpec.FirstLeaderId;

    public static readonly List<KitEntrySpec> Abilities =
    [
        KitEntrySpec.ForLeader(Base + 200, EffectKinds.Order, "objective", Ranks.SquadLeader, 1, label: "squad order"),
        KitEntrySpec.ForLeader(Base + 201, EffectKinds.Order, "objective", Ranks.PlatoonLeader, 1, label: "platoon order"),
        KitEntrySpec.ForLeader(Base + 202, EffectKinds.Reveal, "entity", Ranks.SquadLeader, 10, targets: ["person", "vehicle"], label: "tag"),
        // the reference game's command abilities [data]: radius, delay, length, cooldown, damage.
        KitEntrySpec.ForLeader(Base + 210, EffectKinds.Damage, "point", Ranks.SquadLeader, 300, delayS: 9, durationS: 2.4f, radiusM: 30, damage: 150, label: "cluster bombs"),
        KitEntrySpec.ForLeader(Base + 211, EffectKinds.Damage, "point", Ranks.PlatoonLeader, 300, delayS: 9.2f, durationS: 1, radiusM: 12, damage: 200, label: "precision strike"),
        KitEntrySpec.ForLeader(Base + 212, EffectKinds.Damage, "point", Ranks.PlatoonLeader, 300, delayS: 4.3f, durationS: 2.2f, radiusM: 15, damage: 150, label: "strafing run"),
    ];

    /// <summary>The reference game's 20 s shared strike cooldown [data].</summary>
    public const float SharedCooldownS = 20;

    public sealed class Place
    {
        public int Squad = -1, Platoon = -1, Rank;
    }

    private readonly Dictionary<uint, Place> _places = [];
    private readonly Dictionary<int, float> _leadership = [];
    private readonly Dictionary<(uint, int), float> _readyAt = [];
    /// <summary>When each platoon's shared wait after a strike is over, as the reference game counts it (2026-12-27).</summary>
    private readonly Dictionary<(int Team, int Platoon), float> _platoonReadyAt = [];
    private Rng _rng;
    /// <summary>Per team, how its leaders are picked: by weighted chance (the default), or its best or worst by leadership (for comparing good and poor leadership).</summary>
    public readonly Dictionary<int, string> AppointBy = [];
    private int _team;

    private struct Strike
    {
        public SimPlayer By;
        public LeaderSpec Spec;
        public Vector3 At;
        public float LandAt;
        public bool Landed;
    }

    private readonly List<Strike> _strikes = [];

    public int Orders, PlatoonOrders, Tags, StrikesCalled, StrikesRefused, StrikeKills, StrikeDamage;
    public int StrikeHits, StrikeEnemiesUnder, StrikeOwnUnder;

    public SandboxLeaders(ulong seed) => _rng = new Rng(seed ^ 0x1EAD0001UL);

    /// <summary>Gives a player its place, and tells the brain (tests; a match appoints: <see cref="Appoint"/>).</summary>
    public void Seat(Simulation sim, SimPlayer p, int squad, int platoon, int rank)
    {
        _places[p.Id] = new Place { Squad = squad, Platoon = platoon, Rank = rank };
        sim.Queue(new EventRecord { Kind = EventKind.Unit, A = p.Id, B = (uint)squad, C = (uint)rank, Value = platoon });
    }

    /// <summary>Every leader's own abilities are ready again; the wait a platoon shares goes on (tests).</summary>
    public void Reload() => _readyAt.Clear();

    public IReadOnlyDictionary<uint, Place> Places => _places;

    public void SetLeadership(int slot, float? leadership)
    {
        if (leadership is { } l)
            _leadership[slot] = l;
    }

    public void AddTo(Manifest manifest)
    {
        manifest.KitCatalog.AddRange(Abilities);
        manifest.StrikeSharedCooldownS = SharedCooldownS;
    }

    private float WeightOf(SimPlayer p) =>
        p.Kind == PlayerKind.Bot ? (_leadership.TryGetValue(p.Slot, out float l) ? l : 0.4f) : HumanLeadership;

    /// <summary>A weighted pick: leadership squared, so the strong are picked more often but not always.</summary>
    private SimPlayer Pick(IReadOnlyList<SimPlayer> from)
    {
        if (AppointBy.TryGetValue(_team, out string? by) && by is "best" or "worst")
            return by == "best" ? from.MaxBy(WeightOf)! : from.MinBy(WeightOf)!;
        float total = 0;
        foreach (SimPlayer p in from)
            total += 0.02f + WeightOf(p) * WeightOf(p);
        float roll = _rng.NextFloat() * total;
        foreach (SimPlayer p in from)
        {
            roll -= 0.02f + WeightOf(p) * WeightOf(p);
            if (roll <= 0)
                return p;
        }
        return from[^1];
    }

    /// <summary>
    /// Squads, platoons and leaders for everyone seated, and the unit events
    /// that tell the brain. <paramref name="partyOf"/> is slot → party (null:
    /// no roster, everyone seated in order).
    /// </summary>
    public void Appoint(Simulation sim, IReadOnlyDictionary<int, int>? partyOf)
    {
        _places.Clear();
        foreach (byte team in sim.Players.Select(p => p.Team).Distinct())
        {
            _team = team;
            // Seat order, a party's members together where it first appears.
            List<SimPlayer> members = [.. sim.Players.Where(p => p.Team == team && p.Kind != PlayerKind.Dummy)];
            List<SimPlayer> ordered = [];
            HashSet<SimPlayer> placed = [];
            foreach (SimPlayer p in members)
            {
                if (!placed.Add(p))
                    continue;
                ordered.Add(p);
                if (partyOf is null || p.Kind != PlayerKind.Bot || !partyOf.TryGetValue(p.Slot, out int party) || party < 0)
                    continue;
                foreach (SimPlayer mate in members)
                    if (mate.Kind == PlayerKind.Bot && partyOf.TryGetValue(mate.Slot, out int m) && m == party && placed.Add(mate))
                        ordered.Add(mate);
            }
            List<List<SimPlayer>> squads = [];
            foreach (SimPlayer p in ordered)
            {
                if (squads.Count == 0 || squads[^1].Count >= SquadSize)
                    squads.Add([]);
                squads[^1].Add(p);
            }
            List<SimPlayer> squadLeaders = [];
            for (int k = 0; k < squads.Count; k++)
            {
                int number = team * SquadsPerTeam + k;
                foreach (SimPlayer p in squads[k])
                    _places[p.Id] = new Place { Squad = number, Platoon = k / SquadsPerPlatoon, Rank = Ranks.Member };
                SimPlayer leader = Pick(squads[k]);
                _places[leader.Id].Rank = Ranks.SquadLeader;
                squadLeaders.Add(leader);
            }
            int platoons = (squads.Count + SquadsPerPlatoon - 1) / SquadsPerPlatoon;
            List<SimPlayer> platoonLeaders = [];
            for (int pl = 0; pl < platoons; pl++)
            {
                List<SimPlayer> candidates = [.. squadLeaders.Where(l => _places[l.Id].Platoon == pl)];
                if (candidates.Count == 0)
                    continue;
                SimPlayer leader = Pick(candidates);
                _places[leader.Id].Rank = Ranks.PlatoonLeader;
                platoonLeaders.Add(leader);
            }
            if (platoons >= 3 && platoonLeaders.Count > 0)
                _places[Pick(platoonLeaders).Id].Rank = Ranks.Commander;
        }
        foreach (SimPlayer p in sim.Players)
            if (_places.TryGetValue(p.Id, out Place? place))
                sim.Queue(new EventRecord
                {
                    Kind = EventKind.Unit, A = p.Id, B = place.Squad < 0 ? 0xFFFFFFFF : (uint)place.Squad, C = (uint)place.Rank, Value = place.Platoon,
                });
    }

    public bool Handles(ushort id) => Abilities.Any(a => a.Id == id);

    /// <summary>A leader's ability, by the game's rules: rank, cooldown, the shared strike cooldown. Refused silently otherwise.</summary>
    public void Use(Simulation sim, SimPlayer p, in CommandRecord c, float now)
    {
        ushort id = c.Id;
        KitEntrySpec? entry = Abilities.FirstOrDefault(a => a.Id == id);
        if (entry?.Leader is not { } spec || !_places.TryGetValue(p.Id, out Place? place) || place.Rank < spec.Rank)
            return;
        if (_readyAt.TryGetValue((p.Id, id), out float ready) && now < ready)
            return;
        switch (entry.Effects[0].Kind)
        {
            case EffectKinds.Order:
            {
                uint squad = float.IsFinite(c.X) ? (uint)c.X : (uint)place.Squad;
                // A platoon order goes to a squad of the issuer's own platoon only.
                if (float.IsFinite(c.X) && !_places.Values.Any(q => q.Squad == (int)squad && q.Platoon == place.Platoon))
                    return;
                int kind = c.TargetEntity == 0 ? OrderKinds.Cancel
                    : (c.TargetEntity & OrderKinds.ObjectiveFlag) != 0 ? OrderKinds.Objective : OrderKinds.Entity;
                sim.Queue(new EventRecord { Kind = EventKind.Order, A = p.Id, B = squad, C = c.TargetEntity, X = float.NaN, Y = float.NaN, Z = float.NaN, Value = kind });
                if (spec.Rank >= Ranks.PlatoonLeader)
                    PlatoonOrders++;
                else
                    Orders++;
                break;
            }
            case EffectKinds.Reveal:
                sim.Queue(new EventRecord { Kind = EventKind.Order, A = p.Id, B = (uint)place.Squad, C = c.TargetEntity, X = float.NaN, Y = float.NaN, Z = float.NaN, Value = OrderKinds.Entity });
                Tags++;
                break;
            case EffectKinds.Damage:
            {
                (int, int) unit = (p.Team, place.Platoon);
                if (now < _platoonReadyAt.GetValueOrDefault(unit) || !float.IsFinite(c.X) || sim.Interacts?.Demolition?.StrikeRefused(p.Team, new Vector2(c.X, c.Y)) == true)
                {
                    StrikesRefused++;
                    return;
                }
                _platoonReadyAt[unit] = now + SharedCooldownS;
                _strikes.Add(new Strike { By = p, Spec = spec, At = new Vector3(c.X, c.Y, c.Z), LandAt = now + spec.DelayS });
                sim.Queue(new EventRecord { Kind = EventKind.Strike, A = p.Id, C = id, X = c.X, Y = c.Y, Z = c.Z, Value = spec.RadiusM });
                StrikesCalled++;
                break;
            }
        }
        _readyAt[(p.Id, id)] = now + entry.Resource.CooldownS;
    }

    /// <summary>Strikes land: once each, at the end of their delay, on every living player of the other side within the radius (full damage inside half of it).</summary>
    public void Step(Simulation sim, float now, Action<SimPlayer, SimPlayer, float> damage)
    {
        for (int k = 0; k < _strikes.Count; k++)
        {
            Strike s = _strikes[k];
            if (s.Landed || now < s.LandAt)
                continue;
            s.Landed = true;
            _strikes[k] = s;
            sim.Queue(new EventRecord { Kind = EventKind.Explosion, A = s.By.Id, X = s.At.X, Y = s.At.Y, Z = s.At.Z, Value = s.Spec.RadiusM });
            StrikeHits++;
            sim.StrikeLanded(s.At, s.Spec.RadiusM, s.By.Team);
            foreach (SimPlayer v in sim.Players)
            {
                if (!v.Alive)
                    continue;
                float d = Vector2.Distance(v.Position, new Vector2(s.At.X, s.At.Y));
                if (d > s.Spec.RadiusM)
                    continue;
                if (v.Team == s.By.Team)
                {
                    StrikeOwnUnder++; // counted, not hurt [guess: the reference game's strikes and friendly fire]
                    continue;
                }
                StrikeEnemiesUnder++;
                float amount = s.Spec.Damage * (d <= s.Spec.RadiusM / 2 ? 1f : 1f - (d - s.Spec.RadiusM / 2) / (s.Spec.RadiusM / 2));
                bool wasAlive = v.Alive;
                damage(v, s.By, amount);
                StrikeDamage += (int)amount;
                if (wasAlive && !v.Alive)
                    StrikeKills++;
            }
        }
        _strikes.RemoveAll(s => s.Landed);
    }

    public string Summary()
    {
        StringBuilder s = new();
        int leaders = _places.Values.Count(p => p.Rank >= Ranks.SquadLeader);
        s.Append($"  leaders    {leaders} leaders appointed ({_places.Values.Count(p => p.Rank >= Ranks.PlatoonLeader)} platoon, {_places.Values.Count(p => p.Rank >= Ranks.Commander)} commander); "
            + $"{Orders} squad and {PlatoonOrders} platoon orders shown, {Tags} tags; {StrikesCalled} strikes called ({StrikesRefused} refused), "
            + $"{StrikeHits} landed: {StrikeEnemiesUnder} enemies and {StrikeOwnUnder} own men under them, {StrikeKills} kills, {StrikeDamage} damage");
        return s.ToString();
    }
}
