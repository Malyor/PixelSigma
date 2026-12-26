using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PixelSigma;

public static class ThemeRenderer
{
    public const int Width = 720;
    public const int Height = 1280;
    private static readonly string[] PlaceholderTokens =
    [
        "{CPU_TEMP}",
        "{CPU_USAGE}",
        "{GPU_TEMP}",
        "{GPU_USAGE}",
        "{CPU_CLOCK}",
        "{RAM_USAGE}",
        "{DISK_TEMP}",
        "{SSD_USAGE}",
        "{DISK_ACTIVITY}",
        "{FPS}",
        "{SCREEN_FPS}"
    ];

    public static BitmapSource Render(
        ThemeProject project,
        SensorSnapshot snapshot,
        int width = Width,
        int height = Height,
        BitmapSource? videoFrame = null,
        bool applyOrientation = true,
        double rgbBorderPhase = 0)
    {
        var visual = new DrawingVisual();

        using (var context = visual.RenderOpen())
        {
            if (applyOrientation && project.Rotate180)
            {
                context.PushTransform(new RotateTransform(180, width / 2d, height / 2d));
            }

            var background = (Color)ColorConverter.ConvertFromString(project.Background);
            context.DrawRectangle(new SolidColorBrush(background), null,
                new Rect(0, 0, width, height));

            if (project.BackgroundVisible &&
                (videoFrame is not null ||
                 !string.IsNullOrWhiteSpace(project.BackgroundImagePath)))
            {
                context.PushOpacity(Math.Clamp(project.BackgroundOpacity, 0, 1));
                var bounds = ResolveBackgroundRect(project, width, height);
                if (videoFrame is not null)
                {
                    context.DrawImage(videoFrame, bounds);
                }
                else if (!string.IsNullOrWhiteSpace(project.BackgroundImagePath))
                {
                    DrawImage(context, project.BackgroundImagePath, bounds);
                }

                context.Pop();
            }

            foreach (var element in project.Elements)
            {
                switch (element.Kind)
                {
                    case ThemeElementKind.Text:
                        DrawText(context, element, snapshot);
                        break;
                    case ThemeElementKind.Image:
                        DrawImage(
                            context,
                            element.ImagePath,
                            new Rect(element.X, element.Y, element.Width, element.Height));
                        break;
                    case ThemeElementKind.Metric:
                        DrawMetric(context, element, snapshot);
                        break;
                }
            }

            if (project.RgbBorderEnabled)
            {
                DrawRgbBorder(context, width, height, rgbBorderPhase);
            }

            if (applyOrientation && project.Rotate180)
            {
                context.Pop();
            }
        }

        var bitmap = new RenderTargetBitmap(
            width,
            height,
            96,
            96,
            PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    public static Rect ResolveBackgroundRect(
        ThemeProject project,
        int width,
        int height)
    {
        if (project.BackgroundWidth <= 0 ||
            project.BackgroundHeight <= 0 ||
            !double.IsFinite(project.BackgroundX) ||
            !double.IsFinite(project.BackgroundY) ||
            !double.IsFinite(project.BackgroundWidth) ||
            !double.IsFinite(project.BackgroundHeight))
        {
            return new Rect(0, 0, width, height);
        }

        return new Rect(
            project.BackgroundX,
            project.BackgroundY,
            project.BackgroundWidth,
            project.BackgroundHeight);
    }

    public static byte[] EncodeJpeg(BitmapSource bitmap)
    {
        var encoder = new JpegBitmapEncoder
        {
            QualityLevel = 95
        };
        encoder.Frames.Add(BitmapFrame.Create(bitmap));

        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    public static byte[] EncodeRawBgr24(BitmapSource bitmap)
    {
        var converted = new FormatConvertedBitmap();
        converted.BeginInit();
        converted.Source = bitmap;
        converted.DestinationFormat = PixelFormats.Bgr24;
        converted.EndInit();
        converted.Freeze();

        var stride = (converted.PixelWidth * 3 + 3) & -4;
        var pixels = new byte[stride * converted.PixelHeight];
        converted.CopyPixels(
            new Int32Rect(0, 0, converted.PixelWidth, converted.PixelHeight),
            pixels,
            stride,
            0);
        return pixels;
    }

    private static void DrawText(
        DrawingContext context,
        ThemeElement element,
        SensorSnapshot snapshot)
    {
        var text = ResolvePlaceholders(element.Text, snapshot);
        var foreground = (Color)ColorConverter.ConvertFromString(element.Color);
        var bounds = new Rect(
            element.X,
            element.Y,
            Math.Max(element.Width, 1),
            Math.Max(element.Height, 1));
        var isBackgroundVisible = element.TextBackgroundVisible == true;
        var shapeBounds = ResolveShapeBounds(bounds, element.TextBackgroundShape);
        if (isBackgroundVisible)
        {
            DrawLayerBackground(context, element, shapeBounds);
        }

        var isCircle = isBackgroundVisible &&
            element.TextBackgroundShape == TextBackgroundShape.Circle;
        var fontSize = isCircle
            ? Math.Min(element.FontSize, Math.Max(12, shapeBounds.Height * 0.55))
            : element.FontSize;
        var formatted = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            CreateTypeface(
                element,
                element.IsBold == true ? FontWeights.Bold : FontWeights.Normal),
            fontSize,
            new SolidColorBrush(foreground),
            1.0);

        var origin = new Point(element.X, element.Y);
        if (isBackgroundVisible)
        {
            formatted.MaxTextWidth = Math.Max(1, shapeBounds.Width - 16);
            if (isCircle)
            {
                formatted.TextAlignment = TextAlignment.Center;
                origin = new Point(
                    shapeBounds.X + (shapeBounds.Width - formatted.Width) / 2,
                    shapeBounds.Y + (shapeBounds.Height - formatted.Height) / 2);
            }
            else
            {
                origin = new Point(bounds.X + 8, bounds.Y + 6);
            }
        }

        context.DrawText(formatted, origin);
    }

    private static void DrawRgbBorder(
        DrawingContext context,
        int width,
        int height,
        double phase)
    {
        const double segmentLength = 6;
        const double glowThickness = 5;
        const double coreThickness = 2;
        var inset = glowThickness / 2;
        var bounds = new Rect(
            inset,
            inset,
            Math.Max(0, width - glowThickness),
            Math.Max(0, height - glowThickness));
        var minimumSide = Math.Min(bounds.Width, bounds.Height);
        var radius = Math.Min(minimumSide * 0.08, minimumSide / 2);
        var horizontalLength = Math.Max(0, bounds.Width - 2 * radius);
        var verticalLength = Math.Max(0, bounds.Height - 2 * radius);
        var quarterArcLength = Math.PI * radius / 2;
        var perimeter = 2 * (horizontalLength + verticalLength) +
            4 * quarterArcLength;
        if (perimeter <= 0)
        {
            return;
        }

        var segmentCount = (int)Math.Ceiling(perimeter / segmentLength);
        var actualSegmentLength = perimeter / segmentCount;

        for (var index = 0; index < segmentCount; index++)
        {
            var distance = (index + 0.5) * actualSegmentLength;
            var hue = ((distance / perimeter) + phase) % 1;
            var color = ColorFromHue(hue);
            var (center, tangent) = GetRoundedRectPointAndTangent(
                distance,
                bounds,
                radius,
                horizontalLength,
                verticalLength,
                quarterArcLength);
            var halfSegment = tangent * (actualSegmentLength / 2);
            var start = center - halfSegment;
            var end = center + halfSegment;
            var glow = new Pen(
                new SolidColorBrush(Color.FromArgb(56, color.R, color.G, color.B)),
                glowThickness)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
            var core = new Pen(new SolidColorBrush(color), coreThickness)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
            context.DrawLine(glow, start, end);
            context.DrawLine(core, start, end);
        }
    }

    private static (Point Point, Vector Tangent) GetRoundedRectPointAndTangent(
        double distance,
        Rect bounds,
        double radius,
        double horizontalLength,
        double verticalLength,
        double quarterArcLength)
    {
        if (distance < horizontalLength)
        {
            return (
                new Point(bounds.Left + radius + distance, bounds.Top),
                new Vector(1, 0));
        }

        distance -= horizontalLength;
        if (distance < quarterArcLength)
        {
            return PointOnArc(
                new Point(bounds.Right - radius, bounds.Top + radius),
                radius,
                -Math.PI / 2 + distance / radius);
        }

        distance -= quarterArcLength;
        if (distance < verticalLength)
        {
            return (
                new Point(bounds.Right, bounds.Top + radius + distance),
                new Vector(0, 1));
        }

        distance -= verticalLength;
        if (distance < quarterArcLength)
        {
            return PointOnArc(
                new Point(bounds.Right - radius, bounds.Bottom - radius),
                radius,
                distance / radius);
        }

        distance -= quarterArcLength;
        if (distance < horizontalLength)
        {
            return (
                new Point(bounds.Right - radius - distance, bounds.Bottom),
                new Vector(-1, 0));
        }

        distance -= horizontalLength;
        if (distance < quarterArcLength)
        {
            return PointOnArc(
                new Point(bounds.Left + radius, bounds.Bottom - radius),
                radius,
                Math.PI / 2 + distance / radius);
        }

        distance -= quarterArcLength;
        if (distance < verticalLength)
        {
            return (
                new Point(bounds.Left, bounds.Bottom - radius - distance),
                new Vector(0, -1));
        }

        distance -= verticalLength;
        return PointOnArc(
            new Point(bounds.Left + radius, bounds.Top + radius),
            radius,
            Math.PI + distance / radius);
    }

    private static (Point Point, Vector Tangent) PointOnArc(
        Point center,
        double radius,
        double angle)
    {
        return (
            new Point(
                center.X + radius * Math.Cos(angle),
                center.Y + radius * Math.Sin(angle)),
            new Vector(-Math.Sin(angle), Math.Cos(angle)));
    }

    private static Color ColorFromHue(double hue)
    {
        var scaledHue = hue * 6;
        var sector = (int)scaledHue;
        var secondary = 1 - Math.Abs(scaledHue % 2 - 1);
        var (red, green, blue) = sector switch
        {
            0 => (1d, secondary, 0d),
            1 => (secondary, 1d, 0d),
            2 => (0d, 1d, secondary),
            3 => (0d, secondary, 1d),
            4 => (secondary, 0d, 1d),
            _ => (1d, 0d, secondary)
        };
        return Color.FromRgb(
            (byte)Math.Round(red * 255),
            (byte)Math.Round(green * 255),
            (byte)Math.Round(blue * 255));
    }

    private static void DrawImage(DrawingContext context, string imagePath, Rect bounds)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            return;
        }

        var image = new BitmapImage();
        image.BeginInit();
        image.UriSource = new Uri(imagePath, UriKind.Absolute);
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.EndInit();
        image.Freeze();

        context.DrawImage(image, bounds);
    }

    private static void DrawMetric(
        DrawingContext context,
        ThemeElement element,
        SensorSnapshot snapshot)
    {
        var bounds = new Rect(
            element.X,
            element.Y,
            Math.Max(element.Width, 72),
            Math.Max(element.Height, element.Compact ? 18 : 50));
        var accent = (Color)ColorConverter.ConvertFromString(element.Color);
        if (element.Compact)
        {
            DrawCompactMetric(context, element, snapshot, bounds, accent);
            return;
        }

        var backgroundBounds = ResolveShapeBounds(bounds, element.TextBackgroundShape);
        var backgroundVisible = element.TextBackgroundVisible ?? true;
        if (backgroundVisible)
        {
            DrawLayerBackground(context, element, backgroundBounds);
            context.DrawRoundedRectangle(
                new SolidColorBrush(accent),
                null,
                new Rect(backgroundBounds.X + 8, backgroundBounds.Y + 10, 3, backgroundBounds.Height - 20),
                2,
                2);
        }

        var label = string.IsNullOrWhiteSpace(element.Label)
            ? GetMetricLabel(element.Metric)
            : element.Label;
        DrawFormattedText(
            context,
            label.ToUpperInvariant(),
            new Point(backgroundBounds.X + 16, backgroundBounds.Y + 9),
            10,
            Color.FromRgb(157, 171, 187),
            FontWeights.SemiBold,
            element);

        var value = GetMetricValue(element.Metric, snapshot);
        DrawFormattedText(
            context,
            value.Text,
            new Point(backgroundBounds.X + 16, backgroundBounds.Y + 27),
            element.Metric == ThemeMetric.CpuClock
                ? Math.Min(16, backgroundBounds.Height * 0.42)
                : Math.Min(element.FontSize, backgroundBounds.Height * 0.42),
            accent,
            element.IsBold == false ? FontWeights.Normal : FontWeights.Bold,
            element);

        if (value.Progress.HasValue)
        {
            var track = new Rect(
                backgroundBounds.X + 16,
                backgroundBounds.Bottom - 10,
                backgroundBounds.Width - 26,
                3);
            context.DrawRoundedRectangle(
                new SolidColorBrush(Color.FromArgb(90, 157, 171, 187)),
                null,
                track,
                2,
                2);
            context.DrawRoundedRectangle(
                new SolidColorBrush(accent),
                null,
                new Rect(track.X, track.Y, track.Width * Math.Clamp(value.Progress.Value, 0, 100) / 100, track.Height),
                2,
                2);
        }
    }

    private static void DrawCompactMetric(
        DrawingContext context,
        ThemeElement element,
        SensorSnapshot snapshot,
        Rect bounds,
        Color accent)
    {
        if (element.TextBackgroundVisible == true)
        {
            DrawLayerBackground(
                context,
                element,
                ResolveShapeBounds(bounds, element.TextBackgroundShape));
        }

        var value = GetMetricValue(element.Metric, snapshot).Text;
        var text = element.Metric == ThemeMetric.DiskActivity
            ? $"SSD {value}"
            : value;
        DrawFormattedText(
            context,
            text,
            new Point(bounds.X + 2, bounds.Y),
            Math.Min(element.FontSize, bounds.Height),
            accent,
            element.IsBold == false ? FontWeights.Normal : FontWeights.Bold,
            element);
    }

    private static void DrawFormattedText(
        DrawingContext context,
        string text,
        Point origin,
        double size,
        Color color,
        FontWeight weight,
        ThemeElement? element = null)
    {
        var formatted = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            element is null
                ? new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, weight, FontStretches.Normal)
                : CreateTypeface(element, weight),
            size,
            new SolidColorBrush(color),
            1.0);
        context.DrawText(formatted, origin);
    }

    private static Typeface CreateTypeface(ThemeElement element, FontWeight weight) =>
        new(
            new FontFamily(element.FontFamily),
            element.IsItalic == true ? FontStyles.Italic : FontStyles.Normal,
            weight,
            FontStretches.Normal);

    private static Rect ResolveShapeBounds(Rect bounds, TextBackgroundShape shape)
    {
        if (shape != TextBackgroundShape.Circle)
        {
            return bounds;
        }

        var diameter = Math.Min(bounds.Width, bounds.Height);
        return new Rect(
            bounds.X + (bounds.Width - diameter) / 2,
            bounds.Y + (bounds.Height - diameter) / 2,
            diameter,
            diameter);
    }

    private static void DrawLayerBackground(
        DrawingContext context,
        ThemeElement element,
        Rect bounds)
    {
        var color = (Color)ColorConverter.ConvertFromString(element.TextBackgroundColor);
        var brush = new SolidColorBrush(color);
        var border = new Pen(
            new SolidColorBrush(Color.FromArgb(110, 72, 91, 109)),
            1);

        switch (element.TextBackgroundShape)
        {
            case TextBackgroundShape.Rectangle:
                context.DrawRectangle(brush, border, bounds);
                break;
            case TextBackgroundShape.Circle:
                context.DrawEllipse(
                    brush,
                    border,
                    new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2),
                    bounds.Width / 2,
                    bounds.Height / 2);
                break;
            default:
                context.DrawRoundedRectangle(
                    brush,
                    border,
                    bounds,
                    Math.Min(10, bounds.Width / 4),
                    Math.Min(10, bounds.Height / 4));
                break;
        }
    }

    public static string GetMetricLabel(ThemeMetric metric) => metric switch
    {
        ThemeMetric.CpuTemperature => "CPU temp",
        ThemeMetric.CpuUsage => "CPU uso",
        ThemeMetric.GpuTemperature => "GPU temp",
        ThemeMetric.GpuUsage => "GPU uso",
        ThemeMetric.CpuClock => "CPU reloj",
        ThemeMetric.RamUsage => "RAM usada",
        ThemeMetric.DiskTemperature => "SSD temp",
        ThemeMetric.DiskSpaceUsed => "Disco usado",
        ThemeMetric.DiskActivity => "SSD actividad",
        ThemeMetric.ScreenFps => "FPS USB",
        _ => "Dato"
    };

    private static (string Text, float? Progress) GetMetricValue(
        ThemeMetric metric,
        SensorSnapshot snapshot)
    {
        var value = metric switch
        {
            ThemeMetric.CpuTemperature => snapshot.CpuTemperature,
            ThemeMetric.CpuUsage => snapshot.CpuUsage,
            ThemeMetric.GpuTemperature => snapshot.GpuTemperature,
            ThemeMetric.GpuUsage => snapshot.GpuUsage,
            ThemeMetric.CpuClock => snapshot.CpuClock,
            ThemeMetric.RamUsage => snapshot.RamUsage,
            ThemeMetric.DiskTemperature => snapshot.DiskTemperature,
            ThemeMetric.DiskSpaceUsed => snapshot.DiskSpaceUsed,
            ThemeMetric.DiskActivity => snapshot.DiskActivity,
            ThemeMetric.ScreenFps => snapshot.ScreenFps,
            _ => null
        };
        var suffix = metric switch
        {
            ThemeMetric.CpuTemperature or
            ThemeMetric.GpuTemperature or
            ThemeMetric.DiskTemperature => "°",
            ThemeMetric.CpuClock => " MHz",
            ThemeMetric.ScreenFps => " FPS",
            _ => "%"
        };
        var format = metric == ThemeMetric.ScreenFps ? "F1" :
            metric == ThemeMetric.CpuClock ? "F0" :
            metric is ThemeMetric.CpuTemperature or ThemeMetric.GpuTemperature or ThemeMetric.DiskTemperature
                ? "F1"
                : "F0";
        var text = value.HasValue
            ? value.Value.ToString(format, CultureInfo.InvariantCulture) + suffix
            : metric == ThemeMetric.CpuTemperature
                ? "N/D"
                : metric == ThemeMetric.ScreenFps
                    ? "-- FPS"
                    : "--";
        var progress = metric is ThemeMetric.CpuUsage or ThemeMetric.GpuUsage or
            ThemeMetric.RamUsage or ThemeMetric.DiskSpaceUsed or ThemeMetric.DiskActivity
            ? value
            : null;
        return (text, progress);
    }

    public static string ResolvePlaceholders(
        string text,
        SensorSnapshot snapshot)
    {
        StringBuilder? builder = null;
        var copyStart = 0;
        var position = 0;

        while (position < text.Length)
        {
            string? token = null;
            foreach (var candidate in PlaceholderTokens)
            {
                if (text.AsSpan(position).StartsWith(
                        candidate.AsSpan(),
                        StringComparison.OrdinalIgnoreCase))
                {
                    token = candidate;
                    break;
                }
            }

            if (token is null)
            {
                position++;
                continue;
            }

            builder ??= new StringBuilder(text.Length);
            builder.Append(text.AsSpan(copyStart, position - copyStart));
            builder.Append(ResolvePlaceholderValue(token, snapshot));
            position += token.Length;
            copyStart = position;
        }

        if (builder is null)
        {
            return text;
        }

        builder.Append(text.AsSpan(copyStart));
        return builder.ToString();
    }

    private static string ResolvePlaceholderValue(
        string token,
        SensorSnapshot snapshot)
    {
        switch (token)
        {
            case "{CPU_TEMP}":
                return Format(snapshot.CpuTemperature, "F1");
            case "{CPU_USAGE}":
                return Format(snapshot.CpuUsage, "F0");
            case "{GPU_TEMP}":
                return Format(snapshot.GpuTemperature, "F1");
            case "{GPU_USAGE}":
                return Format(snapshot.GpuUsage, "F0");
            case "{CPU_CLOCK}":
                return Format(snapshot.CpuClock, "F0");
            case "{RAM_USAGE}":
                return Format(snapshot.RamUsage, "F0");
            case "{DISK_TEMP}":
                return Format(snapshot.DiskTemperature, "F1");
            case "{SSD_USAGE}":
                return Format(snapshot.DiskSpaceUsed, "F0");
            case "{DISK_ACTIVITY}":
                return Format(snapshot.DiskActivity, "F0");
            case "{FPS}":
            case "{SCREEN_FPS}":
                return Format(snapshot.ScreenFps, "F1");
            default:
                throw new ArgumentOutOfRangeException(nameof(token));
        }
    }

    private static string Format(float? value, string format) =>
        value.HasValue ? value.Value.ToString(format, CultureInfo.InvariantCulture) : "--";
}
