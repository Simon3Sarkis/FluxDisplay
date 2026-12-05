using System.Drawing.Drawing2D;
using System.Reflection;
using System.Runtime.InteropServices;

namespace FluxDisplay;

/// <summary>
/// Loads the embedded multi-resolution Fluent app icon for the window and connected tray state,
/// and renders an amber variant when disconnected or paused.
/// </summary>
public static class IconFactory
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public static Icon CreateTrayIcon(bool connected)
    {
        if (connected)
        {
            using Stream? stream = Assembly.GetExecutingAssembly()
                .GetManifestResourceStream("FluxDisplay.Resources.FluxDisplay.ico");
            if (stream is not null)
                return new Icon(stream, 32, 32);
        }

        const int size = 32;
        using var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        Color bg = Color.FromArgb(24, 26, 32);
        Color accent = connected
            ? Color.FromArgb(96, 205, 255)   // Windows 11 Fluent Blue fallback
            : Color.FromArgb(245, 183, 73);  // Amber when disconnected/paused

        using var bgBrush = new SolidBrush(bg);
        using var borderPen = new Pen(accent, 2.2f);
        using var path = RoundedRect(new RectangleF(2, 2, size - 4, size - 4), 7f);
        g.FillPath(bgBrush, path);
        g.DrawPath(borderPen, path);

        using var cpuBrush = new SolidBrush(accent);
        using var gpuBrush = new SolidBrush(Color.FromArgb(148, 163, 184));

        FillRoundedRect(g, cpuBrush, new RectangleF(7, 9, 18, 5), 2.5f);
        FillRoundedRect(g, gpuBrush, new RectangleF(7, 18, 13, 5), 2.5f);

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using Icon temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath RoundedRect(RectangleF bounds, float radius)
    {
        float d = radius * 2f;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static void FillRoundedRect(Graphics g, Brush brush, RectangleF rect, float radius)
    {
        using var path = RoundedRect(rect, radius);
        g.FillPath(brush, path);
    }
}
