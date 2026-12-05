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
///   - CPU (AMD Ryzen Zen 1-5 / Family 17h, 19h, 1Ah): Direct PawnIOLib.dll -> AMDFamily17.bin -> ioctl_read_smn(0x00059800)
///   - GPU (NVIDIA): Direct nvml.dll -> nvmlDeviceGetTemperature
/// Zero per-tick heap allocations and ~0.05 ms total read time.
/// </summary>
public sealed class HardwareMonitor : IDisposable
{
    private const uint SMN_THM_TCON_CUR_TMP = 0x00059800;
    private const uint F17H_TEMP_OFFSET_FLAG = 0x00080000;
    private const uint NVML_TEMPERATURE_GPU = 0;

    private readonly string _cpuName;
    private readonly List<SensorOption> _cpuOptions = [];
    private readonly List<SensorOption> _gpuOptions = [];
    private readonly List<(string Id, string Name, IntPtr Handle)> _nvmlDevices = [];

    // PawnIO native state (loaded dynamically from C:\Program Files\PawnIO\PawnIOLib.dll)
    private IntPtr _pawnLib;
    private IntPtr _pawnHandle;
    private PawnOpenFn? _pawnOpen;
    private PawnLoadFn? _pawnLoad;
    private PawnExecFn? _pawnExec;
    private PawnCloseFn? _pawnClose;
    private readonly ulong[] _pawnIn = new ulong[1];
    private readonly ulong[] _pawnOut = new ulong[1];

    // NVML native state (loaded dynamically from C:\Windows\System32\nvml.dll)
    private IntPtr _nvmlLib;
    private bool _nvmlInitialized;
    private NvmlShutdownFn? _nvmlShutdown;
    private NvmlGetTempFn? _nvmlGetTemp;

    private bool _disposed;

    public string? PreferredCpuSensorId { get; set; }
    public string? PreferredGpuSensorId { get; set; }

    public string? CpuDiagnostic { get; private set; }
    public string? GpuDiagnostic { get; private set; }

    public IReadOnlyList<SensorOption> CpuSensorOptions => _cpuOptions;
    public IReadOnlyList<SensorOption> GpuSensorOptions => _gpuOptions;

    public HardwareMonitor()
    {
        _cpuName = ReadCpuBrandName();
        InitPawnIo();
        InitNvml();
    }

    private static string ReadCpuBrandName()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (key?.GetValue("ProcessorNameString") is string raw && !string.IsNullOrWhiteSpace(raw))
            {
                string clean = raw.Trim();
                int idx = clean.IndexOf(" 16-Core", StringComparison.OrdinalIgnoreCase);
                if (idx < 0) idx = clean.IndexOf(" 12-Core", StringComparison.OrdinalIgnoreCase);
                if (idx < 0) idx = clean.IndexOf(" 8-Core", StringComparison.OrdinalIgnoreCase);
                if (idx < 0) idx = clean.IndexOf(" 6-Core", StringComparison.OrdinalIgnoreCase);
                if (idx > 0) clean = clean[..idx];
                return clean.Trim();
            }
        }
        catch
        {
            // Non-fatal
        }
        return "AMD Ryzen CPU";
    }

    private void InitPawnIo()
    {
        string? dllPath = ResolvePawnIoDllPath();
        if (dllPath is null || !NativeLibrary.TryLoad(dllPath, out _pawnLib))
        {
            CpuDiagnostic = "PawnIOLib.dll not found";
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

        byte[]? blob = LoadEmbeddedResource("FluxDisplay.Resources.AMDFamily17.bin");
        if (blob is null || blob.Length == 0)
        {
            CpuDiagnostic = "Embedded AMDFamily17.bin missing";
            ClosePawnHandle();
            return;
        }

        if (!_pawnLoad!(_pawnHandle, blob, (nuint)blob.Length))
        {
            int err = Marshal.GetLastWin32Error();
            CpuDiagnostic = $"PawnIO load AMDFamily17 failed (Win32 error {err})";
            ClosePawnHandle();
            return;
        }

        _cpuOptions.Add(new SensorOption("amd/tctl", $"{_cpuName} — Core (Tctl/Tdie)"));
        CpuDiagnostic = null;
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

    private void InitNvml()
    {
        string sysPath = Path.Combine(Environment.SystemDirectory, "nvml.dll");
        if (!NativeLibrary.TryLoad(File.Exists(sysPath) ? sysPath : "nvml.dll", out _nvmlLib))
        {
            GpuDiagnostic = "nvml.dll not found";
            return;
        }

        if (!TryBind(_nvmlLib, "nvmlInit_v2", out NvmlInitFn? init) ||
            !TryBind(_nvmlLib, "nvmlShutdown", out _nvmlShutdown) ||
            !TryBind(_nvmlLib, "nvmlDeviceGetCount_v2", out NvmlGetCountFn? getCount) ||
            !TryBind(_nvmlLib, "nvmlDeviceGetHandleByIndex_v2", out NvmlGetHandleFn? getHandle) ||
            !TryBind(_nvmlLib, "nvmlDeviceGetName", out NvmlGetNameFn? getName) ||
            !TryBind(_nvmlLib, "nvmlDeviceGetTemperature", out _nvmlGetTemp))
        {
            GpuDiagnostic = "nvml.dll missing expected exports";
            return;
        }

        if (init!() != 0)
        {
            GpuDiagnostic = "nvmlInit_v2 failed";
            return;
        }

        _nvmlInitialized = true;

        if (getCount!(out uint count) != 0 || count == 0)
        {
            GpuDiagnostic = "No NVIDIA GPU detected";
            return;
        }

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

            string id = $"nvml/{i}/core";
            string label = $"{gpuName} — GPU Core";
            _nvmlDevices.Add((id, label, dev));
            _gpuOptions.Add(new SensorOption(id, label));
        }

        GpuDiagnostic = null;
    }

    public TempReading ReadTemperatures()
    {
        if (_disposed)
            return new TempReading(null, null, "Stopped", "Stopped");

        float? cpuTemp = ReadAmdCpuTemp();
        string cpuName = _cpuOptions.Count > 0
            ? _cpuOptions[0].DisplayName
            : (CpuDiagnostic ?? "CPU sensor unavailable");

        float? gpuTemp = ReadNvmlGpuTemp(out string gpuName);

        return new TempReading(cpuTemp, gpuTemp, cpuName, gpuName);
    }

    private float? ReadAmdCpuTemp()
    {
        if (_pawnHandle == IntPtr.Zero || _pawnExec is null)
            return null;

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

    private float? ReadNvmlGpuTemp(out string sensorLabel)
    {
        if (_nvmlDevices.Count == 0 || _nvmlGetTemp is null)
        {
            sensorLabel = GpuDiagnostic ?? "GPU sensor unavailable";
            return null;
        }

        int idx = 0;
        if (!string.IsNullOrWhiteSpace(PreferredGpuSensorId))
        {
            for (int i = 0; i < _nvmlDevices.Count; i++)
            {
                if (string.Equals(_nvmlDevices[i].Id, PreferredGpuSensorId, StringComparison.OrdinalIgnoreCase))
                {
                    idx = i;
                    break;
                }
            }
        }

        var chosen = _nvmlDevices[idx];
        sensorLabel = chosen.Name;

        if (_nvmlGetTemp(chosen.Handle, NVML_TEMPERATURE_GPU, out uint tempC) == 0)
            return tempC;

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
    }

    #region Native Delegates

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

    #endregion
}
