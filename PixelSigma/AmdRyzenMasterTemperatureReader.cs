using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace PixelSigma;

internal sealed class AmdRyzenMasterTemperatureReader : IDisposable
{
    private const int CpuDeviceType = 0;
    private const int PlatformInitSlot = 0;
    private const int PlatformUninitSlot = 1;
    private const int GetDeviceManagerSlot = 2;
    private const int DeviceInitSlot = 0;
    private const int DeviceUninitSlot = 1;
    private const int DeviceTypeSlot = 7;
    private const int CpuCoreCountSlot = 14;
    private const int CpuParametersSlot = 17;
    private static readonly Version MinimumSdkVersion = new(3, 1);

    private readonly object _gate = new();
    private IntPtr _deviceLibraryHandle;
    private IntPtr _platformLibraryHandle;
    private IntPtr _platformInstance;
    private IntPtr _cpuDevice;
    private PlatformUninitDelegate? _platformUninit;
    private DeviceUninitDelegate? _deviceUninit;
    private GetCpuParametersDelegate? _getCpuParameters;
    private long _lastQueryTimestamp;
    private float? _lastTemperature;
    private string _lastQueryStatus = "AMD Ryzen Master Monitoring SDK no instalado";
    private bool _loadAttempted;
    private bool _initialized;
    private bool _disposed;
    private string _status = "AMD Ryzen Master Monitoring SDK no instalado";

    public (float? Value, string Source) Read()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (!_loadAttempted)
            {
                LoadSdk();
            }

            if (!_initialized)
            {
                return (null, _status);
            }

            if (_lastQueryTimestamp != 0 &&
                Stopwatch.GetElapsedTime(_lastQueryTimestamp) < TimeSpan.FromSeconds(1))
            {
                return (_lastTemperature, _lastQueryStatus);
            }

            var parameters = new CpuParameters();
            var result = _getCpuParameters!(_cpuDevice, ref parameters);
            _lastQueryTimestamp = Stopwatch.GetTimestamp();

            var temperature = result == 0
                ? NormalizeTemperature(parameters.Temperature)
                : null;

            _lastTemperature = temperature;
            _lastQueryStatus = result != 0
                ? $"AMD Ryzen Master SDK: consulta falló ({result})"
                : temperature.HasValue
                    ? "AMD Ryzen Master SDK"
                    : "AMD Ryzen Master SDK: lectura de temperatura no válida";

            return (temperature, _lastQueryStatus);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                if (_cpuDevice != IntPtr.Zero)
                {
                    _deviceUninit!(_cpuDevice);
                    _cpuDevice = IntPtr.Zero;
                }
            }
            finally
            {
                try
                {
                    if (_platformInstance != IntPtr.Zero)
                    {
                        _platformUninit!(_platformInstance);
                        _platformInstance = IntPtr.Zero;
                    }
                }
                finally
                {
                    FreeLibraries();
                    _initialized = false;
                    _disposed = true;
                }
            }
        }
    }

    internal static float? NormalizeTemperature(double value) =>
        double.IsFinite(value) && value is > 0 and < 150
            ? (float)value
            : null;

    private void LoadSdk()
    {
        _loadAttempted = true;
        var sdkDirectory = FindSdkDirectory();
        if (sdkDirectory is null)
        {
            _status = "AMD Ryzen Master Monitoring SDK no instalado";
            return;
        }

        var binaryDirectory = Path.Combine(sdkDirectory, "bin");
        var devicePath = Path.Combine(binaryDirectory, "Device.dll");
        var platformPath = Path.Combine(binaryDirectory, "Platform.dll");

        if (!File.Exists(devicePath) || !File.Exists(platformPath))
        {
            _status = "AMD Ryzen Master SDK: faltan sus DLL de monitoreo";
            return;
        }

        var versionText = FileVersionInfo.GetVersionInfo(platformPath).FileVersion;
        if (!Version.TryParse(versionText, out var version) || version < MinimumSdkVersion)
        {
            _status = $"AMD Ryzen Master SDK incompatible: versión {versionText ?? "desconocida"}";
            return;
        }

        var company = FileVersionInfo.GetVersionInfo(platformPath).CompanyName;
        if (company?.Contains("Advanced Micro Devices", StringComparison.OrdinalIgnoreCase) != true &&
            company?.Contains("AMD", StringComparison.OrdinalIgnoreCase) != true)
        {
            _status = "AMD Ryzen Master SDK: el publicador de Platform.dll no coincide";
            return;
        }

        InitializeSdk(devicePath, platformPath);
    }

    private void InitializeSdk(string devicePath, string platformPath)
    {
        IntPtr deviceLibraryHandle = IntPtr.Zero;
        IntPtr platformLibraryHandle = IntPtr.Zero;
        IntPtr platformInstance = IntPtr.Zero;
        IntPtr cpuDevice = IntPtr.Zero;
        PlatformUninitDelegate? platformUninit = null;
        DeviceUninitDelegate? deviceUninit = null;
        var platformStarted = false;
        var cpuDeviceStarted = false;
        var keepLibraries = false;

        try
        {
            var assembly = typeof(AmdRyzenMasterTemperatureReader).Assembly;
            var searchPath = DllImportSearchPath.SafeDirectories |
                DllImportSearchPath.UseDllDirectoryForDependencies;

            deviceLibraryHandle = NativeLibrary.Load(devicePath, assembly, searchPath);
            platformLibraryHandle = NativeLibrary.Load(platformPath, assembly, searchPath);

            var getPlatform = Marshal.GetDelegateForFunctionPointer<GetPlatformDelegate>(
                NativeLibrary.GetExport(platformLibraryHandle, "GetPlatform"));
            platformInstance = getPlatform();
            if (platformInstance == IntPtr.Zero)
            {
                _status = "AMD Ryzen Master SDK: GetPlatform devolvió una instancia vacía";
                return;
            }

            platformUninit = GetVTableDelegate<PlatformUninitDelegate>(
                platformInstance,
                PlatformUninitSlot);
            var platformInit = GetVTableDelegate<PlatformInitDelegate>(
                platformInstance,
                PlatformInitSlot);

            if (platformInit(platformInstance, IntPtr.Zero, 1) == 0)
            {
                _status = "AMD Ryzen Master SDK: no pudo inicializarse (driver o plataforma)";
                return;
            }

            platformStarted = true;

            var getDeviceManager = GetVTableDelegate<GetDeviceManagerDelegate>(
                platformInstance,
                GetDeviceManagerSlot);
            var deviceManager = getDeviceManager(platformInstance);
            if (deviceManager == IntPtr.Zero)
            {
                _status = "AMD Ryzen Master SDK: no encontró el administrador de dispositivos";
                return;
            }

            if (!TryInitializeCpuDevice(
                    deviceManager,
                    out cpuDevice,
                    out deviceUninit))
            {
                _status = "AMD Ryzen Master SDK: no encontró un dispositivo CPU válido";
                return;
            }

            cpuDeviceStarted = true;
            var getCpuParameters = GetVTableDelegate<GetCpuParametersDelegate>(
                cpuDevice,
                CpuParametersSlot);

            _deviceLibraryHandle = deviceLibraryHandle;
            _platformLibraryHandle = platformLibraryHandle;
            _platformInstance = platformInstance;
            _cpuDevice = cpuDevice;
            _platformUninit = platformUninit;
            _deviceUninit = deviceUninit;
            _getCpuParameters = getCpuParameters;
            _initialized = true;
            _status = "AMD Ryzen Master SDK";
            _lastQueryStatus = _status;
            keepLibraries = true;
        }
        catch (Exception ex) when (
            ex is DllNotFoundException or
            BadImageFormatException or
            EntryPointNotFoundException or
            FileLoadException)
        {
            _status = $"AMD Ryzen Master SDK no disponible: {ex.Message}";
        }
        finally
        {
            if (!keepLibraries)
            {
                try
                {
                    if (cpuDeviceStarted)
                    {
                        deviceUninit!(cpuDevice);
                    }
                }
                finally
                {
                    try
                    {
                        if (platformStarted)
                        {
                            platformUninit!(platformInstance);
                        }
                    }
                    finally
                    {
                        if (platformLibraryHandle != IntPtr.Zero)
                        {
                            NativeLibrary.Free(platformLibraryHandle);
                        }

                        if (deviceLibraryHandle != IntPtr.Zero)
                        {
                            NativeLibrary.Free(deviceLibraryHandle);
                        }
                    }
                }
            }
        }
    }

    private static bool TryInitializeCpuDevice(
        IntPtr deviceManager,
        out IntPtr cpuDevice,
        out DeviceUninitDelegate? deviceUninit)
    {
        cpuDevice = IntPtr.Zero;
        deviceUninit = null;

        foreach (var slot in new[] { 2, 3 })
        {
            var getDevice = GetVTableDelegate<GetDeviceDelegate>(
                deviceManager,
                slot);
            var candidate = getDevice(deviceManager, CpuDeviceType, 0);
            if (candidate == IntPtr.Zero)
            {
                continue;
            }

            var initDevice = GetVTableDelegate<DeviceInitDelegate>(candidate, DeviceInitSlot);
            var getDeviceType = GetVTableDelegate<DeviceTypeDelegate>(candidate, DeviceTypeSlot);
            var getCoreCount = GetVTableDelegate<GetCoreCountDelegate>(candidate, CpuCoreCountSlot);
            var uninitDevice = GetVTableDelegate<DeviceUninitDelegate>(candidate, DeviceUninitSlot);

            if (initDevice(candidate, 0) == 0)
            {
                continue;
            }

            var coreCount = 0u;
            var validCpu = getDeviceType(candidate) == CpuDeviceType &&
                getCoreCount(candidate, ref coreCount) == 0 &&
                coreCount is > 0 and <= 256;

            if (validCpu)
            {
                cpuDevice = candidate;
                deviceUninit = uninitDevice;
                return true;
            }

            uninitDevice(candidate);
        }

        return false;
    }

    private static string? FindSdkDirectory()
    {
        var environmentPath = Environment.GetEnvironmentVariable("AMDRMMONITORSDKPATH");
        if (!string.IsNullOrWhiteSpace(environmentPath) && Directory.Exists(environmentPath))
        {
            return Path.GetFullPath(environmentPath);
        }

        using (var registry = RegistryKey.OpenBaseKey(
                   RegistryHive.LocalMachine,
                   RegistryView.Registry64))
        using (var sdkKey = registry.OpenSubKey(
                   @"SOFTWARE\AMD\RyzenMasterMonitoringSDK"))
        {
            var registryPath = sdkKey?.GetValue("InstallationPath") as string;
            if (!string.IsNullOrWhiteSpace(registryPath) && Directory.Exists(registryPath))
            {
                return Path.GetFullPath(registryPath);
            }
        }

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var candidates = new[]
        {
            Path.Combine(programFiles, "AMD", "RyzenMasterMonitoringSDK"),
            Path.Combine(programFiles, "AMD", "RyzenMaster"),
            Path.Combine(programFiles, "AMD", "CNext", "CNext")
        };

        foreach (var candidate in candidates)
        {
            var binaryDirectory = Path.Combine(candidate, "bin");
            if (File.Exists(Path.Combine(binaryDirectory, "Platform.dll")) &&
                File.Exists(Path.Combine(binaryDirectory, "Device.dll")))
            {
                return candidate;
            }
        }

        return null;
    }

    private static TDelegate GetVTableDelegate<TDelegate>(IntPtr instance, int slot)
        where TDelegate : Delegate
    {
        var vTable = Marshal.ReadIntPtr(instance);
        var function = Marshal.ReadIntPtr(vTable, slot * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<TDelegate>(function);
    }

    private void FreeLibraries()
    {
        if (_platformLibraryHandle != IntPtr.Zero)
        {
            NativeLibrary.Free(_platformLibraryHandle);
            _platformLibraryHandle = IntPtr.Zero;
        }

        if (_deviceLibraryHandle != IntPtr.Zero)
        {
            NativeLibrary.Free(_deviceLibraryHandle);
            _deviceLibraryHandle = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EffectiveFreqData
    {
        public uint Length;
        public IntPtr Frequency;
        public IntPtr State;
        public IntPtr CurrentFrequency;
        public IntPtr CurrentTemperature;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CpuParameters
    {
        public uint OcMode;
        public EffectiveFreqData FrequencyData;
        public double PeakCoreVoltage;
        public double PeakCoreVoltage1;
        public double SocVoltage;
        public double Temperature;
        public double AverageCoreVoltage;
        public double AverageCoreVoltage1;
        public double PeakSpeed;
        public float PptLimit;
        public float PptValue;
        public float TdcLimitVdd;
        public float TdcValueVdd;
        public float TdcValueVdd1;
        public float EdcLimitVdd;
        public float EdcValueVdd;
        public float EdcValueVdd1;
        public float ChtcLimit;
        public float FclkP0Frequency;
        public float CclkFmax;
        public float TdcLimitSoc;
        public float TdcValueSoc;
        public float EdcLimitSoc;
        public float EdcValueSoc;
        public float VddcrVddPower;
        public float VddcrSocPower;
        public float TdcLimitCcd;
        public float TdcValueCcd;
        public float EdcLimitCcd;
        public float EdcValueCcd;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr GetPlatformDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte PlatformInitDelegate(
        IntPtr platform,
        IntPtr boardVendor,
        byte cpuOnly);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte PlatformUninitDelegate(IntPtr platform);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr GetDeviceManagerDelegate(IntPtr platform);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr GetDeviceDelegate(
        IntPtr deviceManager,
        int deviceType,
        uint index);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte DeviceInitDelegate(IntPtr device, uint index);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte DeviceUninitDelegate(IntPtr device);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DeviceTypeDelegate(IntPtr device);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetCoreCountDelegate(IntPtr cpuDevice, ref uint coreCount);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetCpuParametersDelegate(IntPtr cpuDevice, ref CpuParameters parameters);
}
