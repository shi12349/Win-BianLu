using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace BianLu;

internal interface IFrameGrabber : IDisposable
{
    int Width { get; }
    int Height { get; }
    void Capture(Rectangle source, bool includeCursor);
    void CopyTo(byte[] destination);
}

/// <summary>Fast GDI desktop capture into a reusable top-down 32bpp DIB section.</summary>
public sealed class FrameGrabber : IFrameGrabber
{
    private const uint SRCCOPY = 0x00CC0020;
    private const uint CAPTUREBLT = 0x40000000;
    private const int HALFTONE = 4;
    private const int COLORONCOLOR = 3;
    private const uint DIB_RGB_COLORS = 0;
    private const uint BI_RGB = 0;
    private const uint DI_NORMAL = 0x0003;
    private const int CURSOR_SHOWING = 0x00000001;

    private IntPtr _memDc;
    private IntPtr _bitmap;
    private IntPtr _oldObject;
    private IntPtr _bits;
    private int _pixelBytes;
    private bool _disposed;
    private readonly bool _qualityDownscale;

    public int Width { get; }
    public int Height { get; }
    public int Stride => Width * 4;
    public IntPtr DataPointer => _disposed ? IntPtr.Zero : _bits;

    /// <param name="qualityDownscale">Use the slower halftone filter when shrinking (suitable for a 30 FPS target).</param>
    public FrameGrabber(int width, int height, bool qualityDownscale = false)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), "截图区域尺寸无效");
        Width = width;
        Height = height;
        _qualityDownscale = qualityDownscale;
        _pixelBytes = checked(width * height * 4);

        IntPtr screenDc = Native.GetDC(IntPtr.Zero);
        try
        {
            _memDc = CreateCompatibleDC(screenDc);
            if (_memDc == IntPtr.Zero) throw new InvalidOperationException("无法创建截图设备上下文");
            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // top-down
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BI_RGB,
                    biSizeImage = (uint)_pixelBytes,
                },
            };
            _bitmap = CreateDIBSection(screenDc, ref bmi, DIB_RGB_COLORS, out _bits, IntPtr.Zero, 0);
            if (_bitmap == IntPtr.Zero || _bits == IntPtr.Zero) throw new InvalidOperationException("无法创建截图画布");
            _oldObject = SelectObject(_memDc, _bitmap);
        }
        catch
        {
            Dispose();
            throw;
        }
        finally
        {
            Native.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    /// <summary>Copies the given physical-pixel screen rectangle into the DIB.</summary>
    public void Capture(Rectangle source, bool includeCursor)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(FrameGrabber));
        if (source.Width <= 0 || source.Height <= 0) throw new ArgumentOutOfRangeException(nameof(source));
        IntPtr screenDc = Native.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) throw new InvalidOperationException("无法访问屏幕画面");
        try
        {
            bool ok;
            if (source.Width == Width && source.Height == Height)
            {
                ok = BitBlt(_memDc, 0, 0, Width, Height, screenDc, source.Left, source.Top, SRCCOPY | CAPTUREBLT);
            }
            else
            {
                // The output DIB differs from the capture rectangle (720P / 1080P / 4K preset): let GDI
                // scale directly from the desktop DC. Upscaling always uses COLORONCOLOR (pixel
                // replication) because there is no extra source detail to preserve and it is far faster.
                // Downscaling uses halftone only for a low-cadence target where the extra time fits; high
                // frame-rate and unlimited modes use COLORONCOLOR so scaling does not cap the capture loop.
                bool downscaling = Width < source.Width || Height < source.Height;
                bool useHalftone = _qualityDownscale && downscaling;
                SetStretchBltMode(_memDc, useHalftone ? HALFTONE : COLORONCOLOR);
                if (useHalftone) SetBrushOrgEx(_memDc, 0, 0, IntPtr.Zero);
                ok = StretchBlt(_memDc, 0, 0, Width, Height, screenDc, source.Left, source.Top,
                    source.Width, source.Height, SRCCOPY | CAPTUREBLT);
            }
            if (!ok) throw new InvalidOperationException("屏幕画面捕获失败");
        }
        finally
        {
            Native.ReleaseDC(IntPtr.Zero, screenDc);
        }
        if (includeCursor) DrawCursor(source);
    }

    private void DrawCursor(Rectangle source)
    {
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci)) return;
        if ((ci.flags & CURSOR_SHOWING) == 0 || ci.hCursor == IntPtr.Zero) return;
        if (!GetIconInfo(ci.hCursor, out ICONINFO ii)) return;
        try
        {
            bool scaled = Width != source.Width || Height != source.Height;
            double sx = Width / (double)source.Width, sy = Height / (double)source.Height;
            int x = (int)Math.Round((ci.ptScreenPos.X - source.Left - ii.xHotspot) * sx);
            int y = (int)Math.Round((ci.ptScreenPos.Y - source.Top - ii.yHotspot) * sy);
            int cx = 0, cy = 0;
            if (scaled)
            {
                int baseW = Native.GetSystemMetrics(13); // SM_CXCURSOR
                int baseH = Native.GetSystemMetrics(14); // SM_CYCURSOR
                if (baseW > 0 && baseH > 0)
                {
                    cx = Math.Max(1, (int)Math.Round(baseW * sx));
                    cy = Math.Max(1, (int)Math.Round(baseH * sy));
                }
            }
            DrawIconEx(_memDc, x, y, ci.hCursor, cx, cy, 0, IntPtr.Zero, DI_NORMAL);
        }
        finally
        {
            if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
            if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
        }
    }

    public unsafe void CopyTo(byte[] destination)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(FrameGrabber));
        if (destination.Length < _pixelBytes) throw new ArgumentException("目标缓冲区太小", nameof(destination));
        Marshal.Copy(_bits, destination, 0, _pixelBytes);
    }

    public unsafe void CopyTo(IntPtr destination, int capacity)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(FrameGrabber));
        int count = Math.Min(capacity, _pixelBytes);
        Buffer.MemoryCopy((void*)_bits, (void*)destination, capacity, count);
    }

    public unsafe byte[] ToArray()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(FrameGrabber));
        byte[] data = new byte[_pixelBytes];
        Marshal.Copy(_bits, data, 0, _pixelBytes);
        return data;
    }

    /// <summary>Creates an independent, opaque 32bpp bitmap from the last captured frame.</summary>
    public unsafe Bitmap ToBitmap()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(FrameGrabber));
        var bmp = new Bitmap(Width, Height, PixelFormat.Format32bppRgb);
        try
        {
            var data = bmp.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try
            {
                for (int y = 0; y < Height; y++)
                {
                    Buffer.MemoryCopy((void*)(_bits + y * Stride), (void*)(data.Scan0 + y * data.Stride), Stride, Stride);
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }
            return bmp;
        }
        catch
        {
            bmp.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_memDc != IntPtr.Zero && _oldObject != IntPtr.Zero) SelectObject(_memDc, _oldObject);
            if (_bitmap != IntPtr.Zero) DeleteObject(_bitmap);
            if (_memDc != IntPtr.Zero) DeleteDC(_memDc);
        }
        catch { /* ignore GDI cleanup errors */ }
        _memDc = IntPtr.Zero;
        _bitmap = IntPtr.Zero;
        _oldObject = IntPtr.Zero;
        _bits = IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize;
        public int biWidth;
        public int biHeight;
        public short biPlanes;
        public short biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hCursor;
        public Native.POINT ptScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)] public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr bits, IntPtr section, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(IntPtr dst, int x, int y, int width, int height, IntPtr src, int srcX, int srcY, uint rop);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool StretchBlt(IntPtr dst, int x, int y, int width, int height, IntPtr src,
        int srcX, int srcY, int srcWidth, int srcHeight, uint rop);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr hdc, int mode);

    [DllImport("gdi32.dll")]
    private static extern bool SetBrushOrgEx(IntPtr hdc, int x, int y, IntPtr lppt);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref CURSORINFO pci);

    [DllImport("user32.dll")]
    private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);

    [DllImport("user32.dll")]
    private static extern bool DrawIconEx(IntPtr hdc, int xLeft, int yTop, IntPtr hIcon, int cxWidth, int cyWidth, uint istepIfAniCur, IntPtr hbrFlickerFreeDraw, uint diFlags);
}

public static class ScreenCapture
{
    public static Bitmap CaptureBitmap(Rectangle region, bool includeCursor = false)
    {
        region = Normalize(region);
        using var grabber = new FrameGrabber(region.Width, region.Height);
        grabber.Capture(region, includeCursor);
        return grabber.ToBitmap();
    }

    public static Rectangle Normalize(Rectangle r)
    {
        if (r.Width < 0) { r.X += r.Width; r.Width = -r.Width; }
        if (r.Height < 0) { r.Y += r.Height; r.Height = -r.Height; }
        var screen = Native.GetVirtualScreenBounds();
        int left = Math.Max(r.Left, screen.Left);
        int top = Math.Max(r.Top, screen.Top);
        int right = Math.Min(r.Right, screen.Right);
        int bottom = Math.Min(r.Bottom, screen.Bottom);
        if (right <= left || bottom <= top) return Rectangle.Empty;
        return Rectangle.FromLTRB(left, top, right, bottom);
    }
}
