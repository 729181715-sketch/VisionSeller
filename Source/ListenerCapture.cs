
using System.Drawing;
using System.Runtime.InteropServices;

namespace PddP014Capture;

internal sealed record ListenerFrame(Bitmap Image, Rectangle ScreenBounds, int Dpi, bool Foreground, bool ForegroundRectCovers = false) : IDisposable
{
    public void Dispose() => Image.Dispose();
}

internal static class ListenerCapture
{
    public static ListenerFrame Capture(WindowCandidate window, bool excludePointer = false)
    {
        var handle = new IntPtr(window.Hwnd);
        if (!WindowFinder.TryDescribeWindow(handle, out var current) || current.ProcessId != window.ProcessId)
            throw new InvalidOperationException("window_missing_or_replaced");
        if (current.IsMinimized)
            throw new InvalidOperationException("window_minimized");
        var before = Bounds(handle);
        var foregroundHandle = WindowFinder.GetForegroundWindow();
        var foreground = foregroundHandle == window.Hwnd;
        var foregroundCovers = !foreground && ForegroundContains(foregroundHandle, before);
        var dpi = GetDpiForWindow(handle);
        var image = WgcFrameCapture.CaptureFrame(window.Hwnd, excludePointer: excludePointer);
        try
        {
            if (WindowFinder.IsMinimized(window.Hwnd) || Bounds(handle) != before)
                throw new InvalidOperationException("window_moved_or_minimized_during_capture");
            if (image.Size != before.Size)
                throw new InvalidOperationException($"wgc_bounds_mismatch: frame={image.Size}, window={before.Size}");
            if (dpi == 0 || GetDpiForWindow(handle) != dpi)
                throw new InvalidOperationException("window_dpi_changed_or_unavailable");
            return new ListenerFrame(image, before, checked((int)dpi), foreground,
                foregroundCovers && WindowFinder.GetForegroundWindow() == foregroundHandle &&
                ForegroundContains(foregroundHandle, before));
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    private static bool ForegroundContains(long hwnd, Rectangle target)
    {
        if (hwnd == 0 || WindowFinder.IsMinimized(hwnd))
            return false;
        try { return Bounds(new IntPtr(hwnd)).Contains(target); }
        catch (InvalidOperationException) { return false; }
    }

    public static Rectangle Bounds(IntPtr hwnd)
    {
        var result = DwmGetWindowAttribute(hwnd, 9, out var rect, Marshal.SizeOf<NativeRect>());
        if (result != 0 || rect.Right <= rect.Left || rect.Bottom <= rect.Top)
            throw new InvalidOperationException($"dwm_window_bounds_unavailable: 0x{result:X8}");
        return Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out NativeRect rect, int size);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}
