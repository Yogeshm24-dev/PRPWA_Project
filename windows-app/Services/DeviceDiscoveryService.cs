using System.IO.Ports;
using System.Management;
using System.Text.RegularExpressions;
using FlashCap;
using LiveCamHost.Models;

namespace LiveCamHost.Services;

public sealed class DeviceDiscoveryService : IDisposable
{
    private static readonly Regex ComPortRegex = new(@"\((COM\d+)\)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex VidRegex = new(@"VID_([0-9A-F]{4})", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PidRegex = new(@"PID_([0-9A-F]{4})", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private ManagementEventWatcher? _arrivalWatcher;
    private ManagementEventWatcher? _removalWatcher;
    private CancellationTokenSource? _pollCts;
    private string _lastSignature = string.Empty;
    private bool _disposed;

    public event Action? DevicesChanged;

    public void StartMonitoring()
    {
        if (_disposed) return;
        TryStartWmiWatchers();

        _pollCts?.Cancel();
        _pollCts = new CancellationTokenSource();
        CancellationToken ct = _pollCts.Token;

        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(1500, ct);
                    string sig = ComputeQuickPortSignature();
                    if (!string.Equals(sig, _lastSignature, StringComparison.Ordinal))
                    {
                        _lastSignature = sig;
                        DevicesChanged?.Invoke();
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    // Continue polling safely.
                }
            }
        }, ct);
    }

    public IReadOnlyList<EspDeviceInfo> GetSerialDevices()
    {
        var result = new List<EspDeviceInfo>();
        var seenPorts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, PNPDeviceID FROM Win32_PnPEntity WHERE PNPClass = 'Ports' OR Name LIKE '%(COM%'");

            foreach (ManagementBaseObject obj in searcher.Get())
            {
                string name = obj["Name"]?.ToString() ?? string.Empty;
                string pnpId = obj["PNPDeviceID"]?.ToString() ?? string.Empty;
                Match comMatch = ComPortRegex.Match(name);
                if (!comMatch.Success) continue;

                string port = comMatch.Groups[1].Value.ToUpperInvariant();
                if (!seenPorts.Add(port)) continue;

                result.Add(ClassifySerialPort(port, name, pnpId));
            }
        }
        catch
        {
            // Fallback below uses SerialPort.GetPortNames().
        }

        foreach (string rawPort in SerialPort.GetPortNames())
        {
            string port = rawPort.Trim().ToUpperInvariant();
            if (seenPorts.Add(port))
            {
                result.Add(new EspDeviceInfo(port, port, string.Empty, null, null, EspBoardKind.OtherSerial, false));
            }
        }

        return result
            .OrderByDescending(d => d.IsLikelyEsp32S3)
            .ThenBy(d => GetBoardPriority(d.BoardKind))
            .ThenBy(d => d.PortName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<UvcCameraInfo>> GetUvcCamerasAsync(CancellationToken ct = default)
    {
        var list = new List<UvcCameraInfo>();
        try
        {
            var captureDevices = new CaptureDevices();
            CaptureDeviceDescriptor[] descriptors = await captureDevices.GetDescriptorsAsync(ct);
            foreach (CaptureDeviceDescriptor desc in descriptors)
            {
                string name = desc.Name ?? "USB Camera";
                string id = desc.Identity?.ToString() ?? name;
                string description = desc.Description ?? string.Empty;
                list.Add(new UvcCameraInfo(id, name, description));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Return discovered cameras safely.
        }
        return list.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static EspDeviceInfo ClassifySerialPort(string portName, string friendlyName, string pnpDeviceId)
    {
        Match vidMatch = VidRegex.Match(pnpDeviceId);
        Match pidMatch = PidRegex.Match(pnpDeviceId);

        string? vid = vidMatch.Success ? vidMatch.Groups[1].Value.ToUpperInvariant() : null;
        string? pid = pidMatch.Success ? pidMatch.Groups[1].Value.ToUpperInvariant() : null;

        EspBoardKind kind = (vid, pid) switch
        {
            ("303A", _) => EspBoardKind.EspressifNativeUsb,
            ("1A86", "55D3") => EspBoardKind.Ch343Uart,
            ("1A86", _) => EspBoardKind.Ch340Uart,
            ("10C4", _) => EspBoardKind.Cp210xUart,
            ("0403", _) => EspBoardKind.FtdiUart,
            _ => EspBoardKind.OtherSerial
        };

        bool isLikelyEsp = kind != EspBoardKind.OtherSerial ||
                           friendlyName.Contains("ESP", StringComparison.OrdinalIgnoreCase) ||
                           friendlyName.Contains("CH343", StringComparison.OrdinalIgnoreCase) ||
                           friendlyName.Contains("CP210", StringComparison.OrdinalIgnoreCase);

        return new EspDeviceInfo(portName, friendlyName, pnpDeviceId, vid, pid, kind, isLikelyEsp);
    }

    private static int GetBoardPriority(EspBoardKind kind) => kind switch
    {
        EspBoardKind.EspressifNativeUsb => 0,
        EspBoardKind.Ch343Uart => 1,
        EspBoardKind.Cp210xUart => 2,
        EspBoardKind.Ch340Uart => 3,
        EspBoardKind.FtdiUart => 4,
        _ => 5
    };

    private string ComputeQuickPortSignature()
    {
        string[] ports = SerialPort.GetPortNames();
        Array.Sort(ports, StringComparer.OrdinalIgnoreCase);
        return string.Join('|', ports);
    }

    private void TryStartWmiWatchers()
    {
        try
        {
            _arrivalWatcher = new ManagementEventWatcher(new WqlEventQuery(
                "__InstanceCreationEvent", TimeSpan.FromSeconds(1), "TargetInstance ISA 'Win32_PnPEntity'"));
            _arrivalWatcher.EventArrived += (_, _) => OnWmiChanged();
            _arrivalWatcher.Start();

            _removalWatcher = new ManagementEventWatcher(new WqlEventQuery(
                "__InstanceDeletionEvent", TimeSpan.FromSeconds(1), "TargetInstance ISA 'Win32_PnPEntity'"));
            _removalWatcher.EventArrived += (_, _) => OnWmiChanged();
            _removalWatcher.Start();
        }
        catch
        {
            // Polling fallback handles hot-plugging cleanly.
        }
    }

    private void OnWmiChanged()
    {
        _lastSignature = ComputeQuickPortSignature();
        DevicesChanged?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pollCts?.Cancel();
        _pollCts?.Dispose();
        try { _arrivalWatcher?.Stop(); _arrivalWatcher?.Dispose(); } catch { }
        try { _removalWatcher?.Stop(); _removalWatcher?.Dispose(); } catch { }
    }
}
