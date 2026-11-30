using ExpressPackingMonitoring.Logging;
using ExpressPackingMonitoring.Helpers;
using ExpressPackingMonitoring.Data;
using ExpressPackingMonitoring.Localization;
using ExpressPackingMonitoring.Services;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using Microsoft.Win32;

namespace ExpressPackingMonitoring.UI
{
    internal static class PlaybackRowBadgePolicy
    {
        private static readonly string[] RoutineStopReasonMarkers =
        [
            "同码",
            "连续录制",
            "扫码切换",
            "APP备份"
        ];

        public static string GetText(string? statusText, string? stopReason)
        {
            if (!string.IsNullOrWhiteSpace(statusText))
                return statusText.Trim();

            string reason = stopReason?.Trim() ?? "";
            if (reason.Length == 0
                || RoutineStopReasonMarkers.Any(marker =>
                    reason.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            {
                return "";
            }

            return reason;
        }
    }

    public partial class PlaybackWindow : Window
    {
        private string _folderPath;
        private readonly string _computerName;
        /// <summary>设备号→主机当前分配的昵称。记录里存的是写入当时的名字，改名后要靠它归并。</summary>
        private readonly IReadOnlyDictionary<string, string>? _currentSourceDeviceNames;
        private readonly Func<IReadOnlySet<string>>? _removedSourceDeviceIdsProvider;
        private readonly VideoDatabase? _db;
        private readonly PhotoStore? _photoStore;
        private readonly Func<long, Task>? _deletePhotoHandler;
        private readonly Func<long, CancellationToken, Task<RecordingDeleteResult>>?
            _deleteRecordingHandler;
        private readonly bool _showDeletedVideos;
        /// <summary>当前工位能不能删除录像（纯查看端不给这个入口）。</summary>
        private readonly bool _canDeleteRecords;
        private bool _excludeUnavailableRecords;
        private VideoFolderImportService? _videoImportService;
        private readonly Action<string>? _saveImportFolder;
        private readonly Action? _videosImported;
        private readonly Func<
            VideoItem,
            string,
            CancellationToken,
            Task<MkvConversionResult>>? _prepareMkvForPlayback;
        private readonly Func<VideoItem, Task<string?>>? _webClipUrlProvider;
        private readonly IReadOnlyCollection<string>? _validatedEncoders;
        private string _lastImportFolder;
        private readonly DispatcherTimer _timer;
        private readonly DispatcherTimer _searchTimer;
        private DispatcherTimer? _toastTimer;
        private readonly string[] _videoExtensions = [".mp4", ".mkv"];
        private const int PageSize = 50;
        private LibVLC? _libVLC;
        private LibVLCSharp.Shared.MediaPlayer? _mediaPlayer;
        private PlaybackMediaSource? _currentMediaSource;
        private List<VideoItem> _allVideos = new();
        private bool _isExportingOrderNumbers;
        private bool _isDragging;
        /// <summary>拖动进度条前的播放状态：拖动时先暂停，拖完按这个状态恢复。</summary>
        private bool _wasPlayingBeforeScrub;
        private bool _suppressTimelineValueChanged;
        private bool _isPlaying;
        private bool _isLoadingVideos;
        private bool _isClosing;
        private bool _deleteInProgress;
        private bool _closeAfterDelete;
        private bool _videoLoadLoopRunning;
        private bool _playerInitializationFailed;
        private Task<bool>? _playerReadyTask;
        private readonly TaskCompletionSource<bool> _playerViewLoaded = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _awaitingFirstFrame;
        private bool _isPreparingPlayback;
        private int _playbackRequestVersion;
        private CancellationTokenSource? _playbackPreparationCts;
        private PlaybackPreparationResult? _lastPlaybackFallback;
        private static readonly TimeSpan RemotePlaybackPreparationTimeout =
            TimeSpan.FromMinutes(2);
        private int _currentPage = 1;
        private int _totalVideos;
        private bool _hasMoreVideoPages;
        private bool _usingApproximatePaging;
        private int _videoLoadRequestVersion;
        private VideoLoadRequest? _pendingVideoLoad;
        private long _currentMediaLengthMs;
        private readonly RecordingFilterState _filterState = new();
        private bool _suppressFilterEvents;
        private readonly SemaphoreSlim _playerSemaphore = new SemaphoreSlim(1, 1);
        private string _mediaKind = "all";

        public PlaybackWindow(
            string folderPath,
            VideoDatabase? db = null,
            bool showDeletedVideos = true,
            string localComputerName = "",
            bool canDeleteRecords = false,
            Func<VideoItem, Task<string?>>? webClipUrlProvider = null,
            IReadOnlyCollection<string>? validatedEncoders = null,
            PhotoStore? photoStore = null,
            Func<long, Task>? deletePhotoHandler = null,
            Func<long, CancellationToken, Task<RecordingDeleteResult>>?
                deleteRecordingHandler = null)
            : this(
                folderPath,
                db,
                showDeletedVideos,
                null,
                localComputerName: localComputerName,
                canDeleteRecords: canDeleteRecords,
                webClipUrlProvider: webClipUrlProvider,
                validatedEncoders: validatedEncoders,
                photoStore: photoStore,
                deletePhotoHandler: deletePhotoHandler,
                deleteRecordingHandler: deleteRecordingHandler)
        {
        }

        internal PlaybackWindow(
            string folderPath,
            VideoDatabase? db,
            bool showDeletedVideos,
            VideoFolderImportService? videoImportService,
            string lastImportFolder = "",
            Action<string>? saveImportFolder = null,
            Action? videosImported = null,
            string localComputerName = "",
            IReadOnlyDictionary<string, string>? currentSourceDeviceNames = null,
            Func<IReadOnlySet<string>>? removedSourceDeviceIdsProvider = null,
            bool canDeleteRecords = false,
            Func<
                VideoItem,
                string,
                CancellationToken,
                Task<MkvConversionResult>>? prepareMkvForPlayback = null,
            Func<VideoItem, Task<string?>>? webClipUrlProvider = null,
            IReadOnlyCollection<string>? validatedEncoders = null,
            PhotoStore? photoStore = null,
            Func<long, Task>? deletePhotoHandler = null,
            Func<long, CancellationToken, Task<RecordingDeleteResult>>?
                deleteRecordingHandler = null)
        {
            InitializeComponent();
            _folderPath = folderPath;
            _computerName = localComputerName ?? "";
            _currentSourceDeviceNames = currentSourceDeviceNames;
            _removedSourceDeviceIdsProvider = removedSourceDeviceIdsProvider;
            _db = db;
            _photoStore = photoStore;
            _mediaKind = _photoStore == null ? "video" : "all";
            _deletePhotoHandler = deletePhotoHandler;
            _deleteRecordingHandler = deleteRecordingHandler;
            _showDeletedVideos = showDeletedVideos;
            _canDeleteRecords = canDeleteRecords;
            _videoImportService = videoImportService;
            _lastImportFolder = lastImportFolder ?? "";
            _saveImportFolder = saveImportFolder;
            _videosImported = videosImported;
            _prepareMkvForPlayback = prepareMkvForPlayback;
            _webClipUrlProvider = webClipUrlProvider;
            _validatedEncoders = validatedEncoders;
            BtnWebClip.Visibility = _webClipUrlProvider == null
                ? Visibility.Collapsed
                : Visibility.Visible;
            PhotoMediaTabButton.Visibility = _photoStore == null
                ? Visibility.Collapsed
                : Visibility.Visible;
            AllMediaTabButton.Visibility = _photoStore == null
                ? Visibility.Collapsed
                : Visibility.Visible;
            MediaKindSection.Visibility = _photoStore == null
                ? Visibility.Collapsed
                : Visibility.Visible;
            UpdateMediaKindButtons();

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            _timer.Tick += Timer_Tick;
            _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _searchTimer.Tick += SearchTimer_Tick;

            BtnTogglePlay.IsEnabled = false;
            BtnScreenshot.IsEnabled = false;
            TimelineSlider.IsEnabled = false;
            TimeLabel.Text = "正在加载列表...";
            _excludeUnavailableRecords = !showDeletedVideos;
            Loaded += PlaybackWindow_Loaded;
            Activated += (_, _) =>
            {
                if (IsLoaded && !_isClosing)
                    _ = LoadSourceFilterOptionsAsync(preserveSelection: true);
            };
            VideoList.AddHandler(
                ScrollViewer.ScrollChangedEvent,
                new ScrollChangedEventHandler((_, _) => UpdateStickyDateHeader()),
                handledEventsToo: true);
            VideoList.SizeChanged += (_, _) => UpdateStickyDateHeader();
            SourceInitialized += (_, _) =>
            {
                if (PresentationSource.FromVisual(this) is HwndSource source)
                    source.AddHook(PlaybackWindow_WndProc);
            };
            UpdateExportOrderNumbersButtonState();
            _ = LoadSourceFilterOptionsAsync();
            UpdateLocateButtonState();
        }

        private async void ExportOrderNumbersButton_Click(object sender, RoutedEventArgs e)
        {
            if (_db == null || !ExportOrderNumbersButton.IsEnabled)
                return;

            // 导出必须沿用筛选面板里当前生效的条件（日期、业务、设备），
            // 否则筛了设备导出来的表里还会混进别的设备。
            _filterState.NormalizeDateRange();
            DateTime? start = _filterState.StartDate?.Date;
            DateTime? end = _filterState.EndDate?.Date;
            // 来源类型直接取下拉项带过来的值，不再靠"有没有设备号"去猜；
            // 同名多设备合并后设备号是空的，猜的话会把手机筛成本机。
            bool localOnly = string.Equals(_filterState.SourceType, "pc", StringComparison.OrdinalIgnoreCase);
            var filter = new OrderNumberExportFilter(
                start,
                end,
                _filterState.Mode,
                _filterState.SourceId,
                localOnly ? "" : _filterState.SourceName,
                _filterState.SourceType,
                localOnly ? Array.Empty<string>() : _filterState.SourceIds);

            var saveDialog = new SaveFileDialog
            {
                Title = "导出单号",
                Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
                DefaultExt = ".xlsx",
                AddExtension = true,
                OverwritePrompt = true,
                FileName = $"Orders_{BuildOrderExportRangeName(start, end)}_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx"
            };
            if (saveDialog.ShowDialog(this) != true)
                return;

            _isExportingOrderNumbers = true;
            ExportOrderNumbersButton.IsEnabled = false;
            ExportOrderNumbersButtonText.Text = "正在导出...";
            try
            {
                await StopPlaybackForExportAsync();
                if (_isClosing)
                    return;

                var progressDialog = new OrderNumberExportProgressDialog(
                    _db,
                    filter,
                    saveDialog.FileName,
                    _currentSourceDeviceNames,
                    _computerName)
                {
                    Owner = this
                };
                progressDialog.ShowDialog();

                switch (progressDialog.Outcome)
                {
                    case OrderNumberExportOutcome.Success:
                        LocateExportedOrderFile(saveDialog.FileName);
                        break;
                    case OrderNumberExportOutcome.Empty:
                        AppDialog.Information(this, "当前日期范围内没有可导出的单号", "导出单号");
                        break;
                    case OrderNumberExportOutcome.Cancelled:
                        AppDialog.Information(this, "已取消导出，未生成文件", "已取消导出");
                        break;
                    case OrderNumberExportOutcome.Failed:
                        AppDialog.Error(
                            this,
                            $"导出单号失败：{progressDialog.FailureMessage}",
                            "导出失败");
                        break;
                }
            }
            catch (Exception ex)
            {
                RuntimeLog.Error("Playback", "导出单号失败", ex);
                AppDialog.Error(this, $"导出单号失败：{ex.Message}", "导出失败");
            }
            finally
            {
                ExportOrderNumbersButtonText.Text = "导出单号";
                _isExportingOrderNumbers = false;
                UpdateExportOrderNumbersButtonState();
            }
        }

        /// <summary>
        /// 右键菜单挂在 ListViewItem 上，DataContext 就是这一行；
        /// 取不到时说明菜单不是从行上弹出的，直接忽略而不是操作当前选中项。
        /// </summary>
        private static VideoItem? GetContextMenuItem(object sender) =>
            (sender as FrameworkElement)?.DataContext as VideoItem;

        private void VideoRowMoreButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button)
                return;

            var menu = (ContextMenu)FindResource("VideoRowContextMenu");
            if (menu.IsOpen)
                menu.IsOpen = false;
            menu.PlacementTarget = button;
            menu.Placement = PlacementMode.Bottom;
            menu.HorizontalOffset = 0;
            menu.VerticalOffset = 2;
            menu.IsOpen = true;
            e.Handled = true;
        }

        private void CopyOrderId_Click(object sender, RoutedEventArgs e)
        {
            VideoItem? item = GetContextMenuItem(sender);
            if (item == null) return;

            if (string.IsNullOrWhiteSpace(item.CopyableOrderId))
            {
                AppDialog.Information(this, "这条录像没有记录单号", "复制单号");
                return;
            }

            CopyToClipboard(item.CopyableOrderId, "单号已复制");
        }

        private void CopyFilePath_Click(object sender, RoutedEventArgs e)
        {
            VideoItem? item = GetContextMenuItem(sender);
            if (item == null) return;

            string path = string.IsNullOrWhiteSpace(item.FullPath) ? item.FileName : item.FullPath;
            if (string.IsNullOrWhiteSpace(path))
            {
                AppDialog.Information(this, "这条录像没有记录文件路径", "复制文件路径");
                return;
            }

            CopyToClipboard(path, "文件路径已复制");
        }

        private void LocateFile_Click(object sender, RoutedEventArgs e)
        {
            VideoItem? item = GetContextMenuItem(sender);
            if (item == null) return;

            if (!item.CanLocateFile)
            {
                AppDialog.Error(this, "录像已清理或不在本机，无法定位文件", "定位失败");
                return;
            }

            LocateExportedOrderFile(item.FullPath);
        }

        /// <summary>
        /// 右键菜单弹出时必须先关掉悬浮提示。
        /// 提示是 Popup，层级和菜单相当，不关掉就会盖住菜单挡住操作；
        /// 菜单显示期间也禁用提示，避免鼠标在菜单上移动时又把它勾出来。
        /// </summary>
        private void VideoRowContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            ContextMenu? contextMenu = sender as ContextMenu;
            if (contextMenu?.PlacementTarget is not FrameworkElement placementTarget) return;

            MenuItem? webClipItem = contextMenu.Items
                .OfType<MenuItem>()
                .FirstOrDefault(item => string.Equals(item.Tag as string, "WebClip", StringComparison.Ordinal));
            if (webClipItem != null)
            {
                webClipItem.Visibility = _webClipUrlProvider == null
                    ? Visibility.Collapsed
                    : Visibility.Visible;
                webClipItem.IsEnabled = !_webClipOpening
                    && placementTarget.DataContext is VideoItem video
                    && video.CanWebClip;
            }

            Border? row = FindContextMenuRow(placementTarget);
            if (row == null) return;

            if (placementTarget is Button moreButton)
                ToolTipService.SetIsEnabled(moreButton, false);
            ToolTipService.SetIsEnabled(row, false);
            if (row.ToolTip is ToolTip tooltip)
                tooltip.IsOpen = false;
        }

        private void VideoRowContextMenu_Closed(object sender, RoutedEventArgs e)
        {
            if ((sender as ContextMenu)?.PlacementTarget is not FrameworkElement placementTarget)
                return;
            if (FindContextMenuRow(placementTarget) is Border row)
                ToolTipService.SetIsEnabled(row, true);
            if (placementTarget is Button moreButton)
            {
                ToolTipService.SetIsEnabled(moreButton, true);
                ClearListActionFocus();
            }
        }

        private void ClearListActionFocus()
        {
            Dispatcher.BeginInvoke(
                DispatcherPriority.Input,
                new Action(() =>
                {
                    FocusManager.SetFocusedElement(this, null);
                    Keyboard.ClearFocus();
                    VideoList.Focus();
                }));
        }

        private static Border? FindContextMenuRow(DependencyObject? current)
        {
            while (current != null)
            {
                if (current is Border { ContextMenu: not null } row)
                    return row;
                current = VisualTreeHelper.GetParent(current);
            }

            return null;
        }

        /// <summary>剪贴板是全局独占资源，输入法、剪贴板管理器或其它程序正占用时
        /// OpenClipboard 会直接失败（CLIPBRD_E_CANT_OPEN）。这是常见的瞬时冲突，
        /// 不该一次失败就弹错误框；但也不能在本线程上反复重试 —— OLE 每次失败要花约 1 秒，
        /// 10 次就是 10 秒假死。交给 ClipboardHelper：本线程只做一次瞬时尝试，
        /// 失败转后台重试，成功后再提示。
        /// </summary>
        private void CopyToClipboard(string text, string successMessage)
        {
            ClipboardHelper.TryCopyText(
                text,
                onCopied: () => RunOnUiThread(() => ShowPlaybackToast(successMessage)),
                onFailed: error =>
                {
                    RuntimeLog.Warn("Playback", $"复制到剪贴板失败：{error.Message}");
                    RunOnUiThread(() => AppDialog.Error(
                        this,
                        "剪贴板被其它程序占用，复制失败。请稍后重试，或关闭输入法、剪贴板管理器等占用剪贴板的程序",
                        "复制失败"));
                });
        }

        /// <summary>复制结果可能在后台线程回调（后台重试成功/失败），统一切回 UI 线程。</summary>
        private void RunOnUiThread(Action action)
        {
            if (Dispatcher.CheckAccess())
            {
                action();
                return;
            }

            if (Dispatcher.HasShutdownStarted)
                return;
            Dispatcher.BeginInvoke(action);
        }

        private string _persistentPlaybackWarning = "";

        /// <summary>复制类操作的轻提示，2 秒后自动收起，不打断当前操作。</summary>
        private void ShowPlaybackToast(string message)
        {
            PlaybackToastText.Text = message;
            PlaybackToast.Visibility = Visibility.Visible;

            _toastTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _toastTimer.Stop();
            _toastTimer.Tick -= PlaybackToastTimer_Tick;
            _toastTimer.Tick += PlaybackToastTimer_Tick;
            _toastTimer.Start();
        }

        private void PlaybackToastTimer_Tick(object? sender, EventArgs e)
        {
            _toastTimer?.Stop();
            if (!string.IsNullOrWhiteSpace(_persistentPlaybackWarning))
            {
                PlaybackToastText.Text = _persistentPlaybackWarning;
                PlaybackToast.Visibility = Visibility.Visible;
                return;
            }
            PlaybackToast.Visibility = Visibility.Collapsed;
        }

        private void ShowPersistentPlaybackWarning(string message)
        {
            _persistentPlaybackWarning = message;
            _toastTimer?.Stop();
            PlaybackToastText.Text = message;
            PlaybackToast.Visibility = Visibility.Visible;
        }

        private void ClearPersistentPlaybackWarning()
        {
            if (string.IsNullOrWhiteSpace(_persistentPlaybackWarning))
                return;
            _persistentPlaybackWarning = "";
            PlaybackToast.Visibility = Visibility.Collapsed;
        }

        private void LocateExportedOrderFile(string filePath)
        {
            try
            {
                FileLocationResult result = WindowsShellFileLocator.Locate(filePath);
                if (result == FileLocationResult.OpenedFolder)
                {
                    AppDialog.Information(
                        this,
                        "已打开表格所在文件夹，但系统未能自动选中导出文件",
                        "定位导出文件");
                }
                else if (result != FileLocationResult.Selected)
                {
                    AppDialog.Error(this, "导出文件不存在或路径无效", "定位失败");
                }
            }
            catch (Exception ex)
            {
                AppDialog.Error(this, $"无法打开文件管理器：{ex.Message}", "定位失败");
            }
        }

        private async Task StopPlaybackForExportAsync()
        {
            await _playerSemaphore.WaitAsync();
            try
            {
                if (_isClosing)
                    return;

                AbandonPlaybackPreparation();
                _timer.Stop();
                _screenshotSourceReady = false;
                UpdateScreenshotButtonState();
                _awaitingFirstFrame = false;
                CancelAwaitingFirstFrame();
                await Task.Run(() => _mediaPlayer?.Stop());
                DisposeCurrentMediaSource();
                UpdatePlayState(false);
                _currentMediaLengthMs = 0;
                SetTimelineMaximum(0);
                SetTimelineValue(0);
                TimeLabel.Text = PlaybackTimeLabelFormatter.FormatRange(0, 0);
                ShowPlaybackCover("请选择录像开始播放");
            }
            finally
            {
                _playerSemaphore.Release();
            }
        }

        internal static string BuildOrderExportRangeName(DateTime? start, DateTime? end)
        {
            if (!start.HasValue && !end.HasValue)
                return "all";
            if (start.HasValue && end.HasValue)
                return $"{start:yyyyMMdd}-{end:yyyyMMdd}";
            return start.HasValue ? $"{start:yyyyMMdd}-now" : $"up-to-{end:yyyyMMdd}";
        }

        private void BtnImportVideos_Click(object sender, RoutedEventArgs e)
        {
            if (_videoImportService == null)
                return;

            string initialDirectory = _videoImportService.IsFolderManaged(_lastImportFolder)
                ? _lastImportFolder
                : _videoImportService.ManagedRoots.FirstOrDefault(Directory.Exists) ?? _folderPath;
            var dialog = new VideoImportDialog(
                _videoImportService,
                initialDirectory,
                _videoImportService.ManagedRoots.FirstOrDefault(Directory.Exists) ?? _folderPath)
            {
                Owner = this
            };
            if (dialog.ShowDialog() != true || dialog.ImportResult is not VideoImportResult result)
                return;

            if (!string.IsNullOrWhiteSpace(dialog.SelectedFolder))
            {
                _lastImportFolder = dialog.SelectedFolder;
                _saveImportFolder?.Invoke(dialog.SelectedFolder);
            }

            if (result.Imported > 0)
            {
                _videosImported?.Invoke();
                RequestVideoLoad(1);
            }

            string summary = result.Cancelled
                ? $"已停止导入\n\n成功 {result.Imported} 个，跳过 {result.Skipped} 个，无法读取 {result.Failed} 个"
                : $"导入完成\n\n成功 {result.Imported} 个，跳过 {result.Skipped} 个，无法读取 {result.Failed} 个";
            AppDialog.ShowMessage(
                this,
                summary,
                result.Cancelled ? "导入已停止" : "导入完成",
                result.Failed > 0 ? AppDialogSeverity.Warning : AppDialogSeverity.Information);
        }

        internal void ApplyPlaybackStorageContext(
            string folderPath,
            VideoFolderImportService? importService,
            bool storageUnavailable = false,
            bool importUnavailable = false)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(() =>
                    ApplyPlaybackStorageContext(
                        folderPath,
                        importService,
                        storageUnavailable,
                        importUnavailable));
                return;
            }
            if (_isClosing)
                return;

            string normalized = string.IsNullOrWhiteSpace(folderPath)
                ? _folderPath
                : folderPath;
            bool folderChanged = !string.Equals(
                _folderPath,
                normalized,
                StringComparison.OrdinalIgnoreCase);
            _folderPath = normalized;
            _videoImportService = importService;
            UpdateMediaKindButtons();
            if (storageUnavailable)
            {
                ShowPersistentPlaybackWarning(
                    AppLanguage.Get("录像存储位置暂不可用，请检查磁盘或网络连接"));
            }
            else if (importUnavailable)
            {
                ShowPersistentPlaybackWarning(
                    AppLanguage.Get("录像导入暂不可用，仍可查看已有记录"));
            }
            else
            {
                ClearPersistentPlaybackWarning();
            }

            // 有数据库时列表使用记录里的绝对路径；只有纯文件系统回退需要按新根重载。
            if (folderChanged && _db == null)
                RequestVideoLoad(1);
        }

        private void PlaybackWindow_Loaded(object sender, RoutedEventArgs e)
        {
            ApplyDatePickerLimits();
            RequestVideoLoad();
            _ = PrepareAfterShownAsync();
        }

        private async Task PrepareAfterShownAsync()
        {
            try
            {
                await PrepareInitialWindowSizeAsync();
            }
            catch (Exception ex)
            {
                RuntimeLog.Warn(
                    "Playback",
                    $"回放窗口后台准备失败：{ex.Message}");
            }
            finally
            {
                if (!_isClosing)
                    _ = EnsurePlayerReadyAsync();
            }
        }

        /// <summary>重新打开回放或本机新录像定稿后，回到第一页显示最新记录。</summary>
        internal void RefreshLatestVideos()
        {
            if (!IsLoaded || _isClosing)
                return;
            ApplyDatePickerLimits();
            RequestVideoLoad(1);
        }

        private void DateFilterChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressFilterEvents) return;

            // 先把选择器上的日期同步进筛选状态，再刷新徽章，
            // 否则角标和胶囊上显示的还是改动前的日期，看起来像"改了没反应"。
            SyncDateFilterFromPickers();
            ApplyDatePickerLimits();
            RefreshFilterIndicators();
            RequestVideoLoad(1);
        }

        /// <summary>
        /// 录像只可能发生在今天或更早，所以日历不给选未来的日子；
        /// 结束日期也不能早于开始日期，省得选完又被交换。
        /// </summary>
        private void ApplyDatePickerLimits()
        {
            (DateTime? startMax, DateTime? endMin, DateTime endMax) =
                RecordingFilterState.BuildDatePickerLimits(
                    DpStartDate.SelectedDate,
                    DpEndDate.SelectedDate,
                    DateTime.Today);
            DpStartDate.DisplayDateEnd = startMax;
            DpEndDate.DisplayDateStart = endMin;
            DpEndDate.DisplayDateEnd = endMax;
        }

        private void SyncDateFilterFromPickers()
        {
            _filterState.StartDate = DpStartDate.SelectedDate;
            _filterState.EndDate = DpEndDate.SelectedDate;
            _filterState.NormalizeDateRange();
        }

        /// <summary>
        /// 筛选按钮呼出面板。面板里的日期、来源、类型改动都即时生效，
        /// 不再需要一个"应用"按钮。
        /// </summary>
        private void FilterButton_Click(object sender, RoutedEventArgs e)
        {
            FilterPopup.IsOpen = !FilterPopup.IsOpen;
        }

        /// <summary>
        /// 点面板以外的地方收起筛选面板。两种点击要放过：
        /// 面板自己（弹窗内容的路由事件会冒泡到 Popup 的逻辑父级，也会走到这里，
        /// 不放过的话点日期、来源、发退货都会把面板关掉，等于没法操作），
        /// 以及筛选按钮本身（这里先关、紧接着按钮的 Click 又开，第二次点击等于没关）。
        /// </summary>
        private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (!FilterPopup.IsOpen) return;
            if (e.OriginalSource is DependencyObject source && IsWithinFilterUi(source)) return;
            FilterPopup.IsOpen = false;
        }

        /// <summary>
        /// 判断点击是否落在筛选按钮或筛选面板里。
        /// 面板、日历、下拉都是独立弹窗，视觉树到 PopupRoot 就断了，
        /// 断了之后要接着走逻辑树才能回到 Popup 本身。
        /// </summary>
        private bool IsWithinFilterUi(DependencyObject source)
        {
            var pending = new Stack<DependencyObject>();
            var seen = new HashSet<DependencyObject>();
            pending.Push(source);

            while (pending.Count > 0)
            {
                DependencyObject node = pending.Pop();
                if (!seen.Add(node))
                    continue;
                if (ReferenceEquals(node, FilterButton) || ReferenceEquals(node, FilterPopup))
                    return true;

                // 视觉树和逻辑树都要往上找：模板里的元素只有视觉父级，
                // 弹窗内容的视觉父级是 PopupRoot、只有逻辑父级才是 Popup 本身。
                if (node is Visual or System.Windows.Media.Media3D.Visual3D
                    && VisualTreeHelper.GetParent(node) is DependencyObject visualParent)
                {
                    pending.Push(visualParent);
                }

                if (LogicalTreeHelper.GetParent(node) is DependencyObject logicalParent)
                    pending.Push(logicalParent);
            }

            return false;
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && FilterPopup.IsOpen)
            {
                FilterPopup.IsOpen = false;
                e.Handled = true;
                return;
            }

            HandlePlaybackShortcut(e);
        }

        private void Window_Deactivated(object sender, EventArgs e)
        {
            FilterPopup.IsOpen = false;
            ClearListActionFocus();
        }

        private void SourceFilterChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressFilterEvents) return;

            if (SourceFilterBox.SelectedItem is VideoSourceOption option)
            {
                _filterState.SourceId = option.DeviceId;
                _filterState.SourceType = option.IsAll ? "" : option.SourceType;
                _filterState.SourceName = option.IsAll ? "" : option.Name;
                // 同名多设备合并成一项时按设备号集合筛选，历史记录（含改名前的）都不会漏。
                _filterState.SourceIds = option.IsAll ? Array.Empty<string>() : option.DeviceIds ?? Array.Empty<string>();
            }
            else
            {
                _filterState.SourceId = "";
                _filterState.SourceType = "";
                _filterState.SourceName = "";
                _filterState.SourceIds = Array.Empty<string>();
            }

            RefreshFilterIndicators();
            RequestVideoLoad(1);
        }

        private void ModeFilterChanged(object sender, RoutedEventArgs e)
        {
            // XAML 里第一个 RadioButton 带 IsChecked="True"，BAML 解析到它就会触发 Checked，
            // 那时后面两个同组按钮的字段还没赋值，直接取 IsChecked 会 NRE，
            // 表现为"打开回放窗口失败"。构造未完成时不处理，默认值由构造函数补。
            if (_suppressFilterEvents || ModeReturnRadio is null || ModeShippingRadio is null) return;

            _filterState.Mode =
                ModeReturnRadio.IsChecked == true ? RecordingModeFilter.Return
                : ModeShippingRadio.IsChecked == true ? RecordingModeFilter.Shipping
                : "";

            RefreshFilterIndicators();
            RequestVideoLoad(1);
        }

        private void ClearAllFilters_Click(object sender, RoutedEventArgs e)
        {
            ApplyFilterStateToControls(state => state.ClearAll());
            _mediaKind = "all";
            UpdateMediaKindButtons();
            RefreshFilterIndicators();
            FilterPopup.IsOpen = false;
        }

        /// <summary>点胶囊徽章上的叉，只清除这一项筛选。</summary>
        private void RemoveFilterBadge_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not string key) return;
            if (key == "media")
            {
                SetMediaKind("all");
                return;
            }
            ApplyFilterStateToControls(state => state.Clear(key));
        }

        /// <summary>
        /// 改筛选状态并把控件同步回去。
        /// 期间要屏蔽控件事件，否则每改一个控件都会触发一次查询。
        /// </summary>
        private void ApplyFilterStateToControls(Action<RecordingFilterState> mutate)
        {
            mutate(_filterState);

            _suppressFilterEvents = true;
            try
            {
                // 先放开日历的上下限，否则新日期落在旧限制之外时会被拒掉
                DpStartDate.DisplayDateEnd = null;
                DpEndDate.DisplayDateStart = null;
                DpEndDate.DisplayDateEnd = null;
                DpStartDate.SelectedDate = _filterState.StartDate;
                DpEndDate.SelectedDate = _filterState.EndDate;

                if (_filterState.HasModeFilter)
                {
                    ModeReturnRadio.IsChecked = _filterState.Mode == RecordingModeFilter.Return;
                    ModeShippingRadio.IsChecked = _filterState.Mode == RecordingModeFilter.Shipping;
                    ModeAllRadio.IsChecked = false;
                }
                else
                {
                    ModeAllRadio.IsChecked = true;
                }

                if (!_filterState.HasSourceFilter && SourceFilterBox.Items.Count > 0)
                    SourceFilterBox.SelectedIndex = 0;
            }
            finally
            {
                _suppressFilterEvents = false;
            }

            ApplyDatePickerLimits();
            RefreshFilterIndicators();
            RequestVideoLoad(1);
        }

        /// <summary>刷新筛选按钮角标与胶囊徽章。</summary>
        private void RefreshFilterIndicators()
        {
            List<RecordingFilterBadge> badges = _filterState.BuildBadges().ToList();
            if (_photoStore != null && _mediaKind != "all")
            {
                badges.Insert(
                    0,
                    new RecordingFilterBadge(
                        "media",
                        AppLanguage.Get(_mediaKind == "photo" ? "照片" : "录像")));
            }
            FilterBadgeList.ItemsSource = badges;
            FilterBadgeList.Visibility = badges.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            CountBadge.Visibility = badges.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            FilterCountText.Text = badges.Count.ToString();
        }

        /// <summary>
        /// 来源下拉项。IsAll 用于区分"全部设备"这一项。
        /// SourceType 必须一起带上：同名多设备合并后 DeviceId 是空的，
        /// 只靠 DeviceId 分不出要筛本机还是外部设备。
        /// </summary>
        private sealed record VideoSourceOption(
            string Name,
            string SourceType,
            string DeviceId,
            bool IsAll,
            IReadOnlyList<string>? DeviceIds = null);

        /// <summary>
        /// 填充来源下拉。设备列表来自数据库里出现过的来源，
        /// 没有录像时只保留"全部设备"。
        /// </summary>
        private async Task LoadSourceFilterOptionsAsync(
            bool preserveSelection = false)
        {
            VideoDatabase? database = _db;
            IReadOnlyList<VideoSourceFilterOption> grouped = [];
            VideoSourceOption? previousSelection =
                preserveSelection ? SourceFilterBox.SelectedItem as VideoSourceOption : null;
            if (database != null)
            {
                try
                {
                    IReadOnlyList<VideoSourceInfo> sources =
                        await Task.Run(database.GetVideoSources);
                    IReadOnlySet<string> removedDeviceIds =
                        _removedSourceDeviceIdsProvider?.Invoke()
                        ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    grouped = VideoSourceFilterOptions.Build(
                        sources.Where(source =>
                            !string.Equals(source.SourceType, "external", StringComparison.OrdinalIgnoreCase)
                            || !removedDeviceIds.Contains(source.DeviceId)),
                        source => string.Equals(source.SourceType, "external", StringComparison.OrdinalIgnoreCase)
                            ? GetSourceDeviceDisplayName(
                                source.DeviceId,
                                ResolveCurrentSourceDeviceName(source.DeviceId, source.DeviceName))
                            : GetSourceDisplay(source.SourceType, source.DeviceId, source.DeviceName, null, _computerName));
                }
                catch (Exception ex)
                {
                    RuntimeLog.Warn("Playback", $"读取录像来源失败：{ex.Message}");
                }
            }

            if (_isClosing || !ReferenceEquals(_db, database))
                return;
            var options = new List<VideoSourceOption> { new(AppLanguage.Get("全部设备"), "", "", true) };
            // 同一台手机换过设备号就会在数据库里分成多组，
            // 不按显示名合并的话下拉里会出现好几个"手机1"。
            // 本机那一项的名字走 GetSourceDisplay，和 Web 端的命名口径保持一致。
            foreach (VideoSourceFilterOption source in grouped)
                options.Add(new VideoSourceOption(source.Name, source.SourceType, source.DeviceId, false, source.FilterDeviceIds));

            _suppressFilterEvents = true;
            try
            {
                SourceFilterBox.ItemsSource = options;
                int selectedIndex = 0;
                if (previousSelection != null)
                {
                    for (int index = 0; index < options.Count; index++)
                    {
                        VideoSourceOption candidate = options[index];
                        if (candidate.IsAll == previousSelection.IsAll
                            && string.Equals(
                                candidate.SourceType,
                                previousSelection.SourceType,
                                StringComparison.OrdinalIgnoreCase)
                            && string.Equals(
                                candidate.DeviceId,
                                previousSelection.DeviceId,
                                StringComparison.OrdinalIgnoreCase))
                        {
                            selectedIndex = index;
                            break;
                        }
                    }
                }
                SourceFilterBox.SelectedIndex = selectedIndex;
            }
            finally
            {
                _suppressFilterEvents = false;
            }
        }

        private void TextFilterChanged(object sender, TextChangedEventArgs e)
        {
            _searchTimer.Stop();
            _searchTimer.Start();
        }

        private void SearchTimer_Tick(object? sender, EventArgs e)
        {
            _searchTimer.Stop();
            RequestVideoLoad(1);
        }

        private void RequestVideoLoad(int? requestedPage = null)
        {
            if (!IsLoaded || _isClosing)
                return;

            SyncDateFilterFromPickers();
            string? keyword = SearchBox?.Text.Trim();
            int page = Math.Max(1, requestedPage ?? _currentPage);

            _pendingVideoLoad = new VideoLoadRequest(
                _filterState.StartDate,
                _filterState.EndDate,
                keyword,
                page,
                _filterState.Mode,
                _filterState.SourceType,
                _filterState.SourceId,
                _filterState.SourceName,
                _filterState.SourceIds);
            _videoLoadRequestVersion++;
            if (!_videoLoadLoopRunning)
                _ = ProcessVideoLoadQueueAsync();
        }

        private async Task ProcessVideoLoadQueueAsync()
        {
            _videoLoadLoopRunning = true;
            _isLoadingVideos = true;
            SetLoadingState(true, "正在加载列表...");
            try
            {
                while (!_isClosing && _pendingVideoLoad is VideoLoadRequest request)
                {
                    _pendingVideoLoad = null;
                    int requestVersion = _videoLoadRequestVersion;
                    VideoPageLoadResult result;
                    try
                    {
                        result = await Task.Run(() =>
                            BuildVideoPage(request.Start, request.End, request.Keyword, request.Page, request.Mode, request.SourceType, request.SourceId, request.SourceName, request.SourceIds));
                        if (!IsCurrentLoadRequest(requestVersion, _videoLoadRequestVersion, _isClosing))
                            continue;

                        int pageCount = result.UsesApproximatePaging ? 0 : GetPageCount(result.Total);
                        int normalizedPage = result.UsesApproximatePaging
                            ? result.Page
                            : pageCount == 0 ? request.Page : Math.Min(request.Page, pageCount);
                        if (!result.UsesApproximatePaging && pageCount > 0 && normalizedPage != request.Page)
                        {
                            result = await Task.Run(() =>
                                BuildVideoPage(request.Start, request.End, request.Keyword, normalizedPage, request.Mode, request.SourceType, request.SourceId, request.SourceName, request.SourceIds));
                            if (!IsCurrentLoadRequest(requestVersion, _videoLoadRequestVersion, _isClosing))
                                continue;
                        }

                        _currentPage = normalizedPage;
                    }
                    catch (Exception ex)
                    {
                        if (!IsCurrentLoadRequest(requestVersion, _videoLoadRequestVersion, _isClosing))
                            continue;

                        _allVideos = new List<VideoItem>();
                        _totalVideos = 0;
                        _hasMoreVideoPages = false;
                        _usingApproximatePaging = false;
                        _currentPage = 1;
                        ShowCurrentPage();
                        AppDialog.Error(this, $"加载回放列表失败：{ex.Message}", "回放错误");
                        continue;
                    }

                    _allVideos = result.Items;
                    _totalVideos = result.Total;
                    _hasMoreVideoPages = result.HasMore;
                    _usingApproximatePaging = result.UsesApproximatePaging;
                    ShowCurrentPage();
                        _ = TryPlayRequestedRecordingAsync();
                }
            }
            finally
            {
                _isLoadingVideos = false;
                _videoLoadLoopRunning = false;
                SetLoadingState(false, PlaybackTimeLabelFormatter.FormatRange(0, 0));
                if (!_isClosing && _pendingVideoLoad.HasValue)
                    _ = ProcessVideoLoadQueueAsync();
            }
        }

        /// <param name="Page">
        /// 实际取到内容的页码。排除不可用录像时可能跳过整页空结果，
        /// 上一页、下一页要从这里接着走，否则会来回翻同一段。
        /// </param>
        private sealed record VideoPageLoadResult(
            List<VideoItem> Items,
            int Total,
            bool HasMore,
            bool UsesApproximatePaging,
            int Page);

        private VideoPageLoadResult BuildVideoPage(
            DateTime? start,
            DateTime? end,
            string? keyword,
            int page,
            string mode = "",
            string sourceType = "",
            string sourceId = "",
            string sourceName = "",
            IReadOnlyList<string>? sourceIds = null,
            bool forceVideoOnly = false)
        {
            if (!forceVideoOnly && _mediaKind == "all")
            {
                return BuildCombinedPage(
                    start,
                    end,
                    keyword,
                    page,
                    mode,
                    sourceType,
                    sourceId,
                    sourceName,
                    sourceIds);
            }
            if (!forceVideoOnly && _mediaKind == "photo")
            {
                return BuildPhotoPage(
                    start,
                    end,
                    keyword,
                    page,
                    mode,
                    sourceType,
                    sourceId,
                    sourceName,
                    sourceIds);
            }

            var videos = new List<VideoItem>();
            bool hasSearchKeyword = !string.IsNullOrWhiteSpace(keyword);
            string normalizedMode = RecordingModeFilter.Normalize(mode);
            // 同名多设备合并后只有 SourceType 与设备号集合，本机那一项也只有 SourceType，
            // 所以有没有筛来源要连它们一起看，不然选了等于没筛。
            bool hasSourceFilter = !string.IsNullOrWhiteSpace(sourceType)
                || !string.IsNullOrWhiteSpace(sourceId)
                || !string.IsNullOrWhiteSpace(sourceName)
                || (sourceIds?.Count ?? 0) > 0;
            if (_db != null)
            {
                try
                {
                    // 来源筛选只有分页查询支持，命中时不能再走排除不可用的快捷路径。
                    if (_excludeUnavailableRecords && !hasSearchKeyword && !hasSourceFilter)
                    {
                        // 文件在不在磁盘上只能逐条判断，数据库分页管不了，
                        // 所以这一页的文件全都不在时会一条都显示不出来，底下却还写着"共 N 条"。
                        // 遇到整页都被筛掉就继续往后取，跳过这些空页，别让界面看着像没录像。
                        int windowPage = page;
                        bool hasMore;
                        int total = 0;
                        while (true)
                        {
                            CursorVideoResult window = _db.QueryVideosWindow(
                                start,
                                end,
                                "",
                                windowPage,
                                PageSize,
                                includeDeleted: false,
                                searchMode: VideoSearchMode.ExactOrderIdentifiers,
                                mode: normalizedMode);

                            if (windowPage == page)
                                total = window.Total;
                            hasMore = window.HasMore;
                            videos.AddRange(window.Records
                                .Select(record => CreateVideoItem(
                                    record,
                                    _computerName,
                                    _currentSourceDeviceNames,
                                    _canDeleteRecords))
                                .Where(item => !item.IsMissing));

                            if (videos.Count > 0 || !hasMore)
                                break;
                            windowPage++;
                        }

                        return new VideoPageLoadResult(videos, total, hasMore, true, windowPage);
                    }

                    var result = _db.QueryVideosPaged(
                        start,
                        end,
                        string.IsNullOrEmpty(keyword) ? null : keyword,
                        page,
                        PageSize,
                        includeDeleted: ShouldIncludeDeletedVideos(_showDeletedVideos, keyword),
                        searchMode: VideoSearchMode.ExactOrderIdentifiers,
                        sourceType: sourceType ?? "",
                        deviceId: sourceId ?? "",
                        sourceDeviceName: sourceName ?? "",
                        mode: normalizedMode,
                        deviceIds: sourceIds);
                    if (result.Total == 0 && !string.IsNullOrWhiteSpace(keyword))
                    {
                        result = _db.QueryVideosPaged(
                            start,
                            end,
                            keyword,
                            page,
                            PageSize,
                            includeDeleted: ShouldIncludeDeletedVideos(_showDeletedVideos, keyword),
                            searchMode: VideoSearchMode.OrderIdentifierContains,
                            sourceType: sourceType ?? "",
                            deviceId: sourceId ?? "",
                            sourceDeviceName: sourceName ?? "",
                            mode: normalizedMode,
                            deviceIds: sourceIds);
                     }
                     foreach (var record in result.Records)
                    {
                        videos.Add(CreateVideoItem(
                            record,
                            _computerName,
                            _currentSourceDeviceNames,
                            _canDeleteRecords));
                    }
                    return new VideoPageLoadResult(videos, result.Total, page * PageSize < result.Total, false, page);
                 }
                catch
                {
                    videos = new List<VideoItem>();
                    LoadVideosFromFileSystem(videos, start, end);
                }
            }
            else
            {
                LoadVideosFromFileSystem(videos, start, end);
            }

            if (_excludeUnavailableRecords)
            {
                videos = videos.Where(v => !v.IsDeleted && !v.IsMissing).ToList();
            }
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                string normalized = keyword.Trim();
                videos = videos.Where(v =>
                    v.DisplayName.Contains(normalized, StringComparison.OrdinalIgnoreCase) ||
                    (v.OrderId?.Contains(normalized, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();
            }
            int totalVisible = videos.Count;
            return new VideoPageLoadResult(
                videos.Skip((page - 1) * PageSize).Take(PageSize).ToList(),
                totalVisible,
                videos.Count > page * PageSize,
                false,
                page);
        }

        internal static bool ShouldIncludeDeletedVideos(bool showDeletedVideos, string? keyword) =>
            showDeletedVideos || !string.IsNullOrWhiteSpace(keyword);

        internal static VideoItem CreateVideoItem(
            VideoRecord record,
            string? localComputerName = null,
            IReadOnlyDictionary<string, string>? currentSourceDeviceNames = null,
            bool canDeleteRecords = false)
        {
            bool deleted = record.IsDeleted;
            bool storedOnHost = string.Equals(
                record.StorageState,
                "Remote",
                StringComparison.OrdinalIgnoreCase);

            // 乐观解析：本地文件存在时优先使用本地路径；本地已清理但已归档
            // （Verified/LocalDeleted）且配置了归档路径时，直接用网络路径播放。
            // 列表构建不做 NAS 探测，避免离线 NAS 阻塞列表加载。
            string localPath = record.FilePath ?? "";
            bool localExists = !string.IsNullOrWhiteSpace(localPath) && File.Exists(localPath);
            bool deleteLocalExists = localExists
                || RecordingDeleteStaging.PendingFileExists(localPath);
            string archivePath = record.ArchivePath ?? "";
            bool archiveEligible = !localExists
                && record.ArchiveStatus is VideoArchiveStatus.Verified or VideoArchiveStatus.LocalDeleted
                && !string.IsNullOrWhiteSpace(archivePath);
            string resolvedPath = localExists ? localPath : archiveEligible ? archivePath : "";
            bool missing = !deleted && !storedOnHost && string.IsNullOrWhiteSpace(resolvedPath);
            bool archiveWarning = record.ArchiveStatus is
                VideoArchiveStatus.Conflict
                or VideoArchiveStatus.Failed
                or VideoArchiveStatus.NASFull
                or VideoArchiveStatus.LocalDeleted
                or VideoArchiveStatus.NasDeleted;
            string archiveStatusText = FormatArchiveStatusText(record);
            double resolvedDurationSeconds = record.DurationSeconds;
            if (resolvedDurationSeconds <= 0 && record.EndTime > record.StartTime)
            {
                resolvedDurationSeconds = (record.EndTime - record.StartTime).TotalSeconds;
            }
            // 归档路径不创建 FileInfo，避免列表构建触碰 SMB；大小使用数据库记录值。
            FileInfo? info = (!deleted && !missing && !storedOnHost && localExists)
                ? new FileInfo(localPath)
                : null;
            // 删除条件由 RecordingDeletePolicy 统一判定，和服务端删除前的复查共用同一套规则。
            string? deleteRefusal = RecordingDeletePolicy.DescribeRefusal(record, deleteLocalExists);
            return new VideoItem
            {
                DisplayName = GetOrderDisplayName(record.TrackingNumber, record.OrderId, record.FileName),
                FullPath = string.IsNullOrWhiteSpace(resolvedPath)
                    ? record.FilePath ?? ""
                    : resolvedPath,
                RecordId = record.Id,
                RemoteRecordId = record.RemoteVideoRecordId ?? 0,
                OrderId = record.OrderId,
                Mode = record.Mode,
                Duration = resolvedDurationSeconds > 0 ? $"{(int)resolvedDurationSeconds}s" : "",
                DurationSeconds = resolvedDurationSeconds,
                FileSize = (deleted || missing || storedOnHost || !localExists)
                    ? FormatFileSize(record.FileSizeBytes)
                    : FormatFileSize(info!.Length),
                FileSizeBytes = (!deleted && !missing && !storedOnHost && localExists)
                    ? info!.Length
                    : record.FileSizeBytes,
                StopReason = PlaybackReasonText.StopReason(record.SourceType, record.StopReason),
                VideoCodec = record.VideoCodec,
                VideoEncoder = record.VideoEncoder,
                SourceDeviceId = record.SourceDeviceId ?? "",
                SourceDisplay = GetSourceDisplay(
                    record.SourceType,
                    record.SourceDeviceId,
                    ResolveCurrentSourceDeviceName(currentSourceDeviceNames, record.SourceDeviceId, record.SourceDeviceName),
                    record.SourceDeviceKind,
                    localComputerName),
                IsStoredOnHost = storedOnHost,
                IsMissing = missing,
                IsDeleted = deleted,
                IsArchiveWarning = archiveWarning,
                ArchiveStatusText = archiveStatusText,
                DeleteReason = PlaybackReasonText.CleanupReason(record.DeleteReason),
                DeletedAt = record.DeletedAt,
                File = info,
                CanDelete = canDeleteRecords && deleteRefusal == null,
                DeleteBlockedHint = canDeleteRecords
                    ? deleteRefusal ?? ""
                    : AppLanguage.Get("当前工位只能查看，不能删除录像"),
                HasArchiveCopy = record.ArchiveCompletedAt != null
                    && !string.IsNullOrWhiteSpace(record.ArchivePath),
                TrackingNumber = record.TrackingNumber ?? "",
                SourceOrderId = record.SourceOrderId ?? "",
                BuyerMessage = record.BuyerMessage ?? "",
                SellerMemo = record.SellerMemo ?? "",
                ProductInfo = record.ProductInfo ?? "",
                OrderInfoPushTime = record.OrderInfoPushTime?.ToString("yyyy-MM-dd HH:mm:ss") ?? "",
                StartTime = record.StartTime,
                FileName = record.FileName
            };
        }

        private void LoadVideosFromFileSystem(List<VideoItem> videos, DateTime? start, DateTime? end)
        {
            if (!Directory.Exists(_folderPath))
                return;

            DateTime startDate = start?.Date ?? DateTime.MinValue.Date;
            DateTime endDate = end?.Date ?? DateTime.MaxValue.Date;
            foreach (var dateFolder in Directory.EnumerateDirectories(_folderPath))
            {
                string folderName = Path.GetFileName(dateFolder);
                if (!DateTime.TryParse(folderName, out var folderDate))
                    continue;

                if (folderDate.Date < startDate || folderDate.Date > endDate)
                    continue;

                foreach (var file in EnumerateVideoFiles(dateFolder))
                {
                    videos.Add(new VideoItem
                    {
                        DisplayName = GetOrderDisplayName("", "", file.Name),
                        FullPath = file.FullName,
                        FileSize = FormatFileSize(file.Length),
                        FileSizeBytes = file.Length,
                        SourceDisplay = string.IsNullOrWhiteSpace(_computerName) ? "—" : _computerName,
                        StartTime = file.CreationTime,
                        File = file
                    });
                }
            }

            videos.Sort((a, b) => DateTime.Compare(b.File?.CreationTime ?? DateTime.MinValue, a.File?.CreationTime ?? DateTime.MinValue));
        }

        internal static string GetOrderDisplayName(string? trackingNumber, string? orderId, string? fileName)
        {
            if (!string.IsNullOrWhiteSpace(trackingNumber))
                return trackingNumber.Trim();
            if (!string.IsNullOrWhiteSpace(orderId))
                return orderId.Trim();

            string stem = Path.GetFileNameWithoutExtension(fileName ?? "").Trim();
            int separatorIndex = stem.IndexOf('_');
            string parsedOrderId = separatorIndex > 0 ? stem[..separatorIndex] : stem;
            return string.IsNullOrWhiteSpace(parsedOrderId) ? "未识别面单" : parsedOrderId;
        }

        internal static string GetSourceDisplay(
            string? sourceType,
            string? sourceDeviceId,
            string? sourceDeviceName,
            string? sourceDeviceKind = null,
            string? localComputerName = null)
        {
            if (!string.Equals(sourceType, "external", StringComparison.OrdinalIgnoreCase))
                return string.IsNullOrWhiteSpace(localComputerName) ? "电脑" : localComputerName.Trim();

            string name = GetSourceDeviceDisplayName(sourceDeviceId, sourceDeviceName);
            return string.Equals(sourceDeviceKind, "pc", StringComparison.OrdinalIgnoreCase)
                ? $"电脑工位 · {name}"
                : name;
        }

        /// <summary>
        /// 记录里的来源名是写入当时的快照，设备改名后会留下老昵称。
        /// 能按设备号查到主机当前分配的名字时用它，查不到再退回快照名。
        /// </summary>
        private string ResolveCurrentSourceDeviceName(string? deviceId, string? storedName) =>
            ResolveCurrentSourceDeviceName(_currentSourceDeviceNames, deviceId, storedName);

        internal static string ResolveCurrentSourceDeviceName(
            IReadOnlyDictionary<string, string>? names,
            string? deviceId,
            string? storedName) =>
            RecordingSourceNameLookup.Resolve(names, deviceId, storedName);

        internal static string GetSourceDeviceDisplayName(string? sourceDeviceId, string? sourceDeviceName)
        {
            string storedName = sourceDeviceName?.Trim() ?? "";
            if (storedName.Length > 0)
                return storedName;

            string normalizedId = new((sourceDeviceId ?? "")
                .Where(char.IsLetterOrDigit)
                .Select(char.ToUpperInvariant)
                .ToArray());
            if (normalizedId.Length > 0)
            {
                string suffix = normalizedId.Length <= 6 ? normalizedId : normalizedId[^6..];
                return $"设备 {suffix}";
            }

            return "手机设备";
        }

        internal static string GetStopReasonDisplay(string? sourceType, string? stopReason)
        {
            string value = stopReason?.Trim() ?? "";
            if (string.Equals(sourceType, "external", StringComparison.OrdinalIgnoreCase)
                && string.Equals(value.Replace(" ", ""), "APP备份", StringComparison.OrdinalIgnoreCase))
            {
                return "";
            }

            return value;
        }

        internal static string FormatArchiveStatusText(VideoRecord record) =>
            record.ArchiveStatus switch
            {
                VideoArchiveStatus.Conflict => AppLanguage.Format(
                    "归档冲突：网络端已有不同版本，请检查 {0}",
                    record.ArchivePath),
                VideoArchiveStatus.Failed => AppLanguage.Format(
                    "归档失败，等待自动重试：{0}",
                    record.ArchivePath),
                VideoArchiveStatus.NASFull => AppLanguage.Format(
                    "归档暂停：NAS 空间不足，请清理 {0}",
                    record.ArchivePath),
                VideoArchiveStatus.LocalDeleted => record.ArchiveCompletedAt != null
                    ? AppLanguage.Get("已归档（本地副本已清理）")
                    : AppLanguage.Get("本地录像已清理，未备份到 NAS"),
                VideoArchiveStatus.NasDeleted => AppLanguage.Get("NAS 副本已循环清理"),
                _ => ""
            };

        private IEnumerable<FileInfo> EnumerateVideoFiles(string folderPath)
        {
            var dir = new DirectoryInfo(folderPath);
            foreach (string extension in _videoExtensions)
            {
                foreach (var file in dir.GetFiles($"*{extension}"))
                    yield return file;
            }
        }

        private static string FormatFileSize(long bytes)
        {
            if (bytes < 1024) return $"{bytes}B";
            if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F0}KB";
            return $"{bytes / (1024.0 * 1024.0):F1}MB";
        }

        private void ShowCurrentPage()
        {
            var view = new ListCollectionView(_allVideos);
            view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(VideoItem.DateGroupKey)));
            VideoList.ItemsSource = view;
            _ = Dispatcher.BeginInvoke(
                UpdateStickyDateHeader,
                DispatcherPriority.Background);
            int pageCount = GetPageCount();
            PageStatusText.Text = FormatPageStatus(_currentPage, pageCount, _totalVideos);
            BtnPreviousPage.IsEnabled = !_isLoadingVideos && _currentPage > 1;
            BtnNextPage.IsEnabled = !_isLoadingVideos && (_usingApproximatePaging ? _hasMoreVideoPages : pageCount > 0 && _currentPage < pageCount);
            UpdateExportOrderNumbersButtonState();
            UpdateLocateButtonState();
        }

        private void UpdateStickyDateHeader()
        {
            if (!IsLoaded || _isClosing)
            {
                StickyDateHeader.Visibility = Visibility.Collapsed;
                return;
            }

            double headerHeight = StickyDateHeader.ActualHeight > 0
                ? StickyDateHeader.ActualHeight
                : 29;
            GroupItem? activeGroup = null;
            GroupItem? nextGroup = null;
            double activeTop = 0;
            foreach (GroupItem group in FindVisualChildren<GroupItem>(VideoList))
            {
                double top = group.TranslatePoint(new Point(0, 0), VideoList).Y;
                if (top <= 0.5)
                {
                    activeGroup = group;
                    activeTop = top;
                }
                else
                {
                    nextGroup = group;
                    break;
                }
            }

            if (activeGroup == null || activeTop >= 0)
            {
                StickyDateHeader.Visibility = Visibility.Collapsed;
                StickyDateHeader.RenderTransform = new TranslateTransform();
                return;
            }

            StickyDateHeaderText.Text =
                (activeGroup.DataContext as CollectionViewGroup)?.Name?.ToString() ?? "";
            StickyDateHeader.Visibility = Visibility.Visible;
            double nextOffset = 0;
            if (nextGroup != null)
            {
                double nextTop = nextGroup.TranslatePoint(new Point(0, 0), VideoList).Y;
                nextOffset = Math.Min(0, nextTop - headerHeight);
            }
            StickyDateHeader.RenderTransform = new TranslateTransform(0, nextOffset);
        }

        private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root)
            where T : DependencyObject
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int index = 0; index < count; index++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, index);
                if (child is T match)
                    yield return match;
                foreach (T descendant in FindVisualChildren<T>(child))
                    yield return descendant;
            }
        }

        /// <summary>
        /// 当前筛选一条录像都没有时不给导出，否则点下去只会得到一张空表。
        /// 导出进行中由导出流程自己控制按钮，这里不插手。
        /// </summary>
        private void UpdateExportOrderNumbersButtonState()
        {
            if (_isExportingOrderNumbers)
                return;

            bool hasRecords = _totalVideos > 0 || _allVideos.Count > 0;
            ExportOrderNumbersButton.IsEnabled = _db != null && !_isClosing && hasRecords;
            ExportOrderNumbersButton.ToolTip = ExportOrderNumbersButton.IsEnabled
                ? AppLanguage.Get("按当前筛选导出单号")
                : AppLanguage.Get("当前筛选没有匹配的录像，没有可导出的单号");
        }

        private int GetPageCount() => GetPageCount(_totalVideos);

        internal static string FormatPageStatus(int currentPage, int pageCount, int totalVideos) =>
            pageCount <= 0
                ? AppLanguage.Get("共 0 条")
                : AppLanguage.Format(
                    "第 {0} / {1} 页，共 {2} 条",
                    currentPage,
                    pageCount,
                    totalVideos);

        internal static string FormatDeletedVideoMessage(VideoItem video)
        {
            string reason = string.IsNullOrWhiteSpace(video.DeleteReason)
                ? AppLanguage.Get("系统清理")
                : video.DeleteReason;
            string time = video.DeletedAt?.ToString("yyyy-MM-dd HH:mm:ss")
                ?? AppLanguage.Get("未知");
            return string.Join(
                Environment.NewLine,
                AppLanguage.Get("该视频已被覆盖删除，无法播放"),
                "",
                AppLanguage.Format("单号: {0}", video.OrderId),
                AppLanguage.Format("删除原因: {0}", reason),
                AppLanguage.Format("删除时间: {0}", time),
                AppLanguage.Format("原始大小: {0}", video.FileSize),
                AppLanguage.Format("录制时长: {0}", video.Duration));
        }

        internal static string FormatMissingVideoMessage(VideoItem video) =>
            string.Join(
                Environment.NewLine,
                AppLanguage.Get("视频文件已被外部删除或移动，无法播放"),
                "",
                AppLanguage.Format("单号: {0}", video.OrderId),
                AppLanguage.Format("路径: {0}", video.FullPath),
                AppLanguage.Format("原始大小: {0}", video.FileSize),
                AppLanguage.Format("录制时长: {0}", video.Duration));

        private static int GetPageCount(int totalVideos) =>
            totalVideos <= 0 ? 0 : (totalVideos + PageSize - 1) / PageSize;

        private void BtnPreviousPage_Click(object sender, RoutedEventArgs e)
        {
            if (_currentPage <= 1) return;
            RequestVideoLoad(_currentPage - 1);
        }

        private void BtnNextPage_Click(object sender, RoutedEventArgs e)
        {
            if (_usingApproximatePaging ? !_hasMoreVideoPages : _currentPage >= GetPageCount()) return;
            RequestVideoLoad(_currentPage + 1);
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            if (_deleteInProgress)
            {
                _closeAfterDelete = true;
                e.Cancel = true;
                return;
            }

            if (_isSavingScreenshot)
            {
                _closeAfterScreenshot = true;
                e.Cancel = true;
                return;
            }

            _isClosing = true;
            Interlocked.Increment(ref _playbackRequestVersion);
            CancelPlaybackPreparation();
            BeginPlaybackShutdown();
        }

        private async void VideoList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (VideoList.SelectedItem is not VideoItem video)
            {
                RuntimeLog.Info("PlaybackPhoto", "Selection cleared");
                UpdateLocateButtonState();
                return;
            }
            RuntimeLog.Info(
                "PlaybackPhoto",
                $"Selection changed isPhoto={video.IsPhoto}, display={video.DisplayName}");

            // 增加 100ms 的防抖，防止极速连点
            await Task.Delay(100);
            if (VideoList.SelectedItem != video) return; // 如果选中的已经变了，就不执行了

            if (video.IsDeleted)
            {
                AppDialog.Information(
                    this,
                    FormatDeletedVideoMessage(video),
                    AppLanguage.Get("视频已删除"));
                UpdateLocateButtonState(video);
                return;
            }

            if (video.IsMissing)
            {
                AppDialog.Error(
                    this,
                    FormatMissingVideoMessage(video),
                    AppLanguage.Get("文件丢失"));
                UpdateLocateButtonState(video);
                return;
            }

            if (video.IsStoredOnHost)
            {
                AppDialog.Information(
                    this,
                    AppLanguage.Get("这段录像已转移到绑定主机，请从录制工位主界面打开主机录像页面查看"),
                    AppLanguage.Get("已备份到主机"));
                UpdateLocateButtonState(video);
                return;
            }

            if (video.IsPhoto)
            {
                RuntimeLog.Info("PlaybackPhoto", "Starting photo preview");
                await ShowPhotoPreviewAsync(video);
                UpdateLocateButtonState(video);
                return;
            }

            HidePhotoPreview();
            PlaySelectedVideo(video);
            UpdateLocateButtonState(video);
        }

        private void VideoList_PreviewMouseLeftButtonDown(
            object sender,
            MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left
                || e.OriginalSource is not DependencyObject source)
                return;

            if (ItemsControl.ContainerFromElement(VideoList, source)
                is ListViewItem item
                && item.DataContext is VideoItem video
                && !ReferenceEquals(VideoList.SelectedItem, video))
            {
                VideoList.SelectedItem = video;
            }
        }

        private void DisposeCurrentMediaSource()
        {
            PlaybackMediaSource? source = _currentMediaSource;
            _currentMediaSource = null;
            source?.Dispose();
        }

        /// <summary>
        /// 播放器只初始化一次；开窗时的提前初始化和用户第一次点播放共享同一个任务，
        /// 否则"初始化进行中"的那次点击会被当成失败直接返回（点了没反应）。
        /// </summary>
        private Task<bool> EnsurePlayerReadyAsync() =>
            _playerReadyTask ??= InitializePlayerAsync();

        private void PlayerView_Loaded(object sender, RoutedEventArgs e) =>
            _playerViewLoaded.TrySetResult(true);

        private async Task<bool> InitializePlayerAsync()
        {
            if (_playerInitializationFailed)
                return false;

            if (_mediaPlayer != null)
                return true;

            TimeLabel.Text = "正在加载播放器...";
            BtnTogglePlay.IsEnabled = false;
            TimelineSlider.IsEnabled = false;

            try
            {
                LibVLC libVLC = null!;
                LibVLCSharp.Shared.MediaPlayer mediaPlayer = null!;
                LibVLC? sharedLibVLC = _libVLC;

                await Task.Run(() =>
                {
                    Core.Initialize();
                    // 开窗时解析分辨率那一步已经建过实例（进程级共享），这里直接复用。
                    libVLC = sharedLibVLC ?? PlaybackLibVlc.Create();
                    mediaPlayer = new LibVLCSharp.Shared.MediaPlayer(libVLC);
                });

                if (_isClosing)
                {
                    await Task.Run(() =>
                    {
                        mediaPlayer?.Dispose();
                        if (!ReferenceEquals(libVLC, sharedLibVLC))
                            libVLC?.Dispose();
                    });
                    return false;
                }

                _libVLC = libVLC;
                _mediaPlayer = mediaPlayer;
                _mediaPlayer.LengthChanged += MediaPlayer_LengthChanged;
                _mediaPlayer.TimeChanged += MediaPlayer_TimeChanged;
                _mediaPlayer.EndReached += MediaPlayer_EndReached;
                _mediaPlayer.EncounteredError += MediaPlayer_EncounteredError;
                // 首帧/视频输出就绪：这一对事件决定什么时候放开播放（见 PlaybackWindow.Playback.cs）
                _mediaPlayer.Vout += MediaPlayer_Vout;
                _mediaPlayer.Paused += MediaPlayer_Paused;
                _mediaPlayer.SnapshotTaken += MediaPlayer_SnapshotTaken;

                // 播放宿主必须先完成布局并创建子 HWND，否则 libvlc 会自己创建一个
                // 独立的 "VLC (Direct3D11 output)" 窗口。
                if (!PlayerView.IsLoaded)
                {
                    await Task.WhenAny(
                        _playerViewLoaded.Task,
                        Task.Delay(TimeSpan.FromSeconds(2)));
                }
                if (_isClosing)
                    return false;
                PlayerView.UpdateLayout();
                if (!PlayerView.Attach(_mediaPlayer))
                {
                    await Dispatcher.Yield(DispatcherPriority.Loaded);
                    PlayerView.UpdateLayout();
                }
                if (_isClosing)
                    return false;
                if (!PlayerView.Attach(_mediaPlayer))
                    throw new InvalidOperationException("内置播放器未能连接到回放窗口");

                BtnTogglePlay.IsEnabled = true;
                TimelineSlider.IsEnabled = true;
                return true;
            }
            catch (Exception ex)
            {
                _playerInitializationFailed = true;
                LibVLCSharp.Shared.MediaPlayer? failedPlayer = _mediaPlayer;
                LibVLC? failedLibVLC = _libVLC;
                _mediaPlayer = null;
                _libVLC = null;
                PlayerView.Detach(failedPlayer);
                if (failedPlayer != null)
                    DetachPlaybackMediaPlayerEvents(failedPlayer);
                if (failedPlayer != null || failedLibVLC != null)
                {
                    _ = Task.Run(() =>
                        DisposePlaybackResourcesOnBackground(
                            failedPlayer,
                            null,
                            failedLibVLC));
                }
                RuntimeLog.Error("Playback", "播放器初始化失败", ex);
                if (!_isClosing)
                {
                    AppDialog.Error(
                        this,
                        $"播放器初始化失败：{ex.Message}\n\n回放列表仍可查看，但当前机器暂时无法内置播放",
                        "回放错误");
                }
                return false;
            }
        }

        private void SetLoadingState(bool loading, string statusText)
        {
            BtnPreviousPage.IsEnabled = !loading && _currentPage > 1;
            BtnNextPage.IsEnabled = !loading && (_usingApproximatePaging
                ? _hasMoreVideoPages
                : _currentPage < GetPageCount());
            TimeLabel.Text = statusText;
        }

        internal static bool IsCurrentLoadRequest(int requestVersion, int currentRequestVersion, bool isClosing) =>
            !isClosing && requestVersion == currentRequestVersion;

        private readonly record struct VideoLoadRequest(
            DateTime? Start,
            DateTime? End,
            string? Keyword,
            int Page,
            string Mode,
            string SourceType,
            string SourceId,
            string SourceName,
            IReadOnlyList<string>? SourceIds = null);
    }
}
