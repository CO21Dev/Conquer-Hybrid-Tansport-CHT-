using System.Net;

namespace CHT.Core;

/// <summary>Controls listener and per-connection resource limits.</summary>
public sealed class ChtServerOptions
{
    public required IPEndPoint EndPoint { get; init; }
    public required IPacketFramer PacketFramer { get; init; }
    public int ReceiveBufferSize { get; init; } = 16 * 1024;
    public int MaxPacketSize { get; init; } = 64 * 1024;
    public int MaxBufferedBytesPerClient { get; init; } = 256 * 1024;
    public int MaxPendingSendBytesPerClient { get; init; } = 1024 * 1024;
    public int Backlog { get; init; } = 512;
    public bool NoDelay { get; init; } = true;

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(EndPoint);
        ArgumentNullException.ThrowIfNull(PacketFramer);
        if (ReceiveBufferSize < 256) throw new ArgumentOutOfRangeException(nameof(ReceiveBufferSize));
        if (MaxPacketSize < 2) throw new ArgumentOutOfRangeException(nameof(MaxPacketSize));
        if (MaxBufferedBytesPerClient < MaxPacketSize) throw new ArgumentOutOfRangeException(nameof(MaxBufferedBytesPerClient));
        if (MaxPendingSendBytesPerClient < 1) throw new ArgumentOutOfRangeException(nameof(MaxPendingSendBytesPerClient));
        if (Backlog < 1) throw new ArgumentOutOfRangeException(nameof(Backlog));
    }
}
