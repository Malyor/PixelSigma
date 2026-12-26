using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace PixelSigma;

internal static class VideoEditor
{
    public static async Task ExportAsync(
        string inputPath,
        string outputPath,
        int width,
        int height,
        int rotation,
        double brightness,
        double contrast,
        double saturation,
        int framesPerSecond = VideoFrameDecoder.FramesPerSecond)
    {
        if (framesPerSecond is not VideoFrameDecoder.FramesPerSecond and
            not VideoFrameDecoder.ExperimentalFramesPerSecond)
        {
            throw new ArgumentOutOfRangeException(nameof(framesPerSecond));
        }

        if (!File.Exists(inputPath))
        {
            throw new FileNotFoundException("No se encontró el video de origen.", inputPath);
        }

        if (string.Equals(inputPath, outputPath, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("El video editado debe guardarse con otro nombre.");
        }

        var ffmpegPath = VideoFrameDecoder.FindFfmpeg()
            ?? throw new FileNotFoundException(
                "No se encontró ffmpeg.exe para exportar el video.");
        var filter = BuildFilter(
            width,
            height,
            rotation,
            brightness,
            contrast,
            saturation);
        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };

        foreach (var argument in new[]
        {
            "-hide_banner",
            "-loglevel", "error",
            "-y",
            "-i", inputPath,
            "-map", "0:v:0",
            "-map", "0:a?",
            "-vf", filter,
            "-r", framesPerSecond.ToString(CultureInfo.InvariantCulture),
            "-c:v", "libx264",
            "-preset", "medium",
            "-crf", "20",
            "-pix_fmt", "yuv420p",
            "-c:a", "aac",
            "-b:a", "128k",
            "-movflags", "+faststart",
            outputPath
        })
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException("No se pudo iniciar FFmpeg.");
        }

        var errorOutput = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var error = await errorOutput;
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(error)
                    ? $"FFmpeg terminó con el código {process.ExitCode}."
                    : error.Trim());
        }

        if (!File.Exists(outputPath) || new FileInfo(outputPath).Length == 0)
        {
            throw new InvalidDataException("FFmpeg no generó un video de salida válido.");
        }
    }

    internal static string BuildFilter(
        int width,
        int height,
        int rotation,
        double brightness,
        double contrast,
        double saturation)
    {
        var filters = new List<string>();
        switch (rotation)
        {
            case 90:
                filters.Add("transpose=clock");
                break;
            case 180:
                filters.Add("hflip");
                filters.Add("vflip");
                break;
            case 270:
                filters.Add("transpose=cclock");
                break;
            case 0:
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(rotation));
        }

        filters.Add(string.Format(
            CultureInfo.InvariantCulture,
            "eq=brightness={0:0.###}:contrast={1:0.###}:saturation={2:0.###}",
            brightness,
            contrast,
            saturation));
        filters.Add(
            $"scale={width}:{height}:force_original_aspect_ratio=decrease");
        filters.Add($"pad={width}:{height}:(ow-iw)/2:(oh-ih)/2");
        filters.Add("setsar=1");
        return string.Join(",", filters);
    }
}
