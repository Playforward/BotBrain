using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Manages `.bbrec` match recording I/O (gzip stream framing, reusable packing buffer,
/// header/JSON/binary block emission, periodic flush, and safe disposal).
/// </summary>
internal sealed class MatchRecorder : IDisposable
{
    public const uint RecordingMagic = 0x43524242; // "BBRC"
    public const byte BlockFloors = 9;
    /// <summary>What each bot is thinking, twice a second (World.Recording.cs).</summary>
    public const byte BlockThought = 15;
    /// <summary>Per-team enemy flow heat cells, every few seconds (ShooterModule.Flow.cs).</summary>
    public const byte BlockFlow = 19;
    /// <summary>Canopy landing zones, climbers, swimmers and vaults in flight, once a second; and the map's ladder and vault links once (NavigationSystem.Traversal.cs).</summary>
    public const byte BlockTraversal = 20;
    /// <summary>Inbound and outbound non-verbal tactical callouts and assigned responder slots (CalloutSystem.cs).</summary>
    public const byte BlockCallout = 21;
    /// <summary>Static soft-concealment volumes emitted once at match start (World.Recording.cs).</summary>
    public const byte BlockConcealment = 22;

    private Stream? _recording;
    private FileStream? _recordingFile;
    private byte[] _buffer = new byte[64 * 1024];
    private int _recordEvery = 1;
    private uint _recordedFrames;
    private double _flushAt;

    private LiveFeed? _live;

    public string? RecordingPath { get; private set; }
    public string? RecordingError { get; private set; }

    /// <summary>True while anything takes the match's blocks: a file, a live inspector stream, or both.</summary>
    public bool IsActive => _recording is not null || _live is not null;

    /// <summary>
    /// True when the thought block is worth working out: the match is being recorded to a file,
    /// or someone is watching it live right now.
    /// </summary>
    public bool WantsThoughts => _recording is not null || (_live?.HasViewers ?? false);

    /// <summary>
    /// Starts the match's recording into a file in <paramref name="recordDirectory"/> (null for no
    /// file), and its live stream into <paramref name="live"/> (null for none). Both get the same bytes,
    /// the file gzipped.
    /// </summary>
    public void Start(
        string? recordDirectory,
        byte[] headerJson,
        byte[] raster,
        byte[]? lower,
        string safeTitle,
        string safeMapId,
        int worldId,
        LiveFeed? live = null)
    {
        byte[] preamble = new byte[12 + headerJson.Length + raster.Length + (lower is null ? 0 : 5 + lower.Length)];
        BinaryPrimitives.WriteUInt32LittleEndian(preamble, RecordingMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(preamble.AsSpan(4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(preamble.AsSpan(8), headerJson.Length);
        int o = 12;
        headerJson.CopyTo(preamble, o);
        o += headerJson.Length;
        raster.CopyTo(preamble, o);
        o += raster.Length;
        if (lower is not null)
        {
            preamble[o] = BlockFloors;
            BinaryPrimitives.WriteInt32LittleEndian(preamble.AsSpan(o + 1), lower.Length);
            lower.CopyTo(preamble, o + 5);
        }
        if (live is not null)
        {
            _live = live;
            live.SetPreamble(preamble);
        }
        if (string.IsNullOrEmpty(recordDirectory))
            return;
        try
        {
            string folder = Path.GetFullPath(recordDirectory);
            Directory.CreateDirectory(folder);
            string name = $"{safeTitle}-{safeMapId}-{DateTime.Now:yyyyMMdd-HHmmss}-w{worldId}.bbrec";
            RecordingPath = Path.Combine(folder, name);
            _recordingFile = new FileStream(RecordingPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            _recording = new GZipStream(_recordingFile, CompressionLevel.Fastest);
            _recording.Write(preamble);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            StopFile(e.Message);
        }
    }

    public bool ShouldRecordFrame(int recordEveryTicks, int entityCount)
    {
        if (!IsActive)
            return false;
        if (_recordedFrames == 0)
            _recordEvery = recordEveryTicks > 0 ? recordEveryTicks : entityCount > 64 ? 3 : 1;
        return _recordedFrames++ % (uint)_recordEvery == 0;
    }

    public Span<byte> GetBuffer(int size)
    {
        if (_buffer.Length < size)
            _buffer = new byte[Math.Max(size, _buffer.Length * 2)];
        return _buffer;
    }

    public void WriteBlock(int length)
    {
        _live?.Append(_buffer.AsSpan(0, length));
        try
        {
            _recording?.Write(_buffer, 0, length);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            StopFile(e.Message);
        }
    }

    public void WriteJson(byte kind, object value)
    {
        if (!IsActive)
            return;
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(value, Json.Options);
        byte[] block = new byte[5 + payload.Length];
        block[0] = kind;
        BinaryPrimitives.WriteInt32LittleEndian(block.AsSpan(1), payload.Length);
        payload.CopyTo(block, 5);
        _live?.Append(block);
        WriteFile(block);
    }

    private void WriteFile(byte[] block)
    {
        if (_recording is null)
            return;
        try
        {
            _recording.Write(block);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            StopFile(e.Message);
        }
    }

    public void FlushIfDue(double now)
    {
        if (_recording is null || now < _flushAt)
            return;
        _flushAt = now + 5;
        try
        {
            _recording.Flush();
            _recordingFile?.Flush();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            StopFile(e.Message);
        }
    }

    /// <summary>Ends the match: the file is finished and the live stream closed.</summary>
    public void Stop(string? error)
    {
        StopFile(error);
        LiveFeed? live = _live;
        _live = null;
        live?.Close();
    }

    /// <summary>Stops writing the file (a write failed, or the match ended); the live stream goes on.</summary>
    private void StopFile(string? error)
    {
        RecordingError ??= error;
        Stream? stream = _recording;
        FileStream? file = _recordingFile;
        _recording = null;
        _recordingFile = null;
        try
        {
            stream?.Dispose();
            file?.Dispose();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            RecordingError ??= e.Message;
        }
    }

    public void Dispose() => Stop(null);

    public static string SanitizeFilePart(string text)
    {
        StringBuilder safe = new();
        foreach (char c in text)
            safe.Append(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' ? c : '_');
        return safe.Length == 0 ? "match" : safe.ToString();
    }
}
