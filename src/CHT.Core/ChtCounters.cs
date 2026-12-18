namespace CHT;

/// <summary>Running totals for one server, safe to read from any thread.</summary>
public sealed class ChtCounters
{
    internal long _connections, _accepted, _refused, _bytesIn, _bytesOut, _packetsOut;

    /// <summary>Connections open now.</summary>
    public long Connections => Interlocked.Read(ref _connections);
    /// <summary>Connections accepted since start.</summary>
    public long Accepted => Interlocked.Read(ref _accepted);
    /// <summary>Connections refused by the guard (rate, per-IP or total limit).</summary>
    public long Refused => Interlocked.Read(ref _refused);
    /// <summary>Bytes received.</summary>
    public long BytesIn => Interlocked.Read(ref _bytesIn);
    /// <summary>Bytes handed to sockets.</summary>
    public long BytesOut => Interlocked.Read(ref _bytesOut);
    /// <summary>Packets sent (as counted by callers of Send).</summary>
    public long PacketsOut => Interlocked.Read(ref _packetsOut);
}
