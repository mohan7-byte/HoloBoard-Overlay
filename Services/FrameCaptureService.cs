using System;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HoloBoardOverlay.Native;

namespace HoloBoardOverlay.Services;

/// <summary>
/// Captures a background (occluded, non-minimized) window using PrintWindow(PW_RENDERFULLCONTENT)
/// into a pre-allocated, reusable top-down 32-bit BGRA Win32 DIB section.
/// Zero per-frame heap allocations during steady-state capture.
/// </summary>
public sealed class FrameCaptureService : IDisposable
{
    private IntPtr _memDc;
    private IntPtr _dibBitmap;
    private IntPtr _oldBitmap;
    private IntPtr _bitsPtr;
    private int _width;
    private int _height;
    private bool _disposed;

    public IntPtr BitsPtr => _bitsPtr;
    public int Width => _width;
    public int Height => _height;
    public int Stride => _width * 4;

    public enum CaptureResult
    {
        Ok,
        InvalidWindow,
        Minimized,
        Failed
    }

    public CaptureResult Capture(IntPtr hwnd)
    {
        if (_disposed || hwnd == IntPtr.Zero || !Win32.IsWindow(hwnd))
        {
            return CaptureResult.InvalidWindow;
        }

        if (Win32.IsIconic(hwnd))
        {
            return CaptureResult.Minimized;
        }

        if (!Win32.GetWindowRect(hwnd, out Win32.RECT rect))
        {
            return CaptureResult.Failed;
        }

        int w = rect.Width;
        int h = rect.Height;
        if (w <= 4 || h <= 4)
        {
            return CaptureResult.Failed;
        }

        if (!EnsureBuffer(w, h))
        {
            return CaptureResult.Failed;
        }

        bool ok = Win32.PrintWindow(hwnd, _memDc, Win32.PW_RENDERFULLCONTENT);
        if (!ok)
        {
            // Retry without PW_RENDERFULLCONTENT on older windows/drivers if needed.
            ok = Win32.PrintWindow(hwnd, _memDc, 0);
            if (!ok)
            {
                return CaptureResult.Failed;
            }
        }

        Win32.GdiFlush();
        return CaptureResult.Ok;
    }

    private bool EnsureBuffer(int width, int height)
    {
        if (_memDc != IntPtr.Zero && _width == width && _height == height && _bitsPtr != IntPtr.Zero)
        {
            return true;
        }

        ReleaseGdi();

        IntPtr screenDc = Win32.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return false;

        try
        {
            _memDc = Win32.CreateCompatibleDC(screenDc);
            if (_memDc == IntPtr.Zero) return false;

            var bmi = new Win32.BITMAPINFO
            {
                bmiHeader = new Win32.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<Win32.BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // negative => top-down BGRA32 DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = Win32.BI_RGB
                }
            };

            _dibBitmap = Win32.CreateDIBSection(
                _memDc,
                ref bmi,
                Win32.DIB_RGB_COLORS,
                out _bitsPtr,
                IntPtr.Zero,
                0);

            if (_dibBitmap == IntPtr.Zero || _bitsPtr == IntPtr.Zero)
            {
                ReleaseGdi();
                return false;
            }

            _oldBitmap = Win32.SelectObject(_memDc, _dibBitmap);
            _width = width;
            _height = height;
            return true;
        }
        finally
        {
            Win32.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private void ReleaseGdi()
    {
        if (_memDc != IntPtr.Zero)
        {
            if (_oldBitmap != IntPtr.Zero)
            {
                Win32.SelectObject(_memDc, _oldBitmap);
                _oldBitmap = IntPtr.Zero;
            }
            Win32.DeleteDC(_memDc);
            _memDc = IntPtr.Zero;
        }

        if (_dibBitmap != IntPtr.Zero)
        {
            Win32.DeleteObject(_dibBitmap);
            _dibBitmap = IntPtr.Zero;
        }

        _bitsPtr = IntPtr.Zero;
        _width = 0;
        _height = 0;
    }

    public static BitmapSource? CaptureSnapshot(IntPtr hwnd, out int fullWidth, out int fullHeight)
    {
        fullWidth = 0;
        fullHeight = 0;

        using var capture = new FrameCaptureService();
        if (capture.Capture(hwnd) != CaptureResult.Ok)
        {
            return null;
        }

        fullWidth = capture.Width;
        fullHeight = capture.Height;
        int stride = capture.Stride;
        int byteCount = stride * fullHeight;

        var pixels = new byte[byteCount];
        Marshal.Copy(capture.BitsPtr, pixels, 0, byteCount);

        // Force opaque alpha for preview display because some Chromium surfaces leave alpha bytes zero.
        for (int i = 3; i < pixels.Length; i += 4)
        {
            pixels[i] = 255;
        }

        var bmp = BitmapSource.Create(
            fullWidth,
            fullHeight,
            96,
            96,
            PixelFormats.Bgra32,
            null,
            pixels,
            stride);
        bmp.Freeze();
        return bmp;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseGdi();
    }
}
