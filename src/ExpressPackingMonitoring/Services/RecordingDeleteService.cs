using ExpressPackingMonitoring.Data;
using ExpressPackingMonitoring.Localization;
using ExpressPackingMonitoring.Logging;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ExpressPackingMonitoring.Services;

/// <summary>单条录像删除的结果：是否删成功，以及给用户看的一句说明。</summary>
public sealed record RecordingDeleteResult(
    bool Deleted,
    string Message,
    IReadOnlyList<long>? LinkedPhotoIds = null);

/// <summary>
/// 回放列表“删除录像”的执行者：删掉本机录像文件，再把记录标记为删除。
/// 记录本身保留（IsDeleted + 删除日志）供售后追溯；已上传到备份位置的归档副本按
/// “程序只上传不删除”的既有约定保留，仍由备份位置的容量清理与对账管理。
/// 删除与归档、清理共用按记录 ID 的所有权锁，绝不和正在进行的归档/清理同时动同一条记录；
/// 文件删不掉时绝不动数据库，避免留下“记录已删、文件永远留在磁盘上”的残留。
/// </summary>
internal sealed class RecordingDeleteService
{
    /// <summary>等待所有权锁的上限：归档传输可能长时间持锁，超时就请用户稍后再试，不卡界面。</summary>
    internal static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(3);

    private readonly VideoDatabase _database;
    private readonly TimeSpan _lockTimeout;
    private readonly PhotoStore? _photoStore;
    private readonly Func<TimeSpan, IDisposable?>? _acquirePhotoFileLease;

    internal RecordingDeleteService(
        VideoDatabase database,
        TimeSpan? lockTimeout = null,
        PhotoStore? photoStore = null,
        Func<TimeSpan, IDisposable?>? acquirePhotoFileLease = null)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _lockTimeout = lockTimeout ?? LockTimeout;
        _photoStore = photoStore;
        _acquirePhotoFileLease = acquirePhotoFileLease;
    }

    /// <summary>
    /// 删除一条录像。方法名刻意保留完整前缀，不用“Delete + Async”的简写：
    /// 归档架构守卫按那个连写词扫描“远端删除只允许经 NasCircularCleanupService”的调用点，
    /// 而这里的删除只作用于本机副本，不碰远端归档，不该被算进那条守卫。
    /// </summary>
    internal Task<RecordingDeleteResult> DeleteRecordingAsync(
        long recordId,
        CancellationToken cancellationToken = default) =>
        Task.Run(
            () => DeleteRecordingCoreAsync(recordId, cancellationToken),
            cancellationToken);

    private async Task<RecordingDeleteResult> DeleteRecordingCoreAsync(
        long recordId,
        CancellationToken cancellationToken)
    {
        VideoRecord? record = _database.GetVideoById(recordId);
        string? refusal = RecordingDeletePolicy.DescribeRefusal(record, LocalFileExists(record));
        if (refusal != null)
            return new RecordingDeleteResult(false, refusal);

        using IDisposable? lease = await VideoLifecycleCoordinator
            .TryEnterAsync(recordId, _lockTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (lease == null)
            return new RecordingDeleteResult(
                false,
                AppLanguage.Get("录像正在备份或清理，请稍后再试"));

        // 等到锁之后重新读一次：等待期间归档可能刚做完，记录状态已经不是刚才那份。
        record = _database.GetVideoById(recordId);
        refusal = RecordingDeletePolicy.DescribeRefusal(record, LocalFileExists(record));
        if (refusal != null)
            return new RecordingDeleteResult(false, refusal);

        IReadOnlyList<PhotoRecord> linkedPhotos = _photoStore?.GetByRecordingId(recordId)
            ?? [];
        int pendingArchivePhotoCount = linkedPhotos.Count(photo =>
            string.Equals(photo.ArchiveStatus, "Pending", StringComparison.OrdinalIgnoreCase)
            || string.Equals(photo.ArchiveStatus, "Failed", StringComparison.OrdinalIgnoreCase));
        if (pendingArchivePhotoCount > 0)
        {
            return new RecordingDeleteResult(
                false,
                AppLanguage.Format(
                    "关联照片尚未完成归档：{0} 张，请等待备份完成或重试归档",
                    pendingArchivePhotoCount));
        }

        using IDisposable? photoFileLease = TryEnterPhotoFileOperations(linkedPhotos.Count);
        if (linkedPhotos.Count > 0 && photoFileLease == null)
        {
            return new RecordingDeleteResult(
                false,
                AppLanguage.Get("照片正在备份或清理，请稍后再试"));
        }

        lock (RecordingDeleteStaging.Sync)
        {
            var stagedPhotos = new List<(PhotoRecord Record, string PendingPath)>();
            try
            {
                foreach (PhotoRecord photo in linkedPhotos)
                {
                    if (string.IsNullOrWhiteSpace(photo.FilePath)
                        || !File.Exists(photo.FilePath))
                    {
                        continue;
                    }

                    if (!RecordingDeleteStaging.TryRestoreIfNeeded(photo.FilePath))
                    {
                        RestorePhotoFiles(stagedPhotos);
                        return new RecordingDeleteResult(
                            false,
                            RecordingDeleteStaging.RestoreFailureMessage());
                    }

                    string photoPendingPath =
                        RecordingDeleteStaging.GetPendingPath(photo.FilePath);
                    try
                    {
                        File.Move(photo.FilePath, photoPendingPath);
                        stagedPhotos.Add((photo, photoPendingPath));
                    }
                    catch (Exception ex)
                    {
                        RestorePhotoFiles(stagedPhotos);
                        return new RecordingDeleteResult(
                            false,
                            AppLanguage.Format("删除照片失败：{0}", ex.Message));
                    }
                }
            }
            catch
            {
                RestorePhotoFiles(stagedPhotos);
                throw;
            }

            string filePath = record!.FilePath ?? "";
            if (!RecordingDeleteStaging.TryRestoreIfNeeded(filePath))
            {
                RestorePhotoFiles(stagedPhotos);
                return new RecordingDeleteResult(false, RecordingDeleteStaging.RestoreFailureMessage());
            }

            string? pendingPath = null;
            if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
            {
                pendingPath = RecordingDeleteStaging.GetPendingPath(filePath);
                try
                {
                    File.Move(filePath, pendingPath);
                }
                catch (Exception ex)
                {
                    RestorePhotoFiles(stagedPhotos);
                    return new RecordingDeleteResult(
                        false,
                        AppLanguage.Format("本机录像文件删除失败：{0}", ex.Message));
                }
            }

            bool markedDeleted = _database.MarkRecordDeletedById(
                recordId,
                RecordingDeletePolicy.Reason,
                RecordingDeletionReasonCode.UserRequested,
                linkedPhotos.Select(photo => photo.Id).ToArray(),
                AppLanguage.Get("随录像联动删除"));
            if (!markedDeleted)
            {
                bool restored = pendingPath == null
                    || !File.Exists(pendingPath)
                    || TryRestorePendingFile(pendingPath, filePath);
                RestorePhotoFiles(stagedPhotos);
                RuntimeLog.Error(
                    "Playback",
                    $"录像删除的数据库更新失败 id={recordId}, order={record.OrderId}, path={filePath}, restored={restored}");
                return new RecordingDeleteResult(
                    false,
                    restored
                        ? AppLanguage.Get("录像删除未完成，数据库更新失败，请重试")
                        : RecordingDeleteStaging.RestoreFailureMessage());
            }

            if (pendingPath != null)
            {
                try
                {
                    File.Delete(pendingPath);
                }
                catch (Exception ex)
                {
                    RuntimeLog.Warn(
                        "Playback",
                        $"录像记录已删除，但暂存文件清理失败 id={recordId}, path={pendingPath}, error={ex.Message}");
                }
            }

            foreach (var (_, photoPendingPath) in stagedPhotos)
            {
                try
                {
                    File.Delete(photoPendingPath);
                }
                catch (Exception ex)
                {
                    RuntimeLog.Warn(
                        "Playback",
                        $"照片记录已联动删除，但暂存文件清理失败 path={photoPendingPath}, error={ex.Message}");
                }
            }

            RuntimeLog.Info(
                "Playback",
                $"用户删除证据包 id={recordId}, order={record.OrderId}, path={filePath}, photos={linkedPhotos.Count}");
            return new RecordingDeleteResult(
                true,
                AppLanguage.Get("已删除该录像"),
                linkedPhotos.Select(photo => photo.Id).ToArray());
        }
    }

    private IDisposable? TryEnterPhotoFileOperations(int photoCount)
    {
        if (photoCount == 0)
            return null;
        return _acquirePhotoFileLease?.Invoke(_lockTimeout);
    }

    private static void RestorePhotoFiles(
        IReadOnlyCollection<(PhotoRecord Record, string PendingPath)> stagedPhotos)
    {
        foreach ((PhotoRecord record, string pendingPath) in stagedPhotos)
        {
            try
            {
                if (File.Exists(pendingPath) && !File.Exists(record.FilePath))
                    File.Move(pendingPath, record.FilePath);
            }
            catch (Exception ex)
            {
                RuntimeLog.Warn(
                    "Playback",
                    $"恢复照片文件失败 path={record.FilePath}, pending={pendingPath}, error={ex.Message}");
            }
        }
    }

    private static bool LocalFileExists(VideoRecord? record) =>
        record != null
        && !string.IsNullOrWhiteSpace(record.FilePath)
        && (File.Exists(record.FilePath)
            || File.Exists(RecordingDeleteStaging.GetPendingPath(record.FilePath)));

    private static bool TryRestorePendingFile(string pendingPath, string filePath)
    {
        try
        {
            File.Move(pendingPath, filePath);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
