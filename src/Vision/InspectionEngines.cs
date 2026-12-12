using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace MotionVision;

public interface IInspectionEngine
{
    InspectionEngineKind Kind { get; }
    string DisplayName { get; }
    Inspection Inspect(GrayFrame frame);
}

public sealed class FourHoleOpenCvEngine : IInspectionEngine
{
    public InspectionEngineKind Kind => InspectionEngineKind.FourHoleOpenCv;
    public string DisplayName => "OpenCV 四孔连通域";
    public Inspection Inspect(GrayFrame frame) => Vision.InspectFourHole(frame);
}

public sealed class PcbOpenCvTemplateDiffEngine : IInspectionEngine
{
    private const int DiffThreshold = 14;
    private const int MinDefectArea = 9;
    private const int BorderInsetPx = 8;

    public InspectionEngineKind Kind => InspectionEngineKind.PcbOpenCvTemplateDiff;
    public string DisplayName => "OpenCV 模板配准差分";

    public Inspection Inspect(GrayFrame frame)
    {
        if (frame.BgrPixels is not { Length: > 0 } testBytes || testBytes.Length != frame.Width * frame.Height * 3)
            throw new InvalidDataException("PCB 模板差分需要彩色 BGR 图像帧。");
        if (frame.TemplateBgrPixels is not { Length: > 0 } tmplBytes || tmplBytes.Length != testBytes.Length)
            return InspectionEngineRegistry.OnnxEngine.IsModelAvailable
                ? InspectionEngineRegistry.OnnxEngine.Inspect(frame)
                : new Inspection(true, "OpenCV 模板差分 · 无对应模板图（请切换 ONNX 引擎）", [], []);

        using var testBgr = new Mat(frame.Height, frame.Width, MatType.CV_8UC3);
        using var tmplBgr = new Mat(frame.Height, frame.Width, MatType.CV_8UC3);
        Marshal.Copy(testBytes, 0, testBgr.Data, testBytes.Length);
        Marshal.Copy(tmplBytes, 0, tmplBgr.Data, tmplBytes.Length);

        var boardRect = DetectActiveBoardRect(tmplBgr);
        if (boardRect.Width < 32 || boardRect.Height < 32)
            return new Inspection(true, "OpenCV 模板差分 · 视野内无完整 PCB 区域", [], []);

        using var testRoi = new Mat(testBgr, boardRect);
        using var tmplRoi = new Mat(tmplBgr, boardRect);

        // Sub-pixel registration verification via PhaseCorrelate
        using var testGray = new Mat();
        using var tmplGray = new Mat();
        Cv2.CvtColor(testRoi, testGray, ColorConversionCodes.BGR2GRAY);
        Cv2.CvtColor(tmplRoi, tmplGray, ColorConversionCodes.BGR2GRAY);
        using var test32 = new Mat();
        using var tmpl32 = new Mat();
        using var hann = new Mat();
        testGray.ConvertTo(test32, MatType.CV_32FC1);
        tmplGray.ConvertTo(tmpl32, MatType.CV_32FC1);
        Cv2.CreateHanningWindow(hann, tmpl32.Size(), MatType.CV_32FC1);
        var shift = Cv2.PhaseCorrelate(tmpl32, test32, hann, out _);

        Mat alignedTest = testRoi;
        Mat? warpedHolder = null;
        if (Math.Abs(shift.X) > 0.35 && Math.Abs(shift.X) < 12.0 || Math.Abs(shift.Y) > 0.35 && Math.Abs(shift.Y) < 12.0)
        {
            warpedHolder = new Mat();
            using var warpMat = new Mat(2, 3, MatType.CV_64FC1);
            warpMat.Set(0, 0, 1.0); warpMat.Set(0, 1, 0.0); warpMat.Set(0, 2, -shift.X);
            warpMat.Set(1, 0, 0.0); warpMat.Set(1, 1, 1.0); warpMat.Set(1, 2, -shift.Y);
            Cv2.WarpAffine(testRoi, warpedHolder, warpMat, testRoi.Size(), InterpolationFlags.Linear, BorderTypes.Replicate);
            alignedTest = warpedHolder;
        }

        try
        {
            using var testBlur = new Mat();
            using var tmplBlur = new Mat();
            Cv2.GaussianBlur(alignedTest, testBlur, new Size(3, 3), 0);
            Cv2.GaussianBlur(tmplRoi, tmplBlur, new Size(3, 3), 0);

            using var absDiff = new Mat();
            Cv2.Absdiff(tmplBlur, testBlur, absDiff);
            var channels = Cv2.Split(absDiff);
            using var maxDiff = new Mat();
            try
            {
                using var bgMax = new Mat();
                Cv2.Max(channels[0], channels[1], bgMax);
                Cv2.Max(bgMax, channels[2], maxDiff);
            }
            finally
            {
                foreach (var ch in channels) ch.Dispose();
            }

            // Suppress thin board border to avoid interpolation/edge noise
            int inset = Math.Min(BorderInsetPx, Math.Min(maxDiff.Width, maxDiff.Height) / 8);
            if (inset > 0)
            {
                maxDiff[new Rect(0, 0, maxDiff.Width, inset)].SetTo(Scalar.All(0));
                maxDiff[new Rect(0, maxDiff.Height - inset, maxDiff.Width, inset)].SetTo(Scalar.All(0));
                maxDiff[new Rect(0, 0, inset, maxDiff.Height)].SetTo(Scalar.All(0));
                maxDiff[new Rect(maxDiff.Width - inset, 0, inset, maxDiff.Height)].SetTo(Scalar.All(0));
            }

            using var mask = new Mat();
            Cv2.Threshold(maxDiff, mask, DiffThreshold, 255, ThresholdTypes.Binary);
            using var closeKernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(7, 7));
            Cv2.MorphologyEx(mask, mask, MorphTypes.Close, closeKernel);

            using var labels = new Mat();
            using var stats = new Mat();
            using var centroids = new Mat();
            int count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centroids, PixelConnectivity.Connectivity8, MatType.CV_32S);

            double scaleFactor = Math.Max(0.5, frame.Scale / Vision.PixelsPerMillimeter);
            int minArea = (int)Math.Max(8, Math.Round(MinDefectArea * scaleFactor * scaleFactor));
            var defects = new List<Defect>();
            for (int i = 1; i < count; i++)
            {
                int area = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
                if (area < minArea) continue;
                int x = stats.At<int>(i, (int)ConnectedComponentsTypes.Left);
                int y = stats.At<int>(i, (int)ConnectedComponentsTypes.Top);
                int w = stats.At<int>(i, (int)ConnectedComponentsTypes.Width);
                int h = stats.At<int>(i, (int)ConnectedComponentsTypes.Height);

                var localRect = new Rect(x, y, w, h);
                using var diffPatch = new Mat(maxDiff, localRect);
                Cv2.MinMaxLoc(diffPatch, out _, out double peakDiff);
                using var tmplPatch = new Mat(tmplGray, localRect);
                using var testPatch = new Mat(testGray, localRect);
                double deltaLuma = Cv2.Mean(testPatch).Val0 - Cv2.Mean(tmplPatch).Val0;

                string kind = ClassifyTemplateDiff(peakDiff, deltaLuma, area);
                int pad = 8;
                double bx = Math.Max(0, boardRect.X + x - pad);
                double by = Math.Max(0, boardRect.Y + y - pad);
                double bw = Math.Min(frame.Width - bx, w + pad * 2);
                double bh = Math.Min(frame.Height - by, h + pad * 2);
                double cx = boardRect.X + centroids.At<double>(i, 0);
                double cy = boardRect.Y + centroids.At<double>(i, 1);

                double score = Math.Clamp(peakDiff / 120.0, 0.55, 0.99);
                defects.Add(new Defect(kind, new PixelPoint(cx, cy), new BoundingBox(bx, by, bw, bh), Math.Round(score, 2)));
            }

            string alignInfo = $"配准({shift.X:+0.00;-0.00;0.00},{shift.Y:+0.00;-0.00;0.00}px)";
            if (defects.Count == 0)
                return new Inspection(true, $"OpenCV 差分 · 未检出缺陷 · {alignInfo}", [], []);

            string summary = string.Join("、", defects.GroupBy(d => d.Kind).Select(g => $"{g.Key}×{g.Count()}"));
            return new Inspection(false, $"OpenCV 差分 · 检出 {defects.Count} 处：{summary} · {alignInfo}", [], defects);
        }
        finally
        {
            warpedHolder?.Dispose();
        }
    }

    internal static Rect DetectActiveBoardRect(Mat bgr)
    {
        var channels = Cv2.Split(bgr);
        using var greenMask = new Mat();
        try
        {
            // Dark obsidian stage background has G ~ 23; bare green PCB has G > 40.
            Cv2.Threshold(channels[1], greenMask, 36, 255, ThresholdTypes.Binary);
        }
        finally
        {
            foreach (var ch in channels) ch.Dispose();
        }
        using var nonZero = new Mat();
        Cv2.FindNonZero(greenMask, nonZero);
        if (nonZero.Empty()) return new Rect(0, 0, bgr.Width, bgr.Height);
        var rect = Cv2.BoundingRect(nonZero);
        // If almost the entire image is active, return full image.
        return rect.Width < 32 || rect.Height < 32 ? new Rect(0, 0, bgr.Width, bgr.Height) : rect;
    }

    private static string ClassifyTemplateDiff(double peakDiff, double deltaLuma, int area)
    {
        if (peakDiff >= 110) return "缺孔/焊盘缺失";
        if (deltaLuma < -4.0) return area >= 90 ? "开路/断线" : "鼠咬/缺口";
        return area >= 100 ? "余铜/铜渣" : "短路/毛刺";
    }
}

public sealed class PcbOnnxYoloEngine : IInspectionEngine, IDisposable
{
    private const float DefaultConfidenceThreshold = 0.26f;
    private const float DefaultNmsIouThreshold = 0.45f;

    private static readonly Dictionary<string, string> ChineseLabelMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["missing_hole"] = "缺孔",
        ["mouse_bite"] = "鼠咬",
        ["open_circuit"] = "开路",
        ["open"] = "开路",
        ["short"] = "短路",
        ["spur"] = "毛刺",
        ["spurious_copper"] = "余铜",
        ["copper"] = "余铜",
        ["pin-hole"] = "针孔",
        ["pin_hole"] = "针孔"
    };

    private static readonly string[] DefaultClassNames =
        ["missing_hole", "mouse_bite", "open_circuit", "short", "spur", "spurious_copper"];

    private readonly object gate = new();
    private InferenceSession? session;
    private string? loadedModelPath;
    private string inputName = "images";
    private int inputSize = 640;
    private string[] classNames = DefaultClassNames;

    public InspectionEngineKind Kind => InspectionEngineKind.PcbOnnxYolo;
    public string DisplayName => $"ONNX ({ModelDisplayName})";
    public string ModelDisplayName => string.IsNullOrWhiteSpace(loadedModelPath)
        ? Path.GetFileName(ResolveDefaultModelPath() ?? "未加载模型")
        : Path.GetFileName(loadedModelPath);
    public string? ActiveModelPath => loadedModelPath ?? ResolveDefaultModelPath();
    public bool IsModelAvailable => ActiveModelPath is string p && File.Exists(p);
    public float ConfidenceThreshold { get; set; } = DefaultConfidenceThreshold;

    public static string? ResolveDefaultModelPath()
    {
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "Assets", "Models", "pcb_yolo26s_int8.onnx"),
            Path.Combine(Environment.CurrentDirectory, "assets", "models", "pcb_yolo26s_int8.onnx"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "assets", "models", "pcb_yolo26s_int8.onnx"))
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    public void LoadModel(string modelPath)
    {
        if (!File.Exists(modelPath))
            throw new FileNotFoundException($"找不到 ONNX 模型文件：{modelPath}", modelPath);
        lock (gate)
        {
            LoadModelLocked(modelPath);
        }
    }

    private InferenceSession EnsureSession()
    {
        if (session is not null) return session;
        lock (gate)
        {
            if (session is not null) return session;
            string path = ResolveDefaultModelPath()
                ?? throw new FileNotFoundException("未找到内置 ONNX 模型（Assets\\Models\\pcb_yolo26s_int8.onnx）。");
            LoadModelLocked(path);
            return session!;
        }
    }

    private void LoadModelLocked(string path)
    {
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 6),
            InterOpNumThreads = 1
        };
        var next = new InferenceSession(path, options);
        var meta = next.InputMetadata.First();
        int size = meta.Value.Dimensions.Length >= 4 && meta.Value.Dimensions[2] > 0
            ? meta.Value.Dimensions[2]
            : 640;

        string[] parsedNames = ParseNamesMetadata(next.ModelMetadata.CustomMetadataMap);
        session?.Dispose();
        session = next;
        loadedModelPath = path;
        inputName = meta.Key;
        inputSize = size;
        classNames = parsedNames.Length > 0 ? parsedNames : DefaultClassNames;
    }

    public Inspection Inspect(GrayFrame frame)
    {
        var ort = EnsureSession();
        using var fullBgr = FrameToBgrMat(frame);
        var boardRect = PcbOpenCvTemplateDiffEngine.DetectActiveBoardRect(fullBgr);
        using var activeBgr = new Mat(fullBgr, boardRect);

        int sz = inputSize;
        double scale = Math.Min((double)sz / activeBgr.Width, (double)sz / activeBgr.Height);
        int nw = Math.Max(1, (int)Math.Round(activeBgr.Width * scale));
        int nh = Math.Max(1, (int)Math.Round(activeBgr.Height * scale));
        int padX = (sz - nw) / 2;
        int padY = (sz - nh) / 2;

        using var resized = new Mat();
        Cv2.Resize(activeBgr, resized, new Size(nw, nh), 0, 0, InterpolationFlags.Linear);
        using var canvas = new Mat(sz, sz, MatType.CV_8UC3, new Scalar(114, 114, 114));
        resized.CopyTo(canvas[new Rect(padX, padY, nw, nh)]);
        using var rgb = new Mat();
        Cv2.CvtColor(canvas, rgb, ColorConversionCodes.BGR2RGB);

        var tensorData = new float[3 * sz * sz];
        int plane = sz * sz;
        unsafe
        {
            byte* ptr = rgb.DataPointer;
            for (int i = 0; i < plane; i++)
            {
                tensorData[i] = ptr[i * 3] * (1f / 255f);
                tensorData[plane + i] = ptr[i * 3 + 1] * (1f / 255f);
                tensorData[2 * plane + i] = ptr[i * 3 + 2] * (1f / 255f);
            }
        }

        var inputTensor = new DenseTensor<float>(tensorData, [1, 3, sz, sz]);
        using var outputs = ort.Run([NamedOnnxValue.CreateFromTensor(inputName, inputTensor)]);
        var outTensor = outputs.First().AsTensor<float>();
        var raw = DecodeDetections(outTensor, ConfidenceThreshold, DefaultNmsIouThreshold);

        var defects = new List<Defect>(raw.Count);
        foreach (var d in raw)
        {
            double x1 = Math.Clamp((d.X1 - padX) / scale + boardRect.X, 0, frame.Width - 1);
            double y1 = Math.Clamp((d.Y1 - padY) / scale + boardRect.Y, 0, frame.Height - 1);
            double x2 = Math.Clamp((d.X2 - padX) / scale + boardRect.X, 0, frame.Width - 1);
            double y2 = Math.Clamp((d.Y2 - padY) / scale + boardRect.Y, 0, frame.Height - 1);
            if (x2 - x1 < 2 || y2 - y1 < 2) continue;

            string rawName = d.ClassId >= 0 && d.ClassId < classNames.Length ? classNames[d.ClassId] : $"cls{d.ClassId}";
            string label = ChineseLabelMap.TryGetValue(rawName, out var zh) ? zh : rawName;
            var box = new BoundingBox(x1, y1, x2 - x1, y2 - y1);
            var center = new PixelPoint((x1 + x2) / 2.0, (y1 + y2) / 2.0);
            defects.Add(new Defect(label, center, box, Math.Round(d.Confidence, 2)));
        }

        if (defects.Count == 0)
            return new Inspection(true, "ONNX YOLO · 未检出缺陷", [], []);

        string detail = string.Join("、", defects.Select(d => $"{d.Kind}({d.Confidence:F2})"));
        return new Inspection(false, $"ONNX YOLO · 检出 {defects.Count} 处：{detail}", [], defects);
    }

    private static Mat FrameToBgrMat(GrayFrame frame)
    {
        if (frame.BgrPixels is { Length: > 0 } bgr && bgr.Length == frame.Width * frame.Height * 3)
        {
            var mat = new Mat(frame.Height, frame.Width, MatType.CV_8UC3);
            Marshal.Copy(bgr, 0, mat.Data, bgr.Length);
            return mat;
        }
        using var gray = new Mat(frame.Height, frame.Width, MatType.CV_8UC1);
        Marshal.Copy(frame.Pixels, 0, gray.Data, frame.Pixels.Length);
        var converted = new Mat();
        Cv2.CvtColor(gray, converted, ColorConversionCodes.GRAY2BGR);
        return converted;
    }

    private static List<RawDetection> DecodeDetections(Tensor<float> output, float confThreshold, float iouThreshold)
    {
        var dims = output.Dimensions;
        var list = new List<RawDetection>();
        if (dims.Length == 3 && dims[2] == 6)
        {
            // End-to-end NMS-free YOLO26 output: [1, N, 6] => [x1, y1, x2, y2, conf, class_id]
            for (int i = 0; i < dims[1]; i++)
            {
                float conf = output[0, i, 4];
                if (conf < confThreshold) continue;
                list.Add(new RawDetection(
                    output[0, i, 0], output[0, i, 1], output[0, i, 2], output[0, i, 3],
                    conf, (int)Math.Round(output[0, i, 5])));
            }
            return list.OrderByDescending(d => d.Confidence).ToList();
        }

        if (dims.Length == 3 && dims[1] > 4 && dims[2] > dims[1])
        {
            // Standard YOLOv8/YOLOv11 output: [1, 4 + C, N]
            int numClasses = dims[1] - 4;
            int n = dims[2];
            for (int i = 0; i < n; i++)
            {
                float bestConf = 0;
                int bestCls = -1;
                for (int c = 0; c < numClasses; c++)
                {
                    float score = output[0, 4 + c, i];
                    if (score > bestConf) { bestConf = score; bestCls = c; }
                }
                if (bestConf < confThreshold) continue;
                float cx = output[0, 0, i], cy = output[0, 1, i], w = output[0, 2, i], h = output[0, 3, i];
                list.Add(new RawDetection(cx - w / 2f, cy - h / 2f, cx + w / 2f, cy + h / 2f, bestConf, bestCls));
            }
            var sorted = list.OrderByDescending(d => d.Confidence).ToList();
            var kept = new List<RawDetection>();
            foreach (var candidate in sorted)
            {
                if (kept.All(k => ComputeIoU(k, candidate) < iouThreshold))
                    kept.Add(candidate);
            }
            return kept;
        }
        return list;
    }

    private static float ComputeIoU(RawDetection a, RawDetection b)
    {
        float ix1 = Math.Max(a.X1, b.X1), iy1 = Math.Max(a.Y1, b.Y1);
        float ix2 = Math.Min(a.X2, b.X2), iy2 = Math.Min(a.Y2, b.Y2);
        float inter = Math.Max(0, ix2 - ix1) * Math.Max(0, iy2 - iy1);
        if (inter <= 0) return 0;
        float union = (a.X2 - a.X1) * (a.Y2 - a.Y1) + (b.X2 - b.X1) * (b.Y2 - b.Y1) - inter;
        return union > 0 ? inter / union : 0;
    }

    private static string[] ParseNamesMetadata(IReadOnlyDictionary<string, string> meta)
    {
        if (!meta.TryGetValue("names", out string? raw) || string.IsNullOrWhiteSpace(raw))
            return [];
        var matches = Regex.Matches(raw, @"(\d+)\s*:\s*['""]([^'""]+)['""]");
        if (matches.Count == 0) return [];
        int maxId = matches.Max(m => int.Parse(m.Groups[1].Value));
        var arr = new string[maxId + 1];
        foreach (Match m in matches)
            arr[int.Parse(m.Groups[1].Value)] = m.Groups[2].Value;
        return arr;
    }

    public void Dispose()
    {
        lock (gate)
        {
            session?.Dispose();
            session = null;
        }
    }

    private readonly record struct RawDetection(float X1, float Y1, float X2, float Y2, float Confidence, int ClassId);
}

public static class InspectionEngineRegistry
{
    public static FourHoleOpenCvEngine FourHoleEngine { get; } = new();
    public static PcbOpenCvTemplateDiffEngine PcbOpenCvEngine { get; } = new();
    public static PcbOnnxYoloEngine OnnxEngine { get; } = new();

    public static IInspectionEngine Get(InspectionEngineKind kind) => kind switch
    {
        InspectionEngineKind.PcbOpenCvTemplateDiff => PcbOpenCvEngine,
        InspectionEngineKind.PcbOnnxYolo => OnnxEngine,
        _ => FourHoleEngine
    };

    public static Inspection Inspect(GrayFrame frame) => Get(frame.Engine).Inspect(frame);

    public static string DisplayName(InspectionEngineKind kind) => Get(kind).DisplayName;
}
