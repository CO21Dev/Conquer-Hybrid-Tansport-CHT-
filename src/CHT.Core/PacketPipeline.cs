using System.Buffers;

namespace CHT;

/// <summary>Called with each whole packet. The bytes are only valid during the call: copy them to keep them.</summary>
public delegate void PacketHandler(ChtConnection connection, ReadOnlySpan<byte> packet);

/// <summary>
/// The receive side of one connection: handshake bytes first, then decryption in place, then framing into whole
/// packets, keeping an unfinished packet for the next read. One instance per connection.
/// </summary>
/// <remarks>
/// This is the receive pattern of CO2.1's GameServer.OnReceive (v2.48), moved out of the game code so any server can
/// use it. Decryption happens before framing because the Conquer ciphers cover the length header too.
/// </remarks>
public sealed class PacketPipeline
{
    private byte[]? _pending;
    private int _pendingLength;

    /// <summary>Creates a pipeline.</summary>
    /// <param name="framer">Finds packet boundaries in decrypted bytes.</param>
    /// <param name="cipher">The connection's cipher, or null for plain traffic.</param>
    /// <param name="handshake">A handshake that runs before normal packets, or null.</param>
    /// <param name="maxPacketSize">The largest packet accepted, trailer included. A bigger one closes the connection.</param>
    public PacketPipeline(IPacketFramer framer, IStreamCipher? cipher = null, IHandshake? handshake = null, int maxPacketSize = 4096)
    {
        ArgumentNullException.ThrowIfNull(framer);
        if (maxPacketSize < 4) throw new ArgumentOutOfRangeException(nameof(maxPacketSize));
        Framer = framer;
        Cipher = cipher;
        Handshake = handshake;
        MaxPacketSize = maxPacketSize;
    }

    /// <summary>The packet framer.</summary>
    public IPacketFramer Framer { get; }

    /// <summary>
    /// The connection's cipher. A handshake may change its key while it runs; do that under
    /// <see cref="ChtConnection.SendLock"/> so no send is encrypting at the same moment.
    /// </summary>
    public IStreamCipher? Cipher { get; set; }

    /// <summary>The handshake, or null.</summary>
    public IHandshake? Handshake { get; }

    /// <summary>The largest packet accepted.</summary>
    public int MaxPacketSize { get; }

    /// <summary>Bytes of an unfinished packet kept for the next read.</summary>
    public int PendingLength => _pendingLength;

    /// <summary>
    /// Handles one read. <paramref name="buffer"/> is the connection's receive buffer: it is decrypted in place.
    /// Returns false when the connection was closed for a protocol violation.
    /// </summary>
    internal bool Process(ChtConnection connection, byte[] buffer, int length, PacketHandler handler)
    {
        var offset = 0;
        var handshake = Handshake;
        if (handshake != null && !handshake.IsComplete)
        {
            var used = handshake.Receive(connection, this, buffer.AsSpan(0, length));
            if (used < 0 || used > length)
            {
                connection.Disconnect(DisconnectReason.ProtocolViolation, "server: the handshake was refused");
                return false;
            }
            if (!handshake.IsComplete || used == length || connection.Closing)
                return connection.Alive;
            //What follows the handshake in the same read is already under the new key (CO2.1 v2.48).
            offset = used;
            length -= used;
        }

        Cipher?.Decrypt(buffer.AsSpan(offset, length));

        byte[]? joined = null;
        try
        {
            ReadOnlySpan<byte> data = buffer.AsSpan(offset, length);
            if (_pendingLength > 0)
            {
                var total = _pendingLength + length;
                joined = ArrayPool<byte>.Shared.Rent(total);
                _pending.AsSpan(0, _pendingLength).CopyTo(joined);
                data.CopyTo(joined.AsSpan(_pendingLength));
                _pendingLength = 0;
                data = joined.AsSpan(0, total);
            }

            while (!data.IsEmpty)
            {
                var status = Framer.TryGetPacketLength(data, out var size);
                if (status == OperationStatus.NeedMoreData)
                {
                    if (data.Length >= MaxPacketSize)
                        return Violation(connection, "server: no packet header within " + MaxPacketSize + " bytes");
                    Keep(data);
                    break;
                }
                if (status != OperationStatus.Done || size <= 0)
                    return Violation(connection, "server: the client sent an invalid packet header");
                if (size > MaxPacketSize)
                    return Violation(connection, "server: the client sent a packet of " + size + " bytes (limit " + MaxPacketSize + ")");
                if (size > data.Length)
                {
                    Keep(data);
                    break;
                }
                handler(connection, data.Slice(0, size));
                if (!connection.Alive || connection.Closing)
                    return false; // kicked by that packet: the rest of the read doesn't count
                data = data.Slice(size);
            }
            return true;
        }
        finally
        {
            if (joined != null)
                ArrayPool<byte>.Shared.Return(joined);
        }
    }

    private static bool Violation(ChtConnection connection, string why)
    {
        connection.Disconnect(DisconnectReason.ProtocolViolation, why);
        return false;
    }

    //Keeps the start of a packet that is still arriving, in an array made once per connection (CO2.1 Rev 97).
    private void Keep(ReadOnlySpan<byte> part)
    {
        _pending ??= new byte[MaxPacketSize];
        part.CopyTo(_pending);
        _pendingLength = part.Length;
    }
}
