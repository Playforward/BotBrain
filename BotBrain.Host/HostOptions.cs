using System.Globalization;
using System.Net;
using BotBrain.Core;
using BotBrain.Core.Licensing;

namespace BotBrain.Host;

/// <summary>
/// The Host's command line: where it listens, where
/// the maps are, and the <see cref="BrainOptions"/> it hands the brain.
/// </summary>
public sealed class HostOptions
{
    public static readonly string Usage = $"""
        {ProductBrand.DisplayName} Host: the brain as a standalone process. Bodies connect to it over TCP.
          --bind ADDR            address to listen on for bodies (default 127.0.0.1; "any" for every
                                 IPv4 address, "any6" for every IPv6 one). Bodies are not
                                 authenticated: bind beyond this machine only on a network you trust
          --port N               port to listen on (default 24800)
          --maps DIR             folder of map packages (default ./maps)
          --all-full             run every agent at full fidelity
          --record DIR           record every match into this folder for the replay viewer
          --seed N               master RNG seed
          --preset NAME          how the bots feel to play with: balanced (the default), chill_pub,
                                 rookie_friendly or sweaty_ranked
          --tuning PATH          optional JSON tuning profile (M6); what it sets wins over --preset
          --roster PATH          optional shared SQLite roster: the regulars, how well each plays,
                                 and their friendships and grudges (careers are the game's)
          --inspect [PORT]       watch matches live in the viewer at http://127.0.0.1:PORT/ (default 24801)
          --inspect-bind ADDR    address the inspector listens on (default 127.0.0.1; "any" for the LAN:
                                 it shows every player's position, so only on a network you trust)
          --inspect-window SEC   seconds of each match a viewer can rewind through (default 120)
          --no-warmup            start at once: the first match then compiles the brain as it plays
          --shutdown-wait SEC    on SIGINT/SIGTERM, how long open matches get to close (default 10)
          --license-key KEY      your license key. Everything works without one, just the same; it can also be in
                                 {ProductBrand.LicenseEnvVar}, or in {LicenseLoader.FileName} in your settings folder
          --license-file PATH    read the license key from this file
          --check-license        say what license this copy has, and stop (exit code 0 with a valid one, else 1)
        """;

    public IPAddress Bind { get; set; } = IPAddress.Loopback;
    public int Port { get; set; } = 24800;
    public string MapDirectory { get; set; } = "maps";
    public TimeSpan ShutdownWait { get; set; } = TimeSpan.FromSeconds(10);
    /// <summary>Compile the brain and play a small made-up match before listening (<see cref="BrainWarmup"/>).</summary>
    public bool Warmup { get; set; } = true;
    public string? LicenseKey { get; set; }
    public string? LicenseFile { get; set; }
    public bool CheckLicense { get; set; }
    public BrainOptions Brain { get; } = new();

    /// <summary>
    /// An address as the Host's flags take it: "any" or "*" (IPv4 any),
    /// "any6" (IPv6 any), "localhost", or a literal address.
    /// </summary>
    public static IPAddress ParseAddress(string text) => text.Trim().ToLowerInvariant() switch
    {
        "any" or "*" or "0.0.0.0" => IPAddress.Any,
        "any6" or "::" => IPAddress.IPv6Any,
        "localhost" => IPAddress.Loopback,
        string other => IPAddress.TryParse(other, out IPAddress? address)
            ? address
            : throw new FormatException($"not an address: {text} (use an IP address, \"localhost\", \"any\" or \"any6\")"),
    };

    /// <summary>True when <paramref name="address"/> is reachable only from this machine.</summary>
    public static bool IsLoopback(IPAddress address) => IPAddress.IsLoopback(address);

    /// <summary>
    /// Reads <paramref name="args"/>. Returns null and sets
    /// <paramref name="error"/> on an unknown flag, a missing value or a value
    /// that does not parse.
    /// </summary>
    public static HostOptions? Parse(IReadOnlyList<string> args, out string? error)
    {
        HostOptions o = new();
        BrainOptions b = o.Brain;
        error = null;
        int i = 0;
        string Next(string flag) => i + 1 < args.Count ? args[++i] : throw new FormatException($"{flag} needs a value");
        try
        {
            for (; i < args.Count; i++)
            {
                switch (args[i])
                {
                    case "--bind": o.Bind = ParseAddress(Next("--bind")); break;
                    case "--port": o.Port = ParsePort(Next("--port")); break;
                    case "--no-warmup": o.Warmup = false; break;
                    case "--license-key": o.LicenseKey = Next("--license-key"); break;
                    case "--license-file": o.LicenseFile = Next("--license-file"); break;
                    case "--check-license": o.CheckLicense = true; break;
                    case "--maps": o.MapDirectory = Next("--maps"); break;
                    case "--all-full": b.ForceFullFidelity = true; break;
                    case "--record": b.RecordDirectory = Next("--record"); break;
                    case "--seed": b.Seed = ulong.Parse(Next("--seed"), CultureInfo.InvariantCulture); break;
                    case "--preset":
                        b.Preset = Next("--preset");
                        if (TuningPresets.Find(b.Preset) is null)
                            throw new FormatException($"no preset called {b.Preset} (there are {string.Join(", ", TuningPresets.All.Select(p => p.Name))})");
                        break;
                    case "--tuning": b.TuningPath = Next("--tuning"); break;
                    case "--roster": b.RosterPath = Next("--roster"); break;
                    case "--inspect":
                        b.InspectPort = 24801;
                        if (i + 1 < args.Count && int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out int inspectPort))
                        {
                            b.InspectPort = inspectPort;
                            i++;
                        }
                        break;
                    case "--inspect-bind": b.InspectAddress = ParseAddress(Next("--inspect-bind")); break;
                    case "--inspect-window": b.InspectWindowSeconds = double.Parse(Next("--inspect-window"), CultureInfo.InvariantCulture); break;
                    case "--shutdown-wait":
                        o.ShutdownWait = TimeSpan.FromSeconds(Math.Max(0, double.Parse(Next("--shutdown-wait"), CultureInfo.InvariantCulture)));
                        break;
                    default:
                        error = $"unknown option {args[i]}";
                        return null;
                }
            }
        }
        catch (Exception e) when (e is FormatException or OverflowException)
        {
            error = e.Message;
            return null;
        }
        return o;
    }

    private static int ParsePort(string text)
    {
        int port = int.Parse(text, CultureInfo.InvariantCulture);
        return port is >= 0 and <= 65535 ? port : throw new FormatException($"port out of range: {text}");
    }
}
