using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace FluxDisplay;

internal static class Program
{
    [DllImport("kernel32.dll")] private static extern bool AttachConsole(int processId);

    [STAThread]
    private static int Main(string[] args)
    {
        bool Has(string flag) => args.Contains(flag, StringComparer.OrdinalIgnoreCase);

        if (Has("--test"))
        {
            if (!Console.IsOutputRedirected) AttachConsole(-1);
            return SelfTest();
        }

        using var mutex = new Mutex(true, @"Local\FluxDisplay_AntecFluxPro_SingleInstance", out bool first);
        if (!first)
        {
            MessageBox.Show("FluxDisplay is already running. Click its icon in the system tray to open it.",
                "FluxDisplay", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Theme.EnableDarkMenus();
        using var app = new TrayAppContext(Has("--minimized") || Has("--tray"));
        Application.Run(app);
        return 0;
    }

    private static int SelfTest()
    {
        using var monitor = new HardwareMonitor();
        using var display = new HidDisplay();
        Console.WriteLine($"CPU: {monitor.CpuName} ({monitor.CpuProblem ?? "OK"})");
        foreach (GpuDevice g in monitor.Gpus)
        {
            Console.WriteLine($"GPU: {g.Name} [{g.Id}] {g.Read():0.000} C");
            if (g.Details is not null) Console.WriteLine($"     {g.Details()}");
        }

        bool ok = true;
        for (int i = 0; i < 8; i++)
        {
            TempReading r = monitor.Read();
            ok &= display.SendTemperatures(r.Cpu, r.Gpu);
            Console.WriteLine($"CPU {r.Cpu:0.000}  GPU {r.Gpu:0.000}  packet {BitConverter.ToString(HidDisplay.BuildPayload(r.Cpu, r.Gpu))}");
            Thread.Sleep(400);
        }
        Console.WriteLine($"Display: {(ok ? "OK" : display.LastError ?? display.StatusText)}");
        Console.WriteLine($"Startup task definition: {StartupTask.Validate() ?? "OK"}");

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 50; i++) { TempReading r = monitor.Read(); display.SendTemperatures(r.Cpu, r.Gpu); }
        Console.WriteLine($"Per update: {sw.Elapsed.TotalMilliseconds / 50:0.00} ms");
        display.Clear();
        return ok ? 0 : 1;
    }
}
