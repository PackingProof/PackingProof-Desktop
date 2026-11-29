using ExpressPackingMonitoring.Config;
using ExpressPackingMonitoring.Services;
using ExpressPackingMonitoring.UI;
using System.Globalization;
using Xunit;

namespace ExpressPackingMonitoring.Tests;

public sealed class CameraBarcodeDecodeSizePolicyTests
{
    [Theory]
    [InlineData(240, 64, true)]
    [InlineData(64, 240, true)]
    [InlineData(239, 80, true)]
    [InlineData(300, 63, true)]
    [InlineData(0, 100, false)]
    public void OneDimensionalModeUsesDiagonalPixelSpan(
        int width,
        int height,
        bool expected)
    {
        Assert.Equal(
            expected,
            CameraBarcodeDecodeSizePolicy.ShouldDecode(
                width,
                height,
                qrCodeEnabled: false));
    }

    [Theory]
    [InlineData(120, 80, true)]
    [InlineData(80, 120, true)]
    [InlineData(119, 80, true)]
    [InlineData(120, 79, true)]
    [InlineData(64, 64, false)]
    [InlineData(240, 64, true)]
    public void QrCodeModeUsesDiagonalPixelSpan(
        int width,
        int height,
        bool expected)
    {
        Assert.Equal(
            expected,
            CameraBarcodeDecodeSizePolicy.ShouldDecode(
                width,
                height,
                qrCodeEnabled: true));
    }

    [Theory]
    [InlineData(300, 63, true)]
    [InlineData(64, 240, true)]
    [InlineData(70, 20, false)]
    public void ThinButLongCropIsNotRejectedByShortEdge(
        int width,
        int height,
        bool expected)
    {
        Assert.Equal(
            expected,
            CameraBarcodeDecodeSizePolicy.ShouldDecode(
                width,
                height,
                qrCodeEnabled: false));
    }

    [Theory]
    [InlineData(188, 20, 1920, 1080, false, true)]
    [InlineData(186, 20, 1920, 1080, false, false)]
    [InlineData(125, 20, 1280, 720, false, true)]
    [InlineData(123, 20, 1280, 720, false, false)]
    [InlineData(375, 20, 3840, 2160, false, true)]
    [InlineData(373, 20, 3840, 2160, false, false)]
    [InlineData(188, 20, 1920, 1080, true, true)]
    [InlineData(60, 10, 320, 180, false, false)]
    [InlineData(60, 10, 320, 180, true, false)]
    public void ProductionPolicyAlsoChecksFrameDiagonalPercentage(
        int width,
        int height,
        int frameWidth,
        int frameHeight,
        bool qrCodeEnabled,
        bool expected)
    {
        Assert.Equal(
            expected,
            CameraBarcodeDecodeSizePolicy.ShouldDecode(
                width,
                height,
                frameWidth,
                frameHeight,
                qrCodeEnabled));
    }

    [Fact]
    public void FrameDiagonalRatioUsesTheWholeFrame()
    {
        double ratio = CameraBarcodeDecodeSizePolicy.FrameDiagonalRatio(
            192,
            108,
            1920,
            1080);

        Assert.Equal(0.1, ratio, 6);
    }

    [Fact]
    public void BarcodeRatioResolvesToEightPointFivePercent()
    {
        Assert.Equal(
            0.085,
            CameraBarcodeDecodeSizePolicy.OneDimensionalMinFrameDiagonalRatio,
            6);
        Assert.Equal(
            187.2471,
            CameraBarcodeDecodeSizePolicy.Reference1080pDiagonalPixels
                * CameraBarcodeDecodeSizePolicy.OneDimensionalMinFrameDiagonalRatio,
            3);
    }

    [Fact]
    public void RecognitionPercentKeepsEightAndHalfPercentAtDefault()
    {
        Assert.Equal(
            CameraBarcodeDecodeSizePolicy.BarcodeMinFrameDiagonalRatio,
            CameraBarcodeDecodeSizePolicy.ResolveFrameDiagonalRatio(
                CameraBarcodeDecodeSizePolicy.DefaultRecognitionPercent),
            6);
    }

    [Fact]
    public void RecognitionPercentMapsDirectlyToFrameDiagonalRatio()
    {
        double near = CameraBarcodeDecodeSizePolicy.ResolveFrameDiagonalRatio(13);
        double standard = CameraBarcodeDecodeSizePolicy.ResolveFrameDiagonalRatio(8.5);
        double far = CameraBarcodeDecodeSizePolicy.ResolveFrameDiagonalRatio(4);

        Assert.True(near > standard);
        Assert.True(far < standard);
        Assert.Equal(0.04, far, 6);
        Assert.Equal(0.13, near, 6);
        Assert.Equal(0.085, standard, 6);
    }

    [Fact]
    public void FartherSettingAcceptsAHighResolutionCodeThatStandardRejects()
    {
        const int width = 180;
        const int height = 20;
        const int frameWidth = 2560;
        const int frameHeight = 1440;

        Assert.False(CameraBarcodeDecodeSizePolicy.ShouldDecode(
            width,
            height,
            frameWidth,
            frameHeight,
            qrCodeEnabled: false,
            recognitionPercent: 8.5));
        Assert.True(CameraBarcodeDecodeSizePolicy.ShouldDecode(
            width,
            height,
            frameWidth,
            frameHeight,
            qrCodeEnabled: false,
            recognitionPercent: 4));
    }

    [Fact]
    public void AbsoluteDecodeFloorAlwaysWinsOverPercentSlider()
    {
        Assert.False(CameraBarcodeDecodeSizePolicy.ShouldDecode(
            60,
            10,
            3840,
            2160,
            qrCodeEnabled: false,
            recognitionPercent: 4));
        Assert.False(CameraBarcodeDecodeSizePolicy.ShouldDecode(
            64,
            64,
            3840,
            2160,
            qrCodeEnabled: true,
            recognitionPercent: 4));
    }

    [Fact]
    public void RecognitionPercentDefaultsToStandardAndClampsToSliderRange()
    {
        Assert.Equal(8.5, new AppConfig().CameraBarcodeRecognitionPercent);

        var tooHigh = new AppConfig { CameraBarcodeRecognitionPercent = 500 };
        AppConfig.NormalizeAfterLoad(tooHigh);
        Assert.Equal(13, tooHigh.CameraBarcodeRecognitionPercent);

        var tooLow = new AppConfig { CameraBarcodeRecognitionPercent = -20 };
        AppConfig.NormalizeAfterLoad(tooLow);
        Assert.Equal(4, tooLow.CameraBarcodeRecognitionPercent);
    }

    [Fact]
    public void RecognitionDistanceSliderMapsPercentWithoutReversingTheTrack()
    {
        var converter = new CameraRecognitionDistanceConverter();

        Assert.Equal(
            4,
            (double)converter.Convert(
                13d,
                typeof(double),
                null!,
                CultureInfo.InvariantCulture),
            6);
        Assert.Equal(
            8.5,
            (double)converter.Convert(
                8.5d,
                typeof(double),
                null!,
                CultureInfo.InvariantCulture),
            6);
        Assert.Equal(
            13,
            (double)converter.ConvertBack(
                4d,
                typeof(double),
                null!,
                CultureInfo.InvariantCulture),
            6);
        Assert.Equal(
            4,
            (double)converter.ConvertBack(
                13d,
                typeof(double),
                null!,
                CultureInfo.InvariantCulture),
            6);
    }

    [Fact]
    public void RecognitionDistanceLabelDoesNotExposeInternalPercent()
    {
        CultureInfo original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-Hans");
            var converter = new CameraRecognitionDistanceLabelConverter();

            Assert.Equal(
                "近距离",
                converter.Convert(4d, typeof(string), null!, CultureInfo.CurrentCulture));
            Assert.Equal(
                "标准",
                converter.Convert(8.5d, typeof(string), null!, CultureInfo.CurrentCulture));
            Assert.Equal(
                "远距离",
                converter.Convert(13d, typeof(string), null!, CultureInfo.CurrentCulture));
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }
}
