using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class MindSystem
{
    /// <summary>An enemy firing within this of a teammate becomes a brief, accurate team contact (the minimap), metres [guess: 50-80 m].</summary>
    private const float MinimapRange = 65f;
}
