using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace BotBrain.Core;

/// <summary>
/// Gets a process ready for its first match. .NET compiles code the first time it runs, and the first match of a fresh process
/// paid for it: single ticks of 330 to 550 ms in its first half minute, with every player standing still. Here all of the brain
/// is compiled before the first body can attach, on every core, and a small made-up match is played for what that leaves
/// (generic code, tables filled on first use). It writes no file, touches no roster and says nothing.
/// </summary>
public static partial class BrainWarmup
{
    /// <summary>Compiles and plays; the milliseconds it took.</summary>
    public static double Run()
    {
        long started = Stopwatch.GetTimestamp();
        Task match = Task.Run(() => TicksPlayed = Play().Ticks); // beside the rest: what it needs first is compiled first, whichever of the two gets there
        Compile();
        match.Wait();
        return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }

    /// <summary>How far the last <see cref="Run"/> got with its match.</summary>
    internal static int TicksPlayed { get; private set; }

    private static void Compile()
    {
        List<MethodBase> methods = [];
        Assembly own = typeof(BrainWarmup).Assembly;
        foreach (Assembly assembly in own.GetReferencedAssemblies().Where(n => n.Name!.StartsWith("BotBrain.") || n.Name.StartsWith("DotRecast.")).Select(Assembly.Load).Append(own))
            foreach (Type type in assembly.GetTypes())
            {
                if (type.ContainsGenericParameters)
                    continue;
                const BindingFlags All = BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
                foreach (MethodBase m in type.GetMethods(All).Cast<MethodBase>().Concat(type.GetConstructors(All & ~BindingFlags.Static)))
                    if (!m.IsAbstract && !m.ContainsGenericParameters && (m.MethodImplementationFlags & (MethodImplAttributes.InternalCall | MethodImplAttributes.Runtime)) == 0
                        && (m.Attributes & MethodAttributes.PinvokeImpl) == 0)
                        methods.Add(m);
            }
        // The biggest first: the last core is not left with one.
        methods.Sort((a, b) => Size(b).CompareTo(Size(a)));
        Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(methods, EnumerablePartitionerOptions()), static m =>
        {
            try
            {
                RuntimeHelpers.PrepareMethod(m.MethodHandle);
            }
            catch (Exception)
            {
                // It compiles, or fails, when it is first called, as without this.
            }
        });

        static int Size(MethodBase m) => m.GetMethodBody()?.GetILAsByteArray()?.Length ?? 0;
        static System.Collections.Concurrent.EnumerablePartitionerOptions EnumerablePartitionerOptions() => System.Collections.Concurrent.EnumerablePartitionerOptions.NoBuffering;
    }
}
