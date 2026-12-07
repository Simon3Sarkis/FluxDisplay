using System.Runtime.InteropServices;

namespace FluxDisplay;

/// <summary>
/// Native Win32 USB HID driver for the Antec Flux Pro built-in temperature display.
/// Zero heap allocations per SendTemperatures() call.
///   USB VID: 0x2022, PID: 0x0522 (UsagePage 0xFF00, Usage 0x0001, OutputReportByteLength 65)
///   Payload (12 bytes starting at report offset 1, preceded by Report ID 0x00):
///     [0x55, 0xAA, 0x01, 0x01, 0x06, cpu_tens, cpu_ones, cpu_tenths, gpu_tens, gpu_ones, gpu_tenths, checksum]
/// </summary>
public sealed class HidDisplay : IDisposable
{
    public const ushort VendorId = 0x2022;
    public const ushort ProductId = 0x0522;

    private static readonly IntPtr InvalidHandleValue = new(-1);

    private IntPtr _handle = InvalidHandleValue;
    private int _outputReportLength = 65;
    private byte[] _writeBuffer = new byte[65];
    private long _lastConnectAttemptTick;
    private bool _disposed;

    public bool IsConnected => _handle != InvalidHandleValue;
    public string StatusText { get; private set; } = "Disconnected";
    public string? LastError { get; private set; }

    public bool TryConnect(bool force = false)
    {
        if (_disposed)
            return false;

        if (_handle != InvalidHandleValue)
            return true;

        // Avoid hammering SetupDi enumeration every second if display is unplugged
        long now = Environment.TickCount64;
        if (!force && now - _lastConnectAttemptTick < 3000)
            return false;
        _lastConnectAttemptTick = now;

        HidD_GetHidGuid(out Guid hidGuid);

        IntPtr devInfo = SetupDiGetClassDevs(
            ref hidGuid,
            IntPtr.Zero,
            IntPtr.Zero,
            DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);

        if (devInfo == InvalidHandleValue)
        {
            LastError = $"SetupDiGetClassDevs failed (Win32 error {Marshal.GetLastWin32Error()})";
            StatusText = "HID enumeration failed";
            return false;
        }

        try
        {
            uint index = 0;
            var ifData = new SP_DEVICE_INTERFACE_DATA
            {
                cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>()
            };

            while (SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref hidGuid, index++, ref ifData))
            {
                SetupDiGetDeviceInterfaceDetail(devInfo, ref ifData, IntPtr.Zero, 0, out uint reqSize, IntPtr.Zero);
                if (reqSize == 0)
                    continue;

                IntPtr detailBuf = Marshal.AllocHGlobal((int)reqSize);
                try
                {
                    Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetail(devInfo, ref ifData, detailBuf, reqSize, out _, IntPtr.Zero))
                        continue;

                    string? path = Marshal.PtrToStringUni(IntPtr.Add(detailBuf, 4));
                    if (string.IsNullOrEmpty(path))
                        continue;

                    if (!path.Contains("vid_2022", StringComparison.OrdinalIgnoreCase) ||
                        !path.Contains("pid_0522", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    IntPtr h = CreateFile(
                        path,
                        GENERIC_READ | GENERIC_WRITE,
                        FILE_SHARE_READ | FILE_SHARE_WRITE,
                        IntPtr.Zero,
                        OPEN_EXISTING,
                        0,
                        IntPtr.Zero);

                    if (h == InvalidHandleValue)
                    {
                        LastError = $"Found display, but CreateFile failed (Win32 error {Marshal.GetLastWin32Error()}). Close iFusion if running.";
                        continue;
                    }

                    var attrs = new HIDD_ATTRIBUTES
                    {
                        Size = (uint)Marshal.SizeOf<HIDD_ATTRIBUTES>()
                    };

                    if (!HidD_GetAttributes(h, ref attrs) ||
                        attrs.VendorID != VendorId ||
                        attrs.ProductID != ProductId)
                    {
                        CloseHandle(h);
                        continue;
                    }

                    int outLen = 65;
                    if (HidD_GetPreparsedData(h, out IntPtr preparsed))
                    {
                        try
                        {
                            if (HidP_GetCaps(preparsed, out HIDP_CAPS caps) == HIDP_STATUS_SUCCESS)
                            {
                                if (caps.OutputReportByteLength == 0)
                                {
                                    CloseHandle(h);
                                    continue;
                                }
                                outLen = caps.OutputReportByteLength;
                            }
                        }
                        finally
                        {
                            HidD_FreePreparsedData(preparsed);
                        }
                    }

                    _handle = h;
                    _outputReportLength = Math.Max(outLen, 13);
                    if (_writeBuffer.Length != _outputReportLength)
                        _writeBuffer = new byte[_outputReportLength];
                    else
                        Array.Clear(_writeBuffer);

                    // Pre-populate constant packet header once
                    _writeBuffer[0] = 0x00; // Report ID 0
                    _writeBuffer[1] = 0x55;
                    _writeBuffer[2] = 0xAA;
                    _writeBuffer[3] = 0x01;
                    _writeBuffer[4] = 0x01;
                    _writeBuffer[5] = 0x06;

                    LastError = null;
                    StatusText = $"Connected (VID 0x{VendorId:X4} / PID 0x{ProductId:X4})";
                    return true;
                }
                finally
                {
                    Marshal.FreeHGlobal(detailBuf);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfo);
        }

        StatusText = "Display not found (2022:0522)";
        return false;
    }

    public static byte[] BuildPayload(float cpuTempC, float gpuTempC)
    {
        byte[] payload = new byte[12];
        WritePayloadInto(payload, 0, cpuTempC, gpuTempC);
        return payload;
    }

    private static void WritePayloadInto(byte[] buf, int offset, float cpuTempC, float gpuTempC)
    {
        EncodeDigits(cpuTempC, out byte cpuTens, out byte cpuOnes, out byte cpuTenths);
        EncodeDigits(gpuTempC, out byte gpuTens, out byte gpuOnes, out byte gpuTenths);

        buf[offset + 0] = 0x55;
        buf[offset + 1] = 0xAA;
        buf[offset + 2] = 0x01;
        buf[offset + 3] = 0x01;
        buf[offset + 4] = 0x06;
        buf[offset + 5] = cpuTens;
        buf[offset + 6] = cpuOnes;
        buf[offset + 7] = cpuTenths;
        buf[offset + 8] = gpuTens;
        buf[offset + 9] = gpuOnes;
        buf[offset + 10] = gpuTenths;

        // Constant header sum: 0x55 + 0xAA + 0x01 + 0x01 + 0x06 = 0x107 -> 0x07 mod 256
        buf[offset + 11] = unchecked((byte)(0x07 + cpuTens + cpuOnes + cpuTenths + gpuTens + gpuOnes + gpuTenths));
    }

    private static void EncodeDigits(float temp, out byte tens, out byte ones, out byte tenths)
    {
        if (float.IsNaN(temp) || float.IsInfinity(temp) || temp <= 0f)
        {
            tens = ones = tenths = 0;
            return;
        }

        int scaled = (int)Math.Round(Math.Clamp(temp, 0f, 99.9f) * 10f, MidpointRounding.AwayFromZero);
        tens = (byte)(scaled / 100);
        ones = (byte)((scaled / 10) % 10);
        tenths = (byte)(scaled % 10);
    }

    public bool SendTemperatures(float cpuTempC, float gpuTempC)
    {
        if (_disposed)
            return false;

        if (_handle == InvalidHandleValue && !TryConnect())
            return false;

        WritePayloadInto(_writeBuffer, 1, cpuTempC, gpuTempC);

        bool ok = WriteFile(_handle, _writeBuffer, (uint)_writeBuffer.Length, out uint written, IntPtr.Zero);
        if (!ok || written != _writeBuffer.Length)
        {
            int err = Marshal.GetLastWin32Error();
            LastError = $"HID write failed (Win32 error {err})";
            DisconnectInternal();
            StatusText = "Disconnected (reconnecting...)";
            return false;
        }

        LastError = null;
        return true;
    }

    public void Disconnect()
    {
        DisconnectInternal();
        StatusText = "Disconnected";
    }

    private void DisconnectInternal()
    {
        if (_handle != InvalidHandleValue)
        {
            CloseHandle(_handle);
            _handle = InvalidHandleValue;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        DisconnectInternal();
    }

    #region Win32 Interop

    private const uint DIGCF_PRESENT = 0x00000002;
    private const uint DIGCF_DEVICEINTERFACE = 0x00000010;
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const int HIDP_STATUS_SUCCESS = 0x00110000;

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDD_ATTRIBUTES
    {
        public uint Size;
        public ushort VendorID;
        public ushort ProductID;
        public ushort VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_CAPS
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [DllImport("hid.dll")]
    private static extern void HidD_GetHidGuid(out Guid hidGuid);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetAttributes(IntPtr hidDeviceObject, ref HIDD_ATTRIBUTES attributes);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetPreparsedData(IntPtr hidDeviceObject, out IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern int HidP_GetCaps(IntPtr preparsedData, out HIDP_CAPS capabilities);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(
        ref Guid classGuid,
        IntPtr enumerator,
        IntPtr hwndParent,
        uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(
        IntPtr deviceInfoSet,
        IntPtr deviceInfoData,
        ref Guid interfaceClassGuid,
        uint memberIndex,
        ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(
        IntPtr deviceInfoSet,
        ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData,
        IntPtr deviceInterfaceDetailData,
        uint deviceInterfaceDetailDataSize,
        out uint requiredSize,
        IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(
        IntPtr hFile,
        byte[] lpBuffer,
        uint nNumberOfBytesToWrite,
        out uint lpNumberOfBytesWritten,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    #endregion
}
