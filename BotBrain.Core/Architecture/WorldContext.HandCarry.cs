using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    internal HandCarryTuning HandCarryT => Tuning.HandCarry;

    internal readonly record struct Carryable(int Id, uint Entity, byte ForTeam, Vector2 Home, float HomeZ, float Radius);

    internal Carryable[] HandCarry = [];
}
