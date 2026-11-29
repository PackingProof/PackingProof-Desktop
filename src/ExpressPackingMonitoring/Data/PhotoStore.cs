using System.Globalization;
using Microsoft.Data.Sqlite;

namespace ExpressPackingMonitoring.Data;

public sealed record PhotoRecord(
    long Id,
    string TrackingNumber,
    string Mode,
    string FilePath,
    DateTimeOffset CreatedAt,
    string SourceDeviceId,
    string SourceDeviceName,
    int Width,
    int Height,
    long FileSizeBytes,
    bool IsDeleted,
    string DeleteReason,
    string ArchivePath,
    string ArchiveStatus = "Disabled",
    string ArchiveError = "",
    int ArchiveAttempts = 0,
    long RecordingRecordId = 0,
    string ContentSha256 = "",
    string SourceSessionId = "");

public sealed record PhotoQueryPage(
    IReadOnlyList<PhotoRecord> Items,
    int Total);

public sealed class PhotoStore
{
    private readonly string _databasePath;
    private readonly object _schemaSync = new();
    private bool _schemaReady;

    public PhotoStore(string databasePath)
    {
        _databasePath = Path.GetFullPath(databasePath);
    }

    public PhotoRecord Add(
        string trackingNumber,
        string mode,
        string filePath,
        string sourceDeviceId,
        string sourceDeviceName,
        int width,
        int height,
        long fileSizeBytes,
        DateTimeOffset createdAt,
        string archivePath = "",
        long recordingRecordId = 0,
        string contentSha256 = "",
        string sourceSessionId = "")
        => Add(
            trackingNumber,
            mode,
            filePath,
            sourceDeviceId,
            sourceDeviceName,
            width,
            height,
            fileSizeBytes,
            createdAt,
            archivePath,
            string.IsNullOrWhiteSpace(archivePath) ? "Disabled" : "Completed",
            recordingRecordId,
            contentSha256,
            sourceSessionId);

    public PhotoRecord Add(
        string trackingNumber,
        string mode,
        string filePath,
        string sourceDeviceId,
        string sourceDeviceName,
        int width,
        int height,
        long fileSizeBytes,
        DateTimeOffset createdAt,
        string archivePath,
        string archiveStatus,
        long recordingRecordId = 0,
        string contentSha256 = "",
        string sourceSessionId = "")
    {
        EnsureInitialized();
        using SqliteConnection connection = Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO PhotoRecords
              (TrackingNumber, Mode, FilePath, CreatedAt, SourceDeviceId,
               SourceDeviceName, Width, Height, FileSizeBytes, IsDeleted,
               DeleteReason, ArchivePath, ArchiveStatus, RecordingRecordId,
               ContentSha256, SourceSessionId)
            VALUES
              ($tracking, $mode, $path, $created, $sourceId,
               $sourceName, $width, $height, $size, 0,
               '', $archivePath, $archiveStatus, $recordingRecordId,
               $contentSha256, $sourceSessionId);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$tracking", trackingNumber?.Trim() ?? "");
        command.Parameters.AddWithValue("$mode", mode?.Trim() ?? "");
        command.Parameters.AddWithValue("$path", Path.GetFullPath(filePath));
        command.Parameters.AddWithValue(
            "$created",
            createdAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$sourceId", sourceDeviceId?.Trim() ?? "");
        command.Parameters.AddWithValue("$sourceName", sourceDeviceName?.Trim() ?? "");
        command.Parameters.AddWithValue("$width", Math.Max(0, width));
        command.Parameters.AddWithValue("$height", Math.Max(0, height));
        command.Parameters.AddWithValue("$size", Math.Max(0, fileSizeBytes));
        command.Parameters.AddWithValue("$archivePath", archivePath?.Trim() ?? "");
        command.Parameters.AddWithValue(
            "$archiveStatus",
            string.IsNullOrWhiteSpace(archiveStatus) ? "Disabled" : archiveStatus.Trim());
        command.Parameters.AddWithValue(
            "$recordingRecordId",
            Math.Max(0, recordingRecordId));
        command.Parameters.AddWithValue(
            "$contentSha256",
            contentSha256?.Trim().ToLowerInvariant() ?? "");
        command.Parameters.AddWithValue(
            "$sourceSessionId",
            sourceSessionId?.Trim() ?? "");
        long id = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        return Get(id, includeDeleted: true)
            ?? throw new InvalidOperationException("照片记录写入后无法读取");
    }

    public PhotoRecord? Get(long id, bool includeDeleted = false)
    {
        EnsureInitialized();
        using SqliteConnection connection = Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = includeDeleted
            ? "SELECT * FROM PhotoRecords WHERE Id = $id;"
            : "SELECT * FROM PhotoRecords WHERE Id = $id AND IsDeleted = 0;";
        command.Parameters.AddWithValue("$id", id);
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    public PhotoRecord? GetBySourceSession(
        string sourceDeviceId,
        string sourceSessionId)
    {
        string normalizedDeviceId = sourceDeviceId?.Trim() ?? "";
        string normalizedSessionId = sourceSessionId?.Trim() ?? "";
        if (normalizedDeviceId.Length == 0 || normalizedSessionId.Length == 0)
            return null;
        EnsureInitialized();
        using SqliteConnection connection = Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT *
            FROM PhotoRecords
            WHERE SourceDeviceId = $deviceId
              AND SourceSessionId = $sessionId
            ORDER BY Id
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$deviceId", normalizedDeviceId);
        command.Parameters.AddWithValue("$sessionId", normalizedSessionId);
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    public PhotoRecord? GetByContentSha256(string contentSha256)
    {
        string normalized = contentSha256?.Trim().ToLowerInvariant() ?? "";
        if (normalized.Length == 0)
            return null;
        EnsureInitialized();
        using SqliteConnection connection = Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT *
            FROM PhotoRecords
            WHERE ContentSha256 = $sha
            ORDER BY Id
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$sha", normalized);
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    public IReadOnlyList<PhotoRecord> GetByRecordingId(
        long recordingRecordId,
        bool includeDeleted = false)
    {
        if (recordingRecordId <= 0)
            return [];
        EnsureInitialized();
        using SqliteConnection connection = Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = includeDeleted
            ? """
              SELECT * FROM PhotoRecords
              WHERE RecordingRecordId = $recordingId
              ORDER BY CreatedAt, Id;
              """
            : """
              SELECT * FROM PhotoRecords
              WHERE RecordingRecordId = $recordingId AND IsDeleted = 0
              ORDER BY CreatedAt, Id;
              """;
        command.Parameters.AddWithValue("$recordingId", recordingRecordId);
        var result = new List<PhotoRecord>();
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
            result.Add(Read(reader));
        return result;
    }

    public IReadOnlyDictionary<long, int> CountByRecordingIds(
        IReadOnlyCollection<long> recordingRecordIds)
    {
        var ids = (recordingRecordIds ?? [])
            .Where(id => id > 0)
            .Distinct()
            .ToArray();
        if (ids.Length == 0)
            return new Dictionary<long, int>();
        EnsureInitialized();
        using SqliteConnection connection = Open();
        using SqliteCommand command = connection.CreateCommand();
        var placeholders = new List<string>(ids.Length);
        for (int index = 0; index < ids.Length; index++)
        {
            string name = $"$recordingId{index}";
            placeholders.Add(name);
            command.Parameters.AddWithValue(name, ids[index]);
        }
        command.CommandText = $"""
            SELECT RecordingRecordId, COUNT(1)
            FROM PhotoRecords
            WHERE IsDeleted = 0
              AND RecordingRecordId IN ({string.Join(", ", placeholders)})
            GROUP BY RecordingRecordId;
            """;
        var result = new Dictionary<long, int>();
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
        {
            result[reader.GetInt64(0)] = reader.GetInt32(1);
        }
        return result;
    }

    public IReadOnlyList<PhotoRecord> QueryPendingTransferBatch(
        long afterId = 0,
        int limit = 200,
        long recordingRecordId = 0)
    {
        EnsureInitialized();
        using SqliteConnection connection = Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.*
            FROM PhotoRecords p
            WHERE p.IsDeleted = 0
              AND p.Id > $afterId
              AND ($recordingRecordId = 0
                   OR p.RecordingRecordId = $recordingRecordId)
              AND NOT EXISTS (
                  SELECT 1
                  FROM RecordingTransferQueue q
                  WHERE q.TransferKind = 'photo'
                    AND q.LocalRecordId = p.Id
              )
              AND (
                  p.RecordingRecordId = 0
                  OR EXISTS (
                      SELECT 1
                      FROM VideoRecords v
                      WHERE v.Id = p.RecordingRecordId
                        AND v.IsDeleted = 0
                        AND (
                            v.StorageState = 'Uploaded'
                            OR (
                                v.StorageState = 'Remote'
                                AND v.RemoteVideoRecordId IS NOT NULL
                                AND v.RemoteVideoRecordId > 0
                            )
                        )
                  )
              )
            ORDER BY p.CreatedAt, p.Id
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
        command.Parameters.AddWithValue("$afterId", Math.Max(0, afterId));
        command.Parameters.AddWithValue(
            "$recordingRecordId",
            Math.Max(0, recordingRecordId));
        var result = new List<PhotoRecord>();
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
            result.Add(Read(reader));
        return result;
    }

    public IReadOnlyList<string> QueryActiveFilePaths()
    {
        EnsureInitialized();
        using SqliteConnection connection = Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT FilePath
            FROM PhotoRecords
            WHERE IsDeleted = 0;
            """;
        var result = new List<string>();
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
            result.Add(reader.GetString(0));
        return result;
    }

    public bool IsFilePathReferenced(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return false;
        filePath = Path.GetFullPath(filePath);
        EnsureInitialized();
        using SqliteConnection connection = Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT 1
            FROM PhotoRecords
            WHERE FilePath = $filePath COLLATE NOCASE
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$filePath", filePath);
        return command.ExecuteScalar() != null;
    }

    public PhotoQueryPage QueryPage(
        string keyword,
        int offset,
        int limit,
        DateTimeOffset? startInclusive = null,
        DateTimeOffset? endExclusive = null,
        string mode = "",
        string sourceId = "",
        string sourceName = "",
        IReadOnlyList<string>? sourceIds = null,
        long? recordingRecordId = null,
        bool standaloneOnly = false)
    {
        EnsureInitialized();
        string normalizedKeyword = keyword?.Trim() ?? "";
        string normalizedMode = RecordingModeFilter.Normalize(mode);
        string normalizedSourceId = sourceId?.Trim() ?? "";
        string normalizedSourceName = sourceName?.Trim() ?? "";
        List<string> normalizedSourceIds = (sourceIds ?? [])
            .Select(value => value?.Trim() ?? "")
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var where = new List<string> { "IsDeleted = 0" };
        if (standaloneOnly)
            where.Add("RecordingRecordId = 0");
        else if (recordingRecordId is > 0)
            where.Add("RecordingRecordId = $recordingRecordId");
        using SqliteConnection connection = Open();
        using SqliteCommand countCommand = connection.CreateCommand();
        using SqliteCommand pageCommand = connection.CreateCommand();
        if (!standaloneOnly && recordingRecordId is > 0)
        {
            AddParameter(
                countCommand,
                pageCommand,
                "$recordingRecordId",
                recordingRecordId.Value);
        }
        if (normalizedKeyword.Length > 0)
        {
            where.Add("TrackingNumber LIKE $pattern");
            AddParameter(countCommand, pageCommand, "$pattern", $"%{normalizedKeyword}%");
        }
        if (startInclusive.HasValue)
        {
            where.Add("CreatedAt >= $start");
            string value = startInclusive.Value.UtcDateTime.ToString(
                "O",
                CultureInfo.InvariantCulture);
            AddParameter(countCommand, pageCommand, "$start", value);
        }
        if (endExclusive.HasValue)
        {
            where.Add("CreatedAt < $end");
            string value = endExclusive.Value.UtcDateTime.ToString(
                "O",
                CultureInfo.InvariantCulture);
            AddParameter(countCommand, pageCommand, "$end", value);
        }
        if (normalizedMode == RecordingModeFilter.Return)
        {
            where.Add("Mode IN ('return', '退货')");
        }
        else if (normalizedMode == RecordingModeFilter.Shipping)
        {
            where.Add("(Mode IN ('shipping', '发货', '') OR Mode IS NULL)");
        }
        if (normalizedSourceIds.Count > 0)
        {
            var placeholders = new List<string>(normalizedSourceIds.Count);
            for (int index = 0; index < normalizedSourceIds.Count; index++)
            {
                string name = $"$sourceId{index}";
                placeholders.Add(name);
                AddParameter(
                    countCommand,
                    pageCommand,
                    name,
                    normalizedSourceIds[index]);
            }
            where.Add($"SourceDeviceId IN ({string.Join(", ", placeholders)})");
        }
        else if (normalizedSourceId.Length > 0)
        {
            where.Add("SourceDeviceId = $sourceId");
            AddParameter(countCommand, pageCommand, "$sourceId", normalizedSourceId);
        }
        else if (normalizedSourceName.Length > 0)
        {
            where.Add("SourceDeviceName = $sourceName");
            AddParameter(countCommand, pageCommand, "$sourceName", normalizedSourceName);
        }

        string whereSql = string.Join(" AND ", where);
        countCommand.CommandText = $"""
            SELECT COUNT(1)
            FROM PhotoRecords
            WHERE {whereSql};
            """;
        int total = Convert.ToInt32(
            countCommand.ExecuteScalar(),
            CultureInfo.InvariantCulture);

        pageCommand.CommandText = $"""
            SELECT *
            FROM PhotoRecords
            WHERE {whereSql}
            ORDER BY CreatedAt DESC, Id DESC
            LIMIT $limit OFFSET $offset;
            """;
        pageCommand.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 200));
        pageCommand.Parameters.AddWithValue("$offset", Math.Max(0, offset));
        var items = new List<PhotoRecord>();
        using SqliteDataReader reader = pageCommand.ExecuteReader();
        while (reader.Read())
            items.Add(Read(reader));
        return new PhotoQueryPage(items, total);
    }

    private static void AddParameter(
        SqliteCommand first,
        SqliteCommand second,
        string name,
        object value)
    {
        first.Parameters.AddWithValue(name, value);
        second.Parameters.AddWithValue(name, value);
    }

    public bool MarkDeleted(long id, string reason)
    {
        EnsureInitialized();
        using SqliteConnection connection = Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            UPDATE PhotoRecords
            SET IsDeleted = 1, DeleteReason = $reason
            WHERE Id = $id AND IsDeleted = 0;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$reason", reason?.Trim() ?? "UserRequested");
        return command.ExecuteNonQuery() == 1;
    }

    public IReadOnlyList<PhotoRecord> QueryPendingArchives(int limit = 50)
    {
        EnsureInitialized();
        using SqliteConnection connection = Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT * FROM PhotoRecords
            WHERE IsDeleted = 0 AND ArchiveStatus = 'Pending'
            ORDER BY CreatedAt, Id
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 200));
        var result = new List<PhotoRecord>();
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
            result.Add(Read(reader));
        return result;
    }

    public bool HasPendingArchives()
    {
        EnsureInitialized();
        using SqliteConnection connection = Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(
                SELECT 1 FROM PhotoRecords
                WHERE IsDeleted = 0 AND ArchiveStatus = 'Pending');
            """;
        return Convert.ToInt64(
            command.ExecuteScalar(),
            CultureInfo.InvariantCulture) != 0;
    }

    public bool MarkArchivePending(long id)
    {
        EnsureInitialized();
        using SqliteConnection connection = Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            UPDATE PhotoRecords
            SET ArchiveStatus = 'Pending', ArchiveError = ''
            WHERE Id = $id AND IsDeleted = 0
              AND ArchiveStatus IN ('Pending', 'Failed');
            """;
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteNonQuery() == 1;
    }

    public void UpdateArchiveState(
        long id,
        string status,
        string archivePath,
        string error,
        int attempts)
    {
        EnsureInitialized();
        using SqliteConnection connection = Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            UPDATE PhotoRecords
            SET ArchiveStatus = $status,
                ArchivePath = $path,
                ArchiveError = $error,
                ArchiveAttempts = $attempts
            WHERE Id = $id AND IsDeleted = 0;
            """;
        command.Parameters.AddWithValue(
            "$status",
            string.IsNullOrWhiteSpace(status) ? "Failed" : status.Trim());
        command.Parameters.AddWithValue("$path", archivePath?.Trim() ?? "");
        command.Parameters.AddWithValue("$error", error?.Trim() ?? "");
        command.Parameters.AddWithValue("$attempts", Math.Max(0, attempts));
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    private void EnsureSchema()
    {
        using SqliteConnection connection = Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS PhotoRecords (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                TrackingNumber TEXT NOT NULL DEFAULT '',
                Mode TEXT NOT NULL DEFAULT '',
                FilePath TEXT NOT NULL UNIQUE,
                CreatedAt TEXT NOT NULL,
                SourceDeviceId TEXT NOT NULL DEFAULT '',
                SourceDeviceName TEXT NOT NULL DEFAULT '',
                Width INTEGER NOT NULL DEFAULT 0,
                Height INTEGER NOT NULL DEFAULT 0,
                FileSizeBytes INTEGER NOT NULL DEFAULT 0,
                IsDeleted INTEGER NOT NULL DEFAULT 0,
                DeleteReason TEXT NOT NULL DEFAULT '',
                ArchivePath TEXT NOT NULL DEFAULT '',
                ArchiveStatus TEXT NOT NULL DEFAULT 'Disabled',
                ArchiveError TEXT NOT NULL DEFAULT '',
                ArchiveAttempts INTEGER NOT NULL DEFAULT 0,
                RecordingRecordId INTEGER NOT NULL DEFAULT 0,
                ContentSha256 TEXT NOT NULL DEFAULT '',
                SourceSessionId TEXT NOT NULL DEFAULT ''
            );
            CREATE INDEX IF NOT EXISTS IX_PhotoRecords_CreatedAt
              ON PhotoRecords(CreatedAt DESC, Id DESC);
            CREATE INDEX IF NOT EXISTS IX_PhotoRecords_TrackingNumber
              ON PhotoRecords(TrackingNumber);
            """;
        command.ExecuteNonQuery();
        EnsureOptionalColumns(connection);
    }

    private static void EnsureOptionalColumns(SqliteConnection connection)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "PRAGMA table_info(PhotoRecords);";
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (SqliteDataReader reader = command.ExecuteReader())
        {
            while (reader.Read())
                columns.Add(reader.GetString(1));
        }
        if (!columns.Contains("ArchiveStatus"))
            Execute(connection, "ALTER TABLE PhotoRecords ADD COLUMN ArchiveStatus TEXT NOT NULL DEFAULT 'Disabled';");
        if (!columns.Contains("ArchiveError"))
            Execute(connection, "ALTER TABLE PhotoRecords ADD COLUMN ArchiveError TEXT NOT NULL DEFAULT '';");
        if (!columns.Contains("ArchiveAttempts"))
            Execute(connection, "ALTER TABLE PhotoRecords ADD COLUMN ArchiveAttempts INTEGER NOT NULL DEFAULT 0;");
        if (!columns.Contains("RecordingRecordId"))
            Execute(connection, "ALTER TABLE PhotoRecords ADD COLUMN RecordingRecordId INTEGER NOT NULL DEFAULT 0;");
        if (!columns.Contains("ContentSha256"))
            Execute(connection, "ALTER TABLE PhotoRecords ADD COLUMN ContentSha256 TEXT NOT NULL DEFAULT '';");
        if (!columns.Contains("SourceSessionId"))
            Execute(connection, "ALTER TABLE PhotoRecords ADD COLUMN SourceSessionId TEXT NOT NULL DEFAULT '';");
        Execute(
            connection,
            """
            CREATE INDEX IF NOT EXISTS IX_PhotoRecords_RecordingRecordId
              ON PhotoRecords(RecordingRecordId, CreatedAt, Id);
            CREATE INDEX IF NOT EXISTS IX_PhotoRecords_ContentSha256
              ON PhotoRecords(ContentSha256);
            CREATE UNIQUE INDEX IF NOT EXISTS IX_PhotoRecords_SourceSession
              ON PhotoRecords(SourceDeviceId, SourceSessionId)
              WHERE SourceSessionId <> '';
            """);
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection($"Data Source={_databasePath}");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;";
        command.ExecuteNonQuery();
        return connection;
    }

    private void EnsureInitialized()
    {
        if (_schemaReady)
            return;
        lock (_schemaSync)
        {
            if (_schemaReady)
                return;
            string? directory = Path.GetDirectoryName(_databasePath);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);
            EnsureSchema();
            _schemaReady = true;
        }
    }

    private static PhotoRecord Read(SqliteDataReader reader) =>
        new(
            Id: reader.GetInt64(0),
            TrackingNumber: reader.GetString(1),
            Mode: reader.GetString(2),
            FilePath: reader.GetString(3),
            CreatedAt: DateTimeOffset.Parse(
                reader.GetString(4),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind),
            SourceDeviceId: reader.GetString(5),
            SourceDeviceName: reader.GetString(6),
            Width: reader.GetInt32(7),
            Height: reader.GetInt32(8),
            FileSizeBytes: reader.GetInt64(9),
            IsDeleted: reader.GetInt64(10) != 0,
            DeleteReason: reader.GetString(11),
            ArchivePath: reader.GetString(12),
            ArchiveStatus: reader.GetString(13),
            ArchiveError: reader.GetString(14),
            ArchiveAttempts: reader.GetInt32(15),
            RecordingRecordId: reader.GetInt64(16),
            ContentSha256: reader.GetString(17),
            SourceSessionId: reader.GetString(18));
}
