using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace FluxDisplay;

public sealed class TrayAppContext : ApplicationContext
{
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSizeEx(IntPtr hProcess, nint minSize, nint maxSize, uint flags);

    private readonly AppSettings _settings;
    private readonly HardwareMonitor _monitor;
    private readonly HidDisplay _display;
    private readonly NotifyIcon _trayIcon;
    private readonly ToolStripMenuItem _tempHeaderItem;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _pauseItem;
    private readonly ToolStripMenuItem _startupItem;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly System.Windows.Forms.Timer _resumeTimer;
    private readonly Icon _connectedIcon;
    private readonly Icon _disconnectedIcon;

    private MainForm? _mainForm;
    private bool _paused;
    private bool _suspended;
    private bool _lastIconConnected;
    private int _lastCpuTenths = int.MinValue;
    private int _lastGpuTenths = int.MinValue;
    private bool? _lastSentOk;
    private bool? _lastPaused;
    private TempReading _lastReading;
    private string _lastStatusText = "Connecting...";

    public TrayAppContext(bool startMinimized)
    {
        _settings = AppSettings.Load();
        _monitor = new HardwareMonitor
        {
            PreferredCpuSensorId = _settings.CpuSensorId,
            PreferredGpuSensorId = _settings.GpuSensorId
        };
        _display = new HidDisplay();

        _connectedIcon = IconFactory.CreateTrayIcon(connected: true);
        _disconnectedIcon = IconFactory.CreateTrayIcon(connected: false);

        _tempHeaderItem = new ToolStripMenuItem("CPU: --.-°C  •  GPU: --.-°C") { Enabled = false };
        _statusItem = new ToolStripMenuItem("Display: Connecting...") { Enabled = false };

        var openItem = new ToolStripMenuItem("Open FluxDisplay", null, (_, _) => ShowMainWindow())
        {
            Font = FluentTheme.FontBody95Bold
        };

        _pauseItem = new ToolStripMenuItem("Pause Display", null, (_, _) => TogglePause());

        _startupItem = new ToolStripMenuItem("Start with Windows")
        {
            Checked = AppSettings.IsStartWithWindowsEnabled()
        };
        _startupItem.Click += (_, _) =>
        {
            bool next = !_startupItem.Checked;
            if (!AppSettings.SetStartWithWindows(next, out string? err))
            {
                MessageBox.Show(
                    $"Could not update Windows startup task:\n{err}",
                    "FluxDisplay",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
            _startupItem.Checked = AppSettings.IsStartWithWindowsEnabled();
        };

        var exitItem = new ToolStripMenuItem("Close FluxDisplay", null, (_, _) => ExitApp());

        var menu = new ContextMenuStrip
        {
            Renderer = new FluentDarkMenuRenderer(),
            Font = FluentTheme.FontBody95,
            BackColor = Color.FromArgb(44, 44, 44),
            ForeColor = FluentTheme.TextPrimary,
            ShowImageMargin = true,
            Padding = new Padding(4, 6, 4, 6)
        };

        menu.Items.Add(_tempHeaderItem);
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(openItem);
        menu.Items.Add(_pauseItem);
        menu.Items.Add(_startupItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        _trayIcon = new NotifyIcon
        {
            Icon = _disconnectedIcon,
            Text = "FluxDisplay — Starting...",
            ContextMenuStrip = menu,
            Visible = true
        };

        _trayIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                ToggleMainWindow();
        };

        _timer = new System.Windows.Forms.Timer
        {
            Interval = Math.Clamp(_settings.PollIntervalMs, 250, 10000)
        };
        _timer.Tick += (_, _) => PollAndSend();
        _timer.Start();

        // One-shot delayed reconnect after Windows wakes from Sleep/Hibernate
        _resumeTimer = new System.Windows.Forms.Timer { Interval = 1500 };
        _resumeTimer.Tick += (_, _) =>
        {
            _resumeTimer.Stop();
            _suspended = false;
            _display.Disconnect();
            _display.TryConnect(force: true);
            PollAndSend();
        };

        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        PollAndSend();

        if (startMinimized)
        {
            TrimWorkingSet();
        }
        else
        {
            ShowMainWindow();
        }
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            _suspended = true;
            _resumeTimer.Stop();
            _display.Disconnect();
        }
        else if (e.Mode == PowerModes.Resume)
        {
            _resumeTimer.Stop();
            _resumeTimer.Start();
        }
    }

    /// <summary>
    /// Fast, zero-threadpool tick (~0.05 ms): 1 PawnIO read + 1 NVML/ADL2 call + 1 65-byte HID write.
    /// Skips tray IPC and UI repaint work when values have not changed or the window is hidden.
    /// </summary>
    private void PollAndSend()
    {
        if (_suspended)
            return;

        TempReading reading = _monitor.ReadTemperatures();
        _lastReading = reading;

        bool sentOk;
        string statusText;
        if (_paused)
        {
            sentOk = _display.IsConnected;
            statusText = "Paused";
        }
        else
        {
            sentOk = _display.SendTemperatures(reading.CpuTempC ?? 0f, reading.GpuTempC ?? 0f);
            statusText = sentOk
                ? _display.StatusText
                : (_display.LastError ?? _display.StatusText);
        }
        _lastStatusText = statusText;

        int cpuTenths = reading.CpuTempC.HasValue ? (int)Math.Round(reading.CpuTempC.Value * 10f) : int.MinValue;
        int gpuTenths = reading.GpuTempC.HasValue ? (int)Math.Round(reading.GpuTempC.Value * 10f) : int.MinValue;

        if (cpuTenths != _lastCpuTenths || gpuTenths != _lastGpuTenths)
        {
            _lastCpuTenths = cpuTenths;
            _lastGpuTenths = gpuTenths;

            string cpuStr = reading.CpuTempC.HasValue ? $"{reading.CpuTempC.Value:0.0}°C" : "--.-°C";
            string gpuStr = reading.GpuTempC.HasValue ? $"{reading.GpuTempC.Value:0.0}°C" : "--.-°C";

            _tempHeaderItem.Text = $"CPU: {cpuStr}  •  GPU: {gpuStr}";

            string tip = $"FluxDisplay | CPU {cpuStr} GPU {gpuStr}";
            _trayIcon.Text = tip.Length > 63 ? tip[..63] : tip;
        }

        if (_lastSentOk != sentOk || _lastPaused != _paused)
        {
            _lastSentOk = sentOk;
            _lastPaused = _paused;
            _statusItem.Text = _paused ? "Display: Paused" : $"Display: {(sentOk ? "Connected" : "Disconnected")}";

            bool showConnected = sentOk && !_paused;
            if (showConnected != _lastIconConnected)
            {
                _lastIconConnected = showConnected;
                _trayIcon.Icon = showConnected ? _connectedIcon : _disconnectedIcon;
            }
        }

        if (_mainForm is { IsDisposed: false, Visible: true })
        {
            _mainForm.UpdateView(reading, sentOk, _paused, statusText);
        }
    }

    private void TogglePause()
    {
        _paused = !_paused;
        _pauseItem.Text = _paused ? "Resume Display" : "Pause Display";
        PollAndSend();
    }

    private void ApplySettings()
    {
        _monitor.PreferredCpuSensorId = _settings.CpuSensorId;
        _monitor.PreferredGpuSensorId = _settings.GpuSensorId;
        _timer.Interval = Math.Clamp(_settings.PollIntervalMs, 250, 10000);
        _startupItem.Checked = AppSettings.IsStartWithWindowsEnabled();
        PollAndSend();
    }

    private void ToggleMainWindow()
    {
        if (_mainForm is { IsDisposed: false, Visible: true })
        {
            HideAndReleaseMainWindow();
            return;
        }
        ShowMainWindow();
    }

    public void ShowMainWindow()
    {
        if (_mainForm is null || _mainForm.IsDisposed)
        {
            _mainForm = new MainForm(
                _settings,
                _monitor,
                _connectedIcon,
                ApplySettings,
                TogglePause,
                HideAndReleaseMainWindow,
                ExitApp);
        }
        else
        {
            _mainForm.PopulateChoices();
        }

        _mainForm.UpdateView(_lastReading, _lastSentOk ?? false, _paused, _lastStatusText);
        _mainForm.Show();
        if (_mainForm.WindowState == FormWindowState.Minimized)
            _mainForm.WindowState = FormWindowState.Normal;
        _mainForm.Activate();
    }

    /// <summary>
    /// Completely disposes the dashboard window when hidden to the tray and trims unused pages
    /// so background RAM stays minimal. Reopening recreates the window in under 15 ms.
    /// </summary>
    private void HideAndReleaseMainWindow()
    {
        if (_mainForm is { IsDisposed: false })
        {
            _mainForm.AllowClose();
            _mainForm.Close();
            _mainForm.Dispose();
            _mainForm = null;
        }
        TrimWorkingSet();
    }

    public static void TrimWorkingSet()
    {
        try
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            SetProcessWorkingSetSizeEx(GetCurrentProcess(), -1, -1, 0);
        }
        catch
        {
            // Non-fatal
        }
    }

    private void ExitApp()
    {
        _timer.Stop();
        _trayIcon.Visible = false;

        if (_mainForm is { IsDisposed: false })
        {
            _mainForm.AllowClose();
            _mainForm.Close();
            _mainForm.Dispose();
            _mainForm = null;
        }

        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            _resumeTimer.Dispose();
            _timer.Dispose();
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _display.Dispose();
            _monitor.Dispose();
            _connectedIcon.Dispose();
            _disconnectedIcon.Dispose();
        }
        base.Dispose(disposing);
    }
}
