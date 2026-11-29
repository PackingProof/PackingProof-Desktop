using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using ExpressPackingMonitoring.Config;
using ExpressPackingMonitoring.Data;
using ExpressPackingMonitoring.Services;
using ExpressPackingMonitoring.ViewModels;
using Microsoft.Data.Sqlite;
using Xunit;

namespace ExpressPackingMonitoring.Tests;

public sealed class RecordingTransferTests
{
    [Fact]
    public void GenericTransferDoesNotWriteNegativeLegacyVideoId()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            string photoPath = Path.Combine(directory, "photo.jpg");
            File.WriteAllBytes(photoPath, [0xFF, 0xD8, 0xFF, 0xD9]);
            using var store = new RecordingTransferQueueStore(databasePath);

            Assert.True(store.EnqueueTransfer(
                new TransferQueueItem(
                    TransferKinds.Photo,
                    42,
                    photoPath,
                    "image/jpeg",
                    "photo-session",
                    "target-node",
                    "https://127.0.0.1:5280",
                    "{}",
                    DateTime.Now),
                DateTime.UtcNow));

            using var connection = new SqliteConnection(
                $"Data Source={databasePath}");
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                SELECT LocalVideoRecordId, LocalPhotoRecordId, LocalRecordId
                FROM RecordingTransferQueue
                LIMIT 1;
                """;
            using SqliteDataReader reader = command.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal(0, reader.GetInt64(0));
            Assert.Equal(42, reader.GetInt64(1));
            Assert.Equal(42, reader.GetInt64(2));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void LegacyVideoQueueMigratesToGenericTransferIdentity()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            string filePath = Path.Combine(directory, "legacy.mp4");
            File.WriteAllBytes(filePath, [1, 2, 3]);
            using (var connection = new SqliteConnection(
                       $"Data Source={databasePath}"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE RecordingTransferQueue (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        LocalVideoRecordId INTEGER NOT NULL,
                        LocalFilePath TEXT NOT NULL,
                        FileSha256 TEXT DEFAULT '',
                        SourceSessionId TEXT NOT NULL,
                        TargetNodeId TEXT NOT NULL,
                        TargetAddress TEXT NOT NULL,
                        State TEXT NOT NULL DEFAULT 'Pending',
                        ServerOffset INTEGER NOT NULL DEFAULT 0,
                        RetryCount INTEGER NOT NULL DEFAULT 0,
                        LastError TEXT DEFAULT '',
                        NextAttemptAt TEXT,
                        RemoteVideoRecordId INTEGER,
                        CacheDeletedAt TEXT,
                        CreatedAt TEXT NOT NULL,
                        UpdatedAt TEXT NOT NULL
                    );
                    INSERT INTO RecordingTransferQueue (
                        LocalVideoRecordId, LocalFilePath, SourceSessionId,
                        TargetNodeId, TargetAddress, State, CreatedAt, UpdatedAt)
                    VALUES (
                        7, $path, 'legacy-session', 'target-1',
                        'http://target-1', 'Pending',
                        '2026-11-01 00:00:00', '2026-11-01 00:00:00');
                    """;
                command.Parameters.AddWithValue("$path", filePath);
                command.ExecuteNonQuery();
            }

            using var queue = new RecordingTransferQueueStore(
                databasePath);
            RecordingTransferTask task = Assert.Single(
                queue.GetReady(DateTime.UtcNow));
            Assert.Equal(TransferKinds.Video, task.TransferKind);
            Assert.Equal(7, task.LocalRecordId);
            Assert.Equal("video/mp4", task.ContentType);
            Assert.Equal(
                new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc),
                task.ItemCreatedAt);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void LegacyPhotoQueueMigratesToGenericTransferIdentity()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            string filePath = Path.Combine(directory, "legacy-photo.jpg");
            File.WriteAllBytes(filePath, [1, 2, 3]);
            using (var connection = new SqliteConnection(
                       $"Data Source={databasePath}"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE RecordingTransferQueue (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        LocalVideoRecordId INTEGER NOT NULL,
                        LocalPhotoRecordId INTEGER NOT NULL DEFAULT 0,
                        MediaKind TEXT NOT NULL DEFAULT 'video',
                        LocalFilePath TEXT NOT NULL,
                        FileSha256 TEXT DEFAULT '',
                        SourceSessionId TEXT NOT NULL,
                        TargetNodeId TEXT NOT NULL,
                        TargetAddress TEXT NOT NULL,
                        State TEXT NOT NULL DEFAULT 'Pending',
                        ServerOffset INTEGER NOT NULL DEFAULT 0,
                        RetryCount INTEGER NOT NULL DEFAULT 0,
                        LastError TEXT DEFAULT '',
                        NextAttemptAt TEXT,
                        RemoteVideoRecordId INTEGER,
                        CacheDeletedAt TEXT,
                        CreatedAt TEXT NOT NULL,
                        UpdatedAt TEXT NOT NULL
                    );
                    INSERT INTO RecordingTransferQueue (
                        LocalVideoRecordId, LocalPhotoRecordId, MediaKind,
                        LocalFilePath, SourceSessionId, TargetNodeId,
                        TargetAddress, State, CreatedAt, UpdatedAt)
                    VALUES (
                        -4, 4, 'photo', $path, 'legacy-photo-session',
                        'target-1', 'http://target-1', 'Pending',
                        '2026-11-01 00:00:00', '2026-11-01 00:00:00');
                    """;
                command.Parameters.AddWithValue("$path", filePath);
                command.ExecuteNonQuery();
            }

            using var queue = new RecordingTransferQueueStore(
                databasePath);
            RecordingTransferTask task = Assert.Single(
                queue.GetReady(DateTime.UtcNow));
            Assert.Equal(TransferKinds.Photo, task.TransferKind);
            Assert.Equal(4, task.LocalRecordId);
            Assert.Equal("image/jpeg", task.ContentType);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void GenericFileTransferRetainsContentTypeMetadataAndDirectionTarget()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            string filePath = Path.Combine(directory, "client-update.zip");
            File.WriteAllBytes(filePath, [1, 2, 3, 4]);
            using var database = new VideoDatabase(databasePath);
            using var queue = new RecordingTransferQueueStore(databasePath);
            DateTime itemCreatedAt = new(
                2026,
                11,
                1,
                8,
                30,
                0,
                DateTimeKind.Utc);
            string metadata =
                """{"purpose":"client-update","version":"0.0.80","channel":"stable"}""";

            Assert.True(queue.EnqueueTransfer(
                new TransferQueueItem(
                    TransferKinds.File,
                    9,
                    filePath,
                    "application/zip",
                    "update-job-9",
                    "target-client-1",
                    "http://target-client-1:5280",
                    metadata,
                    itemCreatedAt),
                DateTime.UtcNow));

            RecordingTransferTask task = Assert.Single(
                queue.GetReady(DateTime.UtcNow));
            Assert.Equal(TransferKinds.File, task.TransferKind);
            Assert.Equal(9, task.LocalRecordId);
            Assert.Equal("application/zip", task.ContentType);
            Assert.Equal("target-client-1", task.TargetNodeId);
            Assert.Equal(metadata, task.MetadataJson);
            Assert.Equal(itemCreatedAt, task.ItemCreatedAt);

            queue.MarkUploaded(
                task.Id,
                81,
                BackupRequestAuthentication.CurrentVersion,
                "signed-receipt",
                DateTime.UtcNow);
            RecordingTransferTask verified = Assert.Single(
                queue.GetVerifiedWithLocalCache());
            Assert.Equal(81, verified.RemoteRecordId);
            Assert.Equal(TransferKinds.File, verified.TransferKind);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void VerifiedCleanupPoolOrdersVideoPhotoAndFileByActualCreatedTime()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            using var database = new VideoDatabase(databasePath);
            using var queue = new RecordingTransferQueueStore(databasePath);

            void Enqueue(
                string kind,
                long localRecordId,
                string fileName,
                DateTime createdAt)
            {
                string path = Path.Combine(directory, fileName);
                File.WriteAllBytes(path, [1, 2, 3]);
                Assert.True(queue.EnqueueTransfer(
                    new TransferQueueItem(
                        kind,
                        localRecordId,
                        path,
                        kind == TransferKinds.Photo
                            ? "image/jpeg"
                            : kind == TransferKinds.Video
                                ? "video/mp4"
                                : "application/octet-stream",
                        $"session-{kind}",
                        "target-1",
                        "http://target-1",
                        "{}",
                        createdAt),
                    DateTime.UtcNow));
                RecordingTransferTask task = queue
                    .GetReady(DateTime.UtcNow)
                    .Single(item => item.TransferKind == kind);
                queue.MarkUploaded(
                    task.Id,
                    localRecordId + 100,
                    BackupRequestAuthentication.CurrentVersion,
                    $"receipt-{kind}",
                    DateTime.UtcNow);
            }

            Enqueue(
                TransferKinds.Photo,
                2,
                "middle-photo.jpg",
                new DateTime(2026, 11, 2, 0, 0, 0, DateTimeKind.Utc));
            Enqueue(
                TransferKinds.Video,
                1,
                "oldest-video.mp4",
                new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc));
            Enqueue(
                TransferKinds.File,
                3,
                "newest-file.zip",
                new DateTime(2026, 11, 3, 0, 0, 0, DateTimeKind.Utc));

            Assert.Equal(
                [
                    TransferKinds.Video,
                    TransferKinds.Photo,
                    TransferKinds.File
                ],
                queue.GetVerifiedWithLocalCache()
                    .Select(task => task.TransferKind));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void PhotoCleanupCandidatesUseCaptureTimeOldestFirst()
    {
        string directory = CreateTempDirectory();
        try
        {
            string photoRoot = Path.Combine(directory, "photos");
            Directory.CreateDirectory(photoRoot);
            string databasePath = Path.Combine(directory, "videos.db");
            using var database = new VideoDatabase(databasePath);
            var photoStore = new PhotoStore(databasePath);
            using var queue = new RecordingTransferQueueStore(databasePath);

            long Enqueue(DateTimeOffset createdAt, string name)
            {
                string path = Path.Combine(photoRoot, name);
                File.WriteAllBytes(path, [1, 2, 3]);
                PhotoRecord photo = photoStore.Add(
                    name,
                    "发货",
                    path,
                    "pc-photo-device",
                    "照片工位",
                    1920,
                    1080,
                    3,
                    createdAt,
                    contentSha256: name,
                    sourceSessionId: $"session-{name}");
                Assert.True(queue.EnqueueTransfer(
                    new TransferQueueItem(
                        TransferKinds.Photo,
                        photo.Id,
                        path,
                        "image/jpeg",
                        photo.SourceSessionId,
                        "host-1",
                        "http://host",
                        "{}",
                        createdAt.LocalDateTime),
                    DateTime.UtcNow));
                RecordingTransferTask task = Assert.Single(
                    queue.GetReady(DateTime.UtcNow));
                queue.MarkUploaded(
                    task.Id,
                    photo.Id,
                    BackupRequestAuthentication.CurrentVersion,
                    "receipt",
                    DateTime.UtcNow);
                return photo.Id;
            }

            long newer = Enqueue(
                new DateTimeOffset(2026, 7, 19, 11, 0, 0, TimeSpan.Zero),
                "newer.jpg");
            long older = Enqueue(
                new DateTimeOffset(2026, 7, 19, 10, 0, 0, TimeSpan.Zero),
                "older.jpg");

            IReadOnlyList<RecordingTransferTask> candidates =
                queue.GetVerifiedWithLocalCache()
                    .Where(task =>
                        task.TransferKind == TransferKinds.Photo)
                    .ToArray();
            Assert.Equal(
                [older, newer],
                candidates.Select(task => task.LocalPhotoRecordId));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task Transfer_UploadsPhotoAndStoresVerifiedReceipt()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            string photoRoot = Path.Combine(directory, "photos");
            Directory.CreateDirectory(photoRoot);
            string photoPath = Path.Combine(photoRoot, "Photo_TRACK_Ship.jpg");
            byte[] photoBytes = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 0xFF, 0xD9];
            await File.WriteAllBytesAsync(
                photoPath,
                photoBytes,
                TestContext.Current.CancellationToken);
            using var database = new VideoDatabase(databasePath);
            var photoStore = new PhotoStore(databasePath);
            PhotoRecord photo = photoStore.Add(
                "PHOTO-UPLOAD",
                "发货",
                photoPath,
                "pc-photo-device",
                "照片工位",
                1920,
                1080,
                photoBytes.Length,
                DateTimeOffset.Now,
                contentSha256: Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(photoBytes))
                    .ToLowerInvariant(),
                sourceSessionId: "photo-upload-session");
            string targetNodeId = Guid.NewGuid().ToString("D");
            AppConfig config = CreateConfig(directory, targetNodeId);
            var handler = new BackupProtocolHandler(
                verified: true,
                targetNodeId,
                config.NodeId,
                uploadPhotos: true);
            using var client = new HttpClient(handler);
            using var store = new RecordingTransferQueueStore(databasePath);
            using (var service = new RecordingTransferService(
                       store,
                       database,
                       () => config,
                       client,
                       nodeInfoResolver: (_, _) =>
                           Task.FromResult<PackingProofNodeInfo?>(
                               CreateHost(targetNodeId)),
                       photoStore: photoStore))
            {
                service.RequestCompletedPhotosScan();
                Assert.Equal(
                    1,
                    await service.ProcessReadyOnceAsync(
                        TestContext.Current.CancellationToken));
            }

            using var reopened = new RecordingTransferQueueStore(
                databasePath);
            IReadOnlyList<RecordingTransferTask> uploaded =
                reopened.GetVerifiedWithLocalCache();
            RecordingTransferTask task = Assert.Single(uploaded);
            Assert.Equal(photo.Id, task.LocalPhotoRecordId);
            Assert.Equal(77, task.RemoteVideoRecordId);
            Assert.True(handler.SawPhotoUpload);
            Assert.Equal("image/jpeg", handler.ReceivedMimeType);
            Assert.Equal("", handler.ReceivedPhotoRecordingSessionId);
            Assert.True(File.Exists(photoPath));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task Transfer_UploadsGenericFileToTargetNode()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            string filePath = Path.Combine(directory, "client-update.zip");
            byte[] file = [0x50, 0x4B, 0x03, 0x04, 8, 9, 10];
            await File.WriteAllBytesAsync(
                filePath,
                file,
                TestContext.Current.CancellationToken);
            using var database = new VideoDatabase(databasePath);
            string targetNodeId = Guid.NewGuid().ToString("D");
            AppConfig config = CreateConfig(directory, targetNodeId);
            var handler = new BackupProtocolHandler(
                verified: true,
                targetNodeId,
                config.NodeId,
                uploadFiles: true);
            using var client = new HttpClient(handler);
            using var store = new RecordingTransferQueueStore(databasePath);
            const string metadata =
                """{"version":"0.0.80","purpose":"client-update"}""";
            Assert.True(store.EnqueueTransfer(
                new TransferQueueItem(
                    "app-update",
                    9,
                    filePath,
                    "application/zip",
                    "client-update-job",
                    targetNodeId,
                    config.LastKnownHostAddress,
                    metadata,
                    DateTime.UtcNow),
                DateTime.UtcNow));
            using (var service = new RecordingTransferService(
                       store,
                       database,
                       () => config,
                       client,
                       nodeInfoResolver: (_, _) =>
                           Task.FromResult<PackingProofNodeInfo?>(
                               CreateHost(targetNodeId))))
            {
                Assert.Equal(
                    1,
                    await service.ProcessReadyOnceAsync(
                        TestContext.Current.CancellationToken));
            }

            using var reopened = new RecordingTransferQueueStore(
                databasePath);
            RecordingTransferTask uploaded = Assert.Single(
                reopened.GetVerifiedWithLocalCache());
            Assert.Equal("app-update", uploaded.TransferKind);
            Assert.Equal(91, uploaded.RemoteRecordId);
            Assert.True(handler.SawGenericFileUpload);
            Assert.Equal("app-update", handler.ReceivedFileKind);
            Assert.Equal(metadata, handler.ReceivedFileMetadata);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task LinkedPhotoWaitsUntilItsRecordingIsUploaded()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            string photoRoot = Path.Combine(directory, "photos");
            Directory.CreateDirectory(photoRoot);
            string videoPath = Path.Combine(directory, "linked-video.mp4");
            string photoPath = Path.Combine(photoRoot, "linked-photo.jpg");
            byte[] photoBytes = [0xFF, 0xD8, 0xFF, 0xD9];
            await File.WriteAllBytesAsync(
                videoPath,
                [1, 2, 3],
                TestContext.Current.CancellationToken);
            await File.WriteAllBytesAsync(
                photoPath,
                photoBytes,
                TestContext.Current.CancellationToken);
            using var database = new VideoDatabase(databasePath);
            long videoRecordId = database.InsertVideoRecord(
                "LINKED-PHOTO",
                "发货",
                "h264",
                "test",
                videoPath,
                DateTime.Now.AddMinutes(-1));
            database.UpdateVideoRecordOnStop(
                videoRecordId,
                DateTime.Now,
                10,
                3,
                "手动");
            VideoRecord video = database.GetVideoById(videoRecordId)!;
            var photoStore = new PhotoStore(databasePath);
            photoStore.Add(
                "LINKED-PHOTO",
                "发货",
                photoPath,
                "pc-photo-device",
                "照片工位",
                1920,
                1080,
                photoBytes.Length,
                DateTimeOffset.Now,
                recordingRecordId: videoRecordId,
                contentSha256: Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(photoBytes))
                    .ToLowerInvariant(),
                sourceSessionId: "linked-photo-session");
            string targetNodeId = Guid.NewGuid().ToString("D");
            AppConfig config = CreateConfig(directory, targetNodeId);
            var handler = new BackupProtocolHandler(
                verified: true,
                targetNodeId,
                config.NodeId,
                uploadPhotos: true);
            using var client = new HttpClient(handler);
            using var store = new RecordingTransferQueueStore(databasePath);
            using (var service = new RecordingTransferService(
                       store,
                       database,
                       () => config,
                       client,
                       nodeInfoResolver: (_, _) =>
                           Task.FromResult<PackingProofNodeInfo?>(
                               CreateHost(targetNodeId)),
                       photoStore: photoStore))
            {
                service.RequestCompletedPhotosScan();
                Assert.Equal(
                    0,
                    await service.ProcessReadyOnceAsync(
                        TestContext.Current.CancellationToken));

                database.MarkVideoUploaded(videoRecordId, 42);
                service.RequestCompletedPhotosScan();
                Assert.Equal(
                    1,
                    await service.ProcessReadyOnceAsync(
                        TestContext.Current.CancellationToken));
            }

            Assert.True(handler.SawPhotoUpload);
            Assert.Equal(
                video.SourceSessionId,
                handler.ReceivedPhotoRecordingSessionId);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task UnapprovedHostDoesNotQueueOrAbandonLocalRecordings()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            string videoPath = Path.Combine(directory, "video.mp4");
            await File.WriteAllBytesAsync(
                videoPath,
                new byte[128],
                TestContext.Current.CancellationToken);
            using var database = new VideoDatabase(databasePath);
            long recordId = database.InsertVideoRecord(
                "WAITING-APPROVAL",
                "发货",
                "",
                "",
                videoPath,
                DateTime.Now.AddMinutes(-1));
            database.UpdateVideoRecordOnStop(
                recordId,
                DateTime.Now,
                30,
                128,
                "手动");
            string targetNodeId = Guid.NewGuid().ToString("D");
            AppConfig config = CreateConfig(directory, targetNodeId);
            config.LastKnownHostAccessKey = "";
            config.LastKnownHostBackupAuthVersion = 0;
            config.RecordingHostApprovalPending = true;
            config.RecordingHostApprovalRequestedAtUtc = DateTime.UtcNow;
            using var store = new RecordingTransferQueueStore(databasePath);
            using var service = new RecordingTransferService(
                store,
                database,
                () => config,
                nodeInfoResolver: (_, _) =>
                    throw new InvalidOperationException("未授权时不应探测主机"));

            Assert.Equal(0, service.EnqueueCompletedRecordings());
            Assert.Equal(
                0,
                await service.ProcessReadyOnceAsync(
                    TestContext.Current.CancellationToken));
            RecordingTransferSummary summary = store.GetSummary();
            Assert.Equal(0, summary.PendingCount);
            Assert.Equal(0, summary.FailedCount);
            Assert.Equal(0, summary.AbandonedCount);
            Assert.Equal(
                HostConnectionState.AwaitingApproval,
                service.GetHostHealth().State);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task ExpiredHostApprovalRequestStopsWaitingAndRequiresReconnect()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            using var database = new VideoDatabase(databasePath);
            string targetNodeId = Guid.NewGuid().ToString("D");
            AppConfig config = CreateConfig(directory, targetNodeId);
            config.LastKnownHostAccessKey = "";
            config.LastKnownHostBackupAuthVersion = 0;
            config.RecordingHostApprovalPending = true;
            config.RecordingHostApprovalRequestedAtUtc =
                DateTime.UtcNow - RecordingHostApprovalPolicy.PendingLifetime
                    - TimeSpan.FromSeconds(1);
            config.LastRecordingHostApprovalFailureCode =
                nameof(BackupDeviceEnrollmentFailureKind.TimedOut);
            using var store = new RecordingTransferQueueStore(databasePath);
            using var service = new RecordingTransferService(
                store,
                database,
                () => config,
                nodeInfoResolver: (_, _) =>
                    throw new InvalidOperationException("过期等待不应探测主机"));

            Assert.Equal(
                0,
                await service.ProcessReadyOnceAsync(
                    TestContext.Current.CancellationToken));

            RecordingTransferHostHealth health = service.GetHostHealth();
            Assert.Equal(HostConnectionState.Offline, health.State);
            Assert.Contains("需要重新连接备份主机", health.Reason);
            Assert.Contains("超时", health.Reason);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task PausedUpload_StopsAtChunkBoundaryAndResumesFromSavedOffset()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            string videoPath = Path.Combine(directory, "pause-resume.mp4");
            const int fileSize = 256 * 1024;
            await File.WriteAllBytesAsync(
                videoPath,
                Enumerable.Repeat((byte)0x5A, fileSize).ToArray(),
                TestContext.Current.CancellationToken);
            using var database = new VideoDatabase(databasePath);
            long recordId = database.InsertVideoRecord(
                "PAUSE-RESUME",
                "发货",
                "h264",
                "test-fixture",
                videoPath,
                DateTime.Now.AddMinutes(-1));
            database.UpdateVideoRecordOnStop(
                recordId,
                DateTime.Now,
                30,
                fileSize,
                "手动");

            string targetNodeId = Guid.NewGuid().ToString("D");
            AppConfig config = CreateConfig(directory, targetNodeId);
            int pausedAfterChunk = 0;
            var handler = new BackupProtocolHandler(
                verified: true,
                targetNodeId,
                config.NodeId,
                chunkSize: 64 * 1024,
                chunkUploaded: offset =>
                {
                    if (offset > 0
                        && Interlocked.Exchange(ref pausedAfterChunk, 1) == 0)
                    {
                        config.RecordingUploadPaused = true;
                    }
                });
            using var client = new HttpClient(handler);
            using var store = new RecordingTransferQueueStore(databasePath);
            using var service = new RecordingTransferService(
                store,
                database,
                () => config,
                client,
                (_, _) => Task.FromResult<PackingProofNodeInfo?>(CreateHost(targetNodeId)));
            Assert.Equal(1, service.EnqueueCompletedRecordings());

            Assert.Equal(
                1,
                await service.ProcessReadyOnceAsync(
                    TestContext.Current.CancellationToken));
            RecordingTransferTask paused = Assert.Single(store.GetReady(DateTime.UtcNow));
            RecordingTransferSummary pausedSummary = store.GetSummary();
            Assert.Equal(RecordingTransferStates.Pending, paused.State);
            Assert.Equal(64 * 1024, paused.ServerOffset);
            Assert.Equal(RecordingTransferFailureKinds.PausedByUser, paused.FailureKind);
            Assert.Equal(0, pausedSummary.FailedCount);
            Assert.Equal(0, pausedSummary.AbandonedCount);
            Assert.Equal(0, pausedSummary.UploadingCount);
            Assert.Equal(HostConnectionState.PausedByUser, service.GetHostHealth().State);
            RecordingTransferManagementData management = store.GetManagementData(
                DateTimeOffset.UtcNow.AddDays(-1),
                DateTimeOffset.UtcNow.AddDays(1));
            RecordingTransferManagementTaskRow pausedRow =
                Assert.IsType<RecordingTransferManagementTaskRow>(
                    management.PausedUpload);
            Assert.Equal(paused.Id, pausedRow.TaskId);
            Assert.Equal(64 * 1024, pausedRow.SentBytes);
            Assert.Null(management.CurrentUpload);
            Assert.True(File.Exists(videoPath));

            config.RecordingUploadPaused = false;
            service.SetUploadPaused(false);
            Assert.Equal(
                1,
                await service.ProcessReadyOnceAsync(
                    TestContext.Current.CancellationToken));

            RecordingTransferTask uploaded = Assert.Single(
                store.GetUploadedWithLocalCache());
            Assert.Equal(RecordingTransferStates.Uploaded, uploaded.State);
            Assert.Equal(fileSize, handler.ReceivedBytes);
            Assert.True(uploaded.ServerOffset >= fileSize);
            Assert.Equal(HostConnectionState.Online, service.GetHostHealth().State);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task PausedUploadAfterRestartDoesNotProcessQueuedTasks()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            using var database = new VideoDatabase(databasePath);
            string targetNodeId = Guid.NewGuid().ToString("D");
            AppConfig config = CreateConfig(directory, targetNodeId);
            config.RecordingUploadPaused = true;
            string persisted = JsonSerializer.Serialize(config);
            AppConfig restored = Assert.IsType<AppConfig>(
                JsonSerializer.Deserialize<AppConfig>(persisted));
            using var store = new RecordingTransferQueueStore(databasePath);
            Assert.True(store.Enqueue(
                1,
                Path.Combine(directory, "waiting.mp4"),
                "pause-session",
                targetNodeId,
                config.LastKnownHostAddress,
                DateTime.UtcNow));
            using var service = new RecordingTransferService(
                store,
                database,
                () => restored,
                nodeInfoResolver: (_, _) =>
                    throw new InvalidOperationException("暂停时不应探测主机"));

            Assert.Equal(
                0,
                await service.ProcessReadyOnceAsync(
                    TestContext.Current.CancellationToken));
            Assert.Single(store.GetReady(DateTime.UtcNow));
            Assert.Equal(HostConnectionState.PausedByUser, service.GetHostHealth().State);
            Assert.Equal(1, store.GetSummary().PendingCount);
            Assert.Equal(0, store.GetSummary().FailedCount);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task Dispose_DefersOwnedResourcesUntilActiveTransferExits()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            string videoPath = Path.Combine(directory, "video.mp4");
            await File.WriteAllBytesAsync(videoPath, new byte[4096], TestContext.Current.CancellationToken);
            using var database = new VideoDatabase(databasePath);
            long recordId = database.InsertVideoRecord("DISPOSE-RACE", "发货", "", "", videoPath, DateTime.Now.AddMinutes(-1));
            database.UpdateVideoRecordOnStop(recordId, DateTime.Now, 30, 4096, "手动");

            string targetNodeId = Guid.NewGuid().ToString("D");
            AppConfig config = CreateConfig(directory, targetNodeId);
            var resolverStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseResolver = new TaskCompletionSource<PackingProofNodeInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var store = new RecordingTransferQueueStore(databasePath);
            var service = new RecordingTransferService(
                store,
                database,
                () => config,
                nodeInfoResolver: (_, _) =>
                {
                    resolverStarted.TrySetResult();
                    return releaseResolver.Task;
                })
            {
                ShutdownWaitTimeout = TimeSpan.FromMilliseconds(50)
            };
            service.EnqueueCompletedRecordings();

            Task<int> processing = service.ProcessReadyOnceAsync(TestContext.Current.CancellationToken);
            await resolverStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            service.Dispose();

            Assert.False(service.ResourcesDisposedForTesting);
            Assert.Equal(1, store.GetSummary().PendingCount);

            releaseResolver.TrySetResult(null);
            Assert.Equal(
                1,
                await processing.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.True(SpinWait.SpinUntil(() => service.ResourcesDisposedForTesting, TimeSpan.FromSeconds(10)));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void QueueStore_RecoversUploadingTaskAfterRestart()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            using (var database = new VideoDatabase(databasePath)) { }
            using (var store = new RecordingTransferQueueStore(databasePath))
            {
                Assert.True(store.Enqueue(
                    1,
                    Path.Combine(directory, "video.mp4"),
                    "session-1",
                    Guid.NewGuid().ToString("D"),
                    "http://127.0.0.1:5280",
                    DateTime.UtcNow));
                RecordingTransferTask task = Assert.Single(store.GetReady(DateTime.UtcNow));
                store.MarkUploading(task.Id, 1024, DateTime.UtcNow);
            }

            using var reopened = new RecordingTransferQueueStore(databasePath);
            reopened.RecoverInterrupted(DateTime.UtcNow);
            RecordingTransferTask recovered = Assert.Single(reopened.GetReady(DateTime.UtcNow));
            Assert.Equal(RecordingTransferStates.Pending, recovered.State);
            Assert.Equal(1024, recovered.ServerOffset);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void QueueIncludesCompletedRecordingsFromBeforeWorkstationActivation()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            string oldPath = Path.Combine(directory, "old.mp4");
            string newPath = Path.Combine(directory, "new.mp4");
            File.WriteAllBytes(oldPath, new byte[128]);
            File.WriteAllBytes(newPath, new byte[128]);
            using var database = new VideoDatabase(databasePath);
            long oldRecordId = database.InsertVideoRecord(
                "OLD-HOST-RECORDING",
                "发货",
                "",
                "",
                oldPath,
                DateTime.Now.AddMinutes(-20));
            database.UpdateVideoRecordOnStop(oldRecordId, DateTime.Now.AddMinutes(-19), 60, 128, "手动");
            long newRecordId = database.InsertVideoRecord(
                "NEW-WORKSTATION-RECORDING",
                "发货",
                "",
                "",
                newPath,
                DateTime.Now.AddMinutes(-5));
            database.UpdateVideoRecordOnStop(newRecordId, DateTime.Now.AddMinutes(-4), 60, 128, "手动");

            string targetNodeId = Guid.NewGuid().ToString("D");
            AppConfig config = CreateConfig(directory, targetNodeId);
            config.RecordingWorkstationActivatedAtUtc = DateTime.UtcNow.AddMinutes(-10);
            var store = new RecordingTransferQueueStore(databasePath);
            using (var service = new RecordingTransferService(store, database, () => config))
            {
                Assert.Equal(2, service.EnqueueCompletedRecordings());
            }

            using var reopened = new RecordingTransferQueueStore(databasePath);
            RecordingTransferTask[] queued = reopened.GetReady(
                    DateTime.UtcNow,
                    limit: 10)
                .ToArray();
            Assert.Equal(
                [oldRecordId, newRecordId],
                queued.Select(task => task.LocalVideoRecordId).OrderBy(id => id));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void EnqueueStillFindsNewRecordingsWhenQueueScanLimitIsReached()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            string targetNodeId = Guid.NewGuid().ToString("D");
            AppConfig config = CreateConfig(directory, targetNodeId);
            using var database = new VideoDatabase(databasePath);
            using var store = new RecordingTransferQueueStore(databasePath);

            const int total = 505;
            DateTime start = DateTime.Now.AddMinutes(-total);
            for (int i = 1; i <= total; i++)
            {
                string videoPath = Path.Combine(directory, $"video-{i:D4}.mp4");
                File.WriteAllBytes(videoPath, new byte[128]);
                long recordId = database.InsertVideoRecord(
                    $"TRACK-{i:D4}",
                    "发货",
                    "",
                    "",
                    videoPath,
                    start.AddMinutes(i));
                database.UpdateVideoRecordOnStop(
                    recordId,
                    start.AddMinutes(i + 1),
                    60,
                    128,
                    "手动");
                if (i <= 500)
                {
                    store.Enqueue(
                        recordId,
                        videoPath,
                        $"{config.NodeId}:{recordId}",
                        targetNodeId,
                        "http://127.0.0.1:5280",
                        DateTime.UtcNow);
                }
            }

            using (var service = new RecordingTransferService(store, database, () => config))
            {
                Assert.Equal(total - 500, service.EnqueueCompletedRecordings());
            }

            using var reopened = new RecordingTransferQueueStore(databasePath);
            Assert.Equal(total, reopened.GetSummary().PendingCount);
            RecordingTransferTask[] pending = reopened.GetReady(DateTime.UtcNow, limit: total + 10).ToArray();
            Assert.Equal(
                Enumerable.Range(501, total - 500),
                pending
                    .Where(task => task.LocalVideoRecordId > 500)
                    .Select(task => (int)task.LocalVideoRecordId)
                    .OrderBy(id => id));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void MissingOldFilesDoNotStarveNewRecordingsFromTransferQueue()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            string targetNodeId = Guid.NewGuid().ToString("D");
            AppConfig config = CreateConfig(directory, targetNodeId);
            using var database = new VideoDatabase(databasePath);
            var store = new RecordingTransferQueueStore(databasePath);

            DateTime start = DateTime.Now.AddHours(-2);
            for (int i = 0; i < 500; i++)
            {
                string missingPath = Path.Combine(directory, $"missing-{i:D4}.mp4");
                long missingId = database.InsertVideoRecord(
                    $"MISSING-{i:D4}",
                    "发货",
                    "",
                    "",
                    missingPath,
                    start.AddSeconds(i));
                database.UpdateVideoRecordOnStop(
                    missingId,
                    start.AddSeconds(i + 1),
                    60,
                    128,
                    "手动");
            }

            string currentPath = Path.Combine(directory, "current.mp4");
            File.WriteAllBytes(currentPath, new byte[128]);
            long currentId = database.InsertVideoRecord(
                "CURRENT",
                "发货",
                "",
                "",
                currentPath,
                start.AddHours(1));
            database.UpdateVideoRecordOnStop(
                currentId,
                start.AddHours(1).AddMinutes(1),
                60,
                128,
                "手动");

            using (var service = new RecordingTransferService(store, database, () => config))
            {
                Assert.Equal(1, service.EnqueueCompletedRecordings());
            }

            using var reopened = new RecordingTransferQueueStore(databasePath);
            RecordingTransferTask queued = Assert.Single(reopened.GetReady(DateTime.UtcNow));
            Assert.Equal(currentId, queued.LocalVideoRecordId);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void NewRecordingIsQueuedAfterAnEarlierScanReachedTheEnd()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            string targetNodeId = Guid.NewGuid().ToString("D");
            AppConfig config = CreateConfig(directory, targetNodeId);
            using var database = new VideoDatabase(databasePath);
            var store = new RecordingTransferQueueStore(databasePath);

            DateTime start = DateTime.Now.AddHours(-2);
            for (int i = 0; i < 500; i++)
            {
                string missingPath = Path.Combine(directory, $"missing-{i:D4}.mp4");
                long missingId = database.InsertVideoRecord(
                    $"MISSING-{i:D4}",
                    "发货",
                    "",
                    "",
                    missingPath,
                    start.AddSeconds(i));
                database.UpdateVideoRecordOnStop(
                    missingId,
                    start.AddSeconds(i + 1),
                    60,
                    128,
                    "手动");
            }

            using var service = new RecordingTransferService(
                store,
                database,
                () => config);
            Assert.Equal(0, service.EnqueueCompletedRecordings());

            string currentPath = Path.Combine(directory, "current.mp4");
            File.WriteAllBytes(currentPath, new byte[128]);
            long currentId = database.InsertVideoRecord(
                "CURRENT-AFTER-SCAN",
                "发货",
                "",
                "",
                currentPath,
                start.AddHours(1));
            database.UpdateVideoRecordOnStop(
                currentId,
                start.AddHours(1).AddMinutes(1),
                60,
                128,
                "手动");

            Assert.Equal(1, service.EnqueueCompletedRecordings());
            RecordingTransferTask queued =
                Assert.Single(store.GetReady(DateTime.UtcNow));
            Assert.Equal(currentId, queued.LocalVideoRecordId);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void RetryRechecksARecordingWhoseFileReappears()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            string videoPath = Path.Combine(directory, "reappearing.mp4");
            AppConfig config = CreateConfig(
                directory,
                Guid.NewGuid().ToString("D"));
            using var database = new VideoDatabase(databasePath);
            long recordId = database.InsertVideoRecord(
                "REAPPEARING",
                "发货",
                "",
                "",
                videoPath,
                DateTime.Now.AddMinutes(-1));
            database.UpdateVideoRecordOnStop(
                recordId,
                DateTime.Now,
                60,
                128,
                "手动");
            var store = new RecordingTransferQueueStore(databasePath);
            using var service = new RecordingTransferService(
                store,
                database,
                () => config);

            Assert.Equal(0, service.EnqueueCompletedRecordings());
            File.WriteAllBytes(videoPath, new byte[128]);
            service.RetryNow();

            Assert.Equal(1, service.EnqueueCompletedRecordings());
            Assert.Equal(
                recordId,
                Assert.Single(store.GetReady(DateTime.UtcNow))
                    .LocalVideoRecordId);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void CompletionEventQueuesNewRecordingWithoutRescanningMissingRows()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            AppConfig config = CreateConfig(
                directory,
                Guid.NewGuid().ToString("D"));
            using var database = new VideoDatabase(databasePath);
            DateTime start = DateTime.Now.AddHours(-4);
            for (int i = 0; i < 5001; i++)
            {
                long recordId = database.InsertVideoRecord(
                    $"MISSING-{i:D4}",
                    "发货",
                    "",
                    "",
                    Path.Combine(directory, $"missing-{i:D4}.mp4"),
                    start.AddSeconds(i));
                database.UpdateVideoRecordOnStop(
                    recordId,
                    start.AddSeconds(i + 1),
                    60,
                    128,
                    "手动");
            }

            var store = new RecordingTransferQueueStore(databasePath);
            using var service = new RecordingTransferService(
                store,
                database,
                () => config);

            Assert.Equal(0, service.EnqueueCompletedRecordings());

            string currentPath = Path.Combine(directory, "current.mp4");
            File.WriteAllBytes(currentPath, new byte[128]);
            long currentId = database.InsertVideoRecord(
                "CURRENT-AFTER-FULL-RESCAN",
                "发货",
                "",
                "",
                currentPath,
                start.AddHours(2));
            database.UpdateVideoRecordOnStop(
                currentId,
                start.AddHours(2).AddMinutes(1),
                60,
                128,
                "手动");

            service.RequestEnqueueCompletedRecording(currentId);
            Assert.Equal(1, service.ProcessCompletedRecordingEvents());
            Assert.Equal(
                currentId,
                Assert.Single(store.GetReady(DateTime.UtcNow))
                    .LocalVideoRecordId);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void DeferredRecordingRechecksRotateAcrossAllMissingRows()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            AppConfig config = CreateConfig(
                directory,
                Guid.NewGuid().ToString("D"));
            using var database = new VideoDatabase(databasePath);
            var missingPaths = new List<string>();
            DateTime start = DateTime.Now.AddHours(-2);
            for (int i = 0; i < 33; i++)
            {
                string path = Path.Combine(directory, $"missing-{i:D2}.mp4");
                missingPaths.Add(path);
                long recordId = database.InsertVideoRecord(
                    $"MISSING-{i:D2}",
                    "发货",
                    "",
                    "",
                    path,
                    start.AddSeconds(i));
                database.UpdateVideoRecordOnStop(
                    recordId,
                    start.AddSeconds(i + 1),
                    60,
                    128,
                    "手动");
            }

            var store = new RecordingTransferQueueStore(databasePath);
            using var service = new RecordingTransferService(
                store,
                database,
                () => config);
            Assert.Equal(0, service.EnqueueCompletedRecordings());

            for (int i = 0; i < 32; i++)
                File.WriteAllBytes(missingPaths[i], new byte[128]);
            long currentA = InsertCompletedVideo(
                database,
                directory,
                "CURRENT-A",
                start.AddHours(1));
            service.RequestEnqueueCompletedRecording(currentA);
            Assert.Equal(33, service.ProcessCompletedRecordingEvents());

            File.WriteAllBytes(missingPaths[32], new byte[128]);
            long currentB = InsertCompletedVideo(
                database,
                directory,
                "CURRENT-B",
                start.AddHours(2));
            service.RequestEnqueueCompletedRecording(currentB);
            Assert.Equal(2, service.ProcessCompletedRecordingEvents());

            Assert.Equal(35, store.GetSummary().PendingCount);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void CompletedRecordingIsQueuedAfterHostIsBoundLater()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            string videoPath = Path.Combine(directory, "recorded-before-binding.mp4");
            File.WriteAllBytes(videoPath, new byte[128]);
            using var database = new VideoDatabase(databasePath);
            long recordId = database.InsertVideoRecord(
                "LATE-BOUND-RECORDING",
                "发货",
                "",
                "",
                videoPath,
                DateTime.Now.AddMinutes(-1));
            database.UpdateVideoRecordOnStop(
                recordId,
                DateTime.Now,
                60,
                new FileInfo(videoPath).Length,
                "手动");

            AppConfig config = CreateConfig(directory, Guid.NewGuid().ToString("D"));
            config.LastKnownHostNodeId = "";
            config.LastKnownHostAddress = "";
            config.LastKnownHostAccessKey = "";
            using var store = new RecordingTransferQueueStore(databasePath);
            using var service = new RecordingTransferService(store, database, () => config);

            Assert.Equal(0, service.EnqueueCompletedRecordings());
            Assert.Empty(store.GetReady(DateTime.UtcNow));
            Assert.True(File.Exists(videoPath));

            string targetNodeId = Guid.NewGuid().ToString("D");
            config.LastKnownHostNodeId = targetNodeId;
            config.LastKnownHostAddress = "http://127.0.0.1:5280";
            config.LastKnownHostAccessKey = "0123456789abcdef0123456789abcdef";
            config.LastKnownHostBackupAuthVersion = BackupRequestAuthentication.CurrentVersion;

            Assert.Equal(1, service.EnqueueCompletedRecordings());
            RecordingTransferTask queued = Assert.Single(store.GetReady(DateTime.UtcNow));
            Assert.Equal(recordId, queued.LocalVideoRecordId);
            Assert.Equal(targetNodeId, queued.TargetNodeId);
            Assert.True(File.Exists(videoPath));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task Transfer_OnlyMarksUploadedAfterVerifiedResponse()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            string videoPath = Path.Combine(directory, "video.mp4");
            await File.WriteAllBytesAsync(
                videoPath,
                Enumerable.Range(0, 10000).Select(i => (byte)(i % 251)).ToArray(),
                TestContext.Current.CancellationToken);
            long recordId;
            using var database = new VideoDatabase(databasePath);
            recordId = database.InsertVideoRecord("TRACK-1", "退货", "", "", videoPath, DateTime.Now.AddMinutes(-1));
            database.UpdateVideoRecordOnStop(
                recordId,
                DateTime.Now,
                60,
                new FileInfo(videoPath).Length,
                "手动",
                videoCodec: "h265");

            string targetNodeId = Guid.NewGuid().ToString("D");
            var config = CreateConfig(directory, targetNodeId);
            var handler = new BackupProtocolHandler(
                verified: true,
                targetNodeId,
                config.NodeId,
                uploadVideoCodec: true);
            using var client = new HttpClient(handler);
            var store = new RecordingTransferQueueStore(databasePath);
            using (var service = new RecordingTransferService(
                       store,
                       database,
                       () => config,
                       client,
                       (_, _) => Task.FromResult<PackingProofNodeInfo?>(CreateHost(targetNodeId))))
            {
                Assert.Equal(1, service.EnqueueCompletedRecordings());
                Assert.Equal(
                    1,
                    await service.ProcessReadyOnceAsync(TestContext.Current.CancellationToken));
            }

            using var reopened = new RecordingTransferQueueStore(databasePath);
            RecordingTransferTask uploaded = Assert.Single(reopened.GetUploadedWithLocalCache());
            Assert.Equal(42, uploaded.RemoteVideoRecordId);
            Assert.True(File.Exists(videoPath));
            Assert.True(handler.SawSignedAuthentication);
            Assert.True(handler.SawPcSource);
            Assert.Equal("退货", handler.ReceivedMode);
            Assert.Equal("h265", handler.ReceivedVideoCodec);
            Assert.Equal(new FileInfo(videoPath).Length, handler.ReceivedBytes);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task Transfer_ResolvesMovedHostByNodeIdAndPersistsCurrentAddress()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            string videoPath = Path.Combine(directory, "video.mp4");
            await File.WriteAllBytesAsync(
                videoPath,
                new byte[8192],
                TestContext.Current.CancellationToken);
            using var database = new VideoDatabase(databasePath);
            long recordId = database.InsertVideoRecord(
                "MOVED-HOST-TRACK",
                "发货",
                "",
                "",
                videoPath,
                DateTime.Now.AddMinutes(-1));
            database.UpdateVideoRecordOnStop(recordId, DateTime.Now, 30, 8192, "手动");

            string targetNodeId = Guid.NewGuid().ToString("D");
            AppConfig config = CreateConfig(directory, targetNodeId);
            string oldAddress = config.LastKnownHostAddress;
            const string NewAddress = "http://127.0.0.2:5280";
            PackingProofNodeInfo? changedHost = null;
            var handler = new BackupProtocolHandler(verified: true, targetNodeId, config.NodeId);
            using var client = new HttpClient(handler);
            var store = new RecordingTransferQueueStore(databasePath);
            using (var service = new RecordingTransferService(
                       store,
                       database,
                       () => config,
                       client,
                       hostResolver: (nodeId, address, _, _) =>
                       {
                           Assert.Equal(targetNodeId, nodeId);
                           Assert.Equal(oldAddress, address);
                           return Task.FromResult<PackingProofNodeInfo?>(
                               CreateHost(targetNodeId, NewAddress));
                       },
                       hostAddressChanged: node => changedHost = node))
            {
                Assert.Equal(1, service.EnqueueCompletedRecordings());
                Assert.Equal(
                    1,
                    await service.ProcessReadyOnceAsync(TestContext.Current.CancellationToken));
            }

            Assert.NotNull(changedHost);
            Assert.Equal(NewAddress, changedHost.Address);
            using var reopened = new RecordingTransferQueueStore(databasePath);
            RecordingTransferTask uploaded = Assert.Single(reopened.GetUploadedWithLocalCache());
            Assert.Equal(targetNodeId, uploaded.TargetNodeId);
            Assert.Equal(NewAddress, uploaded.TargetAddress);
            Assert.True(File.Exists(videoPath));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task Transfer_KeepsLocalFileWhenHostDoesNotVerify()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            string videoPath = Path.Combine(directory, "video.mp4");
            await File.WriteAllBytesAsync(
                videoPath,
                new byte[8192],
                TestContext.Current.CancellationToken);
            using var database = new VideoDatabase(databasePath);
            long recordId = database.InsertVideoRecord("TRACK-2", "发货", "", "", videoPath, DateTime.Now.AddMinutes(-1));
            database.UpdateVideoRecordOnStop(recordId, DateTime.Now, 60, 8192, "手动");

            string targetNodeId = Guid.NewGuid().ToString("D");
            var config = CreateConfig(directory, targetNodeId);
            using var client = new HttpClient(new BackupProtocolHandler(verified: false));
            var store = new RecordingTransferQueueStore(databasePath);
            using (var service = new RecordingTransferService(
                       store,
                       database,
                       () => config,
                       client,
                       (_, _) => Task.FromResult<PackingProofNodeInfo?>(CreateHost(targetNodeId))))
            {
                service.EnqueueCompletedRecordings();
                await service.ProcessReadyOnceAsync(TestContext.Current.CancellationToken);
            }

            using var reopened = new RecordingTransferQueueStore(databasePath);
            RecordingTransferSummary summary = reopened.GetSummary();
            Assert.Equal(0, summary.FailedCount);
            Assert.Equal(1, summary.AbandonedCount);
            Assert.Contains("未明确确认", summary.LastError);
            Assert.True(File.Exists(videoPath));
            Assert.Empty(reopened.GetUploadedWithLocalCache());
            Assert.Empty(reopened.GetReady(DateTime.UtcNow));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task Transfer_LeavesTaskPendingAndFileUntouchedWhenHostIsOffline()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            string videoPath = Path.Combine(directory, "video.mp4");
            await File.WriteAllBytesAsync(
                videoPath,
                new byte[4096],
                TestContext.Current.CancellationToken);
            using var database = new VideoDatabase(databasePath);
            long recordId = database.InsertVideoRecord("TRACK-3", "发货", "", "", videoPath, DateTime.Now.AddMinutes(-1));
            database.UpdateVideoRecordOnStop(recordId, DateTime.Now, 30, 4096, "手动");

            string targetNodeId = Guid.NewGuid().ToString("D");
            var config = CreateConfig(directory, targetNodeId);
            using var client = new HttpClient(new BackupProtocolHandler(verified: true));
            var store = new RecordingTransferQueueStore(databasePath);
            using (var service = new RecordingTransferService(
                       store,
                       database,
                       () => config,
                       client,
                       (_, _) => Task.FromResult<PackingProofNodeInfo?>(null)))
            {
                service.EnqueueCompletedRecordings();
                await service.ProcessReadyOnceAsync(TestContext.Current.CancellationToken);
                Assert.Equal(
                    HostConnectionState.Offline,
                    service.GetHostHealth().State);
            }

            using var reopened = new RecordingTransferQueueStore(databasePath);
            RecordingTransferSummary summary = reopened.GetSummary();
            Assert.Equal(1, summary.PendingCount);
            Assert.Equal(0, summary.FailedCount);
            Assert.Equal(0, summary.AbandonedCount);
            RecordingTransferTask pending = Assert.Single(reopened.GetReady(DateTime.UtcNow));
            Assert.Equal(0, pending.RetryCount);
            Assert.True(File.Exists(videoPath));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task HostOfflineCircuitPausesQueueWithoutFailingEveryTask()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            using var database = new VideoDatabase(databasePath);
            for (int index = 1; index <= 2; index++)
            {
                string path = Path.Combine(directory, $"video-{index}.mp4");
                await File.WriteAllBytesAsync(
                    path,
                    new byte[4096],
                    TestContext.Current.CancellationToken);
                long recordId = database.InsertVideoRecord(
                    $"OFFLINE-{index}",
                    "发货",
                    "",
                    "",
                    path,
                    DateTime.Now.AddMinutes(-index));
                database.UpdateVideoRecordOnStop(
                    recordId,
                    DateTime.Now,
                    30,
                    4096,
                    "手动");
            }

            var config = CreateConfig(directory, Guid.NewGuid().ToString("D"));
            using var store = new RecordingTransferQueueStore(databasePath);
            using var service = new RecordingTransferService(
                store,
                database,
                () => config,
                nodeInfoResolver: (_, _) =>
                    Task.FromResult<PackingProofNodeInfo?>(null));
            Assert.Equal(2, service.EnqueueCompletedRecordings());

            int processed = await service.ProcessReadyOnceAsync(
                TestContext.Current.CancellationToken);

            Assert.Equal(1, processed);
            Assert.Equal(
                HostConnectionState.Offline,
                service.GetHostHealth().State);
            RecordingTransferSummary summary = store.GetSummary();
            Assert.Equal(2, summary.PendingCount);
            Assert.Equal(0, summary.FailedCount);
            RecordingTransferTask[] pending = store
                .GetReady(DateTime.UtcNow.AddDays(1))
                .ToArray();
            Assert.Equal(2, pending.Length);
            Assert.All(pending, task => Assert.Equal(0, task.RetryCount));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task HostStorageBackpressurePausesQueueAndRespectsRetryAfter()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            string videoPath = Path.Combine(directory, "video.mp4");
            await File.WriteAllBytesAsync(
                videoPath,
                new byte[4096],
                TestContext.Current.CancellationToken);
            using var database = new VideoDatabase(databasePath);
            long recordId = database.InsertVideoRecord(
                "STORAGE-BUSY",
                "发货",
                "",
                "",
                videoPath,
                DateTime.Now.AddMinutes(-1));
            database.UpdateVideoRecordOnStop(
                recordId,
                DateTime.Now,
                30,
                4096,
                "手动");
            string nodeId = Guid.NewGuid().ToString("D");
            AppConfig config = CreateConfig(directory, nodeId);
            using var client = new HttpClient(new BackupProtocolHandler(
                verified: true,
                storageUnavailable: true));
            using var store = new RecordingTransferQueueStore(databasePath);
            using var service = new RecordingTransferService(
                store,
                database,
                () => config,
                client,
                (_, _) => Task.FromResult<PackingProofNodeInfo?>(CreateHost(nodeId)));
            Assert.Equal(1, service.EnqueueCompletedRecordings());

            DateTimeOffset before = DateTimeOffset.UtcNow;
            Assert.Equal(
                1,
                await service.ProcessReadyOnceAsync(
                    TestContext.Current.CancellationToken));

            RecordingTransferHostHealth health = service.GetHostHealth();
            Assert.Equal(HostConnectionState.StorageBlocked, health.State);
            Assert.InRange(
                health.NextProbeAt!.Value - before,
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(9));
            RecordingTransferSummary summary = store.GetSummary();
            Assert.Equal(1, summary.PendingCount);
            Assert.Equal(0, summary.FailedCount);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task ChangingConfiguredHostDoesNotRetargetExistingTask()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            string videoPath = Path.Combine(directory, "video.mp4");
            await File.WriteAllBytesAsync(
                videoPath,
                new byte[4096],
                TestContext.Current.CancellationToken);
            using var database = new VideoDatabase(databasePath);
            long recordId = database.InsertVideoRecord(
                "BOUND-HOST-TRACK",
                "发货",
                "",
                "",
                videoPath,
                DateTime.Now.AddMinutes(-1));
            database.UpdateVideoRecordOnStop(recordId, DateTime.Now, 30, 4096, "手动");

            string originalNodeId = Guid.NewGuid().ToString("D");
            AppConfig config = CreateConfig(directory, originalNodeId);
            var store = new RecordingTransferQueueStore(databasePath);
            using (var service = new RecordingTransferService(store, database, () => config))
            {
                Assert.Equal(1, service.EnqueueCompletedRecordings());
                config.LastKnownHostNodeId = Guid.NewGuid().ToString("D");
                await service.ProcessReadyOnceAsync(TestContext.Current.CancellationToken);
            }

            using var reopened = new RecordingTransferQueueStore(databasePath);
            RecordingTransferSummary summary = reopened.GetSummary();
            Assert.Equal(0, summary.FailedCount);
            Assert.Equal(1, summary.AbandonedCount);
            Assert.Contains("备份主机与当前配置不一致", summary.LastError);
            Assert.Empty(reopened.GetReady(DateTime.UtcNow.AddMinutes(10)));
            Assert.True(File.Exists(videoPath));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void CacheCleanupStatePreservesDuplicateOrderHistory()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            string videoPath = Path.Combine(directory, "video.mp4");
            File.WriteAllBytes(videoPath, new byte[128]);
            using var database = new VideoDatabase(databasePath);
            long recordId = database.InsertVideoRecord(
                "DUPLICATE-TRACK",
                "发货",
                "",
                "",
                videoPath,
                DateTime.Now.AddMinutes(-2));
            database.UpdateVideoRecordOnStop(recordId, DateTime.Now, 60, 128, "手动");
            database.MarkVideoUploaded(recordId, 88);
            File.Delete(videoPath);
            database.MarkVideoCacheDeleted(recordId, 88);

            Assert.True(database.OrderIdExistsRecent("DUPLICATE-TRACK"));
            VideoRecord record = database.GetVideoById(recordId);
            Assert.NotNull(record);
            Assert.False(record.IsDeleted);
            Assert.Equal("Remote", record.StorageState);
            Assert.Equal(88, record.RemoteVideoRecordId);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void CleanupCandidatesContainOnlyVerifiedUploadedTasks()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            using (var database = new VideoDatabase(databasePath)) { }
            using var store = new RecordingTransferQueueStore(databasePath);
            string nodeId = Guid.NewGuid().ToString("D");
            store.Enqueue(1, Path.Combine(directory, "pending.mp4"), "pending", nodeId, "host", DateTime.UtcNow);
            store.Enqueue(2, Path.Combine(directory, "failed.mp4"), "failed", nodeId, "host", DateTime.UtcNow);
            store.Enqueue(3, Path.Combine(directory, "uploaded.mp4"), "uploaded", nodeId, "host", DateTime.UtcNow);
            RecordingTransferTask[] tasks = store.GetReady(DateTime.UtcNow).ToArray();
            store.MarkFailed(tasks.Single(task => task.LocalVideoRecordId == 2).Id, 1, "offline", DateTime.UtcNow.AddMinutes(1), DateTime.UtcNow);
            store.MarkUploaded(tasks.Single(task => task.LocalVideoRecordId == 3).Id, 99, DateTime.UtcNow);

            RecordingTransferTask candidate = Assert.Single(store.GetUploadedWithLocalCache());
            Assert.Equal(3, candidate.LocalVideoRecordId);
            Assert.Equal(99, candidate.RemoteVideoRecordId);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void CacheCleanupCandidateBatch_IsBoundedAndSkipsUnverifiedSharedFiles()
    {
        string directory = CreateTempDirectory();
        string otherDirectory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            using var database = new VideoDatabase(databasePath);
            using var store = new RecordingTransferQueueStore(databasePath);
            string nodeId = Guid.NewGuid().ToString("D");
            DateTime now = DateTime.UtcNow;

            long AddRecording(
                string name,
                DateTime createdAt,
                bool verified,
                string? recordingDirectory = null)
            {
                string path = Path.Combine(recordingDirectory ?? directory, name);
                if (!File.Exists(path))
                    File.WriteAllBytes(path, new byte[128]);
                long recordId = database.InsertVideoRecord(
                    name,
                    "发货",
                    "",
                    "",
                    path,
                    createdAt.ToLocalTime());
                database.UpdateVideoRecordOnStop(
                    recordId,
                    createdAt.AddMinutes(1).ToLocalTime(),
                    60,
                    128,
                    "手动");
                store.Enqueue(
                    recordId,
                    path,
                    $"session-{recordId}",
                    nodeId,
                    "http://host",
                    createdAt);
                if (verified)
                {
                    RecordingTransferTask task = store.GetReady(
                            now.AddHours(1),
                            100)
                        .Single(item => item.LocalVideoRecordId == recordId);
                    long remoteId = 1000 + recordId;
                    store.MarkUploaded(
                        task.Id,
                        remoteId,
                        BackupRequestAuthentication.CurrentVersion,
                        "verified-receipt",
                        now);
                    database.MarkVideoUploaded(recordId, remoteId);
                }
                return recordId;
            }

            _ = AddRecording(
                "outside-root.mp4",
                now.AddMinutes(-20),
                true,
                otherDirectory);
            long firstEligible = AddRecording("eligible-1.mp4", now.AddMinutes(-10), true);
            _ = AddRecording("eligible-2.mp4", now.AddMinutes(-9), true);
            _ = AddRecording("shared.mp4", now.AddMinutes(-8), true);
            _ = AddRecording("shared.mp4", now.AddMinutes(-7), false);
            for (int index = 0; index < 12; index++)
            {
                _ = AddRecording(
                    "many-shared.mp4",
                    now.AddMinutes(-7).AddSeconds(index),
                    true);
            }
            long oldVerification = AddRecording("old-verification.mp4", now.AddMinutes(-6), true);
            RecordingTransferTask oldTask = store.GetUploadedWithLocalCache()
                .Single(item => item.LocalVideoRecordId == oldVerification);
            using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
                       $"Data Source={databasePath}"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = @"
                    UPDATE RecordingTransferQueue
                    SET VerificationVersion = 0
                    WHERE Id = @id;";
                command.Parameters.AddWithValue("@id", oldTask.Id);
                command.ExecuteNonQuery();
            }

            RecordingTransferTask single = Assert.Single(
                store.GetCacheCleanupCandidateBatch(
                    directory,
                    1,
                    BackupRequestAuthentication.CurrentVersion));
            Assert.Equal(firstEligible, single.LocalVideoRecordId);

            RecordingTransferTask[] batch = store.GetCacheCleanupCandidateBatch(
                    directory,
                    10,
                    BackupRequestAuthentication.CurrentVersion)
                .ToArray();
            Assert.Equal(2, batch.Length);
            Assert.DoesNotContain(batch, task =>
                string.Equals(
                    Path.GetFileName(task.LocalFilePath),
                    "shared.mp4",
                    StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(batch, task =>
                string.Equals(
                    Path.GetFileName(task.LocalFilePath),
                    "many-shared.mp4",
                    StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(batch, task =>
                task.LocalVideoRecordId == oldVerification);
        }
        finally
        {
            DeleteTempDirectory(directory);
            DeleteTempDirectory(otherDirectory);
        }
    }

    [Fact]
    public void CachePoliciesSelectOnlyTheExpectedUploadedRecordings()
    {
        DateTime now = new(2026, 7, 29, 12, 0, 0, DateTimeKind.Local);
        RecordingTransferTask[] uploaded =
        [
            new() { Id = 1, CreatedAt = now.AddDays(-5), LocalFilePath = "old.mp4" },
            new() { Id = 2, CreatedAt = now.AddDays(-1), LocalFilePath = "new.mp4" }
        ];
        string Resolve(RecordingTransferTask task) => task.LocalFilePath;

        Assert.Equal(
            [1L, 2L],
            MainViewModel.SelectRecordingCacheCleanupCandidates(
                    uploaded, "DeleteImmediately", 3, 50, now, Resolve)
                .Select(task => task.Id));
        Assert.Equal(
            [1L],
            MainViewModel.SelectRecordingCacheCleanupCandidates(
                    uploaded, "KeepDays", 3, 50, now, Resolve)
                .Select(task => task.Id));
        Assert.Equal(
            [1L],
            MainViewModel.SelectRecordingCacheCleanupCandidates(
                    uploaded,
                    "KeepWithinSize",
                    3,
                    1,
                    now,
                    Resolve,
                    _ => 700L * 1024 * 1024)
                .Select(task => task.Id));
    }

    [Fact]
    public void ResolveSessionId_PrefersRecordingGuidOverLocalId()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            string videoPath = Path.Combine(directory, "session.mp4");
            File.WriteAllBytes(videoPath, new byte[64]);
            using var database = new VideoDatabase(databasePath);
            long recordId = database.InsertVideoRecord(
                "SESSION-GUID", "发货", "", "", videoPath, DateTime.Now.AddMinutes(-1));
            VideoRecord record = database.GetVideoById(recordId);
            AppConfig config = CreateConfig(directory, Guid.NewGuid().ToString("D"));

            string sessionId = RecordingTransferService.ResolveSessionId(config, record);
            Assert.Equal(record.SourceSessionId, sessionId);
            Assert.NotEqual($"{config.NodeId}:{recordId}", sessionId);

            // 本地库重建后自增 ID 会重新排号，会话标识必须跟着录像走而不是跟着 ID 走。
            record.Id = recordId + 1000;
            Assert.Equal(sessionId, RecordingTransferService.ResolveSessionId(config, record));

            // 老数据没有 GUID 时才退回旧格式。
            record.SourceSessionId = "";
            Assert.Equal($"{config.NodeId}:{record.Id}", RecordingTransferService.ResolveSessionId(config, record));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task ProcessReadyOnce_AbandonsTaskWhenLocalRecordingWasDeleted()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            string videoPath = Path.Combine(directory, "deleted.mp4");
            await File.WriteAllBytesAsync(videoPath, new byte[4096], TestContext.Current.CancellationToken);
            using var database = new VideoDatabase(databasePath);
            long recordId = database.InsertVideoRecord(
                "ABANDON-DELETED", "发货", "", "", videoPath, DateTime.Now.AddMinutes(-1));
            database.UpdateVideoRecordOnStop(recordId, DateTime.Now, 30, 4096, "手动");
            AppConfig config = CreateConfig(directory, Guid.NewGuid().ToString("D"));
            using var store = new RecordingTransferQueueStore(databasePath);
            using var service = new RecordingTransferService(
                store,
                database,
                () => config,
                nodeInfoResolver: (_, _) => Task.FromResult<PackingProofNodeInfo?>(null));
            service.EnqueueCompletedRecordings();

            database.MarkVideoDeleted(videoPath, "用户删除");
            await service.ProcessReadyOnceAsync(TestContext.Current.CancellationToken);

            RecordingTransferSummary summary = store.GetSummary();
            Assert.Equal(1, summary.AbandonedCount);
            Assert.Equal(0, summary.FailedCount);
            Assert.Empty(store.GetReady(DateTime.UtcNow));
            Assert.Contains("本地录像已删除", summary.LastError, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void QueueStore_RetryFailedNow_RevivesAbandonedTasks()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            using var store = new RecordingTransferQueueStore(databasePath);
            Assert.True(store.Enqueue(
                1,
                Path.Combine(directory, "abandoned.mp4"),
                "session-1",
                Guid.NewGuid().ToString("D"),
                "http://127.0.0.1:5280",
                DateTime.UtcNow));

            store.MarkAbandoned(1, "备份主机上已存在同编号的其它录像", DateTime.UtcNow);
            Assert.Equal(1, store.GetSummary().AbandonedCount);
            Assert.Empty(store.GetReady(DateTime.UtcNow));

            store.RetryFailedNow(DateTime.UtcNow);

            RecordingTransferTask task = Assert.Single(store.GetReady(DateTime.UtcNow));
            Assert.Equal(RecordingTransferStates.Pending, task.State);
            Assert.Equal(0, task.RetryCount);
            Assert.Equal(0, store.GetSummary().AbandonedCount);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void QueueStore_RevivesOnlyRetryExhaustedTransientFailures()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            using var store = new RecordingTransferQueueStore(databasePath);
            string nodeId = Guid.NewGuid().ToString("D");
            string previousNodeId = Guid.NewGuid().ToString("D");
            for (long recordId = 1; recordId <= 3; recordId++)
            {
                Assert.True(store.Enqueue(
                    recordId,
                    Path.Combine(directory, $"recording-{recordId}.mp4"),
                    $"session-{recordId}",
                    nodeId,
                    "http://127.0.0.1:5280",
                    DateTime.UtcNow));
            }
            Assert.True(store.Enqueue(
                4,
                Path.Combine(directory, "recording-4.mp4"),
                "session-4",
                previousNodeId,
                "http://127.0.0.1:5280",
                DateTime.UtcNow));

            RecordingTransferTask[] tasks = store.GetReady(DateTime.UtcNow, limit: 10).ToArray();
            store.MarkAbandoned(
                tasks[0].Id,
                RecordingTransferRetryPolicy.TransientRetryExhaustedPrefix + "21 次，已停止自动重试",
                DateTime.UtcNow);
            store.MarkAbandoned(
                tasks[1].Id,
                "备份主机上已存在同编号的其它录像，已停止自动重试",
                DateTime.UtcNow);
            store.MarkAbandoned(
                tasks[2].Id,
                "本地录像已删除，已停止上传",
                DateTime.UtcNow);
            store.MarkAbandoned(
                tasks[3].Id,
                RecordingTransferRetryPolicy.TransientRetryExhaustedPrefix + "21 次，已停止自动重试",
                DateTime.UtcNow);

            Assert.Equal(1, store.ReviveRetryExhaustedAbandoned(nodeId, DateTime.UtcNow));
            RecordingTransferTask revived = Assert.Single(store.GetReady(DateTime.UtcNow));
            Assert.Equal(tasks[0].LocalVideoRecordId, revived.LocalVideoRecordId);
            Assert.Equal(0, revived.RetryCount);
            Assert.Equal("", revived.LastError);
            Assert.Equal(3, store.GetSummary().AbandonedCount);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Theory]
    [InlineData("session_conflict", true)]
    [InlineData("recording_session_unavailable", true)]
    [InlineData("photo_deleted", true)]
    [InlineData("upload_not_found", false)]
    public void ClassifyFailure_StopsOnlyOnDeterministicHostConflict(
        string errorCode,
        bool expectsStop)
    {
        var exception = new RecordingTransferHostException(errorCode, "主机拒绝");

        string reason = RecordingTransferFailurePolicy.ClassifyFailure(exception);

        Assert.Equal(expectsStop, reason.Length > 0);
    }

    [Theory]
    [InlineData("enrollment_required")]
    [InlineData("device_token_invalid")]
    public void HostApprovalFailuresPauseInsteadOfStoppingUploads(string errorCode)
    {
        var exception = new RecordingTransferHostException(
            errorCode,
            "需要重新连接备份主机");

        Assert.Empty(RecordingTransferFailurePolicy.ClassifyFailure(exception));
        Assert.Equal(
            RecordingTransferFailureKinds.HostApprovalRequired,
            RecordingTransferFailurePolicy.ClassifyFailureKind(exception));
    }

    [Fact]
    public void ClassifyFailure_StopsWhenLocalRecordingIsMissing()
    {
        string reason = RecordingTransferFailurePolicy.ClassifyFailure(
            new FileNotFoundException("本地缓存录像不存在"));

        Assert.Contains("本地缓存录像不存在", reason);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(HttpStatusCode.RequestTimeout, false)]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    [InlineData(HttpStatusCode.BadRequest, true)]
    [InlineData(HttpStatusCode.Forbidden, true)]
    [InlineData(HttpStatusCode.NotFound, true)]
    public void ClassifyFailure_UsesHttpStatusForTransientVsDeterministicFailure(
        HttpStatusCode? statusCode,
        bool expectsStop)
    {
        var exception = new HttpRequestException("host request failed", null, statusCode);

        string reason = RecordingTransferFailurePolicy.ClassifyFailure(exception);

        Assert.Equal(expectsStop, reason.Length > 0);
    }

    [Theory]
    [InlineData("server_busy", HttpStatusCode.ServiceUnavailable, false)]
    [InlineData("storage_unavailable", HttpStatusCode.BadRequest, false)]
    [InlineData("upload_not_found", HttpStatusCode.NotFound, false)]
    [InlineData("backup_client_upgrade_required", HttpStatusCode.BadRequest, false)]
    [InlineData("device_identity_required", HttpStatusCode.Forbidden, true)]
    public void ClassifyFailure_UsesHostErrorCodeBeforeStatus(
        string errorCode,
        HttpStatusCode statusCode,
        bool expectsStop)
    {
        var exception = new RecordingTransferHostException(
            errorCode,
            "host rejected upload",
            statusCode);

        string reason = RecordingTransferFailurePolicy.ClassifyFailure(exception);

        Assert.Equal(expectsStop, reason.Length > 0);
    }

    [Fact]
    public void ClientUpgradeRequiredPausesWithoutAbandoningTask()
    {
        var exception = new RecordingTransferHostException(
            "backup_client_upgrade_required",
            "录制工位版本过低，请更新电脑端后重新连接",
            (HttpStatusCode)426);

        Assert.Empty(RecordingTransferFailurePolicy.ClassifyFailure(exception));
        Assert.Equal(
            RecordingTransferFailureKinds.ClientUpgradeRequired,
            RecordingTransferFailurePolicy.ClassifyFailureKind(exception));
    }

    [Fact]
    public void HostUpgradeRequiredUsesTheHostUpdateState()
    {
        var exception = new RecordingTransferHostException(
            "backup_host_upgrade_required",
            "备份主机版本过低，请先在主机上更新后继续备份",
            (HttpStatusCode)426);

        Assert.Empty(RecordingTransferFailurePolicy.ClassifyFailure(exception));
        Assert.Equal(
            RecordingTransferFailureKinds.HostUpgradeRequired,
            RecordingTransferFailurePolicy.ClassifyFailureKind(exception));
    }

    [Fact]
    public async Task HostUpgradeProbeDoesNotClearTheDirectionalState()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            string videoPath = Path.Combine(directory, "pending.mp4");
            File.WriteAllBytes(videoPath, new byte[128]);
            using var database = new VideoDatabase(databasePath);
            long recordId = database.InsertVideoRecord(
                "HOST-UPGRADE-PROBE",
                "发货",
                "",
                "",
                videoPath,
                DateTime.Now.AddMinutes(-1));
            database.UpdateVideoRecordOnStop(
                recordId,
                DateTime.Now,
                60,
                128,
                "手动");
            string targetNodeId = Guid.NewGuid().ToString("D");
            AppConfig config = CreateConfig(directory, targetNodeId);
            PackingProofNodeInfo host = CreateHost(targetNodeId);
            host.BackupCompatibility = new BackupCompatibilityInfo
            {
                HostVersion = "0.0.54",
                Protocol = "mobile-backup-v1",
                EnrollmentVersion = BackupCompatibilityPolicy.EnrollmentVersion,
                AuthVersion = BackupCompatibilityPolicy.AuthenticationVersion,
                MinimumWorkstationVersion = "0.0.55"
            };
            var store = new RecordingTransferQueueStore(databasePath);
            using var service = new RecordingTransferService(
                store,
                database,
                () => config,
                hostResolver: (_, _, _, _) =>
                    Task.FromResult<PackingProofNodeInfo?>(host));
            Assert.Equal(1, service.EnqueueCompletedRecordings());

            Assert.False(await service.ProbeHostHealthAsync(
                TestContext.Current.CancellationToken));
            Assert.Equal(
                HostConnectionState.HostUpdateRequired,
                service.GetHostHealth().State);

            Assert.False(await service.ProbeHostHealthAsync(
                TestContext.Current.CancellationToken));
            Assert.Equal(
                HostConnectionState.HostUpdateRequired,
                service.GetHostHealth().State);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public async Task ClientUpgradeStateUsesBackoffBeforeTheNextProbe()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            AppConfig config = CreateConfig(
                directory,
                Guid.NewGuid().ToString("D"));
            using var database = new VideoDatabase(databasePath);
            var store = new RecordingTransferQueueStore(databasePath);
            using var service = new RecordingTransferService(
                store,
                database,
                () => config);

            service.RequireClientUpgrade("当前电脑版本过低");
            RecordingTransferHostHealth health = service.GetHostHealth();

            Assert.Equal(
                HostConnectionState.ClientUpdateRequired,
                health.State);
            Assert.True(health.NextProbeAt > DateTimeOffset.UtcNow);
            Assert.Equal(
                0,
                await service.ProcessReadyOnceAsync(
                    TestContext.Current.CancellationToken));
            Assert.Equal(
                HostConnectionState.ClientUpdateRequired,
                service.GetHostHealth().State);
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Theory]
    [MemberData(nameof(DeterministicProtocolFailures))]
    public void ClassifyFailure_StopsOnDeterministicProtocolFailures(Exception exception)
    {
        Assert.NotEmpty(RecordingTransferFailurePolicy.ClassifyFailure(exception));
    }

    public static TheoryData<Exception> DeterministicProtocolFailures => new()
    {
        new InvalidOperationException("备份主机版本过旧"),
        new InvalidDataException("主机返回的断点位置无效"),
        new JsonException("invalid host response"),
        new UnauthorizedAccessException("access denied")
    };

    [Fact]
    public void ClassifyFailure_RestartsExpiredUploadInsteadOfStopping()
    {
        var exception = new RecordingTransferHostException(
            "upload_not_found",
            "上传任务不存在或已过期",
            HttpStatusCode.NotFound);

        Assert.Empty(RecordingTransferFailurePolicy.ClassifyFailure(exception));
    }

    [Fact]
    public void HostErrorParser_ReadsWholeFileRetryContract()
    {
        (string errorCode, string message, bool retryWholeFile, int maxFileAttempts) =
            RecordingTransferFailurePolicy.TryReadError("""
                {
                  "errorCode": "sha256_mismatch",
                  "error": "完整文件校验失败",
                  "retryWholeFile": true,
                  "maxFileAttempts": 3
                }
                """);

        Assert.Equal("sha256_mismatch", errorCode);
        Assert.Equal("完整文件校验失败", message);
        Assert.True(retryWholeFile);
        Assert.Equal(3, maxFileAttempts);
    }

    [Fact]
    public async Task Transfer_ShaMismatchStopsAfterThreeWholeFileAttempts()
    {
        string directory = CreateTempDirectory();
        try
        {
            string databasePath = Path.Combine(directory, "videos.db");
            string videoPath = Path.Combine(directory, "hash-mismatch.mp4");
            await File.WriteAllBytesAsync(
                videoPath,
                new byte[8192],
                TestContext.Current.CancellationToken);
            using var database = new VideoDatabase(databasePath);
            long recordId = database.InsertVideoRecord(
                "HASH-MISMATCH",
                "发货",
                "",
                "",
                videoPath,
                DateTime.Now.AddMinutes(-1));
            database.UpdateVideoRecordOnStop(recordId, DateTime.Now, 30, 8192, "手动");

            string targetNodeId = Guid.NewGuid().ToString("D");
            AppConfig config = CreateConfig(directory, targetNodeId);
            var handler = new BackupProtocolHandler(
                verified: true,
                targetNodeId,
                config.NodeId,
                sha256MismatchResponses: 3);
            using var client = new HttpClient(handler);
            using var store = new RecordingTransferQueueStore(databasePath);
            using var service = new RecordingTransferService(
                store,
                database,
                () => config,
                client,
                (_, _) => Task.FromResult<PackingProofNodeInfo?>(CreateHost(targetNodeId)));
            Assert.Equal(1, service.EnqueueCompletedRecordings());

            for (int attempt = 1; attempt <= 2; attempt++)
            {
                Assert.Equal(
                    1,
                    await service.ProcessReadyOnceAsync(
                        TestContext.Current.CancellationToken));
                RecordingTransferSummary attemptSummary = store.GetSummary();
                Assert.True(
                    attemptSummary.FailedCount == 1,
                    $"expected retryable failure, failed={attemptSummary.FailedCount}, "
                    + $"abandoned={attemptSummary.AbandonedCount}, error={attemptSummary.LastError}");
                MakeQueueTaskImmediatelyReady(databasePath, recordId);
            }

            Assert.Equal(
                1,
                await service.ProcessReadyOnceAsync(
                    TestContext.Current.CancellationToken));
            RecordingTransferSummary summary = store.GetSummary();
            Assert.Equal(0, summary.FailedCount);
            Assert.Equal(1, summary.AbandonedCount);
            Assert.Contains("整文件共尝试 3 次后停止自动重试", summary.LastError);
            Assert.Empty(store.GetReady(DateTime.UtcNow.AddDays(1)));
            Assert.True(File.Exists(videoPath));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    private static AppConfig CreateConfig(string directory, string targetNodeId)
    {
        var config = new AppConfig
        {
            DeploymentPreset = DeploymentPresets.RecordingWorkstation,
            DeploymentSchemaVersion = DeploymentPresets.CurrentSchemaVersion,
            NodeId = Guid.NewGuid().ToString("D"),
            NodeName = "电脑录制工位",
            LastKnownHostNodeId = targetNodeId,
            LastKnownHostAddress = "http://127.0.0.1:5280",
            LastKnownHostAccessKey = "0123456789abcdef0123456789abcdef",
            LastKnownHostBackupAuthVersion = BackupRequestAuthentication.CurrentVersion,
            BackupConnectionSchemaVersion = AppConfig.CurrentBackupConnectionSchemaVersion,
            RecordingWorkstationActivatedAtUtc = DateTime.UtcNow.AddDays(-1),
            StorageLocations = [new StorageLocation { Path = directory }]
        };
        AppConfig.NormalizeAfterLoad(config);
        return config;
    }

    private static PackingProofNodeInfo CreateHost(
        string nodeId,
        string address = "http://127.0.0.1:5280") => new()
    {
        Protocol = PackingProofNodeInfo.ExpectedProtocol,
        ProtocolVersion = PackingProofNodeInfo.SupportedProtocolVersion,
        NodeId = nodeId,
        NodeName = "备份主机",
        Preset = DeploymentPresets.RecordingHost,
        Capabilities = [PackingProofCapabilities.Host, PackingProofCapabilities.MobileBackup],
        HttpPort = 5280,
        Address = address,
        BackupCompatibility = BackupCompatibilityPolicy.CreateHostInfo()
    };

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"RecordingTransferTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static long InsertCompletedVideo(
        VideoDatabase database,
        string directory,
        string orderId,
        DateTime startTime)
    {
        string path = Path.Combine(directory, $"{orderId}.mp4");
        File.WriteAllBytes(path, new byte[128]);
        long recordId = database.InsertVideoRecord(
            orderId,
            "发货",
            "",
            "",
            path,
            startTime);
        database.UpdateVideoRecordOnStop(
            recordId,
            startTime.AddMinutes(1),
            60,
            128,
            "手动");
        return recordId;
    }

    private static void DeleteTempDirectory(string path)
    {
        SqliteTestPool.ClearPoolFor(path);
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
    }

    private static void MakeQueueTaskImmediatelyReady(string databasePath, long localVideoRecordId)
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={databasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = @"
            UPDATE RecordingTransferQueue
            SET NextAttemptAt = NULL
            WHERE LocalVideoRecordId = @recordId;";
        command.Parameters.AddWithValue("@recordId", localVideoRecordId);
        command.ExecuteNonQuery();
    }

    [Fact]
    public void ProgressAccumulator_CoalescesUploadingAndPreservesCompletion()
    {
        var accumulator = new RecordingTransferProgressAccumulator();
        accumulator.Accept(new RecordingTransferProgress(
            1, 4_000_000, 40_000_000, RecordingTransferStates.Uploading));
        accumulator.Accept(new RecordingTransferProgress(
            1, 20_000_000, 40_000_000, RecordingTransferStates.Uploading));
        accumulator.Accept(new RecordingTransferProgress(
            1, 40_000_000, 40_000_000, RecordingTransferStates.Uploaded));
        accumulator.Accept(new RecordingTransferProgress(
            2, 4_000_000, 30_000_000, RecordingTransferStates.Uploading));

        RecordingTransferProgressUpdate? update = accumulator.Take();

        Assert.NotNull(update);
        Assert.Equal(4_000_000, update!.Progress.SentBytes);
        Assert.True(update.Uploaded);
        Assert.False(accumulator.HasPending);
        Assert.Null(accumulator.Take());
    }

    [Fact]
    public void ProgressAccumulator_PreservesFailureAcrossLatestProgress()
    {
        var accumulator = new RecordingTransferProgressAccumulator();
        accumulator.Accept(new RecordingTransferProgress(
            1, 2_000_000, 40_000_000, RecordingTransferStates.Failed, "主机离线"));
        accumulator.Accept(new RecordingTransferProgress(
            2, 1_000_000, 30_000_000, RecordingTransferStates.Uploading));

        RecordingTransferProgressUpdate? update = accumulator.Take();

        Assert.NotNull(update);
        Assert.False(update!.Uploaded);
        Assert.Equal("主机离线", update.Error);
    }

    private sealed class BackupProtocolHandler(
        bool verified,
        string hostNodeId = "",
        string sourceDeviceId = "",
        bool uploadVideoCodec = false,
        bool uploadPhotos = false,
        bool uploadFiles = false,
        int sha256MismatchResponses = 0,
        bool storageUnavailable = false,
        int chunkSize = MobileBackupService.ChunkSizeBytes,
        Action<long>? chunkUploaded = null) : HttpMessageHandler
    {
        private string _sha256 = "";
        private long _totalBytes;
        private int _remainingSha256MismatchResponses = sha256MismatchResponses;
        public long ReceivedBytes { get; private set; }
        public bool SawSignedAuthentication { get; private set; }
        public bool SawPcSource { get; private set; }
        public string ReceivedMode { get; private set; } = "";
        public string ReceivedVideoCodec { get; private set; } = "";
        public string ReceivedMimeType { get; private set; } = "";
        public bool SawPhotoUpload { get; private set; }
        public string ReceivedPhotoRecordingSessionId { get; private set; } = "";
        public bool SawGenericFileUpload { get; private set; }
        public string ReceivedFileKind { get; private set; } = "";
        public string ReceivedFileMetadata { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            SawSignedAuthentication |= request.Headers.TryGetValues(
                BackupRequestAuthentication.VersionHeader,
                out var versions) && versions.Single() == BackupRequestAuthentication.CurrentVersion.ToString();
            string path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/capabilities"))
            {
                return Json(new
                {
                    features = new
                    {
                        uploadVideoCodec,
                        uploadPhotos,
                        uploadFiles
                    },
                    storageAvailability = new
                    {
                        available = !storageUnavailable,
                        state = storageUnavailable ? "storage_unavailable" : "available",
                        retryAfterSeconds = storageUnavailable ? 7 : 0
                    }
                });
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/uploads"))
            {
                if (storageUnavailable)
                {
                    HttpResponseMessage response = Json(
                        HttpStatusCode.ServiceUnavailable,
                        new
                        {
                            errorCode = "storage_unavailable",
                            error = "主机磁盘空间不足",
                            retryAfterSeconds = 7
                        });
                    response.Headers.RetryAfter =
                        new System.Net.Http.Headers.RetryConditionHeaderValue(
                            TimeSpan.FromSeconds(7));
                    return response;
                }
                using JsonDocument document = JsonDocument.Parse(
                    await request.Content!.ReadAsStringAsync(cancellationToken));
                string incomingSha256 =
                    document.RootElement.GetProperty("fileSha256").GetString()!;
                ReceivedMimeType = document.RootElement
                    .GetProperty("mimeType")
                    .GetString() ?? "";
                _totalBytes = document.RootElement.GetProperty("totalBytes").GetInt64();
                if (!string.Equals(_sha256, incomingSha256, StringComparison.Ordinal))
                    ReceivedBytes = 0;
                _sha256 = incomingSha256;
                return Json(new
                {
                    uploadId = _sha256,
                    offset = ReceivedBytes,
                    chunkSize,
                    fileReady = ReceivedBytes >= _totalBytes
                });
            }

            if (request.Method == HttpMethod.Put && path.EndsWith("/chunks"))
            {
                byte[] content = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                ReceivedBytes += content.Length;
                chunkUploaded?.Invoke(ReceivedBytes);
                return Json(new { uploadId = _sha256, offset = ReceivedBytes });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/complete"))
            {
                using JsonDocument document = JsonDocument.Parse(
                    await request.Content!.ReadAsStringAsync(cancellationToken));
                SawPcSource = document.RootElement.GetProperty("sourceDeviceKind").GetString() == "pc";
                bool isPhoto = document.RootElement.TryGetProperty(
                        "mediaKind",
                        out JsonElement mediaKind)
                    && mediaKind.GetString() == "photo";
                if (isPhoto)
                {
                    JsonElement photo = document.RootElement.GetProperty("photo");
                    string photoId = photo.GetProperty("id").GetString() ?? "";
                    ReceivedPhotoRecordingSessionId = photo.TryGetProperty(
                            "recordingSessionId",
                            out JsonElement recordingSessionId)
                        ? recordingSessionId.GetString() ?? ""
                        : "";
                    SawPhotoUpload = true;
                    long photoVerifiedAt =
                        DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    long photoRecordId = verified ? 77 : 0;
                    string photoReceipt = verified
                        ? BackupRequestAuthentication.CreatePhotoReceiptSignature(
                            "0123456789abcdef0123456789abcdef",
                            hostNodeId,
                            sourceDeviceId,
                            photoId,
                            _sha256,
                            ReceivedBytes,
                            photoRecordId,
                            photoVerifiedAt)
                        : "";
                    return Json(new
                    {
                        status = verified ? "verified" : "processing",
                        mediaKind = "photo",
                        fileSha256 = _sha256,
                        recordId = photoRecordId,
                        authVersion = verified
                            ? BackupRequestAuthentication.CurrentVersion
                            : 0,
                        hostNodeId,
                        sourceDeviceId,
                        sourceSessionId = photoId,
                        fileSizeBytes = ReceivedBytes,
                        verifiedAtUnixSeconds = photoVerifiedAt,
                        receiptSignature = photoReceipt
                    });
                }
                if (document.RootElement.TryGetProperty(
                        "file",
                        out JsonElement file))
                {
                    string fileId = file.GetProperty("id").GetString() ?? "";
                    ReceivedFileKind = mediaKind.GetString() ?? "";
                    ReceivedFileMetadata = file.TryGetProperty(
                            "metadataJson",
                            out JsonElement fileMetadata)
                        ? fileMetadata.GetString() ?? ""
                        : "";
                    SawGenericFileUpload = true;
                    long fileVerifiedAt =
                        DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    long fileRecordId = verified ? 91 : 0;
                    string fileReceipt = verified
                        ? BackupRequestAuthentication
                            .CreateTransferReceiptSignature(
                                "0123456789abcdef0123456789abcdef",
                                hostNodeId,
                                sourceDeviceId,
                                fileId,
                                ReceivedFileKind,
                                _sha256,
                                ReceivedBytes,
                                fileRecordId,
                                fileVerifiedAt)
                        : "";
                    return Json(new
                    {
                        status = verified ? "verified" : "processing",
                        mediaKind = ReceivedFileKind,
                        fileSha256 = _sha256,
                        recordId = fileRecordId,
                        authVersion = verified
                            ? BackupRequestAuthentication.CurrentVersion
                            : 0,
                        hostNodeId,
                        sourceDeviceId,
                        sourceSessionId = fileId,
                        fileSizeBytes = ReceivedBytes,
                        verifiedAtUnixSeconds = fileVerifiedAt,
                        receiptSignature = fileReceipt
                    });
                }
                JsonElement sessions = document.RootElement.GetProperty("sessions");
                if (sessions.GetArrayLength() != 1)
                    return new HttpResponseMessage(HttpStatusCode.BadRequest);
                JsonElement session = sessions[0];
                ReceivedMode = session.GetProperty("mode").GetString() ?? "";
                ReceivedVideoCodec = document.RootElement.TryGetProperty("videoCodec", out JsonElement codec)
                    ? codec.GetString() ?? ""
                    : "";
                if (_remainingSha256MismatchResponses > 0)
                {
                    _remainingSha256MismatchResponses--;
                    return Json(HttpStatusCode.UnprocessableEntity, new
                    {
                        errorCode = "sha256_mismatch",
                        error = "完整文件校验失败",
                        expectedOffset = 0,
                        retryWholeFile = true,
                        maxFileAttempts = 3
                    });
                }
                string sessionId = session.GetProperty("id").GetString() ?? "";
                long verifiedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                long recordId = verified ? 42 : 0;
                string receipt = verified
                    ? BackupRequestAuthentication.CreateReceiptSignature(
                        "0123456789abcdef0123456789abcdef",
                        hostNodeId,
                        sourceDeviceId,
                        sessionId,
                        _sha256,
                        ReceivedBytes,
                        recordId,
                        verifiedAt)
                    : "";
                return Json(new
                {
                    status = verified ? "verified" : "processing",
                    mediaKind = "video",
                    fileSha256 = _sha256,
                    recordId,
                    authVersion = verified ? BackupRequestAuthentication.CurrentVersion : 0,
                    hostNodeId,
                    sourceDeviceId,
                    sourceSessionId = sessionId,
                    fileSizeBytes = ReceivedBytes,
                    verifiedAtUnixSeconds = verifiedAt,
                    receiptSignature = receipt
                });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(object payload) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(payload),
                Encoding.UTF8,
                "application/json")
        };

        private static HttpResponseMessage Json(
            HttpStatusCode statusCode,
            object payload) => new(statusCode)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(payload),
                Encoding.UTF8,
                "application/json")
        };
    }
}
