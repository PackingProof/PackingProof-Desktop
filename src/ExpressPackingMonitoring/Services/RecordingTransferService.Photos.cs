using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using ExpressPackingMonitoring.Config;
using ExpressPackingMonitoring.Data;
using ExpressPackingMonitoring.Localization;
using ExpressPackingMonitoring.Logging;

namespace ExpressPackingMonitoring.Services;

internal sealed partial class RecordingTransferService
{
    private int EnqueueCompletedPhotos(AppConfig config)
    {
        if (!CanEnqueuePhotos(config))
            return 0;

        lock (_enqueueScanLock)
        {
            int added = 0;
            long afterId = _photoEnqueueScanAfterId;
            bool scanComplete = false;
            for (int batchIndex = 0;
                 batchIndex < MaxEnqueueBatchesPerPass;
                 batchIndex++)
            {
                IReadOnlyList<PhotoRecord> batch =
                    _photoStore!.QueryPendingTransferBatch(
                        afterId,
                        EnqueueBatchSize);
                if (batch.Count == 0)
                {
                    scanComplete = true;
                    break;
                }
                added += EnqueuePhotoBatch(config, batch);
                afterId = batch[^1].Id;
                _photoEnqueueScanAfterId = afterId;
                if (batch.Count < EnqueueBatchSize)
                {
                    scanComplete = true;
                    break;
                }
            }

            if (!scanComplete)
                RequestCompletedPhotosScan();
            SignalQueuedPhotos(added);
            return added;
        }
    }

    private int EnqueueCompletedPhotosForRecording(
        AppConfig config,
        long recordingRecordId)
    {
        if (recordingRecordId <= 0 || !CanEnqueuePhotos(config))
            return 0;

        lock (_enqueueScanLock)
        {
            int added = 0;
            long afterId = 0;
            for (int batchIndex = 0;
                 batchIndex < MaxEnqueueBatchesPerPass;
                 batchIndex++)
            {
                IReadOnlyList<PhotoRecord> batch =
                    _photoStore!.QueryPendingTransferBatch(
                        afterId,
                        limit: 500,
                        recordingRecordId: recordingRecordId);
                if (batch.Count == 0)
                    break;
                added += EnqueuePhotoBatch(config, batch);
                afterId = batch[^1].Id;
                if (batch.Count < 500)
                    break;
            }
            SignalQueuedPhotos(added);
            return added;
        }
    }

    private bool CanEnqueuePhotos(AppConfig config) =>
        _photoStore != null
        && CanTransferToConfiguredHost(config)
        && _uploadPhotosSupport.TryGetValue(
            config.LastKnownHostNodeId,
            out bool supported)
        && supported;

    private int EnqueuePhotoBatch(
        AppConfig config,
        IReadOnlyList<PhotoRecord> batch)
    {
        int added = 0;
        foreach (PhotoRecord photo in batch)
        {
            if (!File.Exists(photo.FilePath)
                || !string.Equals(
                    Path.GetExtension(photo.FilePath),
                    ".jpg",
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string sourceSessionId =
                photo.SourceSessionId?.Trim() ?? "";
            if (sourceSessionId.Length == 0)
                sourceSessionId = $"photo:{photo.Id}";
            string metadata = JsonSerializer.Serialize(new
            {
                trackingNumber = photo.TrackingNumber,
                photo.Mode,
                photo.CreatedAt,
                photo.Width,
                photo.Height,
                photo.RecordingRecordId
            });
            if (_store.EnqueueTransfer(
                    new TransferQueueItem(
                        TransferKinds.Photo,
                        photo.Id,
                        photo.FilePath,
                        "image/jpeg",
                        sourceSessionId,
                        config.LastKnownHostNodeId,
                        config.LastKnownHostAddress,
                        metadata,
                        photo.CreatedAt.LocalDateTime),
                    DateTime.UtcNow))
            {
                added++;
            }
        }
        return added;
    }

    private void SignalQueuedPhotos(int added)
    {
        if (added <= 0)
            return;

        RuntimeLog.Info(
            "RecordingTransfer",
            $"Queued photos count={added}");
        Signal();
    }

    internal void RequestCompletedPhotosScan()
    {
        Interlocked.Exchange(ref _completedPhotoScanRequested, 1);
        Signal();
    }

    private async Task ProcessPhotoTaskAsync(
        RecordingTransferTask task,
        CancellationToken cancellationToken)
    {
        DateTime now = DateTime.UtcNow;
        try
        {
            AppConfig config = _configProvider();
            if (IsRecordingUploadPaused(config))
                return;
            ValidateTaskTarget(task, config);
            PhotoRecord? photo = _photoStore?.Get(
                task.LocalPhotoRecordId);
            if (photo == null || photo.IsDeleted)
            {
                AbandonTask(
                    task,
                    photo == null
                        ? "本地照片记录不存在，已停止上传"
                        : "本地照片已删除，已停止上传",
                    now);
                return;
            }
            if (!File.Exists(photo.FilePath))
            {
                AbandonTask(
                    task,
                    "本地照片文件不存在，已停止上传",
                    now);
                return;
            }
            if (!string.Equals(
                    Path.GetExtension(photo.FilePath),
                    ".jpg",
                    StringComparison.OrdinalIgnoreCase))
            {
                AbandonTask(
                    task,
                    "当前照片备份只支持 JPEG",
                    now);
                return;
            }

            PackingProofNodeInfo? node = await ResolveTaskHostAsync(
                    task,
                    config,
                    cancellationToken)
                .ConfigureAwait(false);
            if (node == null)
                throw new HttpRequestException("备份主机离线");
            if (!string.Equals(
                    node.NodeId,
                    task.TargetNodeId,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("备份主机身份已变化");
            }
            if (!node.Capabilities.Contains(
                    PackingProofCapabilities.MobileBackup,
                    StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "目标主机不支持设备备份");
            }
            if (!BackupCompatibilityPolicy.HasCompatibleHostProtocol(
                    node.BackupCompatibility)
                || (BackupCompatibilityPolicy
                        .EnforceWorkstationMinimumVersion
                    && !BackupCompatibilityPolicy.IsCompatibleHost(
                        node.BackupCompatibility)))
            {
                throw new RecordingTransferHostException(
                    "backup_host_upgrade_required",
                    "备份主机版本过低，请先在主机上更新后继续备份",
                    HttpStatusCode.UpgradeRequired);
            }
            if (!BackupCompatibilityPolicy.IsCompatibleWorkstationHost(
                    node.BackupCompatibility,
                    AppVersion.Current))
            {
                throw new RecordingTransferHostException(
                    "backup_client_upgrade_required",
                    "当前电脑版本过低，请更新后再备份",
                    HttpStatusCode.UpgradeRequired);
            }
            if (!await SupportsUploadPhotosAsync(
                    config,
                    task.TargetAddress,
                    task.TargetNodeId,
                    cancellationToken)
                .ConfigureAwait(false))
            {
                throw new RecordingTransferHostException(
                    "backup_host_upgrade_required",
                    "备份主机版本过低，暂不支持照片备份",
                    HttpStatusCode.UpgradeRequired);
            }
            if (IsRecordingUploadPaused(config))
                return;
            MarkHostOnline();

            string filePath = photo.FilePath;
            string sha256 = task.FileSha256;
            if (sha256.Length != 64)
            {
                sha256 = await ComputeFileSha256Async(
                        filePath,
                        cancellationToken)
                    .ConfigureAwait(false);
                _store.SetHash(task.Id, sha256, DateTime.UtcNow);
            }
            long totalBytes = new FileInfo(filePath).Length;
            MobileBackupCreateResponse create =
                await CreateOrResumeAsync(
                        task,
                        config,
                        sha256,
                        totalBytes,
                        cancellationToken)
                    .ConfigureAwait(false);
            if (create.Offset < 0 || create.Offset > totalBytes)
                throw new InvalidDataException("主机返回的断点位置无效");
            if (IsRecordingUploadPaused(config))
            {
                DeferTaskForUserPause(task, create.Offset, totalBytes);
                return;
            }

            _store.MarkUploading(task.Id, create.Offset, DateTime.UtcNow);
            ProgressChanged?.Invoke(new RecordingTransferProgress(
                task.Id,
                create.Offset,
                totalBytes,
                RecordingTransferStates.Uploading));
            if (!create.FileReady && create.Offset < totalBytes)
            {
                ChunkUploadResult chunkResult =
                    await UploadChunksAsync(
                            task,
                            config,
                            filePath,
                            sha256,
                            create.UploadId,
                            create.Offset,
                            create.ChunkSize,
                            totalBytes,
                            cancellationToken)
                        .ConfigureAwait(false);
                if (!chunkResult.Completed)
                {
                    DeferTaskForUserPause(
                        task,
                        chunkResult.Offset,
                        totalBytes);
                    return;
                }
            }

            MobileBackupCompleteResponse completed =
                await CompletePhotoAsync(
                        task,
                        config,
                        photo,
                        sha256,
                        create.UploadId,
                        cancellationToken)
                    .ConfigureAwait(false);
            if (!string.Equals(
                    completed.Status,
                    "verified",
                    StringComparison.OrdinalIgnoreCase)
                || !string.Equals(
                    completed.FileSha256,
                    sha256,
                    StringComparison.OrdinalIgnoreCase)
                || completed.RecordId <= 0)
            {
                throw new InvalidDataException(
                    "主机未明确确认照片已经校验并入库");
            }
            int verificationVersion = ValidateVerifiedReceipt(
                completed,
                config,
                task,
                sha256,
                totalBytes);
            _store.MarkUploaded(
                task.Id,
                completed.RecordId,
                verificationVersion,
                completed.ReceiptSignature,
                DateTime.UtcNow);
            ProgressChanged?.Invoke(new RecordingTransferProgress(
                task.Id,
                totalBytes,
                totalBytes,
                RecordingTransferStates.Uploaded));
            RuntimeLog.Info(
                "RecordingTransfer",
                $"Photo upload verified localPhoto={photo.Id}, remotePhoto={completed.RecordId}");
        }
        catch (OperationCanceledException) when (
            cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            HandleTaskFailure(task, ex, now);
        }
    }

    private async Task<MobileBackupCompleteResponse> CompletePhotoAsync(
        RecordingTransferTask task,
        AppConfig config,
        PhotoRecord photo,
        string sha256,
        string uploadId,
        CancellationToken cancellationToken)
    {
        string recordingSessionId = "";
        if (photo.RecordingRecordId > 0)
        {
            VideoRecord? recording = _database.GetVideoById(
                photo.RecordingRecordId);
            if (recording != null && !recording.IsDeleted)
                recordingSessionId = ResolveSessionId(config, recording);
        }
        using var request = CreateJsonRequest(
            HttpMethod.Post,
            $"{BaseUrl(task.TargetAddress)}/api/mobile-backup/uploads/{Uri.EscapeDataString(uploadId)}/complete",
            new MobileBackupCompleteRequest
            {
                FileSha256 = sha256,
                SourceDeviceId = config.NodeId,
                SourceDeviceName = config.NodeName,
                SourceDeviceKind = "pc",
                MediaKind = RecordingTransferMediaKinds.Photo,
                Photo = new MobileBackupPhotoRequest
                {
                    Id = task.SourceSessionId,
                    TrackingNumber = photo.TrackingNumber ?? "",
                    CreatedAt = photo.CreatedAt,
                    Mode = photo.Mode ?? "",
                    Width = photo.Width,
                    Height = photo.Height,
                    RecordingSessionId = recordingSessionId
                },
                Sessions = []
            },
            config);
        return await SendAsync<MobileBackupCompleteResponse>(
                request,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<bool> SupportsUploadPhotosAsync(
        AppConfig config,
        string targetAddress,
        string targetNodeId,
        CancellationToken cancellationToken)
    {
        string normalizedNodeId = targetNodeId?.Trim() ?? "";
        if (_uploadPhotosSupport.TryGetValue(
                normalizedNodeId,
                out bool cached))
        {
            return cached;
        }
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"{BaseUrl(targetAddress)}/api/mobile-backup/capabilities");
        AddAuthenticationHeaders(request, config, []);
        MobileBackupCapabilitiesResponse response =
            await SendAsync<MobileBackupCapabilitiesResponse>(
                    request,
                    cancellationToken)
                .ConfigureAwait(false);
        bool supported = response.Features?.UploadPhotos == true;
        _uploadPhotosSupport[normalizedNodeId] = supported;
        if (response.Features?.UploadVideoCodec is bool uploadVideoCodec)
        {
            _uploadVideoCodecSupport[normalizedNodeId] =
                uploadVideoCodec;
        }
        return supported;
    }
}
