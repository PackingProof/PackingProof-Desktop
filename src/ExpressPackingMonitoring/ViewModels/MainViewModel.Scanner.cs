#nullable disable
using ExpressPackingMonitoring.UI;
using ExpressPackingMonitoring.Logging;
using ExpressPackingMonitoring.Input;
using ExpressPackingMonitoring.Helpers;
using ExpressPackingMonitoring.Data;
using ExpressPackingMonitoring.Config;
using ExpressPackingMonitoring.Audio;
using ExpressPackingMonitoring.Localization;
using ExpressPackingMonitoring.Vision;
using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenCvSharp;
using AForge.Video;
using AForge.Video.DirectShow;
using ExpressPackingMonitoring.Services;
using ExpressPackingMonitoring.UpdateCore;
using System.Drawing;
using System.Drawing.Imaging;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace ExpressPackingMonitoring.ViewModels
{
    public partial class MainViewModel
    {
        private void ScheduleRefreshBarcodes()
        {
            Application.Current?.Dispatcher?.BeginInvoke(new Action(RefreshBarcodes), System.Windows.Threading.DispatcherPriority.Background);
        }

        public void RefreshBarcodesForDpiChange() => ScheduleRefreshBarcodes();

        public void ResumeVideoPreviewUpdatesAfterWindowMove()
        {
            SuppressVideoPreviewUpdates = false;
            BeginPreviewSession(clearFrame: false);
        }
        private void RefreshBarcodes()
        {
            try
            {
                // 行1: 扫码框有内容→清除；空→切换模式
                string cmd1; string label1;
                if (!string.IsNullOrEmpty(_scanInputText))
                { cmd1 = "CLEAR"; label1 = AppLanguage.Get("Main.BarcodeClear").Replace("\\n", "\n"); }
                else if (_currentMode == "发货")
                { cmd1 = "BACK"; label1 = AppLanguage.Get("Main.BarcodeReturn").Replace("\\n", "\n"); }
                else
                { cmd1 = "SHIP"; label1 = AppLanguage.Get("Main.BarcodeShipping").Replace("\\n", "\n"); }
                // 行2: 未录制→开录；录制中→停录
                string cmd2 = _isRecording ? "STOP" : "START";
                string label2 = AppLanguage.Get(_isRecording ? "Main.BarcodeStop" : "Main.BarcodeStart").Replace("\\n", "\n");
                if (!_barcode1OnCooldown)
                {
                    Barcode1Label = label1;
                    Barcode1Payload = cmd1;
                    Barcode1Image = BarcodeHelper.Generate(cmd1, 52, 3);
                }
                if (!_barcode2OnCooldown)
                {
                    Barcode2Label = label2;
                    Barcode2Payload = cmd2;
                    Barcode2Image = BarcodeHelper.Generate(cmd2, 52, 3);
                }
            }
            catch { }
        }

        private async void HideBarcode1Temporarily()
        {
            _barcode1CooldownCts?.Cancel();
            var cts = _barcode1CooldownCts = new CancellationTokenSource();
            _barcode1OnCooldown = true;
            Barcode1Image = null; Barcode1Label = "";
            Barcode1CooldownProgress = 0;
            double totalMs = Config.BarcodeCooldownSeconds * 1000;
            try
            {
                await Task.Yield();
                Barcode1CooldownProgress = 100;
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(0, totalMs)), cts.Token);
            }
            catch { return; }
            _barcode1OnCooldown = false;
            Barcode1CooldownProgress = 100;
            if (!cts.IsCancellationRequested) RefreshBarcodes();
        }

        private async void HideBarcode2Temporarily()
        {
            _barcode2CooldownCts?.Cancel();
            var cts = _barcode2CooldownCts = new CancellationTokenSource();
            _barcode2OnCooldown = true;
            Barcode2Image = null; Barcode2Label = "";
            Barcode2CooldownProgress = 0;
            double totalMs = Config.BarcodeCooldownSeconds * 1000;
            try
            {
                await Task.Yield();
                Barcode2CooldownProgress = 100;
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(0, totalMs)), cts.Token);
            }
            catch { return; }
            _barcode2OnCooldown = false;
            Barcode2CooldownProgress = 100;
            if (!cts.IsCancellationRequested) RefreshBarcodes();
        }

        public ICommand ScanCommand { get; }
        public ICommand OpenSettingsCommand { get; }
        public ICommand OpenPlaybackCommand { get; }
        public ICommand ToggleModeCommand { get; }
        public ICommand ToggleRecordingCommand { get; }
        public ICommand ResetEncoderDetectCommand { get; } // 重置编码器检测
        public ICommand CopyMonitorAddressCommand { get; }
        public ICommand SwitchWorkstationCommand { get; }
        internal static bool AllowLanAccessSetupOnStartup { get; set; } = true;

        public MainViewModel()
        {
            long startupStartedAt = Stopwatch.GetTimestamp();
            void LogStartupStage(string stage)
            {
                RuntimeLog.Info(
                    "StartupTrace",
                    $"view-model-{stage} elapsedMs={Stopwatch.GetElapsedTime(startupStartedAt).TotalMilliseconds:F0}");
            }

            _printedRefundLookupCoordinator = new PrintedRefundLookupCoordinator(
                () => _webServer is { } server
                    ? new WebServerPrintedRefundOrderSource(server)
                    : null,
                CheckPrintedRefundAndAlert,
                () => _isDisposed);

            // 跳过 XAML 设计器环境，避免 XDG0003 等设计时错误
            if (DesignerProperties.GetIsInDesignMode(new System.Windows.DependencyObject()))
            {
                ScanCommand = new RelayCommand<string>(_ => { });
                OpenSettingsCommand = new RelayCommand(() => { });
                OpenPlaybackCommand = new RelayCommand(() => { });
                ToggleModeCommand = new RelayCommand(() => { });
                ToggleRecordingCommand = new RelayCommand(() => { });
                CopyMonitorAddressCommand = new AsyncRelayCommand(() => Task.CompletedTask);
                SwitchWorkstationCommand = new RelayCommand(() => { });
                ClearScanInputCommand = new RelayCommand(() => { });
                ClearSearchCommand = new RelayCommand(() => { });
                return;
            }

            LoadConfig();
            HydrateEncoderCachesFromConfig(Config);
            HookApplicationFocusTracking();
            InitializeCameraBarcodeRecognition();
            LogStartupStage("config-and-barcode");
            // 在起动时后台探测可用 GPU 编码器并缓存
            Task.Run(async () => {
                _isEncoderDetectRunning = true;
                try
                {
                    if (Config.IsEncoderDetected
                        && Config.EncoderDetectionCacheVersion == CurrentEncoderDetectionCacheVersion
                        && Config.EncoderOptionsCache != null
                        && Config.ValidatedEncodersCache != null)
                    {
                        // 启动前已从配置水合，避免缓存版本不匹配时短时间无法开录。
                    }
                    else
                    {
                        while (IsRecording && !_isDisposed)
                            await Task.Delay(1000);
                        if (_isDisposed)
                            return;
                        EncoderDetectionResult detection = MergeWithKnownEncoders(
                            DetectAvailableEncodersSync(),
                            ValidatedEncoders,
                            AutoEligibleEncoders,
                            Config.EncoderPerformanceCache,
                            EncoderPerformanceScores);
                        CachedEncoderOptions = detection.Options;
                        ValidatedEncoders = detection.ValidatedEncoders;
                        AutoEligibleEncoders = detection.AutoEligibleEncoders;
                        EncoderPerformanceScores = detection.PerformanceScores;

                        // 保存到配置中
                        Config.EncoderOptionsCache = detection.Options;
                        Config.ValidatedEncodersCache = detection.ValidatedEncoders.ToList();
                        Config.AutoEligibleEncodersCache =
                            detection.AutoEligibleEncoders.ToList();
                        Config.EncoderPerformanceCache = detection.PerformanceResults;
                        Config.IsEncoderDetected = detection.Succeeded;
                        Config.EncoderDetectionCacheVersion =
                            detection.CacheCanBeReused
                                ? CurrentEncoderDetectionCacheVersion
                                : 0;
                        UpdateEncoderDriverWarning(Config, detection.NvencDriverIssue);
                    }

                    Config.EncoderOptionsCache = CachedEncoderOptions;

                    string driverWarningMessage = BuildEncoderDriverWarningMessage(Config);
                    SaveConfig();
                    if (!string.IsNullOrWhiteSpace(driverWarningMessage))
                    {
                        Application.Current?.Dispatcher.BeginInvoke(() =>
                            AppDialog.Warning(
                                null,
                                driverWarningMessage,
                                "显卡驱动版本过低"));
                    }
                }
                catch (Exception ex)
                {
                    RuntimeLog.Error("EncoderDetect", "Startup encoder detection failed", ex);
                }
                finally
                {
                    _isEncoderDetectRunning = false;
                }
            });
            if (Capabilities.CanUseTts)
            {
                _speechService = new SpeechService
                {
                    EnableSoundPrompt = Config.EnableSoundPrompt,
                    MaximizeVolumeForSpeech = Config.MaximizeVolumeForSpeech,
                    EnableAiTts = Config.EnableAiTts,
                    AiTtsSpeed = Config.AiTtsSpeed,
                    EdgeTtsVoice = Config.EdgeTtsVoice,
                    EdgeTtsWarningVoice = Config.EdgeTtsWarningVoice,
                    PlaybackDeviceId = Config.PlaybackDeviceMoniker,
                    PlaybackDeviceName = Config.PlaybackDeviceName
                };
                _speechService.UpdateBreakWords(Config.TtsBreakWords);
                _alertService = new AlertService(
                    PresentAlert,
                    _speechService.PlayAlert,
                    interruptAudio: _speechService.Stop,
                    preGenerate: (text, style) => _speechService.PreGenerateCache(
                        text,
                        style == AlertVoiceStyle.Warning));
                _ = _speechService.RemoveCachedPromptsAsync(
                    DefaultSpeechCatalog.RetiredPreviewSamples);
                foreach (DefaultSpeechPrompt prompt in DefaultSpeechCatalog.Prompts)
                {
                    _speechService.PreGenerateCache(
                        prompt.Text,
                        prompt.VoiceStyle == AlertVoiceStyle.Warning);
                }
            }
            else
            {
                _alertService = new AlertService(
                    PresentAlert,
                    _ => { });
            }
            LogStartupStage("speech");
            ScanCommand = new AsyncRelayCommand<string>(
                scanResult => HandleScanAsync(scanResult, ScanInputSource.ManualInput),
                AsyncRelayCommandOptions.AllowConcurrentExecutions);
            OpenSettingsCommand = new RelayCommand(OpenSettings);
            OpenPlaybackCommand = new RelayCommand(OpenPlaybackWindow);
            ToggleModeCommand = new RelayCommand(ToggleMode);
            ToggleRecordingCommand = new AsyncRelayCommand(() => ToggleRecordingAsync());
            ResetEncoderDetectCommand = new AsyncRelayCommand(ResetEncoderDetectAsync);
            CopyMonitorAddressCommand = new AsyncRelayCommand(CopyMonitorAddressAsync);
            SwitchWorkstationCommand = new RelayCommand(SwitchWorkstation);
            ClearScanInputCommand = new RelayCommand(() => ScanInputText = "");
            ClearSearchCommand = new RelayCommand(() => LogSearchText = "");
            StartUiHeartbeat();
            RefreshBarcodes();
            PrimeCommandBarcodeImages();
            IsBusy = true;
            BusyText = AppLanguage.Get("正在加载");
            LogStartupStage("shell-ready");
        }

        /// <summary>
        /// 主窗口显示后才初始化数据库、统计、传输、摄像头和网页服务。
        /// 数据库打开和历史积压扫描可能耗时十几秒，不能阻塞首屏。
        /// </summary>
        internal Task EnsureRuntimeInitializedAsync()
        {
            lock (_runtimeInitializationLock)
            {
                return _runtimeInitializationTask ??= InitializeRuntimeCoreAsync();
            }
        }

        private async Task InitializeRuntimeCoreAsync()
        {
            await Task.Yield();
            RuntimeLog.Info("StartupTrace", "runtime-background-start");
            try
            {
                await Task.Run(ValidatePackagedCapabilities);
            }
            catch (Exception ex)
            {
                RuntimeLog.Error(
                    "StartupTrace",
                    "Packaged capability validation failed",
                    ex);
                await ApplyOnUiThreadAsync(() =>
                {
                    AppDialog.Error(
                        null,
                        AppLanguage.Format(
                            "安装包能力校验失败，程序无法安全启动：{0}",
                            AppLanguage.Translate(ex.Message)),
                        "启动失败");
                    Application.Current?.Shutdown(1);
                });
                return;
            }

            string databaseError = "";
            try
            {
                databaseError = await Task.Run(InitDatabase);
                if (!Capabilities.CanUseTts)
                    await Task.Run(RemoveDisabledTtsCache);
                RuntimeLog.Info("StartupTrace", "runtime-background-database-ready");
            }
            catch (Exception ex)
            {
                databaseError = ex.Message;
                RuntimeLog.Error("StartupTrace", "Runtime database initialization failed", ex);
            }

            await ApplyOnUiThreadAsync(() =>
            {
                if (_isDisposed)
                {
                    DisposeLateInitializedRuntimeServices();
                    return;
                }

                if (!string.IsNullOrWhiteSpace(databaseError))
                {
                    AppDialog.Error(
                        null,
                        $"数据库初始化失败，部分功能将不可用：{databaseError}",
                        "启动警告");
                }

                InitializeRecordingTransfers();
                RefreshTodayStats();
                RestoreRecentScanRecords();
                InitializeSystem();
                InitGlobalKeyboardHook();
                PrimePhotoArchiveResume();
                Volatile.Write(ref _runtimeInitialized, 1);
                IsBusy = false;
                BusyText = "";
                RuntimeLog.Info("StartupTrace", "runtime-background-ready");
            });
        }

        private void DisposeLateInitializedRuntimeServices()
        {
            try { _archiveService?.Dispose(); } catch { }
            try { _scanAudit?.Dispose(); } catch { }
            try { _db?.Dispose(); } catch { }
        }

        /// <summary>启动时预生成一次指令条码图片，用户点"打开所在位置"时目录里已经有文件</summary>
        private void PrimeCommandBarcodeImages() =>
            _ = PrimeCommandBarcodeImagesAsync();

        private async Task PrimeCommandBarcodeImagesAsync()
        {
            try
            {
                await RefreshCommandBarcodeImageFilesAsync();
            }
            catch (Exception ex)
            {
                RuntimeLog.Error("Print", "Generating command barcode images failed", ex);
            }
        }

        private void PrimePhotoArchiveResume()
        {
            if (!Capabilities.CanOperatePhoto)
                return;

            _ = Task.Run(async () =>
            {
                try
                {
                    await PhotoCaptureService.ResumePendingArchivesAsync();
                }
                catch (Exception ex)
                {
                    RuntimeLog.Error(
                        "Photo",
                        "Resuming pending photo archives failed",
                        ex);
                }
            });
        }

        private static void RemoveDisabledTtsCache()
        {
            foreach (string path in new[]
                     {
                         AppPaths.TtsCacheDir,
                         Path.Combine(AppContext.BaseDirectory, "tts_cache")
                     })
            {
                try
                {
                    if (Directory.Exists(path))
                        Directory.Delete(path, recursive: true);
                }
                catch (Exception ex)
                {
                    RuntimeLog.Error(
                        "Speech",
                        $"Removing disabled TTS cache failed: {path}",
                        ex);
                }
            }
        }

        private static void ValidatePackagedCapabilities()
        {
            string manifestPath = Path.Combine(
                AppContext.BaseDirectory,
                "ProductCapabilities.json");
            bool packagedDirectory = string.Equals(
                    Path.GetFileName(Path.TrimEndingDirectorySeparator(
                        AppContext.BaseDirectory)),
                    "app",
                    StringComparison.OrdinalIgnoreCase)
                || File.Exists(Path.Combine(
                    AppContext.BaseDirectory,
                    BrandMetadata.PackageEditionMarker))
                || File.Exists(Path.Combine(
                    AppContext.BaseDirectory,
                    "AppxManifest.xml"));
            if (!File.Exists(manifestPath))
            {
                if (packagedDirectory)
                    throw new InvalidDataException("安装包缺少 ProductCapabilities.json");
                return;
            }

            byte[] jsonBytes = File.ReadAllBytes(manifestPath);
            ProductFeatures packaged = ProductFeaturesJson.Parse(jsonBytes);
            ProductFeatures embedded = BrandMetadata.ProductFeatures;
            if (packaged != embedded)
            {
                throw new InvalidDataException(
                    "ProductCapabilities.json 与程序内置软件能力不一致");
            }
            string actualHash = Convert.ToHexString(
                SHA256.HashData(jsonBytes)).ToLowerInvariant();
            if (!string.Equals(
                    actualHash,
                    BrandMetadata.CapabilityIdentity.FeaturesSha256,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    "ProductCapabilities.json 的 SHA256 与内置软件能力不一致");
            }

            if (embedded.Inputs.VisionObb
                && (!VisionObbHost.IsAvailable
                    || (packagedDirectory
                        && !new[]
                        {
                            "ExpressPackingMonitoring.Vision.Obb.dll",
                            "onnxruntime.dll",
                            "DirectML.dll",
                            Path.Combine("models", "vision-obb.onnx")
                        }.All(relative => File.Exists(Path.Combine(
                            AppContext.BaseDirectory,
                            relative))))))
            {
                throw new InvalidOperationException(
                    "软件配置声明启用面单识别，但当前安装缺少 OBB/ONNX/DirectML 资源");
            }
            ValidateTtsRuntimeResources(
                AppContext.BaseDirectory,
                packagedDirectory,
                WinRtPlacementService.IsModernWindows,
                embedded.Tts);
        }

        internal static void ValidateTtsRuntimeResources(
            string baseDirectory,
            bool packagedDirectory,
            bool modernWindows,
            bool ttsEnabled)
        {
            if (!ttsEnabled || !packagedDirectory)
                return;

            string normalizedBase = Path.GetFullPath(baseDirectory);
            bool hasEdgeTts = Directory.EnumerateFiles(
                    normalizedBase,
                    "EdgeTTS*.dll",
                    SearchOption.TopDirectoryOnly)
                .Any();
            if (!hasEdgeTts)
            {
                throw new InvalidOperationException(
                    "软件配置声明启用 TTS，但当前安装缺少 WinTts/EdgeTTS 运行时");
            }

            // Win7 有意把 WinRT/WinTts 移到 winrt-disabled，系统语音回退不可用；
            // 在线 EdgeTTS 仍是主路径，不能要求这些文件留在根目录。
            if (!modernWindows)
                return;

            if (!File.Exists(Path.Combine(
                    normalizedBase,
                    "ExpressPackingMonitoring.WinTts.dll"))
                || !File.Exists(Path.Combine(
                    normalizedBase,
                    "WinRT.Runtime.dll")))
            {
                throw new InvalidOperationException(
                    "软件配置声明启用 TTS，但当前安装缺少 WinTts/EdgeTTS 运行时");
            }
        }

        /// <summary>
        /// 重新生成整套指令条码图片（固定目录、覆盖旧文件），返回生成的张数。
        /// 图片是可再生内容，失败只记录日志，不影响界面。
        /// </summary>
        public int RefreshCommandBarcodeImageFiles()
        {
            try
            {
                return BarcodePrintService.WriteAll(
                    AppPaths.CommandBarcodeImageDir,
                    CommandBarcodePrintItems,
                    AppLanguage.Get("指令条码"),
                    AppLanguage.Get("打印条码说明"));
            }
            catch (Exception ex)
            {
                RuntimeLog.Error("Print", "Generating command barcode images failed", ex);
                return 0;
            }
        }

        internal async Task<int> RefreshCommandBarcodeImageFilesAsync()
        {
            await _commandBarcodeImageGeneration.WaitAsync();
            try
            {
                return await WpfStaThread.RunAsync(
                    RefreshCommandBarcodeImageFiles,
                    "指令条码图片生成");
            }
            finally
            {
                _commandBarcodeImageGeneration.Release();
            }
        }

        private void InitGlobalKeyboardHook()
        {
            _globalKeyboardRuntime = new GlobalKeyboardRuntimeController(
                new GlobalKeyboardHook(),
                OnGlobalBarcodeScanned);
            ApplyGlobalKeyboardConfig();
        }

        private void ApplyGlobalKeyboardConfig()
        {
            _globalKeyboardRuntime?.Apply(Config, IsAutoSubmitScanCandidate);
        }

        internal void SetMainWindowInTray(bool isInTray, bool? sessionTrayOverride = null)
        {
            ApplyGlobalKeyboardConfig();
            _globalKeyboardRuntime?.SetTrayState(isInTray, sessionTrayOverride);
        }

        private void OnGlobalBarcodeScanned(string barcode)
        {
            if (_isDisposed || _shutdownRequested) return;
            _ = HandleScanAsync(barcode, ScanInputSource.ScannerGlobal);
        }

        internal Task SubmitScanFromUiAsync(string scanResult, bool scannerLike) =>
            HandleScanAsync(
                scanResult,
                scannerLike
                    ? ScanInputSource.ScannerTextBox
                    : ScanInputSource.ManualInput);

        private void InitializeCameraBarcodeRecognition()
        {
            _cameraBarcodeRecognition = new CameraBarcodeRecognitionService(
                IsAutoSubmitScanCandidate,
                _ => TimeSpan.FromSeconds(Config.CameraSameBarcodeConfirmationSeconds),
                () => TimeSpan.FromSeconds(Config.CameraBarcodeRearmSeconds),
                guideIntervalProvider: () => CameraBarcodeSpeed.GuideIntervalFor(
                    Config.CameraBarcodeRecognitionSpeed,
                    _actualCameraFps),
                guideGeometryProvider: () =>
                    // 叠加画面用那一路自己的取景框：主画面那套比例是按打包台构图调的，
                    // 原样套过去会错位；那一路的取景框与 PiP 显示的是同一块 ROI，所画即所识别。
                    ActiveBarcodeOverlayChannel is { } barcodeChannel
                        ? GetOverlayGuideGeometry(barcodeChannel.Number)
                        // 主摄这条路与绘制同源：配置里存的是原生坐标，识别吃的是旋转后的帧坐标。
                        : MainCameraBarcodeGuideGeometry,
                confirmationHitsProvider: () => Config.CameraSameBarcodeConfirmationHits,
                qrCodeEnabledProvider: () => Config.EnableCameraBarcodeQrCode,
                visionObbProvider: () => (
                    ShouldRunVisionObb,
                    AppPaths.ResolveCameraVisionModelPath()),
                fastGuideIntervalProvider: () => CameraBarcodeSpeed.GuideIntervalFor(
                    CameraBarcodeSpeed.Realtime,
                    _actualCameraFps),
                visionFollowIntervalProvider:
                    () => CameraBarcodeSpeed.VisionFollowIntervalFor(
                        _actualCameraFps,
                        Config.CameraBarcodeRecognitionSpeed),
                cameraBarcodeDecodingEnabledProvider:
                    () => Config.EnableCameraBarcodeRecognition,
                visionObbDecodingEnabledProvider:
                    () => Config.EnableCameraBarcodeEnhancedRecognition
                        && !ShouldUseOverlayChannelForBarcode,
                barcodeRecognitionPercentProvider:
                    () => Config.CameraBarcodeRecognitionPercent);
            _cameraBarcodeRecognition.StatusChanged += OnCameraBarcodeStatusChanged;
            _cameraBarcodeRecognition.BarcodeConfirmedWithGeometry += OnCameraBarcodeConfirmedWithGeometry;
            _cameraBarcodeRecognition.BarcodeConfirmed += OnCameraBarcodeConfirmed;
            _cameraBarcodeRecognition.InvalidCandidate += OnCameraBarcodeInvalidCandidate;

            _cameraVisionSmartZoomRecognition = new CameraBarcodeRecognitionService(
                IsAutoSubmitScanCandidate,
                _ => TimeSpan.FromSeconds(Config.CameraSameBarcodeConfirmationSeconds),
                () => TimeSpan.FromSeconds(Config.CameraBarcodeRearmSeconds),
                guideIntervalProvider: () => CameraBarcodeSpeed.GuideIntervalFor(
                    Config.CameraBarcodeRecognitionSpeed,
                    _actualCameraFps),
                guideGeometryProvider: () => MainCameraBarcodeGuideGeometry,
                confirmationHitsProvider: () => Config.CameraSameBarcodeConfirmationHits,
                qrCodeEnabledProvider: () => false,
                visionObbProvider: () => (
                    ShouldRunSeparateCameraSmartZoom,
                    AppPaths.ResolveCameraVisionModelPath()),
                fastGuideIntervalProvider: () => CameraBarcodeSpeed.GuideIntervalFor(
                    CameraBarcodeSpeed.Realtime,
                    _actualCameraFps),
                visionFollowIntervalProvider:
                    () => CameraBarcodeSpeed.VisionFollowIntervalFor(
                        _actualCameraFps,
                        Config.CameraBarcodeRecognitionSpeed),
                cameraBarcodeDecodingEnabledProvider: () => false,
                visionObbDecodingEnabledProvider: () => false,
                barcodeRecognitionPercentProvider:
                    () => Config.CameraBarcodeRecognitionPercent);
            _cameraVisionSmartZoomRecognition.StatusChanged +=
                OnCameraVisionSmartZoomStatusChanged;
        }

        private string _lastBarcodeSourceLogState = "";
        private int _cameraBarcodeStatusApplyPending;
        private CameraBarcodeRecognitionStatus _latestCameraBarcodeStatus;
        private int _cameraVisionStatusApplyPending;
        private CameraBarcodeRecognitionStatus _latestCameraVisionStatus;

        private bool CanSubmitCameraBarcode()        {
            return Config?.EnableCameraBarcodeRecognition == true
                && !_isDisposed
                && !_shutdownRequested
                && !_isSetupWizardActive
                && !_isCameraSleeping
                && !IsBusy;
        }

        private bool CanSubmitCameraVisionFrame(bool allowWhileBusy = false)
        {
            return (Config?.EnableCameraBarcodeRecognition == true
                    || Config?.EnableVisionObbSmartZoom == true)
                && !_isDisposed
                && !_shutdownRequested
                && !_isSetupWizardActive
                && !_isCameraSleeping
                && (allowWhileBusy || !IsBusy);
        }

        /// <summary>
        /// 提交一帧给「摄像头自动识别面单」。
        /// <paramref name="sourceChannelNumber"/> 标明这一帧来自哪一路（0 = 主摄像头）：
        /// 识别来源永远是"选一路"，多路都提交会让稳定性追踪器在几种画面之间反复归零，反而谁都认不出来。
        /// </summary>
        private void TrySubmitCameraBarcodeFrame(Mat frame, int sourceChannelNumber)
        {
            int expectedChannel = ShouldUseOverlayChannelForBarcode
                ? Config?.CameraBarcodeRecognitionChannel ?? 0
                : 0;

            if (sourceChannelNumber != expectedChannel)
            {
                LogBarcodeSubmitDiagnostic(sourceChannelNumber, expectedChannel, accepted: false, "来源不匹配");
                return;
            }

            if (!CanSubmitCameraVisionFrame())
            {
                // 录像/确认阶段 IsBusy 会挡住普通识别提交，但 OBB 框不应因此
                // 消失。这里只把视觉帧送进 OBB worker，不触发条码解码。
                if (ShouldRunVisionObb
                    && CanSubmitCameraVisionFrame(allowWhileBusy: true)
                    && _cameraBarcodeRecognition?.TrySubmitVisionFrame(frame) == true)
                {
                    LogBarcodeSubmitDiagnostic(
                        sourceChannelNumber,
                        expectedChannel,
                        accepted: true,
                        "忙碌阶段仅更新 OBB");
                    return;
                }
                LogBarcodeSubmitDiagnostic(sourceChannelNumber, expectedChannel, accepted: false, "前置条件不满足");
                return;
            }

            // 叠加画面强制解码：面单放好后那一幕是静止的，不跳过运动门控就永远认不出来。
            CameraBarcodeFrameIntent intent = CameraBarcodeFrameIntentPolicy.Resolve(
                forceBarcodeDecode: sourceChannelNumber > 0,
                updateVision: ShouldRunVisionObb);
            bool accepted = _cameraBarcodeRecognition?.TrySubmitFrame(
                frame,
                intent) == true;
            LogBarcodeSubmitDiagnostic(
                sourceChannelNumber,
                expectedChannel,
                accepted,
                accepted ? "已提交" : "识别服务拒绝");
        }

        /// <summary>
        /// 副摄像头负责条码解码时，智能跟随仍固定读取主摄画面。
        /// 独立的视觉队列只产生 OBB，不参与任何条码或录像状态判断。
        /// </summary>
        private void TrySubmitCameraSmartZoomFrame(Mat frame)
        {
            if (!ShouldRunSeparateCameraSmartZoom || !CanSubmitCameraVisionFrame())
                return;

            _cameraVisionSmartZoomRecognition?.TrySubmitFrame(
                frame,
                CameraBarcodeFrameIntentPolicy.Resolve(
                    forceBarcodeDecode: false,
                    updateVision: true));
        }

        /// <summary>
        /// 面单识别来源诊断：只在状态发生变化时记一条，用来定位
        /// "换了识别摄像头却认不出来"卡在哪一环（来源不匹配 / 前置条件不满足 / 识别服务拒绝 / 已提交）。
        /// </summary>
        private void LogBarcodeSubmitDiagnostic(
            int sourceChannelNumber,
            int expectedChannel,
            bool accepted,
            string reason)
        {
            // 只看"来源决策"本身的变化：主路和叠加路是每帧交替调用同一入口的，
            // 把调用方或 accepted 放进状态键都会变成每帧一条、把日志刷爆。
            string state = $"expect={expectedChannel}|hasFrame={HasOverlayFrame} "
                + $"|cfg={Config?.CameraBarcodeRecognitionChannel}";
            if (string.Equals(state, _lastBarcodeSourceLogState, StringComparison.Ordinal))
                return;

            _lastBarcodeSourceLogState = state;
            RuntimeLog.Info(
                "BarcodeSource",
                $"识别提交状态变化 source={(sourceChannelNumber > 0 ? $"副画面 {sourceChannelNumber}" : "主画面")} "
                + $"expect={expectedChannel} accepted={accepted} reason={reason} "
                + $"hasOverlayFrame={HasOverlayFrame} "
                + $"configChannel={Config?.CameraBarcodeRecognitionChannel}");
        }

        public async Task<string> ScanHostPairingQrAsync(CancellationToken cancellationToken)
        {
            TaskCompletionSource<string> scan = new(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_cameraPairingQrLock)
            {
                if (_cameraPairingQrScan != null)
                    throw new InvalidOperationException("正在识别连接二维码");
                _cameraPairingQrScan = scan;
            }

            try
            {
                return await scan.Task.WaitAsync(cancellationToken);
            }
            finally
            {
                lock (_cameraPairingQrLock)
                {
                    if (ReferenceEquals(_cameraPairingQrScan, scan))
                        _cameraPairingQrScan = null;
                }
            }
        }

        private void TrySubmitCameraPairingQrFrame(Mat frame)
        {
            TaskCompletionSource<string> scan;
            lock (_cameraPairingQrLock)
                scan = _cameraPairingQrScan;
            if (scan == null || scan.Task.IsCompleted
                || Interlocked.CompareExchange(ref _cameraPairingQrDecodeBusy, 1, 0) != 0)
                return;

            Mat copy = frame.Clone();
            _ = Task.Run(() =>
            {
                try
                {
                    string result = _cameraPairingQrDecoder.Decode(copy);
                    if (!string.IsNullOrWhiteSpace(result))
                        scan.TrySetResult(result);
                }
                catch (Exception ex)
                {
                    RuntimeLog.Warn("备份主机", $"识别连接二维码失败：{ex.Message}");
                }
                finally
                {
                    copy.Dispose();
                    Interlocked.Exchange(ref _cameraPairingQrDecodeBusy, 0);
                }
            });
        }

        private void OnCameraBarcodeConfirmed(string code)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null)
                return;

            _ = dispatcher.BeginInvoke(new Action(() =>
            {
                if (CameraBarcodeRuntimeOptions.ShadowMode)
                {
                    LogBarcodeRecordingComparison(code, fromCamera: true, dryRun: true);
                    return;
                }

                CameraBarcodeConfirmedEvent confirmed =
                    Interlocked.Exchange(
                        ref _pendingCameraBarcodeConfirmation,
                        null);
                bool decodedByVisionObb = confirmed?.DecodedByVisionObb == true;
                if (CanSubmitCameraBarcode())
                {
                    ScanInputSource source = decodedByVisionObb
                        ? ScanInputSource.CameraObb
                        : ScanInputSource.CameraZxing;
                    _ = HandleScanAsync(
                        code,
                        source,
                        decodedByVisionObb,
                        confirmed?.VisionObbDiagonalPixels,
                        confirmed?.VisionObbDiagonalPercent);
                }
            }));
        }

        private void OnCameraBarcodeConfirmedWithGeometry(CameraBarcodeConfirmedEvent confirmed)
        {
            Interlocked.Exchange(
                ref _pendingCameraBarcodeConfirmation,
                confirmed);
        }

        private void OnCameraBarcodeStatusChanged(CameraBarcodeRecognitionStatus status)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null)
                return;

            Interlocked.Exchange(ref _latestCameraBarcodeStatus, status);
            if (Interlocked.Exchange(ref _cameraBarcodeStatusApplyPending, 1) != 0)
                return;
            _ = dispatcher.BeginInvoke(new Action(() =>
            {
                Interlocked.Exchange(ref _cameraBarcodeStatusApplyPending, 0);
                CameraBarcodeRecognitionStatus latest =
                    Interlocked.Exchange(ref _latestCameraBarcodeStatus, null!);
                if (latest != null && !_isDisposed)
                    ApplyCameraBarcodeStatus(latest);
            }), System.Windows.Threading.DispatcherPriority.Background);
        }

        private void OnCameraVisionSmartZoomStatusChanged(
            CameraBarcodeRecognitionStatus status)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null)
                return;

            Interlocked.Exchange(ref _latestCameraVisionStatus, status);
            if (Interlocked.Exchange(ref _cameraVisionStatusApplyPending, 1) != 0)
                return;
            _ = dispatcher.BeginInvoke(
                new Action(() =>
                {
                    Interlocked.Exchange(ref _cameraVisionStatusApplyPending, 0);
                    CameraBarcodeRecognitionStatus latest =
                        Interlocked.Exchange(ref _latestCameraVisionStatus, null!);
                    if (latest != null && !_isDisposed)
                        ApplyCameraVisionSmartZoomStatus(latest);
                }),
                System.Windows.Threading.DispatcherPriority.Background);
        }

        private void ApplyCameraVisionSmartZoomStatus(
            CameraBarcodeRecognitionStatus status)
        {
            if (_isDisposed || !ShouldRunSeparateCameraSmartZoom)
                return;

            SetCameraVisionModelAvailable(status.VisionObbAvailable);
            CameraVisionObbDetections = status.ObbDetections ?? [];
            CameraVisionSupportsBarcodeDetection =
                status.SupportsBarcodeDetection;
            UpdateCameraVisionSmartZoomTarget();
        }

        private void OnCameraBarcodeInvalidCandidate(string code)
        {
            if (_isDisposed || Config?.EnableCameraBarcodeRecognition != true)
                return;

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null)
                return;

            _ = dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isDisposed || Config == null)
                    return;

                string hint = CameraBarcodeCandidatePolicy.GetOrderIdLengthHint(Config.OrderIdRegex);
                string message = string.IsNullOrEmpty(hint)
                    ? $"识别到非面单条码：{code}，已忽略"
                    : $"条码长度不符：实际 {code.Length} 位（{hint}），已忽略";
                RuntimeLog.Warn("CameraBarcode", $"Invalid candidate ignored: {code}");
                ShowToast(message, ToastSeverity.Warning);
            }));
        }

        private void ApplyCameraBarcodeStatus(CameraBarcodeRecognitionStatus status)
        {
            if (_isDisposed)
                return;

            VisionObbDetection? mappedSelection = null;
            if (!ShouldRunSeparateCameraSmartZoom)
            {
                SetCameraVisionModelAvailable(status.VisionObbAvailable);
                CameraVisionObbDetections = status.ObbDetections ?? [];
                CameraVisionSupportsBarcodeDetection =
                    status.SupportsBarcodeDetection;
                if (status.SelectedObbDetection is { } selected)
                {
                    mappedSelection =
                        VisionSmartZoomPolicy.ResolveWaybillSelection(
                            CameraVisionObbDetections,
                            selected);
                    CameraVisionSelectedObbDetection = mappedSelection;
                }
                else if (!IsCameraBarcodeConfirmed
                    || status.State == CameraBarcodeRecognitionState.Confirmed)
                {
                    CameraVisionSelectedObbDetection = null;
                }
            }
            UpdateCameraVisionSmartZoomTarget(
                ShouldRunSeparateCameraSmartZoom
                    ? null
                    : status.SelectedObbDetection);
            if (!status.BarcodeDecodingEvaluated)
                return;
            if (Config?.EnableCameraBarcodeRecognition != true)
                return;

            if (status.State == CameraBarcodeRecognitionState.Confirmed)
            {
                _cameraBarcodeFeedbackCts?.Cancel();
                var cts = _cameraBarcodeFeedbackCts = new CancellationTokenSource();
                _cameraVisionConfirmedByObb = mappedSelection is not null;
                OnPropertyChanged(nameof(CameraVisionGuideUsesRecognitionColor));
                IsCameraBarcodeCandidate = false;
                IsCameraBarcodeConfirmed = true;
                CameraBarcodeStatusText = $"已识别 {status.Code}";
                _ = ResetCameraBarcodeFeedbackAsync(cts);
                return;
            }

            if (IsCameraBarcodeConfirmed)
                return;

            IsCameraBarcodeCandidate = status.State == CameraBarcodeRecognitionState.Candidate;
            CameraBarcodeStatusText = IsCameraBarcodeCandidate ? "识别中，请保持稳定" : "将面单条形码放入框内";
        }

        private async Task ResetCameraBarcodeFeedbackAsync(CancellationTokenSource cts)
        {
            try
            {
                await Task.Delay(1200, cts.Token);
                if (!cts.IsCancellationRequested && !_isDisposed)
                {
                    IsCameraBarcodeConfirmed = false;
                    _cameraVisionConfirmedByObb = false;
                    IsCameraBarcodeCandidate = false;
                    CameraBarcodeStatusText = "将面单条形码放入框内";
                }
            }
            catch (OperationCanceledException) { }
        }

        private void ResetCameraBarcodeRecognition(
            bool preserveConfirmedCodes = false,
            bool forceReleaseVisionRuntime = false)
        {
            _cameraBarcodeFeedbackCts?.Cancel();
            _cameraBarcodeRecognition?.Reset(
                preserveConfirmedCodes,
                releaseVisionRuntime: forceReleaseVisionRuntime || !ShouldRunVisionObb);
            _cameraVisionSmartZoomRecognition?.Reset(
                preserveConfirmedCodes,
                releaseVisionRuntime:
                    forceReleaseVisionRuntime || !ShouldRunSeparateCameraSmartZoom);
            IsCameraBarcodeCandidate = false;
            IsCameraBarcodeConfirmed = false;
            _cameraVisionConfirmedByObb = false;
            CameraVisionObbDetections = [];
            CameraVisionSelectedObbDetection = null;
            CameraVisionSupportsBarcodeDetection = false;
            CameraVisionSmartZoomTarget = null;
            CameraBarcodeStatusText = "将面单条形码放入框内";
        }

        private void StartUiHeartbeat()
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null) return;

            _lastUiHeartbeatAt = DateTime.Now;
            Interlocked.Exchange(ref _archiveUiHeartbeatUtcTicks, DateTime.UtcNow.Ticks);
            _uiHeartbeatTimer = new System.Windows.Threading.DispatcherTimer(
                System.Windows.Threading.DispatcherPriority.Normal,
                dispatcher)
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _uiHeartbeatTimer.Tick += (_, __) =>
            {
                DateTime now = DateTime.Now;
                TimeSpan heartbeatGap = now - _lastUiHeartbeatAt;
                if (heartbeatGap >= UiHeartbeatStallThreshold
                    && now - _lastUiHeartbeatStallLogAt >= TimeSpan.FromSeconds(30))
                {
                    _lastUiHeartbeatStallLogAt = now;
                    RuntimeLog.Warn(
                        "UiHeartbeat",
                        $"UI thread stalled for {heartbeatGap.TotalSeconds:F1}s");
                    LogResourceHealthIfDue("ui-heartbeat-stall", force: true);
                }
                _lastUiHeartbeatAt = now;
                Interlocked.Exchange(ref _archiveUiHeartbeatUtcTicks, DateTime.UtcNow.Ticks);
                if (_mobileBackupStatusDate != DateTime.Today)
                    RefreshMobileBackupStatuses();
                if (DateTime.Now - _lastUserscriptStatusRefreshAt >= TimeSpan.FromSeconds(15))
                    RefreshUserscriptStatus();
                QueueRecordingWorkstationHeartbeat();
            };
            _uiHeartbeatTimer.Start();
        }

        /// <summary>
        /// 把老的设备录像目录搬到新命名下（完整设备号）并回写数据库路径。
        ///
        /// 放到后台线程：要枚举本地录像根和各个 NAS 归档根，NAS 不可达时枚举会卡住，
        /// 不能让它拖慢启动。整个过程可重复执行且自愈，所以这轮没做完的下次启动会接着做。
        /// </summary>
        private void StartDeviceFolderMigration()
        {
            VideoDatabase database = _db;
            if (database == null)
                return;

            _ = Task.Run(() =>
            {
                try
                {
                    DeviceFolderMigrationSummary summary = new RecordingDeviceFolderMigrator(
                        database,
                        ResolveDeviceFolderMigrationRoots).Run();
                    if (!summary.DidAnything)
                        return;

                    // 目录搬完立刻重建"昵称 -> 设备目录"的快捷方式，
                    // 否则链接还指向已经搬走的老目录，要等下一次备份或改名才会修。
                    try { _webServer?.RefreshRecordingDeviceIndex(); }
                    catch (Exception ex)
                    {
                        RuntimeLog.Warn("MobileBackup", $"迁移后刷新设备快捷方式失败：{ex.Message}");
                    }

                    // 目录名突然变了会让人困惑，所以整理完提示一次；细节在 runtime.log 里。
                    Application.Current?.Dispatcher.InvokeAsync(() =>
                    {
                        if (_isDisposed) return;
                        ShowToast(
                            $"已整理 {summary.MovedDirectories} 个设备录像目录",
                            ToastSeverity.Information);
                    });
                }
                catch (Exception ex)
                {
                    RuntimeLog.Warn("MobileBackup", $"设备目录迁移未完成，下次启动会重试：{ex.Message}");
                }
            });
        }

        /// <summary>
        /// 迁移要覆盖的根目录：本地录像根 + 所有配置过的备份位置。
        /// NAS 离线时对应的根会在枚举阶段被跳过，不影响本地迁移。
        /// </summary>
        private IReadOnlyList<string> ResolveDeviceFolderMigrationRoots()
        {
            var roots = new List<string>();
            try
            {
                string localRoot = ResolveBestStoragePath();
                if (!string.IsNullOrWhiteSpace(localRoot))
                    roots.Add(localRoot);
            }
            catch (Exception ex)
            {
                RuntimeLog.Warn("MobileBackup", $"设备目录迁移：本地录像根解析失败：{ex.Message}");
            }

            try
            {
                roots.AddRange(StorageLocationResolver.GetOrderedBackupLocations(Config)
                    .Select(location => location.Path)
                    .Where(path => !string.IsNullOrWhiteSpace(path)));
            }
            catch (Exception ex)
            {
                RuntimeLog.Warn("MobileBackup", $"设备目录迁移：备份位置解析失败：{ex.Message}");
            }

            return roots;
        }

        private string InitDatabase()
        {
            try
            {
                if (_archiveService != null)
                {
                    _archiveService.BackupTargetAvailabilityChanged -=
                        OnArchiveTargetAvailabilityChanged;
                    _archiveService.WorkerStateChanged -= OnArchiveWorkerStateChanged;
                    _archiveService.ArchiveQueueChanged -= OnArchiveQueueChanged;
                    _archiveService.Dispose();
                }
                _db = new VideoDatabase(_dbFilePath);
                _db.VideoRecordFinalized += OnVideoRecordFinalized;
                _scanAudit?.Dispose();
                _scanAudit = new ScanAuditRecorder(AppPaths.ScanEventDatabasePath);
                RecoverInterruptedRecordingDeletes();
                _archiveTargetUnavailable = false;
                _archiveUnavailableRoot = "";
                _archiveService = new ArchiveService(
                    _db,
                    new NasArchiveProvider(),
                    archiveTargetResolver: () =>
                        StorageLocationResolver.GetOrderedBackupLocations(Config),
                    loadStateProvider: GetArchiveLoadState);
                _archiveService.BackupTargetAvailabilityChanged +=
                    OnArchiveTargetAvailabilityChanged;
                _archiveService.WorkerStateChanged += OnArchiveWorkerStateChanged;
                _archiveService.ArchiveQueueChanged += OnArchiveQueueChanged;
                _nasCircularCleanup = new NasCircularCleanupService(_db);
                RefreshArchiveBackupSummary();
                StartDeviceFolderMigration();
                return "";
            }
            catch (Exception ex)
            {
                _archiveService = null;
                _nasCircularCleanup = null;
                try { _db?.Dispose(); } catch { }
                _db = null;
                return ex.Message;
            }
        }

        private void ToggleMode()
        {
            // 切换立即生效：滑动动画由 ModeTransitionButton 自己播放，
            // 这里再等一次动画时长只会让点击看起来没反应。
            CurrentMode = CurrentMode == "发货" ? "退货" : "发货";
            ShowToast($"已切换为: {CurrentMode}");
            Speak(CurrentMode == "发货" ? DefaultSpeechCatalog.SwitchToShipping : DefaultSpeechCatalog.SwitchToReturn);
        }

        // ========================== 核心逻辑：手动开始录像 ==========================
        private async Task ToggleRecordingAsync(string auditEventId = null)
        {
            await NotifyUserActivityAsync();
            if (!IsRuntimeInitialized || IsBusy || _isDisposed || _shutdownRequested) return;
            if (_purposeSwitchPending && !IsRecording)
            {
                ShowToast("正在切换用途，暂时不能开始录像", ToastSeverity.Information);
                return;
            }
            if (!await _recorderLock.WaitAsync(0)) return;

            try
            {
                if (IsRecording)
                {
                    long stoppedRecordId = _currentRecordId;
                    _scanAudit?.RecordStopRequested(ScanStopOrigin.ManualButton);
                    await StopWithManualAnnouncementAsync();
                    QueuePostStopMux("手动停止", stoppedRecordId);
                    CurrentOrderId = "";
                    ScanInputText = "";
                    ShowToast("已手动停止录制");
                    return;
                }
                else
                {
                    // 如果扫码框为空，用开始时间生成内部占位名；文件名只保留日期和时间。
                    string input = ScanInputText?.Trim().ToUpper() ?? "";
                    if (string.IsNullOrWhiteSpace(auditEventId) && !string.IsNullOrWhiteSpace(input))
                    {
                        auditEventId = _scanAudit?.Begin(
                            ScanInputSource.ManualInput,
                            input,
                            JdBarcodePolicy.Normalize(input),
                            IsRecording,
                            _currentRecordId) ?? "";
                        _scanAudit?.RecordDecision(
                            auditEventId,
                            BarcodeRecordingDecisionAction.StartRecording.ToString(),
                            "ManualStart",
                            "start_requested",
                            _currentRecordId);
                    }
                    if (string.IsNullOrWhiteSpace(input))
                    {
                        CurrentOrderId = ManualRecordingNamePolicy.CreatePlaceholder(DateTime.Now);
                    }
                    else
                    {
                        CurrentOrderId = input;
                    }

                    // 手动开录没有单号也要跟随当前 YOLO 放大框；
                    // 只有确实没有可用目标时才回退到固定取景框。
                    StartZoomForScan();

                    if (Config.EnableEventRecordingBuffer)
                    {
                        _pendingPreRecordFrames = SnapshotPreRecordFrames(
                            DateTime.Now,
                            out _pendingPreRecordStartTime,
                            out _pendingPreRecordTimestamps);
                    }
                    _scanAudit?.PrepareStart(auditEventId ?? "");
                    await InternalStartRecordingAsync();
                    ScanInputText = ""; // 启动录制后清空

                    // 没有输入单号时语音提示（不打断"开始录制"，排队等播完后再警告）
                    if (CurrentOrderId.StartsWith("MAN_"))
                    {
                        PublishScannerAlert(
                            "missing-order-number",
                            "警告：没有单号",
                            DefaultSpeechCatalog.MissingOrderNumber,
                            repeatCount: 2);
                    }

                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ToggleRecording] 严重异常: {ex.Message}");
                RuntimeLog.Error("Recording", "Manual recording toggle failed", ex);
                _scanAudit?.RecordEventFailed(auditEventId ?? "", "manual_start_exception", ex.Message);
            }
            finally
            {
                _recorderLock.Release();
            }
        }

        private async Task HandleScanAsync(
            string scanResult,
            ScanInputSource source = ScanInputSource.ManualInput,
            bool decodedByVisionObb = false,
            double? visionObbDiagonalPixels = null,
            double? visionObbDiagonalPercent = null,
            string auditEventId = null)
        {
            string effectiveAuditEventId = auditEventId ?? "";
            if (string.IsNullOrWhiteSpace(effectiveAuditEventId))
            {
                string normalized = JdBarcodePolicy.Normalize(scanResult);
                if (!string.IsNullOrWhiteSpace(normalized))
                {
                    effectiveAuditEventId = _scanAudit?.Begin(
                        source,
                        scanResult,
                        normalized,
                        IsRecording,
                        _currentRecordId) ?? "";
                }
            }
            try
            {
                await HandleScanCoreAsync(
                    scanResult,
                    source,
                    decodedByVisionObb,
                    visionObbDiagonalPixels,
                    visionObbDiagonalPercent,
                    effectiveAuditEventId);
            }
            catch (Exception exception)
            {
                RuntimeLog.Error(
                    "Scan",
                    $"Unhandled scan failure source={source.ToStorageValue()}",
                    exception);
                _scanAudit?.RecordEventFailed(
                    effectiveAuditEventId,
                    "scan_unhandled_exception",
                    exception.Message);
            }
        }

        private async Task HandleScanCoreAsync(
            string scanResult,
            ScanInputSource source,
            bool decodedByVisionObb,
            double? visionObbDiagonalPixels,
            double? visionObbDiagonalPercent,
            string existingAuditEventId)
        {
            await NotifyUserActivityAsync();
            bool fromCamera = source.IsCamera();
            BarcodeRecordingDecision decision = EvaluateBarcodeRecordingDecision(scanResult, fromCamera);
            string auditEventId = existingAuditEventId ?? "";
            _scanAudit?.RecordDecision(
                auditEventId,
                decision.Action.ToString(),
                decision.Reason.ToString(),
                GetScanOutcome(decision),
                _currentRecordId);
            if (CameraBarcodeRuntimeOptions.ShadowMode)
                LogBarcodeRecordingComparison(decision, fromCamera, dryRun: false);

            if (decision.Reason == BarcodeRecordingDecisionReason.CannotProcess)
            {
                if (TryQueueScanForRetry(
                        decision.NormalizedValue,
                        source,
                        decodedByVisionObb,
                        visionObbDiagonalPixels,
                        visionObbDiagonalPercent,
                        "程序忙碌",
                        auditEventId))
                {
                    return;
                }
                ScanInputText = "";
                return;
            }
            if (decision.Reason == BarcodeRecordingDecisionReason.EmptyInput)
                return;

            string upperResult = decision.NormalizedValue;
            // 编码失败后的去抖窗口内，忽略同一单号的摄像头确认，避免连环重扫。
            if (fromCamera
                && _cameraStartFailedSuppression.IsSuppressed(
                    upperResult,
                    DateTimeOffset.UtcNow,
                    Config?.CameraBarcodeRearmSeconds ?? 3))
            {
                _scanAudit?.RecordDecision(
                    auditEventId,
                    decision.Action.ToString(),
                    "CameraFailedStartRearm",
                    "ignored",
                    _currentRecordId);
                RuntimeLog.Info("CameraBarcode", $"Ignored {upperResult} within failed-start rearm window");
                return;
            }
            // 摄像头触发开始/切换录像后，同码消失时间从这一刻起算，
            // 防止启动流程耗时较长时防重复触发提前失效。
            if (fromCamera
                && _cameraBarcodeRecognition != null
                && (decision.Action == BarcodeRecordingDecisionAction.Start
                    || decision.Action == BarcodeRecordingDecisionAction.Switch))
            {
                _cameraBarcodeRecognition.MarkStartTriggered(upperResult);
            }
            // 立即清空扫码框，防止重复触发
            ScanInputText = "";

            switch (decision.Reason)
            {
                case BarcodeRecordingDecisionReason.CameraCurrentCodeIgnored:
                    RuntimeLog.Info("CameraBarcode", $"Ignored current recording barcode while same-code stop is disabled: {upperResult}");
                    return;
                case BarcodeRecordingDecisionReason.ProductBarcodeIgnored:
                    RuntimeLog.Info("Scan", $"Ignored product barcode: {upperResult}");
                    return;
                case BarcodeRecordingDecisionReason.CooldownOrderQueued:
                    _pendingScanDuringCooldown = upperResult;
                    _pendingScanDuringCooldownAuditEventId = auditEventId;
                    _pendingScanDuringCooldownSource = source;
                    _pendingScanDuringCooldownFromVisionObb = decodedByVisionObb;
                    RuntimeLog.Info("Scan", $"Scan queued during cooldown: {upperResult}");
                    ShowToast("扫码过快，已保留最后一个单号", ToastSeverity.Warning);
                    return;
                case BarcodeRecordingDecisionReason.CooldownIgnored:
                    return;
                case BarcodeRecordingDecisionReason.ClearCommand:
                    StartInputCooldown();
                    ShowToast("扫码框已清除", ToastSeverity.Information);
                    return;
                case BarcodeRecordingDecisionReason.ShippingCommand:
                    CurrentMode = "发货";
                    StartInputCooldown();
                    ShowToast("切换为发货模式");
                    Speak(DefaultSpeechCatalog.SwitchToShipping);
                    return;
                case BarcodeRecordingDecisionReason.ReturnCommand:
                    CurrentMode = "退货";
                    StartInputCooldown();
                    ShowToast("切换为退货模式");
                    Speak(DefaultSpeechCatalog.SwitchToReturn);
                    return;
                case BarcodeRecordingDecisionReason.StartCommand:
                    StartInputCooldown();
                    if (!IsRecording)
                    {
                        await ToggleRecordingAsync(auditEventId);
                    }
                    return;
                case BarcodeRecordingDecisionReason.StopCommand:
                    StartInputCooldown();
                    _scanAudit?.RecordStopFromInput(
                        auditEventId,
                        _currentRecordId,
                        ScanStopOrigin.StopCommand);
                    _scanAudit?.RecordStopRequested(ScanStopOrigin.StopCommand);
                    _ = SafeStopRecordingAsync(true, mergeAfterStop: true);
                    return;
                case BarcodeRecordingDecisionReason.RecordingOrderMissing:
                    ShowToast("当前录像未绑定单号，无法同码停录", ToastSeverity.Warning);
                    SpeakWarning(DefaultSpeechCatalog.RecordingHasNoOrderNumber);
                    return;
                case BarcodeRecordingDecisionReason.RecordingOrderMismatch:
                    ShowToast($"单号不一致：{upperResult}", ToastSeverity.Warning);
                    SpeakWarning(DefaultSpeechCatalog.OrderNumberMismatch);
                    return;
                case BarcodeRecordingDecisionReason.InvalidOrderNumber:
                    RuntimeLog.Info(
                        "Scan",
                        $"Invalid order number blocked, source={(fromCamera ? "camera" : "scanner/manual")}: {upperResult}");
                    PublishScannerAlert(
                        $"invalid-order-number:{upperResult}",
                        "非法单号，已拦截",
                        DefaultSpeechCatalog.InvalidOrderNumber);
                    return;
            }

            // 同码停录由统一决策器确认，避免影子日志与真实流程分别维护一套规则。
            if (decision.Reason == BarcodeRecordingDecisionReason.SameCodeMatched)
            {
                if (!await _recorderLock.WaitAsync(0))
                {
                    ShowToast("录制状态正在切换，请稍后再试", ToastSeverity.Information);
                    return;
                }

                try
                {
                    // 打包期间才退款的情况：同码停录时再核验一次（同一会话同一运单号只报一次）。
                    VerifyRefundOnSameCodeStop(upperResult);
                    VideoDatabase database = _db;
                    long recordId = _currentRecordId;
                    string recordingOrderId = _recordingOrderId ?? "";
                    bool packageIdentityCompleted =
                        JdBarcodePolicy.MatchesPackage(recordingOrderId, upperResult)
                        && database != null
                        && await Task.Run(() => database.CompleteRecordingPackageIdentity(
                            recordId,
                            recordingOrderId,
                            upperResult));
                    if (packageIdentityCompleted)
                    {
                        _recordingOrderId = upperResult;
                        CurrentOrderId = upperResult;
                        if (_currentScanRecord != null) _currentScanRecord.OrderId = upperResult;
                    }
                    _stopReason = "同码停录";
                    _stopOrigin = ScanStopOrigin.SameCode;
                    _scanAudit?.RecordStopFromInput(
                        auditEventId,
                        recordId,
                        BarcodeRecordingDecisionReason.SameCodeMatched.ToString());
                    _scanAudit?.RecordStopRequested(ScanStopOrigin.SameCode);
                    if (HasPendingPostRollWindow())
                    {
                        // 同码重复识别只允许首次触发收尾，避免反复重置定时器导致无限录制。
                        CancellationTokenSource pendingPostRoll = _sameCodePostRollCts;
                        if (pendingPostRoll != null && !pendingPostRoll.IsCancellationRequested)
                        {
                            RuntimeLog.Info("Recording", "Same-code post-roll already pending; duplicate stop trigger ignored");
                            ShowToast("已触发停录，正在录制收尾画面", ToastSeverity.Information);
                            return;
                        }

                        // 收尾是异步的，先给用户即时反馈；手动停止与停止指令共用同一段播报逻辑。
                        AnnounceStopTriggered();
                        _sameCodePostRollCts?.Cancel();
                        var postRollCts = _sameCodePostRollCts = new CancellationTokenSource();
                        RuntimeLog.Info("Recording", $"Same-code post-roll scheduled seconds={Config.SameCodePostRecordSeconds:F1}");
                        _ = CompleteSameCodePostRollAsync(postRollCts);
                        ShowToast($"已触发停录，将继续录制 {Config.SameCodePostRecordSeconds:F1} 秒");
                        return;
                    }
                    AnnounceStopTriggered();
                    long stoppedRecordId = _currentRecordId;
                    await InternalStopRecordingAsync(playCompletionBeep: false);
                    QueuePostStopMux("同码停录", stoppedRecordId);
                    CurrentOrderId = "";
                    ScanInputText = "";
                    ShowToast("单号匹配，已停止录制");
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[HandleScan] 同码停录异常: {ex.Message}");
                    RuntimeLog.Error("Scan", "Matched barcode stop failed", ex);
                }
                finally
                {
                    _recorderLock.Release();
                }
                return;
            }

            StartInputCooldown();

            if (!await _recorderLock.WaitAsync(0))
            {
                RuntimeLog.Warn("Scan", $"Recording switch skipped because recorder lock is busy, order={upperResult}");
                TryQueueScanForRetry(
                    upperResult,
                    source,
                    decodedByVisionObb,
                    visionObbDiagonalPixels,
                    visionObbDiagonalPercent,
                    "录制切换锁忙",
                    auditEventId);
                return;
            }
            try
            {
                CurrentOrderId = upperResult;
                _sameCodePostRollCts?.Cancel();
                if (IsRecording)
                {
                    _stopReason = "扫码切换";
                    _stopOrigin = ScanStopOrigin.Switch;
                    _scanAudit?.RecordStopRequested(ScanStopOrigin.Switch);
                }
                // 预录快照必须在录制串行锁内获取，避免并发扫码分别消费同一环形缓冲。
                List<Mat> pendingPreRecordFrames = null;
                DateTime? pendingPreRecordStartTime = null;
                List<DateTime> pendingPreRecordTimestamps = new();
                if (Config.EnableEventRecordingBuffer)
                    pendingPreRecordFrames = SnapshotPreRecordFrames(DateTime.Now, out pendingPreRecordStartTime, out pendingPreRecordTimestamps);

                // 扫码切换：立即打断上一轮可能还在播放的语音（如"重复单号"×2）
                _alertService?.InterruptAudio();
                if (IsRecording)
                {
                    RuntimeLog.Info("Recording", "连续扫码切换，暂缓音视频合成，等待 stop 或手动停止");
                    await InternalStopRecordingAsync();
                }
                _pendingPreRecordFrames = pendingPreRecordFrames;
                _pendingPreRecordTimestamps = pendingPreRecordTimestamps;
                _pendingPreRecordStartTime = pendingPreRecordStartTime;
                _scanAudit?.PrepareStart(auditEventId);
                await InternalStartRecordingAsync();

                // 摄像头或扫码枪确认条码后，都以当前智能目标启动放大，
                // 后续逐帧跟随时仍会更新；没有可用 OBB 时回退到固定取景框。
                StartZoomForScan();

            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[HandleScan] 严重异常: {ex.Message}");
                RuntimeLog.Error("Scan", $"Recording switch failed order={upperResult}", ex);
                _scanAudit?.RecordEventFailed(auditEventId, "scan_start_exception", ex.Message);
            }
            finally
            {
                _recorderLock.Release();
            }
        }

        /// <summary>
        /// 单号开始录像后的统一处理：通知扩展、核验打印后退款、提醒重复单号、在预览画面提示并按设置播报订单信息。
        /// 扫码识别和手动开始录制共用同一段逻辑（见 <see cref="InternalStartRecordingAsync"/>），
        /// 手动入口不能绕过重复单号和商品信息提示。
        /// </summary>
        private void HandleOrderNumberRecordingStarted(string orderNumber)
        {
            if (_isDisposed)
                return;

            PublishExtensionScanTask(orderNumber);
            QueuePrintedRefundCheck(orderNumber, CurrentMode, _recordingSessionId);
            _ = RefreshOrderStartContextAsync(
                orderNumber,
                _currentRecordId,
                _recordingSessionId,
                Config,
                _db,
                _webServer);
        }

        private async Task CompleteSameCodePostRollAsync(CancellationTokenSource owner)
        {
            try
            {
                double seconds = Math.Clamp(Config.SameCodePostRecordSeconds, 0, 5);
                IsPostRollActive = true;
                PostRollProgress = 0;
                long started = Stopwatch.GetTimestamp();
                while (true)
                {
                    double elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
                    double normalized = Math.Clamp(elapsed / seconds, 0, 1);
                    PostRollProgress = normalized < 0.5
                        ? 4 * normalized * normalized * normalized
                        : 1 - Math.Pow(-2 * normalized + 2, 3) / 2;
                    if (elapsed >= seconds) break;
                    await Task.Delay(16, owner.Token);
                }
                if (_isDisposed) return;
                await _recorderLock.WaitAsync(owner.Token);
                try
                {
                    // 新单号切换会取消本次收尾；即使收尾任务已先拿到串行锁，
                    // 也不得再停止随后启动的新录像。
                    if (!owner.IsCancellationRequested
                        && ReferenceEquals(_sameCodePostRollCts, owner)
                        && IsRecording)
                    {
                        long stoppedRecordId = _currentRecordId;
                        await InternalStopRecordingAsync(playCompletionBeep: false);
                        QueuePostStopMux("同码停录", stoppedRecordId);
                        CurrentOrderId = "";
                        ScanInputText = "";
                    }
                }
                finally { _recorderLock.Release(); }
            }
            catch (OperationCanceledException) { }
            finally
            {
                PostRollProgress = 1;
                if (ReferenceEquals(_sameCodePostRollCts, owner))
                    _sameCodePostRollCts = null;
                owner.Dispose();
            }
        }

        private void LogBarcodeRecordingComparison(string scanResult, bool fromCamera, bool dryRun)
        {
            BarcodeRecordingDecision decision = EvaluateBarcodeRecordingDecision(scanResult, fromCamera);
            LogBarcodeRecordingComparison(decision, fromCamera, dryRun);
        }

        private void LogBarcodeRecordingComparison(
            BarcodeRecordingDecision decision,
            bool fromCamera,
            bool dryRun)
        {
            string source = fromCamera ? "摄像头" : "扫码枪";
            string execution = dryRun ? "仅判定不执行" : "进入真实流程";
            RuntimeLog.Info(
                "CameraBarcodeCompare",
                $"来源={source}, 单号={decision.NormalizedValue}, 判定={GetBarcodeDecisionText(decision.Action)}, 原因={BarcodeRecordingDecisionPolicy.GetReasonText(decision.Reason)}, 执行={execution}, 当前录制={IsRecording}, 当前单号={_recordingOrderId}, 同码停录={Config.EnableSameBarcodeStopRecording}, 冷却中={_isInputOnCooldown}");
        }

        private BarcodeRecordingDecision EvaluateBarcodeRecordingDecision(string scanResult, bool fromCamera) =>
            BarcodeRecordingDecisionPolicy.Evaluate(
                scanResult,
                fromCamera,
                canProcess: fromCamera
                    ? CanSubmitCameraBarcode()
                    : !IsBusy && !_isDisposed && !_shutdownRequested,
                IsRecording,
                _recordingOrderId,
                Config.EnableSameBarcodeStopRecording,
                _isInputOnCooldown,
                Config.OrderIdRegex,
                sameCodePostRollPending: _sameCodePostRollCts is { IsCancellationRequested: false });

        private static string GetBarcodeDecisionText(BarcodeRecordingDecisionAction action) => action switch
        {
            BarcodeRecordingDecisionAction.Queue => "等待处理",
            BarcodeRecordingDecisionAction.Start => "开始录制",
            BarcodeRecordingDecisionAction.Stop => "停止录制",
            BarcodeRecordingDecisionAction.Switch => "切换录制",
            BarcodeRecordingDecisionAction.ClearInput => "清除输入",
            BarcodeRecordingDecisionAction.SwitchToShipping => "切换发货模式",
            BarcodeRecordingDecisionAction.SwitchToReturn => "切换退货模式",
            BarcodeRecordingDecisionAction.StartRecording => "开始录制",
            _ => "忽略"
        };

        private static string GetScanOutcome(BarcodeRecordingDecision decision) =>
            decision.Reason switch
            {
                BarcodeRecordingDecisionReason.CannotProcess => "blocked",
                BarcodeRecordingDecisionReason.CooldownOrderQueued => "queued",
                BarcodeRecordingDecisionReason.ClearCommand => "command",
                BarcodeRecordingDecisionReason.ShippingCommand => "command",
                BarcodeRecordingDecisionReason.ReturnCommand => "command",
                BarcodeRecordingDecisionReason.StartCommand => "command",
                BarcodeRecordingDecisionReason.StopCommand => "command",
                BarcodeRecordingDecisionReason.SameCodeMatched => "stop_requested",
                BarcodeRecordingDecisionReason.Ready
                    when decision.Action is BarcodeRecordingDecisionAction.Start
                        or BarcodeRecordingDecisionAction.Switch
                        or BarcodeRecordingDecisionAction.StartRecording => "start_requested",
                _ => "ignored"
            };

        private async void StartInputCooldown()
        {
            if (_isInputOnCooldown) return;
            _isInputOnCooldown = true;
            double cooldownMs = Config.BarcodeCooldownSeconds * 1000;
            HideBarcode1Temporarily();
            HideBarcode2Temporarily();
            await Task.Delay((int)cooldownMs);
            _isInputOnCooldown = false;
            string pending = _pendingScanDuringCooldown;
            ScanInputSource pendingSource = _pendingScanDuringCooldownSource;
            bool pendingFromVisionObb = _pendingScanDuringCooldownFromVisionObb;
            string pendingAuditEventId = _pendingScanDuringCooldownAuditEventId;
            double? pendingVisionObbDiagonalPixels =
                _pendingScanDuringCooldownVisionObbDiagonalPixels;
            double? pendingVisionObbDiagonalPercent =
                _pendingScanDuringCooldownVisionObbDiagonalPercent;
            _pendingScanDuringCooldown = "";
            _pendingScanDuringCooldownAuditEventId = "";
            _pendingScanDuringCooldownSource = default;
            _pendingScanDuringCooldownFromVisionObb = false;
            _pendingScanDuringCooldownVisionObbDiagonalPixels = null;
            _pendingScanDuringCooldownVisionObbDiagonalPercent = null;
            if (!string.IsNullOrWhiteSpace(pending) && !_isDisposed)
            {
                RuntimeLog.Info("Scan", $"Processing queued scan after cooldown: {pending}");
                _ = HandleScanAsync(
                    pending,
                    pendingSource,
                    pendingFromVisionObb,
                    pendingVisionObbDiagonalPixels,
                    pendingVisionObbDiagonalPercent,
                    pendingAuditEventId);
            }
        }

        private bool TryQueueScanForRetry(
            string scanValue,
            ScanInputSource source,
            bool decodedByVisionObb,
            double? visionObbDiagonalPixels,
            double? visionObbDiagonalPercent,
            string reason,
            string auditEventId)
        {
            string normalized = JdBarcodePolicy.Normalize(scanValue);
            if (!BarcodeScanRetryPolicy.ShouldQueue(
                    _isDisposed,
                    _shutdownRequested,
                    IsOrderScan(normalized)))
            {
                return false;
            }

            _pendingScanDuringCooldown = normalized;
            _pendingScanDuringCooldownAuditEventId = auditEventId;
            _pendingScanDuringCooldownSource = source;
            _pendingScanDuringCooldownFromVisionObb = decodedByVisionObb;
            _pendingScanDuringCooldownVisionObbDiagonalPixels =
                visionObbDiagonalPixels;
            _pendingScanDuringCooldownVisionObbDiagonalPercent =
                visionObbDiagonalPercent;
            ScanInputText = "";
            StartInputCooldown();
            RuntimeLog.Warn(
                "Scan",
                $"Scan retained for retry because {reason}: {normalized}");
            ShowToast("录制状态正在切换，已保留单号", ToastSeverity.Information);
            return true;
        }

        private bool IsOrderScan(string upperResult)
        {
            return CameraBarcodeCandidatePolicy.IsValidForWorkScan(upperResult, Config.OrderIdRegex);
        }

        internal static bool ShouldAlertPrintedRefund(string mode, bool alertEnabled, OrderInfo orderInfo)
        {
            if (!alertEnabled ||
                (mode != "发货" && mode != "退货") ||
                orderInfo?.IsPrintedRefund != true)
                return false;

            string[] statuses = ParseRefundStatuses(orderInfo.RefundStatus);
            return statuses.Length == 0 || statuses.Any(status => status != "NO_REFUND");
        }

        internal static string GetRefundStatusDisplayText(OrderInfo orderInfo)
        {
            string[] statuses = ParseRefundStatuses(orderInfo?.RefundStatus);
            if (statuses.Length == 0)
                return "存在打印后退款，请人工核对";

            var descriptions = statuses
                .Where(status => status != "NO_REFUND")
                .Select(status => status switch
                {
                    "WAIT_SELLER_AGREE" => DefaultSpeechCatalog.RefundWaitingSeller,
                    "WAIT_BUYER_RETURN_GOODS" => DefaultSpeechCatalog.RefundWaitingBuyerReturn,
                    "WAIT_SELLER_CONFIRM_GOODS" => DefaultSpeechCatalog.RefundWaitingSellerConfirm,
                    "SUCCESS" => DefaultSpeechCatalog.RefundCompleted,
                    "CLOSED" => DefaultSpeechCatalog.RefundClosed,
                    _ => $"退款状态未知（{status}），请人工核对"
                })
                .Distinct()
                .ToList();

            return descriptions.Count == 0 ? "无退款" : string.Join("，", descriptions);
        }

        private static string[] ParseRefundStatuses(string refundStatus)
        {
            return (refundStatus ?? "")
                .Split(new[] { ',', '，', ';', '；', '|' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(status => status.ToUpperInvariant())
                .Distinct()
                .ToArray();
        }

        public bool CanSwitchWorkstation => !IsRecording && !_purposeSwitchPending;
        public bool IsPurposeSwitchPending => _purposeSwitchPending;
        public bool CanInvokePurposeSwitch =>
            _purposeSwitchPending || !IsRecording;
        public string SwitchWorkstationButtonText
        {
            get => _switchWorkstationButtonText;
            private set => SetProperty(ref _switchWorkstationButtonText, value);
        }

        private void QueuePrintedRefundCheck(string trackingNumber, string mode, string sessionKey = "")
        {
            if (!Config.EnablePrintedRefundAlert || string.IsNullOrWhiteSpace(trackingNumber))
                return;
            // 裸号和包裹号归一成同一个运单号：同一张面单的两个码只核验一次，也只报一次警告。
            _printedRefundLookupCoordinator.Queue(JdBarcodePolicy.Waybill(trackingNumber), mode, sessionKey);
        }

        private void CheckPrintedRefundAndAlert(PrintedRefundScanCheck check, OrderInfo orderInfo, string source)
        {
            if (!ShouldAlertPrintedRefund(check.Mode, Config.EnablePrintedRefundAlert, orderInfo) || !check.TryMarkAlerted())
                return;
            if (!_printedRefundAlertDedup.TryMark(check.SessionKey, check.TrackingNumber))
                return;

            PublishPrintedRefundAlert(check.TrackingNumber, orderInfo, check.SessionKey, source);
        }

        /// <summary>
        /// 订单信息（推送或扩展按需查询）到达时也判一次打印后退款：扫码那一刻可能还没有退款状态，
        /// 打包过程中或同码停录之后才拿到的同样要报出来。去重键是"录像会话 + 运单号"，
        /// 所以扫码时已经报过的不会再报第二遍。
        /// </summary>
        private void MaybeAlertPrintedRefundForActiveRecording(OrderInfo orderInfo)
        {
            if (orderInfo == null) return;
            if (!ShouldAlertPrintedRefund(_recordingMode ?? CurrentMode, Config.EnablePrintedRefundAlert, orderInfo))
                return;
            if (!_printedRefundAlertDedup.TryMark(_recordingSessionId, orderInfo.TrackingNumber))
                return;

            PublishPrintedRefundAlert(orderInfo.TrackingNumber, orderInfo, _recordingSessionId, "order-info");
        }

        /// <summary>
        /// 同码停录也是"这一单打包完成"的检查点：面单可能在开始录制之后才退款，
        /// 停录时按单号再核验一次（专属工作页负责查询，不碰用户正在用的页面）。
        /// </summary>
        private void VerifyRefundOnSameCodeStop(string scannedCode)
        {
            if (!Config.EnablePrintedRefundAlert) return;

            string trackingNumber = JdBarcodePolicy.Waybill(scannedCode);
            if (trackingNumber.Length == 0) return;

            string sessionKey = _recordingSessionId ?? "";
            PublishExtensionScanTask(trackingNumber);
            QueuePrintedRefundCheck(trackingNumber, _recordingMode ?? CurrentMode, sessionKey);
        }

        /// <summary>播放打印后退款警告。去重由调用方按"录像会话 + 运单号"负责，这里只负责播报。</summary>
        private void PublishPrintedRefundAlert(string trackingNumber, OrderInfo orderInfo, string sessionKey, string source)
        {
            RuntimeLog.Warn(
                "Scan",
                $"Printed-refund order detected: tracking={trackingNumber}, order={orderInfo.OrderId}, status={orderInfo.RefundStatus}, source={source}");
            string statusText = GetRefundStatusDisplayText(orderInfo);
            if (_isDisposed)
                return;

            _alertService?.Publish(new AlertRequest
            {
                Message = $"警告：快递单 {trackingNumber}，{statusText}",
                SpeechText = DefaultSpeechCatalog.CreatePrintedRefundAnnouncement(statusText),
                Priority = AlertPriority.Critical,
                Sound = AlertSound.IndustrialAlarm,
                SoundRepeatCount = 1,
                SpeechRepeatCount = 1,
                DisplayDuration = TimeSpan.FromSeconds(12),
                DeduplicationKey = $"printed-refund:{trackingNumber}:{sessionKey}",
                DeduplicationWindow = TimeSpan.FromMinutes(1),
                FollowupSpeech = BuildOrderInfoSpeechFollowups(
                    orderInfo,
                    Config.EnableOrderInfoAnnounce,
                    Config.AnnounceBuyerMessage,
                    Config.AnnounceSellerMemo,
                    Config.AnnounceProductInfo,
                    Config.AnnounceTotalItemCount)
            });
        }

        public bool IsAutoSubmitScanCandidate(string scanText)
        {
            return IsOrderScan((scanText ?? "").ToUpper().Trim())
                || CameraBarcodeCandidatePolicy.IsKnownCommandCode(scanText);
        }

    }
}
