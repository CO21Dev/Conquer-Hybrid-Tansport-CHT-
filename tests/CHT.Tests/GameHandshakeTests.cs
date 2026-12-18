using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using CHT.Conquer;
using Xunit;

namespace CHT.Tests;

/// <summary>Plays the client side of the 5017+ key exchange against the real server pipeline.</summary>
public class GameHandshakeTests
{
    private const string P = "E7A69EBDF105F2A6BBDEAD7E798F76A209AD73FB466431E2E7352ED262F8C558F10BEFEA977DE9E21DCEE9B04D245F300ECCBBA03E72630556D011023F9E857F";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Key_exchange_then_game_packets_both_ways(bool trickle)
    {
        var got = new ConcurrentQueue<byte[]>();
        using var server = TestKit.NewServer();
        server.PipelineFactory = c => ConquerPipelines.Game(c);
        server.OnPacket = (c, p) =>
        {
            got.Enqueue(p.ToArray());
            var reply = TestKit.Packet(1004, 16, 7, seal: true);
            ConquerSeal.WriteServer(reply);
            c.Send(reply);
        };
        server.Start();
        using var s = TestKit.Connect(server);

        // 1. the server talks first: its key packet, under the starting key
        var cipher = new BlowfishCfb64();
        cipher.SetKey(ConquerPipelines.DefaultGameKey);
        var head = TestKit.ReadExactly(s, 15);
        cipher.Decrypt(head);
        var total = 11 + BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(11));
        var rest = TestKit.ReadExactly(s, total - 15);
        cipher.Decrypt(rest);
        var packet = head.Concat(rest).ToArray();
        Assert.True(packet.AsSpan(total - 8).SequenceEqual("TQServer"u8));
        var o = 15;
        o += 4 + BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(o)); // junk
        o += 4 + BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(o)); // client iv
        o += 4 + BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(o)); // server iv
        o += 4 + BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(o)); // P
        o += 4 + BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(o)); // G
        var pubLen = BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(o));
        var serverPublic = Encoding.ASCII.GetString(packet, o + 4, pubLen);

        // 2. our half of the exchange
        var prime = Hex(P);
        var mine = new BigInteger(RandomNumberGenerator.GetBytes(60), isUnsigned: true);
        var myPublic = Convert.ToHexString(BigInteger.ModPow(5, mine, prime).ToByteArray(true, true));
        var shared = BigInteger.ModPow(Hex(serverPublic), mine, prime).ToByteArray(true, true);
        var key = new byte[64];
        shared.CopyTo(key, 0);

        const int junk = 10;
        var keyBytes = Encoding.ASCII.GetBytes(myPublic);
        var answer = new byte[7 + 4 + 4 + junk + 4 + keyBytes.Length + 8];
        BinaryPrimitives.WriteInt32LittleEndian(answer.AsSpan(7), answer.Length - 7);
        BinaryPrimitives.WriteInt32LittleEndian(answer.AsSpan(11), junk);
        BinaryPrimitives.WriteInt32LittleEndian(answer.AsSpan(15 + junk), keyBytes.Length);
        keyBytes.CopyTo(answer, 19 + junk);
        "TQClient"u8.CopyTo(answer.AsSpan(answer.Length - 8));
        cipher.Encrypt(answer);

        // 3. switch keys, and send the first game packet right behind the key packet like the real client does
        cipher.SetKey(key);
        cipher.EncryptIV = new byte[8];
        cipher.DecryptIV = new byte[8];
        var first = TestKit.Packet(1052, 12, 3, seal: true);
        var firstWire = (byte[])first.Clone();
        cipher.Encrypt(firstWire);
        var wire = answer.Concat(firstWire).ToArray();
        if (trickle)
            foreach (var b in wire) { s.Send(new[] { b }); } // one byte at a time
        else
            s.Send(wire);

        TestKit.WaitFor(() => got.Count == 1);
        Assert.Equal(first, got.Single());

        var reply = TestKit.ReadExactly(s, 24);
        cipher.Decrypt(reply);
        var expected = TestKit.Packet(1004, 16, 7, seal: true);
        ConquerSeal.WriteServer(expected);
        Assert.Equal(expected, reply);
    }

    [Fact]
    public void Bad_key_packet_is_refused()
    {
        DisconnectReason? reason = null;
        using var server = TestKit.NewServer();
        server.PipelineFactory = c => ConquerPipelines.Game(c);
        server.OnPacket = (_, _) => { };
        server.OnDisconnect = c => reason = c.Reason;
        server.Start();
        using var s = TestKit.Connect(server);
        var junk = new byte[40];
        BinaryPrimitives.WriteInt32LittleEndian(junk.AsSpan(11), 999_999); // impossible junk length (after decrypt it's garbage anyway)
        s.Send(junk);
        TestKit.WaitFor(() => reason != null);
        Assert.Equal(DisconnectReason.ProtocolViolation, reason);
    }

    private static BigInteger Hex(string hex) => BigInteger.Parse("0" + hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
}
