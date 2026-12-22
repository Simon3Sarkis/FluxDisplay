using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace FluxDisplay;

internal sealed class TrayAppContext : ApplicationContext
{
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly HardwareMonitor _monitor = new();
    private readonly HidDisplay _display = new();
    private readonly History _cpuHistory = new(), _gpuHistory = new();
    private readonly Icon _icon, _warningIcon;
    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _temps, _pause, _startup;
    private readonly Timer _timer = new();
    private readonly Timer _resume = new() { Interval = 1500 };
    private readonly WindowActions _actions;

    private MainForm? _window;
    private TempReading _reading;
    private bool _connected, _paused, _suspended;

    public TrayAppContext(bool startMinimized)
    {
        _icon = IconFactory.AppIcon();
        _warningIcon = IconFactory.WithWarningDot(_icon);
        _actions = new WindowActions { SettingsChanged = ApplySettings, TogglePause = TogglePause, Hide = HideWindow, Quit = Quit };

        _temps = new ToolStripMenuItem { Enabled = false };
        _pause = new ToolStripMenuItem("Pause", null, (_, _) => TogglePause());
        _startup = new ToolStripMenuItem("Start with Windows", null, (_, _) =>
        {
            if (StartupTask.Set(!_startup!.Checked) is string error)
                MessageBox.Show("Could not change the startup setting.\n\n" + error, "FluxDisplay", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        });

        var menu = new ContextMenuStrip { Renderer = new DarkMenuRenderer(), Padding = new Padding(2, 5, 2, 5) };
        menu.Items.AddRange(new ToolStripItem[]
        {
            _temps, new ToolStripSeparator(),
            new ToolStripMenuItem("Open", null, (_, _) => ShowWindow()), _pause, _startup,
            new ToolStripSeparator(), new ToolStripMenuItem("Quit", null, (_, _) => Quit())
        });
        menu.Opening += (_, _) => _startup.Checked = StartupTask.IsEnabled();

        _tray = new NotifyIcon { Icon = _warningIcon, Text = "FluxDisplay", ContextMenuStrip = menu, Visible = true };
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            if (_window is null) ShowWindow(); else HideWindow();
        };

        _timer.Tick += (_, _) => Tick();
        _resume.Tick += (_, _) =>
        {
            // USB needs a moment after wake before the display can be reopened
            _resume.Stop();
            _suspended = false;
            _display.Disconnect();
            _display.TryConnect(force: true);
            Tick();
        };
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        ApplySettings();
        _timer.Start();
        if (startMinimized) TrimMemory(); else ShowWindow();
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            _suspended = true;
            _resume.Stop();
            _display.Disconnect();
        }
        else if (e.Mode == PowerModes.Resume)
        {
            _resume.Stop();
            _resume.Start();
        }
    }

    private void Tick()
    {
        if (_suspended) return;
        _reading = _monitor.Read();
        _cpuHistory.Add(_reading.Cpu);
        _gpuHistory.Add(_reading.Gpu);
        if (!_paused) _connected = _display.SendTemperatures(_reading.Cpu, _reading.Gpu, _settings.ShowDecimals);
        Refresh();
    }

    private void Refresh()
    {
        string temps = $"CPU {TempCard.Format(_reading.Cpu)} °C   GPU {TempCard.Format(_reading.Gpu)} °C";
        if (_temps.Text != temps) _temps.Text = _tray.Text = temps;

        Icon icon = _connected && !_paused ? _icon : _warningIcon;
        if (_tray.Icon != icon) _tray.Icon = icon;

        _window?.UpdateView(_reading, _connected, _paused, _display.LastError ?? "Display not found");
    }

    private void TogglePause()
    {
        _paused = !_paused;
        _pause.Text = _paused ? "Resume" : "Pause";
        if (_paused) Refresh(); else Tick();
    }

    private void ApplySettings()
    {
        if (_monitor.PreferredGpuId != _settings.GpuSensorId)
        {
            _monitor.PreferredGpuId = _settings.GpuSensorId;
            _gpuHistory.Clear();
        }
        _timer.Interval = _settings.PollIntervalMs;
        Tick();
    }

    private void ShowWindow()
    {
        if (_window is null)
        {
            _window = new MainForm(_settings, _monitor, _cpuHistory, _gpuHistory, _icon, _actions);
            Refresh();
            _window.Show();
        }
        if (_window.WindowState == FormWindowState.Minimized) _window.WindowState = FormWindowState.Normal;
        _window.Activate();
    }

    /// <summary>The window is destroyed, not hidden, so the tray process stays small.</summary>
    private void HideWindow()
    {
        _window?.CloseForReal();
        _window = null;
        TrimMemory();
    }

    public static void TrimMemory()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
    }

    private void Quit()
    {
        _timer.Stop();
        _window?.CloseForReal();
        _window = null;
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            _resume.Dispose();
            _timer.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            _display.Clear();
            _display.Dispose();
            _monitor.Dispose();
            _icon.Dispose();
            _warningIcon.Dispose();
        }
        base.Dispose(disposing);
    }

    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);
}
