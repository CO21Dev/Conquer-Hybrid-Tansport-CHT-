using System.Buffers;
using System.Buffers.Binary;
using CHT;

namespace CHT.Conquer;

/// <summary>
/// Conquer packet framing: a little-endian ushort length at the start, then the type. Game packets in the Blowfish
/// patches also carry an 8 byte "TQClient" seal at the end that the length doesn't count, so pass sealLength 8 there.
/// </summary>
public sealed class ConquerFramer : IPacketFramer
{
    /// <summary>Login server framing: no seal.</summary>
    public static readonly ConquerFramer Login = new(0);

    /// <summary>Game server framing for the Blowfish patches: 8 byte seal after each packet.</summary>
    public static readonly ConquerFramer Game = new(8);

    /// <summary>Creates a framer.</summary>
    /// <param name="sealLength">Bytes after each packet that its length field doesn't count (0 or 8).</param>
    public ConquerFramer(int sealLength)
    {
        if (sealLength < 0) throw new ArgumentOutOfRangeException(nameof(sealLength));
        SealLength = sealLength;
    }

    /// <summary>Bytes after each packet that its length field doesn't count.</summary>
    public int SealLength { get; }

    /// <inheritdoc />
    public OperationStatus TryGetPacketLength(ReadOnlySpan<byte> data, out int length)
    {
        length = 0;
        if (data.Length < 4) // length + type
            return OperationStatus.NeedMoreData;
        var declared = BinaryPrimitives.ReadUInt16LittleEndian(data);
        if (declared < 4)
            return OperationStatus.InvalidData;
        length = declared + SealLength;
        return OperationStatus.Done;
    }
}

/// <summary>The 8 byte seals at the end of game packets.</summary>
public static class ConquerSeal
{
    /// <summary>"TQServer", on packets the server sends.</summary>
    public static ReadOnlySpan<byte> Server => "TQServer"u8;

    /// <summary>"TQClient", on packets the client sends.</summary>
    public static ReadOnlySpan<byte> Client => "TQClient"u8;

    /// <summary>Writes "TQServer" over the last 8 bytes of <paramref name="packet"/>.</summary>
    public static void WriteServer(Span<byte> packet) => Server.CopyTo(packet[^8..]);

    /// <summary>True when the last 8 bytes of <paramref name="packet"/> are "TQClient".</summary>
    public static bool HasClientSeal(ReadOnlySpan<byte> packet) => packet.Length >= 8 && packet[^8..].SequenceEqual(Client);
}
