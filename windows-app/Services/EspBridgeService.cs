using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Ports;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using LiveCamHost.Models;

namespace LiveCamHost.Services;

/// <summary>
/// Manages the USB-only CSFP tunnel with the ESP32-S3 Smart Waste &amp; Camera Gateway.
/// Proxies HTTP requests from ESP32 public Wi-Fi guests (PRPWA_P) to LocalCamWebServer,
/// receives onboard ESP32-S3 camera frames + real-time waste sensor telemetry, and dispatches
/// AI/RL sort decisions and calibration commands over USB serial.
/// </summary>
public sealed class EspBridgeService : IAsyncDisposable
{
    public const int SerialBaud = 921600;
    private const int HttpChunkSize = 8192;

    private readonly LocalCamWebServer _webServer;
    private readonly CsfpProtocol _protocol = new();
    private readonly HttpClient _localHttp = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };
    private readonly SemaphoreSlim _txLock = new(1, 1);
    private readonly ConcurrentDictionary<uint, CancellationTokenSource> _activeHttpRequests = new();

    private SerialPort? _port;
    private CancellationTokenSource? _serialCts;
    private Task? _serialReadTask;
    private Timer? _heartbeatTimer;
    private string? _lastLegacyHint;

    public string HostId { get; } = BuildHostId();
    public bool SerialConnected => _port is { IsOpen: true };
    public string? SerialPortName { get; private set; }
    public EspStatusDto? EspStatus { get; private set; }
    public long RxValidFrames => _protocol.ValidFramesReceived;
    public long RxCrcErrors => _protocol.CrcErrors;

    public event Action? StateChanged;
    public event Action<string>? LogMessage;
    public event Action<SerialMonitorEntry>? SerialMonitorMessage;
    public event Action<CameraFrameEvent>? Esp32CameraFrameReceived;
    public event Action<SensorTelemetryDto>? SensorTelemetryReceived;
    public event Action<SensorTelemetryDto>? SortRequestReceived;
    public event Action<SortResultDto>? SortResultReceived;
    public event Action<string>? NonGatewayFirmwareDetected;

    public EspBridgeService(LocalCamWebServer webServer)
    {
        _webServer = webServer;
        _protocol.FrameReceived += OnCsfpFrameReceived;
        _protocol.NonProtocolTextLineReceived += OnNonProtocolLineReceived;
    }

    public async Task ConnectSerialAsync(EspDeviceInfo device, CancellationToken ct = default)
    {
        await DisconnectSerialAsync();

        _protocol.Reset();
        _lastLegacyHint = null;

        var port = new SerialPort(device.PortName, SerialBaud, Parity.None, 8, StopBits.One)
        {
            ReadBufferSize = 1024 * 1024,
            WriteBufferSize = 65536,
            ReadTimeout = 500,
            WriteTimeout = 1500,
            Handshake = Handshake.None,
            DtrEnable = device.BoardKind == EspBoardKind.EspressifNativeUsb,
            RtsEnable = false
        };

        port.Open();
        _port = port;
        SerialPortName = device.PortName;

        _serialCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        CancellationToken loopToken = _serialCts.Token;
        _serialReadTask = Task.Run(() => SerialReadLoopAsync(port, loopToken), loopToken);

        LogMessage?.Invoke($"[ESP32 USB] Connected on {device.PortName} @ {SerialBaud} baud.");
        EmitSerialMonitor("TX_SYS", $"Connected {device.PortName} @ {SerialBaud} baud (DTR={port.DtrEnable})");

        await SendFrameAsync(CsfpProtocol.FtPing, ReadOnlyMemory<byte>.Empty, ct);
        await SendHostHelloAsync(preferActive: true, ct);
        await SendCameraControlAsync(ct);
        await SendViewerTokensAsync(ct);

        _heartbeatTimer?.Dispose();
        _heartbeatTimer = new Timer(_ => _ = SendHeartbeatAsync(), null, 4000, 4000);

        StateChanged?.Invoke();
    }

    public async Task DisconnectSerialAsync()
    {
        _heartbeatTimer?.Dispose();
        _heartbeatTimer = null;

        if (_port is { IsOpen: true })
        {
            EmitSerialMonitor("TX_SYS", "HOST_BYE -> Disconnecting serial link");
            try { await SendFrameAsync(CsfpProtocol.FtHostBye, ReadOnlyMemory<byte>.Empty); } catch { }
        }

        CancellationTokenSource? cts = _serialCts;
        _serialCts = null;
        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }

        if (_serialReadTask is not null)
        {
            try { await _serialReadTask; } catch { }
            _serialReadTask = null;
        }

        foreach (KeyValuePair<uint, CancellationTokenSource> kv in _activeHttpRequests)
        {
            try { kv.Value.Cancel(); } catch { }
        }
        _activeHttpRequests.Clear();

        SerialPort? port = _port;
        _port = null;
        SerialPortName = null;
        if (port is not null)
        {
            try { if (port.IsOpen) port.Close(); } catch { }
            port.Dispose();
        }

        EspStatus = null;
        StateChanged?.Invoke();
    }

    public async Task PulseHardwareResetAsync()
    {
        SerialPort? port = _port;
        if (port is not { IsOpen: true }) return;

        port.DtrEnable = false;
        port.RtsEnable = true;
        await Task.Delay(120);
        port.RtsEnable = false;
        LogMessage?.Invoke("[ESP32 USB] Pulsed RTS hardware reset.");
        EmitSerialMonitor("TX_SYS", "RTS hardware reset pulse (120 ms)");
    }

    public async Task SendHostHelloAsync(bool preferActive = false, CancellationToken ct = default)
    {
        if (!SerialConnected || !_webServer.IsRunning) return;

        HostConfig cfg = _webServer.Config;
        string json = JsonSerializer.Serialize(new
        {
            hostId = HostId,
            name = cfg.HostName,
            platform = "windows",
            port = _webServer.Port,
            buildId = _webServer.BuildId,
            routeSlug = cfg.RouteSlug,
            domain = cfg.HostDomain,
            sourceMode = cfg.SourceKind == CameraSourceKind.Esp32OnboardCam ? "esp32" : "windows",
            streamActive = _webServer.StreamActive,
            pinProtected = cfg.PinProtected,
            preferActive
        });

        await SendFrameAsync(CsfpProtocol.FtHostHello, Encoding.UTF8.GetBytes(json), ct);
    }

    public async Task SendHostByeAsync()
    {
        if (SerialConnected)
        {
            await SendFrameAsync(CsfpProtocol.FtHostBye, ReadOnlyMemory<byte>.Empty);
        }
    }

    public async Task SendCameraControlAsync(CancellationToken ct = default)
    {
        if (!SerialConnected) return;

        HostConfig cfg = _webServer.Config;
        bool enableEsp32Cam = _webServer.IsRunning &&
                              _webServer.StreamActive &&
                              cfg.SourceKind == CameraSourceKind.Esp32OnboardCam;

        string json = JsonSerializer.Serialize(new
        {
            enabled = enableEsp32Cam,
            resolution = cfg.Resolution,
            quality = cfg.JpegQuality,
            flash = cfg.FlashLedOn
        });

        await SendFrameAsync(CsfpProtocol.FtCamCtrl, Encoding.UTF8.GetBytes(json), ct);
    }

    public async Task SendViewerTokensAsync(CancellationToken ct = default)
    {
        if (!SerialConnected) return;

        string json = JsonSerializer.Serialize(new
        {
            pinProtected = _webServer.Config.PinProtected,
            tokens = _webServer.GetActiveViewerTokens()
        });

        await SendFrameAsync(CsfpProtocol.FtCamTokens, Encoding.UTF8.GetBytes(json), ct);
    }

    public async Task SendSortCommandAsync(
        string requestId,
        WasteClass targetClass,
        double confidence,
        string reason,
        CancellationToken ct = default)
    {
        if (!SerialConnected) return;

        string json = JsonSerializer.Serialize(new
        {
            requestId,
            targetClass = targetClass.ToLabel(),
            confidence = Math.Round(confidence, 3),
            reason
        });

        EmitSerialMonitor("TX_CMD", $"SORT_COMMAND req={requestId} => {targetClass.ToLabel()} ({confidence:P0})");
        await SendFrameAsync(CsfpProtocol.FtSortCommand, Encoding.UTF8.GetBytes(json), ct);
    }

    public async Task SendWasteCommandAsync(object commandPayload, CancellationToken ct = default)
    {
        if (!SerialConnected) return;
        string json = JsonSerializer.Serialize(commandPayload);
        EmitSerialMonitor("TX_CMD", $"WASTE_CMD => {json}");
        await SendFrameAsync(CsfpProtocol.FtWasteCmd, Encoding.UTF8.GetBytes(json), ct);
    }

    public async Task SendRawWasteJsonAsync(string json, CancellationToken ct = default)
    {
        if (!SerialConnected || string.IsNullOrWhiteSpace(json)) return;
        EmitSerialMonitor("TX_CMD", $"WASTE_CMD => {json}");
        await SendFrameAsync(CsfpProtocol.FtWasteCmd, Encoding.UTF8.GetBytes(json), ct);
    }

    public async Task RequestStatusAsync(CancellationToken ct = default)
    {
        if (!SerialConnected) return;
        EmitSerialMonitor("TX_CMD", "GET_STATUS + WASTE_CMD {\"cmd\":\"status\"}");
        await SendFrameAsync(CsfpProtocol.FtGetStatus, ReadOnlyMemory<byte>.Empty, ct);
        await SendFrameAsync(CsfpProtocol.FtWasteCmd, "{\"cmd\":\"status\"}"u8.ToArray(), ct);
    }

    public async Task SendRawAsciiAsync(string text, CancellationToken ct = default)
    {
        SerialPort? port = _port;
        if (port is not { IsOpen: true } || string.IsNullOrEmpty(text)) return;

        string line = text.EndsWith('\n') ? text : text + "\n";
        byte[] bytes = Encoding.ASCII.GetBytes(line);
        EmitSerialMonitor("TX_RAW", text.TrimEnd('\r', '\n'));
        await _txLock.WaitAsync(ct);
        try
        {
            if (port.IsOpen)
            {
                await port.BaseStream.WriteAsync(bytes, ct);
                await port.BaseStream.FlushAsync(ct);
            }
        }
        finally
        {
            _txLock.Release();
        }
    }

    private async Task SendHeartbeatAsync()
    {
        if (!SerialConnected) return;
        try
        {
            if (_webServer.IsRunning)
            {
                await SendHostHelloAsync(preferActive: false);
            }
            else
            {
                await SendFrameAsync(CsfpProtocol.FtGetStatus, ReadOnlyMemory<byte>.Empty);
            }
        }
        catch
        {
            // Serial loop handles disconnect.
        }
    }

    private async Task SerialReadLoopAsync(SerialPort port, CancellationToken ct)
    {
        byte[] buf = new byte[32768];
        try
        {
            while (!ct.IsCancellationRequested && port.IsOpen)
            {
                int n = await port.BaseStream.ReadAsync(buf, 0, buf.Length, ct);
                if (n > 0)
                {
                    _protocol.Feed(buf.AsSpan(0, n));
                }
                else
                {
                    await Task.Delay(5, ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal stop.
        }
        catch (Exception ex)
        {
            LogMessage?.Invoke($"[ESP32 USB] Serial connection lost: {ex.Message}");
            EmitSerialMonitor("RX_ERR", $"Serial connection lost: {ex.Message}");
            _ = DisconnectSerialAsync();
        }
    }

    private void OnNonProtocolLineReceived(string line)
    {
        LogMessage?.Invoke($"[{SerialPortName ?? "COM"}] {line}");
        EmitSerialMonitor("RX_RAW", line);

        if (_lastLegacyHint is null &&
            (EspStatus is null) &&
            (line.Contains("Smart Waste Segregation v2", StringComparison.OrdinalIgnoreCase) ||
             line.Contains("Type 'h' for help", StringComparison.OrdinalIgnoreCase) ||
             line.Contains("=== COMMANDS ===", StringComparison.OrdinalIgnoreCase)))
        {
            _lastLegacyHint = line;
            NonGatewayFirmwareDetected?.Invoke(line);
        }
    }

    private void OnCsfpFrameReceived(byte type, byte[] payload)
    {
        switch (type)
        {
            case CsfpProtocol.FtPong:
            case CsfpProtocol.FtStatusEvent:
            {
                string json = Encoding.UTF8.GetString(payload);
                UpdateStatusFromJson(json, type == CsfpProtocol.FtPong ? "PONG" : "STATUS_EVENT");
                break;
            }

            case CsfpProtocol.FtCamFrame:
            {
                if (payload.Length <= 8) return;
                int width = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(4, 2));
                int height = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(6, 2));
                byte[] jpeg = payload[8..];
                EmitSerialMonitor("RX_CAM", $"CAM_FRAME {width}x{height} ({jpeg.Length / 1024.0:0.1} KB JPEG)");
                Esp32CameraFrameReceived?.Invoke(new CameraFrameEvent(jpeg, width, height, "ESP32-S3 Onboard Camera"));
                break;
            }

            case CsfpProtocol.FtSensorTelemetry:
            {
                try
                {
                    SensorTelemetryDto? dto = JsonSerializer.Deserialize<SensorTelemetryDto>(payload);
                    if (dto is not null)
                    {
                        SensorTelemetryReceived?.Invoke(dto);
                    }
                }
                catch { }
                break;
            }

            case CsfpProtocol.FtSortRequest:
            {
                try
                {
                    SensorTelemetryDto? dto = JsonSerializer.Deserialize<SensorTelemetryDto>(payload);
                    if (dto is not null)
                    {
                        int drop = Math.Max(0, dto.RainBaseline - dto.RainAnalog);
                        EmitSerialMonitor("RX_SORT",
                            $"SORT_REQUEST id={dto.RequestId} Trig={dto.Trigger} | IR={dto.IrObjectPresent} PROX={dto.MetalProxPresent}(seen={dto.MetalSeen}) | RAIN AO={dto.RainAnalog}/{dto.RainBaseline}(-{drop}) DO={dto.RainDigitalWet} wetCnt={dto.WetCount}");
                        SortRequestReceived?.Invoke(dto);
                    }
                }
                catch { }
                break;
            }

            case CsfpProtocol.FtSortResult:
            {
                try
                {
                    SortResultDto? res = JsonSerializer.Deserialize<SortResultDto>(payload);
                    if (res is not null)
                    {
                        EmitSerialMonitor("RX_SORT",
                            $"SORT_RESULT id={res.RequestId} Class={res.ExecutedClass} Cleared={res.Cleared} postIR={res.PostIrPresent} postRainWet={res.PostRainWet} Time={res.ElapsedMs}ms");
                        SortResultReceived?.Invoke(res);
                    }
                }
                catch { }
                break;
            }

            case CsfpProtocol.FtHttpResAbort:
            {
                if (payload.Length >= 4)
                {
                    uint reqId = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(0, 4));
                    if (_activeHttpRequests.TryRemove(reqId, out CancellationTokenSource? cts))
                    {
                        try { cts.Cancel(); } catch { }
                    }
                }
                break;
            }

            case CsfpProtocol.FtHttpReq:
            {
                _ = Task.Run(() => HandleProxiedHttpRequestAsync(payload));
                break;
            }
        }
    }

    private async Task HandleProxiedHttpRequestAsync(byte[] payload)
    {
        if (payload.Length < 6) return;
        uint reqId = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(0, 4));
        ushort metaLen = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(4, 2));
        if (6 + metaLen > payload.Length) return;

        string method = "GET";
        string path = "/";
        string remoteIp = string.Empty;
        Dictionary<string, string>? headers = null;

        try
        {
            using var doc = JsonDocument.Parse(payload.AsMemory(6, metaLen));
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("method", out JsonElement mEl)) method = mEl.GetString() ?? "GET";
            if (root.TryGetProperty("path", out JsonElement pEl)) path = pEl.GetString() ?? "/";
            if (root.TryGetProperty("remoteIp", out JsonElement ipEl)) remoteIp = ipEl.GetString() ?? string.Empty;
            if (root.TryGetProperty("headers", out JsonElement hEl) && hEl.ValueKind == JsonValueKind.Object)
            {
                headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (JsonProperty prop in hEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        headers[prop.Name] = prop.Value.GetString() ?? string.Empty;
                    }
                }
            }
        }
        catch
        {
            return;
        }

        if (!_webServer.IsRunning)
        {
            byte[] offlineBody = Encoding.UTF8.GetBytes("{\"error\":\"PRPWA AI Host is offline\"}");
            await SendHttpResponseBytesAsync(reqId, 503, "application/json", string.Empty, string.Empty, string.Empty, offlineBody, CancellationToken.None);
            return;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_serialCts?.Token ?? CancellationToken.None);
        _activeHttpRequests[reqId] = cts;

        try
        {
            string url = $"http://127.0.0.1:{_webServer.Port}{(path.StartsWith('/') ? path : "/" + path)}";
            using var reqMsg = new HttpRequestMessage(new HttpMethod(method), url);

            int bodyLen = payload.Length - (6 + metaLen);
            if (bodyLen > 0)
            {
                var bodyBytes = new byte[bodyLen];
                Array.Copy(payload, 6 + metaLen, bodyBytes, 0, bodyLen);
                reqMsg.Content = new ByteArrayContent(bodyBytes);
            }

            if (!string.IsNullOrEmpty(remoteIp))
            {
                reqMsg.Headers.TryAddWithoutValidation("X-Forwarded-For", remoteIp);
            }

            if (headers is not null)
            {
                foreach (KeyValuePair<string, string> kv in headers)
                {
                    if (kv.Key.Equals("content-type", StringComparison.OrdinalIgnoreCase))
                    {
                        reqMsg.Content?.Headers.TryAddWithoutValidation("Content-Type", kv.Value);
                    }
                    else
                    {
                        reqMsg.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                    }
                }
            }

            using HttpResponseMessage resp = await _localHttp.SendAsync(reqMsg, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            int statusCode = (int)resp.StatusCode;
            string contentType = resp.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
            string contentEncoding = string.Join(", ", resp.Content.Headers.ContentEncoding);
            string cacheControl = resp.Headers.CacheControl?.ToString() ?? string.Empty;
            string etag = resp.Headers.ETag?.ToString() ?? string.Empty;

            if (contentType.StartsWith("multipart/x-mixed-replace", StringComparison.OrdinalIgnoreCase))
            {
                await SendStreamingHttpResponseAsync(reqId, statusCode, contentType, resp, cts.Token);
            }
            else
            {
                byte[] body = await resp.Content.ReadAsByteArrayAsync(cts.Token);
                await SendHttpResponseBytesAsync(reqId, statusCode, contentType, contentEncoding, cacheControl, etag, body, cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
            await SendHttpAbortAsync(reqId);
        }
        catch (Exception ex)
        {
            byte[] errBody = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { error = ex.Message }));
            await SendHttpResponseBytesAsync(reqId, 502, "application/json", string.Empty, string.Empty, string.Empty, errBody, CancellationToken.None);
        }
        finally
        {
            _activeHttpRequests.TryRemove(reqId, out _);
        }
    }

    private async Task SendHttpResponseBytesAsync(
        uint reqId,
        int statusCode,
        string contentType,
        string contentEncoding,
        string cacheControl,
        string etag,
        byte[] body,
        CancellationToken ct)
    {
        await SendHttpStartPacketAsync(reqId, (ushort)statusCode, (uint)body.Length, contentType, contentEncoding, cacheControl, etag, ct);

        for (int offset = 0; offset < body.Length; offset += HttpChunkSize)
        {
            if (ct.IsCancellationRequested)
            {
                await SendHttpAbortAsync(reqId);
                return;
            }

            int count = Math.Min(HttpChunkSize, body.Length - offset);
            var pkt = new byte[4 + count];
            BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(0, 4), reqId);
            Buffer.BlockCopy(body, offset, pkt, 4, count);
            await SendFrameAsync(CsfpProtocol.FtHttpResChunk, pkt, ct);
        }

        var endPkt = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(endPkt.AsSpan(0, 4), reqId);
        await SendFrameAsync(CsfpProtocol.FtHttpResEnd, endPkt, ct);
    }

    private async Task SendStreamingHttpResponseAsync(
        uint reqId,
        int statusCode,
        string contentType,
        HttpResponseMessage resp,
        CancellationToken ct)
    {
        await SendHttpStartPacketAsync(reqId, (ushort)statusCode, uint.MaxValue, contentType, string.Empty, "no-store", string.Empty, ct);

        await using Stream stream = await resp.Content.ReadAsStreamAsync(ct);
        byte[] readBuf = new byte[HttpChunkSize];
        while (!ct.IsCancellationRequested)
        {
            int n = await stream.ReadAsync(readBuf, ct);
            if (n <= 0) break;

            var pkt = new byte[4 + n];
            BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(0, 4), reqId);
            Buffer.BlockCopy(readBuf, 0, pkt, 4, n);
            await SendFrameAsync(CsfpProtocol.FtHttpResChunk, pkt, ct);
        }

        var endPkt = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(endPkt.AsSpan(0, 4), reqId);
        await SendFrameAsync(CsfpProtocol.FtHttpResEnd, endPkt, CancellationToken.None);
    }

    private async Task SendHttpStartPacketAsync(
        uint reqId,
        ushort statusCode,
        uint totalBodyLen,
        string contentType,
        string contentEncoding,
        string cacheControl,
        string etag,
        CancellationToken ct)
    {
        string metaJson = JsonSerializer.Serialize(new
        {
            contentType,
            contentEncoding,
            cacheControl,
            etag
        });
        byte[] metaBytes = Encoding.UTF8.GetBytes(metaJson);
        var startPkt = new byte[12 + metaBytes.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(startPkt.AsSpan(0, 4), reqId);
        BinaryPrimitives.WriteUInt16LittleEndian(startPkt.AsSpan(4, 2), statusCode);
        BinaryPrimitives.WriteUInt32LittleEndian(startPkt.AsSpan(6, 4), totalBodyLen);
        BinaryPrimitives.WriteUInt16LittleEndian(startPkt.AsSpan(10, 2), (ushort)metaBytes.Length);
        Buffer.BlockCopy(metaBytes, 0, startPkt, 12, metaBytes.Length);
        await SendFrameAsync(CsfpProtocol.FtHttpResStart, startPkt, ct);
    }

    private async Task SendHttpAbortAsync(uint reqId)
    {
        try
        {
            var pkt = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(0, 4), reqId);
            await SendFrameAsync(CsfpProtocol.FtHttpResAbort, pkt, CancellationToken.None);
        }
        catch { }
    }

    private async Task SendFrameAsync(byte frameType, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
    {
        SerialPort? port = _port;
        if (port is not { IsOpen: true }) return;

        byte[] frame = CsfpProtocol.BuildFrame(frameType, payload.Span);
        await _txLock.WaitAsync(ct);
        try
        {
            if (port.IsOpen)
            {
                await port.BaseStream.WriteAsync(frame, ct);
                await port.BaseStream.FlushAsync(ct);
            }
        }
        finally
        {
            _txLock.Release();
        }
    }

    private void UpdateStatusFromJson(string json, string sourceTag = "STATUS_EVENT")
    {
        try
        {
            EspStatusDto? parsed = JsonSerializer.Deserialize<EspStatusDto>(json);
            if (parsed is null) return;
            EspStatus = parsed;
            EmitSerialMonitor("RX_SYS",
                $"{sourceTag} camReady={parsed.CameraReady} ({parsed.CameraPinout} 0x{parsed.CameraSensorPid:X}) stations={parsed.StationCount} psram={parsed.FreePsram / 1024}KB heap={parsed.FreeHeap / 1024}KB");
            if (parsed.Waste is not null)
            {
                parsed.Waste.StationsConnected = parsed.StationCount;
                SensorTelemetryReceived?.Invoke(parsed.Waste);
            }
            StateChanged?.Invoke();
        }
        catch
        {
            // Ignore malformed telemetry packets.
        }
    }

    private void EmitSerialMonitor(string channel, string message)
    {
        try
        {
            SerialMonitorMessage?.Invoke(new SerialMonitorEntry(DateTime.Now, channel, message));
        }
        catch
        {
            // Never let monitor subscribers disrupt serial transport.
        }
    }

    private static string BuildHostId()
    {
        string clean = new string(Environment.MachineName.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        if (clean.Length > 10) clean = clean[..10];
        return "win-" + (clean.Length > 0 ? clean : "pc");
    }

    public async ValueTask DisposeAsync()
    {
        await SendHostByeAsync();
        await DisconnectSerialAsync();
        _localHttp.Dispose();
        _txLock.Dispose();
    }
}
