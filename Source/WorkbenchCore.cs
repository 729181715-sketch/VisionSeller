using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using WgcSharp;

namespace PddP014Capture;

internal static class WorkbenchPaths
{
    internal static readonly string DbRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments), "PDD", "WorkbenchDB", "WBChat", "Data");
    internal static readonly string PddLogRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments), "PDD", "Log");
}

internal sealed record EvidenceBox(int X, int Y, int Width, int Height)
{
    public Rectangle ToRectangle() => new(X, Y, Width, Height);
    public static EvidenceBox From(Rectangle bounds) => new(bounds.X, bounds.Y, bounds.Width, bounds.Height);
}

internal sealed record TrustedFrameReference(string Path, string Sha256, long Sequence, long Batch,
    int WorkbenchPid, long Hwnd, DateTimeOffset CapturedAt, int Dpi, EvidenceBox Chat, bool CaptureDiscontinuity = false);

internal sealed class WorkbenchLease : IDisposable
{
    internal static readonly string[] Names =
    [
        @"Local\PddCustomerService.TrustedBuyerArchive",
        @"Local\PddCustomerService.ListenerV1",
        @"Local\PddCustomerService.UnreadV13",
    ];

    private readonly List<Mutex> _held = [];

    public static WorkbenchLease Acquire(IEnumerable<string> names)
    {
        var lease = new WorkbenchLease();
        try
        {
            foreach (var name in names)
            {
                var mutex = new Mutex(true, name, out var created);
                if (!created)
                {
                    mutex.Dispose();
                    throw new InvalidOperationException("listener_mutex_present: " + name);
                }
                lease._held.Add(mutex);
            }
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        for (var index = _held.Count - 1; index >= 0; index--)
        {
            _held[index].ReleaseMutex();
            _held[index].Dispose();
        }
        _held.Clear();
    }
}

internal static partial class MessageEvidence
{
    public static string Canonical(string text) => string.Concat(text.Normalize(NormalizationForm.FormKC)
        .Where(char.IsLetterOrDigit)).ToUpperInvariant();

    public static bool SellerPreview(string preview) =>
        new[] { "机器人", "商家:", "客服:", "我:", "您:" }
            .Any(prefix => preview.Normalize(NormalizationForm.FormKC).StartsWith(prefix, StringComparison.Ordinal));

    // Exact pixel comparison, restricted to the regions used by vision/store checks.
    public static string Pixels(Bitmap bitmap, params Rectangle[] regions)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var rect in regions)
        {
            var region = Rectangle.Intersect(rect, new Rectangle(Point.Empty, bitmap.Size));
            if (region.IsEmpty)
                continue;
            using var crop = bitmap.Clone(region, PixelFormat.Format32bppArgb);
            var data = crop.LockBits(new Rectangle(Point.Empty, crop.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var row = new byte[checked(region.Width * 4)];
                for (var y = 0; y < region.Height; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, row.Length);
                    hash.AppendData(row);
                }
            }
            finally { crop.UnlockBits(data); }
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}

internal static class WgcFrameCapture
{
    internal static Bitmap CaptureFrame(long hwnd, CaptureStrategy strategy = CaptureStrategy.WgcOnly, bool excludePointer = false)
    {
        Bitmap? clean = null;
        if (excludePointer)
        {
            try { clean = CursorFreeCapture.Capture(new IntPtr(hwnd)); }
            catch (Exception ex) { Console.WriteLine($"  [Editor] cursor_free_fallback={ex.GetType().Name} hr={ex.HResult:X8}"); }
        }
        var bitmap = clean ?? WindowCapture.CaptureWindow(new IntPtr(hwnd), strategy, timeoutMs: 5000)
            ?? throw new InvalidOperationException($"{strategy} 未返回图像。");
        try
        {
            if (bitmap.Width < 300 || bitmap.Height < 200)
                throw new InvalidOperationException($"{strategy} 图像尺寸异常：{bitmap.Width}x{bitmap.Height}");
            if (IsNearlyAllBlack(bitmap))
                throw new InvalidOperationException($"{strategy} 返回近乎全黑图像。");
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private static bool IsNearlyAllBlack(Bitmap bitmap)
    {
        const int grid = 10;
        var blackCount = 0;
        var total = grid * grid;

        for (var y = 0; y < grid; y++)
        {
            for (var x = 0; x < grid; x++)
            {
                var px = Math.Clamp((x * bitmap.Width) / grid, 0, bitmap.Width - 1);
                var py = Math.Clamp((y * bitmap.Height) / grid, 0, bitmap.Height - 1);
                var color = bitmap.GetPixel(px, py);

                if (color.R <= 2 && color.G <= 2 && color.B <= 2)
                    blackCount++;
            }
        }

        return blackCount >= total - 1;
    }
}

internal sealed record WindowCandidate(
    long Hwnd,
    int ProcessId,
    string ClassName,
    int Width,
    int Height,
    bool IsMinimized);

internal static class WindowFinder
{
    private const string MainWindowClass = "g_wszPDDWindowClass";
    private const int SwShowNoActivate = 4;
    private const int SwShowMinNoActivate = 7;
    private const int SwRestore = 9;

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public int Length;
        public int Flags;
        public int ShowCmd;
        public POINT MinPosition;
        public POINT MaxPosition;
        public RECT NormalPosition;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder className, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder title, int maxCount);

    internal static bool IsUpdatedWorkbench(string title, string processName) =>
        title == "拼多多工作台" && string.Equals(processName, "PddWorkbench", StringComparison.OrdinalIgnoreCase);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowPlacement(IntPtr hwnd, ref WINDOWPLACEMENT placement);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPlacement(IntPtr hwnd, ref WINDOWPLACEMENT placement);

    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")]
    private static extern IntPtr GetForegroundWindowNative();

    [DllImport("user32.dll", EntryPoint = "SetForegroundWindow")]
    private static extern bool SetForegroundWindowNative(IntPtr hwnd);

    public static List<WindowCandidate> FindPddMainWindows()
    {
        var pddProcesses = Process.GetProcessesByName("PddWorkbench");
        var targetPids = pddProcesses.Select(p => p.Id).ToHashSet();

        foreach (var process in pddProcesses)
            process.Dispose();

        var found = new List<WindowCandidate>();

        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            if (!targetPids.Contains((int)pid))
                return true;

            if (TryDescribeWindow(hwnd, out var candidate))
                found.Add(candidate);
            return true;
        }, IntPtr.Zero);

        return found
            .OrderByDescending(w => (long)w.Width * w.Height)
            .ToList();
    }

    public static bool TryDescribeWindow(IntPtr hwnd, out WindowCandidate candidate)
    {
        candidate = null!;
        var className = new StringBuilder(256);
        GetClassName(hwnd, className, className.Capacity);
        if (!IsWindowVisible(hwnd) || !GetWindowRect(hwnd, out var rect))
            return false;

        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        var minimized = IsIconic(hwnd);
        if ((!minimized && (width < 600 || height < 400)) ||
            GetWindowThreadProcessId(hwnd, out var pid) == 0)
            return false;

        if (!className.ToString().StartsWith(MainWindowClass, StringComparison.Ordinal))
        {
            // Some client versions can recreate the main window under a different class.
            // Do not accept a title alone, a splash screen, or a second workbench.
            var title = new StringBuilder(256);
            if (GetWindowText(hwnd, title, title.Capacity) == 0) return false;
            try
            {
                using var owner = Process.GetProcessById((int)pid);
                if (!IsUpdatedWorkbench(title.ToString(), owner.ProcessName)) return false;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            { return false; }
        }
        candidate = new WindowCandidate(hwnd.ToInt64(), (int)pid, className.ToString(), width, height, minimized);
        return true;
    }

    public static bool IsWindow(long hwnd) => IsWindow(new IntPtr(hwnd));
    public static bool IsMinimized(long hwnd) => IsIconic(new IntPtr(hwnd));
    public static long GetForegroundWindow() => GetForegroundWindowNative().ToInt64();
    public static bool SetForegroundWindow(long hwnd) => SetForegroundWindowNative(new IntPtr(hwnd));

    public static bool ShowNoActivate(long hwnd)
    {
        var handle = new IntPtr(hwnd);
        var placement = new WINDOWPLACEMENT
        {
            Length = Marshal.SizeOf<WINDOWPLACEMENT>()
        };

        if (!GetWindowPlacement(handle, ref placement))
            return false;

        placement.ShowCmd = SwShowNoActivate;

        if (!SetWindowPlacement(handle, ref placement))
            return false;

        return !IsIconic(handle);
    }

    public static bool RestoreAndActivate(long hwnd) =>
        ShowWindow(new IntPtr(hwnd), SwRestore);

    public static bool MinimizeNoActivate(long hwnd) =>
        ShowWindow(new IntPtr(hwnd), SwShowMinNoActivate);
}
