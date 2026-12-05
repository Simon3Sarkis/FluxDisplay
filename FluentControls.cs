using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace FluxDisplay;

internal static class FluentTheme
{
    public static readonly Color WindowBg = Color.FromArgb(32, 32, 32);         // #202020 Win11 Dark Mica base
    public static readonly Color CardBg = Color.FromArgb(43, 43, 43);           // #2B2B2B Layer Fill Dark
    public static readonly Color CardBorder = Color.FromArgb(56, 56, 56);       // #383838 Card Stroke Dark
    public static readonly Color ControlBg = Color.FromArgb(51, 51, 51);        // #333333 Control Fill Dark
    public static readonly Color ControlHover = Color.FromArgb(62, 62, 62);     // #3E3E3E
    public static readonly Color ControlPressed = Color.FromArgb(42, 42, 42);   // #2A2A2A
    public static readonly Color ControlBorder = Color.FromArgb(72, 72, 72);    // #484848
    public static readonly Color Divider = Color.FromArgb(54, 54, 54);          // #363636

    public static readonly Color Accent = Color.FromArgb(96, 205, 255);         // #60CDFF Win11 Dark Accent
    public static readonly Color AccentFill = Color.FromArgb(0, 120, 212);      // #0078D4 Win11 Accent Button
    public static readonly Color AccentHover = Color.FromArgb(24, 134, 219);
    public static readonly Color AccentPressed = Color.FromArgb(0, 102, 184);

    public static readonly Color TextPrimary = Color.FromArgb(255, 255, 255);
    public static readonly Color TextSecondary = Color.FromArgb(172, 172, 172);
    public static readonly Color TextMuted = Color.FromArgb(130, 130, 130);

    public static readonly Color Success = Color.FromArgb(108, 203, 95);        // #6CCB5F Win11 System Green
    public static readonly Color Warning = Color.FromArgb(245, 183, 73);        // #F5B749
    public static readonly Color Danger = Color.FromArgb(255, 118, 126);        // #FF767E
    public static readonly Color DangerBg = Color.FromArgb(68, 36, 40);
    public static readonly Color DangerHover = Color.FromArgb(92, 42, 48);
    public static readonly Color DangerBorder = Color.FromArgb(120, 56, 62);

    private static readonly string BodyFontFamily = ResolveFont("Segoe UI Variable Text", "Segoe UI");
    private static readonly string DisplayFontFamily = ResolveFont("Segoe UI Variable Display", "Segoe UI");

    private static string ResolveFont(string preferred, string fallback)
    {
        try
        {
            using var probe = new Font(preferred, 10f);
            if (probe.Name.Equals(preferred, StringComparison.OrdinalIgnoreCase))
                return preferred;
        }
        catch
        {
            // Ignore and use fallback
        }
        return fallback;
    }

    public static Font Body(float size, FontStyle style = FontStyle.Regular) => new(BodyFontFamily, size, style);
    public static Font Display(float size, FontStyle style = FontStyle.Regular) => new(DisplayFontFamily, size, style);

    // Cached shared fonts to avoid per-paint GDI allocations
    public static readonly Font FontBody8 = Body(8f);
    public static readonly Font FontBody85Bold = Body(8.5f, FontStyle.Bold);
    public static readonly Font FontBody9 = Body(9f);
    public static readonly Font FontBody95 = Body(9.5f);
    public static readonly Font FontBody95Bold = Body(9.5f, FontStyle.Bold);
    public static readonly Font FontDisplay13 = Display(13f);
    public static readonly Font FontDisplay15Bold = Display(15f, FontStyle.Bold);
    public static readonly Font FontDisplay26Bold = Display(26f, FontStyle.Bold);

    public static GraphicsPath RoundedRect(RectangleF rect, float radius)
    {
        float r = Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2f);
        float d = r * 2f;
        var path = new GraphicsPath();
        if (d <= 0.5f)
        {
            path.AddRectangle(rect);
            return path;
        }
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    [DllImport("uxtheme.dll", EntryPoint = "#135", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int SetPreferredAppMode(int preferredAppMode);

    [DllImport("uxtheme.dll", EntryPoint = "#136", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern void FlushMenuThemes();

    public static void EnableProcessDarkMode()
    {
        try
        {
            _ = SetPreferredAppMode(2); // ForceDark
            FlushMenuThemes();
        }
        catch
        {
            // Older Windows builds may not expose undocumented uxtheme ordinals
        }
    }
}

/// <summary>
/// Rounded Windows 11 Settings-style surface card.
/// </summary>
internal class FluentCard : Panel
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int CornerRadius { get; set; } = 10;

    public FluentCard()
    {
        DoubleBuffered = true;
        BackColor = FluentTheme.WindowBg;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using var path = FluentTheme.RoundedRect(rect, CornerRadius);
        using var fill = new SolidBrush(FluentTheme.CardBg);
        using var border = new Pen(FluentTheme.CardBorder, 1f);
        e.Graphics.FillPath(fill, path);
        e.Graphics.DrawPath(border, path);
    }
}

/// <summary>
/// Live CPU/GPU metric card with dynamic thermal gauge bar.
/// </summary>
internal sealed class FluentTempCard : Control
{
    private readonly string _title;
    private readonly Color _titleAccent;
    private float? _tempC;
    private string _sensorName = "Detecting...";

    public FluentTempCard(string title, Color titleAccent)
    {
        _title = title;
        _titleAccent = titleAccent;
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
    }

    public void UpdateReading(float? tempC, string sensorName)
    {
        if (_tempC == tempC && string.Equals(_sensorName, sensorName, StringComparison.Ordinal))
            return;
        _tempC = tempC;
        _sensorName = sensorName;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using var cardPath = FluentTheme.RoundedRect(rect, 10f);
        using var fill = new SolidBrush(FluentTheme.CardBg);
        using var border = new Pen(FluentTheme.CardBorder, 1f);
        g.FillPath(fill, cardPath);
        g.DrawPath(border, cardPath);

        // Title label (CPU / GPU)
        using var titleBrush = new SolidBrush(_titleAccent);
        g.DrawString(_title, FluentTheme.FontBody85Bold, titleBrush, 16, 12);

        // Temperature value + unit
        string numText = _tempC.HasValue ? $"{_tempC.Value:0.0}" : "--.-";
        using var valBrush = new SolidBrush(FluentTheme.TextPrimary);
        using var unitBrush = new SolidBrush(FluentTheme.TextSecondary);

        SizeF numSize = g.MeasureString(numText, FluentTheme.FontDisplay26Bold);
        g.DrawString(numText, FluentTheme.FontDisplay26Bold, valBrush, 14, 30);
        g.DrawString("°C", FluentTheme.FontDisplay13, unitBrush, 14 + numSize.Width - 6, 44);

        // Thermal progress bar
        float barX = 16;
        float barY = 82;
        float barW = Width - 32;
        float barH = 5;

        using var trackPath = FluentTheme.RoundedRect(new RectangleF(barX, barY, barW, barH), 2.5f);
        using var trackBrush = new SolidBrush(Color.FromArgb(62, 62, 62));
        g.FillPath(trackBrush, trackPath);

        if (_tempC.HasValue && _tempC.Value > 0f)
        {
            float pct = Math.Clamp(_tempC.Value / 100f, 0.04f, 1f);
            Color barColor = _tempC.Value switch
            {
                >= 80f => FluentTheme.Danger,
                >= 60f => FluentTheme.Warning,
                _ => _titleAccent
            };
            using var barPath = FluentTheme.RoundedRect(new RectangleF(barX, barY, barW * pct, barH), 2.5f);
            using var barBrush = new SolidBrush(barColor);
            g.FillPath(barBrush, barPath);
        }

        // Sensor subtitle
        var subRect = new Rectangle(16, 94, Width - 32, 18);
        TextRenderer.DrawText(
            g,
            _sensorName,
            FluentTheme.FontBody8,
            subRect,
            FluentTheme.TextMuted,
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter);
    }
}

/// <summary>
/// Sleek rounded connection status pill.
/// </summary>
internal sealed class FluentStatusPill : Control
{
    private string _text = "Connecting";
    private Color _dotColor = FluentTheme.Warning;
    private Color _bgTint = Color.FromArgb(54, 46, 28);
    private Color _borderTint = Color.FromArgb(88, 72, 36);

    public FluentStatusPill()
    {
        DoubleBuffered = true;
        Size = new Size(124, 26);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
    }

    public void SetState(string text, Color dotColor)
    {
        _text = text;
        _dotColor = dotColor;
        _bgTint = Color.FromArgb(
            32 + dotColor.R / 7,
            32 + dotColor.G / 7,
            32 + dotColor.B / 7);
        _borderTint = Color.FromArgb(
            42 + dotColor.R / 4,
            42 + dotColor.G / 4,
            42 + dotColor.B / 4);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using var path = FluentTheme.RoundedRect(rect, Height / 2f);
        using var fill = new SolidBrush(_bgTint);
        using var border = new Pen(_borderTint, 1f);
        g.FillPath(fill, path);
        g.DrawPath(border, path);

        using var dotBrush = new SolidBrush(_dotColor);
        g.FillEllipse(dotBrush, 10, (Height - 7) / 2f, 7, 7);

        var textRect = new Rectangle(22, 0, Width - 28, Height);
        TextRenderer.DrawText(
            g,
            _text,
            FluentTheme.FontBody85Bold,
            textRect,
            FluentTheme.TextPrimary,
            TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
    }
}

internal enum FluentButtonKind
{
    Secondary,
    Primary,
    Danger
}

/// <summary>
/// Windows 11 rounded Fluent button with hover and press feedback.
/// </summary>
internal sealed class FluentButton : Control
{
    private bool _hovered;
    private bool _pressed;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public FluentButtonKind Kind { get; set; } = FluentButtonKind.Secondary;

    public FluentButton(string text, FluentButtonKind kind = FluentButtonKind.Secondary)
    {
        Text = text;
        Kind = kind;
        DoubleBuffered = true;
        Cursor = Cursors.Hand;
        Font = FluentTheme.Body(9.5f, kind == FluentButtonKind.Primary ? FontStyle.Bold : FontStyle.Regular);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnMouseEnter(EventArgs e) { _hovered = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hovered = false; _pressed = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _pressed = true; Invalidate(); } base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _pressed = false; Invalidate(); base.OnMouseUp(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        (Color bg, Color border, Color fg) = Kind switch
        {
            FluentButtonKind.Primary => (
                _pressed ? FluentTheme.AccentPressed : _hovered ? FluentTheme.AccentHover : FluentTheme.AccentFill,
                Color.FromArgb(40, 150, 232),
                Color.White),
            FluentButtonKind.Danger => (
                _pressed ? Color.FromArgb(56, 28, 32) : _hovered ? FluentTheme.DangerHover : FluentTheme.DangerBg,
                FluentTheme.DangerBorder,
                FluentTheme.Danger),
            _ => (
                _pressed ? FluentTheme.ControlPressed : _hovered ? FluentTheme.ControlHover : FluentTheme.ControlBg,
                FluentTheme.ControlBorder,
                FluentTheme.TextPrimary)
        };

        var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using var path = FluentTheme.RoundedRect(rect, 6f);
        using var fill = new SolidBrush(bg);
        using var pen = new Pen(border, 1f);
        g.FillPath(fill, path);
        g.DrawPath(pen, path);

        TextRenderer.DrawText(
            g,
            Text,
            Font,
            ClientRectangle,
            fg,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }
}

/// <summary>
/// Authentic Windows 11 pill toggle switch.
/// </summary>
internal sealed class FluentToggleSwitch : Control
{
    private bool _checked;
    private bool _hovered;

    public event EventHandler? CheckedChanged;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Checked
    {
        get => _checked;
        set
        {
            if (_checked == value) return;
            _checked = value;
            Invalidate();
            CheckedChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public FluentToggleSwitch()
    {
        DoubleBuffered = true;
        Size = new Size(44, 22);
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
    }

    protected override void OnMouseEnter(EventArgs e) { _hovered = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hovered = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnClick(EventArgs e) { Checked = !Checked; base.OnClick(e); }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Space or Keys.Enter)
        {
            Checked = !Checked;
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var trackRect = new RectangleF(1f, 1f, Width - 2f, Height - 2f);
        using var trackPath = FluentTheme.RoundedRect(trackRect, (Height - 2f) / 2f);

        if (_checked)
        {
            Color fillCol = _hovered ? Color.FromArgb(124, 215, 255) : FluentTheme.Accent;
            using var fill = new SolidBrush(fillCol);
            g.FillPath(fill, trackPath);

            float knobSize = _hovered ? 14f : 12.5f;
            float knobY = (Height - knobSize) / 2f;
            float knobX = Width - knobSize - 5f;
            using var knobBrush = new SolidBrush(Color.FromArgb(24, 24, 24));
            g.FillEllipse(knobBrush, knobX, knobY, knobSize, knobSize);
        }
        else
        {
            Color fillCol = _hovered ? Color.FromArgb(56, 56, 56) : Color.FromArgb(43, 43, 43);
            using var fill = new SolidBrush(fillCol);
            using var border = new Pen(Color.FromArgb(156, 156, 156), 1.2f);
            g.FillPath(fill, trackPath);
            g.DrawPath(border, trackPath);

            float knobSize = _hovered ? 14f : 12.5f;
            float knobY = (Height - knobSize) / 2f;
            float knobX = 5f;
            using var knobBrush = new SolidBrush(Color.FromArgb(212, 212, 212));
            g.FillEllipse(knobBrush, knobX, knobY, knobSize, knobSize);
        }
    }
}

/// <summary>
/// Custom-painted Windows 11 dark-mode ComboBox with zero legacy Win32 gray chrome.
/// </summary>
internal sealed class FluentComboBox : ComboBox
{
    private const int WM_PAINT = 0x000F;
    private bool _hovered;

    public FluentComboBox()
    {
        DropDownStyle = ComboBoxStyle.DropDownList;
        DrawMode = DrawMode.OwnerDrawFixed;
        FlatStyle = FlatStyle.Flat;
        ItemHeight = 24;
        BackColor = FluentTheme.ControlBg;
        ForeColor = FluentTheme.TextPrimary;
        Font = FluentTheme.Body(9f);
        IntegralHeight = false;
        MaxDropDownItems = 8;
    }

    protected override void OnMouseEnter(EventArgs e) { _hovered = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hovered = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0)
            return;

        bool selected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
        Color bg = selected ? Color.FromArgb(64, 64, 64) : Color.FromArgb(44, 44, 44);

        using var bgBrush = new SolidBrush(bg);
        e.Graphics.FillRectangle(bgBrush, e.Bounds);

        if (selected)
        {
            using var accentBar = new SolidBrush(FluentTheme.Accent);
            e.Graphics.FillRectangle(accentBar, e.Bounds.X + 2, e.Bounds.Y + 4, 3, e.Bounds.Height - 8);
        }

        string text = GetItemText(Items[e.Index]) ?? string.Empty;
        var textRect = new Rectangle(e.Bounds.X + 10, e.Bounds.Y, e.Bounds.Width - 16, e.Bounds.Height);
        TextRenderer.DrawText(
            e.Graphics,
            text,
            Font,
            textRect,
            FluentTheme.TextPrimary,
            TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);

        if (m.Msg == WM_PAINT)
        {
            using Graphics g = Graphics.FromHwnd(Handle);
            g.SmoothingMode = SmoothingMode.AntiAlias;

            // Paint over Win32 default border & dropdown arrow with clean Windows 11 dark style
            using var outerClear = new SolidBrush(FluentTheme.CardBg);
            g.FillRectangle(outerClear, ClientRectangle);

            var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            using var path = FluentTheme.RoundedRect(rect, 6f);
            Color fillCol = _hovered || DroppedDown ? FluentTheme.ControlHover : FluentTheme.ControlBg;
            Color borderCol = Focused || DroppedDown ? FluentTheme.Accent : FluentTheme.ControlBorder;

            using var fill = new SolidBrush(fillCol);
            using var border = new Pen(borderCol, 1f);
            g.FillPath(fill, path);
            g.DrawPath(border, path);

            // Selected item text
            string text = SelectedIndex >= 0 ? (GetItemText(Items[SelectedIndex]) ?? string.Empty) : string.Empty;
            var textRect = new Rectangle(10, 0, Width - 32, Height);
            TextRenderer.DrawText(
                g,
                text,
                Font,
                textRect,
                FluentTheme.TextPrimary,
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

            // Crisp vector chevron
            float cx = Width - 16f;
            float cy = Height / 2f - 1.5f;
            using var chevronPen = new Pen(FluentTheme.TextSecondary, 1.4f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };
            g.DrawLines(chevronPen,
            [
                new PointF(cx - 4f, cy),
                new PointF(cx, cy + 4f),
                new PointF(cx + 4f, cy)
            ]);
        }
    }
}

/// <summary>
/// Windows 11 Dark Mode renderer for the taskbar system tray context menu.
/// </summary>
internal sealed class FluentDarkMenuRenderer : ToolStripProfessionalRenderer
{
    public FluentDarkMenuRenderer() : base(new DarkColorTable())
    {
        RoundedEdges = true;
    }

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        using var brush = new SolidBrush(Color.FromArgb(44, 44, 44));
        e.Graphics.FillRectangle(brush, e.AffectedBounds);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        var rect = new Rectangle(0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        using var pen = new Pen(Color.FromArgb(68, 68, 68), 1f);
        e.Graphics.DrawRectangle(pen, rect);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Enabled)
            return;

        if (e.Item.Selected)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var rect = new RectangleF(4, 1, e.Item.Width - 8, e.Item.Height - 2);
            using var path = FluentTheme.RoundedRect(rect, 5f);
            using var fill = new SolidBrush(Color.FromArgb(62, 62, 62));
            e.Graphics.FillPath(fill, path);
        }
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? FluentTheme.TextPrimary : FluentTheme.TextSecondary;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        int y = e.Item.Height / 2;
        using var pen = new Pen(Color.FromArgb(62, 62, 62), 1f);
        e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var r = e.ImageRectangle;
        using var pen = new Pen(FluentTheme.Accent, 2f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        e.Graphics.DrawLines(pen,
        [
            new PointF(r.Left + 3, r.Top + r.Height * 0.52f),
            new PointF(r.Left + r.Width * 0.42f, r.Bottom - 4),
            new PointF(r.Right - 3, r.Top + 4)
        ]);
    }

    private sealed class DarkColorTable : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Color.FromArgb(44, 44, 44);
        public override Color ImageMarginGradientBegin => Color.FromArgb(44, 44, 44);
        public override Color ImageMarginGradientMiddle => Color.FromArgb(44, 44, 44);
        public override Color ImageMarginGradientEnd => Color.FromArgb(44, 44, 44);
        public override Color MenuBorder => Color.FromArgb(68, 68, 68);
        public override Color MenuItemBorder => Color.Transparent;
        public override Color MenuItemSelected => Color.FromArgb(62, 62, 62);
    }
}
