# CHT — Conquer Hybrid Transport

CHT is a reusable TCP transport component for Conquer Online server projects. It provides the connection and byte-stream layer while leaving each server's protocol revision, encryption, authentication, player sessions, and gameplay logic under the host application's control.

The intent is to let a server replace its existing socket/receive/send implementation without having to replace its packet handlers or game systems.

## Contents

| Path | Purpose |
|---|---|
| `src/CHT.Core` | TCP listener, client lifecycle, packet delivery, ordered sending, and configurable limits |
| `src/CHT.Conquer` | A packet framer for the two-byte total-length header format |
| `examples/CHT.SampleServer` | Minimal listener demonstrating the public API |
| `tests/CHT.Tests` | Initial framing and configuration smoke tests |
| `docs/INTEGRATION.md` | Step-by-step guide for adapting an existing server |
| `docs/PROTOCOL.md` | Protocol responsibilities and revision compatibility |

## Requirements

- .NET 10 SDK
- Visual Studio 2022, JetBrains Rider, or the .NET command-line tools
- A Conquer Online client revision whose packet framing has been independently verified

## 1. Build the solution

Open `CHT.sln`, or run these commands from the directory containing it:

```bash
dotnet restore CHT.sln
dotnet build CHT.sln -c Release
```

## 2. Run the sample server

```bash
dotnet run --project examples/CHT.SampleServer/CHT.SampleServer.csproj
```

The sample binds to port `5816` on all local interfaces. It prints connection and packet events. It is a transport demonstration only; it is not a complete Conquer Online login or game server. Do not expose it to the public internet as a production service.

## 3. Run the smoke tests

```bash
dotnet run --project tests/CHT.Tests/CHT.Tests.csproj -c Release
```

These are initial smoke tests, not a substitute for integration, protocol, concurrency, or load testing.

## 4. Add CHT to an existing server

The easiest starting point is to add project references to `CHT.Core` and `CHT.Conquer`, then follow [`docs/INTEGRATION.md`](docs/INTEGRATION.md). Keep the existing packet handlers and game logic. Replace one network endpoint at a time, beginning with a test listener rather than immediately replacing every login, game, and map connection.

## Minimal setup

```csharp
using System.Net;
using CHT.Core;
using CHT.Conquer;

var options = new ChtServerOptions
{
    EndPoint = new IPEndPoint(IPAddress.Any, 5816),
    PacketFramer = new ConquerPacketFramer(bigEndianLength: false),
    MaxPacketSize = 16 * 1024,
    MaxBufferedBytesPerClient = 64 * 1024,
    MaxPendingSendBytesPerClient = 256 * 1024,
    ReceiveBufferSize = 16 * 1024,
    Backlog = 512,
    NoDelay = true
};

await using var server = new ChtServer(options);

server.ClientConnected += client =>
    Console.WriteLine($"Connected: {client.RemoteEndPoint}");

server.PacketReceived += (client, packet) =>
{
    // Forward to your existing packet dispatcher.
    // Copy packet.ToArray() if processing will happen after this callback returns.
};

server.ClientDisconnected += (client, error) =>
    Console.WriteLine($"Disconnected: {client.RemoteEndPoint}; {error?.Message}");

await server.StartAsync();
```

To send a packet, retain the associated `ChtClient` and call:

```csharp
await client.SendAsync(packetBytes);
```

The queued packet is copied before `SendAsync` returns. Writes for a connection are sent in queue order, including handling partial socket sends.

## Important compatibility note

The included `ConquerPacketFramer` reads the first two bytes as the **total packet length**, with little-endian byte order by default. That is not a guarantee for every Conquer Online client revision or custom source. Verify the exact client protocol before use. If the header rules differ, implement `IPacketFramer` for that revision. See [`docs/PROTOCOL.md`](docs/PROTOCOL.md).

## Project status

This is an initial standalone package. It is not yet a certified drop-in replacement for all Conquer Online server sources. Build it, run the tests, integrate against a specific client revision, and complete soak/load testing before production use. No compatibility or performance figures are claimed by this release.

## License

See `LICENSE` for the license terms. Check that the license is suitable for your intended distribution and preserve required notices when redistributing the package.
