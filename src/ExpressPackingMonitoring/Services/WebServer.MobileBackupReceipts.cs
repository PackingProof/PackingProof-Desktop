#nullable disable
using ExpressPackingMonitoring.Data;
using ExpressPackingMonitoring.UpdateCore;
using System.IO;
using System.Net;

namespace ExpressPackingMonitoring.Services
{
    public sealed partial class WebServer
    {
        private void HandleCompleteMobileBackupUpload(HttpListenerContext ctx, string uploadId)
        {
            try
            {
                MobileBackupCompleteRequest request = ReadJsonBody<MobileBackupCompleteRequest>(ctx);
                if (!_authenticatedDeviceIds.TryGetValue(ctx, out string authenticatedDeviceId))
                {
                    SendJson(ctx, 403, new { errorCode = "device_identity_required", error = "设备身份验证失败，请重新连接" });
                    return;
                }
                request.SourceDeviceId = authenticatedDeviceId;
                // 记录里的来源名写主机分配的昵称，不照抄客户端自报的名字，
                // 否则同一台设备会在库里攒出好几个名字。
                request.SourceDeviceName = BackupUploadDeviceRegistration.RegisterAndResolveSourceName(
                    _mobileOrderReceivers,
                    _recordingComputerNicknames,
                    ctx.Request.RemoteEndPoint?.Address,
                    request.SourceDeviceId,
                    request.SourceDeviceName,
                    VideoSourceNameResolver.ReadDeviceKind(ctx.Request.Headers),
                    VideoSourceNameResolver.ReadDevicePlatform(ctx.Request.Headers));
                MobileBackupCompleteResult result = _mobileBackupService.Complete(uploadId, request);
                try
                {
                    MobileBackupCompleted?.Invoke(
                        request.SourceDeviceId?.Trim() ?? "",
                        request.SourceDeviceName?.Trim() ?? "");
                }
                catch { }
                int authVersion = 0;
                long verifiedAtUnixSeconds = 0;
                long fileSizeBytes = 0;
                string receiptSignature = "";
                string receiptSessionId = result.SourceSessionId;
                if (_authenticatedDeviceKeys.TryGetValue(ctx, out string deviceCredential))
                {
                    if (result.MediaKind == MobileBackupMediaKinds.Photo)
                    {
                        PhotoRecord photo = _photoStore?.Get(result.RecordId);
                        fileSizeBytes = photo?.FileSizeBytes ?? 0;
                        if (fileSizeBytes <= 0
                            && photo != null
                            && File.Exists(photo.FilePath))
                        {
                            fileSizeBytes = new FileInfo(photo.FilePath).Length;
                        }
                    }
                    else if (result.MediaKind == TransferKinds.Video)
                    {
                        VideoRecord verifiedRecord = _db.GetVideoById(result.RecordId);
                        fileSizeBytes = verifiedRecord?.FileSizeBytes ?? 0;
                        string resolvedVerifiedPath = verifiedRecord == null
                            ? ""
                            : PlaybackFileResolver.ResolvePlaybackPath(verifiedRecord);
                        if (fileSizeBytes <= 0
                            && !string.IsNullOrWhiteSpace(resolvedVerifiedPath))
                        {
                            fileSizeBytes = new FileInfo(resolvedVerifiedPath).Length;
                        }
                    }
                    else
                    {
                        TransferFileRecord file =
                            _transferFileStore?.Get(result.RecordId);
                        fileSizeBytes = file?.FileSizeBytes ?? 0;
                        if (fileSizeBytes <= 0
                            && file != null
                            && File.Exists(file.FilePath))
                        {
                            fileSizeBytes = new FileInfo(file.FilePath).Length;
                        }
                    }
                    verifiedAtUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    authVersion = BackupRequestAuthentication.CurrentVersion;
                    receiptSignature =
                        result.MediaKind == MobileBackupMediaKinds.Photo
                            ? BackupRequestAuthentication.CreatePhotoReceiptSignature(
                                deviceCredential,
                                _nodeId,
                                request.SourceDeviceId,
                                receiptSessionId,
                                result.FileSha256,
                                fileSizeBytes,
                                result.RecordId,
                                verifiedAtUnixSeconds)
                            : result.MediaKind == TransferKinds.Video
                                ? BackupRequestAuthentication.CreateReceiptSignature(
                                    deviceCredential,
                                    _nodeId,
                                    request.SourceDeviceId,
                                    receiptSessionId,
                                    result.FileSha256,
                                    fileSizeBytes,
                                    result.RecordId,
                                    verifiedAtUnixSeconds)
                                : BackupRequestAuthentication.CreateTransferReceiptSignature(
                                    deviceCredential,
                                    _nodeId,
                                    request.SourceDeviceId,
                                    receiptSessionId,
                                    result.MediaKind,
                                    result.FileSha256,
                                    fileSizeBytes,
                                    result.RecordId,
                                    verifiedAtUnixSeconds);
                }
                SendJson(ctx, 200, new
                {
                    status = result.Status,
                    mediaKind = result.MediaKind,
                    fileSha256 = result.FileSha256,
                    recordId = result.RecordId,
                    alreadyCompleted = result.AlreadyCompleted,
                    authVersion,
                    hostNodeId = authVersion > 0 ? _nodeId : null,
                    sourceDeviceId = authVersion > 0 ? request.SourceDeviceId : null,
                    sourceSessionId = authVersion > 0 ? receiptSessionId : null,
                    fileSizeBytes,
                    verifiedAtUnixSeconds,
                    receiptSignature = authVersion > 0 ? receiptSignature : null,
                    message = "电脑校验完成，备份成功"
                });
                // 收到备份后顺手刷新设备对照表：录像目录按设备号命名，用户靠它把目录对上昵称。
                RefreshRecordingDeviceIndex();
            }
            catch (Exception ex)
            {
                SendMobileBackupError(ctx, ex);
            }
        }

        private void HandleMobileBackupAttestation(HttpListenerContext ctx, long recordId)
        {
            if (!_authenticatedDeviceKeys.TryGetValue(ctx, out string deviceCredential))
            {
                SendJson(ctx, 403, new { errorCode = "signed_auth_required", error = "需要重新扫码以启用安全清理" });
                return;
            }
            VideoRecord record = _db.GetVideoById(recordId);
            string sourceDeviceId = ctx.Request.Headers["X-EPM-Device-Id"]?.Trim() ?? "";
            string resolvedAttestationPath = record == null
                ? ""
                : PlaybackFileResolver.ResolvePlaybackPath(record);
            if (record == null || record.IsDeleted || string.IsNullOrWhiteSpace(resolvedAttestationPath)
                || !string.Equals(record.SourceDeviceId, sourceDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                SendJson(ctx, 404, new { errorCode = "verified_record_missing", error = "备份主机未找到完整录像" });
                return;
            }
            long fileSizeBytes = new FileInfo(resolvedAttestationPath).Length;
            if (fileSizeBytes <= 0 || string.IsNullOrWhiteSpace(record.ContentSha256))
            {
                SendJson(ctx, 409, new { errorCode = "verified_record_invalid", error = "备份主机录像尚未完成校验" });
                return;
            }
            long verifiedAtUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string receiptSignature = BackupRequestAuthentication.CreateReceiptSignature(
                deviceCredential,
                _nodeId,
                sourceDeviceId,
                record.SourceSessionId,
                record.ContentSha256,
                fileSizeBytes,
                record.Id,
                verifiedAtUnixSeconds);
            SendJson(ctx, 200, new
            {
                status = "verified",
                fileSha256 = record.ContentSha256,
                recordId = record.Id,
                authVersion = BackupRequestAuthentication.CurrentVersion,
                hostNodeId = _nodeId,
                sourceDeviceId,
                sourceSessionId = record.SourceSessionId,
                fileSizeBytes,
                verifiedAtUnixSeconds,
                receiptSignature
            });
        }
    }
}
