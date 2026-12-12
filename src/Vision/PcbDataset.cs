using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using OpenCvSharp;

namespace MotionVision;

public sealed record PcbSample(
    string Key,
    string DisplayName,
    string DefectCategory,
    string ImagePath,
    string TemplatePath,
    bool IsDefective);

public static class PcbDataset
{
    public const int FrameWidth = 840;
    public const int FrameHeight = 640;
    public const double BoardHalfWidthMm = 70.0;
    public const double BoardHalfHeightMm = 50.0;

    private static readonly ConcurrentDictionary<string, Mat> ImageCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lazy<IReadOnlyList<PcbSample>> BundledSamples = new(LoadBundledSamples);

    public static IReadOnlyList<PcbSample> Samples => BundledSamples.Value;
    public static bool IsAvailable => Samples.Count > 0;

    public static string? ResolveDatasetDirectory()
    {
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "Assets", "Datasets", "pcb"),
            Path.Combine(Environment.CurrentDirectory, "assets", "datasets", "pcb"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "assets", "datasets", "pcb"))
        ];
        return candidates.FirstOrDefault(dir => Directory.Exists(dir) && File.Exists(Path.Combine(dir, "01_template.jpg")));
    }

    private static IReadOnlyList<PcbSample> LoadBundledSamples()
    {
        string? dir = ResolveDatasetDirectory();
        if (dir is null) return [];

        string template = Path.Combine(dir, "01_template.jpg");
        (string File, string Key, string Name, string Category, bool Defective)[] manifest =
        [
            ("01_template.jpg", "normal", "正常 PCB（无缺陷模板）", "正常", false),
            ("01_missing_hole_01.jpg", "missing_hole", "PCB · 缺孔 (Missing Hole)", "缺孔", true),
            ("01_mouse_bite_01.jpg", "mouse_bite", "PCB · 鼠咬 (Mouse Bite)", "鼠咬", true),
            ("01_open_circuit_01.jpg", "open_circuit", "PCB · 开路 (Open Circuit)", "开路", true),
            ("01_short_01.jpg", "short", "PCB · 短路 (Short)", "短路", true),
            ("01_spur_01.jpg", "spur", "PCB · 毛刺 (Spur)", "毛刺", true),
            ("01_spurious_copper_01.jpg", "spurious_copper", "PCB · 余铜 (Spurious Copper)", "余铜", true)
        ];

        var list = new List<PcbSample>();
        foreach (var item in manifest)
        {
            string path = Path.Combine(dir, item.File);
            if (File.Exists(path))
                list.Add(new PcbSample(item.Key, item.Name, item.Category, path, template, item.Defective));
        }
        return list;
    }

    public static PcbSample? FindByKey(string key) =>
        Samples.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase));

    public static BitmapImage? LoadBoardPreviewTexture(PcbSample? sample = null)
    {
        var chosen = sample ?? Samples.FirstOrDefault();
        if (chosen is null || !File.Exists(chosen.ImagePath)) return null;
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.DecodePixelWidth = 900;
        bmp.UriSource = new Uri(chosen.ImagePath, UriKind.Absolute);
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    public static GrayFrame CapturePcbRoi(
        PcbSample sample,
        Pose pose,
        InspectionEngineKind engine,
        int? pointIndex = null,
        double exposureUs = DetectionRecipe.DefaultExposureUs,
        double toleranceMm = DetectionRecipe.DefaultToleranceMm)
    {
        var boardMat = GetCachedBgr(sample.ImagePath);
        var templateMat = GetCachedBgr(sample.TemplatePath);

        // Normalized scale matches Vision.ToWorkpiece(frame, pixel) with 840x640 (2x base 420x320 => 8.0 px/mm at Z=25).
        double normalizedScale = Vision.PixelsPerMillimeter * 250.0 / (275.0 - pose.Z);
        double effectivePxPerMm = normalizedScale * (FrameWidth / 420.0);
        double centerX = pose.X - 100.0;
        double centerY = 75.0 - pose.Y;

        double exposureGain = Math.Clamp(exposureUs / DetectionRecipe.DefaultExposureUs, 0.45, 1.8);
        using var testCanvas = RenderBoardToCanvas(boardMat, centerX, centerY, effectivePxPerMm, exposureGain);
        using var templateCanvas = RenderBoardToCanvas(templateMat, centerX, centerY, effectivePxPerMm, exposureGain);
        using var grayMat = new Mat();
        Cv2.CvtColor(testCanvas, grayMat, ColorConversionCodes.BGR2GRAY);

        byte[] grayPixels = new byte[FrameWidth * FrameHeight];
        byte[] bgrPixels = new byte[FrameWidth * FrameHeight * 3];
        byte[] templateBgrPixels = new byte[FrameWidth * FrameHeight * 3];
        Marshal.Copy(grayMat.Data, grayPixels, 0, grayPixels.Length);
        Marshal.Copy(testCanvas.Data, bgrPixels, 0, bgrPixels.Length);
        Marshal.Copy(templateCanvas.Data, templateBgrPixels, 0, templateBgrPixels.Length);

        string pointTag = pointIndex is int pt ? $"P{pt + 1}" : "手动";
        string source = $"PCB 工业相机（PKU-Market-PCB）/ {pointTag}";
        return new GrayFrame(
            FrameWidth,
            FrameHeight,
            grayPixels,
            pose,
            source,
            DateTime.Now,
            ExpectedHoles: null,
            Scale: normalizedScale,
            PositionToleranceMm: toleranceMm,
            ExposureUs: exposureUs,
            BgrPixels: bgrPixels,
            TemplateBgrPixels: templateBgrPixels,
            Engine: engine,
            SampleLabel: sample.DisplayName);
    }

    private static Mat RenderBoardToCanvas(Mat boardBgr, double centerX, double centerY, double pxPerMm, double gain)
    {
        var canvas = new Mat(FrameHeight, FrameWidth, MatType.CV_8UC3, new Scalar(20, 23, 28));
        double halfFovX = FrameWidth / (2.0 * pxPerMm);
        double halfFovY = FrameHeight / (2.0 * pxPerMm);

        double visMinX = Math.Max(-BoardHalfWidthMm, centerX - halfFovX);
        double visMaxX = Math.Min(BoardHalfWidthMm, centerX + halfFovX);
        double visMinY = Math.Max(-BoardHalfHeightMm, centerY - halfFovY);
        double visMaxY = Math.Min(BoardHalfHeightMm, centerY + halfFovY);
        if (visMaxX <= visMinX + 0.5 || visMaxY <= visMinY + 0.5)
            return canvas;

        // Map physical board coordinates [-70..+70] x [-50..+50] (Y up) to image pixels (Y down)
        double srcX1 = (visMinX + BoardHalfWidthMm) / (2.0 * BoardHalfWidthMm) * boardBgr.Width;
        double srcX2 = (visMaxX + BoardHalfWidthMm) / (2.0 * BoardHalfWidthMm) * boardBgr.Width;
        double srcY1 = (BoardHalfHeightMm - visMaxY) / (2.0 * BoardHalfHeightMm) * boardBgr.Height;
        double srcY2 = (BoardHalfHeightMm - visMinY) / (2.0 * BoardHalfHeightMm) * boardBgr.Height;

        int sx = Math.Clamp((int)Math.Floor(srcX1), 0, boardBgr.Width - 2);
        int sy = Math.Clamp((int)Math.Floor(srcY1), 0, boardBgr.Height - 2);
        int sw = Math.Clamp((int)Math.Ceiling(srcX2) - sx, 1, boardBgr.Width - sx);
        int sh = Math.Clamp((int)Math.Ceiling(srcY2) - sy, 1, boardBgr.Height - sy);

        double dstX1 = FrameWidth / 2.0 + (visMinX - centerX) * pxPerMm;
        double dstX2 = FrameWidth / 2.0 + (visMaxX - centerX) * pxPerMm;
        double dstY1 = FrameHeight / 2.0 - (visMaxY - centerY) * pxPerMm;
        double dstY2 = FrameHeight / 2.0 - (visMinY - centerY) * pxPerMm;

        int dx = Math.Clamp((int)Math.Round(dstX1), 0, FrameWidth - 1);
        int dy = Math.Clamp((int)Math.Round(dstY1), 0, FrameHeight - 1);
        int dw = Math.Clamp((int)Math.Round(dstX2) - dx, 1, FrameWidth - dx);
        int dh = Math.Clamp((int)Math.Round(dstY2) - dy, 1, FrameHeight - dy);

        using var crop = new Mat(boardBgr, new Rect(sx, sy, sw, sh));
        using var resized = new Mat();
        Cv2.Resize(crop, resized, new Size(dw, dh), 0, 0, InterpolationFlags.Area);
        if (Math.Abs(gain - 1.0) > 0.02)
            resized.ConvertTo(resized, MatType.CV_8UC3, gain, 0);

        resized.CopyTo(canvas[new Rect(dx, dy, dw, dh)]);
        return canvas;
    }

    private static Mat GetCachedBgr(string path) => ImageCache.GetOrAdd(path, p =>
    {
        var mat = Cv2.ImRead(p, ImreadModes.Color);
        if (mat.Empty()) throw new IOException($"无法读取 PCB 图像：{p}");
        return mat;
    });
}
