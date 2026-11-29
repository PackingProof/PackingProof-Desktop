using ExpressPackingMonitoring.Config;
using ExpressPackingMonitoring.Data;
using ExpressPackingMonitoring.Logging;
using ExpressPackingMonitoring.UpdateCore;
using ExpressPackingMonitoring.UI;
using System.IO;

namespace ExpressPackingMonitoring.Services;

internal sealed class NoCameraWorkstationHost : IDisposable
{
    private AppConfig _config;
    private readonly string _databasePath;
    private readonly string _stateDirectory;
    private readonly Action<int> _repairLanAccess;
    private VideoDatabase? _database;
    private PhotoStore? _photoStore;
    private PhotoCaptureService? _photoService;
    private TransferFileStore? _transferFileStore;
    private WebServer? _server;
    private ExtensionAuthorizationStore? _extensionAuthorizationStore;
    private ExtensionRuntime? _extensionRuntime;
    private string _extensionNodeId = "";
    private ArchiveService? _archiveService;
    private bool _disposed;
    private bool _archiveTargetUnavailable;
    private string _archiveUnavailableRoot = "";
    private int _manualCleanupRunning;

    public NoCameraWorkstationHost(
        AppConfig config,
        string? databasePath = null,
        string? stateDirectory = null,
        Action<int>? repairLanAccess = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _databasePath = databasePath ?? AppPaths.VideoDatabasePath;
        _stateDirectory = stateDirectory ?? AppPaths.MobileBackupStateDir;
        _repairLanAccess = repairLanAccess ?? WebServer.RepairLanAccess;
    }

    public bool IsRunning => _server != null;
    public bool HasDatabase => _database != null;
    public bool HasActiveMobileBackups => _server?.HasActiveMobileBackups == true;
    public bool HasActiveClipTasks => _server?.HasActiveClipTasks == true;
    public bool IsLanAvailable { get; private set; }
    public string StoragePath { get; private set; } = "";
    public string LocalPlaybackUrl { get; private set; } = "";

    /// <summary>备份主机窗口的“录像备份”卡片状态：是否可见 + 短状态/详情。</summary>
    internal (bool IsVisible, ArchiveBackupCardState State) GetArchiveBackupCardState()
    {
        bool visible = ArchiveBackupCardModel.ShouldShowArchiveBackupCard(
            _config,
            isRecordingWorkstation: false);
        if (!visible || _database == null)
            return (false, new ArchiveBackupCardState("", ""));

        ArchiveQueueSummary summary = _database.GetArchiveQueueSummary();
        ArchiveBackupCardState state = ArchiveBackupCardModel.BuildArchiveBackupCardState(
            summary,
            ArchiveBackupCardModel.ResolveCurrentArchiveTarget(_config),
            _archiveTargetUnavailable,
            _archiveUnavailableRoot,
            _archiveService?.CurrentWorkerSnapshot ?? default);
        return (true, state);
    }
    public string LanAccessUrl { get; private set; } = "";
    public string ErrorMessage { get; private set; } = "";
    public VideoDatabase Database =>
        _database ?? throw new InvalidOperationException("录像数据库尚未打开");
    internal PhotoStore PhotoStore =>
        _photoStore ?? throw new InvalidOperationException("照片数据库尚未打开");
    internal PhotoCaptureService PhotoService =>
        _photoService ?? throw new InvalidOperationException("照片服务尚未启动");

    internal TransferManagementSnapshotService? CreateTransferManagementSnapshotService()
    {
        if (_database == null || _server == null)
            return null;
        return new TransferManagementSnapshotService(
            TransferManagementMode.HostDevices,
            _config,
            _database,
            _server,
            queueStore: null,
            transferService: null,
            hostHealth: null);
    }

    public event Action<MobileAppUpdateAvailableInfo>? MobileAppUpdateAvailable;
    public event Action? MobileBackupStatusChanged;
    public event Action? ArchiveBackupStatusChanged;
    public event Func<BackupDeviceEnrollmentRequest, BackupDeviceEnrollmentApprovalDecision>? BackupDeviceEnrollmentRequested;
    public event Action<bool>? MobileBackupActivityChanged;

    public Task WaitForMobileBackupsAsync(CancellationToken cancellationToken = default) =>
        _server?.WaitForMobileBackupsAsync(cancellationToken) ?? Task.CompletedTask;

    public void PauseRequestAdmission() =>
        _server?.PauseRequestAdmission();

    public void ResumeRequestAdmission() =>
        _server?.ResumeRequestAdmission();

    public Task<bool> WaitForAdmittedRequestsIdleAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        _server?.WaitForAdmittedRequestsIdleAsync(timeout, cancellationToken)
        ?? Task.FromResult(true);

    public IReadOnlyList<RecordingDeviceInfo> GetRecordingDevices(bool includeKnown = false)
    {
        if (_server == null)
            return Array.Empty<RecordingDeviceInfo>();
        string authority = "";
        string accessUrl = IsLanAvailable ? LanAccessUrl : LocalPlaybackUrl;
        if (Uri.TryCreate(accessUrl, UriKind.Absolute, out Uri? uri))
            authority = uri.Authority;
        return _server.GetRecordingDevices(authority, includeKnown);
    }

    /// <summary>设备号→当前昵称。备份设备卡片据此把记录里的旧昵称换成改名后的新名字。</summary>
    public IReadOnlyDictionary<string, string> GetCurrentRecordingDeviceNames() =>
        _server?.GetCurrentSourceDeviceNames()
        ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public IReadOnlySet<string> GetRemovedRecordingDeviceIds() =>
        _server?.GetRemovedSourceDeviceIds()
        ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public int GetConnectedMobileCount()
    {
        if (_server == null)
            return 0;
        return _server.GetConnectedClients()
            .Where(client => string.Equals(client.ClientType, "mobile-app", StringComparison.Ordinal)
                || string.Equals(client.DeviceType, "mobile", StringComparison.Ordinal))
            .Select(client => string.IsNullOrWhiteSpace(client.NodeId)
                ? client.RemoteAddress
                : client.NodeId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
    }

    public Task<ManualCleanupPreview> PreviewManualCleanupAsync(ManualCleanupOptions options)
    {
        if (_database == null)
            return Task.FromException<ManualCleanupPreview>(
                new InvalidOperationException("数据库不可用，无法清理"));
        var service = new ManualCleanupService(_database);
        IReadOnlyList<string> roots = StorageUsageCalculator.GetManagedLocalRoots(_config);
        return Task.Run(() => service.Preview(options, roots));
    }

    public Task<ManualCleanupResult> RunManualCleanupAsync(
        ManualCleanupOptions options,
        Func<ManualCleanupPrompt, bool> unarchivedDecider)
    {
        if (_database == null)
            return Task.FromException<ManualCleanupResult>(
                new InvalidOperationException("数据库不可用，无法清理"));
        if (Interlocked.CompareExchange(ref _manualCleanupRunning, 1, 0) != 0)
            return Task.FromException<ManualCleanupResult>(
                new InvalidOperationException("手动清理正在进行，请稍后再试"));

        var service = new ManualCleanupService(_database);
        IReadOnlyList<string> roots = StorageUsageCalculator.GetManagedLocalRoots(_config);
        return Task.Run(() =>
        {
            try
            {
                return service.Run(options, roots, unarchivedDecider);
            }
            finally
            {
                Interlocked.Exchange(ref _manualCleanupRunning, 0);
            }
        });
    }

    public Task<StorageUsageSnapshot> GetStorageUsageAsync() =>
        Task.Run(() => StorageUsageCalculator.Scan(_config));

    public void UpdateConfig(AppConfig config)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    public async Task StartAsync(bool requestLanAccess = true, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        StopServer();
        ErrorMessage = "";
        IsLanAvailable = false;
        LanAccessUrl = "";

        try
        {
            DisposeArchiveService();
            StoragePath = StorageLocationResolver.Resolve(_config, allowDefaultFallback: false);
            _database ??= new VideoDatabase(_databasePath);
            _photoStore ??= new PhotoStore(_databasePath);
            _photoService ??= new PhotoCaptureService(
                _photoStore,
                () => StoragePath,
                ResolvePhotoArchiveRoot);
            _transferFileStore ??= new TransferFileStore(_databasePath);
            RecordingDeleteStaging.RecoverOrphans(
                _database,
                StorageUsageCalculator.GetManagedLocalRoots(_config),
                _photoStore);
            // 扩展运行时和 Web 服务必须共用同一个节点 ID：配置缺失时用同一个兜底值，结果才能对上号。
            _extensionNodeId = WebServer.ResolveNodeId(_config.NodeId, _config.MobileBackupComputerId);
            _extensionAuthorizationStore ??= new ExtensionAuthorizationStore(_stateDirectory);
            try { _extensionRuntime?.Dispose(); } catch { }
            _extensionRuntime = new ExtensionRuntime(
                _database,
                _databasePath,
                _extensionNodeId,
                _extensionAuthorizationStore,
                (_, _) => { },
                _ => { });
            _archiveTargetUnavailable = false;
            _archiveUnavailableRoot = "";
            _archiveService = new ArchiveService(
                _database,
                new NasArchiveProvider(),
                archiveTargetResolver: () =>
                    StorageLocationResolver.GetOrderedBackupLocations(_config));
            _archiveService.BackupTargetAvailabilityChanged +=
                OnArchiveTargetAvailabilityChanged;
            _archiveService.WorkerStateChanged += OnArchiveWorkerStateChanged;
            _archiveService.ArchiveQueueChanged += OnArchiveQueueChanged;
            LocalPlaybackUrl = MobileConnectionService.BuildAccessUrl(
                $"127.0.0.1:{_config.WebServerPort}",
                _config.RequireWebAccessKey,
                _config.WebAccessKey);

            WebServer lanServer = CreateServer("+");
            try
            {
                lanServer.Start(allowAccessSetup: requestLanAccess);
                _server = lanServer;
                string address = await WorkstationNetwork.GetVerifiedLocalAccessAddressAsync(
                    _config.WebServerPort,
                    cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_disposed, this);
                bool isLoopback = address.StartsWith("127.", StringComparison.Ordinal);
                bool addressResponds = !isLoopback && await WorkstationNetwork.CanConnectAsync(address);
                IsLanAvailable = addressResponds && WebServer.HasExpectedFirewallRule(_config.WebServerPort);
                if (IsLanAvailable)
                {
                    LanAccessUrl = MobileConnectionService.BuildAccessUrl(
                        address,
                        _config.RequireWebAccessKey,
                        _config.WebAccessKey);
                }
                else
                {
                    ErrorMessage = "局域网访问尚未配置，当前仅本机可用";
                }
            }
            catch (Exception lanException)
            {
                lanServer.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (WebServer.IsListenerConflict(lanException))
                {
                    throw new InvalidOperationException(
                        $"Web 服务端口 {_config.WebServerPort} 已被其他程序或尚未退出的旧版本占用，请关闭旧程序后重试",
                        lanException);
                }

                RuntimeLog.Warn("NoCamera", $"LAN listener unavailable, fallback loopback: {lanException.Message}");
                WebServer localServer = CreateServer("127.0.0.1");
                try
                {
                    localServer.Start();
                    _server = localServer;
                    ErrorMessage = WebServer.GetLanAccessFailureUserMessage(
                        repairAttempted: false,
                        repairButtonAvailable: true,
                        exception: lanException);
                }
                catch (Exception localException)
                {
                    localServer.Dispose();
                    throw new InvalidOperationException(
                        $"Web 服务启动失败。局域网监听错误：{lanException.Message} 本机监听错误：{localException.Message}",
                        localException);
                }
            }

            RuntimeLog.Info(
                "NoCamera",
                $"LAN service started port={_config.WebServerPort}, access={(IsLanAvailable ? "lan" : "loopback")}");
            _photoService.QueuePendingArchiveScan();
        }
        catch (Exception ex)
        {
            StopServer();
            DisposeArchiveService();
            ErrorMessage = GetFriendlyError(ex);
            RuntimeLog.Error("NoCamera", "No-camera workstation startup failed", ex);
            throw new InvalidOperationException(ErrorMessage, ex);
        }
    }

    public async Task<bool> RepairLanAccessAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            RuntimeLog.Info("NoCamera", $"Repairing LAN access port={_config.WebServerPort}");
            await Task.Run(
                () => _repairLanAccess(_config.WebServerPort),
                cancellationToken);
            RuntimeLog.Info("NoCamera", $"LAN access permissions repaired port={_config.WebServerPort}");
        }
        catch (Exception ex)
        {
            ErrorMessage = WebServer.GetLanAccessFailureUserMessage(
                repairAttempted: true,
                exception: ex);
            RuntimeLog.Error("NoCamera", "LAN access permission repair failed", ex);
            return false;
        }

        try
        {
            // 权限已单独修复；后续启动不应再被存储空间等无关前置条件阻止权限修复。
            await StartAsync(requestLanAccess: false, cancellationToken);
            return IsLanAvailable;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"局域网权限已修复，但设备备份服务无法启动：{ErrorMessage}";
            RuntimeLog.Warn("NoCamera", $"LAN permissions repaired but service restart failed: {ex.Message}");
            return false;
        }
    }

    private WebServer CreateServer(string listenerHost)
    {
        var server = new WebServer(
            _database!,
            _config.WebServerPort,
            _config.TranscodeCacheMaxMB,
            requireAccessKey: _config.RequireWebAccessKey,
            accessKey: _config.WebAccessKey,
            listenerHost: listenerHost,
            mobileConnectionUrlProvider: () => LanAccessUrl,
            mobileBackupComputerId: _config.MobileBackupComputerId,
            mobileBackupComputerName: Environment.MachineName,
            mobileBackupStateDirectory: _stateDirectory,
            mobileBackupRecordingRootResolver: () => StorageLocationResolver.Resolve(_config, allowDefaultFallback: false),
            mobileBackupRecordingRootsResolver: () => StorageLocationResolver.ResolveUsableLocalRoots(
                _config,
                allowDefaultFallback: false),
            mobileBackupArchiveTargetResolver: () =>
            {
                RecordingStoragePlan plan = StorageLocationResolver.ResolveRecordingPlan(
                    _config,
                    allowDefaultFallback: false);
                return plan.RequiresNetworkArchive ? plan.ArchiveTarget : null;
            },
            mobileBackupArchivePendingCallback: () =>
            {
                _archiveService?.Wake();
                _photoService?.QueuePendingArchiveScan();
            },
            nodeId: _extensionNodeId,
            nodeName: _config.NodeName,
            deploymentPreset: DeploymentPresets.MobileBackupHost,
            validatedEncodersProvider: () => _config.ValidatedEncodersCache,
            effectiveCapabilities: ProductCapabilityRuntime.ForPreset(
                DeploymentPresets.MobileBackupHost,
                RuntimeCapabilityEnvironment.FromConfig(_config)),
            photoStore: _photoStore,
            photoArchiveRetryAsync: photoId => _photoService?.RetryArchiveAsync(photoId)
                ?? Task.FromException(new InvalidOperationException("照片服务尚未启动")),
            transferFileStore: _transferFileStore,
            backupDeviceEnrollmentApprover: request =>
                BackupDeviceEnrollmentRequested?.Invoke(request)
                ?? BackupDeviceEnrollmentApprovalDecision.Unavailable)
        {
            EnableOrderInfoLog = _config.EnableOrderInfoLog
        };
        if (_extensionAuthorizationStore != null && _extensionRuntime != null)
        {
            server.ConfigureExtensionEnrollment(
                _extensionAuthorizationStore,
                request => ExtensionEnrollmentApprovalPrompt.Show(
                    null,
                    request,
                    _config.NodeId,
                    _config.NodeName));
            server.ConfigureExtensionTaskApi(
                _extensionRuntime.Broker,
                _extensionRuntime.Coordinator,
                _extensionRuntime.ProcessAvailableResults);
        }
        server.MobileAppUpdateAvailable += update =>
        {
            try { MobileAppUpdateAvailable?.Invoke(update); } catch { }
        };
        server.ConnectedClientsChanged += _ =>
        {
            try { MobileBackupStatusChanged?.Invoke(); } catch { }
        };
        server.MobileBackupCompleted += (_, _) =>
        {
            try { MobileBackupStatusChanged?.Invoke(); } catch { }
        };
        server.MobileBackupActivityChanged += hasActive =>
        {
            try { MobileBackupActivityChanged?.Invoke(hasActive); } catch { }
        };
        return server;
    }

    private string? ResolvePhotoArchiveRoot()
    {
        try
        {
            RecordingStoragePlan plan = StorageLocationResolver.ResolveRecordingPlan(
                _config,
                allowDefaultFallback: false);
            return plan.RequiresNetworkArchive ? plan.ArchiveTarget : null;
        }
        catch
        {
            return null;
        }
    }

    private void StopServer()
    {
        try { _server?.Dispose(); } catch { }
        _server = null;
        try { _extensionRuntime?.Dispose(); } catch { }
        _extensionRuntime = null;
        IsLanAvailable = false;
    }

    internal IReadOnlyList<ExtensionAuthorizationDisplayItem> GetExtensionAuthorizations()
    {
        if (_extensionAuthorizationStore == null)
        {
            string extensionDirectory = Path.Combine(_stateDirectory, "extensions");
            if (!Directory.Exists(extensionDirectory))
                return [];
            _extensionAuthorizationStore = new ExtensionAuthorizationStore(_stateDirectory);
        }

        return _extensionAuthorizationStore.GetAll(includeRevoked: false)
            .Select(ExtensionAuthorizationDisplayFactory.Create)
            .ToArray();
    }

    internal bool RevokeExtensionAuthorization(string extensionInstanceId) =>
        _extensionAuthorizationStore?.Revoke(extensionInstanceId) == true;

    private void OnArchiveTargetAvailabilityChanged(bool available, string root)
    {
        _archiveTargetUnavailable = !available;
        _archiveUnavailableRoot = available ? "" : root;
        NotifyArchiveBackupStatusChanged();
    }

    private void OnArchiveWorkerStateChanged(ArchiveWorkerSnapshot _) =>
        NotifyArchiveBackupStatusChanged();

    private void OnArchiveQueueChanged() => NotifyArchiveBackupStatusChanged();

    private void NotifyArchiveBackupStatusChanged()
    {
        try { ArchiveBackupStatusChanged?.Invoke(); } catch { }
    }

    private void DisposeArchiveService()
    {
        if (_archiveService == null)
            return;
        _archiveService.BackupTargetAvailabilityChanged -=
            OnArchiveTargetAvailabilityChanged;
        _archiveService.WorkerStateChanged -= OnArchiveWorkerStateChanged;
        _archiveService.ArchiveQueueChanged -= OnArchiveQueueChanged;
        try { _archiveService.Dispose(); } catch { }
        _archiveService = null;
    }

    private static string GetFriendlyError(Exception exception)
    {
        Exception root = exception;
        while (root.InnerException != null)
            root = root.InnerException;

        if (root is Microsoft.Data.Sqlite.SqliteException)
            return $"录像数据库无法打开：{root.Message}";
        if (root is IOException or UnauthorizedAccessException)
            return $"录像存储不可用：{root.Message}";
        return exception.Message;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopServer();
        DisposeArchiveService();
        try { _database?.Dispose(); } catch { }
        _database = null;
    }
}
