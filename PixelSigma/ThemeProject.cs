using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PixelSigma;

public enum ThemeElementKind
{
    Text,
    Image,
    Metric,
    BackgroundVideo,
    BackgroundImage
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ThemeMetric
{
    CpuTemperature,
    CpuUsage,
    GpuTemperature,
    GpuUsage,
    CpuClock,
    RamUsage,
    DiskTemperature,
    DiskSpaceUsed,
    DiskActivity,
    ScreenFps
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TextBackgroundShape
{
    Rectangle,
    Rounded,
    Circle
}

public sealed class ThemeElement
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public ThemeElementKind Kind { get; set; } = ThemeElementKind.Text;
    public string Text { get; set; } = "CPU {CPU_TEMP} °C";
    public string ImagePath { get; set; } = "";
    public ThemeMetric Metric { get; set; }
    public string Label { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; } = 180;
    public double Height { get; set; } = 64;
    public double FontSize { get; set; } = 48;
    public string Color { get; set; } = "#FFFFFFFF";
    public string FontFamily { get; set; } = "Segoe UI";
    public bool? IsBold { get; set; }
    public bool? IsItalic { get; set; }
    public bool? TextBackgroundVisible { get; set; }
    public string TextBackgroundColor { get; set; } = "#E4141D28";
    public TextBackgroundShape TextBackgroundShape { get; set; } = TextBackgroundShape.Rounded;
    public bool Compact { get; set; }

    [JsonIgnore]
    public string DisplayName => Kind switch
    {
        ThemeElementKind.Image => $"Imagen · {Path.GetFileName(ImagePath)}",
        ThemeElementKind.BackgroundVideo => "Fondo · Video",
        ThemeElementKind.BackgroundImage => "Fondo · Imagen",
        ThemeElementKind.Metric => string.IsNullOrWhiteSpace(Label)
            ? ThemeRenderer.GetMetricLabel(Metric)
            : Label,
        _ => Text.Length <= 24 ? Text : $"{Text[..21]}..."
    };
}

public sealed class ThemeProject
{
    public string Name { get; set; } = "Tema Sigma 620";
    public string Background { get; set; } = "#FF101419";
    public string BackgroundImagePath { get; set; } = "";
    public string BackgroundVideoPath { get; set; } = "";
    public double BackgroundX { get; set; }
    public double BackgroundY { get; set; }
    public double BackgroundWidth { get; set; }
    public double BackgroundHeight { get; set; }
    public double BackgroundOpacity { get; set; } = 1;
    public bool BackgroundVisible { get; set; } = true;
    public bool Rotate180 { get; set; }
    public bool RgbBorderEnabled { get; set; }
    public List<ThemeElement> Elements { get; set; } = [];

    public static ThemeProject CreateDefault()
    {
        return new ThemeProject
        {
            Elements =
            [
                CreateMetric(ThemeMetric.CpuTemperature, 8, 8),
                CreateMetric(ThemeMetric.CpuUsage, 128, 8),
                CreateMetric(ThemeMetric.GpuTemperature, 8, 82),
                CreateMetric(ThemeMetric.GpuUsage, 128, 82),
                CreateMetric(ThemeMetric.RamUsage, 8, 156),
                CreateMetric(ThemeMetric.DiskSpaceUsed, 128, 156),
                CreateMetric(ThemeMetric.DiskTemperature, 8, 230),
                CreateMetric(ThemeMetric.CpuClock, 128, 230)
            ]
        };
    }

    private static ThemeElement CreateMetric(ThemeMetric metric, double x, double y) =>
        new()
        {
            Kind = ThemeElementKind.Metric,
            Metric = metric,
            X = x,
            Y = y,
            Width = 104,
            Height = 68,
            FontSize = 24,
            Color = "#FF55D6BE"
        };
}

public static class ThemeProjectStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true
    };

    public static void Save(string path, ThemeProject project)
    {
        var json = JsonSerializer.Serialize(project, Options);
        File.WriteAllText(path, json);
    }

    public static ThemeProject Load(string path)
    {
        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<ThemeProject>(json, Options)
            ?? throw new InvalidDataException("El archivo de tema está vacío.");
    }
}
