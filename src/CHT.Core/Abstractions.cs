using System.Buffers;

namespace CHT;

/// <summary>
/// A stream cipher with separate encrypt and decrypt state, used in place. Each call carries on from where the
/// last one stopped, so bytes can be split across calls however they arrive.
/// </summary>
/// <remarks>
/// CHT calls <see cref="Decrypt"/> only from the connection's receive path (one read at a time) and
/// <see cref="Encrypt"/> only under the connection's send lock, so an implementation needs no locking of its own.
/// </remarks>
public interface IStreamCipher
{
    /// <summary>Decrypts <paramref name="data"/> in place.</summary>
    void Decrypt(Span<byte> data);

    /// <summary>Encrypts <paramref name="data"/> in place.</summary>
    void Encrypt(Span<byte> data);
}

/// <summary>Finds packet boundaries in decrypted bytes.</summary>
public interface IPacketFramer
{
    /// <summary>
    /// Reads the length of the first packet in <paramref name="data"/>.
    /// </summary>
    /// <returns>
    /// <see cref="OperationStatus.Done"/> with the whole packet's length (header and any trailer included);
    /// <see cref="OperationStatus.NeedMoreData"/> when the header is not complete yet;
    /// <see cref="OperationStatus.InvalidData"/> when the header is impossible (the connection is closed).
    /// </returns>
    OperationStatus TryGetPacketLength(ReadOnlySpan<byte> data, out int length);
}

/// <summary>
/// The start of a connection that does not follow the normal packet framing, such as a key exchange. While
/// <see cref="IsComplete"/> is false, every read goes here first.
/// </summary>
public interface IHandshake
{
    /// <summary>True once the handshake is done and normal packets follow.</summary>
    bool IsComplete { get; }

    /// <summary>Called once, right after the connection is accepted (for example to send the server's key).</summary>
    void Start(ChtConnection connection);

    /// <summary>
    /// Takes handshake bytes from the start of <paramref name="data"/>, still encrypted. Decrypts only the bytes it
    /// uses (through <see cref="PacketPipeline.Cipher"/>) and may switch the cipher's key when it completes.
    /// </summary>
    /// <returns>How many bytes from the start were used, or -1 to refuse the connection.</returns>
    int Receive(ChtConnection connection, PacketPipeline pipeline, Span<byte> data);
}

/// <summary>Where CHT writes its log lines. The default writes to the console.</summary>
public interface IChtLog
{
    /// <summary>A notable event: a blocked address, a reopened port.</summary>
    void Event(string message);

    /// <summary>An unexpected error that CHT caught and recovered from.</summary>
    void Error(string message, Exception exception);
}

/// <summary>Writes log lines to the console.</summary>
public sealed class ConsoleChtLog : IChtLog
{
    /// <summary>The shared instance.</summary>
    public static readonly ConsoleChtLog Instance = new();

    /// <inheritdoc />
    public void Event(string message) => Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}");

    /// <inheritdoc />
    public void Error(string message, Exception exception) =>
        Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}: {exception}");
}

/// <summary>Why a connection closed.</summary>
public enum DisconnectReason
{
    /// <summary>The other end closed or reset the connection.</summary>
    Remote,
    /// <summary>The host closed it (<c>Disconnect</c> or <c>DisconnectAfterSend</c>).</summary>
    Host,
    /// <summary>The idle check closed it.</summary>
    Idle,
    /// <summary>The client sent something the protocol does not allow (bad length, failed handshake).</summary>
    ProtocolViolation,
    /// <summary>The client stopped reading and too many bytes were waiting for it.</summary>
    SendOverflow,
    /// <summary>A receive or packet handler threw; the stream cannot be trusted after that.</summary>
    HandlerError,
    /// <summary>The server is shutting down.</summary>
    Shutdown,
}
