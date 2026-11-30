using ExpressPackingMonitoring.Config;
using ExpressPackingMonitoring.Data;
using ExpressPackingMonitoring.Localization;
using ExpressPackingMonitoring.Logging;
using ExpressPackingMonitoring.Services;
using ExpressPackingMonitoring.Services.Extensions;
using ExpressPackingMonitoring.Themes;
using ExpressPackingMonitoring.UI;
using ExpressPackingMonitoring.UpdateCore;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace ExpressPackingMonitoring;

public partial class PrintWorkstationWindow : Window
{
    public sealed class MobileBackupStatusItem
    {
        public string DeviceId { get; init; } = "";
        public string DisplayText { get; init; } = "";
        public bool IsOnline { get; init; }
    }

    public sealed class MobileBackupToastState : INotifyPropertyChanged
    {
        private string _toastMessage = "";
        private bool _isToastVisible;

        public string ToastMessage
        {
            get => _toastMessage;
            set => SetField(ref _toastMessage, value);
        }

        public bool IsToastVisible
        {
            get => _isToastVisible;
            set => SetField(ref _isToastVisible, value);
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
                return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    private enum StatusVisual
    {
        Neutral,
        Success,
        Warning,
        Error
    }

    private AppConfig _config;
    private readonly bool _openPlaybackOnStartup;
    private readonly bool _requestLanAccessOnStartup;
    private readonly NoCameraWorkstationHost _host;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly WindowCloseBehaviorController _closeBehaviorController;
    private readonly DispatcherTimer _deviceRefreshTimer;
    private readonly DispatcherTimer _toastTimer;
    private readonly CoalescingBackgroundRefresh _deviceSummaryRefresh = new();
    private readonly CoalescingBackgroundRefresh _archiveSummaryRefresh = new();
    private StatisticsWindow? _statisticsWindow;
    private PlaybackWindow? _playbackWindow;
    private TransferManagementWindow? _transferManagementWindow;
    private bool _loaded;
    private bool _exitRequestedFromTray;
    private bool _deploymentSetupPersisted;
    private bool _testOrderSending;
    private bool _purposeSwitchPending;
    private bool _settingsOpening;
    private readonly ModeTransitionGate _modeTransitionGate = new();
    private string CurrentDeploymentPreset =>
        DeploymentPresets.Normalize(_config.DeploymentPreset);
    private CancellationTokenSource? _activePurposeSwitchCts;
    private int _userscriptGuidePreparing;
    public ObservableCollection<MobileBackupStatusItem> MobileBackupDeviceStatuses { get; } = [];
    public MobileBackupToastState ToastState { get; } = new();

    public PrintWorkstationWindow(
        AppConfig config,
        bool openPlaybackOnStartup = true,
        bool requestLanAccessOnStartup = true,
        bool enableCloseBehaviorPrompt = true)
    {
        InitializeComponent();
        Title = $"{AppLanguage.Get("PackingProof 备份主机")} {AppVersion.Current}";
        MaxHeight = CalculateWindowMaxHeight(SystemParameters.WorkArea.Height);
        _config = config;
        _openPlaybackOnStartup = openPlaybackOnStartup;
        _requestLanAccessOnStartup = requestLanAccessOnStartup;
        _host = new NoCameraWorkstationHost(config);
        _host.MobileAppUpdateAvailable += OnMobileAppUpdateAvailable;
        _host.MobileBackupStatusChanged += OnMobileBackupStatusChanged;
        _host.ArchiveBackupStatusChanged += OnArchiveBackupStatusChanged;
        _host.BackupDeviceEnrollmentRequested += ApproveBackupDeviceEnrollment;
        _closeBehaviorController = new WindowCloseBehaviorController(
            this,
            RequestExitFromTray,
            enableCloseBehaviorPrompt);
        // 设备在线/离开、备份完成、归档状态都有事件直达，这里只做低频兜底，
        // 避免漏事件后卡片长期停在旧值。
        _deviceRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _deviceRefreshTimer.Tick += (_, _) =>
        {
            RefreshDeviceSummary();
            RefreshArchiveBackupSummary();
            UpdateHeaderIdentity();
        };
        _toastTimer = new DispatcherTimer();
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastState.IsToastVisible = false;
        };
        Loaded += Window_Loaded;
        Closing += Window_Closing;
        Closed += (_, _) =>
        {
            _closeBehaviorController.Dispose();
            _deviceRefreshTimer.Stop();
            _toastTimer.Stop();
            _deviceSummaryRefresh.Dispose();
            _archiveSummaryRefresh.Dispose();
            ToastState.IsToastVisible = false;
            _lifetimeCts.Cancel();
            _host.MobileBackupStatusChanged -= OnMobileBackupStatusChanged;
            _host.ArchiveBackupStatusChanged -= OnArchiveBackupStatusChanged;
            _host.BackupDeviceEnrollmentRequested -= ApproveBackupDeviceEnrollment;
            _host.Dispose();
            _lifetimeCts.Dispose();
        };
    }

    internal static double CalculateWindowMaxHeight(double workAreaHeight)
    {
        if (!double.IsFinite(workAreaHeight))
            return 720;

        return Math.Min(720, Math.Max(1, workAreaHeight - 32));
    }

    internal static string FormatBackupCount(long count, bool compact)
    {
        count = Math.Max(0, count);
        if (!compact || count < 1_000)
            return count.ToString(CultureInfo.InvariantCulture);

        if (count >= 999_950)
            return FormatScaledBackupCount(count, 1_000_000, "M");
        return FormatScaledBackupCount(count, 1_000, "K");
    }

    private static string FormatScaledBackupCount(long count, long divisor, string suffix)
    {
        decimal scaled = decimal.Round(
            (decimal)count / divisor,
            1,
            MidpointRounding.AwayFromZero);
        return scaled.ToString("0.#", CultureInfo.InvariantCulture) + suffix;
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        WindowCloseChoice closeChoice = _closeBehaviorController.HandleClose(
            _config,
            bypassPreference: WorkstationNetwork.IsRestartPending || _exitRequestedFromTray);
        _exitRequestedFromTray = false;
        if (closeChoice != WindowCloseChoice.Exit)
        {
            e.Cancel = true;
            return;
        }

        CloseChildWindows();
    }

    private void RequestExitFromTray()
    {
        _exitRequestedFromTray = true;
        Close();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;
        QueueDefaultScriptExtensionsBootstrap();
        await StartServiceAsync();
    }

    private async Task StartServiceAsync()
    {
        SetControlsEnabled(false);
        SetStatus("正在启动设备备份服务", "正在打开录像数据库和本机回放服务");
        try
        {
            await _host.StartAsync(
                requestLanAccess: _requestLanAccessOnStartup,
                cancellationToken: _lifetimeCts.Token);
            RefreshServiceDisplay();
            _deviceRefreshTimer.Start();
            if (_host.IsLanAvailable)
                CompleteDeploymentSetup();
            if (_openPlaybackOnStartup)
                OpenLocalPlayback();
        }
        catch (Exception ex)
        {
            SetStatus("服务启动失败", ex.Message, StatusVisual.Error);
        }
        finally
        {
            SetControlsEnabled(_host.IsRunning);
            RepairLanButton.IsEnabled = true;
        }
    }

    private void RefreshServiceDisplay()
    {
        RefreshDeviceSummary();
        RefreshArchiveBackupSummary();
        UpdateHeaderIdentity();
        if (_host.IsLanAvailable)
        {
            SetStatus("设备备份服务已启动", "手机或其他录制电脑可将录像备份到本机，本机和局域网设备均可回放", StatusVisual.Success);
        }
        else
        {
            SetStatus("设备备份服务已启动 · 仅本机可用",
                "本机回放不受影响；需要设备备份或局域网回放时，请点击“修复局域网”",
                StatusVisual.Error);
        }

        ConnectPhoneButton.IsEnabled = _host.IsLanAvailable;
        SendTestOrderButton.IsEnabled = _host.IsLanAvailable && !_testOrderSending;
        RepairLanButton.Visibility = _host.IsLanAvailable ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SetControlsEnabled(bool enabled)
    {
        OpenWebButton.IsEnabled = enabled;
        ExtensionButton.IsEnabled = true;
        PlaybackButton.IsEnabled = _host.HasDatabase;
        SettingsButton.IsEnabled = true;
        ConnectPhoneButton.IsEnabled = enabled && _host.IsLanAvailable;
        SendTestOrderButton.IsEnabled = enabled && _host.IsLanAvailable && !_testOrderSending;
    }

    private void SetStatus(string title, string _, StatusVisual visual = StatusVisual.Neutral)
    {
        MobileBackupStatusCard.ShortStatusText = visual switch
        {
            StatusVisual.Success => "已就绪",
            StatusVisual.Error
                when title.Contains("仅本机可用", StringComparison.Ordinal) => "仅本机",
            StatusVisual.Error => "启动失败",
            _ => "启动中"
        };
        MobileBackupStatusCard.ShortStatusToolTip = title;
    }

    private void ShowToast(string message, ToastSeverity severity = ToastSeverity.Success)
    {
        _toastTimer.Stop();
        ToastState.ToastMessage = AppLanguage.Translate(message);
        ToastState.IsToastVisible = true;
        _toastTimer.Interval = severity is ToastSeverity.Warning or ToastSeverity.Error
            ? TimeSpan.FromSeconds(4)
            : TimeSpan.FromMilliseconds(2500);
        string iconKey = NotificationVisuals.GetIconKey(severity);
        string brushKey = NotificationVisuals.GetBrushKey(severity);
        if (TryFindResource(iconKey) is Geometry icon)
            ToastIconPath.Data = icon;
        if (TryFindResource(brushKey) is Brush brush)
            ToastIconPath.Fill = brush;
        _toastTimer.Start();
    }

    private void OpenLocalPlayback()
    {
        if (!WorkstationNetwork.TryOpenUrl(_host.LocalPlaybackUrl, out string error))
            ShowToast($"打开本机回放失败：{error}", ToastSeverity.Error);
    }

    private void OpenWeb_Click(object sender, RoutedEventArgs e) => OpenLocalPlayback();

    private void MobileBackupStatusCard_PreviewMouseLeftButtonUp(
        object sender,
        System.Windows.Input.MouseButtonEventArgs e)
    {
        OpenTransferManagement();
        e.Handled = true;
    }

    private void MobileBackupStatusCard_PreviewKeyDown(
        object sender,
        System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key is not (System.Windows.Input.Key.Enter or System.Windows.Input.Key.Space))
            return;
        OpenTransferManagement();
        e.Handled = true;
    }

    private void OpenTransferManagement()
    {
        if (_transferManagementWindow is { IsLoaded: true } existing)
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        TransferManagementSnapshotService? snapshotService =
            _host.CreateTransferManagementSnapshotService();
        if (snapshotService == null)
        {
            ShowToast(AppLanguage.Get("设备备份服务尚未准备完成"), ToastSeverity.Warning);
            return;
        }

        var window = new TransferManagementWindow(snapshotService)
        {
            Owner = this
        };
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_transferManagementWindow, window))
                _transferManagementWindow = null;
        };
        _transferManagementWindow = window;
        window.ShowDialog();
    }

    private void OpenStatistics_Click(object sender, RoutedEventArgs e)
    {
        if (!_host.HasDatabase)
        {
            ShowToast("设备备份服务尚未准备完成", ToastSeverity.Warning);
            return;
        }

        if (_statisticsWindow is { IsLoaded: true })
        {
            _statisticsWindow.Activate();
            return;
        }

        _statisticsWindow = new StatisticsWindow(_host.Database) { Owner = this };
        _statisticsWindow.Closed += (_, _) => _statisticsWindow = null;
        _statisticsWindow.Show();
    }

    private void BackupStats_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        OpenStatistics_Click(sender, e);
    }

    private void OpenExtension_Click(object sender, RoutedEventArgs e) =>
        OpenExtensionMarket(this);

    private void SummaryActionButton_PreviewMouseLeftButtonUp(
        object sender,
        MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button button)
            return;

        if (ReferenceEquals(button, ExtensionButton))
        {
            OpenExtension_Click(button, e);
            return;
        }

        if (ReferenceEquals(button, SettingsButton))
        {
            OpenSettings_Click(button, e);
            return;
        }

        if (ReferenceEquals(button, PlaybackButton))
            OpenPlayback_Click(button, e);
    }

    private void OpenPlayback_Click(object sender, RoutedEventArgs e)
    {
        if (_playbackWindow is { } existingPlayback)
        {
            try
            {
                if (existingPlayback.WindowState == WindowState.Minimized)
                    existingPlayback.WindowState = WindowState.Normal;
                existingPlayback.Activate();
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(_playbackWindow, existingPlayback))
                    _playbackWindow = null;
                try
                {
                    existingPlayback.Close();
                }
                catch
                {
                    // 激活失败的窗口可能已失去完整句柄，继续显示原始错误。
                }
                RuntimeLog.Warn("Playback", $"激活备份主机回放窗口失败：{ex.Message}");
                ShowToast(
                    AppLanguage.Format("打开回放失败：{0}", ex.Message),
                    ToastSeverity.Error);
            }
            return;
        }

        PlaybackWindow? createdPlayback = null;
        try
        {
            VideoFolderImportService? importService = _host.HasDatabase && !string.IsNullOrWhiteSpace(_host.StoragePath)
                ? new VideoFolderImportService(
                    _host.Database,
                    [_host.StoragePath],
                    _config.NodeId,
                    _config.NodeName)
                : null;
            PlaybackWindow playbackWindow = createdPlayback = new PlaybackWindow(
                _host.StoragePath,
                _host.Database,
                showDeletedVideos: true,
                importService,
                lastImportFolder: _config.LastVideoImportFolder,
                saveImportFolder: path =>
                {
                    _config.LastVideoImportFolder = path;
                    WorkstationConfigStore.TryUpdate(
                        config => config.LastVideoImportFolder = path,
                        out _,
                        out _);
                },
                localComputerName: _config.NodeName,
                currentSourceDeviceNames: _host.GetCurrentRecordingDeviceNames(),
                removedSourceDeviceIdsProvider: _host.GetRemovedRecordingDeviceIds,
                // 打包工位自己就是备份主机（会写录像数据），可以删除回放里的录像。
                canDeleteRecords: DeploymentCapabilities
                    .ForPreset(DeploymentPresets.MobileBackupHost)
                    .CanDeleteRecordings,
                deletePhotoHandler: DeletePhotoAsync,
                deleteRecordingHandler: DeleteRecordingPackageAsync,
                webClipUrlProvider: BuildLocalWebClipUrlAsync,
                validatedEncoders: _config.ValidatedEncodersCache,
                photoStore: _host.PhotoStore)
            {
                Owner = this
            };
            _playbackWindow = playbackWindow;
            playbackWindow.Closed += (_, _) =>
            {
                if (ReferenceEquals(_playbackWindow, playbackWindow))
                    _playbackWindow = null;
            };
            playbackWindow.Show();
        }
        catch (Exception ex)
        {
            _playbackWindow = null;
            try
            {
                createdPlayback?.Close();
            }
            catch
            {
                // Show 失败后的窗口可能没有完整句柄，清理失败不能覆盖原始错误。
            }
            RuntimeLog.Error("Playback", "打开备份主机回放窗口失败", ex);
            ShowToast(
                AppLanguage.Format("打开回放失败：{0}", ex.Message),
                ToastSeverity.Error);
        }
    }

    private Task<RecordingDeleteResult> DeleteRecordingPackageAsync(
        long recordingRecordId,
        CancellationToken cancellationToken)
    {
        var service = new RecordingDeleteService(
            _host.Database,
            photoStore: _host.PhotoStore,
            acquirePhotoFileLease: timeout =>
                _host.PhotoService.TryEnterFileOperation(
                    timeout,
                    out IDisposable? lease)
                    ? lease
                    : null);
        return service.DeleteRecordingAsync(
            recordingRecordId,
            cancellationToken);
    }

    private Task DeletePhotoAsync(long photoId) =>
        _host.PhotoService.DeleteLocalPhotoAsync(photoId);

    private Task<string?> BuildLocalWebClipUrlAsync(VideoItem video)
    {
        string accessUrl = _host.LocalPlaybackUrl;
        if (string.IsNullOrWhiteSpace(accessUrl) || video.RecordId <= 0)
            return Task.FromResult<string?>(null);

        return Task.FromResult<string?>(WebClipLaunchUrlBuilder.Build(
            accessUrl,
            video.RecordId,
            video.OrderId,
            video.FileName,
            video.DurationSeconds,
            video.VideoCodec));
    }

    private async void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsOpening)
            return;

        _settingsOpening = true;
        SettingsButton.IsEnabled = false;
        try
        {
            AppConfig clonedConfig =
                JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(_config)) ?? new AppConfig();
            var context = new SettingsContext
            {
                Capabilities = SettingsCapabilities.ForPreset(DeploymentPresets.MobileBackupHost),
                AvailablePurposes =
                [
                    new DeploymentPurposeOption(
                        DeploymentPresets.MobileBackupHost,
                        DeploymentPresets.GetDisplayName(DeploymentPresets.MobileBackupHost))
                ],
                ApplyAsync = ApplySettingsAsync,
                ConnectionAddressProvider = () => _host.IsLanAvailable ? _host.LanAccessUrl : _host.LocalPlaybackUrl,
                ShowMobileConnection = ShowMobileConnection,
                CopyMobileConnectionUrl = CopyMobileConnectionUrl,
                OpenUserscriptGuide = OpenUserscriptGuide,
                OpenExtensionMarket = OpenExtensionMarket,
                GetExtensionAuthorizations = _host.GetExtensionAuthorizations,
                RevokeExtensionAuthorization = _host.RevokeExtensionAuthorization,
                ShowToast = (message, severity) => ShowToast(message, severity),
                PreviewManualCleanupAsync = _host.PreviewManualCleanupAsync,
                RunManualCleanupAsync = _host.RunManualCleanupAsync,
                ToastSource = ToastState
            };
            StorageUsageSnapshot usage = await _host.GetStorageUsageAsync();
            var window = new SettingsWindow(
                context,
                clonedConfig,
                usage.UsagePercent,
                StorageUsageCalculator.Format(usage, _host.Database))
            {
                Owner = this
            };
            window.ShowDialog();
        }
        catch (Exception ex)
        {
            RuntimeLog.Error("Settings", "打开备份主机设置失败", ex);
            ShowToast(
                AppLanguage.Format("打开设置失败：{0}", ex.Message),
                ToastSeverity.Error);
        }
        finally
        {
            _settingsOpening = false;
            SettingsButton.IsEnabled = true;
        }
    }

    private void ConnectPhone_Click(object sender, RoutedEventArgs e)
    {
        ShowMobileConnection(this);
    }

    private void ShowMobileConnection(Window owner)
    {
        var dialog = new MobileConnectionWindow(
            _host.LanAccessUrl,
            _config.RequireWebAccessKey,
            _host.IsLanAvailable ? "" : "当前仅本机可用，请先修复局域网",
            canOpenSettings: false,
            repairLanAccessAsync: RepairLanAccessForMobileConnectionAsync)
        {
            Owner = owner
        };
        dialog.ShowDialog();
    }

    private async Task<MobileConnectionRepairResult> RepairLanAccessForMobileConnectionAsync()
    {
        bool repaired = await _host.RepairLanAccessAsync(_lifetimeCts.Token);
        if (repaired && _host.IsLanAvailable)
        {
            RefreshServiceDisplay();
            return new MobileConnectionRepairResult(
                true,
                _host.LanAccessUrl,
                _config.RequireWebAccessKey,
                "");
        }

        string message = string.IsNullOrWhiteSpace(_host.ErrorMessage)
            ? WebServer.GetLanAccessFailureUserMessage(repairAttempted: true)
            : _host.ErrorMessage;
        return new MobileConnectionRepairResult(
            false,
            "",
            _config.RequireWebAccessKey,
            message);
    }

    private void CopyMobileConnectionUrl()
    {
        string address = _host.IsLanAvailable ? _host.LanAccessUrl : _host.LocalPlaybackUrl;
        if (string.IsNullOrWhiteSpace(address)) return;
        try
        {
            Clipboard.SetDataObject(address, true);
            ShowToast(_host.IsLanAvailable
                ? "已复制局域网地址，请勿转发给无关人员"
                : "已复制本机回放地址，请勿转发给无关人员");
        }
        catch (Exception ex)
        {
            ShowToast($"复制连接地址失败：{ex.Message}", ToastSeverity.Error);
        }
    }

    private void RefreshDeviceSummary()
    {
        _deviceSummaryRefresh.Request("设备备份概览", RefreshDeviceSummaryAsync);
    }

    private async Task RefreshDeviceSummaryAsync()
    {
        NoCameraWorkstationHost host = _host;
        AppConfig config = _config;
        DeviceSummarySnapshot snapshot;
        try
        {
            UserscriptTargetStatus userscriptStatus = UserscriptTargetState.GetStatus(
                config,
                host.GetRecordingDevices(includeKnown: true));
            (string shortStatus, string detailText) =
                UserscriptStatusCardModel.GetCardTexts(userscriptStatus);
            if (!host.HasDatabase)
            {
                snapshot = new DeviceSummarySnapshot(
                    userscriptStatus,
                    shortStatus,
                    detailText,
                    [],
                    0,
                    0);
            }
            else
            {
                MobileBackupOverview overview =
                    host.Database.GetMobileBackupOverview(DateTime.Today);
                IReadOnlyList<MobileBackupStatusItem> statuses =
                    BuildMobileBackupStatuses(
                        overview.DeviceCounts,
                        host.GetRecordingDevices(),
                        config.NodeId,
                        host.GetCurrentRecordingDeviceNames(),
                        host.GetRemovedRecordingDeviceIds());
                snapshot = new DeviceSummarySnapshot(
                    userscriptStatus,
                    shortStatus,
                    detailText,
                    statuses,
                    overview.TodayCount,
                    overview.TotalCount);
            }
        }
        catch
        {
            return;
        }

        await Dispatcher.InvokeAsync(() =>
        {
            if (!_loaded)
                return;
            UserscriptStatusCard.ShortStatusText = AppLanguage.Get(snapshot.ShortStatus);
            UserscriptStatusCard.DetailText = AppLanguage.Get(snapshot.DetailText);
            InstallUserscriptButtonText.Text =
                AppLanguage.Get(snapshot.UserscriptStatus.ButtonText);
            InstallUserscriptButton.IsEnabled =
                snapshot.UserscriptStatus.CurrentSignature.Length > 0;

            MobileBackupDeviceStatuses.Clear();
            foreach (MobileBackupStatusItem status in snapshot.Statuses)
                MobileBackupDeviceStatuses.Add(status);
            if (snapshot.Statuses.Count == 0)
                AddEmptyDeviceStatus();
            TodayBackupCountTextBlock.Text =
                FormatBackupCount(snapshot.TodayCount, compact: false);
            TotalBackupCountTextBlock.Text =
                FormatBackupCount(snapshot.TotalCount, compact: true);
        });
    }

    private void UpdateHeaderIdentity()
    {
        HeaderComputerNameText.Text = GetHostName();
        string address = _host.IsLanAvailable
            ? _host.LanAccessUrl
            : _host.LocalPlaybackUrl;
        HeaderComputerIpText.Text = ExtractHostFromUrl(address);
    }

    private static string ExtractHostFromUrl(string address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return "";
        if (Uri.TryCreate(address, UriKind.Absolute, out Uri? uri))
            return uri?.Host ?? "";
        int separator = address.LastIndexOf(':');
        return separator > 0 ? address[..separator] : address;
    }

    private void RefreshArchiveBackupSummary()
    {
        _archiveSummaryRefresh.Request("网络备份卡片", RefreshArchiveBackupSummaryAsync);
    }

    private async Task RefreshArchiveBackupSummaryAsync()
    {
        (bool IsVisible, ArchiveBackupCardState State) snapshot;
        try
        {
            snapshot = _host.GetArchiveBackupCardState();
        }
        catch
        {
            return;
        }

        await Dispatcher.InvokeAsync(() =>
        {
            if (!_loaded)
                return;
            ArchiveBackupStatusCard.Visibility = snapshot.IsVisible
                ? Visibility.Visible
                : Visibility.Collapsed;
            if (!snapshot.IsVisible)
                return;
            ArchiveBackupStatusCard.ShortStatusText = snapshot.State.ShortStatusText;
            ArchiveBackupStatusCard.DetailText = snapshot.State.DetailText;
        });
    }

    private void OnArchiveBackupStatusChanged() =>
        RefreshArchiveBackupSummary();

    private sealed record DeviceSummarySnapshot(
        UserscriptTargetStatus UserscriptStatus,
        string ShortStatus,
        string DetailText,
        IReadOnlyList<MobileBackupStatusItem> Statuses,
        int TodayCount,
        int TotalCount);

    internal static IReadOnlyList<MobileBackupStatusItem> BuildMobileBackupStatuses(
        IEnumerable<MobileBackupDailyCount> counts,
        IEnumerable<RecordingDeviceInfo> devices,
        string localNodeId,
        IReadOnlyDictionary<string, string>? currentSourceDeviceNames = null,
        IReadOnlySet<string>? removedDeviceIds = null)
    {
        removedDeviceIds ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var statuses = counts
            .Where(item => BackupDeviceIdentity.IsRemote(item.DeviceId, localNodeId))
            .Where(item => !removedDeviceIds.Contains(item.DeviceId))
            .ToDictionary(
            item => item.DeviceId,
            item =>
            {
                // 记录里的设备名是写入当时的快照，设备改名后卡片会一直挂着老昵称，按设备号取当前名字。
                string currentName = RecordingSourceNameLookup.Resolve(
                    currentSourceDeviceNames,
                    item.DeviceId,
                    item.DeviceName);
                return (
                    Name: currentName.Length > 0
                        ? currentName
                        : GetFallbackDeviceName(item.DeviceId, item.DeviceKind),
                    Count: item.VideoCount,
                    Online: false);
            },
            StringComparer.OrdinalIgnoreCase);

        foreach (RecordingDeviceInfo device in devices
            .Where(device => device.Online
                && (string.Equals(device.DeviceType, "mobile", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(device.DeviceType, "pc", StringComparison.OrdinalIgnoreCase))
                && BackupDeviceIdentity.IsRemote(device.NodeId, localNodeId)
                && !removedDeviceIds.Contains(device.NodeId)))
        {
            statuses.TryGetValue(device.NodeId, out var existing);
            statuses[device.NodeId] = (
                string.IsNullOrWhiteSpace(device.NodeName)
                    ? existing.Name ?? GetFallbackDeviceName(device.NodeId, device.DeviceType)
                    : device.NodeName,
                existing.Count,
                true);
        }

        List<MobileBackupStatusItem> result = statuses
            .OrderBy(item => item.Value.Name, StringComparer.CurrentCulture)
            .ThenBy(item => item.Key, StringComparer.Ordinal)
            .Select(status => new MobileBackupStatusItem
            {
                DeviceId = status.Key,
                DisplayText = $"{status.Value.Name} · 今日备份 {status.Value.Count} 个",
                IsOnline = status.Value.Online
            })
            .ToList();
        if (result.Count == 0)
        {
            result.Add(new MobileBackupStatusItem
            {
                DisplayText = AppLanguage.Get("暂无手机/电脑设备"),
                IsOnline = false
            });
        }
        return result;
    }

    private void AddEmptyDeviceStatus()
    {
        MobileBackupDeviceStatuses.Add(new MobileBackupStatusItem
        {
            DisplayText = AppLanguage.Get("暂无手机/电脑设备"),
            IsOnline = false
        });
    }

    private string GetHostName() =>
        string.IsNullOrWhiteSpace(_config.NodeName) ? Environment.MachineName : _config.NodeName;

    private static string GetFallbackDeviceName(string deviceId, string deviceKind)
    {
        string normalized = new((deviceId ?? "")
            .Where(char.IsLetterOrDigit)
            .ToArray());
        string fallback = string.Equals(deviceKind, "pc", StringComparison.OrdinalIgnoreCase)
            ? "电脑设备"
            : "手机设备";
        return normalized.Length == 0
            ? fallback
            : $"{fallback} {normalized[^Math.Min(6, normalized.Length)..].ToUpperInvariant()}";
    }

    private void OnMobileBackupStatusChanged()
    {
        RefreshDeviceSummary();
    }

    private BackupDeviceEnrollmentApprovalDecision ApproveBackupDeviceEnrollment(
        BackupDeviceEnrollmentRequest request) =>
        BackupDeviceEnrollmentApprovalPrompt.Show(this, request);

    private void OnMobileAppUpdateAvailable(MobileAppUpdateAvailableInfo update)
    {
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (IsLoaded)
                MobileAppUpdatePrompt.Show(this, update);
        });
    }

    private async void RepairLan_Click(object sender, RoutedEventArgs e)
    {
        RepairLanButton.IsEnabled = false;
        SetStatus("正在修复局域网", "Windows 可能会请求管理员授权");
        bool repaired = await _host.RepairLanAccessAsync(_lifetimeCts.Token);
        RefreshServiceDisplay();
        if (repaired && _host.IsLanAvailable)
            CompleteDeploymentSetup();
        RepairLanButton.IsEnabled = true;
        if (!repaired)
        {
            string message = string.IsNullOrWhiteSpace(_host.ErrorMessage)
                ? "局域网修复失败，请检查防火墙和网络设置"
                : _host.ErrorMessage;
            StatusVisual visual = _host.IsRunning ? StatusVisual.Warning : StatusVisual.Error;
            SetStatus(message, "", visual);
            ShowToast(message, visual == StatusVisual.Error ? ToastSeverity.Error : ToastSeverity.Warning);
        }
    }

    private async Task<bool> ApplySettingsAsync(AppConfig nextConfig)
    {
        AppConfig previousConfig = _config;
        AppConfig.NormalizeAfterLoad(nextConfig);

        if (!string.Equals(
                previousConfig.DeploymentPreset,
                nextConfig.DeploymentPreset,
                StringComparison.OrdinalIgnoreCase))
        {
            return await RunPurposeSwitchAsync(() =>
            {
                if (TrySaveAndActivateConfig(previousConfig, nextConfig, out string error))
                    return true;

                AppDialog.Error(
                    this,
                    $"配置保存失败：{error}",
                    "设置");
                return false;
            });
        }

        _host.UpdateConfig(nextConfig);
        SetControlsEnabled(false);
        SetStatus("正在应用设置", "正在重启本机回放和设备备份服务");
        try
        {
            _playbackWindow?.Close();
            await _host.StartAsync(_requestLanAccessOnStartup, _lifetimeCts.Token);
            if (!TrySaveAndActivateConfig(previousConfig, nextConfig, out string error))
                throw new InvalidOperationException($"配置保存失败：{error}");

            RefreshServiceDisplay();
            SetControlsEnabled(true);
            return true;
        }
        catch (Exception ex)
        {
            _host.UpdateConfig(previousConfig);
            bool recovered = false;
            try
            {
                await _host.StartAsync(_requestLanAccessOnStartup, _lifetimeCts.Token);
                RefreshServiceDisplay();
                SetControlsEnabled(true);
                recovered = true;
            }
            catch
            {
                SetControlsEnabled(false);
            }

            RepairLanButton.IsEnabled = true;
            if (recovered)
            {
                AppDialog.Error(
                    this,
                    ex.Message,
                    "服务重启失败，已恢复原设置");
            }
            else
            {
                SetStatus("服务重启失败", ex.Message, StatusVisual.Error);
            }
            return false;
        }
    }

    private bool TrySaveAndActivateConfig(
        AppConfig previousConfig,
        AppConfig nextConfig,
        out string error)
    {
        if (!WorkstationConfigStore.TrySave(nextConfig, out error))
            return false;

        _config = nextConfig;
        _host.UpdateConfig(nextConfig);
        AutoStartService.Apply(nextConfig.AutoStartOnBoot);
        if (!string.Equals(previousConfig.Theme, nextConfig.Theme, StringComparison.Ordinal) &&
            Enum.TryParse(nextConfig.Theme, out AppTheme theme))
        {
            ThemeManager.ApplyTheme(theme);
        }

        return true;
    }

    private void CloseChildWindows()
    {
        try { _statisticsWindow?.Close(); } catch { }
        try { _playbackWindow?.Close(); } catch { }
        try { _transferManagementWindow?.Close(); } catch { }
        _statisticsWindow = null;
        _playbackWindow = null;
        _transferManagementWindow = null;
    }

    private void InstallTool_Click(object sender, RoutedEventArgs e)
    {
        OpenUserscriptGuide();
    }

    private void OpenUserscriptGuide()
    {
        if (!_host.IsLanAvailable)
        {
            ShowToast("局域网服务尚未就绪，请先修复后再安装订单联动", ToastSeverity.Warning);
            return;
        }

        if (Interlocked.Exchange(ref _userscriptGuidePreparing, 1) != 0)
            return;
        _ = OpenUserscriptGuideAsync();
    }

    private async Task OpenUserscriptGuideAsync()
    {
        try
        {
            ShowToast(AppLanguage.Get("正在下载扩展包"), ToastSeverity.Information);
            DefaultScriptExtensionBootstrapResult result = await Task.Run(async () =>
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                return await DefaultScriptExtensionBootstrapService.Shared.EnsureInstalledAsync(timeout.Token);
            });

            if (result.Failures.Count > 0)
            {
                RuntimeLog.Warn(
                    "Extensions",
                    $"工位安装向导准备默认脚本失败：{string.Join("；", result.Failures)}");
            }
            if (result.Satisfied.Count == 0)
            {
                AppDialog.Error(
                    this,
                    AppLanguage.Format(
                        "安装扩展失败：{0}",
                        AppLanguage.Get("扩展市场不可用")),
                    AppLanguage.Get("安装扩展失败"));
                return;
            }

            if (!UserscriptGuideNavigation.TryOpen(_host.LanAccessUrl, out string error))
            {
                ShowToast($"打开订单联动安装向导失败：{error}", ToastSeverity.Error);
                return;
            }
            UserscriptTargetState.MarkGuideOpened(
                _config,
                _host.GetRecordingDevices(includeKnown: true));
            RefreshDeviceSummary();
            ShowToast("已打开订单联动安装向导");
        }
        catch (Exception ex)
        {
            RuntimeLog.Warn("Extensions", $"工位安装向导自动准备脚本失败：{ex.Message}");
            AppDialog.Error(
                this,
                AppLanguage.Format(
                    "安装扩展失败：{0}",
                    AppLanguage.TranslateForDisplay(
                        ex.Message,
                        "扩展安装失败，请查看日志了解详情")),
                AppLanguage.Get("安装扩展失败"));
        }
        finally
        {
            Interlocked.Exchange(ref _userscriptGuidePreparing, 0);
        }
    }

    private void QueueDefaultScriptExtensionsBootstrap()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
                timeout.CancelAfter(TimeSpan.FromMinutes(5));
                DefaultScriptExtensionBootstrapResult result =
                    await DefaultScriptExtensionBootstrapService.Shared.EnsureInstalledAsync(timeout.Token);
                if (result.Installed.Count > 0)
                {
                    RuntimeLog.Info(
                        "Extensions",
                        $"默认脚本已自动安装：{string.Join("；", result.Installed)}");
                }
                if (result.Failures.Count > 0)
                {
                    RuntimeLog.Warn(
                        "Extensions",
                        $"默认脚本自动安装失败：{string.Join("；", result.Failures)}");
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                RuntimeLog.Warn("Extensions", $"默认脚本自动安装失败：{ex.Message}");
            }
        });
    }

    private static void OpenExtensionMarket(Window owner)
    {
        var window = new ExtensionMarketWindow { Owner = owner };
        window.ShowDialog();
    }

    private async void SendTestOrder_Click(object sender, RoutedEventArgs e)
    {
        if (_testOrderSending)
            return;

        _testOrderSending = true;
        SendTestOrderButton.IsEnabled = false;
        SendTestOrderButtonText.Text = "正在发送";
        try
        {
            WorkstationNetwork.TestOrderBroadcastResult result =
                await WorkstationNetwork.SendTestOrderToRecordingDevicesAsync(_host.LanAccessUrl);
            AppDialogSeverity severity = result.HasTargets && result.FailureCount == 0
                ? AppDialogSeverity.Information
                : AppDialogSeverity.Warning;
            AppDialog.ShowMessage(
                this,
                WorkstationNetwork.FormatTestOrderBroadcastResult(result),
                "发送测试订单",
                severity);
        }
        finally
        {
            _testOrderSending = false;
            SendTestOrderButton.IsEnabled = _host.IsLanAvailable;
            SendTestOrderButtonText.Text = "发送测试订单";
        }
    }

    private async void SwitchWorkstation_Click(object sender, RoutedEventArgs e)
    {
        if (_purposeSwitchPending)
        {
            try { _activePurposeSwitchCts?.Cancel(); } catch { }
            ShowToast("正在取消用途切换");
            return;
        }

        var window = new WorkstationSelectionWindow(
            DeploymentPresets.MobileBackupHost,
            runtimeEnvironment: RuntimeCapabilityEnvironment.FromConfig(_config))
        {
            Owner = this
        };
        if (window.ShowDialog() != true || string.IsNullOrWhiteSpace(window.SelectedPreset))
            return;

        if (string.Equals(
                DeploymentPresets.MobileBackupHost,
                window.SelectedPreset,
                StringComparison.OrdinalIgnoreCase))
        {
            ShowToast("当前已经是录像文件备份主机用途");
            return;
        }

        string previousPreset = CurrentDeploymentPreset;
        string previousRole = _config.WorkstationRole;
        await RunPurposeSwitchAsync(() =>
        {
            if (!WorkstationConfigStore.TryUpdate(
                    config =>
                    {
                        config.DeploymentPreset = window.SelectedPreset;
                        if (window.SelectedPreset == DeploymentPresets.RecordingWorkstation)
                        {
                            config.RecordingWorkstationActivatedAtUtc = DateTime.UtcNow;
                            RecordingWorkstationCachePolicy.ConfigureInitialLocation(
                                config,
                                preserveExistingLocation: true);
                        }
                        config.WorkstationRole = ProductCapabilityRuntime
                            .ForPreset(window.SelectedPreset)
                            .Features.VideoRecording
                                ? WorkstationRoles.CameraMonitor
                                : "";
                    },
                    out AppConfig savedConfig,
                    out string error))
            {
                AppDialog.Error(
                    this,
                    $"用途保存失败：{error}",
                    "切换用途");
                return false;
            }

            _config.DeploymentPreset = savedConfig.DeploymentPreset;
            _config.WorkstationRole = savedConfig.WorkstationRole;
            return true;
        },
        rollbackPurpose: () =>
        {
            WorkstationConfigStore.TryUpdate(
                current =>
                {
                    current.DeploymentPreset = previousPreset;
                    current.WorkstationRole = previousRole;
                },
                out _,
                out _);
            _config.DeploymentPreset = previousPreset;
            _config.WorkstationRole = previousRole;
        });
    }

    private async Task<bool> RunPurposeSwitchAsync(
        Func<bool> savePurpose,
        Action? rollbackPurpose = null)
    {
        if (_purposeSwitchPending)
            return false;
        if (!_modeTransitionGate.TryEnter())
            return false;

        _purposeSwitchPending = true;
        using var transitionCts = CancellationTokenSource.CreateLinkedTokenSource(
            _lifetimeCts.Token);
        _activePurposeSwitchCts = transitionCts;
        CancellationToken transitionToken = transitionCts.Token;
        SwitchPurposeButton.IsEnabled = true;
        SwitchPurposeButtonText.Text = "取消切换";
        string fromPreset = CurrentDeploymentPreset;
        string outcome = "canceled";
        bool admissionPaused = false;
        int restartCancellationHandled = 0;
        try
        {
            _host.PauseRequestAdmission();
            admissionPaused = true;
            if (!await _host.WaitForAdmittedRequestsIdleAsync(
                    TimeSpan.FromSeconds(30),
                    transitionToken))
            {
                throw new TimeoutException("等待在途 Web 请求结束超时");
            }

            DateTimeOffset externalWorkDeadline = DateTimeOffset.UtcNow.AddMinutes(30);
            while (_host.HasActiveMobileBackups || _host.HasActiveClipTasks)
            {
                if (DateTimeOffset.UtcNow >= externalWorkDeadline)
                    throw new TimeoutException("等待备份或剪辑任务结束超时");
                SwitchPurposeButtonText.Text = _host.HasActiveMobileBackups
                    ? "等待备份完成"
                    : "等待剪辑完成";
                if (_host.HasActiveMobileBackups)
                {
                    await _host.WaitForMobileBackupsAsync(transitionToken);
                }
                else
                {
                    await Task.Delay(250, transitionToken);
                }
            }
            transitionToken.ThrowIfCancellationRequested();
            if (_host.HasActiveMobileBackups || _host.HasActiveClipTasks)
            {
                throw new InvalidOperationException(
                    "切换用途前仍有备份或剪辑任务未完成");
            }
            if (!savePurpose())
            {
                outcome = "save-failed";
                _host.ResumeRequestAdmission();
                return false;
            }

            WorkstationNetwork.SetRestartCancellationCallback(() =>
            {
                if (Interlocked.Exchange(ref restartCancellationHandled, 1) != 0)
                    return;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    rollbackPurpose?.Invoke();
                    if (admissionPaused)
                        _host.ResumeRequestAdmission();
                    _purposeSwitchPending = false;
                    SwitchPurposeButton.IsEnabled = true;
                    SwitchPurposeButtonText.Text = "切换用途";
                    _modeTransitionGate.Exit();
                    ShowToast("重启已取消，用途未切换");
                }));
            });
            bool restarted = ApplicationRestart.RestartAfterPurposeChange(this);
            outcome = restarted ? "restart-requested" : "restart-failed";
            if (!restarted)
            {
                WorkstationNetwork.SetRestartCancellationCallback(null);
                rollbackPurpose?.Invoke();
                _host.ResumeRequestAdmission();
            }
            return restarted;
        }
        catch (OperationCanceledException)
        {
            outcome = "canceled";
            if (admissionPaused)
                _host.ResumeRequestAdmission();
            return false;
        }
        catch (Exception ex)
        {
            outcome = "failed";
            if (admissionPaused)
                _host.ResumeRequestAdmission();
            RuntimeLog.Error("ModeTransition", "Backup host purpose transition failed", ex);
            ShowToast(AppLanguage.Format(
                "切换用途失败：{0}",
                AppLanguage.Translate(ex.Message)));
            return false;
        }
        finally
        {
            RuntimeLog.Info(
                "ModeTransition",
                $"from={fromPreset} to={CurrentDeploymentPreset} outcome={outcome} mode=backup-host");
            if (!WorkstationNetwork.IsRestartPending)
            {
                WorkstationNetwork.SetRestartCancellationCallback(null);
                _purposeSwitchPending = false;
                SwitchPurposeButton.IsEnabled = true;
                SwitchPurposeButtonText.Text = "切换用途";
                _modeTransitionGate.Exit();
            }
            if (ReferenceEquals(_activePurposeSwitchCts, transitionCts))
                _activePurposeSwitchCts = null;
        }
    }

    private void CompleteDeploymentSetup()
    {
        if (_deploymentSetupPersisted)
            return;

        if (!WorkstationConfigStore.TryUpdate(
                config =>
                {
                    config.DeploymentPreset = DeploymentPresets.MobileBackupHost;
                    config.DeploymentSchemaVersion = DeploymentPresets.CurrentSchemaVersion;
                    config.WorkstationRole = WorkstationRoles.PrintStation;
                    AppConfig.MarkDeploymentSetupCompleted(config);
                },
                out AppConfig savedConfig,
                out _))
        {
            return;
        }

        _config.DeploymentPreset = savedConfig.DeploymentPreset;
        _config.DeploymentSchemaVersion = savedConfig.DeploymentSchemaVersion;
        _config.WorkstationRole = savedConfig.WorkstationRole;
        _config.FirstUseWizardCompleted = savedConfig.FirstUseWizardCompleted;
        _config.DeploymentSetupVersion = savedConfig.DeploymentSetupVersion;
        _config.RecordingSetupVersion = savedConfig.RecordingSetupVersion;
        _deploymentSetupPersisted = true;
    }
}
