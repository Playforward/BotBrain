using System.Globalization;

namespace BotBrain.Core;

/// <summary>
/// What the process itself lost during a tick, apart from the brain's own
/// work (2026-12-15: a 663 ms tick in a live 255-bot match, on a machine
/// with 17 GB in swap): the runtime's garbage-collection pauses, and page
/// faults that had to wait for the disk (memory paged out to swap). Read at
/// the start and end of each tick so the worst tick can say which it was.
/// Process-wide: with several worlds in one process each sees them all.
/// </summary>
internal static class ProcessStalls
{
    private static bool _noProcStat = !OperatingSystem.IsLinux();

    /// <summary>The runtime's total GC pause so far, milliseconds.</summary>
    public static double GcPauseMs => GC.GetTotalPauseDuration().TotalMilliseconds;

    /// <summary>The runtime's total time compiling code so far (all threads), milliseconds (2026-12-21): a slow first use of a code path shows here, not in the brain's work.</summary>
    public static double JitMs => System.Runtime.JitInfo.GetCompilationTime(currentThread: false).TotalMilliseconds;

    /// <summary>
    /// Page faults so far that needed the disk (Linux <c>/proc/self/stat</c>
    /// majflt), or -1 where that cannot be read.
    /// </summary>
    public static long MajorFaults()
    {
        if (_noProcStat)
            return -1;
        try
        {
            string stat = File.ReadAllText("/proc/self/stat");
            // Fields after the command name (which may hold spaces, so split after its closing paren):
            // state ppid pgrp session tty_nr tpgid flags minflt cminflt majflt …
            int close = stat.LastIndexOf(')');
            string[] fields = stat[(close + 2)..].Split(' ');
            return long.Parse(fields[9], CultureInfo.InvariantCulture);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            _noProcStat = true;
            return -1;
        }
    }
}
