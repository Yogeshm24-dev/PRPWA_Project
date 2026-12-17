using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace LiveCamHost.Converters;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool flag = value is bool b && b;
        if (Invert) flag = !flag;
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is bool b ? !b : true;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is bool b ? !b : false;
}

public sealed class StretchModeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is bool fill && fill ? Stretch.UniformToFill : Stretch.Uniform;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class StatusBadgeBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush OnlineBrush = CreateFrozen("#10B981");
    private static readonly SolidColorBrush WarnBrush = CreateFrozen("#F59E0B");
    private static readonly SolidColorBrush OfflineBrush = CreateFrozen("#EF4444");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is bool b)
        {
            return b ? OnlineBrush : OfflineBrush;
        }
        return (value as string) switch
        {
            "ONLINE" or "HOST ONLINE" or "LIVE" or "Connected" or "WI-FI LINKED" => OnlineBrush,
            "PAUSED" or "STREAM PAUSED" or "Connecting" or "WARN" => WarnBrush,
            _ => OfflineBrush
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static SolidColorBrush CreateFrozen(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}

public sealed class WasteClassBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush DryBrush = CreateFrozen("#F59E0B");
    private static readonly SolidColorBrush WetBrush = CreateFrozen("#06B6D4");
    private static readonly SolidColorBrush MetalBrush = CreateFrozen("#10B981");
    private static readonly SolidColorBrush AlertBrush = CreateFrozen("#EF4444");
    private static readonly SolidColorBrush AiBrush = CreateFrozen("#A855F7");
    private static readonly SolidColorBrush IdleBrush = CreateFrozen("#64748B");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is bool b)
        {
            return b ? AlertBrush : IdleBrush;
        }
        string s = (value as string ?? string.Empty).Trim().ToUpperInvariant();
        return s switch
        {
            "DRY" => DryBrush,
            "WET" => WetBrush,
            "METAL" or "EWASTE" => MetalBrush,
            "ITEM DETECTED" => MetalBrush,
            "NO ITEM DETECTED" => IdleBrush,
            "AI_WAIT" or "CAPTURING" or "SORTING" or "HOMING" => AiBrush,
            "STUCK" or "DETECTED" or "OBJECT DETECTED" or "METAL DETECTED" => AlertBrush,
            _ => IdleBrush
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static SolidColorBrush CreateFrozen(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}

public sealed class ActiveModeBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush ActiveBg = CreateFrozen("#10B981");
    private static readonly SolidColorBrush InactiveBg = CreateFrozen("#182030");
    private static readonly SolidColorBrush ActiveFg = CreateFrozen("#041610");
    private static readonly SolidColorBrush InactiveFg = CreateFrozen("#B8C4D9");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool active = value is bool b && b;
        bool wantFg = string.Equals(parameter as string, "fg", StringComparison.OrdinalIgnoreCase);
        if (wantFg) return active ? ActiveFg : InactiveFg;
        return active ? ActiveBg : InactiveBg;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static SolidColorBrush CreateFrozen(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}

public sealed class SerialEntryBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush AlertBrush = CreateFrozen("#34D399");
    private static readonly SolidColorBrush SensorBrush = CreateFrozen("#CBD5E1");
    private static readonly SolidColorBrush TxBrush = CreateFrozen("#60A5FA");
    private static readonly SolidColorBrush SortBrush = CreateFrozen("#C084FC");
    private static readonly SolidColorBrush RawBrush = CreateFrozen("#FBBF24");
    private static readonly SolidColorBrush CamBrush = CreateFrozen("#64748B");
    private static readonly SolidColorBrush SysBrush = CreateFrozen("#38BDF8");
    private static readonly SolidColorBrush ErrBrush = CreateFrozen("#F87171");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        string ch = (value as string ?? string.Empty).Trim().ToUpperInvariant();
        return ch switch
        {
            "RX_ALERT" => AlertBrush,
            "RX_SENS" => SensorBrush,
            "TX_CMD" or "TX_RAW" or "TX_SYS" => TxBrush,
            "RX_SORT" => SortBrush,
            "RX_RAW" => RawBrush,
            "RX_CAM" => CamBrush,
            "RX_SYS" => SysBrush,
            "RX_ERR" or "ERR" => ErrBrush,
            _ => SensorBrush
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static SolidColorBrush CreateFrozen(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}
