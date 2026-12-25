using System.Buffers.Text;
using Microsoft.Win32.SafeHandles;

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
    /// <summary>Kept open: it is read twice a tick, each time from its start, which has the kernel write it anew.</summary>
    private static SafeFileHandle? _stat;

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
            _stat ??= File.OpenHandle("/proc/self/stat");
            Span<byte> read = stackalloc byte[1024];
            ReadOnlySpan<byte> stat = read[..RandomAccess.Read(_stat, read, 0)];
            // Fields after the command name (which may hold spaces, so split after its closing paren):
            // state ppid pgrp session tty_nr tpgid flags minflt cminflt majflt …
            stat = stat[(stat.LastIndexOf((byte)')') + 2)..];
            for (int field = 0; field < 9; field++)
                stat = stat[(stat.IndexOf((byte)' ') + 1)..];
            return Utf8Parser.TryParse(stat, out long faults, out _) ? faults : throw new FormatException();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or FormatException or ArgumentOutOfRangeException)
        {
            _noProcStat = true;
            return -1;
        }
    }
}
