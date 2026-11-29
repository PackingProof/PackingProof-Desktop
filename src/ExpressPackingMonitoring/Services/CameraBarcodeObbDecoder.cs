using ExpressPackingMonitoring.Logging;
using ExpressPackingMonitoring.Vision;
using OpenCvSharp;
using System.Diagnostics;

namespace ExpressPackingMonitoring.Services;

internal sealed record DecodedObbBarcodeCandidate(
    string Code,
    VisionObbDetection Detection);

internal readonly record struct ObbPatchDecodeAttempt(
    string? Code,
    string PatchMode,
    double PatchMs,
    double DecodeMs);

/// <summary>
/// 共享 OBB 检测器：倾斜识别或智能跟随任一开启都会提供检测结果；
/// 只有倾斜识别消费者需要时才继续执行 ZXing 解码。
/// </summary>
internal sealed class CameraBarcodeObbDecoder : IDisposable
{
    internal const double AreaWeight = 0.45;
    internal const double ConfidenceWeight = 0.35;
    internal const double CenterWeight = 0.20;
    internal const double DirectCropMaxResidualAngleDegrees = 1;
    internal const double CropPaddingRatio = 0.04;
    internal const double ShortEdgeExpansionRatio =
        VisionObbModelPolicy.CropShortEdgeExpansionRatio;
    internal const double QuietZoneRatio = 0.08;
    private const long ObbDiagnosticsMinIntervalMs = 1500;
    private const double SlowGuideLogThresholdMs = 50;

    private readonly CameraBarcodeFrameDecoder _standardDecoder;
    private readonly Func<(bool Enabled, string Path)> _settingsProvider;
    private readonly Func<bool> _decodeBarcodesProvider;
    private readonly Func<double> _recognitionPercentProvider;
    private readonly IVisionObbDetectorFactory _detectorFactory;
    private IVisionObbDetector? _detector;
    private string? _loadedPath;
    private string? _unavailableModelPath;
    private bool _missingModelLogged;
    private bool _disposed;
    private long _lastObbDiagnosticsAtMs;
    private double _lastDetectionMs;
    private int _lastDetectionCount;
    private int _lastDetectorClassCount = 1;
    private VisionObbDetectorTiming _lastDetectorTiming;

    internal CameraBarcodeObbDecoder(
        CameraBarcodeFrameDecoder standardDecoder,
        Func<(bool Enabled, string Path)>? settingsProvider = null,
        Func<bool>? decodeBarcodesProvider = null,
        Func<double>? recognitionPercentProvider = null,
        IVisionObbDetectorFactory? detectorFactory = null)
    {
        _standardDecoder = standardDecoder;
        _settingsProvider = settingsProvider ?? (() => (false, ""));
        _decodeBarcodesProvider = decodeBarcodesProvider ?? (() => true);
        _recognitionPercentProvider = recognitionPercentProvider
            ?? (() => CameraBarcodeDecodeSizePolicy.DefaultRecognitionPercent);
        _detectorFactory = detectorFactory ?? VisionObbHost.DetectorFactory;
    }

    internal IReadOnlyList<VisionObbDetection> LastObbDetections { get; private set; } = [];
    internal VisionObbDetection? LastSelectedObbDetection { get; private set; }
    internal CameraBarcodeGeometry? LastGeometry => _standardDecoder.LastGeometry;
    internal bool IsDetectorAvailable => _detector != null;
    internal bool SupportsBarcodeDetection => _lastDetectorClassCount > 1;
    internal int PixelBufferAllocationCount => _standardDecoder.PixelBufferAllocationCount;

    internal string? DecodeGuideRegion(
        Mat frame,
        Func<string, bool>? isValid,
        CameraBarcodeGuideGeometry geometry)
    {
        LastObbDetections = [];
        LastSelectedObbDetection = null;
        if (_disposed || frame == null || frame.IsDisposed || frame.Empty())
            return null;

        (IReadOnlyList<VisionObbDetection> detections, bool detectorAvailable) =
            DetectDetections(frame);
        LastObbDetections = detections;
        if (!ReadDecodeBarcodes())
            return null;

        return DecodeDetectedRegions(
            frame,
            isValid,
            geometry,
            useGuideRegionFallback: !detectorAvailable);
    }

    internal void DetectOnly(
        Mat frame,
        double sourceOffsetX = 0,
        double sourceOffsetY = 0)
    {
        LastSelectedObbDetection = null;
        if (_disposed || frame == null || frame.IsDisposed || frame.Empty())
        {
            LastObbDetections = [];
            return;
        }

        // 推理期间保留上一帧结果，避免条码 worker 恰好读到清空后的空列表，
        // 把界面上的框高频闪掉；推理完成后再整体替换。
        LastObbDetections = DetectDetections(
            frame,
            sourceOffsetX,
            sourceOffsetY).Detections;
    }

    internal void ReleaseDetector()
    {
        if (_disposed)
            return;

        _detector?.Dispose();
        _detector = null;
        _loadedPath = null;
        _unavailableModelPath = null;
        _missingModelLogged = false;
        _lastDetectorClassCount = 1;
        LastObbDetections = [];
        LastSelectedObbDetection = null;
    }

    internal string? DecodeStandardGuideRegion(
        Mat frame,
        Func<string, bool>? isValid,
        CameraBarcodeGuideGeometry geometry)
    {
        LastSelectedObbDetection = null;
        return _standardDecoder.DecodeGuideRegion(frame, isValid, geometry);
    }

    internal string? DecodeCachedDetections(
        Mat frame,
        Func<string, bool>? isValid,
        CameraBarcodeGuideGeometry geometry)
    {
        IReadOnlyList<VisionObbDetection> detections = LastObbDetections;
        if (detections.Count == 0)
        {
            LastSelectedObbDetection = null;
            long started = Stopwatch.GetTimestamp();
            string? guideDecoded = _standardDecoder.DecodeGuideRegion(frame, isValid, geometry);
            double elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            LogStandaloneGuideDiagnostic(
                frame,
                "guide_no_detection",
                elapsedMs,
                guideDecoded != null);
            return guideDecoded;
        }

        string? decoded = DecodeDetectedRegions(
            frame,
            detections,
            isValid,
            geometry,
            useGuideRegionFallback: false);
        if (decoded != null)
            return decoded;

        if (HasBarcodeDetections(detections))
        {
            LastSelectedObbDetection = null;
            LogStandaloneGuideDiagnostic(
                frame,
                "barcode_candidates_failed",
                0,
                decoded: false);
            return null;
        }

        // 当前帧完全没有 Barcode 类检测时才回到取景框 ZXing。
        // 只要模型看见过 Barcode（偏出面单、过小或解码失败都算），就不再兜底，
        // 避免把画面里其他包裹的码读进来。
        LastSelectedObbDetection = null;
        long fallbackStarted = Stopwatch.GetTimestamp();
        string? fallbackDecoded = _standardDecoder.DecodeGuideRegion(frame, isValid, geometry);
        double fallbackMs =
            Stopwatch.GetElapsedTime(fallbackStarted).TotalMilliseconds;
        LogStandaloneGuideDiagnostic(
            frame,
            "guide_after_obb",
            fallbackMs,
            fallbackDecoded != null);
        return fallbackDecoded;
    }

    private void LogStandaloneGuideDiagnostic(
        Mat frame,
        string stage,
        double elapsedMs,
        bool decoded)
    {
        if (!decoded && elapsedMs < SlowGuideLogThresholdMs)
            return;

        VisionObbTimingDiagnosticLog.Append(
        [
            CreateGuideTimingDiagnostic(
                frame,
                stage,
                elapsedMs,
                decoded,
                elapsedMs)
        ]);
    }

    private (IReadOnlyList<VisionObbDetection> Detections, bool DetectorAvailable)
        DetectDetections(
            Mat frame,
            double sourceOffsetX = 0,
            double sourceOffsetY = 0)
    {
        (bool enabled, string path) = ReadSettings();
        IVisionObbDetector? detector = ResolveDetector(enabled, path);
        if (detector != null)
        {
            try
            {
                long started = Stopwatch.GetTimestamp();
                IReadOnlyList<VisionObbDetection> detected = detector.Detect(frame);
                _lastDetectionMs =
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                _lastDetectorTiming = detector.LastTiming;
                _lastDetectionCount = detected.Count;
                _lastDetectorClassCount = detector.ClassCount;
                LastObbDetections = detected
                    .Take(VisionObbModelPolicy.MaxDetections)
                    .Select(detection => TranslateDetection(
                        detection,
                        sourceOffsetX,
                        sourceOffsetY))
                    .ToArray();
            }
            catch (Exception ex)
            {
                DisableDetectorAfterRuntimeFailure(detector, path, ex);
                detector = null;
            }
        }
        else
        {
            _lastDetectionMs = 0;
            _lastDetectionCount = 0;
            _lastDetectorClassCount = 1;
            _lastDetectorTiming = default;
        }
        return (LastObbDetections, detector != null);
    }

    internal static VisionObbDetection TranslateDetection(
        in VisionObbDetection detection,
        double sourceOffsetX,
        double sourceOffsetY) =>
        new(
            detection.CenterX + sourceOffsetX,
            detection.CenterY + sourceOffsetY,
            detection.Width,
            detection.Height,
            detection.AngleDegrees,
            detection.Score,
            detection.ClassId);

    internal string? DecodeDetectedRegions(
        Mat frame,
        IReadOnlyList<VisionObbDetection> detections,
        Func<string, bool>? isValid,
        CameraBarcodeGuideGeometry geometry = default,
        bool useGuideRegionFallback = false)
    {
        LastObbDetections = detections
            .Take(VisionObbModelPolicy.MaxDetections)
            .ToArray();
        return DecodeDetectedRegions(
            frame,
            isValid,
            geometry,
            useGuideRegionFallback);
    }

    private string? DecodeDetectedRegions(
        Mat frame,
        Func<string, bool>? isValid,
        CameraBarcodeGuideGeometry geometry,
        bool useGuideRegionFallback)
    {
        long decodeStarted = Stopwatch.GetTimestamp();
        var orientedCandidates = new List<DecodedObbBarcodeCandidate>();
        var diagnostics = new List<VisionObbCandidateDiagnostic>();
        var timingDiagnostics = new List<VisionObbTimingDiagnostic>();
        var fullFrame = new Rect(0, 0, frame.Width, frame.Height);
        int candidateIndex = 0;
        foreach (VisionObbDetection detection in SelectDecodeCandidates(frame))
        {
            int width = Math.Max(1, (int)Math.Round(detection.Width));
            int height = Math.Max(1, (int)Math.Round(detection.Height));
            bool decodeAllowed = CameraBarcodeDecodeSizePolicy.ShouldDecode(
                width,
                height,
                frame.Width,
                frame.Height,
                _standardDecoder.QrCodeEnabledForDecoding,
                ReadRecognitionPercent());
            if (!decodeAllowed)
            {
                diagnostics.Add(DescribeCandidate(
                    frame,
                    detection,
                    decodeAllowed: false,
                    decoded: false));
                timingDiagnostics.Add(CreateTimingDiagnostic(
                    frame,
                    detection,
                    candidateIndex,
                    patchMode: "threshold_blocked",
                    patchMs: 0,
                    decodeMs: 0,
                    decoded: false,
                    totalDecodeMs: Stopwatch.GetElapsedTime(decodeStarted).TotalMilliseconds,
                    stage: "candidate"));
                candidateIndex++;
                continue;
            }

            bool useDirectCrop = ShouldUseDirectCrop(detection);
            ObbPatchDecodeAttempt attempt = DecodeDetectionPatch(
                frame,
                detection,
                useDirectCrop,
                isValid);
            timingDiagnostics.Add(CreateTimingDiagnostic(
                frame,
                detection,
                candidateIndex,
                attempt.PatchMode,
                attempt.PatchMs,
                attempt.DecodeMs,
                attempt.Code != null,
                Stopwatch.GetElapsedTime(decodeStarted).TotalMilliseconds,
                stage: "candidate"));
            string? oriented = attempt.Code;
            if (string.IsNullOrWhiteSpace(oriented))
            {
                attempt = DecodeDetectionPatch(
                    frame,
                    detection,
                    !useDirectCrop,
                    isValid);
                timingDiagnostics.Add(CreateTimingDiagnostic(
                    frame,
                    detection,
                    candidateIndex,
                    attempt.PatchMode,
                    attempt.PatchMs,
                    attempt.DecodeMs,
                    attempt.Code != null,
                    Stopwatch.GetElapsedTime(decodeStarted).TotalMilliseconds,
                    stage: "candidate"));
                oriented = attempt.Code;
            }
            if (string.IsNullOrWhiteSpace(oriented))
            {
                diagnostics.Add(DescribeCandidate(
                    frame,
                    detection,
                    decodeAllowed: true,
                    decoded: false));
                candidateIndex++;
                continue;
            }
            diagnostics.Add(DescribeCandidate(
                frame,
                detection,
                decodeAllowed: true,
                decoded: true));
            orientedCandidates.Add(new DecodedObbBarcodeCandidate(oriented, detection));
            candidateIndex++;
            // 第一个候选成功即停，第二个只在第一个失败时才解码。
            break;
        }

        ObbBarcodeSelection selection = SelectCandidate(
            orientedCandidates,
            fullFrame);
        if (selection.Code != null)
        {
            LastSelectedObbDetection = selection.Detection;
            LogCandidateDiagnostics(
                diagnostics,
                timingDiagnostics);
            return selection.Code;
        }

        if (!useGuideRegionFallback)
        {
            LogCandidateDiagnostics(
                diagnostics,
                timingDiagnostics);
            return null;
        }

        // 检出过 Barcode 就不再回退普通 ZXing，避免同帧其他包裹的码被误读。
        if (HasBarcodeDetections())
        {
            LogCandidateDiagnostics(
                diagnostics,
                timingDiagnostics);
            return null;
        }

        long fallbackStarted = Stopwatch.GetTimestamp();
        string? decoded = _standardDecoder.DecodeGuideRegion(frame, isValid, geometry);
        timingDiagnostics.Add(CreateGuideTimingDiagnostic(
            frame,
            stage: "guide_fallback",
            Stopwatch.GetElapsedTime(fallbackStarted).TotalMilliseconds,
            decoded != null,
            Stopwatch.GetElapsedTime(decodeStarted).TotalMilliseconds));
        LastSelectedObbDetection = FindDetectionForDecodedGeometry();
        LogCandidateDiagnostics(
            diagnostics,
            timingDiagnostics);
        return decoded;
    }

    private IReadOnlyList<VisionObbDetection> SelectDecodeCandidates(Mat frame)
    {
        IReadOnlyList<VisionObbDetection> candidates =
            VisionObbCandidatePolicy.SelectBestDecodeCandidates(
                LastObbDetections,
                frame.Width,
                frame.Height,
                _standardDecoder.QrCodeEnabledForDecoding,
                HasBarcodeClassSupport(),
                maxCandidates: 2,
                recognitionPercent: ReadRecognitionPercent());
        return candidates;
    }

    private bool HasBarcodeClassSupport() =>
        _lastDetectorClassCount > 1
        || LastObbDetections.Any(detection =>
            VisionObbClassPolicy.IsBarcode(detection));

    private bool HasBarcodeDetections() =>
        HasBarcodeDetections(LastObbDetections);

    private static bool HasBarcodeDetections(
        IReadOnlyList<VisionObbDetection> detections) =>
        detections.Any(detection =>
            VisionObbClassPolicy.IsBarcode(detection));

    private void LogCandidateDiagnostics(
        IReadOnlyList<VisionObbCandidateDiagnostic> diagnostics,
        IReadOnlyList<VisionObbTimingDiagnostic> timingDiagnostics)
    {
        if (diagnostics.Count == 0 && timingDiagnostics.Count == 0)
            return;

        long nowMs = Environment.TickCount64;
        // 诊断日志是同步写盘，不能跟着框抖动每帧写；统一最多每 1.5 秒输出一次。
        if (nowMs - _lastObbDiagnosticsAtMs < ObbDiagnosticsMinIntervalMs)
            return;

        _lastObbDiagnosticsAtMs = nowMs;
        VisionObbDiagnosticLog.Append(diagnostics);
        VisionObbTimingDiagnosticLog.Append(timingDiagnostics);
    }

    private VisionObbCandidateDiagnostic DescribeCandidate(
        Mat frame,
        in VisionObbDetection detection,
        bool decodeAllowed,
        bool decoded)
    {
        int width = Math.Max(1, (int)Math.Round(detection.Width));
        int height = Math.Max(1, (int)Math.Round(detection.Height));
        double diagonal = CameraBarcodeDecodeSizePolicy.DiagonalPixels(width, height);
        double ratio = CameraBarcodeDecodeSizePolicy.FrameDiagonalRatio(
            width,
            height,
            frame.Width,
            frame.Height);
        double thresholdPercent =
            CameraBarcodeDecodeSizePolicy.ResolveFrameDiagonalRatio(
                ReadRecognitionPercent())
            * 100;
        return new VisionObbCandidateDiagnostic(
            frame.Width,
            frame.Height,
            CameraBarcodeDecodeSizePolicy.DiagonalPixels(frame.Width, frame.Height),
            detection.CenterX,
            detection.CenterY,
            detection.Width,
            detection.Height,
            detection.AngleDegrees,
            diagonal,
            ratio * 100,
            detection.Score,
            thresholdPercent,
            decodeAllowed,
            decoded);
    }

    private double ReadRecognitionPercent()
    {
        double value;
        try
        {
            value = _recognitionPercentProvider();
        }
        catch
        {
            value = CameraBarcodeDecodeSizePolicy.DefaultRecognitionPercent;
        }
        return double.IsFinite(value)
            ? Math.Clamp(
                value,
                CameraBarcodeDecodeSizePolicy.MinimumRecognitionPercent,
                CameraBarcodeDecodeSizePolicy.MaximumRecognitionPercent)
            : CameraBarcodeDecodeSizePolicy.DefaultRecognitionPercent;
    }

    private VisionObbTimingDiagnostic CreateTimingDiagnostic(
        Mat frame,
        in VisionObbDetection detection,
        int candidateIndex,
        string patchMode,
        double patchMs,
        double decodeMs,
        bool decoded,
        double totalDecodeMs,
        string stage) =>
        new(
            Stage: stage,
            FrameWidth: frame.Width,
            FrameHeight: frame.Height,
            DetectionMs: _lastDetectionMs,
            DetectionCount: _lastDetectionCount,
            DetectorTiming: _lastDetectorTiming,
            CandidateIndex: candidateIndex,
            CandidateWidth: detection.Width,
            CandidateHeight: detection.Height,
            CandidateAngleDegrees: detection.AngleDegrees,
            CandidateDiagonalPercent:
                CameraBarcodeDecodeSizePolicy.FrameDiagonalRatio(
                    Math.Max(1, (int)Math.Round(detection.Width)),
                    Math.Max(1, (int)Math.Round(detection.Height)),
                    frame.Width,
                    frame.Height) * 100,
            PatchMode: patchMode,
            PatchMs: patchMs,
            DecodeMs: decodeMs,
            ZxingOrientation: -1,
            ZxingMode: "",
            ZxingAttempts: 0,
            Decoded: decoded,
            TotalDecodeMs: totalDecodeMs);

    private VisionObbTimingDiagnostic CreateGuideTimingDiagnostic(
        Mat frame,
        string stage,
        double decodeMs,
        bool decoded,
        double totalDecodeMs) =>
        new(
            Stage: stage,
            FrameWidth: frame.Width,
            FrameHeight: frame.Height,
            DetectionMs: _lastDetectionMs,
            DetectionCount: _lastDetectionCount,
            DetectorTiming: _lastDetectorTiming,
            CandidateIndex: -1,
            CandidateWidth: frame.Width,
            CandidateHeight: frame.Height,
            CandidateAngleDegrees: 0,
            CandidateDiagonalPercent: 100,
            PatchMode: "guide_region",
            PatchMs: 0,
            DecodeMs: decodeMs,
            ZxingOrientation: -1,
            ZxingMode: "",
            ZxingAttempts: 0,
            Decoded: decoded,
            TotalDecodeMs: totalDecodeMs);

    private ObbPatchDecodeAttempt DecodeDetectionPatch(
        Mat frame,
        in VisionObbDetection detection,
        bool useDirectCrop,
        Func<string, bool>? isValid)
    {
        long patchStarted = Stopwatch.GetTimestamp();
        using Mat sourcePatch = useDirectCrop
            ? CreateDirectCropPatch(
                frame,
                detection,
                CurrentShortEdgeExpansionRatio)
            : CreateRotatedPatch(
                frame,
                detection,
                CurrentShortEdgeExpansionRatio);
        using Mat patch = AddQuietZone(sourcePatch, QuietZoneRatio);
        double patchMs = Stopwatch.GetElapsedTime(patchStarted).TotalMilliseconds;
        string patchMode = useDirectCrop ? "direct_crop" : "affine_rotate";
        if (patch.Empty())
            return new ObbPatchDecodeAttempt(null, patchMode, patchMs, 0);

        long decodeStarted = Stopwatch.GetTimestamp();
        if (!useDirectCrop)
        {
            return new ObbPatchDecodeAttempt(
                _standardDecoder.DecodeDetached(patch, isValid),
                patchMode,
                patchMs,
                Stopwatch.GetElapsedTime(decodeStarted).TotalMilliseconds);
        }

        string? decoded = _standardDecoder.DecodeDetachedFast(patch);
        if (!string.IsNullOrWhiteSpace(decoded)
            && (isValid == null || TryValidate(isValid, decoded)))
        {
            return new ObbPatchDecodeAttempt(
                decoded,
                patchMode,
                patchMs,
                Stopwatch.GetElapsedTime(decodeStarted).TotalMilliseconds);
        }

        // 小角度候选按轴对齐裁图后只跑一次快速解码；失败直接放弃当前帧，
        // 不再回退到 4 方向慢扫。OBB 已经把候选摆正，慢扫只会把实时档拖慢。
        return new ObbPatchDecodeAttempt(
            null,
            patchMode,
            patchMs,
            Stopwatch.GetElapsedTime(decodeStarted).TotalMilliseconds);
    }

    internal static Mat AddQuietZone(Mat image, double ratio)
    {
        if (image == null || image.IsDisposed || image.Empty())
            return new Mat();
        if (ratio <= 0 || !double.IsFinite(ratio))
            return image.Clone();

        int padding = Math.Max(
            1,
            (int)Math.Ceiling(Math.Max(image.Width, image.Height) * ratio));
        var padded = new Mat();
        if (image.Width >= image.Height)
        {
            Cv2.CopyMakeBorder(
                image,
                padded,
                0,
                0,
                padding,
                padding,
                BorderTypes.Constant,
                Scalar.White);
        }
        else
        {
            Cv2.CopyMakeBorder(
                image,
                padded,
                padding,
                padding,
                0,
                0,
                BorderTypes.Constant,
                Scalar.White);
        }
        return padded;
    }

    internal static ObbBarcodeSelection SelectCandidate(
        IReadOnlyList<DecodedObbBarcodeCandidate> candidates,
        Rect guide)
    {
        if (candidates.Count == 0)
            return new ObbBarcodeSelection(
                Code: null,
                Score: 0,
                CandidateCount: 0,
                Detection: null);

        double maxArea = candidates.Max(candidate =>
            Math.Max(1, candidate.Detection.Width * candidate.Detection.Height));
        var scored = candidates
            .Select(candidate => new
            {
                Candidate = candidate,
                GroupKey = JdBarcodePolicy.Waybill(candidate.Code),
                Score = CalculateScore(candidate.Detection, guide, maxArea)
            })
            .ToArray();
        var bestByOrder = scored
            .GroupBy(item => item.GroupKey)
            .Select(group => group
                .OrderByDescending(item => item.Score)
                .ThenByDescending(item => item.Candidate.Detection.Score)
                .First())
            .ToArray();
        var selected = bestByOrder
            .OrderByDescending(item => item.Score)
            .ThenByDescending(item => item.Candidate.Detection.Score)
            .First();
        return new ObbBarcodeSelection(
            JdBarcodePolicy.Normalize(selected.Candidate.Code),
            selected.Score,
            scored.Length,
            selected.Candidate.Detection);
    }

    private VisionObbDetection? FindDetectionForDecodedGeometry()
    {
        if (_standardDecoder.LastGeometry is not { } geometry
            || LastObbDetections.Count == 0)
        {
            return null;
        }

        double centerX = geometry.CenterX;
        double centerY = geometry.CenterY;
        return LastObbDetections
            .OrderBy(detection =>
                Math.Pow(detection.CenterX - centerX, 2)
                + Math.Pow(detection.CenterY - centerY, 2))
            .Cast<VisionObbDetection?>()
            .FirstOrDefault();
    }

    internal static double CalculateScore(
        in VisionObbDetection detection,
        Rect guide,
        double maxArea)
    {
        double area = Math.Max(1, detection.Width * detection.Height);
        double areaScore = Math.Clamp(area / Math.Max(1, maxArea), 0, 1);
        double confidenceRange = Math.Max(
            0.0001,
            1.0 - VisionObbModelPolicy.ScoreThreshold);
        double confidenceScore = Math.Clamp(
            (detection.Score - VisionObbModelPolicy.ScoreThreshold) / confidenceRange,
            0,
            1);
        double centerX = guide.X + guide.Width / 2.0;
        double centerY = guide.Y + guide.Height / 2.0;
        double radius = Math.Max(
            1,
            0.5 * Math.Sqrt(guide.Width * guide.Width + guide.Height * guide.Height));
        double distance = Math.Sqrt(
            Math.Pow(detection.CenterX - centerX, 2)
            + Math.Pow(detection.CenterY - centerY, 2));
        double centerScore = Math.Clamp(1.0 - distance / radius, 0, 1);
        return AreaWeight * areaScore
               + ConfidenceWeight * confidenceScore
               + CenterWeight * centerScore;
    }

    private IVisionObbDetector? ResolveDetector(bool enabled, string path)
    {
        if (_disposed || !enabled || string.IsNullOrWhiteSpace(path))
        {
            _detector?.Dispose();
            _detector = null;
            _loadedPath = null;
            _unavailableModelPath = null;
            _missingModelLogged = false;
            return null;
        }

        if (string.Equals(
                _unavailableModelPath,
                path,
                StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (_detector != null
            && string.Equals(_loadedPath, path, StringComparison.OrdinalIgnoreCase))
        {
            return _detector;
        }

        _detector?.Dispose();
        _detector = _detectorFactory.TryLoad(path, VisionObbHost.PreferDirectMl);
        _loadedPath = _detector == null ? null : path;
        _unavailableModelPath = _detector == null ? path : null;
        if (_detector == null && !_missingModelLogged)
        {
            _missingModelLogged = true;
            RuntimeLog.Warn("CameraVision", $"增强识别模型不可用：{path}");
        }
        return _detector;
    }

    private void DisableDetectorAfterRuntimeFailure(
        IVisionObbDetector detector,
        string path,
        Exception exception)
    {
        if (ReferenceEquals(_detector, detector))
        {
            _detector = null;
            _loadedPath = null;
        }
        detector.Dispose();
        _unavailableModelPath = path;
        if (_missingModelLogged)
            return;
        _missingModelLogged = true;
        RuntimeLog.Warn(
            "CameraVision",
            $"视觉检测失败，已停用当前模型：{exception.GetType().Name}: {exception.Message}");
    }

    private (bool Enabled, string Path) ReadSettings()
    {
        try
        {
            return _settingsProvider();
        }
        catch
        {
            return (false, "");
        }
    }

    private bool ReadDecodeBarcodes()
    {
        try
        {
            return _decodeBarcodesProvider();
        }
        catch
        {
            return false;
        }
    }

    private static bool TryValidate(Func<string, bool> validator, string code)
    {
        try
        {
            return validator(code);
        }
        catch
        {
            return false;
        }
    }

    internal static bool ShouldUseDirectCrop(in VisionObbDetection detection) =>
        double.IsFinite(detection.AngleDegrees)
        && GetRightAngleResidualDegrees(detection.AngleDegrees)
           <= DirectCropMaxResidualAngleDegrees;

    internal static double GetRightAngleResidualDegrees(double angleDegrees)
    {
        if (!double.IsFinite(angleDegrees))
            return double.PositiveInfinity;
        double normalized = Math.Abs(angleDegrees % 90.0);
        return Math.Min(normalized, 90.0 - normalized);
    }

    internal static Mat CreateAxisAlignedPatch(
        Mat frame,
        in VisionObbDetection detection) =>
        CreateAxisAlignedPatch(
            frame,
            detection,
            VisionObbModelPolicy.CropShortEdgeExpansionRatio);

    internal static Mat CreateAxisAlignedPatch(
        Mat frame,
        in VisionObbDetection detection,
        double shortEdgeExpansionRatio)
    {
        if (frame == null || frame.IsDisposed || frame.Empty())
            return new Mat();

        VisionObbDetection expanded = ExpandShortEdge(
            NormalizeLongEdge(detection),
            shortEdgeExpansionRatio);
        Point2f[] corners = VisionObbGeometry.ToCorners(expanded);
        double minX = corners.Min(point => point.X);
        double minY = corners.Min(point => point.Y);
        double maxX = corners.Max(point => point.X);
        double maxY = corners.Max(point => point.Y);
        if (!double.IsFinite(minX)
            || !double.IsFinite(minY)
            || !double.IsFinite(maxX)
            || !double.IsFinite(maxY))
        {
            return new Mat();
        }

        int padding = Math.Max(
            8,
            (int)Math.Round(
                Math.Min(expanded.Width, expanded.Height) * CropPaddingRatio));
        int left = Math.Clamp(
            (int)Math.Floor(minX - padding),
            0,
            Math.Max(0, frame.Width - 1));
        int top = Math.Clamp(
            (int)Math.Floor(minY - padding),
            0,
            Math.Max(0, frame.Height - 1));
        int right = Math.Clamp(
            (int)Math.Ceiling(maxX + padding),
            left + 1,
            frame.Width);
        int bottom = Math.Clamp(
            (int)Math.Ceiling(maxY + padding),
            top + 1,
            frame.Height);
        return new Mat(frame, new Rect(left, top, right - left, bottom - top));
    }

    internal static Mat CreateRotatedPatch(
        Mat frame,
        in VisionObbDetection detection) =>
        CreateRotatedPatch(
            frame,
            detection,
            VisionObbModelPolicy.CropShortEdgeExpansionRatio);

    internal static Mat CreateRotatedPatch(
        Mat frame,
        in VisionObbDetection detection,
        double shortEdgeExpansionRatio)
    {
        VisionObbDetection normalized = ExpandShortEdge(
            NormalizeLongEdge(detection),
            shortEdgeExpansionRatio);
        int paddedWidth = Math.Max(1, (int)Math.Round(normalized.Width));
        int paddedHeight = Math.Max(1, (int)Math.Round(normalized.Height));
        int padding = Math.Max(
            8,
            (int)Math.Round(Math.Min(paddedWidth, paddedHeight) * CropPaddingRatio));
        int outputWidth = Math.Clamp(paddedWidth + padding * 2, 8, 4096);
        int outputHeight = Math.Clamp(paddedHeight + padding * 2, 8, 4096);

        Point2f[] source = VisionObbGeometry.ToCorners(normalized)
            .Take(3)
            .ToArray();
        Point2f[] destination =
        [
            new(padding, padding),
            new(padding + paddedWidth, padding),
            new(padding + paddedWidth, padding + paddedHeight)
        ];

        using Mat transform = Cv2.GetAffineTransform(source, destination);
        var patch = new Mat();
        Cv2.WarpAffine(
            frame,
            patch,
            transform,
            new Size(outputWidth, outputHeight),
            InterpolationFlags.Linear,
            BorderTypes.Constant,
            Scalar.White);
        return patch;
    }

    internal static bool ShouldRotateDirectCrop(double angleDegrees)
    {
        if (!double.IsFinite(angleDegrees))
            return false;
        double normalized = ((angleDegrees % 360) + 360) % 360;
        return (normalized >= 45 && normalized < 135)
               || (normalized >= 225 && normalized < 315);
    }

    internal static Mat CreateDirectCropPatch(
        Mat frame,
        in VisionObbDetection detection) =>
        CreateDirectCropPatch(
            frame,
            detection,
            VisionObbModelPolicy.CropShortEdgeExpansionRatio);

    internal static Mat CreateDirectCropPatch(
        Mat frame,
        in VisionObbDetection detection,
        double shortEdgeExpansionRatio)
    {
        VisionObbDetection normalized = NormalizeLongEdge(detection);
        Mat axisAligned = CreateAxisAlignedPatch(
            frame,
            normalized,
            shortEdgeExpansionRatio);
        if (!ShouldRotateDirectCrop(normalized.AngleDegrees))
            return axisAligned;

        var rotated = new Mat();
        Cv2.Rotate(axisAligned, rotated, RotateFlags.Rotate90Clockwise);
        axisAligned.Dispose();
        return rotated;
    }

    private static VisionObbDetection NormalizeLongEdge(
        in VisionObbDetection detection)
    {
        if (detection.Width >= detection.Height)
            return detection;
        return detection with
        {
            Width = detection.Height,
            Height = detection.Width,
            AngleDegrees = detection.AngleDegrees + 90
        };
    }

    internal static VisionObbDetection ExpandShortEdge(
        in VisionObbDetection detection,
        double expansionRatio =
            VisionObbModelPolicy.CropShortEdgeExpansionRatio)
    {
        if (!double.IsFinite(detection.Width)
            || !double.IsFinite(detection.Height)
            || detection.Width <= 0
            || detection.Height <= 0)
        {
            return detection;
        }

        return detection.Width >= detection.Height
            ? detection with
            {
                Height = detection.Height * (1 + expansionRatio)
            }
            : detection with
            {
                Width = detection.Width * (1 + expansionRatio)
            };
    }

    private double CurrentShortEdgeExpansionRatio =>
        _detector?.CropShortEdgeExpansionRatio
        ?? VisionObbModelPolicy.CropShortEdgeExpansionRatio;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _detector?.Dispose();
        _detector = null;
        _standardDecoder.Dispose();
    }
}

internal readonly record struct ObbBarcodeSelection(
    string? Code,
    double Score,
    int CandidateCount,
    VisionObbDetection? Detection);
