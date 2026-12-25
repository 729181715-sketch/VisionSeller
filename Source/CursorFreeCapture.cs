using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using WinRT;

namespace PddP014Capture;

// Omit the hardware pointer in the compositor. Never erase pixels in a guessed cursor rectangle.
internal static class CursorFreeCapture
{
    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(IntPtr adapter, int driver, IntPtr software, uint flags,
        IntPtr levels, uint count, uint version, out IntPtr device, IntPtr level, IntPtr context);
    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgi, out IntPtr device);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateForWindow(IntPtr self, IntPtr hwnd, ref Guid iid, out IntPtr captureItem);

    private static IDirect3DDevice Device()
    {
        IntPtr native = 0, dxgi = 0, device = 0;
        try
        {
            Marshal.ThrowExceptionForHR(D3D11CreateDevice(0, 1, 0, 0x20, 0, 0, 7, out native, 0, 0));
            Guid iid = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(native, in iid, out dxgi));
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi, out device));
            return MarshalInterface<IDirect3DDevice>.FromAbi(device);
        }
        finally
        {
            if (device != 0) Marshal.Release(device);
            if (dxgi != 0) Marshal.Release(dxgi);
            if (native != 0) Marshal.Release(native);
        }
    }

    private static GraphicsCaptureItem Item(IntPtr hwnd)
    {
        using var factory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem",
            new Guid("3628e81b-3cac-4c60-b7f4-23ce0e0c3356"));
        var ptr = factory.ThisPtr;
        var create = Marshal.GetDelegateForFunctionPointer<CreateForWindow>(
            Marshal.ReadIntPtr(Marshal.ReadIntPtr(ptr), 3 * IntPtr.Size));
        Guid iid = new("79c3f95b-31f7-4ec2-a464-632ef5d30760");
        Marshal.ThrowExceptionForHR(create(ptr, hwnd, ref iid, out var raw));
        try { return GraphicsCaptureItem.FromAbi(raw); }
        finally { Marshal.Release(raw); }
    }

    public static Bitmap Capture(IntPtr hwnd)
    {
        var item = Item(hwnd);
        using var device = Device();
        var size = item.Size;
        using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device,
            DirectXPixelFormat.B8G8R8A8UIntNormalized, 1, size);
        using var session = pool.CreateCaptureSession(item);
        session.IsCursorCaptureEnabled = false;
        if (session.IsCursorCaptureEnabled) throw new InvalidOperationException("cursor_capture_enabled");
        session.StartCapture();
        long deadline = Environment.TickCount64 + 1600;
        while (Environment.TickCount64 < deadline)
        {
            using var frame = pool.TryGetNextFrame();
            if (frame is null) { Thread.Sleep(12); continue; }
            if (frame.ContentSize.Width != size.Width || frame.ContentSize.Height != size.Height)
                throw new InvalidOperationException("cursor_free_frame_resized");
            using var copy = SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            if (copy.BitmapPixelFormat != BitmapPixelFormat.Bgra8 || copy.PixelWidth != size.Width || copy.PixelHeight != size.Height)
                throw new InvalidOperationException("cursor_free_format_mismatch");
            byte[] pixels = new byte[checked(size.Width * size.Height * 4)];
            copy.CopyToBuffer(pixels.AsBuffer());
            var result = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppRgb);
            try
            {
                var data = result.LockBits(new Rectangle(Point.Empty, result.Size), ImageLockMode.WriteOnly, result.PixelFormat);
                try
                {
                    if (data.Stride != size.Width * 4) throw new InvalidOperationException("cursor_free_stride");
                    Marshal.Copy(pixels, 0, data.Scan0, pixels.Length);
                }
                finally { result.UnlockBits(data); }
                return result;
            }
            catch { result.Dispose(); throw; }
        }
        throw new TimeoutException("cursor_free_capture_timeout");
    }
}
