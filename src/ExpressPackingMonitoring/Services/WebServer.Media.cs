using ExpressPackingMonitoring.Data;
using System.Net;

namespace ExpressPackingMonitoring.Services
{
    public sealed partial class WebServer
    {
        private const int MaximumMediaPage = 200;

        private void HandleSearchMedia(HttpListenerContext ctx)
        {
            var qs = ctx.Request.QueryString;
            string keyword = qs["keyword"] ?? qs["q"] ?? "";
            DateTime? startDate = DateTime.TryParse(qs["start"], out DateTime parsedStartDate)
                ? parsedStartDate
                : null;
            DateTime? endDate = DateTime.TryParse(qs["end"], out DateTime parsedEndDate)
                ? parsedEndDate
                : null;
            int requestedPage = int.TryParse(qs["page"], out int parsedPage)
                ? parsedPage
                : 1;
            if (requestedPage is < 1 or > MaximumMediaPage)
            {
                SendJson(ctx, 400, new
                {
                    errorCode = "invalid_media_page",
                    error = $"媒体页码必须在 1 到 {MaximumMediaPage} 之间"
                });
                return;
            }
            int page = requestedPage;
            int pageSize = int.TryParse(qs["size"], out int parsedSize)
                ? Math.Clamp(parsedSize, 1, 100)
                : 20;
            string sourceType = qs["sourceType"] ?? "";
            string deviceId = qs["deviceId"] ?? "";
            string sourceName = qs["sourceName"] ?? "";
            IReadOnlyList<string> deviceIds = (qs["deviceIds"] ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Take(50)
                .ToArray();
            string mode = RecordingModeFilter.Normalize(qs["mode"]);
            string mediaType = (qs["mediaType"] ?? qs["kind"] ?? "")
                .Trim()
                .ToLowerInvariant();
            bool includeVideos = mediaType is not ("photo" or "image");
            bool includePhotos = mediaType is not ("video" or "recording");

            int required = page * pageSize;
            IReadOnlyList<VideoRecord> videos;
            int videoTotal;
            if (includeVideos)
            {
                videos = LoadVideoWindow(
                    startDate,
                    endDate,
                    keyword,
                    required,
                    sourceType,
                    deviceId,
                    sourceName,
                    mode,
                    deviceIds,
                    out videoTotal);
            }
            else
            {
                videos = [];
                videoTotal = 0;
            }
            IReadOnlyList<PhotoRecord> photos;
            int photoTotal;
            if (_photoStore == null || !includePhotos)
            {
                photos = [];
                photoTotal = 0;
            }
            else
            {
                photos = LoadPhotoWindow(
                    startDate,
                    endDate,
                    keyword,
                    required,
                    mode,
                    deviceId,
                    sourceName,
                    deviceIds,
                    out photoTotal);
            }

            IReadOnlyDictionary<string, string> currentSourceNames =
                GetCurrentSourceDeviceNames();
            IReadOnlyList<string> unavailableLocations =
                GetUnavailableStorageLocations();
            IReadOnlyDictionary<long, int> photoCounts =
                _photoStore?.CountByRecordingIds(videos.Select(video => video.Id).ToArray())
                ?? new Dictionary<long, int>();

            var merged = new List<(DateTime SortTime, int KindOrder, object Item)>(
                videos.Count + photos.Count);
            merged.AddRange(videos.Select(video => (
                video.StartTime,
                0,
                BuildMediaVideoItem(
                    video,
                    currentSourceNames,
                    unavailableLocations,
                    photoCounts.GetValueOrDefault(video.Id)))));
            merged.AddRange(photos.Select(photo => (
                photo.CreatedAt.LocalDateTime,
                1,
                BuildMediaPhotoItem(photo))));

            var pageItems = merged
                .OrderByDescending(item => item.SortTime)
                .ThenBy(item => item.KindOrder)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .Select(item => item.Item)
                .ToArray();
            int total = videoTotal + photoTotal;
            SendJson(ctx, 200, new
            {
                total,
                videoTotal,
                photoTotal,
                mediaType = mediaType is "photo" or "image"
                    ? "photo"
                    : mediaType is "video" or "recording"
                        ? "video"
                        : "all",
                page,
                pageSize,
                maxPage = MaximumMediaPage,
                data = pageItems
            });
        }

        private IReadOnlyList<VideoRecord> LoadVideoWindow(
            DateTime? startDate,
            DateTime? endDate,
            string keyword,
            int required,
            string sourceType,
            string deviceId,
            string sourceName,
            string mode,
            IReadOnlyList<string> deviceIds,
            out int total)
        {
            var result = new List<VideoRecord>(Math.Min(required, 100));
            total = 0;
            int page = 1;
            while (result.Count < required)
            {
                var batch = _db.QueryVideosPaged(
                    startDate,
                    endDate,
                    string.IsNullOrWhiteSpace(keyword) ? null : keyword,
                    page,
                    100,
                    includeDeleted: !string.IsNullOrWhiteSpace(keyword),
                    searchMode: VideoSearchMode.BroadContains,
                    sourceType: sourceType,
                    deviceId: deviceId,
                    sourceDeviceName: sourceName,
                    mode: mode,
                    deviceIds: deviceIds,
                    keywordDeviceIds: ResolveKeywordDeviceIds(keyword));
                total = batch.Total;
                if (page == 1)
                    result.Capacity = Math.Min(required, total);
                result.AddRange(batch.Records);
                if (batch.Records.Count < 100 || result.Count >= total)
                    break;
                page++;
            }
            return result.Take(required).ToArray();
        }

        private IReadOnlyList<PhotoRecord> LoadPhotoWindow(
            DateTime? startDate,
            DateTime? endDate,
            string keyword,
            int required,
            string mode,
            string deviceId,
            string sourceName,
            IReadOnlyList<string> deviceIds,
            out int total)
        {
            var result = new List<PhotoRecord>(Math.Min(required, 200));
            total = 0;
            for (int offset = 0; offset < required; offset += 200)
            {
                PhotoQueryPage batch = _photoStore!.QueryPage(
                    keyword,
                    offset,
                    Math.Min(200, required - offset),
                    startDate.HasValue
                        ? new DateTimeOffset(startDate.Value.Date)
                        : null,
                    endDate.HasValue
                        ? new DateTimeOffset(endDate.Value.Date.AddDays(1))
                        : null,
                    mode,
                    deviceId,
                    sourceName,
                    deviceIds,
                    standaloneOnly: true);
                total = batch.Total;
                result.AddRange(batch.Items);
                if (result.Count >= total)
                    break;
            }
            return result.Take(required).ToArray();
        }

        private object BuildMediaVideoItem(
            VideoRecord record,
            IReadOnlyDictionary<string, string> currentSourceNames,
            IReadOnlyList<string> unavailableLocations,
            int photoCount)
        {
            string? playbackPath = PlaybackFileResolver.ResolvePlaybackPath(record);
            bool exists = !record.IsDeleted && !string.IsNullOrWhiteSpace(playbackPath);
            return new
            {
                mediaType = "video",
                record.Id,
                record.OrderId,
                trackingNumber = record.TrackingNumber ?? "",
                sourceOrderId = record.SourceOrderId ?? "",
                buyerMessage = record.BuyerMessage ?? "",
                sellerMemo = record.SellerMemo ?? "",
                productInfo = record.ProductInfo ?? "",
                orderInfoPushTime = record.OrderInfoPushTime?.ToString("yyyy-MM-dd HH:mm:ss") ?? "",
                record.Mode,
                record.FileName,
                filePath = record.FilePath ?? "",
                videoCodec = record.VideoCodec ?? "",
                sourceType = record.SourceType ?? "pc",
                sourceDeviceId = record.SourceDeviceId ?? "",
                sourceDeviceName = VideoSourceNameResolver.ResolveDisplayName(
                    currentSourceNames,
                    record.SourceType ?? "",
                    record.SourceDeviceId ?? "",
                    record.SourceDeviceName ?? "",
                    record.SourceDeviceKind ?? "",
                    _nodeName),
                sourceDeviceKind = record.SourceDeviceKind ?? "",
                sizeMB = Math.Round(record.FileSizeBytes / 1048576.0, 1),
                startTime = record.StartTime.ToString("yyyy-MM-dd HH:mm:ss"),
                durationSec = Math.Round(record.DurationSeconds, 0),
                duration = TimeSpan.FromSeconds(record.DurationSeconds).ToString(@"mm\:ss"),
                photoCount,
                status = record.IsDeleted
                    ? "deleted"
                    : (string.IsNullOrWhiteSpace(playbackPath) ? "missing" : "available"),
                statusReason = record.IsDeleted
                    ? (string.IsNullOrWhiteSpace(record.DeleteReason) ? "已清理" : record.DeleteReason)
                    : (string.IsNullOrWhiteSpace(playbackPath)
                        ? "监控端未在记录的文件位置找到录像，可能已被移动、删除或清理"
                        : ""),
                exists,
                storageUnavailable = !record.IsDeleted
                    && string.IsNullOrWhiteSpace(playbackPath)
                    && StorageAvailabilityPolicy.IsUnderUnavailableLocation(
                        record.FilePath,
                        unavailableLocations),
                playUrl = $"/api/videos/{record.Id}/play?compat=0",
                thumbnailUrl = $"/api/videos/{record.Id}/thumbnail"
            };
        }

        private static object BuildMediaPhotoItem(PhotoRecord photo) => new
        {
            mediaType = "photo",
            id = photo.Id,
            orderId = photo.TrackingNumber ?? "",
            trackingNumber = photo.TrackingNumber ?? "",
            mode = photo.Mode ?? "",
            createdAt = photo.CreatedAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"),
            startTime = photo.CreatedAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"),
            sourceDeviceId = photo.SourceDeviceId ?? "",
            sourceDeviceName = string.IsNullOrWhiteSpace(photo.SourceDeviceName)
                ? "本机"
                : photo.SourceDeviceName,
            width = photo.Width,
            height = photo.Height,
            fileSizeBytes = photo.FileSizeBytes,
            sizeMB = photo.FileSizeBytes / 1048576.0,
            archiveStatus = photo.ArchiveStatus,
            thumbnailUrl = $"/api/photos/{photo.Id}/thumbnail",
            downloadUrl = $"/api/photos/{photo.Id}/download",
            status = File.Exists(photo.FilePath) ? "available" : "missing",
            exists = File.Exists(photo.FilePath)
        };
    }
}
