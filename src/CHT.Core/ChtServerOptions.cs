using System.Net;

namespace CHT;

/// <summary>Settings for one listening port. The defaults are CO2.1's values for its game port.</summary>
public sealed class ChtServerOptions
{
    /// <summary>The name used in log lines, for example "Game" or "Login".</summary>
    public string Name { get; init; } = "Server";
    /// <summary>The address and port to listen on.</summary>
    public required IPEndPoint EndPoint { get; init; }
    /// <summary>Connections that may wait to be accepted (CO2.1 Rev 58: 1000, for a crowd reconnecting after a restart).</summary>
    public int Backlog { get; init; } = 1000;
    /// <summary>Receive buffer per connection (CO2.1: 4 KB game, 1 KB login).</summary>
    public int ReceiveBufferSize { get; init; } = 4096;
    /// <summary>A client that stops reading is dropped once this many bytes wait for it.</summary>
    public int MaxPendingSendBytes { get; init; } = 1024 * 1024;
    /// <summary>Connections open at once on this port. 0 = no limit.</summary>
    public int MaxConnections { get; init; }
    /// <summary>Connections one address may have open at once. 0 = no limit.</summary>
    public int MaxOpenPerIp { get; init; } = 10;
    /// <summary>New connections one address may make per minute before it is blocked. 0 = no limit.</summary>
    public int MaxConnectionsPerMinute { get; init; } = 10;
    /// <summary>How long an address that went over <see cref="MaxConnectionsPerMinute"/> stays blocked.</summary>
    public TimeSpan BlockDuration { get; init; } = TimeSpan.FromMinutes(30);
    /// <summary>When true, this PC and private LAN addresses skip every limit (handy for testing several clients).</summary>
    public bool ExemptLocalAndLan { get; init; } = true;
    /// <summary>
    /// Asked every 5 seconds about each connection older than <see cref="IdleSeconds"/>; true closes it.
    /// Null = no idle check. CO2.1 uses it to drop connections that never finish the key exchange.
    /// </summary>
    public Func<ChtConnection, bool>? IsIdle { get; init; }
    /// <summary>The age a connection must reach before <see cref="IsIdle"/> is asked.</summary>
    public int IdleSeconds { get; init; } = 30;
    /// <summary>Close a connection that has sent nothing for this many seconds. 0 = off.</summary>
    public int ReceiveTimeoutSeconds { get; init; }
    /// <summary>
    /// How often the server connects to its own port to check the accept loop still works, reopening the port when it
    /// does not (CO2.1 Rev 88). 0 = off.
    /// </summary>
    public int ListenCheckSeconds { get; init; } = 30;
    /// <summary>How long <see cref="ChtConnection.DisconnectAfterSend(string?)"/> waits for queued bytes before closing anyway.</summary>
    public TimeSpan FlushTimeout { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>
    /// After the last bytes went out, how long to wait for the client to hang up its side before closing anyway.
    /// </summary>
    public TimeSpan CloseTimeout { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>
    /// How long <see cref="ChtServer.Shutdown"/> waits for <see cref="ChtServer.OnDisconnect"/> handlers that are still
    /// running (saving players) once every connection is closed.
    /// </summary>
    public TimeSpan ShutdownSaveTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Send small packets at once instead of waiting to fill a segment (CO2.1: on).</summary>
    public bool NoDelay { get; init; } = true;
    /// <summary>Where log lines go.</summary>
    public IChtLog Log { get; init; } = ConsoleChtLog.Instance;

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(EndPoint);
        ArgumentNullException.ThrowIfNull(Log);
        if (Backlog < 1) throw new ArgumentOutOfRangeException(nameof(Backlog));
        if (ReceiveBufferSize < 256) throw new ArgumentOutOfRangeException(nameof(ReceiveBufferSize));
        if (MaxPendingSendBytes < 1024) throw new ArgumentOutOfRangeException(nameof(MaxPendingSendBytes));
        if (MaxConnections < 0 || MaxOpenPerIp < 0 || MaxConnectionsPerMinute < 0) throw new ArgumentOutOfRangeException(nameof(MaxConnections));
        if (IdleSeconds < 1) throw new ArgumentOutOfRangeException(nameof(IdleSeconds));
        if (ReceiveTimeoutSeconds < 0) throw new ArgumentOutOfRangeException(nameof(ReceiveTimeoutSeconds));
        if (ListenCheckSeconds < 0) throw new ArgumentOutOfRangeException(nameof(ListenCheckSeconds));
        if (FlushTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(FlushTimeout));
        if (CloseTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(CloseTimeout));
        if (ShutdownSaveTimeout < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(ShutdownSaveTimeout));
    }
}
