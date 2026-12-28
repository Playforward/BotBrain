using System.Numerics;
using BotBrain.Core;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>People are squadmates like any other (2026-12-28): a medic goes to a downed person of its squad as it goes to a bot.</summary>
public sealed class SquadmateTests
{
    private const string Kits = """
        { "regen": false, "downed": { "bleed_s": 40 },
          "items": [ { "id": 1, "class": "rifle" },
            { "id": 11, "use": "ally", "effects": ["heal", "revive"], "cooldown_s": 7, "use_s": 1, "effect_s": 8, "heal_share": 1, "reach_m": 2 } ],
          "loadouts": [ { "label": "medic", "items": [1, 11] } ] }
        """;

    private sealed record Tally(int Got, int Person, int Bot);

    /// <summary>
    /// One medic, and downed teammates some way off with nobody about, over
    /// many medics: how many of the downed were got up, and who first.
    /// </summary>
    /// <param name="person">A downed person that far off (0 none); <paramref name="bot"/> the same for a bot, to the other side.</param>
    /// <param name="units">The game tells of squads: the medic and the downed are in one.</param>
    /// <param name="calls">The game has the call for a medic: bots make it, the person does not.</param>
    private static Tally Play(float person, float bot, bool units, bool calls, int seeds = 16)
    {
        int got = 0, personFirst = 0, botFirst = 0;
        for (ulong seed = 1; seed <= (ulong)seeds; seed++)
        {
            // With both down, each is half a step nearer in every other round: at the same distance to a hair the first in the list would always win.
            float nearer = person > 0 && bot > 0 ? seed % 2 == 0 ? 0.7f : -0.7f : 0f;
            string file = Path.Combine(Path.GetTempPath(), $"bb-squad-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
            File.WriteAllText(file, Kits);
            Simulation sim = new(MapGenerator.Generate(5, 128, buildings: false), 5) { Gear = new SandboxGear(file) };
            File.Delete(file);
            SimPlayer medic = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(64, 64), yaw: 0);
            SimPlayer? him = bot > 0 ? sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(64, 64 - bot - nearer), yaw: 0) : null;
            SimPlayer? them = person > 0 ? sim.AddPlayer(PlayerKind.Human, 0, new Vector2(64, bot > 0 ? 64 + person - nearer : 64 - person)) : null;
            if (calls)
                (sim.Callouts, sim.EchoCallouts) = ([.. CalloutNames.All], true);
            World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
            foreach (SeatInfo seat in sim.BuildSeats().Slots)
                world.AddAgent(seat.Slot, seat.Team);
            world.SetGoals(sim.BuildObjectives());
            sim.OfferFirstLoadouts();
            foreach (ChoiceMessage choice in sim.PendingChoices)
                if (world.OnChoice(choice) is { } reply)
                    sim.ApplyChoice(reply);
            sim.PendingChoices.Clear();
            sim.EquipStanding();
            ObserveFrame observe = new();
            ActFrame act = new();
            EventBatch events = new();
            uint first = 0;
            // Got up, not given up and come back in somewhere else.
            bool Up(SimPlayer? p) => p is { Alive: true } && Vector2.Distance(p.Position, medic.Position) < 4f;
            for (int t = 0; t < 30 * 30 && first == 0; t++)
            {
                sim.Step();
                sim.FillObserve(observe);
                sim.FillEvents(events);
                world.OnEvents(events);
                if (t == 5 && units)
                {
                    EventBatch squads = new();
                    foreach (SimPlayer? p in new[] { medic, him, them })
                        if (p is not null)
                            squads.Add(new EventRecord { Kind = EventKind.Unit, A = p.Id, B = 3, C = (uint)Ranks.Member, Value = 0 });
                    world.OnEvents(squads);
                }
                if (t == 10)
                    foreach (SimPlayer? p in new[] { him, them })
                        if (p is not null)
                            (p.Alive, p.Downed, p.Health, p.BleedAt) = (false, true, 0, t / 30f + 40f);
                world.Tick(observe, act);
                sim.ApplyAct(act);
                if (t > 11)
                    first = Up(him) ? him!.Id : Up(them) ? them!.Id : 0;
            }
            got += first != 0 ? 1 : 0;
            personFirst += first != 0 && first == them?.Id ? 1 : 0;
            botFirst += first != 0 && first == him?.Id ? 1 : 0;
            world.Close();
        }
        TestContext.Current.SendDiagnosticMessage($"person {person} m, bot {bot} m, units {units}, calls {calls}: got up {got}, person first {personFirst}, bot first {botFirst}");
        return new(got, personFirst, botFirst);
    }

    [Theory]
    [InlineData(17f)]
    [InlineData(45f)] // further than a stranger's fall is known, within a squadmate's
    public void A_medic_goes_to_a_downed_person_of_its_squad_as_to_a_bot(float metres)
    {
        Tally person = Play(metres, 0, units: true, calls: false), bot = Play(0, metres, units: true, calls: false);
        Assert.True(person.Got >= bot.Got - 1 && person.Got >= 8, $"a person got up {person.Got} times of 16, a bot {bot.Got}");
    }

    [Fact]
    public void A_downed_person_is_not_passed_over_for_the_bot_that_calls()
    {
        Tally both = Play(20, 20, units: true, calls: true, seeds: 24);
        Assert.True(both.Person >= both.Got / 3 && both.Got >= 12, $"of {both.Got} first rescues {both.Person} were the person's, {both.Bot} the bot's");
    }
}
