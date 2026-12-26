using System.Runtime.InteropServices;
using BotBrain.Core;
using BotBrain.Core.Licensing;
using BotBrain.Host;
using BotBrain.Maps;

// The brain as a standalone process. Bodies connect to it over TCP.
// The flags are in HostOptions.Usage (--help prints them).

if (args.Length == 1 && args[0] is "--help" or "-h")
{
    Console.WriteLine(HostOptions.Usage);
    return 0;
}
if (HostOptions.Parse(args, out string? error) is not { } host)
{
    Console.Error.WriteLine(error);
    Console.Error.WriteLine(HostOptions.Usage);
    return 2;
}

LicenseState license = host.Brain.License = LicenseState.FromSettings(host.LicenseKey, host.LicenseFile);
if (host.CheckLicense)
{
    Console.WriteLine(LicenseNotice.Status(license.Current));
    return license.Current.IsLicensed ? 0 : 1;
}
Console.WriteLine(LicenseNotice.AtStart(license.Current));

using ManualResetEventSlim stop = new(false);
string? stopReason = null;
void RequestStop(PosixSignalContext context)
{
    // Keep the runtime from ending the process here: the worlds close first (below).
    context.Cancel = true;
    stopReason ??= context.Signal.ToString();
    stop.Set();
}
using PosixSignalRegistration onInt = PosixSignalRegistration.Create(PosixSignal.SIGINT, RequestStop);
using PosixSignalRegistration onTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, RequestStop);
using PosixSignalRegistration onQuit = PosixSignalRegistration.Create(PosixSignal.SIGQUIT, RequestStop);

// Before any body can attach: the first match is not to pay for compiling the brain (BrainWarmup).
if (host.Warmup)
    Console.WriteLine($"warmup complete in {BrainWarmup.Run():0} ms");

BrainServer server = new(new DirectoryMapStore(host.MapDirectory), host.Brain);
server.Log += Console.WriteLine;
server.WorldClosed += world => Console.WriteLine(string.Join(Environment.NewLine,
    new[] { world.Stats.Report(world.AgentCount, 30), world.RulerReport, LicenseNotice.AfterMatch(license.Current) }.OfType<string>()));
int bound = server.Start(host.Bind, host.Port);
Console.WriteLine($"brain listening on {host.Bind}:{bound}, maps from {Path.GetFullPath(host.MapDirectory)}");
if (!HostOptions.IsLoopback(host.Bind))
    Console.WriteLine("  bodies are not authenticated: anything that can reach this port can attach");

stop.Wait();
Console.WriteLine($"{stopReason}: closing {server.OpenLinks} open match(es), up to {host.ShutdownWait.TotalSeconds:0.#} s");
bool clean = server.Shutdown(host.ShutdownWait);
Console.WriteLine(clean ? "brain stopped: every match closed (recordings and roster written)" : "brain stopped with matches still closing");
return clean ? 0 : 1;
