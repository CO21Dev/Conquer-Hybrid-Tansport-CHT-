# CHT - Conquer Hybrid Transport

A socket layer for Conquer Online private servers. It takes care of accepting connections, reading, the Conquer
ciphers, splitting the stream into packets and sending stuff back in the right order, so your server code only deals
with whole decrypted packets.

This is the network code from my CO2.1 server (5065 client), pulled out into its own library so other emulators can use
it. Version 1 was a fresh rewrite that turned out to have a bunch of issues, so v2 goes back to the code that has
actually been running with players and builds on that.

## What it does

- Accept loop that doesn't die. If accepting breaks somehow, it logs it, retries, and every 30 seconds it connects to
  its own port to make sure it still works. If it doesn't, it reopens the port.
- Login cipher, Blowfish CFB64, and the DH key exchange for the 5017+ game server, all built in.
- Decrypts *before* framing (the cipher covers the length header so it has to be this way) and keeps half packets
  around until the rest shows up.
- Handles the client sending its first game packet in the same read as its key packet.
- Sends go out in the order they were encrypted, even with a bunch of threads sending at once. Partial socket sends
  get finished instead of cut off.
- `DisconnectAfterSend` to send a last packet and then hang up without losing it. Whatever the client sends after that is
  ignored.
- Per-IP limits, a connections-per-minute block, a total connection cap, idle timeouts. LAN and your own PC are
  skipped by default so you can test with a few clients.
- The disconnect event fires once, never while a packet from that same client is still being handled, and never from
  inside your own `Send` call.
- `Shutdown` waits for your disconnect handlers, so players are saved before it returns.
- 4 KB receive buffer per connection, pooled send buffers.

## Requirements

- .NET 8 or newer (the libraries build for net8.0 and net10.0)
- Visual Studio, Rider, or just the `dotnet` command line

## Build and test

```
dotnet build CHT.sln -c Release
dotnet test tests/CHT.Tests -c Release
```

The tests run real sockets on 127.0.0.1: split packets, packed reads, the full key exchange (also one byte at a time),
the login cipher, 8 threads sending at once, a client that stops reading, the connection limits, stop/start of the
listener, a client flooding the server, kicks, saving players on shutdown, and a few more.

## Quick example

```csharp
using CHT;
using CHT.Conquer;

var game = new ChtServer(new ChtServerOptions
{
    Name = "Game",
    EndPoint = new IPEndPoint(IPAddress.Any, 5816),
});
game.PipelineFactory = c => ConquerPipelines.Game(c);   // starting key, DH exchange, Blowfish, 8 byte seal
game.OnConnect = c => c.State = new MyPlayer(c);
game.OnPacket = (c, packet) => MyDispatcher.Handle((MyPlayer)c.State!, packet);
game.OnDisconnect = c => ((MyPlayer)c.State!).Logout();
game.Start();
```

Sending is `client.Send(bytes)`. It encrypts and queues, and returns false if the client is already gone (no
exceptions to catch when you broadcast to someone who just logged off).

There's a runnable demo in `examples/CHT.SampleServer` that opens 9958 and 5816 and prints what comes in.

## Plugging it into your server

See [docs/INTEGRATION.md](docs/INTEGRATION.md). Short version: you keep your packet handlers and game code, and swap
your socket class for `ChtServer` / `ChtConnection`.

## Which clients

| Client | Login port | Game port | Pipeline |
| --- | --- | --- | --- |
| 5017 and up (Blowfish + DH) | XOR cipher | Blowfish, key exchange, `TQClient`/`TQServer` seal | `ConquerPipelines.Login` / `ConquerPipelines.Game` |
| Older (XOR on both ports) | XOR cipher | XOR cipher, no seal | `ConquerPipelines.Login` / `ConquerPipelines.LegacyGame` |

5065 is what I run. The code it came from has been live on that client; this standalone package has the tests above
but give it a run on your own client before you put players on it. Newer clients that changed the cipher again
(CAST5 and so on) aren't in here yet, but you can add your own `IStreamCipher` / `IHandshake` without touching the core.
See [docs/PROTOCOL.md](docs/PROTOCOL.md).

## License

MIT, see `LICENSE`.
