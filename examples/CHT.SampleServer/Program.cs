using System.Net;
using CHT.Core;
using CHT.Conquer;

var options = new ChtServerOptions
{
    EndPoint = new IPEndPoint(IPAddress.Any, 5816),
    PacketFramer = new ConquerPacketFramer(),
    MaxPacketSize = 16 * 1024,
    MaxBufferedBytesPerClient = 64 * 1024
};

await using var server = new ChtServer(options);
server.ClientConnected += client => Console.WriteLine($"Connected: {client.RemoteEndPoint}");
server.ClientDisconnected += (client, error) => Console.WriteLine($"Disconnected: {client.RemoteEndPoint}{(error == null ? string.Empty : $" ({error.Message})")}");
server.PacketReceived += (client, packet) =>
{
    Console.WriteLine($"Received {packet.Length} bytes from {client.RemoteEndPoint}");
    // Pass the packet to the server's existing protocol and game logic here.
};

await server.StartAsync();
Console.WriteLine($"CHT listening on {options.EndPoint}. Press Enter to stop.");
Console.ReadLine();
await server.StopAsync();
