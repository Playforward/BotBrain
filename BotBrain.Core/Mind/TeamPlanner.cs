using System.Numerics;
using System.Runtime.InteropServices;

namespace BotBrain.Core;

/// <summary>What a player's side has asked of it, and whether it goes along (Mind/TeamPlanner.cs).</summary>
internal struct TeamTaskState()
{
    /// <summary>What it goes by now, and what it has yet to notice.</summary>
    public TeamAssignment? Taken, Coming;
    public double TakesInAt;
    /// <summary>Whose slot it is: the module's number in <see cref="WorldContext.Modules"/>.</summary>
    public int Module = -1;
    /// <summary>It was asked and does as it likes until then; what it was asked is not tried on it again before.</summary>
    public double OwnWayUntil = double.NegativeInfinity;
    /// <summary>It goes along until then, and is asked again.</summary>
    public double GoesAlongUntil;
    /// <summary>How often it was asked: each time is weighed afresh.</summary>
    public int Asked;
}

/// <summary>
/// A side thinks as one (V2-J). Once a second each kind of game says what its side wants done
/// (<see cref="IGenreModule.UpdateTeamPlan"/>) and how each player suits it (<see cref="IGenreModule.FitTeamSlots"/>), and the
/// players are shared out over it: nobody swarms one place, friends are kept together, those who are somewhere stay there unless they are
/// needed more elsewhere, and what cannot wait calls people away. It knows nothing of any kind of game: no lanes, sites or cars in here.
/// <para>It asks, it does not command. A leader's order goes before it. Each player notices in its own time
/// (<see cref="PlayerProfile.HudAttentionDelayS"/>), and some do as they like, loners and those here for the fun of it most. Those are counted
/// where they are, and the rest are shared out round them.</para>
/// <para>Draws nothing from a match's random streams. Off (<see cref="TeamPlannerTuning.Enabled"/>): nobody is asked anything.</para>
/// </summary>
internal sealed class TeamPlanner(BrainParts parts) : BrainPart(parts), ITeamCoordinator
{
    private TeamPlannerTuning T => _tuning.TeamPlanner;

    /// <summary>Those who go together: a party, one player, or a whole squad where those are sent as one.</summary>
    private struct Unit
    {
        /// <summary>Its members in <see cref="_order"/>, and the one who decides for it.</summary>
        public int First, Count;
        public Squad? Squad;
        public int At;
        /// <summary>The one module whose slots it is for, or -1 (<see cref="OnlyFor"/>).</summary>
        public int Only;
        public double Since;
        public bool Pinned;
    }

    private readonly List<TeamObjectiveSlot> _slots = [];
    /// <summary>Which module each slot is of.</summary>
    private readonly List<int> _slotModule = [];
    private readonly List<Agent> _order = [];
    private readonly List<Unit> _units = [];
    /// <summary>How each unit suits each slot, row by row; what each slot has, and what it ought to have.</summary>
    private TeamFit[] _fits = [], _one = [];
    private float[] _have = [], _want = [];

    public TeamAssignment? AssignmentOf(Agent a) => !T.Enabled ? null : a.Task.Coming is { } c && _now >= a.Task.TakesInAt ? c : a.Task.Taken;

    public void Update()
    {
        if (!T.Enabled)
            return;
        foreach (byte team in Ctx.TeamIds)
        {
            try
            {
                Plan(team);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Failed(team, e);
            }
        }
    }

    private void Failed(byte team, Exception e)
    {
        foreach (Agent a in _agents)
            if (a.Team == team)
            {
                Ctx.Fault(a, "team plan", e);
                return;
            }
    }

    private void Plan(byte team)
    {
        _slots.Clear();
        _slotModule.Clear();
        for (int m = 0; m < Ctx.Modules.Length; m++)
        {
            Ctx.Modules[m].UpdateTeamPlan(Ctx, team, _slots);
            while (_slotModule.Count < _slots.Count)
                _slotModule.Add(m);
        }
        int n = _slots.Count;
        if (n == 0)
        {
            foreach (Agent a in _agents)
                if (a.Team == team && (a.Task.Taken ?? a.Task.Coming) is not null)
                    a.Task.Taken = a.Task.Coming = null;
            return;
        }
        if (_have.Length < n)
            (_have, _want, _one) = (new float[n], new float[n], new TeamFit[n]);
        Array.Clear(_have, 0, n);
        Array.Clear(_want, 0, n);
        Gather(team);
        if (_fits.Length < _units.Count * n)
            _fits = new TeamFit[_units.Count * n * 3 / 2];
        ReadOnlySpan<TeamObjectiveSlot> slots = CollectionsMarshal.AsSpan(_slots);
        Span<Unit> units = CollectionsMarshal.AsSpan(_units);
        for (int u = 0; u < units.Length; u++)
            Look(ref units[u], u, slots);
        Targets(units, slots);
        Relieve(units, slots);
        // Whoever has nothing yet, the biggest party first: there is room for it only once.
        for (int size = MostTogether; size > 0; size--)
            for (int u = 0; u < units.Length; u++)
                if (units[u].At < 0 && Math.Min(units[u].Count, MostTogether) == size && Best(u, units[u], slots, -1) is var to and >= 0)
                    Send(ref units[u], u, to, slots);
    }

    private const int MostTogether = 8;

    /// <summary>
    /// The one kind of game a player is planned for: the one that has its hands, if that wants anything done (a car in a race is not sent to
    /// a zone on foot); -1 for whatever any of them wants.
    /// </summary>
    private int OnlyFor(Agent a) => Ctx.ModuleOfMode[a.ModeId] is { } hands && Array.IndexOf(Ctx.Modules, hands) is var m && _slotModule.Contains(m) ? m : -1;

    /// <summary>Whether it is sent with its squad.</summary>
    private bool BySquad(int only)
    {
        foreach (int m in _slotModule)
            if ((only < 0 || m == only) && Ctx.Modules[m].TeamsBySquad(Ctx))
                return true;
        return false;
    }

    /// <summary>The side's players in units. Whoever heeds an order, or does as it likes, is a unit of its own that is not to be moved.</summary>
    private void Gather(byte team)
    {
        _order.Clear();
        _units.Clear();
        foreach (Squad squad in _squads)
        {
            if (squad.Team != team)
                continue;
            int start = _order.Count;
            foreach (Agent a in squad.Members)
                if (a.EntityIndex >= 0 && BySquad(OnlyFor(a)))
                {
                    Notice(a);
                    _order.Add(a);
                }
            if (_order.Count > start)
                _units.Add(new Unit { First = start, Count = _order.Count - start, At = -1, Only = -1, Squad = squad });
        }
        foreach (Agent a in _agents)
        {
            if (a.Team != team || a.EntityIndex < 0 || OnlyFor(a) is var only && BySquad(only))
                continue;
            Notice(a);
            if (InParty(a) && FirstOfParty(a, only) != a)
                continue; // with the first of them
            // Where every place takes only so many, friends go in as large a part of the party as any of them has room for.
            int room = 0;
            for (int s = 0; s < _slots.Count; s++)
                if (only < 0 || _slotModule[s] == only)
                    room = _slots[s].DesiredCount > 0 && room < int.MaxValue ? Math.Max(room, _slots[s].DesiredCount) : int.MaxValue;
            int first = _order.Count;
            _order.Add(a);
            if (InParty(a))
                foreach (Agent m in _agents)
                    if (m != a && m.Team == team && m.EntityIndex >= 0 && InParty(m) && m.Social.Party == a.Social.Party && OnlyFor(m) == only)
                        _order.Add(m);
            // Whoever the others go by decides for them all.
            for (int i = first + 1; i < _order.Count && _order[first].Mind.CompanyLead is { } lead; i++)
                if (_order[i] == lead)
                    (_order[first], _order[i]) = (_order[i], _order[first]);
            // While that one is dead, one who is out there does: what those are busy with is not to be decided by who is busy with nothing.
            for (int i = first + 1; i < _order.Count && !_order[first].Alive; i++)
                if (_order[i].Alive)
                    (_order[first], _order[i]) = (_order[i], _order[first]);
            for (int i = first; i < _order.Count; i += room)
            {
                _units.Add(new Unit { First = i, Count = Math.Min(room, _order.Count - i), At = -1, Only = only });
                if (room >= _order.Count - i)
                    break;
            }
        }
    }

    private void Notice(Agent a)
    {
        if (a.Task.Coming is { } c && _now >= a.Task.TakesInAt)
            (a.Task.Taken, a.Task.Coming) = (c, null);
    }

    private static bool InParty(Agent a) => a.Social.Party >= 0 && !a.Social.LoneWolf;

    /// <summary>The first of its party that is planned for by the same kind of game.</summary>
    private Agent FirstOfParty(Agent a, int only)
    {
        foreach (Agent m in _agents)
            if (m.Team == a.Team && m.EntityIndex >= 0 && InParty(m) && m.Social.Party == a.Social.Party && OnlyFor(m) == only)
                return m;
        return a;
    }

    /// <summary>Where a unit is now, how it suits each slot, and whether it is anybody's to move.</summary>
    private void Look(ref Unit unit, int u, ReadOnlySpan<TeamObjectiveSlot> slots)
    {
        int n = slots.Length;
        Span<TeamFit> row = _fits.AsSpan(u * n, n);
        row.Clear();
        for (int i = 0; i < unit.Count; i++)
        {
            Agent a = _order[unit.First + i];
            Span<TeamFit> one = _one.AsSpan(0, n);
            one.Clear();
            for (int from = 0; from < n;)
            {
                int to = from + 1;
                while (to < n && _slotModule[to] == _slotModule[from])
                    to++;
                if (unit.Only < 0 || unit.Only == _slotModule[from])
                    Ctx.Modules[_slotModule[from]].FitTeamSlots(Ctx, a, slots[from..to], one[from..to]);
                from = to;
            }
            for (int s = 0; s < n; s++)
                row[s] = new TeamFit(i > 0 && row[s].Weight <= 0 ? 0 : row[s].Weight + one[s].Weight / unit.Count, // none of the lead's business is none of theirs
                    row[s].DistanceM + one[s].DistanceM / unit.Count,
                    i == 0 ? one[s].Hint : row[s].Hint, row[s].Pinned || one[s].Pinned);
        }
        Agent lead = _order[unit.First];
        int now = -1, ordered = Where(lead, slots, orders: true, unit.Only);
        if (unit.Squad is { } squad)
        {
            // Its own leader's order, else where it was sent, if that is still something to do.
            now = ordered >= 0 ? ordered : squad.Task.Taken is { } sent ? Slot(slots, sent.GoalId, squad.Task.Module) : -1;
            unit.Since = squad.Task.Taken?.IssuedAt ?? double.NegativeInfinity;
            if (now < 0 || row[now].Weight <= 0)
                return;
            if (ordered >= 0 && squad.Task.Taken?.GoalId != slots[now].GoalId)
                SendSquad(squad, now, slots);
            for (int i = 0; i < unit.Count; i++)
                AskMember(_order[unit.First + i], now, slots, row[now].Hint, news: false);
            Count(ref unit, now, fixedThere: ordered >= 0);
            return;
        }
        if (ordered >= 0)
        {
            // A leader's word: those who heed it go, and it is not for the side to say otherwise.
            for (int i = 0; i < unit.Count; i++)
                Ask(_order[unit.First + i], ordered, slots, row[ordered].Hint, formal: true);
            Count(ref unit, ordered, fixedThere: true);
            return;
        }
        if (_now < lead.Task.OwnWayUntil)
        {
            Count(ref unit, Where(lead, slots, orders: false, unit.Only), fixedThere: true);
            return;
        }
        if ((lead.Task.Coming ?? lead.Task.Taken) is { } asked && _now < lead.Task.GoesAlongUntil)
        {
            now = Slot(slots, asked.GoalId, lead.Task.Module);
            unit.Since = asked.IssuedAt;
        }
        if (now < 0 || row[now].Weight <= 0)
        {
            // Never asked, or a while ago, or for something that is done: where it is, it may stay.
            now = Where(lead, slots, orders: false, unit.Only);
            unit.Since = double.NegativeInfinity;
            if (now >= 0 && row[now].Weight > 0 && !AskAll(ref unit, now, slots, row[now].Hint, already: true))
            {
                Count(ref unit, now, fixedThere: true);
                return;
            }
        }
        if (now < 0 || row[now].Weight <= 0)
        {
            for (int i = 0; i < unit.Count; i++)
                _order[unit.First + i].Task.Taken = _order[unit.First + i].Task.Coming = null; // done, or no longer for it
            unit.At = -1;
            return;
        }
        // A friend who came in since goes where the others go.
        TeamAssignment? theirs = lead.Task.Coming ?? lead.Task.Taken;
        for (int i = 1; i < unit.Count; i++)
            if (theirs is { } t && (_order[unit.First + i].Task.Coming ?? _order[unit.First + i].Task.Taken)?.GoalId != t.GoalId)
                Ask(_order[unit.First + i], now, slots, row[now].Hint, formal: false);
        unit.Pinned = row[now].Pinned;
        Count(ref unit, now, fixedThere: false);
    }

    private void Count(ref Unit unit, int slot, bool fixedThere)
    {
        unit.At = slot;
        unit.Pinned |= fixedThere;
        if (slot >= 0)
            _have[slot] += unit.Count;
        else if (fixedThere)
            unit.At = Elsewhere;
    }

    /// <summary>At something that is no slot, by its own choice.</summary>
    private const int Elsewhere = int.MaxValue;

    /// <summary>The slot a player is ordered to, or plays now.</summary>
    private int Where(Agent a, ReadOnlySpan<TeamObjectiveSlot> slots, bool orders, int only)
    {
        for (int from = 0; from < slots.Length; from++)
        {
            int m = _slotModule[from];
            if (from > 0 && _slotModule[from - 1] == m || only >= 0 && m != only)
                continue;
            if ((orders ? Ctx.Modules[m].TeamOrderOf(Ctx, a) : Ctx.Modules[m].TeamGoalOf(Ctx, a) ?? (a.Task.Module == m ? (a.Task.Coming ?? a.Task.Taken)?.GoalId : null)) is { } goal && Slot(slots, goal, m) is var s and >= 0)
                return s;
        }
        return -1;
    }

    private int Slot(ReadOnlySpan<TeamObjectiveSlot> slots, int goal, int module)
    {
        for (int s = 0; s < slots.Length; s++)
            if (slots[s].GoalId == goal && _slotModule[s] == module)
                return s;
        return -1;
    }

    /// <summary>
    /// How many each slot ought to have. Every unit is spread over what it suits, by how much that matters, so a side whose players each
    /// suit only some of it is not asked for what it has nobody for. A slot that takes a number gets that and no more. Not by distance: that
    /// was tried (one 256-player level, five matches of three) and cost a quarter of the objective work.
    /// </summary>
    private void Targets(ReadOnlySpan<Unit> units, ReadOnlySpan<TeamObjectiveSlot> slots)
    {
        int n = slots.Length;
        for (int u = 0; u < units.Length; u++)
        {
            float sum = 0;
            for (int s = 0; s < n; s++)
                sum += slots[s].Priority * _fits[u * n + s].Weight;
            if (sum <= 0)
                continue;
            for (int s = 0; s < n; s++)
                _want[s] += units[u].Count * slots[s].Priority * _fits[u * n + s].Weight / sum;
        }
        for (int s = 0; s < n; s++)
            if (slots[s].DesiredCount > 0)
                _want[s] = slots[s].DesiredCount;
    }

    private float Near(in TeamFit fit) => 1f / (1f + fit.DistanceM / T.NearM);

    /// <summary>What is left to do at a slot for so many more: 1 with nobody there, little once it has its share; where only so many are wanted, nothing for more than there is room for.</summary>
    private float Need(int s, int more, ReadOnlySpan<TeamObjectiveSlot> slots)
    {
        if (slots[s].DesiredCount > 0)
            return slots[s].DesiredCount - _have[s] < more ? 0f : 1f;
        float after = _have[s] + 0.5f * more;
        return MathF.Max(0.03f, 1f - after / MathF.Max(_want[s], 0.5f)) / (1f + MathF.Max(0f, after - _want[s]));
    }

    private float Score(int u, in Unit unit, int s, ReadOnlySpan<TeamObjectiveSlot> slots)
    {
        ref readonly TeamFit fit = ref _fits[u * slots.Length + s];
        return fit.Weight <= 0 ? 0 : slots[s].Priority * fit.Weight * Need(s, unit.Count, slots) * Near(fit) * (1f + T.SquadTogether * SquadShare(unit, s, slots));
    }

    /// <summary>How much of its squad is asked to the same place.</summary>
    private float SquadShare(in Unit unit, int s, ReadOnlySpan<TeamObjectiveSlot> slots)
    {
        Agent lead = _order[unit.First];
        if (T.SquadTogether <= 0 || (uint)lead.Social.Squad >= (uint)_squads.Count || lead.Social.LoneWolf)
            return 0;
        int there = 0, others = 0;
        foreach (Agent m in _squads[lead.Social.Squad].Members)
        {
            if (m == lead)
                continue;
            others++;
            if ((m.Task.Coming ?? m.Task.Taken) is { } t && t.GoalId == slots[s].GoalId && m.Task.Module == _slotModule[s])
                there++;
        }
        return others == 0 ? 0 : (float)there / others;
    }

    private int Best(int u, in Unit unit, ReadOnlySpan<TeamObjectiveSlot> slots, int not)
    {
        int best = -1;
        float most = 0;
        for (int s = 0; s < slots.Length; s++)
            if (s != not && Score(u, unit, s, slots) is var score && score > most)
                (best, most) = (s, score);
        return best;
    }

    /// <summary>
    /// Calls people from where there are too many to where there are too few: for what cannot wait at once, otherwise only from a slot well
    /// over its share, a unit at a time, and nobody who was only just sent. Those go who lose least by it.
    /// </summary>
    private void Relieve(Span<Unit> units, ReadOnlySpan<TeamObjectiveSlot> slots)
    {
        int n = slots.Length;
        for (int s = 0; s < n; s++)
        {
            if (Short(s, slots) is not (> 0 and var few))
                continue;
            for (int moves = 0; few > 0 && moves < (slots[s].Urgent ? units.Length : T.MovesAtOnce); moves++)
            {
                int who = -1;
                float gain = 0;
                for (int u = 0; u < units.Length; u++)
                {
                    ref Unit unit = ref units[u];
                    int at = unit.At;
                    if (unit.Pinned || (uint)at >= (uint)n || at == s || _fits[u * n + s].Weight <= 0
                        || _have[s] + unit.Count - _want[s] > _have[at] - _want[at] - 0.05f // it would only be the other way round
                        || slots[at].Urgent && !slots[s].Urgent || _have[at] - _want[at] < (slots[s].Urgent ? 0.5f : MathF.Max(1f, T.Slack * _want[at]))
                        || !slots[s].Urgent && _now - unit.Since < T.StayS)
                        continue;
                    // The near and the dutiful before the far and the easy-going.
                    float g = _fits[u * n + s].Weight / (1f + _fits[u * n + s].DistanceM / T.NearM) * (1f + _fits[u * n + at].DistanceM / T.NearM)
                        * (0.5f + _order[unit.First].Mind.TeamFocus);
                    if (g > gain)
                        (who, gain) = (u, g);
                }
                if (who < 0)
                    break;
                _have[units[who].At] -= units[who].Count;
                Stats.TeamMoves++;
                Send(ref units[who], who, s, slots);
                few = Short(s, slots);
            }
        }
    }

    /// <summary>How many more a slot ought to have; 0 when it is as good as there.</summary>
    private float Short(int s, ReadOnlySpan<TeamObjectiveSlot> slots)
    {
        float few = _want[s] - _have[s];
        return few >= (slots[s].Urgent || slots[s].DesiredCount > 0 ? 0.75f : MathF.Max(1f, T.Slack * _want[s])) ? few : 0;
    }

    private void Send(ref Unit unit, int u, int slot, ReadOnlySpan<TeamObjectiveSlot> slots)
    {
        if (unit.Squad is { } squad)
        {
            SendSquad(squad, slot, slots);
            for (int i = 0; i < unit.Count; i++)
                AskMember(_order[unit.First + i], slot, slots, _fits[u * slots.Length + slot].Hint, news: true);
            _have[slot] += unit.Count;
            (unit.At, unit.Pinned) = (slot, true);
            return;
        }
        bool goes = AskAll(ref unit, slot, slots, _fits[u * slots.Length + slot].Hint, already: false);
        // Somebody who will not go is where it was, as far as the side can tell.
        int at = goes ? slot : Where(_order[unit.First], slots, orders: false, unit.Only);
        unit.At = at;
        unit.Pinned = true; // settled for this second
        if (at >= 0)
            _have[at] += unit.Count;
        else if (!goes)
            unit.At = Elsewhere;
    }

    private void SendSquad(Squad squad, int slot, ReadOnlySpan<TeamObjectiveSlot> slots)
    {
        squad.Task.Taken = new TeamAssignment(slots[slot].GoalId, slots[slot].Anchor, TeamRoleHint.Any, _now, false);
        squad.Task.Module = _slotModule[slot];
    }

    /// <summary>One of a squad that was sent somewhere: each heeds it or does not, once for each time it is sent, and again when it has had enough of its own way.</summary>
    private void AskMember(Agent a, int slot, ReadOnlySpan<TeamObjectiveSlot> slots, TeamRoleHint hint, bool news)
    {
        if (!news && (_now < a.Task.OwnWayUntil || (a.Task.Coming ?? a.Task.Taken) is { } t && t.GoalId == slots[slot].GoalId))
            return;
        // As a squad's order always was: nothing to a loner, little to argue about for the obedient. Those here for the fun of it argue more.
        float ignores = a.Social.LoneWolf ? 1f : (a.Mind.After(MatchMotivation.JustVibing) ? MathF.Max(0.5f, 2f * T.IgnoreVibing) : 0.5f) * (1f - a.Mind.Obedience);
        if (a.Mind.OwnUnit("team_plan", a.Task.Asked++) >= ignores)
        {
            a.Task.OwnWayUntil = double.NegativeInfinity;
            Stats.TeamAsked++;
            Ask(a, slot, slots, hint, formal: false);
            return;
        }
        Stats.TeamIgnored++;
        a.Task.Taken = a.Task.Coming = null;
        a.Task.OwnWayUntil = _now + T.OwnWayS * a.Mind.Own("team_turn", 0.7f, 1.3f, a.Task.Asked);
    }

    /// <summary>Asks a unit: whoever decides for it weighs it once, for all of them. False when they do as they like.</summary>
    private bool AskAll(ref Unit unit, int slot, ReadOnlySpan<TeamObjectiveSlot> slots, TeamRoleHint hint, bool already)
    {
        Agent lead = _order[unit.First];
        bool goes = lead.Mind.OwnUnit("team_plan", lead.Task.Asked++) >= IgnoreChance(lead);
        float turn = lead.Mind.Own("team_turn", 0.7f, 1.3f, lead.Task.Asked);
        if (goes)
            Stats.TeamAsked++;
        else
            Stats.TeamIgnored++;
        for (int i = 0; i < unit.Count; i++)
        {
            Agent a = _order[unit.First + i];
            if (goes)
            {
                Ask(a, slot, slots, hint, formal: false, already);
                a.Task.GoesAlongUntil = _now + T.AlongS * turn;
            }
            else
            {
                a.Task.Taken = a.Task.Coming = null;
                a.Task.OwnWayUntil = _now + T.OwnWayS * turn;
            }
        }
        return goes;
    }

    /// <summary>How likely a player is to do as it likes when its side asks for it [guess].</summary>
    internal float IgnoreChance(Agent a) => Math.Clamp(a.Mind.After(MatchMotivation.JustVibing) ? MathF.Max(T.IgnoreVibing, a.Social.LoneWolf ? T.IgnoreLoner : 0)
        : a.Social.LoneWolf ? T.IgnoreLoner : T.IgnoreMost * (1f - a.Mind.TeamFocus), 0f, 1f);

    /// <summary>One player is asked: it notices when it next looks, at once for what it is doing already.</summary>
    private void Ask(Agent a, int slot, ReadOnlySpan<TeamObjectiveSlot> slots, TeamRoleHint hint, bool formal, bool already = false)
    {
        hint = (hint, a.Mind.PartRole) switch
        {
            (TeamRoleHint.Attack, PartyRole.Flanker) => TeamRoleHint.Flank,
            (TeamRoleHint.Attack, PartyRole.Support or PartyRole.Overwatch) => TeamRoleHint.Support,
            _ => hint,
        };
        ref readonly TeamObjectiveSlot to = ref slots[slot];
        ref TeamTaskState task = ref a.Task;
        TeamAssignment? was = task.Coming ?? task.Taken;
        bool same = was is { } w && w.GoalId == to.GoalId && task.Module == _slotModule[slot];
        if (same && was!.Value.IsFormalOrder == formal)
        {
            // The same again: it may have moved (a car, a flag), and that is nothing to weigh.
            if (task.Coming is { } c)
                task.Coming = c with { SectorAnchor = to.Anchor, RoleHint = hint };
            else
                task.Taken = task.Taken!.Value with { SectorAnchor = to.Anchor, RoleHint = hint };
            return;
        }
        TeamAssignment next = new(to.GoalId, to.Anchor, hint, _now, formal);
        // An order it heeds was weighed and noticed by the kind of game that heard it.
        if (formal || already || was is null && !a.Alive)
            (task.Taken, task.Coming) = (next, null);
        else
        {
            if (task.Module != _slotModule[slot])
                task.Taken = null; // another kind of game's numbers
            task.Coming = next;
            task.TakesInAt = _now + a.Mind.HudAttentionDelayS * a.Mind.Own("team_notice", 0.75f, 1.25f, a.Task.Asked);
        }
        task.Module = _slotModule[slot];
        Stats.TeamAssignments++;
    }
}
