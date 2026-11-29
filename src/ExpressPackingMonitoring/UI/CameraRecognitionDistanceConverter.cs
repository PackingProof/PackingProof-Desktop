using System.Globalization;
using ExpressPackingMonitoring.Localization;
using System.Windows.Data;

namespace ExpressPackingMonitoring.UI;

/// <summary>
/// 识别距离滑条按左近右远增长，配置保存实际画面对角线百分比，两者在这里换算。
/// </summary>
public sealed class CameraRecognitionDistanceConverter : IValueConverter
{
    private const double MinimumPercent = 4;
    private const double MaximumPercent = 13;

    public object Convert(
        object value,
        Type targetType,
        object parameter,
        CultureInfo culture)
    {
        double distancePosition = value is double number ? number : 8.5;
        return MaximumPercent + MinimumPercent - distancePosition;
    }

    public object ConvertBack(
        object value,
        Type targetType,
        object parameter,
        CultureInfo culture)
    {
        double recognitionPercent = value is double number ? number : 8.5;
        return MaximumPercent + MinimumPercent - recognitionPercent;
    }
}

public sealed class CameraRecognitionDistanceLabelConverter : IValueConverter
{
    public object Convert(
        object value,
        Type targetType,
        object parameter,
        CultureInfo culture)
    {
        double position = value is double number ? number : 8.5;
        return position switch
        {
            <= 5.5 => AppLanguage.Get("近距离"),
            <= 7.5 => AppLanguage.Get("较近"),
            <= 9.5 => AppLanguage.Get("标准"),
            <= 11.5 => AppLanguage.Get("较远"),
            _ => AppLanguage.Get("远距离")
        };
    }

    public object ConvertBack(
        object value,
        Type targetType,
        object parameter,
        CultureInfo culture) =>
        System.Windows.Data.Binding.DoNothing;
}
