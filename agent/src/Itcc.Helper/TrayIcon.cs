// The tray icon, drawn in code when the helper starts (no image file to ship or sign): a GOLDNET-blue rounded square
// with "IT" in white, at the size Windows asks for small icons on this screen. While ITCC Support is on (10 Dec 2026) it
// carries a green dot in its corner, so the user sees at a glance that a technician may be working on the PC.
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace Itcc.Helper;

internal static partial class TrayIcon
{
    public static Icon Create(bool supportOn = false)
    {
        var size = Math.Max(16, SystemInformation.SmallIconSize.Width);
        using var bitmap = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);
            using var path = Rounded(new RectangleF(0, 0, size - 1, size - 1), size / 4f);
            using var fill = new SolidBrush(SupportForm.Brand);
            g.FillPath(fill, path);
            using var font = new Font(FontFamily.GenericSansSerif, size * 0.45f, FontStyle.Bold, GraphicsUnit.Pixel);
            using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("IT", font, Brushes.White, new RectangleF(0, 0, size, size + 1), format);
            if (supportOn)
            {
                var d = size * 0.42f;
                var dot = new RectangleF(size - d - 0.5f, size - d - 0.5f, d, d);
                using var ring = new SolidBrush(Color.White);
                g.FillEllipse(ring, RectangleF.Inflate(dot, 1f, 1f));
                using var green = new SolidBrush(Color.FromArgb(0x2D, 0xA4, 0x4E));
                g.FillEllipse(green, dot);
            }
        }
        var handle = bitmap.GetHicon();
        try
        {
            using var temporary = Icon.FromHandle(handle);
            return (Icon)temporary.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    /// <summary>A rounded rectangle path (the logo's shape).</summary>
    public static GraphicsPath Rounded(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(IntPtr handle);
}
