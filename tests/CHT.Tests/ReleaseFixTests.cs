using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using CHT.Conquer;
using Xunit;

namespace CHT.Tests;

/// <summary>One or two tests for each bug fixed before the v2 release.</summary>
public class ReleaseFixTests
{
    private static ChtServer NewServer(int receiveBuffer = 4096, int flushMs = 5000, int maxPending = 1024 * 1024) =>
        TestKit.NewServer(o => new ChtServerOptions
        {
            Name = o.Name,
            EndPoint = o.EndPoint,
            ListenCheckSeconds = 0,
            MaxConnectionsPerMinute = 0,
            ReceiveBufferSize = receiveBuffer,
            MaxPendingSendBytes = maxPending,
            FlushTimeout = TimeSpan.FromMilliseconds(flushMs),
            Log = o.Log,
        });

    // reads used to nest inside each other when data was always waiting, until the stack ran out and the process died
    [Fact]
    public void Flooding_client_does_not_grow_the_stack()
    {
        int reads = 0, deepest = 0;
        using var server = NewServer(receiveBuffer: 65536);
        server.OnReceive = (_, _, _) =>
        {
            if (++reads % 100 == 0) deepest = Math.Max(deepest, new StackTrace(false).FrameCount);
        };
        server.Start();
        using var s = TestKit.Connect(server);
        var junk = new byte[65536];
        var until = Environment.TickCount64 + 3000;
        while (Environment.TickCount64 < until) s.Send(junk);
        Assert.True(reads > 1000, "only " + reads + " reads");
        Assert.InRange(deepest, 1, 60);
    }

    [Fact]
    public void Crowd_connecting_at_once_does_not_grow_the_stack()
    {
        int connects = 0, deepest = 0;
        using var server = NewServer();
        server.OnConnect = _ =>
        {
            var depth = new StackTrace(false).FrameCount;
            int seen;
            while ((seen = Volatile.Read(ref deepest)) < depth && Interlocked.CompareExchange(ref deepest, depth, seen) != seen) { }
            Interlocked.Increment(ref connects);
        };
        server.Start();
        var threads = Enumerable.Range(0, 8).Select(_ => new Thread(() =>
        {
            for (var i = 0; i < 100; i++) TestKit.Connect(server).Close();
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        TestKit.WaitFor(() => connects > 700); // a few can be gone before we read their address
        Assert.InRange(deepest, 1, 60);
    }

    // OnDisconnect used to run inside the Send that failed, so a logout that takes the world lock could hang the game loop
    [Fact]
    public void OnDisconnect_never_runs_inside_Send()
    {
        ChtConnection? conn = null;
        var world = new object();
        var loggedOut = false;
        using var server = NewServer(maxPending: 64 * 1024);
        server.OnConnect = c => conn = c;
        server.OnDisconnect = _ => { lock (world) loggedOut = true; };
        server.Start();
        using var s = TestKit.Connect(server);
        TestKit.WaitFor(() => conn != null);
        var sender = new Thread(() => { while (conn!.Send(new byte[8192])) { } }) { IsBackground = true };
        lock (world) // we're the game loop, busy with something
        {
            sender.Start();
            Assert.True(sender.Join(5000), "Send is stuck waiting for OnDisconnect");
            Assert.False(loggedOut);
        }
        TestKit.WaitFor(() => loggedOut);
    }

    [Fact]
    public void OnDisconnect_waits_for_OnConnect()
    {
        var events = new ConcurrentQueue<string>();
        using var server = NewServer();
        server.OnConnect = c =>
        {
            c.Disconnect();
            Thread.Sleep(100);
            events.Enqueue("connect done");
        };
        server.OnDisconnect = _ => events.Enqueue("disconnect");
        server.Start();
        using var s = TestKit.Connect(server);
        TestKit.WaitFor(() => events.Count == 2);
        Assert.Equal(new[] { "connect done", "disconnect" }, events.ToArray());
    }

    // Shutdown used to say it was done while players who had just dropped were still being saved
    [Fact]
    public void Shutdown_waits_for_players_being_saved()
    {
        var saved = 0;
        using var server = NewServer();
        server.OnDisconnect = _ => { Thread.Sleep(400); Interlocked.Increment(ref saved); };
        server.Start();
        var clients = Enumerable.Range(0, 6).Select(_ => TestKit.Connect(server)).ToList();
        TestKit.WaitFor(() => server.Counters.Connections == 6);
        clients.ForEach(c => c.Close());
        TestKit.WaitFor(() => server.Counters.Connections == 0); // all gone, saves still running
        Assert.True(server.Shutdown(TimeSpan.FromSeconds(5)));
        Assert.Equal(6, saved);
    }

    [Fact]
    public void Shutdown_cuts_off_a_client_that_wont_read_and_still_saves_it()
    {
        ChtConnection? conn = null;
        var saved = false;
        using var server = NewServer(flushMs: 60_000, maxPending: 64 * 1024 * 1024);
        server.OnConnect = c => conn = c;
        server.OnDisconnect = _ => { Thread.Sleep(200); saved = true; };
        server.Start();
        using var s = TestKit.Connect(server);
        TestKit.WaitFor(() => conn != null);
        for (var i = 0; i < 30; i++) conn!.Send(new byte[1024 * 1024]);
        Assert.False(server.Shutdown(TimeSpan.FromMilliseconds(500))); // false: it didn't all go out
        Assert.True(saved);
    }

    // packets used to be handled until the last send was out, so a kicked player could keep playing for seconds
    [Fact]
    public void Packets_after_a_kick_are_ignored()
    {
        var handled = 0;
        var gone = false;
        using var server = NewServer(flushMs: 1000, maxPending: 64 * 1024 * 1024);
        server.PipelineFactory = _ => new PacketPipeline(ConquerFramer.Login);
        server.OnPacket = (c, _) =>
        {
            handled++;
            for (var i = 0; i < 30; i++) c.Send(new byte[1024 * 1024]); // more than the socket takes, so the flush can't finish
            c.DisconnectAfterSend("kicked");
        };
        server.OnDisconnect = _ => gone = true;
        server.Start();
        using var s = TestKit.Connect(server);
        var p = TestKit.Packet(1001, 8, 0);
        s.Send(p.Concat(p).Concat(p).ToArray()); // two more in the same read as the one that gets us kicked
        TestKit.WaitFor(() => handled > 0);
        for (var i = 0; i < 20; i++) { s.Send(p); Thread.Sleep(10); }
        Assert.False(gone); // still flushing, so those really did arrive during the kick
        TestKit.WaitFor(() => gone);
        Assert.Equal(1, handled);
    }

    // closing with unread data sends a reset, and the client can lose the kick message to that
    [Fact]
    public void Kicked_client_that_keeps_sending_gets_the_last_packet_and_no_reset()
    {
        string? why = null;
        using var server = NewServer();
        server.PipelineFactory = _ => new PacketPipeline(ConquerFramer.Login);
        server.OnPacket = (c, _) => { c.Send(TestKit.Packet(1004, 64, 1)); c.DisconnectAfterSend("kicked"); };
        server.OnDisconnect = c => why = c.Reason + " " + c.CloseReason;
        server.Start();
        using var s = TestKit.Connect(server);
        s.Send(TestKit.Packet(1001, 8, 0));
        Assert.Equal(TestKit.Packet(1004, 64, 1), TestKit.ReadExactly(s, 64));
        Assert.Equal(0, s.Receive(new byte[16])); // the server is done sending
        for (var i = 0; i < 5; i++) { s.Send(TestKit.Packet(1001, 8, 0)); Thread.Sleep(20); } // throws if we got a reset
        Assert.Equal(0, (int)s.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Error)!);
        s.Close();
        TestKit.WaitFor(() => why != null);
        Assert.Equal("Host kicked", why);
    }

    [Fact]
    public void Kicked_client_that_wont_hang_up_is_closed_anyway()
    {
        var gone = false;
        using var server = NewServer();
        server.OnConnect = c => c.DisconnectAfterSend("server full");
        server.OnDisconnect = _ => gone = true;
        server.Start();
        using var s = TestKit.Connect(server);
        TestKit.WaitFor(() => gone); // CloseTimeout, 2 seconds
    }
}
