using System.Text;
using LiveCamHost.Services;

namespace LiveCamHost.Tests;

public sealed class CsfpProtocolTests
{
    [Fact]
    public void ParsesFramesAcrossArbitraryChunkSplits()
    {
        var proto = new CsfpProtocol();
        var received = new List<(byte Type, byte[] Payload)>();
        proto.FrameReceived += (t, p) => received.Add((t, p));

        byte[] p1 = Encoding.UTF8.GetBytes("""{"hostId":"win-pc","streamActive":true}""");
        byte[] p2 = [0x01, 0x00, 0x00, 0x00, 0x80, 0x02, 0xE0, 0x01, 0xFF, 0xD8, 0xFF, 0xD9];
        byte[] stream = [.. CsfpProtocol.BuildFrame(CsfpProtocol.FtHostHello, p1), .. CsfpProtocol.BuildFrame(CsfpProtocol.FtCamFrame, p2)];

        for (int i = 0; i < stream.Length; i += 5)
        {
            proto.Feed(stream.AsSpan(i, Math.Min(5, stream.Length - i)));
        }

        Assert.Equal(2, received.Count);
        Assert.Equal(CsfpProtocol.FtHostHello, received[0].Type);
        Assert.Equal(p1, received[0].Payload);
        Assert.Equal(CsfpProtocol.FtCamFrame, received[1].Type);
        Assert.Equal(p2, received[1].Payload);
        Assert.Equal(0, proto.CrcErrors);
    }

    [Fact]
    public void RejectsCorruptedCrcAndExtractsLegacySerialText()
    {
        var proto = new CsfpProtocol();
        var received = new List<byte>();
        var textLines = new List<string>();
        proto.FrameReceived += (t, _) => received.Add(t);
        proto.NonProtocolTextLineReceived += l => textLines.Add(l);

        byte[] bad = CsfpProtocol.BuildJsonFrame(CsfpProtocol.FtPong, "{\"ok\":true}");
        bad[^1] ^= 0xFF;
        byte[] good = CsfpProtocol.BuildJsonFrame(CsfpProtocol.FtStatusEvent, "{\"device\":\"ESP32-S3-CamGateway\"}");

        proto.Feed(Encoding.ASCII.GetBytes("Servo: 0 -> 112\r\nStepper: clockwise\r\n"));
        proto.Feed(bad);
        proto.Feed(good);

        Assert.Equal(["Servo: 0 -> 112", "Stepper: clockwise"], textLines);
        Assert.Single(received);
        Assert.Equal(CsfpProtocol.FtStatusEvent, received[0]);
        Assert.Equal(1, proto.CrcErrors);
    }

    [Fact]
    public void ComputesStandardCrc16CcittFalse()
    {
        ushort crc = CsfpProtocol.ComputeCrc16Ccitt(Encoding.ASCII.GetBytes("123456789"));
        Assert.Equal((ushort)0x29B1, crc);
    }
}
