using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace FluxDisplay;

public sealed record SensorOption(string Id, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public readonly record struct TempReading(
    float? CpuTempC,
    float? GpuTempC,
    string CpuSensorName,
    string GpuSensorName);

/// <summary>
/// Ultra-lightweight native hardware temperature reader with zero third-party DLL dependencies:
///   - CPU (AMD Ryzen Zen 1-5):  Direct PawnIOLib.dll -> AMDFamily17.bin -> ioctl_read_smn(0x00059800)
///   - CPU (Intel Core / Ultra): Direct PawnIOLib.dll -> IntelMSR.bin    -> ioctl_read_msr(0x1A2 / 0x1B1 / 0x19C)
///   - GPU (NVIDIA):             Direct nvml.dll      -> nvmlDeviceGetTemperature
///   - GPU (AMD Radeon):         Direct atiadlxx.dll  -> ADL2 PMLog / OverdriveN / Overdrive5
/// Holds last valid temperature across brief transient read misses (up to 5 ticks) to prevent display flicker.
/// </summary>
public sealed class HardwareMonitor : IDisposable
{
    // AMD Zen SMN constants
    private const uint SMN_THM_TCON_CUR_TMP = 0x00059800;
    private const uint F17H_TEMP_OFFSET_FLAG = 0x00080000;

    // Intel thermal MSR constants
    private const uint MSR_TEMPERATURE_TARGET = 0x1A2;
    private const uint IA32_PACKAGE_THERM_STATUS = 0x1B1;
    private const uint IA32_THERM_STATUS = 0x19C;

    // NVIDIA NVML constants
    private const uint NVML_TEMPERATURE_GPU = 0;

    // AMD ADL2 constants
    private const int ADL_OK = 0;
    private const int ADL_VENDOR_AMD = 0x1002;
    private const int ADL_MAX_PATH = 256;
    private const int ADL_PMLOG_MAX_SENSORS = 256;
    private const int ADL_PMLOG_TEMPERATURE_EDGE = 8;
    private const int ADL_PMLOG_TEMPERATURE_HOTSPOT = 27;
    private const int ADL_PMLOG_TEMPERATURE_SOC = 29;
    private const int ADL_ODN_TEMP_EDGE = 1;

    private const int MaxTransientMisses = 5;

    private enum CpuBackend { None, AmdSmn, IntelMsr }
    private enum GpuKind { NvidiaNvml, AmdAdl }

    private sealed record GpuDeviceEntry(
        string Id,
        string DisplayName,
        GpuKind Kind,
        bool IsDiscrete,
        IntPtr NvmlHandle,
        int AdlAdapterIndex);

    private readonly string _cpuName;
    private readonly string _cpuVendor;
    private readonly List<SensorOption> _cpuOptions = [];
    private readonly List<SensorOption> _gpuOptions = [];
    private readonly List<GpuDeviceEntry> _gpuDevices = [];

    // PawnIO native state (C:\Program Files\PawnIO\PawnIOLib.dll)
    private IntPtr _pawnLib;
    private IntPtr _pawnHandle;
    private CpuBackend _cpuBackend = CpuBackend.None;
    private float _intelTjMax = 100f;
    private PawnOpenFn? _pawnOpen;
    private PawnLoadFn? _pawnLoad;
    private PawnExecFn? _pawnExec;
    private PawnCloseFn? _pawnClose;
    private readonly ulong[] _pawnIn = new ulong[1];
    private readonly ulong[] _pawnOut = new ulong[1];

    // NVIDIA NVML native state (C:\Windows\System32\nvml.dll)
    private IntPtr _nvmlLib;
    private bool _nvmlInitialized;
    private NvmlShutdownFn? _nvmlShutdown;
    private NvmlGetTempFn? _nvmlGetTemp;

    // AMD ADL2 native state (C:\Windows\System32\atiadlxx.dll)
    private IntPtr _adlLib;
    private IntPtr _adlContext;
    private AdlAllocCallback? _adlAllocCallback; // Pin delegate for lifetime of ADL context
    private Adl2DestroyFn? _adlDestroy;
    private Adl2PmLogGetFn? _adlPmLogGet;
    private Adl2OdNTempGetFn? _adlOdNTempGet;
    private Adl2Od5TempGetFn? _adlOd5TempGet;
    private ADLPMLogDataOutput _pmLogBuf;

    // Transient glitch hold state
    private float? _lastGoodCpu;
    private int _cpuMissCount;
    private float? _lastGoodGpu;
    private int _gpuMissCount;

    private bool _disposed;

    public string? PreferredCpuSensorId { get; set; }
    public string? PreferredGpuSensorId { get; set; }

    public string? CpuDiagnostic { get; private set; }
    public string? GpuDiagnostic { get; private set; }

    public IReadOnlyList<SensorOption> CpuSensorOptions => _cpuOptions;
    public IReadOnlyList<SensorOption> GpuSensorOptions => _gpuOptions;

    public HardwareMonitor()
    {
        (_cpuVendor, _cpuName) = ReadCpuIdentity();
        InitPawnIo();
        InitNvml();
        InitAdl();

        // Sort discrete GPUs ahead of integrated GPUs so Auto always picks the discrete GPU first
        _gpuDevices.Sort((a, b) =>
        {
            int d = b.IsDiscrete.CompareTo(a.IsDiscrete);
            if (d != 0) return d;
            return a.Kind.CompareTo(b.Kind);
        });

        foreach (GpuDeviceEntry dev in _gpuDevices)
            _gpuOptions.Add(new SensorOption(dev.Id, dev.DisplayName));

        if (_gpuDevices.Count > 0)
            GpuDiagnostic = null;
    }

    private static (string vendor, string name) ReadCpuIdentity()
    {
        string vendor = string.Empty;
        string name = "CPU";
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (key?.GetValue("VendorIdentifier") is string v)
                vendor = v.Trim();

            if (key?.GetValue("ProcessorNameString") is string raw && !string.IsNullOrWhiteSpace(raw))
            {
                string clean = raw.Trim();
                foreach (string marker in new[] { " 32-Core", " 24-Core", " 16-Core", " 12-Core", " 8-Core", " 6-Core", " @", " with Radeon" })
                {
                    int idx = clean.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                    if (idx > 0)
                        clean = clean[..idx];
                }
                name = clean.Trim();
            }
        }
        catch
        {
            // Non-fatal
        }
        return (vendor, name);
    }

    #region CPU (PawnIO: AMD Ryzen + Intel Core)

    private void InitPawnIo()
    {
        string? dllPath = ResolvePawnIoDllPath();
        if (dllPath is null || !NativeLibrary.TryLoad(dllPath, out _pawnLib))
        {
            CpuDiagnostic = "Install PawnIO (pawnio.eu) for CPU temps";
            return;
        }

        if (!TryBind(_pawnLib, "pawnio_open_win32", out _pawnOpen) ||
            !TryBind(_pawnLib, "pawnio_load_win32", out _pawnLoad) ||
            !TryBind(_pawnLib, "pawnio_execute_win32", out _pawnExec) ||
            !TryBind(_pawnLib, "pawnio_close_win32", out _pawnClose))
        {
            CpuDiagnostic = "PawnIOLib.dll missing expected exports";
            return;
        }

        if (!_pawnOpen!(out _pawnHandle) || _pawnHandle == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            CpuDiagnostic = $"PawnIO open failed (Win32 error {err} — run as Administrator)";
            return;
        }

        bool isIntel = _cpuVendor.Contains("Intel", StringComparison.OrdinalIgnoreCase) ||
                       _cpuName.Contains("Intel", StringComparison.OrdinalIgnoreCase);

        if (isIntel)
        {
            byte[]? blob = LoadEmbeddedResource("FluxDisplay.Resources.IntelMSR.bin");
            if (blob is null || blob.Length == 0 || !_pawnLoad!(_pawnHandle, blob, (nuint)blob.Length))
            {
                int err = Marshal.GetLastWin32Error();
                CpuDiagnostic = $"PawnIO load IntelMSR failed (Win32 error {err})";
                ClosePawnHandle();
                return;
            }

            _cpuBackend = CpuBackend.IntelMsr;
            _intelTjMax = ReadIntelTjMax();
            _cpuOptions.Add(new SensorOption("intel/pkg", $"{_cpuName} — CPU Package"));
            CpuDiagnostic = null;
        }
        else
        {
            byte[]? blob = LoadEmbeddedResource("FluxDisplay.Resources.AMDFamily17.bin");
            if (blob is null || blob.Length == 0 || !_pawnLoad!(_pawnHandle, blob, (nuint)blob.Length))
            {
                int err = Marshal.GetLastWin32Error();
                CpuDiagnostic = $"PawnIO load AMDFamily17 failed (Win32 error {err})";
                ClosePawnHandle();
                return;
            }

            _cpuBackend = CpuBackend.AmdSmn;
            _cpuOptions.Add(new SensorOption("amd/tctl", $"{_cpuName} — Core (Tctl/Tdie)"));
            CpuDiagnostic = null;
        }
    }

    private float ReadIntelTjMax()
    {
        if (TryReadIntelMsr(MSR_TEMPERATURE_TARGET, out ulong val))
        {
            uint tj = (uint)((val >> 16) & 0xFF);
            if (tj is >= 60 and <= 125)
                return tj;
        }
        return 100f;
    }

    private bool TryReadIntelMsr(uint msr, out ulong value)
    {
        value = 0;
        if (_pawnHandle == IntPtr.Zero || _pawnExec is null)
            return false;

        _pawnIn[0] = msr;
        _pawnOut[0] = 0;
        if (_pawnExec(_pawnHandle, "ioctl_read_msr", _pawnIn, 1, _pawnOut, 1, out nuint ret) && ret >= 1)
        {
            value = _pawnOut[0];
            return true;
        }
        return false;
    }

    private float? ReadCpuTempRaw()
    {
        if (_pawnHandle == IntPtr.Zero || _pawnExec is null)
            return null;

        if (_cpuBackend == CpuBackend.AmdSmn)
        {
            _pawnIn[0] = SMN_THM_TCON_CUR_TMP;
            _pawnOut[0] = 0;

            if (!_pawnExec(_pawnHandle, "ioctl_read_smn", _pawnIn, 1, _pawnOut, 1, out nuint ret) || ret < 1)
                return null;

            uint raw = (uint)_pawnOut[0];
            if (raw == 0 || raw == 0xFFFFFFFF)
                return null;

            float temp = ((raw >> 21) & 0x7FFu) * 0.125f;
            if ((raw & F17H_TEMP_OFFSET_FLAG) != 0)
                temp -= 49.0f;

            return temp is >= -20f and <= 130f ? temp : null;
        }

        if (_cpuBackend == CpuBackend.IntelMsr)
        {
            // Prefer CPU Package thermal status (0x1B1), fallback to Core 0 thermal status (0x19C)
            if (TryReadIntelMsr(IA32_PACKAGE_THERM_STATUS, out ulong pkg) && (pkg & (1UL << 31)) != 0)
            {
                float temp = _intelTjMax - ((pkg >> 16) & 0x7Fu);
                if (temp is >= -20f and <= 130f)
                    return temp;
            }

            if (TryReadIntelMsr(IA32_THERM_STATUS, out ulong core) && (core & (1UL << 31)) != 0)
            {
                float temp = _intelTjMax - ((core >> 16) & 0x7Fu);
                if (temp is >= -20f and <= 130f)
                    return temp;
            }
        }

        return null;
    }

    private static string? ResolvePawnIoDllPath()
    {
        string defaultPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "PawnIO",
            "PawnIOLib.dll");
        if (File.Exists(defaultPath))
            return defaultPath;

        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");
            if (key?.GetValue("InstallLocation") is string dir)
            {
                string candidate = Path.Combine(dir, "PawnIOLib.dll");
                if (File.Exists(candidate))
                    return candidate;
            }
        }
        catch
        {
            // Ignore
        }

        return "PawnIOLib.dll";
    }

    private static byte[]? LoadEmbeddedResource(string resourceName)
    {
        using Stream? s = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName);
        if (s is null) return null;
        byte[] data = new byte[s.Length];
        int offset = 0;
        while (offset < data.Length)
        {
            int read = s.Read(data, offset, data.Length - offset);
            if (read == 0) break;
            offset += read;
        }
        return data;
    }

    #endregion

    #region GPU — NVIDIA (nvml.dll)

    private void InitNvml()
    {
        string sysPath = Path.Combine(Environment.SystemDirectory, "nvml.dll");
        if (!NativeLibrary.TryLoad(File.Exists(sysPath) ? sysPath : "nvml.dll", out _nvmlLib))
        {
            GpuDiagnostic ??= "No NVIDIA/AMD GPU driver library found";
            return;
        }

        if (!TryBind(_nvmlLib, "nvmlInit_v2", out NvmlInitFn? init) ||
            !TryBind(_nvmlLib, "nvmlShutdown", out _nvmlShutdown) ||
            !TryBind(_nvmlLib, "nvmlDeviceGetCount_v2", out NvmlGetCountFn? getCount) ||
            !TryBind(_nvmlLib, "nvmlDeviceGetHandleByIndex_v2", out NvmlGetHandleFn? getHandle) ||
            !TryBind(_nvmlLib, "nvmlDeviceGetName", out NvmlGetNameFn? getName) ||
            !TryBind(_nvmlLib, "nvmlDeviceGetTemperature", out _nvmlGetTemp))
        {
            return;
        }

        if (init!() != 0)
            return;

        _nvmlInitialized = true;

        if (getCount!(out uint count) != 0 || count == 0)
            return;

        byte[] nameBuf = new byte[96];
        for (uint i = 0; i < count; i++)
        {
            if (getHandle!(i, out IntPtr dev) != 0 || dev == IntPtr.Zero)
                continue;

            string gpuName = $"NVIDIA GPU #{i}";
            Array.Clear(nameBuf);
            if (getName!(dev, nameBuf, (uint)nameBuf.Length) == 0)
            {
                int nul = Array.IndexOf(nameBuf, (byte)0);
                gpuName = Encoding.ASCII.GetString(nameBuf, 0, nul >= 0 ? nul : nameBuf.Length).Trim();
            }

            _gpuDevices.Add(new GpuDeviceEntry(
                $"nvml/{i}/core",
                $"{gpuName} — GPU Core",
                GpuKind.NvidiaNvml,
                IsDiscrete: true,
                NvmlHandle: dev,
                AdlAdapterIndex: -1));
        }
    }

    #endregion

    #region GPU — AMD Radeon (atiadlxx.dll / ADL2)

    private void InitAdl()
    {
        string sysPath = Path.Combine(Environment.SystemDirectory, "atiadlxx.dll");
        if (!NativeLibrary.TryLoad(File.Exists(sysPath) ? sysPath : "atiadlxx.dll", out _adlLib))
            return;

        if (!TryBind(_adlLib, "ADL2_Main_Control_Create", out Adl2CreateFn? create) ||
            !TryBind(_adlLib, "ADL2_Main_Control_Destroy", out _adlDestroy) ||
            !TryBind(_adlLib, "ADL2_Adapter_NumberOfAdapters_Get", out Adl2NumAdaptersFn? getNum) ||
            !TryBind(_adlLib, "ADL2_Adapter_AdapterInfo_Get", out Adl2AdapterInfoGetFn? getInfos))
        {
            return;
        }

        // Optional temperature endpoints (driver/generation dependent)
        TryBind(_adlLib, "ADL2_New_QueryPMLogData_Get", out _adlPmLogGet);
        TryBind(_adlLib, "ADL2_OverdriveN_Temperature_Get", out _adlOdNTempGet);
        TryBind(_adlLib, "ADL2_Overdrive5_Temperature_Get", out _adlOd5TempGet);

        if (_adlPmLogGet is null && _adlOdNTempGet is null && _adlOd5TempGet is null)
            return;

        _adlAllocCallback = static size => Marshal.AllocHGlobal(size);

        if (create!(_adlAllocCallback, 1, out _adlContext) != ADL_OK || _adlContext == IntPtr.Zero)
            return;

        if (getNum!(_adlContext, out int numAdapters) != ADL_OK || numAdapters <= 0)
            return;

        int infoSize = Marshal.SizeOf<ADLAdapterInfo>();
        int totalBytes = infoSize * numAdapters;
        IntPtr buffer = Marshal.AllocHGlobal(totalBytes);
        try
        {
            // Zero buffer before native call
            for (int i = 0; i < totalBytes; i += 8)
            {
                if (i + 8 <= totalBytes)
                    Marshal.WriteInt64(buffer, i, 0);
                else
                    Marshal.WriteByte(buffer, i, 0);
            }

            if (getInfos!(_adlContext, buffer, totalBytes) != ADL_OK)
                return;

            _pmLogBuf = new ADLPMLogDataOutput
            {
                size = Marshal.SizeOf<ADLPMLogDataOutput>(),
                sensors = new ADLSingleSensorData[ADL_PMLOG_MAX_SENSORS]
            };

            var seenBusDev = new HashSet<(int bus, int dev)>();
            for (int i = 0; i < numAdapters; i++)
            {
                var info = Marshal.PtrToStructure<ADLAdapterInfo>(IntPtr.Add(buffer, i * infoSize));
                if (info.VendorID != ADL_VENDOR_AMD)
                    continue;

                if (!seenBusDev.Add((info.BusNumber, info.DeviceNumber)))
                    continue;

                string adapterName = string.IsNullOrWhiteSpace(info.AdapterName)
                    ? $"AMD Radeon GPU #{info.AdapterIndex}"
                    : info.AdapterName.Trim();

                // Verify we can actually read a temperature from this AMD adapter before listing it
                if (!ReadAdlGpuTempRaw(info.AdapterIndex).HasValue)
                    continue;

                bool isDiscrete =
                    !adapterName.Equals("AMD Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase) &&
                    !adapterName.Equals("AMD Radeon Graphics", StringComparison.OrdinalIgnoreCase) &&
                    !adapterName.Contains("Vega ", StringComparison.OrdinalIgnoreCase);

                _gpuDevices.Add(new GpuDeviceEntry(
                    $"adl/{info.BusNumber}:{info.DeviceNumber}/edge",
                    $"{adapterName} — GPU Core",
                    GpuKind.AmdAdl,
                    IsDiscrete: isDiscrete,
                    NvmlHandle: IntPtr.Zero,
                    AdlAdapterIndex: info.AdapterIndex));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private float? ReadAdlGpuTempRaw(int adapterIndex)
    {
        if (_adlContext == IntPtr.Zero)
            return null;

        // 1. Modern RDNA 1 / 2 / 3 / 4 via PMLog
        if (_adlPmLogGet is not null)
        {
            _pmLogBuf.size = Marshal.SizeOf<ADLPMLogDataOutput>();
            if (_adlPmLogGet(_adlContext, adapterIndex, ref _pmLogBuf) == ADL_OK && _pmLogBuf.sensors is not null)
            {
                foreach (int slot in new[] { ADL_PMLOG_TEMPERATURE_EDGE, ADL_PMLOG_TEMPERATURE_HOTSPOT, ADL_PMLOG_TEMPERATURE_SOC })
                {
                    if (slot < _pmLogBuf.sensors.Length && _pmLogBuf.sensors[slot].supported != 0)
                    {
                        int val = _pmLogBuf.sensors[slot].value;
                        if (val is > 0 and < 150)
                            return val;
                    }
                }
            }
        }

        // 2. Polaris / Vega / RDNA via OverdriveN (milli-degrees C)
        if (_adlOdNTempGet is not null &&
            _adlOdNTempGet(_adlContext, adapterIndex, ADL_ODN_TEMP_EDGE, out int odnMilli) == ADL_OK &&
            odnMilli > 0)
        {
            float c = odnMilli / 1000f;
            if (c is > 0f and < 150f)
                return c;
        }

        // 3. Legacy GCN via Overdrive5 (milli-degrees C)
        if (_adlOd5TempGet is not null)
        {
            var t = new ADLTemperature { Size = Marshal.SizeOf<ADLTemperature>() };
            if (_adlOd5TempGet(_adlContext, adapterIndex, 0, ref t) == ADL_OK && t.Temperature > 0)
            {
                float c = t.Temperature / 1000f;
                if (c is > 0f and < 150f)
                    return c;
            }
        }

        return null;
    }

    #endregion

    public TempReading ReadTemperatures()
    {
        if (_disposed)
            return new TempReading(null, null, "Stopped", "Stopped");

        float? rawCpu = ReadCpuTempRaw();
        float? cpuTemp = ApplyGlitchHold(rawCpu, ref _lastGoodCpu, ref _cpuMissCount);
        string cpuName = _cpuOptions.Count > 0
            ? _cpuOptions[0].DisplayName
            : (CpuDiagnostic ?? "CPU sensor unavailable");

        float? rawGpu = ReadGpuTempRaw(out string gpuName);
        float? gpuTemp = ApplyGlitchHold(rawGpu, ref _lastGoodGpu, ref _gpuMissCount);

        return new TempReading(cpuTemp, gpuTemp, cpuName, gpuName);
    }

    private static float? ApplyGlitchHold(float? current, ref float? lastGood, ref int missCount)
    {
        if (current.HasValue && current.Value > 0f)
        {
            lastGood = current.Value;
            missCount = 0;
            return current.Value;
        }

        if (lastGood.HasValue && missCount < MaxTransientMisses)
        {
            missCount++;
            return lastGood.Value;
        }

        return null;
    }

    private float? ReadGpuTempRaw(out string sensorLabel)
    {
        if (_gpuDevices.Count == 0)
        {
            sensorLabel = GpuDiagnostic ?? "GPU sensor unavailable";
            return null;
        }

        int idx = 0;
        if (!string.IsNullOrWhiteSpace(PreferredGpuSensorId))
        {
            for (int i = 0; i < _gpuDevices.Count; i++)
            {
                if (string.Equals(_gpuDevices[i].Id, PreferredGpuSensorId, StringComparison.OrdinalIgnoreCase))
                {
                    idx = i;
                    break;
                }
            }
        }

        GpuDeviceEntry chosen = _gpuDevices[idx];
        sensorLabel = chosen.DisplayName;

        if (chosen.Kind == GpuKind.NvidiaNvml && _nvmlGetTemp is not null)
        {
            if (_nvmlGetTemp(chosen.NvmlHandle, NVML_TEMPERATURE_GPU, out uint tempC) == 0 && tempC > 0)
                return tempC;
            return null;
        }

        if (chosen.Kind == GpuKind.AmdAdl)
        {
            return ReadAdlGpuTempRaw(chosen.AdlAdapterIndex);
        }

        return null;
    }

    private static bool TryBind<TDelegate>(IntPtr lib, string exportName, out TDelegate? del)
        where TDelegate : Delegate
    {
        if (NativeLibrary.TryGetExport(lib, exportName, out IntPtr addr))
        {
            del = Marshal.GetDelegateForFunctionPointer<TDelegate>(addr);
            return true;
        }
        del = null;
        return false;
    }

    private void ClosePawnHandle()
    {
        if (_pawnHandle != IntPtr.Zero && _pawnClose is not null)
        {
            _pawnClose(_pawnHandle);
            _pawnHandle = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        ClosePawnHandle();
        if (_pawnLib != IntPtr.Zero)
        {
            NativeLibrary.Free(_pawnLib);
            _pawnLib = IntPtr.Zero;
        }

        if (_nvmlInitialized && _nvmlShutdown is not null)
        {
            _nvmlShutdown();
            _nvmlInitialized = false;
        }
        if (_nvmlLib != IntPtr.Zero)
        {
            NativeLibrary.Free(_nvmlLib);
            _nvmlLib = IntPtr.Zero;
        }

        if (_adlContext != IntPtr.Zero && _adlDestroy is not null)
        {
            _adlDestroy(_adlContext);
            _adlContext = IntPtr.Zero;
        }
        if (_adlLib != IntPtr.Zero)
        {
            NativeLibrary.Free(_adlLib);
            _adlLib = IntPtr.Zero;
        }
    }

    #region Native Structs & Delegates

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct ADLAdapterInfo
    {
        public int Size;
        public int AdapterIndex;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_PATH)]
        public string UDID;
        public int BusNumber;
        public int DeviceNumber;
        public int FunctionNumber;
        public int VendorID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_PATH)]
        public string AdapterName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_PATH)]
        public string DisplayName;
        public int Present;
        public int Exist;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_PATH)]
        public string DriverPath;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_PATH)]
        public string DriverPathExt;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_PATH)]
        public string PNPString;
        public int OSDisplayIndex;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ADLSingleSensorData
    {
        public int supported;
        public int value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ADLPMLogDataOutput
    {
        public int size;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = ADL_PMLOG_MAX_SENSORS)]
        public ADLSingleSensorData[] sensors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ADLTemperature
    {
        public int Size;
        public int Temperature;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool PawnOpenFn(out IntPtr handle);

    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool PawnLoadFn(IntPtr handle, byte[] blob, nuint size);

    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true, CharSet = CharSet.Ansi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool PawnExecFn(
        IntPtr handle,
        string name,
        ulong[] input,
        nuint inSize,
        ulong[] output,
        nuint outSize,
        out nuint returnSize);

    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool PawnCloseFn(IntPtr handle);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlInitFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlShutdownFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlGetCountFn(out uint deviceCount);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlGetHandleFn(uint index, out IntPtr device);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlGetNameFn(IntPtr device, byte[] name, uint length);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlGetTempFn(IntPtr device, uint sensorType, out uint temp);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr AdlAllocCallback(int size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2CreateFn(AdlAllocCallback alloc, int enumConnectedAdapters, out IntPtr context);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2DestroyFn(IntPtr context);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2NumAdaptersFn(IntPtr context, out int numAdapters);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2AdapterInfoGetFn(IntPtr context, IntPtr infoBuffer, int inputSize);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2PmLogGetFn(IntPtr context, int adapterIndex, ref ADLPMLogDataOutput output);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2OdNTempGetFn(IntPtr context, int adapterIndex, int tempType, out int tempMilliC);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2Od5TempGetFn(IntPtr context, int adapterIndex, int thermalControllerIndex, ref ADLTemperature temp);

    #endregion
}
