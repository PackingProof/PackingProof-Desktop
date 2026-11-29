using System.IO;
using System.Net;
using System.Net.Http;
using ExpressPackingMonitoring.Config;
using ExpressPackingMonitoring.Data;
using ExpressPackingMonitoring.Localization;
using ExpressPackingMonitoring.Logging;

namespace ExpressPackingMonitoring.Services;

internal sealed partial class RecordingTransferService
{
    private async Task ProcessFileTaskAsync(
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
            string filePath = task.LocalFilePath;
            if (string.IsNullOrWhiteSpace(filePath)
                || !File.Exists(filePath))
            {
                AbandonTask(
                    task,
                    "本地文件不存在，已停止上传",
                    now);
                return;
            }
            if (string.IsNullOrWhiteSpace(task.ContentType))
            {
                AbandonTask(
                    task,
                    "文件缺少 Content-Type，已停止上传",
                    now);
                return;
            }

            PackingProofNodeInfo? node = await ResolveTaskHostAsync(
                    task,
                    config,
                    cancellationToken)
                .ConfigureAwait(false);
            if (node == null)
                throw new HttpRequestException("目标节点离线");
            if (!string.Equals(
                    node.NodeId,
                    task.TargetNodeId,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("目标节点身份已变化");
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
                    "目标节点版本过低，请先更新后继续传输",
                    HttpStatusCode.UpgradeRequired);
            }
            if (!await SupportsUploadFilesAsync(
                    config,
                    task.TargetAddress,
                    task.TargetNodeId,
                    cancellationToken)
                .ConfigureAwait(false))
            {
                throw new RecordingTransferHostException(
                    "backup_host_upgrade_required",
                    "目标节点版本过低，暂不支持通用文件传输",
                    HttpStatusCode.UpgradeRequired);
            }
            if (IsRecordingUploadPaused(config))
                return;
            MarkHostOnline();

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
                throw new InvalidDataException("目标节点返回的断点位置无效");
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
                await CompleteFileAsync(
                        task,
                        config,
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
                    "目标节点未明确确认文件已经校验并入库");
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
                $"Generic file transfer verified kind={task.TransferKind}, localRecord={task.LocalRecordId}, remoteRecord={completed.RecordId}");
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

    private async Task<MobileBackupCompleteResponse> CompleteFileAsync(
        RecordingTransferTask task,
        AppConfig config,
        string sha256,
        string uploadId,
        CancellationToken cancellationToken)
    {
        using var request = CreateJsonRequest(
            HttpMethod.Post,
            $"{BaseUrl(task.TargetAddress)}/api/mobile-backup/uploads/{Uri.EscapeDataString(uploadId)}/complete",
            new MobileBackupCompleteRequest
            {
                FileSha256 = sha256,
                SourceDeviceId = config.NodeId,
                SourceDeviceName = config.NodeName,
                SourceDeviceKind = "pc",
                MediaKind = task.TransferKind,
                File = new MobileBackupFileRequest
                {
                    Id = task.SourceSessionId,
                    FileName = Path.GetFileName(task.LocalFilePath),
                    CreatedAt = new DateTimeOffset(
                        DateTime.SpecifyKind(
                            task.ItemCreatedAt == default
                                ? task.CreatedAt
                                : task.ItemCreatedAt,
                            DateTimeKind.Utc)),
                    ContentType = task.ContentType,
                    MetadataJson = task.MetadataJson
                },
                Sessions = []
            },
            config);
        return await SendAsync<MobileBackupCompleteResponse>(
                request,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<bool> SupportsUploadFilesAsync(
        AppConfig config,
        string targetAddress,
        string targetNodeId,
        CancellationToken cancellationToken)
    {
        string normalizedNodeId = targetNodeId?.Trim() ?? "";
        if (_uploadFilesSupport.TryGetValue(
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
        bool supported = response.Features?.UploadFiles == true;
        _uploadFilesSupport[normalizedNodeId] = supported;
        _uploadPhotosSupport[normalizedNodeId] =
            response.Features?.UploadPhotos == true;
        _uploadVideoCodecSupport[normalizedNodeId] =
            response.Features?.UploadVideoCodec == true;
        return supported;
    }
}
