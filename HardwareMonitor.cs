using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace FluxDisplay;

public readonly struct TempReading
{
    public readonly float? Cpu;
    public readonly float? Gpu;
    public TempReading(float? cpu, float? gpu) { Cpu = cpu; Gpu = gpu; }
}

/// <summary>A GPU we can read; <see cref="Read"/> returns degrees C or null.</summary>
public sealed class GpuDevice
{
    public readonly string Id;
    public readonly string Name;
    public readonly bool Discrete;
    public readonly Func<float?> Read;

    public GpuDevice(string id, string name, bool discrete, Func<float?> read)
    {
        Id = id; Name = name; Discrete = discrete; Read = read;
    }
}

/// <summary>
/// Reads CPU and GPU temperature straight from the installed drivers, at the finest resolution each offers:
///   AMD Ryzen   PawnIO, SMN 0x59800            0.125 C steps
///   Intel Core  PawnIO, thermal status MSRs    1 C steps (hardware limit)
///   NVIDIA      nvapi64.dll thermal sensors    1/256 C steps (NVML only reports whole degrees)
///   AMD Radeon  atiadlxx.dll (ADL2)            1 C steps on RDNA, finer on some older cards
/// Short read failures (up to 5 ticks) repeat the last value so the case display does not flicker.
/// </summary>
public sealed class HardwareMonitor : IDisposable
{
    private const int MaxMisses = 5;

    private readonly List<GpuDevice> _gpus = new();
    private Func<float?>? _readCpu;
    private Hold _cpuHold, _gpuHold;

    public string CpuName { get; private set; } = "CPU";
    /// <summary>Why CPU temperature is unavailable, or null when it works.</summary>
    public string? CpuProblem { get; private set; }
    public bool PawnIoMissing { get; private set; }
    public IReadOnlyList<GpuDevice> Gpus => _gpus;
    /// <summary>Null picks the first discrete GPU.</summary>
    public string? PreferredGpuId { get; set; }

    public GpuDevice? ActiveGpu =>
        _gpus.Find(g => g.Id == PreferredGpuId) ?? (_gpus.Count > 0 ? _gpus[0] : null);

    public HardwareMonitor()
    {
        InitCpu();
        InitNvidia();
        InitRadeon();
        // Stable: discrete cards first, otherwise driver order
        var integrated = _gpus.FindAll(g => !g.Discrete);
        _gpus.RemoveAll(g => !g.Discrete);
        _gpus.AddRange(integrated);
    }

    public TempReading Read() => new(_cpuHold.Apply(_readCpu?.Invoke()), _gpuHold.Apply(ActiveGpu?.Read()));

    private struct Hold
    {
        private float? _last;
        private int _misses;

        public float? Apply(float? value)
        {
            if (value > 0f) { _last = value; _misses = 0; }
            else if (++_misses > MaxMisses) _last = null;
            return _last;
        }
    }

    private static float? Plausible(float c) => c > -20f && c < 150f ? c : null;

    private static string ShortName(string name)
    {
        foreach (string junk in new[] { "(R)", "(TM)", "NVIDIA ", "AMD ", "Intel " })
            name = name.Replace(junk, "");
        foreach (string tail in new[] { " @", " with Radeon", " CPU", " Processor" })
        {
            int i = name.IndexOf(tail, StringComparison.OrdinalIgnoreCase);
            if (i > 0) name = name.Substring(0, i);
        }
        int core = name.IndexOf("-Core", StringComparison.OrdinalIgnoreCase); // "... 16-Core"
        if (core > 0 && name.LastIndexOf(' ', core) is > 0 and int sp) name = name.Substring(0, sp);
        return name.Trim();
    }

    #region CPU (PawnIO)

    private IntPtr _pawn;
    private PawnExec? _pawnExec;
    private PawnClose? _pawnClose;
    private readonly ulong[] _in = new ulong[1];
    private readonly ulong[] _out = new ulong[1];
    private float _tjMax = 100f;

    private void InitCpu()
    {
        string vendor = "";
        using (RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
        {
            vendor = key?.GetValue("VendorIdentifier") as string ?? "";
            if (key?.GetValue("ProcessorNameString") is string raw && raw.Trim().Length > 0)
                CpuName = ShortName(raw);
        }

        string dll = FindPawnIo();
        IntPtr lib = File.Exists(dll) ? Native.LoadLibrary(dll) : IntPtr.Zero;
        if (lib == IntPtr.Zero)
        {
            PawnIoMissing = true;
            CpuProblem = "Needs the PawnIO driver";
            return;
        }

        var open = Native.Bind<PawnOpen>(lib, "pawnio_open_win32");
        var load = Native.Bind<PawnLoad>(lib, "pawnio_load_win32");
        _pawnExec = Native.Bind<PawnExec>(lib, "pawnio_execute_win32");
        _pawnClose = Native.Bind<PawnClose>(lib, "pawnio_close_win32");
        if (open is null || load is null || _pawnExec is null || _pawnClose is null)
        {
            CpuProblem = "PawnIO is too old, please update it";
            return;
        }

        if (!open(out _pawn))
        {
            int err = Marshal.GetLastWin32Error();
            _pawn = IntPtr.Zero;
            CpuProblem = err == 5 ? "Run as administrator" : $"PawnIO error {err}";
            return;
        }

        bool intel = vendor.IndexOf("Intel", StringComparison.OrdinalIgnoreCase) >= 0;
        byte[] module = LoadModule(intel ? "IntelMSR.bin" : "AMDFamily17.bin");
        if (!load(_pawn, module, (UIntPtr)module.Length))
        {
            CpuProblem = $"CPU not supported (PawnIO error {Marshal.GetLastWin32Error()})";
            return;
        }

        if (intel)
        {
            if (Pawn("ioctl_read_msr", 0x1A2) is ulong t && ((t >> 16) & 0xFF) is >= 60 and <= 125)
                _tjMax = (t >> 16) & 0xFF;
            // Package sensor first, then core 0
            _readCpu = () => IntelTemp(0x1B1) ?? IntelTemp(0x19C);
        }
        else
        {
            _readCpu = RyzenTemp;
        }
    }

    private float? RyzenTemp()
    {
        if (Pawn("ioctl_read_smn", 0x00059800) is not ulong v) return null;
        uint raw = (uint)v;
        if (raw is 0 or uint.MaxValue) return null;
        float c = (raw >> 21) * 0.125f;
        if ((raw & 0x80000) != 0) c -= 49f;
        return Plausible(c);
    }

    private float? IntelTemp(uint msr) =>
        Pawn("ioctl_read_msr", msr) is ulong v && (v & (1UL << 31)) != 0
            ? Plausible(_tjMax - ((v >> 16) & 0x7F))
            : null;

    private ulong? Pawn(string function, uint argument)
    {
        _in[0] = argument;
        _out[0] = 0;
        return _pawnExec!(_pawn, function, _in, (UIntPtr)1, _out, (UIntPtr)1, out UIntPtr n) && n != UIntPtr.Zero
            ? _out[0]
            : null;
    }

    private static string FindPawnIo()
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO", "PawnIOLib.dll");
        if (File.Exists(path)) return path;
        using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");
        return key?.GetValue("InstallLocation") is string dir ? Path.Combine(dir.Trim('"'), "PawnIOLib.dll") : path;
    }

    private static byte[] LoadModule(string name)
    {
        using Stream s = typeof(HardwareMonitor).Assembly.GetManifestResourceStream(name)!;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    #endregion

    #region NVIDIA (NVAPI)

    private void InitNvidia()
    {
        IntPtr lib = Native.LoadSystemLibrary("nvapi64.dll");
        if (lib == IntPtr.Zero || Native.Bind<NvQuery>(lib, "nvapi_QueryInterface") is not { } query) return;

        T? Fn<T>(uint id) where T : Delegate =>
            query(id) is var p && p != IntPtr.Zero ? Marshal.GetDelegateForFunctionPointer<T>(p) : null;

        var init = Fn<NvInit>(0x0150E828);
        var enumGpus = Fn<NvEnumGpus>(0xE5AC921F);
        var getName = Fn<NvGetName>(0xCEEE8E9F);
        var sensors = Fn<NvGetSensors>(0x65FE3AAD);          // fractional, GTX 10 series and newer
        var settings = Fn<NvGetThermalSettings>(0xE3640A56); // whole degrees, every card
        if (init is null || enumGpus is null || init() != 0) return;

        var handles = new IntPtr[64];
        if (enumGpus(handles, out int count) != 0) return;

        for (int i = 0; i < count; i++)
        {
            IntPtr gpu = handles[i];
            var text = new byte[64];
            string name = getName is not null && getName(gpu, text) == 0
                ? ShortName(Encoding.ASCII.GetString(text).TrimEnd('\0'))
                : "NVIDIA GPU";

            // { version, sensorMask, reserved[8], temperature[32] in 1/256 C }
            var fine = new int[42];
            // { version, count, { controller, min, max, current, target }[3] }
            var coarse = new int[17];

            float? Read()
            {
                if (sensors is not null)
                {
                    fine[0] = (42 * 4) | (2 << 16);
                    fine[1] = 1; // sensor 0 = GPU core
                    if (sensors(gpu, fine) == 0 && fine[10] > 0) return Plausible(fine[10] / 256f);
                }
                if (settings is not null)
                {
                    coarse[0] = (17 * 4) | (2 << 16);
                    if (settings(gpu, 0, coarse) == 0 && coarse[1] > 0) return Plausible(coarse[5]);
                }
                return null;
            }

            _gpus.Add(new GpuDevice($"nvidia/{i}", name, true, Read));
        }
    }

    #endregion

    #region AMD Radeon (ADL2)

    private IntPtr _adl;
    private AdlDestroy? _adlDestroy;
    private AdlAlloc? _adlAlloc; // must outlive the ADL context
    private IntPtr _pmLog;
    private const int PmLogSize = 4 + 256 * 8; // { size, { supported, value }[256] }

    private void InitRadeon()
    {
        IntPtr lib = Native.LoadSystemLibrary("atiadlxx.dll");
        if (lib == IntPtr.Zero) return;

        var create = Native.Bind<AdlCreate>(lib, "ADL2_Main_Control_Create");
        _adlDestroy = Native.Bind<AdlDestroy>(lib, "ADL2_Main_Control_Destroy");
        var getCount = Native.Bind<AdlCount>(lib, "ADL2_Adapter_NumberOfAdapters_Get");
        var getInfo = Native.Bind<AdlInfo>(lib, "ADL2_Adapter_AdapterInfo_Get");
        var pmLog = Native.Bind<AdlPmLog>(lib, "ADL2_New_QueryPMLogData_Get");
        var odN = Native.Bind<AdlOdN>(lib, "ADL2_OverdriveN_Temperature_Get");
        var od5 = Native.Bind<AdlOd5>(lib, "ADL2_Overdrive5_Temperature_Get");
        if (create is null || _adlDestroy is null || getCount is null || getInfo is null) return;

        _adlAlloc = size => Marshal.AllocHGlobal(size);
        if (create(_adlAlloc, 1, out _adl) != 0 || _adl == IntPtr.Zero) return;
        if (getCount(_adl, out int count) != 0 || count <= 0) return;

        // Offsets into the native AdapterInfo struct
        const int infoSize = 1572, index = 4, bus = 264, device = 268, vendor = 276, adapterName = 280;
        _pmLog = Marshal.AllocHGlobal(PmLogSize);
        IntPtr infos = Marshal.AllocHGlobal(infoSize * count);
        try
        {
            Marshal.Copy(new byte[infoSize * count], 0, infos, infoSize * count);
            if (getInfo(_adl, infos, infoSize * count) != 0) return;

            var seen = new HashSet<string>();
            for (int i = 0; i < count; i++)
            {
                IntPtr info = infos + i * infoSize;
                // Drivers report AMD's id either as hex 0x1002 or as the decimal number 1002
                if (Marshal.ReadInt32(info, vendor) is not (0x1002 or 1002)) continue;
                string id = $"radeon/{Marshal.ReadInt32(info, bus)}:{Marshal.ReadInt32(info, device)}";
                if (!seen.Add(id)) continue; // one entry per display output

                int adapter = Marshal.ReadInt32(info, index);
                string name = ShortName(Marshal.PtrToStringAnsi(info + adapterName) ?? "");
                bool integrated = name is "Radeon Graphics" or "" || name.Contains("Vega ");
                float? Read() => RadeonTemp(adapter, pmLog, odN, od5);
                if (Read() is not null)
                    _gpus.Add(new GpuDevice(id, name.Length > 0 ? name : "Radeon GPU", !integrated, Read));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(infos);
        }
    }

    private static readonly int[] PmLogSensors = { 8, 27, 29 }; // edge, hotspot, SoC

    private float? RadeonTemp(int adapter, AdlPmLog? pmLog, AdlOdN? odN, AdlOd5? od5)
    {
        if (pmLog is not null)
        {
            Marshal.WriteInt32(_pmLog, PmLogSize);
            if (pmLog(_adl, adapter, _pmLog) == 0)
            {
                foreach (int s in PmLogSensors)
                {
                    int value = Marshal.ReadInt32(_pmLog, 8 + s * 8);
                    if (Marshal.ReadInt32(_pmLog, 4 + s * 8) != 0 && value is > 0 and < 150) return value;
                }
            }
        }
        if (odN is not null && odN(_adl, adapter, 1, out int milli) == 0 && milli > 0) return Plausible(milli / 1000f);
        if (od5 is not null)
        {
            var t = new[] { 8, 0 }; // { size, milli-degrees }
            if (od5(_adl, adapter, 0, t) == 0 && t[1] > 0) return Plausible(t[1] / 1000f);
        }
        return null;
    }

    #endregion

    public void Dispose()
    {
        _readCpu = null;
        _gpus.Clear();
        if (_pawn != IntPtr.Zero) { _pawnClose?.Invoke(_pawn); _pawn = IntPtr.Zero; }
        if (_adl != IntPtr.Zero) { _adlDestroy?.Invoke(_adl); _adl = IntPtr.Zero; }
        if (_pmLog != IntPtr.Zero) { Marshal.FreeHGlobal(_pmLog); _pmLog = IntPtr.Zero; }
    }

    #region Native signatures

    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)]
    private delegate bool PawnOpen(out IntPtr handle);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)]
    private delegate bool PawnLoad(IntPtr handle, byte[] blob, UIntPtr size);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true, CharSet = CharSet.Ansi)]
    private delegate bool PawnExec(IntPtr handle, string name, ulong[] input, UIntPtr inCount, [Out] ulong[] output, UIntPtr outCount, out UIntPtr returned);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate bool PawnClose(IntPtr handle);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr NvQuery(uint id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvInit();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvEnumGpus([Out] IntPtr[] handles, out int count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvGetName(IntPtr gpu, [Out] byte[] name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvGetSensors(IntPtr gpu, [In, Out] int[] data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvGetThermalSettings(IntPtr gpu, int sensor, [In, Out] int[] data);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate IntPtr AdlAlloc(int size);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AdlCreate(AdlAlloc alloc, int connectedOnly, out IntPtr context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AdlDestroy(IntPtr context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AdlCount(IntPtr context, out int count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AdlInfo(IntPtr context, IntPtr infos, int size);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AdlPmLog(IntPtr context, int adapter, IntPtr data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AdlOdN(IntPtr context, int adapter, int type, out int milli);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AdlOd5(IntPtr context, int adapter, int controller, [In, Out] int[] data);

    #endregion
}

internal static class Native
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr LoadLibrary(string path);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    /// <summary>Loads from System32 only: this process is elevated, so never search the app folder or PATH.</summary>
    public static IntPtr LoadSystemLibrary(string name)
    {
        string path = Path.Combine(Environment.SystemDirectory, name);
        return File.Exists(path) ? LoadLibrary(path) : IntPtr.Zero;
    }

    public static T? Bind<T>(IntPtr module, string export) where T : Delegate =>
        GetProcAddress(module, export) is var p && p != IntPtr.Zero ? Marshal.GetDelegateForFunctionPointer<T>(p) : null;
}
