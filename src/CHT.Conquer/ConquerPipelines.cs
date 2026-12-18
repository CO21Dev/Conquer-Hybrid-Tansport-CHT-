using System.Text;
using CHT;

namespace CHT.Conquer;

/// <summary>Ready-made receive pipelines for the common Conquer setups. Pass one to <see cref="ChtServer.PipelineFactory"/>.</summary>
public static class ConquerPipelines
{
    /// <summary>The fixed Blowfish key the game connection starts with, before the key exchange.</summary>
    public static readonly byte[] DefaultGameKey = Encoding.ASCII.GetBytes("DR654dt34trg4UI6");

    /// <summary>Login server: the XOR cipher, no seal, packets up to 1 KB.</summary>
    public static PacketPipeline Login(ChtConnection connection) =>
        new(ConquerFramer.Login, new AuthCipher(), null, maxPacketSize: 1024);

    /// <summary>
    /// Game server for the Blowfish + key exchange patches (5017 and up, as in CO2.1 on 5065): starting key, then the DH
    /// exchange, then packets with the 8 byte seal, up to <paramref name="maxPacketSize"/>.
    /// </summary>
    public static PacketPipeline Game(ChtConnection connection, byte[]? startingKey = null, int maxPacketSize = 4096)
    {
        var cipher = new BlowfishCfb64();
        cipher.SetKey(startingKey ?? DefaultGameKey);
        return new PacketPipeline(ConquerFramer.Game, cipher, new GameHandshake(cipher), maxPacketSize);
    }

    /// <summary>
    /// Game server for older patches that use the login XOR cipher on the game port too, with no seal and no exchange.
    /// </summary>
    public static PacketPipeline LegacyGame(ChtConnection connection, int maxPacketSize = 4096) =>
        new(ConquerFramer.Login, new AuthCipher(), null, maxPacketSize);
}
