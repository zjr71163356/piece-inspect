using System.IO;
using System.Text.Json;

namespace MotionVision;

internal static class HistoryRecordParser
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static (string TriggerKind, Inspection? Result) ParseResultJson(string? json, string fallbackTrigger = "历史记录")
    {
        if (string.IsNullOrWhiteSpace(json)) return (fallbackTrigger, null);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string trigger = root.TryGetProperty("TriggerKind", out var triggerProp) && triggerProp.ValueKind == JsonValueKind.String
                ? triggerProp.GetString() ?? fallbackTrigger
                : fallbackTrigger;
            Inspection? inspection = null;
            if (root.TryGetProperty("Result", out var resultProp) && resultProp.ValueKind == JsonValueKind.Object)
                inspection = resultProp.Deserialize<Inspection>(JsonOptions);
            return (trigger, inspection);
        }
        catch
        {
            return (fallbackTrigger, null);
        }
    }

    public static IReadOnlyList<InspectionRow> LoadLocalHistory(
        string captureDirectory,
        string? keyword = null,
        bool onlyNg = false,
        int limit = 200)
    {
        if (!Directory.Exists(captureDirectory)) return [];

        string? filter = string.IsNullOrWhiteSpace(keyword) ? null : keyword.Trim();
        var files = new DirectoryInfo(captureDirectory)
            .EnumerateFiles("*.json")
            .Where(file => !file.Name.Equals("recipe.json", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(file => file.LastWriteTimeUtc);

        var rows = new List<InspectionRow>();
        foreach (var file in files)
        {
            if (rows.Count >= limit) break;
            try
            {
                string json = File.ReadAllText(file.FullName);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (!root.TryGetProperty("Row", out var rowElem) || rowElem.ValueKind != JsonValueKind.Object)
                    continue;

                string time = GetString(rowElem, "Time");
                string point = GetString(rowElem, "Point");
                string verdict = GetString(rowElem, "Result");
                string detail = GetString(rowElem, "Detail");
                double x = GetDouble(rowElem, "X");
                double y = GetDouble(rowElem, "Y");
                double z = GetDouble(rowElem, "Z");
                string lot = GetString(root, "LotNumber");
                if (lot.Length == 0) lot = GetString(rowElem, "LotNumber");
                string barcode = GetString(root, "WorkpieceBarcode");
                if (barcode.Length == 0) barcode = GetString(rowElem, "Barcode");
                string recipe = GetString(root, "Recipe");
                if (recipe.Length == 0) recipe = GetString(rowElem, "RecipeName");
                if (recipe.Length == 0) recipe = point;

                string? imagePath = GetNullableString(root, "ImagePath");
                if (string.IsNullOrWhiteSpace(imagePath))
                {
                    string siblingPng = Path.ChangeExtension(file.FullName, ".png");
                    if (File.Exists(siblingPng)) imagePath = siblingPng;
                }

                var (triggerKind, inspection) = ParseResultJson(json, "本地记录");
                if (onlyNg && !string.Equals(verdict, "NG", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (filter is not null &&
                    !lot.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                    !barcode.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                    !point.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                    !recipe.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                    !detail.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    continue;

                rows.Add(new InspectionRow(
                    time, point, verdict, detail, x, y, z,
                    LotNumber: lot,
                    Barcode: barcode,
                    RecipeName: recipe,
                    TriggerKind: triggerKind,
                    ImagePath: imagePath,
                    JsonPath: file.FullName,
                    CapturedInspection: inspection));
            }
            catch
            {
                // Skip malformed or unrelated JSON files cleanly.
            }
        }
        return rows;
    }

    private static string GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? ""
            : "";

    private static string? GetNullableString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static double GetDouble(JsonElement element, string name) =>
        element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number
            ? prop.GetDouble()
            : 0;
}
