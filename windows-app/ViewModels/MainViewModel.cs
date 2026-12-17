using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LiveCamHost.Models;
using LiveCamHost.Services;

namespace LiveCamHost.ViewModels;

public sealed class MainViewModel : INotifyPropertyChanged, IAsyncDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly DeviceDiscoveryService _discovery = new();
    private readonly LocalCamWebServer _webServer;
    private readonly EspBridgeService _espBridge;
    private readonly UvcCameraSource _uvcSource = new();
    private readonly FirmwareFlashService _flashService = new();
    private readonly EdgeImpulseVisionService _visionService;
    private readonly SelfLearningRlEngine _rlEngine;
    private readonly GitRlSyncService _gitSync;
    private readonly DispatcherTimer _statsTimer;

    private CameraFrameEvent? _pendingFrame;
    private int _renderScheduled;
    private int _visionAnalysisInFlight;
    private DateTimeOffset _lastLiveVisionUtc = DateTimeOffset.MinValue;
    private volatile byte[]? _latestJpeg;

    private long _framesInWindow;
    private DateTimeOffset _windowStart = DateTimeOffset.UtcNow;
    private int _frameWidth;
    private int _frameHeight;
    private bool _legacyFirmwareDetected;
    private bool _autoConnectInFlight;

    private BitmapSource? _livePreview;
    private BitmapSource? _urlQrBitmap;
    private string _lastQrKey = string.Empty;
    private bool _hasLivePreview;
    private bool _isHostOnline;
    private bool _isStreamActive = true;
    private bool _isEspConnected;
    private bool _isBusy;
    private bool _isAutoConnectEnabled = true;

    private string _hostBadgeText = "OFFLINE";
    private string _espBadgeText = "DISCONNECTED";
    private string _espSensorText = "Connect ESP32-S3 over USB to start Smart Waste AI & PRPWA_P dashboard";
    private string _stationCountText = "0 STATIONS";
    private string _viewerCountText = "0 VIEWERS";
    private string _fpsText = "0.0 FPS";
    private string _resolutionText = "—";
    private string _friendlyUrlText = "http://prpwa.lan/dashboard";
    private string _directUrlText = "Open Wi-Fi: PRPWA_P (no password)  •  http://192.168.4.1/dashboard  •  Local: http://127.0.0.1:1988/dashboard";
    private string _previewOverlayTitle = "PRPWA Smart Waste Vision";
    private string _previewOverlayHint = "Connect your ESP32-S3 via USB. Public Wi-Fi 'PRPWA_P' is hosted automatically (open AP).";
    private bool _showFlashPromptInOverlay;
    private bool _showSwitchToWindowsCamInOverlay;

    private string _hostNameInput = Environment.MachineName;
    private string _domainInput = "prpwa";
    private string _routeSlugInput = "dashboard";
    private bool _pinProtectedInput;
    private string _pinCodeInput = string.Empty;

    private EspDeviceInfo? _selectedSerialDevice;
    private UvcCameraInfo? _selectedUvcCamera;
    private CameraSourceKind _selectedSourceKind = CameraSourceKind.Esp32OnboardCam;
    private BoardPreset _selectedBoardPreset = BoardPreset.All[0];
    private DecisionMode _selectedDecisionMode = DecisionMode.AutoRl;
    private string _selectedResolution = "WIDE";
    private int _jpegQuality = 12;
    private bool _flashLedOn;

    // Live Hardware Sensor Telemetry Properties
    private SensorTelemetryDto _latestSensors = new();
    private SensorTelemetryDto? _prevMonitoredSensors;
    private DateTimeOffset _lastSerialMonLogUtc = DateTimeOffset.MinValue;
    private VisionPredictionDto? _latestVision;
    private RlDecisionDto? _latestDecision;
    private SortEpisodeRecord? _selectedEpisode;

    private string _irStatusText = "CLEAR";
    private bool _irActive;
    private string _metalStatusText = "NONE";
    private bool _metalActive;
    private string _rainStatusText = "4095 (Base 4095 • Δ 0) DRY";
    private bool _rainWetActive;
    private string _rainDoText = "Dry";
    private string _lidStatusText = "112° (CLOSED)";
    private string _turntableStatusText = "Step 0 • DRY";
    private string _binTargetsText = "DRY: 0  |  WET: 679  |  METAL: 1359";
    private string _wasteStateText = "IDLE";
    private string _ledActiveText = "OFF";
    private bool _monitorEnabled;

    // AI Vision & RL Telemetry Properties
    private string _visionModelStatusText = "Initializing Edge Impulse v1.0.2...";
    private string _visionProbsText = "Dry —  |  Wet —  |  Metal/e-Waste —";
    private string _visionDiffText = "Occupancy Diff: —  |  Specular: —  |  Metallic: —";
    private string _rlSummaryBadgeText = "RL v1 • 0 Episodes";
    private string _rlAccuracyText = "0.0%";
    private string _rlRewardText = "0.00";
    private string _rlExploreText = "ε = 0.080 • LR = 0.140";
    private string _lastDecisionClass = "DRY";
    private string _lastDecisionReason = "Waiting for waste detection or live analysis...";
    private string _lastDecisionProbsText = "Policy [DRY: 34%  WET: 33%  METAL: 33%]";
    private string _selectedEpisodeSummary = "No sorting episodes recorded yet. Click 'Sort Now' or 'Analyze Frame' to train RL.";
    private bool _hasSelectedEpisode;
    private string _gitSyncRepoUrl = string.Empty;
    private bool _gitSyncAutoStartup = true;
    private string _gitSyncStatusText = "Git RL sync idle — enter public GitHub repo URL to share/pull training.";
    private bool _isGitSyncBusy;

    // Two-Mode View & Simple Showcase Properties
    private bool _isSimpleView;
    private bool _isItemDetected;
    private string _itemDetectedText = "NO ITEM DETECTED";
    private string _itemDetectedReason = "Bin empty — place item on plate";
    private string _lastDecisionConfidenceText = "—";
    private string _lastSortedBadgeText = "No items sorted yet";
    private double _visionDryPct;
    private double _visionWetPct;
    private double _visionMetalPct;
    private double _policyDryPct = 34;
    private double _policyWetPct = 33;
    private double _policyMetalPct = 33;

    // Visual ROI Overlay & Hardware Bin Collision Properties
    private double _previewPixelWidth = 400;
    private double _previewPixelHeight = 300;
    private bool _hasVisualRoi;
    private double _roiPixelLeft;
    private double _roiPixelTop;
    private double _roiPixelWidth;
    private double _roiPixelHeight;
    private double _roiLabelLeft;
    private double _roiLabelTop;
    private string _roiBoxLabelText = string.Empty;
    private bool _hasBinCollision;
    private string _binCollisionWarningText = string.Empty;

    // Built-in Serial Monitor State
    private bool _isSerialMonitorTab = true;
    private bool _serialMonitorContinuousStream = true;
    private bool _serialMonitorShowCamFrames;
    private bool _serialMonitorPaused;
    private bool _serialMonitorAutoScroll = true;
    private string _serialMonitorFilterText = string.Empty;
    private string _serialCommandInput = string.Empty;
    private string _rainDiagnosticDetailText = "AO 4095 / Base 4095 (Δ=0 • Trigger < 3895)  •  DO (14): Dry";
    private string _serialStatsText = "921600 baud  •  CSFP RX: 0  •  CRC Err: 0  •  FastPoll: OFF";

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<EspDeviceInfo> SerialDevices { get; } = [];
    public ObservableCollection<UvcCameraInfo> UvcCameras { get; } = [];
    public ObservableCollection<SortEpisodeRecord> Episodes { get; } = [];
    public ObservableCollection<string> LogLines { get; } = [];
    public ObservableCollection<SerialMonitorEntry> SerialMonitorEntries { get; } = [];
    public ObservableCollection<SerialMonitorEntry> FilteredSerialMonitorEntries { get; } = [];

    public IReadOnlyList<CameraSourceKind> SourceKinds { get; } = Enum.GetValues<CameraSourceKind>();
    public IReadOnlyList<DecisionMode> DecisionModes { get; } = Enum.GetValues<DecisionMode>();
    public IReadOnlyList<BoardPreset> BoardPresets { get; } = BoardPreset.All;
    public IReadOnlyList<string> ResolutionOptions { get; } = ["WIDE", "SVGA", "VGA", "HVGA", "QVGA", "QQVGA"];

    public BitmapSource? LivePreview { get => _livePreview; private set => SetField(ref _livePreview, value); }
    public BitmapSource? UrlQrBitmap { get => _urlQrBitmap; private set => SetField(ref _urlQrBitmap, value); }
    public bool HasLivePreview { get => _hasLivePreview; private set => SetField(ref _hasLivePreview, value); }
    public bool IsHostOnline { get => _isHostOnline; private set => SetField(ref _isHostOnline, value); }
    public bool IsStreamActive { get => _isStreamActive; private set => SetField(ref _isStreamActive, value); }
    public bool IsEspConnected { get => _isEspConnected; private set => SetField(ref _isEspConnected, value); }
    public bool IsBusy { get => _isBusy; private set => SetField(ref _isBusy, value); }
    public bool IsAutoConnectEnabled { get => _isAutoConnectEnabled; set => SetField(ref _isAutoConnectEnabled, value); }

    public string HostBadgeText { get => _hostBadgeText; private set => SetField(ref _hostBadgeText, value); }
    public string EspBadgeText { get => _espBadgeText; private set => SetField(ref _espBadgeText, value); }
    public string EspSensorText { get => _espSensorText; private set => SetField(ref _espSensorText, value); }
    public string StationCountText { get => _stationCountText; private set => SetField(ref _stationCountText, value); }
    public string ViewerCountText { get => _viewerCountText; private set => SetField(ref _viewerCountText, value); }
    public string FpsText { get => _fpsText; private set => SetField(ref _fpsText, value); }
    public string ResolutionText { get => _resolutionText; private set => SetField(ref _resolutionText, value); }
    public string FriendlyUrlText { get => _friendlyUrlText; private set => SetField(ref _friendlyUrlText, value); }
    public string DirectUrlText { get => _directUrlText; private set => SetField(ref _directUrlText, value); }
    public string PreviewOverlayTitle { get => _previewOverlayTitle; private set => SetField(ref _previewOverlayTitle, value); }
    public string PreviewOverlayHint { get => _previewOverlayHint; private set => SetField(ref _previewOverlayHint, value); }
    public bool ShowFlashPromptInOverlay { get => _showFlashPromptInOverlay; private set => SetField(ref _showFlashPromptInOverlay, value); }
    public bool ShowSwitchToWindowsCamInOverlay { get => _showSwitchToWindowsCamInOverlay; private set => SetField(ref _showSwitchToWindowsCamInOverlay, value); }

    public string HostNameInput { get => _hostNameInput; set => SetField(ref _hostNameInput, value); }
    public string DomainInput { get => _domainInput; set => SetField(ref _domainInput, value); }
    public string RouteSlugInput { get => _routeSlugInput; set => SetField(ref _routeSlugInput, value); }
    public bool PinProtectedInput { get => _pinProtectedInput; set => SetField(ref _pinProtectedInput, value); }
    public string PinCodeInput { get => _pinCodeInput; set => SetField(ref _pinCodeInput, value); }

    public EspDeviceInfo? SelectedSerialDevice { get => _selectedSerialDevice; set => SetField(ref _selectedSerialDevice, value); }
    public UvcCameraInfo? SelectedUvcCamera { get => _selectedUvcCamera; set => SetField(ref _selectedUvcCamera, value); }
    public CameraSourceKind SelectedSourceKind
    {
        get => _selectedSourceKind;
        set
        {
            if (SetField(ref _selectedSourceKind, value))
            {
                OnPropertyChanged(nameof(IsWindowsUvcSelected));
                _ = ApplyCameraSourceChangeAsync();
            }
        }
    }
    public bool IsWindowsUvcSelected => SelectedSourceKind == CameraSourceKind.WindowsUvcCam;
    public BoardPreset SelectedBoardPreset { get => _selectedBoardPreset; set => SetField(ref _selectedBoardPreset, value); }
    public DecisionMode SelectedDecisionMode
    {
        get => _selectedDecisionMode;
        set
        {
            if (SetField(ref _selectedDecisionMode, value))
            {
                _rlEngine.Mode = value;
                AppendLog($"[RL Model] Decision mode set to {value}.");
                RefreshRlUi();
            }
        }
    }
    public string SelectedResolution
    {
        get => _selectedResolution;
        set
        {
            if (SetField(ref _selectedResolution, value) && _espBridge.SerialConnected)
            {
                _ = ApplyCameraParametersAsync();
            }
        }
    }
    public int JpegQuality { get => _jpegQuality; set => SetField(ref _jpegQuality, value); }
    public bool FlashLedOn { get => _flashLedOn; set => SetField(ref _flashLedOn, value); }

    public string IrStatusText { get => _irStatusText; private set => SetField(ref _irStatusText, value); }
    public bool IrActive { get => _irActive; private set => SetField(ref _irActive, value); }
    public string MetalStatusText { get => _metalStatusText; private set => SetField(ref _metalStatusText, value); }
    public bool MetalActive { get => _metalActive; private set => SetField(ref _metalActive, value); }
    public string RainStatusText { get => _rainStatusText; private set => SetField(ref _rainStatusText, value); }
    public bool RainWetActive { get => _rainWetActive; private set => SetField(ref _rainWetActive, value); }
    public string RainDoText { get => _rainDoText; private set => SetField(ref _rainDoText, value); }
    public string LidStatusText { get => _lidStatusText; private set => SetField(ref _lidStatusText, value); }
    public string TurntableStatusText { get => _turntableStatusText; private set => SetField(ref _turntableStatusText, value); }
    public string BinTargetsText { get => _binTargetsText; private set => SetField(ref _binTargetsText, value); }
    public string WasteStateText { get => _wasteStateText; private set => SetField(ref _wasteStateText, value); }
    public string LedActiveText { get => _ledActiveText; private set => SetField(ref _ledActiveText, value); }
    public bool MonitorEnabled { get => _monitorEnabled; private set => SetField(ref _monitorEnabled, value); }

    public string VisionModelStatusText { get => _visionModelStatusText; private set => SetField(ref _visionModelStatusText, value); }
    public string VisionProbsText { get => _visionProbsText; private set => SetField(ref _visionProbsText, value); }
    public string VisionDiffText { get => _visionDiffText; private set => SetField(ref _visionDiffText, value); }
    public string RlSummaryBadgeText { get => _rlSummaryBadgeText; private set => SetField(ref _rlSummaryBadgeText, value); }
    public string RlAccuracyText { get => _rlAccuracyText; private set => SetField(ref _rlAccuracyText, value); }
    public string RlRewardText { get => _rlRewardText; private set => SetField(ref _rlRewardText, value); }
    public string RlExploreText { get => _rlExploreText; private set => SetField(ref _rlExploreText, value); }
    public string LastDecisionClass { get => _lastDecisionClass; private set => SetField(ref _lastDecisionClass, value); }
    public string LastDecisionReason { get => _lastDecisionReason; private set => SetField(ref _lastDecisionReason, value); }
    public string LastDecisionProbsText { get => _lastDecisionProbsText; private set => SetField(ref _lastDecisionProbsText, value); }
    public string SelectedEpisodeSummary { get => _selectedEpisodeSummary; private set => SetField(ref _selectedEpisodeSummary, value); }
    public bool HasSelectedEpisode { get => _hasSelectedEpisode; private set => SetField(ref _hasSelectedEpisode, value); }
    public string GitSyncRepoUrl { get => _gitSyncRepoUrl; set => SetField(ref _gitSyncRepoUrl, value); }
    public bool GitSyncAutoStartup { get => _gitSyncAutoStartup; set => SetField(ref _gitSyncAutoStartup, value); }
    public string GitSyncStatusText { get => _gitSyncStatusText; private set => SetField(ref _gitSyncStatusText, value); }
    public bool IsGitSyncBusy { get => _isGitSyncBusy; private set => SetField(ref _isGitSyncBusy, value); }
    public bool IsSimpleView
    {
        get => _isSimpleView;
        set
        {
            if (SetField(ref _isSimpleView, value))
            {
                OnPropertyChanged(nameof(IsDetailedView));
            }
        }
    }
    public bool IsDetailedView => !IsSimpleView;
    public bool IsItemDetected { get => _isItemDetected; private set => SetField(ref _isItemDetected, value); }
    public string ItemDetectedText { get => _itemDetectedText; private set => SetField(ref _itemDetectedText, value); }
    public string ItemDetectedReason { get => _itemDetectedReason; private set => SetField(ref _itemDetectedReason, value); }
    public string LastDecisionConfidenceText { get => _lastDecisionConfidenceText; private set => SetField(ref _lastDecisionConfidenceText, value); }
    public string LastSortedBadgeText { get => _lastSortedBadgeText; private set => SetField(ref _lastSortedBadgeText, value); }
    public double VisionDryPct { get => _visionDryPct; private set => SetField(ref _visionDryPct, value); }
    public double VisionWetPct { get => _visionWetPct; private set => SetField(ref _visionWetPct, value); }
    public double VisionMetalPct { get => _visionMetalPct; private set => SetField(ref _visionMetalPct, value); }
    public double PolicyDryPct { get => _policyDryPct; private set => SetField(ref _policyDryPct, value); }
    public double PolicyWetPct { get => _policyWetPct; private set => SetField(ref _policyWetPct, value); }
    public double PolicyMetalPct { get => _policyMetalPct; private set => SetField(ref _policyMetalPct, value); }
    public double PreviewPixelWidth { get => _previewPixelWidth; private set => SetField(ref _previewPixelWidth, value); }
    public double PreviewPixelHeight { get => _previewPixelHeight; private set => SetField(ref _previewPixelHeight, value); }
    public bool HasVisualRoi { get => _hasVisualRoi; private set => SetField(ref _hasVisualRoi, value); }
    public double RoiPixelLeft { get => _roiPixelLeft; private set => SetField(ref _roiPixelLeft, value); }
    public double RoiPixelTop { get => _roiPixelTop; private set => SetField(ref _roiPixelTop, value); }
    public double RoiPixelWidth { get => _roiPixelWidth; private set => SetField(ref _roiPixelWidth, value); }
    public double RoiPixelHeight { get => _roiPixelHeight; private set => SetField(ref _roiPixelHeight, value); }
    public double RoiLabelLeft { get => _roiLabelLeft; private set => SetField(ref _roiLabelLeft, value); }
    public double RoiLabelTop { get => _roiLabelTop; private set => SetField(ref _roiLabelTop, value); }
    public string RoiBoxLabelText { get => _roiBoxLabelText; private set => SetField(ref _roiBoxLabelText, value); }
    public bool HasBinCollision { get => _hasBinCollision; private set => SetField(ref _hasBinCollision, value); }
    public string BinCollisionWarningText { get => _binCollisionWarningText; private set => SetField(ref _binCollisionWarningText, value); }

    public bool IsSerialMonitorTab
    {
        get => _isSerialMonitorTab;
        set
        {
            if (SetField(ref _isSerialMonitorTab, value))
            {
                OnPropertyChanged(nameof(IsSystemLogsTab));
            }
        }
    }
    public bool IsSystemLogsTab => !IsSerialMonitorTab;

    public bool SerialMonitorContinuousStream
    {
        get => _serialMonitorContinuousStream;
        set => SetField(ref _serialMonitorContinuousStream, value);
    }

    public bool SerialMonitorShowCamFrames
    {
        get => _serialMonitorShowCamFrames;
        set
        {
            if (SetField(ref _serialMonitorShowCamFrames, value))
            {
                RefreshFilteredSerialMonitor();
            }
        }
    }

    public bool SerialMonitorPaused
    {
        get => _serialMonitorPaused;
        set => SetField(ref _serialMonitorPaused, value);
    }

    public bool SerialMonitorAutoScroll
    {
        get => _serialMonitorAutoScroll;
        set => SetField(ref _serialMonitorAutoScroll, value);
    }

    public string SerialMonitorFilterText
    {
        get => _serialMonitorFilterText;
        set
        {
            if (SetField(ref _serialMonitorFilterText, value))
            {
                RefreshFilteredSerialMonitor();
            }
        }
    }

    public string SerialCommandInput
    {
        get => _serialCommandInput;
        set => SetField(ref _serialCommandInput, value);
    }

    public string RainDiagnosticDetailText { get => _rainDiagnosticDetailText; private set => SetField(ref _rainDiagnosticDetailText, value); }
    public string SerialStatsText { get => _serialStatsText; private set => SetField(ref _serialStatsText, value); }

    public SortEpisodeRecord? SelectedEpisode
    {
        get => _selectedEpisode;
        set
        {
            if (SetField(ref _selectedEpisode, value))
            {
                UpdateSelectedEpisodeSummary();
            }
        }
    }

    public string SnapshotFolderPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        "PRPWA_SmartWaste");

    public string RemappedPinMapSummary =>
        "Servo=GPIO21 | ULN2003 Stepper=38,39,40,41 | RainAO=1 | RainDO=14 | IR=42 | Prox=3 | Buzzer=2 | LEDs(D/W/M)=47,48,45";

    public MainViewModel(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        string wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        string defaultBaseline = Path.Combine(wwwroot, "assets", "empty_container_baseline.jpg");
        string rlDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PRPWA", "rl-model");
        string seedRlDir = Path.Combine(AppContext.BaseDirectory, "shared-rl");
        string customBaseline = Path.Combine(rlDir, "baseline.jpg");

        _visionService = new EdgeImpulseVisionService(defaultBaseline, customBaseline);
        _rlEngine = new SelfLearningRlEngine(_visionService, rlDir, seedRlDir);
        _gitSync = new GitRlSyncService(_rlEngine);
        _gitSyncRepoUrl = _gitSync.Config.RepoUrl;
        _gitSyncAutoStartup = _gitSync.Config.AutoSyncOnStartup;
        _gitSyncStatusText = string.IsNullOrWhiteSpace(_gitSyncRepoUrl)
            ? $"Node '{_gitSync.Config.NodeId}' • Local dataset ready (add repo URL to sync)"
            : $"Node '{_gitSync.Config.NodeId}' • Ready to sync";
        _gitSync.LogMessage += msg => _dispatcher.BeginInvoke(() => AppendLog(msg));

        _webServer = new LocalCamWebServer(wwwroot);
        _webServer.AttachWasteAi(_visionService, _rlEngine, HandleWebControlAsync);

        _espBridge = new EspBridgeService(_webServer);

        _webServer.LogMessage += msg => _dispatcher.BeginInvoke(() => AppendLog(msg));
        _webServer.StateChanged += () => _dispatcher.BeginInvoke(RefreshUiState);
        _webServer.TokensChanged += () => _ = _espBridge.SendViewerTokensAsync();

        _rlEngine.LogMessage += msg => _dispatcher.BeginInvoke(() => AppendLog(msg));
        _rlEngine.StateChanged += () => _dispatcher.BeginInvoke(RefreshRlUi);

        _espBridge.LogMessage += msg => _dispatcher.BeginInvoke(() => AppendLog(msg));
        _espBridge.SerialMonitorMessage += entry => _dispatcher.BeginInvoke(() => AddSerialMonitorEntry(entry));
        _espBridge.StateChanged += () => _dispatcher.BeginInvoke(RefreshUiState);
        _espBridge.Esp32CameraFrameReceived += OnCameraFrameReceived;
        _espBridge.SensorTelemetryReceived += t => _dispatcher.BeginInvoke(() => OnSensorTelemetry(t));
        _espBridge.SortRequestReceived += req => _ = HandleSortRequestAsync(req);
        _espBridge.SortResultReceived += res => _dispatcher.BeginInvoke(() => OnSortResult(res));
        _espBridge.NonGatewayFirmwareDetected += line => _dispatcher.BeginInvoke(() => HandleNonGatewayFirmware(line));

        _uvcSource.FrameCaptured += OnCameraFrameReceived;
        _uvcSource.Stopped += reason => _dispatcher.BeginInvoke(() => AppendLog(reason));

        _discovery.DevicesChanged += () => _ = _dispatcher.InvokeAsync(RefreshDevicesAndAutoConnectAsync);

        _statsTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _statsTimer.Tick += (_, _) => UpdateTelemetry();
        _statsTimer.Start();

        VisionModelStatusText = _visionService.IsNativeModelAvailable
            ? $"Edge Impulse v1.0.2 CNN Loaded (96x96 RGB) • Baseline: {(_visionService.HasBaselineImage ? "Active" : "None")}"
            : "Native DLL missing; visual diff + RL mode active";
        RefreshRlUi();
        UpdateRainAndSerialBanner(_latestSensors);
        AddSerialMonitorEntry(new SerialMonitorEntry(
            DateTime.Now,
            "RX_SYS",
            "Serial Monitor active (921600 CSFP + RAW ASCII). Watch live Rain AO/Base/DO & send commands (m, p, b, s, o, l, h) below."));
    }

    public async Task InitializeAsync()
    {
        AppendLog("PRPWA Smart Waste AI + Self-Learning RL Host started (USB-only ESP32 connection; open Wi-Fi 'PRPWA_P').");
        UpdateQrCodesIfNeeded();

        await StartHostServerAsync();
        _discovery.StartMonitoring();
        await RefreshDevicesAndAutoConnectAsync();

        if (_gitSync.Config.AutoSyncOnStartup && !string.IsNullOrWhiteSpace(_gitSync.Config.RepoUrl))
        {
            _ = SyncRlGitAsync();
        }
    }

    public async Task StartHostServerAsync()
    {
        if (_webServer.IsRunning) return;
        try
        {
            await _webServer.StartAsync(_webServer.Config.HttpPort);
            _webServer.SetStreamActive(IsStreamActive);
            await _espBridge.SendHostHelloAsync(preferActive: true);
            await _espBridge.SendCameraControlAsync();
            RefreshUiState();
        }
        catch (Exception ex)
        {
            AppendLog($"[Server Error] {ex.Message}");
        }
    }

    public async Task ToggleHostServerAsync()
    {
        if (_webServer.IsRunning)
        {
            await _uvcSource.StopAsync();
            await _espBridge.SendHostByeAsync();
            await _webServer.StopAsync();
            HasLivePreview = false;
            LivePreview = null;
        }
        else
        {
            await StartHostServerAsync();
        }
        RefreshUiState();
    }

    public async Task ToggleStreamPauseAsync()
    {
        IsStreamActive = !IsStreamActive;
        _webServer.SetStreamActive(IsStreamActive);
        await _espBridge.SendHostHelloAsync(preferActive: false);
        await _espBridge.SendCameraControlAsync();
        AppendLog(IsStreamActive ? "[Stream] Live camera stream RESUMED." : "[Stream] Live camera stream PAUSED.");
        RefreshUiState();
    }

    public async Task RefreshDevicesAndAutoConnectAsync()
    {
        IReadOnlyList<EspDeviceInfo> serials = await Task.Run(() => _discovery.GetSerialDevices());
        IReadOnlyList<UvcCameraInfo> cameras = await _discovery.GetUvcCamerasAsync();

        string? prevPort = SelectedSerialDevice?.PortName;
        string? prevUvc = SelectedUvcCamera?.Id;

        SerialDevices.Clear();
        foreach (EspDeviceInfo d in serials) SerialDevices.Add(d);

        UvcCameras.Clear();
        foreach (UvcCameraInfo c in cameras) UvcCameras.Add(c);

        SelectedSerialDevice =
            serials.FirstOrDefault(d => string.Equals(d.PortName, prevPort, StringComparison.OrdinalIgnoreCase))
            ?? serials.FirstOrDefault(d => d.IsLikelyEsp32S3)
            ?? serials.FirstOrDefault();

        SelectedUvcCamera =
            cameras.FirstOrDefault(c => string.Equals(c.Id, prevUvc, StringComparison.OrdinalIgnoreCase))
            ?? cameras.FirstOrDefault();

        if (_espBridge.SerialConnected &&
            _espBridge.SerialPortName is string activePort &&
            !serials.Any(d => string.Equals(d.PortName, activePort, StringComparison.OrdinalIgnoreCase)))
        {
            AppendLog($"[ESP32 USB] {activePort} unplugged.");
            await _espBridge.DisconnectSerialAsync();
            RefreshUiState();
            return;
        }

        if (IsAutoConnectEnabled &&
            !_espBridge.SerialConnected &&
            !IsBusy &&
            !_autoConnectInFlight &&
            SelectedSerialDevice is { IsLikelyEsp32S3: true } espDev)
        {
            _autoConnectInFlight = true;
            try
            {
                await ConnectEspSerialAsync(espDev);
            }
            finally
            {
                _autoConnectInFlight = false;
            }
        }

        RefreshUiState();
    }

    public async Task ConnectEspSerialAsync(EspDeviceInfo? target = null)
    {
        EspDeviceInfo? device = target ?? SelectedSerialDevice;
        if (device is null)
        {
            AppendLog("[ESP32 USB] No COM port selected.");
            return;
        }

        _legacyFirmwareDetected = false;
        ShowFlashPromptInOverlay = false;

        try
        {
            await _espBridge.ConnectSerialAsync(device, CancellationToken.None);
            RefreshUiState();
        }
        catch (Exception ex)
        {
            AppendLog($"[ESP32 USB Error] {ex.Message}");
        }
    }

    public async Task DisconnectEspSerialAsync()
    {
        await _espBridge.DisconnectSerialAsync();
        RefreshUiState();
    }

    public async Task ResetEspAsync() => await _espBridge.PulseHardwareResetAsync();

    public async Task ApplyHostNamesAsync()
    {
        string hostName = string.IsNullOrWhiteSpace(HostNameInput) ? Environment.MachineName : HostNameInput.Trim();
        string dom = LocalCamWebServer.SanitizeDomain(DomainInput);
        string slug = LocalCamWebServer.SanitizeSlug(RouteSlugInput);

        HostNameInput = hostName;
        DomainInput = dom;
        RouteSlugInput = slug;

        _webServer.Config.HostName = hostName;
        _webServer.Config.HostDomain = dom;
        _webServer.Config.RouteSlug = slug;

        await _espBridge.SendHostHelloAsync(preferActive: true);
        AppendLog($"[Host] Updated route='http://{dom}.lan/{slug}' (Public Open Wi-Fi: PRPWA_P)");
        RefreshUiState();
    }

    public async Task ApplySecurityAsync()
    {
        if (PinProtectedInput && string.IsNullOrWhiteSpace(PinCodeInput))
        {
            MessageBox.Show("Enter a Viewer PIN before enabling PIN protection.", "Viewer Security", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _webServer.Config.PinProtected = PinProtectedInput;
        _webServer.Config.PinCode = PinCodeInput.Trim();
        _webServer.InvalidateAllViewerTokens();
        await _espBridge.SendHostHelloAsync(preferActive: false);
        await _espBridge.SendViewerTokensAsync();
        AppendLog(PinProtectedInput
            ? "[Security] Dashboard Viewer PIN ENABLED."
            : "[Security] Dashboard Viewer PIN DISABLED (open to PRPWA_P Wi-Fi guests).");
        RefreshUiState();
    }

    public async Task ApplyCameraParametersAsync()
    {
        _webServer.Config.Resolution = SelectedResolution;
        _webServer.Config.JpegQuality = JpegQuality;
        _webServer.Config.FlashLedOn = FlashLedOn;
        _uvcSource.JpegQuality = Math.Clamp(100 - JpegQuality, 35, 92);

        await _espBridge.SendCameraControlAsync();
        AppendLog($"[Camera] Res={SelectedResolution}, Quality={JpegQuality}, Flash={(FlashLedOn ? "ON" : "OFF")}");
    }

    public async Task ApplyCameraSourceChangeAsync()
    {
        _webServer.Config.SourceKind = SelectedSourceKind;
        _webServer.ClearFrames();
        HasLivePreview = false;
        LivePreview = null;

        if (SelectedSourceKind == CameraSourceKind.WindowsUvcCam && _webServer.IsRunning)
        {
            if (SelectedUvcCamera is null)
            {
                AppendLog("[Windows Cam] No Windows USB camera selected.");
                _webServer.UpdateCameraStatus("No Windows USB camera selected");
            }
            else
            {
                try
                {
                    await _uvcSource.StartAsync(SelectedUvcCamera);
                    _webServer.UpdateCameraStatus($"Streaming from {SelectedUvcCamera.Name}");
                    AppendLog($"[Windows Cam] Started capturing '{SelectedUvcCamera.Name}'");
                }
                catch (Exception ex)
                {
                    AppendLog($"[Windows Cam Error] {ex.Message}");
                    _webServer.UpdateCameraStatus($"Camera error: {ex.Message}");
                }
            }
        }
        else
        {
            await _uvcSource.StopAsync();
            _webServer.UpdateCameraStatus("Streaming from ESP32-S3 onboard camera");
        }

        await _espBridge.SendHostHelloAsync(preferActive: true);
        await _espBridge.SendCameraControlAsync();
        RefreshUiState();
    }

    // ================= WASTE HARDWARE & RL ACTIONS =================
    public Task SortNowAsync() => _espBridge.SendWasteCommandAsync(new { cmd = "sort_now" });
    public Task CaptureRainBaselineAsync() => _espBridge.SendWasteCommandAsync(new { cmd = "rain_baseline" });
    public Task JogAsync(int steps) => _espBridge.SendWasteCommandAsync(new { cmd = "jog", steps });

    public async Task SaveBinAsync(int bin)
    {
        if (bin < 0 || bin > 2) return;
        string[] names = ["DRY", "WET", "METAL"];
        long[] currentBins = [_latestSensors.BinDryPos, _latestSensors.BinWetPos, _latestSensors.BinMetalPos];
        long pos = _latestSensors.TurntablePos;

        for (int j = 0; j < 3; j++)
        {
            if (j == bin) continue;
            if (SensorTelemetryDto.WrappedBinDistance(pos, currentBins[j]) < 150)
            {
                string msg =
                    $"Turntable step {pos} is already assigned to the {names[j]} dustbin ({currentBins[j]})!\n\n" +
                    $"Saving {names[bin]} here would dump both {names[bin]} and {names[j]} into the SAME bucket.\n" +
                    $"Jog the turntable to the separate {names[bin]} dustbin first, or click 'Reset Bins (r)'.";
                AppendLog($"[Calibration Guard] Blocked saving {names[bin]} at {pos} (collides with {names[j]}={currentBins[j]}).");
                MessageBox.Show(msg, "Dustbin Position Collision", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        await _espBridge.SendWasteCommandAsync(new { cmd = "save_bin", bin });
    }

    public Task GotoBinAsync(int bin) => _espBridge.SendWasteCommandAsync(new { cmd = "goto_bin", bin });
    public Task SetLidOpenAsync(bool open) => _espBridge.SendWasteCommandAsync(new { cmd = "lid", open });
    public Task ResetBinsAsync() => _espBridge.SendWasteCommandAsync(new { cmd = "reset_bins" });
    public Task ToggleMonitorAsync() => _espBridge.SendWasteCommandAsync(new { cmd = "set_monitor", enabled = !_monitorEnabled });

    public void CaptureEmptyCamBaseline()
    {
        byte[]? frame = _latestJpeg;
        if (frame is null || frame.Length < 32)
        {
            AppendLog("[Vision] No camera frame received yet to set baseline.");
            return;
        }
        if (_rlEngine.CaptureBaselineFrame(frame))
        {
            VisionModelStatusText = _visionService.IsNativeModelAvailable
                ? "Edge Impulse v1.0.2 CNN Loaded (Multi-Scale + ROI) • Baseline: Custom Live"
                : "Native DLL missing • Baseline: Custom Live";
            VisionPredictionDto vis = _visionService.AnalyzeFrame(frame);
            _latestVision = vis;
            _latestDecision = _rlEngine.PreviewClassify(_latestSensors, vis);
            UpdateAiPredictionText(vis, _latestDecision);
            UpdateItemDetectionUi();
            PushDashboardToWebServer();
        }
    }

    public void AnalyzeCurrentFrameDryRun()
    {
        byte[]? frame = _latestJpeg;
        (RlDecisionDto decision, VisionPredictionDto vision, SortEpisodeRecord ep) =
            _rlEngine.EvaluateAndStartEpisode(_latestSensors, frame, "MANUAL_ANALYZE");
        _latestVision = vision;
        _latestDecision = decision;
        UpdateAiPredictionText(vision, decision);
        AppendLog($"[AI Analyze] Predicted={decision.Action} ({decision.Confidence:P0}) | {decision.Reason}");
        SelectedEpisode = ep;
        PushDashboardToWebServer();
    }

    public void MarkSelectedEpisodeCorrect()
    {
        SortEpisodeRecord? target = SelectedEpisode ?? Episodes.FirstOrDefault();
        if (target is null) return;
        _rlEngine.ApplyHumanFeedback(target.EpisodeId, isCorrect: true);
        RefreshRlUi();
        PushDashboardToWebServer();
    }

    public void CorrectSelectedEpisode(WasteClass trueClass)
    {
        SortEpisodeRecord? target = SelectedEpisode ?? Episodes.FirstOrDefault();
        if (target is null) return;
        _rlEngine.ApplyHumanFeedback(target.EpisodeId, isCorrect: false, correctedClass: trueClass);
        RefreshRlUi();
        PushDashboardToWebServer();
    }

    public void TrainReplayNow()
    {
        _rlEngine.TriggerManualReplayTraining(25);
        RefreshRlUi();
        PushDashboardToWebServer();
    }

    public void ResetRlPolicy()
    {
        _rlEngine.ResetPolicyToPriors();
        RefreshRlUi();
        PushDashboardToWebServer();
    }

    public async Task SyncRlGitAsync()
    {
        if (IsGitSyncBusy) return;
        IsGitSyncBusy = true;
        GitSyncStatusText = "Syncing RL training shards with Git...";
        try
        {
            _gitSync.UpdateConfig(GitSyncRepoUrl, _gitSync.Config.Branch, GitSyncAutoStartup);
            GitSyncResult result = await _gitSync.SyncNowAsync();
            GitSyncStatusText = result.StatusMessage;
            RefreshRlUi();
            PushDashboardToWebServer();
        }
        catch (Exception ex)
        {
            GitSyncStatusText = $"Sync error: {ex.Message}";
            AppendLog($"[Git Sync Error] {ex.Message}");
        }
        finally
        {
            IsGitSyncBusy = false;
        }
    }

    private async Task HandleSortRequestAsync(SensorTelemetryDto req)
    {
        try
        {
            byte[]? frame = _latestJpeg;
            (RlDecisionDto decision, VisionPredictionDto vision, SortEpisodeRecord ep) =
                _rlEngine.EvaluateAndStartEpisode(req, frame, string.IsNullOrEmpty(req.Trigger) ? "SENSOR" : req.Trigger, req.RequestId);

            WasteClass target = WasteClassExtensions.ParseOrDefault(decision.Action);
            await _espBridge.SendSortCommandAsync(req.RequestId, target, decision.Confidence, decision.Reason);

            await _dispatcher.InvokeAsync(() =>
            {
                _latestSensors = req;
                _latestVision = vision;
                _latestDecision = decision;
                UpdateSensorUi(req);
                UpdateAiPredictionText(vision, decision);
                SelectedEpisode = ep;
                RefreshRlUi();
                AppendLog($"[Sort AI -> ESP] Req={req.RequestId} Trig={req.Trigger} => {target.ToLabel()} ({decision.Confidence:P0})");
                PushDashboardToWebServer();
            });
        }
        catch (Exception ex)
        {
            AppendLog($"[Sort AI Error] {ex.Message}");
        }
    }

    private void OnSortResult(SortResultDto res)
    {
        SortEpisodeRecord? ep = _rlEngine.CompleteAutoOutcome(res);
        RefreshRlUi();
        if (ep is not null)
        {
            LastSortedBadgeText = $"Last Sorted: {ep.ExecutedClass} • {(res.Cleared ? "Cleared" : "Check Bin")} ({res.ElapsedMs / 1000.0:0.0}s)";
            AppendLog($"[Sort Done] {ep.ExecutedClass} Cleared={res.Cleared} AutoReward={ep.AutoReward:+0.00;-0.00} ({res.ElapsedMs}ms)");
        }
        PushDashboardToWebServer();
    }

    private void OnSensorTelemetry(SensorTelemetryDto t)
    {
        _latestSensors = t;
        UpdateSensorUi(t);
        UpdateRainAndSerialBanner(t);
        EmitTelemetryToSerialMonitor(t);
        if (_latestVision is not null && string.Equals(t.WasteState, "IDLE", StringComparison.OrdinalIgnoreCase))
        {
            _latestDecision = _rlEngine.PreviewClassify(t, _latestVision);
            UpdateAiPredictionText(_latestVision, _latestDecision);
        }
        UpdateItemDetectionUi();
        PushDashboardToWebServer();
    }

    private void UpdateSensorUi(SensorTelemetryDto t)
    {
        IrActive = t.IrObjectPresent;
        IrStatusText = t.IrObjectPresent ? "OBJECT DETECTED" : "Clear";

        MetalActive = t.MetalProxPresent;
        MetalStatusText = t.MetalProxPresent ? "METAL DETECTED" : "None";

        int drop = Math.Max(0, t.RainBaseline - t.RainAnalog);
        RainWetActive = t.RainIsWet;
        RainStatusText = $"{t.RainAnalog} (Base {t.RainBaseline} • Δ-{drop}) {(t.RainIsWet ? "WET" : "DRY")}";
        RainDoText = t.RainDigitalWet ? "WET (LOW)" : "Dry";

        LidStatusText = t.LidAngle <= 15 ? $"{t.LidAngle}° (OPEN)" : $"{t.LidAngle}° (CLOSED)";
        TurntableStatusText = $"Step {t.TurntablePos} • {t.ActiveBin}";
        BinTargetsText = $"DRY: {t.BinDryPos}  |  WET: {t.BinWetPos}  |  METAL: {t.BinMetalPos}";
        string? collision = t.GetBinCollisionSummary();
        HasBinCollision = collision is not null;
        BinCollisionWarningText = collision ?? string.Empty;
        WasteStateText = t.WasteState;
        MonitorEnabled = t.MonitorEnabled;
        LedActiveText = t.ActiveLedIndex switch
        {
            0 => "DRY LED (47)",
            1 => "WET LED (48)",
            2 => "METAL LED (45)",
            _ => "OFF"
        };
    }

    private void UpdateAiPredictionText(VisionPredictionDto v, RlDecisionDto? d = null)
    {
        VisionDryPct = Math.Round(v.DryProb * 100.0, 1);
        VisionWetPct = Math.Round(v.WetProb * 100.0, 1);
        VisionMetalPct = Math.Round(v.EwasteMetalProb * 100.0, 1);
        VisionProbsText = $"CNN Dry {v.DryProb:P0}  |  Wet {v.WetProb:P0}  |  Metal/e-Waste {v.EwasteMetalProb:P0}  ({v.InferenceMs}ms)";
        string peakNote = v.HasRoi ? $" [{v.FocalRegion} • Peak {v.PeakLocalOccupancy:P0}]" : string.Empty;
        VisionDiffText = $"Diff {v.VisualChangeRatio:P0}{peakNote}  |  Specular {v.WetSpecular:P0}  |  Metallic {v.MetallicSheen:P0}";

        UpdateRoiOverlay(v, d);

        if (d is not null)
        {
            LastDecisionClass = d.Action;
            LastDecisionConfidenceText = $"{d.Confidence:P0} Confidence";
            LastDecisionReason = d.Reason;
            if (d.PolicyProbs.Length == 3)
            {
                PolicyDryPct = Math.Round(d.PolicyProbs[0] * 100.0, 1);
                PolicyWetPct = Math.Round(d.PolicyProbs[1] * 100.0, 1);
                PolicyMetalPct = Math.Round(d.PolicyProbs[2] * 100.0, 1);
                LastDecisionProbsText = $"Policy [DRY {d.PolicyProbs[0]:P0} • WET {d.PolicyProbs[1]:P0} • METAL {d.PolicyProbs[2]:P0}]";
            }
            else
            {
                LastDecisionProbsText = string.Empty;
            }
        }
    }

    private void UpdateRoiOverlay(VisionPredictionDto v, RlDecisionDto? d)
    {
        double pw = PreviewPixelWidth > 0 ? PreviewPixelWidth : 400;
        double ph = PreviewPixelHeight > 0 ? PreviewPixelHeight : 300;
        if (HasLivePreview && v.HasRoi && v.RoiWidth > 0.01 && v.RoiHeight > 0.01)
        {
            HasVisualRoi = true;
            RoiPixelLeft = Math.Clamp(v.RoiX * pw, 0, pw - 10);
            RoiPixelTop = Math.Clamp(v.RoiY * ph, 0, ph - 10);
            RoiPixelWidth = Math.Clamp(v.RoiWidth * pw, 16, pw - RoiPixelLeft);
            RoiPixelHeight = Math.Clamp(v.RoiHeight * ph, 16, ph - RoiPixelTop);
            RoiLabelLeft = Math.Clamp(RoiPixelLeft, 4, Math.Max(4, pw - 155));
            RoiLabelTop = RoiPixelTop >= 20 ? RoiPixelTop - 18 : RoiPixelTop + 2;
            string cls = d?.Action ?? LastDecisionClass;
            RoiBoxLabelText = $"{cls} • {v.FocalRegion}";
        }
        else
        {
            HasVisualRoi = false;
        }
    }

    private void UpdateItemDetectionUi()
    {
        ItemDetectionSummary summary = WasteDetectionHelper.Evaluate(_latestSensors, _latestVision);
        IsItemDetected = summary.Detected;
        ItemDetectedText = summary.StatusText;
        ItemDetectedReason = summary.DetailText;
    }

    private void RefreshRlUi()
    {
        RlMetricsSnapshotDto rl = _rlEngine.GetMetricsSnapshot();
        RlSummaryBadgeText = $"RL v{rl.PolicyVersion} • {rl.TotalEpisodes} Ep";
        RlAccuracyText = rl.TotalEpisodes > 0 ? $"{rl.AccuracyPercent:0.0}%" : "—";
        RlRewardText = $"{rl.CumulativeReward:+0.00;-0.00;0.00} (avg {rl.MovingAvgReward:+0.00;-0.00;0.00})";
        RlExploreText = $"ε = {rl.Epsilon:0.000} • LR = {rl.LearningRate:0.000} • Bins [D:{rl.ClassCounts[0]} W:{rl.ClassCounts[1]} M:{rl.ClassCounts[2]}]";

        string? prevSelectedId = SelectedEpisode?.EpisodeId;
        Episodes.Clear();
        foreach (SortEpisodeRecord ep in _rlEngine.GetRecentEpisodes(30))
        {
            Episodes.Add(ep);
        }
        SelectedEpisode = prevSelectedId is not null
            ? Episodes.FirstOrDefault(e => e.EpisodeId == prevSelectedId) ?? Episodes.FirstOrDefault()
            : Episodes.FirstOrDefault();
    }

    private void UpdateSelectedEpisodeSummary()
    {
        SortEpisodeRecord? ep = _selectedEpisode;
        HasSelectedEpisode = ep is not null;
        if (ep is null)
        {
            SelectedEpisodeSummary = "No episodes yet. Trigger waste detection or click 'Analyze Frame' / 'Sort Now'.";
            return;
        }
        string fb = ep.HumanFeedback is null
            ? $"Auto Reward {ep.AutoReward:+0.00;-0.00;0.00}"
            : $"{ep.HumanFeedback} ({ep.TrueClass}) Net {ep.NetReward:+0.00;-0.00;0.00}";
        SelectedEpisodeSummary = $"{ep.EpisodeId} • {ep.TimestampUtc.ToLocalTime():HH:mm:ss} • Trig={ep.TriggerSource} • Pred={ep.PredictedClass} -> {ep.ExecutedClass} • {fb}";
    }

    private async Task<(bool Ok, string Message)> HandleWebControlAsync(string cmd, string? arg)
    {
        switch ((cmd ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "sort_now":
                await SortNowAsync();
                return (true, "Sort triggered");
            case "rain_baseline":
                await CaptureRainBaselineAsync();
                return (true, "Rain baseline recaptured");
            case "capture_cam_baseline":
                await _dispatcher.InvokeAsync(CaptureEmptyCamBaseline);
                return (true, "Camera baseline updated");
            case "analyze_now":
                await _dispatcher.InvokeAsync(AnalyzeCurrentFrameDryRun);
                return (true, "Frame analyzed");
            case "train_replay":
                await _dispatcher.InvokeAsync(TrainReplayNow);
                return (true, "Replay training completed");
            case "jog":
                if (int.TryParse(arg, out int steps))
                {
                    await JogAsync(steps);
                    return (true, $"Jogged {steps}");
                }
                return (false, "Invalid jog steps");
            case "lid_open":
                await SetLidOpenAsync(true);
                return (true, "Lid opening");
            case "lid_close":
                await SetLidOpenAsync(false);
                return (true, "Lid closing");
            case "goto_bin":
                if (int.TryParse(arg, out int bin))
                {
                    await GotoBinAsync(bin);
                    return (true, $"Moved to bin {bin}");
                }
                return (false, "Invalid bin");
            case "reset_bins":
                await ResetBinsAsync();
                return (true, "Reset dustbins to 0 / 679 / 1359");
            default:
                return (false, $"Unknown command '{cmd}'");
        }
    }

    private void PushDashboardToWebServer()
    {
        _webServer.UpdateWasteTelemetry(_latestSensors, _latestVision, _latestDecision, _espBridge.EspStatus, _espBridge.SerialConnected);
    }

    public async Task ProbeEspChipAsync()
    {
        if (SelectedSerialDevice is null)
        {
            AppendLog("[Probe] Select a COM port first.");
            return;
        }

        IsBusy = true;
        bool wasConnected = _espBridge.SerialConnected;
        EspDeviceInfo dev = SelectedSerialDevice;
        try
        {
            await _espBridge.DisconnectSerialAsync();
            AppendLog($"--- Checking ESP32-S3 hardware on {dev.PortName} ---");
            var progress = new Progress<string>(AppendLog);
            await _flashService.ProbeHardwareAsync(dev.PortName, progress, CancellationToken.None);
        }
        catch (Exception ex)
        {
            AppendLog($"[Probe Error] {ex.Message}");
        }
        finally
        {
            IsBusy = false;
            if (wasConnected)
            {
                await ConnectEspSerialAsync(dev);
            }
        }
    }

    public async Task FlashGatewayFirmwareAsync()
    {
        if (SelectedSerialDevice is null)
        {
            MessageBox.Show("Connect and select your ESP32-S3 COM port first.", "Flash Firmware", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        EspDeviceInfo dev = SelectedSerialDevice;
        MessageBoxResult res = MessageBox.Show(
            $"Compile and flash PRPWA Smart Waste + Camera + Open Wi-Fi (PRPWA_P) firmware onto {dev.PortName}?\n\n" +
            $"Preset: '{SelectedBoardPreset.DisplayName}'\n" +
            $"Remapped GPIOs: {RemappedPinMapSummary}\n\nProceed?",
            "Flash ESP32-S3 Waste + Camera Firmware",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (res != MessageBoxResult.Yes) return;

        IsBusy = true;
        try
        {
            await _espBridge.DisconnectSerialAsync();
            AppendLog($"=== Compiling & flashing PRPWA Smart Waste Gateway to {dev.PortName} ===");
            var progress = new Progress<string>(AppendLog);
            await _flashService.CompileAndFlashGatewayAsync(dev.PortName, SelectedBoardPreset, progress, CancellationToken.None);
            AppendLog("=== Flash succeeded! Connecting USB bridge... ===");
        }
        catch (Exception ex)
        {
            AppendLog($"[Flash Error] {ex.Message}");
            MessageBox.Show($"Firmware flash failed:\n{ex.Message}", "Flash Error", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        finally
        {
            IsBusy = false;
        }

        await Task.Delay(800);
        await ConnectEspSerialAsync(dev);
    }

    public void SwitchToWindowsUsbCamera()
    {
        ShowSwitchToWindowsCamInOverlay = false;
        SelectedSourceKind = CameraSourceKind.WindowsUvcCam;
    }

    public void OpenWebpageInBrowser()
    {
        string url = $"http://127.0.0.1:{_webServer.Port}/{_webServer.Config.RouteSlug}";
        Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
    }

    public void CopyShareUrl()
    {
        string url = $"http://192.168.4.1/{_webServer.Config.RouteSlug}";
        Clipboard.SetText(url);
        AppendLog($"Copied {url} (join open Wi-Fi 'PRPWA_P').");
    }

    public void SaveSnapshot()
    {
        byte[]? frame = _latestJpeg;
        if (frame is null || frame.Length == 0)
        {
            AppendLog("[Snapshot] No live frame available yet.");
            return;
        }
        Directory.CreateDirectory(SnapshotFolderPath);
        string path = Path.Combine(SnapshotFolderPath, $"waste_{DateTime.Now:yyyyMMdd_HHmmss_fff}.jpg");
        File.WriteAllBytes(path, frame);
        AppendLog($"[Snapshot] Saved to {path}");
    }

    public void ClearLogs() => LogLines.Clear();

    public void ClearSerialMonitor()
    {
        SerialMonitorEntries.Clear();
        FilteredSerialMonitorEntries.Clear();
    }

    public string BuildSerialMonitorClipboardText() =>
        string.Join(Environment.NewLine, FilteredSerialMonitorEntries.Select(e => e.FormattedLine));

    public async Task ExecuteSerialCommandAsync(string? rawOverride = null)
    {
        string raw = rawOverride ?? SerialCommandInput;
        SerialCommandAction action = SerialMonitorCommandParser.Parse(raw);
        if (action.Kind == SerialCommandKind.None) return;

        if (rawOverride is null)
        {
            SerialCommandInput = string.Empty;
        }

        switch (action.Kind)
        {
            case SerialCommandKind.Clear:
                ClearSerialMonitor();
                return;

            case SerialCommandKind.Help:
                AddSerialMonitorEntry(new SerialMonitorEntry(DateTime.Now, "RX_SYS",
                    "COMMANDS: m=FastPoll ON/OFF | p=Print Status | b=Rain Baseline | s=Sort Now | o/l=Open/Close Lid | a/d=Jog -10/+10 | z/c=Jog -1/+1 | 1/2/3=Save Bin | q/w/e=Go Bin | r=Reset Bins | clear | raw <text>"));
                return;

            case SerialCommandKind.Status:
                PrintLocalStatusSnapshot();
                await _espBridge.RequestStatusAsync();
                return;

            case SerialCommandKind.SortNow:
                await SortNowAsync();
                return;

            case SerialCommandKind.RainBaseline:
                await CaptureRainBaselineAsync();
                return;

            case SerialCommandKind.ToggleMonitor:
                await ToggleMonitorAsync();
                return;

            case SerialCommandKind.SetMonitor:
                await _espBridge.SendWasteCommandAsync(new { cmd = "set_monitor", enabled = action.BoolArg });
                return;

            case SerialCommandKind.Jog:
                await JogAsync(action.IntArg);
                return;

            case SerialCommandKind.SaveBin:
                await SaveBinAsync(action.IntArg);
                return;

            case SerialCommandKind.GotoBin:
                await GotoBinAsync(action.IntArg);
                return;

            case SerialCommandKind.SetLid:
                await SetLidOpenAsync(action.BoolArg);
                return;

            case SerialCommandKind.ResetBins:
                await ResetBinsAsync();
                return;

            case SerialCommandKind.RawWasteJson:
                await _espBridge.SendRawWasteJsonAsync(action.TextArg);
                return;

            case SerialCommandKind.RawAscii:
                if (_espBridge.SerialConnected)
                {
                    await _espBridge.SendRawAsciiAsync(action.TextArg);
                }
                else
                {
                    AddSerialMonitorEntry(new SerialMonitorEntry(DateTime.Now, "RX_ERR", "USB not connected — connect ESP32-S3 before sending commands."));
                }
                return;
        }
    }

    private void PrintLocalStatusSnapshot()
    {
        SensorTelemetryDto s = _latestSensors;
        int drop = Math.Max(0, s.RainBaseline - s.RainAnalog);
        int wetThresh = Math.Max(0, s.RainBaseline - s.RainDropDelta);
        AddSerialMonitorEntry(new SerialMonitorEntry(DateTime.Now, "RX_SYS",
            $"STATUS => Port={_espBridge.SerialPortName ?? "DISCONNECTED"} State={s.WasteState} | RAIN AO={s.RainAnalog} Base={s.RainBaseline} (Δ-{drop}, wet<{wetThresh}) DO={(s.RainDigitalWet ? "WET" : "Dry")} | IR={(s.IrObjectPresent ? "OBJECT" : "clear")} | PROX={(s.MetalProxPresent ? "METAL" : "none")} | LID={s.LidAngle}° | POS={s.TurntablePos} (D={s.BinDryPos} W={s.BinWetPos} M={s.BinMetalPos}) | STA={s.StationsConnected}"));
    }

    private void UpdateRainAndSerialBanner(SensorTelemetryDto t)
    {
        int drop = Math.Max(0, t.RainBaseline - t.RainAnalog);
        int thresh = Math.Max(0, t.RainBaseline - t.RainDropDelta);
        double estVolts = Math.Clamp((t.RainAnalog / 4095.0) * 3.30, 0.0, 3.30);
        RainDiagnosticDetailText =
            $"RAIN AO (1): {t.RainAnalog} (~{estVolts:0.00}V)  •  Base: {t.RainBaseline}  •  Δ: -{drop} (Trig < {thresh})  •  DO (14): {(t.RainDigitalWet ? "WET LOW" : "Dry HIGH")}";
        string portLabel = _espBridge.SerialConnected ? (_espBridge.SerialPortName ?? "USB") : "OFFLINE";
        SerialStatsText =
            $"{portLabel} @ {EspBridgeService.SerialBaud}  •  CSFP RX: {_espBridge.RxValidFrames}  •  CRC Err: {_espBridge.RxCrcErrors}  •  FastPoll: {(t.MonitorEnabled ? "ON (180ms)" : "Normal (350ms)")}";
    }

    private void EmitTelemetryToSerialMonitor(SensorTelemetryDto t)
    {
        if (SerialMonitorPaused)
        {
            _prevMonitoredSensors = CloneTelemetryBrief(t);
            return;
        }

        SensorTelemetryDto? prev = _prevMonitoredSensors;
        bool rainDeltaChanged = prev is null ||
                                Math.Abs(t.RainAnalog - prev.RainAnalog) >= 2 ||
                                t.RainBaseline != prev.RainBaseline ||
                                t.RainDigitalWet != prev.RainDigitalWet ||
                                t.RainIsWet != prev.RainIsWet;
        bool otherChanged = prev is null ||
                            t.IrObjectPresent != prev.IrObjectPresent ||
                            t.MetalProxPresent != prev.MetalProxPresent ||
                            t.LidAngle != prev.LidAngle ||
                            t.TurntablePos != prev.TurntablePos ||
                            t.ActiveLedIndex != prev.ActiveLedIndex ||
                            !string.Equals(t.WasteState, prev.WasteState, StringComparison.Ordinal) ||
                            t.MonitorEnabled != prev.MonitorEnabled;

        _prevMonitoredSensors = CloneTelemetryBrief(t);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (!SerialMonitorContinuousStream && !rainDeltaChanged && !otherChanged &&
            (now - _lastSerialMonLogUtc).TotalSeconds < 5.0)
        {
            return;
        }

        _lastSerialMonLogUtc = now;
        int drop = Math.Max(0, t.RainBaseline - t.RainAnalog);
        int thresh = Math.Max(0, t.RainBaseline - t.RainDropDelta);
        bool alert = t.RainIsWet || t.RainDigitalWet || t.IrObjectPresent || t.MetalProxPresent || drop >= 15;
        string channel = alert ? "RX_ALERT" : "RX_SENS";
        string ledStr = t.ActiveLedIndex switch { 0 => "DRY(47)", 1 => "WET(48)", 2 => "METAL(45)", _ => "OFF" };

        string line =
            $"State={t.WasteState,-9} | RAIN AO={t.RainAnalog,4}/{t.RainBaseline,4} (d=-{drop}, <{thresh}) DO={(t.RainDigitalWet ? "WET " : "Dry ")} WET={(t.RainIsWet ? 1 : 0)} | IR={(t.IrObjectPresent ? "DETECT" : "Clear ")} | PROX={(t.MetalProxPresent ? "METAL" : "None ")} | LID={t.LidAngle,3}° | STEP={t.TurntablePos,4}({t.ActiveBin}) | LED={ledStr} | STA={t.StationsConnected}";
        AddSerialMonitorEntry(new SerialMonitorEntry(DateTime.Now, channel, line));
    }

    private static SensorTelemetryDto CloneTelemetryBrief(SensorTelemetryDto s) => new()
    {
        IrObjectPresent = s.IrObjectPresent,
        MetalProxPresent = s.MetalProxPresent,
        RainAnalog = s.RainAnalog,
        RainBaseline = s.RainBaseline,
        RainDropDelta = s.RainDropDelta,
        RainDigitalWet = s.RainDigitalWet,
        RainIsWet = s.RainIsWet,
        LidAngle = s.LidAngle,
        TurntablePos = s.TurntablePos,
        ActiveLedIndex = s.ActiveLedIndex,
        WasteState = s.WasteState,
        MonitorEnabled = s.MonitorEnabled
    };

    private void AddSerialMonitorEntry(SerialMonitorEntry entry)
    {
        if (SerialMonitorPaused && entry.Channel is "RX_SENS" or "RX_ALERT" or "RX_CAM")
        {
            return;
        }

        SerialMonitorEntries.Add(entry);
        while (SerialMonitorEntries.Count > 500)
        {
            SerialMonitorEntries.RemoveAt(0);
        }

        if (ShouldShowSerialEntry(entry))
        {
            FilteredSerialMonitorEntries.Add(entry);
            while (FilteredSerialMonitorEntries.Count > 500)
            {
                FilteredSerialMonitorEntries.RemoveAt(0);
            }
        }
    }

    private bool ShouldShowSerialEntry(SerialMonitorEntry entry)
    {
        if (!SerialMonitorShowCamFrames && string.Equals(entry.Channel, "RX_CAM", StringComparison.Ordinal))
        {
            return false;
        }
        return entry.MatchesFilter(SerialMonitorFilterText);
    }

    private void RefreshFilteredSerialMonitor()
    {
        FilteredSerialMonitorEntries.Clear();
        foreach (SerialMonitorEntry e in SerialMonitorEntries)
        {
            if (ShouldShowSerialEntry(e))
            {
                FilteredSerialMonitorEntries.Add(e);
            }
        }
    }

    private void OnCameraFrameReceived(CameraFrameEvent ev)
    {
        if (SelectedSourceKind == CameraSourceKind.Esp32OnboardCam && !ev.SourceLabel.StartsWith("ESP32", StringComparison.Ordinal))
            return;
        if (SelectedSourceKind == CameraSourceKind.WindowsUvcCam && !ev.SourceLabel.StartsWith("Windows", StringComparison.Ordinal))
            return;

        _latestJpeg = ev.JpegBytes;
        _webServer.UpdateLiveFrame(ev.JpegBytes, ev.Width, ev.Height);
        if (!HasLivePreview)
        {
            _webServer.UpdateCameraStatus($"Streaming from {ev.SourceLabel}");
        }
        Interlocked.Increment(ref _framesInWindow);

        // Throttled live preview vision analysis (~every 700ms) so AI model readout is always fresh
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if ((now - _lastLiveVisionUtc).TotalMilliseconds >= 700 &&
            Interlocked.CompareExchange(ref _visionAnalysisInFlight, 1, 0) == 0)
        {
            _lastLiveVisionUtc = now;
            byte[] copy = ev.JpegBytes;
            _ = Task.Run(() =>
            {
                try
                {
                    VisionPredictionDto vis = _visionService.AnalyzeFrame(copy);
                    _dispatcher.BeginInvoke(() =>
                    {
                        _latestVision = vis;
                        if (string.Equals(_latestSensors.WasteState, "IDLE", StringComparison.OrdinalIgnoreCase))
                        {
                            _latestDecision = _rlEngine.PreviewClassify(_latestSensors, vis);
                        }
                        UpdateAiPredictionText(vis, _latestDecision);
                        UpdateItemDetectionUi();
                        PushDashboardToWebServer();
                    });
                }
                finally
                {
                    Interlocked.Exchange(ref _visionAnalysisInFlight, 0);
                }
            });
        }

        Interlocked.Exchange(ref _pendingFrame, ev);
        if (Interlocked.CompareExchange(ref _renderScheduled, 1, 0) == 0)
        {
            _ = Task.Run(() =>
            {
                try { DrainPreviewFrame(); }
                finally
                {
                    Interlocked.Exchange(ref _renderScheduled, 0);
                    if (Volatile.Read(ref _pendingFrame) is not null &&
                        Interlocked.CompareExchange(ref _renderScheduled, 1, 0) == 0)
                    {
                        _ = Task.Run(() =>
                        {
                            try { DrainPreviewFrame(); }
                            finally { Interlocked.Exchange(ref _renderScheduled, 0); }
                        });
                    }
                }
            });
        }
    }

    private void DrainPreviewFrame()
    {
        CameraFrameEvent? frameEv = Interlocked.Exchange(ref _pendingFrame, null);
        if (frameEv is null) return;

        (BitmapSource? bmp, int w, int h) = ImageFrameUtils.TryDecodeFrozen(frameEv.JpegBytes);
        if (bmp is not null)
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                LivePreview = bmp;
                _frameWidth = w;
                _frameHeight = h;
                PreviewPixelWidth = w;
                PreviewPixelHeight = h;
                HasLivePreview = true;
                ShowFlashPromptInOverlay = false;
            });
        }
    }

    private void HandleNonGatewayFirmware(string line)
    {
        _legacyFirmwareDetected = true;
        ShowFlashPromptInOverlay = true;
        PreviewOverlayTitle = "PRPWA Waste+Cam Firmware Needed on ESP32-S3";
        PreviewOverlayHint =
            $"ESP32-S3 on {SelectedSerialDevice?.PortName} output '{line}' instead of the CSFP Smart Waste protocol.\n" +
            "Click 'Flash Firmware' to install the unified Camera + Waste + Open Wi-Fi (PRPWA_P) firmware.";
    }

    private void UpdateTelemetry()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        double elapsed = (now - _windowStart).TotalSeconds;
        if (elapsed >= 0.5)
        {
            long frames = Interlocked.Exchange(ref _framesInWindow, 0);
            _windowStart = now;
            FpsText = $"{(frames / elapsed):0.0} FPS";
        }
        ResolutionText = _frameWidth > 0 ? $"{_frameWidth}×{_frameHeight}" : "—";
        ViewerCountText = $"{_webServer.GetActiveViewerCount()} VIEWERS";
        UpdateRainAndSerialBanner(_latestSensors);
    }

    private void RefreshUiState()
    {
        IsHostOnline = _webServer.IsRunning;
        HostBadgeText = _webServer.IsRunning ? (IsStreamActive ? "HOST ONLINE" : "STREAM PAUSED") : "OFFLINE";

        IsEspConnected = _espBridge.SerialConnected;
        EspBadgeText = _espBridge.SerialConnected
            ? $"USB ({_espBridge.SerialPortName})"
            : "USB DISCONNECTED";

        EspStatusDto? st = _espBridge.EspStatus;
        string dom = st?.Domain ?? _webServer.Config.HostDomain;
        string slug = _webServer.Config.RouteSlug;
        FriendlyUrlText = $"http://{dom}.lan/{slug}";
        DirectUrlText = $"Public Wi-Fi: PRPWA_P (Open)  •  http://192.168.4.1/{slug}  •  Local: http://127.0.0.1:{_webServer.Port}/{slug}";

        if (st is not null)
        {
            StationCountText = $"{st.StationCount} STATIONS";
            EspSensorText = st.CameraReady
                ? $"ESP32-S3 USB Online • Cam {st.CameraPinout} (0x{st.CameraSensorPid:X}) • Open AP: PRPWA_P • PSRAM {st.FreePsram / 1024}KB"
                : $"ESP32-S3 USB Online • Onboard Cam Error: {st.CameraError} • Open AP: PRPWA_P";

            if (!HasLivePreview && !_legacyFirmwareDetected)
            {
                if (SelectedSourceKind == CameraSourceKind.Esp32OnboardCam && !st.CameraReady)
                {
                    PreviewOverlayTitle = "ESP32-S3 USB Online (No Onboard Cam Detected)";
                    PreviewOverlayHint = $"Open AP 'PRPWA_P' & waste hardware are online, but camera reported: {st.CameraError}.\nYou can still use 'Windows USB Camera' for AI vision.";
                    ShowSwitchToWindowsCamInOverlay = UvcCameras.Count > 0;
                }
                else
                {
                    PreviewOverlayTitle = "Waiting for Camera Frames...";
                    PreviewOverlayHint = $"Open Wi-Fi 'PRPWA_P' is live at http://192.168.4.1/{slug}.";
                    ShowSwitchToWindowsCamInOverlay = false;
                }
            }
        }
        else if (!_legacyFirmwareDetected)
        {
            ShowSwitchToWindowsCamInOverlay = false;
            StationCountText = "0 STATIONS";
            EspSensorText = _espBridge.SerialConnected
                ? $"USB handshake in progress on {_espBridge.SerialPortName}..."
                : "Plug in ESP32-S3 via USB (USB-only connection • Public AP: PRPWA_P)";
        }

        PushDashboardToWebServer();
        UpdateQrCodesIfNeeded();
    }

    private void UpdateQrCodesIfNeeded()
    {
        string url = $"http://192.168.4.1/{_webServer.Config.RouteSlug}";
        if (url == _lastQrKey) return;
        _lastQrKey = url;

        byte[] emerald = [52, 211, 153, 255];
        byte[] bg = [4, 4, 6, 255];
        UrlQrBitmap = QrCodeService.GenerateQrBitmap(url, emerald, bg);
    }

    private void AppendLog(string message)
    {
        LogLines.Add($"[{DateTime.Now:HH:mm:ss}] {message}");
        while (LogLines.Count > 250) LogLines.RemoveAt(0);
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public async ValueTask DisposeAsync()
    {
        _statsTimer.Stop();
        _discovery.Dispose();
        await _uvcSource.DisposeAsync();
        await _espBridge.DisposeAsync();
        await _webServer.DisposeAsync();
    }
}
