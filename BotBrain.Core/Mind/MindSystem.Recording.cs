using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class MindSystem
{
    /// <summary>
    /// The agent block (kind 1) carries the party membership too:
    /// <c>party</c> is the world's small party id, −1 for a solo, and
    /// <c>lone_wolf</c> marks the wolves. Old viewers ignore unknown JSON
    /// members; the fingerprint tool's nearest-party-member measure
    /// (a TODO in an analysis tool) reads
    /// <c>party</c> from here later, and the relationship web (kind 11)
    /// will hang off the same id.
    /// </summary>
    internal void RecordAgent(Agent agent) =>
        // 2026-11-24: the persona's attacking manner rides the agent
        // block so the live report can read the rush/middle/hang-back mix
        // directly — darien's respawn walk dominates the median-distance
        // classes, which cannot see it.
        Ctx.RecordJson(BlockAgent, new { slot = agent.Slot, team = (int)agent.Team, name = agent.P.Name, clan_tag = agent.Social.ClanTag, squad = agent.Social.Squad, party = agent.Social.Party, lone_wolf = agent.Social.LoneWolf,
            manner = MannerOf(agent.P) switch { AttackManner.Rush => "rush", AttackManner.HangBack => "hang-back", _ => "middle" }, persona = agent.P,
            // The individuality layers as seated (MindSystem.Session.cs); absent when they are off.
            session = agent.Tonight.Individual ? agent.Tonight.Session.ToString() : null,
            session_matches = agent.Tonight.Individual ? agent.Tonight.Matches : (int?)null,
            agenda = agent.Tonight.Individual ? agent.Wants.Agenda.ToString() : null,
            motivation = agent.Tonight.Individual && agent.P.Profile is not null ? agent.Wants.Motive.ToString() : null,
            role = agent.Tonight.Individual && agent.P.Profile is not null ? agent.Wants.Job?.Name.ToString() : null,
            grind = agent.Tonight.Individual && agent.Wants.Grind != GrindFocus.None ? agent.Wants.Grind.ToString() : null,
            hand = agent.Tonight.Individual ? agent.Tonight.Hand.ToString() : null,
            familiarity = agent.Tonight.Individual ? MathF.Round(agent.Tonight.Familiarity, 2) : (float?)null,
            cadence = agent.Tonight.Individual ? agent.Tonight.Cadence.ToString() : null,
            character = agent.Tonight.Individual && PlansOn ? agent.Char : (Character?)null,
            clan_stack = agent.Social.ClanStack ? true : (bool?)null });
}
