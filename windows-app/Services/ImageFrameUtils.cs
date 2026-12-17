using System.IO;
using System.Windows.Media.Imaging;

namespace LiveCamHost.Services;

public static class ImageFrameUtils
{
    public static (BitmapSource? Bitmap, int Width, int Height) TryDecodeFrozen(byte[] imageBytes)
    {
        if (imageBytes is null || imageBytes.Length < 16)
        {
            return (null, 0, 0);
        }

        try
        {
            using var ms = new MemoryStream(imageBytes, writable: false);
            BitmapDecoder decoder = BitmapDecoder.Create(
                ms,
                BitmapCreateOptions.IgnoreColorProfile,
                BitmapCacheOption.OnLoad);

            if (decoder.Frames.Count == 0)
            {
                return (null, 0, 0);
            }

            BitmapFrame frame = decoder.Frames[0];
            int width = frame.PixelWidth;
            int height = frame.PixelHeight;
            frame.Freeze();
            return (frame, width, height);
        }
        catch
        {
            return (null, 0, 0);
        }
    }

    public static (byte[] JpegBytes, int Width, int Height)? EnsureJpegBytes(byte[] rawImageBytes, int quality = 78)
    {
        if (rawImageBytes is null || rawImageBytes.Length < 16)
        {
            return null;
        }

        // Fast path: already a valid JPEG payload.
        if (rawImageBytes[0] == 0xFF && rawImageBytes[1] == 0xD8)
        {
            (_, int w, int h) = TryDecodeFrozen(rawImageBytes);
            return w > 0 ? (rawImageBytes, w, h) : null;
        }

        try
        {
            using var inMs = new MemoryStream(rawImageBytes, writable: false);
            BitmapDecoder decoder = BitmapDecoder.Create(
                inMs,
                BitmapCreateOptions.IgnoreColorProfile,
                BitmapCacheOption.OnLoad);

            if (decoder.Frames.Count == 0)
            {
                return null;
            }

            BitmapFrame frame = decoder.Frames[0];
            int width = frame.PixelWidth;
            int height = frame.PixelHeight;

            var encoder = new JpegBitmapEncoder
            {
                QualityLevel = Math.Clamp(quality, 20, 95)
            };
            encoder.Frames.Add(BitmapFrame.Create(frame));

            using var outMs = new MemoryStream();
            encoder.Save(outMs);
            return (outMs.ToArray(), width, height);
        }
        catch
        {
            return null;
        }
    }
}
