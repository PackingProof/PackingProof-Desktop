using System.Globalization;
using System.Runtime.InteropServices;

namespace ExpressPackingMonitoring.UpdateCore;

/// <summary>
/// 按当前 Windows 地区选择更新包下载源。只读取系统地区设置，不访问外部 IP 定位服务；
/// 地区无法识别或不是中国大陆时回退 GitHub。
/// </summary>
public static class UpdateRegionPolicy
{
    private static readonly Lazy<string> CurrentRegionCodeValue =
        new(DetectCurrentRegionCode, LazyThreadSafetyMode.ExecutionAndPublication);

    public static string CurrentRegionCode => CurrentRegionCodeValue.Value;

    public static bool PrefersGitee() => IsChinaRegion(CurrentRegionCode);

    internal static bool IsChinaRegion(string? regionCode) =>
        string.Equals(
            regionCode?.Trim(),
            "CN",
            StringComparison.OrdinalIgnoreCase);

    private static string DetectCurrentRegionCode()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                char[] buffer = new char[128];
                int length = GetUserDefaultGeoName(buffer, buffer.Length);
                if (length > 0)
                {
                    return new string(
                        buffer,
                        0,
                        Math.Min(length, buffer.Length))
                        .Trim('\0', ' ')
                        .ToUpperInvariant();
                }
            }
            catch (DllNotFoundException)
            {
            }
            catch (EntryPointNotFoundException)
            {
            }
        }

        try
        {
            return new RegionInfo(
                CultureInfo.InstalledUICulture.Name)
                .TwoLetterISORegionName
                .Trim()
                .ToUpperInvariant();
        }
        catch (ArgumentException)
        {
            return "";
        }
    }

    [DllImport(
        "kernel32.dll",
        CharSet = CharSet.Unicode,
        ExactSpelling = true)]
    private static extern int GetUserDefaultGeoName(
        [Out] char[] geoName,
        int geoNameCount);
}
