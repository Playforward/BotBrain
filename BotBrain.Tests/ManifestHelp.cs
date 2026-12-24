using BotBrain.Protocol;

namespace BotBrain.Tests;

/// <summary>Finding and changing a manifest's control modes by name, for tests that vary one.</summary>
internal static class ManifestHelp
{
    public static ControlContract Control(this Manifest manifest, string name) => manifest.Controls.Single(c => c.Name == name);

    public static bool HasControl(this Manifest manifest, string name) => manifest.Controls.Any(c => c.Name == name);

    /// <summary>Puts a mode in, in place of the one of the same name if there is one.</summary>
    public static void SetControl(this Manifest manifest, ControlContract contract)
    {
        manifest.Controls.RemoveAll(c => c.Name == contract.Name);
        manifest.Controls.Add(contract);
    }
}
