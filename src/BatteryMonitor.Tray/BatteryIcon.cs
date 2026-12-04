using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace BatteryMonitor.Tray;

/// <summary>Draws the tray icon: a battery glyph whose fill follows the charge level.</summary>
internal static class BatteryIcon
{
    public const int LowPercent = 20;

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    public static Color FillColor(int percent, bool onAc) =>
        percent is >= 0 and < LowPercent && !onAc ? Color.FromArgb(230, 60, 50)
        : onAc ? Color.FromArgb(70, 190, 110)
        : Color.FromArgb(240, 240, 240);

    /// <summary>Returns an icon the caller owns; free it with <see cref="Destroy"/>.</summary>
    public static Icon Create(int percent, bool onAc, bool unknown)
    {
        const int size = 32;
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            var outline = unknown ? Color.FromArgb(150, 150, 150) : Color.FromArgb(235, 235, 235);
            using var pen = new Pen(outline, 2.4f);
            var body = new Rectangle(2, 8, 24, 16);
            g.DrawRectangle(pen, body);
            using var nub = new SolidBrush(outline);
            g.FillRectangle(nub, 27, 13, 3, 6);

            if (!unknown && percent >= 0)
            {
                int fillW = (int)Math.Round(19.0 * Math.Clamp(percent, 0, 100) / 100.0);
                if (percent > 0 && fillW < 2) fillW = 2;
                using var fill = new SolidBrush(FillColor(percent, onAc));
                g.FillRectangle(fill, 5, 11, fillW, 10);
            }
            else
            {
                using var f = new Font("Segoe UI", 11f, FontStyle.Bold, GraphicsUnit.Pixel);
                g.DrawString("?", f, nub, 9, 9);
            }
        }

        IntPtr h = bmp.GetHicon();
        try { using var tmp = Icon.FromHandle(h); return (Icon)tmp.Clone(); }
        finally { DestroyIcon(h); }
    }

    public static void Destroy(Icon? icon) => icon?.Dispose();
}
