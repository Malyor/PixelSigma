using System.Globalization;
using LibreHardwareMonitor.Hardware;
using System.IO;
using System.Management;

namespace PixelSigma;

public sealed record SensorSnapshot(
    float? CpuTemperature,
    float? CpuUsage,
    float? GpuTemperature,
    float? GpuUsage,
    float? CpuClock,
    float? RamUsage,
    float? DiskTemperature,
    float? DiskSpaceUsed,
    float? DiskActivity,
    string CpuTemperatureSource,
    string CpuClockSource,
    string GpuTemperatureSource,
    string DiskTemperatureSource,
    string SystemDrive)
{
    public float? ScreenFps { get; init; }

    public static SensorSnapshot Empty { get; } =
        new(
            null, null, null, null, null, null, null, null, null,
            "Sin datos", "Sin datos", "Sin datos", "Sin datos", "—");
}

public sealed class SensorService : IDisposable
{
    private readonly Computer _computer;
    private readonly AmdRyzenMasterTemperatureReader _amdTemperatureReader = new();

    public SensorService()
    {
        _computer = new Computer
        {
            IsCpuEnabled = true,
            IsGpuEnabled = true,
            IsMemoryEnabled = true,
            IsMotherboardEnabled = true,
            IsStorageEnabled = true
        };

        _computer.Open();
    }

    public SensorSnapshot Read()
    {
        _computer.Accept(new UpdateVisitor());

        var cpu = FindHardware(HardwareType.Cpu);
        var gpu = FindHardware(
            HardwareType.GpuNvidia,
            HardwareType.GpuAmd,
            HardwareType.GpuIntel);
        var memory = FindHardware(HardwareType.Memory);
        var storage = FindHardware(HardwareType.Storage);

        var cpuTemperatures = cpu?.Sensors
            .Where(sensor => sensor.SensorType == SensorType.Temperature)
            .Select(sensor => (sensor.Name, sensor.Value))
            ?? Enumerable.Empty<(string Name, float? Value)>();
        var amdTemperature = _amdTemperatureReader.Read();
        var hwInfoTemperature = amdTemperature.Value.HasValue
            ? (Value: (float?)null, Source: string.Empty)
            : HwInfoSharedMemoryReader.ReadCpuTemperature();
        var monitoredCpuTemperature = SelectCpuTemperature(cpuTemperatures);
        (float? Value, string? Name) cpuTemperature;
        string cpuTemperatureSource;

        if (amdTemperature.Value.HasValue)
        {
            cpuTemperature = (amdTemperature.Value, amdTemperature.Source);
            cpuTemperatureSource = amdTemperature.Source;
        }
        else if (hwInfoTemperature.Value.HasValue)
        {
            cpuTemperature = (hwInfoTemperature.Value, hwInfoTemperature.Source);
            cpuTemperatureSource = hwInfoTemperature.Source;
        }
        else
        {
            cpuTemperature = monitoredCpuTemperature;
            cpuTemperatureSource =
                $"{monitoredCpuTemperature.Name ?? "Sin sensor"} · {amdTemperature.Source}; {hwInfoTemperature.Source}";
        }

        var gpuTemperature = gpu?.Sensors.FirstOrDefault(IsGpuTemperature);
        var cpuUsage = cpu?.Sensors.FirstOrDefault(IsCpuUsage);
        var gpuUsage = gpu?.Sensors.FirstOrDefault(IsGpuUsage);
        var cpuClockSensor = cpu?.Sensors.FirstOrDefault(IsCpuClock);
        var cpuClock = cpuClockSensor?.Value ?? ReadWindowsCpuClock();
        var ramUsage = memory?.Sensors.FirstOrDefault(IsMemoryUsage);
        var diskTemperature = storage?.Sensors.FirstOrDefault(IsStorageTemperature);
        var diskActivity = storage?.Sensors.FirstOrDefault(IsStorageActivity);
        var (diskSpaceUsed, systemDrive) = ReadSystemDriveUsage();

        return new SensorSnapshot(
            cpuTemperature.Value,
            cpuUsage?.Value,
            gpuTemperature?.Value,
            gpuUsage?.Value,
            cpuClock,
            ramUsage?.Value,
            diskTemperature?.Value,
            diskSpaceUsed,
            diskActivity?.Value,
            cpuTemperatureSource,
            cpuClockSensor?.Name ?? (cpuClock.HasValue ? "Windows (estimado)" : "Sin lectura válida"),
            gpuTemperature?.Name ?? "Sin sensor",
            diskTemperature?.Name ?? "Sin sensor",
            systemDrive);
    }

    public void Dispose()
    {
        try
        {
            _amdTemperatureReader.Dispose();
        }
        finally
        {
            _computer.Close();
        }
    }

    private IHardware? FindHardware(params HardwareType[] types)
    {
        foreach (var hardware in _computer.Hardware)
        {
            var match = FindHardware(hardware, types);
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    private static IHardware? FindHardware(IHardware hardware, params HardwareType[] types)
    {
        if (types.Contains(hardware.HardwareType))
        {
            return hardware;
        }

        foreach (var subHardware in hardware.SubHardware)
        {
            var match = FindHardware(subHardware, types);
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    private static (float? Value, string? Name) SelectCpuTemperature(
        IEnumerable<(string Name, float? Value)> temperatures)
    {
        var available = temperatures.Where(sensor => sensor.Value is > 0).ToArray();
        var cpuPackage = available.FirstOrDefault(sensor =>
            sensor.Name.Contains("Package", StringComparison.OrdinalIgnoreCase));
        if (cpuPackage.Value.HasValue)
        {
            return (cpuPackage.Value, cpuPackage.Name);
        }

        var cpuCore = available
            .Where(sensor =>
                sensor.Name.Contains("Core", StringComparison.OrdinalIgnoreCase) ||
                sensor.Name.Contains("CPU", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(sensor => sensor.Value)
            .FirstOrDefault();

        if (cpuCore.Value.HasValue)
        {
            return (cpuCore.Value, cpuCore.Name);
        }

        var anyCpuTemperature = available
            .OrderByDescending(sensor => sensor.Value)
            .FirstOrDefault();
        if (anyCpuTemperature.Value.HasValue)
        {
            return (anyCpuTemperature.Value, anyCpuTemperature.Name);
        }

        var unavailableSensor = temperatures.FirstOrDefault(sensor =>
            sensor.Name.Contains("Package", StringComparison.OrdinalIgnoreCase) ||
            sensor.Name.Contains("Core", StringComparison.OrdinalIgnoreCase) ||
            sensor.Name.Contains("CPU", StringComparison.OrdinalIgnoreCase));

        if (unavailableSensor.Name is null)
        {
            return (null, null);
        }

        var reason = unavailableSensor.Value.HasValue
            ? $"{unavailableSensor.Value.Value.ToString("F1", CultureInfo.InvariantCulture)} °C; lectura inválida"
            : "sin lectura";
        return (null, $"{unavailableSensor.Name} ({reason})");
    }

    private static float? ReadWindowsCpuClock()
    {
        using var searcher = new ManagementObjectSearcher(
            "SELECT Name, ProcessorFrequency, PercentProcessorPerformance " +
            "FROM Win32_PerfFormattedData_Counters_ProcessorInformation");
        using var processors = searcher.Get();
        var readings = new List<(float? Frequency, float? Performance)>();

        foreach (ManagementObject processor in processors)
        {
            using (processor)
            {
                var name = Convert.ToString(processor["Name"], CultureInfo.InvariantCulture);
                if (name?.EndsWith("_Total", StringComparison.OrdinalIgnoreCase) == true)
                {
                    continue;
                }

                readings.Add((
                    ReadCounterValue(processor["ProcessorFrequency"]),
                    ReadCounterValue(processor["PercentProcessorPerformance"])));
            }
        }

        return AverageEffectiveCpuClock(readings);
    }

    private static float? ReadCounterValue(object? value)
    {
        var text = Convert.ToString(value, CultureInfo.InvariantCulture);
        return float.TryParse(
                text,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var parsed) && float.IsFinite(parsed)
            ? parsed
            : null;
    }

    private static float? AverageEffectiveCpuClock(
        IEnumerable<(float? Frequency, float? Performance)> readings)
    {
        var frequencies = readings
            .Where(reading =>
                reading.Frequency is > 0 &&
                reading.Performance is > 0)
            .Select(reading =>
                reading.Frequency.GetValueOrDefault() *
                reading.Performance.GetValueOrDefault() / 100f)
            .ToArray();

        return frequencies.Length == 0 ? null : frequencies.Average();
    }

    private static bool IsGpuTemperature(ISensor sensor) =>
        sensor.SensorType == SensorType.Temperature &&
        (sensor.Name.Contains("Core", StringComparison.OrdinalIgnoreCase) ||
         sensor.Name.Contains("GPU", StringComparison.OrdinalIgnoreCase));

    private static bool IsCpuUsage(ISensor sensor) =>
        sensor.SensorType == SensorType.Load &&
        (sensor.Name.Contains("CPU Total", StringComparison.OrdinalIgnoreCase) ||
         sensor.Name.Contains("Total", StringComparison.OrdinalIgnoreCase));

    private static bool IsGpuUsage(ISensor sensor) =>
        sensor.SensorType == SensorType.Load &&
        (sensor.Name.Contains("GPU Core", StringComparison.OrdinalIgnoreCase) ||
         sensor.Name.Contains("Core", StringComparison.OrdinalIgnoreCase) ||
         sensor.Name.Contains("Total", StringComparison.OrdinalIgnoreCase));

    private static bool IsCpuClock(ISensor sensor) =>
        sensor.SensorType == SensorType.Clock &&
        sensor.Value is > 0 &&
        float.IsFinite(sensor.Value.Value) &&
        (sensor.Name.Contains("CPU", StringComparison.OrdinalIgnoreCase) ||
         sensor.Name.Contains("Core", StringComparison.OrdinalIgnoreCase));

    private static bool IsMemoryUsage(ISensor sensor) =>
        sensor.SensorType == SensorType.Load &&
        sensor.Name.Contains("Memory", StringComparison.OrdinalIgnoreCase);

    private static bool IsStorageTemperature(ISensor sensor) =>
        sensor.SensorType == SensorType.Temperature && sensor.Value is > 0;

    private static bool IsStorageActivity(ISensor sensor) =>
        sensor.SensorType == SensorType.Load && sensor.Value.HasValue;

    private static (float? UsedPercentage, string DriveName) ReadSystemDriveUsage()
    {
        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory);
        var drive = DriveInfo.GetDrives().FirstOrDefault(candidate =>
            candidate.IsReady &&
            candidate.DriveType == DriveType.Fixed &&
            string.Equals(candidate.Name, systemRoot, StringComparison.OrdinalIgnoreCase));

        if (drive is null || drive.TotalSize <= 0)
        {
            return (null, "Sin unidad");
        }

        var usedPercentage =
            (float)((drive.TotalSize - drive.AvailableFreeSpace) * 100d / drive.TotalSize);
        return (usedPercentage, drive.Name.TrimEnd('\\'));
    }

    private sealed class UpdateVisitor : IVisitor
    {
        public void VisitComputer(IComputer computer)
        {
            foreach (var hardware in computer.Hardware)
            {
                hardware.Accept(this);
            }
        }

        public void VisitHardware(IHardware hardware)
        {
            hardware.Update();

            foreach (var subHardware in hardware.SubHardware)
            {
                subHardware.Accept(this);
            }
        }

        public void VisitSensor(ISensor sensor)
        {
        }

        public void VisitParameter(IParameter parameter)
        {
        }
    }
}
