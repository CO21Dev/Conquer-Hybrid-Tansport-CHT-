using System.Net;
using System.Net.Sockets;
using CHT;

namespace CHT.Tests;

sealed class QuietLog : IChtLog
{
    public readonly List<string> Lines = new();
    public void Event(string message) { lock (Lines) Lines.Add(message); }
    public void Error(string message, Exception exception) { lock (Lines) Lines.Add(message + ": " + exception.Message); }
}

static class TestKit
{
    public static ChtServer NewServer(Func<ChtServerOptions, ChtServerOptions>? tweak = null, int maxPending = 1024 * 1024,
        bool exempt = true, int maxOpenPerIp = 10, int perMinute = 0)
    {
        var options = new ChtServerOptions
        {
            Name = "Test",
            EndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ListenCheckSeconds = 0,
            MaxPendingSendBytes = maxPending,
            ExemptLocalAndLan = exempt,
            MaxOpenPerIp = maxOpenPerIp,
            MaxConnectionsPerMinute = perMinute,
            FlushTimeout = TimeSpan.FromSeconds(5),
            Log = new QuietLog(),
        };
        return new ChtServer(tweak?.Invoke(options) ?? options);
    }

    public static Socket Connect(ChtServer server)
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        s.Connect(new IPEndPoint(IPAddress.Loopback, server.Port));
        s.ReceiveTimeout = 5000;
        return s;
    }

    public static byte[] ReadExactly(Socket s, int count)
    {
        var buffer = new byte[count];
        var have = 0;
        while (have < count)
        {
            var n = s.Receive(buffer, have, count - have, SocketFlags.None);
            if (n == 0) throw new IOException("closed after " + have + " of " + count + " bytes");
            have += n;
        }
        return buffer;
    }

    /// <summary>True when the server closed the socket (a read returns 0 or resets) within the timeout.</summary>
    public static bool WaitClosed(Socket s, int ms = 5000)
    {
        s.ReceiveTimeout = ms;
        var buffer = new byte[4096];
        try
        {
            while (true)
            {
                if (s.Receive(buffer) == 0) return true;
            }
        }
        catch (SocketException e) { return e.SocketErrorCode != SocketError.TimedOut; }
    }

    public static void WaitFor(Func<bool> condition, int ms = 5000)
    {
        var until = Environment.TickCount64 + ms;
        while (!condition())
        {
            if (Environment.TickCount64 > until) throw new TimeoutException("condition not met in " + ms + " ms");
            Thread.Sleep(10);
        }
    }

    /// <summary>A Conquer packet: ushort length, ushort type, filler bytes from a seed, then the seal if any.</summary>
    public static byte[] Packet(ushort type, int length, byte seed, bool seal = false)
    {
        var p = new byte[length + (seal ? 8 : 0)];
        BitConverter.GetBytes((ushort)length).CopyTo(p, 0);
        BitConverter.GetBytes(type).CopyTo(p, 2);
        for (var i = 4; i < length; i++) p[i] = (byte)(seed + i);
        if (seal) "TQClient"u8.CopyTo(p.AsSpan(length));
        return p;
    }
}

/// <summary>
/// The client's side of the login cipher. The server runs the same steps both ways, so the client has to run them
/// backwards (that's what the real client does).
/// </summary>
sealed class AuthClientCipher
{
    private ushort _in, _out;

    public void Encrypt(Span<byte> data) => Undo(data, ref _out);
    public void Decrypt(Span<byte> data) => Undo(data, ref _in);

    private static void Undo(Span<byte> data, ref ushort counter)
    {
        for (var i = 0; i < data.Length; i++)
        {
            var mask = Mask(counter++);
            var b = (byte)(data[i] ^ mask);
            b = (byte)((b << 4) | (b >> 4));
            data[i] = (byte)(b ^ 0xab);
        }
    }

    // K1[c & 0xff] ^ K2[c >> 8], found by running the server cipher on a zero byte at that counter
    private static readonly byte[] Masks = BuildMasks();
    private static byte Mask(ushort c) => Masks[c];
    private static byte[] BuildMasks()
    {
        var cipher = new CHT.Conquer.AuthCipher();
        var zeros = new byte[65536];
        for (var i = 0; i < zeros.Length; i++) zeros[i] = 0xab; // ^0xab gives 0, nibble swap of 0 is 0
        cipher.Encrypt(zeros);
        return zeros;
    }
}
