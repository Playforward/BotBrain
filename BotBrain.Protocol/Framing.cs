using System.Buffers.Binary;

namespace BotBrain.Protocol;

/// <summary>Message types of the attach protocol (docs/ATTACH-PROTOCOL.md, section 4).</summary>
public enum MessageType : byte
{
    Hello = 1,
    Welcome = 2,
    Seats = 3,
    SeatTake = 4,
    SeatLeave = 5,
    Phase = 6,
    Choice = 7,
    ChoiceReply = 8,
    Observe = 9,
    Act = 10,
    Event = 11,
    Rate = 12,
    Bye = 13,
    /// <summary>Body to brain: the match's goals (<see cref="GoalsMessage"/>).</summary>
    Objectives = 14,
    Players = 15,
    /// <summary>Body to brain (agreed 2026-12-11): one seat's progression, owned items and current custom loadouts (<see cref="LoadoutStateMessage"/>).</summary>
    LoadoutState = 16,
    /// <summary>Brain to body (agreed 2026-12-11): purchases, upgrades, profile picks and custom loadouts for one seat (<see cref="LoadoutUpdateMessage"/>).</summary>
    LoadoutUpdate = 17,
    /// <summary>Body to brain: runtime state updates for declared nav barriers and transient dynamic obstacles (<see cref="NavBarriersMessage"/>).</summary>
    NavBarriers = 18,
}

/// <summary>
/// Frames on a stream: u32 length (type + payload), u8 type, payload.
/// Little-endian. One reader and any number of writers.
/// </summary>
public sealed class FrameStream(Stream stream) : IDisposable
{
    public const int MaxFrame = 16 * 1024 * 1024;

    private readonly Lock _writeLock = new();
    private readonly byte[] _header = new byte[5];
    private byte[] _readBuffer = new byte[64 * 1024];
    private byte[] _writeBuffer = new byte[64 * 1024];
    /// <summary>Bytes taken off the stream to look ahead (<see cref="HasQueued">) and not read yet: <see cref="Read"/> takes these first. Empty unless something looks ahead.</summary>
    private byte[] _ahead = [];
    private int _aheadStart, _aheadEnd;

    public void Write(MessageType type, ReadOnlySpan<byte> payload)
    {
        if ((long)payload.Length + 1 > MaxFrame)
            throw new InvalidDataException($"frame length {(long)payload.Length + 1} exceeds MaxFrame ({MaxFrame})");
        lock (_writeLock)
        {
            int total = payload.Length + 5;
            if (_writeBuffer.Length < total)
                _writeBuffer = new byte[Math.Max(total, _writeBuffer.Length * 2)];
            BinaryPrimitives.WriteUInt32LittleEndian(_writeBuffer, (uint)(payload.Length + 1));
            _writeBuffer[4] = (byte)type;
            payload.CopyTo(_writeBuffer.AsSpan(5));
            stream.Write(_writeBuffer, 0, total);
            stream.Flush();
        }
    }

    public void WriteJson<T>(MessageType type, T value) => Write(type, Json.Encode(value));

    /// <summary>
    /// Reads the next frame. Returns false on a clean end of stream. The
    /// payload is only valid until the next call.
    /// </summary>
    public bool Read(out MessageType type, out ReadOnlyMemory<byte> payload)
    {
        type = 0;
        payload = default;
        if (!Fill(_header, 5, allowEnd: true))
            return false;
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(_header);
        if (length < 1 || length > MaxFrame)
            throw new InvalidDataException($"frame length {length} out of range");
        type = (MessageType)_header[4];
        int size = (int)length - 1;
        if (_readBuffer.Length < size)
            _readBuffer = new byte[Math.Max(size, _readBuffer.Length * 2)];
        Fill(_readBuffer, size, allowEnd: false);
        payload = _readBuffer.AsMemory(0, size);
        return true;
    }

    /// <summary>
    /// Whether a whole frame of <paramref name="wanted"/> has already arrived behind the frame last read, with no
    /// <paramref name="barrier"/> before it. Takes nothing out of turn (every frame is still read in order) and never
    /// waits: a frame that is only partly there does not count. Only for the reader. False on a stream that cannot say
    /// what has arrived. Does not touch the payload of the frame last read.
    /// </summary>
    public bool HasQueued(MessageType wanted, MessageType barrier)
    {
        int at = _aheadStart;
        while (true)
        {
            while (_aheadEnd - at >= 5)
            {
                uint length = BinaryPrimitives.ReadUInt32LittleEndian(_ahead.AsSpan(at));
                if (length < 1 || length > MaxFrame)
                    return false; // Read says what is wrong with it, in its turn
                if (_aheadEnd - at < 4 + (int)length)
                    break;
                MessageType type = (MessageType)_ahead[at + 4];
                if (type == barrier)
                    return false;
                if (type == wanted)
                    return true;
                at += 4 + (int)length;
            }
            if (stream is not System.Net.Sockets.NetworkStream { DataAvailable: true })
                return false;
            if (_aheadStart > 0)
            {
                _ahead.AsSpan(_aheadStart, _aheadEnd - _aheadStart).CopyTo(_ahead);
                (at, _aheadEnd, _aheadStart) = (at - _aheadStart, _aheadEnd - _aheadStart, 0);
            }
            if (_aheadEnd == _ahead.Length)
                Array.Resize(ref _ahead, Math.Max(64 * 1024, _ahead.Length * 2));
            int got = stream.Read(_ahead, _aheadEnd, _ahead.Length - _aheadEnd);
            if (got == 0)
                return false; // the other side has closed: Read finds that out too
            _aheadEnd += got;
        }
    }

    /// <summary>What the look ahead took first, then the stream.</summary>
    private int Take(byte[] buffer, int at, int count)
    {
        int ready = Math.Min(count, _aheadEnd - _aheadStart);
        if (ready <= 0)
            return stream.Read(buffer, at, count);
        _ahead.AsSpan(_aheadStart, ready).CopyTo(buffer.AsSpan(at));
        _aheadStart += ready;
        if (_aheadStart == _aheadEnd)
            _aheadStart = _aheadEnd = 0;
        return ready;
    }

    private bool Fill(byte[] buffer, int count, bool allowEnd)
    {
        int got = 0;
        while (got < count)
        {
            int n = Take(buffer, got, count - got);
            if (n == 0)
            {
                if (got == 0 && allowEnd)
                    return false;
                throw new EndOfStreamException("stream ended inside a frame");
            }
            got += n;
        }
        return true;
    }

    public void Dispose() => stream.Dispose();
}
