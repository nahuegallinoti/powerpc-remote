using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace PowerPC.Agent;

/// <summary>
/// Captura de pantalla con GDI: copia y reduce en un solo paso (StretchBlt), dibuja el cursor y codifica a JPEG.
/// </summary>
public sealed class ScreenCapture : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    struct CURSORINFO { public int cbSize, flags; public IntPtr hCursor; public POINT pt; }
    [StructLayout(LayoutKind.Sequential)]
    struct ICONINFO { public bool fIcon; public int xHotspot, yHotspot; public IntPtr hbmMask, hbmColor; }

    [DllImport("user32.dll")] static extern bool GetCursorInfo(ref CURSORINFO ci);
    [DllImport("user32.dll")] static extern bool GetIconInfo(IntPtr h, out ICONINFO ii);
    [DllImport("user32.dll")] static extern bool DrawIconEx(IntPtr hdc, int x, int y, IntPtr h, int cx, int cy, int step, IntPtr brush, int flags);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
    [DllImport("gdi32.dll")] static extern bool StretchBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, int rop);
    [DllImport("gdi32.dll")] static extern int SetStretchBltMode(IntPtr hdc, int mode);
    [DllImport("gdi32.dll")] static extern bool SetBrushOrgEx(IntPtr hdc, int x, int y, IntPtr pt);

    const int SRCCOPY = 0x00CC0020, HALFTONE = 4;
    static readonly ImageCodecInfo Jpeg = ImageCodecInfo.GetImageEncoders().First(e => e.FormatID == ImageFormat.Jpeg.Guid);

    Bitmap? _bmp;

    public sealed record Monitor(int Index, string Name, int X, int Y, int W, int H, bool Primary);

    public static List<Monitor> Monitors() =>
        Screen.AllScreens.Select((s, i) => new Monitor(i, s.DeviceName.TrimStart('\\', '.'), s.Bounds.X, s.Bounds.Y,
            s.Bounds.Width, s.Bounds.Height, s.Primary)).ToList();

    /// <summary>Captura el monitor indicado reducido a maxWidth y lo devuelve como JPEG.</summary>
    public byte[] Grab(Monitor m, int maxWidth, int quality, bool cursor = true)
    {
        var w = Math.Min(maxWidth, m.W);
        var h = (int)Math.Round(m.H * (w / (double)m.W));
        if (_bmp == null || _bmp.Width != w || _bmp.Height != h)
        {
            _bmp?.Dispose();
            _bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        }

        using (var g = Graphics.FromImage(_bmp))
        {
            var dst = g.GetHdc();
            var src = GetDC(IntPtr.Zero);
            try
            {
                if (w == m.W) BitBlt(dst, 0, 0, w, h, src, m.X, m.Y, SRCCOPY);
                else
                {
                    SetStretchBltMode(dst, HALFTONE);
                    SetBrushOrgEx(dst, 0, 0, IntPtr.Zero);
                    StretchBlt(dst, 0, 0, w, h, src, m.X, m.Y, m.W, m.H, SRCCOPY);
                }
                if (cursor) DrawCursor(dst, m, w / (double)m.W);
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, src);
                g.ReleaseHdc(dst);
            }
        }

        using var ms = new MemoryStream(128 * 1024);
        using var ep = new EncoderParameters(1);
        ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)Math.Clamp(quality, 20, 95));
        _bmp.Save(ms, Jpeg, ep);
        return ms.ToArray();
    }

    /// <summary>El cursor se dibuja a tamaño real (no reducido) para que se vea bien en el teléfono.</summary>
    static void DrawCursor(IntPtr hdc, Monitor m, double scale)
    {
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci) || ci.flags != 1 /* CURSOR_SHOWING */) return;
        if (!GetIconInfo(ci.hCursor, out var ii)) return;
        try
        {
            var size = (int)Math.Clamp(32 * Math.Max(scale * 2, 0.75), 24, 48);
            var hs = size / 32.0;
            var x = (int)((ci.pt.X - m.X) * scale - ii.xHotspot * hs);
            var y = (int)((ci.pt.Y - m.Y) * scale - ii.yHotspot * hs);
            if (ci.pt.X < m.X || ci.pt.Y < m.Y || ci.pt.X >= m.X + m.W || ci.pt.Y >= m.Y + m.H) return;
            DrawIconEx(hdc, x, y, ci.hCursor, size, size, 0, IntPtr.Zero, 0x0003 /* DI_NORMAL */);
        }
        finally
        {
            if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
            if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
        }
    }

    public void Dispose() => _bmp?.Dispose();
}
