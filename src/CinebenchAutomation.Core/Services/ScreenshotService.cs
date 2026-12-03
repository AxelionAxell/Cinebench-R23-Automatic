using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CinebenchAutomation.Core.Models;
using static CinebenchAutomation.Core.Native.NativeMethods;

namespace CinebenchAutomation.Core.Services;

public sealed record CaptureResult(string FilePath, int Width, int Height, string Method);

/// <summary>
/// Captures the Cinebench window to PNG. Runs only after a run has finished, never during rendering.
/// Uses GDI (PrintWindow / BitBlt) and WPF's PNG encoder, so there are no extra dependencies.
/// </summary>
public sealed class ScreenshotService
{
    private readonly LoggingService _log;

    public ScreenshotService(LoggingService log) => _log = log;

    public CaptureResult Capture(IntPtr hwnd, string filePath, AppSettings s)
    {
        if (!WindowHelper.IsAlive(hwnd)) throw new InvalidOperationException("Cinebench window no longer exists.");
        if (File.Exists(filePath)) throw new IOException($"Refusing to overwrite existing screenshot {filePath}.");

        if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
        if (s.BringToFrontForScreenshot || s.ScreenshotMethod == ScreenshotMethod.ScreenCopy)
        {
            WindowHelper.BringToFront(hwnd);
            Thread.Sleep(250); // allow the window to repaint after activation
        }

        BitmapSource? bmp = null;
        string method = "";

        if (s.ScreenshotMethod is ScreenshotMethod.Auto or ScreenshotMethod.PrintWindow)
        {
            bmp = CapturePrintWindow(hwnd);
            method = "PrintWindow";
            if (bmp is not null && s.ScreenshotMethod == ScreenshotMethod.Auto && LooksBlank(bmp))
            {
                _log.Warn("PrintWindow returned a blank image; falling back to screen copy.");
                bmp = null;
            }
        }

        if (bmp is null)
        {
            WindowHelper.BringToFront(hwnd);
            Thread.Sleep(250);
            bmp = CaptureScreenRegion(hwnd);
            method = "ScreenCopy";
        }

        if (bmp is null) throw new InvalidOperationException("Screen capture failed.");

        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        // FileMode.CreateNew: never overwrite, even if two writers race.
        using (var fs = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write))
            encoder.Save(fs);

        return new CaptureResult(filePath, bmp.PixelWidth, bmp.PixelHeight, method);
    }

    private static BitmapSource? CapturePrintWindow(IntPtr hwnd)
    {
        GetWindowRect(hwnd, out var full);
        var visible = WindowHelper.GetVisibleBounds(hwnd);
        if (full.Width <= 0 || full.Height <= 0) return null;

        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        IntPtr hbmp = CreateCompatibleBitmap(screenDc, full.Width, full.Height);
        IntPtr old = SelectObject(memDc, hbmp);
        try
        {
            if (!PrintWindow(hwnd, memDc, PW_RENDERFULLCONTENT)) return null;
            SelectObject(memDc, old);
            var src = ToBitmapSource(hbmp);

            // Crop away the invisible resize border so the image is just the visible window.
            int cx = Math.Clamp(visible.Left - full.Left, 0, full.Width - 1);
            int cy = Math.Clamp(visible.Top - full.Top, 0, full.Height - 1);
            int cw = Math.Clamp(visible.Width, 1, full.Width - cx);
            int ch = Math.Clamp(visible.Height, 1, full.Height - cy);
            var cropped = new CroppedBitmap(src, new Int32Rect(cx, cy, cw, ch));
            cropped.Freeze();
            return cropped;
        }
        finally
        {
            SelectObject(memDc, old);
            DeleteObject(hbmp);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static BitmapSource? CaptureScreenRegion(IntPtr hwnd)
    {
        var r = WindowHelper.GetVisibleBounds(hwnd);
        if (r.Width <= 0 || r.Height <= 0) return null;

        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        IntPtr hbmp = CreateCompatibleBitmap(screenDc, r.Width, r.Height);
        IntPtr old = SelectObject(memDc, hbmp);
        try
        {
            if (!BitBlt(memDc, 0, 0, r.Width, r.Height, screenDc, r.Left, r.Top, SRCCOPY | CAPTUREBLT)) return null;
            SelectObject(memDc, old);
            return ToBitmapSource(hbmp);
        }
        finally
        {
            SelectObject(memDc, old);
            DeleteObject(hbmp);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static BitmapSource ToBitmapSource(IntPtr hbmp)
    {
        var src = Imaging.CreateBitmapSourceFromHBitmap(hbmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        src.Freeze();
        return src;
    }

    /// <summary>True when nearly every sampled pixel has the same colour (typical of a failed GPU-surface capture).</summary>
    internal static bool LooksBlank(BitmapSource bmp)
    {
        var conv = new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
        int w = conv.PixelWidth, h = conv.PixelHeight, stride = w * 4;
        var px = new byte[stride * h];
        conv.CopyPixels(px, stride, 0);

        var counts = new Dictionary<int, int>();
        int samples = 0;
        int step = Math.Max(1, (w * h) / 4000);
        for (int i = 0; i < w * h; i += step)
        {
            int o = i * 4;
            int key = (px[o] >> 3) | ((px[o + 1] >> 3) << 5) | ((px[o + 2] >> 3) << 10);
            counts[key] = counts.GetValueOrDefault(key) + 1;
            samples++;
        }
        return samples > 0 && counts.Values.Max() > samples * 0.98;
    }
}
