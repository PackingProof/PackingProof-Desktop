#nullable disable
using ExpressPackingMonitoring.UI;
using ExpressPackingMonitoring.Logging;
using ExpressPackingMonitoring.Input;
using ExpressPackingMonitoring.Helpers;
using ExpressPackingMonitoring.Data;
using ExpressPackingMonitoring.Config;
using ExpressPackingMonitoring.Audio;
using ExpressPackingMonitoring.Localization;
using ExpressPackingMonitoring.Services;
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
using System.Drawing;
using System.Drawing.Imaging;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace ExpressPackingMonitoring.ViewModels
{
    public partial class MainViewModel
    {
        internal void OpenStatisticsWindow()
        {
            try
            {
                if (ActivateExistingWindow(_statisticsWindow))
                    return;

                var statsWindow = new StatisticsWindow(_db);
                _statisticsWindow = statsWindow;
                statsWindow.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_statisticsWindow, statsWindow))
                        _statisticsWindow = null;
                };
                statsWindow.Show();
            }
            catch (Exception ex)
            {
                _statisticsWindow = null;
                RuntimeLog.Error("Statistics", "打开统计窗口失败", ex);
            }
        }

        private async void OpenPlaybackWindow() =>
            await OpenPlaybackWindowAsync();

        internal Task PlayRecentRecordingAsync(long videoRecordId) =>
            OpenPlaybackWindowAsync(videoRecordId);

        private Task OpenPlaybackWindowAsync(long requestedVideoRecordId = 0)
        {
            if (_playbackWindow is { } existingPlayback)
            {
                if (requestedVideoRecordId > 0)
                    existingPlayback.RequestPlayRecord(requestedVideoRecordId);
                else
                    existingPlayback.RefreshLatestVideos();
                ActivateExistingWindow(existingPlayback);
                return Task.CompletedTask;
            }

            string folderPath;
            try
            {
                folderPath = ResolvePlaybackStoragePath();
            }
            catch (Exception ex)
            {
                AppDialog.Error(null, $"无法访问存储路径：{ex.Message}", "存储错误");
                return Task.CompletedTask;
            }

            try
            {
                string deploymentPreset = Config.DeploymentPreset;
                WebServerMode webServerMode = WebServerModePolicy.Resolve(deploymentPreset);
                var playbackWindow = new PlaybackWindow(
                    folderPath,
                    _db,
                    Config.ShowDeletedVideos,
                    videoImportService: null,
                    Config.LastVideoImportFolder,
                    saveImportFolder: path =>
                    {
                        Config.LastVideoImportFolder = path;
                        SaveConfig();
                    },
                    videosImported: () =>
                    {
                        _recordingTransferService?
                            .RequestCompletedRecordingsScan();
                        RefreshRecordingTransferSummary();
                        RunRecordingCacheCleanup();
                    },
                    localComputerName: Config.NodeName,
                    currentSourceDeviceNames: _webServer?.GetCurrentSourceDeviceNames(),
                    removedSourceDeviceIdsProvider:
                        _webServer == null
                            ? null
                            : () => _webServer.GetRemovedSourceDeviceIds(),
                    // 删除会改录像记录，纯查看端不给这个入口。
                    canDeleteRecords: DeploymentCapabilities
                        .ForPreset(deploymentPreset)
                        .CanDeleteRecordings,
                    prepareMkvForPlayback: PreparePlaybackVideoAsync,
                    webClipUrlProvider:
                        WebServerModePolicy.ProvidesWebPlayback(webServerMode)
                        || IsRecordingWorkstation
                        ? BuildWebClipUrlAsync
                        : null,
                    validatedEncoders: Config.ValidatedEncodersCache,
                    photoStore: Capabilities.CanUsePhotoLibrary ? PhotoStore : null,
                    deletePhotoHandler: Capabilities.CanUsePhotoLibrary
                        ? DeletePhotoAsync
                        : null,
                    deleteRecordingHandler: Capabilities.CanUsePhotoLibrary
                        ? DeleteRecordingPackageAsync
                        : null);
                if (requestedVideoRecordId > 0)
                    playbackWindow.RequestPlayRecord(requestedVideoRecordId);
                _playbackWindow = playbackWindow;
                playbackWindow.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_playbackWindow, playbackWindow))
                        _playbackWindow = null;
                };
                playbackWindow.Show();
                _ = FinalizePlaybackStorageAsync(
                    playbackWindow,
                    folderPath,
                    deploymentPreset);
            }
            catch (Exception ex)
            {
                _playbackWindow = null;
                // 只弹 Message 的话，NRE 这类错误在日志里查不到任何线索，
                // 必须把完整异常写进 runtime.log 才能定位。
                RuntimeLog.Error("Playback", "打开回放窗口失败", ex);
                AppDialog.Error(null, $"打开回放窗口失败：{ex.Message}", "回放错误");
            }
            return Task.CompletedTask;
        }

        private string ResolvePlaybackStoragePath() =>
            ResolvePlaybackStoragePath(Config, IsRecordingWorkstation);

        internal static string ResolvePlaybackStoragePath(
            AppConfig config,
            bool isRecordingWorkstation)
        {
            if (isRecordingWorkstation)
            {
                StorageLocation location =
                    RecordingWorkstationCachePolicy.GetConfiguredLocation(config);
                if (location != null)
                    return NormalizeStoragePath(location.Path);
            }

            List<StorageLocation> locations = (config.StorageLocations ?? [])
                .Where(location => !string.IsNullOrWhiteSpace(location.Path))
                .OrderBy(location => location.Priority)
                .ToList();
            StorageLocation localLocation =
                locations.FirstOrDefault(location =>
                    !location.IsBackupTarget
                    && !IsConfiguredNetworkPath(location.Path))
                ?? locations.FirstOrDefault(location =>
                    !IsConfiguredNetworkPath(location.Path))
                ?? locations.FirstOrDefault(location =>
                    !location.IsBackupTarget)
                ?? locations.FirstOrDefault();
            return NormalizeStoragePath(
                localLocation?.Path ?? AppConfig.DefaultStoragePath);
        }

        private static bool IsConfiguredNetworkPath(string path)
        {
            string normalized = (path ?? "").Trim();
            if (!normalized.StartsWith(@"\\", StringComparison.Ordinal))
                return false;
            return !normalized.StartsWith(@"\\?\", StringComparison.Ordinal)
                || normalized.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase);
        }

        private async Task FinalizePlaybackStorageAsync(
            PlaybackWindow playbackWindow,
            string fallbackPath,
            string deploymentPreset)
        {
            try
            {
                AppConfig storageConfig = CapturePlaybackStorageConfig(deploymentPreset);
                bool isRecordingWorkstation = IsRecordingWorkstation;
                PlaybackStorageContext context = await Task.Run(() =>
                {
                    string resolvedPath = fallbackPath;
                    bool resolved = false;
                    try
                    {
                        resolvedPath = ResolveBestStoragePlan(
                            storageConfig,
                            isRecordingWorkstation,
                            allowDefaultFallback: false).WorkingRootPath;
                        resolved = !string.IsNullOrWhiteSpace(resolvedPath);
                    }
                    catch (Exception ex)
                    {
                        RuntimeLog.Warn(
                            "Playback",
                            $"后台解析回放存储位置失败，继续使用配置路径：{ex.Message}");
                    }

                    if (!resolved)
                        resolvedPath = fallbackPath;
                    VideoFolderImportService importService = null;
                    bool importServiceFailed = false;
                    if (resolved)
                    {
                        try
                        {
                            importService = CreateVideoImportService(
                                resolvedPath,
                                storageConfig);
                        }
                        catch (Exception ex)
                        {
                            importServiceFailed = true;
                            RuntimeLog.Warn(
                                "Playback",
                                $"回放导入服务准备失败：{ex.Message}");
                        }
                    }
                    return new PlaybackStorageContext(
                        resolvedPath,
                        importService,
                        StorageUnavailable: !resolved,
                        ImportUnavailable: importServiceFailed);
                });
                playbackWindow.ApplyPlaybackStorageContext(
                    context.FolderPath,
                    context.ImportService,
                    context.StorageUnavailable,
                    context.ImportUnavailable);
            }
            catch (Exception ex)
            {
                RuntimeLog.Warn(
                    "Playback",
                    $"回放存储服务后台准备失败：{ex.Message}");
                playbackWindow.ApplyPlaybackStorageContext(
                    fallbackPath,
                    importService: null,
                    storageUnavailable: true,
                    importUnavailable: false);
            }
        }

        private AppConfig CapturePlaybackStorageConfig(string deploymentPreset) =>
            new()
            {
                DeploymentPreset = deploymentPreset,
                NodeId = Config.NodeId,
                NodeName = Config.NodeName,
                StorageLocations = (Config.StorageLocations ?? [])
                    .Select(location => new StorageLocation
                    {
                        Path = location.Path,
                        Priority = location.Priority,
                        ReserveGB = location.ReserveGB,
                        IsBackupTarget = location.IsBackupTarget,
                        VolumeId = location.VolumeId,
                        LastVerifiedAt = location.LastVerifiedAt
                    })
                    .ToList()
            };

        private sealed record PlaybackStorageContext(
            string FolderPath,
            VideoFolderImportService ImportService,
            bool StorageUnavailable,
            bool ImportUnavailable);

        private async Task<string> BuildWebClipUrlAsync(VideoItem video)
        {
            WebServerMode mode = WebServerModePolicy.Resolve(Config.DeploymentPreset);
            if (WebServerModePolicy.ProvidesWebPlayback(mode))
            {
                if (video.RecordId <= 0)
                    return null;

                Task<bool> startupTask = _webServerStartupTask;
                if (_webServer == null && startupTask != null)
                    await startupTask;
                if (_webServer == null || _isDisposed)
                    return null;

                string localAccessUrl = MobileConnectionService.BuildAccessUrl(
                    $"127.0.0.1:{Config.WebServerPort}",
                    Config.RequireWebAccessKey,
                    Config.WebAccessKey);
                return WebClipLaunchUrlBuilder.Build(
                    localAccessUrl,
                    video.RecordId,
                    video.OrderId,
                    video.FileName,
                    video.DurationSeconds,
                    video.VideoCodec);
            }

            return IsRecordingWorkstation
                ? BuildBoundHostWebClipUrl(Config, video)
                : null;
        }

        internal static string BuildBoundHostWebClipUrl(
            AppConfig config,
            VideoItem video)
        {
            string hostAddress = config?.LastKnownHostAddress?.Trim() ?? "";
            string webAccessKey = config?.LastKnownHostWebAccessKey?.Trim() ?? "";
            if (!string.Equals(
                    config?.DeploymentPreset,
                    DeploymentPresets.RecordingWorkstation,
                    StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(hostAddress)
                || video.RemoteRecordId <= 0)
            {
                return null;
            }

            string accessUrl = MobileConnectionService.BuildAccessUrl(
                hostAddress,
                !string.IsNullOrWhiteSpace(webAccessKey),
                webAccessKey);
            return WebClipLaunchUrlBuilder.Build(
                accessUrl,
                video.RemoteRecordId,
                video.OrderId,
                video.FileName,
                video.DurationSeconds,
                video.VideoCodec);
        }

        private static bool ActivateExistingWindow(System.Windows.Window window)
        {
            if (window == null)
                return false;

            if (window.WindowState == WindowState.Minimized)
                window.WindowState = WindowState.Normal;
            window.Activate();
            return true;
        }

        private void OnVideoRecordFinalized(long recordId)
        {
            if (_isDisposed)
                return;
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (_isDisposed
                    || _playbackWindow is not { IsLoaded: true } playback
                    || playback.IsActive)
                {
                    return;
                }
                playback.RefreshLatestVideos();
            });
        }

        private Task<MkvConversionResult> PreparePlaybackVideoAsync(
            VideoItem video,
            string sourcePath,
            CancellationToken cancellationToken) =>
            Task.Run(() =>
            {
                MkvConversionResult result = ConvertMkvToMp4ForPlayback(
                    sourcePath,
                    cancellationToken,
                    video?.VideoCodec,
                    video?.RecordId ?? 0);
                if (result.Success)
                    _db?.ClearMkvConversionFailure(sourcePath);
                else if (!result.CanRetryAutomatically)
                    _db?.RecordMkvConversionFailure(
                        sourcePath,
                        DateTime.Now,
                        result.ErrorMessage);
                return result;
            }, cancellationToken);

        /// <summary>
        /// 批量将数据库中的旧 MKV 文件转换为 MP4（无损容器转换）
        /// </summary>
        public async Task<MkvBatchConversionResult> BatchConvertMkvToMp4Async(
            IProgress<string> progress,
            CancellationToken token,
            bool forceRetry = false)
        {
            await _mkvBatchLock.WaitAsync(token);
            try
            {
                return await BatchConvertMkvToMp4CoreAsync(progress, token, forceRetry);
            }
            finally
            {
                _mkvBatchLock.Release();
            }
        }

        private async Task<MkvBatchConversionResult> BatchConvertMkvToMp4CoreAsync(
            IProgress<string> progress,
            CancellationToken token,
            bool forceRetry)
        {
            var batchResult = new MkvBatchConversionResult();
            if (_db == null) return batchResult;

            IReadOnlyList<string> activePaths = _db.QueryActiveVideoFilePaths();
            CleanupStaleMkvConversionTempsIfNeeded(activePaths);

            string ffmpegPath = FindFFmpeg();
            if (string.IsNullOrEmpty(ffmpegPath))
            {
                progress?.Report("未找到 FFmpeg，无法执行转换");
                return batchResult;
            }

            var mkvPaths = GetMkvConversionTargets(activePaths);
            int total = mkvPaths.Count;
            var failedPaths = new List<string>();

            for (int i = 0; i < total; i++)
            {
                if (token.IsCancellationRequested) break;

                string mkvPath = mkvPaths[i];
                batchResult.MarkProcessedSource(mkvPath);
                string mp4Path = Path.ChangeExtension(mkvPath, ".mp4");
                string fileName = Path.GetFileName(mkvPath);
                VideoRecord activeRecord = _db.GetActiveVideoByFilePath(mkvPath);
                if (activeRecord == null)
                {
                    batchResult.SkippedCount++;
                    progress?.Report($"[{i + 1}/{total}] 录像记录已删除，跳过: {fileName}");
                    continue;
                }

                // 对账必须先于失败抑制：历史失败状态不能盖过“MKV 已被另一个
                // 成功任务移走、有效 MP4 已存在”这一更强事实。
                if (!File.Exists(mkvPath))
                {
                    if (!forceRetry
                        && MkvConversionRetryPolicy.ShouldDeferCorruptMp4Probe(
                            _db.GetMkvConversionFailureState(mkvPath),
                            DateTime.Now))
                    {
                        batchResult.DeferredCount++;
                        progress?.Report($"[{i + 1}/{total}] 损坏 MP4 仍在探测退避期: {fileName}");
                        continue;
                    }
                    using IDisposable lifecycleLease = await VideoLifecycleCoordinator.TryEnterAsync(
                        activeRecord.Id,
                        CameraLifecycleWaitTimeout,
                        token);
                    if (lifecycleLease == null)
                    {
                        batchResult.DeferredCount++;
                        progress?.Report($"[{i + 1}/{total}] 录像正在备份或清理，稍后对账: {fileName}");
                        continue;
                    }
                    if (_db.GetVideoById(activeRecord.Id) == null)
                    {
                        batchResult.SkippedCount++;
                        continue;
                    }
                    if (File.Exists(mp4Path)
                        && ValidateConvertedMp4(ffmpegPath, mp4Path, requireAudio: false, audioLogPath: null, cancellationToken: token))
                    {
                        DeleteAudioTempFile(Path.ChangeExtension(mkvPath, ".wav"));
                        DeleteAudioDiagnostic(Path.ChangeExtension(mkvPath, ".audio.log"));
                        _db.ClearMkvConversionFailure(mkvPath);
                        _db.UpdateVideoFilePath(mkvPath, mp4Path);
                        _recordingTransferService?
                            .RequestEnqueueCompletedRecording(activeRecord.Id);
                        _archiveService?.Wake();
                        batchResult.SuccessCount++;
                        batchResult.AddFinalFile(mkvPath, mp4Path);
                        progress?.Report($"[{i + 1}/{total}] 已更新数据库: {fileName}");
                    }
                    else
                    {
                        // MKV 不在、MP4 也探测不过（结构损坏，例如缺 moov）时必须记账：
                        // 否则每次空闲恢复都会重探一遍同一个文件，永远停在"MP4 video probe failed"上。
                        if (File.Exists(mp4Path))
                        {
                            _db?.RecordMkvConversionFailure(
                                mkvPath,
                                DateTime.Now,
                                MkvConversionRetryPolicy.CorruptMp4WithoutSourceError);
                            RuntimeLog.Warn(
                                "MkvRecover",
                                $"MP4 探测不过且没有 MKV 可重建，已记账等待重试策略抑制 file={fileName}");
                        }
                        batchResult.SkippedCount++;
                        progress?.Report($"[{i + 1}/{total}] 文件不存在，跳过: {fileName}");
                    }
                    continue;
                }

                // 现有 MP4 也必须先于历史失败抑制做完整校验。只要容器、解码和
                // 所需音轨都通过，残留 MKV/WAV 不能把一个有效结果重新变成失败。
                MkvAudioMuxPlan audioPlan = ResolveMkvAudioMuxPlan(mkvPath);
                bool requireAudio = File.Exists(audioPlan.AudioPath)
                    || HasEmbeddedAudioMarker(mkvPath);
                if (File.Exists(mp4Path)
                    && ValidateConvertedMp4(
                        ffmpegPath,
                        mp4Path,
                        requireAudio,
                        audioPlan.AudioLogPath,
                        cancellationToken: token))
                {
                    using IDisposable lifecycleLease = await VideoLifecycleCoordinator.TryEnterAsync(
                        activeRecord.Id,
                        CameraLifecycleWaitTimeout,
                        token);
                    if (lifecycleLease == null)
                    {
                        batchResult.DeferredCount++;
                        progress?.Report($"[{i + 1}/{total}] 录像正在备份或清理，稍后对账: {fileName}");
                        continue;
                    }
                    if (_db.GetVideoById(activeRecord.Id) == null)
                    {
                        batchResult.SkippedCount++;
                        continue;
                    }
                    if (!TryFlushFileToDisk(mp4Path))
                    {
                        batchResult.DeferredCount++;
                        batchResult.AddFinalFile(mkvPath, mkvPath);
                        progress?.Report($"[{i + 1}/{total}] MP4 暂时无法刷盘，稍后重试: {fileName}");
                        continue;
                    }

                    try { File.Delete(mkvPath); } catch { }
                    DeleteAudioTempFile(audioPlan.AudioPath);
                    DeleteAudioDiagnostic(audioPlan.AudioLogPath);
                    DeleteEmbeddedAudioMarker(mkvPath);
                    _db.ClearMkvConversionFailure(mkvPath);
                    _db.UpdateVideoFilePath(mkvPath, mp4Path);
                    _recordingTransferService?
                        .RequestEnqueueCompletedRecording(activeRecord.Id);
                    _archiveService?.Wake();
                    batchResult.SuccessCount++;
                    batchResult.AddFinalFile(mkvPath, mp4Path);
                    progress?.Report($"[{i + 1}/{total}] MP4 已存在，已清理 MKV: {fileName}");
                    continue;
                }

                // 已记账的确定性失败先进入抑制，不再调用 FFmpeg 探测或转换。
                // 可恢复失败不会写入失败状态，因此不会走到这里。
                MkvConversionFailureState failureState = _db.GetMkvConversionFailureState(mkvPath);
                MkvAutomaticRetryDecision retryDecision =
                    MkvConversionRetryPolicy.GetAutomaticRetryDecision(failureState, DateTime.Now);
                if (!forceRetry && retryDecision == MkvAutomaticRetryDecision.Suppressed)
                {
                    using IDisposable lifecycleLease = await VideoLifecycleCoordinator.TryEnterAsync(
                        activeRecord.Id,
                        CameraLifecycleWaitTimeout,
                        token);
                    if (lifecycleLease == null)
                    {
                        batchResult.DeferredCount++;
                        progress?.Report($"[{i + 1}/{total}] 录像正在备份或清理，稍后处理: {fileName}");
                        continue;
                    }
                    if (_db.GetVideoById(activeRecord.Id) == null)
                    {
                        batchResult.SkippedCount++;
                        continue;
                    }
                    batchResult.SuppressedCount++;
                    batchResult.AddFinalFile(mkvPath, mkvPath);
                    _db.MarkArchivePendingByFilePath(mkvPath);
                    _archiveService?.Wake();
                    progress?.Report($"[{i + 1}/{total}] 已跳过历史失败录像: {fileName}");
                    continue;
                }
                if (!forceRetry && retryDecision == MkvAutomaticRetryDecision.Deferred)
                {
                    batchResult.DeferredCount++;
                    batchResult.AddFinalFile(mkvPath, mkvPath);
                    progress?.Report($"[{i + 1}/{total}] 可恢复失败仍在退避期: {fileName}");
                    continue;
                }

                progress?.Report($"[{i + 1}/{total}] 正在转换: {fileName}");

                MkvConversionResult conversionResult = await Task.Run(() =>
                {
                    var result = ConvertMkvToMp4ForPlayback(
                        mkvPath,
                        token,
                        recordId: activeRecord.Id);
                    if (!result.Success)
                        RuntimeLog.Warn("MkvRecover", $"Convert failed file={fileName}, error={result.ErrorMessage}");
                    return result;
                }, token);

                if (conversionResult.Success)
                {
                    _recordingTransferService?
                        .RequestEnqueueCompletedRecording(activeRecord.Id);
                    _archiveService?.Wake();
                    batchResult.SuccessCount++;
                    batchResult.AddFinalFile(
                        mkvPath,
                        string.IsNullOrWhiteSpace(conversionResult.FilePath)
                            ? mp4Path
                            : conversionResult.FilePath);
                    progress?.Report($"[{i + 1}/{total}] 转换成功: {fileName}");
                }
                else
                {
                    DateTime failedAt = DateTime.Now;
                    bool deterministicFailure = !conversionResult.CanRetryAutomatically;
                    if (deterministicFailure)
                        _db.RecordMkvConversionFailure(mkvPath, failedAt, conversionResult.ErrorMessage);
                    batchResult.FailureCount++;
                    string retainedPath = !string.IsNullOrWhiteSpace(conversionResult.FilePath)
                        && File.Exists(conversionResult.FilePath)
                            ? conversionResult.FilePath
                            : mkvPath;
                    if (File.Exists(retainedPath))
                        batchResult.AddFinalFile(mkvPath, retainedPath);
                    if (deterministicFailure)
                    {
                        failedPaths.Add(mkvPath);
                        if (MkvConversionRetryPolicy.GetAutomaticRetryDecision(
                                _db.GetMkvConversionFailureState(mkvPath),
                                failedAt) == MkvAutomaticRetryDecision.Suppressed)
                        {
                            batchResult.SuppressedCount++;
                            _db.MarkArchivePendingByFilePath(mkvPath);
                            _archiveService?.Wake();
                        }
                    }
                    progress?.Report($"[{i + 1}/{total}] 转换失败: {fileName}");
                }
            }

            if (!forceRetry && failedPaths.Count > 0)
                batchResult.NotificationCount = _db.ClaimMkvFailureNotifications(failedPaths, DateTime.Now);

            return batchResult;
        }

        private void ShowMkvFailureToastIfNeeded(MkvBatchConversionResult result)
        {
            if (result?.ShouldNotify != true)
                return;

            _ = Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (!_isDisposed)
                {
                    ShowToast(
                        $"有 {result.NotificationCount} 个录像未生成兼容 MP4，原始录像已保留，可在维护工具中查看",
                        ToastSeverity.Warning);
                }
            });
        }

        private void VerifyCompletedRecordingSpecifications(MkvBatchConversionResult result)
        {
            if (result == null || result.ProcessedSources.Count == 0)
                return;

            string ffmpegPath = FindFFmpeg();
            foreach (string sourcePath in result.ProcessedSources)
            {
                MkvFinalizedFile finalizedFile = result.FinalFiles.FirstOrDefault(item =>
                    string.Equals(item.SourcePath, sourcePath, StringComparison.OrdinalIgnoreCase));
                if (finalizedFile == null)
                    continue;

                if (!CompletedVideoSpecificationProbe.TryRead(
                        ffmpegPath,
                        finalizedFile.FinalPath,
                        out CompletedVideoMetadata actual))
                {
                    continue;
                }

                _db?.UpdateVideoDurationByFilePath(sourcePath, actual.DurationSeconds);
                if (!string.Equals(sourcePath, finalizedFile.FinalPath, StringComparison.OrdinalIgnoreCase))
                    _db?.UpdateVideoDurationByFilePath(finalizedFile.FinalPath, actual.DurationSeconds);

                if (!_pendingRecordingSpecificationChecks.TryRemove(
                    sourcePath,
                    out ExpectedRecordingSpecification expected))
                {
                    continue;
                }

                // 尽力而为：下一单已经开录时直接跳过，不与实时录制竞争资源，也不轮询补做。
                if (IsRecording || _isDisposed)
                    continue;

                CompletedVideoSpecificationEvaluation evaluation =
                    CompletedVideoSpecificationProbe.Evaluate(expected, actual);
                if (!evaluation.ShouldEvaluate || evaluation.MeetsSpecification)
                    continue;

                RuntimeLog.Warn(
                    "RecordingProfile",
                    $"completed file={Path.GetFileName(finalizedFile.FinalPath)}, expected={expected.Width}x{expected.Height}@{expected.Fps}/{expected.DurationSeconds:F1}s, actual={actual.Width}x{actual.Height}@{actual.AverageFrameRate:F2}/{actual.DurationSeconds:F1}s, reason={evaluation.Reason}");
                _alertService?.Publish(new AlertRequest
                {
                    Message = "实际录制规格未达到设置值，可到“设置 → 高级设置 → 检测并推荐录制规格”获取推荐，或在录制设置中自行降低分辨率或帧率",
                    Priority = AlertPriority.Normal,
                    Sound = AlertSound.None,
                    DisplayDuration = TimeSpan.FromSeconds(5),
                    DeduplicationKey = "recording-specification-below-target",
                    DeduplicationWindow = TimeSpan.FromMinutes(30)
                });
            }
        }

        private List<string> GetMkvConversionTargets(IEnumerable<string> paths)
        {
            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string path in paths)
            {
                if (string.IsNullOrWhiteSpace(path))
                    continue;

                if (path.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase))
                {
                    if (HasMkvConversionCandidate(path))
                        targets.Add(path);
                    continue;
                }

                if (!path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                    continue;

                string mkvPath = Path.ChangeExtension(path, ".mkv");
                if (File.Exists(mkvPath) && HasMuxRecoverySidecar(mkvPath))
                {
                    RuntimeLog.Warn("MkvRecover", $"Database points to MP4 but MKV sidecar remains, scheduling recovery file={Path.GetFileName(mkvPath)}");
                    targets.Add(mkvPath);
                }
            }

            return targets.ToList();
        }

        private ArchiveLoadState GetArchiveLoadState()
        {
            if (Volatile.Read(ref _isRecording))
                return ArchiveLoadState.Paused;

            long nowTicks = DateTime.UtcNow.Ticks;
            long heartbeatTicks = Interlocked.Read(ref _archiveUiHeartbeatUtcTicks);
            if (heartbeatTicks > 0
                && nowTicks - heartbeatTicks > UiHeartbeatStaleThreshold.Ticks)
            {
                return ArchiveLoadState.Degraded;
            }

            if (Volatile.Read(ref _archiveCameraActive) == 0)
                return ArchiveLoadState.Healthy;

            long frameTicks = Interlocked.Read(ref _archiveFrameUtcTicks);
            long previewTicks = Interlocked.Read(ref _archivePreviewUtcTicks);
            return (frameTicks > 0
                    && nowTicks - frameTicks > PreviewFreezeWarnThreshold.Ticks)
                || (previewTicks > 0
                    && nowTicks - previewTicks > PreviewFreezeWarnThreshold.Ticks)
                ? ArchiveLoadState.Degraded
                : ArchiveLoadState.Healthy;
        }

        internal static bool HasMkvConversionCandidate(string mkvPath)
        {
            if (string.IsNullOrWhiteSpace(mkvPath)
                || !mkvPath.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return File.Exists(mkvPath)
                || File.Exists(Path.ChangeExtension(mkvPath, ".mp4"));
        }

        private void InitializeSystem()
        {
            _cts = new CancellationTokenSource();
            _lastActivityTime = DateTime.Now;
            RuntimeLog.Info("System", "InitializeSystem");
            QueueVideoDurationBackfill();
            // 主路先起：副路要靠主路写回的 Moniker 判断"是不是同一台设备"。
            _ = StartCameraAndOverlayChannelsAsync();
            _videoTask = Task.Run(() => VideoProcessLoop(_cts.Token), _cts.Token);
            Task.Run(CheckDiskAndCleanup);
            _cameraIdleWatchdogTask = Task.Run(
                () => CameraIdleWatchdogAsync(_cts.Token),
                _cts.Token);
            // 正常启动时发现监听权限或防火墙规则缺失，会立即请求管理员授权。
            // 自动化临时运行模式禁用该系统级变更。
            _webServerStartupTask = RestartWebServerAsync(
                allowAccessSetup: ShouldRepairLanAccessAtStartup(Config, AllowLanAccessSetupOnStartup));
            // 市场里登记过的扩展有新版本时后台自动更新（一天最多一次，离线静默）。
            QueueExtensionAutoUpdate();
            QueueDefaultScriptExtensionsBootstrap();

            // 启动时自动将上次断电残留的 MKV 转换为 MP4
            _mkvRecoveryTask = Task.Run(RecoverOrphanedMkvAsync);
        }

        internal static bool ShouldRepairLanAccessAtStartup(
            AppConfig config,
            bool allowLanAccessSetup = true)
        {
            if (config == null || !allowLanAccessSetup)
                return false;
            return WebServerModePolicy.ShouldStart(
                WebServerModePolicy.Resolve(config.DeploymentPreset));
        }

        private async Task RecoverOrphanedMkvAsync()
        {
            try
            {
                var result = await BatchConvertMkvToMp4Async(
                    new Progress<string>(msg => Debug.WriteLine($"[MkvRecover] {msg}")),
                    CancellationToken.None);

                if (result.SuccessCount > 0 || result.FailureCount > 0)
                {
                    Debug.WriteLine($"[MkvRecover] 启动恢复完成: 成功={result.SuccessCount}, 失败={result.FailureCount}, 跳过={result.SkippedCount}, 暂缓={result.DeferredCount}, 静默={result.SuppressedCount}");
                    if (result.SuccessCount > 0)
                    {
                        _ = Application.Current.Dispatcher.BeginInvoke(() =>
                            ShowToast($"已恢复 {result.SuccessCount} 个断电残留视频"));
                    }
                    // 启动对账静默处理历史记录，不重复提醒用户旧版本失败。
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MkvRecover] 异常: {ex.Message}");
            }
        }

        public async Task<bool> SaveRecordingsBeforeShutdownAsync(IProgress<string> progress = null)
        {
            if (_isDisposed) return true;
            if (!await _shutdownLock.WaitAsync(0)) return false;

            bool previousBusy = IsBusy;
            string previousBusyText = BusyText;
            bool prepared = false;
            _shutdownRequested = true;
            IsShutdownInProgress = true;
            try
            {
                RuntimeLog.Info("Shutdown", $"Save before shutdown start recording={IsRecording}");
                progress?.Report("正在保存录像，请稍候...");
                IsBusy = true;
                BusyText = "正在关闭程序...";

                // 开录准备可能正在后台初始化音频，此时 IsRecording 还没有置真。
                // 无论当前状态如何，都先等待录制串行锁，避免关闭时越过尚未结束的启动任务。
                await _recorderLock.WaitAsync();
                try
                {
                    if (IsRecording)
                    {
                        progress?.Report("正在停止当前录像...");
                        _stopReason = "程序退出";
                        _stopOrigin = ScanStopOrigin.ApplicationExit;
                        await InternalStopRecordingAsync();
                    }
                }
                finally
                {
                    _recorderLock.Release();
                }

                if (_lastFinalizeTask != null)
                {
                    progress?.Report("正在写入录像记录...");
                    await _lastFinalizeTask;
                }

                if (_postStopMuxTask != null && !_postStopMuxTask.IsCompleted)
                {
                    progress?.Report("正在等待当前录像合成...");
                    await _postStopMuxTask;
                }

                if (_mkvRecoveryTask != null && !_mkvRecoveryTask.IsCompleted)
                {
                    progress?.Report("正在等待后台录像恢复...");
                    await _mkvRecoveryTask;
                }

                progress?.Report("正在合成 MP4 录像...");
                var result = await BatchConvertMkvToMp4Async(progress, CancellationToken.None);
                RuntimeLog.Info("Shutdown", $"Save before shutdown done success={result.SuccessCount}, fail={result.FailureCount}, skip={result.SkippedCount}, deferred={result.DeferredCount}, suppressed={result.SuppressedCount}");

                if (result.ShouldNotify)
                {
                    ShowMkvFailureToastIfNeeded(result);
                    RuntimeLog.Warn("Shutdown", $"Save before shutdown has failed historical conversions, allowing exit. failedConversions={result.FailureCount}");
                }

                _shutdownPrepared = true;
                prepared = true;
                return true;
            }
            catch (Exception ex)
            {
                ShowToast("录像保存失败，请检查日志", ToastSeverity.Error);
                RuntimeLog.Error("Shutdown", "Save before shutdown exception", ex);
                return false;
            }
            finally
            {
                if (!prepared)
                {
                    _shutdownRequested = false;
                    IsShutdownInProgress = false;
                    IsBusy = previousBusy && !_isDisposed;
                    BusyText = previousBusy ? previousBusyText : "";
                }
                else
                {
                    IsBusy = true;
                    BusyText = "正在关闭程序...";
                }
                _shutdownLock.Release();
            }
        }

    }
}
