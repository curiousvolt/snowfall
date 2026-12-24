using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace Snowfall;

/// <summary>
/// A screen-sized 32-bit image with a real alpha channel. We draw into it with ordinary
/// GDI+ calls, then hand it to Windows with UpdateLayeredWindow, which shows every pixel
/// exactly as transparent as we painted it. Fully transparent pixels also let the mouse through.
/// </summary>
internal sealed class LayeredCanvas : IDisposable
{
    private readonly IntPtr _memDc;
    private readonly IntPtr _hBitmap;
    private readonly IntPtr _oldBitmap;

    public int Width { get; }
    public int Height { get; }
    public Bitmap Bitmap { get; }
    public Graphics Graphics { get; }

    public LayeredCanvas(int width, int height)
    {
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);

        IntPtr screenDc = Native.GetDC(IntPtr.Zero);
        _memDc = Native.CreateCompatibleDC(screenDc);
        Native.ReleaseDC(IntPtr.Zero, screenDc);

        var info = new Native.BITMAPINFO
        {
            bmiHeader = new Native.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<Native.BITMAPINFOHEADER>(),
                biWidth = Width,
                biHeight = -Height, // negative = rows run top to bottom, same as GDI+
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,  // BI_RGB
            },
        };

        _hBitmap = Native.CreateDIBSection(_memDc, ref info, 0, out IntPtr bits, IntPtr.Zero, 0);
        if (_hBitmap == IntPtr.Zero || bits == IntPtr.Zero)
        {
            Native.DeleteDC(_memDc);
            throw new InvalidOperationException("Windows could not create the drawing surface for the snow.");
        }

        _oldBitmap = Native.SelectObject(_memDc, _hBitmap);

        // GDI+ draws straight into the same memory the window will show (premultiplied BGRA).
        Bitmap = new Bitmap(Width, Height, Width * 4, PixelFormat.Format32bppPArgb, bits);
        Graphics = Graphics.FromImage(Bitmap);
        Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        Graphics.PixelOffsetMode = PixelOffsetMode.HighSpeed;
        Graphics.TextRenderingHint = TextRenderingHint.AntiAlias;
    }

    public void Clear()
    {
        Graphics.CompositingMode = CompositingMode.SourceCopy;
        Graphics.Clear(Color.Transparent);
        Graphics.CompositingMode = CompositingMode.SourceOver;
    }

    /// <summary>Shows the current image on screen, with its top-left corner at <paramref name="screenPos"/>.</summary>
    public void Present(IntPtr hwnd, Point screenPos)
    {
        Graphics.Flush(FlushIntention.Sync);
        Native.GdiFlush();

        var dst = new Native.POINT(screenPos.X, screenPos.Y);
        var size = new Native.SIZE(Width, Height);
        var src = new Native.POINT(0, 0);
        var blend = new Native.BLENDFUNCTION
        {
            BlendOp = Native.AC_SRC_OVER,
            BlendFlags = 0,
            SourceConstantAlpha = 255,
            AlphaFormat = Native.AC_SRC_ALPHA,
        };
        Native.UpdateLayeredWindow(hwnd, IntPtr.Zero, ref dst, ref size, _memDc, ref src, 0, ref blend, Native.ULW_ALPHA);
    }

    public void Dispose()
    {
        Graphics.Dispose();
        Bitmap.Dispose();
        Native.SelectObject(_memDc, _oldBitmap);
        Native.DeleteObject(_hBitmap);
        Native.DeleteDC(_memDc);
    }
}
