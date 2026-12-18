using System.Collections.Concurrent;
using System.Net.Sockets;
using CHT.Conquer;
using Xunit;

namespace CHT.Tests;

public class TransportTests
{
    private static ChtServer PlainLoginServer(ConcurrentQueue<byte[]> got, int maxPacket = 1024)
    {
        var server = TestKit.NewServer();
        server.PipelineFactory = _ => new PacketPipeline(ConquerFramer.Login, null, null, maxPacket);
        server.OnPacket = (_, p) => got.Enqueue(p.ToArray());
        server.Start();
        return server;
    }

    [Fact]
    public void Split_header_split_body_and_packed_reads_all_arrive_whole()
    {
        var got = new ConcurrentQueue<byte[]>();
        using var server = PlainLoginServer(got);
        using var s = TestKit.Connect(server);
        var a = TestKit.Packet(1001, 40, 1);
        var b = TestKit.Packet(1002, 8, 2);
        var c = TestKit.Packet(1003, 300, 3);
        s.Send(a.AsSpan(0, 1)); Thread.Sleep(30);           // half a header
        s.Send(a.AsSpan(1, 10)); Thread.Sleep(30);          // rest of header, part of body
        s.Send(a.AsSpan(11).ToArray().Concat(b).Concat(c).ToArray()); // end of a, all of b and c in one go
        TestKit.WaitFor(() => got.Count == 3);
        Assert.Equal(new[] { a, b, c }, got.ToArray());
    }

    [Fact]
    public void Oversized_packet_closes_with_protocol_violation()
    {
        var got = new ConcurrentQueue<byte[]>();
        using var server = PlainLoginServer(got, maxPacket: 256);
        DisconnectReason? reason = null;
        server.OnDisconnect = c => reason = c.Reason;
        using var s = TestKit.Connect(server);
        s.Send(TestKit.Packet(1001, 1000, 0));
        Assert.True(TestKit.WaitClosed(s));
        TestKit.WaitFor(() => reason != null);
        Assert.Equal(DisconnectReason.ProtocolViolation, reason);
        Assert.Empty(got);
    }

    [Fact]
    public void Login_cipher_both_ways()
    {
        var got = new ConcurrentQueue<byte[]>();
        using var server = TestKit.NewServer();
        server.PipelineFactory = ConquerPipelines.Login;
        server.OnPacket = (c, p) => { got.Enqueue(p.ToArray()); c.Send(TestKit.Packet(1055, 32, 9)); };
        server.Start();
        using var s = TestKit.Connect(server);
        var client = new AuthClientCipher();
        var login = TestKit.Packet(1051, 52, 4);
        var wire = (byte[])login.Clone();
        client.Encrypt(wire);
        s.Send(wire);
        var reply = TestKit.ReadExactly(s, 32);
        client.Decrypt(reply);
        Assert.Equal(TestKit.Packet(1055, 32, 9), reply);
        Assert.Equal(login, Assert.Single(got));
    }

    [Fact]
    public void Concurrent_sends_stay_whole_and_in_cipher_order()
    {
        ChtConnection? conn = null;
        using var server = TestKit.NewServer();
        server.PipelineFactory = ConquerPipelines.Login;
        server.OnConnect = c => conn = c;
        server.Start();
        using var s = TestKit.Connect(server);
        TestKit.WaitFor(() => conn != null);
        const int threads = 8, each = 300, size = 24;
        var workers = Enumerable.Range(0, threads).Select(t => new Thread(() =>
        {
            for (var i = 0; i < each; i++) conn!.Send(TestKit.Packet((ushort)(2000 + t), size, (byte)i));
        })).ToList();
        workers.ForEach(w => w.Start());
        var all = TestKit.ReadExactly(s, threads * each * size);
        workers.ForEach(w => w.Join());
        new AuthClientCipher().Decrypt(all);
        var seen = new int[threads];
        for (var o = 0; o < all.Length; o += size)
        {
            Assert.Equal(size, BitConverter.ToUInt16(all, o));
            var t = BitConverter.ToUInt16(all, o + 2) - 2000;
            Assert.Equal(TestKit.Packet((ushort)(2000 + t), size, (byte)seen[t]), all.AsSpan(o, size).ToArray());
            seen[t]++;
        }
        Assert.All(seen, n => Assert.Equal(each, n));
    }

    [Fact]
    public void DisconnectAfterSend_delivers_everything_then_closes()
    {
        var payload = new byte[300_000];
        new Random(1).NextBytes(payload);
        using var server = TestKit.NewServer();
        server.OnConnect = c =>
        {
            for (var o = 0; o < payload.Length; o += 1000) c.Send(payload.AsSpan(o, 1000));
            c.DisconnectAfterSend("bye");
            Assert.False(c.Send(new byte[] { 1 })); // closing: no new sends
        };
        server.Start();
        using var s = TestKit.Connect(server);
        Thread.Sleep(200); // let the server queue it all before we read
        var got = TestKit.ReadExactly(s, payload.Length);
        Assert.Equal(payload, got);
        Assert.True(TestKit.WaitClosed(s));
    }

    [Fact]
    public void Client_that_stops_reading_is_dropped_for_send_overflow()
    {
        ChtConnection? conn = null;
        DisconnectReason? reason = null;
        using var server = TestKit.NewServer(maxPending: 64 * 1024);
        server.OnConnect = c => conn = c;
        server.OnDisconnect = c => reason = c.Reason;
        server.Start();
        using var s = TestKit.Connect(server);
        s.ReceiveBufferSize = 4096;
        TestKit.WaitFor(() => conn != null);
        var chunk = new byte[8192];
        var until = Environment.TickCount64 + 10_000;
        while (conn!.Send(chunk) && Environment.TickCount64 < until) { }
        TestKit.WaitFor(() => reason != null);
        Assert.Equal(DisconnectReason.SendOverflow, reason);
    }

    [Fact]
    public void Disconnect_event_runs_once_and_after_the_packet_handler()
    {
        var events = new ConcurrentQueue<string>();
        using var server = TestKit.NewServer();
        server.PipelineFactory = _ => new PacketPipeline(ConquerFramer.Login);
        server.OnPacket = (c, p) =>
        {
            events.Enqueue("packet start");
            c.Disconnect(DisconnectReason.Host, "kicked");   // close from inside the handler
            ThreadPool.QueueUserWorkItem(_ => c.Disconnect()); // and from another thread at the same time
            Thread.Sleep(200);
            events.Enqueue("packet end");
        };
        server.OnDisconnect = c => events.Enqueue("disconnect " + c.CloseReason);
        server.Start();
        using var s = TestKit.Connect(server);
        s.Send(TestKit.Packet(1001, 8, 0));
        TestKit.WaitFor(() => events.Count >= 3);
        Thread.Sleep(200);
        Assert.Equal(new[] { "packet start", "packet end", "disconnect kicked" }, events.ToArray());
        Assert.Equal(0, server.Counters.Connections);
    }

    [Fact]
    public void Per_ip_limit_refuses_extra_connections_and_gives_slots_back()
    {
        using var server = TestKit.NewServer(exempt: false, maxOpenPerIp: 2);
        server.Start();
        using var a = TestKit.Connect(server);
        using var b = TestKit.Connect(server);
        TestKit.WaitFor(() => server.Counters.Connections == 2);
        using (var c = TestKit.Connect(server))
            Assert.True(TestKit.WaitClosed(c));
        Assert.Equal(1, server.Counters.Refused);
        a.Close();
        TestKit.WaitFor(() => server.Counters.Connections == 1);
        using var d = TestKit.Connect(server);
        TestKit.WaitFor(() => server.Counters.Connections == 2);
    }

    [Fact]
    public void Throwing_OnConnect_drops_only_that_client_and_keeps_accepting()
    {
        var first = true;
        using var server = TestKit.NewServer();
        server.OnConnect = _ => { if (first) { first = false; throw new InvalidOperationException("boom"); } };
        server.Start();
        using (var bad = TestKit.Connect(server))
            Assert.True(TestKit.WaitClosed(bad));
        using var good = TestKit.Connect(server);
        TestKit.WaitFor(() => server.Counters.Connections == 1);
    }

    [Fact]
    public void Stop_and_start_again_and_listen_check()
    {
        using var server = TestKit.NewServer();
        server.Start();
        var port = server.Port;
        Assert.True(server.CheckListeningNow(out _));
        using var stays = TestKit.Connect(server);
        TestKit.WaitFor(() => server.Counters.Connections == 1);
        server.Stop();
        Assert.ThrowsAny<SocketException>(() => TestKit.Connect(server));
        server.Start();
        Assert.Equal(port, server.Port); // EndPoint was port 0, but the server keeps the port it got
        using var again = TestKit.Connect(server);
        TestKit.WaitFor(() => server.Counters.Connections == 2); // the first player was never touched
    }
}
