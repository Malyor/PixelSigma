using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;

namespace PixelSigma;

public sealed class PersistentAppState
{
    public ThemeProject Project { get; set; } = ThemeProject.CreateDefault();
    public bool AutoSendEnabled { get; set; } = true;
    public bool StartWithWindows { get; set; } = true;
    public int SelectedTabIndex { get; set; }
    public int VideoFrameRate { get; set; } = VideoFrameDecoder.FramesPerSecond;
    public int VideoRotationIndex { get; set; }
    public double VideoBrightness { get; set; }
    public double VideoContrast { get; set; } = 1;
    public double VideoSaturation { get; set; } = 1;
    public string VideoEditorSourcePath { get; set; } = "";
    public double WindowWidth { get; set; } = 1480;
    public double WindowHeight { get; set; } = 920;
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public bool WindowMaximized { get; set; }
}

public static class AppStateStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true
    };

    public static string DefaultFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PixelSigma",
        "app-state.json");

    public static PersistentAppState Load() => Load(DefaultFilePath);

    public static PersistentAppState Load(string path)
    {
        if (!File.Exists(path))
        {
            return new PersistentAppState();
        }

        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<PersistentAppState>(json, Options)
            ?? throw new InvalidDataException("El archivo de estado está vacío.");
    }

    public static string Serialize(PersistentAppState state) =>
        JsonSerializer.Serialize(state, Options);

    public static void Save(PersistentAppState state) =>
        Save(DefaultFilePath, state);

    public static void Save(string path, PersistentAppState state)
    {
        var directory = Path.GetDirectoryName(path)
            ?? throw new ArgumentException("La ruta de estado no tiene una carpeta.", nameof(path));
        Directory.CreateDirectory(directory);

        var temporaryPath = path + ".tmp";
        var json = Serialize(state);
        using (var stream = new FileStream(
                   temporaryPath,
                   FileMode.Create,
                   FileAccess.Write,
                   FileShare.None))
        using (var writer = new StreamWriter(stream, Encoding.UTF8))
        {
            writer.Write(json);
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporaryPath, path, overwrite: true);
    }
}

internal static class WindowsStartupRegistration
{
    private const string TaskNamePrefix = "PixelSigma";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string EntryName = "PixelSigma";
    private const string StartupArguments = "--start-tray";

    public static bool IsEnabled()
    {
        var executablePath = Environment.ProcessPath;
        if (executablePath is null)
        {
            return false;
        }

        var query = RunSchtasks("/Query", "/TN", TaskName, "/XML");
        if (query.ExitCode != 0)
        {
            return false;
        }

        try
        {
            var document = XDocument.Parse(query.Output);
            var namespaceName = document.Root?.Name.Namespace ?? XNamespace.None;
            var exec = document
                .Descendants(namespaceName + "Exec")
                .FirstOrDefault();

            return string.Equals(
                       exec?.Element(namespaceName + "Command")?.Value,
                       executablePath,
                       StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(
                       exec?.Element(namespaceName + "Arguments")?.Value,
                       StartupArguments,
                       StringComparison.OrdinalIgnoreCase);
        }
        catch (XmlException)
        {
            return false;
        }
    }

    public static void SetEnabled(bool enabled)
    {
        if (enabled)
        {
            var executablePath = Environment.ProcessPath
                ?? throw new InvalidOperationException("No se encontró la ruta del ejecutable.");
            var create = RunSchtasks(
                "/Create",
                "/TN",
                TaskName,
                "/TR",
                BuildCommand(executablePath),
                "/SC",
                "ONLOGON",
                "/RL",
                "HIGHEST",
                "/IT",
                "/F");
            if (create.ExitCode != 0)
            {
                throw CreateSchtasksException("crear", create);
            }

            RemoveLegacyRegistryEntry();
            return;
        }

        var delete = RunSchtasks("/Delete", "/TN", TaskName, "/F");
        if (delete.ExitCode != 0 && delete.ExitCode != 1)
        {
            throw CreateSchtasksException("desactivar", delete);
        }

        RemoveLegacyRegistryEntry();
    }

    public static string BuildCommand(string executablePath) =>
        $"\"{executablePath}\" {StartupArguments}";

    private static string TaskName
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            var userId = identity.User?.Value ?? Environment.UserName;
            return $"{TaskNamePrefix}_{userId}";
        }
    }

    private static SchtasksResult RunSchtasks(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "schtasks.exe",
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("No se pudo iniciar el administrador de tareas.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();

        return new SchtasksResult(
            process.ExitCode,
            outputTask.GetAwaiter().GetResult(),
            errorTask.GetAwaiter().GetResult());
    }

    private static InvalidOperationException CreateSchtasksException(
        string action,
        SchtasksResult result)
    {
        var details = string.IsNullOrWhiteSpace(result.Error)
            ? result.Output
            : result.Error;
        return new InvalidOperationException(
            $"No se pudo {action} el inicio de Windows (código {result.ExitCode})." +
            (string.IsNullOrWhiteSpace(details) ? "" : $" {details.Trim()}"));
    }

    private static void RemoveLegacyRegistryEntry()
    {
        using var existingRunKey = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
        existingRunKey?.DeleteValue(EntryName, throwOnMissingValue: false);
    }

    private sealed record SchtasksResult(int ExitCode, string Output, string Error);
}
