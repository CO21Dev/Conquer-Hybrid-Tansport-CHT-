using System.Net.Sockets;

namespace CHT.Core;

/// <summary>TCP listener that manages client lifetimes and packet delivery.</summary>
public sealed class ChtServer : IAsyncDisposable
{
    private readonly ChtServerOptions _options;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ChtClient, byte> _clients = new();
    private Socket? _listener;
    private Task? _acceptTask;

    public ChtServer(ChtServerOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();
    }

    public event Action<ChtClient>? ClientConnected;
    public event Action<ChtClient, Exception?>? ClientDisconnected;
    public event Action<ChtClient, ReadOnlyMemory<byte>>? PacketReceived;
    public bool IsRunning => _listener?.IsBound == true && !_shutdown.IsCancellationRequested;

    /// <summary>Starts listening. Call once for each server instance.</summary>
    public Task StartAsync()
    {
        if (_listener != null) throw new InvalidOperationException("The server has already been started.");
        var listener = new Socket(_options.EndPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        listener.Bind(_options.EndPoint);
        listener.Listen(_options.Backlog);
        _listener = listener;
        _acceptTask = AcceptLoopAsync(_shutdown.Token);
        return Task.CompletedTask;
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var socket = await _listener!.AcceptAsync(token).ConfigureAwait(false);
                var client = new ChtClient(socket, _options);
                client.PacketReceived += (c, packet) => PacketReceived?.Invoke(c, packet);
                client.Disconnected += (c, reason) =>
                {
                    _clients.TryRemove(c, out _);
                    ClientDisconnected?.Invoke(c, reason);
                };
                _clients.TryAdd(client, 0);
                ClientConnected?.Invoke(client);
                _ = client.RunAsync(token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
    }

    /// <summary>Stops accepting connections and closes all active clients.</summary>
    public async Task StopAsync()
    {
        _shutdown.Cancel();
        try { _listener?.Dispose(); } catch { }
        foreach (var client in _clients.Keys) client.Close();
        if (_acceptTask != null)
        {
            try { await _acceptTask.ConfigureAwait(false); } catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _shutdown.Dispose();
    }
}
