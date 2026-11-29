using System.Globalization;
using Microsoft.Data.Sqlite;

namespace ExpressPackingMonitoring.Data;

internal sealed record TransferFileRecord(
    long Id,
    string TransferKind,
    string SourceSessionId,
    string SourceDeviceId,
    string SourceDeviceName,
    string FileName,
    string FilePath,
    string ContentType,
    long FileSizeBytes,
    string ContentSha256,
    DateTimeOffset CreatedAt,
    string MetadataJson);

public sealed class TransferFileStore
{
    private readonly string _databasePath;
    private readonly object _schemaSync = new();
    private bool _schemaReady;

    internal TransferFileStore(string databasePath)
    {
        _databasePath = Path.GetFullPath(databasePath);
    }

    internal TransferFileRecord Add(
        string transferKind,
        string sourceSessionId,
        string sourceDeviceId,
        string sourceDeviceName,
        string fileName,
        string filePath,
        string contentType,
        long fileSizeBytes,
        string contentSha256,
        DateTimeOffset createdAt,
        string metadataJson)
    {
        EnsureInitialized();
        using SqliteConnection connection = Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO TransferFiles
              (TransferKind, SourceSessionId, SourceDeviceId,
               SourceDeviceName, FileName, FilePath, ContentType,
               FileSizeBytes, ContentSha256, CreatedAt, MetadataJson)
            VALUES
              ($kind, $sessionId, $deviceId, $deviceName, $fileName,
               $path, $contentType, $size, $sha, $created, $metadata);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$kind", transferKind.Trim());
        command.Parameters.AddWithValue("$sessionId", sourceSessionId.Trim());
        command.Parameters.AddWithValue("$deviceId", sourceDeviceId.Trim());
        command.Parameters.AddWithValue("$deviceName", sourceDeviceName.Trim());
        command.Parameters.AddWithValue("$fileName", fileName.Trim());
        command.Parameters.AddWithValue("$path", Path.GetFullPath(filePath));
        command.Parameters.AddWithValue(
            "$contentType",
            contentType.Trim().ToLowerInvariant());
        command.Parameters.AddWithValue("$size", Math.Max(0, fileSizeBytes));
        command.Parameters.AddWithValue(
            "$sha",
            contentSha256.Trim().ToLowerInvariant());
        command.Parameters.AddWithValue(
            "$created",
            createdAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue(
            "$metadata",
            string.IsNullOrWhiteSpace(metadataJson)
                ? "{}"
                : metadataJson);
        long id = Convert.ToInt64(
            command.ExecuteScalar(),
            CultureInfo.InvariantCulture);
        return Get(id)
            ?? throw new InvalidOperationException("文件记录写入后无法读取");
    }

    internal TransferFileRecord? Get(long id)
    {
        EnsureInitialized();
        using SqliteConnection connection = Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM TransferFiles WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", id);
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    internal TransferFileRecord? GetBySourceSession(
        string sourceDeviceId,
        string sourceSessionId)
    {
        EnsureInitialized();
        using SqliteConnection connection = Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT *
            FROM TransferFiles
            WHERE SourceDeviceId = $deviceId
              AND SourceSessionId = $sessionId
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$deviceId", sourceDeviceId.Trim());
        command.Parameters.AddWithValue("$sessionId", sourceSessionId.Trim());
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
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
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS TransferFiles (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    TransferKind TEXT NOT NULL,
                    SourceSessionId TEXT NOT NULL,
                    SourceDeviceId TEXT NOT NULL,
                    SourceDeviceName TEXT NOT NULL,
                    FileName TEXT NOT NULL,
                    FilePath TEXT NOT NULL UNIQUE,
                    ContentType TEXT NOT NULL,
                    FileSizeBytes INTEGER NOT NULL DEFAULT 0,
                    ContentSha256 TEXT NOT NULL DEFAULT '',
                    CreatedAt TEXT NOT NULL,
                    MetadataJson TEXT NOT NULL DEFAULT '{}'
                );
                CREATE UNIQUE INDEX IF NOT EXISTS IX_TransferFiles_SourceSession
                  ON TransferFiles(SourceDeviceId, SourceSessionId);
                CREATE INDEX IF NOT EXISTS IX_TransferFiles_CreatedAt
                  ON TransferFiles(CreatedAt, Id);
                """;
            command.ExecuteNonQuery();
            _schemaReady = true;
        }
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

    private static TransferFileRecord Read(SqliteDataReader reader) =>
        new(
            Id: reader.GetInt64(0),
            TransferKind: reader.GetString(1),
            SourceSessionId: reader.GetString(2),
            SourceDeviceId: reader.GetString(3),
            SourceDeviceName: reader.GetString(4),
            FileName: reader.GetString(5),
            FilePath: reader.GetString(6),
            ContentType: reader.GetString(7),
            FileSizeBytes: reader.GetInt64(8),
            ContentSha256: reader.GetString(9),
            CreatedAt: DateTimeOffset.Parse(
                reader.GetString(10),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind),
            MetadataJson: reader.GetString(11));
}
