using System.Buffers.Binary;

namespace CHT.Core;

/// <summary>Frames packets whose first two bytes contain the total packet length.</summary>
/// <remarks>This is a common Conquer Online packet layout. Confirm the exact framing rules for the target client revision.</remarks>
public sealed class LengthPrefixPacketFramer : IPacketFramer
{
    private readonly bool _bigEndian;

    /// <param name="bigEndian">Set true when the packet length is stored in network byte order.</param>
    public LengthPrefixPacketFramer(bool bigEndian = false) => _bigEndian = bigEndian;

    public int GetPacketLength(ReadOnlySpan<byte> bufferedData)
    {
        if (bufferedData.Length < 2) return 0;
        return _bigEndian
            ? BinaryPrimitives.ReadUInt16BigEndian(bufferedData)
            : BinaryPrimitives.ReadUInt16LittleEndian(bufferedData);
    }
}
