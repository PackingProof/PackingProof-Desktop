using System.IO;
using ExpressPackingMonitoring.Config;
using ExpressPackingMonitoring.Data;
using ExpressPackingMonitoring.Logging;
using ExpressPackingMonitoring.Services;

namespace ExpressPackingMonitoring.ViewModels;

public partial class MainViewModel
{
    private sealed record TransferCleanupGroup(
        string LocalPath,
        string TransferKind,
        DateTime CreatedAt,
        long SizeBytes,
        IReadOnlyList<RecordingTransferTask> Tasks);

    private readonly record struct TransferCleanupResult(
        int CleanedCount,
        long CleanedBytes,
        RecordingCacheSpaceSnapshot Snapshot);

    private TransferCleanupResult CleanupVerifiedTransfers(
        string cachePath,
        StorageLocation cacheLocation,
        DriveInfo cacheDrive,
        RecordingCacheSpaceSnapshot snapshot,
        long requiredHeadroomBytes,
        bool deleteVerifiedImmediately)
    {
        if (_recordingTransferStore == null
            || _db == null
            || !deleteVerifiedImmediately
            && !HasTransferStoragePressure(
                cachePath,
                cacheLocation,
                cacheDrive,
                snapshot,
                requiredHeadroomBytes))
        {
            return new TransferCleanupResult(0, 0, snapshot);
        }

        int cleanedCount = 0;
        long cleanedBytes = 0;
        for (int batch = 0; batch < 20; batch++)
        {
            IReadOnlyList<TransferCleanupGroup> groups =
                BuildTransferCleanupGroups(cachePath);
            if (groups.Count == 0)
                break;

            int deletedInBatch = 0;
            foreach (TransferCleanupGroup group in groups
                         .Take(RecordingCacheCleanupBatchSize))
            {
                if (!deleteVerifiedImmediately
                    && !HasTransferStoragePressure(
                        cachePath,
                        cacheLocation,
                        cacheDrive,
                        snapshot,
                        requiredHeadroomBytes))
                {
                    break;
                }
                long size = DeleteVerifiedTransferGroup(group);
                if (size <= 0)
                    continue;
                cleanedCount++;
                cleanedBytes += size;
                deletedInBatch++;

                cacheDrive = new DriveInfo(
                    Path.GetPathRoot(cachePath)
                    ?? throw new IOException("无法确定本地缓存所在磁盘"));
                long cacheBytes = GetRecordingCacheInventoryBytes(cachePath);
                long reserveBytes =
                    StorageSpacePolicy.GetEffectiveReserveBytes(
                        cacheLocation,
                        cacheDrive);
                snapshot = RecordingWorkstationCachePolicy.CalculateSpace(
                    cacheBytes,
                    Math.Max(1L, Config.RecordingCacheMaxGB)
                        * StorageSpacePolicy.BytesPerGiB,
                    cacheDrive.AvailableFreeSpace,
                    reserveBytes);
            }
            if (deletedInBatch == 0)
                break;
        }
        return new TransferCleanupResult(
            cleanedCount,
            cleanedBytes,
            snapshot);
    }

    private IReadOnlyList<TransferCleanupGroup> BuildTransferCleanupGroups(
        string cachePath)
    {
        var groups = new Dictionary<string, List<RecordingTransferTask>>(
            StringComparer.OrdinalIgnoreCase);
        var descriptors = new Dictionary<string, (string Kind, DateTime CreatedAt)>(
            StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<string> managedRoots = GetTransferCleanupRoots(cachePath);
        foreach (RecordingTransferTask task in
                 _recordingTransferStore!.GetVerifiedWithLocalCache())
        {
            if (task.RemoteRecordId is not long remoteRecordId
                || remoteRecordId <= 0
                || task.VerificationVersion
                    < BackupRequestAuthentication.CurrentVersion
                || string.IsNullOrWhiteSpace(task.VerificationReceipt))
            {
                continue;
            }

            (string path, DateTime createdAt)? descriptor =
                ResolveCleanupDescriptor(task, managedRoots);
            if (descriptor is not { } value
                || !File.Exists(value.path))
            {
                continue;
            }
            if (!groups.TryGetValue(
                    value.path,
                    out List<RecordingTransferTask>? tasks))
            {
                tasks = [];
                groups[value.path] = tasks;
                descriptors[value.path] = (
                    task.TransferKind,
                    value.createdAt);
            }
            tasks.Add(task);
        }

        return groups
            .Select(pair =>
            {
                long size;
                try { size = new FileInfo(pair.Key).Length; }
                catch { size = 0; }
                (string kind, DateTime createdAt) =
                    descriptors[pair.Key];
                return new TransferCleanupGroup(
                    pair.Key,
                    kind,
                    createdAt,
                    size,
                    pair.Value);
            })
            .Where(group => group.SizeBytes > 0)
            .OrderBy(group => group.CreatedAt)
            .ThenBy(group => group.Tasks.Min(task => task.Id))
            .ToArray();
    }

    private (string Path, DateTime CreatedAt)?
        ResolveCleanupDescriptor(
            RecordingTransferTask task,
            IReadOnlyList<string> managedRoots)
    {
        string path;
        DateTime createdAt;
        if (task.TransferKind == TransferKinds.Video)
        {
            VideoRecord? record = _db!.GetVideoById(task.LocalRecordId);
            if (record == null || record.IsDeleted)
                return null;
            path = ResolveManagedRecordingPath(task);
            createdAt = record.StartTime;
        }
        else if (task.TransferKind == TransferKinds.Photo)
        {
            PhotoRecord? photo = _photoStore?.Get(task.LocalRecordId);
            if (photo == null || photo.IsDeleted)
                return null;
            path = photo.FilePath;
            createdAt = photo.CreatedAt.LocalDateTime;
        }
        else
        {
            path = task.LocalFilePath;
            createdAt = task.ItemCreatedAt == default
                ? task.CreatedAt
                : task.ItemCreatedAt;
        }

        if (string.IsNullOrWhiteSpace(path))
            return null;
        string fullPath = Path.GetFullPath(path);
        return managedRoots.Any(root =>
            IsPathInside(fullPath, root))
                ? (fullPath, createdAt)
                : null;
    }

    private long DeleteVerifiedTransferGroup(
        TransferCleanupGroup group)
    {
        if (string.Equals(
                group.TransferKind,
                TransferKinds.Video,
                StringComparison.Ordinal))
        {
            return DeleteVerifiedVideoGroup(group);
        }
        if (string.Equals(
                group.TransferKind,
                TransferKinds.Photo,
                StringComparison.Ordinal))
        {
            return DeleteVerifiedPhotoGroup(group);
        }
        return DeleteVerifiedFileGroup(group);
    }

    private long DeleteVerifiedVideoGroup(TransferCleanupGroup group)
    {
        long videoRecordId = group.Tasks[0].LocalRecordId;
        long size = 0;
        using (VideoLifecycleCoordinator.EnterAsync(
                   videoRecordId,
                   CancellationToken.None).GetAwaiter().GetResult())
        {
            VideoRecord? current = _db!.GetVideoById(videoRecordId);
            if (current == null
                || current.IsDeleted
                || !string.Equals(
                    Path.GetFullPath(current.FilePath ?? ""),
                    group.LocalPath,
                    StringComparison.OrdinalIgnoreCase)
                || !_db.IsLocalVideoFileFullyVerifiedForCacheDeletion(
                    group.LocalPath,
                    BackupRequestAuthentication.CurrentVersion))
            {
                return 0;
            }
            if (!File.Exists(group.LocalPath))
                return 0;

            size = new FileInfo(group.LocalPath).Length;
            RecordingTransferService? transferService =
                _recordingTransferService;
            if (transferService == null)
                return 0;
            foreach (RecordingTransferTask task in group.Tasks)
            {
                if (!transferService
                        .VerifyRemoteRecordForCleanupAsync(task, size)
                        .GetAwaiter()
                        .GetResult())
                {
                    RuntimeLog.Warn(
                        "RecordingTransfer",
                        $"Mixed cleanup retained video because host verification failed task={task.Id}");
                    return 0;
                }
            }
            File.Delete(group.LocalPath);
            foreach (RecordingTransferTask task in group.Tasks)
            {
                _db.MarkVideoCacheDeleted(
                    task.LocalRecordId,
                    task.RemoteRecordId!.Value);
                _recordingTransferStore!.MarkCacheDeleted(
                    task.Id,
                    DateTime.UtcNow);
            }
            _recordingTransferService?.RequestCompletedPhotosScan();
        }
        return size;
    }

    private long DeleteVerifiedPhotoGroup(TransferCleanupGroup group)
    {
        if (group.Tasks.Count != 1
            || group.Tasks[0].RemoteRecordId is not long remotePhotoId
            || remotePhotoId <= 0)
        {
            return 0;
        }
        RecordingTransferTask task = group.Tasks[0];
        long size;
        try { size = new FileInfo(group.LocalPath).Length; }
        catch { return 0; }
        PhotoCaptureService
            .DeleteLocalPhotoAsync(
                task.LocalRecordId,
                reason: "CapacityCleanup")
            .GetAwaiter()
            .GetResult();
        _recordingTransferStore!.MarkCacheDeleted(
            task.Id,
            DateTime.UtcNow);
        return size;
    }

    private long DeleteVerifiedFileGroup(TransferCleanupGroup group)
    {
        long size;
        try { size = new FileInfo(group.LocalPath).Length; }
        catch { return 0; }
        File.Delete(group.LocalPath);
        foreach (RecordingTransferTask task in group.Tasks)
        {
            _recordingTransferStore!.MarkCacheDeleted(
                task.Id,
                DateTime.UtcNow);
        }
        return size;
    }

    private bool HasTransferStoragePressure(
        string cachePath,
        StorageLocation cacheLocation,
        DriveInfo cacheDrive,
        RecordingCacheSpaceSnapshot snapshot,
        long requiredHeadroomBytes)
    {
        if (RecordingWorkstationCachePolicy.RequiresCleanup(
                snapshot,
                requiredHeadroomBytes))
        {
            return true;
        }

        foreach (string root in GetTransferCleanupRoots(cachePath))
        {
            string? driveRoot = Path.GetPathRoot(root);
            if (string.IsNullOrWhiteSpace(driveRoot))
                continue;
            try
            {
                var drive = new DriveInfo(driveRoot);
                if (!drive.IsReady)
                    continue;
                long reserve =
                    StorageSpacePolicy.CalculateMinimumReserveBytes(drive);
                if (drive.AvailableFreeSpace - reserve
                    < requiredHeadroomBytes)
                {
                    return true;
                }
            }
            catch
            {
            }
        }
        return false;
    }

    private IReadOnlyList<string> GetTransferCleanupRoots(string cachePath)
    {
        var roots = new List<string>();
        foreach (string root in GetRecordingCacheCleanupRoots(
                     cachePath,
                     AppConfig.LegacyRecordingCachePath))
        {
            if (!string.IsNullOrWhiteSpace(root))
                roots.Add(Path.GetFullPath(root));
        }
        string photoRoot = ResolvePhotoRoot();
        if (!string.IsNullOrWhiteSpace(photoRoot))
            roots.Add(Path.GetFullPath(photoRoot));
        return roots
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}
