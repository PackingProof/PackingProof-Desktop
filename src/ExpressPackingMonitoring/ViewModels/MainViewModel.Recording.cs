using ExpressPackingMonitoring.Helpers;
using ExpressPackingMonitoring.Logging;
using ExpressPackingMonitoring.Data;
using ExpressPackingMonitoring.Config;
using ExpressPackingMonitoring.Audio;
using ExpressPackingMonitoring.Services;
using ExpressPackingMonitoring.UI;
using ExpressPackingMonitoring.Localization;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using OpenCvSharp;
using AForge.Video.DirectShow;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace ExpressPackingMonitoring.ViewModels
{
    public partial class MainViewModel
    {
        private NetworkCameraStreamCopyRecorder? _streamCopyRecorder;
        private bool _networkStreamCopyFailed;

        /// <summary>停止前是否还要留收尾窗口：预录开启、配置了收尾时长，且录像仍在进行</summary>
        private bool HasPendingPostRollWindow() =>
            Config.EnableEventRecordingBuffer
            && Config.SameCodePostRecordSeconds > 0
            && IsRecording;

        /// <summary>
        /// 停止触发的即时反馈。收尾期间录制仍在继续，停止语音必须在这里先入队再进入等待，
        /// 否则要等到收尾结束才响，和扫码同码停录触发时的即时播报不一致。
        /// </summary>
        private void AnnounceStopTriggered()
        {
            _speechService?.PlayShortBeep();
            Speak(DefaultSpeechCatalog.StopRecording, cancelPrevious: false);
        }

        /// <summary>
        /// 开始触发后的即时反馈。编码器与 FFmpeg 已确认可用，但实时音频、预录回灌和
        /// 首帧确认仍可能耗时，提示音与开始语音必须在这里先入队，不能等整个启动流程结束。
        /// </summary>
        private void AnnounceStartTriggered()
        {
            _speechService?.PlayShortBeep();
            Speak(DefaultSpeechCatalog.StartRecording, cancelPrevious: false);
        }

        /// <summary>
        /// 手动停止与停止指令共用的停止时序：触发停止时立即先“滴”再播报，
        /// 然后等待可选的收尾画面，最后执行真正的文件停止。
        /// </summary>
        private async Task StopWithManualAnnouncementAsync()
        {
            AnnounceStopTriggered();
            await WaitForManualPostRollAsync();
            await InternalStopRecordingAsync(playCompletionBeep: false);
        }

        /// <summary>手动停止与停止指令共用的收尾等待。</summary>
        private async Task WaitForManualPostRollAsync()
        {
            if (!HasPendingPostRollWindow())
                return;

            double seconds = Math.Clamp(Config.SameCodePostRecordSeconds, 0, 5);
            IsPostRollActive = true;
            PostRollProgress = 0;
            RuntimeLog.Info("Recording", $"Manual post-roll scheduled seconds={seconds:F1}");
            ShowToast($"已停止触发，将继续录制 {seconds:F1} 秒收尾画面", ToastSeverity.Information);
            long started = Stopwatch.GetTimestamp();
            try
            {
                while (true)
                {
                    double elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
                    double normalized = Math.Clamp(elapsed / seconds, 0, 1);
                    PostRollProgress = normalized < 0.5
                        ? 4 * normalized * normalized * normalized
                        : 1 - Math.Pow(-2 * normalized + 2, 3) / 2;
                    if (elapsed >= seconds) break;
                    await Task.Delay(16);
                }
            }
            finally
            {
                PostRollProgress = 1;
            }
        }

        private async Task InternalStopRecordingAsync(bool playCompletionBeep = true)
        {
            Interlocked.Exchange(ref _recordingStopInProgress, 1);
            try
            {
                await InternalStopRecordingCoreAsync(playCompletionBeep);
            }
            finally
            {
                _motionDetector.ReleaseRuntimeBuffers();
                Interlocked.Exchange(ref _recordingStopInProgress, 0);
                TryRunDeferredCameraVisionBenchmark();
            }
        }

        private async Task InternalStopRecordingCoreAsync(
            bool playCompletionBeep = true)
        {
            if (!IsRecording || _isDisposed) return;

            _scanAudit?.RecordStopRequested(_stopOrigin);
            IsBusy = true;
            BusyText = _shutdownRequested ? "正在关闭程序..." : "正在停止";
            IsRecording = false; // 1. 立即改变 UI 状态
            PublishPreRecordBufferStatus(force: true);
            // 停录会打断正在跑的扫码放大：走统一复位。只清相位而漏掉 IsZoomingActive，
            // 识别框与放大取景框会被残留的放大状态一直藏住。
            ResetZoomState();
            _autoStopWarned = false;
            _maxDurationWarned = false;

            CancellationTokenSource oldCts;
            BlockingCollection<RecordingVideoFrame> oldQueue;
            Task oldWriteTask;
            Process? oldFfmpegProcess;
            NetworkCameraStreamCopyRecorder? oldStreamCopyRecorder;
            string? audioFilePath;
            bool directAacForThisRecording;
            bool audioFailedForThisRecording;
            long audioBytesWrittenForThisRecording;
            bool streamCopyStoppedCleanly = true;

            lock (_videoLock)
            {
                oldCts = _writeCts;
                oldQueue = _videoWriteQueue;
                oldWriteTask = _writeTask;
                oldFfmpegProcess = _currentFfmpegProcess;
                oldStreamCopyRecorder = _streamCopyRecorder;
                _writeCts = null;
                _videoWriteQueue = null;
                _writeTask = null;
                _streamCopyRecorder = null;
            }

            // 2. 停止生产
            try { oldQueue?.CompleteAdding(); } catch { }
            oldCts?.Cancel(); // 3. 通知 FFmpeg 线程停止
            if (oldStreamCopyRecorder != null)
            {
                streamCopyStoppedCleanly =
                    await oldStreamCopyRecorder.StopAsync();
                if (!streamCopyStoppedCleanly)
                    _networkStreamCopyFailed = true;
            }
            directAacForThisRecording = _currentAudioUsesDirectAac;
            audioFilePath = await StopAudioRecordingAsync();
            audioFailedForThisRecording = _audioFailedForCurrentRecording;
            audioBytesWrittenForThisRecording = _audioBytesWritten;

            // 4. 等录制线程把文件收尾完（FFmpeg 关闭、MKV 尾部写完）
            //
            // 以前这里只等 3 秒就强杀，比写入线程自己的收尾宽限（RunFFmpegPipeline 里 15 秒）更短，
            // 于是"录像画面中断"这类停止会抢先杀掉 ffmpeg：MKV 尾部没写完就被截断（还能播但缺索引），
            // 后面的 MKV→MP4 转换因此失败。
            // 现在这里只负责等：等到写入线程自己的收尾窗口走完（它超时会自己杀一次，见
            // 330b38bf 定下的规矩——杀进程只由持有该进程的写入线程做一次，别处不重复杀）。
            try
            {
                if (oldWriteTask != null)
                {
                    await Task.WhenAny(oldWriteTask, Task.Delay(RecordingWriterShutdownGrace));
                }
            }
            catch { }

            // 5. 彻底清空内存中的残余 Mat 对象 (防止泄漏的核心)
            if (oldQueue != null)
            {
                long drainStarted = Stopwatch.GetTimestamp();
                await Task.Run(() => DrainRecordingFrameQueue(oldQueue));
                RuntimeLog.Info(
                    "Recording",
                    $"Recording frame queue drained elapsedMs={Stopwatch.GetElapsedTime(drainStarted).TotalMilliseconds:F0}");
            }
            oldCts?.Dispose();

            // 6. 保存元数据到数据库
            var filePath = _currentVideoFilePath;
            var videoCodec = _currentVideoCodec;
            var videoEncoder = _currentVideoEncoder;
            int recordedFrameWidth = _actualCameraWidth > 0
                ? _actualCameraWidth
                : Config.FrameWidth;
            int recordedFrameHeight = _actualCameraHeight > 0
                ? _actualCameraHeight
                : Config.FrameHeight;
            int recordedFps = GetEffectiveRecordingFps();
            var recordStart = _recordStartTime;
            var orderId = _recordingOrderId;
            var mode = _recordingMode;
            var stopReason = _stopReason;
            bool streamCopyInterrupted =
                _networkStreamCopyFailed || !streamCopyStoppedCleanly;
            if (streamCopyInterrupted)
            {
                stopReason = AppLanguage.Get("直存收尾异常");
            }
            var scanRecord = _currentScanRecord;
            var recordId = _currentRecordId;
            var audioLogPath = _currentAudioLogPath;
            if (Config.EnableAudioRecording
                && HasConfiguredAudioDevice()
                && (audioFailedForThisRecording
                    || (directAacForThisRecording
                        ? audioBytesWrittenForThisRecording <= 0
                        : string.IsNullOrWhiteSpace(audioFilePath))))
            {
                stopReason = string.IsNullOrWhiteSpace(stopReason) ? "音频异常" : $"{stopReason}（音频异常）";
                RuntimeLog.Warn("Audio", $"Recording audio unavailable id={recordId}, file={Path.GetFileName(filePath ?? "")}, failed={audioFailedForThisRecording}, bytes={audioBytesWrittenForThisRecording}");
            }
            RuntimeLog.Info("Recording", $"Stop requested id={recordId}, reason={stopReason}, file={Path.GetFileName(filePath ?? "")}");

            _recordStartTime = DateTime.MinValue;
            _activePreRecordSeconds = 0;
            _recordingGracePeriodStartTime = DateTime.MinValue;
            _currentScanRecord = null;
            _currentVideoFilePath = null;
            _currentVideoCodec = null;
            _currentVideoEncoder = null;
            _currentRecordId = 0;
            _currentArchivePath = "";
            if (ReferenceEquals(_currentFfmpegProcess, oldFfmpegProcess))
                _currentFfmpegProcess = null;
            _recordingOrderId = null;
            _recordingSessionId = null;
            _recordingWatermarkSnapshot = WatermarkSnapshot.Empty;

            _lastFinalizeTask = Task.Run(() =>
            {
                if (_isDisposed) return; // 销毁中不再执行数据库后的 UI 更新
                try
                {
                    long fileSize = GetCompletedRecordingSizeBytes(filePath, audioFilePath);
                    DateTime stoppedAt = DateTime.Now;
                    double recordDuration = (stoppedAt - recordStart).TotalSeconds;
                    int durSec = Math.Max(1, (int)recordDuration);
                    _db?.SaveWallClockDuration(recordId, recordDuration);
                    // 文件过小和录制过短是两条独立规则，原因要分别写入数据库。
                    long minFileSizeBytes = GetMinVideoFileSizeBytes();
                    bool tooSmall = minFileSizeBytes > 0 && fileSize < minFileSizeBytes;
                    bool tooShort = Config.MinRecordingSeconds > 0 && recordDuration < Config.MinRecordingSeconds;
                    if (streamCopyInterrupted)
                    {
                        _db?.UpdateVideoRecordOnStop(
                            recordId,
                            DateTime.Now,
                            durSec,
                            fileSize,
                            stopReason,
                            videoCodec,
                            videoEncoder);
                        _scanAudit?.RecordRecordingFailed(
                            recordId,
                            stopReason,
                            "network_stream_copy_interrupted");
                        if (!string.IsNullOrWhiteSpace(filePath))
                        {
                            _db?.MarkVideoDeleted(
                                filePath,
                                stopReason,
                                "network_stream_copy_interrupted");
                        }
                        _ = Application.Current.Dispatcher.InvokeAsync(() =>
                        {
                            if (!_isDisposed && scanRecord != null)
                            {
                                scanRecord.Duration = ScanRecord.FormatDuration(recordDuration);
                                scanRecord.SaveStatusText =
                                    AppLanguage.Get("直存收尾异常");
                                scanRecord.IsActive = false;
                                RefreshTodayStats();
                            }
                        });
                    }
                    else if (tooSmall || tooShort)
                    {
                        string deleteReason = tooSmall
                            ? $"文件过小，小于 {FormatMinVideoFileSize(Config.MinVideoFileSizeKB)}"
                            : $"录像过短，少于 {FormatSecondsForReason(Config.MinRecordingSeconds)}";
                        _db?.UpdateVideoRecordOnStop(recordId, DateTime.Now, durSec, fileSize, deleteReason, videoCodec, videoEncoder);

                        bool videoDeleted = DeleteVideoFileForRule(filePath, deleteReason);
                        DeleteAudioTempFile(audioFilePath);
                        DeleteEmbeddedAudioMarker(filePath);
                        if (videoDeleted && !string.IsNullOrWhiteSpace(filePath))
                            _db?.MarkVideoDeleted(filePath, deleteReason);
                        _scanAudit?.RecordRecordingFinished(
                            recordId,
                            stopOrigin: _stopOrigin,
                            outcome: "discarded",
                            durationSeconds: recordDuration,
                            manualStop: IsManualStopReason(stopReason),
                            shortRecording: true,
                            detail: deleteReason);

                        _ = Application.Current.Dispatcher.InvokeAsync(() =>
                        {
                            if (!_isDisposed)
                            {
                                _allLogs.Remove(scanRecord);
                                FilteredLogs.Remove(scanRecord);
                                if (tooSmall)
                                {
                                    ShowToast("视频文件太小，已删除", ToastSeverity.Warning);
                                    SpeakWarning(DefaultSpeechCatalog.VideoFileTooSmall);
                                }
                                else if (tooShort)
                                {
                                    ShowToast($"录像过短({recordDuration:F1}s)，已丢弃", ToastSeverity.Warning);
                                    SpeakWarning(DefaultSpeechCatalog.RecordingTooShort);
                                }
                            }
                        });
                    }
                    else
                    {
                        double dur = (DateTime.Now - recordStart).TotalSeconds;
                        durSec = (int)dur;
                        if (durSec < 1) durSec = 1;
                        string durStr = durSec < 60 ? $"{durSec}s" : $"{(int)durSec / 60}m {durSec % 60}s";

                        _db?.UpdateVideoRecordOnStop(recordId, DateTime.Now, durSec, fileSize, stopReason, videoCodec, videoEncoder);
                        _recordingTransferService?
                            .RequestEnqueueCompletedRecording(recordId);
                        _scanAudit?.RecordRecordingFinished(
                            recordId,
                            stopOrigin: _stopOrigin,
                            outcome: "completed",
                            durationSeconds: recordDuration,
                            manualStop: IsManualStopReason(stopReason),
                            shortRecording: false);
                        if (!string.IsNullOrWhiteSpace(filePath))
                        {
                            int expectedWidth =
                                string.Equals(
                                    videoEncoder,
                                    NetworkCameraStreamCopyRecorder.EncoderId,
                                    StringComparison.Ordinal)
                                    ? recordedFrameWidth
                                    : Config.FrameWidth;
                            int expectedHeight =
                                string.Equals(
                                    videoEncoder,
                                    NetworkCameraStreamCopyRecorder.EncoderId,
                                    StringComparison.Ordinal)
                                    ? recordedFrameHeight
                                    : Config.FrameHeight;
                            int expectedFps =
                                string.Equals(
                                    videoEncoder,
                                    NetworkCameraStreamCopyRecorder.EncoderId,
                                    StringComparison.Ordinal)
                                    ? recordedFps
                                    : Config.Fps;
                            _pendingRecordingSpecificationChecks[filePath] =
                                new ExpectedRecordingSpecification(
                                    expectedWidth,
                                    expectedHeight,
                                    expectedFps,
                                    dur);
                        }

                        // 自动将 MKV 转换为 MP4（无损容器转换）
                        RuntimeLog.Info("Recording", $"Recording finalized as MKV, queued for idle/web conversion: {Path.GetFileName(filePath)}");

                        _ = Application.Current.Dispatcher.InvokeAsync(() =>
                        {
                            if (!_isDisposed && scanRecord != null)
                            {
                                scanRecord.Duration = durStr;
                                scanRecord.SaveStatusText =
                                    AppLanguage.Get("已保存");
                                scanRecord.IsActive = false;
                                RefreshTodayStats();
                            }
                        });
                    }
                }
                catch (Exception ex)
                {
                    WriteAudioDiagnostic($"Finalize exception: {ex.Message}", audioLogPath);
                    WriteAudioDiagnostic($"Finalize 异常: {ex.Message}");
                    _ = Application.Current?.Dispatcher.InvokeAsync(() =>
                    {
                        if (_isDisposed)
                            return;
                        ApplyFinalizeFailureState(scanRecord);
                        RefreshTodayStats();
                    });
                }
                finally
                {
                    if (string.Equals(_currentAudioLogPath, audioLogPath, StringComparison.OrdinalIgnoreCase))
                        _currentAudioLogPath = null;
                }
            });

            // 退出期间由关闭流程持续管理 Busy，避免按钮短暂变回“开始录制”并被再次点击。
            if (Application.Current?.MainWindow != null && !_isDisposed && !_shutdownRequested)
            {
                IsPostRollActive = false;
                PostRollProgress = 0;
                IsBusy = false;
            }
            if (playCompletionBeep)
                _speechService?.PlayShortBeep();

            if (_pendingCameraRestart && !_isDisposed)
            {
                _pendingCameraRestart = false;
                ResetCameraRestartCounters();
                await RestartCameraAsync();
                ShowToast("摄像头配置已生效");
            }
        }

        internal static void ApplyFinalizeFailureState(ScanRecord? scanRecord)
        {
            if (scanRecord == null)
                return;

            scanRecord.SaveStatusText = AppLanguage.Get("保存失败");
            scanRecord.IsActive = false;
        }

        private string ResolveBestStoragePath() =>
            ResolveBestStoragePlan().WorkingRootPath;

        /// <summary>
        /// 备份上传必须落在真实可用的存储位置，禁止回退到程序目录。
        /// 不可用时由 MobileBackupService 按 storage_unavailable 拒收，等待磁盘接回。
        /// </summary>
        private string ResolveBackupStoragePath() =>
            ResolveBestStoragePlan(allowDefaultFallback: false).WorkingRootPath;

        private IReadOnlyList<string> ResolveBackupStoragePaths()
        {
            if (IsRecordingWorkstation)
                return [ResolveBackupStoragePath()];
            return StorageLocationResolver.ResolveUsableLocalRoots(
                Config,
                allowDefaultFallback: false);
        }

        private RecordingStoragePlan ResolveBestStoragePlan(bool allowDefaultFallback = true)
            => ResolveBestStoragePlan(
                Config,
                IsRecordingWorkstation,
                allowDefaultFallback);

        private static RecordingStoragePlan ResolveBestStoragePlan(
            AppConfig config,
            bool isRecordingWorkstation,
            bool allowDefaultFallback = true)
        {
            if (isRecordingWorkstation)
            {
                StorageLocation location =
                    RecordingWorkstationCachePolicy.GetConfiguredLocation(config)
                    ?? throw new IOException(
                        AppLanguage.Get("尚未设置本地缓存位置"));
                string resolved = StorageLocationResolver.Resolve(location);
                return new RecordingStoragePlan(resolved, "", false);
            }
            return StorageLocationResolver.ResolveRecordingPlan(config, allowDefaultFallback);
        }

        private StorageLocationEvaluation TryEvaluateStorageLocation(StorageLocation loc)
        {
            string normalizedPath = NormalizeStoragePath(loc.Path);
            try
            {
                if (!Directory.Exists(normalizedPath))
                    Directory.CreateDirectory(normalizedPath);

                if (!IsDirectoryWritable(normalizedPath))
                    return StorageLocationEvaluation.Skip(normalizedPath, "not writable");

                string? root = Path.GetPathRoot(Path.GetFullPath(normalizedPath));
                if (string.IsNullOrEmpty(root))
                    return StorageLocationEvaluation.Skip(normalizedPath, "missing drive root");

                var drive = new DriveInfo(root);
                if (!drive.IsReady)
                    return StorageLocationEvaluation.Skip(normalizedPath, "drive not ready");

                long reserveBytes = StorageSpacePolicy.GetEffectiveReserveBytes(loc, drive);
                long availableBytes = drive.AvailableFreeSpace;
                if (availableBytes <= reserveBytes)
                {
                    return StorageLocationEvaluation.Skip(
                        normalizedPath,
                        $"below reserve free={FormatBytesForLog(availableBytes)}, reserve={FormatBytesForLog(reserveBytes)}");
                }

                long usedBytes = GetVideoBytes(normalizedPath);
                long writableBytes = Math.Max(0, availableBytes - reserveBytes);
                long effectiveCapacityBytes = usedBytes + writableBytes;
                long remainingBytes = effectiveCapacityBytes - usedBytes;

                if (remainingBytes <= 0)
                {
                    return StorageLocationEvaluation.Skip(
                        normalizedPath,
                        $"reserved space reached used={FormatBytesForLog(usedBytes)}, reserve={FormatBytesForLog(reserveBytes)}, available={FormatBytesForLog(availableBytes)}");
                }

                return StorageLocationEvaluation.Use(
                    normalizedPath,
                    availableBytes,
                    reserveBytes,
                    usedBytes,
                    effectiveCapacityBytes,
                    remainingBytes);
            }
            catch (Exception ex)
            {
                return StorageLocationEvaluation.Skip(normalizedPath, $"exception={ex.Message}");
            }
        }

        private static string NormalizeStoragePath(string path)
        {
            return Path.IsPathRooted(path)
                ? path
                : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, path);
        }

        private static long GetVideoBytes(string folderPath)
        {
            long totalBytes = 0;
            foreach (var file in EnumerateVideoFiles(folderPath))
            {
                try
                {
                    totalBytes += file.Length;
                }
                catch
                {
                    // A file may disappear while cleanup or conversion is running.
                }
            }

            return totalBytes;
        }

        private static string FormatBytesForLog(long bytes)
        {
            if (bytes <= 0) return "0GB";
            return $"{bytes / (double)BytesPerGiB:F1}GB";
        }

        private const long BytesPerGiB = StorageSpacePolicy.BytesPerGiB;

        private readonly struct StorageLocationEvaluation
        {
            private StorageLocationEvaluation(
                bool canUse,
                string path,
                string reason,
                long availableBytes,
                long reserveBytes,
                long usedBytes,
                long capacityBytes,
                long remainingBytes)
            {
                CanUse = canUse;
                Path = path;
                Reason = reason;
                AvailableBytes = availableBytes;
                ReserveBytes = reserveBytes;
                UsedBytes = usedBytes;
                CapacityBytes = capacityBytes;
                RemainingBytes = remainingBytes;
            }

            public bool CanUse { get; }
            public string Path { get; }
            public string Reason { get; }
            public long AvailableBytes { get; }
            public long ReserveBytes { get; }
            public long UsedBytes { get; }
            public long CapacityBytes { get; }
            public long RemainingBytes { get; }

            public static StorageLocationEvaluation Use(
                string path,
                long availableBytes,
                long reserveBytes,
                long usedBytes,
                long capacityBytes,
                long remainingBytes) =>
                new(true, path, "", availableBytes, reserveBytes, usedBytes, capacityBytes, remainingBytes);

            public static StorageLocationEvaluation Skip(string path, string reason) =>
                new(false, path, reason, 0, 0, 0, 0, 0);
        }

        private long GetCompletedRecordingSizeBytes(string? videoFilePath, string? audioFilePath)
        {
            long totalBytes = 0;
            totalBytes += GetExistingFileSize(videoFilePath);
            totalBytes += GetExistingFileSize(audioFilePath);
            return totalBytes;
        }

        private static long GetExistingFileSize(string? filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return 0;

            try
            {
                return new FileInfo(filePath).Length;
            }
            catch
            {
                return 0;
            }
        }

        private long GetMinVideoFileSizeBytes()
        {
            if (Config.MinVideoFileSizeKB <= 0)
                return 0;

            return (long)Config.MinVideoFileSizeKB * 1024L;
        }

        private static string FormatMinVideoFileSize(int sizeKb)
        {
            return $"{Math.Max(0, sizeKb)} KB";
        }

        private static string FormatSecondsForReason(double seconds)
        {
            return seconds % 1 == 0 ? $"{seconds:F0} 秒" : $"{seconds:F1} 秒";
        }

        private static bool DeleteVideoFileForRule(string? filePath, string reason)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                return false;

            try
            {
                if (File.Exists(filePath))
                    File.Delete(filePath);

                return !File.Exists(filePath);
            }
            catch (Exception ex)
            {
                RuntimeLog.Error("Recording", $"Failed to delete video file by rule, reason={reason}, file={Path.GetFileName(filePath)}", ex);
                return false;
            }
        }

        private bool IsDirectoryWritable(string dirPath)
        {
            try
            {
                if (!Directory.Exists(dirPath)) Directory.CreateDirectory(dirPath);
                string testFile = Path.Combine(dirPath, ".write_test_" + Guid.NewGuid().ToString("N"));
                File.WriteAllText(testFile, "test");
                File.Delete(testFile);
                return true;
            }
            catch { return false; }
        }

        private Task<bool> IsDirectoryWritableAsync(string dirPath) =>
            Task.Run(() => IsDirectoryWritable(dirPath));

        private void EnsureDirectoryWritable(string dirPath)
        {
            try
            {
                if (!Directory.Exists(dirPath)) Directory.CreateDirectory(dirPath);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Storage] 无法创建默认目录: {ex.Message}");
            }
        }

        private bool EnsureRecordingStorageHeadroomForNewRecording()
        {
            if (!IsRecordingWorkstation)
                return true;

            try
            {
                StorageLocation location =
                    RecordingWorkstationCachePolicy.GetConfiguredLocation(Config)
                    ?? throw new IOException(
                        AppLanguage.Get("尚未设置本地缓存位置"));
                string cachePath = Path.GetFullPath(location.Path);
                string? root = Path.GetPathRoot(cachePath);
                if (string.IsNullOrWhiteSpace(root))
                    throw new IOException("无法确定本地缓存所在磁盘");
                var drive = new DriveInfo(root);
                if (!drive.IsReady)
                    throw new IOException("本地缓存所在磁盘未就绪");
                long reserveBytes =
                    StorageSpacePolicy.GetEffectiveReserveBytes(location, drive);
                if (RecordingWorkstationCachePolicy.HasRequiredPhysicalHeadroom(
                        drive.AvailableFreeSpace,
                        reserveBytes,
                        RecordingWorkstationCachePolicy
                            .RecordingAndPackagingHeadroomBytes))
                {
                    return true;
                }
                RuntimeLog.Warn(
                    "Recording",
                    $"Recording start rejected by physical storage gate available={drive.AvailableFreeSpace}, reserve={reserveBytes}");
            }
            catch (Exception ex)
            {
                RuntimeLog.Warn(
                    "Recording",
                    $"Recording start storage gate unavailable: {ex.Message}");
            }

            RunRecordingCacheCleanup();

            if (_recordingCacheBlockedDialogShown)
                return false;

            _recordingCacheBlockedDialogShown = true;
            SpeakWarning(DefaultSpeechCatalog.StoragePathNotWritable);
            bool manageHost = AppDialog.Confirm(
                Application.Current?.MainWindow,
                "本地缓存暂时没有足够空间开始下一段录像。系统已先清理可安全删除的已上传录像，其他录像仍完整保留",
                "本地缓存空间不足",
                AppDialogSeverity.Warning,
                confirmText: "管理备份主机",
                cancelText: "更改缓存位置");
            if (manageHost)
                ChangeBoundHost(Application.Current?.MainWindow);
            else
                OpenSettings(selectRecordingCache: true);
            return false;
        }

        private async Task InternalStartRecordingAsync()
        {
            if (_purposeSwitchPending)
            {
                ShowToast("正在切换用途，暂时不能开始录像", ToastSeverity.Information);
                return;
            }
            Interlocked.Exchange(ref _recordingStartInProgress, 1);
            var startupWatch = Stopwatch.StartNew();
            IsBusy = true;
            BusyText = "正在启动";

            try
            {
                // 0. 环境预检查 (摄像头、麦克风)
                if (!IsVideoSourceRunning())
                {
                    // 尝试重启一次摄像头，以防万一用户刚插上
                    await RestartCameraAsync();
                    await Task.Delay(1000); // 给一点点启动时间

                    if (!IsVideoSourceRunning())
                    {
                        ShowToast("摄像头未就绪，请检查连接", ToastSeverity.Warning);
                        SpeakWarning(DefaultSpeechCatalog.CameraNotReady);
                        return;
                    }
                }

                if (!await WaitForCameraFrameAsync(TimeSpan.FromSeconds(3)))
                {
                    RuntimeLog.Warn("Recording", "Camera is running but no valid frame arrived within 3 seconds");
                    ShowToast("摄像头唤醒后没有画面，未开始录制", ToastSeverity.Warning);
                    SpeakWarning(DefaultSpeechCatalog.CameraNotReady);
                    return;
                }

                if (!EnsureRecordingStorageHeadroomForNewRecording())
                {
                    return;
                }
                RuntimeLog.Info("Recording", $"Start storage gate completed elapsedMs={startupWatch.ElapsedMilliseconds}");

                NetworkCameraSource? networkSource = _networkCameraSource;
                bool streamCopyRequested =
                    Config.EnableNetworkCameraStreamCopy
                    && networkSource != null
                    && NetworkCameraStreamCopyRecorder.SupportsCodec(
                        networkSource.SourceVideoCodec);
                if (Config.EnableNetworkCameraStreamCopy
                    && networkSource != null
                    && !streamCopyRequested)
                {
                    ShowToast(
                        AppLanguage.Get("原码流直存条件不满足，本次使用普通录像"),
                        ToastSeverity.Warning);
                    RuntimeLog.Warn(
                        "Recording",
                        "Network stream copy skipped by source codec "
                            + $"codec={networkSource.SourceVideoCodec}");
                }

                bool startAudioAfterVideo =
                    !streamCopyRequested
                    && Config.EnableAudioRecording
                    && HasConfiguredAudioDevice();
                bool useDirectAac = startAudioAfterVideo && Config.EnableDirectAacRecording;

                // 1. 初始化路径和文件名
                string baseFolder;
                try
                {
                    RecordingStoragePlan storagePlan =
                        await Task.Run(() => ResolveBestStoragePlan());
                    baseFolder = storagePlan.WorkingRootPath;
                    _currentArchivePath = storagePlan.RequiresNetworkArchive
                        ? storagePlan.ArchiveTarget
                        : "";
                    if (!await IsDirectoryWritableAsync(baseFolder))
                    {
                        ShowToast("存储路径不可写，请检查磁盘", ToastSeverity.Warning);
                        SpeakWarning(DefaultSpeechCatalog.StoragePathNotWritable);
                        return;
                    }
                }
                catch (Exception ex)
                {
                    _currentArchivePath = "";
                    ShowToast($"存储初始化失败: {ex.Message}", ToastSeverity.Error);
                    return;
                }

                string dateFolder = Path.Combine(baseFolder, DateTime.Now.ToString("yyyy-MM-dd"));
                try
                {
                    await Task.Run(() => Directory.CreateDirectory(dateFolder));
                }
                catch (Exception ex)
                {
                    ShowToast($"无法创建日期目录: {ex.Message}", ToastSeverity.Error);
                    return;
                }
                // 新建英文根目录后补一个当前语言名字的快捷方式/替身；旧目录已存在时自动跳过
                StorageFolderAliases.EnsureAlias(baseFolder);

                DateTime startedAt = DateTime.Now;
                long startedTimestamp = Stopwatch.GetTimestamp();
                string fileName = ManualRecordingNamePolicy.BuildFileName(
                    CurrentOrderId,
                    startedAt,
                    ArchivePathBuilder.GetFileNameMode(CurrentMode));
                string filePath = Path.Combine(dateFolder, fileName);
                string archivePath = string.IsNullOrWhiteSpace(_currentArchivePath)
                    ? ""
                    : ArchivePathBuilder.BuildLocalRecordingArchivePath(
                        _currentArchivePath,
                        DateTime.Now,
                        fileName);
                string audioFilePath = Path.ChangeExtension(filePath, ".wav");
                string audioLogPath = Path.ChangeExtension(filePath, ".audio.log");
                RuntimeLog.Info("Recording", $"Start requested order={CurrentOrderId}, mode={CurrentMode}, file={fileName}, codec={Config.VideoCodec}");
                _currentAudioLogPath = audioLogPath;
                _audioFailedForCurrentRecording = false;
                _currentVideoFilePath = filePath;
                _stopReason = "手动";
                _stopOrigin = ScanStopOrigin.ManualButton;
                _recordingOrderId = CurrentOrderId;
                _recordingMode = CurrentMode;
                _currentVideoCodec = streamCopyRequested && networkSource != null
                    ? NetworkCameraStreamCopyRecorder.NormalizeCodec(
                        networkSource.SourceVideoCodec)
                    : Config.VideoCodec?.Trim().ToLowerInvariant() ?? "h264";
                _currentVideoEncoder = streamCopyRequested
                    ? NetworkCameraStreamCopyRecorder.EncoderId
                    : ResolveEncoder();

                if (!streamCopyRequested
                    && string.IsNullOrWhiteSpace(_currentVideoEncoder))
                {
                    RuntimeLog.Error("Recording", $"Encoder selection rejected. gpu={Config.GpuEncoder}, codec={Config.VideoCodec}");
                    ShowToast("当前选择未通过编码器检测", ToastSeverity.Error);
                    AppDialog.Error(null, "当前选择未通过编码器检测，请重新检测或选择设置列表中的可用编码器", "无法开始录制");
                    ClearCurrentAudioLogPath(audioLogPath);
                    return;
                }

                string ffmpegPath = FindFFmpeg();
                if (string.IsNullOrEmpty(ffmpegPath))
                {
                    ShowToast("未找到 FFmpeg，无法录制", ToastSeverity.Error);
                    ClearCurrentAudioLogPath(audioLogPath);
                    return;
                }

                // 开始动作已经通过必要预检，先给出即时反馈；后续音频初始化、预录回灌
                // 和首帧确认仍会继续，但不能再把“滴”和开始语音压到整段流程末尾。
                AnnounceStartTriggered();
                _streamCopyRecorder = null;
                _networkStreamCopyFailed = false;
                if (streamCopyRequested && networkSource != null)
                {
                    _streamCopyRecorder =
                        await NetworkCameraStreamCopyRecorder.StartAsync(
                            ffmpegPath,
                            networkSource.Url,
                            networkSource.CurrentTransport,
                            networkSource.SourceVideoCodec,
                            filePath,
                            CancellationToken.None);
                }

                if (_streamCopyRecorder != null)
                {
                    _currentVideoCodec = _streamCopyRecorder.VideoCodec;
                    _currentVideoEncoder =
                        NetworkCameraStreamCopyRecorder.EncoderId;
                    startAudioAfterVideo = false;
                    useDirectAac = false;
                    ClearPreRecordBuffer();
                    ClearPendingEventRecordingFrames();
                    RuntimeLog.Info(
                        "Recording",
                        $"Using network stream copy codec={_currentVideoCodec}, file={Path.GetFileName(filePath)}");
                }
                else if (streamCopyRequested)
                {
                    RuntimeLog.Warn(
                        "Recording",
                        "Network stream copy failed; falling back to frame encoding");
                    ShowToast(
                        "原码流直存启动失败，已回退到普通录像",
                        ToastSeverity.Warning);
                    _currentVideoCodec =
                        Config.VideoCodec?.Trim().ToLowerInvariant() ?? "h264";
                    _currentVideoEncoder = ResolveEncoder();
                    startAudioAfterVideo =
                        Config.EnableAudioRecording
                        && HasConfiguredAudioDevice();
                    useDirectAac =
                        startAudioAfterVideo
                        && Config.EnableDirectAacRecording;
                    if (string.IsNullOrWhiteSpace(_currentVideoEncoder))
                    {
                        ShowToast("当前设置无法启动录制", ToastSeverity.Error);
                        AppDialog.Error(
                            null,
                            AppLanguage.Get("当前设置的编码器不可用，请重新检测编码器或在设置中选择其他可用编码器"),
                            AppLanguage.Get("无法开始录制"));
                        ClearCurrentAudioLogPath(audioLogPath);
                        return;
                    }
                }

                // 管道准备会清理上一轮音频，内部包含设备停止及写入任务等待。
                // 录制串行锁仍由调用方持有，仅把设备工作移出 UI 线程。
                if (useDirectAac && !await Task.Run(PrepareDirectAudioPipe))
                {
                    ShowToast("实时 AAC 音频管道初始化失败，已取消开录", ToastSeverity.Error);
                    ClearCurrentAudioLogPath(audioLogPath);
                    return;
                }

                // 实时 AAC 管道初始化在正式公开 IsRecording 前可能持续数百毫秒。
                // 这段时间摄像头仍在更新预录环形缓冲，补取启动期间的新帧，避免点击录制后
                // 画面从旧快照直接跳到初始化完成时刻。
                if (_streamCopyRecorder == null
                    && Config.EnableEventRecordingBuffer)
                {
                    List<Mat> startupPreRecordFrames = SnapshotPreRecordFrames(
                        DateTime.Now,
                        out DateTime? startupPreRecordStartTime,
                        out List<DateTime> startupPreRecordTimestamps);
                    if (startupPreRecordFrames.Count > 0)
                    {
                        _pendingPreRecordFrames ??= new List<Mat>();
                        _pendingPreRecordTimestamps ??= new List<DateTime>();
                        if (!_pendingPreRecordStartTime.HasValue && startupPreRecordStartTime.HasValue)
                            _pendingPreRecordStartTime = startupPreRecordStartTime;
                        _pendingPreRecordFrames.AddRange(startupPreRecordFrames);
                        _pendingPreRecordTimestamps.AddRange(startupPreRecordTimestamps);
                        RuntimeLog.Info(
                            "Recording",
                            $"Pre-record startup frames appended count={startupPreRecordFrames.Count}, total={_pendingPreRecordFrames.Count}");
                    }
                }

                if (_streamCopyRecorder != null)
                {
                    lock (_videoLock)
                    {
                        _videoWriteQueue = null;
                        _writeCts = new CancellationTokenSource();
                        Volatile.Write(ref _recordingLiveStartTicks, 0);
                        Volatile.Write(ref _recordingPreRecordFrameCount, 0);
                    }
                    RuntimeLog.Info(
                        "Recording",
                        "Network stream copy recording uses no raw frame queue");
                }
                else
                {
                    // 3. 开启新的生产者-消费者通道
                    lock (_videoLock)
                    {
                        int recordingWidth = _actualCameraWidth > 0 ? _actualCameraWidth : Config.FrameWidth;
                        int recordingHeight = _actualCameraHeight > 0 ? _actualCameraHeight : Config.FrameHeight;
                        int recordingFps = GetEffectiveRecordingFps();
                        int queueCapacity = RecordingBufferPolicy.CalculateVideoQueueCapacity(
                            recordingWidth,
                            recordingHeight,
                            recordingFps);
                        if (_pendingPreRecordFrames is { Count: > 0 })
                        {
                            // 队列要能整批接住预录帧，还要留出正常缓冲给回灌期间的实时帧：
                            // 容量卡死在"刚刚好一 batch"时，回灌会一直等编码器把帧写出去，
                            // 实时帧这段时间只能被丢掉，预录段与实时段衔接处就会顿一下。
                            queueCapacity += _pendingPreRecordFrames.Count;
                        }
                        _videoWriteQueue = new BlockingCollection<RecordingVideoFrame>(queueCapacity);
                        _writeCts = new CancellationTokenSource();
                        _lastRecordingQueueWarnAt = DateTime.MinValue;
                        // 写入端在拿到实时段起点之前不补帧，这里先清掉上一单留下的值。
                        Volatile.Write(ref _recordingLiveStartTicks, 0);
                        Volatile.Write(ref _recordingPreRecordFrameCount, 0);

                        long bufferedBytes = (long)queueCapacity * recordingWidth * recordingHeight * 3;
                        RuntimeLog.Info(
                            "Recording",
                            $"Video frame queue capacity={queueCapacity}, estimatedRawBuffer={bufferedBytes / 1024d / 1024d:F1}MB");
                    }
                }

                // 4. 启动录制任务
                _recordingStartTimestamp = _streamCopyRecorder != null
                    ? startedTimestamp
                    : Stopwatch.GetTimestamp();
                _firstRecordingFrameWritten = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
                _writeTask = _streamCopyRecorder != null
                    ? _streamCopyRecorder.Completion
                    : Task.Run(() => BackgroundFFmpegRecordingLoop(
                        filePath,
                        ffmpegPath,
                        _writeCts.Token,
                        useDirectAac,
                        useDirectAac ? _currentAudioPipeName : null));

                // 先建立实时录制保护基准，再在帧顺序锁内公开状态并灌入预录帧，
                // 避免超时线程在状态切换或大缓冲入队期间使用预录起点误停录。
                _recordingGracePeriodStartTime = DateTime.Now;
                _lastMotionTime = _recordingGracePeriodStartTime;
                Volatile.Write(ref _lastRecordingFrameProcessedTimestamp, Stopwatch.GetTimestamp());
                Interlocked.Exchange(ref _recordingFrameRecoveryRequested, 0);
                _recordingFramePipelineDiagnostics.Enter(
                    RecordingFramePipelineStage.Startup,
                    Volatile.Read(ref _latestFrameSequence));
                _pendingPreRecordStartTime = null;
                List<Mat>? preRecordFrames = _pendingPreRecordFrames;
                List<DateTime>? preRecordTimestamps = _pendingPreRecordTimestamps;
                _pendingPreRecordFrames = null;
                _pendingPreRecordTimestamps = null;
                int timelineFps = GetEffectiveRecordingFps();
                int usablePreRecordFrameCount = preRecordFrames?.Count ?? 0;
                _activePreRecordSeconds = usablePreRecordFrameCount > 0 && timelineFps > 0
                    ? Math.Clamp(usablePreRecordFrameCount / (double)timelineFps, 0, 5)
                    : 0;
                // 数据库时间线必须匹配最终视频的帧数/FPS，不能使用环形缓存中
                // 低处理频率帧的墙上时间跨度，否则会把 5 秒视频记成 12 秒以上。
                _recordStartTime = _streamCopyRecorder != null
                    ? startedAt
                    : DateTime.Now - TimeSpan.FromSeconds(
                        _activePreRecordSeconds);
                // 实时段起点与预录帧数：写入端据此按真实时间补齐实时帧数。
                Volatile.Write(ref _recordingPreRecordFrameCount, usablePreRecordFrameCount);
                Volatile.Write(ref _recordingLiveStartTicks, Stopwatch.GetTimestamp());
                lock (_recordingFrameOrderLock)
                {
                    // 与实时帧入队使用同一把锁，确保实时帧不能抢在预录帧之前。
                    IsRecording = true;
                    // 回灌期间只挂"正在灌预录"这块牌子，不把锁一直攥在手里：
                    // 队列装不下这批预录帧时要等编码器慢慢写出去（5 秒预录 = 302 帧 1080p，
                    // 实测要 1 秒上下），一直占着锁会让处理循环连预览一起停住，就是开录那下卡住的原因。
                    Volatile.Write(ref _preRecordFlushInProgress, 1);
                }
                DeferCameraVisionBenchmarkForRecording();

                try
                {
                    // 回灌要等编码器把这一批预录帧写出去（实测 5 秒预录 ≈ 1 秒），
                    // 必须离开 UI 线程：留在 UI 线程上就是"点了开始录制，界面僵一秒、预览也不刷新"。
                    await Task.Run(() => FlushPreRecordFrames(preRecordFrames, preRecordTimestamps));
                }
                finally
                {
                    lock (_recordingFrameOrderLock)
                    {
                        Volatile.Write(ref _preRecordFlushInProgress, 0);
                        _recordingFramePipelineDiagnostics.Enter(
                            RecordingFramePipelineStage.PreRecordEnqueue,
                            Volatile.Read(ref _latestFrameSequence));
                    }
                    // 同码停录在录制期间暂停预录采样。回灌结束后重新起统计窗口，
                    // 不能把录制时长算进预录帧率，否则会被误报成采集掉帧。
                    if (!ShouldCaptureEventRecordingBufferFrame())
                        ResetPreRecordCaptureStatsWindow();
                }
                StartRecordingFrameProgressWatchdog(_writeCts.Token, _recordingStartTimestamp);
                PublishPreRecordBufferStatus(force: true);
                _recordingFramePipelineDiagnostics.Enter(
                    RecordingFramePipelineStage.WaitingForNextFrame,
                    Volatile.Read(ref _latestFrameSequence));
                _lastMotionTime = DateTime.Now;
                _autoStopWarned = false;
                _maxDurationWarned = false;
                _motionDetector.Reset();

                // 5. 快速确认首帧是否已经写入 FFmpeg，避免固定等待拖慢开录。
                var firstFrameTask = _firstRecordingFrameWritten.Task;
                var startupCheck = await Task.WhenAny(firstFrameTask, _writeTask, Task.Delay(200));
                if (startupCheck == firstFrameTask)
                    Debug.WriteLine($"[RecordingStartup] first frame written in {firstFrameTask.Result} ms (total {startupWatch.ElapsedMilliseconds} ms)");
                else if (startupCheck != _writeTask)
                    Debug.WriteLine($"[RecordingStartup] first frame not confirmed within 200 ms (total {startupWatch.ElapsedMilliseconds} ms)");
                if (_writeTask.IsCompleted)
                {
                    RuntimeLog.Warn("Recording", $"Recording writer completed during startup, file={Path.GetFileName(filePath)}");
                    DeleteAudioTempFile(await StopAudioRecordingAsync());
                    ClearCurrentAudioLogPath(audioLogPath);
                    IsRecording = false;
                    Debug.WriteLine("[MainVM] 启动检测：_writeTask 已结束，FFmpeg 启动失败");
                    // 启动阶段已经提前进入录制状态，失败时要回滚 UI 状态。
                    return;
                }

                if (startAudioAfterVideo)
                {
                    WriteAudioDiagnostic($"准备启动麦克风录制: name={Config.AudioDeviceName}, moniker={(string.IsNullOrWhiteSpace(Config.AudioDeviceMoniker) ? "(empty)" : Config.AudioDeviceMoniker)}");
                    for (int audioAttempt = 0; audioAttempt < RecordingAudioStartPolicy.AudioStartAttempts; audioAttempt++)
                    {
                        var audioStartupWatch = Stopwatch.StartNew();
                        long previewsBeforeAudio = Interlocked.Read(ref _previewPublishedTotal);
                        // WASAPI 初始化和 AAC 管道连接可能耗时数秒，不能阻塞预览 Dispatcher。
                        bool audioStarted = await Task.Run(() =>
                            StartAudioRecording(useDirectAac ? null : audioFilePath, useDirectAac));
                        long previewsDuringAudio = Interlocked.Read(ref _previewPublishedTotal) - previewsBeforeAudio;
                        RuntimeLog.Info("Recording", $"Audio initialization completed elapsedMs={audioStartupWatch.ElapsedMilliseconds}, attempt={audioAttempt + 1}, success={audioStarted}, previewFramesDuringInit={previewsDuringAudio}");
                        if (audioStarted)
                            break;

                        RecordingAudioStartPolicy.AudioStartFailureAction action =
                            RecordingAudioStartPolicy.Decide(useDirectAac, audioAttempt);
                        if (action == RecordingAudioStartPolicy.AudioStartFailureAction.RetryOnce)
                        {
                            WriteAudioDiagnostic("麦克风录音启动失败，稍后重试");
                            await Task.Delay(RecordingAudioStartPolicy.RetryDelayMs);
                            continue;
                        }

                        if (action == RecordingAudioStartPolicy.AudioStartFailureAction.ContinueVideoOnly)
                        {
                            // 视频管道已经在写，音频只是附加轨道：缺声音也要把这一段留下来。
                            _audioFailedForCurrentRecording = true;
                            WriteAudioDiagnostic("麦克风录音启动失败，本次仅录视频");
                            RuntimeLog.Warn(
                                "Recording",
                                $"Audio capture unavailable, recording video only, file={Path.GetFileName(filePath)}");
                            if (TryClaimAudioUnavailableUserWarning())
                            {
                                ShowToast("麦克风不可用，本次仅录视频", ToastSeverity.Warning);
                                SpeakWarning(DefaultSpeechCatalog.AudioRecordingStartFailed);
                            }
                            break;
                        }

                        WriteAudioDiagnostic("麦克风录音启动失败，取消本次录制");
                        ShowToast("音频录制启动失败", ToastSeverity.Error);
                        SpeakWarning(DefaultSpeechCatalog.AudioRecordingStartFailed);
                        try
                        {
                            lock (_videoLock)
                            {
                                _videoWriteQueue?.CompleteAdding();
                                _writeCts?.Cancel();
                            }
                            await Task.WhenAny(_writeTask, Task.Delay(3000));
                        }
                        catch { }
                        IsRecording = false;
                        try { if (File.Exists(filePath)) File.Delete(filePath); } catch { }
                        DeleteEmbeddedAudioMarker(filePath);
                        ClearCurrentAudioLogPath(audioLogPath);
                        return;
                    }
                }

                // 6. 在数据库中创建记录占位符
                _recordingSessionId = Guid.NewGuid().ToString("N");
                _recordingWatermarkSnapshot = new WatermarkSnapshot(_recordingSessionId, Array.Empty<string>());
                var orderInfoSnapshot = _webServer?.GetOrderInfo(_recordingOrderId);
                _currentRecordId = _db?.InsertVideoRecord(
                    _recordingOrderId,
                    _recordingMode,
                    _currentVideoCodec,
                    _currentVideoEncoder,
                    filePath,
                    _recordStartTime,
                    orderInfoSnapshot,
                    Config.MobileBackupComputerId,
                    // 昵称不逐条存：本机录像的来源名一直按当前电脑名显示，记录里只留设备号。
                    "",
                    archivePath,
                    _recordingSessionId) ?? 0;
                RuntimeLog.Info("Recording", $"Database record inserted id={_currentRecordId}, file={Path.GetFileName(filePath)}");
                StartNetworkStreamCopyMonitorIfNeeded();
                if (Config.EnableEventRecordingBuffer && !string.IsNullOrWhiteSpace(_recordingSessionId))
                {
                    _db?.UpsertRecordingExtensionFields(
                        _recordingSessionId,
                        "packingproof.event-recording",
                        "",
                        "",
                        0,
                        new Dictionary<string, string>
                        {
                            ["preRecordSeconds"] = _activePreRecordSeconds.ToString("F3", System.Globalization.CultureInfo.InvariantCulture),
                            ["configuredPreRecordBufferMB"] = Config.PreRecordBufferMB.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            ["configuredPreRecordSeconds"] = EstimatePreRecordSeconds().ToString("F1", System.Globalization.CultureInfo.InvariantCulture),
                            ["sameCodePostRecordSeconds"] = Config.SameCodePostRecordSeconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)
                        },
                        DateTime.UtcNow);
                }

                ShowToast("开始录像", ToastSeverity.Information);
                if (_currentScanRecord != null)
                {
                    _currentScanRecord.IsActive = false;
                    _currentScanRecord.SaveStatusText =
                        AppLanguage.Get("失败");
                }
                _scanAudit?.RecordRecordingStarted(
                    _currentRecordId,
                    _recordingSessionId ?? "",
                    filePath);
                int initialDisplayedSeconds = Math.Max(0, (int)Math.Floor(_activePreRecordSeconds));
                _currentScanRecord = new ScanRecord(
                    _recordingOrderId,
                    $"{initialDisplayedSeconds}s",
                    DateTime.Now.ToString("HH:mm:ss"),
                    _recordingMode,
                    true,
                    _currentRecordId,
                    string.IsNullOrWhiteSpace(_recordingOrderId)
                        ? Path.GetFileNameWithoutExtension(filePath)
                        : _recordingOrderId);
                AddRecord(_currentScanRecord);

                // 扫码识别、手动“开始录制”和指令条码都汇聚到这条启动路径：带着真实单号开始时
                // 统一做扩展通知、退款核验、重复单号提醒和订单信息提示，手动入口不能绕过这些保护。
                string startedOrderNumber = _recordingOrderId ?? "";
                if (RecordingStartOrderPolicy.ShouldHandle(startedOrderNumber))
                    HandleOrderNumberRecordingStarted(startedOrderNumber);
            }
            finally
            {
                Interlocked.Exchange(ref _recordingStartInProgress, 0);
                // 启动失败或首帧检查回滚时，不能把已复制的预录帧留在待注入列表中
                if (!IsRecording)
                {
                    _scanAudit?.RecordPendingStartFailed(
                        "recording_start_failed");
                    ClearPendingEventRecordingFrames();
                    NetworkCameraStreamCopyRecorder? failedRecorder =
                        _streamCopyRecorder;
                    _streamCopyRecorder = null;
                    if (failedRecorder != null)
                        await failedRecorder.StopAsync();
                }
                IsBusy = false;
                TryRunDeferredCameraVisionBenchmark();
            }
        }

        private static void DrainRecordingFrameQueue(BlockingCollection<RecordingVideoFrame> queue)
        {
            while (queue.TryTake(out var frame))
                frame?.Dispose();
            queue.Dispose();
        }

        private void BackgroundFFmpegRecordingLoop(
            string filePath,
            string ffmpegPath,
            CancellationToken token,
            bool withDirectAudio = false,
            string? audioPipeName = null)
        {
            int w = _actualCameraWidth > 0 ? _actualCameraWidth : Config.FrameWidth;
            int h = _actualCameraHeight > 0 ? _actualCameraHeight : Config.FrameHeight;
            int fps = GetEffectiveRecordingFps();
            string encoder = ResolveEncoder();
            if (string.IsNullOrWhiteSpace(encoder))
            {
                RuntimeLog.Error("FFmpeg", $"Encoder selection rejected. gpu={Config.GpuEncoder}, codec={Config.VideoCodec}");
                return;
            }
            bool hasAudio = withDirectAudio;
            string requestedEncoder = encoder;

            var (ok, err) = RunFFmpegPipeline(filePath, ffmpegPath, token, w, h, fps, encoder, hasAudio, audioPipeName);

            if (ok)
            {
                _currentVideoEncoder = encoder;
                _currentVideoCodec = EncodingHelper.GetCodecFromEncoder(encoder);
                RuntimeLog.Info("FFmpeg", $"Recording pipeline completed ok, encoder={encoder}, file={Path.GetFileName(filePath)}");
                _ = Application.Current.Dispatcher.BeginInvoke(() =>
                    ShowToast($"编码器 {EncodingHelper.GetEncoderLabel(encoder)}"));
                return;
            }

            // 如果失败，强制重置 UI 状态
            if (!token.IsCancellationRequested)
            {
                DeleteAudioTempFile(StopAudioRecording());
                try { if (File.Exists(filePath) && new FileInfo(filePath).Length == 0) File.Delete(filePath); } catch { }
                string errorDetail = err;
                RecordingFailurePresentation presentation =
                    BuildRecordingFailurePresentation(
                        errorDetail,
                        filePath,
                        requestedEncoder);

                RuntimeLog.Error("FFmpeg", $"Recording failed. requested={requestedEncoder}, final={encoder}, file={Path.GetFileName(filePath)}, error={errorDetail}");

                _ = Application.Current.Dispatcher.BeginInvoke(() =>
                {
                    MarkCurrentRecordingFailed(
                        presentation.IsEncoderFailure ? "编码失败" : "录像写入失败",
                        errorDetail,
                        filePath,
                        EncodingHelper.GetCodecFromEncoder(encoder),
                        encoder);
                    if (_currentScanRecord != null)
                    {
                        _currentScanRecord.IsActive = false;
                        _currentScanRecord.SaveStatusText =
                            AppLanguage.Get("失败");
                        _currentScanRecord = null;
                    }
                    RefreshTodayStats();
                    _cameraStartFailedSuppression.RecordFailure(
                        CurrentOrderId ?? "",
                        DateTimeOffset.UtcNow);
                    IsRecording = false;
                    IsBusy = false; // 释放 Busy 状态
                    CurrentOrderId = "";
                    ScanInputText = "";

                    lock (_videoLock)
                    {
                        if (_videoWriteQueue != null)
                        {
                            _videoWriteQueue.CompleteAdding();
                            while (_videoWriteQueue.TryTake(out var m)) m?.Dispose();
                            _videoWriteQueue.Dispose();
                            _videoWriteQueue = null;
                        }
                    }

                    ShowToast(presentation.Title, ToastSeverity.Error);
                    SpeakWarning(DefaultSpeechCatalog.RecordingFailed);
                    AppDialog.Error(
                        null,
                        presentation.Message,
                        presentation.Title);
                });
            }
        }

        private void StartRecordingFrameProgressWatchdog(CancellationToken token, long recordingStartTimestamp)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        await Task.Delay(1000, token).ConfigureAwait(false);
                        if (token.IsCancellationRequested || !Volatile.Read(ref _isRecording))
                            return;
                        if (Volatile.Read(ref _recordingStartTimestamp) != recordingStartTimestamp)
                            return;

                        long lastProgress = Volatile.Read(ref _lastRecordingFrameProcessedTimestamp);
                        if (lastProgress <= 0)
                            continue;

                        TimeSpan recordingAge = Stopwatch.GetElapsedTime(recordingStartTimestamp);
                        TimeSpan frameProgressAge = Stopwatch.GetElapsedTime(lastProgress);
                        if (!RecordingFrameProgressPolicy.ShouldRecover(recordingAge, frameProgressAge))
                            continue;

                        if (Interlocked.CompareExchange(ref _recordingFrameRecoveryRequested, 1, 0) != 0)
                            return;

                        RuntimeLog.Warn(
                            "Recording",
                            $"Recording frame progress stalled for {frameProgressAge.TotalSeconds:F1}s while camera callbacks may still be active; stopping recording and reconnecting camera");
                        RuntimeLog.Warn(
                            "Recording",
                            $"Recording frame diagnostic: {BuildRecordingFramePipelineDiagnostic(frameProgressAge)}");
                        LogResourceHealthIfDue("recording-frame-stalled", force: true);

                        var dispatcher = Application.Current?.Dispatcher;
                        if (dispatcher != null)
                        {
                            _ = dispatcher.InvokeAsync(() =>
                            {
                                if (!_isDisposed
                                    && !_shutdownRequested
                                    && IsRecording
                                    && Volatile.Read(ref _recordingStartTimestamp) == recordingStartTimestamp)
                                    _ = RestartCameraWithRecordingStopAsync("recording-frame-stalled");
                            });
                        }
                        return;
                    }
                }
                catch (OperationCanceledException)
                {
                }
            }, token);
        }

        private void StartNetworkStreamCopyMonitorIfNeeded()
        {
            NetworkCameraStreamCopyRecorder? recorder = _streamCopyRecorder;
            if (recorder == null)
                return;

            long recordingStartTimestamp = _recordingStartTimestamp;
            string? filePath = _currentVideoFilePath;
            _ = Task.Run(async () =>
            {
                long lastFileLength = -1;
                DateTime lastGrowthUtc = DateTime.UtcNow;
                while (!_isDisposed
                    && IsRecording
                    && ReferenceEquals(_streamCopyRecorder, recorder)
                    && Volatile.Read(ref _recordingStartTimestamp)
                        == recordingStartTimestamp)
                {
                    Task completed = await Task.WhenAny(
                        recorder.Completion,
                        Task.Delay(TimeSpan.FromSeconds(2)));
                    if (ReferenceEquals(completed, recorder.Completion))
                    {
                        await ReportNetworkStreamCopyFailureAsync(
                            recorder,
                            recordingStartTimestamp,
                            "network-stream-copy-process-ended");
                        return;
                    }

                    try
                    {
                        long length = !string.IsNullOrWhiteSpace(filePath)
                            && File.Exists(filePath)
                            ? new FileInfo(filePath).Length
                            : 0;
                        if (length > lastFileLength)
                        {
                            lastFileLength = length;
                            lastGrowthUtc = DateTime.UtcNow;
                        }
                        else if (DateTime.UtcNow - lastGrowthUtc
                            >= TimeSpan.FromSeconds(15))
                        {
                            await ReportNetworkStreamCopyFailureAsync(
                                recorder,
                                recordingStartTimestamp,
                                "network-stream-copy-file-stalled");
                            return;
                        }
                    }
                    catch (IOException)
                    {
                    }
                }
            });
        }

        private async Task ReportNetworkStreamCopyFailureAsync(
            NetworkCameraStreamCopyRecorder recorder,
            long recordingStartTimestamp,
            string reason)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null)
                return;
            await dispatcher.InvokeAsync(() =>
            {
                if (_isDisposed
                    || !IsRecording
                    || !ReferenceEquals(_streamCopyRecorder, recorder)
                    || Volatile.Read(ref _recordingStartTimestamp)
                        != recordingStartTimestamp)
                {
                    return;
                }
                RuntimeLog.Warn(
                    "Recording",
                    $"Network stream copy interrupted: {reason}");
                _networkStreamCopyFailed = true;
                ShowToast(
                    AppLanguage.Get("原码流直传中断，正在结束录像"),
                    ToastSeverity.Error);
                _ = RestartCameraWithRecordingStopAsync(
                    "network-stream-copy-ended");
            });
        }

        private string BuildRecordingFramePipelineDiagnostic(TimeSpan frameProgressAge)
        {
            RecordingFramePipelineSnapshot pipeline = _recordingFramePipelineDiagnostics.Capture();
            int videoQueueCount = -1;
            int videoQueueCapacity = -1;
            int audioQueueCount = -1;
            int audioQueueCapacity = -1;
            try
            {
                videoQueueCount = _videoWriteQueue?.Count ?? -1;
                videoQueueCapacity = _videoWriteQueue?.BoundedCapacity ?? -1;
            }
            catch
            {
            }
            try
            {
                audioQueueCount = _audioWriteQueue?.Count ?? -1;
                audioQueueCapacity = _audioWriteQueue?.BoundedCapacity ?? -1;
            }
            catch
            {
            }

            double cameraFrameAge = _lastFrameTime == DateTime.MinValue
                ? -1
                : (DateTime.Now - _lastFrameTime).TotalSeconds;
            string videoTaskStatus = _videoTask?.Status.ToString() ?? "null";
            string writerTaskStatus = _writeTask?.Status.ToString() ?? "null";

            return $"{pipeline.ToLogText()}, lastProgressAge={frameProgressAge.TotalSeconds:F1}s, latestFrame={Volatile.Read(ref _latestFrameSequence)}, cameraFrameAge={cameraFrameAge:F1}s, sourceFps={Volatile.Read(ref _cameraSourceFpsEstimate):F1}, frameSize={_actualCameraWidth}x{_actualCameraHeight}, encoder={_currentVideoEncoder}, videoTask={videoTaskStatus}, writerTask={writerTaskStatus}, videoQueue={videoQueueCount}/{videoQueueCapacity}, audioQueue={audioQueueCount}/{audioQueueCapacity}";
        }

        private void MarkCurrentRecordingFailed(string stopReason, string errorDetail, string filePath, string videoCodec, string videoEncoder)
        {
            try
            {
                long recordId = _currentRecordId;
                if (recordId <= 0) return;

                long fileSize = 0;
                try { fileSize = File.Exists(filePath) ? new FileInfo(filePath).Length : 0; } catch { }

                double duration = _recordStartTime == DateTime.MinValue
                    ? 0
                    : Math.Max(0, (DateTime.Now - _recordStartTime).TotalSeconds);

                _db?.UpdateVideoRecordOnStop(recordId, DateTime.Now, duration, fileSize, stopReason, videoCodec, videoEncoder);
                _scanAudit?.RecordRecordingFailed(recordId, stopReason, errorDetail);
                RuntimeLog.Warn("Recording", $"Marked record failed id={recordId}, reason={stopReason}, size={fileSize}, duration={duration:F1}, error={errorDetail}");
            }
            catch (Exception ex)
            {
                RuntimeLog.Error("Recording", "Failed to mark recording failure in database", ex);
            }
        }

        private static bool IsManualStopReason(string? reason) =>
            reason?.Contains("手动", StringComparison.Ordinal) == true;

        private void UpdatePreRecordBuffer(Mat frame)
        {
            if (!Config.EnableEventRecordingBuffer || frame == null || frame.IsDisposed || frame.Empty())
                return;
            long maxBytes = GetPreRecordBufferMaxBytes();
            if (maxBytes <= 0)
                return;
            try
            {
                PreRecordAddResult added;
                // 这一帧到底贴没贴上副画面：接了的每一路都得有一帧可用才贴得上。
                bool overlayMissing = HasConfiguredOverlayChannels && !AllConfiguredOverlayChannelsHaveFrame;
                lock (_eventBufferLock)
                {
                    // 预录帧进缓存前先把副画面贴进去：副画面跟着这一帧的采集时刻走，
                    // 回灌时再贴只能拿到"回灌那一刻"的叠加帧，预录段里副画面就会一卡一卡。
                    added = _preRecordRing.Add(
                        frame,
                        DateTime.Now,
                        maxBytes,
                        // 预录帧与实时帧同源：放大特写淡出画中画时，进缓存的这一帧也要同一个淡出系数，
                        // 否则回灌进录像的预录段会突然冒出一块亮着的小窗。
                        storedFrame => ComposeOverlayChannels(storedFrame, _overlayZoomFadePercent));
                    if (added.ResetAfterSizeChange)
                    {
                        _preRecordRollingTransitionPending = false;
                        _preRecordProgressStartTicks = Stopwatch.GetTimestamp();
                    }
                    else if (_preRecordProgressStartTicks <= 0)
                        _preRecordProgressStartTicks = Stopwatch.GetTimestamp();
                }

                if (added.ResetAfterSizeChange)
                {
                    RuntimeLog.Info(
                        "Recording",
                        $"Pre-record buffer reset after frame size change {added.PreviousWidth}x{added.PreviousHeight}->{frame.Cols}x{frame.Rows}");
                }

                PublishPreRecordBufferStatus();
                TrackPreRecordCaptureStats(overlayMissing);
            }
            catch (Exception ex)
            {
                RuntimeLog.Warn("Recording", $"Pre-record frame capture skipped: {ex.Message}");
            }
        }

        /// <summary>
        /// 预录采集诊断：每 10 秒落一条"收了多少帧、平均 fps、最大间隔、其中多少帧没贴上副画面"。
        /// 预录段看着卡的时候，这条能直接分清是采集端没给够帧，还是合成端没贴上。
        /// </summary>
        private void TrackPreRecordCaptureStats(bool overlayMissing)
        {
            long now = Stopwatch.GetTimestamp();
            if (_preRecordStatsLastFrameTicks > 0)
            {
                double gapMs = (now - _preRecordStatsLastFrameTicks) * 1000.0 / Stopwatch.Frequency;
                if (gapMs > _preRecordStatsMaxGapMs)
                    _preRecordStatsMaxGapMs = gapMs;
            }

            _preRecordStatsLastFrameTicks = now;
            if (_preRecordStatsWindowStartTicks == 0)
                _preRecordStatsWindowStartTicks = now;
            _preRecordStatsFrames++;
            if (overlayMissing)
                _preRecordStatsMissingOverlayFrames++;

            double windowSeconds = (now - _preRecordStatsWindowStartTicks) / (double)Stopwatch.Frequency;
            if (windowSeconds < 10)
                return;

            double averageFps = _preRecordStatsFrames / windowSeconds;
            int expectedFps = GetEffectiveRecordingFps();
            bool abnormal = (expectedFps > 0 && averageFps < expectedFps * 0.8)
                || _preRecordStatsMaxGapMs > 150
                || _preRecordStatsMissingOverlayFrames > 0;

            // 正常时每 60 秒汇总一条（不刷屏），采集掉帧/有空档/没贴上副画面立刻落一条。
            if (!abnormal && ++_preRecordStatsQuietWindows < 6)
            {
                _preRecordStatsWindowStartTicks = now;
                _preRecordStatsFrames = 0;
                _preRecordStatsMissingOverlayFrames = 0;
                _preRecordStatsMaxGapMs = 0;
                return;
            }

            RuntimeLog.Info(
                "Recording",
                $"预录采集{(abnormal ? "异常" : "")}：{_preRecordStatsFrames} 帧 / {windowSeconds:F1} 秒"
                + $"（平均 {averageFps:F1} fps，期望 {expectedFps} fps，最大间隔 {_preRecordStatsMaxGapMs:F0} ms，"
                + $"其中没有副画面 {_preRecordStatsMissingOverlayFrames} 帧）");

            _preRecordStatsWindowStartTicks = now;
            _preRecordStatsFrames = 0;
            _preRecordStatsMissingOverlayFrames = 0;
            _preRecordStatsMaxGapMs = 0;
            _preRecordStatsQuietWindows = 0;
        }

        private void ResetPreRecordCaptureStatsWindow()
        {
            _preRecordStatsFrames = 0;
            _preRecordStatsMissingOverlayFrames = 0;
            _preRecordStatsQuietWindows = 0;
            _preRecordStatsWindowStartTicks = 0;
            _preRecordStatsLastFrameTicks = 0;
            _preRecordStatsMaxGapMs = 0;
        }

        /// <summary>
        /// 把预录帧逐帧贴副画面、画水印、送进录像队列。
        ///
        /// 调用方用 Task.Run 把它放到线程池上跑：这一步要等编码器把整批预录帧写出去
        /// （5 秒预录实测 1 秒上下），占着 UI 线程就是"点了开始录制之后界面僵一秒、预览也不刷新"。
        /// 帧顺序由调用方挂的"正在回灌"牌子保证：这段时间实时帧不会插到预录帧前面。
        /// </summary>
        private void FlushPreRecordFrames(List<Mat>? preRecordFrames, List<DateTime>? preRecordTimestamps)
        {
            if (preRecordFrames is null || preRecordFrames.Count == 0)
                return;

            long flushStartTicks = Stopwatch.GetTimestamp();
            int missingOverlayFrames = _preRecordStatsMissingOverlayFrames;
            int preRecordDropped = 0;
            string? preRecordDropReason = null;
            for (int preFrameIndex = 0; preFrameIndex < preRecordFrames.Count; preFrameIndex++)
            {
                Mat preFrame = preRecordFrames[preFrameIndex];
                try
                {
                    // 预录帧在采集层就已经按配置角度旋转过，进缓存时也贴好了那一刻的副画面，
                    // 这里只补水印 —— 水印永远在最上层，且用的是这一帧的采集时刻。
                    if (Config.EnableWatermark)
                    {
                        _recordingFramePipelineDiagnostics.Enter(
                            RecordingFramePipelineStage.PreRecordWatermark,
                            preFrameIndex);
                        // 预录帧按采集时刻绘制水印，不能使用注入时刻，否则整段预录画面的时间/动态水印会静止。
                        DateTime watermarkTime = DateTime.Now;
                        // 时间戳与帧一一对应，由快照阶段保存到并行列表。
                        if (preRecordTimestamps != null && preFrameIndex < preRecordTimestamps.Count)
                            watermarkTime = preRecordTimestamps[preFrameIndex];
                        ApplyWatermarkToFrame(preFrame, watermarkTime, _recordingOrderId, Array.Empty<string>());
                    }
                    _recordingFramePipelineDiagnostics.Enter(
                        RecordingFramePipelineStage.PreRecordEnqueue,
                        preFrameIndex);
                    if (!TryEnqueueFrameForRecording(preFrame))
                    {
                        preRecordDropped++;
                        preRecordDropReason ??= "队列已满";
                        preFrame.Dispose();
                    }
                }
                catch (Exception ex)
                {
                    // 静默丢弃会让"预录开头几秒消失"变成无据可查，这里至少要留一条线索。
                    preRecordDropped++;
                    preRecordDropReason ??= ex.Message;
                    preFrame.Dispose();
                }
            }

            if (preRecordDropped > 0)
            {
                RuntimeLog.Warn(
                    "Recording",
                    $"Pre-record frames dropped count={preRecordDropped}/{preRecordFrames.Count}, reason={preRecordDropReason}");
            }
            double flushMs = (Stopwatch.GetTimestamp() - flushStartTicks) * 1000.0 / Stopwatch.Frequency;
            RuntimeLog.Info(
                "Recording",
                $"Pre-record frames queued count={preRecordFrames.Count}, elapsed={flushMs:F0}ms,"
                + $" withoutOverlay={missingOverlayFrames}");
            _preRecordStatsMissingOverlayFrames = 0;
        }

        private List<Mat> SnapshotPreRecordFrames(DateTime eventTime, out DateTime? firstTimestamp, out List<DateTime> timestamps)
        {
            firstTimestamp = null;
            timestamps = new List<DateTime>();
            var result = new List<Mat>();
            long snapshotBytes = 0;
            if (!Config.EnableEventRecordingBuffer || Config.PreRecordBufferMB <= 0)
                return result;
            lock (_eventBufferLock)
            {
                // 转移事件前帧的所有权，避免为 1GB 原始帧缓冲再复制一份造成瞬时内存峰值。
                // 事件后新帧会继续进入环形缓冲，下一次扫码仍可获得最新预录窗口。
                snapshotBytes = _preRecordRing.TakeUntil(eventTime, result, timestamps, out firstTimestamp);
                if (result.Count > 0)
                {
                    RuntimeLog.Info(
                        "Recording",
                        $"Pre-record snapshot frames={result.Count}, bytes={snapshotBytes}, coverageSeconds={(firstTimestamp.HasValue ? (eventTime - firstTimestamp.Value).TotalSeconds : 0):F2}, dropped={_preRecordRing.DroppedFrames}");
                    _preRecordRing.ResetDropCounters();
                    _preRecordRollingTransitionPending = false;
                }
            }
            if (result.Count > 0)
                PublishPreRecordBufferStatus(force: true);
            return result;
        }

        private void ClearPreRecordBuffer()
        {
            lock (_eventBufferLock)
            {
                _preRecordRing.Clear();
                _preRecordRollingTransitionPending = false;
                _preRecordProgressStartTicks = 0;
                // 缓冲重新攒，诊断计数也跟着归零，后面的日志才对得上这段缓冲。
                ResetPreRecordCaptureStatsWindow();
            }
            Application.Current?.Dispatcher?.BeginInvoke(new Action(() =>
            {
                PreRecordBufferProgress = 0;
                PreRecordBufferFrameCount = 0;
                IsPreRecordBufferFull = false;
                IsPreRecordBufferRolling = false;
            }), System.Windows.Threading.DispatcherPriority.DataBind);
            PublishPreRecordBufferStatus(force: true);
        }

        private void RefreshPreRecordBufferCapacityAfterConfigChange()
        {
            long maxBytes = GetPreRecordBufferMaxBytes();
            int removedFrames = 0;
            int capacityFrames;
            lock (_eventBufferLock)
            {
                _preRecordRing.RefreshCapacity(maxBytes, CalculatePreRecordBufferCapacityFrames());
                _preRecordRollingTransitionPending = false;
                removedFrames = _preRecordRing.TrimTo(maxBytes);
                capacityFrames = _preRecordRing.DisplayCapacityFrames;
            }
            RuntimeLog.Info(
                "Recording",
                $"Pre-record capacity refreshed after config change capacityFrames={capacityFrames}, removedFrames={removedFrames}, maxBytes={maxBytes}");
            PublishPreRecordBufferStatus(force: true);
        }

        private void PublishPreRecordBufferStatus(bool force = false)
        {
            long version = force
                ? Interlocked.Increment(ref _preRecordUiPublishVersion)
                : Volatile.Read(ref _preRecordUiPublishVersion);
            if (!force
                && Stopwatch.GetElapsedTime(Volatile.Read(ref _lastPreRecordUiPublishTicks)).TotalMilliseconds < 250)
                return;
            long now = Stopwatch.GetTimestamp();
            if (force)
                Interlocked.Exchange(ref _lastPreRecordUiPublishTicks, now);
            else
            {
                long last = Volatile.Read(ref _lastPreRecordUiPublishTicks);
                if (Interlocked.CompareExchange(ref _lastPreRecordUiPublishTicks, now, last) != last)
                    return;
            }
            if (force)
                Interlocked.Exchange(ref _preRecordUiPublishQueued, 0);
            if (Interlocked.Exchange(ref _preRecordUiPublishQueued, 1) != 0)
                return;

            int frameCount;
            long bytes;
            lock (_eventBufferLock)
            {
                frameCount = _preRecordRing.Count;
                bytes = _preRecordRing.Bytes;
                if (_preRecordRing.DisplayCapacityFrames <= 0)
                    _preRecordRing.DisplayCapacityFrames = CalculatePreRecordBufferCapacityFrames();
                if (frameCount > _preRecordRing.DisplayCapacityFrames)
                    _preRecordRing.DisplayCapacityFrames = frameCount;
            }
            int capacity = _preRecordRing.DisplayCapacityFrames;
            long maxBytes = GetPreRecordBufferMaxBytes();
            bool enabled = Config?.EnableEventRecordingBuffer == true && maxBytes > 0;
            bool full = enabled && _preRecordRing.HasWrapped;
            int rollingThresholdFrames = capacity > 0
                ? Math.Max(1, (int)Math.Ceiling(capacity * 0.6))
                : 0;
            bool thresholdReached = enabled && rollingThresholdFrames > 0 && frameCount >= rollingThresholdFrames;
            bool rolling = enabled && (full || _preRecordRollingTransitionPending);
            if (thresholdReached && !rolling && !full)
                _preRecordRollingTransitionPending = true;
            int configuredFps = Config?.Fps ?? 0;
            if (configuredFps <= 0)
                configuredFps = _actualCameraFps;
            double progress = enabled && rollingThresholdFrames > 0
                ? Math.Clamp(frameCount * 100d / rollingThresholdFrames, 0, 100)
                : 0;
            double bufferedSeconds = enabled
                ? CalculatePreRecordBufferedSeconds(frameCount, configuredFps)
                : 0;
            bool capturing = enabled && ShouldCaptureEventRecordingBufferFrame();
            string status = !enabled
                ? AppLanguage.Get("Main.PreRecord.Disabled")
                : capturing
                    ? AppLanguage.Format("Main.PreRecord.Status", bufferedSeconds)
                    : AppLanguage.Get("Main.PreRecord.Waiting");
            string frameSummary = enabled
                ? AppLanguage.Format("Main.PreRecord.FrameSummary", frameCount, capacity)
                : AppLanguage.Format("Main.PreRecord.FrameSummary", 0, 0);

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null)
            {
                Interlocked.Exchange(ref _preRecordUiPublishQueued, 0);
                return;
            }
            dispatcher.BeginInvoke(() =>
            {
                try
                {
                    if (_isDisposed || version != Volatile.Read(ref _preRecordUiPublishVersion)) return;
                    PreRecordBufferFrameCount = frameCount;
                    PreRecordBufferCapacityFrames = capacity;
                    PreRecordBufferProgress = progress;
                    IsPreRecordBufferFull = full;
                    IsPreRecordBufferRolling = rolling;
                    PreRecordBufferStatusText = status;
                    PreRecordBufferFrameSummaryText = frameSummary;
                }
                finally
                {
                    Interlocked.Exchange(ref _preRecordUiPublishQueued, 0);
                }
            });
        }

        private int CalculatePreRecordBufferCapacityFrames()
        {
            long maxBytes = GetPreRecordBufferMaxBytes();
            int width = _actualCameraWidth > 0 ? _actualCameraWidth : Config.FrameWidth;
            int height = _actualCameraHeight > 0 ? _actualCameraHeight : Config.FrameHeight;
            long bytesPerFrame = (long)Math.Max(1, width) * Math.Max(1, height) * 3;
            return maxBytes <= 0 ? 0 : Math.Max(1, (int)Math.Min(int.MaxValue, maxBytes / bytesPerFrame));
        }

        internal static double CalculatePreRecordBufferedSeconds(int frameCount, int configuredFps)
        {
            if (frameCount <= 0 || configuredFps <= 0)
                return 0;
            return frameCount / (double)configuredFps;
        }

        private void ClearPendingEventRecordingFrames()
        {
            List<Mat>? pending = _pendingPreRecordFrames;
            _pendingPreRecordFrames = null;
            _pendingPreRecordTimestamps = null;
            _pendingPreRecordStartTime = null;
            if (pending == null) return;
            foreach (Mat frame in pending)
            {
                try { frame.Dispose(); } catch { }
            }
        }

        private long GetPreRecordBufferMaxBytes()
        {
            return CalculatePreRecordBufferMaxBytes(
                Config.PreRecordBufferMB,
                PreRecordBufferPolicy.GetPhysicalMemoryBytes());
        }

        internal static long CalculatePreRecordBufferMaxBytes(int configuredMb, ulong physicalMemoryBytes)
        {
            int maximumMb = PreRecordBufferPolicy.GetRamMaximumMb(physicalMemoryBytes);
            long configuredBytes = (long)Math.Clamp(configuredMb, 0, maximumMb) * 1024L * 1024L;
            return Math.Clamp(configuredBytes, 0, PreRecordBufferHardMaxBytes);
        }

        private double EstimatePreRecordSeconds()
        {
            double width = _actualCameraWidth > 0 ? _actualCameraWidth : Config.FrameWidth;
            double height = _actualCameraHeight > 0 ? _actualCameraHeight : Config.FrameHeight;
            double fps = GetEffectiveRecordingFps();
            if (width <= 0 || height <= 0 || fps <= 0)
                return 0;
            return GetPreRecordBufferMaxBytes() / (width * height * 3d * fps);
        }

    }
}
