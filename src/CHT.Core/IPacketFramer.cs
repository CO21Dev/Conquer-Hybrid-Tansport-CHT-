namespace CHT.Core;

/// <summary>Extracts complete application packets from a TCP byte stream.</summary>
public interface IPacketFramer
{
    /// <summary>Returns the length of the first packet, or zero when more bytes are required.</summary>
    int GetPacketLength(ReadOnlySpan<byte> bufferedData);
}
