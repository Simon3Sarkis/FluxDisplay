using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace FluxDisplay;

internal static class IconFactory
{
    /// <summary>The icon already inside our exe, so it is not embedded a second time.</summary>
    public static Icon AppIcon() => Icon.ExtractAssociatedIcon(Application.ExecutablePath)!;

    /// <summary>The app icon with an amber dot: paused or disconnected.</summary>
    public static Icon WithWarningDot(Icon icon)
    {
        using Bitmap bmp = icon.ToBitmap();
        using (Graphics g = Graphics.FromImage(bmp))
        {
            float d = bmp.Width * 0.45f;
            Theme.FillRound(g, Theme.Window, new RectangleF(bmp.Width - d, bmp.Height - d, d, d), d);
            Theme.FillRound(g, Theme.Warm, new RectangleF(bmp.Width - d + 2, bmp.Height - d + 2, d - 4, d - 4), d);
        }
        IntPtr handle = bmp.GetHicon();
        try
        {
            using Icon borrowed = Icon.FromHandle(handle);
            return (Icon)borrowed.Clone();
        }
        finally { DestroyIcon(handle); }
    }

    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
}
