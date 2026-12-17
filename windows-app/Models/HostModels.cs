using System.Text.Json.Serialization;

namespace LiveCamHost.Models;

public enum EspBoardKind
{
    EspressifNativeUsb,
    Ch343Uart,
    Ch340Uart,
    Cp210xUart,
    FtdiUart,
    OtherSerial
}

public sealed record EspDeviceInfo(
    string PortName,
    string FriendlyName,
    string PnpDeviceId,
    string? Vid,
    string? Pid,
    EspBoardKind BoardKind,
    bool IsLikelyEsp32S3)
{
    public string DisplayTitle => IsLikelyEsp32S3
        ? $"{PortName} — {ShortLabel} ({Vid}:{Pid})"
        : $"{PortName} — {FriendlyName}";

    public string ShortLabel => BoardKind switch
    {
        EspBoardKind.EspressifNativeUsb => "ESP32-S3 Native USB",
        EspBoardKind.Ch343Uart => "ESP32-S3 UART (CH343)",
        EspBoardKind.Ch340Uart => "ESP32 UART (CH340)",
        EspBoardKind.Cp210xUart => "ESP32 UART (CP210x)",
        EspBoardKind.FtdiUart => "ESP32 UART (FTDI)",
        _ => FriendlyName
    };
}

public sealed record UvcCameraInfo(
    string Id,
    string Name,
    string Description)
{
    public string DisplayTitle => string.IsNullOrWhiteSpace(Description) ? Name : $"{Name} ({Description})";
}

public enum CameraSourceKind
{
    Esp32OnboardCam,
    WindowsUvcCam
}

public sealed record BoardPreset(
    string Id,
    string DisplayName,
    string CompilerDefine,
    string Notes)
{
    public static IReadOnlyList<BoardPreset> All { get; } =
    [
        new("auto_s3", "Auto-Detect Pinout (Freenove/EYE, CAM-LCD, XIAO, M5, FireBeetle)", "CAMERA_MODEL_AUTO", "Automatically probes common ESP32-S3-CAM pinouts on boot"),
        new("esp32s3_eye", "Freenove ESP32-S3-WROOM CAM / ESP32-S3-EYE (CH343 + N16R8)", "CAMERA_MODEL_ESP32S3_EYE", "Standard dual-USB-C ESP32-S3-WROOM CAM (XCLK=15, SIOD=4, SIOC=5)"),
        new("xiao_s3", "Seeed Studio XIAO ESP32S3 Sense", "CAMERA_MODEL_XIAO_ESP32S3", "XIAO ESP32S3 Sense expansion camera shield (XCLK=10, SIOD=40, SIOC=39)"),
        new("s3_cam_lcd", "ESP32-S3-CAM-LCD", "CAMERA_MODEL_ESP32S3_CAM_LCD", "ESP32-S3 LCD + Camera board (XCLK=40, SIOD=17, SIOC=18)"),
        new("m5_cams3", "M5Stack Unit CamS3", "CAMERA_MODEL_M5STACK_CAMS3_UNIT", "M5Stack CamS3 unit (XCLK=11, SIOD=17, SIOC=41)"),
        new("dfrobot_s3", "DFRobot FireBeetle 2 ESP32-S3", "CAMERA_MODEL_DFRobot_FireBeetle2_ESP32S3", "DFRobot FireBeetle 2 / Romeo ESP32-S3 (XCLK=45, SIOD=1, SIOC=2)")
    ];
}

public sealed class HostConfig
{
    public string HostName { get; set; } = Environment.MachineName;
    public string HostDomain { get; set; } = "prpwa";
    public string RouteSlug { get; set; } = "dashboard";
    public int HttpPort { get; set; } = 1988;
    public bool PinProtected { get; set; }
    public string PinCode { get; set; } = string.Empty;
    public CameraSourceKind SourceKind { get; set; } = CameraSourceKind.Esp32OnboardCam;
    public string Resolution { get; set; } = "WIDE";
    public int JpegQuality { get; set; } = 12;
    public bool FlashLedOn { get; set; }
}

public sealed class EspStatusDto
{
    [JsonPropertyName("device")] public string? Device { get; set; }
    [JsonPropertyName("product")] public string? Product { get; set; }
    [JsonPropertyName("ssid")] public string? Ssid { get; set; }
    [JsonPropertyName("ip")] public string? Ip { get; set; }
    [JsonPropertyName("domain")] public string? Domain { get; set; }
    [JsonPropertyName("domainUrl")] public string? DomainUrl { get; set; }
    [JsonPropertyName("mdns")] public string? Mdns { get; set; }
    [JsonPropertyName("stationCount")] public int StationCount { get; set; }
    [JsonPropertyName("activeHostId")] public string? ActiveHostId { get; set; }
    [JsonPropertyName("cameraReady")] public bool CameraReady { get; set; }
    [JsonPropertyName("cameraHardwareJpeg")] public bool CameraHardwareJpeg { get; set; } = true;
    [JsonPropertyName("cameraPinout")] public string? CameraPinout { get; set; }
    [JsonPropertyName("cameraSensorPid")] public int CameraSensorPid { get; set; }
    [JsonPropertyName("cameraError")] public string? CameraError { get; set; }
    [JsonPropertyName("freeHeap")] public long FreeHeap { get; set; }
    [JsonPropertyName("freePsram")] public long FreePsram { get; set; }
    [JsonPropertyName("waste")] public SensorTelemetryDto? Waste { get; set; }
    [JsonPropertyName("hosts")] public List<EspRegisteredHostDto> Hosts { get; set; } = [];
}

public sealed class EspRegisteredHostDto
{
    [JsonPropertyName("hostId")] public string HostId { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("platform")] public string Platform { get; set; } = string.Empty;
    [JsonPropertyName("transport")] public string Transport { get; set; } = string.Empty;
    [JsonPropertyName("ip")] public string Ip { get; set; } = string.Empty;
    [JsonPropertyName("port")] public int Port { get; set; }
    [JsonPropertyName("routeSlug")] public string RouteSlug { get; set; } = string.Empty;
    [JsonPropertyName("sourceMode")] public string SourceMode { get; set; } = string.Empty;
    [JsonPropertyName("streamActive")] public bool StreamActive { get; set; }
    [JsonPropertyName("pinProtected")] public bool PinProtected { get; set; }
    [JsonPropertyName("active")] public bool Active { get; set; }
}

public sealed record CameraFrameEvent(
    byte[] JpegBytes,
    int Width,
    int Height,
    string SourceLabel);
