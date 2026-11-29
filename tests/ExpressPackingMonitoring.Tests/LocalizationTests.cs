using ExpressPackingMonitoring.Config;
using ExpressPackingMonitoring.Localization;
using ExpressPackingMonitoring.Services;
using ExpressPackingMonitoring.UI;
using ExpressPackingMonitoring.UpdateCore;
using ExpressPackingMonitoring.ViewModels;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using Xunit;

namespace ExpressPackingMonitoring.Tests;

public sealed class LocalizationTests
{
    [Theory]
    [InlineData("en-US", DeploymentPresets.RecordingHost, "Recording host")]
    [InlineData("en-US", DeploymentPresets.RecordingWorkstation, "Recording client")]
    [InlineData("en-US", DeploymentPresets.ViewerClient, "Recording viewer")]
    [InlineData("en-US", DeploymentPresets.MobileBackupHost, "Backup host")]
    [InlineData("ja-JP", DeploymentPresets.RecordingHost, "録画ホスト")]
    [InlineData("ja-JP", DeploymentPresets.RecordingWorkstation, "録画ワークステーション")]
    [InlineData("ja-JP", DeploymentPresets.ViewerClient, "録画ビューアー")]
    [InlineData("ja-JP", DeploymentPresets.MobileBackupHost, "バックアップホスト")]
    public void DeploymentPurposeDisplayNames_FollowCurrentUiCulture(
        string culture,
        string preset,
        string expected)
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            Assert.Equal(expected, DeploymentPresets.GetDisplayName(preset));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public void PurposeSelector_UsesLocalizedItemsAndKeepsRoleIcons()
    {
        string xaml = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "ExpressPackingMonitoring",
            "UI",
            "SettingsWindow.xaml"));
        int start = xaml.IndexOf("x:Name=\"PurposeComboBox\"", StringComparison.Ordinal);
        int end = xaml.IndexOf("</ComboBox>", start, StringComparison.Ordinal);

        Assert.True(start >= 0 && end > start);
        string purposeSelector = xaml[start..end];
        Assert.Contains("SelectedValuePath=\"Tag\"", purposeSelector, StringComparison.Ordinal);
        Assert.Contains("<ComboBoxItem Tag=\"RecordingHost\">", purposeSelector, StringComparison.Ordinal);
        Assert.Contains("<ComboBoxItem Tag=\"RecordingWorkstation\">", purposeSelector, StringComparison.Ordinal);
        Assert.Contains("<ComboBoxItem Tag=\"ViewerClient\">", purposeSelector, StringComparison.Ordinal);
        Assert.Contains("<ComboBoxItem Tag=\"MobileBackupHost\">", purposeSelector, StringComparison.Ordinal);
        Assert.Contains("Data=\"{StaticResource FluentVideoIcon}\"", purposeSelector, StringComparison.Ordinal);
        Assert.Contains("Data=\"{StaticResource FluentWifiIcon}\"", purposeSelector, StringComparison.Ordinal);
        Assert.Contains("Data=\"{StaticResource FluentPlayIcon}\"", purposeSelector, StringComparison.Ordinal);
        Assert.Contains("Data=\"{StaticResource FluentDatabaseIcon}\"", purposeSelector, StringComparison.Ordinal);
        Assert.Contains("Text=\"{loc:Localized 录像主机}\"", purposeSelector, StringComparison.Ordinal);
        Assert.DoesNotContain("DisplayMemberPath=\"DisplayName\"", purposeSelector, StringComparison.Ordinal);
    }

    [Fact]
    public void StartupBusyButton_UsesShortLocalizedLoadingText()
    {
        string source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "ExpressPackingMonitoring",
            "ViewModels",
            "MainViewModel.Scanner.cs"));
        string english = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "ExpressPackingMonitoring",
            "Resources",
            "Strings.resx"));
        string chinese = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "ExpressPackingMonitoring",
            "Resources",
            "Strings.zh-Hans.resx"));
        string japanese = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "ExpressPackingMonitoring",
            "Resources",
            "Strings.ja-JP.resx"));

        Assert.Contains("BusyText = AppLanguage.Get(\"正在加载\");", source, StringComparison.Ordinal);
        Assert.Contains("<data name=\"正在加载\"", english, StringComparison.Ordinal);
        Assert.Contains("<data name=\"正在加载\"", chinese, StringComparison.Ordinal);
        Assert.Contains("<data name=\"正在加载\"", japanese, StringComparison.Ordinal);
    }

    [Fact]
    public void DiagnosticExportSuccessMessage_UsesCurrentLanguage()
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            string message = DiagnosticExportText.BuildMessage(
                @"C:\Temp\PackingProof_Feedback_20261123.zip",
                2 * 1024 * 1024,
                "PackingProof@outlook.com",
                []);

            Assert.Contains("Diagnostic package created:", message, StringComparison.Ordinal);
            Assert.Contains("Size: 2 MB", message, StringComparison.Ordinal);
            Assert.Contains("The path was copied and its folder opened", message, StringComparison.Ordinal);
            Assert.Contains("Click Copy email address", message, StringComparison.Ordinal);
            Assert.DoesNotContain("诊断", message, StringComparison.Ordinal);
            Assert.DoesNotContain("大小：", message, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public void BackupHostTerminology_IsConsistentAcrossLanguages()
    {
        string resourcesPath = Path.Combine(
            FindRepositoryRoot(),
            "src",
            "ExpressPackingMonitoring",
            "Resources");
        string english = File.ReadAllText(Path.Combine(resourcesPath, "Strings.resx"));
        string chinese = File.ReadAllText(Path.Combine(resourcesPath, "Strings.zh-Hans.resx"));
        string japanese = File.ReadAllText(Path.Combine(resourcesPath, "Strings.ja-JP.resx"));
        string installer = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "tools",
            "Installer",
            "ExpressPackingMonitoring.iss"));

        Assert.Contains("Backup host", english, StringComparison.Ordinal);
        Assert.Contains("Backed up to host", english, StringComparison.Ordinal);
        Assert.Contains("备份主机", chinese, StringComparison.Ordinal);
        Assert.Contains("已备份到主机", chinese, StringComparison.Ordinal);
        Assert.Contains("バックアップホスト", japanese, StringComparison.Ordinal);
        Assert.Contains("ホストにバックアップ済み", japanese, StringComparison.Ordinal);

        Assert.DoesNotContain("save host", english, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("storage host", english, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Saved to host", english, StringComparison.Ordinal);
        Assert.DoesNotContain("保存主机", chinese, StringComparison.Ordinal);
        Assert.DoesNotContain("无法备份主机", chinese, StringComparison.Ordinal);
        Assert.DoesNotContain("已保存到主机", chinese, StringComparison.Ordinal);
        Assert.DoesNotContain("保存ホスト", japanese, StringComparison.Ordinal);
        Assert.DoesNotContain("保存先ホスト", japanese, StringComparison.Ordinal);
        Assert.DoesNotContain("保存主机", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("save host", installer, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("保存ホスト", installer, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("zh-Hans", "PackingProofVideos", "快递打包视频")]
    [InlineData("zh-Hans", "PhoneBackup", "手机备份")]
    [InlineData("zh-Hans", "PCUpload", "电脑上传")]
    [InlineData("ja-JP", "PackingProofVideos", "梱包動画")]
    [InlineData("ja-JP", "PhoneBackup", "スマートフォンのバックアップ")]
    [InlineData("ja-JP", "PCUpload", "PCアップロード")]
    [InlineData("en-US", "PhoneBackup", null)]
    public void StorageFolderAlias_FollowsLocalizedResource(
        string culture,
        string folderName,
        string? expected)
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            Assert.Equal(expected, StorageFolderAliases.GetAliasName(folderName));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Theory]
    [InlineData("zh-CN", AppLanguage.Chinese)]
    [InlineData("zh-TW", AppLanguage.Chinese)]
    [InlineData("ja-JP", AppLanguage.Japanese)]
    [InlineData("en-US", AppLanguage.English)]
    [InlineData("fr-FR", AppLanguage.English)]
    public void Resolve_AutoUsesChineseFamilyAndFallsBackToEnglish(string culture, string expected)
    {
        Assert.Equal(expected, AppLanguage.Resolve(AppLanguage.Auto, CultureInfo.GetCultureInfo(culture)));
    }

    [Fact]
    public void NormalizeAfterLoad_SelectsJapaneseVoicesForJapaneseLanguage()
    {
        var config = new AppConfig { Language = AppLanguage.Japanese };

        AppConfig.NormalizeAfterLoad(config);

        Assert.Equal("ja-JP-NanamiNeural", config.EdgeTtsVoiceJaJp);
        Assert.Equal("ja-JP-KeitaNeural", config.EdgeTtsWarningVoiceJaJp);
        Assert.Equal(config.EdgeTtsVoiceJaJp, config.EdgeTtsVoice);
        Assert.Equal(config.EdgeTtsWarningVoiceJaJp, config.EdgeTtsWarningVoice);
        Assert.DoesNotContain("zh-CN", config.EdgeTtsVoice, StringComparison.Ordinal);
    }

    /// <summary>保存设置时只写回当前语言，不覆盖其他语言已经选好的声线。</summary>
    [Fact]
    public void StoreSelectedSpeechVoices_WritesCurrentLanguageSlotOnly()
    {
        var config = new AppConfig { Language = AppLanguage.English };
        AppConfig.NormalizeAfterLoad(config);
        string chineseVoice = config.EdgeTtsVoiceZhHans;

        config.EdgeTtsVoice = "en-US-AriaNeural";
        config.EdgeTtsWarningVoice = "en-US-DavisNeural";
        config.StoreSelectedSpeechVoices();

        Assert.Equal("en-US-AriaNeural", config.EdgeTtsVoiceEnUs);
        Assert.Equal("en-US-DavisNeural", config.EdgeTtsWarningVoiceEnUs);
        Assert.NotEqual("en-US-AriaNeural", config.EdgeTtsVoiceZhHans);
        Assert.Equal(chineseVoice, config.EdgeTtsVoiceZhHans);

        AppConfig.NormalizeAfterLoad(config);
        Assert.Equal("en-US-AriaNeural", config.EdgeTtsVoice);
    }

    [Fact]
    public void NormalizeAfterLoad_MigratesLegacyVoicesAndInvalidLanguage()
    {
        var config = new AppConfig
        {
            Language = "invalid",
            EdgeTtsVoice = "zh-CN-XiaoyiNeural",
            EdgeTtsWarningVoice = "zh-CN-YunxiNeural",
            EdgeTtsVoiceZhHans = "",
            EdgeTtsWarningVoiceZhHans = ""
        };

        Assert.True(AppConfig.NormalizeAfterLoad(config));
        Assert.Equal(AppLanguage.Auto, config.Language);
        Assert.Equal("zh-CN-XiaoyiNeural", config.EdgeTtsVoiceZhHans);
        Assert.Equal("zh-CN-YunxiNeural", config.EdgeTtsWarningVoiceZhHans);
        Assert.Equal("en-US-JennyNeural", config.EdgeTtsVoiceEnUs);
    }

    [Fact]
    public void Resources_ContainEnglishDefaultAndChineseSatelliteValues()
    {
        Assert.Equal("Settings", AppLanguage.Get("设置", CultureInfo.GetCultureInfo("en-US")));
        Assert.Equal("设置", AppLanguage.Get("设置", CultureInfo.GetCultureInfo("zh-Hans")));
        Assert.Equal("設定", AppLanguage.Get("设置", CultureInfo.GetCultureInfo("ja-JP")));
        Assert.Equal("Recording started", AppLanguage.Get("Speech.StartRecording", CultureInfo.GetCultureInfo("en-US")));
        Assert.Equal("开始录制", AppLanguage.Get("Speech.StartRecording", CultureInfo.GetCultureInfo("zh-Hans")));
        Assert.Equal("録画を開始しました", AppLanguage.Get("Speech.StartRecording", CultureInfo.GetCultureInfo("ja-JP")));
    }

    [Theory]
    [InlineData("zh-Hans", " 包裹留证")]
    [InlineData("en-US", " package evidence")]
    [InlineData("ja-JP", " 荷物の証跡")]
    public void MainTitle_UsesBrandTranslationAndVersion(
        string culture,
        string translatedSuffix)
    {
        string expectedProductName = BrandMetadata.ProductName + translatedSuffix;
        string expectedTitle = expectedProductName + " v9.9.9";
        CultureInfo original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            Assert.Equal(expectedProductName, AppLanguage.Get("App.ProductName"));
            Assert.Equal(expectedTitle, AppLanguage.Format("Main.Title", "v9.9.9"));
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    /// <summary>
    /// 代码里拼出来的中文（标签＋冒号、带参数的整句）也要能翻译，
    /// 否则回放悬浮提示和查看端状态在英文/日文界面会整段显示中文。
    /// </summary>
    [Fact]
    public void Translate_LocalizesComposedLabelsAndTemplates()
    {
        CultureInfo original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            Assert.Equal("Tracking number: SF001", AppLanguage.Translate("快递单号：SF001"));
            Assert.Equal("Found 3 hosts. Select one to connect", AppLanguage.Translate("找到 3 台主机，请选择要连接的主机"));
            Assert.Equal("Connected to PC-A", AppLanguage.Translate("已连接 PC-A"));
            Assert.Equal("未知文本", AppLanguage.Translate("未知文本"));
            Assert.Equal("Cannot access the storage path: D:\\videos", AppLanguage.Translate("无法访问存储路径：D:\\videos"));
            Assert.Equal(
                "Shipping / Return: Shipping" + Environment.NewLine
                + "Tracking number: SF001" + Environment.NewLine
                + "Buyer message: 尽快发货",
                AppLanguage.Translate("发退货：发货\n快递单号：SF001\n买家留言：尽快发货"));

            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja-JP");
            Assert.Equal("追跡番号: SF001", AppLanguage.Translate("快递单号：SF001"));
            Assert.Equal("PC-A に接続しました", AppLanguage.Translate("已连接 PC-A"));
            Assert.Equal("保存先にアクセスできません: D:\\videos", AppLanguage.Translate("无法访问存储路径：D:\\videos"));
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    /// <summary>
    /// 绑定文案只翻译整条词条和完整句式，不能把用户数据里的“标签：内容”拆开。
    /// </summary>
    [Fact]
    public void TranslateRuntime_HandlesTemplatesWithoutRewritingUserData()
    {
        CultureInfo original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            Assert.Equal("Sub camera 1", AppLanguage.TranslateRuntime("副摄像头 1"));
            Assert.Equal("Connected to PC-A", AppLanguage.TranslateRuntime("已连接 PC-A"));
            Assert.Equal("订单：SF001", AppLanguage.TranslateRuntime("订单：SF001"));

            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja-JP");
            Assert.Equal("サブカメラ 1", AppLanguage.TranslateRuntime("副摄像头 1"));
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    [Theory]
    [InlineData("en-US", "auto", "Auto (benchmark)")]
    [InlineData("en-US", "cpu", "CPU software encoding")]
    [InlineData("en-US", "h264", "H.264 (best compatibility)")]
    [InlineData("en-US", "h265", "H.265 / HEVC (smaller files)")]
    [InlineData("en-US", "av1", "AV1 (maximum compression)")]
    [InlineData("ja-JP", "auto", "自動（実測）")]
    [InlineData("ja-JP", "cpu", "CPU ソフトウェア エンコード")]
    public void EncoderOptions_AreLocalizedByStableValue(
        string culture,
        string value,
        string expected)
    {
        CultureInfo original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            Assert.Equal(expected, GpuEncoderOption.BuildDisplayName(value));
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    [Fact]
    public void ScannerAlerts_HaveLocalizedMessagesAndTemplates()
    {
        CultureInfo original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            Assert.Equal("Warning: no order number", AppLanguage.Translate("警告：没有单号"));
            Assert.Equal("Order number mismatch: SF001", AppLanguage.Translate("单号不一致：SF001"));
            Assert.Equal(
                "Warning: waybill SF001, refund pending",
                AppLanguage.Translate("警告：快递单 SF001，refund pending"));
            Assert.Equal(
                "Printed refund detected; verify manually",
                AppLanguage.Translate("存在打印后退款，请人工核对"));
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    /// <summary>
    /// 默认资源（英文）里每一把键都必须在 zh-Hans 卫星资源里有对应条目。
    /// 只加英文不加中文时，中文界面会回退到中性资源，也就是直接显示英文。
    /// </summary>
    [Fact]
    public void Resources_EveryDefaultKeyHasChineseEntry()
    {
        string projectPath = Path.Combine(FindRepositoryRoot(), "src", "ExpressPackingMonitoring");
        string defaultPath = Path.Combine(projectPath, "Resources", "Strings.resx");
        string chinesePath = Path.Combine(projectPath, "Resources", "Strings.zh-Hans.resx");

        string[] missing = ReadKeys(defaultPath)
            .Except(ReadKeys(chinesePath), StringComparer.Ordinal)
            .ToArray();

        Assert.True(missing.Length == 0, "Missing zh-Hans resources: " + string.Join(" | ", missing));
    }

    /// <summary>
    /// 日语同样依赖卫星资源：缺词条时会回退到中性的英文资源。
    /// </summary>
    [Fact]
    public void Resources_EveryDefaultKeyHasJapaneseEntry()
    {
        string projectPath = Path.Combine(FindRepositoryRoot(), "src", "ExpressPackingMonitoring");
        string defaultPath = Path.Combine(projectPath, "Resources", "Strings.resx");
        string japanesePath = Path.Combine(projectPath, "Resources", "Strings.ja-JP.resx");

        string[] missing = ReadKeys(defaultPath)
            .Except(ReadKeys(japanesePath), StringComparer.Ordinal)
            .ToArray();

        Assert.True(missing.Length == 0, "Missing ja-JP resources: " + string.Join(" | ", missing));
    }

    [Fact]
    public void WpfViews_AllStaticChineseTextHasEnglishResource()
    {
        string projectPath = Path.Combine(FindRepositoryRoot(), "src", "ExpressPackingMonitoring");
        string[] views = Directory.GetFiles(projectPath, "*.xaml", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}Themes{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .Where(path => !path.EndsWith($"{Path.DirectorySeparatorChar}App.xaml", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var values = views
            .SelectMany(path => Regex.Matches(
                    File.ReadAllText(path),
                    "(?:Text|Content|Header|Title|ToolTip|AutomationProperties\\.Name)=\"([^\"]*[\\p{IsCJKUnifiedIdeographs}][^\"]*)\"")
                .Select(match => ResolveLocalizationKey(match.Groups[1].Value)))
            .Where(value => !value.StartsWith("{Binding ", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var english = CultureInfo.GetCultureInfo("en-US");
        string[] missing = values
            .Where(value => Regex.IsMatch(AppLanguage.Get(value, english), "[\\p{IsCJKUnifiedIdeographs}]"))
            .ToArray();

        Assert.True(missing.Length == 0, "Missing English resources: " + string.Join(" | ", missing));
    }

    [Fact]
    public void CodeAppLanguageLiterals_AllHaveDefaultResources()
    {
        string projectPath = Path.Combine(
            FindRepositoryRoot(),
            "src",
            "ExpressPackingMonitoring");
        string resourcesPath = Path.Combine(projectPath, "Resources", "Strings.resx");
        HashSet<string> resourceKeys = ReadKeys(resourcesPath)
            .ToHashSet(StringComparer.Ordinal);
        string[] literalKeys = Directory.GetFiles(
                projectPath,
                "*.cs",
                SearchOption.AllDirectories)
            .SelectMany(path => Regex.Matches(
                    File.ReadAllText(path),
                    "AppLanguage\\.(?:Get|Format)\\(\"([^\"\\r\\n]+)\"")
                .Select(match => Regex.Unescape(match.Groups[1].Value)))
            .Where(key => !key.EndsWith(".", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        string[] missing = literalKeys
            .Except(resourceKeys, StringComparer.Ordinal)
            .ToArray();

        Assert.True(
            missing.Length == 0,
            "Missing resources for AppLanguage literals: "
            + string.Join(" | ", missing));
    }

    [Fact]
    public void ViewerConnectionErrors_UseLocalizedText()
    {
        string source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "ExpressPackingMonitoring",
            "Workstations",
            "ViewerClientWindow.xaml.cs"));

        Assert.Contains(
            "AppLanguage.Get(\"这台电脑暂时不能作为备份主机\")",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "AppLanguage.Get(\"该主机未启用录像接收能力\")",
            source,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "ShowConnectionError(\"该主机未启用录像接收能力\")",
            source,
            StringComparison.Ordinal);
    }

    [Fact]
    public void PhotoCaptureErrors_TranslateKnownServiceMessages()
    {
        string source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "ExpressPackingMonitoring",
            "ViewModels",
            "MainViewModel.Photo.cs"));

        Assert.Contains(
            "AppLanguage.Translate(ex.Message)",
            source,
            StringComparison.Ordinal);
    }

    [Fact]
    public void KnownExceptionMessages_HaveEnglishAndJapaneseResources()
    {
        string[] keys =
        [
            "照片记录写入后无法读取",
            "安装包缺少 ProductCapabilities.json",
            "ProductCapabilities.json 与程序内置软件能力不一致",
            "ProductCapabilities.json 的 SHA256 与内置软件能力不一致",
            "软件配置声明启用面单识别，但当前安装缺少 OBB/ONNX/DirectML 资源",
            "软件配置声明启用 TTS，但当前安装缺少 WinTts/EdgeTTS 运行时",
            "等待在途 Web 请求结束超时",
            "等待备份、上传、剪辑或文件收尾超时",
            "切换用途前仍有未完成任务：{0}",
            "切换用途前仍有备份或剪辑任务未完成",
            "切换用途失败：{0}",
            "安装前 PPEXT SHA-256 校验失败",
            "扩展安装目录越界",
            "扩展安装目录删除失败",
            "扩展 ID 不能用作数据目录名：{0}",
            "PPEXT 扩展 ID 与市场记录不一致",
            "PPEXT 版本与市场记录不一致",
            "PPEXT 类型与市场记录不一致",
            "此扩展需要 PackingProof {0} 或更高版本",
            "PPEXT payload 路径无效",
            "扩展安装失败，请查看日志了解详情"
        ];
        CultureInfo english = CultureInfo.GetCultureInfo("en-US");
        CultureInfo japanese = CultureInfo.GetCultureInfo("ja-JP");
        string projectPath = Path.Combine(
            FindRepositoryRoot(),
            "src",
            "ExpressPackingMonitoring");

        foreach (string key in keys)
        {
            Assert.DoesNotMatch(
                "[\\p{IsCJKUnifiedIdeographs}]",
                AppLanguage.Get(key, english));
            Assert.NotEqual(key, AppLanguage.Get(key, japanese));
        }

        Assert.Contains(
            "AppLanguage.TranslateForDisplay(",
            File.ReadAllText(Path.Combine(
                projectPath,
                "ViewModels",
                "MainViewModel.Integration.cs")),
            StringComparison.Ordinal);
        Assert.Contains(
            "AppLanguage.TranslateForDisplay(",
            File.ReadAllText(Path.Combine(
                projectPath,
                "Workstations",
                "PrintWorkstationWindow.xaml.cs")),
            StringComparison.Ordinal);
    }

    [Fact]
    public void TranslateForDisplay_FallsBackForUnknownChineseErrors()
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            Assert.Equal(
                "The extension could not be installed. Check the log for details",
                AppLanguage.TranslateForDisplay(
                    "未知的扩展安装错误",
                    "扩展安装失败，请查看日志了解详情"));
            Assert.Equal(
                "PPEXT SHA-256 validation failed before installation",
                AppLanguage.TranslateForDisplay(
                    "安装前 PPEXT SHA-256 校验失败",
                    "扩展安装失败，请查看日志了解详情"));

            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja-JP");
            Assert.Equal(
                "インストール前の PPEXT SHA-256 検証に失敗しました",
                AppLanguage.TranslateForDisplay(
                    "安装前 PPEXT SHA-256 校验失败",
                    "扩展安装失败，请查看日志了解详情"));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public void WpfViews_StaticVisibleTextDoesNotEndWithChineseFullStop()
    {
        string projectPath = Path.Combine(FindRepositoryRoot(), "src", "ExpressPackingMonitoring");
        string[] views = Directory.GetFiles(projectPath, "*.xaml", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}Themes{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .Where(path => !path.EndsWith($"{Path.DirectorySeparatorChar}App.xaml", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        string[] xamlViolations = views
            .SelectMany(path => Regex.Matches(
                    File.ReadAllText(path),
                    "(?:Text|Content|Header|Title|ToolTip|AutomationProperties\\.Name)=\"([^\"]*)\"")
                .Select(match => ResolveLocalizationKey(match.Groups[1].Value)))
            .Where(value => value.EndsWith("。", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        Assert.True(xamlViolations.Length == 0, "XAML 可见文案不得以句号结尾: " + string.Join(" | ", xamlViolations));

        string zhResxPath = Path.Combine(projectPath, "Resources", "Strings.zh-Hans.resx");
        string[] resxViolations = Regex.Matches(File.ReadAllText(zhResxPath), "<value>([^<]*)</value>")
            .Select(match => match.Groups[1].Value)
            .Where(value => value.EndsWith("。", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        Assert.True(resxViolations.Length == 0, "zh-Hans 资源值不得以句号结尾: " + string.Join(" | ", resxViolations));
    }

    /// <summary>
    /// DataGridColumn 不在可视树里，自动本地化遍历不到；中文列标题必须用 loc:Localized。
    /// </summary>
    [Fact]
    public void WpfViews_DataGridColumnHeadersUseLocalizedExtension()
    {
        string projectPath = Path.Combine(FindRepositoryRoot(), "src", "ExpressPackingMonitoring");
        string[] violations = Directory.GetFiles(projectPath, "*.xaml", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}Themes{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .SelectMany(path => Regex.Matches(
                    File.ReadAllText(path),
                    "<DataGrid[A-Za-z]*Column\\b[^>]*Header=\"([^\"]*[\\p{IsCJKUnifiedIdeographs}][^\"]*)\"")
                .Select(match => match.Groups[1].Value))
            .Where(value => !value.StartsWith("{loc:Localized ", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        Assert.True(
            violations.Length == 0,
            "DataGrid 列标题必须使用 {loc:Localized ...}: " + string.Join(" | ", violations));
    }

    /// <summary>
    /// ContextMenu 和普通 MenuItem 的 Header 不在窗口可视树遍历里，
    /// 静态中文必须显式使用 {loc:Localized ...}，否则资源存在也不会生效。
    /// </summary>
    [Fact]
    public void WpfViews_MenuItemHeadersUseLocalizedExtension()
    {
        string projectPath = Path.Combine(FindRepositoryRoot(), "src", "ExpressPackingMonitoring");
        string[] violations = Directory.GetFiles(projectPath, "*.xaml", SearchOption.AllDirectories)
            .Where(path => !path.Contains(
                $"{Path.DirectorySeparatorChar}Themes{Path.DirectorySeparatorChar}",
                StringComparison.OrdinalIgnoreCase))
            .SelectMany(path => Regex.Matches(
                    File.ReadAllText(path),
                    "<MenuItem\\b[^>]*Header=\"([^\"]*[\\p{IsCJKUnifiedIdeographs}][^\"]*)\"")
                .Select(match => match.Groups[1].Value))
            .Where(value => !value.StartsWith("{loc:Localized ", StringComparison.Ordinal)
                && !value.StartsWith("{localization:Localized ", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        Assert.True(
            violations.Length == 0,
            "MenuItem 静态中文标题必须使用 {loc:Localized ...}: " + string.Join(" | ", violations));
    }

    [Fact]
    public void ExtensionAuthorizationDisplayText_FollowsCurrentLanguage()
    {
        CultureInfo original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            var value = new ExtensionAuthorizationContext
            {
                ExtensionInstanceId = "extension-1",
                DisplayName = "Test extension",
                Version = "1.0",
                Source = "test",
                Permissions = ["recordings.delivery", "scan-results.write"],
                RoutingScope = ExtensionRoutingScope.AllLocalRecordingNodes,
                LastBusinessActivityUtc = DateTimeOffset.UtcNow,
                LastBusinessDataCount = 3
            };

            ExtensionAuthorizationDisplayItem item = ExtensionAuthorizationDisplayFactory.Create(value);

            Assert.Equal("recordings.delivery, scan-results.write", item.PermissionsText);
            Assert.Equal("All local recording workstations", item.BindingText);
            Assert.Contains("3 received", item.ActivityText, StringComparison.Ordinal);
            Assert.Equal("PC recording device", MainViewModel.FormatOrderIntegrationDeviceType("pc"));
            Assert.Equal("Phone recording device", MainViewModel.FormatOrderIntegrationDeviceType("mobile"));
            Assert.Contains(
                "3 processed",
                MainViewModel.FormatOrderIntegrationDeviceActivity(DateTimeOffset.UtcNow, 3),
                StringComparison.Ordinal);
            Assert.Equal(
                "No integration data yet",
                MainViewModel.FormatOrderIntegrationDeviceActivity(null, 0));
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    [Fact]
    public void SettingsAboutUpdateActionUsesActionColumnAndRepositoryUsesConfiguredVisibility()
    {
        string path = Path.Combine(
            FindRepositoryRoot(),
            "src",
            "ExpressPackingMonitoring",
            "UI",
            "SettingsWindow.xaml");
        string xaml = File.ReadAllText(path);
        int headerStart = xaml.IndexOf(
            "Text=\"{loc:Localized App.ProductName}\"",
            StringComparison.Ordinal);
        int start = xaml.IndexOf("Text=\"项目仓库\"", StringComparison.Ordinal);
        int end = xaml.IndexOf("Text=\"导出诊断日志\"", start, StringComparison.Ordinal);
        int rowStart = start < 0
            ? -1
            : xaml.LastIndexOf(
                "<Grid x:Name=\"RepositorySettingsRow\"",
                start,
                StringComparison.Ordinal);
        Assert.True(
            headerStart >= 0 && rowStart > headerStart && start > rowStart && end > start,
            "无法定位关于页操作区");
        string header = xaml[headerStart..start];
        string section = xaml[rowStart..end];

        Assert.Contains("x:Name=\"CheckUpdateButton\"", header, StringComparison.Ordinal);
        Assert.Contains("Grid.Column=\"4\"", header, StringComparison.Ordinal);
        Assert.DoesNotContain("x:Name=\"OpenRepositoryButton\"", header, StringComparison.Ordinal);
        Assert.Contains(
            "Visibility=\"{Binding HasRepository, Mode=OneWay, Converter={StaticResource BoolToVisibility}}\"",
            section,
            StringComparison.Ordinal);
        Assert.Contains("x:Name=\"OpenRepositoryButton\"", section, StringComparison.Ordinal);
        Assert.DoesNotContain("x:Name=\"CheckUpdateButton\"", section, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsSidebarUsesDiagnosticExportAction()
    {
        string path = Path.Combine(
            FindRepositoryRoot(),
            "src",
            "ExpressPackingMonitoring",
            "UI",
            "SettingsWindow.xaml");
        string xaml = File.ReadAllText(path);

        Assert.Contains("x:Name=\"SidebarExportDiagnosticLogsButton\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"{loc:Localized 导出诊断日志}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"ExportDiagnosticLogs_Click\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("x:Name=\"SidebarExtensionMarketButton\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsOtherEditionNoticeUsesFullRowBelowVersion()
    {
        string path = Path.Combine(
            FindRepositoryRoot(),
            "src",
            "ExpressPackingMonitoring",
            "UI",
            "SettingsWindow.xaml");
        string xaml = File.ReadAllText(path);

        Assert.Contains("Text=\"{Binding Capabilities.OtherEditionNotice}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Grid.Row=\"1\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Grid.ColumnSpan=\"5\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsAboutTitleUsesLocalizedProductBrand()
    {
        string path = Path.Combine(
            FindRepositoryRoot(),
            "src",
            "ExpressPackingMonitoring",
            "UI",
            "SettingsWindow.xaml");
        string xaml = File.ReadAllText(path);

        Assert.Contains("Text=\"{loc:Localized App.ProductName}\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"快递打包监控\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void MobileConnectionActionsUseSingleRow()
    {
        string path = Path.Combine(
            FindRepositoryRoot(),
            "src",
            "ExpressPackingMonitoring",
            "UI",
            "MobileConnectionWindow.xaml");
        string xaml = File.ReadAllText(path);

        Assert.DoesNotContain("<WrapPanel Grid.Row=\"4\"", xaml, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Matches(
            xaml,
            "<StackPanel Grid.Row=\"4\"\\s+Orientation=\"Horizontal\"",
            RegexOptions.Singleline).Count);
        Assert.True(Regex.IsMatch(
            xaml,
            "<StackPanel Grid.Row=\"2\"\\s+Orientation=\"Horizontal\"",
            RegexOptions.Singleline));
    }

    [Fact]
    public void ToastLiterals_AllHaveEnglishResources()
    {
        string projectPath = Path.Combine(FindRepositoryRoot(), "src", "ExpressPackingMonitoring");
        string[] sourceFiles = Directory.GetFiles(projectPath, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        string[] values = sourceFiles
            .SelectMany(path => Regex.Matches(
                    File.ReadAllText(path),
                    "ShowToast\\(\\s*\\$?\"([^\"\\r\\n]*[\\p{IsCJKUnifiedIdeographs}][^\"\\r\\n]*)\"")
                .Select(match => match.Groups[1].Value))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        CultureInfo original = CultureInfo.CurrentUICulture;
        string[] missing;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            missing = values
                .Where(value => Regex.IsMatch(
                    AppLanguage.Translate(SampleInterpolation(value)),
                    "[\\p{IsCJKUnifiedIdeographs}]"))
                .ToArray();
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }

        Assert.True(missing.Length == 0, "Missing English toast resources: " + string.Join(" | ", missing));
    }

    [Theory]
    [InlineData("en-US", "已切换为: 退货", "Switched to: Return")]
    [InlineData("en-US", "已切换为: 发货", "Switched to: Shipping")]
    [InlineData("ja-JP", "已切换为: 退货", "切り替えました: 返品")]
    [InlineData("ja-JP", "已切换为: 发货", "切り替えました: 出荷")]
    [InlineData("en-US", "编码器 CPU 软编码", "Encoder CPU software encoding")]
    [InlineData("ja-JP", "编码器 CPU 软编码", "エンコーダー CPU ソフトウェア エンコード")]
    public void Translate_TemplateArgumentsAlsoFollowLanguage(
        string cultureName,
        string source,
        string expected)
    {
        CultureInfo original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultureName);
            Assert.Equal(expected, AppLanguage.Translate(source));
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    [Fact]
    public void RecordingCacheUnavailable_UsesNumericPlaceholderInEveryLanguage()
    {
        CultureInfo original = CultureInfo.CurrentUICulture;
        try
        {
            foreach (string language in new[]
                     {
                         AppLanguage.Chinese,
                         AppLanguage.English,
                         AppLanguage.Japanese
                     })
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
                Assert.Contains(
                    "disk offline",
                    AppLanguage.Format("本地缓存不可用：{error}", "disk offline"),
                    StringComparison.Ordinal);
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    /// <summary>
    /// 代码直接给 Text/Content/Header/ToolTip 赋的中文也要有资源。
    /// XAML 静态文案守卫看不到这些状态文案，分页、检查更新等运行时文字过去就是这样漏掉的。
    /// </summary>
    [Fact]
    public void CodeAssignedUiText_AllHaveEnglishResources()
    {
        string projectPath = Path.Combine(FindRepositoryRoot(), "src", "ExpressPackingMonitoring");
        string[] sourceFiles = Directory.GetFiles(projectPath, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains(
                $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}",
                StringComparison.OrdinalIgnoreCase))
            .ToArray();
        string[] values = sourceFiles
            // 赋值右侧可能跨行，也可能是三元表达式或拼接；截到语句结束再统一提取字面量。
            .SelectMany(path => Regex.Matches(
                    File.ReadAllText(path),
                    "(?:\\.|(?<=[\\{,])\\s*)(?:Text|Content|Header|ToolTip)\\s*=\\s*(?<expr>.*?);",
                    RegexOptions.Singleline)
                .Where(match => !match.Groups["expr"].Value.Contains("\\n", StringComparison.Ordinal)
                    && !match.Groups["expr"].Value.Contains("\\r", StringComparison.Ordinal))
                .SelectMany(match => Regex.Matches(
                        match.Groups["expr"].Value,
                        "\"((?:\\\\.|[^\"\\\\])*)\"")
                    .Select(literal => literal.Groups[1].Value)))
            .Select(literal => Regex.Unescape(literal))
            .Where(value => Regex.IsMatch(value, "[\\p{IsCJKUnifiedIdeographs}]"))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        CultureInfo original = CultureInfo.CurrentUICulture;
        string[] missing;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            missing = values
                .Where(value => Regex.IsMatch(
                    AppLanguage.TranslateRuntime(SampleInterpolation(value)),
                    "[\\p{IsCJKUnifiedIdeographs}]"))
                .ToArray();
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }

        Assert.True(
            missing.Length == 0,
            "Missing English resources for code-assigned UI text: " + string.Join(" | ", missing));
    }

    [Fact]
    public void AlertRequestMessages_AllHaveEnglishResources()
    {
        string projectPath = Path.Combine(FindRepositoryRoot(), "src", "ExpressPackingMonitoring");
        string[] sourceFiles = Directory.GetFiles(projectPath, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        string[] values = sourceFiles
            .SelectMany(path => Regex.Matches(
                    File.ReadAllText(path),
                    "new AlertRequest\\s*\\{[^}]*Message\\s*=\\s*\\$?\"([^\"\\r\\n]*[\\p{IsCJKUnifiedIdeographs}][^\"\\r\\n]*)\"",
                    RegexOptions.Singleline)
                .Select(match => match.Groups[1].Value))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        CultureInfo original = CultureInfo.CurrentUICulture;
        string[] missing;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            missing = values
                .Where(value => Regex.IsMatch(
                    AppLanguage.Translate(SampleInterpolation(value)),
                    "[\\p{IsCJKUnifiedIdeographs}]"))
                .ToArray();
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }

        Assert.True(missing.Length == 0, "Missing English alert resources: " + string.Join(" | ", missing));
    }

    [Fact]
    public void ScannerAlertLiterals_AllHaveEnglishResources()
    {
        string projectPath = Path.Combine(FindRepositoryRoot(), "src", "ExpressPackingMonitoring");
        string[] sourceFiles = Directory.GetFiles(projectPath, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        string[] values = sourceFiles
            .SelectMany(path => Regex.Matches(
                    File.ReadAllText(path),
                    "PublishScannerAlert\\(\\s*\\$?\"[^\"\\r\\n]*\"\\s*,\\s*\\$?\"([^\"\\r\\n]*[\\p{IsCJKUnifiedIdeographs}][^\"\\r\\n]*)\"",
                    RegexOptions.Singleline)
                .Select(match => match.Groups[1].Value))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        CultureInfo original = CultureInfo.CurrentUICulture;
        string[] missing;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            missing = values
                .Where(value => Regex.IsMatch(
                    AppLanguage.Translate(SampleInterpolation(value)),
                    "[\\p{IsCJKUnifiedIdeographs}]"))
                .ToArray();
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }

        Assert.True(missing.Length == 0, "Missing English scanner alert resources: " + string.Join(" | ", missing));
    }

    /// <summary>
    /// 下拉框的 DisplayMemberPath 最终也可能走 ContentPresenter；这里锁住这条路径，
    /// 防止再次出现“资源有了、弹层和选中值仍是中文”的情况。
    /// </summary>
    [Fact]
    public void ContentPresenter_StringContentUsesRuntimeLocalization()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            CultureInfo original = CultureInfo.CurrentUICulture;
            try
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
                var presenter = new ContentPresenter { Content = "CPU 软编码" };

                WpfLocalization.LocalizeTree(presenter);

                Assert.Equal("CPU software encoding", presenter.Content);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                CultureInfo.CurrentUICulture = original;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) throw failure;
    }

    /// <summary>
    /// 选项显示名必须由稳定的 Value/资源键生成，不能再把中文写进 GpuEncoderOption.DisplayName。
    /// </summary>
    [Fact]
    public void GpuEncoderOptionDisplayNames_DoNotUseChineseLiterals()
    {
        string projectPath = Path.Combine(FindRepositoryRoot(), "src", "ExpressPackingMonitoring");
        string[] sourceFiles = Directory.GetFiles(projectPath, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        string[] violations = sourceFiles
            .SelectMany(path => Regex.Matches(
                    File.ReadAllText(path),
                    "new GpuEncoderOption\\s*\\{[^}]*DisplayName\\s*=\\s*\"[^\"]*[\\p{IsCJKUnifiedIdeographs}][^\"]*\"",
                    RegexOptions.Singleline)
                .Select(match => $"{Path.GetFileName(path)}: {match.Value}"))
            .ToArray();

        Assert.True(
            violations.Length == 0,
            "GpuEncoderOption.DisplayName 必须使用 GpuEncoderOption.BuildDisplayName: " + string.Join(" | ", violations));
    }

    private static string FindRepositoryRoot()
    {
        foreach (string startPath in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var directory = new DirectoryInfo(Path.GetFullPath(startPath));
            while (directory != null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "ExpressPackingMonitoring.sln")))
                    return directory.FullName;
                directory = directory.Parent;
            }
        }

        throw new DirectoryNotFoundException("ExpressPackingMonitoring repository root was not found.");
    }

    private static string[] ReadKeys(string path) =>
        Regex.Matches(File.ReadAllText(path), "<data name=\"([^\"]+)\"")
            .Select(match => match.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private static string ResolveLocalizationKey(string value)
    {
        Match localized = Regex.Match(value, "^\\{loc:Localized\\s+(.+)\\}$");
        return localized.Success ? localized.Groups[1].Value : value;
    }

    private static string SampleInterpolation(string value) =>
        Regex.Replace(value, "\\{[^{}]+\\}", "1");

    [Fact]
    public void TextBlockLocalization_DistinguishesTextPropertyFromExplicitInlines()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var ordinaryText = new TextBlock { Text = "摄像头" };
                var inlineText = new TextBlock();
                inlineText.Inlines.Add(new Run("今日:"));
                inlineText.Inlines.Add(new Run("0"));
                var businessDataContainer = new StackPanel();
                WpfLocalization.SetAutoLocalize(businessDataContainer, false);
                var businessDataText = new TextBlock { Text = "开始录制" };
                businessDataContainer.Children.Add(businessDataText);

                Assert.True(WpfLocalization.ShouldLocalizeTextProperty(ordinaryText));
                Assert.False(WpfLocalization.ShouldLocalizeTextProperty(inlineText));
                Assert.False(WpfLocalization.ShouldLocalizeTextProperty(businessDataText));
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) throw failure;
    }

    /// <summary>
    /// 绑定到 ViewModel 的文本和 ToolTip 会在窗口加载后变化，必须仍然走本地化。
    /// </summary>
    [Fact]
    public void RuntimeBindings_TranslateTextAndToolTips()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            CultureInfo original = CultureInfo.CurrentUICulture;
            try
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
                var source = new RuntimeTextSource
                {
                    Text = "副摄像头 1",
                    ToolTip = "快递单号：SF001"
                };
                var text = new TextBlock();
                text.SetBinding(TextBlock.TextProperty, new Binding(nameof(source.Text)) { Source = source });
                var button = new Button();
                button.SetBinding(FrameworkElement.ToolTipProperty, new Binding(nameof(source.ToolTip)) { Source = source });
                var root = new StackPanel();
                root.Children.Add(text);
                root.Children.Add(button);

                WpfLocalization.LocalizeTree(root);

                Assert.Equal("Sub camera 1", text.Text);
                Assert.Equal("Tracking number: SF001", button.ToolTip);

                source.Text = "已连接 PC-A";
                source.ToolTip = "已连接 PC-A";
                WpfLocalization.LocalizeToolTip(button);
                Assert.Equal("Connected to PC-A", text.Text);
                Assert.Equal("Connected to PC-A", button.ToolTip);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                CultureInfo.CurrentUICulture = original;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) throw failure;
    }

    [Fact]
    public void CameraRecognitionDistanceUsesExistingSliderComponents()
    {
        string path = Path.Combine(
            FindRepositoryRoot(),
            "src",
            "ExpressPackingMonitoring",
            "UI",
            "SettingsWindow.xaml");
        string xaml = File.ReadAllText(path);
        int sliderStart = xaml.IndexOf(
            "<Slider x:Name=\"CameraBarcodeRecognitionPercentSlider\"",
            StringComparison.Ordinal);
        Assert.True(sliderStart >= 0, "未找到摄像头识别距离滑条");

        int rowStart = xaml.LastIndexOf(
            "<Grid Style=\"{StaticResource SettingRowStyle}\"",
            sliderStart,
            StringComparison.Ordinal);
        Assert.True(rowStart >= 0, "未找到摄像头识别距离设置行");
        string row = xaml[rowStart..sliderStart];

        Assert.Contains("Text=\"识别距离\"", row, StringComparison.Ordinal);
        Assert.Contains("Text=\"较远条码可调向右\"", row, StringComparison.Ordinal);
        Assert.Contains("Text=\"更近\"", row, StringComparison.Ordinal);
        Assert.Contains("Text=\"更远\"", row, StringComparison.Ordinal);
        Assert.DoesNotContain("%", row, StringComparison.Ordinal);
        Assert.Contains(
            "Converter={StaticResource CameraRecognitionDistanceLabelConverter}",
            row,
            StringComparison.Ordinal);
        Assert.Contains(
            "Style=\"{StaticResource SliderValueTextStyle}\"",
            row,
            StringComparison.Ordinal);
        Assert.Equal(
            2,
            row.Split(
                "Style=\"{StaticResource SliderEndLabelStyle}\"",
                StringSplitOptions.None).Length - 1);
        string slider = xaml[sliderStart..Math.Min(xaml.Length, sliderStart + 1200)];
        Assert.Contains("Style=\"{StaticResource SettingsSliderStyle}\"", slider, StringComparison.Ordinal);
        Assert.Contains("Minimum=\"4\"", slider, StringComparison.Ordinal);
        Assert.Contains("Maximum=\"13\"", slider, StringComparison.Ordinal);
        Assert.Contains("TickFrequency=\"0.5\"", slider, StringComparison.Ordinal);
        Assert.Contains("AutoToolTipPlacement=\"None\"", slider, StringComparison.Ordinal);
        Assert.Contains(
            "Converter={StaticResource CameraRecognitionDistanceConverter}",
            slider,
            StringComparison.Ordinal);
        Assert.DoesNotContain("IsDirectionReversed=", slider, StringComparison.Ordinal);
        Assert.Contains("Config.CameraBarcodeRecognitionPercent", slider, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsSliderToolTipsUsePerSliderPrecision()
    {
        string path = Path.Combine(
            FindRepositoryRoot(),
            "src",
            "ExpressPackingMonitoring",
            "UI",
            "SettingsWindow.xaml");
        string xaml = File.ReadAllText(path);
        int styleStart = xaml.IndexOf(
            "<Style x:Key=\"SettingsSliderStyle\"",
            StringComparison.Ordinal);
        Assert.True(styleStart >= 0, "未找到设置页滑条样式");

        int styleEnd = xaml.IndexOf("</Style>", styleStart, StringComparison.Ordinal);
        Assert.True(styleEnd > styleStart, "设置页滑条样式没有结束标签");
        string style = xaml[styleStart..styleEnd];
        Assert.DoesNotContain("AutoToolTipPrecision", style, StringComparison.Ordinal);

        string SliderBlock(string name)
        {
            int start = xaml.IndexOf($"x:Name=\"{name}\"", StringComparison.Ordinal);
            Assert.True(start >= 0, $"未找到滑条 {name}");
            int end = xaml.IndexOf("/>", start, StringComparison.Ordinal);
            Assert.True(end > start, $"滑条 {name} 没有结束标签");
            return xaml[start..(end + 2)];
        }

        string[] decimalSliders =
        [
            "SameCodePostRecordSecondsSlider",
            "CameraSameBarcodeConfirmationSlider",
            "CameraBarcodeRearmSlider",
            "BarcodeCooldownSlider",
            "ZoomDelaySlider",
            "ZoomDurationSlider",
            "AutoStopSlider",
            "MaxDurationSlider",
            "AiTtsSpeedSlider"
        ];
        foreach (string name in decimalSliders)
        {
            Assert.Contains(
                "AutoToolTipPrecision=\"1\"",
                SliderBlock(name),
                StringComparison.Ordinal);
        }

        string[] integerSliders =
        [
            "CameraIdleSlider",
            "ScannerAutoSubmitQuietSlider",
            "TimeoutWarningSlider",
            "TranscodeCacheSlider"
        ];
        foreach (string name in integerSliders)
        {
            Assert.DoesNotContain(
                "AutoToolTipPrecision=",
                SliderBlock(name),
                StringComparison.Ordinal);
        }
    }

    private sealed class RuntimeTextSource : System.ComponentModel.INotifyPropertyChanged
    {
        private string _text = "";
        private string _toolTip = "";

        public string Text
        {
            get => _text;
            set
            {
                _text = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Text)));
            }
        }

        public string ToolTip
        {
            get => _toolTip;
            set
            {
                _toolTip = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ToolTip)));
            }
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    }

}
