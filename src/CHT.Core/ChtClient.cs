using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace CHT.Core;

/// <summary>Represents one accepted TCP connection.</summary>
public sealed class ChtClient : IAsyncDisposable
{
    private readonly Socket _socket;
    private readonly ChtServerOptions _options;
    private readonly Channel<byte[]> _sendQueue;
    private readonly CancellationTokenSource _lifetime = new();
    private int _pendingSendBytes;
    private int _closed;

    internal ChtClient(Socket socket, ChtServerOptions options)
    {
        _socket = socket;
        _options = options;
        _socket.NoDelay = options.NoDelay;
        RemoteEndPoint = socket.RemoteEndPoint as IPEndPoint;
        _sendQueue = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
    }

    /// <summary>Remote IP endpoint, when available.</summary>
    public IPEndPoint? RemoteEndPoint { get; }
    /// <summary>True while the connection is open.</summary>
    public bool IsConnected => Volatile.Read(ref _closed) == 0;
    /// <summary>Application-defined session data.</summary>
    public object? State { get; set; }
    /// <summary>Raised once for each complete packet. The memory is valid for the duration of the callback.</summary>
    public event Action<ChtClient, ReadOnlyMemory<byte>>? PacketReceived;
    /// <summary>Raised when the connection closes.</summary>
    public event Action<ChtClient, Exception?>? Disconnected;

    internal async Task RunAsync(CancellationToken serverToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(serverToken, _lifetime.Token);
        var token = linked.Token;
        var receive = ArrayPool<byte>.Shared.Rent(_options.ReceiveBufferSize);
        var accumulated = new byte[_options.MaxBufferedBytesPerClient];
        var count = 0;
        Exception? failure = null;
        var sender = SendLoopAsync(token);
        try
        {
            while (!token.IsCancellationRequested)
            {
                var received = await _socket.ReceiveAsync(receive.AsMemory(0, _options.ReceiveBufferSize), SocketFlags.None, token).ConfigureAwait(false);
                if (received == 0) break;
                if (count + received > accumulated.Length)
                    throw new InvalidDataException("The connection exceeded its configured receive-buffer limit.");
                receive.AsSpan(0, received).CopyTo(accumulated.AsSpan(count));
                count += received;

                var consumed = 0;
                while (consumed < count)
                {
                    var packetLength = _options.PacketFramer.GetPacketLength(accumulated.AsSpan(consumed, count - consumed));
                    if (packetLength == 0) break;
                    if (packetLength < 2 || packetLength > _options.MaxPacketSize)
                        throw new InvalidDataException($"Invalid packet length: {packetLength}.");
                    if (count - consumed < packetLength) break;
                    PacketReceived?.Invoke(this, accumulated.AsMemory(consumed, packetLength));
                    consumed += packetLength;
                }
                if (consumed > 0)
                {
                    Buffer.BlockCopy(accumulated, consumed, accumulated, 0, count - consumed);
                    count -= consumed;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { failure = ex; }
        finally
        {
            _lifetime.Cancel();
            _sendQueue.Writer.TryComplete();
            CloseSocket();
            try { await sender.ConfigureAwait(false); } catch { }
            ArrayPool<byte>.Shared.Return(receive);
            Close(failure);
        }
    }

    /// <summary>Queues a packet for ordered transmission. The input is copied before this method returns.</summary>
    public ValueTask SendAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsConnected) throw new IOException("The connection is closed.");
        if (packet.IsEmpty) throw new ArgumentException("A packet cannot be empty.", nameof(packet));
        var newTotal = Interlocked.Add(ref _pendingSendBytes, packet.Length);
        if (newTotal > _options.MaxPendingSendBytesPerClient)
        {
            Interlocked.Add(ref _pendingSendBytes, -packet.Length);
            Close(new IOException("The client exceeded the pending-send limit."));
            throw new IOException("The client exceeded the pending-send limit and was disconnected.");
        }
        var copy = packet.ToArray();
        if (_sendQueue.Writer.TryWrite(copy)) return ValueTask.CompletedTask;
        Interlocked.Add(ref _pendingSendBytes, -packet.Length);
        throw new IOException("The connection is no longer accepting outgoing packets.");
    }

    private async Task SendLoopAsync(CancellationToken token)
    {
        try
        {
            await foreach (var packet in _sendQueue.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                try
                {
                    var sent = 0;
                    while (sent < packet.Length)
                    {
                        var amount = await _socket.SendAsync(packet.AsMemory(sent), SocketFlags.None, token).ConfigureAwait(false);
                        if (amount <= 0) throw new IOException("The socket closed during a send.");
                        sent += amount;
                    }
                }
                finally { Interlocked.Add(ref _pendingSendBytes, -packet.Length); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
    }

    internal void Close(Exception? reason = null)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _lifetime.Cancel();
        _sendQueue.Writer.TryComplete();
        CloseSocket();
        Disconnected?.Invoke(this, reason);
    }

    private void CloseSocket()
    {
        try { _socket.Shutdown(SocketShutdown.Both); } catch { }
        try { _socket.Dispose(); } catch { }
    }

    public ValueTask DisposeAsync()
    {
        Close();
        _lifetime.Dispose();
        return ValueTask.CompletedTask;
    }
}
