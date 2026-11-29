using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;
using ExpressPackingMonitoring.Config;
using ExpressPackingMonitoring.Data;
using ExpressPackingMonitoring.Services;
using ExpressPackingMonitoring.UI;
using ExpressPackingMonitoring.ViewModels;
using Xunit;

namespace ExpressPackingMonitoring.Tests;

[Collection("Storage volume probe")]
public sealed class NoCameraWorkstationTests : IDisposable
{
    private readonly IDisposable _volumeProbe = TestStorageVolumeProbe.Use();

    public void Dispose() => _volumeProbe.Dispose();

    private const string AccessKey = "0123456789abcdef0123456789abcdef";

    [Fact]
    public void LegacyPrintStationRoleMigratesToMobileBackupHost()
    {
        var config = new AppConfig { WorkstationRole = "PrintStation" };

        AppConfig.NormalizeAfterLoad(config);

        Assert.Equal(DeploymentPresets.MobileBackupHost, config.DeploymentPreset);
        Assert.Equal("备份主机", DeploymentPresets.GetDisplayName(config.DeploymentPreset));
    }

    [Fact]
    public void NoCameraWindowDoesNotOwnCameraOrRecordingViewModel()
    {
        Type[] fieldTypes = typeof(PrintWorkstationWindow)
            .GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .Select(field => field.FieldType)
            .ToArray();

        Assert.DoesNotContain(typeof(MainViewModel), fieldTypes);
        Assert.DoesNotContain(fieldTypes, type => type.Name is "VideoCapture" or "VideoWriter");
        Assert.DoesNotContain(fieldTypes, type => type.Name.Contains("KeyboardHook", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BackupStatsSummary_StaysOnOneAlignedLine()
    {
        string xaml = ReadRepositoryFile(
            "src", "ExpressPackingMonitoring",
            "Workstations",
            "PrintWorkstationWindow.xaml");
        XElement summary = Assert.Single(
            XDocument.Parse(xaml).Descendants(XName.Get(
                "Button",
                "http://schemas.microsoft.com/winfx/2006/xaml/presentation")),
            element => (string?)element.Attribute(XName.Get(
                "Name",
                "http://schemas.microsoft.com/winfx/2006/xaml")) == "BackupStatsButton");

        Assert.Empty(
            summary.Descendants(XName.Get(
                "WrapPanel",
                "http://schemas.microsoft.com/winfx/2006/xaml/presentation")));
        XElement[] labels = summary.Descendants(XName.Get(
                "TextBlock",
                "http://schemas.microsoft.com/winfx/2006/xaml/presentation"))
            .ToArray();
        Assert.All(labels, label =>
        {
            Assert.Equal("NoWrap", (string?)label.Attribute("TextWrapping"));
            Assert.Equal("Center", (string?)label.Attribute("VerticalAlignment"));
        });
        Assert.Contains(labels, label => (string?)label.Attribute("Text") == "{loc:Localized 今日}");
        Assert.Contains(labels, label => (string?)label.Attribute("Text") == "{loc:Localized 累计}");
    }

    [Fact]
    public void SummaryActionButtons_UseSharedStyleInRecordingAndBackupWindows()
    {
        const string sharedStyle = "SummaryActionButtonStyle";
        string theme = ReadRepositoryFile(
            "src", "ExpressPackingMonitoring",
            "Themes",
            "ButtonTheme.xaml");
        string mainWindow = ReadRepositoryFile(
            "src", "ExpressPackingMonitoring",
            "UI",
            "MainWindow.xaml");
        string backupWindow = ReadRepositoryFile(
            "src", "ExpressPackingMonitoring",
            "Workstations",
            "PrintWorkstationWindow.xaml");

        Assert.Contains(
            $"x:Key=\"{sharedStyle}\"",
            theme,
            StringComparison.Ordinal);
        Assert.Contains(
            $"Style=\"{{StaticResource {sharedStyle}}}\"",
            mainWindow,
            StringComparison.Ordinal);
        Assert.Contains(
            $"Style=\"{{StaticResource {sharedStyle}}}\"",
            backupWindow,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "x:Key=\"SummaryButtonStyle\"",
            backupWindow,
            StringComparison.Ordinal);
        Assert.Contains(
            "x:Key=\"SummaryBarBorderStyle\"",
            theme,
            StringComparison.Ordinal);
        Assert.Contains(
            "Value=\"{DynamicResource ActionHoverBackground}\"",
            theme,
            StringComparison.Ordinal);
        Assert.Contains(
            "Value=\"{DynamicResource ActionHoverBorder}\"",
            theme,
            StringComparison.Ordinal);
        Assert.Contains(
            "Padding=\"{TemplateBinding Padding}\"",
            theme,
            StringComparison.Ordinal);
        Assert.Contains(
            "x:Key=\"SummaryActionIconStyle\"",
            theme,
            StringComparison.Ordinal);
        Assert.Contains(
            "x:Key=\"SummaryActionStrokeIconStyle\"",
            theme,
            StringComparison.Ordinal);
        Assert.Contains(
            "Value=\"{DynamicResource ActionHoverForeground}\"",
            theme,
            StringComparison.Ordinal);
        AssertSummaryActionButtonHasNoKeyboardFocusBorder(theme);
        Assert.Contains(
            "Style=\"{StaticResource SummaryBarBorderStyle}\"",
            mainWindow,
            StringComparison.Ordinal);
        Assert.Contains(
            "Style=\"{StaticResource SummaryBarBorderStyle}\"",
            backupWindow,
            StringComparison.Ordinal);
        AssertSummaryActionButtonsUsePointerRelease(mainWindow);
        AssertSummaryActionButtonsUsePointerRelease(backupWindow);
        AssertSettingsIconUsesAccent(mainWindow, "SettingsButton");
        AssertSettingsIconUsesAccent(backupWindow, "SettingsButton");
    }

    private static void AssertSummaryActionButtonsUsePointerRelease(string xaml)
    {
        const string presentationNamespace =
            "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        const string xamlNamespace =
            "http://schemas.microsoft.com/winfx/2006/xaml";
        XElement[] buttons = XDocument.Parse(xaml)
            .Descendants(XName.Get("Button", presentationNamespace))
            .Where(element => string.Equals(
                (string?)element.Attribute("Style"),
                "{StaticResource SummaryActionButtonStyle}",
                StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(3, buttons.Length);
        Assert.All(buttons, button =>
        {
            Assert.NotNull(button.Attribute(
                XName.Get("Name", xamlNamespace)));
            Assert.Equal(
                "SummaryActionButton_PreviewMouseLeftButtonUp",
                (string?)button.Attribute("PreviewMouseLeftButtonUp"));
        });
    }

    private static void AssertSettingsIconUsesAccent(string xaml, string buttonName)
    {
        const string presentationNamespace =
            "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        const string xamlNamespace =
            "http://schemas.microsoft.com/winfx/2006/xaml";
        XElement button = Assert.Single(
            XDocument.Parse(xaml).Descendants(XName.Get(
                "Button",
                presentationNamespace)),
            element => string.Equals(
                (string?)element.Attribute(XName.Get("Name", xamlNamespace)),
                buttonName,
                StringComparison.Ordinal));
        XElement icon = button.Descendants(XName.Get(
            "Path",
            presentationNamespace)).First(element =>
            ((string?)element.Attribute("Data"))?.Contains(
                "FluentSettingsIcon",
                StringComparison.Ordinal) == true);
        Assert.Equal(
            "{StaticResource SummaryActionIconStyle}",
            (string?)icon.Attribute("Style"));
    }

    private static void AssertSummaryActionButtonHasNoKeyboardFocusBorder(string theme)
    {
        const string presentationNamespace =
            "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        const string xamlNamespace =
            "http://schemas.microsoft.com/winfx/2006/xaml";
        XElement style = Assert.Single(
            XDocument.Parse(theme).Descendants(XName.Get(
                "Style",
                presentationNamespace)),
            element => string.Equals(
                (string?)element.Attribute(XName.Get("Key", xamlNamespace)),
                "SummaryActionButtonStyle",
                StringComparison.Ordinal));
        Assert.DoesNotContain(
            style.Descendants(XName.Get("Trigger", presentationNamespace)),
            element => string.Equals(
                (string?)element.Attribute("Property"),
                "IsKeyboardFocused",
                StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0, false, "0")]
    [InlineData(999, false, "999")]
    [InlineData(1_000, true, "1K")]
    [InlineData(17_596, true, "17.6K")]
    [InlineData(297_838, true, "297.8K")]
    [InlineData(999_999, true, "1M")]
    [InlineData(1_000_000, true, "1M")]
    [InlineData(1_250_000, true, "1.3M")]
    public void BackupCountFormatting_IsCompactAndStable(
        long count,
        bool compact,
        string expected)
    {
        Assert.Equal(expected, PrintWorkstationWindow.FormatBackupCount(count, compact));
    }

    [Fact]
    public void ArchiveProgressRefresh_IsEventDrivenWithoutPeriodicDirtyPolling()
    {
        string windowSource = ReadRepositoryFile(
            "src", "ExpressPackingMonitoring",
            "Workstations",
            "PrintWorkstationWindow.xaml.cs").ReplaceLineEndings("\n");
        string viewModelSource = RepositorySource.ReadMainViewModel().ReplaceLineEndings("\n");

        Assert.Contains(
            "_host.ArchiveBackupStatusChanged += OnArchiveBackupStatusChanged",
            windowSource,
            StringComparison.Ordinal);
        Assert.Contains(
            "private void OnArchiveBackupStatusChanged() =>\n        RefreshArchiveBackupSummary();",
            windowSource,
            StringComparison.Ordinal);
        Assert.DoesNotContain("_archiveRefreshTimer", windowSource, StringComparison.Ordinal);
        Assert.DoesNotContain("_archiveBackupSummaryDirty", viewModelSource, StringComparison.Ordinal);
        Assert.Contains(
            "private void OnArchiveQueueChanged() =>\n        RefreshArchiveBackupSummary();",
            viewModelSource,
            StringComparison.Ordinal);
    }

    [Fact]
    public void MobileBackupWindowUsesHostCopyAndLanUserscriptGuide()
    {
        string xaml = ReadRepositoryFile(
            "src", "ExpressPackingMonitoring",
            "Workstations",
            "PrintWorkstationWindow.xaml");
        string source = ReadRepositoryFile(
            "src", "ExpressPackingMonitoring",
            "Workstations",
            "PrintWorkstationWindow.xaml.cs");

        Assert.Contains("Text=\"备份主机 · 接收并长期保存手机或其他电脑的录像", xaml, StringComparison.Ordinal);
        Assert.Contains("接收并长期保存手机或其他电脑的录像，支持备份到 NAS／网络共享文件夹", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"连接手机/电脑\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("手机备份主机", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("集中保存手机录像", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("x:Name=\"HostIdentityTextBlock\"", xaml, StringComparison.Ordinal);
        Assert.Contains("HeaderComputerNameText.Text = GetHostName();", source, StringComparison.Ordinal);
        Assert.Contains("MobileBackupStatusCard.ShortStatusText = visual switch", source, StringComparison.Ordinal);
        Assert.Contains("\"已就绪\"", source, StringComparison.Ordinal);
        Assert.Contains("\"启动失败\"", source, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"TodayBackupCountTextBlock\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"TotalBackupCountTextBlock\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("x:Name=\"LanAddressTextBlock\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("x:Name=\"CopyLanAddressButton\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("x:Name=\"StoragePathTextBlock\"", xaml, StringComparison.Ordinal);
        Assert.Equal(1, xaml.Split("Style=\"{StaticResource CardStyle}\"", StringSplitOptions.None).Length - 1);
        Assert.Contains("FluentDatabaseIcon", xaml, StringComparison.Ordinal);
        Assert.Matches(
            "x:Name=\"ConnectPhoneButton\"[\\s\\S]*?FluentWifiIcon",
            xaml);
        Assert.Contains("FluentArrowSwapIcon", xaml, StringComparison.Ordinal);
        Assert.Contains("FluentHistoryIcon", xaml, StringComparison.Ordinal);
        Assert.Contains("FluentSettingsIcon", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("打印工位", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("我没有电脑摄像头", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("打印端", xaml, StringComparison.Ordinal);
        Assert.Contains("if (!_host.IsLanAvailable)", source, StringComparison.Ordinal);
        Assert.Contains(
            "UserscriptGuideNavigation.TryOpen(_host.LanAccessUrl",
            source,
            StringComparison.Ordinal);
        Assert.Contains("OpenExtensionMarket = OpenExtensionMarket", source, StringComparison.Ordinal);
        Assert.Contains("new ExtensionMarketWindow { Owner = owner }", source, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "PrintToolInstallGuide.CreateLocalGuide(LocalOrderAddress)",
            source,
            StringComparison.Ordinal);
        Assert.Contains("ToastBackground", xaml, StringComparison.Ordinal);
        Assert.Contains("ToastState.IsToastVisible", xaml, StringComparison.Ordinal);
        Assert.Contains("private void ShowToast(", source, StringComparison.Ordinal);
        Assert.Contains("TimeSpan.FromMilliseconds(2500)", source, StringComparison.Ordinal);
        Assert.Contains("TimeSpan.FromSeconds(4)", source, StringComparison.Ordinal);
        Assert.DoesNotContain("MessageBox.Show", source, StringComparison.Ordinal);
        Assert.Contains("AppDialog.ShowMessage(", source, StringComparison.Ordinal);
    }

    [Fact]
    public void MobileBackupWindow_SizesToContentAndScrollsBelowScreenLimit()
    {
        string xaml = ReadRepositoryFile(
            "src", "ExpressPackingMonitoring",
            "Workstations",
            "PrintWorkstationWindow.xaml");
        string source = ReadRepositoryFile(
            "src", "ExpressPackingMonitoring",
            "Workstations",
            "PrintWorkstationWindow.xaml.cs");
        XElement window = Assert.IsType<XElement>(XDocument.Parse(xaml).Root);

        Assert.Equal("Height", (string?)window.Attribute("SizeToContent"));
        Assert.Equal("720", (string?)window.Attribute("MaxHeight"));
        Assert.Null(window.Attribute("Height"));
        Assert.Null(window.Attribute("MinHeight"));
        Assert.Contains("VerticalScrollBarVisibility=\"Auto\"", xaml, StringComparison.Ordinal);
        Assert.Contains(
            "MaxHeight = CalculateWindowMaxHeight(SystemParameters.WorkArea.Height);",
            source,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1080, 720)]
    [InlineData(728, 696)]
    [InlineData(500, 468)]
    public void CalculateWindowMaxHeight_LeavesMarginAndCapsLargeScreens(
        double workAreaHeight,
        double expected)
    {
        Assert.Equal(expected, PrintWorkstationWindow.CalculateWindowMaxHeight(workAreaHeight));
    }

    [Fact]
    public void MobileBackupToastState_RaisesChangesForMessageAndVisibility()
    {
        var state = new PrintWorkstationWindow.MobileBackupToastState();
        var changed = new List<string?>();
        state.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        state.ToastMessage = "测试提示";
        state.IsToastVisible = true;

        Assert.Equal("测试提示", state.ToastMessage);
        Assert.True(state.IsToastVisible);
        Assert.Contains(nameof(state.ToastMessage), changed);
        Assert.Contains(nameof(state.IsToastVisible), changed);
    }

    [Fact]
    public void MobileBackupStatus_MergesOnlineDevicesWithTodayBackupHistory()
    {
        IReadOnlyList<PrintWorkstationWindow.MobileBackupStatusItem> statuses =
            PrintWorkstationWindow.BuildMobileBackupStatuses(
                [
                    new MobileBackupDailyCount("phone-1", "手机1", 3),
                    new MobileBackupDailyCount("phone-2", "手机2", 2),
                    new MobileBackupDailyCount("host-1", "本机", 9, "pc")
                ],
                [
                    new RecordingDeviceInfo
                    {
                        NodeId = "phone-1",
                        NodeName = "手机1",
                        DeviceType = "mobile",
                        Online = true
                    },
                    new RecordingDeviceInfo
                    {
                        NodeId = "phone-1",
                        NodeName = "手机1",
                        DeviceType = "mobile",
                        Online = true
                    },
                    new RecordingDeviceInfo
                    {
                        NodeId = "pc-1",
                        NodeName = "电脑1",
                        DeviceType = "pc",
                        Online = true
                    },
                    new RecordingDeviceInfo
                    {
                        NodeId = "host-1",
                        NodeName = "本机",
                        DeviceType = "pc",
                        Online = true
                    }
                ],
                "host-1");

        Assert.Equal(3, statuses.Count);
        Assert.Contains(statuses, item =>
            item.DeviceId == "phone-1" && item.IsOnline && item.DisplayText == "手机1 · 今日备份 3 个");
        Assert.Contains(statuses, item =>
            item.DeviceId == "phone-2" && !item.IsOnline && item.DisplayText == "手机2 · 今日备份 2 个");
        Assert.Contains(statuses, item =>
            item.DeviceId == "pc-1" && item.IsOnline && item.DisplayText == "电脑1 · 今日备份 0 个");
        Assert.DoesNotContain(statuses, item => item.DeviceId == "host-1");
    }

    [Fact]
    public void MobileBackupStatus_UsesCurrentDeviceNameInsteadOfStoredSnapshot()
    {
        IReadOnlyList<PrintWorkstationWindow.MobileBackupStatusItem> statuses =
            PrintWorkstationWindow.BuildMobileBackupStatuses(
                [
                    new MobileBackupDailyCount("phone-1", "从机1", 3),
                    new MobileBackupDailyCount("phone-2", "从机2", 2)
                ],
                [],
                "host-1",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["phone-1"] = "安卓1"
                });

        // 设备改名后卡片跟着显示新昵称；主机没登记过的设备仍用记录里的快照名。
        Assert.Contains(statuses, item =>
            item.DeviceId == "phone-1" && item.DisplayText == "安卓1 · 今日备份 3 个");
        Assert.Contains(statuses, item =>
            item.DeviceId == "phone-2" && item.DisplayText == "从机2 · 今日备份 2 个");
    }

    [Fact]
    public void MobileBackupStatus_UsesRemoteIdSuffixOnlyForUnnamedRemoteDevices()
    {
        IReadOnlyList<PrintWorkstationWindow.MobileBackupStatusItem> statuses =
            PrintWorkstationWindow.BuildMobileBackupStatuses(
                [new MobileBackupDailyCount("remote-pc-ABC123", "", 1, "pc")],
                [],
                "host-1");

        PrintWorkstationWindow.MobileBackupStatusItem status = Assert.Single(statuses);
        Assert.Equal("remote-pc-ABC123", status.DeviceId);
        Assert.Equal("电脑设备 ABC123 · 今日备份 1 个", status.DisplayText);
    }

    [Fact]
    public void MobileBackupStatus_UsesUnifiedEmptyDeviceCopy()
    {
        PrintWorkstationWindow.MobileBackupStatusItem status = Assert.Single(
            PrintWorkstationWindow.BuildMobileBackupStatuses([], [], "host-1"));

        Assert.Equal("", status.DeviceId);
        Assert.Equal("暂无手机/电脑设备", status.DisplayText);
    }

    [Fact]
    public void MobileBackupPresetIsSavedOnlyAfterLanServiceStarts()
    {
        string source = ReadRepositoryFile(
            "src", "ExpressPackingMonitoring",
            "Workstations",
            "PrintWorkstationWindow.xaml.cs").ReplaceLineEndings("\n");

        int lanReady = source.IndexOf(
            "if (_host.IsLanAvailable)\n                CompleteDeploymentSetup();",
            StringComparison.Ordinal);
        int presetSaved = source.IndexOf(
            "config.DeploymentPreset = DeploymentPresets.MobileBackupHost",
            StringComparison.Ordinal);

        Assert.True(lanReady >= 0);
        Assert.True(presetSaved > lanReady);
    }

    [Fact]
    public void SettingsCapabilitiesAreDerivedFromDeploymentPreset()
    {
        SettingsCapabilities noCamera = SettingsCapabilities.ForPreset(DeploymentPresets.MobileBackupHost);
        SettingsCapabilities camera = SettingsCapabilities.ForPreset(DeploymentPresets.RecordingHost);

        Assert.True(noCamera.IsNoCameraWorkstation);
        Assert.False(noCamera.CanUseCamera);
        Assert.False(noCamera.CanRecordAudio);
        Assert.False(noCamera.CanUseScanner);
        Assert.False(noCamera.IsRecordingDevice);
        Assert.True(noCamera.CanConfigureStorage);

        Assert.False(camera.IsNoCameraWorkstation);
        Assert.True(camera.CanUseCamera);
        Assert.True(camera.CanRecordAudio);
        Assert.True(camera.CanUseScanner);
        Assert.True(camera.IsRecordingDevice);
        Assert.True(camera.CanRecordPcVideo);
    }

    [Fact]
    public void MobileBackupHostSettingsReuseStorageUsageAndCleanupServices()
    {
        string source = ReadRepositoryFile(
            "src", "ExpressPackingMonitoring",
            "Workstations",
            "PrintWorkstationWindow.xaml.cs");

        Assert.Contains(
            "PreviewManualCleanupAsync = _host.PreviewManualCleanupAsync",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "RunManualCleanupAsync = _host.RunManualCleanupAsync",
            source,
            StringComparison.Ordinal);
        Assert.Contains("await _host.GetStorageUsageAsync()", source, StringComparison.Ordinal);
        Assert.DoesNotContain("GetDiskUsage(", source, StringComparison.Ordinal);
    }

    [Fact]
    public void MobileBackupHostDesktopPlaybackIncludesPhotoLibrary()
    {
        string windowSource = ReadRepositoryFile(
            "src", "ExpressPackingMonitoring",
            "Workstations",
            "PrintWorkstationWindow.xaml.cs");
        string hostSource = ReadRepositoryFile(
            "src", "ExpressPackingMonitoring",
            "Services",
            "NoCameraWorkstationHost.cs");

        Assert.Contains(
            "photoStore: _host.PhotoStore",
            windowSource,
            StringComparison.Ordinal);
        Assert.Contains(
            "deleteRecordingHandler: DeleteRecordingPackageAsync",
            windowSource,
            StringComparison.Ordinal);
        Assert.Contains(
            "internal PhotoStore PhotoStore =>",
            hostSource,
            StringComparison.Ordinal);
    }

    [Fact]
    public void SharedSettingsWindowDoesNotRetainMainViewModel()
    {
        Type[] fieldTypes = typeof(SettingsWindow)
            .GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            .Select(field => field.FieldType)
            .ToArray();

        Assert.DoesNotContain(typeof(MainViewModel), fieldTypes);
    }

    [Fact]
    public void StorageResolverUsesConfiguredPriorityAndDoesNotFallBackInStrictMode()
    {
        string directory = CreateTempDirectory();
        try
        {
            string first = Path.Combine(directory, "first");
            string second = Path.Combine(directory, "second");
            var config = new AppConfig
            {
                StorageLocations =
                [
                    new StorageLocation { Path = second, Priority = 2 },
                    new StorageLocation { Path = first, Priority = 1 }
                ]
            };

            Assert.Equal(Path.GetFullPath(first), StorageLocationResolver.Resolve(config, allowDefaultFallback: false));

            config.StorageLocations = [];
            IOException exception = Assert.Throws<IOException>(
                () => StorageLocationResolver.Resolve(config, allowDefaultFallback: false));
            Assert.Contains("未配置录像存储位置", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void MobileBackupStatus_HidesUnpairedDevicesFromCurrentList()
    {
        IReadOnlyList<PrintWorkstationWindow.MobileBackupStatusItem> statuses =
            PrintWorkstationWindow.BuildMobileBackupStatuses(
                [
                    new MobileBackupDailyCount("phone-1", "安卓1", 3),
                    new MobileBackupDailyCount("phone-2", "安卓2", 2)
                ],
                [],
                "host-1",
                removedDeviceIds: new HashSet<string>(
                    ["phone-1"],
                    StringComparer.OrdinalIgnoreCase));

        PrintWorkstationWindow.MobileBackupStatusItem item = Assert.Single(statuses);
        Assert.Equal("phone-2", item.DeviceId);
    }

    [Fact]
    public async Task HostStartsLocalPlaybackMobileBackupAndLocalOrderReceiver()
    {
        string directory = CreateTempDirectory();
        int port = GetFreeTcpPort();
        var config = new AppConfig
        {
            WebServerPort = port,
            WebAccessKey = AccessKey,
            MobileBackupComputerId = Guid.NewGuid().ToString(),
            StorageLocations = [new StorageLocation { Path = Path.Combine(directory, "recordings"), Priority = 1 }]
        };

        try
        {
            using var host = new NoCameraWorkstationHost(
                config,
                Path.Combine(directory, "videos.db"),
                Path.Combine(directory, "state"));

            await host.StartAsync(
                requestLanAccess: false,
                cancellationToken: TestContext.Current.CancellationToken);

            Assert.True(host.IsRunning);
            Assert.NotNull(host.Database);
            Assert.StartsWith($"http://127.0.0.1:{port}", host.LocalPlaybackUrl, StringComparison.Ordinal);
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            using HttpResponseMessage response = await client.GetAsync(
                "/api/node-info",
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains(
                "mobile-backup",
                await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken),
                StringComparison.Ordinal);

            WorkstationNetwork.TestOrderSendResult order =
                await WorkstationNetwork.SendTestOrderAsync(
                    $"127.0.0.1:{port}",
                    TestContext.Current.CancellationToken);
            Assert.True(order.Sent, order.ErrorMessage);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task HostMediaLibraryIncludesStandaloneAndRecordingPhotos()
    {
        string directory = CreateTempDirectory();
        int port = GetFreeTcpPort();
        string databasePath = Path.Combine(directory, "videos.db");
        string recordings = Path.Combine(directory, "recordings");
        Directory.CreateDirectory(recordings);
        string videoPath = Path.Combine(recordings, "MAN_PHOTO_TEST_Ship.mp4");
        File.WriteAllBytes(videoPath, [0x00]);
        long recordingId;
        using (var database = new VideoDatabase(databasePath))
        {
            recordingId = database.InsertVideoRecord(
                "MAN_PHOTO_TEST",
                "发货",
                "h265",
                "libx265",
                videoPath,
                DateTime.Now.AddMinutes(-1));
            database.UpdateVideoRecordOnStop(
                recordingId,
                DateTime.Now,
                10,
                1,
                "手动");
        }

        var photoStore = new PhotoStore(databasePath);
        string linkedPhoto1 = Path.Combine(recordings, "Photo_MAN_PHOTO_TEST_01_Ship.jpg");
        string linkedPhoto2 = Path.Combine(recordings, "Photo_MAN_PHOTO_TEST_02_Ship.jpg");
        string standalonePhoto = Path.Combine(recordings, "Photo_STANDALONE_01_Ship.jpg");
        File.WriteAllBytes(linkedPhoto1, [0xFF, 0xD8, 0xFF, 0xD9]);
        File.WriteAllBytes(linkedPhoto2, [0xFF, 0xD8, 0xFF, 0xD9]);
        File.WriteAllBytes(standalonePhoto, [0xFF, 0xD8, 0xFF, 0xD9]);
        photoStore.Add(
            "MAN_PHOTO_TEST",
            "发货",
            linkedPhoto1,
            "device-1",
            "电脑2",
            1920,
            1080,
            4,
            DateTimeOffset.Now.AddMinutes(-2),
            recordingRecordId: recordingId);
        photoStore.Add(
            "MAN_PHOTO_TEST",
            "发货",
            linkedPhoto2,
            "device-1",
            "电脑2",
            1920,
            1080,
            4,
            DateTimeOffset.Now.AddMinutes(-1),
            recordingRecordId: recordingId);
        photoStore.Add(
            "STANDALONE",
            "发货",
            standalonePhoto,
            "device-1",
            "电脑2",
            1280,
            720,
            4,
            DateTimeOffset.Now);

        var config = new AppConfig
        {
            WebServerPort = port,
            WebAccessKey = AccessKey,
            MobileBackupComputerId = Guid.NewGuid().ToString(),
            StorageLocations = [new StorageLocation { Path = recordings, Priority = 1 }]
        };

        try
        {
            using var host = new NoCameraWorkstationHost(
                config,
                databasePath,
                Path.Combine(directory, "state"));
            await host.StartAsync(
                requestLanAccess: false,
                cancellationToken: TestContext.Current.CancellationToken);

            using var client = new HttpClient
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}")
            };
            using HttpResponseMessage response = await client.GetAsync(
                $"/api/media?page=1&size=20&key={AccessKey}",
                TestContext.Current.CancellationToken);
            using JsonDocument payload = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(2, payload.RootElement.GetProperty("total").GetInt32());
            Assert.Equal(1, payload.RootElement.GetProperty("videoTotal").GetInt32());
            Assert.Equal(1, payload.RootElement.GetProperty("photoTotal").GetInt32());
            JsonElement[] items = payload.RootElement
                .GetProperty("data")
                .EnumerateArray()
                .Select(item => item.Clone())
                .ToArray();
            JsonElement video = Assert.Single(
                items,
                item => item.GetProperty("mediaType").GetString() == "video");
            JsonElement photo = Assert.Single(
                items,
                item => item.GetProperty("mediaType").GetString() == "photo");
            Assert.Equal(recordingId, video.GetProperty("id").GetInt64());
            Assert.Equal(2, video.GetProperty("photoCount").GetInt32());
            Assert.Equal("STANDALONE", photo.GetProperty("orderId").GetString());

            using HttpResponseMessage videoResponse =
                await client.GetAsync(
                    $"/api/media?page=1&size=20&mediaType=video&key={AccessKey}",
                    TestContext.Current.CancellationToken);
            using JsonDocument videoPayload = JsonDocument.Parse(
                await videoResponse.Content.ReadAsStringAsync(
                    TestContext.Current.CancellationToken));
            Assert.Equal(1, videoPayload.RootElement.GetProperty("total").GetInt32());
            Assert.Equal(1, videoPayload.RootElement.GetProperty("videoTotal").GetInt32());
            Assert.Equal(0, videoPayload.RootElement.GetProperty("photoTotal").GetInt32());
            Assert.Equal(
                "video",
                Assert.Single(
                    videoPayload.RootElement.GetProperty("data").EnumerateArray())
                    .GetProperty("mediaType").GetString());

            using HttpResponseMessage photoResponse =
                await client.GetAsync(
                    $"/api/media?page=1&size=20&mediaType=photo&key={AccessKey}",
                    TestContext.Current.CancellationToken);
            using JsonDocument photoPayload = JsonDocument.Parse(
                await photoResponse.Content.ReadAsStringAsync(
                    TestContext.Current.CancellationToken));
            Assert.Equal(1, photoPayload.RootElement.GetProperty("total").GetInt32());
            Assert.Equal(0, photoPayload.RootElement.GetProperty("videoTotal").GetInt32());
            Assert.Equal(1, photoPayload.RootElement.GetProperty("photoTotal").GetInt32());
            Assert.Equal(
                "photo",
                Assert.Single(
                    photoPayload.RootElement.GetProperty("data").EnumerateArray())
                    .GetProperty("mediaType").GetString());
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task HostStartupRecoversInterruptedRecordingDelete()
    {
        string directory = CreateTempDirectory();
        int port = GetFreeTcpPort();
        string recordings = Path.Combine(directory, "recordings");
        Directory.CreateDirectory(recordings);
        string filePath = Path.Combine(recordings, "pending.mp4");
        string pendingPath = RecordingDeleteStaging.GetPendingPath(filePath);
        File.WriteAllBytes(pendingPath, new byte[64]);
        string databasePath = Path.Combine(directory, "videos.db");
        using (var database = new VideoDatabase(databasePath))
        {
            DateTime start = DateTime.Now.AddMinutes(-2);
            long id = database.InsertVideoRecord(
                "单号恢复",
                "发货",
                "h264",
                "libx264",
                filePath,
                start);
            database.UpdateVideoRecordOnStop(id, start.AddMinutes(1), 10, 64, "手动");
        }

        var config = new AppConfig
        {
            WebServerPort = port,
            WebAccessKey = AccessKey,
            MobileBackupComputerId = Guid.NewGuid().ToString(),
            StorageLocations = [new StorageLocation { Path = recordings, Priority = 1 }]
        };

        try
        {
            using var host = new NoCameraWorkstationHost(
                config,
                databasePath,
                Path.Combine(directory, "state"));
            await host.StartAsync(
                requestLanAccess: false,
                cancellationToken: TestContext.Current.CancellationToken);

            Assert.True(File.Exists(filePath));
            Assert.False(File.Exists(pendingPath));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void SettingsOkDoesNotSetDialogResultAfterAsynchronousApply()
    {
        string source = ReadRepositoryFile(
            "src", "ExpressPackingMonitoring",
            "UI",
            "SettingsWindow.xaml.cs");
        int start = source.IndexOf("private async void BtnOk_Click", StringComparison.Ordinal);
        int end = source.IndexOf("private async void BtnApply_Click", start, StringComparison.Ordinal);
        string handler = source[start..end];

        Assert.Contains("if (IsLoaded)", handler, StringComparison.Ordinal);
        Assert.DoesNotContain("DialogResult", handler, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HostAlwaysExposesExtensionApi()
    {
        string directory = CreateTempDirectory();
        int port = GetFreeTcpPort();
        var config = new AppConfig
        {
            WebServerPort = port,
            WebAccessKey = AccessKey,
            NodeId = Guid.NewGuid().ToString("D"),
            NodeName = "备份主机",
            StorageLocations = [new StorageLocation { Path = Path.Combine(directory, "recordings"), Priority = 1 }]
        };

        try
        {
            using var host = new NoCameraWorkstationHost(
                config,
                Path.Combine(directory, "videos.db"),
                Path.Combine(directory, "state"));

            await host.StartAsync(
                requestLanAccess: false,
                cancellationToken: TestContext.Current.CancellationToken);

            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            using HttpResponseMessage response = await client.GetAsync(
                "/api/extensions/v1/capabilities",
                TestContext.Current.CancellationToken);
            using JsonDocument payload = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(payload.RootElement.GetProperty("extensionApiEnabled").GetBoolean());
            Assert.True(payload.RootElement.GetProperty("features").GetProperty("recordingSearch").GetBoolean());
            Assert.True(payload.RootElement.GetProperty("features").GetProperty("recordingDownload").GetBoolean());
            Assert.True(payload.RootElement.GetProperty("features").GetProperty("recordingDelivery").GetBoolean());
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task CorruptDatabaseIsReportedAndServiceDoesNotStart()
    {
        string directory = CreateTempDirectory();
        string databasePath = Path.Combine(directory, "videos.db");
        await File.WriteAllTextAsync(databasePath, "not a sqlite database", TestContext.Current.CancellationToken);
        var config = new AppConfig
        {
            WebServerPort = GetFreeTcpPort(),
            WebAccessKey = AccessKey,
            StorageLocations = [new StorageLocation { Path = Path.Combine(directory, "recordings"), Priority = 1 }]
        };

        try
        {
            using var host = new NoCameraWorkstationHost(config, databasePath, Path.Combine(directory, "state"));
            InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => host.StartAsync(
                    requestLanAccess: false,
                    cancellationToken: TestContext.Current.CancellationToken));

            Assert.False(host.IsRunning);
            Assert.Contains("录像数据库无法打开", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task OccupiedPortIsReportedAndServiceDoesNotStart()
    {
        string directory = CreateTempDirectory();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var config = new AppConfig
        {
            WebServerPort = port,
            WebAccessKey = AccessKey,
            StorageLocations = [new StorageLocation { Path = Path.Combine(directory, "recordings"), Priority = 1 }]
        };

        try
        {
            using var host = new NoCameraWorkstationHost(
                config,
                Path.Combine(directory, "videos.db"),
                Path.Combine(directory, "state"));
            InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => host.StartAsync(
                    requestLanAccess: false,
                    cancellationToken: TestContext.Current.CancellationToken));

            Assert.False(host.IsRunning);
            Assert.Contains("端口", exception.Message, StringComparison.Ordinal);
            Assert.Contains("占用", exception.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("缺少监听权限", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            listener.Stop();
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task RepairLanAccessRepairsPermissionsBeforeReportingStorageFailure()
    {
        string directory = CreateTempDirectory();
        bool permissionsRepaired = false;
        var config = new AppConfig
        {
            WebServerPort = GetFreeTcpPort(),
            WebAccessKey = AccessKey,
            StorageLocations = []
        };

        try
        {
            using var host = new NoCameraWorkstationHost(
                config,
                Path.Combine(directory, "videos.db"),
                Path.Combine(directory, "state"),
                _ => permissionsRepaired = true);

            bool repaired = await host.RepairLanAccessAsync(TestContext.Current.CancellationToken);

            Assert.True(permissionsRepaired);
            Assert.False(repaired);
            Assert.False(host.IsRunning);
            Assert.Contains("局域网权限已修复", host.ErrorMessage, StringComparison.Ordinal);
            Assert.Contains("录像存储不可用", host.ErrorMessage, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task RepairLanAccessFailureShowsActionableMessageWithoutTechnicalDetails()
    {
        var config = new AppConfig
        {
            WebServerPort = GetFreeTcpPort()
        };
        using var host = new NoCameraWorkstationHost(
            config,
            repairLanAccess: _ => throw new InvalidOperationException("netsh 退出码：1"));

        bool repaired = await host.RepairLanAccessAsync(TestContext.Current.CancellationToken);

        Assert.False(repaired);
        Assert.Contains("局域网修复未完成", host.ErrorMessage);
        Assert.Contains("导出反馈信息", host.ErrorMessage);
        Assert.DoesNotContain("netsh", host.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RepairLanAccessFailureShowsWindowsFirewallServiceRecoveryAction()
    {
        var config = new AppConfig
        {
            WebServerPort = GetFreeTcpPort()
        };
        using var host = new NoCameraWorkstationHost(
            config,
            repairLanAccess: _ => throw new WebServer.LanAccessSetupException(
                WebServer.LanAccessFailureKind.WindowsFirewallServiceUnavailable,
                "service stopped"));

        bool repaired = await host.RepairLanAccessAsync(TestContext.Current.CancellationToken);

        Assert.False(repaired);
        Assert.Contains("Windows Defender Firewall 服务未开启", host.ErrorMessage);
        Assert.Contains("Windows“服务”", host.ErrorMessage);
        Assert.Contains("然后重新修复", host.ErrorMessage);
        Assert.DoesNotContain("管理员授权窗口", host.ErrorMessage);
    }

    private static int GetFreeTcpPort() =>
        TestPortAllocator.GetFreeTcpPort();

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "ExpressPackingMonitoring.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDirectory(string path)
    {
        try { Directory.Delete(path, recursive: true); } catch { }
    }

    private static string ReadRepositoryFile(params string[] parts)
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory != null)
        {
            string path = Path.Combine([directory.FullName, .. parts]);
            if (File.Exists(path))
                return File.ReadAllText(path);
            directory = directory.Parent;
        }

        throw new FileNotFoundException(string.Join(Path.DirectorySeparatorChar, parts));
    }
}
