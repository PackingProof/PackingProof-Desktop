using ExpressPackingMonitoring.Config;
using ExpressPackingMonitoring.UpdateCore;
using ExpressPackingMonitoring.Data;
using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ExpressPackingMonitoring.Services;

/// <summary>
/// “一键反馈”：把运行日志、脱敏后的配置和完整数据库快照打包成 ZIP，
/// 供用户通过微信/网盘/邮件手动发送给开发者。全程本地处理。
/// </summary>
internal sealed class FeedbackPackageService
{
    internal const int MaxLogBytes = 2 * 1024 * 1024;
    internal const int MaxPackagesToKeep = 10;
    internal const int MaxCrashDumpsToInclude = 1;
    internal const long MaxCrashDumpBytes = 512L * 1024 * 1024;
    internal const int MaxSystemEventFileBytes = 1024 * 1024;
    private const string RedactedMarker = "已脱敏";
    private static string ZipPrefix => BrandMetadata.ArtifactPrefix + "_Feedback_";
    private static readonly HashSet<string> CrashDumpExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".dmp", ".hdmp", ".mdmp" };

    private readonly string _userDataDir;
    private readonly string _feedbackDir;
    private readonly string _appVersion;
    private readonly string _commitId;
    private readonly Func<FeedbackHardwareInfo> _hardwareInfoProvider;
    private readonly Func<WindowsSystemEventLogSnapshot> _systemEventProvider;

    internal FeedbackPackageService(
        string userDataDir,
        string? feedbackDir = null,
        string? appVersion = null,
        string? commitId = null,
        Func<FeedbackHardwareInfo>? hardwareInfoProvider = null,
        Func<WindowsSystemEventLogSnapshot>? systemEventProvider = null)
    {
        _userDataDir = userDataDir ?? throw new ArgumentNullException(nameof(userDataDir));
        _feedbackDir = feedbackDir ?? Path.Combine(userDataDir, "cache", "feedback");
        _appVersion = string.IsNullOrWhiteSpace(appVersion) ? AppVersion.Current : appVersion;
        _commitId = string.IsNullOrWhiteSpace(commitId) ? AppVersion.CommitShortId : commitId;
        _hardwareInfoProvider = hardwareInfoProvider ?? FeedbackHardwareInfo.Collect;
        _systemEventProvider = systemEventProvider
            ?? (() => WindowsSystemEventLogCollector.Collect(DateTimeOffset.Now));
    }

    internal string CreatePackage(out IReadOnlyList<string> warnings)
    {
        var warningList = new List<string>();
        Directory.CreateDirectory(_feedbackDir);
        string stagingDir = Path.Combine(_feedbackDir, "staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingDir);
        try
        {
            CopyLogs(stagingDir, warningList);
            CopySystemEvents(stagingDir, warningList);
            CopyConfig(stagingDir, warningList);
            CopyDatabaseSnapshot(stagingDir, warningList);
            CopyScanEventSnapshot(stagingDir, warningList);
            CopyCrashDumps(stagingDir, warningList);
            WriteInfoFile(stagingDir, warningList);

            string zipPath = GetUniqueZipPath();
            ZipFile.CreateFromDirectory(
                stagingDir,
                zipPath,
                CompressionLevel.Fastest,
                includeBaseDirectory: false);
            PruneOldPackages(warningList);
            warnings = warningList;
            return zipPath;
        }
        finally
        {
            TryDeleteDirectory(stagingDir);
        }
    }

    internal static string RedactSensitiveConfig(string raw)
    {
        try
        {
            JsonNode? root = JsonNode.Parse(raw);
            if (root is JsonObject obj)
            {
                RedactKey(obj, "WebAccessKey");
                RedactKey(obj, "LastKnownHostAccessKey");
                return obj.ToJsonString(new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                });
            }
        }
        catch
        {
            // 解析失败时按原样打包，便于排查配置损坏问题。
        }
        return raw;
    }

    private void CopyLogs(string stagingDir, List<string> warnings)
    {
        string logDir = Path.Combine(_userDataDir, "log");
        if (!Directory.Exists(logDir))
        {
            warnings.Add("未找到 log 目录，已跳过日志");
            return;
        }

        string stagingLogDir = Path.Combine(stagingDir, "log");
        Directory.CreateDirectory(stagingLogDir);
        foreach (string sourcePath in Directory
            .EnumerateFiles(logDir, "*.log", SearchOption.TopDirectoryOnly)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            string destinationPath = Path.Combine(stagingLogDir, Path.GetFileName(sourcePath));
            if (!TryCopyTail(sourcePath, destinationPath))
                warnings.Add($"日志文件读取失败已跳过：{Path.GetFileName(sourcePath)}");
        }
    }

    private static bool TryCopyTail(string sourcePath, string destinationPath)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var input = new FileStream(
                    sourcePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var output = new FileStream(
                    destinationPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None);
                if (input.Length > MaxLogBytes)
                    input.Seek(input.Length - MaxLogBytes, SeekOrigin.Begin);
                input.CopyTo(output);
                return true;
            }
            catch (IOException)
            {
                Thread.Sleep(200);
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }
        return false;
    }

    private void CopyConfig(string stagingDir, List<string> warnings)
    {
        string sourcePath = Path.Combine(_userDataDir, "config.json");
        if (!File.Exists(sourcePath))
        {
            warnings.Add("未找到 config.json，已跳过配置");
            return;
        }

        try
        {
            string raw = File.ReadAllText(sourcePath);
            File.WriteAllText(
                Path.Combine(stagingDir, "config.json"),
                RedactSensitiveConfig(raw),
                Encoding.UTF8);
        }
        catch (Exception ex)
        {
            warnings.Add($"config.json 处理失败：{ex.Message}");
        }
    }

    private void CopySystemEvents(
        string stagingDir,
        List<string> warnings)
    {
        try
        {
            WindowsSystemEventLogSnapshot snapshot = _systemEventProvider();
            WriteSystemEventFile(
                Path.Combine(stagingDir, "log", "windows-system-events.txt"),
                snapshot);
        }
        catch (Exception ex)
        {
            warnings.Add($"Windows 系统事件读取失败：{ex.Message}");
        }
    }

    internal static void WriteSystemEventFile(
        string destinationPath,
        WindowsSystemEventLogSnapshot snapshot)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        var builder = new StringBuilder();
        builder.AppendLine("Windows 系统事件");
        builder.AppendLine($"采集时间：{snapshot.CollectedAt:yyyy-MM-dd HH:mm:ss zzz}");
        builder.AppendLine($"时间范围：{snapshot.Since:yyyy-MM-dd HH:mm:ss zzz} 至 {snapshot.CollectedAt:yyyy-MM-dd HH:mm:ss zzz}");
        builder.AppendLine("范围：显示/GPU/电源/PnP 目标事件优先，另补充最近严重/错误/警告事件");
        builder.AppendLine("说明：仅保留时间、级别、Provider、Event ID 和处理后的消息");
        builder.AppendLine();

        int usedBytes = Encoding.UTF8.GetByteCount(builder.ToString());
        int contentLimit = MaxSystemEventFileBytes - 512;
        if (snapshot.Events.Count == 0)
        {
            builder.AppendLine("未发现符合条件的系统事件");
        }
        else
        {
            foreach (WindowsSystemEventLogEntry entry in snapshot.Events
                         .OrderByDescending(entry => entry.Timestamp))
            {
                string block = $"[{entry.Timestamp:yyyy-MM-dd HH:mm:ss zzz}] "
                    + $"[{entry.Level}] {entry.Provider} / {entry.EventId}"
                    + Environment.NewLine
                    + (string.IsNullOrWhiteSpace(entry.Message) ? "（无消息）" : entry.Message)
                    + Environment.NewLine
                    + Environment.NewLine;
                int blockBytes = Encoding.UTF8.GetByteCount(block);
                if (usedBytes + blockBytes > contentLimit)
                {
                    builder.AppendLine("事件较多，后续内容已省略");
                    break;
                }
                builder.Append(block);
                usedBytes += blockBytes;
            }
        }

        if (snapshot.Truncated)
            builder.AppendLine("目标事件或补充警告超过各自配额，仅保留最近部分");

        File.WriteAllText(destinationPath, builder.ToString(), Encoding.UTF8);
    }

    private void CopyDatabaseSnapshot(string stagingDir, List<string> warnings)
    {
        string dbPath = Path.Combine(_userDataDir, "videos.db");
        if (!File.Exists(dbPath))
        {
            warnings.Add("未找到 videos.db，已跳过数据库快照");
            return;
        }

        try
        {
            VideoDatabase.CreateFeedbackSnapshot(dbPath, Path.Combine(stagingDir, "videos.db"));
        }
        catch (Exception ex)
        {
            warnings.Add($"数据库快照失败：{ex.Message}");
        }
    }

    private void CopyScanEventSnapshot(string stagingDir, List<string> warnings)
    {
        string dbPath = Path.Combine(_userDataDir, "scan-events.db");
        if (!File.Exists(dbPath))
            return;

        try
        {
            ScanEventStore.CreateFeedbackSnapshot(
                dbPath,
                Path.Combine(stagingDir, "scan-events.db"));
        }
        catch (Exception ex)
        {
            warnings.Add($"扫码审计快照失败：{ex.Message}");
        }
    }

    private void CopyCrashDumps(string stagingDir, List<string> warnings)
    {
        string dumpDirectory = Path.Combine(_userDataDir, "dumps");
        if (!Directory.Exists(dumpDirectory))
            return;

        FileInfo? latestDump = Directory
            .EnumerateFiles(dumpDirectory, "*", SearchOption.TopDirectoryOnly)
            .Where(path => CrashDumpExtensions.Contains(Path.GetExtension(path)))
            .Select(path => new FileInfo(path))
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .FirstOrDefault();
        if (latestDump == null)
            return;
        if (latestDump.Length > MaxCrashDumpBytes)
        {
            warnings.Add(
                $"崩溃转储过大已跳过：{latestDump.Name}（{FormatBytes(latestDump.Length)}）");
            return;
        }

        string stagingDumpDirectory = Path.Combine(stagingDir, "dumps");
        Directory.CreateDirectory(stagingDumpDirectory);
        string destinationPath = Path.Combine(stagingDumpDirectory, latestDump.Name);
        try
        {
            using var source = new FileStream(
                latestDump.FullName,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var destination = new FileStream(
                destinationPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None);
            source.CopyTo(destination);
        }
        catch (Exception ex)
        {
            warnings.Add($"崩溃转储读取失败已跳过：{latestDump.Name}（{ex.Message}）");
            try { File.Delete(destinationPath); } catch { }
        }
    }

    private void WriteInfoFile(string stagingDir, List<string> warnings)
    {
        var builder = new StringBuilder();
        builder.AppendLine(BrandMetadata.DisplayName + " 反馈信息");
        builder.AppendLine($"生成时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        builder.AppendLine($"应用版本：{_appVersion}");
        builder.AppendLine($"Commit：{_commitId}");
        builder.AppendLine($"操作系统：{Environment.OSVersion}");
        builder.AppendLine($"用户数据目录：{_userDataDir}");
        AppendHardwareInfo(builder, warnings);
        builder.AppendLine();
        builder.AppendLine("包含文件：");
        foreach (string file in Directory
            .EnumerateFiles(stagingDir, "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            builder.AppendLine($"- {Path.GetRelativePath(stagingDir, file)}（{new FileInfo(file).Length} 字节）");
        }
        builder.AppendLine();
        if (warnings.Count == 0)
        {
            builder.AppendLine("提示：无");
        }
        else
        {
            builder.AppendLine("提示/缺失项：");
            foreach (string warning in warnings)
                builder.AppendLine($"- {warning}");
        }
        builder.AppendLine();
        builder.AppendLine("注意：本压缩包可能包含完整订单数据库、本地配置和崩溃进程内存，请勿转发给无关人员");
        File.WriteAllText(
            Path.Combine(stagingDir, "feedback-info.txt"),
            builder.ToString(),
            Encoding.UTF8);
    }

    private void AppendHardwareInfo(StringBuilder builder, List<string> warnings)
    {
        try
        {
            FeedbackHardwareInfo info = _hardwareInfoProvider();
            builder.AppendLine();
            builder.AppendLine("硬件与编码环境：");
            builder.AppendLine($"- CPU：{ValueOrUnavailable(info.CpuName)}");
            builder.AppendLine($"- 逻辑处理器：{info.LogicalProcessorCount}");
            builder.AppendLine($"- 物理内存：{FormatMemory(info.TotalPhysicalMemoryBytes)}");
            if (info.Gpus.Count == 0)
            {
                builder.AppendLine("- GPU：未获取");
            }
            else
            {
                for (int index = 0; index < info.Gpus.Count; index++)
                {
                    FeedbackGpuInfo gpu = info.Gpus[index];
                    string driver = string.IsNullOrWhiteSpace(gpu.DriverVersion)
                        ? "驱动版本未获取"
                        : $"驱动 {gpu.DriverVersion}";
                    builder.AppendLine($"- GPU {index + 1}：{gpu.Name}（{driver}）");
                }
            }
            builder.AppendLine($"- FFmpeg：{ValueOrUnavailable(info.FfmpegVersion)}");
            builder.AppendLine($"- YOLO/ONNX：{ValueOrUnavailable(info.VisionModelVersion)}");
        }
        catch (Exception ex)
        {
            warnings.Add($"硬件与编码环境采集失败：{ex.Message}");
        }
    }

    private static string ValueOrUnavailable(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "未获取" : value.Trim();

    private static string FormatMemory(ulong bytes) =>
        bytes == 0 ? "未获取" : $"{bytes / 1024d / 1024d / 1024d:F1} GB";

    private static string FormatBytes(long bytes) =>
        bytes >= 1024L * 1024 * 1024
            ? $"{bytes / 1024d / 1024d / 1024d:F1} GB"
            : $"{bytes / 1024d / 1024d:F1} MB";

    private string GetUniqueZipPath()
    {
        string baseName = Path.Combine(_feedbackDir, $"{ZipPrefix}{DateTime.Now:yyyyMMdd-HHmmss}");
        string candidate = baseName + ".zip";
        int suffix = 2;
        while (File.Exists(candidate))
            candidate = $"{baseName}_{suffix++}.zip";
        return candidate;
    }

    private void PruneOldPackages(List<string> warnings)
    {
        PruneOldFiles($"{ZipPrefix}*.zip", warnings);
        PruneOldFiles($"{ZipPrefix}*.eml", warnings);
    }

    private void PruneOldFiles(string pattern, List<string> warnings)
    {
        try
        {
            foreach (FileInfo old in Directory
                .EnumerateFiles(_feedbackDir, pattern, SearchOption.TopDirectoryOnly)
                .Select(path => new FileInfo(path))
                .OrderByDescending(info => info.LastWriteTimeUtc)
                .Skip(MaxPackagesToKeep))
            {
                try
                {
                    old.Delete();
                }
                catch (Exception ex)
                {
                    warnings.Add($"清理旧反馈包失败：{old.Name}（{ex.Message}）");
                }
            }
        }
        catch (Exception ex)
        {
            warnings.Add($"清理旧反馈包失败：{ex.Message}");
        }
    }

    private static void RedactKey(JsonObject obj, string key)
    {
        if (obj[key] is JsonNode node && node.GetValueKind() == JsonValueKind.String)
            obj[key] = RedactedMarker;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch
        {
            // 临时目录清理失败不影响反馈包本身。
        }
    }
}

internal sealed record FeedbackGpuInfo(string Name, string DriverVersion);

internal sealed record FeedbackHardwareInfo(
    string CpuName,
    int LogicalProcessorCount,
    ulong TotalPhysicalMemoryBytes,
    IReadOnlyList<FeedbackGpuInfo> Gpus,
    string FfmpegVersion,
    string VisionModelVersion)
{
    private const string DisplayAdapterClassPath =
        @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    internal static FeedbackHardwareInfo Collect()
    {
        return new FeedbackHardwareInfo(
            ReadCpuName(),
            Environment.ProcessorCount,
            ReadTotalPhysicalMemory(),
            ReadGpus(),
            ReadFfmpegVersion(),
            VisionModelDiagnostics.Describe());
    }

    private static string ReadCpuName()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return key?.GetValue("ProcessorNameString")?.ToString()?.Trim() ?? "";
        }
        catch
        {
            return "";
        }
    }

    private static IReadOnlyList<FeedbackGpuInfo> ReadGpus()
    {
        var result = new List<FeedbackGpuInfo>();
        try
        {
            using RegistryKey? classKey = Registry.LocalMachine.OpenSubKey(DisplayAdapterClassPath);
            if (classKey == null)
                return result;

            foreach (string subKeyName in classKey.GetSubKeyNames())
            {
                using RegistryKey? adapterKey = classKey.OpenSubKey(subKeyName);
                string matchingDeviceId = adapterKey?.GetValue("MatchingDeviceId")?.ToString() ?? "";
                if (!matchingDeviceId.StartsWith("PCI\\VEN_", StringComparison.OrdinalIgnoreCase))
                    continue;

                string name = adapterKey?.GetValue("DriverDesc")?.ToString()?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                string driverVersion = adapterKey?.GetValue("DriverVersion")?.ToString()?.Trim() ?? "";
                var gpu = new FeedbackGpuInfo(name, driverVersion);
                if (!result.Contains(gpu))
                    result.Add(gpu);
            }
        }
        catch
        {
            // 单项采集失败不应阻止用户生成反馈包。
        }
        return result;
    }

    private static ulong ReadTotalPhysicalMemory()
    {
        var status = new MemoryStatusEx
        {
            Length = (uint)Marshal.SizeOf<MemoryStatusEx>()
        };
        return GlobalMemoryStatusEx(ref status) ? status.TotalPhysical : 0;
    }

    private static string ReadFfmpegVersion()
    {
        string ffmpegPath = AppPaths.FindFFmpeg();
        if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
            return "";

        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = ffmpegPath,
                    Arguments = "-hide_banner -version",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            process.Start();
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(3000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return "";
            }
            if (!Task.WaitAll([stdout, stderr], 1000))
                return "";
            string output = string.IsNullOrWhiteSpace(stdout.Result) ? stderr.Result : stdout.Result;
            return output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault()?.Trim() ?? "";
        }
        catch
        {
            return "";
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
}
