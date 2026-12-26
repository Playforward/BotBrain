using System.IO.Compression;

namespace BotBrain.Core;

/// <summary>
/// Compresses a recording and writes it to disk on a thread of its own. The match only copies its bytes here: until 2026-12-25 it wrote them
/// itself, and a disk busy with something else held up every player of the match, for up to 1.8 s.
/// </summary>
internal sealed class RecordingWriter : IDisposable
{
    /// <summary>Bytes that wait at most, unless told otherwise. Past it the match waits for the disk after all: a simulation runs much faster than its recording can be written.</summary>
    internal const int Most = 64 * 1024 * 1024;
    /// <summary>The writer sleeps until this much waits, or it is told to flush.</summary>
    private const int Worthwhile = 64 * 1024;

    private readonly object _gate = new();
    private readonly Stream _file;
    private readonly int _most;
    private readonly Thread _thread;
    private byte[] _filling = new byte[4 * Worthwhile], _writing = new byte[4 * Worthwhile];
    private int _filled;
    private bool _flush, _ended;
    private string? _error;

    /// <summary>Takes the file over: it is closed with the writer.</summary>
    public RecordingWriter(Stream file, int most = Most)
    {
        (_file, _most) = (file, most);
        _thread = new Thread(Run) { IsBackground = true, Name = "recording" };
        _thread.Start();
    }

    /// <summary>What went wrong with the file, null while all is well. Nothing is written after it.</summary>
    public string? Error
    {
        get
        {
            lock (_gate)
                return _error;
        }
    }

    public void Write(ReadOnlySpan<byte> bytes)
    {
        lock (_gate)
        {
            while (_filled > 0 && (long)_filled + bytes.Length > _most && _error is null)
            {
                _flush = true; // however little waits: the writer must not sleep on it
                Monitor.PulseAll(_gate);
                Monitor.Wait(_gate);
            }
            if (_error is not null)
                return;
            if (_filling.Length < _filled + bytes.Length)
                Array.Resize(ref _filling, Math.Max(_filled + bytes.Length, (int)Math.Min(2L * _filling.Length, _most)));
            bytes.CopyTo(_filling.AsSpan(_filled));
            _filled += bytes.Length;
            if (_filled >= Worthwhile)
                Monitor.PulseAll(_gate);
        }
    }

    /// <summary>Asks for all that was written so far to reach the file, and does not wait for it.</summary>
    public void Flush()
    {
        lock (_gate)
        {
            _flush = true;
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>Waits until everything is in the file, and closes it.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _ended = true;
            Monitor.PulseAll(_gate);
        }
        _thread.Join();
    }

    private void Run()
    {
        GZipStream zip = new(_file, CompressionLevel.Fastest);
        bool ended = false;
        while (!ended)
        {
            int count;
            bool flush;
            lock (_gate)
            {
                while (_filled < Worthwhile && !_flush && !_ended)
                    Monitor.Wait(_gate);
                (_filling, _writing) = (_writing, _filling);
                (count, _filled) = (_filled, 0);
                (flush, _flush) = (_flush, false);
                ended = _ended;
                Monitor.PulseAll(_gate);
            }
            if (Error is not null)
                continue;
            Try(() =>
            {
                zip.Write(_writing, 0, count);
                if (flush)
                {
                    zip.Flush();
                    _file.Flush();
                }
            });
        }
        Try(zip.Dispose);
        Try(_file.Dispose);
    }

    /// <summary>A recording that cannot be written ends the recording, never the program.</summary>
    private void Try(Action write)
    {
        try
        {
            write();
        }
        catch (Exception e)
        {
            lock (_gate)
            {
                _error ??= e.Message;
                Monitor.PulseAll(_gate);
            }
        }
    }
}
