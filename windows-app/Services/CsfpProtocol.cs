using System.Buffers.Binary;
using System.Text;

namespace LiveCamHost.Services;

/// <summary>
/// CSFP binary framing protocol matching esp32_cam_gateway.ino (and esp-hosting's CSFP).
/// Format: [0..3]="CSFP", [4]=type, [5..8]=len(LE), [9..9+len)=payload, [9+len..11+len)=CRC16-CCITT(LE).
/// </summary>
public sealed class CsfpProtocol
{
    public const int HeaderLength = 9;
    public const int TrailerLength = 2;
    public const int MaxPayloadLength = 512 * 1024;
    private static readonly byte[] MagicBytes = [(byte)'C', (byte)'S', (byte)'F', (byte)'P'];

    public const byte FtPing = 0x01;
    public const byte FtPong = 0x02;
    public const byte FtHostHello = 0x03;
    public const byte FtHostBye = 0x04;
    public const byte FtSetWifi = 0x05;
    public const byte FtGetStatus = 0x06;
    public const byte FtStatusEvent = 0x07;
    public const byte FtSelectHost = 0x08;
    public const byte FtHttpReq = 0x10;
    public const byte FtHttpResStart = 0x11;
    public const byte FtHttpResChunk = 0x12;
    public const byte FtHttpResEnd = 0x13;
    public const byte FtHttpResAbort = 0x14;
    public const byte FtCamFrame = 0x20;
    public const byte FtCamCtrl = 0x21;
    public const byte FtCamTokens = 0x22;
    public const byte FtSensorTelemetry = 0x30;
    public const byte FtSortRequest = 0x31;
    public const byte FtSortCommand = 0x32;
    public const byte FtSortResult = 0x33;
    public const byte FtWasteCmd = 0x34;

    private readonly List<byte> _rxBuffer = new(65536);
    private readonly List<byte> _textLineBuffer = new(256);

    public long ValidFramesReceived { get; private set; }
    public long CrcErrors { get; private set; }

    public event Action<byte, byte[]>? FrameReceived;
    public event Action<string>? NonProtocolTextLineReceived;

    public void Reset()
    {
        _rxBuffer.Clear();
        _textLineBuffer.Clear();
        ValidFramesReceived = 0;
        CrcErrors = 0;
    }

    public static byte[] BuildFrame(byte frameType, ReadOnlySpan<byte> payload)
    {
        int totalLen = HeaderLength + payload.Length + TrailerLength;
        var frame = new byte[totalLen];
        MagicBytes.CopyTo(frame, 0);
        frame[4] = frameType;
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(5, 4), (uint)payload.Length);
        if (!payload.IsEmpty)
        {
            payload.CopyTo(frame.AsSpan(HeaderLength));
        }

        ushort crc = ComputeCrc16Ccitt(frame.AsSpan(4, 5 + payload.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(HeaderLength + payload.Length, 2), crc);
        return frame;
    }

    public static byte[] BuildJsonFrame(byte frameType, string json) =>
        BuildFrame(frameType, Encoding.UTF8.GetBytes(json));

    public static ushort ComputeCrc16Ccitt(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        for (int i = 0; i < data.Length; i++)
        {
            crc ^= (ushort)(data[i] << 8);
            for (int b = 0; b < 8; b++)
            {
                if ((crc & 0x8000) != 0)
                    crc = (ushort)((crc << 1) ^ 0x1021);
                else
                    crc = (ushort)(crc << 1);
            }
        }
        return crc;
    }

    public void Feed(ReadOnlySpan<byte> chunk)
    {
        if (chunk.IsEmpty)
        {
            return;
        }

        for (int i = 0; i < chunk.Length; i++)
        {
            _rxBuffer.Add(chunk[i]);
        }

        while (_rxBuffer.Count >= HeaderLength + TrailerLength)
        {
            int magicIdx = FindMagic(_rxBuffer);
            if (magicIdx < 0)
            {
                int flush = Math.Max(0, _rxBuffer.Count - 3);
                if (flush > 0)
                {
                    EmitText(_rxBuffer, 0, flush);
                    _rxBuffer.RemoveRange(0, flush);
                }
                return;
            }

            if (magicIdx > 0)
            {
                EmitText(_rxBuffer, 0, magicIdx);
                _rxBuffer.RemoveRange(0, magicIdx);
            }

            if (_rxBuffer.Count < HeaderLength + TrailerLength)
            {
                return;
            }

            byte type = _rxBuffer[4];
            uint plen = (uint)(_rxBuffer[5]
                               | (_rxBuffer[6] << 8)
                               | (_rxBuffer[7] << 16)
                               | (_rxBuffer[8] << 24));

            if (plen > MaxPayloadLength)
            {
                _rxBuffer.RemoveRange(0, 4);
                continue;
            }

            int totalFrameLen = HeaderLength + (int)plen + TrailerLength;
            if (_rxBuffer.Count < totalFrameLen)
            {
                return;
            }

            var crcInput = new byte[5 + (int)plen];
            _rxBuffer.CopyTo(4, crcInput, 0, crcInput.Length);
            ushort calcCrc = ComputeCrc16Ccitt(crcInput);
            ushort rxCrc = (ushort)(_rxBuffer[HeaderLength + (int)plen] | (_rxBuffer[HeaderLength + (int)plen + 1] << 8));

            if (rxCrc != calcCrc)
            {
                CrcErrors++;
                _rxBuffer.RemoveRange(0, 4);
                continue;
            }

            var payload = new byte[plen];
            if (plen > 0)
            {
                _rxBuffer.CopyTo(HeaderLength, payload, 0, (int)plen);
            }
            _rxBuffer.RemoveRange(0, totalFrameLen);
            ValidFramesReceived++;
            FrameReceived?.Invoke(type, payload);
        }
    }

    private void EmitText(List<byte> buf, int offset, int count)
    {
        for (int i = 0; i < count; i++)
        {
            byte b = buf[offset + i];
            if (b == (byte)'\n')
            {
                FlushTextLine();
            }
            else if (b == (byte)'\r')
            {
                // Ignore CR.
            }
            else if (b == (byte)'\t' || (b >= 32 && b <= 126))
            {
                if (_textLineBuffer.Count < 512)
                {
                    _textLineBuffer.Add(b);
                }
            }
        }
    }

    private void FlushTextLine()
    {
        if (_textLineBuffer.Count == 0)
        {
            return;
        }

        string line = Encoding.ASCII.GetString(_textLineBuffer.ToArray()).Trim();
        _textLineBuffer.Clear();
        if (!string.IsNullOrWhiteSpace(line))
        {
            NonProtocolTextLineReceived?.Invoke(line);
        }
    }

    private static int FindMagic(List<byte> buf)
    {
        int limit = buf.Count - 4;
        for (int i = 0; i <= limit; i++)
        {
            if (buf[i] == MagicBytes[0] &&
                buf[i + 1] == MagicBytes[1] &&
                buf[i + 2] == MagicBytes[2] &&
                buf[i + 3] == MagicBytes[3])
            {
                return i;
            }
        }
        return -1;
    }
}
