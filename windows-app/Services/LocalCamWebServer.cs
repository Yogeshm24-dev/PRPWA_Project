using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LiveCamHost.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace LiveCamHost.Services;

/// <summary>
/// Single-host Kestrel HTTP server that serves the offline live camera webpage,
/// manages viewer PIN verification & active viewer tracking, and streams live JPEG/MJPEG frames.
/// </summary>
public sealed class LocalCamWebServer : IAsyncDisposable
{
    private static readonly Regex SlugSanitizeRegex = new(@"[^a-z0-9_-]", RegexOptions.Compiled);
    private static readonly Regex DomainSanitizeRegex = new(@"[^a-z0-9-]", RegexOptions.Compiled);

    private WebApplication? _app;
    private readonly string _wwwrootPath;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _viewerSessions = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _validTokens = new();
    private readonly object _frameLock = new();

    private byte[]? _latestJpeg;
    private int _latestWidth;
    private int _latestHeight;
    private long _frameSequence;
    private string _cameraStatus = "Waiting for camera frames...";

    private SensorTelemetryDto _latestSensors = new();
    private VisionPredictionDto? _latestVision;
    private RlDecisionDto? _latestDecision;
    private EspStatusDto? _latestEspStatus;
    private bool _espSerialConnected;
    private SelfLearningRlEngine? _rlEngine;
    private EdgeImpulseVisionService? _visionService;
    private Func<string, string?, Task<(bool Ok, string Message)>>? _controlHandler;

    public bool IsRunning { get; private set; }
    public int Port { get; private set; } = 1988;
    public string BuildId { get; } = $"win-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
    public HostConfig Config { get; } = new();
    public bool StreamActive { get; private set; } = true;

    public event Action<string>? LogMessage;
    public event Action? StateChanged;
    public event Action? TokensChanged;

    public LocalCamWebServer(string wwwrootPath)
    {
        _wwwrootPath = wwwrootPath;
    }

    public void AttachWasteAi(
        EdgeImpulseVisionService visionService,
        SelfLearningRlEngine rlEngine,
        Func<string, string?, Task<(bool Ok, string Message)>> controlHandler)
    {
        _visionService = visionService;
        _rlEngine = rlEngine;
        _controlHandler = controlHandler;
    }

    public void UpdateWasteTelemetry(
        SensorTelemetryDto sensors,
        VisionPredictionDto? vision,
        RlDecisionDto? decision,
        EspStatusDto? espStatus,
        bool serialConnected)
    {
        lock (_frameLock)
        {
            _latestSensors = sensors;
            if (vision is not null) _latestVision = vision;
            if (decision is not null) _latestDecision = decision;
            _latestEspStatus = espStatus;
            _espSerialConnected = serialConnected;
        }
    }

    public static string SanitizeSlug(string? raw)
    {
        string clean = SlugSanitizeRegex.Replace((raw ?? string.Empty).Trim().ToLowerInvariant(), string.Empty);
        if (clean.Length > 32) clean = clean[..32];
        if (string.IsNullOrEmpty(clean) || clean is "api" or "assets" or "esp-api" or "_gateway" or "_portal" or "default")
        {
            return "live";
        }
        return clean;
    }

    public static string SanitizeDomain(string? raw)
    {
        string clean = (raw ?? string.Empty).Trim().ToLowerInvariant();
        if (clean.EndsWith(".local", StringComparison.Ordinal)) clean = clean[..^6];
        if (clean.EndsWith(".lan", StringComparison.Ordinal)) clean = clean[..^4];
        clean = DomainSanitizeRegex.Replace(clean, string.Empty).Trim('-');
        if (clean.Length > 24) clean = clean[..24].Trim('-');
        return string.IsNullOrEmpty(clean) ? "cam" : clean;
    }

    public async Task StartAsync(int port = 1988, CancellationToken ct = default)
    {
        if (IsRunning) return;

        Port = port;
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Any, port);
        });

        WebApplication app = builder.Build();

        app.Use(async (ctx, next) =>
        {
            string? xff = ctx.Request.Headers["X-Forwarded-For"].FirstOrDefault();
            string remoteIp = !string.IsNullOrWhiteSpace(xff)
                ? xff.Split(',')[0].Trim()
                : ctx.Connection.RemoteIpAddress?.ToString() ?? "local";
            string? viewerId = ctx.Request.Query["viewerId"].FirstOrDefault() ?? ctx.Request.Query["v"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(viewerId) || (remoteIp != "127.0.0.1" && remoteIp != "::1" && remoteIp != "::ffff:127.0.0.1"))
            {
                string key = !string.IsNullOrWhiteSpace(viewerId) ? $"{remoteIp}:{viewerId}" : remoteIp;
                _viewerSessions[key] = DateTimeOffset.UtcNow;
            }
            await next();
        });

        app.MapGet("/api/health", () => Results.Json(new
        {
            ok = true,
            app = "LiveCam Host",
            port = Port,
            buildId = BuildId,
            hostName = Config.HostName,
            hostDomain = Config.HostDomain,
            routeSlug = Config.RouteSlug,
            streamActive = StreamActive
        }));

        app.MapGet("/api/status", HandleStatusRequest);
        app.MapGet("/{slug}/api/status", HandleStatusRequest);

        app.MapGet("/api/dashboard", HandleDashboardRequest);
        app.MapGet("/{slug}/api/dashboard", HandleDashboardRequest);

        app.MapPost("/api/feedback", HandleFeedbackRequest);
        app.MapPost("/{slug}/api/feedback", HandleFeedbackRequest);

        app.MapPost("/api/control", HandleControlRequest);
        app.MapPost("/{slug}/api/control", HandleControlRequest);

        app.MapPost("/api/verify", HandleVerifyRequest);
        app.MapPost("/{slug}/api/verify", HandleVerifyRequest);

        app.MapGet("/api/frame.jpg", HandleSingleFrameRequest);
        app.MapGet("/{slug}/api/frame.jpg", HandleSingleFrameRequest);

        app.MapGet("/api/baseline.jpg", HandleBaselineImageRequest);
        app.MapGet("/{slug}/api/baseline.jpg", HandleBaselineImageRequest);

        app.MapGet("/api/stream", HandleMjpegStreamRequest);
        app.MapGet("/{slug}/api/stream", HandleMjpegStreamRequest);

        app.MapGet("/style.css", ctx => ServeStaticFileAsync(ctx, "style.css", "text/css; charset=utf-8"));
        app.MapGet("/app.js", ctx => ServeStaticFileAsync(ctx, "app.js", "application/javascript; charset=utf-8"));
        app.MapGet("/favicon.svg", ctx => ServeStaticFileAsync(ctx, "favicon.svg", "image/svg+xml"));
        app.MapGet("/assets/empty_container_baseline.jpg", ctx => ServeStaticFileAsync(ctx, Path.Combine("assets", "empty_container_baseline.jpg"), "image/jpeg"));

        app.MapGet("/", ctx =>
        {
            ctx.Response.Redirect("/" + Config.RouteSlug, permanent: false);
            return Task.CompletedTask;
        });

        app.MapFallback(ctx =>
        {
            string p = ctx.Request.Path.Value ?? "/";
            if (p.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = 404;
                return Task.CompletedTask;
            }
            return ServeStaticFileAsync(ctx, "index.html", "text/html; charset=utf-8");
        });

        await app.StartAsync(ct);
        _app = app;
        IsRunning = true;
        LogMessage?.Invoke($"[Server] LiveCam Web Server listening on http://127.0.0.1:{Port}/{Config.RouteSlug}");
        StateChanged?.Invoke();
    }

    public async Task StopAsync()
    {
        IsRunning = false;
        WebApplication? app = _app;
        _app = null;
        if (app is not null)
        {
            await app.StopAsync();
            await app.DisposeAsync();
            LogMessage?.Invoke("[Server] Local LiveCam Web Server stopped.");
        }
        StateChanged?.Invoke();
    }

    public void SetStreamActive(bool active)
    {
        StreamActive = active;
        StateChanged?.Invoke();
    }

    public void UpdateCameraStatus(string status)
    {
        _cameraStatus = status;
    }

    public void UpdateLiveFrame(byte[] jpegBytes, int width, int height)
    {
        lock (_frameLock)
        {
            _latestJpeg = jpegBytes;
            _latestWidth = width;
            _latestHeight = height;
            _frameSequence++;
            Monitor.PulseAll(_frameLock);
        }
    }

    public void ClearFrames()
    {
        lock (_frameLock)
        {
            _latestJpeg = null;
            _latestWidth = 0;
            _latestHeight = 0;
        }
    }

    public void InvalidateAllViewerTokens()
    {
        _validTokens.Clear();
        TokensChanged?.Invoke();
    }

    public IReadOnlyList<string> GetActiveViewerTokens()
    {
        DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddHours(-6);
        foreach (KeyValuePair<string, DateTimeOffset> kv in _validTokens)
        {
            if (kv.Value < cutoff)
            {
                _validTokens.TryRemove(kv.Key, out _);
            }
        }
        return _validTokens.Keys.Take(16).ToList();
    }

    public int GetActiveViewerCount()
    {
        DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddSeconds(-10);
        int count = 0;
        foreach (KeyValuePair<string, DateTimeOffset> kv in _viewerSessions)
        {
            if (kv.Value >= cutoff)
            {
                count++;
            }
            else
            {
                _viewerSessions.TryRemove(kv.Key, out _);
            }
        }
        return count;
    }

    public IReadOnlyList<string> GetLocalIpv4Addresses()
    {
        var ips = new List<string>();
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (UnicastIPAddressInformation ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        ips.Add(ua.Address.ToString());
                    }
                }
            }
        }
        catch
        {
            // Safe fallback.
        }
        return ips;
    }

    private Task HandleStatusRequest(HttpContext ctx)
    {
        bool authorized = IsAuthorized(ctx);
        return ctx.Response.WriteAsJsonAsync(new
        {
            hostName = Config.HostName,
            hostDomain = Config.HostDomain,
            routeSlug = Config.RouteSlug,
            wifiSsid = "PRPWA_P",
            sourceMode = Config.SourceKind == CameraSourceKind.Esp32OnboardCam ? "esp32" : "windows",
            streamActive = StreamActive,
            pinProtected = Config.PinProtected,
            authorized,
            activeViewers = GetActiveViewerCount(),
            frameWidth = _latestWidth,
            frameHeight = _latestHeight,
            cameraStatus = _cameraStatus
        });
    }

    private Task HandleDashboardRequest(HttpContext ctx)
    {
        if (!IsAuthorized(ctx))
        {
            ctx.Response.StatusCode = 401;
            return ctx.Response.WriteAsJsonAsync(new { error = "Viewer PIN required" });
        }

        SensorTelemetryDto sensors;
        VisionPredictionDto? vision;
        RlDecisionDto? decision;
        EspStatusDto? esp;
        bool serialConnected;
        lock (_frameLock)
        {
            sensors = _latestSensors;
            vision = _latestVision;
            decision = _latestDecision;
            esp = _latestEspStatus;
            serialConnected = _espSerialConnected;
        }

        RlMetricsSnapshotDto? rl = _rlEngine?.GetMetricsSnapshot();
        IReadOnlyList<SortEpisodeRecord> history = _rlEngine?.GetRecentEpisodes(20) ?? [];
        ItemDetectionSummary itemDet = WasteDetectionHelper.Evaluate(sensors, vision);

        return ctx.Response.WriteAsJsonAsync(new
        {
            hostName = Config.HostName,
            wifiSsid = "PRPWA_P",
            serialConnected,
            cameraReady = esp?.CameraReady ?? false,
            cameraPinout = esp?.CameraPinout ?? string.Empty,
            cameraSensorPid = esp?.CameraSensorPid ?? 0,
            stationCount = esp?.StationCount ?? sensors.StationsConnected,
            activeViewers = GetActiveViewerCount(),
            itemDetected = itemDet.Detected,
            itemDetectedStatus = itemDet.StatusText,
            itemDetectedReason = itemDet.DetailText,
            binCollisionWarning = sensors.GetBinCollisionSummary(),
            sensors,
            vision,
            decision,
            rl,
            history
        });
    }

    private async Task HandleFeedbackRequest(HttpContext ctx)
    {
        if (!IsAuthorized(ctx))
        {
            ctx.Response.StatusCode = 401;
            await ctx.Response.WriteAsJsonAsync(new { error = "Viewer PIN required" });
            return;
        }

        if (_rlEngine is null)
        {
            ctx.Response.StatusCode = 503;
            await ctx.Response.WriteAsJsonAsync(new { error = "RL Engine not initialized" });
            return;
        }

        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            JsonElement root = doc.RootElement;
            string epId = root.TryGetProperty("episodeId", out JsonElement idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
            bool correct = !root.TryGetProperty("correct", out JsonElement corEl) || corEl.GetBoolean();
            string? trueStr = root.TryGetProperty("trueClass", out JsonElement tcEl) ? tcEl.GetString() : null;
            WasteClass? corrected = string.IsNullOrWhiteSpace(trueStr) ? null : WasteClassExtensions.ParseOrDefault(trueStr);

            SortEpisodeRecord? updated = _rlEngine.ApplyHumanFeedback(epId, correct, corrected);
            if (updated is null)
            {
                ctx.Response.StatusCode = 404;
                await ctx.Response.WriteAsJsonAsync(new { error = "Episode not found" });
                return;
            }
            await ctx.Response.WriteAsJsonAsync(new { ok = true, episode = updated, rl = _rlEngine.GetMetricsSnapshot() });
        }
        catch (Exception ex)
        {
            ctx.Response.StatusCode = 400;
            await ctx.Response.WriteAsJsonAsync(new { error = ex.Message });
        }
    }

    private async Task HandleControlRequest(HttpContext ctx)
    {
        if (!IsAuthorized(ctx))
        {
            ctx.Response.StatusCode = 401;
            await ctx.Response.WriteAsJsonAsync(new { error = "Viewer PIN required" });
            return;
        }

        if (_controlHandler is null)
        {
            ctx.Response.StatusCode = 503;
            await ctx.Response.WriteAsJsonAsync(new { error = "Control handler not ready" });
            return;
        }

        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            string cmd = doc.RootElement.TryGetProperty("cmd", out JsonElement cEl) ? cEl.GetString() ?? string.Empty : string.Empty;
            string? arg = doc.RootElement.TryGetProperty("arg", out JsonElement aEl) ? aEl.GetString() : null;
            (bool ok, string msg) = await _controlHandler(cmd, arg);
            if (!ok) ctx.Response.StatusCode = 400;
            await ctx.Response.WriteAsJsonAsync(new { ok, message = msg });
        }
        catch (Exception ex)
        {
            ctx.Response.StatusCode = 400;
            await ctx.Response.WriteAsJsonAsync(new { ok = false, message = ex.Message });
        }
    }

    private async Task HandleBaselineImageRequest(HttpContext ctx)
    {
        if (!IsAuthorized(ctx))
        {
            ctx.Response.StatusCode = 401;
            return;
        }

        byte[]? jpg = _visionService?.GetBaselineJpeg();
        if (jpg is not null && jpg.Length > 16)
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "image/jpeg";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.ContentLength = jpg.Length;
            await ctx.Response.Body.WriteAsync(jpg, ctx.RequestAborted);
            return;
        }

        await ServeStaticFileAsync(ctx, Path.Combine("assets", "empty_container_baseline.jpg"), "image/jpeg");
    }

    private async Task HandleVerifyRequest(HttpContext ctx)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            string enteredPin = doc.RootElement.TryGetProperty("pin", out JsonElement pEl) ? pEl.GetString() ?? string.Empty : string.Empty;

            if (!Config.PinProtected || string.IsNullOrEmpty(Config.PinCode))
            {
                string freeToken = IssueViewerToken();
                await ctx.Response.WriteAsJsonAsync(new { ok = true, token = freeToken });
                return;
            }

            if (!CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(enteredPin.Trim()),
                    Encoding.UTF8.GetBytes(Config.PinCode.Trim())))
            {
                ctx.Response.StatusCode = 401;
                await ctx.Response.WriteAsJsonAsync(new { error = "Incorrect Viewer PIN" });
                return;
            }

            string token = IssueViewerToken();
            await ctx.Response.WriteAsJsonAsync(new { ok = true, token });
        }
        catch
        {
            ctx.Response.StatusCode = 400;
            await ctx.Response.WriteAsJsonAsync(new { error = "Invalid verification request" });
        }
    }

    private async Task HandleSingleFrameRequest(HttpContext ctx)
    {
        if (!StreamActive)
        {
            ctx.Response.StatusCode = 503;
            await ctx.Response.WriteAsJsonAsync(new { error = "Stream paused by Windows Host" });
            return;
        }

        if (!IsAuthorized(ctx))
        {
            ctx.Response.StatusCode = 401;
            await ctx.Response.WriteAsJsonAsync(new { error = "Viewer PIN required" });
            return;
        }

        byte[]? jpeg;
        lock (_frameLock)
        {
            jpeg = _latestJpeg;
        }

        if (jpeg is null || jpeg.Length == 0)
        {
            ctx.Response.StatusCode = 503;
            await ctx.Response.WriteAsJsonAsync(new { error = "Waiting for camera frame" });
            return;
        }

        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "image/jpeg";
        ctx.Response.Headers.CacheControl = "no-store, no-cache";
        ctx.Response.ContentLength = jpeg.Length;
        await ctx.Response.Body.WriteAsync(jpeg, ctx.RequestAborted);
    }

    private async Task HandleMjpegStreamRequest(HttpContext ctx)
    {
        if (!StreamActive)
        {
            ctx.Response.StatusCode = 503;
            await ctx.Response.WriteAsJsonAsync(new { error = "Stream paused by Windows Host" });
            return;
        }

        if (!IsAuthorized(ctx))
        {
            ctx.Response.StatusCode = 401;
            await ctx.Response.WriteAsJsonAsync(new { error = "Viewer PIN required" });
            return;
        }

        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "multipart/x-mixed-replace; boundary=livecamframe";
        ctx.Response.Headers.CacheControl = "no-store";

        long lastSentSeq = -1;
        CancellationToken ct = ctx.RequestAborted;

        while (!ct.IsCancellationRequested && StreamActive)
        {
            byte[]? frame = null;
            lock (_frameLock)
            {
                if (_latestJpeg is not null && _frameSequence != lastSentSeq)
                {
                    frame = _latestJpeg;
                    lastSentSeq = _frameSequence;
                }
            }

            if (frame is null)
            {
                await Task.Delay(25, ct);
                continue;
            }

            byte[] headerBytes = Encoding.ASCII.GetBytes(
                $"--livecamframe\r\nContent-Type: image/jpeg\r\nContent-Length: {frame.Length}\r\n\r\n");
            await ctx.Response.Body.WriteAsync(headerBytes, ct);
            await ctx.Response.Body.WriteAsync(frame, ct);
            await ctx.Response.Body.WriteAsync("\r\n"u8.ToArray(), ct);
            await ctx.Response.Body.FlushAsync(ct);
        }
    }

    private async Task ServeStaticFileAsync(HttpContext ctx, string relativePath, string contentType)
    {
        string fullPath = Path.Combine(_wwwrootPath, relativePath);
        if (!File.Exists(fullPath))
        {
            ctx.Response.StatusCode = 404;
            return;
        }

        byte[] rawBytes = await File.ReadAllBytesAsync(fullPath, ctx.RequestAborted);
        string acceptEnc = ctx.Request.Headers.AcceptEncoding.ToString();
        bool wantsGzip = acceptEnc.Contains("gzip", StringComparison.OrdinalIgnoreCase);

        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = contentType;
        ctx.Response.Headers.CacheControl = "no-cache";
        ctx.Response.Headers.ETag = $"\"{BuildId}-{relativePath}\"";

        if (wantsGzip && rawBytes.Length > 512)
        {
            using var ms = new MemoryStream();
            await using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                await gz.WriteAsync(rawBytes, ctx.RequestAborted);
            }
            byte[] gzBytes = ms.ToArray();
            ctx.Response.Headers.ContentEncoding = "gzip";
            ctx.Response.ContentLength = gzBytes.Length;
            await ctx.Response.Body.WriteAsync(gzBytes, ctx.RequestAborted);
        }
        else
        {
            ctx.Response.ContentLength = rawBytes.Length;
            await ctx.Response.Body.WriteAsync(rawBytes, ctx.RequestAborted);
        }
    }

    private string IssueViewerToken()
    {
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        _validTokens[token] = DateTimeOffset.UtcNow;
        TokensChanged?.Invoke();
        return token;
    }

    private bool IsAuthorized(HttpContext ctx)
    {
        if (!Config.PinProtected || string.IsNullOrEmpty(Config.PinCode))
        {
            return true;
        }

        string? token = null;
        string auth = ctx.Request.Headers.Authorization.ToString();
        if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            token = auth[7..].Trim();
        }
        else if (ctx.Request.Query.TryGetValue("token", out Microsoft.Extensions.Primitives.StringValues qTok))
        {
            token = qTok.ToString().Trim();
        }

        return !string.IsNullOrEmpty(token) && _validTokens.ContainsKey(token);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }
}
