using System.Xml.Linq;
using Xunit;

namespace ExpressPackingMonitoring.Tests;

public sealed class SettingsCapabilityVisibilityTests
{
    private static readonly XNamespace Presentation =
        "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml =
        "http://schemas.microsoft.com/winfx/2006/xaml";

    [Theory]
    [InlineData("ExtensionButton", "扩展")]
    [InlineData("PlaybackButton", "回放")]
    [InlineData("SettingsButton", "设置")]
    [InlineData("OpenWebButton", "网页回放")]
    public void NoCameraWindowExposesSharedWindowAndWebPlaybackEntries(string name, string content)
    {
        XElement button = Assert.Single(
            LoadXaml("Workstations", "PrintWorkstationWindow.xaml")
                .Descendants(Presentation + "Button"),
            element => (string?)element.Attribute(Xaml + "Name") == name);

        Assert.Contains(
            button.Descendants(Presentation + "TextBlock"),
            element => ((string?)element.Attribute("Text"))?.Contains(content, StringComparison.Ordinal) == true);

        if (name == "ExtensionButton")
        {
            Assert.Contains(
                button.Descendants(Presentation + "Path"),
                element => ((string?)element.Attribute("Data"))?.Contains("FluentBoxIcon", StringComparison.Ordinal) == true);
        }
        if (name == "PlaybackButton")
        {
            XElement icon = Assert.Single(button.Descendants(Presentation + "Path"));
            Assert.Contains("FluentHistoryIcon", (string?)icon.Attribute("Data"), StringComparison.Ordinal);
            Assert.Equal("1.8", (string?)icon.Attribute("StrokeThickness"));
        }
    }

    [Fact]
    public void NoCameraStatisticsEntriesAreTheCountButtons()
    {
        XDocument root = LoadXaml("Workstations", "PrintWorkstationWindow.xaml");
        XElement summary = Assert.Single(
            root.Descendants(Presentation + "Button"),
            element => (string?)element.Attribute(Xaml + "Name") == "BackupStatsButton");

        Assert.Equal("OpenStatistics_Click", (string?)summary.Attribute("Click"));
        Assert.Equal(
            "BackupStats_MouseLeftButtonUp",
            (string?)summary.Attribute("PreviewMouseLeftButtonUp"));
        Assert.Equal(
            "{StaticResource StatsLinkButtonStyle}",
            (string?)summary.Attribute("Style"));
        Assert.Equal("0,0,10,0", (string?)summary.Attribute("Margin"));
        Assert.Contains(
            summary.Descendants(Presentation + "TextBlock"),
            element => (string?)element.Attribute("Text") == "{loc:Localized 今日}");
        Assert.Contains(
            summary.Descendants(Presentation + "TextBlock"),
            element => (string?)element.Attribute("Text") == "{loc:Localized 累计}");
    }

    [Theory]
    [InlineData("面单放大", "Capabilities.CanRecordPcVideo")]
    [InlineData("录像设置", "Capabilities.CanRecordPcVideo")]
    [InlineData("声音与播报", "Capabilities.ShowSoundSettings")]
    [InlineData("扫码与识别", "Capabilities.CanUseScanner")]
    public void CameraOnlyTabsAreControlledByCapabilities(string header, string capability)
    {
        XElement tab = Assert.Single(
            LoadSettingsXaml().Descendants(Presentation + "TabItem"),
            element => (string?)element.Attribute("Header") == header);

        Assert.Contains(capability, (string?)tab.Attribute("Visibility") ?? string.Empty);
    }

    [Theory]
    [InlineData("主摄像头", "Capabilities.CanUseCamera")]
    [InlineData("麦克风", "Capabilities.CanRecordAudio")]
    [InlineData("录制声音", "Capabilities.CanRecordAudio")]
    [InlineData("视频编码格式", "Capabilities.CanRecordPcVideo")]
    [InlineData("启用录像水印", "Capabilities.CanRecordPcVideo")]
    [InlineData("配置向导", "Capabilities.CanUseCamera")]
    [InlineData("订单备注播报", "Capabilities.ShowSoundSettings")]
    public void CameraOnlyRowsOrCardsAreControlledByCapabilities(string label, string capability)
    {
        XElement labelElement = Assert.Single(
            LoadSettingsXaml().Descendants(Presentation + "TextBlock"),
            element => (string?)element.Attribute("Text") == label);

        Assert.Contains(
            labelElement.AncestorsAndSelf()
                .Select(element => (string?)element.Attribute("Visibility"))
                .Where(value => value != null),
            value => value!.Contains(capability, StringComparison.Ordinal));
    }
    [Theory]
    [InlineData("电脑用途")]
    [InlineData("关闭窗口时")]
    [InlineData("界面语言")]
    [InlineData("外观主题")]
    [InlineData("开机自启动")]
    [InlineData("自动检查更新")]
    public void SharedSettingsAreNotHiddenByWorkstationCapabilities(string label)
    {
        XElement labelElement = Assert.Single(
            LoadSettingsXaml().Descendants(Presentation + "TextBlock"),
            element => (string?)element.Attribute("Text") == label);

        Assert.DoesNotContain(
            labelElement.AncestorsAndSelf()
                .Select(element => (string?)element.Attribute("Visibility"))
                .Where(value => value != null),
            value => value!.Contains("Capabilities.", StringComparison.Ordinal));
    }

    [Fact]
    public void AdvancedSettingsEntry_IsNotHiddenByWorkstationCapabilities()
    {
        XElement toggle = Assert.Single(
            LoadSettingsXaml().Descendants(Presentation + "ToggleButton"),
            element => (string?)element.Attribute(Xaml + "Name") == "AdvancedModeButton");

        Assert.DoesNotContain(
            toggle.AncestorsAndSelf()
                .Select(element => (string?)element.Attribute("Visibility"))
                .Where(value => value != null),
            value => value!.Contains("Capabilities.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("网页访问端口")]
    [InlineData("录像网页访问密钥")]
    [InlineData("调试日志")]
    public void HostWebSettingsAreControlledByWebServerCapability(string label)
    {
        XElement labelElement = Assert.Single(
            LoadSettingsXaml().Descendants(Presentation + "TextBlock"),
            element => (string?)element.Attribute("Text") == label);

        Assert.Contains(
            labelElement.AncestorsAndSelf()
                .Select(element => (string?)element.Attribute("Visibility"))
                .Where(value => value != null),
            value => value!.Contains("Capabilities.CanRunWebServer", StringComparison.Ordinal));
    }

    private static XDocument LoadSettingsXaml()
        => LoadXaml("UI", "SettingsWindow.xaml");

    [Theory]
    [InlineData("BtnManualCleanupByTime")]
    [InlineData("BtnManualCleanupBySpace")]
    [InlineData("MinVideoFileSizeSlider")]
    public void LocalStorageControlsAreNotDisabledByHostCapability(string name)
    {
        XElement control = Assert.Single(
            LoadSettingsXaml().Descendants(),
            element => (string?)element.Attribute(Xaml + "Name") == name);
        Assert.DoesNotContain(control.AncestorsAndSelf(),
            element => ((string?)element.Attribute("IsEnabled") ?? "")
                .Contains("Capabilities.CanConfigureStorage", StringComparison.Ordinal));
    }

    private static XDocument LoadXaml(string directoryName, string fileName)
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory != null)
        {
            string candidate = Path.Combine(
                directory.FullName,
                "src", "ExpressPackingMonitoring",
                directoryName,
                fileName);
            if (File.Exists(candidate))
                return XDocument.Load(candidate);

            directory = directory.Parent;
        }

        throw new FileNotFoundException($"找不到 {fileName}");
    }
}
