using System.Runtime.InteropServices;

namespace FluxDisplay;

public sealed class MainForm : Form
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_CAPTION_COLOR = 35;
    private const int DWMWCP_ROUND = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private readonly AppSettings _settings;
    private readonly HardwareMonitor _monitor;
    private readonly Action _onSettingsChanged;
    private readonly Action _onTogglePause;
    private readonly Action _onHideRequested;
    private readonly Action _onExitRequested;

    private readonly FluentTempCard _cpuCard;
    private readonly FluentTempCard _gpuCard;
    private readonly FluentStatusPill _statusPill;
    private readonly Label _subtitleLabel;
    private readonly FluentComboBox _cpuCombo;
    private readonly FluentComboBox _gpuCombo;
    private readonly FluentComboBox _intervalCombo;
    private readonly FluentToggleSwitch _startupToggle;
    private readonly FluentButton _pauseButton;

    private bool _suppressEvents;
    private bool _allowRealClose;

    private sealed record SensorChoice(string? Id, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record IntervalChoice(int Ms, string Label)
    {
        public override string ToString() => Label;
    }

    public MainForm(
        AppSettings settings,
        HardwareMonitor monitor,
        Icon appIcon,
        Action onSettingsChanged,
        Action onTogglePause,
        Action onHideRequested,
        Action onExitRequested)
    {
        _settings = settings;
        _monitor = monitor;
        _onSettingsChanged = onSettingsChanged;
        _onTogglePause = onTogglePause;
        _onHideRequested = onHideRequested;
        _onExitRequested = onExitRequested;

        DoubleBuffered = true;
        Text = "FluxDisplay";
        Icon = appIcon;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(460, 488);
        BackColor = FluentTheme.WindowBg;
        ForeColor = FluentTheme.TextPrimary;
        Font = FluentTheme.Body(9.5f);

        // ── Header ──────────────────────────────────────────────────────────
        var titleLabel = new Label
        {
            Text = "FluxDisplay",
            Font = FluentTheme.Display(15f, FontStyle.Bold),
            ForeColor = FluentTheme.TextPrimary,
            Location = new Point(20, 14),
            AutoSize = true
        };

        _subtitleLabel = new Label
        {
            Text = "Antec Flux Pro • USB HID 2022:0522",
            Font = FluentTheme.Body(8.5f),
            ForeColor = FluentTheme.TextSecondary,
            Location = new Point(21, 42),
            Size = new Size(280, 18),
            AutoEllipsis = true
        };

        _statusPill = new FluentStatusPill
        {
            Location = new Point(316, 22),
            Size = new Size(124, 26)
        };

        // ── Live Metric Cards ───────────────────────────────────────────────
        _cpuCard = new FluentTempCard("CPU", FluentTheme.Accent)
        {
            Location = new Point(20, 74),
            Size = new Size(204, 122)
        };

        _gpuCard = new FluentTempCard("GPU", Color.FromArgb(139, 179, 255))
        {
            Location = new Point(236, 74),
            Size = new Size(204, 122)
        };

        // ── Windows 11 Grouped Settings Card ────────────────────────────────
        var settingsCard = new FluentCard
        {
            Location = new Point(20, 210),
            Size = new Size(420, 212)
        };

        // Row 1: CPU Sensor
        var cpuLbl = CreateRowTitle("CPU Sensor", new Point(16, 12));
        _cpuCombo = new FluentComboBox
        {
            Location = new Point(16, 33),
            Size = new Size(388, 30)
        };
        _cpuCombo.SelectedIndexChanged += (_, _) => HandleComboChange();

        // Row 2: GPU Sensor
        var gpuLbl = CreateRowTitle("GPU Sensor", new Point(16, 70));
        _gpuCombo = new FluentComboBox
        {
            Location = new Point(16, 91),
            Size = new Size(388, 30)
        };
        _gpuCombo.SelectedIndexChanged += (_, _) => HandleComboChange();

        // Divider
        var div1 = CreateDivider(132, 420);

        // Row 3: Refresh Rate
        var intLbl = CreateRowTitle("Refresh interval", new Point(16, 144));
        _intervalCombo = new FluentComboBox
        {
            Location = new Point(270, 138),
            Size = new Size(134, 30)
        };
        _intervalCombo.Items.AddRange(
        [
            new IntervalChoice(500, "0.5 seconds"),
            new IntervalChoice(1000, "1 second"),
            new IntervalChoice(2000, "2 seconds"),
            new IntervalChoice(5000, "5 seconds")
        ]);
        _intervalCombo.SelectedIndexChanged += (_, _) => HandleComboChange();

        // Divider
        var div2 = CreateDivider(174, 420);

        // Row 4: Start with Windows
        var startupLbl = CreateRowTitle("Start with Windows", new Point(16, 184));
        _startupToggle = new FluentToggleSwitch
        {
            Location = new Point(360, 182)
        };
        _startupToggle.CheckedChanged += (_, _) =>
        {
            if (_suppressEvents) return;
            bool desired = _startupToggle.Checked;
            if (!AppSettings.SetStartWithWindows(desired, out string? err))
            {
                _suppressEvents = true;
                _startupToggle.Checked = AppSettings.IsStartWithWindowsEnabled();
                _suppressEvents = false;
                MessageBox.Show(
                    this,
                    $"Could not update Windows startup task:\n{err}",
                    "FluxDisplay",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return;
            }
            _onSettingsChanged();
        };

        settingsCard.Controls.AddRange(
        [
            cpuLbl, _cpuCombo,
            gpuLbl, _gpuCombo,
            div1,
            intLbl, _intervalCombo,
            div2,
            startupLbl, _startupToggle
        ]);

        // ── Footer Action Bar ───────────────────────────────────────────────
        int btnY = 436;
        _pauseButton = new FluentButton("Pause", FluentButtonKind.Secondary)
        {
            Location = new Point(20, btnY),
            Size = new Size(102, 34)
        };
        _pauseButton.Click += (_, _) => _onTogglePause();

        var hideButton = new FluentButton("Hide to Tray", FluentButtonKind.Primary)
        {
            Location = new Point(206, btnY),
            Size = new Size(124, 34)
        };
        hideButton.Click += (_, _) => _onHideRequested();

        var exitButton = new FluentButton("Close App", FluentButtonKind.Danger)
        {
            Location = new Point(338, btnY),
            Size = new Size(102, 34)
        };
        exitButton.Click += (_, _) => _onExitRequested();

        Controls.AddRange(
        [
            titleLabel, _subtitleLabel, _statusPill,
            _cpuCard, _gpuCard,
            settingsCard,
            _pauseButton, hideButton, exitButton
        ]);

        PopulateChoices();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int dark = 1;
        _ = DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

        int round = DWMWCP_ROUND;
        _ = DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));

        // Match caption bar seamlessly to WindowBg (#202020 -> COLORREF 0x00202020)
        int captionColor = ColorTranslator.ToWin32(FluentTheme.WindowBg);
        _ = DwmSetWindowAttribute(Handle, DWMWA_CAPTION_COLOR, ref captionColor, sizeof(int));

        int borderColor = ColorTranslator.ToWin32(FluentTheme.CardBorder);
        _ = DwmSetWindowAttribute(Handle, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_allowRealClose && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            BeginInvoke(_onHideRequested);
            return;
        }
        base.OnFormClosing(e);
    }

    public void AllowClose()
    {
        _allowRealClose = true;
    }

    public void PopulateChoices()
    {
        _suppressEvents = true;
        try
        {
            _cpuCombo.Items.Clear();
            _cpuCombo.Items.Add(new SensorChoice(null, "Auto (Recommended)"));
            foreach (SensorOption opt in _monitor.CpuSensorOptions)
                _cpuCombo.Items.Add(new SensorChoice(opt.Id, opt.DisplayName));
            SelectSensorChoice(_cpuCombo, _settings.CpuSensorId);

            _gpuCombo.Items.Clear();
            _gpuCombo.Items.Add(new SensorChoice(null, "Auto (Recommended — Discrete GPU)"));
            foreach (SensorOption opt in _monitor.GpuSensorOptions)
                _gpuCombo.Items.Add(new SensorChoice(opt.Id, opt.DisplayName));
            SelectSensorChoice(_gpuCombo, _settings.GpuSensorId);

            int matchedInterval = 1;
            for (int i = 0; i < _intervalCombo.Items.Count; i++)
            {
                if (_intervalCombo.Items[i] is IntervalChoice ic && ic.Ms == _settings.PollIntervalMs)
                {
                    matchedInterval = i;
                    break;
                }
            }
            _intervalCombo.SelectedIndex = matchedInterval;

            _startupToggle.Checked = AppSettings.IsStartWithWindowsEnabled();
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    private static void SelectSensorChoice(ComboBox combo, string? id)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is SensorChoice sc &&
                string.Equals(sc.Id, id, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        combo.SelectedIndex = 0;
    }

    private void HandleComboChange()
    {
        if (_suppressEvents)
            return;

        if (_cpuCombo.SelectedItem is SensorChoice cpu)
            _settings.CpuSensorId = cpu.Id;
        if (_gpuCombo.SelectedItem is SensorChoice gpu)
            _settings.GpuSensorId = gpu.Id;
        if (_intervalCombo.SelectedItem is IntervalChoice interval)
            _settings.PollIntervalMs = interval.Ms;

        _settings.Save();
        _onSettingsChanged();
    }

    public void UpdateView(TempReading reading, bool connected, bool paused, string statusText)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => UpdateView(reading, connected, paused, statusText));
            return;
        }

        _cpuCard.UpdateReading(reading.CpuTempC, reading.CpuSensorName);
        _gpuCard.UpdateReading(reading.GpuTempC, reading.GpuSensorName);

        if (paused)
        {
            _statusPill.SetState("Paused", FluentTheme.Warning);
            _subtitleLabel.Text = "Display updates paused";
            _pauseButton.Text = "Resume";
        }
        else if (connected)
        {
            _statusPill.SetState("Connected", FluentTheme.Success);
            _subtitleLabel.Text = "Antec Flux Pro • USB HID 2022:0522";
            _pauseButton.Text = "Pause";
        }
        else
        {
            _statusPill.SetState("Disconnected", FluentTheme.Danger);
            _subtitleLabel.Text = statusText;
            _pauseButton.Text = "Pause";
        }

        _pauseButton.Invalidate();

        _suppressEvents = true;
        _startupToggle.Checked = AppSettings.IsStartWithWindowsEnabled();
        _suppressEvents = false;
    }

    private static Label CreateRowTitle(string text, Point location) => new()
    {
        Text = text,
        Font = FluentTheme.Body(9f),
        ForeColor = FluentTheme.TextSecondary,
        BackColor = FluentTheme.CardBg,
        Location = location,
        AutoSize = true
    };

    private static Panel CreateDivider(int y, int cardWidth) => new()
    {
        Location = new Point(16, y),
        Size = new Size(cardWidth - 32, 1),
        BackColor = FluentTheme.Divider
    };
}
