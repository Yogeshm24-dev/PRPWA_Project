using System.Windows.Media.Imaging;
using LiveCamHost.Models;
using LiveCamHost.Services;

namespace LiveCamHost.Tests;

public sealed class DeviceDiscoveryAndQrTests
{
    [Fact]
    public void ClassifiesEsp32S3SerialPorts()
    {
        EspDeviceInfo ch343 = DeviceDiscoveryService.ClassifySerialPort(
            "COM5",
            "USB-Enhanced-SERIAL CH343 (COM5)",
            @"USB\VID_1A86&PID_55D3\5C83120204");

        Assert.True(ch343.IsLikelyEsp32S3);
        Assert.Equal(EspBoardKind.Ch343Uart, ch343.BoardKind);

        EspDeviceInfo nativeUsb = DeviceDiscoveryService.ClassifySerialPort(
            "COM6",
            "USB Serial Device (COM6)",
            @"USB\VID_303A&PID_1001&MI_00\6&A232E91&0&0000");

        Assert.True(nativeUsb.IsLikelyEsp32S3);
        Assert.Equal(EspBoardKind.EspressifNativeUsb, nativeUsb.BoardKind);

        EspDeviceInfo com1 = DeviceDiscoveryService.ClassifySerialPort("COM1", "Communications Port (COM1)", @"ACPI\PNP0501\0");
        Assert.False(com1.IsLikelyEsp32S3);
    }

    [Fact]
    public void GeneratesFrozenWifiAndUrlQrCodes()
    {
        string wifiPayload = QrCodeService.BuildWifiQrPayload("LiveCam-Net", "LiveCam@2026");
        Assert.Equal("WIFI:T:WPA;S:LiveCam-Net;P:LiveCam@2026;;", wifiPayload);

        BitmapSource bmp = QrCodeService.GenerateQrBitmap(wifiPayload, [52, 211, 153, 255], [4, 4, 6, 255]);
        Assert.True(bmp.PixelWidth > 0);
        Assert.True(bmp.PixelHeight > 0);
        Assert.True(bmp.IsFrozen);
    }
}
