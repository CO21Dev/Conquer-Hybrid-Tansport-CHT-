# Integrating CHT into an existing Conquer Online server

This guide describes a controlled migration from an existing socket implementation to CHT. The recommended approach is to preserve the server's packet handlers, player/session classes, encryption implementation, and game loops. Replace the transport boundary first, then integrate protocol-specific behavior deliberately.

## Before changing the server

1. Make a separate branch or full backup of the server source.
2. Record the exact client revision/build being supported.
3. Identify each listener separately: login, game, and any map/channel endpoints used by that source.
4. Locate the existing accepted-client type, receive callback, send method, disconnect path, and packet dispatcher.
5. Record current behavior and baseline measurements: active connections, CPU, allocations, managed heap, working set, packet throughput, latency, and game-loop tick time.
6. Confirm how the existing source handles encryption and whether it transforms bytes before or after packet framing.

Do not replace all server endpoints in one change. Start with a development listener and a small number of test clients.

## Add the projects

For a source tree built with the .NET CLI, add references to the projects:

```bash
dotnet add path/to/YourServer.csproj reference path/to/CHT/src/CHT.Core/CHT.Core.csproj
dotnet add path/to/YourServer.csproj reference path/to/CHT/src/CHT.Conquer/CHT.Conquer.csproj
```

Alternatively, add both projects to the solution in Visual Studio and use **Add > Project Reference**. Ensure the target frameworks are compatible.

## Step 1 — Verify packet framing

TCP is a byte stream. One receive operation may contain part of a packet, exactly one packet, or several packets. The transport must reconstruct packet boundaries using the target protocol's framing rules.

The included `ConquerPacketFramer` expects:

- A two-byte length field at the start of each packet.
- The length field describes the total packet size, including the header.
- Little-endian byte order by default.

The constructor accepts `bigEndianLength: true` for big-endian length fields. Do not choose the byte order based on assumption. Capture or inspect known-good packets from the exact client revision and confirm the length semantics.

If the target source uses a different header, encryption order, prefix, or framing rule, implement `IPacketFramer`:

```csharp
using CHT.Core;

public sealed class MyRevisionFramer : IPacketFramer
{
    public int GetPacketLength(ReadOnlySpan<byte> bufferedData)
    {
        // Return 0 only when more bytes are required.
        // Return the complete packet length when the header is available.
        // Reject invalid lengths by throwing an appropriate exception.
        throw new NotImplementedException();
    }
}
```

The framer should not return a length until enough header bytes are available. It must reject impossible or malformed lengths rather than returning an arbitrary fallback. The transport checks the returned length against configured limits.

## Step 2 — Configure a listener

Create one `ChtServer` instance for each endpoint you intend to migrate. Use the endpoint and resource limits appropriate for that listener:

```csharp
var options = new ChtServerOptions
{
    EndPoint = new IPEndPoint(IPAddress.Any, 5816),
    PacketFramer = new ConquerPacketFramer(),
    ReceiveBufferSize = 16 * 1024,
    MaxPacketSize = 16 * 1024,
    MaxBufferedBytesPerClient = 64 * 1024,
    MaxPendingSendBytesPerClient = 256 * 1024,
    Backlog = 512,
    NoDelay = true
};

var server = new ChtServer(options);
await server.StartAsync();
```

The values above are illustrative starting values, not universal tuning recommendations. Set `MaxPacketSize` to a value supported by the actual protocol and server. `MaxBufferedBytesPerClient` must be at least `MaxPacketSize`. Choose the pending-send limit based on the largest legitimate burst you expect to queue for one client.

## Step 3 — Connect the existing packet dispatcher

Subscribe to `PacketReceived` and pass each complete packet to the server's existing dispatch code:

```csharp
server.PacketReceived += (client, packet) =>
{
    ExistingPacketDispatcher.Handle(client, packet);
};
```

This is illustrative; adapt the call to the actual method signature in your source.

**Packet memory lifetime:** the `ReadOnlyMemory<byte>` passed to the event is backed by the receive buffer and is only valid for the duration of the callback. If your dispatcher queues work to another thread, posts to a game loop, or otherwise processes the packet later, copy it first:

```csharp
var ownedPacket = packet.ToArray();
GameLoop.Enqueue(() => ExistingPacketDispatcher.Handle(client, ownedPacket));
```

Do not retain the supplied memory directly for deferred processing.

Also decide where packet processing runs. The event is raised from the connection's receive task. If the existing packet handlers are not thread-safe or must run on a specific game loop, enqueue an owned copy to that loop rather than invoking them directly.

## Step 4 — Associate the existing session

CHT does not create player objects or own account/session state. Keep those objects in the host server. You can attach a host-owned session object to `ChtClient.State`:

```csharp
client.State = existingSession;
```

Or maintain a host-owned concurrent mapping keyed by `ChtClient`. Remove the association in `ClientDisconnected` and ensure the existing player/session cleanup path runs exactly once.

Do not assume a TCP connection is already an authenticated player. Authentication and character selection remain responsibilities of the host server.

## Step 5 — Route outgoing packets through CHT

Replace the old socket-send call for that connection with:

```csharp
await client.SendAsync(packetBytes);
```

CHT copies the supplied packet before queuing it and serializes sends for that connection. Do not leave a second code path writing directly to the same socket. Mixing independent writers can interleave packet bytes and corrupt the TCP stream.

If the existing send API is synchronous, decide how to bridge it safely. Prefer making the call chain asynchronous where practical. If the host must queue sends, ensure that queue has explicit limits and observes send failures; do not create unbounded fire-and-forget tasks.

## Step 6 — Handle connection lifecycle

Use the lifecycle events to create and remove host-side connection/session state:

```csharp
server.ClientConnected += client =>
{
    // Create connection-level state; do not assume authentication.
};

server.ClientDisconnected += (client, error) =>
{
    // Remove mappings and run host-side cleanup.
};
```

Treat a disconnect as normal lifecycle behavior. Cleanup should be idempotent because a server may receive disconnects during shutdown as well as during ordinary network failures.

Stop the listener during orderly server shutdown:

```csharp
await server.StopAsync();
await server.DisposeAsync();
```

If the server is declared with `await using`, disposal is performed automatically at the end of its scope. Avoid disposing the same instance concurrently from multiple shutdown paths.

## Step 7 — Integrate encryption and handshake behavior

Do not remove or bypass the existing Conquer Online cryptography, key exchange, login handshake, account validation, or server-transfer logic. Confirm the exact order in which the current source performs:

1. TCP receive.
2. Header inspection and packet framing.
3. Decryption or stream-cipher transformation.
4. Packet validation and dispatch.

Some protocols require framing before decryption; others require a different arrangement. CHT's included framer is not an encryption implementation. Place the existing cryptographic processing at the correct point for the target revision and test it with real client traffic.

## Step 8 — Migrate endpoints individually

For sources with separate login, game, and map/channel listeners:

1. Integrate one endpoint in a development build.
2. Confirm login and disconnect behavior.
3. Confirm outgoing packets and session cleanup.
4. Repeat for the next endpoint.
5. Test transitions between endpoints, including reconnects and invalid/expired transfer tokens.

Do not assume that a successful connection to one endpoint proves the others are compatible.

## Validation checklist

Before enabling CHT for real players, test all of the following against the target client revision:

- [ ] Build the complete solution in Release mode.
- [ ] Run the included smoke tests.
- [ ] Verify packet header length and byte order from known-good client traffic.
- [ ] Verify a header split across multiple TCP receives.
- [ ] Verify a payload split across multiple receives.
- [ ] Verify multiple complete packets arriving in one receive.
- [ ] Verify malformed, undersized, and oversized packet lengths are rejected.
- [ ] Verify encrypted packets are framed and decrypted in the correct order.
- [ ] Verify login, authentication, character selection, and server transfer.
- [ ] Verify outgoing packet order under concurrent send requests.
- [ ] Verify slow readers and send-queue limit behavior.
- [ ] Verify disconnect during receive and during send.
- [ ] Verify repeated connect/disconnect cycles do not leak sessions or resources.
- [ ] Verify shutdown with active clients.
- [ ] Run a representative soak test and compare resource use with the old transport.

## Rollback plan

Keep the original transport implementation available behind a configuration switch or separate build during initial deployment. If packet corruption, session leaks, unexpected disconnects, or performance regressions occur, stop the CHT listener and restore the previous transport. Do not delete the old implementation until the new path has passed the project's acceptance tests.
