using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ExpressPackingMonitoring.Config;
using ExpressPackingMonitoring.Data;
using ExpressPackingMonitoring.Localization;
using ExpressPackingMonitoring.Services;
using ExpressPackingMonitoring.UI;
using ExpressPackingMonitoring.UI.Controls;
using ExpressPackingMonitoring.UpdateCore;
using Xunit;

namespace ExpressPackingMonitoring.Tests;

/// <summary>
/// 英文界面截图：默认跳过，设置 PACKINGPROOF_UI_SHOTS=1 时在测试进程里离屏渲染各窗口，
/// 产物写到 artifacts/ui-shots/en，供人工核对翻译和布局溢出。
/// </summary>
[Collection("WPF render tests")]
public sealed class UiScreenshotTests
{
    private static bool _localizationReady;
    private static readonly List<Window> Windows = [];

    private static bool Enabled =>
        Environment.GetEnvironmentVariable("PACKINGPROOF_UI_SHOTS") == "1";

    [Fact]
    public void CaptureEnglishScreens()
    {
        if (!Enabled) return;

        string language = Environment.GetEnvironmentVariable("PACKINGPROOF_UI_SHOTS_LANG") ?? AppLanguage.English;
        string folder = language.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            ? "zh"
            : language.StartsWith("ja", StringComparison.OrdinalIgnoreCase)
                ? "ja"
                : "en";
        string outputDirectory = Path.Combine(FindRepositoryRoot(), "artifacts", "ui-shots", folder);
        Directory.CreateDirectory(outputDirectory);

        RunOnStaThread(() =>
        {
            AppLanguage.Initialize(language);
            if (!_localizationReady)
            {
                WpfLocalization.EnableAutomaticWpfLocalization();
                _localizationReady = true;
            }

            try
            {
                try
                {
                    CaptureSettings(outputDirectory);
                }
                catch (Exception ex)
                {
                    File.WriteAllText(Path.Combine(outputDirectory, "settings.error.txt"), ex.ToString());
                }

                if (Environment.GetEnvironmentVariable("PACKINGPROOF_UI_SHOTS_STANDALONE") == "1")
                    CaptureStandalone(outputDirectory);
            }
            finally
            {
                // 截图结束自己收尾：先断掉 HwndSource，再关闭所有窗口。
                foreach (System.Windows.Interop.HwndSource source in Sources)
                    source.Dispose();
                Sources.Clear();

                // Close() 在测试进程里可能卡住消息循环；直接断开内容即可，
                // HwndSource 已经在上一步销毁，不会留下可见窗口。
                foreach (Window window in Windows)
                {
                    try { window.Content = null; }
                    catch { }
                }
                Windows.Clear();
            }
        });
    }

    [Fact]
    public void RecordingWindowBottomActionButtonsAreHitTestable()
    {
        RunOnStaThread(() =>
        {
            var window = CreateOffscreenRecordingWindow();
            try
            {
                foreach (string name in new[]
                         {
                             "ExtensionButton",
                             "PlaybackButton",
                             "SettingsButton"
                         })
                {
                    var button = Assert.IsType<Button>(window.FindName(name));
                    Assert.Equal(Visibility.Visible, button.Visibility);
                    Assert.True(button.ActualWidth > 0, $"{name} should have layout width");
                    Assert.True(button.ActualHeight > 0, $"{name} should have layout height");
                    Assert.True(button.IsEnabled, $"{name} should be enabled");
                    Assert.True(button.IsHitTestVisible, $"{name} should accept hit testing");
                    Point center = button.TranslatePoint(
                        new Point(
                            button.ActualWidth / 2,
                            button.ActualHeight / 2),
                        window);
                    var hit = window.InputHitTest(center) as DependencyObject;
                    bool belongsToButton = false;
                    for (DependencyObject? current = hit;
                         current != null;
                         current = VisualTreeHelper.GetParent(current))
                    {
                        if (ReferenceEquals(current, button))
                        {
                            belongsToButton = true;
                            break;
                        }
                    }
                    Assert.True(
                        belongsToButton,
                        $"{name} center should receive the pointer, actual hit={hit?.GetType().Name ?? "null"}");
                }
            }
            finally
            {
                window.Hide();
                window.Content = null;
            }
        });
    }

    [Fact]
    public void RecordingWindowEnglishExtensionButtonFitsLocalizedText()
    {
        RunOnStaThread(() =>
        {
            string previousLanguage = AppLanguage.Current;
            try
            {
                AppLanguage.Initialize(AppLanguage.English);
                var window = CreateOffscreenRecordingWindow();
                try
                {
                    var button = Assert.IsType<Button>(
                        window.FindName("ExtensionButton"));
                    var text = Assert.IsType<TextBlock>(
                        window.FindName("ExtensionButtonText"));

                    Assert.Equal(AppLanguage.Get("扩展"), text.Text);
                    Assert.True(
                        text.ActualWidth + 0.5 >= text.DesiredSize.Width,
                        $"Extension text is clipped: actual={text.ActualWidth:F1}, desired={text.DesiredSize.Width:F1}");
                    Assert.True(
                        button.ActualWidth >= 128,
                        $"Extension button is too narrow: {button.ActualWidth:F1}");
                }
                finally
                {
                    window.Hide();
                    window.Content = null;
                }
            }
            finally
            {
                AppLanguage.Initialize(previousLanguage);
            }
        });
    }

    [Fact]
    public void RecordingWindowExtensionButtonPointerReleaseOpensExtensionMarket()
    {
        RunOnStaThread(() =>
        {
            var window = CreateOffscreenRecordingWindow();
            bool opened = false;
            var timer = new DispatcherTimer(DispatcherPriority.Normal, window.Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(10)
            };
            timer.Tick += (_, _) =>
            {
                ExtensionMarketWindow? marketWindow = Application.Current.Windows
                    .OfType<ExtensionMarketWindow>()
                    .FirstOrDefault();
                if (marketWindow == null)
                    return;

                opened = true;
                timer.Stop();
                marketWindow.Close();
            };

            try
            {
                var button = Assert.IsType<Button>(window.FindName("ExtensionButton"));
                timer.Start();
                button.RaiseEvent(new MouseButtonEventArgs(
                    Mouse.PrimaryDevice,
                    Environment.TickCount,
                    MouseButton.Left)
                {
                    RoutedEvent = UIElement.PreviewMouseLeftButtonUpEvent
                });
                timer.Stop();
                Assert.True(opened, "Extension button pointer release should open ExtensionMarketWindow");
            }
            finally
            {
                timer.Stop();
                window.Hide();
                window.Content = null;
            }
        });
    }

    [Fact]
    public void RecordingWindowSettingsActionOpensSettingsWindow()
    {
        RunOnStaThread(() =>
        {
            var window = CreateOffscreenRecordingWindow();
            var viewModel = Assert.IsType<ExpressPackingMonitoring.ViewModels.MainViewModel>(
                window.DataContext);
            MarkEncoderDetectionCompleteForTest(viewModel);

            try
            {
                var button = Assert.IsType<Button>(window.FindName("SettingsButton"));
                HashSet<SettingsWindow> existingSettings =
                    Application.Current.Windows.OfType<SettingsWindow>().ToHashSet();
                System.Reflection.MethodInfo? handler = typeof(MainWindow).GetMethod(
                    "BtnSettings_Click",
                    System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.NonPublic);
                Assert.NotNull(handler);
                handler.Invoke(window, [button, new RoutedEventArgs()]);
                SettingsWindow settingsWindow = Assert.Single(
                    Application.Current.Windows.OfType<SettingsWindow>(),
                    candidate => !existingSettings.Contains(candidate));
                settingsWindow.Close();
            }
            finally
            {
                window.Hide();
                window.Content = null;
            }
        });
    }

    [Fact]
    public void RecordingWindowPlaybackButtonPointerReleaseExecutesCommand()
    {
        RunOnStaThread(() =>
        {
            var window = CreateOffscreenRecordingWindow();
            try
            {
                var button = Assert.IsType<Button>(window.FindName("PlaybackButton"));
                int executionCount = 0;
                button.Command = new RecordingPointerTestCommand(() => executionCount++);
                RaiseSummaryActionPointerRelease(button);
                Assert.Equal(1, executionCount);
            }
            finally
            {
                window.Hide();
                window.Content = null;
            }
        });
    }

    private static void RaiseSummaryActionPointerRelease(Button button) =>
        button.RaiseEvent(new MouseButtonEventArgs(
            Mouse.PrimaryDevice,
            Environment.TickCount,
            MouseButton.Left)
        {
            RoutedEvent = Mouse.PreviewMouseUpEvent
        });

    private static void MarkEncoderDetectionCompleteForTest(
        ExpressPackingMonitoring.ViewModels.MainViewModel viewModel)
    {
        var field = typeof(ExpressPackingMonitoring.ViewModels.MainViewModel).GetField(
            "_isEncoderDetectRunning",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(viewModel, false);
    }

    private sealed class RecordingPointerTestCommand(Action execute) : ICommand
    {
        public event EventHandler? CanExecuteChanged
        {
            add { }
            remove { }
        }

        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter) => execute();
    }

    private static MainWindow CreateOffscreenRecordingWindow()
    {
        var window = new MainWindow(enableCloseBehaviorPrompt: false)
        {
            Width = 1350,
            Height = 850,
            Left = -20000,
            Top = -20000,
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            WindowState = WindowState.Normal
        };
        if (window.DataContext is ExpressPackingMonitoring.ViewModels.MainViewModel viewModel)
        {
            viewModel.CapabilityOverride = SettingsCapabilities.ForPreset(
                DeploymentPresets.RecordingWorkstation);
        }
        Windows.Add(window);
        AttachToSource(window);
        window.Show();
        window.UpdateLayout();
        return window;
    }

    private static void CaptureSettings(string outputDirectory)
    {
        // 先构造一次但不挂 HwndSource：WPF 在测试宿主里需要先完成一次窗口初始化，
        // 后续截图窗口才能稳定解析应用级资源。
        _ = CreateSettingsWindow(out _, out _);
        var window = CreateSettingsWindow(out _, out TabControl? tabs);
        if (tabs == null)
            return;

        CaptureSettingsTabs(
            outputDirectory,
            "settings",
            window,
            tabs);
        CaptureRecognitionDistanceScreenshot(outputDirectory);
        CaptureSettingsWithoutRepository(outputDirectory);
        try
        {
            CaptureSettingsTtsPreview(outputDirectory);
        }
        catch (Exception ex)
        {
            File.WriteAllText(
                Path.Combine(outputDirectory, "settings-tts-preview.error.txt"),
                ex.ToString());
        }
        try
        {
            CaptureSettingsStorageCache(outputDirectory);
        }
        catch (Exception ex)
        {
            File.WriteAllText(
                Path.Combine(outputDirectory, "settings-workstation-storage-cache.error.txt"),
                ex.ToString());
        }

        var workstationWindow = CreateSettingsWindow(
            out _,
            out TabControl? workstationTabs,
            DeploymentPresets.RecordingWorkstation);
        if (workstationTabs != null)
        {
            CaptureSettingsTabs(
                outputDirectory,
                "settings-workstation",
                workstationWindow,
                workstationTabs);
        }

        var localWindow = CreateSettingsWindow(
            out _,
            out TabControl? localTabs,
            DeploymentPresets.RecordingHost,
            CreateLocalCaptureSettingsCapabilities(),
            [DeploymentPresets.RecordingHost]);
        if (localTabs == null)
            return;
        CaptureSettingsTabs(
            outputDirectory,
            "settings-local-capture",
            localWindow,
            localTabs);
    }

    private static void CaptureSettingsWithoutRepository(string outputDirectory)
    {
        var window = CreateSettingsWindow(out _, out TabControl? tabs);
        if (tabs == null)
            return;

        AttachToSource(window);
        TabItem? aboutTab = tabs.Items.OfType<TabItem>()
            .LastOrDefault(item => item.Visibility == Visibility.Visible);
        if (aboutTab == null)
            return;

        tabs.SelectedItem = aboutTab;
        Pump(window);
        if (window.FindName("RepositorySettingsRow") is FrameworkElement repositoryRow)
            repositoryRow.Visibility = Visibility.Collapsed;
        Pump(window);
        Save(
            window,
            Path.Combine(outputDirectory, "settings-about-without-repository.png"));
    }

    private static void CaptureRecognitionDistanceScreenshot(string outputDirectory)
    {
        var window = CreateSettingsWindow(out _, out TabControl? tabs);
        if (tabs == null)
            return;

        TabItem? scanningTab = tabs.Items.OfType<TabItem>()
            .FirstOrDefault(item => string.Equals(
                item.Header?.ToString(),
                "扫码与识别",
                StringComparison.Ordinal));
        if (scanningTab == null)
            throw new InvalidOperationException("找不到扫码与识别设置页");

        tabs.SelectedItem = scanningTab;
        AttachToSource(window);
        var slider = Assert.IsType<Slider>(
            window.FindName("CameraBarcodeRecognitionPercentSlider"));
        slider.BringIntoView();
        Pump(window);
        Assert.Equal(AppLanguage.Get("标准"), slider.ToolTip);

        slider.Value = slider.Maximum;
        Pump(window);
        Assert.Equal(AppLanguage.Get("远距离"), slider.ToolTip);
        Save(
            window,
            Path.Combine(outputDirectory, "settings-recognition-distance-far.png"));
    }

    private static void CaptureSettingsTabs(
        string outputDirectory,
        string prefix,
        Window window,
        TabControl tabs)
    {
        AttachToSource(window);
        TabItem[] visibleTabs = tabs.Items.OfType<TabItem>()
            .Where(item => item.Visibility == Visibility.Visible)
            .ToArray();
        for (int index = 0; index < visibleTabs.Length; index++)
        {
            try
            {
                tabs.SelectedItem = visibleTabs[index];
                Pump(window);
                Save(window, Path.Combine(outputDirectory, $"{prefix}-{index:00}.png"));
                ScrollViewer? scroller = FindScrollableContent(window);
                if (scroller is { ScrollableHeight: > 0 })
                {
                    scroller.ScrollToEnd();
                    Pump(window);
                    Save(window, Path.Combine(outputDirectory, $"{prefix}-{index:00}-bottom.png"));
                }
            }
            catch (Exception ex)
            {
                File.WriteAllText(
                    Path.Combine(outputDirectory, $"{prefix}-{index:00}.error.txt"),
                    ex.ToString());
            }
        }
    }

    private static SettingsWindow CreateSettingsWindow(
        out AppConfig config,
        out TabControl? tabs,
        string preset = DeploymentPresets.RecordingHost,
        SettingsCapabilities? capabilities = null,
        IReadOnlyList<string>? availablePresets = null,
        bool showAdvancedSettings = false)
    {
        string storagePath = Path.Combine(
            Path.GetTempPath(),
            "PackingProofVideos");
        Directory.CreateDirectory(storagePath);
        config = new AppConfig
        {
            DeploymentPreset = preset,
            ShowAdvancedSettings = showAdvancedSettings,
            StorageLocations =
            [
                new StorageLocation { Path = storagePath, Priority = 0 }
            ]
        };
        AppConfig.NormalizeAfterLoad(config);

        var context = new SettingsContext
        {
            Capabilities = capabilities
                ?? SettingsCapabilities.ForPreset(config.DeploymentPreset),
            AvailablePurposes = (availablePresets
                    ?? ProductCapabilityRuntime.AvailableRoles()
                        .Select(role => role.DeploymentPreset)
                        .ToArray())
                .Select(value => new DeploymentPurposeOption(
                    value,
                    DeploymentPresets.GetDisplayName(value)))
                .ToArray(),
            ApplyAsync = _ => Task.FromResult(true)
        };

        var window = new SettingsWindow(context, config, 12d, "12%");
        Windows.Add(window);
        tabs = window.FindName("SettingsTabControl") as TabControl;
        return window;
    }

    private static void CaptureSettingsTtsPreview(string outputDirectory)
    {
        var window = CreateSettingsWindow(
            out _,
            out TabControl? tabs,
            showAdvancedSettings: true);
        if (tabs == null)
            return;

        TabItem? soundTab = tabs.Items.OfType<TabItem>()
            .FirstOrDefault(item => string.Equals(
                item.Header?.ToString(),
                "声音与播报",
                StringComparison.Ordinal));
        if (soundTab == null)
            throw new InvalidOperationException("找不到声音与播报设置页");

        tabs.SelectedItem = soundTab;
        AttachToSource(window);
        var preview = Assert.IsType<TextBox>(window.FindName("TtsPreviewTextBox"));
        Assert.Equal(
            AppLanguage.Get("这是一段语音播报测试"),
            preview.Text);
        preview.BringIntoView();
        Pump(window);
        Save(window, Path.Combine(outputDirectory, "settings-tts-preview.png"));
    }

    private static void CaptureSettingsStorageCache(string outputDirectory)
    {
        var window = CreateSettingsWindow(
            out _,
            out TabControl? tabs,
            DeploymentPresets.RecordingWorkstation);
        if (tabs == null)
            return;

        TabItem? storageTab = tabs.Items.OfType<TabItem>()
            .FirstOrDefault(item => string.Equals(
                item.Header?.ToString(),
                "存储与备份",
                StringComparison.Ordinal));
        if (storageTab == null)
            throw new InvalidOperationException("找不到存储与备份设置页");

        tabs.SelectedItem = storageTab;
        AttachToSource(window);
        var usageText = Assert.IsType<TextBlock>(
            window.FindName("RecordingCacheUsageText"));
        string expectedPrefix = AppLanguage.Get("已缓存");
        for (int attempt = 0;
             attempt < 30
             && !usageText.Text.StartsWith(
                 expectedPrefix,
                 StringComparison.Ordinal);
             attempt++)
        {
            PumpAnimations(window, TimeSpan.FromMilliseconds(100));
        }

        Assert.StartsWith(expectedPrefix, usageText.Text, StringComparison.Ordinal);
        usageText.BringIntoView();
        Pump(window);
        Save(
            window,
            Path.Combine(outputDirectory, "settings-workstation-storage-cache.png"));
    }

    private static SettingsCapabilities CreateLocalCaptureSettingsCapabilities()
    {
        ProductFeatures features = CreateLocalCaptureFeatures();
        EffectiveProductCapabilities effective = EffectiveProductCapabilities.Compose(
            features,
            ProductRoleCapabilityMapper.Get(
                ProductRoleCapabilityMapper.RecordingHost),
            RuntimeEnvironment.FullyAvailable,
            new ProductCapabilityIdentity("local-capture", 1, new string('0', 64)));
        return SettingsCapabilities.FromEffective(
            effective,
            canChoosePurpose: false);
    }

    private static ProductFeatures CreateLocalCaptureFeatures() =>
        new(
            VideoRecording: true,
            PhotoCapture: false,
            MediaLibrary: true,
            RemoteMediaAccess: false,
            LanCollaboration: false,
            ComputerBackupReceive: false,
            MobileBackupReceive: false,
            MobileApp: false,
            NasArchive: false,
            Clip: false,
            Compress: false,
            ExtensionApi: false,
            ExtensionMarket: false,
            Userscript: false,
            OrderReceiver: false,
            Tts: false,
            Inputs: new InputFeatures(true, true, true, true, true));

    private static SettingsCapabilities CreateRecordingPhotoSettingsCapabilities()
    {
        ProductFeatures features = BrandMetadata.ProductFeatures with
        {
            PhotoCapture = true
        };
        EffectiveProductCapabilities effective = EffectiveProductCapabilities.Compose(
            features,
            ProductRoleCapabilityMapper.Get(
                ProductRoleCapabilityMapper.RecordingHost),
            RuntimeEnvironment.FullyAvailable,
            new ProductCapabilityIdentity(
                "recording-photo",
                1,
                new string('0', 64)));
        return SettingsCapabilities.FromEffective(
            effective,
            canChoosePurpose: true);
    }

    private static void CaptureStandalone(string outputDirectory)
    {
        CaptureRecordingUploadPausedCard(outputDirectory);
        CapturePurposeSwitchWaitingButton(outputDirectory);
        CaptureRecentRecordingActions(outputDirectory);
        CaptureFloatingPreviewLocalizedModeNotice(outputDirectory);
        CaptureTransferManagement(outputDirectory);
        CaptureViewerHostSelection(outputDirectory);
        CaptureViewerHostBindingFooter(outputDirectory);
        CaptureNoCameraWorkstation(outputDirectory);
        TryCapture("statistics", outputDirectory, () => new StatisticsWindow(new VideoDatabase(":memory:")));
        TryCapture(
            "main-window-full",
            outputDirectory,
            () =>
            {
                var window = new MainWindow(enableCloseBehaviorPrompt: false);
                if (window.DataContext is ExpressPackingMonitoring.ViewModels.MainViewModel viewModel)
                    viewModel.SetPhotoCaptureButtonVisibility(false);
                return window;
            });
        TryCapture(
            "main-window-recording-workstation",
            outputDirectory,
            () =>
            {
                var window = new MainWindow(enableCloseBehaviorPrompt: false);
                if (window.DataContext is ExpressPackingMonitoring.ViewModels.MainViewModel viewModel)
                {
                    viewModel.CapabilityOverride = SettingsCapabilities.ForPreset(
                        DeploymentPresets.RecordingWorkstation);
                    viewModel.FilteredLogs.Add(new ScanRecord(
                        "7902302208052379023022080523",
                        "6s",
                        "16:01:37",
                        "发货",
                        videoRecordId: 1,
                        generatedName: "MAN_20261123_160137",
                        saveStatusText: "已保存"));
                }
                return window;
            });
        TryCapture(
            "main-window-recording-photo",
            outputDirectory,
            () =>
            {
                var window = new MainWindow(enableCloseBehaviorPrompt: false);
                if (window.DataContext is ExpressPackingMonitoring.ViewModels.MainViewModel viewModel)
                {
                    viewModel.CapabilityOverride = CreateRecordingPhotoSettingsCapabilities();
                    viewModel.SetPhotoCaptureButtonVisibility(true);
                    viewModel.FilteredLogs.Add(new ScanRecord(
                        "7902302208052379023022080523",
                        "6s",
                        "16:01:37",
                        "发货",
                        videoRecordId: 1,
                        generatedName: "MAN_20261123_160137",
                        saveStatusText: "已保存"));
                }
                return window;
            });
        TryCapture(
            "main-window-recording-photo-compact",
            outputDirectory,
            () =>
            {
                var window = new MainWindow(enableCloseBehaviorPrompt: false)
                {
                    WindowState = WindowState.Normal,
                    Width = 960,
                    Height = 760
                };
                if (window.DataContext is ExpressPackingMonitoring.ViewModels.MainViewModel viewModel)
                {
                    viewModel.CapabilityOverride = CreateRecordingPhotoSettingsCapabilities();
                    viewModel.SetPhotoCaptureButtonVisibility(true);
                    viewModel.FilteredLogs.Add(new ScanRecord(
                        "7902302208052379023022080523",
                        "6s",
                        "16:01:37",
                        "发货",
                        videoRecordId: 1,
                        generatedName: "MAN_20261123_160137",
                        saveStatusText: "已保存"));
                }
                return window;
            });
        TryCapture(
            "main-window-recording-active",
            outputDirectory,
            () =>
            {
                var window = new MainWindow(enableCloseBehaviorPrompt: false);
                if (window.DataContext is ExpressPackingMonitoring.ViewModels.MainViewModel viewModel)
                {
                    viewModel.CapabilityOverride = CreateRecordingPhotoSettingsCapabilities();
                    viewModel.SetPhotoCaptureButtonVisibility(true);
                    viewModel.FilteredLogs.Add(new ScanRecord(
                        "MAN_20261123_224919",
                        "8s",
                        "22:49:19",
                        "发货",
                        isActive: true,
                        generatedName: "MAN_20261123_224919"));
                }
                return window;
            });
        TryCapture(
            "diagnostic-export-confirm",
            outputDirectory,
            () => new ConfirmDialog(
                AppLanguage.Format(
                    "导出诊断日志确认",
                    "PackingProof@outlook.com"),
                AppLanguage.Get("导出诊断日志"),
                AppLanguage.Get("开始打包"),
                AppLanguage.Get("取消"),
                isDangerous: false,
                showCancelButton: true,
                severity: AppDialogSeverity.Warning));
        TryCapture(
            "diagnostic-export-success",
            outputDirectory,
            () => new ConfirmDialog(
                DiagnosticExportText.BuildMessage(
                    @"C:\Temp\PackingProof_Feedback_20261123-225118.zip",
                    2 * 1024 * 1024,
                    "PackingProof@outlook.com",
                    []),
                AppLanguage.Get("导出诊断日志"),
                AppLanguage.Get("复制邮箱地址"),
                AppLanguage.Get("关闭"),
                isDangerous: false,
                showCancelButton: true,
                severity: AppDialogSeverity.Information));
        TryCapture(
            "main-window-local-capture",
            outputDirectory,
            () =>
            {
                var window = new MainWindow(enableCloseBehaviorPrompt: false);
                if (window.DataContext is ExpressPackingMonitoring.ViewModels.MainViewModel viewModel)
                    viewModel.CapabilityOverride = CreateLocalCaptureSettingsCapabilities();
                return window;
            });
        TryCapture("workstation-selection", outputDirectory, () => new WorkstationSelectionWindow());
        TryCapture(
            "workstation-selection-local-capture",
            outputDirectory,
            () => new WorkstationSelectionWindow(
                currentPreset: null,
                confirmCurrentPreset: false,
                hostUnavailable: false,
                availableRoles:
                [
                    ProductRoleCapabilityMapper.Get(
                        ProductRoleCapabilityMapper.RecordingHost)
                ],
                productFeatures: CreateLocalCaptureFeatures()));
        TryCapture(
            "manual-host-connection",
            outputDirectory,
            () => new ManualHostConnectionWindow(requiresCompleteLink: false));
        TryCapture(
            "close-behavior",
            outputDirectory,
            () => new CloseBehaviorDialog());
        TryCapture(
            "camera-barcode-upgrade",
            outputDirectory,
            () => new CameraBarcodeUpgradeDialog());
        TryCapture(
            "mobile-connection",
            outputDirectory,
            () => new MobileConnectionWindow(
                "http://192.168.1.250:5280/?key=1a8cb7fe",
                accessProtected: true));
        TryCapture(
            "playback",
            outputDirectory,
            () => new PlaybackWindow(
                Path.GetTempPath(),
                null,
                true,
                "本机",
                webClipUrlProvider: _ => Task.FromResult<string?>("http://127.0.0.1:5280/"))
            {
                Width = 1440,
                Height = 760
            });
        TryCapture(
            "playback-all-library",
            outputDirectory,
            () =>
            {
                string photoDbPath = Path.Combine(
                    Path.GetTempPath(),
                    "packingproof-photo-library-" + Guid.NewGuid().ToString("N") + ".db");
                var photoStore = new PhotoStore(photoDbPath);
                var window = new PlaybackWindow(
                    Path.GetTempPath(),
                    new VideoDatabase(":memory:"),
                    showDeletedVideos: true,
                    photoStore: photoStore)
                {
                    Width = 1440,
                    Height = 760
                };
                window.ApplyMixedLibraryPreviewForTest(
                new VideoItem
                {
                    DisplayName = "SF202611230003",
                    OrderId = "SF202611230003",
                    TrackingNumber = "SF202611230003",
                    Mode = "发货",
                    Duration = "2s",
                    FileSize = "0.2MB",
                    FileSizeBytes = 200_000,
                    SourceDisplay = "电脑2",
                    SourceDeviceId = "device-2",
                    StartTime = DateTime.Now.AddMinutes(-2),
                    FullPath = Path.Combine(Path.GetTempPath(), "SF202611230003.mp4")
                },
                [
                    new PhotoRecord(
                        1,
                        "SF202611230001",
                        "发货",
                        Path.Combine(Path.GetTempPath(), "SF202611230001.jpg"),
                        DateTimeOffset.Now.AddMinutes(-4),
                        "device-1",
                        "电脑1",
                        1920,
                        1080,
                        824_000,
                        false,
                        "",
                        "",
                        "Completed"),
                    new PhotoRecord(
                        2,
                        "SF202611230002",
                        "退货",
                        Path.Combine(Path.GetTempPath(), "SF202611230002.jpg"),
                        DateTimeOffset.Now.AddMinutes(-8),
                        "device-1",
                        "电脑1",
                        1920,
                        1080,
                        716_000,
                        false,
                        "",
                        "",
                        "Failed",
                        "NAS unavailable",
                        3)
                ],
                CreateScreenshotDialogPreview(640, 360));
                return window;
            });
        TryCapture(
            "playback-narrow",
            outputDirectory,
            () => new PlaybackWindow(
                Path.GetTempPath(),
                null,
                true,
                "本机",
                webClipUrlProvider: _ => Task.FromResult<string?>("http://127.0.0.1:5280/"))
            {
                Width = 920,
                Height = 700
            });
        TryCapture(
            "screenshot-dialog",
            outputDirectory,
            () => new PlaybackScreenshotDialog(CreateScreenshotDialogPreview(640, 360))
            {
                SizeToContent = SizeToContent.Manual,
                Height = 420
            });
        TryCapture(
            "screenshot-dialog-portrait",
            outputDirectory,
            () => new PlaybackScreenshotDialog(CreateScreenshotDialogPreview(360, 640))
            {
                SizeToContent = SizeToContent.Manual,
                Height = 420
            });
        TryCapture(
            "video-compression-dialog",
            outputDirectory,
            () =>
            {
                var dialog = new VideoCompressionDialog(
                    new VideoCompressionSource(
                        "SF1234567890",
                        "source.mp4",
                        Path.Combine(Path.GetTempPath(), "source.mp4"),
                        "h264",
                        95,
                        286L * VideoCompressionPolicy.Mebibyte));
                if (dialog.FindName("TargetSizeSlider") is Slider targetSize)
                    targetSize.Value = 143;
                return dialog;
            });
        TryCapture(
            "video-compression-dialog-small",
            outputDirectory,
            () =>
            {
                var dialog = new VideoCompressionDialog(
                    new VideoCompressionSource(
                        "SF1234567890",
                        "small.mp4",
                        Path.Combine(Path.GetTempPath(), "small.mp4"),
                        "h264",
                        7,
                        VideoCompressionPolicy.Mebibyte / 2));
                Assert.Equal(
                    Visibility.Visible,
                    Assert.IsType<Grid>(dialog.FindName("TargetSizeRow")).Visibility);
                return dialog;
            });
        TryCapture(
            "video-compression-dialog-busy",
            outputDirectory,
            () =>
            {
                var dialog = new VideoCompressionDialog(
                    new VideoCompressionSource(
                        "SF1234567890",
                        "source.mp4",
                        Path.Combine(Path.GetTempPath(), "source.mp4"),
                        "h264",
                        95,
                        286L * VideoCompressionPolicy.Mebibyte));
                InvokeDialogMethod(
                    dialog,
                    "ShowProgress",
                    Path.Combine(Path.GetTempPath(), "source-transcoded.mp4"),
                    143d);
                return dialog;
            });
        TryCapture(
            "video-compression-dialog-error",
            outputDirectory,
            () =>
            {
                var dialog = new VideoCompressionDialog(
                    new VideoCompressionSource(
                        "SF1234567890",
                        "source.mp4",
                        Path.Combine(Path.GetTempPath(), "source.mp4"),
                        "h264",
                        95,
                        286L * VideoCompressionPolicy.Mebibyte));
                InvokeDialogMethod(
                    dialog,
                    "ShowError",
                    AppLanguage.Get("导出失败，请稍后重试"));
                return dialog;
            });
        TryCapture(
            "video-compression-dialog-disabled",
            outputDirectory,
            () =>
            {
                var dialog = new VideoCompressionDialog(
                    new VideoCompressionSource(
                        "SF1234567890",
                        "source.mp4",
                        Path.Combine(Path.GetTempPath(), "source.mp4"),
                        "h264",
                        95,
                        286L * VideoCompressionPolicy.Mebibyte));
                Assert.IsType<Grid>(
                    dialog.FindName("ConfigurationPanel")).IsEnabled = false;
                Assert.IsType<Button>(
                    dialog.FindName("StartButton")).IsEnabled = false;
                return dialog;
            });
        // 扩展市场构造时会去拉远端目录，截图时容易被网络重试卡住，先跳过。
    }

    private static void InvokeDialogMethod(
        VideoCompressionDialog dialog,
        string methodName,
        params object[] arguments)
    {
        System.Reflection.MethodInfo method = typeof(VideoCompressionDialog).GetMethod(
            methodName,
            System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.NonPublic)
            ?? throw new MissingMethodException(
                typeof(VideoCompressionDialog).FullName,
                methodName);
        method.Invoke(dialog, arguments);
    }

    private static void CaptureViewerHostSelection(string outputDirectory)
    {
        TryCapture(
            "viewer-host-selected",
            outputDirectory,
            () =>
            {
                var window = new ViewerClientWindow(
                    new AppConfig
                    {
                        DeploymentPreset = DeploymentPresets.RecordingWorkstation
                    },
                    DeploymentPresets.RecordingWorkstation);
                var hosts = Assert.IsType<ListBox>(window.FindName("HostsList"));
                hosts.ItemsSource = new[]
                {
                    new PackingProofNodeInfo
                    {
                        NodeName = "Macmini",
                        Address = "http://192.168.31.26:5280"
                    }
                };
                hosts.SelectedIndex = 0;
                hosts.IsEnabled = false;
                Assert.IsType<Button>(window.FindName("BindSelectedButton")).IsEnabled = true;
                return window;
            });
    }

    private static void CaptureRecordingUploadPausedCard(string outputDirectory)
    {
        Window CreateWindow()
        {
            var card = new StatusCard
            {
                CardIcon = Application.Current?.TryFindResource("FluentDataIcon")
                    as Geometry,
                CardTitle = AppLanguage.Get("录像上传"),
                ShortStatusText = AppLanguage.Get("已暂停"),
                ShortStatusToolTip = AppLanguage.Get("已暂停"),
                DetailText = AppLanguage.Format(
                    "已暂停，{0} 个录像保存在本机",
                    16),
                IsAttention = true
            };
            return new Window
            {
                Width = 452,
                SizeToContent = SizeToContent.Height,
                Background = Application.Current?.TryFindResource(
                    "WindowBackground") as Brush ?? Brushes.White,
                Content = new Border
                {
                    Padding = new Thickness(16),
                    Child = card
                }
            };
        }

        TryCapture(
            "recording-upload-paused-card",
            outputDirectory,
            CreateWindow);
        ExpressPackingMonitoring.Themes.ThemeManager.ApplyTheme(
            ExpressPackingMonitoring.Themes.AppTheme.Dark);
        TryCapture(
            "recording-upload-paused-card-dark",
            outputDirectory,
            CreateWindow);
    }

    private static void CapturePurposeSwitchWaitingButton(string outputDirectory)
    {
        TryCapture(
            "purpose-switch-waiting-button",
            outputDirectory,
            () =>
            {
                var icon = new System.Windows.Shapes.Path
                {
                    Width = 14,
                    Height = 14,
                    Stretch = Stretch.Uniform,
                    Data = Application.Current?.TryFindResource(
                        "FluentArrowSwapIcon") as Geometry
                };
                icon.SetResourceReference(
                    System.Windows.Shapes.Shape.FillProperty,
                    "TextPrimary");
                var content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    IsHitTestVisible = false
                };
                content.Children.Add(icon);
                content.Children.Add(new TextBlock
                {
                    Text = AppLanguage.Get(
                        ModeTransitionPolicy.StatusResourceKey(
                            ["recording-upload"])),
                    Margin = new Thickness(5, 0, 0, 0),
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center
                });
                return new Window
                {
                    Width = 340,
                    SizeToContent = SizeToContent.Height,
                    Background = Application.Current?.TryFindResource(
                        "WindowBackground") as Brush ?? Brushes.White,
                    Content = new Border
                    {
                        Padding = new Thickness(16),
                        Background = Application.Current?.TryFindResource(
                            "WindowBackground") as Brush ?? Brushes.White,
                        Child = new Button
                        {
                            Height = 32,
                            Padding = new Thickness(9, 0, 9, 0),
                            Style = Application.Current?.TryFindResource(
                                "SecondaryButtonStyle") as Style,
                            Content = content
                        }
                    }
                };
            });
    }

    private static void CaptureViewerHostBindingFooter(string outputDirectory)
    {
        TryCapture(
            "viewer-host-binding-footer",
            outputDirectory,
            () =>
            {
                var window = new ViewerClientWindow(
                    new AppConfig
                    {
                        DeploymentPreset = DeploymentPresets.RecordingWorkstation
                    },
                    DeploymentPresets.RecordingWorkstation);
                Assert.IsType<Border>(window.FindName("HostSummaryBorder")).Visibility =
                    Visibility.Visible;
                Assert.IsType<Border>(window.FindName("DiscoveryPanel")).Visibility =
                    Visibility.Collapsed;
                Assert.IsType<WrapPanel>(window.FindName("BindingBoundActionsPanel")).Visibility =
                    Visibility.Visible;
                Assert.IsType<TextBlock>(window.FindName("HostNameText")).Text = "Macmini";
                Assert.IsType<TextBlock>(window.FindName("HostAddressText")).Text =
                    "http://192.168.31.26:5280";
                Assert.IsType<TextBlock>(window.FindName("OnlineStatusText")).Text = "在线";
                return window;
            });
    }

    private static void CaptureNoCameraWorkstation(string outputDirectory)
    {
        TryCapture(
            "no-camera-workstation",
            outputDirectory,
            () => new PrintWorkstationWindow(
                new AppConfig
                {
                    DeploymentPreset = DeploymentPresets.MobileBackupHost,
                    NodeId = "screenshot-host",
                    NodeName = "电脑2"
                },
                openPlaybackOnStartup: false,
                requestLanAccessOnStartup: false,
                enableCloseBehaviorPrompt: false));
    }

    private static void CaptureRecentRecordingActions(string outputDirectory)
    {
        var window = new MainWindow(enableCloseBehaviorPrompt: false);
        if (window.DataContext is not ExpressPackingMonitoring.ViewModels.MainViewModel viewModel)
            return;

        viewModel.CapabilityOverride = SettingsCapabilities.ForPreset(
            DeploymentPresets.RecordingWorkstation);
        var completedRecord = new ScanRecord(
            "7902302208052379023022080523",
            "6s",
            "16:01:37",
            "发货",
            videoRecordId: 1,
            generatedName: "MAN_20261123_160137",
            saveStatusText: "已保存");
        viewModel.FilteredLogs.Add(completedRecord);
        Windows.Add(window);
        AttachToSource(window);

        ListView? list = FindLogicalDescendants<ListView>(window)
            .FirstOrDefault(item => item.Items.Count > 0);
        if (list == null)
            throw new InvalidOperationException("找不到本机录制动态列表");
        list.UpdateLayout();
        var row = Assert.IsType<ListViewItem>(
            list.ItemContainerGenerator.ContainerFromIndex(0));
        FindNamedDescendant(row, "RecentRowActions").Visibility = Visibility.Visible;
        FindNamedDescendant(row, "SavedStatusPanel").Visibility = Visibility.Hidden;
        FindNamedDescendant(row, "BadgeBorder").Visibility = Visibility.Hidden;
        Pump(window);
        var itemBorder = Assert.IsType<Border>(
            FindNamedDescendant(row, "ItemBorder"));
        Assert.Equal(completedRecord.ClickActionDescription, itemBorder.ToolTip);
        var copyButton = Assert.IsType<Button>(
            FindNamedDescendant(row, "CopyRecentOrderButton"));
        Assert.Equal(34, copyButton.ActualWidth, 1);
        Assert.Equal(34, copyButton.ActualHeight, 1);
        Point copyOrigin = copyButton
            .TransformToAncestor(itemBorder)
            .Transform(new Point(0, 0));
        double topGap = copyOrigin.Y;
        double bottomGap = itemBorder.ActualHeight
            - copyOrigin.Y
            - copyButton.ActualHeight;
        double rightGap = itemBorder.ActualWidth
            - copyOrigin.X
            - copyButton.ActualWidth;
        double gapSpread = Math.Max(topGap, Math.Max(bottomGap, rightGap))
            - Math.Min(topGap, Math.Min(bottomGap, rightGap));
        Assert.True(
            gapSpread <= 1.1,
            $"复制按钮间距不一致：top={topGap:F1}, bottom={bottomGap:F1}, right={rightGap:F1}");
        Save(
            window,
            Path.Combine(outputDirectory, "main-window-recording-actions.png"));

        CaptureRecentRecordingMenu(
            window,
            outputDirectory,
            "main-window-recording-menu-active",
            new ScanRecord(
                "7902302208052379023022080523",
                "12s",
                "16:01:43",
                "发货",
                isActive: true,
                videoRecordId: 1,
                generatedName: "MAN_20261123_160137"));
        CaptureRecentRecordingMenu(
            window,
            outputDirectory,
            "main-window-recording-menu-completed",
            new ScanRecord(
                "7902302208052379023022080523",
                "6s",
                "16:01:37",
                "发货",
                videoRecordId: 1,
                generatedName: "MAN_20261123_160137",
                saveStatusText: "已保存"));

        viewModel.ShowToast(
            AppLanguage.Get("这条录像暂时无法播放"),
            ToastSeverity.Warning);
        PumpAnimations(window, TimeSpan.FromMilliseconds(160));
        Save(
            window,
            Path.Combine(
                outputDirectory,
                "main-window-recording-unavailable-toast.png"));
    }

    private static void CaptureRecentRecordingMenu(
        Window owner,
        string outputDirectory,
        string fileName,
        ScanRecord record)
    {
        var menu = Assert.IsType<ContextMenu>(
            owner.FindResource("RecentRecordingContextMenu"));
        var target = new Border { DataContext = record };
        menu.PlacementTarget = target;
        menu.DataContext = record;
        WpfLocalization.LocalizeTree(menu);
        menu.Measure(new Size(260, double.PositiveInfinity));
        menu.Arrange(new Rect(new Point(0, 0), menu.DesiredSize));
        menu.UpdateLayout();

        MenuItem[] items = menu.Items.OfType<MenuItem>().ToArray();
        Assert.Equal(2, items.Length);
        Assert.Equal("CopyRecentRecordingMenuItem", items[0].Name);
        Assert.Equal("PlayRecentRecordingMenuItem", items[1].Name);
        Assert.Equal(Visibility.Visible, items[0].Visibility);
        Assert.Equal(
            record.CanPlay ? Visibility.Visible : Visibility.Collapsed,
            items[1].Visibility);

        SaveElement(
            menu,
            Path.Combine(outputDirectory, $"{fileName}.png"));
    }

    private static void CaptureFloatingPreviewLocalizedModeNotice(string outputDirectory)
    {
        var viewModel = new ExpressPackingMonitoring.ViewModels.MainViewModel
        {
            IsFloatingPreviewActive = true
        };
        var window = new FloatingPreviewWindow(viewModel, () => { });
        Windows.Add(window);
        AttachToSource(window);

        viewModel.ShowToast("已切换为: 退货");
        PumpAnimations(window, TimeSpan.FromMilliseconds(120));

        var notice = Assert.IsType<TextBlock>(window.FindName("InlineNoticeText"));
        Assert.Equal(AppLanguage.Translate("已切换为: 退货"), notice.Text);
        Save(
            window,
            Path.Combine(outputDirectory, "floating-preview-mode-switch-en.png"));
    }

    private static IEnumerable<T> FindDescendants<T>(DependencyObject root)
        where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < count; index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, index);
            if (child is T match)
                yield return match;
            foreach (T descendant in FindDescendants<T>(child))
                yield return descendant;
        }
    }

    private static IEnumerable<T> FindLogicalDescendants<T>(DependencyObject root)
        where T : DependencyObject
    {
        foreach (object child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is not DependencyObject dependencyObject)
                continue;
            if (dependencyObject is T match)
                yield return match;
            foreach (T descendant in FindLogicalDescendants<T>(dependencyObject))
                yield return descendant;
        }
    }

    private static FrameworkElement FindNamedDescendant(
        DependencyObject root,
        string name) =>
        FindDescendants<FrameworkElement>(root)
            .FirstOrDefault(item => string.Equals(
                item.Name,
                name,
                StringComparison.Ordinal))
        ?? throw new InvalidOperationException($"找不到模板元素：{name}");

    private static void CaptureTransferManagement(string outputDirectory)
    {
        TryCapture(
            "transfer-host-compact",
            outputDirectory,
            () =>
            {
                var window = CreateTransferManagementWindow(
                    TransferManagementMode.HostDevices);
                var viewModel = (TransferManagementWindowViewModel)window.DataContext;
                DateTimeOffset now = DateTimeOffset.Now;
                viewModel.ApplySnapshotForPreview(new TransferManagementSnapshot(
                    HostConnectionState.Online,
                    38,
                    0,
                    2,
                    null,
                    null,
                    null,
                    null,
                    [],
                    0,
                    null,
                    [
                        new HostDeviceRow(
                            "phone-2",
                            "手机2",
                            false,
                            100,
                            now.AddMinutes(-2),
                            DeviceAttentionKind.Offline),
                        new HostDeviceRow(
                            "pc-1",
                            "电脑1",
                            false,
                            1,
                            now.AddMinutes(-4),
                            DeviceAttentionKind.Offline),
                        new HostDeviceRow(
                            "phone-1",
                            "手机1",
                            true,
                            10000,
                            now,
                            DeviceAttentionKind.None),
                        new HostDeviceRow(
                            "pc-2",
                            "电脑2",
                            true,
                            10,
                            now.AddMinutes(-2),
                            DeviceAttentionKind.None),
                        new HostDeviceRow(
                            "phone-3",
                            "手机3",
                            true,
                            100,
                            now.AddMinutes(-8),
                            DeviceAttentionKind.None),
                        new HostDeviceRow(
                            "phone-4",
                            "手机4",
                            true,
                            1,
                            now.AddMinutes(-15),
                            DeviceAttentionKind.None),
                        new HostDeviceRow(
                            "pc-3",
                            "电脑3",
                            true,
                            0,
                            now.AddHours(-1),
                            DeviceAttentionKind.None)
                    ]));
                return window;
            });

        TryCapture(
            "transfer-slave-compact",
            outputDirectory,
            () =>
            {
                var window = CreateTransferManagementWindow(
                    TransferManagementMode.RecordingTransfer,
                    isUploadPaused: () => false,
                    toggleUploadPause: () => Task.FromResult(true),
                    config: new AppConfig(),
                    canCheckForUpdates: true);
                var viewModel = (TransferManagementWindowViewModel)window.DataContext;
                DateTimeOffset now = DateTimeOffset.Now;
                viewModel.ApplySnapshotForPreview(new TransferManagementSnapshot(
                    HostConnectionState.StorageBlocked,
                    162,
                    50000,
                    2,
                    new TransferTaskRow(
                        1,
                        "AUTO_WEB_0142",
                        1264 * 1024 * 1024,
                        795 * 1024 * 1024,
                        ""),
                    null,
                    null,
                    null,
                    [
                        new TransferTaskRow(
                            2,
                            "AUTO_WEB_0138",
                            1264 * 1024 * 1024,
                            0,
                            "备份主机空间不足，上传已暂停"),
                        new TransferTaskRow(
                            3,
                            "AUTO_WEB_0131",
                            92 * 1024 * 1024,
                            0,
                            "备份主机连接中断，稍后自动继续")
                    ],
                    0,
                    now.AddSeconds(10),
                    []));
                return window;
            });

        TryCapture(
            "transfer-slave-paused",
            outputDirectory,
            () =>
            {
                var window = CreateTransferManagementWindow(
                    TransferManagementMode.RecordingTransfer,
                    isUploadPaused: () => true,
                    toggleUploadPause: () => Task.FromResult(true));
                var viewModel = (TransferManagementWindowViewModel)window.DataContext;
                viewModel.ApplySnapshotForPreview(new TransferManagementSnapshot(
                    HostConnectionState.PausedByUser,
                    0,
                    728,
                    0,
                    null,
                    new TransferTaskRow(
                        4,
                        "AUTO_WEB_0140",
                        624 * 1024 * 1024,
                        100 * 1024 * 1024,
                        ""),
                    null,
                    null,
                    [],
                    0,
                    null,
                    []));
                return window;
            });

        TryCapture(
            "transfer-slave-pending",
            outputDirectory,
            () =>
            {
                var window = CreateTransferManagementWindow(
                    TransferManagementMode.RecordingTransfer,
                    isUploadPaused: () => false,
                    toggleUploadPause: () => Task.FromResult(true),
                    config: new AppConfig(),
                    canCheckForUpdates: true);
                var viewModel = (TransferManagementWindowViewModel)window.DataContext;
                DateTimeOffset now = DateTimeOffset.Now;
                viewModel.ApplySnapshotForPreview(new TransferManagementSnapshot(
                    HostConnectionState.Online,
                    0,
                    707,
                    0,
                    null,
                    null,
                    new TransferTaskRow(
                        5,
                        "AUTO_WEB_0139",
                        384 * 1024 * 1024,
                        0,
                        ""),
                    now.AddSeconds(15),
                    [],
                    0,
                    null,
                    []));
                return window;
            });

        TryCapture(
            "transfer-slave-paused-queued",
            outputDirectory,
            () =>
            {
                var window = CreateTransferManagementWindow(
                    TransferManagementMode.RecordingTransfer,
                    isUploadPaused: () => true,
                    toggleUploadPause: () => Task.FromResult(true));
                var viewModel = (TransferManagementWindowViewModel)window.DataContext;
                viewModel.ApplySnapshotForPreview(new TransferManagementSnapshot(
                    HostConnectionState.PausedByUser,
                    219,
                    657,
                    0,
                    null,
                    null,
                    new TransferTaskRow(
                        6,
                        "AUTO_WEB_0137",
                        276 * 1024 * 1024,
                        0,
                        ""),
                    null,
                    [],
                    0,
                    null,
                    []));
                return window;
            });

        TryCapture(
            "transfer-slave-checking",
            outputDirectory,
            () =>
            {
                var window = CreateTransferManagementWindow(
                    TransferManagementMode.RecordingTransfer,
                    isUploadPaused: () => false,
                    toggleUploadPause: () => Task.FromResult(true),
                    config: new AppConfig(),
                    canCheckForUpdates: true);
                var viewModel = (TransferManagementWindowViewModel)window.DataContext;
                viewModel.ApplySnapshotForPreview(new TransferManagementSnapshot(
                    HostConnectionState.Unknown,
                    129,
                    599,
                    0,
                    null,
                    null,
                    new TransferTaskRow(
                        7,
                        "AUTO_WEB_0136",
                        414 * 1024 * 1024,
                        0,
                        ""),
                    null,
                    [],
                    0,
                    null,
                    []));
                return window;
            });

        TryCapture(
            "transfer-slave-client-update",
            outputDirectory,
            () =>
            {
                var window = CreateTransferManagementWindow(
                    TransferManagementMode.RecordingTransfer,
                    isUploadPaused: () => false,
                    toggleUploadPause: () => Task.FromResult(true),
                    config: new AppConfig(),
                    canCheckForUpdates: true);
                var viewModel = (TransferManagementWindowViewModel)window.DataContext;
                viewModel.ApplySnapshotForPreview(new TransferManagementSnapshot(
                    HostConnectionState.ClientUpdateRequired,
                    86,
                    24,
                    0,
                    null,
                    null,
                    new TransferTaskRow(
                        8,
                        "AUTO_WEB_0145",
                        328 * 1024 * 1024,
                        0,
                        ""),
                    null,
                    [],
                    0,
                    null,
                    []));
                return window;
            });

        TryCapture(
            "transfer-slave-host-update",
            outputDirectory,
            () =>
            {
                var window = CreateTransferManagementWindow(
                    TransferManagementMode.RecordingTransfer,
                    isUploadPaused: () => false,
                    toggleUploadPause: () => Task.FromResult(true),
                    config: new AppConfig(),
                    canCheckForUpdates: true);
                var viewModel = (TransferManagementWindowViewModel)window.DataContext;
                viewModel.ApplySnapshotForPreview(new TransferManagementSnapshot(
                    HostConnectionState.HostUpdateRequired,
                    86,
                    24,
                    0,
                    null,
                    null,
                    new TransferTaskRow(
                        9,
                        "AUTO_WEB_0146",
                        328 * 1024 * 1024,
                        0,
                        ""),
                    null,
                    [],
                    0,
                    null,
                    []));
                return window;
            });
    }

    private static TransferManagementWindow CreateTransferManagementWindow(
        TransferManagementMode mode,
        Func<bool>? isUploadPaused = null,
        Func<Task<bool>>? toggleUploadPause = null,
        AppConfig? config = null,
        bool canCheckForUpdates = false) =>
        new(new TransferManagementSnapshotService(
            mode,
            new AppConfig(),
            new VideoDatabase(":memory:"),
            webServer: null,
            queueStore: null,
            transferService: null),
            isUploadPaused,
            toggleUploadPause,
            config,
            canCheckForUpdates: canCheckForUpdates);

    private static BitmapSource CreateScreenshotDialogPreview(int width, int height)
    {
        var visual = new DrawingVisual();
        using (DrawingContext context = visual.RenderOpen())
        {
            var background = new LinearGradientBrush(
                Color.FromRgb(25, 36, 55),
                Color.FromRgb(51, 72, 103),
                new Point(0, 0),
                new Point(1, 1));
            context.DrawRectangle(background, null, new Rect(0, 0, width, height));
            context.DrawRectangle(
                new SolidColorBrush(Color.FromArgb(80, 255, 255, 255)),
                null,
                new Rect(width * 0.12, height * 0.16, width * 0.76, height * 0.68));
            context.DrawRectangle(
                new SolidColorBrush(Color.FromRgb(59, 130, 246)),
                null,
                new Rect(width * 0.18, height * 0.26, width * 0.30, 12));
            context.DrawRectangle(
                new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)),
                null,
                new Rect(width * 0.18, height * 0.36, width * 0.48, 8));
        }

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static void TryCapture(string name, string outputDirectory, Func<Window> factory)
    {
        Window? window = null;
        try
        {
            window = factory();
            Windows.Add(window);
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -20000;
            window.Top = -20000;
            ApplyContentHeight(window);
            if (window is VideoCompressionDialog)
            {
                window.ShowActivated = false;
                window.ShowInTaskbar = false;
                window.Show();
            }
            AttachToSource(window);
            if (window is TransferManagementWindow)
            {
                if (window.FindName("CurrentUploadProgress") is not SmoothProgressBar progress)
                {
                    throw new InvalidOperationException("找不到当前上传进度条");
                }
                if (window.DataContext is TransferManagementWindowViewModel
                    { UploadSlot.Progress: > 0 } viewModel)
                {
                    progress.ApplyTemplate();
                    progress.SetCurrentValue(
                        System.Windows.Controls.Primitives.RangeBase.ValueProperty,
                        viewModel.UploadSlot.Progress);
                    progress.UpdateLayout();
                    if (progress.Value <= 0)
                        throw new InvalidOperationException("当前上传进度条没有显示目标值");
                    if (progress.IsIndeterminate)
                        throw new InvalidOperationException("当前上传进度条错误地处于不确定状态");
                    if (progress.Style != Application.Current?.TryFindResource("RoundedSmoothProgressBar"))
                        throw new InvalidOperationException("当前上传进度条没有使用共享圆角样式");
                    if (progress.Template.FindName("PART_Track", progress)
                        is not FrameworkElement track
                        || track.ActualHeight < 5)
                    {
                        throw new InvalidOperationException("当前上传进度条共享模板没有正确布局");
                    }
                    if (progress.Template.FindName("PART_Indicator", progress)
                        is not FrameworkElement indicator
                        || indicator.ActualWidth <= 0
                        || indicator.ActualHeight < 5)
                    {
                        throw new InvalidOperationException("当前上传进度条没有渲染填充轨道");
                    }
                    if (indicator.Opacity <= 0)
                        throw new InvalidOperationException("当前上传进度条填充轨道透明");
                    if (indicator is not Border
                        {
                            Background: SolidColorBrush indicatorBrush
                        }
                        || indicatorBrush.Color != Color.FromRgb(0x3B, 0x82, 0xF6))
                    {
                        throw new InvalidOperationException(
                            $"当前上传进度条填充色不正确：{indicator}");
                    }
                }
            }
            Save(window, Path.Combine(outputDirectory, $"{name}.png"));
        }
        catch (Exception ex)
        {
            File.WriteAllText(
                Path.Combine(outputDirectory, $"{name}.error.txt"),
                ex.ToString());
            throw;
        }
        finally
        {
            // 不 Close：关闭窗口会让测试进程里的 Application 进入关闭流程，
            // 后续窗口就再也加载不了资源了。
        }
    }

    private static readonly List<System.Windows.Interop.HwndSource> Sources = [];

    private static void ApplyContentHeight(Window window)
    {
        if (window.SizeToContent != SizeToContent.Height
            || window.Content is not FrameworkElement content)
        {
            return;
        }

        double width = window.Width > 0 ? window.Width : 456;
        content.Measure(new Size(width, double.PositiveInfinity));
        window.SizeToContent = SizeToContent.Manual;
        window.Height = Math.Max(
            window.MinHeight,
            Math.Ceiling(content.DesiredSize.Height) + 80);
    }

    private static void AttachToSource(Window window)
    {
        double width = window.Width > 0 ? window.Width : 1000;
        double height = window.Height > 0 ? window.Height : 800;

        if (window.Content is not Visual content)
            return;

        window.Foreground = Brushes.Black;
        window.Measure(new Size(width, height));
        window.Arrange(new Rect(0, 0, width, height));
        window.UpdateLayout();
        if (content is FrameworkElement contentElement)
        {
            double contentWidth = contentElement.ActualWidth > 0
                ? contentElement.ActualWidth
                : width;
            double contentHeight = contentElement.ActualHeight > 0
                ? contentElement.ActualHeight
                : height;
            contentElement.Measure(new Size(contentWidth, contentHeight));
            contentElement.Arrange(new Rect(0, 0, contentWidth, contentHeight));
            contentElement.UpdateLayout();
        }
        WpfLocalization.LocalizeTree(content);
        try
        {
            Pump(window);
        }
        catch
        {
            DumpInvalidForeground(content);
            throw;
        }
    }

    /// <summary>布局失败时把解析不到 Foreground 的元素找出来，方便定位缺失的资源。</summary>
    private static void DumpInvalidForeground(DependencyObject root)
    {
        var report = new System.Text.StringBuilder();
        var visited = new HashSet<DependencyObject>(ReferenceEqualityComparer.Instance);
        Walk(root);

        File.WriteAllText(
            Path.Combine(Path.GetTempPath(), "packingproof-ui-foreground.txt"),
            report.ToString());

        void Walk(DependencyObject node)
        {
            if (!visited.Add(node)) return;

            try
            {
                if (node is TextBlock textBlock)
                    _ = textBlock.Foreground;
                else if (node is Run run)
                    _ = run.Foreground;
            }
            catch (Exception ex)
            {
                string name = node is FrameworkElement element ? element.Name : "";
                string text = node is TextBlock textBlockElement
                    ? textBlockElement.Text
                    : (node as Run)?.Text ?? "";
                report.AppendLine($"{node.GetType().Name} Name={name} Text={text}");
                report.AppendLine($"  {ex.Message}");
            }

            foreach (object child in LogicalTreeHelper.GetChildren(node))
            {
                if (child is DependencyObject dependencyObject)
                    Walk(dependencyObject);
            }
        }
    }

    private static void Pump(Window window)
    {
        window.UpdateLayout();
        // 截图线程没有启动消息循环，Dispatcher.Invoke 会在等不到 Loaded 时永久阻塞。
        // 这里只需要完成布局；本地化由 LocalizeTree 显式执行。
        window.UpdateLayout();
    }

    private static void PumpAnimations(Window window, TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(
            DispatcherPriority.Background,
            window.Dispatcher)
        {
            Interval = duration
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
        window.UpdateLayout();
    }

    private static void Save(Window window, string path)
    {
        window.UpdateLayout();
        if (window.Content is not FrameworkElement content) return;
        bool renderWindowVisual = window is VideoCompressionDialog
            && window.IsLoaded
            && window.ActualWidth > 0
            && window.ActualHeight > 0;
        content.UpdateLayout();
        int width = (int)Math.Ceiling(renderWindowVisual
            ? window.ActualWidth
            : content.ActualWidth > 0 ? content.ActualWidth : window.Width);
        int height = (int)Math.Ceiling(renderWindowVisual
            ? window.ActualHeight
            : content.ActualHeight > 0 ? content.ActualHeight : window.Height);
        if (width <= 0 || height <= 0)
            return;

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(renderWindowVisual ? window : content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using FileStream stream = File.Create(path);
        encoder.Save(stream);
    }

    private static void SaveElement(FrameworkElement element, string path)
    {
        element.UpdateLayout();
        int width = (int)Math.Ceiling(element.ActualWidth);
        int height = (int)Math.Ceiling(element.ActualHeight);
        if (width <= 0 || height <= 0)
            throw new InvalidOperationException($"元素没有可渲染尺寸：{element.GetType().Name}");

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using FileStream stream = File.Create(path);
        encoder.Save(stream);
    }

    /// <summary>找出当前设置页里可滚动的主内容区，用于补一张页底截图。</summary>
    private static ScrollViewer? FindScrollableContent(Window window)
    {
        if (window.Content is not DependencyObject root)
            return null;

        ScrollViewer? best = null;
        var visited = new HashSet<DependencyObject>(ReferenceEqualityComparer.Instance);
        Walk(root);
        return best;

        void Walk(DependencyObject node)
        {
            if (!visited.Add(node)) return;
            if (node is ScrollViewer scroller
                && scroller.ScrollableHeight > 0
                && (best == null || scroller.ScrollableHeight > best.ScrollableHeight))
            {
                best = scroller;
            }

            int count = VisualTreeHelper.GetChildrenCount(node);
            for (int index = 0; index < count; index++)
                Walk(VisualTreeHelper.GetChild(node, index));
        }
    }

    private static void RunOnStaThread(Action action)
    {
        WpfTestHost.Run(() =>
        {
            LoadAppResources();
            action();
        }, TimeSpan.FromSeconds(60), "界面截图超时");
    }

    private static void LoadAppResources()
    {
        string[] files =
        [
            "ColorTokens.xaml", "LightTheme.xaml", "ComboBoxTheme.xaml", "DatePickerTheme.xaml",
            "SpinBoxTheme.xaml", "TextBoxTheme.xaml", "ButtonTheme.xaml", "ScrollBarTheme.xaml",
            "FluentIcons.xaml", "SliderTheme.xaml", "MenuTheme.xaml"
        ];

        var merged = new ResourceDictionary();
        foreach (string file in files)
        {
            merged.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri(
                    $"pack://application:,,,/ExpressPackingMonitoring;component/themes/{file.ToLowerInvariant()}",
                    UriKind.Absolute)
            });
        }

        // 测试进程没有正常启动 Application，TextBlock 的默认 Foreground 可能解析成
        // UnsetValue；补一个隐式样式兜底，显式设置过颜色的控件不受影响。
        var textBlockStyle = new Style(typeof(TextBlock));
        textBlockStyle.Setters.Add(new Setter(TextBlock.ForegroundProperty, Brushes.Black));
        merged[typeof(TextBlock)] = textBlockStyle;

        if (Application.Current != null)
            Application.Current.Resources = merged;
    }

    private static string FindRepositoryRoot()
    {
        string? current = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(Path.Combine(current, "ExpressPackingMonitoring.sln")))
                return current;
            current = Path.GetDirectoryName(current);
        }
        return AppContext.BaseDirectory;
    }

}
