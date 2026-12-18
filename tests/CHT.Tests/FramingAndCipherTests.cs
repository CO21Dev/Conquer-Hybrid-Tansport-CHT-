using System.Buffers;
using CHT.Conquer;
using Xunit;

namespace CHT.Tests;

public class FramingAndCipherTests
{
    [Fact]
    public void Framer_reads_length_and_adds_seal()
    {
        var p = TestKit.Packet(1001, 12, 0);
        Assert.Equal(OperationStatus.Done, ConquerFramer.Login.TryGetPacketLength(p, out var len));
        Assert.Equal(12, len);
        Assert.Equal(OperationStatus.Done, ConquerFramer.Game.TryGetPacketLength(p, out len));
        Assert.Equal(20, len);
    }

    [Fact]
    public void Framer_waits_for_header_and_rejects_tiny_lengths()
    {
        Assert.Equal(OperationStatus.NeedMoreData, ConquerFramer.Game.TryGetPacketLength(new byte[] { 12, 0, 1 }, out _));
        Assert.Equal(OperationStatus.InvalidData, ConquerFramer.Game.TryGetPacketLength(new byte[] { 0, 0, 1, 0 }, out _));
        Assert.Equal(OperationStatus.InvalidData, ConquerFramer.Game.TryGetPacketLength(new byte[] { 3, 0, 1, 0 }, out _));
    }

    [Fact]
    public void Blowfish_matches_reference_cfb64_bytes()
    {
        // same key/iv/data run through pycryptodome Blowfish CFB with 64 bit segments
        var expected = Convert.FromHexString("24760fc778e4e572320f1225ccf12805bf7a38a96026f6e01f1c6f3ecc04f6384e7a38b63e1abffa");
        var bf = new BlowfishCfb64();
        bf.SetKey(ConquerPipelines.DefaultGameKey);
        var data = Enumerable.Range(0, 40).Select(i => (byte)i).ToArray();
        bf.Encrypt(data.AsSpan(0, 3)); // split on purpose: the stream must not care
        bf.Encrypt(data.AsSpan(3, 20));
        bf.Encrypt(data.AsSpan(23));
        Assert.Equal(expected, data);
    }

    [Fact]
    public void Blowfish_round_trips_with_any_split()
    {
        var a = new BlowfishCfb64(); a.SetKey(ConquerPipelines.DefaultGameKey);
        var b = new BlowfishCfb64(); b.SetKey(ConquerPipelines.DefaultGameKey);
        var rnd = new Random(5);
        var plain = new byte[3000]; rnd.NextBytes(plain);
        var data = (byte[])plain.Clone();
        a.Encrypt(data);
        for (var at = 0; at < data.Length;)
        {
            var n = Math.Min(rnd.Next(1, 50), data.Length - at);
            b.Decrypt(data.AsSpan(at, n));
            at += n;
        }
        Assert.Equal(plain, data);
    }

    [Fact]
    public void Auth_cipher_round_trips_with_any_split()
    {
        var client = new AuthClientCipher();
        var server = new AuthCipher();
        var plain = new byte[70000]; // past 65536 so the counter wraps
        new Random(3).NextBytes(plain);
        var data = (byte[])plain.Clone();
        client.Encrypt(data.AsSpan(0, 10));
        client.Encrypt(data.AsSpan(10));
        server.Decrypt(data.AsSpan(0, 33333));
        server.Decrypt(data.AsSpan(33333));
        Assert.Equal(plain, data);
        server.Encrypt(data);
        client.Decrypt(data);
        Assert.Equal(plain, data);
    }

    [Fact]
    public void Exchange_length_follows_the_client_fields()
    {
        var kept = new byte[64];
        Assert.Equal(15, GameHandshake.LengthWanted(kept, 3, out _, out var known));
        Assert.False(known);
        BitConverter.GetBytes(10).CopyTo(kept, 11); // junk
        Assert.Equal(29, GameHandshake.LengthWanted(kept, 15, out _, out _));
        BitConverter.GetBytes(-1).CopyTo(kept, 11);
        Assert.Equal(-1, GameHandshake.LengthWanted(kept, 15, out _, out _));
    }
}
