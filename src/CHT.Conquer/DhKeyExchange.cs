using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace CHT.Conquer;

/// <summary>
/// The server side of the Diffie-Hellman exchange that sets the game connection's Blowfish key. Gives the client
/// exactly what OpenSSL 0.9.8 did: a 511 bit private key with its top bit set, the public key as upper-case hex, and the
/// shared key as its big-endian bytes at the start of a 64 byte array (rest zero).
/// </summary>
public sealed class DhKeyExchange
{
    private const string P = "E7A69EBDF105F2A6BBDEAD7E798F76A209AD73FB466431E2E7352ED262F8C558F10BEFEA977DE9E21DCEE9B04D245F300ECCBBA03E72630556D011023F9E857F";
    private const string G = "05";
    private const int PadLength = 11;
    private const int JunkLength = 12;

    private static readonly BigInteger Prime = ParseHex(P);
    private static readonly BigInteger Generator = ParseHex(G);
    private static readonly int PrimeBits = BitLength(Prime);
    private static readonly int PrimeBytes = (PrimeBits + 7) / 8;

    private BigInteger _privateKey, _publicKey;
    private readonly byte[] _clientIv = new byte[8], _serverIv = new byte[8];

    /// <summary>Makes a new key pair and returns the server's key packet (not encrypted yet).</summary>
    public byte[] CreateServerKeyPacket()
    {
        GenerateKeys();
        var publicKey = ToHex(_publicKey);
        var size = 28 + PadLength + JunkLength + _clientIv.Length + _serverIv.Length + P.Length + G.Length + publicKey.Length + 8;
        var buffer = new byte[size];
        var span = buffer.AsSpan();
        RandomNumberGenerator.Fill(span[..PadLength]);
        var o = PadLength;
        BinaryPrimitives.WriteInt32LittleEndian(span[o..], size - PadLength); o += 4;
        BinaryPrimitives.WriteInt32LittleEndian(span[o..], JunkLength); o += 4;
        RandomNumberGenerator.Fill(span.Slice(o, JunkLength)); o += JunkLength;
        o = WriteBlock(span, o, _clientIv);
        o = WriteBlock(span, o, _serverIv);
        o = WriteBlock(span, o, Encoding.ASCII.GetBytes(P));
        o = WriteBlock(span, o, Encoding.ASCII.GetBytes(G));
        o = WriteBlock(span, o, Encoding.ASCII.GetBytes(publicKey));
        ConquerSeal.Server.CopyTo(span[o..]);
        return buffer;
    }

    /// <summary>
    /// Finishes the exchange with the client's public key (hex text) and switches <paramref name="cipher"/> to the shared
    /// key and fresh IVs. Throws <see cref="CryptographicException"/> for a key out of range.
    /// </summary>
    public void Complete(string clientPublicKey, BlowfishCfb64 cipher)
    {
        var key = ComputeKey(clientPublicKey);
        cipher.SetKey(key);
        cipher.EncryptIV = _clientIv;
        cipher.DecryptIV = _serverIv;
    }

    private static int WriteBlock(Span<byte> span, int offset, ReadOnlySpan<byte> data)
    {
        BinaryPrimitives.WriteInt32LittleEndian(span[offset..], data.Length);
        data.CopyTo(span[(offset + 4)..]);
        return offset + 4 + data.Length;
    }

    // DH_generate_key: random (bits of P - 1) bit number with the top bit set; public = G^priv mod P
    private void GenerateKeys()
    {
        var bits = PrimeBits - 1;
        var bytes = new byte[(bits + 7) / 8];
        RandomNumberGenerator.Fill(bytes);
        var extra = bytes.Length * 8 - bits;
        bytes[0] &= (byte)(0xFF >> extra);
        bytes[0] |= (byte)(0x80 >> extra);
        _privateKey = new BigInteger(bytes, isUnsigned: true, isBigEndian: true);
        _publicKey = BigInteger.ModPow(Generator, _privateKey, Prime);
    }

    // DH_compute_key into a DH_size buffer. a client key that isn't hex, or is outside 2..P-2, is refused (OpenSSL did too)
    private byte[] ComputeKey(string clientPublicKey)
    {
        var peer = ParseHex(clientPublicKey);
        if (peer < 2 || peer > Prime - 2)
            throw new CryptographicException("Invalid client public key in the key exchange.");
        var shared = BigInteger.ModPow(peer, _privateKey, Prime).ToByteArray(isUnsigned: true, isBigEndian: true);
        var key = new byte[PrimeBytes];
        shared.CopyTo(key, 0);
        return key;
    }

    // BN_hex2bn: reads the leading hex digits (a client string can end with a zero byte)
    internal static BigInteger ParseHex(string hex)
    {
        var n = 0;
        while (n < hex.Length && Uri.IsHexDigit(hex[n])) n++;
        if (n == 0)
            throw new CryptographicException("Key exchange value is not a hex number.");
        return BigInteger.Parse("0" + hex[..n], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
    }

    // BN_bn2hex: upper case, two digits per byte, no leading zero bytes
    internal static string ToHex(BigInteger value)
    {
        var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        return bytes.Length == 0 ? "0" : Convert.ToHexString(bytes);
    }

    private static int BitLength(BigInteger value) => (int)value.GetBitLength();
}
