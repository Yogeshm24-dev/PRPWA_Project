using FlashCap;
using LiveCamHost.Models;

namespace LiveCamHost.Services;

/// <summary>
/// Captures frames from a Windows USB UVC webcam via FlashCap and provides JPEG-encoded frames for hosting.
/// </summary>
public sealed class UvcCameraSource : IAsyncDisposable
{
    private CaptureDevice? _device;
    private int _encodingBusy;

    public bool IsRunning => _device is { IsRunning: true };
    public string? ActiveCameraName { get; private set; }
    public int JpegQuality { get; set; } = 75;

    public event Action<CameraFrameEvent>? FrameCaptured;
    public event Action<string>? Stopped;

    public async Task StartAsync(UvcCameraInfo camera, CancellationToken ct = default)
    {
        await StopAsync();

        var devices = new CaptureDevices();
        CaptureDeviceDescriptor[] descriptors = await devices.GetDescriptorsAsync(ct);

        CaptureDeviceDescriptor? descriptor = descriptors.FirstOrDefault(d =>
            string.Equals(d.Identity?.ToString() ?? d.Name, camera.Id, StringComparison.OrdinalIgnoreCase))
            ?? descriptors.FirstOrDefault(d => string.Equals(d.Name, camera.Name, StringComparison.OrdinalIgnoreCase));

        if (descriptor is null)
        {
            throw new InvalidOperationException($"Windows USB camera '{camera.Name}' was not found.");
        }

        VideoCharacteristics? chosen = descriptor.Characteristics
            .Where(c => c.PixelFormat != PixelFormats.Unknown && c.Width > 0 && c.Height > 0)
            .OrderByDescending(c => c.PixelFormat == PixelFormats.JPEG ? 3 : 1)
            .ThenBy(c => Math.Abs((c.Width * c.Height) - (640 * 480)))
            .ThenByDescending(c => (double)c.FramesPerSecond)
            .FirstOrDefault() ?? descriptor.Characteristics.FirstOrDefault();

        if (chosen is null)
        {
            throw new InvalidOperationException($"Camera '{camera.Name}' reported no usable video formats.");
        }

        string label = $"Windows USB ({descriptor.Name})";
        CaptureDevice device = await descriptor.OpenAsync(
            chosen,
            TranscodeFormats.Auto,
            bufferScope =>
            {
                try
                {
                    if (Interlocked.CompareExchange(ref _encodingBusy, 1, 0) != 0)
                    {
                        return;
                    }

                    try
                    {
                        byte[] raw = bufferScope.Buffer.ExtractImage();
                        (byte[] JpegBytes, int Width, int Height)? jpeg = ImageFrameUtils.EnsureJpegBytes(raw, JpegQuality);
                        if (jpeg is { } result)
                        {
                            FrameCaptured?.Invoke(new CameraFrameEvent(result.JpegBytes, result.Width, result.Height, label));
                        }
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _encodingBusy, 0);
                    }
                }
                catch (Exception ex)
                {
                    Stopped?.Invoke($"USB camera capture stopped: {ex.Message}");
                }
                finally
                {
                    bufferScope.ReleaseNow();
                }
            },
            ct);

        _device = device;
        ActiveCameraName = descriptor.Name;
        await device.StartAsync(ct);
    }

    public async Task StopAsync()
    {
        CaptureDevice? device = _device;
        _device = null;
        ActiveCameraName = null;

        if (device is not null)
        {
            try { if (device.IsRunning) await device.StopAsync(); } catch { }
            try { await device.DisposeAsync(); } catch { device.Dispose(); }
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
