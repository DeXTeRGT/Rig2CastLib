using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace Rig2Cast.StationBridge.Windows;

internal static class AppIcon
{
    public static Icon Create()
    {
        using var bitmap = new Bitmap(32, 32);
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.Clear(Color.FromArgb(8, 15, 24));
            using var border = new Pen(Color.FromArgb(58, 220, 232), 2f);
            using GraphicsPath outline = RoundedRectangle(new RectangleF(2.5f, 2.5f, 27f, 27f), 6f);
            graphics.DrawPath(border, outline);
            using var wave = new Pen(Color.FromArgb(78, 225, 238), 2.4f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };
            PointF[] points =
            [
                new(6, 17), new(10, 17), new(13, 10), new(17, 23), new(20, 14), new(23, 17), new(27, 17)
            ];
            graphics.DrawLines(wave, points);
        }

        IntPtr handle = bitmap.GetHicon();
        try
        {
            using Icon temporary = Icon.FromHandle(handle);
            return (Icon)temporary.Clone();
        }
        finally { _ = DestroyIcon(handle); }
    }

    private static GraphicsPath RoundedRectangle(RectangleF bounds, float radius)
    {
        float diameter = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr handle);
}
