using CHT.Core;
using CHT.Conquer;

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

var littleEndian = new ConquerPacketFramer();
Assert(littleEndian.GetPacketLength(new byte[] { 0x08 }) == 0, "An incomplete header must wait for more data.");
Assert(littleEndian.GetPacketLength(new byte[] { 0x08, 0x00 }) == 8, "Little-endian length was not decoded correctly.");

var bigEndian = new ConquerPacketFramer(bigEndianLength: true);
Assert(bigEndian.GetPacketLength(new byte[] { 0x00, 0x08 }) == 8, "Big-endian length was not decoded correctly.");

var options = new ChtServerOptions
{
    EndPoint = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0),
    PacketFramer = littleEndian
};

Console.WriteLine("CHT framing and configuration smoke tests passed.");
