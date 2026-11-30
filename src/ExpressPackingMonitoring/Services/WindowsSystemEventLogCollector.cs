using System.Diagnostics.Eventing.Reader;
using System.Text;
using System.Text.RegularExpressions;

namespace ExpressPackingMonitoring.Services;

internal sealed record WindowsSystemEventLogEntry(
    DateTimeOffset Timestamp,
    string Provider,
    int EventId,
    string Level,
    string Message);

internal sealed record WindowsSystemEventLogSnapshot(
    DateTimeOffset Since,
    DateTimeOffset CollectedAt,
    IReadOnlyList<WindowsSystemEventLogEntry> Events,
    bool Truncated);

internal sealed record WindowsSystemEventRedactionContext(
    string ComputerName,
    string UserName,
    string UserDomain,
    string UserProfile,
    string UserDataDirectory);

internal static class WindowsSystemEventLogCollector
{
    internal const int TargetedEntryQuota = 300;
    internal const int GeneralEntryQuota = 200;
    internal const int MaxEntries = TargetedEntryQuota + GeneralEntryQuota;
    private const int MaxMessageChars = 4000;
    internal static readonly TimeSpan CollectionWindow = TimeSpan.FromDays(7);
    private static readonly string[] TargetedProviders =
    [
        "Display",
        "nvlddmkm",
        "amdkmdag",
        "amdwddmg",
        "igfx",
        "igfxn",
        "igdkmd64",
        "Microsoft-Windows-DxgKrnl",
        "Microsoft-Windows-Dwm-Core",
        "Microsoft-Windows-Kernel-Power",
        "Microsoft-Windows-Kernel-PnP",
        "Microsoft-Windows-DriverFrameworks-UserMode",
        "WHEA-Logger"
    ];

    internal static WindowsSystemEventLogSnapshot Collect(DateTimeOffset now)
    {
        DateTimeOffset since = now.Subtract(CollectionWindow);
        string sinceUtc = since.UtcDateTime.ToString("O");
        string providerFilter = string.Join(
            " or ",
            TargetedProviders.Select(provider =>
                $"Provider[@Name='{provider}']"));
        RawQueryResult targeted = ReadEntries(
            $"*[System[TimeCreated[@SystemTime >= '{sinceUtc}'] and "
            + $"({providerFilter})]]",
            since,
            TargetedEntryQuota);
        RawQueryResult general = ReadEntries(
            $"*[System[TimeCreated[@SystemTime >= '{sinceUtc}'] and Level <= 3]]",
            since,
            GeneralEntryQuota);
        return CombineResults(
            since,
            now,
            targeted.Entries,
            general.Entries,
            targeted.Truncated || general.Truncated);
    }

    private static RawQueryResult ReadEntries(
        string queryText,
        DateTimeOffset since,
        int limit)
    {
        var query = new EventLogQuery(
            "System",
            PathType.LogName,
            queryText)
        {
            ReverseDirection = true,
            TolerateQueryErrors = false
        };

        var entries = new List<WindowsSystemEventLogEntry>();
        bool truncated = false;
        using var reader = new EventLogReader(query);
        EventRecord? record;
        while ((record = reader.ReadEvent()) != null)
        {
            using (record)
            {
                string provider = "";
                int eventId = 0;
                try
                {
                    provider = record.ProviderName ?? "";
                    eventId = record.Id;
                    DateTimeOffset timestamp = record.TimeCreated.HasValue
                        ? new DateTimeOffset(record.TimeCreated.Value)
                        : since;
                    entries.Add(new WindowsSystemEventLogEntry(
                        timestamp,
                        provider,
                        eventId,
                        FormatLevel(record.Level),
                        ReadMessage(record)));
                }
                catch (Exception ex)
                {
                    entries.Add(new WindowsSystemEventLogEntry(
                        since,
                        provider,
                        eventId,
                        "日志",
                        $"单条系统事件读取失败：{ex.GetType().Name}"));
                }
                if (entries.Count >= limit)
                {
                    using EventRecord? next = reader.ReadEvent();
                    truncated = next != null;
                    break;
                }
            }
        }
        return new RawQueryResult(entries, truncated);
    }

    internal static WindowsSystemEventLogSnapshot CombineResults(
        DateTimeOffset since,
        DateTimeOffset now,
        IEnumerable<WindowsSystemEventLogEntry> targetedEntries,
        IEnumerable<WindowsSystemEventLogEntry> generalEntries,
        bool truncated)
    {
        WindowsSystemEventRedactionContext redaction =
            WindowsSystemEventLogRedactor.CreateContext();
        var unique = new Dictionary<string, WindowsSystemEventLogEntry>(
            StringComparer.OrdinalIgnoreCase);
        foreach (WindowsSystemEventLogEntry entry in targetedEntries
                     .Concat(generalEntries))
        {
            string key = string.Join(
                '|',
                entry.Timestamp.UtcTicks,
                entry.Provider,
                entry.EventId,
                entry.Message);
            unique.TryAdd(key, entry);
        }

        List<WindowsSystemEventLogEntry> selected = unique.Values
            .OrderByDescending(entry => entry.Timestamp)
            .Take(MaxEntries)
            .Select(entry =>
            {
                string redacted;
                try
                {
                    redacted = WindowsSystemEventLogRedactor.Redact(
                        entry.Message,
                        redaction);
                }
                catch (Exception ex)
                {
                    redacted = $"系统事件消息处理失败：{ex.GetType().Name}";
                }
                if (redacted.Length > MaxMessageChars)
                    redacted = redacted[..MaxMessageChars] + "…";
                return entry with { Message = redacted };
            })
            .ToList();
        return new WindowsSystemEventLogSnapshot(
            since,
            now,
            selected,
            truncated || unique.Count > MaxEntries);
    }

    private sealed record RawQueryResult(
        IReadOnlyList<WindowsSystemEventLogEntry> Entries,
        bool Truncated);

    private static string FormatLevel(byte? level) =>
        level switch
        {
            1 => "严重",
            2 => "错误",
            3 => "警告",
            4 => "信息",
            _ => "日志"
        };

    private static string ReadMessage(EventRecord record)
    {
        string message = "";
        try
        {
            message = record.FormatDescription() ?? "";
        }
        catch
        {
            // 某些第三方 Provider 没有注册消息 DLL，退回事件数据。
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            message = string.Join(
                "；",
                record.Properties
                    .Select(property => property.Value?.ToString() ?? "")
                    .Where(value => !string.IsNullOrWhiteSpace(value)));
        }

        message = Regex.Replace(
            message.Replace('\r', ' ').Replace('\n', ' '),
            @"\s+",
            " ",
            RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(250))
            .Trim();
        return message;
    }
}

internal static class WindowsSystemEventLogRedactor
{
    private static readonly Regex SidPattern = new(
        @"\bS-1-\d+(?:-\d+){1,15}\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex IPv4Pattern = new(
        @"\b(?:(?:25[0-5]|2[0-4]\d|1?\d?\d)\.){3}(?:25[0-5]|2[0-4]\d|1?\d?\d)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex MacPattern = new(
        @"\b(?:[0-9A-F]{2}[:-]){5}[0-9A-F]{2}\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex EmailPattern = new(
        @"\b[A-Z0-9._%+\-]+@[A-Z0-9.\-]+\.[A-Z]{2,}\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex UserProfilePattern = new(
        @"(?i)\b[A-Z]:\\Users\\[^\\\s]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex UncPathPattern = new(
        @"\\\\[^\\\s]+\\[^\\\s]+(?:\\[^\s;,""']*)?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex WindowsPathPattern = new(
        @"(?i)\b[A-Z]:\\[^\s;,""')<>|]*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex QuotedWindowsPathPattern = new(
        @"(?i)(?<=[""'])[A-Z]:\\[^""']*(?=[""'])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex DomainUserPattern = new(
        @"(?i)(?<![\p{L}\p{N}_\\&{}\[\]])(?!(?:HKEY_|HKLM|HKCU|HKCR|HKU|PCI|USB|USBSTOR|ROOT|SWD|DISPLAY|ACPI|HDAUDIO|STORAGE|BTHENUM|BTHLEDEVICE|HID|SWC|NDIS|VMBUS|SCSI|IDE|WPD|QUALCOMM|BROADCOM|MARVELL|NVIDIA|MICROSOFT|INTEL|REALTEK|VIA)\\)[^\\\s]+\\(?:[^\\\s;,""')]+)(?![\p{L}\p{N}_])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex WindowsFileWithSpacesPattern = new(
        @"(?i)\b[A-Z]:\\(?:[^\\\r\n:;,""']+\\)*[^\\\r\n\s]+\.[A-Z0-9]{1,8}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex IPv6Pattern = new(
        @"(?i)(?:\b(?:[0-9A-F]{1,4}:){7}[0-9A-F]{1,4}\b|\b(?:[0-9A-F]{1,4}:){1,7}:(?:[0-9A-F]{1,4}(?::[0-9A-F]{1,4}){0,6})?\b|(?<![0-9A-F:]):(?::[0-9A-F]{1,4}){1,7}\b)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex MappedIPv6Pattern = new(
        @"(?i)::ffff:(?:(?:\d{1,3}\.){3}\d{1,3}|[0-9A-F:.]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    internal static WindowsSystemEventRedactionContext CreateContext() =>
        new(
            Environment.MachineName,
            Environment.UserName,
            Environment.UserDomainName,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Config.AppPaths.UserDataDir);

    internal static string Redact(
        string message,
        WindowsSystemEventRedactionContext context)
    {
        string redacted = message ?? "";
        redacted = SidPattern.Replace(redacted, "<SID>");
        redacted = MappedIPv6Pattern.Replace(redacted, "<IP>");
        redacted = IPv4Pattern.Replace(redacted, "<IP>");
        redacted = IPv6Pattern.Replace(redacted, "<IP>");
        redacted = MacPattern.Replace(redacted, "<MAC>");
        redacted = EmailPattern.Replace(redacted, "<邮箱>");
        redacted = ReplaceIdentity(redacted, context.UserDataDirectory, "<用户数据目录>");
        redacted = ReplaceIdentity(redacted, context.UserProfile, "<用户目录>");
        if (!string.IsNullOrWhiteSpace(context.UserDomain)
            && !string.IsNullOrWhiteSpace(context.UserName))
        {
            redacted = ReplaceIdentity(
                redacted,
                $"{context.UserDomain}\\{context.UserName}",
                "<用户>");
        }
        redacted = ReplaceIdentity(redacted, context.ComputerName, "<计算机>");
        redacted = ReplaceIdentity(redacted, context.UserName, "<用户>");
        redacted = UserProfilePattern.Replace(redacted, @"<系统盘>\Users\<用户>");
        redacted = UncPathPattern.Replace(redacted, "<网络路径>");
        redacted = QuotedWindowsPathPattern.Replace(redacted, "<本地路径>");
        redacted = WindowsFileWithSpacesPattern.Replace(redacted, "<本地路径>");
        redacted = WindowsPathPattern.Replace(redacted, "<本地路径>");
        redacted = DomainUserPattern.Replace(redacted, "<用户>");
        return redacted;
    }

    private static string ReplaceIdentity(
        string value,
        string? identity,
        string replacement)
    {
        string normalized = identity?.Trim() ?? "";
        if (normalized.Length == 0)
            return value;
        if (normalized.Length >= 3)
        {
            return value.Replace(
                normalized,
                replacement,
                StringComparison.OrdinalIgnoreCase);
        }
        return Regex.Replace(
            value,
            $@"(?<![\p{{L}}\p{{N}}_]){Regex.Escape(normalized)}(?![\p{{L}}\p{{N}}_])",
            replacement,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(250));
    }
}
