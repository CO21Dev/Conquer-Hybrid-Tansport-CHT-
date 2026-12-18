# Protocol responsibilities and compatibility

CHT is a transport layer, not a universal Conquer Online protocol implementation. Conquer Online server sources and client revisions may differ in packet headers, byte order, encryption, handshakes, and connection-transfer behavior. Compatibility must be established against a specific client build.

## What CHT handles

- Accepting TCP connections.
- Receiving bytes from each connection.
- Accumulating bytes until complete framed packets are available.
- Delivering complete packets to the host application.
- Queueing outgoing packets and sending them in order for each connection.
- Handling partial socket sends.
- Applying configured receive, packet, and pending-send limits.
- Closing connections and reporting lifecycle events.

## What the host server must handle

- Exact client-revision protocol rules.
- Encryption, key exchange, and handshake sequencing.
- Login, authentication, account security, and character selection.
- Packet decoding, validation, dispatch, and game logic.
- Player objects, session ownership, and game-loop scheduling.
- Login-to-game or game-to-map transfer tokens and validation.
- IP restrictions, rate limits, abuse detection, and application-level timeouts.
- Logging, metrics, and operational monitoring appropriate to the deployment.

## Included packet framer

`CHT.Conquer.ConquerPacketFramer` delegates to a two-byte total-length prefix framer. By default, the length is read as little-endian. Pass `bigEndianLength: true` to read it as big-endian:

```csharp
var framer = new ConquerPacketFramer(bigEndianLength: false);
```

This implementation is only appropriate when the target protocol uses those exact rules. Verify whether the length includes the header or describes only the payload. If the target differs, implement `CHT.Core.IPacketFramer` and configure CHT with that implementation.

## Framing and encryption order

Do not infer the correct processing order from the fact that a packet has a length header. Inspect the existing server implementation and verify against captured traffic from the exact client build. Determine whether the header is readable before decryption, whether encryption changes header bytes, and whether cipher state advances per byte, packet, or connection. Keep the proven host-side cryptographic implementation until the integrated path has been tested.

## Revision compatibility record

For each supported client revision, maintain a record containing:

| Item | Verified value |
|---|---|
| Client build/revision | Record exact build identifier |
| Header size | Record bytes |
| Length byte order | Little-endian / big-endian / custom |
| Length meaning | Total packet size / payload size / custom |
| Minimum and maximum packet size | Record observed and enforced limits |
| Encryption stage | Before framing / after framing / custom |
| Handshake behavior | Document required exchange |
| Login/game transfer behavior | Document endpoint and token flow |
| Integration test result | Pass/fail, date, and test build |

Do not label a revision supported until its framing, encryption, handshake, and end-to-end login path have been tested.
