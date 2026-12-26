using System.Buffers.Binary;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;

namespace PixelSigma;

internal static class HwInfoSharedMemoryReader
{
    private const string SharedMemoryName = @"Global\HWiNFO_SENS_SM2";
    private const string SharedMemoryMutexName = @"Global\HWiNFO_SM2_MUTEX";
    private const uint SharedMemorySignature = 0x53695748;
    private const int HeaderSizeV1 = 44;
    private const int HeaderSizeV2 = 48;
    private const int SensorBaseSize = 264;
    private const int ReadingBaseSize = 316;
    private const int SensorUtf8NameOffset = 264;
    private const int ReadingValueOffset = 284;
    private const int ReadingUtf8LabelOffset = 316;
    private const int TemperatureReadingType = 1;

    internal static (float? Value, string Source) ReadCpuTemperature()
    {
        try
        {
            using var mutex = Mutex.OpenExisting(SharedMemoryMutexName);
            var ownsMutex = false;

            try
            {
                try
                {
                    ownsMutex = mutex.WaitOne(TimeSpan.FromMilliseconds(100));
                }
                catch (AbandonedMutexException)
                {
                    ownsMutex = true;
                }

                if (!ownsMutex)
                {
                    return (null, "HWiNFO: memoria compartida ocupada");
                }

                using var mapping = MemoryMappedFile.OpenExisting(
                    SharedMemoryName,
                    MemoryMappedFileRights.Read);
                using var view = mapping.CreateViewAccessor(
                    0,
                    0,
                    MemoryMappedFileAccess.Read);

                if (view.Capacity is <= 0 or > int.MaxValue)
                {
                    throw new InvalidDataException("Tamaño de memoria compartida HWiNFO no válido.");
                }

                var data = new byte[(int)view.Capacity];
                if (view.ReadArray(0, data, 0, data.Length) != data.Length)
                {
                    throw new InvalidDataException("No se pudo leer completa la memoria compartida HWiNFO.");
                }

                var reading = ParseCpuTemperature(data);
                return reading.Value.HasValue
                    ? (reading.Value, $"HWiNFO · {reading.Name}")
                    : (null, "HWiNFO: sin temperatura CPU válida");
            }
            finally
            {
                if (ownsMutex)
                {
                    mutex.ReleaseMutex();
                }
            }
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return (null, "HWiNFO: monitoreo no activo");
        }
        catch (FileNotFoundException)
        {
            return (null, "HWiNFO: memoria compartida no disponible");
        }
        catch (UnauthorizedAccessException)
        {
            return (null, "HWiNFO: acceso denegado");
        }
    }

    private static (float? Value, string? Name) ParseCpuTemperature(byte[] data)
    {
        if (data.Length < HeaderSizeV1)
        {
            throw new InvalidDataException("La cabecera de memoria compartida HWiNFO está incompleta.");
        }

        if (ReadUInt32(data, 0) != SharedMemorySignature)
        {
            throw new InvalidDataException("La firma de memoria compartida HWiNFO no es válida.");
        }

        var version = ReadUInt32(data, 4);
        var revision = ReadUInt32(data, 8);
        if (version == 0)
        {
            throw new InvalidDataException("La versión de memoria compartida HWiNFO no es válida.");
        }

        var headerSize = revision >= 1 ? HeaderSizeV2 : HeaderSizeV1;
        if (data.Length < headerSize)
        {
            throw new InvalidDataException("La cabecera de memoria compartida HWiNFO está incompleta.");
        }

        var sensorOffset = ReadUInt32(data, 20);
        var sensorElementSize = ReadUInt32(data, 24);
        var sensorCount = ReadUInt32(data, 28);
        var readingOffset = ReadUInt32(data, 32);
        var readingElementSize = ReadUInt32(data, 36);
        var readingCount = ReadUInt32(data, 40);

        ValidateSection(
            data.Length,
            headerSize,
            sensorOffset,
            sensorElementSize,
            sensorCount,
            SensorBaseSize,
            "sensores");
        ValidateSection(
            data.Length,
            headerSize,
            readingOffset,
            readingElementSize,
            readingCount,
            ReadingBaseSize,
            "lecturas");

        var sensorNames = new string[sensorCount];
        for (var index = 0; index < sensorNames.Length; index++)
        {
            var offset = checked((int)(sensorOffset + (uint)index * sensorElementSize));
            var originalName = ReadString(data, offset + 8, 128);
            var userName = version >= 2 && sensorElementSize >= SensorUtf8NameOffset + 128
                ? ReadString(data, offset + SensorUtf8NameOffset, 128)
                : ReadString(data, offset + 136, 128);
            sensorNames[index] = string.IsNullOrWhiteSpace(originalName)
                ? userName
                : originalName;
        }

        var readings = new List<CpuTemperatureReading>();
        for (var index = 0u; index < readingCount; index++)
        {
            var offset = checked((int)(readingOffset + index * readingElementSize));
            if (ReadUInt32(data, offset) != TemperatureReadingType)
            {
                continue;
            }

            var sensorIndex = ReadUInt32(data, offset + 4);
            if (sensorIndex >= sensorNames.Length)
            {
                continue;
            }

            var label = ReadString(data, offset + 12, 128);
            if (string.IsNullOrWhiteSpace(label) &&
                version >= 2 &&
                readingElementSize >= ReadingUtf8LabelOffset + 128)
            {
                label = ReadString(data, offset + ReadingUtf8LabelOffset, 128);
            }

            var value = ReadDouble(data, offset + ReadingValueOffset);
            if (!double.IsFinite(value) || value is <= 0 or > 125)
            {
                continue;
            }

            readings.Add(new CpuTemperatureReading(
                sensorNames[sensorIndex],
                label,
                value));
        }

        var selected = readings
            .Where(IsCpuTemperature)
            .OrderBy(reading => GetTemperaturePriority(reading.Label))
            .ThenByDescending(reading => reading.Value)
            .FirstOrDefault();

        return selected is null
            ? (null, null)
            : ((float)selected.Value, selected.Label);
    }

    private static bool IsCpuTemperature(CpuTemperatureReading reading)
    {
        if (ContainsAny(reading.Label, "GPU", "GFX", "SOC"))
        {
            return false;
        }

        return ContainsAny(reading.Label, "CPU", "Core", "Tctl/Tdie") ||
            ContainsAny(reading.SensorName, "CPU", "Ryzen");
    }

    private static int GetTemperaturePriority(string label)
    {
        if (label.Contains("Tctl/Tdie", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (label.Contains("CPU Package", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        if (label.Contains("CPU Die", StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        if (label.Contains("Core", StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        return 4;
    }

    private static bool ContainsAny(string value, params string[] terms) =>
        terms.Any(term => value.Contains(term, StringComparison.OrdinalIgnoreCase));

    private static void ValidateSection(
        int dataLength,
        int headerSize,
        uint offset,
        uint elementSize,
        uint count,
        int minimumElementSize,
        string sectionName)
    {
        var end = (long)offset + (long)elementSize * count;
        if (offset < headerSize ||
            elementSize < minimumElementSize ||
            end > dataLength)
        {
            throw new InvalidDataException(
                $"La sección de {sectionName} de HWiNFO está fuera de rango.");
        }
    }

    private static uint ReadUInt32(byte[] data, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, sizeof(uint)));

    private static double ReadDouble(byte[] data, int offset) =>
        BitConverter.Int64BitsToDouble(
            BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(offset, sizeof(long))));

    private static string ReadString(byte[] data, int offset, int length)
    {
        var bytes = data.AsSpan(offset, length);
        var terminator = bytes.IndexOf((byte)0);
        if (terminator >= 0)
        {
            bytes = bytes[..terminator];
        }

        return Encoding.UTF8.GetString(bytes).Trim();
    }

    private sealed record CpuTemperatureReading(
        string SensorName,
        string Label,
        double Value);
}
