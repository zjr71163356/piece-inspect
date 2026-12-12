using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenCvSharp;

namespace MotionVision;

public enum InspectionEngineKind
{
    FourHoleOpenCv = 0,
    PcbOpenCvTemplateDiff = 1,
    PcbOnnxYolo = 2
}

public record PixelPoint(double X, double Y);
public record BoundingBox(double X, double Y, double Width, double Height);
public record GrayFrame(int Width, int Height, byte[] Pixels, Pose CapturePose, string Source, DateTime CapturedAt,
    PixelPoint[]? ExpectedHoles = null, double Scale = Vision.PixelsPerMillimeter,
    double PositionToleranceMm = DetectionRecipe.DefaultToleranceMm, double? ExposureUs = null,
    string TriggerKind = "软触发", long? TriggerSequence = null, double? TriggerLatencyMs = null,
    byte[]? BgrPixels = null, byte[]? TemplateBgrPixels = null,
    InspectionEngineKind Engine = InspectionEngineKind.FourHoleOpenCv,
    string? SampleLabel = null);
public record Hole(double X, double Y, int Area);
public record Defect(string Kind, PixelPoint Pixel, BoundingBox? Box = null, double? Confidence = null);
public record Inspection(bool Passed, string Detail, IReadOnlyList<Hole> Holes, IReadOnlyList<Defect> Defects);

public static class Vision
{
    public static readonly PixelPoint[] ReferenceHoles = [new(110, 85), new(310, 85), new(310, 235), new(110, 235)];
    public const double PixelsPerMillimeter = 4;
    private const int DarkThreshold = 100;
    public const string BackendName = "OpenCV";
    public static IReadOnlyList<Pose> RecipePoints { get; } = Array.AsReadOnly<Pose>(
        [new(58,48,25), new(142,48,25), new(142,102,25), new(58,102,25)]);

    public static GrayFrame CaptureWorkpiece(Pose pose, int defect, int? pointIndex = null, int defectHoleIndex = 2)
    {
        const int width = 420, height = 320;
        const double holeRadius = 4.25;
        double scale = PixelsPerMillimeter * 250 / (275-pose.Z);
        double centerX = pose.X-100, centerY = 75-pose.Y;
        var pixels = new byte[width*height];
        var holes = RecipePoints.Select(p => new PixelPoint(p.X-100,75-p.Y)).ToArray();
        var projectedHoles = holes.Select(hole => new PixelPoint(
            width/2.0+(hole.X-centerX)*scale, height/2.0-(hole.Y-centerY)*scale)).ToArray();
        double radiusPixels = holeRadius * scale;
        PixelPoint[] references = pointIndex is int index
            ? [projectedHoles[index]]
            : projectedHoles.Where(hole => hole.X-radiusPixels > 0 && hole.X+radiusPixels < width-1
                && hole.Y-radiusPixels > 0 && hole.Y+radiusPixels < height-1).ToArray();
        int targetHole = Math.Clamp(defectHoleIndex, 0, holes.Length - 1);
        if (defect == 2) holes[targetHole] = holes[targetHole] with { X = holes[targetHole].X + 3.5 };
        for (int y = 0; y < height; y++)
        {
            double surfaceY = centerY-(y-height/2.0)/scale;
            for (int x = 0; x < width; x++)
            {
                double surfaceX = centerX+(x-width/2.0)/scale;
                if (Math.Abs(surfaceX) > 70 || Math.Abs(surfaceY) > 50) continue;
                pixels[y*width+x] = 218;
                for (int i = 0; i < holes.Length; i++)
                {
                    if (i == targetHole && defect == 1) continue;
                    double dx = surfaceX-holes[i].X, dy = surfaceY-holes[i].Y;
                    if (dx*dx+dy*dy <= holeRadius*holeRadius) { pixels[y*width+x] = 35; break; }
                }
            }
        }
        string source = pointIndex is int point ? $"模拟工件相机 / P{point+1}" : "模拟工件相机 / 手动";
        return new(width,height,pixels,pose,source,DateTime.Now,references,scale);
    }

    public static GrayFrame Load(string path, Pose pose)
    {
        using var stream = File.OpenRead(path);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var source = decoder.Frames[0];
        if ((long)source.PixelWidth * source.PixelHeight > 8_000_000) throw new InvalidDataException("请选择不超过 800 万像素的图片。");
        var gray = new FormatConvertedBitmap(source, PixelFormats.Gray8, null, 0);
        byte[] pixels = new byte[gray.PixelWidth * gray.PixelHeight];
        gray.CopyPixels(pixels, gray.PixelWidth, 0);

        byte[]? bgrPixels = null;
        if (source.Format != PixelFormats.Gray8 && source.Format != PixelFormats.Gray16 && source.Format != PixelFormats.BlackWhite)
        {
            var bgr = new FormatConvertedBitmap(source, PixelFormats.Bgr24, null, 0);
            bgrPixels = new byte[bgr.PixelWidth * bgr.PixelHeight * 3];
            bgr.CopyPixels(bgrPixels, bgr.PixelWidth * 3, 0);
        }
        return new(gray.PixelWidth, gray.PixelHeight, pixels, pose, Path.GetFileName(path), DateTime.Now, BgrPixels: bgrPixels);
    }

    public static BitmapSource Bitmap(GrayFrame frame)
    {
        BitmapSource bitmap = frame.BgrPixels is { Length: > 0 } bgr && bgr.Length == frame.Width * frame.Height * 3
            ? BitmapSource.Create(frame.Width, frame.Height, 96, 96, PixelFormats.Bgr24, null, bgr, frame.Width * 3)
            : BitmapSource.Create(frame.Width, frame.Height, 96, 96, PixelFormats.Gray8, null, frame.Pixels, frame.Width);
        bitmap.Freeze();
        return bitmap;
    }

    public static byte[] EncodePng(GrayFrame frame)
    {
        if (frame.BgrPixels is { Length: > 0 } bgr && bgr.Length == frame.Width * frame.Height * 3)
        {
            using var color = new Mat(frame.Height, frame.Width, MatType.CV_8UC3);
            Marshal.Copy(bgr, 0, color.Data, bgr.Length);
            if (!Cv2.ImEncode(".png", color, out byte[] colorEncoded))
                throw new IOException("OpenCV 彩色 PNG 编码失败。");
            return colorEncoded;
        }
        using var gray = new Mat(frame.Height, frame.Width, MatType.CV_8UC1);
        Marshal.Copy(frame.Pixels, 0, gray.Data, frame.Pixels.Length);
        if (!Cv2.ImEncode(".png", gray, out byte[] encoded))
            throw new IOException("OpenCV PNG 编码失败。");
        return encoded;
    }

    public static Inspection Inspect(GrayFrame frame) => InspectionEngineRegistry.Inspect(frame);

    internal static Inspection InspectFourHole(GrayFrame frame)
    {
        int width = frame.Width, height = frame.Height;
        if (width < 10 || height < 10 || frame.Pixels.Length != width*height) throw new InvalidDataException("无效图像。");
        double scaleX = width/420.0, scaleY = height/320.0;
        double physicalScale = frame.Scale/PixelsPerMillimeter;
        double areaScale = scaleX*scaleY*physicalScale*physicalScale;
        var holes = FindHoles(frame, scaleX, scaleY, areaScale);
        return Judge(frame,holes,scaleX,scaleY,physicalScale);
    }

    private static List<Hole> FindHoles(GrayFrame frame, double scaleX, double scaleY, double areaScale)
    {
        using var gray = new Mat(frame.Height, frame.Width, MatType.CV_8UC1);
        Marshal.Copy(frame.Pixels, 0, gray.Data, frame.Pixels.Length);
        using var mask = new Mat();
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();

        Cv2.Threshold(gray, mask, DarkThreshold - 1, 255, ThresholdTypes.BinaryInv);
        int labelCount = Cv2.ConnectedComponentsWithStats(
            mask, labels, stats, centroids, PixelConnectivity.Connectivity4, MatType.CV_32S);

        var holes = new List<Hole>();
        // Label zero is the background of the thresholded image.
        for (int label = 1; label < labelCount; label++)
        {
            int area = stats.At<int>(label, (int)ConnectedComponentsTypes.Area);
            int left = stats.At<int>(label, (int)ConnectedComponentsTypes.Left);
            int top = stats.At<int>(label, (int)ConnectedComponentsTypes.Top);
            int width = stats.At<int>(label, (int)ConnectedComponentsTypes.Width);
            int height = stats.At<int>(label, (int)ConnectedComponentsTypes.Height);
            double aspect = width * scaleY / (height * scaleX);
            if (area >= 250*areaScale && area <= 1800*areaScale && aspect > 0.7 && aspect < 1.4
                && left > 0 && top > 0 && left+width < frame.Width && top+height < frame.Height)
                holes.Add(new(centroids.At<double>(label, 0), centroids.At<double>(label, 1), area));
        }
        return holes;
    }

    private static Inspection Judge(GrayFrame frame, List<Hole> holes, double scaleX, double scaleY, double physicalScale)
    {
        var unmatched = holes.ToList();
        int missing = 0, shifted = 0;
        PixelPoint[] references = frame.ExpectedHoles ?? ReferenceHoles;
        var defects = new List<Defect>();
        foreach (var reference in references)
        {
            var nearest = unmatched.OrderBy(h => Distance(h,reference)).FirstOrDefault();
            if (nearest is null || Distance(nearest,reference) > 40*physicalScale)
            {
                missing++;
                defects.Add(new("缺孔",new(reference.X*scaleX,reference.Y*scaleY)));
                continue;
            }
            unmatched.Remove(nearest);
            if (Distance(nearest,reference) > frame.PositionToleranceMm*PixelsPerMillimeter*physicalScale)
            {
                shifted++;
                defects.Add(new("孔位偏移",new(nearest.X,nearest.Y)));
            }
        }
        defects.AddRange(unmatched.Select(hole => new Defect("多余孔",new(hole.X,hole.Y))));
        return new(defects.Count == 0, $"孔 {holes.Count}/{references.Length} · 缺孔 {missing} · 偏移 {shifted} · 多余 {unmatched.Count}", holes,defects);

        double Distance(Hole hole, PixelPoint reference) => Math.Sqrt(Math.Pow(hole.X/scaleX-reference.X,2)+Math.Pow(hole.Y/scaleY-reference.Y,2));
    }

    public static PixelPoint ToWorkpiece(GrayFrame frame, PixelPoint pixel) => new(
        frame.CapturePose.X-100 + (pixel.X-frame.Width/2.0)/(frame.Scale*frame.Width/420),
        75-frame.CapturePose.Y - (pixel.Y-frame.Height/2.0)/(frame.Scale*frame.Height/320));
}
