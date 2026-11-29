namespace ExpressPackingMonitoring.Services;

/// <summary>
/// 按旋转框的实际像素跨度判断是否值得进入 ZXing。
/// 条码候选即使短边偏小，对角线仍可能保留足够的条码像素。
/// </summary>
internal static class CameraBarcodeDecodeSizePolicy
{
    internal const double OneDimensionalMinDiagonal = 90;
    internal const double QrCodeMinDiagonal = 113;
    internal const double Reference1080pDiagonalPixels = 2202.9071700822983;
    internal const double BarcodeMinFrameDiagonalRatio = 0.085;
    internal const double DefaultRecognitionPercent = 8.5;
    internal const double MinimumRecognitionPercent = 4;
    internal const double MaximumRecognitionPercent = 13;
    internal const double OneDimensionalMinFrameDiagonalRatio =
        BarcodeMinFrameDiagonalRatio;
    internal const double QrCodeMinFrameDiagonalRatio =
        BarcodeMinFrameDiagonalRatio;

    internal static bool ShouldDecode(int width, int height, bool qrCodeEnabled)
    {
        if (width <= 0 || height <= 0)
            return false;

        double diagonal = DiagonalPixels(width, height);
        return qrCodeEnabled
            ? diagonal >= QrCodeMinDiagonal
            : diagonal >= OneDimensionalMinDiagonal;
    }

    internal static bool ShouldDecode(
        int width,
        int height,
        int frameWidth,
        int frameHeight,
        bool qrCodeEnabled,
        double recognitionPercent = DefaultRecognitionPercent)
    {
        if (width <= 0 || height <= 0 || frameWidth <= 0 || frameHeight <= 0)
            return false;

        return DiagonalPixels(width, height) >= ResolveRequiredDiagonalPixels(
            frameWidth,
            frameHeight,
            qrCodeEnabled,
            recognitionPercent);
    }

    internal static double ResolveFrameDiagonalRatio(double recognitionPercent)
    {
        double normalized = Math.Clamp(
            double.IsFinite(recognitionPercent)
                ? recognitionPercent
                : DefaultRecognitionPercent,
            MinimumRecognitionPercent,
            MaximumRecognitionPercent);
        return normalized / 100;
    }

    internal static double FrameDiagonalRatio(
        int width,
        int height,
        int frameWidth,
        int frameHeight)
    {
        double frameDiagonal = DiagonalPixels(frameWidth, frameHeight);
        return frameDiagonal <= 0
            ? 0
            : DiagonalPixels(width, height) / frameDiagonal;
    }

    internal static double ResolveRequiredDiagonalPixels(
        int frameWidth,
        int frameHeight,
        bool qrCodeEnabled,
        double recognitionPercent = DefaultRecognitionPercent)
    {
        double absoluteMinimum = qrCodeEnabled
            ? QrCodeMinDiagonal
            : OneDimensionalMinDiagonal;
        double ratioThresholdPixels =
            DiagonalPixels(frameWidth, frameHeight)
            * ResolveFrameDiagonalRatio(recognitionPercent);
        return Math.Max(absoluteMinimum, ratioThresholdPixels);
    }

    internal static double DiagonalPixels(int width, int height)
    {
        if (width <= 0 || height <= 0)
            return 0;
        return Math.Sqrt(((double)width * width) + ((double)height * height));
    }

}
