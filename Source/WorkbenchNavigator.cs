using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace PddP014Capture;

internal sealed record StoreTabSlot(
    int TabIndex,
    Rectangle Bounds,
    Point ClickCenter,
    bool IsActive,
    bool HasTimeoutRed,
    bool HasUrgentOrange,
    int BadgeSignature = 0,
    int? SecondsLeft = null);

internal sealed record RightPanelSummary(
    string ActiveRightTab,          // "buyer_orders" | "product_recommend" | "quick_reply" | "todo_detail" | "unknown"
    IReadOnlyList<string> OrderIds,
    IReadOnlyList<string> TrackingNumbers,
    IReadOnlyList<string> KeyStatusLines,
    IReadOnlyList<string> AllLines);

internal sealed record WorkbenchScreenState(
    string StoreName,
    string StoreBasis,
    IReadOnlyList<StoreTabSlot> StoreTabs,
    string ActiveLeftTab,           // "today_reception" | "all_sessions" | "todo" | "unknown"
    string ActiveRightTab,          // "buyer_orders" | "product_recommend" | "quick_reply" | "todo_detail" | "unknown"
    GlobalPendingAlert GlobalAlert,
    VisualCustomerIdentity CustomerIdentity,
    IReadOnlyList<VisualSidebarCustomer> SidebarRows);

internal sealed record ChildHwndDiagnostic(
    long Hwnd,
    long ParentHwnd,
    string ClassName,
    EvidenceBox ScreenRect,
    bool IsVisible,
    bool IsExTransparent);

internal sealed record SilentActionDiagnostic(
    string Intent,
    Point FramePoint,
    Point ScreenPoint,
    long TargetHwnd,
    string TargetClassName,
    Point ClientPoint,
    int NcHitTestResult,
    bool UsedSyntheticActivateMsg,
    int PostMessageWin32Error = 0);

/// <summary>
/// Background perception/navigation controller for Pinduoduo Desktop Workbench.
/// Text entry uses a guarded Unicode clipboard paste; Ctrl+V briefly requires the verified editor's foreground focus.
///  1. Captures frames silently in the background via WGC even when PddWorkbench is completely covered by other windows
///     (uses SW_SHOWNOACTIVATE only if minimized to taskbar, never stealing focus).
///  2. Routes clicks & mouse-wheel scrolls directly to the exact internal child HWND (native shell vs embedded Chromium
///     Chrome_WidgetWin_*) by walking EnumChildWindows(pddHwnd) + querying WM_NCHITTEST to skip HTTRANSPARENT layers
///     (such as Chromium's Intermediate D3D Window and LegacyRenderWidgetHostHWND).
///  3. Posts client-coordinate WM_MOUSEMOVE / WM_LBUTTONDOWN / WM_LBUTTONUP and screen-coordinate WM_MOUSEWHEEL
///     directly to the target HWND queue without moving the physical cursor or disturbing the user's active window.
///  4. Enforces the strict navigation coordinate whitelist (physically blocks 发送, 小额打款, 去处理, 仅发送, close buttons).
/// </summary>
internal sealed partial class WorkbenchNavigator
{
    private const int DwmwaExtendedFrameBounds = 9;
    private const int GwlExstyle = -20;
    private const int WsExTransparent = 0x00000020;

    private const uint WmActivate = 0x0006;
    private const uint WmMouseActivate = 0x0021;
    private const uint WmNcHitTest = 0x0084;
    private const uint WmMouseMove = 0x0200;
    private const uint WmLButtonDown = 0x0201;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmMouseWheel = 0x020A;
    private const uint WmMouseLeave = 0x02A3;

    private const int HtTransparent = -1;
    private const int HtNowhere = 0;
    private const int HtClient = 1;
    private const uint SmtoAbortIfHung = 0x0002;
    private static readonly IntPtr MkLButton = new(0x0001);
    private static readonly IntPtr WaActive = new(1);

    private static readonly Regex OrderIdRegex = new(@"(?<![0-9])\d{6}-\d{12,18}(?![0-9])", RegexOptions.CultureInvariant);
    private static readonly Regex TrackingRegex = new(@"(?<![A-Z0-9])(?:YT|SF|JT|ZTO|YTO|STO|YD|JD|EMS|DB)[A-Z0-9]{9,18}(?![A-Z0-9])|(?<![0-9])\d{12,15}(?![0-9])", RegexOptions.CultureInvariant);
    private static readonly Regex StatusKeywordRegex = new(
        @"(?:待发货|已发货|待签收|已签收|交易成功|已取消|退款成功|退款中|售后已完结|售后编号|售后原因|收货状态|申请时间|成交时间|售后|商家发错货|退货|实收|退款金额|历史浏览|今日浏览|待支付|快件|驿站|派件|中转|集运|已出库|已送达|途经|尺码|加绒)",
        RegexOptions.CultureInvariant);

    private delegate bool EnumChildProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumChildProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
        uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    private readonly long _hwnd;
    private readonly int _processId;
    internal WorkbenchHealth? Health { get; init; }

    internal void CheckTarget()
    {
        if (!WindowFinder.IsWindow(_hwnd))
            throw new InvalidOperationException("pdd_window_closed");
        if (!WindowFinder.TryDescribeWindow(new IntPtr(_hwnd), out var candidate) || candidate.ProcessId != _processId)
            throw new InvalidOperationException("pdd_window_unavailable");
        if (WorkbenchHealth.Probe(WindowFinder.FindPddMainWindows(), candidate) != "bound")
            throw new InvalidOperationException("pdd_window_not_unique");
    }
    private readonly PaddleOcrRecEngine? _recEngine;
    private readonly List<SilentActionDiagnostic> _actionLog = [];

    public WorkbenchNavigator(long hwnd, int processId, PaddleOcrRecEngine? recEngine)
    {
        _hwnd = hwnd;
        _processId = processId;
        _recEngine = recEngine;
    }

    public IReadOnlyList<SilentActionDiagnostic> ActionDiagnostics => _actionLog;

    // ======================== 1. FULL-SCREEN VISUAL PERCEPTION ========================

    public static WorkbenchScreenState InspectScreen(Bitmap bitmap, int dpi, PaddleOcrRecEngine? recEngine)
    {
        var storeTabs = DetectStoreTabs(bitmap, dpi, recEngine);
        var leftTab = DetectActiveLeftTab(bitmap, dpi);
        var rightTab = DetectActiveRightTab(bitmap, dpi);
        var alert = InboundQueueTracker.DetectGlobalPendingAlert(bitmap, dpi, recEngine);
        var identity = CustomerIdentityResolver.Resolve(bitmap, dpi, recEngine);
        var rows = identity.SidebarRows ?? [];
        return new WorkbenchScreenState(
            identity.StoreName,
            identity.StoreBasis,
            storeTabs,
            leftTab,
            rightTab,
            alert,
            identity,
            rows);
    }

    public static IReadOnlyList<StoreTabSlot> DetectStoreTabs(Bitmap bitmap, int dpi, PaddleOcrRecEngine? recEngine = null)
    {
        int P(int px) => ListenerVision.Scale(px, dpi);
        int slotWidth = P(238);
        int tabHeight = P(38);
        int maxSlots = Math.Min(6, (bitmap.Width - P(240)) / Math.Max(1, slotWidth));
        var tabs = new List<StoreTabSlot>();

        for (int idx = 0; idx < maxSlots; idx++)
        {
            int left = idx * slotWidth;
            int right = left + slotWidth - 1;
            if (right >= bitmap.Width - P(180))
                break;

            var bounds = new Rectangle(left, P(2), slotWidth, tabHeight);
            // An inactive shop can replace its entire white title with a red
            // countdown. Exclude the logo and still require a separate icon.
            var alertBounds = new Rectangle(left + P(38), P(2), Math.Max(P(40), slotWidth - P(42)), tabHeight);
            bool hasRed = HasPureRedPixels(bitmap, alertBounds, dpi);
            var rightProbe = bitmap.GetPixel(Math.Clamp(right - P(22), 0, bitmap.Width - 1), P(22));
            bool isActive = rightProbe.R >= 248 && rightProbe.G >= 248 && rightProbe.B >= 248;

            bool hasIconOrText = isActive;
            if (!hasIconOrText)
            {
                int iconDiff = 0;
                int textWhite = 0;
                for (int y = P(11); y <= P(29) && y < bitmap.Height; y += 2)
                {
                    for (int x = left + P(10); x <= left + P(32) && x < bitmap.Width; x += 2)
                    {
                        var c = bitmap.GetPixel(x, y);
                        if (Math.Abs(c.R - 97) > 25 || Math.Abs(c.G - 91) > 25 || Math.Abs(c.B - 138) > 25)
                            iconDiff++;
                    }
                    for (int x = left + P(42); x <= left + P(130) && x < bitmap.Width; x += 3)
                    {
                        var c = bitmap.GetPixel(x, y);
                        if (c.R >= 210 && c.G >= 210 && c.B >= 220)
                            textWhite++;
                    }
                }
                hasIconOrText = iconDiff >= 12 && (textWhite >= 5 || hasRed);
            }

            if (!hasIconOrText)
                break;

            bool hasOrange = HasUrgentOrangePill(bitmap, alertBounds);

            var clickPt = new Point(left + P(112), P(22));
            int badge = hasRed ? BadgeFingerprint(bitmap, alertBounds, dpi) : 0;
            int? remaining = hasRed && badge == 0 && !isActive
                ? CustomerIdentityResolver.TryReadCountdownSeconds(bitmap, alertBounds, recEngine, dpi) : null;
            tabs.Add(new StoreTabSlot(idx, bounds, clickPt, isActive, hasRed, hasOrange, badge, remaining));
        }

        return tabs;
    }

    public static string DetectActiveLeftTab(Bitmap bitmap, int dpi)
    {
        int P(int px) => ListenerVision.Scale(px, dpi);
        int borderY = P(194);
        if (borderY >= bitmap.Height) return "unknown";

        int CountBlue(int x1, int x2)
        {
            int hits = 0;
            for (int y = P(192); y <= P(196) && y < bitmap.Height; y++)
            for (int x = P(x1); x <= P(x2) && x < bitmap.Width; x += 2)
            {
                var c = bitmap.GetPixel(x, y);
                if (c.B - c.R >= 55 && c.B >= 180)
                    hits++;
            }
            return hits;
        }

        int cToday = CountBlue(64, 154);
        int cAll = CountBlue(156, 247);
        int cTodo = CountBlue(249, 340);
        int best = Math.Max(cToday, Math.Max(cAll, cTodo));
        if (best < 12) return "unknown";
        if (best == cToday) return "today_reception";
        if (best == cAll) return "all_sessions";
        return "todo";
    }

    public static string DetectActiveRightTab(Bitmap bitmap, int dpi)
    {
        int P(int px) => ListenerVision.Scale(px, dpi);
        int CountBlue(int x1, int x2)
        {
            int hits = 0;
            for (int y = P(140); y <= P(169) && y < bitmap.Height; y++)
            for (int x = P(x1); x <= P(x2) && x < bitmap.Width; x++)
            {
                var c = bitmap.GetPixel(x, y);
                if (c.B - c.R >= 45 && c.B >= 165)
                    hits++;
            }
            return hits;
        }

        int cOrders = CountBlue(1092, 1160);
        int cProd = CountBlue(1188, 1252);
        int cQuick = CountBlue(1284, 1350);
        int cTodo = CountBlue(1380, 1444);
        int best = Math.Max(Math.Max(cOrders, cProd), Math.Max(cQuick, cTodo));
        if (best < 8) return "unknown";
        if (best == cOrders) return "buyer_orders";
        if (best == cProd) return "product_recommend";
        if (best == cQuick) return "quick_reply";
        return "todo_detail";
    }

    public static RightPanelSummary ReadRightPanel(Bitmap bitmap, int dpi, PaddleOcrRecEngine? recEngine)
    {
        var activeTab = DetectActiveRightTab(bitmap, dpi);
        if (recEngine is null)
            return new(activeTab, [], [], [], []);

        int P(int px) => ListenerVision.Scale(px, dpi);
        var full = new Rectangle(Point.Empty, bitmap.Size);
        var zone = Rectangle.Intersect(full, Rectangle.FromLTRB(P(1086), P(182), Math.Min(bitmap.Width - P(8), P(1452)), Math.Min(bitmap.Height - P(44), P(846))));
        if (zone.Width < P(120) || zone.Height < P(100))
            return new(activeTab, [], [], [], []);

        var lineBoxes = SegmentGenericPanelLines(bitmap, zone, P);
        var allLines = new List<string>();
        foreach (var box in lineBoxes.Take(48))
        {
            var pad = Rectangle.Intersect(full, Rectangle.Inflate(box, P(3), P(2)));
            var rec = recEngine.Recognize(bitmap, pad, zone, prePadded: true);
            if (rec.Confidence >= 0.58f && !string.IsNullOrWhiteSpace(rec.RawText))
                allLines.Add(rec.RawText.Trim());
        }

        var joined = string.Join("\n", allLines);
        var orderIds = OrderIdRegex.Matches(joined).Select(m => m.Value).Distinct().ToArray();
        var trackings = TrackingRegex.Matches(joined)
            .Select(m => m.Value)
            .Where(v => !orderIds.Any(o => o.Contains(v, StringComparison.Ordinal)))
            .Distinct()
            .ToArray();
        var keyLines = allLines.Where(l => StatusKeywordRegex.IsMatch(l) || l.Contains('¥') || l.Contains('￥')).Take(12).ToArray();

        return new RightPanelSummary(activeTab, orderIds, trackings, keyLines, allLines);
    }

    public static IReadOnlyList<string> ReadVisibleLeftListTexts(Bitmap bitmap, int dpi, PaddleOcrRecEngine? recEngine)
    {
        if (recEngine is null) return [];
        int P(int px) => ListenerVision.Scale(px, dpi);
        var full = new Rectangle(Point.Empty, bitmap.Size);
        var zone = Rectangle.Intersect(full, Rectangle.FromLTRB(P(56), P(242), P(342), Math.Min(bitmap.Height - P(42), P(852))));
        if (zone.Width < P(100) || zone.Height < P(80)) return [];

        var boxes = SegmentGenericPanelLines(bitmap, zone, P);
        var lines = new List<string>();
        foreach (var b in boxes.Take(32))
        {
            var pad = Rectangle.Intersect(full, Rectangle.Inflate(b, P(3), P(2)));
            var rec = recEngine.Recognize(bitmap, pad, zone, prePadded: true);
            if (rec.Confidence >= 0.58f && !string.IsNullOrWhiteSpace(rec.RawText))
                lines.Add(rec.RawText.Trim());
        }
        return lines;
    }

    // ======================== 2. 100% SILENT BACKGROUND CAPTURE & NAVIGATION ========================

    public IReadOnlyList<ChildHwndDiagnostic> DumpWindowHierarchy()
    {
        var list = new List<ChildHwndDiagnostic>();
        var mainPtr = new IntPtr(_hwnd);
        AddNode(mainPtr, 0);

        EnumChildWindows(mainPtr, (child, _) =>
        {
            var parent = GetParent(child);
            AddNode(child, parent.ToInt64());
            return true;
        }, IntPtr.Zero);

        return list;

        void AddNode(IntPtr h, long parentId)
        {
            var sb = new StringBuilder(256);
            GetClassName(h, sb, sb.Capacity);
            GetWindowRect(h, out var r);
            long ex = GetWindowLongPtr(h, GwlExstyle).ToInt64();
            list.Add(new ChildHwndDiagnostic(
                h.ToInt64(),
                parentId,
                sb.ToString(),
                new EvidenceBox(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top),
                IsWindowVisible(h),
                (ex & WsExTransparent) != 0));
        }
    }

    /// <summary>
    /// Captures PddWorkbench silently in the background via WGC without EVER changing foreground focus or Z-order.
    /// Only calls SW_SHOWNOACTIVATE if the window was minimized to the taskbar (WGC requires non-iconic state).
    /// </summary>
    internal string? EditorEvidenceDirectory { get; init; }
    private int _editorEvidenceSeq;
    internal string EditorBlockReason { get; private set; } = "aborted_input_box_contains_unsent_human_draft";

    // Use the same cursor-free capture for admission, preflight and post-paste.
    // A pointer above a white bubble can otherwise be OCR'd as an extra line.
    public ListenerFrame CaptureSilent(bool excludePointer = true)
    {
        Exception? lastEx = null;
        for (int attempt = 1; attempt <= 4; attempt++)
        {
            try
            {
                if (!WindowFinder.IsWindow(_hwnd))
                    throw new InvalidOperationException("pdd_window_closed");
                if (!WindowFinder.TryDescribeWindow(new IntPtr(_hwnd), out var owner) || owner.ProcessId != _processId)
                    throw new InvalidOperationException("pdd_window_unavailable");
                if (WindowFinder.IsMinimized(_hwnd))
                {
                    WindowFinder.ShowNoActivate(_hwnd);
                    Thread.Sleep(300);
                }
                if (!WindowFinder.TryDescribeWindow(new IntPtr(_hwnd), out var cand) || cand.ProcessId != _processId)
                    throw new InvalidOperationException("pdd_window_unavailable");
                return ListenerCapture.Capture(cand, excludePointer);
            }
            catch (Exception ex) when (attempt < 4 && ex.Message != "pdd_window_closed")
            {
                lastEx = ex;
                Thread.Sleep(260 * attempt);
            }
        }
        throw lastEx ?? new InvalidOperationException("capture_silent_failed");
    }

    public (ListenerFrame Frame, WorkbenchScreenState State, bool Verified) SwitchStoreTab(int tabIndex)
    {
        using var initial = CaptureSilent();
        var initState = InspectScreen(initial.Image, initial.Dpi, _recEngine);
        var slot = initState.StoreTabs.FirstOrDefault(t => t.TabIndex == tabIndex)
            ?? throw new InvalidOperationException($"store_tab_{tabIndex}_not_found (open={initState.StoreTabs.Count})");

        if (slot.IsActive && initState.StoreName != "unknown_store")
        {
            var clone = CaptureSilent();
            return (clone, InspectScreen(clone.Image, clone.Dpi, _recEngine), true);
        }

        for (int attempt = 1; attempt <= 2; attempt++)
        {
            if (CurrentChat.Enabled) CurrentChat.NewSelection();
            SilentClickFramePoint(slot.ClickCenter, initial.Image.Size, initial.Dpi,
                $"store_tab_{tabIndex}", sendSyntheticActivate: attempt == 2);
            Thread.Sleep(480);

            var after = CaptureSilent();
            var afterState = InspectScreen(after.Image, after.Dpi, _recEngine);
            if (afterState.StoreTabs.FirstOrDefault(t => t.TabIndex == tabIndex)?.IsActive == true)
                return (after, afterState, true);

            if (attempt < 2)
                after.Dispose();
            else
                return (after, afterState, false);
        }
        throw new InvalidOperationException("unreachable");
    }

    public (ListenerFrame Frame, WorkbenchScreenState State, bool Verified) SwitchLeftTab(string targetTab)
    {
        using var initial = CaptureSilent();
        var cur = DetectActiveLeftTab(initial.Image, initial.Dpi);
        if (cur == targetTab)
        {
            var keep = CaptureSilent();
            return (keep, InspectScreen(keep.Image, keep.Dpi, _recEngine), true);
        }

        int P(int px) => ListenerVision.Scale(px, initial.Dpi);
        Point pt = targetTab switch
        {
            "today_reception" => new Point(P(109), P(179)),
            "all_sessions" => new Point(P(202), P(179)),
            "todo" => new Point(P(295), P(179)),
            _ => throw new ArgumentOutOfRangeException(nameof(targetTab))
        };

        for (int attempt = 1; attempt <= 2; attempt++)
        {
            SilentClickFramePoint(pt, initial.Image.Size, initial.Dpi,
                "left_tab:" + targetTab, sendSyntheticActivate: attempt == 2);
            Thread.Sleep(360);

            var after = CaptureSilent();
            var afterState = InspectScreen(after.Image, after.Dpi, _recEngine);
            if (afterState.ActiveLeftTab == targetTab)
                return (after, afterState, true);

            if (attempt < 2)
                after.Dispose();
            else
                return (after, afterState, false);
        }
        throw new InvalidOperationException("unreachable");
    }

    public (ListenerFrame Frame, WorkbenchScreenState State, bool Verified) SwitchRightTab(string targetTab)
    {
        using var initial = CaptureSilent();
        var cur = DetectActiveRightTab(initial.Image, initial.Dpi);
        if (cur == targetTab)
        {
            var keep = CaptureSilent();
            return (keep, InspectScreen(keep.Image, keep.Dpi, _recEngine), true);
        }

        int P(int px) => ListenerVision.Scale(px, initial.Dpi);
        Point pt = targetTab switch
        {
            "buyer_orders" => new Point(P(1125), P(152)),
            "product_recommend" => new Point(P(1219), P(152)),
            "quick_reply" => new Point(P(1316), P(152)),
            "todo_detail" => new Point(P(1411), P(152)),
            _ => throw new ArgumentOutOfRangeException(nameof(targetTab))
        };

        for (int attempt = 1; attempt <= 2; attempt++)
        {
            SilentClickFramePoint(pt, initial.Image.Size, initial.Dpi,
                "right_tab:" + targetTab, sendSyntheticActivate: attempt == 2);
            Thread.Sleep(340);

            var after = CaptureSilent();
            var afterState = InspectScreen(after.Image, after.Dpi, _recEngine);
            if (afterState.ActiveRightTab == targetTab)
                return (after, afterState, true);

            if (attempt < 2)
                after.Dispose();
            else
                return (after, afterState, false);
        }
        throw new InvalidOperationException("unreachable");
    }

    public (ListenerFrame Frame, WorkbenchScreenState State, bool Verified) ClickCustomerRow(
        Rectangle rowBounds, string? priorCustomerKey = null)
    {
        using var initial = CaptureSilent();
        int P(int px) => ListenerVision.Scale(px, initial.Dpi);
        var pt = new Point(
            Math.Clamp(rowBounds.Left + P(130), P(70), P(310)),
            Math.Clamp(rowBounds.Top + rowBounds.Height / 2, P(248), initial.Image.Height - P(48)));

        for (int attempt = 1; attempt <= 2; attempt++)
        {
            if (CurrentChat.Enabled)
            {
                var initialState=InspectScreen(initial.Image,initial.Dpi,_recEngine);
                CurrentChat.Navigate(initialState.StoreName,rowBounds,initialState.CustomerIdentity.VisualCustomerKey);
            }
            SilentClickFramePoint(pt, initial.Image.Size, initial.Dpi,
                "sidebar_customer_row", sendSyntheticActivate: attempt == 2);
            Thread.Sleep(400);

            var after = CaptureSilent();
            var afterState = InspectScreen(after.Image, after.Dpi, _recEngine);
            bool switchedOrValid = priorCustomerKey is null ||
                (afterState.CustomerIdentity.VisualCustomerKey is { } newKey && newKey != priorCustomerKey);

            if (switchedOrValid || attempt == 2)
                return (after, afterState, switchedOrValid);

            after.Dispose();
        }
        throw new InvalidOperationException("unreachable");
    }

    public ListenerFrame ScrollPane(string pane, int wheelNotches) =>
        ScrollPaneWithCheck(pane, wheelNotches).Frame;

    public (ListenerFrame Frame, bool ContentChanged) ScrollPaneWithCheck(string pane, int wheelNotches)
    {
        using var initial = CaptureSilent();
        int P(int px) => ListenerVision.Scale(px, initial.Dpi);
        var chat = ListenerVision.Regions(initial).Messages;
        Point hover = pane switch
        {
            "left_sidebar" => new Point(P(195), P(520)),
            "center_chat" when wheelNotches is -12 or -16 =>
                new Point(chat.Left + chat.Width * (wheelNotches == -12 ? 1 : 3) / 4, chat.Top + chat.Height * 2 / 3),
            "center_chat" => new Point(P(700), P(380)),
            "right_panel" => new Point(P(1265), P(480)),
            _ => throw new ArgumentOutOfRangeException(nameof(pane))
        };
        Rectangle checkZone = pane switch
        {
            "left_sidebar" => Rectangle.FromLTRB(P(60), P(255), P(335), Math.Max(P(300), initial.Image.Height - P(48))),
            "center_chat" => Rectangle.FromLTRB(P(360), P(210), P(1055), Math.Max(P(300), initial.Image.Height - P(210))),
            "right_panel" => Rectangle.FromLTRB(P(1092), P(255), Math.Min(initial.Image.Width - P(16), P(1445)), Math.Max(P(320), initial.Image.Height - P(55))),
            _ => new Rectangle(0, 0, initial.Image.Width, initial.Image.Height)
        };
        ulong beforeSig = ComputeZoneChecksum(initial.Image, checkZone);

        var screenPt = MapFramePointToWindowScreen(hover, initial.Image.Size);
        var (targetHwnd, targetClass, clientPt, hitCode) = ResolveChildTargetHwnd(screenPt);

        _actionLog.Add(new SilentActionDiagnostic(
            $"scroll:{pane}:{wheelNotches}", hover, screenPt,
            targetHwnd.ToInt64(), targetClass, clientPt, hitCode, false));

        PostWheelBatch(targetHwnd, clientPt, screenPt, wheelNotches);
        var after = CaptureSilent();
        if (ComputeZoneChecksum(after.Image, checkZone) != beforeSig)
            return (after, true);

        // Fallback: if Chromium routed wheel to Chrome_RenderWidgetHostHWND instead of parent WidgetWin, try deepest child
        var altRenderHwnd = FindDeepestRenderChildAt(screenPt, targetHwnd);
        if (altRenderHwnd != IntPtr.Zero)
        {
            after.Dispose();
            var rPt = new POINT { X = screenPt.X, Y = screenPt.Y };
            ScreenToClient(altRenderHwnd, ref rPt);
            PostWheelBatch(altRenderHwnd, new Point(rPt.X, rPt.Y), screenPt, wheelNotches);
            var after2 = CaptureSilent();
            return (after2, ComputeZoneChecksum(after2.Image, checkZone) != beforeSig);
        }

        return (after, false);
    }

    public bool TryClickLoadMoreInSidebar()
    {
        using var cur = CaptureSilent();
        int P(int px) => ListenerVision.Scale(px, cur.Dpi);
        int y1 = Math.Max(P(250), cur.Image.Height - P(34));
        int y2 = Math.Min(cur.Image.Height - P(6), cur.Image.Height - 2);
        int bluePixels = 0;
        for (int y = y1; y <= y2; y += 2)
        for (int x = P(145); x <= P(250) && x < cur.Image.Width; x += 2)
        {
            var c = cur.Image.GetPixel(x, y);
            if (c.B - c.R >= 45 && c.B >= 165)
                bluePixels++;
        }
        if (bluePixels < 8)
            return false;

        var clickPt = new Point(P(195), cur.Image.Height - P(20));
        SilentClickFramePoint(clickPt, cur.Image.Size, cur.Dpi, "sidebar_load_more", sendSyntheticActivate: false);
        Thread.Sleep(420);
        return true;
    }

    /// <summary>
    /// Stage 6 Sealed Outbound Send Action:
    /// Physically refuses to execute unless given an approved OutboundGateCheckResult token from OutboundReplyGate!
    ///  1. Checks the white chat input editor canvas first: if dark ink already exists (human left half-typed text),
    ///     aborts immediately without touching a single character!
    ///  2. Focuses the verified editor canvas via a silent PostMessage click.
    ///  3. Paste CF_UNICODETEXT via Ctrl+V. Select all only for an exact, uninterrupted AI receipt.
    ///  4. Clicks the Send button center (P(1025), H - P(23)) silently via PostMessage and captures post-send WGC frame.
    /// </summary>
    public (bool SentDispatched, string? AbortReason, ListenerFrame? PostSendFrame) SilentTypeAndClickSendApproved(
        OutboundGateCheckResult gateApproval, CustomerIdentityToken? expectedCustomer = null,
        Func<ListenerFrame, bool>? buyerStillWaiting = null, string? buyerAnchor = null)
    {
        if (gateApproval is null || !gateApproval.Approved || gateApproval.Decision != "approved_for_send" ||
            string.IsNullOrWhiteSpace(gateApproval.CleanedReplyText))
        {
            throw new InvalidOperationException("outbound_send_blocked_missing_gate_approval_token");
        }

        if (expectedCustomer is null || buyerStillWaiting is null) return (false, "outbound_missing_expected_customer", null);
        string pasteText = UnicodeClipboardPaste.CleanText(gateApproval.CleanedReplyText);
        if (string.IsNullOrWhiteSpace(pasteText)) return (false, "outbound_empty_clipboard_text", null);
        using var before = CaptureSilent(excludePointer: true);
        int P(int px) => ListenerVision.Scale(px, before.Dpi);

        var key = (expectedCustomer.StoreName, expectedCustomer.VisualCustomerKey, buyerAnchor ?? "");
        bool Guard(bool reserve) => Health == null || !string.IsNullOrEmpty(buyerAnchor) &&
            Health.AllowClick(expectedCustomer.StoreName, expectedCustomer.VisualCustomerKey, buyerAnchor, reserve);
        if (!Guard(false)) return (false, "previous_worker_click_requires_review", null);
        // Expire the text but keep the key so a late callback cannot fall through to a new paste.
        foreach (var stale in _interrupted.Where(p => p.Value.Text.Length > 0 && p.Value.At.AddMinutes(2) < DateTimeOffset.Now)
                     .ToArray())
            _interrupted[stale.Key] = stale.Value with { Text = "" };
        uint actionTick = UnicodeClipboardPaste.LastInputTick();
        bool resuming = _interrupted.TryGetValue(key, out var receipt);
        if (resuming)
        {
            var status = receipt!.ResumeBlock(pasteText, DateTimeOffset.Now,
                unchecked((uint)Environment.TickCount - actionTick));
            if (status != null) return (false, status, null);
            _interrupted.Remove(key);
            if (!MatchesDraftCustomer(before, expectedCustomer) || !buyerStillWaiting(before))
                return (false, "interrupted_draft_changed_manual_review", null);
            // Do not re-paste. The same saved text AND pixel receipt must be
            // verified below, even if the caret is blinking on the first frame.
            Console.WriteLine("  [Editor] checking_existing_ai_draft_no_second_paste");
        }
        else
        {
            string? baseline = CurrentChat.Transcript(before);
            if (baseline == null || !buyerStillWaiting(before))
                return (false, "pre_paste_turn_changed_no_send", null);
            // Only a completed AI paste in this uninterrupted visit can be
            // superseded. Human edits, a tab change or a restart invalidate it.
            var own = _superseded;
            _superseded = null;
            bool OwnDraft(ListenerFrame frame) => own != null &&
                own.Tick == actionTick && CurrentChat.SameSelection(expectedCustomer,own.Key) &&
                MatchesDraftCustomer(frame,expectedCustomer) &&
                own.Matches(expectedCustomer.VisualCustomerKey,CurrentChat.Transcript(frame),
                    UnicodeClipboardPaste.LastInputTick(),DateTimeOffset.Now,ExactEditorFingerprint(frame,own.Receipt.Text));
            bool replace = OwnDraft(before);
            if(own!=null) Console.WriteLine($"  [Editor] replace_verified_ai_draft={replace}");
            var editorArea = CheckedDraftEditorBounds(before);
            if (!replace && !CheckDraftEditorEmpty(before, expectedCustomer, out editorArea))
                return (false, EditorBlockReason, null);
            int limit=VisibleReplyLimit(editorArea,before.Dpi);
            if(limit==0 || pasteText.Length>limit)
                return (false,"outbound_editor_too_small_before_paste",null);
            bool FinalGuard()
            {
                if (!replace) return IsMatchingEmptyEditor(expectedCustomer,baseline);
                using var check=CaptureSilent(excludePointer:true);
                return check.ScreenBounds==before.ScreenBounds && check.Dpi==before.Dpi && OwnDraft(check);
            }

            var editorPt = EditorFocusPoint(editorArea);
            var editorScreenPt = MapFramePointToWindowScreen(editorPt, before.Image.Size);
            var (editorHwnd, editorClass, editorClientPt, editorHit) = ResolveChildTargetHwnd(editorScreenPt);
            IntPtr editorLParam = PackSigned16(editorClientPt.X, editorClientPt.Y);

            _actionLog.Add(new SilentActionDiagnostic(
                "outbound_focus_editor", editorPt, editorScreenPt,
                editorHwnd.ToInt64(), editorClass, editorClientPt, editorHit, false, 0));

            var paste = UnicodeClipboardPaste.Paste(new IntPtr(_hwnd), editorHwnd, editorLParam, pasteText,
                FinalGuard, replace);
            if (!paste.Pasted)
            {
                if (replace && !paste.Touched && UnicodeClipboardPaste.LastInputTick()==actionTick &&
                    DeferredCallbackBook.RetryableBeforePaste(paste.Detail)) _superseded=own;
                if (paste.Detail is "paste_focus_lost_after_shortcut_no_retry" or "paste_input_changed_after_shortcut_no_retry")
                    return RememberInterrupted();
                return (false, paste.Detail, null);
            }
            actionTick = paste.LastInputTick;
        }
        (bool, string, ListenerFrame?) RememberInterrupted()
        {
            // Only after a complete Ctrl+V, never once mouse-down has been attempted.
            if (resuming)
            {
                // Preserve the original pixels and expiry, never adopt new operator input.
                _interrupted[key] = receipt!;
                return (false, "verified_paste_resume_pending", null);
            }
            if (string.IsNullOrEmpty(buyerAnchor)) return (false, "post_paste_input_changed_no_send", null);
            uint tick = UnicodeClipboardPaste.LastInputTick();
            for (int read = 0; read < 2; read++)
            {
                if (read > 0) Thread.Sleep(260);
                using var check = CaptureSilent(excludePointer: true);
                if (tick != UnicodeClipboardPaste.LastInputTick() || check.ScreenBounds != before.ScreenBounds ||
                    check.Dpi != before.Dpi || !MatchesDraftCustomer(check, expectedCustomer)) break;
                if (ExactEditorFingerprint(check, pasteText) is not string fingerprint) continue;
                if (tick != UnicodeClipboardPaste.LastInputTick()) break;
                _interrupted[key] = new(pasteText, fingerprint, DateTimeOffset.Now);
                return (false, "verified_paste_resume_pending", null);
            }
            return (false, "post_paste_input_changed_no_send", null);
        }
        // Capture retries never invoke the clipboard, the editor focus click or Send.
        // A fresh pair must pass together. Never combine text from one frame with
        // an anchor from another if the conversation moved in between.
        string? CheckPair()
        {
            using var first = CaptureSilent(excludePointer: true);
            if (first.ScreenBounds != before.ScreenBounds || first.Dpi != before.Dpi ||
                !MatchesDraftCustomer(first, expectedCustomer))
                return "post_paste_identity_changed_no_send";
            if (UnicodeClipboardPaste.LastInputTick() != actionTick) return "input_interrupted";
            if (!VerifyEditorText(first, pasteText)) return "outbound_paste_unverified_no_send";
            if (!buyerStillWaiting(first)) return "post_paste_conversation_changed_no_send";
            var reference = CurrentChat.Transcript(first);
            if (reference == null) return "conversation_changed_during_verification_no_send";
            using var last = CaptureSilent(excludePointer: true);
            if (last.ScreenBounds != before.ScreenBounds || last.Dpi != before.Dpi ||
                !MatchesDraftCustomer(last, expectedCustomer)) return "post_paste_identity_changed_no_send";
            if (UnicodeClipboardPaste.LastInputTick() != actionTick) return "input_interrupted";
            if (CurrentChat.Transcript(last) != reference)
                return "conversation_changed_during_verification_no_send";
            if (!VerifyEditorText(last, pasteText)) return "outbound_editor_changed_before_click_no_send";
            if (resuming && !receipt!.Matches(pasteText, DateTimeOffset.Now, ExactEditorFingerprint(last, pasteText)))
                return "interrupted_draft_changed_manual_review";
            // A reply may have appeared during the second OCR pass.
            using var now = CaptureSilent(excludePointer: true);
            if (now.ScreenBounds != before.ScreenBounds || now.Dpi != before.Dpi ||
                !MatchesDraftCustomer(now,expectedCustomer) || CurrentChat.Transcript(now) != reference)
                return "conversation_changed_during_verification_no_send";
            return null;
        }
        var stopReason = CheckBeforeClick(CheckPair, () => UnicodeClipboardPaste.LastInputTick() != actionTick,
            Thread.Sleep);
        if (stopReason == "input_interrupted") return RememberInterrupted();
        if (!resuming && CurrentChat.Enabled && stopReason is ("post_paste_identity_changed_no_send" or
            "post_paste_conversation_changed_no_send" or "conversation_changed_during_verification_no_send") &&
            actionTick==UnicodeClipboardPaste.LastInputTick())
        {
            using var next=CaptureSilent(excludePointer:true);
            var saved=AppendedDraft(before,next,expectedCustomer,pasteText,actionTick,
                ()=>CaptureSilent(excludePointer:true),UnicodeClipboardPaste.LastInputTick);
            if(saved!=null)
            {
                _superseded=saved;
                Console.WriteLine("  [Editor] buyer_appended_after_ai_paste verified_own_draft=true action=reread_questions");
                return (false,"buyer_appended_after_ai_paste",null);
            }
            Console.WriteLine("  [Editor] changed_after_paste unconfirmed_draft_preserved");
        }
        if (!resuming && stopReason is ("outbound_paste_unverified_no_send" or
            "outbound_editor_changed_before_click_no_send" or "conversation_changed_during_verification_no_send"))
        {
            // A retry can resume only our own paste, never a merely similar draft.
            // Keep the original failure when no exact receipt can be obtained.
            var saved = RememberInterrupted();
            if (saved.Item2 == "verified_paste_resume_pending") return saved;
        }
        if (stopReason != null) return (false, stopReason, null);
        if (resuming) Console.WriteLine("  [Editor] verified_existing_ai_draft_no_second_paste");

        // 4. Silently click the main "发送" button center at (P(1025), H - P(23)) (avoids dropdown arrow at x>=1058)
        var sendPt = new Point(before.Image.Width - P(438), before.Image.Height - P(23));
        var sendScreenPt = MapFramePointToWindowScreen(sendPt, before.Image.Size);
        var (sendHwnd, sendClass, sendClientPt, sendHit) = ResolveChildTargetHwnd(sendScreenPt);
        IntPtr sendLParam = PackSigned16(sendClientPt.X, sendClientPt.Y);

        if (UnicodeClipboardPaste.LastInputTick() != actionTick) return RememberInterrupted();
        if (sendHit != HtClient || ListenerCapture.Bounds(new IntPtr(_hwnd)) != before.ScreenBounds)
            return (false, "outbound_target_or_input_changed_no_send", null);
        bool ok1 = PostMessage(sendHwnd, WmMouseMove, IntPtr.Zero, sendLParam);
        int err = ok1 ? 0 : Marshal.GetLastWin32Error();
        Thread.Sleep(20);
        if (!ok1) return (false, "outbound_interrupted_before_click", null);
        if (UnicodeClipboardPaste.LastInputTick() != actionTick) return RememberInterrupted();
        CheckTarget();
        if (!Guard(true)) return (false, "previous_worker_click_requires_review", null);
        if (UnicodeClipboardPaste.LastInputTick() != actionTick ||
            ListenerCapture.Bounds(new IntPtr(_hwnd)) != before.ScreenBounds)
            return (false, "outbound_interrupted_before_click", null);
        bool ok2 = PostMessage(sendHwnd, WmLButtonDown, MkLButton, sendLParam);
        if (!ok2 && err == 0) err = Marshal.GetLastWin32Error();
        Thread.Sleep(30);
        bool ok3 = PostMessage(sendHwnd, WmLButtonUp, IntPtr.Zero, sendLParam);
        if (!ok3 && err == 0) err = Marshal.GetLastWin32Error();

        _actionLog.Add(new SilentActionDiagnostic(
            "outbound_click_send", sendPt, sendScreenPt,
            sendHwnd.ToInt64(), sendClass, sendClientPt, sendHit, false, err));

        Console.WriteLine($"  [Stage6] click_send_down={ok2} up={ok3} win32={err}");
        if (!ok2 || !ok3)
            return (true, $"send_click_uncertain_win32_{err}", null);
        Thread.Sleep(480);
        return (true, null, CaptureSilent(excludePointer: true));
    }

    internal static string? CheckBeforeClick(Func<string?> inspect, Func<bool> interrupted, Action<int> wait)
    {
        for (int attempt = 1; ; attempt++)
        {
            if (interrupted()) return "input_interrupted";
            var result = inspect();
            if (result is "post_paste_identity_changed_no_send" or "post_paste_conversation_changed_no_send")
                return result;
            if (interrupted()) return "input_interrupted";
            if (result == null)
            {
                if (attempt > 1) Console.WriteLine($"  [Editor] post_paste_recovered attempt={attempt}");
                return null;
            }
            if (attempt >= 3 || result is not ("outbound_paste_unverified_no_send" or
                "conversation_changed_during_verification_no_send" or "outbound_editor_changed_before_click_no_send" or
                "interrupted_draft_changed_manual_review")) return result;
            Console.WriteLine($"  [Editor] post_paste_reread attempt={attempt} reason={result}");
            wait(attempt == 1 ? 220 : 380);
        }
    }

    internal sealed record PasteReceipt(string Text, string Fingerprint, DateTimeOffset At)
    {
        internal string? ResumeBlock(string text, DateTimeOffset now, uint idleMs) =>
            text != Text || now < At || now > At.AddMinutes(2) ? "interrupted_draft_changed_manual_review" :
            idleMs < 4000 ? "verified_paste_resume_pending" : null;
        internal bool Matches(string text, DateTimeOffset now, string? fingerprint) =>
            text == Text && now >= At && now <= At.AddMinutes(2) && fingerprint == Fingerprint;
    }
    private readonly Dictionary<(string Store, string Customer, string Anchor), PasteReceipt> _interrupted = new();

    internal sealed record SupersededDraft(string Key,string Transcript,uint Tick,PasteReceipt Receipt)
    {
        internal bool Matches(string key,string? transcript,uint tick,DateTimeOffset now,string? pixels) =>
            Key==key && Transcript==transcript && Tick==tick && Receipt.Matches(Receipt.Text,now,pixels);
    }
    private SupersededDraft? _superseded;

    // This only authorizes re-planning. It cannot click Send or approve a new draft.
    internal SupersededDraft? AppendedDraft(ListenerFrame before,ListenerFrame next,CustomerIdentityToken expected,
        string text,uint tick,Func<ListenerFrame> capture,Func<uint> lastInput)
    {
        if(!CurrentChat.Enabled || tick!=lastInput() || !MatchesDraftCustomer(before,expected) ||
            !CurrentChat.BuyerAppended(before,next)) return null;
        var id=InspectScreen(next.Image,next.Dpi,_recEngine).CustomerIdentity;
        if(id.StoreName!=expected.StoreName || id.VisualCustomerKey is not string fresh ||
            fresh==expected.VisualCustomerKey || !CurrentChat.SameSelection(expected,fresh) ||
            CurrentChat.Transcript(next) is not string transcript ||
            ExactEditorFingerprint(next,text) is not string pixels) return null;
        using var confirm=capture();
        if(confirm.ScreenBounds!=before.ScreenBounds || confirm.Dpi!=before.Dpi ||
            !MatchesDraftCustomer(confirm,CurrentChat.Token(id)) || CurrentChat.Transcript(confirm)!=transcript ||
            ExactEditorFingerprint(confirm,text)!=pixels || tick!=lastInput()) return null;
        return new(fresh,transcript,tick,new(text,pixels,DateTimeOffset.Now));
    }
    internal string? ExactEditorFingerprint(ListenerFrame frame, string text)
    {
        var area = CheckedDraftEditorBounds(frame);
        if (area.IsEmpty || !EditorMatches(frame, area, text, strict:true)) return null;
        using var clean = WithoutCaret(frame,area);
        return MessageEvidence.Pixels(clean?.Image ?? frame.Image, area);
    }

    // A small editor scrolls older lines out of OCR after paste. Budget whole
    // lines, reserving space for the scrollbar and the insertion point.
    internal static int VisibleReplyLimit(Rectangle area,int dpi)
    {
        if(area.IsEmpty || dpi<=0) return 0;
        int P(int px)=>Math.Max(1,ListenerVision.Scale(px,dpi));
        int rows=Math.Max(1,(area.Height-P(9))/P(27));
        return Math.Clamp((area.Width-P(28))/P(17)*rows,1,160);
    }

    internal static Point EditorFocusPoint(Rectangle area) =>
        new(area.Left + area.Width / 2, area.Top + area.Height / 2);

    internal static Rectangle DraftEditorBounds(Bitmap image, int dpi)
    {
        int P(int px) => ListenerVision.Scale(px, dpi);
        if (ListenerVision.EditorDivider(image, dpi) is not int divider) return Rectangle.Empty;
        // The no-notice caret starts 46 logical pixels below the divider. Keep 8 px
        // of white padding so the same exact caret signature works at any split.
        return Rectangle.FromLTRB(P(370), divider + P(38), image.Width - P(398), image.Height - P(44));
    }

    internal static bool IsProvablyEmptyDraftEditor(Bitmap bitmap, Rectangle area)
    {
        if (area.Width < 100 || area.Height < 30 || !new Rectangle(Point.Empty, bitmap.Size).Contains(area)) return false;
        int ink = 0;
        for (int y = area.Top; y < area.Bottom; y++)
        for (int x = area.Left; x < area.Right; x++)
        {
            var c = bitmap.GetPixel(x, y);
            int luma = (c.R * 299 + c.G * 587 + c.B * 114) / 1000;
            if (luma < 185 && ++ink >= 3) return false;
        }
        return true;
    }

    public bool IsDraftEditorEmpty()
    {
        using var frame = CaptureSilent(excludePointer: true);
        return CheckDraftEditorEmpty(frame, null, out _);
    }

    internal string DeliveryCue(ListenerFrame frame, Rectangle bubble)
    {
        int P(int px) => ListenerVision.Scale(px, frame.Dpi);
        var region = Rectangle.Intersect(ListenerVision.Regions(frame).Messages,
            Rectangle.FromLTRB(bubble.Left - P(40), bubble.Top, bubble.Left - P(1), bubble.Bottom + P(2)));
        if (region.Width < P(25) || region.Height < P(12) || _recEngine == null) return "";
        if (HasPureRedPixels(frame.Image, region, frame.Dpi)) return "warning";
        var label = Rectangle.FromLTRB(region.Left, Math.Max(region.Top, region.Bottom - P(21)), region.Right, region.Bottom);
        var result = _recEngine.Recognize(frame.Image, label, region, prePadded:true);
        return result.Confidence >= .80f && result.RawText.Trim() is "已读" or "未读" ? result.RawText.Trim() : "";
    }

    internal bool IsClearedAfterSend(ListenerFrame frame)
    {
        var area = CheckedDraftEditorBounds(frame);
        return !area.IsEmpty && (IsProvablyEmptyDraftEditor(frame.Image, area) ||
            MatchesEmptyPddCaret(frame.Image, area, frame.Dpi));
    }

    internal Rectangle CheckedDraftEditorBounds(ListenerFrame frame)
    {
        return FindDraftEditorCanvas(frame.Image, frame.Dpi, banner => ReadEditorRegion(frame, banner, editor: false));
    }

    internal static bool IsPlatformEditorNotice(string text)
    {
        string normalized = MessageEvidence.Canonical(text);
        return new[] { "严禁与消费者交换手机号", "文字聊天语音隐私号沟通中", "聊天语音隐私号沟通中",
            "服务用语须严格遵守", "服务后须知" }.Any(phrase => normalized.Contains(MessageEvidence.Canonical(phrase), StringComparison.Ordinal));
    }

    // Ignore notice words only inside a geometrically and visually identified platform strip, never in the draft itself.
    internal static Rectangle FindDraftEditorCanvas(Bitmap image, int dpi, Func<Rectangle, string> readNotice)
    {
        int P(int px) => ListenerVision.Scale(px, dpi);
        var area = DraftEditorBounds(image, dpi);
        if (area.IsEmpty) return Rectangle.Empty;
        int yellowStart = -1, yellowRows = 0;
        for (int y = Math.Max(area.Top, image.Height - P(90)); y < image.Height - P(8); y++)
        {
            int yellow = 0, samples = 0;
            for (int x = area.Left; x < area.Right; x += Math.Max(1, P(3)))
            {
                var c = image.GetPixel(x, y); samples++;
                if (c.R >= 220 && c.G >= 175 && c.B <= 235 && c.R - c.B >= 25 && c.G - c.B >= 15) yellow++;
            }
            if (yellow > samples * 0.55)
            {
                if (yellowRows++ == 0) yellowStart = y;
                if (yellowRows >= P(5)) break;
            }
            else { yellowStart = -1; yellowRows = 0; }
        }
        if (yellowStart >= 0 && yellowRows >= P(5))
        {
            var notice = Rectangle.FromLTRB(area.Left, yellowStart, area.Right, Math.Min(image.Height, yellowStart + P(32)));
            if (IsPlatformEditorNotice(readNotice(notice)))
                area = Rectangle.FromLTRB(area.Left, area.Top, area.Right, Math.Min(area.Bottom, yellowStart - P(4)));
        }
        if (area.Height < P(44)) return Rectangle.Empty;
        var banner = Rectangle.FromLTRB(area.Left, area.Top + P(4), area.Right, area.Top + P(44));
        if (HasPureRedPixels(image, banner, dpi) && IsPlatformEditorNotice(readNotice(banner)))
            area = Rectangle.FromLTRB(area.Left, banner.Bottom, area.Right, area.Bottom);
        return area.Height >= P(40) ? area : Rectangle.Empty;
    }

    internal static bool IsOnlyPossibleCaret(Bitmap image, Rectangle area, int dpi)
    {
        if (!new Rectangle(Point.Empty, image.Size).Contains(area) || area.Width < 100 || area.Height < 30) return false;
        int left = area.Right, right = -1, top = area.Bottom, bottom = -1, ink = 0;
        for (int y = area.Top; y < area.Bottom; y++)
        for (int x = area.Left; x < area.Right; x++)
        {
            var c = image.GetPixel(x, y);
            if ((c.R * 299 + c.G * 587 + c.B * 114) / 1000 >= 185) continue;
            ink++; left = Math.Min(left, x); right = Math.Max(right, x); top = Math.Min(top, y); bottom = Math.Max(bottom, y);
        }
        int P(int px) => ListenerVision.Scale(px, dpi);
        return ink > 0 && right - left < P(3) && bottom - top >= P(10) && bottom - top <= P(32) &&
            left <= area.Left + P(8) && top <= area.Top + P(20);
    }

    // Exact empty editor observed on this PDD layout at 100% scaling. A text glyph, even a
    // vertical stroke, normally has different bearings, colour, antialiasing or line height.
    // Accept no other ink anywhere in the canvas, including a single pixel next to the caret.
    internal static bool MatchesEmptyPddCaret(Bitmap image, Rectangle area, int dpi)
    {
        if (dpi != 96 || area.Width < 100 || area.Height < 40 ||
            !new Rectangle(Point.Empty, image.Size).Contains(area)) return false;
        var bits = image.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            int[] row = new int[area.Width];
            for (int y = 0; y < area.Height; y++)
            {
                Marshal.Copy(IntPtr.Add(bits.Scan0, y * bits.Stride), row, 0, area.Width);
                for (int x = 0; x < area.Width; x++)
                {
                    int expected = x == 4 && y >= 8 && y < 35 ? 0 : 0xffffff;
                    if ((row[x] & 0xffffff) != expected) return false;
                }
            }
            return true;
        }
        finally { image.UnlockBits(bits); }
    }

    internal static bool ConfirmEmptyEditorFrames(Func<int, (bool Empty, bool PossibleCaret, bool CustomerMatches)> sample, Action wait)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var frame = sample(attempt);
            if (!frame.CustomerMatches) return false;
            if (frame.Empty) return true;
            if (!frame.PossibleCaret) return false;
            if (attempt < 2) wait();
        }
        return false; // A literal |/I cannot be ignored just because it resembles a caret.
    }

    private bool CheckDraftEditorEmpty(ListenerFrame first, CustomerIdentityToken? expected, out Rectangle editorArea)
    {
        int samples = 0;
        Rectangle initialArea = Rectangle.Empty;
        Rectangle? lastCaret = null;
        bool confirmed = ConfirmEmptyEditorFrames(attempt =>
        {
            ListenerFrame frame = attempt == 0 ? first : CaptureSilent(excludePointer: true);
            try
            {
                var area = CheckedDraftEditorBounds(frame);
                if (attempt == 0) initialArea = area;
                if (area.IsEmpty || area != initialArea || frame.ScreenBounds != first.ScreenBounds || frame.Dpi != first.Dpi)
                {
                    EditorBlockReason = "editor_layout_unknown_or_changed";
                    Console.WriteLine($"  [Editor] reason={EditorBlockReason} area={area} dpi={frame.Dpi}");
                    return (false, false, false);
                }
                bool empty = IsProvablyEmptyDraftEditor(frame.Image, area);
                bool matched = expected is null || MatchesDraftCustomer(frame, expected);
                bool exactCaret = matched && !empty && frame.ScreenBounds == first.ScreenBounds &&
                    MatchesEmptyPddCaret(frame.Image, area, frame.Dpi);
                if (exactCaret && lastCaret == area)
                {
                    Console.WriteLine("  [Editor] empty=confirmed_pdd_caret_two_frames");
                    return (true, false, true);
                }
                lastCaret = exactCaret ? area : null;
                bool caret = !empty && (exactCaret || IsOnlyPossibleCaret(frame.Image, area, frame.Dpi));
                EditorBlockReason = !matched ? "editor_customer_mismatch" : caret ? "editor_caret_unresolved" :
                    "aborted_input_box_contains_unsent_human_draft";
                if (!matched || (!empty && (!caret || attempt == 2)))
                    RecordEditorEvidence(frame, area, EditorBlockReason);
                return (empty, caret, matched);
            }
            finally { if (attempt != 0) frame.Dispose(); }
        }, () => Thread.Sleep(++samples == 1 ? 145 : 355)); // Avoid sampling a blinking caret at the same phase.
        editorArea = initialArea;
        return confirmed;
    }

    private void RecordEditorEvidence(ListenerFrame frame, Rectangle area, string reason)
    {
        Console.WriteLine($"  [Editor] reason={reason} area={area} dpi={frame.Dpi}");
        if (EditorEvidenceDirectory is null || !new Rectangle(Point.Empty, frame.Image.Size).Contains(area)) return;
        try
        {
            using var crop = frame.Image.Clone(area, PixelFormat.Format32bppRgb);
            string name = $"editor-{++_editorEvidenceSeq % 32:D2}.png";
            crop.Save(Path.Combine(EditorEvidenceDirectory, name), ImageFormat.Png);
            Console.WriteLine($"  [Editor] evidence={name}");
        }
        catch (Exception ex) { Console.WriteLine($"  [Editor] evidence_failed={ex.GetType().Name}"); }
    }

    public (bool Touched, bool Verified, string Detail) SilentFillDraftWithoutSending(
        CustomerIdentityToken customer, string draft, Func<bool> finalGuard, Func<bool> humanBusy)
    {
        draft = UnicodeClipboardPaste.CleanText(draft);
        if (string.IsNullOrWhiteSpace(draft))
            return (false, false, "invalid_draft_control_character");
        if (humanBusy()) return (false, false, "yielded_to_human_before_paste");
        if (!finalGuard()) return (false, false, "draft_fill_final_guard_rejected");
        using var before = CaptureSilent(excludePointer: true);
        var identity = InspectScreen(before.Image, before.Dpi, _recEngine).CustomerIdentity;
        byte[] cells = Convert.FromHexString(customer.AvatarCells48Hex);
        if (!SessionDispatcher.MatchesOpenHeader(identity, customer, cells).Matched)
            return (false, false, "draft_fill_identity_or_input_changed");
        if (!CheckDraftEditorEmpty(before, customer, out var editorArea))
            return (false, false, EditorBlockReason);
        var point = EditorFocusPoint(editorArea);
        var screenPoint = MapFramePointToWindowScreen(point, before.Image.Size);
        var (hwnd, _, clientPoint, _) = ResolveChildTargetHwnd(screenPoint);
        IntPtr xy = PackSigned16(clientPoint.X, clientPoint.Y);
        var paste = UnicodeClipboardPaste.Paste(new IntPtr(_hwnd), hwnd, xy, draft,
            () => !humanBusy() && finalGuard());
        if (!paste.Pasted) return (paste.Touched, false, paste.Detail);
        // There is no send-button path, Enter, select-all, or clearing in this method.
        for (int read = 0; read < 3; read++)
        {
            if (read > 0) Thread.Sleep(read == 1 ? 220 : 380);
            using var after = CaptureSilent(excludePointer: true);
            var afterIdentity = InspectScreen(after.Image, after.Dpi, _recEngine).CustomerIdentity;
            if (!SessionDispatcher.MatchesOpenHeader(afterIdentity, customer, cells).Matched || _recEngine is null ||
                UnicodeClipboardPaste.LastInputTick() != paste.LastInputTick)
                return (true, false, "draft_post_fill_identity_or_input_changed");
            if (VerifyEditorText(after, draft)) return (true, true, "unicode_clipboard_paste_verified_no_send");
        }
        return (true, false, "draft_input_ocr_unconfirmed_no_retry");
    }

    private bool MatchesDraftCustomer(ListenerFrame frame, CustomerIdentityToken customer) =>
        CurrentChat.MatchesBuyerPane(frame,customer,_recEngine) ??
        SessionDispatcher.MatchesOpenHeader(InspectScreen(frame.Image, frame.Dpi, _recEngine).CustomerIdentity,
            customer, Convert.FromHexString(customer.AvatarCells48Hex)).Matched;

    private bool IsMatchingEmptyEditor(CustomerIdentityToken customer, string baseline)
    {
        using var frame = CaptureSilent(excludePointer: true);
        return CheckDraftEditorEmpty(frame, customer, out _) && CurrentChat.Transcript(frame) == baseline;
    }

    private bool VerifyEditorText(ListenerFrame frame, string expected)
    {
        if (_recEngine is null) return false;
        var area = CheckedDraftEditorBounds(frame);
        if (area.IsEmpty)
        {
            Console.WriteLine("  [Editor] reason=editor_layout_unknown_after_paste");
            return false;
        }
        bool ok = EditorMatches(frame, area, expected);
        if (!ok) RecordEditorEvidence(frame, area, "editor_ocr_mismatch");
        return ok;
    }

    internal bool EditorMatches(ListenerFrame frame, Rectangle area, string expected, bool strict = false)
    {
        if (area.IsEmpty || string.IsNullOrWhiteSpace(expected)) return false;
        var first = ReadEditorRegion(frame, area);
        if (strict ? first == expected : WorkbenchOutboundSender.CanonicalBubbleMatchesSent(expected, first)) return true;
        // A blinking 1x27 black caret can be recognized as an extra bracket.
        // Remove only that exact isolated stroke on a private OCR copy and
        // require the entire string again. Never truncate the recognized text.
        if (WithoutCaret(frame,area) is { } clean)
        {
            using (clean)
            {
                var retry = ReadEditorRegion(clean,area);
                if (retry == expected || (!strict && WorkbenchOutboundSender.CanonicalBubbleMatchesSent(expected,retry))) return true;
            }
        }
        // Only re-read ambiguous or punctuation-only errors. Never accept by
        // similarity, substring, or punctuation stripping. Keep the entire line.
        if (first.Length > 0 && MessageEvidence.Canonical(first) != MessageEvidence.Canonical(expected)) return false;
        var second = ReadEditorRegion(frame, area, expanded:true);
        return second == expected;
    }

    private static ListenerFrame? WithoutCaret(ListenerFrame frame, Rectangle area)
    {
        if (frame.Dpi != 96 || area.Width < 100 || area.Height < 40 ||
            !new Rectangle(Point.Empty,frame.Image.Size).Contains(area)) return null;
        var lines = SegmentGenericPanelLines(frame.Image,area,n=>n,true);
        if (lines.Count == 0) return null;
        var line = lines[^1];
        int x = line.Right-1, y = line.Top;
        if (x <= area.Left || x+1 >= area.Right) return null;
        bool Black(int row) => (frame.Image.GetPixel(x,row).ToArgb() & 0xffffff) == 0;
        if (!Black(y)) return null;
        while (y>area.Top && Black(y-1)) y--;
        if (y+27 >= area.Bottom || Black(y+27)) return null;
        for(int i=y;i<y+27;i++)
            if (!Black(i) || frame.Image.GetPixel(x-1,i).ToArgb()!=Color.White.ToArgb() ||
                frame.Image.GetPixel(x+1,i).ToArgb()!=Color.White.ToArgb()) return null;
        var copy = new Bitmap(frame.Image);
        for(int i=y;i<y+27;i++) copy.SetPixel(x,i,Color.White);
        return frame with {Image=copy};
    }

    internal string ReadEditorRegion(ListenerFrame frame, Rectangle area, bool editor = true, bool expanded = false)
    {
        if (_recEngine is null || area.Width <= 0 || area.Height <= 0) return "";
        int P(int px) => ListenerVision.Scale(px, frame.Dpi);
        var text = new StringBuilder();
        foreach (var line in SegmentGenericPanelLines(frame.Image, area, P, editor))
        {
            var box = Rectangle.Intersect(area, Rectangle.Inflate(line, P(expanded ? 6 : 3), P(expanded ? 4 : 2)));
            var rec = _recEngine.Recognize(frame.Image, box, area, prePadded: true);
            if (rec.Confidence >= (expanded ? 0.85f : 0.58f)) text.Append(rec.RawText);
            else if (editor) return "";
        }
        return text.ToString();
    }

    internal static bool HasExistingInputInk(Bitmap bmp, Rectangle area)
    {
        if (area.Width <= 10 || area.Height <= 10) return false;
        int darkPixels = 0;
        for (int y = area.Top; y < area.Bottom; y += 2)
        for (int x = area.Left; x < area.Right; x += 3)
        {
            var c = bmp.GetPixel(x, y);
            // White canvas is (255,255,255); watermark is very faint (~242..250); typed text ink is < 165
            int luma = (c.R * 299 + c.G * 587 + c.B * 114) / 1000;
            if (luma < 165)
            {
                if (++darkPixels >= 14)
                    return true;
            }
        }
        return false;
    }

    private static void PostWheelBatch(IntPtr hwnd, Point clientPt, Point screenPt, int wheelNotches)
    {
        IntPtr clientLParam = PackSigned16(clientPt.X, clientPt.Y);
        IntPtr screenLParam = PackSigned16(screenPt.X, screenPt.Y);
        PostMessage(hwnd, WmMouseMove, IntPtr.Zero, clientLParam);
        Thread.Sleep(25);

        int steps = Math.Abs(wheelNotches);
        short delta = (short)(wheelNotches >= 0 ? 120 : -120);
        IntPtr wheelWParam = new((delta << 16) & unchecked((int)0xFFFF0000));
        for (int i = 0; i < steps; i++)
        {
            PostMessage(hwnd, WmMouseWheel, wheelWParam, screenLParam);
            Thread.Sleep(55);
        }
        Thread.Sleep(240);
    }

    private IntPtr FindDeepestRenderChildAt(Point screenPt, IntPtr excludeHwnd)
    {
        IntPtr found = IntPtr.Zero;
        EnumChildWindows(new IntPtr(_hwnd), (child, _) =>
        {
            if (child == excludeHwnd || !IsWindowVisible(child))
                return true;
            if (!GetWindowRect(child, out var r))
                return true;
            if (screenPt.X < r.Left || screenPt.X >= r.Right || screenPt.Y < r.Top || screenPt.Y >= r.Bottom)
                return true;
            var sb = new StringBuilder(128);
            GetClassName(child, sb, sb.Capacity);
            if (sb.ToString().Contains("Chrome_RenderWidgetHostHWND", StringComparison.OrdinalIgnoreCase))
            {
                found = child;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static ulong ComputeZoneChecksum(Bitmap bmp, Rectangle rawZone)
    {
        var z = Rectangle.Intersect(new Rectangle(Point.Empty, bmp.Size), rawZone);
        if (z.Width <= 4 || z.Height <= 4) return 0UL;
        ulong hash = 14695981039346656037UL;
        for (int y = z.Top; y < z.Bottom; y += 6)
        for (int x = z.Left; x < z.Right; x += 8)
        {
            var c = bmp.GetPixel(x, y);
            hash ^= (uint)((c.R << 16) | (c.G << 8) | c.B);
            hash *= 1099511628211UL;
        }
        return hash;
    }

    // ======================== 3. SILENT HWND ROUTING & HARD WHITELIST ========================

    internal static void AssertSafeNavigationPoint(Point framePt, Size frameSize, int dpi, string intent)
    {
        int P(int px) => ListenerVision.Scale(px, dpi);
        int x = framePt.X, y = framePt.Y;

        bool inTopStoreTabs = x >= P(8) && x <= frameSize.Width - P(240) && y >= P(4) && y <= P(40);
        bool inLeftTabs = x >= P(60) && x <= P(342) && y >= P(162) && y <= P(196);
        bool inLeftList = x >= P(55) && x <= P(340) && y >= P(244) && y <= frameSize.Height - P(8);
        bool inRightTabs = x >= P(1088) && x <= P(1446) && y >= P(136) && y <= P(173);

        if (!(inTopStoreTabs || inLeftTabs || inLeftList || inRightTabs))
        {
            throw new InvalidOperationException(
                $"whitelist_navigation_blocked: intent={intent} point=({x},{y}) outside safe navigation zones");
        }
    }

    private void SilentClickFramePoint(Point framePt, Size frameSize, int dpi, string intent, bool sendSyntheticActivate)
    {
        AssertSafeNavigationPoint(framePt, frameSize, dpi, intent);

        var screenPt = MapFramePointToWindowScreen(framePt, frameSize);
        var (targetHwnd, targetClass, clientPt, hitCode) = ResolveChildTargetHwnd(screenPt);

        IntPtr lParam = PackSigned16(clientPt.X, clientPt.Y);

        if (sendSyntheticActivate)
        {
            // Purely synthetic message posted ONLY to targetHwnd's queue (does NOT change Windows OS foreground or Z-order!)
            IntPtr maLParam = new((1) | ((int)WmLButtonDown << 16));
            PostMessage(targetHwnd, WmMouseActivate, new IntPtr(_hwnd), maLParam);
            PostMessage(targetHwnd, WmActivate, WaActive, IntPtr.Zero);
            Thread.Sleep(15);
        }

        bool ok1 = PostMessage(targetHwnd, WmMouseMove, IntPtr.Zero, lParam);
        int err = ok1 ? 0 : Marshal.GetLastWin32Error();
        Thread.Sleep(25);
        bool ok2 = PostMessage(targetHwnd, WmLButtonDown, MkLButton, lParam);
        if (!ok2 && err == 0) err = Marshal.GetLastWin32Error();
        Thread.Sleep(35);
        bool ok3 = PostMessage(targetHwnd, WmLButtonUp, IntPtr.Zero, lParam);
        if (!ok3 && err == 0) err = Marshal.GetLastWin32Error();

        // If attempt 2 on DuiLib / Chromium still needed synchronous WndProc delivery (still 100% silent background!)
        if (sendSyntheticActivate)
        {
            SendMessageTimeout(targetHwnd, WmMouseMove, IntPtr.Zero, lParam, SmtoAbortIfHung, 150, out _);
            SendMessageTimeout(targetHwnd, WmLButtonDown, MkLButton, lParam, SmtoAbortIfHung, 150, out _);
            Thread.Sleep(25);
            SendMessageTimeout(targetHwnd, WmLButtonUp, IntPtr.Zero, lParam, SmtoAbortIfHung, 150, out _);
        }

        _actionLog.Add(new SilentActionDiagnostic(
            intent, framePt, screenPt, targetHwnd.ToInt64(), targetClass, clientPt, hitCode, sendSyntheticActivate, err));
    }

    private (IntPtr Hwnd, string ClassName, Point ClientPt, int HitCode) ResolveChildTargetHwnd(Point screenPt,IntPtr root=default)
    {
        var mainPtr = root==IntPtr.Zero ? new IntPtr(_hwnd) : root;
        var candidates = new List<(IntPtr Hwnd, string ClassName, long Area, int Depth)>();

        EnumChildWindows(mainPtr, (child, _) =>
        {
            if (!IsWindowVisible(child))
                return true;
            long ex = GetWindowLongPtr(child, GwlExstyle).ToInt64();
            if ((ex & WsExTransparent) != 0)
                return true;
            if (!GetWindowRect(child, out var r))
                return true;
            int w = r.Right - r.Left, h = r.Bottom - r.Top;
            if (w <= 2 || h <= 2)
                return true;
            if (screenPt.X < r.Left || screenPt.X >= r.Right || screenPt.Y < r.Top || screenPt.Y >= r.Bottom)
                return true;

            var sb = new StringBuilder(128);
            GetClassName(child, sb, sb.Capacity);
            var cls = sb.ToString();
            if (cls.Contains("Intermediate D3D Window", StringComparison.OrdinalIgnoreCase))
                return true;

            int depth = 0;
            var cur = child;
            while (cur != IntPtr.Zero && cur != mainPtr && depth < 16)
            {
                cur = GetParent(cur);
                depth++;
            }
            candidates.Add((child, cls, (long)w * h, depth));
            return true;
        }, IntPtr.Zero);

        // Order from deepest / tightest child outward; query WM_NCHITTEST to skip HTTRANSPARENT (-1) layers
        // (e.g. Chrome_RenderWidgetHostHWND returns HTTRANSPARENT so input naturally lands on Chrome_WidgetWin_0/1!).
        IntPtr screenLParam = PackSigned16(screenPt.X, screenPt.Y);
        foreach (var c in candidates.OrderByDescending(x => x.Depth).ThenBy(x => x.Area))
        {
            int hit = HtClient;
            if (SendMessageTimeout(c.Hwnd, WmNcHitTest, IntPtr.Zero, screenLParam, SmtoAbortIfHung, 120, out var res) != IntPtr.Zero)
                hit = res.ToInt32();

            if (hit == HtTransparent || hit == HtNowhere)
                continue;

            var pt = new POINT { X = screenPt.X, Y = screenPt.Y };
            ScreenToClient(c.Hwnd, ref pt);
            return (c.Hwnd, c.ClassName, new Point(pt.X, pt.Y), hit);
        }

        // Fallback to top-level PddWorkbench window (e.g. native outer title/store-tab bar!)
        var mainSb = new StringBuilder(128);
        GetClassName(mainPtr, mainSb, mainSb.Capacity);
        var mPt = new POINT { X = screenPt.X, Y = screenPt.Y };
        ScreenToClient(mainPtr, ref mPt);
        return (mainPtr, mainSb.ToString(), new Point(mPt.X, mPt.Y), HtClient);
    }

    private Point MapFramePointToWindowScreen(Point framePt, Size frameSize)
    {
        var h = new IntPtr(_hwnd);
        if (DwmGetWindowAttribute(h, DwmwaExtendedFrameBounds, out var ext, Marshal.SizeOf<RECT>()) == 0)
        {
            int extW = Math.Max(1, ext.Right - ext.Left);
            int extH = Math.Max(1, ext.Bottom - ext.Top);
            int sx = ext.Left + (int)Math.Round(framePt.X * (double)extW / frameSize.Width);
            int sy = ext.Top + (int)Math.Round(framePt.Y * (double)extH / frameSize.Height);
            return new Point(sx, sy);
        }

        if (!GetWindowRect(h, out var wr))
            throw new InvalidOperationException("get_window_rect_failed");
        int borderX = Math.Max(0, ((wr.Right - wr.Left) - frameSize.Width) / 2);
        return new Point(wr.Left + borderX + framePt.X, wr.Top + framePt.Y);
    }

    private static IntPtr PackSigned16(int x, int y) =>
        new((ushort)(short)x | ((int)(ushort)(short)y << 16));

    // A small round unread-count badge can stay lit for hours after handoff.
    // Hash its interior digit, not the changing tab background or countdown text.
    internal static int BadgeFingerprint(Bitmap bitmap, Rectangle area, int dpi)
    {
        int P(int px) => ListenerVision.Scale(px, dpi);
        int left = area.Right, right = -1, top = area.Bottom, bottom = -1;
        for (int y = area.Top; y < area.Bottom; y++)
        for (int x = area.Left; x < area.Right; x++)
        {
            Color c = bitmap.GetPixel(x,y);
            if (c.R < 215 || c.G > 95 || c.B > 110 || c.R - c.G < 120) continue;
            left = Math.Min(left,x); right = Math.Max(right,x);
            top = Math.Min(top,y); bottom = Math.Max(bottom,y);
        }
        if (right-left > P(34) || right-left < P(8) || bottom-top < P(8)) return 0;
        int hash = 17;
        for (int y = top+P(2); y <= bottom-P(2); y++)
        for (int x = left+P(3); x <= right-P(3); x++)
            hash = unchecked(hash*31 + (bitmap.GetPixel(x,y).G >= 170 ? 1 : 0));
        return hash | 1;
    }

    private static bool HasPureRedPixels(Bitmap bitmap, Rectangle area, int dpi)
    {
        var r = Rectangle.Intersect(new Rectangle(Point.Empty, bitmap.Size), area);
        if (r.Width < 4 || r.Height < 4) return false;
        int need = Math.Max(10, ListenerVision.Scale(10, dpi));
        int red = 0;
        for (int y = r.Top; y < r.Bottom; y++)
        for (int x = r.Left; x < r.Right; x++)
        {
            var c = bitmap.GetPixel(x, y);
            if (c.R >= 215 && c.G <= 95 && c.B <= 110 && c.R - c.G >= 120)
                if (++red >= need) return true;
        }
        return false;
    }

    private static bool HasUrgentOrangePill(Bitmap bitmap, Rectangle area)
    {
        var r = Rectangle.Intersect(new Rectangle(Point.Empty, bitmap.Size), area);
        int orange = 0;
        for (int y = r.Top + 4; y < r.Bottom - 4; y += 2)
        for (int x = r.Left + 40; x < r.Right - 8; x += 2)
        {
            var c = bitmap.GetPixel(x, y);
            if (c.R >= 225 && c.G is >= 115 and <= 185 && c.B <= 55 && (c.R - c.B) >= 170)
                if (++orange >= 16) return true;
        }
        return false;
    }

    internal static List<Rectangle> SegmentGenericPanelLines(Bitmap bitmap, Rectangle zone, Func<int, int> P, bool editor = false)
    {
        var lines = new List<Rectangle>();
        using var crop = bitmap.Clone(zone, PixelFormat.Format32bppArgb);
        var data = crop.LockBits(new Rectangle(Point.Empty, crop.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int stride = Math.Abs(data.Stride);
            int w = crop.Width, h = crop.Height;
            var buf = new byte[stride * h];
            for (int y = 0; y < h; y++)
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), buf, y * stride, stride);

            int projX1 = !editor && w > P(180) ? P(48) : 0;
            int projX2 = !editor && w > P(180) ? w - P(72) : w;
            var rowInk = new int[h];
            for (int y = 0; y < h; y++)
            {
                int ro = y * stride;
                int ink = 0;
                for (int x = projX1; x < projX2; x += editor ? 1 : 2)
                {
                    int p = ro + x * 4;
                    int b = buf[p], g = buf[p + 1], r = buf[p + 2];
                    int luma = (r * 299 + g * 587 + b * 114) / 1000;
                    if (luma < 195 || (r >= 200 && r - g >= 65 && r - b >= 65))
                        ink++;
                }
                rowInk[y] = ink;
            }

            int start = -1;
            for (int y = 0; y <= h; y++)
            {
                bool active = y < h && rowInk[y] >= 2;
                if (active && start < 0) start = y;
                else if (!active && start >= 0)
                {
                    int bh = y - start;
                    if (bh >= P(9) && bh <= P(30))
                    {
                        int minX = w, maxX = -1;
                        for (int ry = start; ry < y; ry++)
                        {
                            int ro = ry * stride;
                            for (int rx = 0; rx < w; rx++)
                            {
                                int p = ro + rx * 4;
                                int b = buf[p], g = buf[p + 1], r = buf[p + 2];
                                int luma = (r * 299 + g * 587 + b * 114) / 1000;
                                if (luma < 195 || (r >= 200 && r - g >= 65 && r - b >= 65))
                                {
                                    if (rx < minX) minX = rx;
                                    if (rx > maxX) maxX = rx;
                                }
                            }
                        }
                        if (maxX - minX >= P(editor ? 5 : 14))
                            lines.Add(new Rectangle(zone.Left + minX, zone.Top + start, maxX - minX + 1, bh));
                    }
                    start = -1;
                }
            }
            return lines;
        }
        finally
        {
            crop.UnlockBits(data);
        }
    }
}
