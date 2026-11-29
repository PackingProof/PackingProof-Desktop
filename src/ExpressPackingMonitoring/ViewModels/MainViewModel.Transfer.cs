using System.IO;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using ExpressPackingMonitoring.Config;
using ExpressPackingMonitoring.Data;
using ExpressPackingMonitoring.Localization;
using ExpressPackingMonitoring.Logging;
using ExpressPackingMonitoring.Services;
using ExpressPackingMonitoring.UI;
using CommunityToolkit.Mvvm.Input;

namespace ExpressPackingMonitoring.ViewModels;

internal readonly record struct RecordingTransferCardState(
    string ShortStatusText,
    string DetailText);

public partial class MainViewModel
{
    private const int RecordingCacheCleanupBatchSize = 32;
    private static readonly TimeSpan RecordingCacheCleanupCoalesceDelay =
        TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RecordingCacheReconcileInterval =
        TimeSpan.FromHours(6);
    private RecordingTransferService? _recordingTransferService;
    private RecordingTransferQueueStore? _recordingTransferStore;
    private string _recordingTransferShortStatusText = "检查中";
    private string _recordingTransferStatusText = "正在检查待上传录像";
    private int _pendingRecordingTransferCount;
    private double _recordingTransferProgress;
    private string _lastRecordingTransferError = "";
    private string _boundHostOnlineStatusText = "检查中";
    private bool? _boundHostOnline;
    private TransferManagementWindow? _transferManagementWindow;
    private string _recordingCacheUsageText = "正在检查本地缓存";
    private string _recordingCacheStatusText = "本地缓存会在接近上限时自动清理";
    private double _recordingCacheUsagePercent;
    private bool _isRecordingCacheWarning;
    private bool _recordingCacheBlockedDialogShown;
    private int _recordingCacheEmergencyStopRequested;
    private readonly object _recordingTransferProgressGate = new();
    private readonly RecordingTransferProgressAccumulator
        _recordingTransferProgressAccumulator = new();
    private System.Windows.Threading.DispatcherTimer?
        _recordingTransferProgressTimer;
    private bool _recordingTransferProgressTimerRunning;
    private bool _recordingTransferProgressWakeScheduled;
    private int _recordingTransferSummaryRefreshRunning;
    private int _recordingTransferSummaryRefreshRequested;
    private int _recordingTransferRecentlyUploadedPending;
    private DateTime _lastRecordingWorkstationHeartbeatAt = DateTime.MinValue;
    private DateTime _nextRecordingWorkstationDiscoveryAt = DateTime.MinValue;
    private int _recordingWorkstationDiscoveryFailureCount;
    private int _recordingWorkstationHeartbeatInProgress;
    private bool _recordingHostNeedsRepair;
    private bool _recordingHostRepairPromptShown;
    private bool _recordingHostAwaitingApproval;
    private bool _recordingHostPausedByUser;
    private bool _recordingHostClientUpdateRequired;
    private bool _recordingHostUpdateRequired;
    private int _recordingCacheCleanupQueued;
    private int _recordingCacheCleanupPending;
    private readonly object _recordingCacheMaintenanceLock = new();
    private string _recordingCacheInventoryRoot = "";
    private bool _recordingCacheInventoryInitialized;
    private DateTime _lastRecordingCacheReconcileAt = DateTime.MinValue;

    public ICommand OpenBoundHostCommand { get; private set; } = null!;
    public ICommand RetryRecordingTransfersCommand { get; private set; } = null!;
    public ICommand ChangeBoundHostCommand { get; private set; } = null!;

    public bool IsRecordingWorkstation =>
        string.Equals(
            Config?.DeploymentPreset,
            DeploymentPresets.RecordingWorkstation,
            StringComparison.OrdinalIgnoreCase);

    public bool IsMainConnectionVisible =>
        ShouldShowMainConnection(Config, Capabilities);
    public string MainConnectionButtonText => GetMainConnectionButtonText(Config);
    public string MainConnectionButtonToolTip => ShouldManageBoundHostFromMainConnection(Config)
        ? "连接、绑定或管理保存电脑"
        : WorkstationStatusToolTip;

    public string RecordingTransferStatusText
    {
        get => _recordingTransferStatusText;
        private set { _recordingTransferStatusText = value; OnPropertyChanged(); }
    }

    public int PendingRecordingTransferCount
    {
        get => _pendingRecordingTransferCount;
        private set { _pendingRecordingTransferCount = value; OnPropertyChanged(); }
    }

    internal int ActiveRecordingTransferCount { get; private set; }

    public double RecordingTransferProgress
    {
        get => _recordingTransferProgress;
        private set { _recordingTransferProgress = value; OnPropertyChanged(); }
    }

    public string LastRecordingTransferError
    {
        get => _lastRecordingTransferError;
        private set { _lastRecordingTransferError = value; OnPropertyChanged(); }
    }

    public string BoundHostAddress => Config?.LastKnownHostAddress ?? "";
    public string BoundHostNameDisplay
    {
        get
        {
            string name = Config?.LastKnownHostNodeName?.Trim() ?? "";
            if (name.Length > 0)
                return name;
            return string.IsNullOrWhiteSpace(BoundHostAddress)
                ? "尚未绑定备份主机"
                : "已绑定主机";
        }
    }

    public string RecordingTransferShortStatusText
    {
        get => _recordingTransferShortStatusText;
        private set { _recordingTransferShortStatusText = value; OnPropertyChanged(); }
    }

    public string BoundHostDisplay
    {
        get
        {
            string name = Config?.LastKnownHostNodeName?.Trim() ?? "";
            string address = BoundHostAddress;
            return name.Length == 0 ? address : $"{name} · {address}";
        }
    }

    public string BoundHostOnlineStatusText
    {
        get => _boundHostOnlineStatusText;
        private set { _boundHostOnlineStatusText = value; OnPropertyChanged(); }
    }

    private void InitializeRecordingTransfers()
    {
        OpenBoundHostCommand = new RelayCommand(OpenBoundHost);
        RetryRecordingTransfersCommand = new RelayCommand(RetryRecordingTransfers);
        ChangeBoundHostCommand = new RelayCommand(() => ChangeBoundHost());
        if (!IsRecordingWorkstation || _db == null)
            return;

        try
        {
            _recordingTransferStore = new RecordingTransferQueueStore(_dbFilePath);
            _recordingTransferService = new RecordingTransferService(
                _recordingTransferStore,
                _db,
                () => Config,
                hostAddressChanged: PersistResolvedRecordingHost,
                photoStore: PhotoStore);
            InitializeRecordingTransferProgressUi();
            _recordingTransferService.ProgressChanged += OnRecordingTransferProgressChanged;
            _recordingTransferService.HostHealthChanged += OnRecordingTransferHostHealthChanged;
            _recordingTransferService.Start();
            RefreshRecordingTransferSummary();
            RunRecordingCacheCleanup();
        }
        catch (Exception ex)
        {
            RuntimeLog.Error("RecordingTransfer", "Transfer service startup failed", ex);
            RecordingTransferShortStatusText = "上传失败";
            RecordingTransferStatusText = "上传启动失败，录像保留在本机";
            LastRecordingTransferError = ex.Message;
        }
    }

    private void OpenBoundHost()
    {
        if (!IsRecordingWorkstation || string.IsNullOrWhiteSpace(Config.LastKnownHostAddress))
        {
            ShowToast("尚未绑定备份主机", ToastSeverity.Warning);
            return;
        }
        string url = MobileConnectionService.BuildAccessUrl(
            Config.LastKnownHostAddress,
            requireAccessKey: true,
            Config.LastKnownHostAccessKey);
        if (!WorkstationNetwork.TryOpenUrl(url, out string error))
            AppDialog.Error(null, error, "打开主机录像失败");
    }

    private void RetryRecordingTransfers()
    {
        _recordingTransferService?.RequestCompletedRecordingsScan();
        _recordingTransferService?.RetryNow();
        RecordingTransferShortStatusText = "检查中";
        RecordingTransferStatusText = "正在重新连接";
    }

    public bool IsRecordingUploadPaused => Config.RecordingUploadPaused;

    public string RecordingUploadPauseButtonText =>
        AppLanguage.Get(IsRecordingUploadPaused ? "继续上传" : "暂停上传");

    internal async Task<bool> ToggleRecordingUploadPauseAsync()
    {
        if (!IsRecordingWorkstation)
            return false;
        bool paused = !Config.RecordingUploadPaused;
        (AppConfig Saved, string Error, bool Succeeded) result = await Task.Run(
            () =>
            {
                bool succeeded = WorkstationConfigStore.TryUpdate(
                    config => config.RecordingUploadPaused = paused,
                    out AppConfig saved,
                    out string error);
                return (saved, error, succeeded);
            });
        if (!result.Succeeded)
        {
            ShowToast(
                AppLanguage.Format("保存上传状态失败：{0}", result.Error),
                ToastSeverity.Warning);
            return false;
        }

        Config.RecordingUploadPaused = result.Saved.RecordingUploadPaused;
        _recordingHostPausedByUser = result.Saved.RecordingUploadPaused;
        LastRecordingTransferError = result.Saved.RecordingUploadPaused
            ? AppLanguage.Get("已暂停")
            : AppLanguage.Get("正在重新连接");
        _recordingTransferService?.SetUploadPaused(result.Saved.RecordingUploadPaused);
        if (!result.Saved.RecordingUploadPaused)
            _recordingTransferService?.RequestCompletedRecordingsScan();
        OnPropertyChanged(nameof(IsRecordingUploadPaused));
        OnPropertyChanged(nameof(RecordingUploadPauseButtonText));
        RefreshRecordingTransferSummary();
        ShowToast(
            AppLanguage.Get(Config.RecordingUploadPaused
                ? "已暂停"
                : "继续上传"),
            ToastSeverity.Information);
        return true;
    }

    public string RecordingCacheUsageText
    {
        get => _recordingCacheUsageText;
        private set { _recordingCacheUsageText = value; OnPropertyChanged(); }
    }

    public string RecordingCacheStatusText
    {
        get => _recordingCacheStatusText;
        private set { _recordingCacheStatusText = value; OnPropertyChanged(); }
    }

    public double RecordingCacheUsagePercent
    {
        get => _recordingCacheUsagePercent;
        private set { _recordingCacheUsagePercent = value; OnPropertyChanged(); }
    }

    public bool IsRecordingCacheWarning
    {
        get => _isRecordingCacheWarning;
        private set { _isRecordingCacheWarning = value; OnPropertyChanged(); }
    }

    private void QueueRecordingWorkstationHeartbeat(bool force = false)
    {
        if (!IsRecordingWorkstation
            || string.IsNullOrWhiteSpace(Config.LastKnownHostAddress)
            || string.IsNullOrWhiteSpace(Config.NodeId))
            return;
        DateTime now = DateTime.UtcNow;
        if (!force
            && now - _lastRecordingWorkstationHeartbeatAt < TimeSpan.FromSeconds(15))
            return;
        if (Interlocked.Exchange(ref _recordingWorkstationHeartbeatInProgress, 1) != 0)
            return;

        if (force)
            _nextRecordingWorkstationDiscoveryAt = DateTime.MinValue;
        _lastRecordingWorkstationHeartbeatAt = now;
        _ = SendRecordingWorkstationHeartbeatAsync();
    }

    private void QueueVideoDurationBackfill()
    {
        VideoDatabase? database = _db;
        if (database == null)
            return;

        CancellationToken cancellationToken = _cts?.Token ?? CancellationToken.None;
        _ = Task.Run(async () =>
        {
            try
            {
                var service = new VideoDurationBackfillService(database);
                VideoDurationBackfillResult result =
                    await service.RunOnceAsync(cancellationToken).ConfigureAwait(false);
                if (result.Updated > 0)
                {
                    RuntimeLog.Info(
                        "DurationBackfill",
                        $"启动时长修复完成：updated={result.Updated}, missing={result.Missing}, failed={result.Failed}");
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                RuntimeLog.Warn("DurationBackfill", $"启动时长修复失败：{ex.Message}");
            }
        }, cancellationToken);
    }

    private async Task SendRecordingWorkstationHeartbeatAsync()
    {
        try
        {
            RecordingWorkstationHeartbeatResult heartbeat =
                await WorkstationNetwork.SendRecordingWorkstationHeartbeatAsync(
                Config.LastKnownHostAddress,
                Config.NodeId,
                Config.NodeName,
                Config.WebServerPort,
                connected: true,
                nicknameCustomized: Config.NodeNameCustomized,
                accessKey: Config.LastKnownHostAccessKey,
                authVersion: Config.LastKnownHostBackupAuthVersion);
            if (heartbeat.Online)
            {
                _recordingWorkstationDiscoveryFailureCount = 0;
                _nextRecordingWorkstationDiscoveryAt = DateTime.MinValue;
            }
            else if (heartbeat.NeedsUpgrade)
            {
                string reason = AppLanguage.Get("备份主机要求更新当前电脑，更新后会自动继续备份");
                _recordingTransferService?.RequireClientUpgrade(reason);
            }
            else if (DateTime.UtcNow >= _nextRecordingWorkstationDiscoveryAt)
            {
                PackingProofNodeInfo? resolvedHost = await WorkstationNetwork.FindHostByNodeIdAsync(
                    Config.LastKnownHostNodeId,
                    Config.LastKnownHostAddress,
                    Config.WebServerPort);
                if (resolvedHost != null
                    && !string.Equals(
                        WorkstationNetwork.NormalizeAddress(resolvedHost.Address),
                        WorkstationNetwork.NormalizeAddress(Config.LastKnownHostAddress),
                        StringComparison.OrdinalIgnoreCase))
                {
                    PersistResolvedRecordingHost(resolvedHost);
                    heartbeat = await WorkstationNetwork.SendRecordingWorkstationHeartbeatAsync(
                        resolvedHost.Address,
                        Config.NodeId,
                        Config.NodeName,
                        Config.WebServerPort,
                        connected: true,
                        nicknameCustomized: Config.NodeNameCustomized,
                        accessKey: Config.LastKnownHostAccessKey,
                        authVersion: Config.LastKnownHostBackupAuthVersion);
                }

                if (heartbeat.Online)
                {
                    _recordingWorkstationDiscoveryFailureCount = 0;
                    _nextRecordingWorkstationDiscoveryAt = DateTime.MinValue;
                }
                else
                {
                    _recordingWorkstationDiscoveryFailureCount = Math.Min(
                        _recordingWorkstationDiscoveryFailureCount + 1,
                        5);
                    int backoffSeconds = 15 * (1 << Math.Min(
                        _recordingWorkstationDiscoveryFailureCount - 1,
                        4));
                    _nextRecordingWorkstationDiscoveryAt = DateTime.UtcNow.AddSeconds(backoffSeconds);
                }
            }
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (_isDisposed) return;
                if (heartbeat.Online)
                    ApplyAssignedComputerNickname(heartbeat.AssignedDisplayName);
                bool transportPaused = _recordingTransferService?.GetHostHealth().State
                    is HostConnectionState.Offline
                        or HostConnectionState.AwaitingApproval
                        or HostConnectionState.ClientUpdateRequired
                        or HostConnectionState.HostUpdateRequired
                        or HostConnectionState.StorageBlocked
                        or HostConnectionState.WriteBusy;
                if (heartbeat.NeedsRepair)
                {
                    _recordingHostNeedsRepair = true;
                    _boundHostOnline = false;
                    BoundHostOnlineStatusText = "需要重新连接";
                    if (!_recordingHostRepairPromptShown)
                    {
                        _recordingHostRepairPromptShown = true;
                        ShowToast(
                            "备份主机已解除本机配对，请重新连接",
                            ToastSeverity.Warning);
                    }
                }
                else if (heartbeat.NeedsUpgrade)
                {
                    _boundHostOnline = false;
                    BoundHostOnlineStatusText = AppLanguage.Get("需要更新电脑端");
                }
                else if (!transportPaused)
                {
                    if (heartbeat.Online)
                    {
                        _recordingHostNeedsRepair = false;
                        _recordingHostRepairPromptShown = false;
                    _recordingHostAwaitingApproval = false;
                    }
                    BoundHostOnlineStatusText = heartbeat.Online ? "在线" : "离线";
                    _boundHostOnline = heartbeat.Online;
                }
                RefreshRecordingTransferSummary();
            });
        }
        finally
        {
            Interlocked.Exchange(ref _recordingWorkstationHeartbeatInProgress, 0);
        }
    }

    private void ChangeBoundHost(Window? owner = null)
    {
        if (!IsRecordingWorkstation) return;

        var window = new ViewerClientWindow(
            Config,
            DeploymentPresets.RecordingWorkstation);
        Window? dialogOwner = owner ?? Application.Current?.MainWindow;
        if (dialogOwner != null)
            window.Owner = dialogOwner;
        if (window.ShowDialog() == true)
        {
            OnPropertyChanged(nameof(BoundHostAddress));
            OnPropertyChanged(nameof(BoundHostNameDisplay));
            OnPropertyChanged(nameof(BoundHostDisplay));
            RetryRecordingTransfers();
        }
    }

    private void ApplyAssignedComputerNickname(string? assignedDisplayName)
    {
        if (!ShouldApplyAssignedComputerNickname(
                assignedDisplayName,
                Config.NodeNameCustomized,
                Config.NodeName))
        {
            return;
        }

        string name = assignedDisplayName!.Trim();
        if (!WorkstationConfigStore.TryUpdate(
                config =>
                {
                    if (string.Equals(config.NodeId, Config.NodeId, StringComparison.OrdinalIgnoreCase))
                        config.NodeName = name;
                },
                out AppConfig saved,
                out _)
            || !string.Equals(saved.NodeId, Config.NodeId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Config.NodeName = saved.NodeName;
        Config.NodeNameCustomized = saved.NodeNameCustomized;
        OnPropertyChanged(nameof(ComputerDisplayName));
    }

    /// <summary>
    /// 主机分配的自动昵称能不能落到本机配置上。用户在本机改过名字（NodeNameCustomized）
    /// 后就不再接受：否则主机还没收到"已自定义"的心跳时发来的"电脑N"会把用户改的名字悄悄刷回去。
    /// </summary>
    internal static bool ShouldApplyAssignedComputerNickname(
        string? assignedDisplayName,
        bool localNameCustomized,
        string? currentName)
    {
        if (localNameCustomized)
            return false;

        string name = assignedDisplayName?.Trim() ?? "";
        return name.Length is >= 1 and <= 20
            && !name.Any(char.IsControl)
            && !string.Equals(name, currentName ?? "", StringComparison.Ordinal);
    }

    internal static bool ShouldPromptRecordingWorkstationHostBinding(AppConfig? config) =>
        string.Equals(
            DeploymentPresets.Normalize(config?.DeploymentPreset),
            DeploymentPresets.RecordingWorkstation,
            StringComparison.Ordinal)
        && (string.IsNullOrWhiteSpace(config?.LastKnownHostNodeId)
            || string.IsNullOrWhiteSpace(config.LastKnownHostAddress)
            || string.IsNullOrWhiteSpace(config.LastKnownHostAccessKey)
            || config.LastKnownHostBackupAuthVersion
                < BackupRequestAuthentication.CurrentVersion)
        && string.IsNullOrWhiteSpace(
            config?.LastRecordingHostApprovalFailureCode);

    private async Task RunRecordingWorkstationHostBindingPromptIfNeededAsync(Window owner)
    {
        if (_isDisposed || !ShouldPromptRecordingWorkstationHostBinding(Config))
            return;

        Task<bool>? startupTask = _webServerStartupTask;
        if (startupTask != null)
        {
            bool lanReady;
            try
            {
                lanReady = await startupTask;
            }
            catch
            {
                return;
            }

            if (!lanReady)
                return;
        }

        if (_isDisposed || !ShouldPromptRecordingWorkstationHostBinding(Config))
            return;

        ChangeBoundHost(owner);
    }

    internal static bool ShouldShowMainConnection(AppConfig? config)
    {
        string preset = DeploymentPresets.Normalize(config?.DeploymentPreset);
        return preset == DeploymentPresets.RecordingHost
            || preset == DeploymentPresets.RecordingWorkstation;
    }

    internal static bool ShouldShowMainConnection(
        AppConfig? config,
        SettingsCapabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        if (!ShouldShowMainConnection(config))
            return false;
        return capabilities.CanUseTransferManagement;
    }

    internal static bool ShouldManageBoundHostFromMainConnection(AppConfig? config) =>
        string.Equals(
            DeploymentPresets.Normalize(config?.DeploymentPreset),
            DeploymentPresets.RecordingWorkstation,
            StringComparison.Ordinal);

    internal static string GetMainConnectionButtonText(AppConfig? config) =>
        DeploymentPresets.Normalize(config?.DeploymentPreset) switch
        {
            DeploymentPresets.RecordingWorkstation => "管理备份主机",
            DeploymentPresets.RecordingHost or DeploymentPresets.MobileBackupHost => "连接手机/电脑",
            _ => "连接备份主机"
        };

    public void ShowMainConnection(Window? owner = null)
    {
        if (ShouldManageBoundHostFromMainConnection(Config))
        {
            ChangeBoundHost(owner);
            return;
        }

        if (ShouldShowMainConnection(Config, Capabilities))
            ShowMobileConnection(owner);
    }

    public void OpenTransferManagement(Window? owner = null)
    {
        if (_isDisposed || _db == null)
            return;
        if (_transferManagementWindow is { IsLoaded: true } existing)
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        TransferManagementMode mode = IsRecordingWorkstation
            ? TransferManagementMode.RecordingTransfer
            : TransferManagementMode.HostDevices;
        if (mode == TransferManagementMode.RecordingTransfer
            && _recordingTransferStore == null)
        {
            ShowToast("上传服务尚未准备完成", ToastSeverity.Warning);
            return;
        }
        if (mode == TransferManagementMode.HostDevices && _webServer == null)
        {
            ShowToast("手机/电脑备份服务尚未准备完成", ToastSeverity.Warning);
            return;
        }

        var service = new TransferManagementSnapshotService(
            mode,
            Config,
            _db,
            _webServer,
            _recordingTransferStore,
            _recordingTransferService,
            () => IsRecordingWorkstation
                ? _recordingTransferService?.GetHostHealth()
                : null);
        var window = new TransferManagementWindow(
            service,
            isUploadPaused: () => IsRecordingWorkstation && IsRecordingUploadPaused,
            toggleUploadPause: ToggleRecordingUploadPauseAsync,
            config: Config,
            isRecording: () => IsRecording,
            canCheckForUpdates: true)
        {
            Owner = owner ?? Application.Current?.MainWindow
        };
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_transferManagementWindow, window))
                _transferManagementWindow = null;
        };
        _transferManagementWindow = window;
        window.Show();
    }

    private void OnRecordingTransferProgressChanged(RecordingTransferProgress progress)
    {
        if (_isDisposed)
            return;
        _recordingTransferProgressAccumulator.Accept(progress);
        bool scheduleWake = false;
        lock (_recordingTransferProgressGate)
        {
            if (!_recordingTransferProgressTimerRunning
                && !_recordingTransferProgressWakeScheduled)
            {
                _recordingTransferProgressWakeScheduled = true;
                scheduleWake = true;
            }
        }
        if (!scheduleWake)
            return;

        if (Application.Current?.Dispatcher is not { } dispatcher)
        {
            lock (_recordingTransferProgressGate)
                _recordingTransferProgressWakeScheduled = false;
            return;
        }
        dispatcher.BeginInvoke(
            new Action(StartRecordingTransferProgressTimer),
            System.Windows.Threading.DispatcherPriority.Background);
    }

    private void OnRecordingTransferHostHealthChanged(
        RecordingTransferHostHealth health)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (_isDisposed)
                return;
            _boundHostOnline = ResolveBoundHostOnlineAfterHealth(
                _boundHostOnline,
                health.State);
            _recordingHostAwaitingApproval =
                health.State == HostConnectionState.AwaitingApproval;
            _recordingHostPausedByUser =
                health.State == HostConnectionState.PausedByUser;
            _recordingHostClientUpdateRequired =
                health.State == HostConnectionState.ClientUpdateRequired;
            _recordingHostUpdateRequired =
                health.State == HostConnectionState.HostUpdateRequired;
            BoundHostOnlineStatusText = ResolveBoundHostOnlineStatusText(
                _boundHostOnline,
                IsReconnectRequiredError(health.Reason),
                health.State == HostConnectionState.AwaitingApproval,
                health.State == HostConnectionState.ClientUpdateRequired,
                health.State == HostConnectionState.HostUpdateRequired);
            LastRecordingTransferError = health.Reason;
            RefreshRecordingTransferSummary();
        });
    }

    internal void NotifyRecordingHostApprovalStateChanged()
    {
        _recordingTransferService?.Wake();
        RefreshRecordingTransferSummary();
    }

    private void InitializeRecordingTransferProgressUi()
    {
        if (Application.Current?.Dispatcher is not { } dispatcher)
            return;

        _recordingTransferProgressTimer =
            new System.Windows.Threading.DispatcherTimer(
                System.Windows.Threading.DispatcherPriority.Background,
                dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(200)
            };
        _recordingTransferProgressTimer.Tick +=
            RecordingTransferProgressTimer_Tick;
    }

    private void StartRecordingTransferProgressTimer()
    {
        bool shouldStart;
        lock (_recordingTransferProgressGate)
        {
            _recordingTransferProgressWakeScheduled = false;
            shouldStart = !_isDisposed
                && !_recordingTransferProgressTimerRunning
                && _recordingTransferProgressAccumulator.HasPending;
            if (shouldStart)
                _recordingTransferProgressTimerRunning = true;
        }
        if (shouldStart)
            _recordingTransferProgressTimer?.Start();
    }

    private void RecordingTransferProgressTimer_Tick(object? sender, EventArgs e)
    {
        RecordingTransferProgressUpdate? update =
            _recordingTransferProgressAccumulator.Take();
        if (update != null && !_isDisposed)
        {
            RecordingTransferProgress = update.Progress.TotalBytes <= 0
                ? 0
                : Math.Clamp(
                    update.Progress.SentBytes
                    * 100d
                    / update.Progress.TotalBytes,
                    0,
                    100);
            if (update.Error.Length > 0)
                LastRecordingTransferError = update.Error;
            RefreshRecordingTransferSummary(recentlyUploaded: update.Uploaded);
            if (update.Uploaded)
                RunRecordingCacheCleanup();
        }

        bool keepRunning;
        lock (_recordingTransferProgressGate)
        {
            keepRunning = !_isDisposed
                && _recordingTransferProgressAccumulator.HasPending;
            if (!keepRunning)
                _recordingTransferProgressTimerRunning = false;
        }
        if (!keepRunning)
            _recordingTransferProgressTimer?.Stop();
    }

    private void RefreshRecordingTransferSummary(bool recentlyUploaded = false)
    {
        if (recentlyUploaded)
            Interlocked.Exchange(ref _recordingTransferRecentlyUploadedPending, 1);
        if (_isDisposed || _recordingTransferStore == null)
            return;

        Interlocked.Exchange(ref _recordingTransferSummaryRefreshRequested, 1);
        if (Interlocked.CompareExchange(
                ref _recordingTransferSummaryRefreshRunning,
                1,
                0) != 0)
        {
            return;
        }

        _ = Task.Run(RefreshRecordingTransferSummaryLoopAsync);
    }

    private async Task RefreshRecordingTransferSummaryLoopAsync()
    {
        try
        {
            while (!_isDisposed
                   && Volatile.Read(ref _recordingTransferSummaryRefreshRequested) != 0)
            {
                Interlocked.Exchange(ref _recordingTransferSummaryRefreshRequested, 0);
                RecordingTransferQueueStore? store = _recordingTransferStore;
                if (store == null)
                    return;

                RecordingTransferSummary summary;
                try
                {
                    // 上传队列是独立 SQLite 连接。录像转换或主库写入繁忙时，
                    // 不能在 UI 线程等待数据库锁，否则摄像头预览和扫码会一起冻结。
                    summary = store.GetSummary();
                }
                catch (Exception ex)
                {
                    RuntimeLog.Warn(
                        "RecordingTransfer",
                        $"Transfer summary refresh failed: {ex.Message}");
                    return;
                }

                bool recentlyUploaded =
                    Interlocked.Exchange(
                        ref _recordingTransferRecentlyUploadedPending,
                        0) != 0;
                if (Application.Current?.Dispatcher is not { } dispatcher)
                    return;
                await dispatcher.InvokeAsync(() =>
                {
                    if (!_isDisposed)
                        ApplyRecordingTransferSummary(summary, recentlyUploaded);
                });
            }
        }
        finally
        {
            Volatile.Write(ref _recordingTransferSummaryRefreshRunning, 0);
            if (!_isDisposed
                && Volatile.Read(ref _recordingTransferSummaryRefreshRequested) != 0
                && Interlocked.CompareExchange(
                    ref _recordingTransferSummaryRefreshRunning,
                    1,
                    0) == 0)
            {
                _ = Task.Run(RefreshRecordingTransferSummaryLoopAsync);
            }
        }
    }

    private void ApplyRecordingTransferSummary(
        RecordingTransferSummary summary,
        bool recentlyUploaded)
    {
        PendingRecordingTransferCount =
            summary.PendingCount + summary.UploadingCount + summary.FailedCount;
        ActiveRecordingTransferCount =
            summary.PendingCount + summary.UploadingCount;
        LastRecordingTransferError = _recordingHostPausedByUser
            ? AppLanguage.Get("已暂停")
            : summary.LastError;
        bool requiresReconnect = _recordingHostNeedsRepair
            || IsReconnectRequiredError(summary.LastError);
        RecordingTransferCardState cardState = BuildRecordingTransferCardState(
            summary.PendingCount,
            summary.UploadingCount,
            summary.FailedCount,
            summary.AbandonedCount,
            RecordingTransferProgress,
            string.Equals(BoundHostOnlineStatusText, "离线", StringComparison.Ordinal),
            recentlyUploaded,
            requiresReconnect,
            hostAwaitingApproval: _recordingHostAwaitingApproval,
            pausedByUser: _recordingHostPausedByUser,
            clientUpdateRequired: _recordingHostClientUpdateRequired,
            hostUpdateRequired: _recordingHostUpdateRequired);
        RecordingTransferShortStatusText = cardState.ShortStatusText;
        RecordingTransferStatusText = cardState.DetailText;
    }

    private void PersistResolvedRecordingHost(PackingProofNodeInfo node)
    {
        if (!string.Equals(
                node.NodeId,
                Config.LastKnownHostNodeId,
                StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!WorkstationConfigStore.TryUpdate(
                config =>
                {
                    if (string.Equals(
                            config.LastKnownHostNodeId,
                            node.NodeId,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        config.LastKnownHostAddress = node.Address;
                        config.LastKnownHostNodeName = node.NodeName;
                    }
                },
                out AppConfig saved,
                out _)
            || !string.Equals(
                saved.LastKnownHostNodeId,
                node.NodeId,
                StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (_isDisposed
                || !string.Equals(
                    Config.LastKnownHostNodeId,
                    node.NodeId,
                    StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Config.LastKnownHostAddress = saved.LastKnownHostAddress;
            Config.LastKnownHostNodeName = saved.LastKnownHostNodeName;
            OnPropertyChanged(nameof(BoundHostAddress));
            OnPropertyChanged(nameof(BoundHostNameDisplay));
            OnPropertyChanged(nameof(BoundHostDisplay));
            _recordingTransferService?.RequestCompletedRecordingsScan();
            QueueRecordingWorkstationHeartbeat(force: true);
        });
    }

    internal static bool IsReconnectRequiredError(string? error) =>
        !string.IsNullOrWhiteSpace(error)
        && (error.Contains("设备令牌无效", StringComparison.Ordinal)
            || error.Contains("重新连接备份主机", StringComparison.Ordinal)
            || error.Contains("未允许本机连接", StringComparison.Ordinal));

    internal static bool? ResolveBoundHostOnlineAfterHealth(
        bool? currentOnline,
        HostConnectionState state) =>
        state switch
        {
            HostConnectionState.Online => true,
            HostConnectionState.Offline
                or HostConnectionState.AwaitingApproval
                or HostConnectionState.ClientUpdateRequired
                or HostConnectionState.HostUpdateRequired
                or HostConnectionState.StorageBlocked
                or HostConnectionState.WriteBusy => false,
            HostConnectionState.PausedByUser => currentOnline,
            _ => null
        };

    internal static string ResolveBoundHostOnlineStatusText(
        bool? online,
        bool requiresReconnect,
        bool awaitingApproval,
        bool clientUpdateRequired = false,
        bool hostUpdateRequired = false) =>
        requiresReconnect
            ? AppLanguage.Get("需要重新连接")
            : clientUpdateRequired
                ? AppLanguage.Get("需要更新电脑端")
            : hostUpdateRequired
                ? AppLanguage.Get("需要更新备份主机")
            : awaitingApproval
                ? AppLanguage.Get("等待授权")
                : online switch
                {
                    true => "在线",
                    false => "离线",
                    _ => "检查中"
                };

    internal static RecordingTransferCardState BuildRecordingTransferCardState(
        int pendingCount,
        int uploadingCount,
        int failedCount,
        int abandonedCount,
        double progress,
        bool hostOffline,
        bool recentlyUploaded,
        bool requiresReconnect = false,
        bool hostAwaitingApproval = false,
        bool pausedByUser = false,
        bool clientUpdateRequired = false,
        bool hostUpdateRequired = false)
    {
        int totalCount = Math.Max(0, pendingCount)
            + Math.Max(0, uploadingCount)
            + Math.Max(0, failedCount);
        // 停止重试的录像不占卡片状态，只并进现有明细，避免多出一种卡片口径。
        string stoppedSuffix = abandonedCount > 0
            ? AppLanguage.Format(" · {0} 个已停止上传", abandonedCount)
            : "";
        if (pausedByUser)
        {
            return new RecordingTransferCardState(
                AppLanguage.Get("已暂停"),
                totalCount > 0
                    ? AppLanguage.Format(
                        "已暂停，{0} 个上传任务保存在本机",
                        totalCount)
                    : AppLanguage.Get("已暂停，暂无待上传任务"));
        }
        if (uploadingCount > 0)
        {
            return new RecordingTransferCardState(
                AppLanguage.Get("上传中"),
                AppLanguage.Format(
                    "正在上传 {0}% · 共 {1} 个待上传{2}",
                    Math.Clamp(progress, 0, 100).ToString(
                        "F0",
                        CultureInfo.CurrentCulture),
                    totalCount,
                    stoppedSuffix));
        }

        if (requiresReconnect)
        {
            return new RecordingTransferCardState(
                AppLanguage.Get("需要重新连接"),
                AppLanguage.Get("需要重新连接备份主机，文件仍保存在本机"));
        }

        if (clientUpdateRequired)
        {
            return new RecordingTransferCardState(
                AppLanguage.Get("需要更新电脑端"),
                AppLanguage.Get("当前电脑版本过低，请更新后再备份"));
        }

        if (hostUpdateRequired)
        {
            return new RecordingTransferCardState(
                AppLanguage.Get("需要更新备份主机"),
                AppLanguage.Get("备份主机版本过低，请先在主机上更新后继续备份"));
        }

        if (hostAwaitingApproval && totalCount > 0)
        {
            return new RecordingTransferCardState(
                AppLanguage.Get("等待授权"),
                AppLanguage.Get("等待主机允许连接，文件仍保存在本机"));
        }

        if (totalCount > 0)
        {
            return new RecordingTransferCardState(
                AppLanguage.Get("待上传"),
                hostOffline
                    ? AppLanguage.Format(
                        "{0} 个上传任务已保存在本机，联网后自动上传{1}",
                        totalCount,
                        stoppedSuffix)
                    : failedCount > 0
                        ? AppLanguage.Format(
                            "{0} 个上传任务稍后自动重试{1}，文件仍保存在本机",
                            totalCount,
                            stoppedSuffix)
                        : AppLanguage.Format(
                            "{0} 个上传任务等待上传{1}",
                            totalCount,
                            stoppedSuffix));
        }

        // 只剩停止重试的任务时沿用"上传失败"口径：不显示出来用户会以为已经传完了。
        if (abandonedCount > 0)
        {
            return new RecordingTransferCardState(
                AppLanguage.Get("上传失败"),
                AppLanguage.Format(
                    "{0} 个上传任务已停止上传，请查看失败原因后重试",
                    abandonedCount));
        }

        return new RecordingTransferCardState(
            AppLanguage.Get("已完成"),
            AppLanguage.Get(recentlyUploaded
                ? "最近上传已完成"
                : "暂无待上传任务"));
    }

    private void RunRecordingCacheCleanup()
    {
        if (!IsRecordingWorkstation)
            return;
        Interlocked.Exchange(ref _recordingCacheCleanupPending, 1);
        if (Interlocked.Exchange(ref _recordingCacheCleanupQueued, 1) != 0)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                CancellationToken token = _cts?.Token ?? CancellationToken.None;
                while (!_isDisposed
                       && Interlocked.Exchange(ref _recordingCacheCleanupPending, 0) != 0)
                {
                    await Task.Delay(RecordingCacheCleanupCoalesceDelay, token)
                        .ConfigureAwait(false);
                    if (_isDisposed)
                        break;
                    RecordingCacheMaintenanceResult result =
                        RunRecordingCacheMaintenance(
                            RecordingWorkstationCachePolicy
                                .RecordingAndPackagingHeadroomBytes);
                    if (RecordingWorkstationCachePolicy
                            .ShouldDeleteVerifiedCacheImmediately(
                                Config.RecordingCachePolicy)
                        && result.CleanedCount >= RecordingCacheCleanupBatchSize)
                    {
                        Interlocked.Exchange(
                            ref _recordingCacheCleanupPending,
                            1);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                Interlocked.Exchange(ref _recordingCacheCleanupQueued, 0);
                if (!_isDisposed
                    && Volatile.Read(ref _recordingCacheCleanupPending) != 0)
                {
                    RunRecordingCacheCleanup();
                }
            }
        });
    }

    private RecordingCacheMaintenanceResult RunRecordingCacheMaintenance(
        long requiredHeadroomBytes,
        bool forceReconcile = false)
    {
        if (!IsRecordingWorkstation || _recordingTransferStore == null || _db == null)
            return RecordingCacheMaintenanceResult.Unavailable("本地缓存服务尚未准备好");

        lock (_recordingCacheMaintenanceLock)
        {
            try
            {
                StorageLocation location =
                    RecordingWorkstationCachePolicy.GetConfiguredLocation(Config)
                    ?? throw new IOException(
                        AppLanguage.Get("尚未设置本地缓存位置"));
                string cachePath = Path.GetFullPath(location.Path);
                if (!Directory.Exists(cachePath))
                    throw new DirectoryNotFoundException(
                        AppLanguage.Get("本地缓存位置不存在，请重新选择"));
                string? root = Path.GetPathRoot(cachePath);
                if (string.IsNullOrWhiteSpace(root))
                    throw new IOException("无法确定本地缓存所在磁盘");
                var drive = new DriveInfo(root);
                if (!drive.IsReady)
                    throw new IOException("本地缓存所在磁盘未就绪");

                bool inventoryRootChanged =
                    _recordingCacheInventoryInitialized
                    && !string.Equals(
                        _recordingCacheInventoryRoot,
                        cachePath,
                        StringComparison.OrdinalIgnoreCase);
                if (forceReconcile || inventoryRootChanged)
                {
                    ReconcileRecordingCacheInventory(cachePath);
                }
                else if (!_recordingCacheInventoryInitialized)
                {
                    long existingInventoryBytes =
                        _db.GetLocalVideoFileInventoryBytes(cachePath);
                    if (existingInventoryBytes > 0)
                    {
                        _recordingCacheInventoryRoot = cachePath;
                        _recordingCacheInventoryInitialized = true;
                        _lastRecordingCacheReconcileAt = DateTime.Now;
                        RuntimeLog.Info(
                            "RecordingTransfer",
                            $"Cache inventory reused from database bytes={existingInventoryBytes}, root={cachePath}");
                    }
                    else
                    {
                        ReconcileRecordingCacheInventory(cachePath);
                    }
                }
                else if (!IsRecording
                    && DateTime.Now - _lastRecordingCacheReconcileAt
                    >= RecordingCacheReconcileInterval)
                {
                    ReconcileRecordingCacheInventory(cachePath);
                }

                long cacheBytes = GetRecordingCacheInventoryBytes(cachePath);
                long configuredLimitBytes =
                    Math.Max(1L, Config.RecordingCacheMaxGB)
                    * StorageSpacePolicy.BytesPerGiB;
                long reserveBytes =
                    StorageSpacePolicy.GetEffectiveReserveBytes(location, drive);
                RecordingCacheSpaceSnapshot snapshot =
                    RecordingWorkstationCachePolicy.CalculateSpace(
                        cacheBytes,
                        configuredLimitBytes,
                        drive.AvailableFreeSpace,
                        reserveBytes);
                bool deleteVerifiedImmediately =
                    RecordingWorkstationCachePolicy
                        .ShouldDeleteVerifiedCacheImmediately(
                            Config.RecordingCachePolicy);
                TransferCleanupResult mixedCleanup =
                    CleanupVerifiedTransfers(
                        cachePath,
                        location,
                        drive,
                        snapshot,
                        requiredHeadroomBytes,
                        deleteVerifiedImmediately);
                if (mixedCleanup.CleanedCount > 0)
                {
                    snapshot = mixedCleanup.Snapshot;
                    drive = new DriveInfo(root);
                    RuntimeLog.Info(
                        "RecordingTransfer",
                        $"Mixed verified transfer cleanup count={mixedCleanup.CleanedCount}, bytes={mixedCleanup.CleanedBytes}");
                }

                var verifiedTasksByPath =
                    new Dictionary<string, List<RecordingTransferTask>>(
                        StringComparer.OrdinalIgnoreCase);
                var cleanupGroupsById =
                    new Dictionary<long, IReadOnlyList<RecordingTransferTask>>();
                var verifiedItems = new List<RecordingCacheCleanupItem>();
                HostConnectionState cleanupHostState =
                    _recordingTransferService?.GetHostHealth().State
                    ?? HostConnectionState.Unknown;
                bool canVerifyRemoteCache =
                    CanVerifyRemoteCacheForState(cleanupHostState);
                if (canVerifyRemoteCache
                    && (deleteVerifiedImmediately
                        || RecordingWorkstationCachePolicy.RequiresCleanup(
                            snapshot,
                            requiredHeadroomBytes)))
                {
                    string? legacyCachePath =
                        AppConfig.LegacyRecordingCachePath;
                    IReadOnlyList<string> cleanupRoots =
                        GetRecordingCacheCleanupRoots(
                            cachePath,
                            legacyCachePath);
                    foreach (string cleanupRoot in cleanupRoots)
                    {
                        IReadOnlyList<RecordingTransferTask> uploaded =
                            _recordingTransferStore.GetCacheCleanupCandidateBatch(
                                cleanupRoot,
                                RecordingCacheCleanupBatchSize,
                                BackupRequestAuthentication.CurrentVersion);
                        foreach (RecordingTransferTask task in uploaded)
                        {
                            if (task.RemoteVideoRecordId is not long remoteRecordId
                                || remoteRecordId <= 0
                                || task.VerificationVersion < BackupRequestAuthentication.CurrentVersion
                                || string.IsNullOrWhiteSpace(task.VerificationReceipt))
                            {
                                continue;
                            }
                            string path = ResolveManagedRecordingPath(task);
                            if (path.Length == 0 || !File.Exists(path))
                                continue;
                            if (!verifiedTasksByPath.TryGetValue(
                                    path,
                                    out List<RecordingTransferTask>? tasks))
                            {
                                tasks = [];
                                verifiedTasksByPath[path] = tasks;
                            }
                            tasks.Add(task);
                        }
                    }

                    foreach ((string path, List<RecordingTransferTask> tasks) in verifiedTasksByPath)
                    {
                        long size;
                        try { size = new FileInfo(path).Length; }
                        catch { continue; }
                        RecordingTransferTask representative = tasks
                            .OrderBy(task => task.CreatedAt)
                            .ThenBy(task => task.Id)
                            .First();
                        cleanupGroupsById[representative.Id] = tasks;
                        verifiedItems.Add(new RecordingCacheCleanupItem(
                            representative.Id,
                            representative.CreatedAt,
                            size));
                    }
                }

                RecordingCacheCleanupPlan plan =
                    RecordingWorkstationCachePolicy.CreateCleanupPlan(
                        snapshot,
                        requiredHeadroomBytes,
                        verifiedItems,
                        deleteVerifiedImmediately);
                int cleanedCount = 0;
                long cleanedBytes = 0;
                foreach (long taskId in plan.ItemIds)
                {
                    if (!cleanupGroupsById.TryGetValue(
                            taskId,
                            out IReadOnlyList<RecordingTransferTask>? tasks)
                        || tasks.Count == 0)
                    {
                        continue;
                    }
                    string path = ResolveManagedRecordingPath(tasks[0]);
                    if (path.Length == 0)
                        continue;
                    long size = 0;
                    using (VideoLifecycleCoordinator.EnterAsync(
                               tasks[0].LocalVideoRecordId,
                               CancellationToken.None).GetAwaiter().GetResult())
                    {
                        // 候选来自锁外快照。进入录像生命周期锁后重新读取并确认，
                        // 防止归档、替换或恢复任务在远端校验期间改变文件所有权。
                        VideoRecord? current = _db.GetVideoById(tasks[0].LocalVideoRecordId);
                        if (current == null
                            || current.IsDeleted
                            || !string.Equals(
                                Path.GetFullPath(current.FilePath ?? ""),
                                path,
                                StringComparison.OrdinalIgnoreCase)
                            || !_db.IsLocalVideoFileFullyVerifiedForCacheDeletion(
                                path,
                                BackupRequestAuthentication.CurrentVersion))
                        {
                            continue;
                        }

                        if (File.Exists(path))
                        {
                            size = new FileInfo(path).Length;
                            RecordingTransferService? transferService = _recordingTransferService;
                            bool remotelyVerified = transferService != null;
                            foreach (RecordingTransferTask task in tasks)
                            {
                                if (!remotelyVerified)
                                    break;
                                remotelyVerified = transferService!
                                    .VerifyRemoteRecordForCleanupAsync(task, size)
                                    .GetAwaiter()
                                    .GetResult();
                            }
                            if (!remotelyVerified)
                            {
                                RuntimeLog.Warn(
                                    "RecordingTransfer",
                                    $"Cache retained because fresh host verification was unavailable records={tasks.Count}");
                                continue;
                            }
                            File.Delete(path);
                        }
                    }
                    foreach (RecordingTransferTask task in tasks)
                    {
                        if (task.RemoteVideoRecordId is not long remoteRecordId
                            || remoteRecordId <= 0)
                        {
                            continue;
                        }
                        _db.MarkVideoCacheDeleted(task.LocalVideoRecordId, remoteRecordId);
                        _recordingTransferStore.MarkCacheDeleted(task.Id, DateTime.UtcNow);
                    }
                    _recordingTransferService?.RequestCompletedPhotosScan();
                    cleanedCount++;
                    cleanedBytes += size;
                    RuntimeLog.Info(
                        "RecordingTransfer",
                        $"Verified cache removed records={tasks.Count}, bytes={size}");
                }

                if (cleanedCount > 0)
                {
                    drive = new DriveInfo(root);
                    cacheBytes = GetRecordingCacheInventoryBytes(cachePath);
                    reserveBytes =
                        StorageSpacePolicy.GetEffectiveReserveBytes(location, drive);
                    snapshot = RecordingWorkstationCachePolicy.CalculateSpace(
                        cacheBytes,
                        configuredLimitBytes,
                        drive.AvailableFreeSpace,
                        reserveBytes);
                    RuntimeLog.Info(
                        "RecordingTransfer",
                        $"Cache cleanup completed count={cleanedCount}, bytes={cleanedBytes}, remaining={snapshot.CacheBytes}");
                }

                bool canFit = snapshot.RemainingBytes >= requiredHeadroomBytes;
                bool warning = !canFit
                    || snapshot.UsagePercent
                    >= RecordingWorkstationCachePolicy.WarningWatermark * 100
                    || snapshot.RemainingBytes
                    < RecordingWorkstationCachePolicy.RecordingAndPackagingHeadroomBytes;
                PublishRecordingCacheStatus(snapshot, canFit, warning);
                return new RecordingCacheMaintenanceResult(
                    true,
                    canFit,
                    warning,
                    cleanedCount,
                    snapshot,
                    "");
            }
            catch (Exception ex)
            {
                RuntimeLog.Warn(
                    "RecordingTransfer",
                    $"Cache maintenance failed: {ex.Message}");
                PublishRecordingCacheUnavailable(ex.Message);
                return RecordingCacheMaintenanceResult.Unavailable(ex.Message);
            }
        }
    }

    private void ReconcileRecordingCacheInventory(string cachePath)
    {
        var files = new List<StorageVideoFile>();
        foreach (FileInfo file in EnumerateVideoFiles(cachePath))
        {
            try
            {
                files.Add(new StorageVideoFile
                {
                    FilePath = file.FullName,
                    FileSizeBytes = file.Length,
                    StartTime = file.LastWriteTimeUtc
                });
            }
            catch
            {
                // 文件可能正在转换或被已验证缓存清理移除，下一次校准会重新确认。
            }
        }

        _db!.ReplaceLocalVideoFileInventory(cachePath, files);
        _recordingCacheInventoryRoot = cachePath;
        _recordingCacheInventoryInitialized = true;
        _lastRecordingCacheReconcileAt = DateTime.Now;
        RuntimeLog.Info(
            "RecordingTransfer",
            $"Cache inventory reconciled files={files.Count}, root={cachePath}");
    }

    private long GetRecordingCacheInventoryBytes(string cachePath)
    {
        long totalBytes = _db!.GetLocalVideoFileInventoryBytes(cachePath);

        string? currentVideoPath = _currentVideoFilePath;
        if (!string.IsNullOrWhiteSpace(currentVideoPath)
            && IsPathInside(Path.GetFullPath(currentVideoPath), cachePath))
        {
            totalBytes += GetExistingFileSize(currentVideoPath);
        }

        string? currentAudioPath = _currentAudioFilePath;
        if (!string.IsNullOrWhiteSpace(currentAudioPath)
            && IsPathInside(Path.GetFullPath(currentAudioPath), cachePath))
        {
            totalBytes += GetExistingFileSize(currentAudioPath);
        }

        return Math.Max(0, totalBytes);
    }

    private void PublishRecordingCacheStatus(
        RecordingCacheSpaceSnapshot snapshot,
        bool canFit,
        bool warning)
    {
        void Update()
        {
            if (_isDisposed) return;
            RecordingCacheUsageText = FormatRecordingCacheUsage(snapshot);
            RecordingCacheUsagePercent = snapshot.UsagePercent;
            IsRecordingCacheWarning = warning;
            RecordingCacheStatusText = canFit
                ? warning
                    ? "本地缓存接近安全上限，已上传录像会自动清理"
                    : "本地缓存空间充足"
                : "正在后台清理已上传录像";
            DiskUsagePercent = snapshot.UsagePercent;
            DiskUsageText = RecordingCacheUsageText;
            if (canFit)
            {
                _recordingCacheBlockedDialogShown = false;
                Interlocked.Exchange(ref _recordingCacheEmergencyStopRequested, 0);
            }
        }

        if (Application.Current?.Dispatcher is { } dispatcher
            && !dispatcher.CheckAccess())
        {
            _ = dispatcher.InvokeAsync(Update);
        }
        else
        {
            Update();
        }
    }

    internal string FormatRecordingCacheUsage(RecordingCacheSpaceSnapshot snapshot) =>
        StorageUsageCalculator.Format(
            new StorageUsageSnapshot(snapshot.CacheBytes, snapshot.EffectiveLimitBytes),
            _db,
            AppLanguage.Get("已缓存") + " ");

    private void PublishRecordingCacheUnavailable(string error)
    {
        void Update()
        {
            if (_isDisposed) return;
            IsRecordingCacheWarning = true;
            RecordingCacheStatusText = AppLanguage.Format(
                "本地缓存不可用：{error}",
                error);
        }

        if (Application.Current?.Dispatcher is { } dispatcher
            && !dispatcher.CheckAccess())
        {
            _ = dispatcher.InvokeAsync(Update);
        }
        else
        {
            Update();
        }
    }

    internal static IReadOnlyList<RecordingTransferTask> SelectRecordingCacheCleanupCandidates(
        IReadOnlyList<RecordingTransferTask> uploaded,
        string policy,
        int keepDays,
        int maxGb,
        DateTime now,
        Func<RecordingTransferTask, string> pathResolver,
        Func<string, long>? fileLengthProvider = null)
    {
        if (string.Equals(policy, "DeleteImmediately", StringComparison.Ordinal))
            return uploaded.ToArray();
        if (!string.Equals(policy, "KeepWithinSize", StringComparison.Ordinal))
        {
            DateTime cutoff = now.AddDays(-Math.Max(1, keepDays));
            return uploaded
                .Where(task => task.CreatedAt.ToLocalTime() < cutoff)
                .ToArray();
        }

        long maxBytes = Math.Max(1L, maxGb) * 1024 * 1024 * 1024;
        var existing = uploaded
            .Select(task => new
            {
                Task = task,
                Path = pathResolver(task)
            })
            .Where(item => item.Path.Length > 0
                && (fileLengthProvider != null || File.Exists(item.Path)))
            .Select(item => new
            {
                item.Task,
                Size = fileLengthProvider?.Invoke(item.Path) ?? new FileInfo(item.Path).Length
            })
            .OrderBy(item => item.Task.CreatedAt)
            .ToList();
        long total = existing.Sum(item => item.Size);
        var candidates = new List<RecordingTransferTask>();
        foreach (var item in existing)
        {
            if (total <= maxBytes) break;
            total -= item.Size;
            candidates.Add(item.Task);
        }
        return candidates;
    }

    private string ResolveManagedRecordingPath(RecordingTransferTask task)
    {
        string[] candidates =
        [
            _db?.GetVideoById(task.LocalVideoRecordId)?.FilePath ?? "",
            task.LocalFilePath
        ];
        foreach (string candidate in candidates.Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            string fullPath;
            try { fullPath = Path.GetFullPath(candidate); }
            catch { continue; }
            IReadOnlyList<string> managedRoots = IsRecordingWorkstation
                ? GetRecordingCacheCleanupRoots(
                    RecordingWorkstationCachePolicy
                        .GetConfiguredLocation(Config)?.Path ?? "",
                    AppConfig.LegacyRecordingCachePath)
                : Config.StorageLocations
                    .Select(location => location.Path)
                    .ToArray();
            if (managedRoots.Any(root => IsPathInside(fullPath, root)))
                return fullPath;
        }
        return "";
    }

    private static bool IsPathInside(string filePath, string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) return false;
        string root;
        try { root = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar; }
        catch { return false; }
        return filePath.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool CanVerifyRemoteCacheForState(
        HostConnectionState state) =>
        state is HostConnectionState.Online
            or HostConnectionState.Unknown
            or HostConnectionState.PausedByUser;

    internal static IReadOnlyList<string> GetRecordingCacheCleanupRoots(
        string currentRoot,
        string? legacyRoot)
    {
        string? normalizedCurrent = string.IsNullOrWhiteSpace(currentRoot)
            ? null
            : Path.GetFullPath(currentRoot);
        string? normalizedLegacy = string.IsNullOrWhiteSpace(legacyRoot)
            ? null
            : Path.GetFullPath(legacyRoot);
        if (normalizedCurrent == null)
            return normalizedLegacy == null ? [] : [normalizedLegacy];
        if (normalizedLegacy == null)
            return [normalizedCurrent];
        return string.Equals(
            normalizedLegacy,
            normalizedCurrent,
            StringComparison.OrdinalIgnoreCase)
                ? [normalizedCurrent]
                : [normalizedCurrent, normalizedLegacy];
    }

    private void DisposeRecordingTransfers()
    {
        if (IsRecordingWorkstation
            && !string.IsNullOrWhiteSpace(Config.LastKnownHostAddress)
            && !string.IsNullOrWhiteSpace(Config.NodeId))
        {
            _ = WorkstationNetwork.SendRecordingWorkstationHeartbeatAsync(
                Config.LastKnownHostAddress,
                Config.NodeId,
                Config.NodeName,
                Config.WebServerPort,
                connected: false,
                nicknameCustomized: Config.NodeNameCustomized,
                accessKey: Config.LastKnownHostAccessKey,
                authVersion: Config.LastKnownHostBackupAuthVersion);
        }
        if (_recordingTransferService != null)
        {
            _recordingTransferService.ProgressChanged -= OnRecordingTransferProgressChanged;
            _recordingTransferService.HostHealthChanged -= OnRecordingTransferHostHealthChanged;
        }
        try { _recordingTransferService?.Dispose(); } catch { }
        _recordingTransferService = null;
        _recordingTransferStore = null;
        if (_recordingTransferProgressTimer != null)
        {
            _recordingTransferProgressTimer.Stop();
            _recordingTransferProgressTimer.Tick -=
                RecordingTransferProgressTimer_Tick;
            _recordingTransferProgressTimer = null;
        }
        lock (_recordingTransferProgressGate)
        {
            _recordingTransferProgressTimerRunning = false;
            _recordingTransferProgressWakeScheduled = false;
        }
    }
}

internal readonly record struct RecordingCacheMaintenanceResult(
    bool IsAvailable,
    bool CanFitRequiredHeadroom,
    bool IsWarning,
    int CleanedCount,
    RecordingCacheSpaceSnapshot Snapshot,
    string Error)
{
    public static RecordingCacheMaintenanceResult Unavailable(string error) =>
        new(
            false,
            false,
            true,
            0,
            default,
            error);
}
