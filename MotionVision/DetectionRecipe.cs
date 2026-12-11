using System.IO;
using System.Text.Json;

namespace MotionVision;

public sealed record RecipePoint(Pose Position, int? TargetHole = null)
{
    public override string ToString() => $"X {Position.X:F1} / Y {Position.Y:F1} / Z {Position.Z:F1}";
}

public sealed record DetectionRecipe(
    string Name,
    RecipePoint[] Points,
    int SettleMs,
    double ExposureUs,
    double ToleranceMm,
    CameraTriggerMode TriggerMode = CameraTriggerMode.Software,
    int TriggerTimeoutMs = DetectionRecipe.DefaultTriggerTimeoutMs)
{
    public const double DefaultExposureUs = 5000;
    public const double DefaultToleranceMm = 1.25;
    public const int DefaultTriggerTimeoutMs = 2000;
    public static DetectionRecipe Default() => new("默认四点", Vision.RecipePoints
        .Select((pose, index) => new RecipePoint(pose, index)).ToArray(), 150, DefaultExposureUs, DefaultToleranceMm,
        CameraTriggerMode.Software, DefaultTriggerTimeoutMs);

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 60)
            throw new ArgumentException("配方名称需为 1–60 个字符。");
        if (Points is null || Points.Length is < 1 or > 50 || Points.Any(point =>
            point?.Position?.InRange != true || point.TargetHole is < 0 or > 3))
            throw new ArgumentException("配方需包含 1–50 个有效点位，坐标须在软限位内。");
        if (SettleMs is < 0 or > 5000 || !double.IsFinite(ExposureUs) || ExposureUs is < 100 or > 50000 ||
            !double.IsFinite(ToleranceMm) || ToleranceMm is < 0.1 or > 10)
            throw new ArgumentException("等待时间、曝光或孔位公差超出允许范围。");
        if (!Enum.IsDefined(TriggerMode) || TriggerTimeoutMs is < 200 or > 15000)
            throw new ArgumentException("触发模式无效或触发超时超出 200–15000 ms 范围。");
    }

    public static DetectionRecipe Load(string path)
    {
        if (!File.Exists(path)) return Default();
        var recipe = JsonSerializer.Deserialize<DetectionRecipe>(File.ReadAllText(path))
            ?? throw new InvalidDataException("配方文件为空。");
        recipe.Validate();
        return recipe;
    }

    public void Save(string path)
    {
        Validate();
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }
}
