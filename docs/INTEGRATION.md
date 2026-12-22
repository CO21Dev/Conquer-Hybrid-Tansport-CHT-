# Putting CHT into your server

The idea is you keep everything above the socket: packet handlers, players, game loop, database. You only swap the
part that accepts connections, reads bytes, decrypts them and sends stuff back.

Do it one port at a time. Get the login port working, then the game port. Keep your old socket code around (a config
switch or a separate build) until you've had players on the new one for a while.

## 1. Add the projects

```
dotnet add YourServer.csproj reference path/to/CHT/src/CHT.Core/CHT.Core.csproj
dotnet add YourServer.csproj reference path/to/CHT/src/CHT.Conquer/CHT.Conquer.csproj
```

Or in Visual Studio: add both projects to your solution and Add > Project Reference. Your server needs to be on
.NET 8 or newer.

## 2. Find your old socket code

Most sources have the same handful of pieces. Find them first so you know what you're replacing:

| What you have now | What it becomes |
| --- | --- |
| Server socket class (Listen / BeginAccept) | `ChtServer` |
| Client wrapper (holds the Socket, has `Send(byte[])`) | `ChtConnection` |
| Receive callback that decrypts and splits packets | `PacketPipeline` (or keep yours, see step 7) |
| Cipher classes | `AuthCipher`, `BlowfishCfb64`, `DhKeyExchange` in CHT.Conquer |
| Key exchange code on the player | `GameHandshake` |
| `client.Owner` / `client.Player` field | `connection.State` |
| Disconnect callback | `ChtServer.OnDisconnect` |

## 3. Login port

```csharp
var login = new ChtServer(new ChtServerOptions
{
    Name = "Login",
    EndPoint = new IPEndPoint(IPAddress.Any, 9958),
    ReceiveBufferSize = 1024,
    IsIdle = _ => true,   // close login connections that hang around
    IdleSeconds = 60,
});
login.PipelineFactory = ConquerPipelines.Login;
login.OnConnect = c => c.State = new LoginClient(c);
login.OnPacket = (c, packet) => LoginHandler.Handle((LoginClient)c.State!, packet);
login.Start();
```

`packet` is decrypted and starts with the length and type like you're used to. If your handlers take a `byte[]`, use
`packet.ToArray()`. If they use pointers, `fixed (byte* p = packet)` works on the span.

Send the answer with `c.Send(replyBytes)`. It gets encrypted for you.

## 4. Game port

```csharp
var game = new ChtServer(new ChtServerOptions
{
    Name = "Game",
    EndPoint = new IPEndPoint(IPAddress.Any, 5816),
    IsIdle = c => c.Pipeline?.Handshake?.IsComplete != true,   // never finished the key exchange
    IdleSeconds = 30,
});
game.PipelineFactory = c => ConquerPipelines.Game(c);
game.OnConnect = c => c.State = new Player(c);
game.OnPacket = (c, packet) => GameHandler.Handle((Player)c.State!, packet);
game.OnDisconnect = c => ((Player)c.State!).Disconnect();
game.Start();
```

The key exchange is handled by the pipeline. The server sends its key packet as soon as the client connects, and
`OnPacket` only starts getting packets after the exchange is done. If your source uses a different starting key, pass
it: `ConquerPipelines.Game(c, myKey)`.

Game packets come in with the 8 byte `TQClient` seal still on the end, same as most sources expect. When you send,
write `TQServer` into the last 8 bytes of each packet like you already do (`ConquerSeal.WriteServer(packet)` if you
want a helper).

Older clients that use the XOR cipher on the game port too: use `ConquerPipelines.LegacyGame` instead.

## 5. Threads

`OnPacket` runs on a network thread. Packets from one client always come in order and never two at once, but different
clients run at the same time.

If your handlers aren't thread safe (most aren't), copy the packet and queue it for your game loop:

```csharp
game.OnPacket = (c, packet) =>
{
    var copy = packet.ToArray();          // the span is only good during this call
    GameLoop.Enqueue(() => GameHandler.Handle((Player)c.State!, copy));
};
```

`OnDisconnect` runs once per connection, after any packet from that client that was being handled has finished. It always
runs on a thread pool thread, never inside your `Send` or `Disconnect` call, so it can take your world lock without hanging
the game loop. That also means the logout happens a moment after `Disconnect()` returns, not during it.

## 6. Sending

```csharp
player.Connection.Send(packet);              // one packet
player.Connection.Send(batch, packetCount);  // several packets back to back, one socket send
```

- It copies your bytes, so you can reuse your buffer right after.
- It encrypts and queues under the connection's `SendLock`, so the bytes go out in the same order the cipher saw them.
  Don't encrypt anything yourself and then send it some other way, that's how you get a client that disconnects for no
  reason.
- It returns false if the client is gone or closing. No exception.
- A client that stops reading gets dropped once 1 MB is waiting for it (`MaxPendingSendBytes`).

If you already batch a player's packets per tick (CO2.1 does), just send the whole batch in one `Send` call. Blowfish
CFB is a stream cipher so a batch encrypts the same as the packets one by one.

## 7. Keeping your own receive code

If you'd rather keep your own decrypt and split code for now, don't set `PipelineFactory`. You get the raw reads
instead:

```csharp
game.OnReceive = (c, buffer, length) => MyOldReceive(c, buffer, length);
```

`buffer` is the connection's own receive buffer and only the first `length` bytes are new. Decrypt it in place and copy
out what you need before you return. This is how CO2.1's `GameServer.OnReceive` works. You can move to the pipeline
later.

In that mode you also do your own encryption, so send with `SendRaw` inside `SendLock`:

```csharp
lock (c.SendLock)
{
    myCipher.Encrypt(bytes);
    c.SendRaw(bytes, bytes.Length, 1, pooled: false);
}
```

## 8. Kicking and closing

```csharp
c.Disconnect();                                 // now, anything queued is dropped
c.DisconnectAfterSend("server: kicked by GM");  // send what's queued, then close
```

Use `DisconnectAfterSend` when you want the client to actually see your last packet (a kick message, "server is
full", that kind of thing). It gives up and closes anyway after `FlushTimeout` (5 seconds).

From that call on, anything the client sends is thrown away, so a kicked player can't keep doing stuff. Once your last
packet is out, CHT waits up to `CloseTimeout` (2 seconds) for the client to hang up and then closes. `OnDisconnect` comes
after that. If you want the player out of the world right away, do it when you kick.

`c.Reason` and `c.CloseReason` tell you why a connection closed, handy for your logs.

## 9. Limits and bans

These are on by default (numbers are what CO2.1 uses):

| Option | Default | What it does |
| --- | --- | --- |
| `MaxOpenPerIp` | 10 | open connections per address |
| `MaxConnectionsPerMinute` | 10 | new connections per address per minute before a block |
| `BlockDuration` | 30 min | how long that block lasts |
| `MaxConnections` | 0 (off) | total connections on the port |
| `ExemptLocalAndLan` | true | your PC and 10.x / 172.16-31.x / 192.168.x skip all of it |
| `ReceiveTimeoutSeconds` | 0 (off) | close if the client sends nothing for this long |

Trust an extra address (like a load test box): `game.Guard.SetTrusted("203.0.113.7, 100.64.0.0/10")`.
Lift a block: `game.Guard.Unblock(address)`. `game.Guard.Limited` tells you every time someone gets refused.

## 10. Shutting down

```csharp
game.Stop();                               // stop taking new players, keep the ones online
game.Start();                              // open the port again
game.Shutdown(TimeSpan.FromSeconds(5));    // flush everyone, close, wait for them
```

Save your players in `OnDisconnect` and `Shutdown` covers it: it waits for those handlers to finish, up to
`ShutdownSaveTimeout` (30 seconds). It returns false if someone had to be cut off or a save didn't finish in time, and logs
the second one.

Two things to watch for. If `OnDisconnect` only queues the save on your game loop, let the loop finish its queue before you
exit. And don't call `Shutdown` from a packet handler or while holding a lock your `OnDisconnect` needs, because it would
be waiting for itself.

## Before you go live

- [ ] Log in and play on your client with the new login port, then the new game port.
- [ ] Hop maps, trade, drop and pick up a bunch of stuff. Watch for random disconnects.
- [ ] Kill the client mid game and make sure the player gets saved and logged out once.
- [ ] Reconnect a few clients from one PC with `ExemptLocalAndLan = false` to see the limits work.
- [ ] Leave it running overnight with your bots and watch memory and the connection count.
