using ExpressPackingMonitoring.Data;
using ExpressPackingMonitoring.Services;
using Microsoft.Data.Sqlite;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace ExpressPackingMonitoring.Tests;

/// <summary>
/// 回放“删除录像”的回归：删本地副本、记录按用户删除留档、备份位置归档不被顺手删掉，
/// 以及正在录制/正在备份/文件删不掉时绝不能只改数据库。
/// </summary>
[Collection("Recording lifecycle")]
public sealed class RecordingDeleteServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "epm-recording-delete-" + Guid.NewGuid().ToString("N"));
    private readonly VideoDatabase _database;
    private readonly PhotoStore _photoStore;
    private readonly PhotoCaptureService _photoCaptureService;

    public RecordingDeleteServiceTests()
    {
        Directory.CreateDirectory(_directory);
        _database = new VideoDatabase(Path.Combine(_directory, "videos.db"));
        _photoStore = new PhotoStore(Path.Combine(_directory, "videos.db"));
        _photoCaptureService = new PhotoCaptureService(
            _photoStore,
            () => Path.Combine(_directory, "photos"));
    }

    public void Dispose()
    {
        _database.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch { }
    }

    private (long Id, string FilePath) InsertFinishedRecording(
        string orderId = "单号A",
        string archivePath = "")
    {
        string filePath = Path.Combine(_directory, $"{orderId}-{Guid.NewGuid():N}.mp4");
        File.WriteAllBytes(filePath, new byte[64]);
        DateTime start = DateTime.Now.AddMinutes(-5);
        long id = _database.InsertVideoRecord(
            orderId,
            "发货",
            "h264",
            "libx264",
            filePath,
            start,
            archivePath: archivePath);
        _database.UpdateVideoRecordOnStop(id, start.AddMinutes(1), 10, 64, "手动");
        return (id, filePath);
    }

    private RecordingDeleteService CreateService() =>
        new(
            _database,
            TimeSpan.FromMilliseconds(200),
            _photoStore,
            timeout => _photoCaptureService.TryEnterFileOperation(
                timeout,
                out IDisposable? lease)
                    ? lease
                    : null);

    private Task<RecordingDeleteResult> DeleteAsync(long recordId) =>
        CreateService().DeleteRecordingAsync(recordId, TestContext.Current.CancellationToken);

    [Fact]
    public async Task Delete_DoesNotBlockCallerWhileDatabaseIsBusy()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        (long id, string filePath) = InsertFinishedRecording(orderId: "单号数据库忙");
        FieldInfo lockField = typeof(VideoDatabase).GetField(
            "_lock",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("VideoDatabase lock field not found");
        object databaseLock = lockField.GetValue(_database)
            ?? throw new InvalidOperationException("VideoDatabase lock is null");
        using var lockHeld = new ManualResetEventSlim();
        using var releaseLock = new ManualResetEventSlim();

        Task holder = Task.Run(() =>
        {
            lock (databaseLock)
            {
                lockHeld.Set();
                releaseLock.Wait(cancellationToken);
            }
        }, cancellationToken);

        try
        {
            Assert.True(lockHeld.Wait(TimeSpan.FromSeconds(2), cancellationToken));
            RecordingDeleteService service = CreateService();
            Task<Task<RecordingDeleteResult>> caller = Task.Factory.StartNew(
                () => service.DeleteRecordingAsync(id, cancellationToken),
                cancellationToken,
                TaskCreationOptions.DenyChildAttach,
                TaskScheduler.Default);

            Task firstCompleted = await Task.WhenAny(
                caller,
                Task.Delay(TimeSpan.FromSeconds(2), cancellationToken));
            Assert.Same(caller, firstCompleted);

            releaseLock.Set();
            RecordingDeleteResult result = await await caller;
            Assert.True(result.Deleted, result.Message);
            Assert.False(File.Exists(filePath));
        }
        finally
        {
            releaseLock.Set();
            await holder;
        }
    }

    [Fact]
    public async Task Delete_RestoresFileWhenDatabaseMarkFails()
    {
        (long id, string filePath) = InsertFinishedRecording(orderId: "单号数据库失败");
        FieldInfo connectionField = typeof(VideoDatabase).GetField(
            "_connection",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("VideoDatabase connection field not found");
        var connection = (SqliteConnection?)connectionField.GetValue(_database)
            ?? throw new InvalidOperationException("VideoDatabase connection is null");
        using (SqliteCommand command = connection.CreateCommand())
        {
            command.CommandText = """
                CREATE TRIGGER fail_user_delete
                BEFORE UPDATE OF IsDeleted ON VideoRecords
                WHEN NEW.IsDeleted = 1
                BEGIN
                    SELECT RAISE(ABORT, 'forced delete failure');
                END;
                """;
            command.ExecuteNonQuery();
        }

        RecordingDeleteResult result = await DeleteAsync(id);

        Assert.False(result.Deleted);
        Assert.Contains("数据库更新失败", result.Message);
        Assert.True(File.Exists(filePath));
        Assert.False(File.Exists(RecordingDeleteStaging.GetPendingPath(filePath)));
        Assert.NotNull(_database.GetVideoById(id));
    }

    [Fact]
    public async Task Delete_RecoversFileLeftByInterruptedDelete()
    {
        (long id, string filePath) = InsertFinishedRecording(orderId: "单号断点恢复");
        string pendingPath = RecordingDeleteStaging.GetPendingPath(filePath);
        File.Move(filePath, pendingPath);

        RecordingDeleteResult result = await DeleteAsync(id);

        Assert.True(result.Deleted, result.Message);
        Assert.False(File.Exists(filePath));
        Assert.False(File.Exists(pendingPath));
        Assert.Null(_database.GetVideoById(id));
    }

    [Fact]
    public void StartupRecovery_RestoresActiveAndCleansDeletedPendingFiles()
    {
        (long activeId, string activePath) = InsertFinishedRecording(orderId: "单号启动恢复");
        string activePending = RecordingDeleteStaging.GetPendingPath(activePath);
        File.Move(activePath, activePending);

        (long deletedId, string deletedPath) = InsertFinishedRecording(orderId: "单号启动清理");
        Assert.True(_database.MarkRecordDeletedById(
            deletedId,
            RecordingDeletePolicy.Reason,
            RecordingDeletionReasonCode.UserRequested));
        string deletedPending = RecordingDeleteStaging.GetPendingPath(deletedPath);
        File.Move(deletedPath, deletedPending);

        RecordingDeleteStaging.RecoverOrphans(_database, [_directory]);

        Assert.True(File.Exists(activePath));
        Assert.False(File.Exists(activePending));
        Assert.NotNull(_database.GetVideoById(activeId));
        Assert.False(File.Exists(deletedPending));
        Assert.Null(_database.GetVideoById(deletedId));
    }

    [Fact]
    public void StartupRecovery_HandlesPhotoDeleteStaging()
    {
        string photoRoot = Directory.CreateDirectory(
            Path.Combine(_directory, "SeparatePhotoRoot")).FullName;
        string activePath = Path.Combine(photoRoot, "active-photo.jpg");
        string deletedPath = Path.Combine(photoRoot, "deleted-photo.jpg");
        File.WriteAllBytes(activePath, new byte[16]);
        File.WriteAllBytes(deletedPath, new byte[16]);
        PhotoRecord active = _photoStore.Add(
            "ACTIVE-PHOTO",
            "发货",
            activePath,
            "device-1",
            "电脑1",
            100,
            100,
            16,
            DateTimeOffset.Now);
        PhotoRecord deleted = _photoStore.Add(
            "DELETED-PHOTO",
            "发货",
            deletedPath,
            "device-1",
            "电脑1",
            100,
            100,
            16,
            DateTimeOffset.Now);
        string activePending = RecordingDeleteStaging.GetPendingPath(activePath);
        string deletedPending = RecordingDeleteStaging.GetPendingPath(deletedPath);
        File.Move(activePath, activePending);
        File.Move(deletedPath, deletedPending);
        Assert.True(_photoStore.MarkDeleted(deleted.Id, "UserRequested"));

        RecordingDeleteStaging.RecoverOrphans(
            _database,
            [_directory, photoRoot],
            _photoStore);

        Assert.True(File.Exists(activePath));
        Assert.False(File.Exists(activePending));
        Assert.NotNull(_photoStore.Get(active.Id));
        Assert.False(File.Exists(deletedPending));
        Assert.Null(_photoStore.Get(deleted.Id));
    }

    [Fact]
    public void StartupRecovery_CleansDuplicatePendingWhenOriginalExists()
    {
        (long id, string filePath) = InsertFinishedRecording(
            orderId: "单号重复暂存");
        string pendingPath = RecordingDeleteStaging.GetPendingPath(filePath);
        File.Copy(filePath, pendingPath);

        RecordingDeleteStaging.RecoverOrphans(_database, [_directory]);

        Assert.True(File.Exists(filePath));
        Assert.False(File.Exists(pendingPath));
        Assert.NotNull(_database.GetVideoById(id));
    }

    [Fact]
    public async Task Delete_RemovesLocalFileAndKeepsDeletionRecord()
    {
        (long id, string filePath) = InsertFinishedRecording();

        RecordingDeleteResult result = await DeleteAsync(id);

        Assert.True(result.Deleted, result.Message);
        Assert.False(File.Exists(filePath));
        Assert.Null(_database.GetVideoById(id));

        VideoRecord deleted = _database.QueryVideos(null, null).Single(record => record.Id == id);
        Assert.True(deleted.IsDeleted);
        Assert.Equal(RecordingDeletionReasonCode.UserRequested, deleted.DeleteReasonCode);
        Assert.Equal("用户删除", deleted.DeleteReason);

        DeleteLogEntry log = Assert.Single(
            _database.GetDeleteLogs(10),
            entry => entry.OrderId == "单号A");
        Assert.Equal("用户删除", log.Reason);
    }

    [Fact]
    public async Task Delete_KeepsArchiveCopyOnBackupLocation()
    {
        string archivePath = Path.Combine(_directory, "nas", "归档.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);
        File.WriteAllBytes(archivePath, new byte[64]);
        (long id, string filePath) = InsertFinishedRecording(archivePath: archivePath);
        _database.UpdateArchiveState(
            id,
            VideoArchiveStatus.Verified,
            contentSha256: "abc123",
            completedAt: DateTime.Now);

        RecordingDeleteResult result = await DeleteAsync(id);

        Assert.True(result.Deleted, result.Message);
        Assert.False(File.Exists(filePath));
        Assert.True(File.Exists(archivePath), "备份位置上的归档副本只上传不删除，必须保留");
        Assert.True(_database.QueryVideos(null, null).Single(record => record.Id == id).IsDeleted);
    }

    [Fact]
    public async Task Delete_RemovesOnlyPhotosLinkedToTheRecording()
    {
        (long id, string filePath) = InsertFinishedRecording(orderId: "单号证据包");
        string linkedPath = Path.Combine(_directory, "linked.jpg");
        string standalonePath = Path.Combine(_directory, "standalone.jpg");
        File.WriteAllBytes(linkedPath, new byte[32]);
        File.WriteAllBytes(standalonePath, new byte[32]);
        PhotoRecord linked = _photoStore.Add(
            "单号证据包",
            "发货",
            linkedPath,
            "device-1",
            "电脑1",
            1920,
            1080,
            32,
            DateTimeOffset.Now,
            recordingRecordId: id);
        PhotoRecord standalone = _photoStore.Add(
            "单号证据包",
            "发货",
            standalonePath,
            "device-1",
            "电脑1",
            1920,
            1080,
            32,
            DateTimeOffset.Now);

        RecordingDeleteResult result = await DeleteAsync(id);

        Assert.True(result.Deleted, result.Message);
        Assert.Equal([linked.Id], result.LinkedPhotoIds);
        Assert.False(File.Exists(filePath));
        Assert.False(File.Exists(linkedPath));
        Assert.True(File.Exists(standalonePath));
        Assert.Null(_photoStore.Get(linked.Id));
        Assert.Equal("随录像联动删除", _photoStore.Get(linked.Id, includeDeleted: true)?.DeleteReason);
        Assert.NotNull(_photoStore.Get(standalone.Id));
        Assert.Contains(
            _database.GetDeleteLogs(10),
            entry => entry.FilePath == linkedPath
                && entry.Reason == "随录像联动删除");
    }

    [Fact]
    public async Task Delete_RefusesWhenLinkedPhotoArchiveIsPending()
    {
        (long id, string filePath) = InsertFinishedRecording(orderId: "单号待归档");
        string photoPath = Path.Combine(_directory, "pending.jpg");
        File.WriteAllBytes(photoPath, new byte[32]);
        PhotoRecord photo = _photoStore.Add(
            "单号待归档",
            "发货",
            photoPath,
            "device-1",
            "电脑1",
            1920,
            1080,
            32,
            DateTimeOffset.Now,
            archivePath: "",
            archiveStatus: "Pending",
            recordingRecordId: id);

        RecordingDeleteResult result = await DeleteAsync(id);

        Assert.False(result.Deleted);
        Assert.Contains("尚未完成归档", result.Message);
        Assert.True(File.Exists(filePath));
        Assert.True(File.Exists(photoPath));
        Assert.NotNull(_database.GetVideoById(id));
        Assert.NotNull(_photoStore.Get(photo.Id));
    }

    [Fact]
    public async Task Delete_RefusesWhileRecordingIsStillRunning()
    {
        string filePath = Path.Combine(_directory, "recording.mp4");
        File.WriteAllBytes(filePath, new byte[64]);
        long id = _database.InsertVideoRecord(
            "单号录制中",
            "发货",
            "h264",
            "libx264",
            filePath,
            DateTime.Now);

        RecordingDeleteResult result = await DeleteAsync(id);

        Assert.False(result.Deleted);
        Assert.Contains("正在录制", result.Message);
        Assert.True(File.Exists(filePath));
        Assert.NotNull(_database.GetVideoById(id));
    }

    [Fact]
    public async Task Delete_RefusesWhileArchiveTransferIsRunning()
    {
        (long id, string filePath) = InsertFinishedRecording();
        _database.MarkArchivePending(id);
        _database.UpdateArchiveState(id, VideoArchiveStatus.Copying, attemptedAt: DateTime.Now);

        RecordingDeleteResult result = await DeleteAsync(id);

        Assert.False(result.Deleted);
        Assert.Contains("正在备份", result.Message);
        Assert.True(File.Exists(filePath));
        Assert.NotNull(_database.GetVideoById(id));
    }

    [Fact]
    public async Task Delete_RefusesWhenRecordingIsStoredOnRecordingHost()
    {
        (long id, _) = InsertFinishedRecording(orderId: "单号在主机");
        _database.MarkVideoCacheDeleted(id, 4242);
        Assert.Equal("Remote", _database.GetVideoById(id)!.StorageState);

        RecordingDeleteResult result = await DeleteAsync(id);

        Assert.False(result.Deleted);
        Assert.Contains("录像主机", result.Message);
        Assert.NotNull(_database.GetVideoById(id));
    }

    [Fact]
    public async Task Delete_RefusesWhenLocalFileIsMissingWithoutArchiveEvidence()
    {
        string filePath = Path.Combine(_directory, "gone.mp4");
        DateTime start = DateTime.Now.AddMinutes(-5);
        long id = _database.InsertVideoRecord(
            "单号文件丢失",
            "发货",
            "h264",
            "libx264",
            filePath,
            start);
        _database.UpdateVideoRecordOnStop(id, start.AddMinutes(1), 10, 64, "手动");

        RecordingDeleteResult result = await DeleteAsync(id);

        Assert.False(result.Deleted);
        Assert.Contains("找不到录像文件", result.Message);
        Assert.NotNull(_database.GetVideoById(id));
    }

    [Fact]
    public async Task Delete_RefusesWhileAnotherTaskOwnsTheRecord()
    {
        (long id, string filePath) = InsertFinishedRecording(orderId: "单号归档中");

        using IDisposable lease = await VideoLifecycleCoordinator.EnterAsync(
            id,
            TestContext.Current.CancellationToken);
        RecordingDeleteResult result = await DeleteAsync(id);

        Assert.False(result.Deleted);
        Assert.Contains("稍后再试", result.Message);
        Assert.True(File.Exists(filePath));
        Assert.NotNull(_database.GetVideoById(id));
    }

    [Fact]
    public async Task Delete_KeepsDatabaseUntouchedWhenLocalFileCannotBeRemoved()
    {
        // 句柄占用只在 Windows 上真的挡住删除；其它平台没有这个语义就不做这条断言。
        if (!OperatingSystem.IsWindows())
            return;

        (long id, string filePath) = InsertFinishedRecording(orderId: "单号被占用");
        using (var hold = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            RecordingDeleteResult result = await DeleteAsync(id);

            Assert.False(result.Deleted);
            Assert.Contains("删除失败", result.Message);
        }

        // 文件还在就绝不能改数据库：否则记录消失、文件永远留在磁盘上。
        Assert.True(File.Exists(filePath));
        VideoRecord record = _database.QueryVideos(null, null).Single(item => item.Id == id);
        Assert.False(record.IsDeleted);
        Assert.NotNull(_database.GetVideoById(id));
    }

    [Fact]
    public async Task Delete_IsNotRepeatable()
    {
        (long id, _) = InsertFinishedRecording(orderId: "单号重复删");
        RecordingDeleteService service = CreateService();

        Assert.True((await service.DeleteRecordingAsync(id, TestContext.Current.CancellationToken)).Deleted);
        RecordingDeleteResult second = await service.DeleteRecordingAsync(
            id,
            TestContext.Current.CancellationToken);

        Assert.False(second.Deleted);
        Assert.Contains("已删除", second.Message);
    }

    [Fact]
    public void Policy_AllowsFinishedLocalRecording()
    {
        var record = new VideoRecord
        {
            FilePath = @"C:\video\a.mp4",
            EndTime = DateTime.Now,
            ArchiveStatus = VideoArchiveStatus.LocalOnly
        };

        Assert.Null(RecordingDeletePolicy.DescribeRefusal(record, localFileExists: true));
        Assert.True(RecordingDeletePolicy.CanDelete(record, localFileExists: true));
    }

    [Fact]
    public void Policy_AllowsRecordWhoseLocalCopyWasCleanedAfterArchive()
    {
        var record = new VideoRecord
        {
            FilePath = @"C:\video\a.mp4",
            EndTime = DateTime.Now,
            ArchiveStatus = VideoArchiveStatus.LocalDeleted,
            ArchivePath = @"\\nas\share\a.mp4",
            ArchiveCompletedAt = DateTime.Now
        };

        Assert.True(RecordingDeletePolicy.CanDelete(record, localFileExists: false));
    }

    [Fact]
    public void Policy_RejectsMissingFileWithoutArchiveEvidence()
    {
        var record = new VideoRecord
        {
            FilePath = @"C:\video\a.mp4",
            EndTime = DateTime.Now,
            ArchiveStatus = VideoArchiveStatus.LocalOnly
        };

        Assert.False(RecordingDeletePolicy.CanDelete(record, localFileExists: false));
    }

    [Fact]
    public void Policy_RejectsDeletedRecord()
    {
        var record = new VideoRecord
        {
            FilePath = @"C:\video\a.mp4",
            EndTime = DateTime.Now,
            ArchiveStatus = VideoArchiveStatus.LocalDeleted,
            IsDeleted = true
        };

        Assert.False(RecordingDeletePolicy.CanDelete(record, localFileExists: false));
    }
}
