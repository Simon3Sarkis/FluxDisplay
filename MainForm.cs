using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace FluxDisplay;

/// <summary>What the window can ask the tray app to do.</summary>
internal sealed class WindowActions
{
    public Action SettingsChanged = () => { };
    public Action TogglePause = () => { };
    public Action Hide = () => { };
    public Action Quit = () => { };
}

internal sealed class MainForm : Form
{
    private static readonly int[] Intervals = { 500, 1000, 2000, 5000 };

    private readonly AppSettings _settings;
    private readonly HardwareMonitor _monitor;
    private readonly WindowActions _actions;

    private readonly TempCard _cpu, _gpu;
    private readonly Card _options = new();
    private readonly List<(Label Label, Control Editor, int Width)> _rows = new();
    private readonly FlatButton _gpuPicker = new("") { AccessibleName = "GPU" };
    private readonly Toggle _startup = new() { AccessibleName = "Start with Windows" };
    private readonly StatusLabel _status = new();
    private readonly FlatButton _pause = new("Pause");
    private readonly FlatButton _quit = new("Quit");

    private Font? _font;
    private float _scale;
    private bool _closing;

    public MainForm(AppSettings settings, HardwareMonitor monitor, History cpu, History gpu, Icon icon, WindowActions actions)
    {
        _settings = settings;
        _monitor = monitor;
        _actions = actions;

        Text = "FluxDisplay";
        Icon = icon;
        AutoScaleMode = AutoScaleMode.None; // scaled by ApplyScale, per monitor
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Theme.Window;
        ForeColor = Theme.Text;
        DoubleBuffered = true;

        _cpu = new TempCard("CPU", cpu);
        _gpu = new TempCard("GPU", gpu);

        if (monitor.PawnIoMissing)
        {
            var get = new FlatButton("Get PawnIO");
            // Through Explorer, so the browser does not inherit our administrator rights
            get.Click += (_, _) => Process.Start(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "https://pawnio.eu/");
            AddRow("CPU temperature driver", get, 110);
        }

        if (monitor.Gpus.Count > 1)
        {
            _gpuPicker.Click += (_, _) => ShowGpuMenu();
            AddRow("Graphics card", _gpuPicker, 190);
        }

        var interval = new Segments("0.5 s", "1 s", "2 s", "5 s");
        interval.Select(Array.IndexOf(Intervals, settings.PollIntervalMs));
        interval.Picked += i =>
        {
            _settings.PollIntervalMs = Intervals[i];
            Changed();
        };
        AddRow("Update every", interval, 190);

        var decimals = new Toggle { AccessibleName = "Decimals on case display", Checked = settings.ShowDecimals };
        decimals.Click += (_, _) =>
        {
            _settings.ShowDecimals = decimals.Checked;
            Changed();
        };
        AddRow("Decimals on case display", decimals, 44);

        _startup.Checked = StartupTask.IsEnabled();
        _startup.Click += (_, _) =>
        {
            string? error = StartupTask.Set(_startup.Checked);
            if (error is null) return;
            _startup.Checked = StartupTask.IsEnabled();
            MessageBox.Show(this, "Could not change the startup setting.\n\n" + error, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        };
        AddRow("Start with Windows", _startup, 44);

        _pause.Click += (_, _) => _actions.TogglePause();
        _quit.Click += (_, _) => _actions.Quit();

        Controls.AddRange(new Control[] { _cpu, _gpu, _options, _status, _pause, _quit });
        ApplyScale(GetDpiForSystem() / 96f);
    }

    private void AddRow(string text, Control editor, int width)
    {
        var label = new Label { Text = text, BackColor = Theme.Card, ForeColor = Theme.Text, TextAlign = ContentAlignment.MiddleLeft };
        _options.Controls.Add(label);
        _options.Controls.Add(editor);
        _rows.Add((label, editor, width));
    }

    private int S(float v) => (int)Math.Round(v * _scale);

    private void ApplyScale(float scale)
    {
        if (scale == _scale) return;
        _scale = scale;
        SuspendLayout();

        Font? old = _font;
        Font = _font = Theme.TextFont(14 * scale);
        old?.Dispose();

        const int pad = 16, gap = 10, cardW = 184, rowH = 48, fullW = cardW * 2 + gap;
        _cpu.SetScale(scale);
        _gpu.SetScale(scale);
        _cpu.SetBounds(S(pad), S(8), S(cardW), S(156));
        _gpu.SetBounds(S(pad + cardW + gap), S(8), S(cardW), S(156));

        int top = 8 + 156 + gap;
        _options.Scaling = scale;
        _options.SetBounds(S(pad), S(top), S(fullW), S(rowH * _rows.Count));
        for (int i = 0; i < _rows.Count; i++)
        {
            var (label, editor, width) = _rows[i];
            int h = editor is Toggle ? 24 : 30;
            label.SetBounds(S(14), S(rowH * i + 9), S(fullW - width - 40), S(30));
            editor.SetBounds(S(fullW - width - 14), S(rowH * i + (rowH - h) / 2f), S(width), S(h));
        }

        top += rowH * _rows.Count + 14;
        _status.SetBounds(S(pad), S(top), S(204), S(32));
        _pause.SetBounds(S(pad + fullW - 164), S(top), S(86), S(32));
        _quit.SetBounds(S(pad + fullW - 70), S(top), S(70), S(32));

        var client = new Size(S(pad * 2 + fullW), S(top + 32 + pad));
        ClientSize = client;
        if (IsHandleCreated) Size += client - ClientSize; // caption height differs between monitors
        ResumeLayout(true);
        Invalidate(true);
    }

    public void UpdateView(TempReading reading, bool connected, bool paused, string? problem)
    {
        _cpu.Update(reading.Cpu, _monitor.CpuProblem ?? _monitor.CpuName);
        _gpu.Update(reading.Gpu, _monitor.ActiveGpu?.Name ?? "No supported GPU found");
        _gpuPicker.Text = _settings.GpuSensorId is null ? "Automatic" : _monitor.ActiveGpu?.Name ?? "Automatic";

        if (paused) _status.Set("Paused", Theme.Warm);
        else if (connected) _status.Set("Connected", Theme.Good);
        else _status.Set(problem ?? "Not connected", Theme.Hot);
        _pause.Text = paused ? "Resume" : "Pause";
    }

    private void ShowGpuMenu()
    {
        var menu = new ContextMenuStrip { Renderer = new DarkMenuRenderer(), Font = Font };
        void Add(string text, string? id) =>
            menu.Items.Add(new ToolStripMenuItem(text, null, (_, _) => { _settings.GpuSensorId = id; Changed(); })
            {
                Checked = _settings.GpuSensorId == id
            });

        Add("Automatic", null);
        foreach (GpuDevice g in _monitor.Gpus) Add(g.Name, g.Id);
        menu.Closed += (_, _) => BeginInvoke(new Action(menu.Dispose));
        menu.Show(_gpuPicker, 0, _gpuPicker.Height + S(4));
    }

    private void Changed()
    {
        _settings.Save();
        _actions.SettingsChanged();
    }

    public void CloseForReal()
    {
        _closing = true;
        Close();
        Dispose();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Dwm(20, 1);                                  // dark caption
        Dwm(35, ColorTranslator.ToWin32(Theme.Window)); // caption colour (Windows 11)
        Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(area.X + (area.Width - Width) / 2, area.Y + (area.Height - Height) / 2);
        ApplyScale(GetDpiForWindow(Handle) / 96f);
    }

    private void Dwm(int attribute, int value) => DwmSetWindowAttribute(Handle, attribute, ref value, sizeof(int));

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // A bare WM_CLOSE from another program arrives as TaskManagerClosing
        if (!_closing && e.CloseReason is (CloseReason.UserClosing or CloseReason.TaskManagerClosing))
        {
            e.Cancel = true;
            BeginInvoke(_actions.Hide);
        }
        base.OnFormClosing(e);
    }

    protected override void WndProc(ref Message m)
    {
        const int WM_DPICHANGED = 0x02E0;
        if (m.Msg == WM_DPICHANGED)
        {
            Location = new Point(Marshal.ReadInt32(m.LParam), Marshal.ReadInt32(m.LParam, 4));
            ApplyScale((m.WParam.ToInt64() & 0xFFFF) / 96f);
            return;
        }
        base.WndProc(ref m);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) _font?.Dispose();
    }

    [DllImport("user32.dll")] private static extern int GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int GetDpiForSystem();
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private sealed class StatusLabel : Control
    {
        private Color _dot = Theme.Warm;

        public StatusLabel()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            SetStyle(ControlStyles.Selectable, false);
            AccessibleRole = AccessibleRole.StaticText;
        }

        public void Set(string text, Color dot)
        {
            if (Text == text && _dot == dot) return;
            Text = text;
            _dot = dot;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Theme.Window);
            float d = Height * 0.25f;
            Theme.FillRound(e.Graphics, _dot, new RectangleF(2, (Height - d) / 2f, d, d), d);
            int x = (int)(d * 2) + 2;
            TextRenderer.DrawText(e.Graphics, Text, Font, new Rectangle(x, 0, Width - x, Height), Theme.TextDim,
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        }
    }
}
