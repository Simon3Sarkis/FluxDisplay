using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FluxDisplay;

internal static class Program
{
    private const string SingleInstanceMutexName = @"Local\FluxDisplay_AntecFluxPro_SingleInstance";

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Any(a => a.Equals("--test", StringComparison.OrdinalIgnoreCase)))
        {
            if (!Console.IsOutputRedirected)
                AttachConsole(-1);
            return RunDiagnostics();
        }

        using var mutex = new Mutex(true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show(
                "FluxDisplay is already running in the taskbar system tray.\nClick its tray icon to open or close it.",
                "FluxDisplay",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return 0;
        }

        bool startMinimized = args.Any(a =>
            a.Equals("--minimized", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--tray", StringComparison.OrdinalIgnoreCase));

        ApplicationConfiguration.Initialize();
        FluentTheme.EnableProcessDarkMode();
        using var context = new TrayAppContext(startMinimized);
        Application.Run(context);
        return 0;
    }

    private static int RunDiagnostics()
    {
        Console.WriteLine("=== FluxDisplay Native Hardware & HID Self-Test ===");

        using var monitor = new HardwareMonitor();
        Console.WriteLine($"CPU sensors ({monitor.CpuSensorOptions.Count}): {(monitor.CpuDiagnostic ?? "OK")}");
        foreach (var s in monitor.CpuSensorOptions)
            Console.WriteLine($"  - [{s.Id}] {s.DisplayName}");

        Console.WriteLine($"GPU sensors ({monitor.GpuSensorOptions.Count}): {(monitor.GpuDiagnostic ?? "OK")}");
        foreach (var s in monitor.GpuSensorOptions)
            Console.WriteLine($"  - [{s.Id}] {s.DisplayName}");

        TempReading reading = monitor.ReadTemperatures();
        Console.WriteLine($"Selected CPU: {reading.CpuSensorName} => {reading.CpuTempC?.ToString("0.0") ?? "N/A"} °C");
        Console.WriteLine($"Selected GPU: {reading.GpuSensorName} => {reading.GpuTempC?.ToString("0.0") ?? "N/A"} °C");

        byte[] payload = HidDisplay.BuildPayload(reading.CpuTempC ?? 0f, reading.GpuTempC ?? 0f);
        Console.WriteLine($"HID Packet (12B): {BitConverter.ToString(payload)}");

        using var display = new HidDisplay();
        bool ok = display.SendTemperatures(reading.CpuTempC ?? 0f, reading.GpuTempC ?? 0f);
        Console.WriteLine($"HID Send Result: {(ok ? "SUCCESS" : "FAILED")} | Status: {display.StatusText} | Error: {display.LastError ?? "none"}");

        // Benchmark 50 consecutive ticks (CPU+GPU read + HID send)
        if (ok)
        {
            var sw = Stopwatch.StartNew();
            const int iters = 50;
            for (int i = 0; i < iters; i++)
            {
                var r = monitor.ReadTemperatures();
                display.SendTemperatures(r.CpuTempC ?? 0f, r.GpuTempC ?? 0f);
            }
            sw.Stop();
            Console.WriteLine($"Avg tick latency ({iters} runs): {sw.Elapsed.TotalMilliseconds / iters:0.000} ms/tick");
        }

        using var proc = Process.GetCurrentProcess();
        proc.Refresh();
        Console.WriteLine($"RAM before trim — Working Set: {proc.WorkingSet64 / (1024.0 * 1024.0):0.0} MB | Private: {proc.PrivateMemorySize64 / (1024.0 * 1024.0):0.0} MB");

        TrayAppContext.TrimWorkingSet();
        proc.Refresh();
        Console.WriteLine($"RAM after trim  — Working Set: {proc.WorkingSet64 / (1024.0 * 1024.0):0.0} MB | Private: {proc.PrivateMemorySize64 / (1024.0 * 1024.0):0.0} MB");

        return ok ? 0 : 1;
    }
}
