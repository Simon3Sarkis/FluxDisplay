using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace FluxDisplay;

internal static class Theme
{
    public static readonly Color Window = Color.FromArgb(28, 28, 30);
    public static readonly Color Card = Color.FromArgb(40, 40, 43);
    public static readonly Color Control = Color.FromArgb(56, 56, 60);
    public static readonly Color ControlHover = Color.FromArgb(68, 68, 73);
    public static readonly Color Line = Color.FromArgb(54, 54, 58);
    public static readonly Color Text = Color.FromArgb(245, 245, 247);
    public static readonly Color TextDim = Color.FromArgb(165, 165, 172);
    public static readonly Color Accent = Color.FromArgb(96, 205, 255);
    public static readonly Color Good = Color.FromArgb(108, 203, 95);
    public static readonly Color Warm = Color.FromArgb(245, 183, 73);
    public static readonly Color Hot = Color.FromArgb(255, 110, 118);

    public static Color ForTemp(float? c) => c >= 90f ? Hot : c >= 75f ? Warm : Accent;

    private static readonly string TextFamily = Installed("Segoe UI Variable Text", "Segoe UI");
    private static readonly string NumberFamily = Installed("Segoe UI Variable Display Semib", "Segoe UI Semibold");

    private static string Installed(string wanted, string fallback)
    {
        using var probe = new Font(wanted, 10f);
        return probe.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase) ? wanted : fallback;
    }

    public static Font TextFont(float px) => new(TextFamily, px, GraphicsUnit.Pixel);
    public static Font NumberFont(float px) => new(NumberFamily, px, GraphicsUnit.Pixel);

    public static void FillRound(Graphics g, Color color, RectangleF r, float radius)
    {
        float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
        using var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        using var brush = new SolidBrush(color);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.FillPath(brush, path);
        g.PixelOffsetMode = PixelOffsetMode.Default;
    }

    [DllImport("uxtheme.dll", EntryPoint = "#135")]
    private static extern int SetPreferredAppMode(int mode);

    public static void EnableDarkMenus()
    {
        try { SetPreferredAppMode(2); }
        catch (EntryPointNotFoundException) { } // undocumented, missing on older Windows 10
    }
}

/// <summary>The last minute or so of one temperature. Owned by the tray so the graph survives closing the window.</summary>
internal sealed class History
{
    public const int Capacity = 60;
    private readonly float[] _values = new float[Capacity];
    private int _next;
    public int Count { get; private set; }

    public void Add(float? value)
    {
        if (value is not float v) return;
        _values[_next] = v;
        _next = (_next + 1) % Capacity;
        if (Count < Capacity) Count++;
    }

    public void Clear() => Count = 0;

    /// <summary>0 is the oldest sample.</summary>
    public float this[int i] => _values[(_next - Count + i + Capacity) % Capacity];
}

/// <summary>Rounded panel. Child layout is done by the form.</summary>
internal class Card : Panel
{
    public Card()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        BackColor = Theme.Window;
    }

    /// <summary>Pixels per 96-dpi unit, set by the form.</summary>
    public float Scaling = 1f;
    protected int S(float v) => (int)Math.Round(v * Scaling);

    protected override void OnPaint(PaintEventArgs e) =>
        Theme.FillRound(e.Graphics, Theme.Card, ClientRectangle, S(10));
}

/// <summary>One big temperature with its device name and a quiet history line.</summary>
internal sealed class TempCard : Card
{
    private readonly string _title;
    private readonly History _history;
    private float? _temp;
    private string _device = "";
    private Font? _number, _unit, _label;

    public TempCard(string title, History history)
    {
        _title = title;
        _history = history;
        AccessibleRole = AccessibleRole.StaticText;
    }

    public void SetScale(float scale)
    {
        DisposeFonts();
        Scaling = scale;
        _number = Theme.NumberFont(42 * scale);
        _unit = Theme.TextFont(17 * scale);
        _label = Theme.TextFont(12.5f * scale);
    }

    public void Update(float? temp, string device)
    {
        _temp = temp;
        _device = device;
        AccessibleName = $"{_title} {Format(temp)} °C, {device}";
        Invalidate();
    }

    public static string Format(float? c) => c is float v ? v.ToString("0.0") : "--.-";

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Graphics g = e.Graphics;
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;

        DrawHistory(g);

        TextRenderer.DrawText(g, _title, _label, new Point(S(16), S(14)), Theme.TextDim, flags);

        string text = Format(_temp);
        int width = TextRenderer.MeasureText(g, text, _number, Size.Empty, flags).Width;
        TextRenderer.DrawText(g, text, _number, new Point(S(14), S(31)), _temp is null ? Theme.TextDim : Theme.Text, flags);
        TextRenderer.DrawText(g, "°C", _unit, new Point(S(14) + width + S(4), S(41)), Theme.TextDim, flags);

        TextRenderer.DrawText(g, _device, _label,
            new Rectangle(S(16), S(84), Width - S(32), S(20)), Theme.TextDim, flags | TextFormatFlags.EndEllipsis);
    }

    /// <summary>Newest sample sits at the right edge; at least 10 degrees tall so idle noise stays flat.</summary>
    private void DrawHistory(Graphics g)
    {
        int n = _history.Count;
        if (n < 2) return;

        float min = float.MaxValue, max = float.MinValue;
        for (int i = 0; i < n; i++) { min = Math.Min(min, _history[i]); max = Math.Max(max, _history[i]); }
        float range = Math.Max(10f, max - min), low = (min + max - range) / 2f;

        float left = S(16), right = Width - S(16), top = S(114), height = S(28);
        float step = (right - left) / (History.Capacity - 1);
        var line = new PointF[n];
        for (int i = 0; i < n; i++)
            line[i] = new PointF(right - (n - 1 - i) * step, top + height - (_history[i] - low) / range * height);

        Color color = Theme.ForTemp(_temp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(color, 1.75f * Scaling) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLines(pen, line);
        float dot = 2.75f * Scaling;
        using var brush = new SolidBrush(color);
        g.FillEllipse(brush, line[n - 1].X - dot, line[n - 1].Y - dot, dot * 2, dot * 2);
    }

    private void DisposeFonts() { _number?.Dispose(); _unit?.Dispose(); _label?.Dispose(); }

    protected override void Dispose(bool disposing)
    {
        if (disposing) DisposeFonts();
        base.Dispose(disposing);
    }
}

/// <summary>Flat rounded button. A real Button, so keyboard and screen readers work.</summary>
internal sealed class FlatButton : Button
{
    private bool _hover;

    public FlatButton(string text)
    {
        Text = text;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; base.OnMouseEnter(e); Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; base.OnMouseLeave(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent is Card ? Theme.Card : Theme.Window);
        float radius = Height * 0.2f;
        bool focus = Focused && ShowFocusCues;
        if (focus) Theme.FillRound(e.Graphics, Theme.Accent, ClientRectangle, radius);
        RectangleF body = ClientRectangle;
        if (focus) body.Inflate(-2, -2);
        Theme.FillRound(e.Graphics, _hover ? Theme.ControlHover : Theme.Control, body, radius);
        TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, Theme.Text,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
}

/// <summary>On/off switch built on CheckBox.</summary>
internal sealed class Toggle : CheckBox
{
    public Toggle()
    {
        AutoSize = false;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(Theme.Card);
        RectangleF track = ClientRectangle;
        if (Focused && ShowFocusCues) Theme.FillRound(g, Theme.Text, track, Height);
        track.Inflate(-2, -2);
        Theme.FillRound(g, Checked ? Theme.Accent : Theme.ControlHover, track, Height);
        float knob = track.Height * 0.68f, gap = (track.Height - knob) / 2f;
        float x = Checked ? track.Right - gap - knob : track.X + gap;
        using var brush = new SolidBrush(Checked ? Theme.Window : Theme.Text);
        g.FillEllipse(brush, x, track.Y + gap, knob, knob);
    }
}

/// <summary>Row of choices; one RadioButton each, so arrow keys work.</summary>
internal sealed class Segments : Panel
{
    public event Action<int>? Picked;

    public Segments(params string[] labels)
    {
        DoubleBuffered = true;
        BackColor = Theme.Card;
        for (int i = 0; i < labels.Length; i++)
        {
            int index = i;
            var option = new Option { Text = labels[i] };
            option.Click += (_, _) => Picked?.Invoke(index);
            Controls.Add(option);
        }
    }

    public void Select(int index)
    {
        for (int i = 0; i < Controls.Count; i++) ((Option)Controls[i]).Checked = i == index;
    }

    protected override void OnPaint(PaintEventArgs e) =>
        Theme.FillRound(e.Graphics, Theme.Window, ClientRectangle, Height * 0.2f);

    protected override void OnLayout(LayoutEventArgs e)
    {
        const int pad = 2;
        int n = Controls.Count, w = Width - pad * 2;
        for (int i = 0; i < n; i++)
            Controls[i].SetBounds(pad + w * i / n, pad, w * (i + 1) / n - w * i / n, Height - pad * 2);
    }

    private sealed class Option : RadioButton
    {
        public Option()
        {
            AutoSize = false;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Theme.Window);
            if (Checked)
                Theme.FillRound(e.Graphics, Focused && ShowFocusCues ? Theme.ControlHover : Theme.Control, ClientRectangle, Height * 0.2f);
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, Checked ? Theme.Text : Theme.TextDim,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
    }
}

/// <summary>Dark look for the tray and GPU menus.</summary>
internal sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
{
    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) => e.Graphics.Clear(Theme.Card);
    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        using var pen = new Pen(Theme.ControlHover);
        e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (e.Item.Enabled && e.Item.Selected)
            Theme.FillRound(e.Graphics, Theme.ControlHover, new RectangleF(4, 1, e.Item.Width - 8, e.Item.Height - 2), 5);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        // The base class paints disabled items in system grey, unreadable on a dark menu
        TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, e.TextRectangle,
            e.Item.Enabled ? Theme.Text : Theme.TextDim, e.TextFormat);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        using var pen = new Pen(Theme.ControlHover);
        e.Graphics.DrawLine(pen, 10, e.Item.Height / 2, e.Item.Width - 10, e.Item.Height / 2);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        Rectangle r = e.ImageRectangle;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(Theme.Accent, Math.Max(1.6f, r.Width / 9f)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        e.Graphics.DrawLines(pen, new[]
        {
            new PointF(r.Left + r.Width * 0.2f, r.Top + r.Height * 0.52f),
            new PointF(r.Left + r.Width * 0.42f, r.Top + r.Height * 0.74f),
            new PointF(r.Left + r.Width * 0.82f, r.Top + r.Height * 0.28f)
        });
    }
}
