using ExpressPackingMonitoring.Config;
using ExpressPackingMonitoring.Data;
using ExpressPackingMonitoring.Localization;
using ExpressPackingMonitoring.Services;
using ExpressPackingMonitoring.ViewModels;
using ExpressPackingMonitoring.UpdateCore;
using CommunityToolkit.Mvvm.Input;
using System.Windows;
using System.Windows.Input;

namespace ExpressPackingMonitoring.UI;

public sealed class SettingsCapabilities
{
    private readonly bool _supportsOrderReceiver;
    private readonly bool _visionObbConfigured;
    private readonly bool _canChoosePurpose;

    private SettingsCapabilities(
        EffectiveProductCapabilities permissions,
        EffectiveProductCapabilities effective,
        bool? canChoosePurpose)
    {
        IsHost = effective.IsHost;
        IsRecordingDevice = permissions.Features.VideoRecording;
        CanUseCamera = permissions.Features.Inputs.Camera;
        CanRecordAudio = permissions.Features.Inputs.Microphone;
        CanUseCameraBarcode = permissions.Features.Inputs.CameraBarcode;
        CanUseScanner = permissions.Features.Inputs.Scanner;
        CanRecordPcVideo = permissions.Features.VideoRecording;
        CanConfigureStorage =
            permissions.IsHost && permissions.Features.MediaLibrary;
        CanRunWebServer =
            permissions.Features.MediaLibrary
            && permissions.Features.RemoteMediaAccess;
        CanReceiveMobileBackup = permissions.Features.MobileBackupReceive;
        CanConnectHost =
            !permissions.IsHost && permissions.Features.LanCollaboration;
        CanManageRecordingDevices =
            permissions.IsHost
            && permissions.Features.MediaLibrary
            && permissions.Features.LanCollaboration;
        CanGenerateUserscript = permissions.Features.Userscript;
        CanUseMediaLibrary = permissions.Features.MediaLibrary;
        CanConfigureNasArchive = permissions.Features.NasArchive;
        CanUseExtensionMarket = permissions.Features.ExtensionMarket;
        CanUseOrderReceiver = permissions.Features.OrderReceiver;
        CanUseTts = permissions.Features.Tts;
        _supportsOrderReceiver = permissions.Features.OrderReceiver;
        _visionObbConfigured = permissions.Features.Inputs.VisionObb;
        CanUseTransferManagement =
            (IsHost
                && (permissions.Features.MobileBackupReceive
                    || permissions.Features.ComputerBackupReceive))
            || CanConnectHost;
        CanOperateCamera = effective.Features.Inputs.Camera;
        CanOperateVideo = effective.Features.VideoRecording;
        CanUsePhotoLibrary = effective.Features.MediaLibrary;
        CanOperatePhoto =
            CanUsePhotoLibrary
            && effective.Features.PhotoCapture;
        CanOperateScanner = effective.Features.Inputs.Scanner;
        CanOperateCameraBarcode = effective.Features.Inputs.CameraBarcode;
        CanOperateVisionObb = effective.Features.Inputs.VisionObb;
        _canChoosePurpose = canChoosePurpose
            ?? ProductCapabilityRuntime.AvailableRoles().Count > 1;
    }

    public bool IsHost { get; }
    public bool IsRecordingDevice { get; }
    public bool CanUseCamera { get; }
    public bool CanRecordAudio { get; }
    public bool CanUseCameraBarcode { get; }
    public bool CanUseVisionObb =>
        _visionObbConfigured && VisionObbHost.IsAvailable;
    public bool CanUseScanner { get; }
    public bool CanRecordPcVideo { get; }
    public bool CanConfigureStorage { get; }
    public bool CanRunWebServer { get; }
    public bool CanReceiveMobileBackup { get; }
    public bool CanConnectHost { get; }
    public bool CanManageRecordingDevices { get; }
    public bool CanGenerateUserscript { get; }
    public bool CanUseMediaLibrary { get; }
    public bool CanConfigureNasArchive { get; }
    public bool CanUseExtensionMarket { get; }
    public bool CanUseOrderReceiver { get; }
    public bool CanUseTts { get; }
    public bool ShowSoundSettings => IsRecordingDevice && CanUseTts;
    public bool CanUseTransferManagement { get; }
    public bool CanOperateCamera { get; }
    public bool CanOperateVideo { get; }
    public bool CanUsePhotoLibrary { get; }
    public bool CanOperatePhoto { get; }
    public bool CanOperateScanner { get; }
    public bool CanOperateCameraBarcode { get; }
    public bool CanOperateVisionObb { get; }
    public bool CanChoosePurpose => _canChoosePurpose;
    public bool CanConfigureRecordingCache =>
        IsRecordingDevice && CanConnectHost && !IsHost;

    /// <summary>
    /// 能不能改"电脑昵称"：录像是自己录的（录像主机/从机），或者自己是主机（备份主机也在这张网里，
    /// 名字要能对上），只有纯查看端不需要。
    /// </summary>
    public bool SupportsNodeName => IsHost || CanRecordPcVideo;

    public bool CanViewStorageSettings =>
        CanConfigureStorage || CanConfigureRecordingCache;
    public bool CanViewBackupStorageSettings => CanConfigureNasArchive;

    /// <summary>当前是不是 Microsoft Store 的 MSIX 包；商店版由包管理器负责更新和启动项。</summary>
    public bool IsStorePackage { get; } = PackagingIdentity.IsPackaged;
    public bool IsSetupPackage => !IsStorePackage;
    public bool CanManageAutoStart => !IsStorePackage;
    public bool CanManageAppUpdates => !IsStorePackage;
    public bool CanShowWindowsDevicePermissionHelp =>
        IsStorePackage && (CanUseCamera || CanRecordAudio);
    public bool HasOtherEditionData { get; } =
        EditionCoexistenceDetector.HasOtherEditionData(PackagingIdentity.IsPackaged);
    public string OtherEditionNotice => !HasOtherEditionData
        ? ""
        : IsStorePackage
            ? AppLanguage.Get("检测到 exe 版数据。商店版与 exe 版使用独立数据目录，更新和卸载互不覆盖；exe 版的设置和录像不会自动迁移")
            : AppLanguage.Get("检测到 Microsoft Store 版数据。Setup 版与商店版使用独立数据目录，更新和卸载互不覆盖；商店版请从 Microsoft Store 更新");

    public bool SupportsSpeechSettings => CanRecordPcVideo;
    public bool SupportsScannerSettings => CanUseScanner;
    public bool SupportsOrderVoiceSettings =>
        CanRecordPcVideo && _supportsOrderReceiver;
    public bool SupportsCameraMaintenance => CanUseCamera;
    public bool IsNoCameraWorkstation => !CanUseCamera;

    public static SettingsCapabilities ForPreset(string? preset) =>
        FromEffective(ProductCapabilityRuntime.ForPreset(preset));

    public static SettingsCapabilities ForPreset(
        string? preset,
        RuntimeEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        EffectiveProductCapabilities permissions = ProductCapabilityRuntime.ForPreset(
            preset,
            RuntimeEnvironment.FullyAvailable);
        EffectiveProductCapabilities effective = ProductCapabilityRuntime.ForPreset(
            preset,
            environment);
        return new SettingsCapabilities(
            permissions,
            effective,
            canChoosePurpose:
                ProductCapabilityRuntime.AvailableRoles(environment).Count > 1);
    }

    public static SettingsCapabilities ForRole(string? role) =>
        ForPreset(DeploymentPresets.FromLegacyRole(role));

    internal static SettingsCapabilities FromEffective(
        EffectiveProductCapabilities capabilities,
        bool? canChoosePurpose = null)
        => FromEffective(capabilities, capabilities, canChoosePurpose);

    internal static SettingsCapabilities FromEffective(
        EffectiveProductCapabilities permissions,
        EffectiveProductCapabilities effective,
        bool? canChoosePurpose = null)
    {
        ArgumentNullException.ThrowIfNull(permissions);
        ArgumentNullException.ThrowIfNull(effective);
        return new SettingsCapabilities(
            permissions,
            effective,
            canChoosePurpose);
    }
}

public sealed record DeploymentPurposeOption(
    string Preset,
    string DisplayName);

public sealed class SettingsContext
{
    public required SettingsCapabilities Capabilities { get; init; }
    public IReadOnlyList<DeploymentPurposeOption> AvailablePurposes { get; init; } = [];
    public bool CanChoosePurpose => AvailablePurposes.Count > 1;
    public required Func<AppConfig, Task<bool>> ApplyAsync { get; init; }
    public Func<string>? ConnectionAddressProvider { get; init; }
    public Action<Window>? ShowMobileConnection { get; init; }
    public Action? CopyMobileConnectionUrl { get; init; }
    public Action? OpenUserscriptGuide { get; init; }
    public Action<Window>? OpenExtensionMarket { get; init; }
    public ICommand? SwitchPurposeCommand { get; init; }
    public ICommand? RequestHostStorageCommand { get; init; }
    internal Func<RecordingCacheSpaceSnapshot, string>? FormatRecordingCacheUsage { get; init; }
    public Func<IReadOnlyList<ExtensionAuthorizationDisplayItem>>? GetExtensionAuthorizations { get; init; }
    public Func<IReadOnlyList<OrderIntegrationDeviceDisplayItem>>? GetOrderIntegrationDevices { get; init; }
    public Func<string, bool>? RevokeExtensionAuthorization { get; init; }
    /// <summary>
    /// 请求退回主画面调整放大取景框。没有主画面的宿主（例如打印工位）留空，
    /// 设置页据此隐藏"调整放大位置"入口。
    /// </summary>
    public Action? RequestZoomGuideEdit { get; init; }
    public Func<Task<bool>>? SuspendCameraForSetupWizardAsync { get; init; }
    public Func<Task>? ResumeCameraAfterSetupWizardAsync { get; init; }
    public Action<Window>? ShowRecognitionSampleContributionPrompt { get; init; }
    public Action<string, ToastSeverity>? ShowToast { get; init; }
    public Func<IProgress<string>, CancellationToken, Task<MkvBatchConversionResult>>? BatchConvertMkvToMp4Async { get; init; }
    public Func<ManualCleanupOptions, Task<ManualCleanupPreview>>? PreviewManualCleanupAsync { get; init; }
    public Func<ManualCleanupOptions, Func<ManualCleanupPrompt, bool>, Task<ManualCleanupResult>>? RunManualCleanupAsync { get; init; }
    public ICommand? ResetEncoderDetectCommand { get; init; }
    internal Func<AppConfig, IReadOnlyList<NativeCameraMode>, Task<RecordingProfileRecommendation?>>? DetectRecordingProfileAsync { get; init; }
    public object? ToastSource { get; init; }

    public static SettingsContext ForCameraWorkstation(MainViewModel mainViewModel)
    {
        ArgumentNullException.ThrowIfNull(mainViewModel);
        return new SettingsContext
        {
            Capabilities = mainViewModel.Capabilities,
            AvailablePurposes = ProductCapabilityRuntime.AvailableRoles(
                    RuntimeCapabilityEnvironment.FromConfig(mainViewModel.Config))
                .Select(role => new DeploymentPurposeOption(
                    role.DeploymentPreset,
                    DeploymentPresets.GetDisplayName(role.DeploymentPreset)))
                .ToArray(),
            ApplyAsync = mainViewModel.ApplySettingsAsync,
            ConnectionAddressProvider = () => mainViewModel.MonitorAccessAddress,
            ShowMobileConnection = mainViewModel.ShowMobileConnection,
            CopyMobileConnectionUrl = mainViewModel.CopyMobileConnectionUrl,
            OpenUserscriptGuide = mainViewModel.OpenUserscriptGuide,
            OpenExtensionMarket = mainViewModel.OpenExtensionMarket,
            SwitchPurposeCommand = new AsyncRelayCommand<Window>(
                mainViewModel.SwitchWorkstationAsync,
                _ => mainViewModel.CanInvokePurposeSwitch),
            RequestHostStorageCommand = new AsyncRelayCommand<Window>(
                mainViewModel.RequestHostStorageAsync),
            FormatRecordingCacheUsage = mainViewModel.FormatRecordingCacheUsage,
            GetExtensionAuthorizations = mainViewModel.GetExtensionAuthorizations,
            GetOrderIntegrationDevices = mainViewModel.GetOrderIntegrationDevices,
            RevokeExtensionAuthorization = mainViewModel.RevokeExtensionAuthorization,
            RequestZoomGuideEdit = mainViewModel.RequestZoomGuideEdit,
            SuspendCameraForSetupWizardAsync = mainViewModel.SuspendCameraForSetupWizardAsync,
            ResumeCameraAfterSetupWizardAsync = mainViewModel.ResumeCameraAfterSetupWizardAsync,
            ShowRecognitionSampleContributionPrompt =
                mainViewModel.ShowRecognitionSampleContributionPrompt,
            ShowToast = mainViewModel.ShowToast,
            BatchConvertMkvToMp4Async = (progress, token) =>
                mainViewModel.BatchConvertMkvToMp4Async(progress, token, forceRetry: true),
            PreviewManualCleanupAsync = mainViewModel.PreviewManualCleanupAsync,
            RunManualCleanupAsync = mainViewModel.RunManualCleanupAsync,
            ResetEncoderDetectCommand = mainViewModel.ResetEncoderDetectCommand,
            DetectRecordingProfileAsync = mainViewModel.DetectAndRecommendRecordingProfileAsync,
            ToastSource = mainViewModel
        };
    }
}

public sealed record ExtensionAuthorizationDisplayItem(
    string ExtensionInstanceId,
    string DisplayName,
    string Version,
    string Source,
    string PermissionsText,
    string BindingText,
    int CredentialGeneration,
    DateTimeOffset UpdatedAtUtc,
    bool Online,
    string ActivityText);

public sealed record OrderIntegrationDeviceDisplayItem(
    string NodeId,
    string DisplayName,
    string DeviceTypeText,
    bool Online,
    string ActivityText);

internal static class ExtensionAuthorizationDisplayFactory
{
    internal static ExtensionAuthorizationDisplayItem Create(ExtensionAuthorizationContext value)
    {
        string separator = AppLanguage.Get("、");
        return new ExtensionAuthorizationDisplayItem(
            value.ExtensionInstanceId,
            value.DisplayName,
            string.IsNullOrWhiteSpace(value.RuntimeVersion) ? value.Version : value.RuntimeVersion,
            value.Source,
            string.Join(separator, value.Permissions),
            value.RoutingScope == ExtensionRoutingScope.AllLocalRecordingNodes
                ? AppLanguage.Get("所有本机录像工位")
                : string.Join(separator, value.BoundOriginNodeIds),
            value.CredentialGeneration,
            value.UpdatedAtUtc,
            value.LastSeenUtc.HasValue
                && DateTimeOffset.UtcNow - value.LastSeenUtc.Value <= TimeSpan.FromSeconds(45),
            value.LastBusinessActivityUtc.HasValue
                ? AppLanguage.Format(
                    "{0} 收到 {1} 条数据",
                    value.LastBusinessActivityUtc.Value.ToLocalTime().ToString("HH:mm"),
                    value.LastBusinessDataCount)
                : AppLanguage.Get("暂未收到数据"));
    }
}
