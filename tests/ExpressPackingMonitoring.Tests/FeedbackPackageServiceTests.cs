using ExpressPackingMonitoring.Config;
using ExpressPackingMonitoring.Data;
using ExpressPackingMonitoring.Services;
using Microsoft.Data.Sqlite;
using System.IO;
using System.IO.Compression;
using System.Text;
using Xunit;

namespace ExpressPackingMonitoring.Tests;

public sealed class FeedbackPackageServiceTests
{
    private static string CreateTempDirectory()
    {
        string directory = Path.Combine(
            Path.GetTempPath(),
            "epm-feedback-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void DeleteTempDirectory(string directory)
    {
        using var connection = new SqliteConnection(
            $"Data Source={Path.Combine(directory, "videos.db")}");
        SqliteConnection.ClearPool(connection);
        try { Directory.Delete(directory, true); } catch { }
    }

    private static WindowsSystemEventLogSnapshot EmptySystemEvents()
    {
        DateTimeOffset now = DateTimeOffset.Now;
        return new WindowsSystemEventLogSnapshot(
            now.Subtract(TimeSpan.FromDays(7)),
            now,
            [],
            Truncated: false);
    }

    [Fact]
    public void CreatePackage_BundlesLogsRedactedConfigDatabaseAndInfo()
    {
        string directory = CreateTempDirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(directory, "log"));
            File.WriteAllText(
                Path.Combine(directory, "log", "runtime.log"),
                "line1\nline2\n",
                Encoding.UTF8);
            File.WriteAllText(
                Path.Combine(directory, "config.json"),
                "{\"WebAccessKey\":\"secret-key-123456\",\"LastKnownHostAccessKey\":\"host-secret\",\"Language\":\"zh-Hans\"}",
                Encoding.UTF8);
            using (var database = new VideoDatabase(Path.Combine(directory, "videos.db")))
            {
                database.InsertVideoRecord(
                    "FEEDBACK-TEST",
                    "shipping",
                    "h264",
                    "libx264",
                    Path.Combine(directory, "video.mp4"),
                    DateTime.Now.AddHours(-1));
            }
            using (var scanEvents = new ScanEventStore(Path.Combine(directory, "scan-events.db")))
            {
                string now = DateTimeOffset.UtcNow.ToString("O");
                scanEvents.UpsertBatch(
                [
                    new ScanEventRecord
                    {
                        EventId = "feedback-scan-event",
                        OccurredAtUtc = now,
                        LastOccurredAtUtc = now,
                        UpdatedAtUtc = now,
                        Source = "scanner_global",
                        RawCode = "FEEDBACK-SCAN",
                        NormalizedOrder = "FEEDBACK-SCAN",
                        Action = "Start",
                        Reason = "Ready",
                        Outcome = "started"
                    }
                ]);
            }

            var service = new FeedbackPackageService(
                directory,
                appVersion: "v0.0.39",
                commitId: "abc12345",
                hardwareInfoProvider: () => new FeedbackHardwareInfo(
                    "Test CPU",
                    12,
                    32UL * 1024 * 1024 * 1024,
                    [new FeedbackGpuInfo("Test GPU", "31.2.3.4")],
                    "ffmpeg version 4.4.1-test",
                    "ONNX Runtime 1.23.0；vision-obb.onnx；wallbill_yolo11n_obb_v3；训练第 3 次"),
                systemEventProvider: () =>
                {
                    WindowsSystemEventLogSnapshot empty = EmptySystemEvents();
                    return empty with
                    {
                        Events =
                        [
                            new WindowsSystemEventLogEntry(
                                empty.CollectedAt.AddMinutes(-1),
                                "Display",
                                4101,
                                "错误",
                                "显示驱动程序停止响应并已恢复")
                        ]
                    };
                });
            string zipPath = service.CreatePackage(out IReadOnlyList<string> warnings);

            Assert.True(File.Exists(zipPath));
            Assert.StartsWith("PackingProof_Feedback_", Path.GetFileName(zipPath));
            Assert.Empty(warnings);
            Assert.DoesNotContain(
                Directory.GetDirectories(Path.Combine(directory, "cache", "feedback")),
                dir => Path.GetFileName(dir).StartsWith("staging-", StringComparison.Ordinal));

            using (var zip = ZipFile.OpenRead(zipPath))
            {
                string[] names = zip.Entries.Select(entry => entry.FullName).ToArray();
                Assert.Contains("config.json", names);
                Assert.Contains("log/runtime.log", names);
                Assert.Contains("videos.db", names);
                Assert.Contains("scan-events.db", names);
                Assert.Contains("log/windows-system-events.txt", names);
                Assert.Contains("feedback-info.txt", names);

                string configText = ReadEntry(zip, "config.json");
                Assert.DoesNotContain("secret-key-123456", configText);
                Assert.DoesNotContain("host-secret", configText);
                Assert.Contains("已脱敏", configText);

                string infoText = ReadEntry(zip, "feedback-info.txt");
                Assert.Contains("v0.0.39", infoText);
                Assert.Contains("abc12345", infoText);
                Assert.Contains("CPU：Test CPU", infoText);
                Assert.Contains("逻辑处理器：12", infoText);
                Assert.Contains("物理内存：32.0 GB", infoText);
                Assert.Contains("GPU 1：Test GPU（驱动 31.2.3.4）", infoText);
                Assert.Contains("FFmpeg：ffmpeg version 4.4.1-test", infoText);
                Assert.Contains("YOLO/ONNX：ONNX Runtime 1.23.0", infoText);
                Assert.Contains("训练第 3 次", infoText);

                string systemEvents = ReadEntry(
                    zip,
                    "log/windows-system-events.txt");
                Assert.Contains("Display / 4101", systemEvents);
                Assert.Contains("显示驱动程序停止响应并已恢复", systemEvents);
            }

            string snapshotPath = Path.Combine(directory, "snapshot.db");
            ExtractEntry(zipPath, "videos.db", snapshotPath);
            using var snapshot = new VideoDatabase(snapshotPath);
            Assert.True(snapshot.OrderIdExistsRecent("FEEDBACK-TEST"));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void CreatePackage_TailsOversizedLog()
    {
        string directory = CreateTempDirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(directory, "log"));
            var head = new byte[FeedbackPackageService.MaxLogBytes / 2];
            Array.Fill(head, (byte)'A');
            var tail = new byte[FeedbackPackageService.MaxLogBytes];
            Array.Fill(tail, (byte)'B');
            File.WriteAllBytes(
                Path.Combine(directory, "log", "big.log"),
                head.Concat(tail).ToArray());

            var service = new FeedbackPackageService(
                directory,
                systemEventProvider: EmptySystemEvents);
            string zipPath = service.CreatePackage(out _);

            string extracted = Path.Combine(directory, "big-tail.log");
            ExtractEntry(zipPath, "log/big.log", extracted);
            byte[] content = File.ReadAllBytes(extracted);
            Assert.Equal(FeedbackPackageService.MaxLogBytes, content.Length);
            Assert.All(content, b => Assert.Equal((byte)'B', b));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void CreatePackage_IncludesLatestCrashDumpOnly()
    {
        string directory = CreateTempDirectory();
        try
        {
            string dumpDirectory = Path.Combine(directory, "dumps");
            Directory.CreateDirectory(dumpDirectory);
            string olderDump = Path.Combine(dumpDirectory, "crash_older.dmp");
            string latestDump = Path.Combine(dumpDirectory, "crash_latest.dmp");
            File.WriteAllBytes(olderDump, [1, 2, 3]);
            File.WriteAllBytes(latestDump, [4, 5, 6, 7]);
            File.SetLastWriteTimeUtc(olderDump, DateTime.UtcNow.AddMinutes(-5));
            File.SetLastWriteTimeUtc(latestDump, DateTime.UtcNow);

            var service = new FeedbackPackageService(
                directory,
                systemEventProvider: EmptySystemEvents);
            string zipPath = service.CreatePackage(out _);

            using var zip = ZipFile.OpenRead(zipPath);
            Assert.Null(zip.GetEntry("dumps/crash_older.dmp"));
            ZipArchiveEntry entry = Assert.IsType<ZipArchiveEntry>(
                zip.GetEntry("dumps/crash_latest.dmp"));
            using Stream stream = entry.Open();
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            Assert.Equal(new byte[] { 4, 5, 6, 7 }, copy.ToArray());
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void CreatePackage_NoLongerEmitsMailDraftBeside()
    {
        string directory = CreateTempDirectory();
        try
        {
            var service = new FeedbackPackageService(
                directory,
                appVersion: "v0.0.39",
                commitId: "abc12345",
                systemEventProvider: EmptySystemEvents);
            string zipPath = service.CreatePackage(out _);

            // 诊断包只产出压缩包：邮件包（.eml 草稿）整套已移除，
            // 用户拿到的就是这一个 zip，由自己作为附件发送。
            Assert.True(File.Exists(zipPath));
            Assert.Empty(Directory.GetFiles(directory, "*.eml", SearchOption.AllDirectories));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void CreatePackage_SkipsLockedLogWithWarning()
    {
        string directory = CreateTempDirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(directory, "log"));
            string lockedPath = Path.Combine(directory, "log", "locked.log");
            File.WriteAllText(lockedPath, "locked content", Encoding.UTF8);
            using var lockStream = new FileStream(
                lockedPath,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None);

            var service = new FeedbackPackageService(
                directory,
                systemEventProvider: EmptySystemEvents);
            string zipPath = service.CreatePackage(out IReadOnlyList<string> warnings);

            Assert.Contains(warnings, warning => warning.Contains("locked.log"));
            using var zip = ZipFile.OpenRead(zipPath);
            Assert.Null(zip.GetEntry("log/locked.log"));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void CreatePackage_MissingDatabaseReportsWarning()
    {
        string directory = CreateTempDirectory();
        try
        {
            var service = new FeedbackPackageService(
                directory,
                systemEventProvider: EmptySystemEvents);
            string zipPath = service.CreatePackage(out IReadOnlyList<string> warnings);

            Assert.Contains(warnings, warning => warning.Contains("videos.db"));
            using var zip = ZipFile.OpenRead(zipPath);
            Assert.Null(zip.GetEntry("videos.db"));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void CreatePackage_PrunesOldFeedbackPackagesButKeepsUnrelatedFiles()
    {
        string directory = CreateTempDirectory();
        try
        {
            string feedbackDir = Path.Combine(directory, "cache", "feedback");
            Directory.CreateDirectory(feedbackDir);
            for (int index = 0; index < 12; index++)
            {
                string oldZipPath = Path.Combine(
                    feedbackDir,
                    $"PackingProof_Feedback_20260101-{index:D2}.zip");
                File.WriteAllText(oldZipPath, "old", Encoding.UTF8);
                File.SetLastWriteTimeUtc(oldZipPath, DateTime.UtcNow.AddDays(-30 + index));
            }
            string unrelated = Path.Combine(feedbackDir, "other.zip");
            File.WriteAllText(unrelated, "keep", Encoding.UTF8);

            var service = new FeedbackPackageService(
                directory,
                systemEventProvider: EmptySystemEvents);
            string zipPath = service.CreatePackage(out _);

            string[] remainingZips = Directory.GetFiles(feedbackDir, "PackingProof_Feedback_*.zip");
            Assert.Equal(FeedbackPackageService.MaxPackagesToKeep, remainingZips.Length);
            Assert.True(File.Exists(unrelated));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void CreatePackage_SystemEventFailureDoesNotBlockFeedbackPackage()
    {
        string directory = CreateTempDirectory();
        try
        {
            var service = new FeedbackPackageService(
                directory,
                systemEventProvider: () =>
                    throw new InvalidOperationException("event log unavailable"));

            string zipPath = service.CreatePackage(out IReadOnlyList<string> warnings);

            Assert.True(File.Exists(zipPath));
            Assert.Contains(
                warnings,
                warning => warning.Contains("Windows 系统事件读取失败"));
            using var zip = ZipFile.OpenRead(zipPath);
            Assert.Null(zip.GetEntry("log/windows-system-events.txt"));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void SystemEventRedaction_RemovesIdentityPathsAndNetworkAddresses()
    {
        var context = new WindowsSystemEventRedactionContext(
            ComputerName: "OFFICE-PC",
            UserName: "alice",
            UserDomain: "CORP",
            UserProfile: @"C:\Users\alice",
            UserDataDirectory: @"C:\Users\alice\AppData\Local\PackingProof");
        string message =
            @"PC OFFICE-PC CORP\alice FABRIKAM\bob C:\Users\alice\Desktop\a.txt "
            + @"C:\Users\alice\AppData\Local\PackingProof\log "
            + @"DOMAIN\张三 "
            + @"""D:\CustomerProject\secret path\output.log"" failed to load, error 5 "
            + @"C:\Program Files\Vendor\driver.exe failed to start, error 577 "
            + @"C:\foo\bar.exe failed, see D:\logs\app.log "
            + @"\\fileserver\customer-share\private\a.txt "
            + @"S-1-5-21-1004336348-1177238915-682003330-1001 "
            + "192.168.1.25 2001:db8::25 ::1 ::ffff:192.0.2.9 "
            + "AA-BB-CC-DD-EE-FF alice@example.com ACPI\\PNP0A08 "
            + "HKLM\\SOFTWARE Microsoft\\Windows NVIDIA\\Control "
            + @"PCI\VEN_10DE&DEV_1234&SUBSYS_1234&REV_A1\4&123&0&0008 "
            + @"USB\VID_1234&PID_5678\SERIAL "
            + @"SWD\WPDBUSENUM\{GUID}\0000 "
            + @"BTHENUM\{GUID}_VID&0001000B_PID&0000\7&123&0&0 "
            + @"USBSTOR\DISK&VEN_SANDISK&PROD_ULTRA\1234567890";

        string redacted = WindowsSystemEventLogRedactor.Redact(
            message,
            context);

        Assert.DoesNotContain("OFFICE-PC", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("alice", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("FABRIKAM", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("张三", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(@"D:\CustomerProject", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"\\fileserver", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("S-1-5-21", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("192.168.1.25", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("2001:db8::25", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("::1", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("::ffff:192.0.2.9", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AA-BB-CC-DD-EE-FF", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("alice@example.com", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<计算机>", redacted, StringComparison.Ordinal);
        Assert.Contains("<用户>", redacted, StringComparison.Ordinal);
        Assert.Contains("<SID>", redacted, StringComparison.Ordinal);
        Assert.Contains("<IP>", redacted, StringComparison.Ordinal);
        Assert.Contains("<MAC>", redacted, StringComparison.Ordinal);
        Assert.Contains("<邮箱>", redacted, StringComparison.Ordinal);
        Assert.Contains("<本地路径>", redacted, StringComparison.Ordinal);
        Assert.Contains("<网络路径>", redacted, StringComparison.Ordinal);
        Assert.Contains("failed to load, error 5", redacted, StringComparison.Ordinal);
        Assert.Contains("failed to start, error 577", redacted, StringComparison.Ordinal);
        Assert.Contains("failed, see", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(@"C:\Program Files", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"D:\logs\app.log", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"ACPI\PNP0A08", redacted, StringComparison.Ordinal);
        Assert.Contains(@"HKLM\SOFTWARE", redacted, StringComparison.Ordinal);
        Assert.Contains(@"Microsoft\Windows", redacted, StringComparison.Ordinal);
        Assert.Contains(@"NVIDIA\Control", redacted, StringComparison.Ordinal);
        Assert.Contains(
            @"PCI\VEN_10DE&DEV_1234&SUBSYS_1234&REV_A1\4&123&0&0008",
            redacted,
            StringComparison.Ordinal);
        Assert.Contains(
            @"USB\VID_1234&PID_5678\SERIAL",
            redacted,
            StringComparison.Ordinal);
        Assert.Contains(
            @"SWD\WPDBUSENUM\{GUID}\0000",
            redacted,
            StringComparison.Ordinal);
        Assert.Contains(
            @"BTHENUM\{GUID}_VID&0001000B_PID&0000\7&123&0&0",
            redacted,
            StringComparison.Ordinal);
        Assert.Contains(
            @"USBSTOR\DISK&VEN_SANDISK&PROD_ULTRA\1234567890",
            redacted,
            StringComparison.Ordinal);
    }

    [Fact]
    public void SystemEventCombine_PrioritizesTargetedProviderEvents()
    {
        DateTimeOffset now = DateTimeOffset.Now;
        DateTimeOffset since = now.Subtract(TimeSpan.FromDays(7));
        var targeted = new[]
        {
            new WindowsSystemEventLogEntry(
                now.AddMinutes(-5),
                "Display",
                4101,
                "错误",
                "display driver reset")
        };
        IEnumerable<WindowsSystemEventLogEntry> general = Enumerable
            .Range(0, WindowsSystemEventLogCollector.GeneralEntryQuota)
            .Select(index => new WindowsSystemEventLogEntry(
                now.AddSeconds(-index),
                "Server",
                2511,
                "警告",
                $"noise {index}"));

        WindowsSystemEventLogSnapshot snapshot =
            WindowsSystemEventLogCollector.CombineResults(
                since,
                now,
                targeted,
                general,
                truncated: true);

        Assert.Equal(
            WindowsSystemEventLogCollector.MaxEntries,
            WindowsSystemEventLogCollector.TargetedEntryQuota
                + WindowsSystemEventLogCollector.GeneralEntryQuota);
        Assert.Contains(
            snapshot.Events,
            entry => entry.Provider == "Display" && entry.EventId == 4101);
        Assert.True(snapshot.Truncated);
    }

    [Fact]
    public void SystemEventFile_EnforcesUtf8ByteLimit()
    {
        string directory = CreateTempDirectory();
        try
        {
            DateTimeOffset now = DateTimeOffset.Now;
            string longMessage = new('中', 4000);
            var snapshot = new WindowsSystemEventLogSnapshot(
                now.Subtract(TimeSpan.FromDays(7)),
                now,
                Enumerable.Range(0, 300)
                    .Select(index => new WindowsSystemEventLogEntry(
                        now.AddSeconds(-index),
                        "Display",
                        index,
                        "错误",
                        longMessage))
                    .ToList(),
                Truncated: true);
            string path = Path.Combine(directory, "system-events.txt");

            FeedbackPackageService.WriteSystemEventFile(path, snapshot);

            Assert.True(
                new FileInfo(path).Length
                <= FeedbackPackageService.MaxSystemEventFileBytes);
            Assert.Contains(
                "后续内容已省略",
                File.ReadAllText(path, Encoding.UTF8));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void SystemEventCollector_ReturnsBoundedSnapshotFromWindowsSystemLog()
    {
        WindowsSystemEventLogSnapshot snapshot =
            WindowsSystemEventLogCollector.Collect(DateTimeOffset.Now);

        Assert.True(snapshot.Since < snapshot.CollectedAt);
        Assert.True(snapshot.Events.Count <= WindowsSystemEventLogCollector.MaxEntries);
        Assert.All(
            snapshot.Events,
            entry =>
            {
                Assert.False(string.IsNullOrWhiteSpace(entry.Provider));
                Assert.True(entry.EventId >= 0);
                Assert.DoesNotContain(
                    Environment.MachineName,
                    entry.Message,
                    StringComparison.OrdinalIgnoreCase);
            });
    }

    [Fact]
    public void MigrateFeedbackCache_MovesLegacyPackagesToCache()
    {
        string directory = CreateTempDirectory();
        try
        {
            string legacyDirectory = Path.Combine(directory, "backups", "feedback");
            string cacheDirectory = Path.Combine(directory, "cache", "feedback");
            Directory.CreateDirectory(legacyDirectory);
            string legacyPackage = Path.Combine(legacyDirectory, "PackingProof_Feedback_legacy.zip");
            File.WriteAllText(legacyPackage, "feedback", Encoding.UTF8);

            AppPaths.MigrateFeedbackCache(legacyDirectory, cacheDirectory);

            Assert.False(File.Exists(legacyPackage));
            Assert.True(File.Exists(Path.Combine(cacheDirectory, Path.GetFileName(legacyPackage))));
            Assert.False(Directory.Exists(legacyDirectory));
        }
        finally
        {
            DeleteTempDirectory(directory);
        }
    }

    [Fact]
    public void RedactSensitiveConfig_MasksKeysAndKeepsOtherValues()
    {
        string redacted = FeedbackPackageService.RedactSensitiveConfig(
            "{\"WebAccessKey\":\"abc\",\"LastKnownHostAccessKey\":\"def\",\"Language\":\"zh-Hans\"}");

        Assert.DoesNotContain("abc", redacted);
        Assert.DoesNotContain("def", redacted);
        Assert.Contains("zh-Hans", redacted);
        Assert.Contains("已脱敏", redacted);
    }

    private static string ReadEntry(ZipArchive zip, string entryName)
    {
        ZipArchiveEntry? entry = zip.GetEntry(entryName);
        Assert.NotNull(entry);
        using var reader = new StreamReader(entry!.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static void ExtractEntry(string zipPath, string entryName, string destinationPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        ZipArchiveEntry? entry = zip.GetEntry(entryName);
        Assert.NotNull(entry);
        using Stream source = entry!.Open();
        using var target = File.Create(destinationPath);
        source.CopyTo(target);
    }

}
