using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace CHT;

/// <summary>
/// A listening port. Accepts clients (through the <see cref="Guard"/>), hands out their reads and tells you when they
/// connect and disconnect. One per port: login, game and so on.
/// </summary>
public sealed class ChtServer : IDisposable
{
    private const int ProbeConnectMs = 5000, ProbeAcceptMs = 10000;

    private volatile Socket? _socket;
    private volatile bool _stopped = true;
    private readonly object _listenLock = new();
    private readonly ConcurrentDictionary<ChtConnection, byte> _connections = new();
    private readonly ConcurrentDictionary<int, byte> _probePorts = new();
    private Timer? _idleTimer, _listenTimer, _retryTimer;
    private int _checkingIdle, _checkingListen, _listenFailures;
    private long _lastAcceptTicks = DateTime.UtcNow.Ticks;

    /// <summary>Creates a server. Nothing listens until <see cref="Start"/>.</summary>
    public ChtServer(ChtServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        Options = options;
        Guard = new ConnectionGuard(options);
    }

    /// <summary>The settings this server was made with.</summary>
    public ChtServerOptions Options { get; }

    /// <summary>The connection limits, blocks and trusted addresses.</summary>
    public ConnectionGuard Guard { get; }

    /// <summary>Running totals.</summary>
    public ChtCounters Counters { get; } = new();

    /// <summary>The port actually bound (useful when the options asked for port 0).</summary>
    public int Port { get; private set; }

    /// <summary>True while the port is accepting connections.</summary>
    public bool Listening => !_stopped && _socket != null;

    /// <summary>Open connections.</summary>
    public ICollection<ChtConnection> Connections => _connections.Keys;

    /// <summary>
    /// Called for each new connection, before its first read. Set up your session here. A throw closes just this
    /// connection.
    /// </summary>
    public Action<ChtConnection>? OnConnect { get; set; }

    /// <summary>
    /// Makes the receive pipeline (cipher, handshake, framer) for a new connection. With it set, whole decrypted packets
    /// go to <see cref="OnPacket"/>. Leave it null to get raw reads through <see cref="OnReceive"/> instead.
    /// </summary>
    public Func<ChtConnection, PacketPipeline>? PipelineFactory { get; set; }

    /// <summary>Called with each whole packet when <see cref="PipelineFactory"/> is set. Runs on a network thread.</summary>
    public PacketHandler? OnPacket { get; set; }

    /// <summary>
    /// Called with each raw read when there's no pipeline: the connection's own buffer, valid only during the call.
    /// You handle the cipher and framing yourself (this is how CO2.1's GameServer.OnReceive works).
    /// </summary>
    public Action<ChtConnection, byte[], int>? OnReceive { get; set; }

    /// <summary>
    /// Called once per connection when it closes, after any packet of it that was being handled has finished. Can run
    /// on any thread, so post heavy cleanup to your game loop. <see cref="ChtConnection.Reason"/> says why.
    /// </summary>
    public Action<ChtConnection>? OnDisconnect { get; set; }

    #region Start and stop
    /// <summary>Opens the port and starts accepting. Calling it again after <see cref="Stop"/> opens it again.</summary>
    public void Start()
    {
        lock (_listenLock)
        {
            if (!_stopped && _socket != null)
                return;
            OpenSocket(); // throws if the port can't be opened, so the caller knows
            _stopped = false;
            _idleTimer ??= new Timer(_ => CheckIdle(), null, 5000, 5000);
            if (Options.ListenCheckSeconds > 0)
                _listenTimer ??= new Timer(_ => CheckListening(), null, Options.ListenCheckSeconds * 1000, Options.ListenCheckSeconds * 1000);
            BeginAccept();
        }
    }

    /// <summary>Stops accepting new connections. Players already connected stay connected.</summary>
    public void Stop()
    {
        lock (_listenLock)
        {
            _stopped = true;
            var socket = _socket;
            _socket = null;
            try { socket?.Close(); } catch (Exception) { }
        }
    }

    /// <summary>
    /// Stops accepting, asks every connection to flush and close, and waits up to <paramref name="timeout"/> for them to go.
    /// Returns true when all of them closed in time.
    /// </summary>
    public bool Shutdown(TimeSpan timeout)
    {
        Stop();
        foreach (var c in _connections.Keys)
            c.DisconnectAfterSend(DisconnectReason.Shutdown, "server: shutting down");
        var until = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (!_connections.IsEmpty && Environment.TickCount64 < until)
            Thread.Sleep(20);
        foreach (var c in _connections.Keys)
            c.Disconnect(DisconnectReason.Shutdown, "server: shutting down");
        return _connections.IsEmpty;
    }

    /// <summary>Shuts down (5 second flush) and frees the timers.</summary>
    public void Dispose()
    {
        Shutdown(TimeSpan.FromSeconds(5));
        _idleTimer?.Dispose();
        _listenTimer?.Dispose();
        _retryTimer?.Dispose();
        Guard.Dispose();
    }

    private void OpenSocket()
    {
        var socket = new Socket(Options.EndPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            // no ReuseAddress: on Windows it would let another program grab the same port
            if (OperatingSystem.IsWindows())
                socket.ExclusiveAddressUse = true;
            socket.NoDelay = Options.NoDelay; // accepted sockets inherit it
            // after the first start keep the port we got, so Stop/Start or a reopen doesn't move to a new one
            socket.Bind(Port == 0 ? Options.EndPoint : new IPEndPoint(Options.EndPoint.Address, Port));
            socket.Listen(Options.Backlog);
        }
        catch (Exception)
        {
            try { socket.Close(); } catch (Exception) { }
            throw;
        }
        Port = ((IPEndPoint)socket.LocalEndPoint!).Port;
        _socket = socket;
    }

    // closes the listening socket and opens a fresh one. connected players don't use it so they're not touched
    private void Reopen(string why)
    {
        lock (_listenLock)
        {
            if (_stopped) return;
            var old = _socket;
            _socket = null; // so the old socket's last callback knows it isn't current
            try { old?.Close(); } catch (Exception) { }
            try
            {
                OpenSocket();
            }
            catch (Exception e)
            {
                Options.Log.Error(Options.Name + ": port " + Port + " could not be reopened (trying again later)", e);
                return;
            }
            BeginAccept();
        }
        Options.Log.Event(Options.Name + ": listening port " + Port + " reopened (" + why + ").");
    }
    #endregion

    #region Accept
    private void BeginAccept()
    {
        // the listener is passed along so a callback from an old socket never touches a new one
        var listener = _socket;
        if (listener == null || _stopped) return;
        try
        {
            listener.BeginAccept(Accept, listener);
        }
        catch (ObjectDisposedException)
        {
            if (CanAccept(listener)) ThreadPool.QueueUserWorkItem(_ => Reopen("the listening socket was closed"));
        }
        catch (Exception e)
        {
            Options.Log.Error(Options.Name + ": could not wait for new connections (trying again in 1 s)", e);
            var timer = new Timer(_ => { if (CanAccept(listener)) BeginAccept(); }, null, 1000, Timeout.Infinite);
            Interlocked.Exchange(ref _retryTimer, timer)?.Dispose();
        }
    }

    private bool CanAccept(Socket listener) => !_stopped && listener == _socket;

    private void Accept(IAsyncResult result)
    {
        var listener = (Socket)result.AsyncState!;
        Socket? socket = null;
        try
        {
            socket = listener.EndAccept(result);
        }
        catch (ObjectDisposedException)
        {
            if (CanAccept(listener)) ThreadPool.QueueUserWorkItem(_ => Reopen("the listening socket was closed"));
            return;
        }
        catch (SocketException) { } // normal: the client gave up before we picked it up
        catch (Exception e) { Options.Log.Error("ERROR FINISHING ACCEPT ON " + Options.Name, e); }

        // wait for the next one straight away, before setting this one up (a key exchange takes a moment and a
        // crowd coming back after a restart shouldn't queue behind it)
        if (CanAccept(listener)) BeginAccept();
        if (socket == null) return;
        Interlocked.Exchange(ref _lastAcceptTicks, DateTime.UtcNow.Ticks);

        // read the address once. after a reset RemoteEndPoint throws, so every later check uses this copy
        IPEndPoint? remote;
        try { remote = socket.RemoteEndPoint as IPEndPoint; }
        catch (Exception) { remote = null; }
        if (remote == null || _stopped || IsProbe(remote))
        {
            try { socket.Close(); } catch (Exception) { }
            return;
        }

        ChtConnection? connection = null;
        string? countedIp = null;
        var countedTotal = false;
        try
        {
            if (!Guard.TryAdmit(remote, out countedIp, out countedTotal))
            {
                Interlocked.Increment(ref Counters._refused);
                socket.Close();
                return;
            }
            socket.NoDelay = Options.NoDelay;
            socket.ReceiveBufferSize = Options.ReceiveBufferSize;
            connection = new ChtConnection(this, socket, remote) { CountedIp = countedIp, CountedTotal = countedTotal };
            if (PipelineFactory != null)
                connection.Pipeline = PipelineFactory(connection);
            _connections.TryAdd(connection, 0);
            Interlocked.Increment(ref Counters._connections);
            Interlocked.Increment(ref Counters._accepted);
            OnConnect?.Invoke(connection);
            connection.Pipeline?.Handshake?.Start(connection);
            connection.BeginReceive();
        }
        catch (Exception e)
        {
            if (e is not SocketException and not ObjectDisposedException)
                Options.Log.Error("ERROR ACCEPTING CONNECTION ON " + Options.Name, e);
            if (connection != null)
                connection.Disconnect(DisconnectReason.HandlerError, "server: the connection could not be set up");
            else
                Guard.Release(countedIp, countedTotal);
            try { socket.Close(); } catch (Exception) { }
        }
    }
    #endregion

    #region Reads and closes (called by ChtConnection)
    internal void HandleRead(ChtConnection connection, byte[] buffer, int length)
    {
        var pipeline = connection.Pipeline;
        if (pipeline != null)
        {
            var handler = OnPacket;
            if (handler == null) return;
            pipeline.Process(connection, buffer, length, handler);
        }
        else
        {
            OnReceive?.Invoke(connection, buffer, length);
        }
    }

    internal void ConnectionClosed(ChtConnection connection)
    {
        _connections.TryRemove(connection, out _);
        if (Interlocked.Exchange(ref connection.Released, 1) == 0)
        {
            Guard.Release(connection.CountedIp, connection.CountedTotal);
            Interlocked.Decrement(ref Counters._connections);
        }
        try
        {
            OnDisconnect?.Invoke(connection);
        }
        catch (Exception e)
        {
            Options.Log.Error("ERROR DISCONNECTING " + connection, e);
        }
    }
    #endregion

    #region Idle check
    private void CheckIdle()
    {
        if (Interlocked.Exchange(ref _checkingIdle, 1) == 1) return;
        try
        {
            var isIdle = Options.IsIdle;
            var timeoutMs = Options.ReceiveTimeoutSeconds * 1000L;
            var cutoff = DateTime.UtcNow.AddSeconds(-Options.IdleSeconds);
            foreach (var c in _connections.Keys)
            {
                if (!c.Alive) { _connections.TryRemove(c, out _); continue; }
                if (timeoutMs > 0 && c.MillisecondsSinceReceive > timeoutMs)
                {
                    c.Disconnect(DisconnectReason.Idle, "server: nothing received for " + Options.ReceiveTimeoutSeconds + " s");
                    continue;
                }
                if (isIdle == null || c.ConnectedAt > cutoff) continue;
                bool idle;
                try { idle = isIdle(c); }
                catch (Exception) { idle = false; }
                if (idle)
                    c.Disconnect(DisconnectReason.Idle, "server: idle connection");
            }
        }
        catch (Exception e)
        {
            Options.Log.Error("ERROR CHECKING IDLE CONNECTIONS ON " + Options.Name, e);
        }
        finally
        {
            Interlocked.Exchange(ref _checkingIdle, 0);
        }
    }
    #endregion

    #region Listen check
    // every so often connect to our own port from 127.0.0.1 and make sure the accept loop picks it up. if it doesn't,
    // log why and reopen the port. otherwise a stuck listener just sits there and nobody new can log in
    private void CheckListening()
    {
        if (_stopped || Interlocked.Exchange(ref _checkingListen, 1) == 1) return;
        try
        {
            if (_socket == null)
            {
                Reopen("trying again after the port could not be opened");
                return;
            }
            if (Probe(out var problem))
            {
                if (_listenFailures > 0)
                    Options.Log.Event(Options.Name + ": accepting new connections again.");
                _listenFailures = 0;
                return;
            }
            if (_stopped) return;
            _listenFailures++;
            Options.Log.Event(string.Format("{0}: port {1} is NOT accepting new connections ({2}). Last connection accepted {3:0} s ago. Open connections: {4}. Reopening the port.",
                Options.Name, Port, problem, TimeSpan.FromTicks(DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastAcceptTicks)).TotalSeconds, _connections.Count));
            Reopen("listen check failed");
        }
        catch (Exception e)
        {
            Options.Log.Error("ERROR IN LISTEN CHECK ON " + Options.Name, e);
        }
        finally
        {
            Interlocked.Exchange(ref _checkingListen, 0);
        }
    }

    private bool Probe(out string? problem)
    {
        problem = null;
        var loopback = Options.EndPoint.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;
        using var probe = new Socket(loopback.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        probe.Bind(new IPEndPoint(loopback, 0));
        var localPort = ((IPEndPoint)probe.LocalEndPoint!).Port;
        _probePorts[localPort] = 0;
        try
        {
            var connect = probe.BeginConnect(new IPEndPoint(loopback, Port), null, null);
            if (!connect.AsyncWaitHandle.WaitOne(ProbeConnectMs))
            {
                problem = "a test connection from this PC got no answer in " + ProbeConnectMs / 1000 + " s";
                return false;
            }
            probe.EndConnect(connect);
            var waited = 0;
            while (_probePorts.ContainsKey(localPort))
            {
                if (_stopped) return true;
                if (waited >= ProbeAcceptMs)
                {
                    problem = "a test connection from this PC was not picked up in " + ProbeAcceptMs / 1000 + " s";
                    return false;
                }
                Thread.Sleep(100);
                waited += 100;
            }
            return true;
        }
        catch (SocketException e)
        {
            problem = "a test connection from this PC failed: " + e.SocketErrorCode;
            return false;
        }
        finally
        {
            _probePorts.TryRemove(localPort, out _);
        }
    }

    private bool IsProbe(IPEndPoint remote) =>
        !_probePorts.IsEmpty && IPAddress.IsLoopback(remote.Address) && _probePorts.TryRemove(remote.Port, out _);

    /// <summary>Runs the listen check now (for tests and admin tools). True when the port accepted a test connection.</summary>
    public bool CheckListeningNow(out string? problem) => Probe(out problem);
    #endregion
}
