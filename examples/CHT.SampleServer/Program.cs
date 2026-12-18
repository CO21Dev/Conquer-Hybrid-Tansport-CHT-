using System.Buffers.Binary;
using System.Net;
using CHT;
using CHT.Conquer;

// Tiny demo: a login port and a game port that just print what comes in.
// Not a real server, there's no account check or anything. It's here so you can see the wiring.

var login = new ChtServer(new ChtServerOptions
{
    Name = "Login",
    EndPoint = new IPEndPoint(IPAddress.Any, 9958),
    ReceiveBufferSize = 1024,
    IsIdle = _ => true, // a login connection only lives a few seconds
    IdleSeconds = 60,
});
login.PipelineFactory = ConquerPipelines.Login;
login.OnPacket = (client, packet) =>
{
    var type = BinaryPrimitives.ReadUInt16LittleEndian(packet[2..]);
    Console.WriteLine($"[login] {client} sent packet {type} ({packet.Length} bytes)");
    // a real server checks the account here, sends the 1055 answer, and the client hangs up on its own
};
login.OnDisconnect = client => Console.WriteLine($"[login] {client} gone ({client.Reason})");

var game = new ChtServer(new ChtServerOptions
{
    Name = "Game",
    EndPoint = new IPEndPoint(IPAddress.Any, 5816),
    // drop connections that never finish the key exchange
    IsIdle = c => c.Pipeline?.Handshake?.IsComplete != true,
    IdleSeconds = 30,
});
game.PipelineFactory = c => ConquerPipelines.Game(c);
game.OnConnect = client => Console.WriteLine($"[game] {client} connected, key exchange started");
game.OnPacket = (client, packet) =>
{
    var type = BinaryPrimitives.ReadUInt16LittleEndian(packet[2..]);
    Console.WriteLine($"[game] {client} sent packet {type} ({packet.Length} bytes)");
    // copy it if you hand it to another thread: packet.ToArray()
};
game.OnDisconnect = client => Console.WriteLine($"[game] {client} gone ({client.Reason}: {client.CloseReason})");

login.Start();
game.Start();
Console.WriteLine("Listening on 9958 (login) and 5816 (game). Enter to stop.");
Console.ReadLine();
game.Shutdown(TimeSpan.FromSeconds(5));
login.Shutdown(TimeSpan.FromSeconds(5));
