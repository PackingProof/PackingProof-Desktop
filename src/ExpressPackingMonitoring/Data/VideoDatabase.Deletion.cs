using System;
using System.Collections.Generic;

namespace ExpressPackingMonitoring.Data;

public partial class VideoDatabase
{
    /// <summary>
    /// 用户删除完成（本地与网络端均已删除或无需删除）后标记记录删除并写入删除日志。
    /// </summary>
    public bool MarkRecordDeletedById(
        long recordId,
        string reason,
        string reasonCode = "",
        IReadOnlyCollection<long>? linkedPhotoIds = null,
        string linkedPhotoDeleteReason = "")
    {
        lock (_lock)
        {
            using var transaction = _connection.BeginTransaction();
            try
            {
                int updated;
                using (var cmd = _connection.CreateCommand())
                {
                    cmd.Transaction = transaction;
                    cmd.CommandText = @"
                        UPDATE VideoRecords SET
                            IsDeleted = 1,
                            DeletedAt = @deletedAt,
                            DeleteReason = @reason,
                            DeleteReasonCode = @reasonCode,
                            ArchiveStatus = @archiveStatus
                        WHERE Id = @id AND IsDeleted = 0;";
                    cmd.Parameters.AddWithValue("@deletedAt", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                    cmd.Parameters.AddWithValue("@reason", reason ?? "");
                    cmd.Parameters.AddWithValue("@reasonCode", reasonCode?.Trim() ?? "");
                    cmd.Parameters.AddWithValue("@archiveStatus", VideoArchiveStatus.LocalDeleted);
                    cmd.Parameters.AddWithValue("@id", recordId);
                    updated = cmd.ExecuteNonQuery();
                }

                if (updated == 0)
                {
                    transaction.Rollback();
                    return false;
                }

                using (var cmd = _connection.CreateCommand())
                {
                    cmd.Transaction = transaction;
                    cmd.CommandText = @"
                        INSERT INTO DeleteLogs (FilePath, OrderId, FileSizeBytes, DeletedAt, Reason)
                        SELECT FilePath, OrderId, FileSizeBytes, @deletedAt, @reason
                        FROM VideoRecords WHERE Id = @id
                        LIMIT 1;";
                    cmd.Parameters.AddWithValue("@deletedAt", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                    cmd.Parameters.AddWithValue("@reason", reason ?? "");
                    cmd.Parameters.AddWithValue("@id", recordId);
                    cmd.ExecuteNonQuery();
                }

                if (linkedPhotoIds is { Count: > 0 })
                {
                    string photoReason = string.IsNullOrWhiteSpace(linkedPhotoDeleteReason)
                        ? reason ?? ""
                        : linkedPhotoDeleteReason.Trim();
                    var placeholders = new List<string>(linkedPhotoIds.Count);
                    int index = 0;
                    foreach (long photoId in linkedPhotoIds)
                    {
                        if (photoId <= 0)
                            continue;
                        placeholders.Add($"@photoId{index++}");
                    }

                    if (placeholders.Count > 0)
                    {
                        string inClause = string.Join(", ", placeholders);
                        using (var cmd = _connection.CreateCommand())
                        {
                            cmd.Transaction = transaction;
                            cmd.CommandText = $@"
                                INSERT INTO DeleteLogs
                                    (FilePath, OrderId, FileSizeBytes, DeletedAt, Reason)
                                SELECT FilePath, TrackingNumber, FileSizeBytes, @deletedAt, @reason
                                FROM PhotoRecords
                                WHERE Id IN ({inClause}) AND IsDeleted = 0;";
                            cmd.Parameters.AddWithValue("@deletedAt", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                            cmd.Parameters.AddWithValue("@reason", photoReason);
                            index = 0;
                            foreach (long photoId in linkedPhotoIds)
                            {
                                if (photoId <= 0)
                                    continue;
                                cmd.Parameters.AddWithValue($"@photoId{index++}", photoId);
                            }
                            cmd.ExecuteNonQuery();
                        }

                        using (var cmd = _connection.CreateCommand())
                        {
                            cmd.Transaction = transaction;
                            cmd.CommandText = $@"
                                UPDATE PhotoRecords
                                SET IsDeleted = 1, DeleteReason = @reason
                                WHERE Id IN ({inClause}) AND IsDeleted = 0;";
                            cmd.Parameters.AddWithValue("@reason", photoReason);
                            index = 0;
                            foreach (long photoId in linkedPhotoIds)
                            {
                                if (photoId <= 0)
                                    continue;
                                cmd.Parameters.AddWithValue($"@photoId{index++}", photoId);
                            }
                            cmd.ExecuteNonQuery();
                        }
                    }
                }

                transaction.Commit();
                return true;
            }
            catch
            {
                try { transaction.Rollback(); } catch { }
                return false;
            }
        }
    }
}
