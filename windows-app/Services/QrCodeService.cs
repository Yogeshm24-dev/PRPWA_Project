using System.IO;
using System.Windows.Media.Imaging;
using QRCoder;

namespace LiveCamHost.Services;

/// <summary>
/// Generates frozen WPF BitmapSource QR codes for Wi-Fi joining and webpage access.
/// </summary>
public static class QrCodeService
{
    public static BitmapSource GenerateQrBitmap(string content, byte[] darkRgba, byte[] lightRgba)
    {
        byte[] pngBytes = PngByteQRCodeHelper.GetQRCode(
            content,
            pixelsPerModule: 8,
            darkColorRgba: darkRgba,
            lightColorRgba: lightRgba,
            eccLevel: QRCodeGenerator.ECCLevel.M);

        using var ms = new MemoryStream(pngBytes, writable: false);
        var decoder = new PngBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapFrame frame = decoder.Frames[0];
        frame.Freeze();
        return frame;
    }

    public static string BuildWifiQrPayload(string ssid, string password)
    {
        static string Esc(string s) => s.Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,").Replace(":", "\\:");
        return $"WIFI:T:WPA;S:{Esc(ssid)};P:{Esc(password)};;";
    }
}
