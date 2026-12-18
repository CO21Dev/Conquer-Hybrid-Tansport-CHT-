# Protocol notes

CHT gets you from raw TCP to whole, decrypted packets. Everything after that (what the packets mean, accounts,
characters, game logic) is your server's job.

## How a read gets handled

1. Bytes come in on the socket.
2. If there's a handshake that isn't done (the game key exchange), it gets the bytes first. It only decrypts the bytes
   that belong to it, then switches the key. Whatever is left in that read is already under the new key.
3. The rest is decrypted in place.
4. The framer reads the length and cuts out whole packets. A half packet is kept for the next read.
5. Each packet goes to `OnPacket`.

Sending is the other way around: `Send` encrypts and queues under the connection's lock, and the queue goes out in
order, finishing partial sends.

## What's built in

| Piece | Used for |
| --- | --- |
| `AuthCipher` | login port, both ways (and the game port on old clients) |
| `BlowfishCfb64` | game port, 5017 and up. Same output as OpenSSL `BF_cfb64_encrypt` |
| `DhKeyExchange` + `GameHandshake` | the game port key exchange (server talks first) |
| `ConquerFramer.Login` | ushort length at the start, length counts the whole packet |
| `ConquerFramer.Game` | same, plus the 8 byte seal the length doesn't count |

## Adding another client version

If your client does something different, you don't need to touch the core. Write your own pieces and build a
`PacketPipeline` with them:

- `IStreamCipher` for a different cipher (Encrypt and Decrypt in place, keep your own state between calls).
- `IPacketFramer` for a different header. Return `NeedMoreData` until you can read the length, `InvalidData` for
  garbage (the client gets dropped).
- `IHandshake` for a different exchange. `Start` runs when the client connects, `Receive` gets bytes until you set
  `IsComplete`. Change the key inside `lock (connection.SendLock)`.

```csharp
server.PipelineFactory = c => new PacketPipeline(new MyFramer(), new MyCipher(), new MyHandshake(), maxPacketSize: 8192);
```

## Notes on clients I've checked

Fill this in as you test things:

| Client | Login | Game | Tested |
| --- | --- | --- | --- |
| 5065 | XOR, 1 KB max | Blowfish + DH, seal | yes, it's what CO2.1 runs |
