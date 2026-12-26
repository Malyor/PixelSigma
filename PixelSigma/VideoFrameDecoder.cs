using System.Diagnostics;
using System.IO;

namespace PixelSigma;

public sealed class VideoFrameDecoder : IDisposable
{
    public const int FramesPerSecond = 18;
    public const int ExperimentalFramesPerSecond = 30;

    private readonly Process _process;
    private readonly Task<string> _errorOutput;
    private readonly int _frameSize;
    private bool _disposed;

    private VideoFrameDecoder(Process process, int width, int height)
    {
        _process = process;
        _errorOutput = process.StandardError.ReadToEndAsync();
        Width = width;
        Height = height;
        _frameSize = width * height * 3;
    }

    public int Width { get; }

    public int Height { get; }

    public static string? FindFfmpeg()
    {
        var ffmpegPath = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        return File.Exists(ffmpegPath) ? ffmpegPath : null;
    }

    public static VideoFrameDecoder Start(
        string videoPath,
        int width,
        int height,
        int framesPerSecond = FramesPerSecond)
    {
        var filter = BuildFrameFilter(width, height, framesPerSecond);
        if (!File.Exists(videoPath))
        {
            throw new FileNotFoundException("No se encontró el archivo de video.", videoPath);
        }

        var ffmpegPath = FindFfmpeg()
            ?? throw new FileNotFoundException(
                "No se encontró ffmpeg.exe junto al controlador.");

        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var argument in new[]
        {
            "-hide_banner",
            "-loglevel", "error",
            "-stream_loop", "-1",
            "-re",
            "-i", videoPath,
            "-map", "0:v:0",
            "-an",
            "-vf", filter,
            "-pix_fmt", "bgr24",
            "-f", "rawvideo",
            "pipe:1"
        })
        {
            startInfo.ArgumentList.Add(argument);
        }

        var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("No se pudo iniciar el decodificador de video.");
        }

        return new VideoFrameDecoder(process, width, height);
    }

    internal static string BuildFrameFilter(
        int width,
        int height,
        int framesPerSecond)
    {
        if (framesPerSecond is not FramesPerSecond and not ExperimentalFramesPerSecond)
        {
            throw new ArgumentOutOfRangeException(nameof(framesPerSecond));
        }

        return
            $"fps={framesPerSecond},scale={width}:{height}:force_original_aspect_ratio=decrease," +
            $"pad={width}:{height}:(ow-iw)/2:(oh-ih)/2,setsar=1";
    }

    public async Task<byte[]> ReadFrameAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var frame = new byte[_frameSize];
        var offset = 0;
        var output = _process.StandardOutput.BaseStream;

        while (offset < frame.Length)
        {
            var read = await output.ReadAsync(
                frame.AsMemory(offset),
                cancellationToken);

            if (read == 0)
            {
                var error = await _errorOutput;
                throw new InvalidDataException(
                    string.IsNullOrWhiteSpace(error)
                        ? "El decodificador dejó de producir cuadros de video."
                        : error.Trim());
            }

            offset += read;
        }

        return frame;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
        }

        _process.Dispose();
    }
}
