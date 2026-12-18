using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using CHT;

namespace CHT.Conquer;

/// <summary>
/// The game server key exchange for the Blowfish patches. On connect the server sends its key packet; the client
/// answers with its own (which doesn't follow normal framing), then both switch to the shared key.
/// </summary>
/// <remarks>
/// Ported from CO2.1's Player.ReceiveExchange (v2.48). The client's key packet can arrive in pieces, and the client
/// doesn't wait before sending its next packet, so the bytes after the key packet in the same read are already under
/// the new key. Only the key packet's own bytes are decrypted with the starting key.
/// </remarks>
public sealed class GameHandshake : IHandshake
{
    private const int ExchangeMax = 4096;
    private readonly BlowfishCfb64 _cipher;
    private readonly DhKeyExchange _exchange = new();
    private byte[]? _kept;
    private int _have;

    /// <summary>Creates the handshake for one connection.</summary>
    /// <param name="cipher">The connection's cipher, already set to the starting key.</param>
    public GameHandshake(BlowfishCfb64 cipher) => _cipher = cipher;

    /// <inheritdoc />
    public bool IsComplete { get; private set; }

    /// <summary>The client's public key from its key packet, once complete (handy for logs).</summary>
    public string? ClientPublicKey { get; private set; }

    /// <inheritdoc />
    public void Start(ChtConnection connection) => connection.Send(_exchange.CreateServerKeyPacket());

    /// <inheritdoc />
    public int Receive(ChtConnection connection, PacketPipeline pipeline, Span<byte> data)
    {
        var kept = _kept ??= new byte[ExchangeMax];
        var used = 0;
        while (!IsComplete)
        {
            var want = LengthWanted(kept, _have, out var exact, out var known);
            if (want < 0 || want > ExchangeMax)
                return -1; // both values come from the client; a bad one is refused
            if (known && _have >= want)
            {
                if (!Complete(connection, kept, _have))
                    return -1;
                // a packet whose length field doesn't fit its contents: whatever else came in this read belongs to it
                return exact ? used : data.Length;
            }
            if (used >= data.Length)
                break; // the rest of the key packet is still on its way
            var take = Math.Min(data.Length - used, want - _have);
            var piece = data.Slice(used, take);
            _cipher.Decrypt(piece);
            piece.CopyTo(kept.AsSpan(_have));
            _have += take;
            used += take;
        }
        return used;
    }

    private bool Complete(ChtConnection connection, byte[] buffer, int length)
    {
        var span = buffer.AsSpan(0, length);
        var junk = BinaryPrimitives.ReadInt32LittleEndian(span[11..]);
        // unchecked, these would point outside the buffer
        if (junk < 0 || junk > length - 19)
            return false;
        var keyLength = BinaryPrimitives.ReadInt32LittleEndian(span[(15 + junk)..]);
        if (keyLength <= 0 || keyLength > 1024 || keyLength > length - 19 - junk)
            return false;
        ClientPublicKey = Encoding.ASCII.GetString(span.Slice(19 + junk, keyLength));
        try
        {
            // nothing may be encrypting while the key changes
            lock (connection.SendLock)
                _exchange.Complete(ClientPublicKey, _cipher);
        }
        catch (CryptographicException)
        {
            return false;
        }
        IsComplete = true;
        _kept = null;
        return true;
    }

    /// <summary>
    /// How many bytes the client's key packet needs, going by what's here so far: 15 until the junk length is known,
    /// 19 + junk until the key length is known, then the whole packet (at least 37). -1 = a length out of range.
    /// The packet is 7 bytes of padding then what its length field (offset 7) counts: junk, key, and "TQClient".
    /// <paramref name="exact"/> is true when the length field agrees with the fields; then the packet ends where it says.
    /// </summary>
    internal static int LengthWanted(byte[] kept, int have, out bool exact, out bool known)
    {
        exact = false;
        known = false;
        if (have < 15) return 15;
        var junk = BitConverter.ToInt32(kept, 11);
        if (junk < 0 || junk > 1024) return -1;
        if (have < 19 + junk) return 19 + junk;
        var keyLength = BitConverter.ToInt32(kept, 15 + junk);
        if (keyLength <= 0 || keyLength > 1024) return -1;
        known = true;
        var keyEnd = 19 + junk + keyLength;
        var total = 7 + (long)BitConverter.ToInt32(kept, 7);
        if (total >= keyEnd && total <= keyEnd + 16)
        {
            exact = true;
            keyEnd = (int)total;
        }
        return Math.Max(37, keyEnd);
    }
}
