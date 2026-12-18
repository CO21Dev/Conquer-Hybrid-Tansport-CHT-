using CHT.Core;

namespace CHT.Conquer;

/// <summary>Packet framer for Conquer Online clients using a two-byte total-length header.</summary>
/// <remarks>Validate byte order and length semantics against the exact client revision being supported.</remarks>
public sealed class ConquerPacketFramer : IPacketFramer
{
    private readonly LengthPrefixPacketFramer _inner;
    public ConquerPacketFramer(bool bigEndianLength = false) => _inner = new LengthPrefixPacketFramer(bigEndianLength);
    public int GetPacketLength(ReadOnlySpan<byte> bufferedData) => _inner.GetPacketLength(bufferedData);
}
