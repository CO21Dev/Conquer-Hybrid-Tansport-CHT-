using System.Buffers;
using System.Net;
using System.Net.Sockets;

namespace CHT;

/// <summary>One TCP connection: reads, an ordered send queue, and close-once handling.</summary>
public class ChtConnection
{
    private readonly ChtServer? _server;
    private readonly byte[] _buffer;
    private readonly AsyncCallback _receiveCallback, _sendCallback;
    private readonly object _sendGate = new();
    private readonly Queue<SendState> _sendQueue = new();
    private bool _sending;
    private int _pendingSend, _inFlight, _closing, _raised, _reasonSet, _alive = 1;
    private int _busy = 1; // 1 while OnConnect or a read is being handled. starts at 1 because the server sets us up first
    private Timer? _closeTimer;
    private long _lastReceived = Environment.TickCount64;

    // what a send in progress needs when it finishes. follows a batch while it goes out in pieces.
    private sealed class SendState
    {
        public required byte[] Data;
        public int Length;
        public int Sent;
        public byte[]? Pooled;
    }

    internal string? CountedIp;
    internal bool CountedTotal;
    internal int Released;

    internal ChtConnection(ChtServer server, Socket socket, IPEndPoint remoteEndPoint)
    {
        _server = server;
        Socket = socket;
        RemoteEndPoint = remoteEndPoint;
        _buffer = new byte[server.Options.ReceiveBufferSize];
        _receiveCallback = Receive;
        _sendCallback = EndSend;
    }

    /// <summary>
    /// For a connection with no socket here, like a player whose socket lives in another process. Override
    /// <see cref="SendRaw"/> and <see cref="Disconnect(DisconnectReason, string?)"/> to route them yourself.
    /// </summary>
    protected ChtConnection(IPEndPoint remoteEndPoint)
    {
        RemoteEndPoint = remoteEndPoint;
        _buffer = Array.Empty<byte>();
        _receiveCallback = Receive;
        _sendCallback = EndSend;
    }

    /// <summary>The socket, or null for a connection made with the protected constructor.</summary>
    public Socket? Socket { get; }

    /// <summary>The server that accepted this connection.</summary>
    public ChtServer? Server => _server;

    /// <summary>The client's address, read once when it was accepted (the live one throws after a reset).</summary>
    public IPEndPoint RemoteEndPoint { get; }

    /// <summary>When the connection was accepted (UTC).</summary>
    public DateTime ConnectedAt { get; } = DateTime.UtcNow;

    /// <summary>Your own object for this connection, like the player or account.</summary>
    public object? State { get; set; }

    /// <summary>True until the connection closes.</summary>
    public bool Alive => Volatile.Read(ref _alive) == 1;

    // DisconnectAfterSend was called: no new sends, and nothing the client sends counts anymore
    internal bool Closing => Volatile.Read(ref _closing) != 0;

    /// <summary>Why the connection closed, once it has.</summary>
    public DisconnectReason Reason { get; private set; }

    /// <summary>The close reason as text, for logs. Null when the other end just closed it.</summary>
    public string? CloseReason { get; private set; }

    /// <summary>The receive side (cipher, handshake, framing), or null when the server hands out raw reads.</summary>
    public PacketPipeline? Pipeline { get; set; }

    /// <summary>
    /// Held while encrypting and queueing a send, so bytes hit the wire in the order the cipher saw them. Take it too
    /// when changing the cipher's key.
    /// </summary>
    public object SendLock { get; } = new();

    /// <summary>Bytes handed to the socket that it hasn't finished sending.</summary>
    public int PendingSend => Volatile.Read(ref _pendingSend);

    /// <summary>True while a send is still with the socket.</summary>
    public bool SendInFlight => Volatile.Read(ref _inFlight) > 0;

    /// <summary>
    /// Called each time the last send in flight finishes. This can happen inside your own <see cref="Send"/> call (the
    /// socket often takes the bytes right away), so don't wait on game locks in here.
    /// </summary>
    public Action? SendDrained { get; set; }

    /// <summary>Milliseconds since the client last sent anything.</summary>
    public long MillisecondsSinceReceive => Environment.TickCount64 - Interlocked.Read(ref _lastReceived);

    #region Receive
    // the server calls this when OnConnect is done and reading can start
    internal void SetupDone()
    {
        NotBusy();
        if (Alive) BeginReceive();
    }

    private void BeginReceive()
    {
        try
        {
            // a read that finishes right away (data was already waiting) is handled here in the loop. doing it in the
            // callback nests one read inside the next, and a client that floods us runs the thread out of stack
            while (true)
            {
                var result = Socket!.BeginReceive(_buffer, 0, _buffer.Length, SocketFlags.None, _receiveCallback, null);
                if (!result.CompletedSynchronously || !HandleReceive(result))
                    return;
            }
        }
        catch (SocketException) { Closed(DisconnectReason.Remote, null); }
        catch (ObjectDisposedException) { Closed(DisconnectReason.Remote, null); }
        catch (Exception e)
        {
            // anything escaping a socket callback would kill the process
            _server?.Options.Log.Error("ERROR IN RECEIVE FROM " + this, e);
            Disconnect(DisconnectReason.HandlerError, "server: could not read from the client");
        }
    }

    private void Receive(IAsyncResult result)
    {
        if (result.CompletedSynchronously)
            return; // the loop in BeginReceive has this one
        if (HandleReceive(result))
            BeginReceive();
    }

    // finishes one read and hands the bytes on. true when the next read should start
    private bool HandleReceive(IAsyncResult result)
    {
        var server = _server;
        if (Socket == null || server == null) return false;
        try
        {
            var length = Socket.EndReceive(result, out var error);
            if (!Alive) return false;
            if (error != SocketError.Success || length <= 0)
            {
                // a failed read closes at once instead of hanging until some ping timeout
                Closed(DisconnectReason.Remote, null);
                return false;
            }
            Interlocked.Exchange(ref _lastReceived, Environment.TickCount64);
            Interlocked.Add(ref server.Counters._bytesIn, length);
            if (Closing)
                return true; // on its way out: read and throw away until the client hangs up (see FinishClose)
            // the next read only starts after this one is handled, so working on _buffer in place is safe
            Interlocked.Exchange(ref _busy, 1);
            try
            {
                // look again now that we're marked busy: it could have closed (and told the host) just before that
                if (Alive)
                    server.HandleRead(this, _buffer, length);
            }
            finally
            {
                NotBusy();
            }
            return Alive;
        }
        catch (SocketException) { Closed(DisconnectReason.Remote, null); }
        catch (ObjectDisposedException) { Closed(DisconnectReason.Remote, null); }
        catch (Exception e)
        {
            // anything escaping a socket callback would kill the process
            server.Options.Log.Error("ERROR IN RECEIVE FROM " + this, e);
            Disconnect(DisconnectReason.HandlerError, "server: error handling data from the client");
        }
        return false;
    }

    private void NotBusy()
    {
        Interlocked.Exchange(ref _busy, 0);
        if (!Alive) TryRaiseClosed();
    }
    #endregion

    #region Send
    /// <summary>
    /// Encrypts (when the pipeline has a cipher) and sends one or more whole packets. The bytes are copied, so the
    /// caller can reuse its buffer. Returns false when the connection is closed or closing; never throws for that.
    /// </summary>
    /// <param name="packets">One packet, or several back to back.</param>
    /// <param name="count">How many packets are in <paramref name="packets"/> (for the counters only).</param>
    public bool Send(ReadOnlySpan<byte> packets, int count = 1)
    {
        if (packets.IsEmpty || !Alive || Closing)
            return false;
        lock (SendLock)
        {
            var copy = ArrayPool<byte>.Shared.Rent(packets.Length);
            packets.CopyTo(copy);
            // CFB is a stream cipher: one batch encrypts to the same bytes as one packet at a time
            Pipeline?.Cipher?.Encrypt(copy.AsSpan(0, packets.Length));
            return SendRaw(copy, packets.Length, count, pooled: true);
        }
    }

    /// <summary>
    /// Queues bytes exactly as given (already encrypted, or a plain protocol). With <paramref name="pooled"/> the array
    /// came from <see cref="ArrayPool{T}.Shared"/> and goes back there once sent, so don't touch it afterwards.
    /// If you encrypt yourself, do it and call this inside <see cref="SendLock"/>.
    /// </summary>
    public virtual bool SendRaw(byte[] buffer, int length, int packets, bool pooled)
    {
        var server = _server;
        if (!Alive || Closing || server == null)
        {
            if (pooled) ArrayPool<byte>.Shared.Return(buffer);
            return false;
        }
        var state = new SendState { Data = buffer, Length = length, Pooled = pooled ? buffer : null };
        Interlocked.Increment(ref _inFlight); // before BeginSend: it can finish before it returns
        if (Closing)
        {
            // DisconnectAfterSend got in between. either it saw us in flight and left the closing to us, or we see it here
            if (pooled) ArrayPool<byte>.Shared.Return(buffer);
            if (Interlocked.Decrement(ref _inFlight) == 0) FinishClose();
            return false;
        }
        if (Interlocked.Add(ref _pendingSend, length) > server.Options.MaxPendingSendBytes)
        {
            Interlocked.Add(ref _pendingSend, -length);
            if (state.Pooled != null) ArrayPool<byte>.Shared.Return(state.Pooled);
            Interlocked.Decrement(ref _inFlight);
            Disconnect(DisconnectReason.SendOverflow,
                "server: the client stopped reading (" + PendingSend / 1024 + " KB waiting to be sent to it)");
            return false;
        }
        Interlocked.Add(ref server.Counters._bytesOut, length);
        Interlocked.Add(ref server.Counters._packetsOut, packets);
        lock (_sendGate)
        {
            if (_sending)
            {
                _sendQueue.Enqueue(state); // the batch in front starts it when it's out
                return true;
            }
            _sending = true;
        }
        if (!StartRest(state))
            Complete(state, false);
        return true;
    }

    /// <summary>Starts a send. Virtual so tests can make the socket take only part of the bytes.</summary>
    protected virtual IAsyncResult BeginSendCore(byte[] buffer, int offset, int count, AsyncCallback callback, object state) =>
        Socket!.BeginSend(buffer, offset, count, SocketFlags.None, callback, state);

    /// <summary>Finishes a send and returns how many bytes the socket took.</summary>
    protected virtual int EndSendCore(IAsyncResult result) => Socket!.EndSend(result);

    private void EndSend(IAsyncResult result)
    {
        var state = (SendState)result.AsyncState!;
        var more = false;
        try
        {
            // the socket can take less than we asked for. the rest has to go out too or the client's cipher falls out of step
            var sent = EndSendCore(result);
            if (sent < 0 || sent > state.Length - state.Sent)
                throw new InvalidOperationException("the socket reported " + sent + " bytes sent with " + (state.Length - state.Sent) + " left");
            state.Sent += sent;
            Interlocked.Add(ref _pendingSend, -sent);
            if (state.Sent < state.Length)
            {
                if (sent == 0) throw new SocketException((int)SocketError.ConnectionReset);
                more = Alive;
            }
        }
        catch (SocketException) { Closed(DisconnectReason.Remote, null); }
        catch (ObjectDisposedException) { Closed(DisconnectReason.Remote, null); }
        catch (Exception e)
        {
            _server?.Options.Log.Error("ERROR IN SEND TO " + this, e);
            Closed(DisconnectReason.HandlerError, "server: send failed");
        }
        // carrying on inline from a synchronous completion would nest calls, so go through the pool
        if (more)
        {
            if (result.CompletedSynchronously)
            {
                ThreadPool.UnsafeQueueUserWorkItem(s => { if (!StartRest(s)) Complete(s, false); }, state, false);
                return;
            }
            if (StartRest(state))
                return; // the next EndSend owns the state now
        }
        Complete(state, result.CompletedSynchronously);
    }

    private bool StartRest(SendState state)
    {
        try
        {
            BeginSendCore(state.Data, state.Sent, state.Length - state.Sent, _sendCallback, state);
            return true;
        }
        catch (SocketException) { Closed(DisconnectReason.Remote, null); }
        catch (ObjectDisposedException) { Closed(DisconnectReason.Remote, null); }
        catch (Exception e)
        {
            _server?.Options.Log.Error("ERROR IN SEND TO " + this, e);
            Closed(DisconnectReason.HandlerError, "server: send failed");
        }
        return false;
    }

    // a batch is over, sent or not. give back what it held, tell whoever is waiting, then start the next one
    private void Complete(SendState state, bool nested)
    {
        while (true)
        {
            var left = state.Length - state.Sent;
            if (left > 0) Interlocked.Add(ref _pendingSend, -left);
            if (state.Pooled != null) ArrayPool<byte>.Shared.Return(state.Pooled);
            if (Interlocked.Decrement(ref _inFlight) == 0)
            {
                var drained = SendDrained;
                if (drained != null)
                {
                    try { drained(); }
                    catch (Exception e) { _server?.Options.Log.Error("ERROR AFTER SEND TO " + this, e); }
                }
                if (Closing)
                    FinishClose();
            }
            SendState next;
            lock (_sendGate)
            {
                if (_sendQueue.Count == 0)
                {
                    _sending = false;
                    return;
                }
                next = _sendQueue.Dequeue();
            }
            if (nested)
            {
                ThreadPool.UnsafeQueueUserWorkItem(s => { if (!StartRest(s)) Complete(s, false); }, next, false);
                return;
            }
            if (StartRest(next))
                return;
            state = next; // couldn't start it, so it's over too
        }
    }
    #endregion

    #region Close
    /// <summary>Closes the connection now. Anything still queued is dropped.</summary>
    public void Disconnect() => Disconnect(DisconnectReason.Host, null);

    /// <summary>Closes the connection now, with a reason for the logs.</summary>
    public virtual void Disconnect(DisconnectReason reason, string? why)
    {
        // claim the reason before closing the socket: a pending read or send fails as soon as it closes and
        // would otherwise get in first with "remote"
        SetReason(reason, why);
        try { Socket?.Shutdown(SocketShutdown.Both); } catch (Exception) { }
        try { Socket?.Close(); } catch (Exception) { }
        Closed(reason, why);
    }

    /// <summary>
    /// Stops taking new sends, lets everything already queued go out, then closes. Use it to send a last packet (a
    /// kick message, a server-full answer) and hang up. Anything the client sends from here on is ignored. If the client
    /// won't take the bytes within <see cref="ChtServerOptions.FlushTimeout"/> it is closed anyway.
    /// </summary>
    public void DisconnectAfterSend(string? why = null) => DisconnectAfterSend(DisconnectReason.Host, why);

    /// <summary>As <see cref="DisconnectAfterSend(string?)"/>, with a reason.</summary>
    public void DisconnectAfterSend(DisconnectReason reason, string? why)
    {
        if (!Alive || Interlocked.Exchange(ref _closing, 1) != 0)
            return;
        SetReason(reason, why);
        Volatile.Write(ref _closeTimer, new Timer(_ => Disconnect(reason, why), null, Timeout.Infinite, Timeout.Infinite));
        CloseWithin(_server?.Options.FlushTimeout ?? TimeSpan.FromSeconds(5));
        if (!Alive)
            _closeTimer!.Dispose(); // it closed while we were making the timer
        if (!SendInFlight)
            FinishClose();
    }

    // every byte is with the kernel now, so say goodbye (FIN) but keep reading until the client hangs up too. closing with
    // unread data sends a reset instead, and Windows can then throw away the last packet before the client reads it
    private void FinishClose()
    {
        if (Socket == null)
        {
            Closed(Reason, CloseReason);
            return;
        }
        try { Socket.Shutdown(SocketShutdown.Send); }
        catch (Exception)
        {
            Closed(Reason, CloseReason);
            return;
        }
        CloseWithin(_server?.Options.CloseTimeout ?? TimeSpan.FromSeconds(2));
    }

    private void CloseWithin(TimeSpan time)
    {
        try { Volatile.Read(ref _closeTimer)?.Change(time, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { } // closed already
    }

    // runs once however many threads notice the dead socket
    private void Closed(DisconnectReason reason, string? why)
    {
        if (Interlocked.Exchange(ref _alive, 0) == 0)
            return;
        SetReason(reason, why);
        Volatile.Read(ref _closeTimer)?.Dispose();
        try { Socket?.Close(); } catch (Exception) { }
        TryRaiseClosed();
    }

    // first reason wins
    private void SetReason(DisconnectReason reason, string? why)
    {
        if (Interlocked.Exchange(ref _reasonSet, 1) != 0) return;
        Reason = reason;
        CloseReason = why;
    }

    // the disconnect event waits until a read that's being handled right now is done, so the host never
    // cleans up a player while one of its packets is still running
    private void TryRaiseClosed()
    {
        if (Volatile.Read(ref _busy) != 0)
            return; // whoever is busy with it raises it when they're done
        if (Interlocked.Exchange(ref _raised, 1) == 0)
            _server?.ConnectionClosed(this);
    }

    #endregion

    /// <inheritdoc />
    public override string ToString() => RemoteEndPoint.ToString();
}
