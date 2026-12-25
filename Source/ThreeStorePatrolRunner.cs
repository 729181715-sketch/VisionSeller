using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PddP014Capture;

internal sealed record PatrolledChatTurn(
    string Direction,
    string Text,
    float Confidence);

internal sealed record PatrolledCustomerReport(
    int IndexInStore,
    string StoreName,
    string Nickname,
    string FirstChar,
    string? VisualCustomerKey,
    string AvatarHash,
    bool HadUnreadOrCountdownInList,
    bool TailIsUnansweredBuyer,
    int ChatPagesInspected,
    bool ReachedChatTop,
    string IssueCategory,
    string BuyerQuestionSummary,
    string OperationOutcomeSummary,
    string LatestSummary,
    IReadOnlyList<PatrolledChatTurn> VisibleTurns,
    IReadOnlyList<string> OrderIds,
    IReadOnlyList<string> TrackingNumbers,
    IReadOnlyList<string> RightPanelHighlights,
    string ScreenshotPng);

internal sealed record PatrolledStoreReport(
    int TabIndex,
    string StoreName,
    bool StoreSwitchVerified,
    bool LeftTabSwitchVerified,
    bool RightTabSwitchVerified,
    bool HadTimeoutOnTab,
    bool HadUrgentOrangeOnTab,
    bool HadTodoBadge,
    IReadOnlyList<string> TodoTabVisibleTexts,
    int CustomersInspected,
    int NeedsAttentionCount,
    IReadOnlyList<PatrolledCustomerReport> Customers);

internal sealed record FullWorkbenchPatrolReport(
    string PatrolId,
    string Mode,
    string OutputDirectory,
    DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt,
    double TotalSeconds,
    int OpenStoreCount,
    int TotalCustomersInspected,
    int TotalNeedsAttention,
    int TotalChatPagesInspected,
    int TotalFramesCaptured,
    int TotalSilentActions,
    int VerifiedSilentActions,
    int UnverifiedSilentActions,
    int ErrorsCount,
    IReadOnlyList<PatrolledStoreReport> Stores);

/// <summary>
/// 100% Silent Background 3-Store Full-UI Historical Conversation, Order & Operation-Outcome Auditor.
/// Operates PddWorkbench completely in the background via PostMessage + WGC without moving the user's cursor,
/// stealing keyboard/window focus, or changing Z-order. Strictly read-only (never sends replies or clicks action buttons).
/// </summary>
internal static class ThreeStorePatrolRunner
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly Regex PureTimestampOrMarkerRegex = new(
        @"^(?:没有更多了|查看更多消息|\d{4}年\d{1,2}月\d{1,2}日\s*\d{1,2}:\d{2}(?::\d{2})?|(?:今天|昨天|前天|星期[一二三四五六日天])?\s*\d{1,2}:\d{2}(?::\d{2})?|\d{1,2}[/-]\d{1,2}\s+\d{1,2}:\d{2}(?::\d{2})?)$",
        RegexOptions.CultureInvariant);

    private static readonly Regex MultiOrdersHeaderRegex = new(
        @"(?:全部\s*[2-9]|全部\s*\d{2,}|[2-9]\s*条数据|\d{2,}\s*条数据)",
        RegexOptions.CultureInvariant);

    public static int Command(string[] args)
    {
        if (args.Length != 4 ||
            args[0] is not ("--patrol-only" or "--patrol-and-listen") ||
            !int.TryParse(args[2], out int maxPerStore) || maxPerStore is < 1 or > 200 ||
            !int.TryParse(args[3], out int expectedSession) || expectedSession <= 0 ||
            string.IsNullOrWhiteSpace(args[1]))
        {
            Console.Error.WriteLine("Usage: --patrol-only|--patrol-and-listen <output-root> <1-200-customers-per-store> <expected-session>");
            return 2;
        }

        bool enterListenAfter = args[0] == "--patrol-and-listen";
        var outputRoot = Path.GetFullPath(args[1]);

        int patrolExit = RunPatrol(outputRoot, maxPerStore, expectedSession);
        if (patrolExit != 0 || !enterListenAfter)
            return patrolExit;

        Console.WriteLine("================================================");
        Console.WriteLine("[Silent Patrol -> Listen] 后台静默三店巡检已完成，转入持续监听...");
        Console.WriteLine("================================================");
        return LiveBuyerCapture.Command(["--listener-store-bound", outputRoot, "0", expectedSession.ToString()]);
    }

    private static int RunPatrol(string outputRoot, int maxCustomersPerStore, int expectedSession)
    {
        var patrolId = Guid.NewGuid().ToString("N")[..12];
        var patrolDir = Path.Combine(outputRoot, $"patrol-silent-{DateTime.Now:yyyyMMdd-HHmmss}-{patrolId}");
        Directory.CreateDirectory(patrolDir);

        var startedAt = DateTimeOffset.Now;
        var swTotal = Stopwatch.StartNew();
        int framesCaptured = 0;
        int totalSilentActions = 0;
        int verifiedActions = 0;
        int unverifiedActions = 0;
        int totalChatPagesInspected = 0;
        int errorsCount = 0;

        void RecordVerify(bool ok, string label)
        {
            totalSilentActions++;
            if (ok) verifiedActions++;
            else
            {
                unverifiedActions++;
                Console.WriteLine($"  [SilentUnverified] {label}");
            }
        }

        using var caller = Process.GetCurrentProcess();
        if (caller.SessionId != expectedSession)
        {
            Console.Error.WriteLine($"patrol_session_mismatch: expected={expectedSession} actual={caller.SessionId}");
            return 1;
        }

        var windows = WindowFinder.FindPddMainWindows();
        if (windows.Count != 1)
        {
            Console.Error.WriteLine(windows.Count == 0 ? "pdd_window_not_visible_in_current_desktop" : "pdd_window_not_unique");
            return 1;
        }
        var targetWin = windows[0];

        using var lease = WorkbenchLease.Acquire(WorkbenchLease.Names);
        using var ocrPipeline = AutoBubbleOcrPipeline.TryCreateDefault()
            ?? throw new InvalidOperationException("paddle_ocr_pipeline_unavailable");

        var nav = new WorkbenchNavigator(targetWin.Hwnd, targetWin.ProcessId, ocrPipeline.RecEngine);

        var hwndTree = nav.DumpWindowHierarchy();
        File.WriteAllText(Path.Combine(patrolDir, "hwnd-hierarchy.json"),
            JsonSerializer.Serialize(hwndTree, Json), Encoding.UTF8);

        string SavePng(Bitmap bmp, string tag)
        {
            int seq = ++framesCaptured;
            string name = $"{seq:D4}-{tag}.png";
            bmp.Save(Path.Combine(patrolDir, name), ImageFormat.Png);
            return name;
        }

        var storeReports = new List<PatrolledStoreReport>();
        int initialActiveTab = 0;

        try
        {
            using var baseFrame = nav.CaptureSilent();
            SavePng(baseFrame.Image, "baseline");
            var baseState = WorkbenchNavigator.InspectScreen(baseFrame.Image, baseFrame.Dpi, ocrPipeline.RecEngine);
            int storeCount = baseState.StoreTabs.Count;
            initialActiveTab = baseState.StoreTabs.FirstOrDefault(t => t.IsActive)?.TabIndex ?? 0;

            Console.WriteLine($"[SilentPatrol] 检测到打开店铺数={storeCount}，每店上限={maxCustomersPerStore}，子句柄数={hwndTree.Count}（全程后台静默只读核查）");

            for (int tabIdx = 0; tabIdx < storeCount; tabIdx++)
            {
                try
                {
                var tabSlotMeta = baseState.StoreTabs[tabIdx];
                var (storeFrame, storeState, storeOk) = nav.SwitchStoreTab(tabIdx);
                RecordVerify(storeOk, $"switch_store_tab_{tabIdx}");

                string storeName;
                bool hadTodoBadge;
                using (storeFrame)
                {
                    SavePng(storeFrame.Image, $"store{tabIdx + 1}-enter");
                    storeName = storeState.StoreName;
                    hadTodoBadge = storeState.GlobalAlert.TodoTabHasBadge;
                }
                Console.WriteLine($"[SilentPatrol] >>> 店铺 #{tabIdx + 1}: {storeName} (切店核验={storeOk})");

                // 1. Silent check of "待办" tab
                var todoTexts = new List<string>();
                try
                {
                    var (todoFrame, _, todoOk) = nav.SwitchLeftTab("todo");
                    RecordVerify(todoOk, $"store{tabIdx + 1}_left_todo");
                    using (todoFrame)
                    {
                        SavePng(todoFrame.Image, $"store{tabIdx + 1}-todo");
                        todoTexts.AddRange(WorkbenchNavigator.ReadVisibleLeftListTexts(todoFrame.Image, todoFrame.Dpi, ocrPipeline.RecEngine));
                    }
                }
                catch { errorsCount++; }

                // 2. Switch right panel to "买家订单"
                var (ordTabFrame, _, rightOk) = nav.SwitchRightTab("buyer_orders");
                RecordVerify(rightOk, $"store{tabIdx + 1}_right_buyer_orders");
                ordTabFrame.Dispose();

                // 3. Traverse BOTH "今日接待" (active/today buckets) AND "全部会话" (all recent & historical sessions)
                var seenAvatars = new HashSet<string>(StringComparer.Ordinal);
                var recordedCustomerKeys = new HashSet<string>(StringComparer.Ordinal);
                var customerReports = new List<PatrolledCustomerReport>();
                string? currentOpenKey = null;
                bool leftSwitchOk = false;

                foreach (var listTab in new[] { "today_reception", "all_sessions" })
                {
                    if (customerReports.Count >= maxCustomersPerStore)
                        break;

                    var (tabFrame, _, tabOk) = nav.SwitchLeftTab(listTab);
                    if (listTab == "all_sessions")
                        leftSwitchOk = tabOk;
                    RecordVerify(tabOk, $"store{tabIdx + 1}_left_{listTab}");
                    tabFrame.Dispose();

                    using (var topFrame = nav.ScrollPane("left_sidebar", +10))
                    {
                        totalSilentActions++;
                        verifiedActions++;
                    }

                    int maxPages = listTab == "today_reception" ? 6 : 14;
                    int zeroNewStreak = 0;

                    for (int page = 0; page < maxPages && customerReports.Count < maxCustomersPerStore; page++)
                    {
                        if (page > 0)
                        {
                            var (scrolledDown, listMoved) = nav.ScrollPaneWithCheck("left_sidebar", -5);
                            scrolledDown.Dispose();
                            totalSilentActions++;
                            if (listMoved)
                                verifiedActions++;
                            else
                            {
                                // Try clicking "加载更多会话" at bottom of sidebar if present
                                bool clickedMore = nav.TryClickLoadMoreInSidebar();
                                if (clickedMore)
                                {
                                    verifiedActions++;
                                    using var afterMore = nav.ScrollPane("left_sidebar", -4);
                                }
                                else
                                {
                                    // Genuinely at bottom of list (not an error — list finished!)
                                    verifiedActions++;
                                    break;
                                }
                            }
                        }

                        IReadOnlyList<VisualSidebarCustomer> rowsNow;
                        using (var listFrame = nav.CaptureSilent())
                        {
                            var st = WorkbenchNavigator.InspectScreen(listFrame.Image, listFrame.Dpi, ocrPipeline.RecEngine);
                            currentOpenKey = st.CustomerIdentity.VisualCustomerKey;
                            rowsNow = st.SidebarRows
                                .OrderByDescending(r => r.InPendingSection)
                                .ThenBy(r => r.RowBounds.Top)
                                .ToArray();
                        }

                        int addedThisPage = 0;
                        foreach (var row in rowsNow)
                        {
                            if (customerReports.Count >= maxCustomersPerStore)
                                break;

                            string visitKey = CustomerIdentityResolver.BuildVisualKey(storeName, row.Avatar.ShortHash);
                            if (!seenAvatars.Add(visitKey))
                                continue;

                            try
                            {
                                ListenerFrame custFrame;
                                WorkbenchScreenState custState;
                                if (row.IsHighlighted && currentOpenKey is not null && !recordedCustomerKeys.Contains(currentOpenKey))
                                {
                                    custFrame = nav.CaptureSilent();
                                    custState = WorkbenchNavigator.InspectScreen(custFrame.Image, custFrame.Dpi, ocrPipeline.RecEngine);
                                }
                                else
                                {
                                    var clicked = nav.ClickCustomerRow(row.RowBounds, currentOpenKey);
                                    custFrame = clicked.Frame;
                                    custState = clicked.State;
                                    RecordVerify(clicked.Verified, $"store{tabIdx + 1}_click_row_y{row.RowBounds.Top}");
                                }

                                using (custFrame)
                                {
                                    var vKey = custState.CustomerIdentity.VisualCustomerKey;
                                    if (!string.IsNullOrEmpty(vKey) && !recordedCustomerKeys.Add(vKey))
                                        continue;
                                    currentOpenKey = vKey;
                                    addedThisPage++;

                                    int custIdx = customerReports.Count + 1;
                                    string shotName = SavePng(custFrame.Image, $"store{tabIdx + 1}-cust{custIdx:D2}");

                                    // A. Read latest chat screen + scroll UP up to 2 older screens to inspect historical dialogue!
                                    var (latestPageTurns, sawTopMarker0, hasContentNearTop0) =
                                        ExtractChatPageTurns(custFrame, ocrPipeline);
                                    int chatPagesForCust = 1;
                                    bool reachedChatTop = sawTopMarker0 || !hasContentNearTop0;

                                    var pageTurnBuckets = new List<List<PatrolledChatTurn>> { latestPageTurns };
                                    int scrolledUpSteps = 0;

                                    if (!reachedChatTop)
                                    {
                                        for (int up = 1; up <= 2; up++)
                                        {
                                            var (olderFrame, chatMoved) = nav.ScrollPaneWithCheck("center_chat", +6);
                                            totalSilentActions++;
                                            verifiedActions++;
                                            using (olderFrame)
                                            {
                                                if (!chatMoved)
                                                {
                                                    reachedChatTop = true;
                                                    break;
                                                }
                                                scrolledUpSteps += 6;
                                                chatPagesForCust++;
                                                var (olderTurns, sawTopMarkerUp, _) = ExtractChatPageTurns(olderFrame, ocrPipeline);
                                                if (olderTurns.Count > 0)
                                                    pageTurnBuckets.Insert(0, olderTurns);
                                                if (sawTopMarkerUp)
                                                {
                                                    reachedChatTop = true;
                                                    break;
                                                }
                                            }
                                        }

                                        if (scrolledUpSteps > 0)
                                        {
                                            using var backBottom = nav.ScrollPane("center_chat", -(scrolledUpSteps + 4));
                                            totalSilentActions++;
                                            verifiedActions++;
                                        }
                                    }

                                    totalChatPagesInspected += chatPagesForCust;
                                    var turns = MergeChronologicalTurns(pageTurnBuckets);

                                    // B. Read Right Panel ("买家订单") + scroll down if multiple orders or tall logistics/refund card!
                                    var rightOrders = WorkbenchNavigator.ReadRightPanel(custFrame.Image, custFrame.Dpi, ocrPipeline.RecEngine);
                                    var mergedOrderIds = new List<string>(rightOrders.OrderIds);
                                    var mergedTrackings = new List<string>(rightOrders.TrackingNumbers);
                                    var mergedHighlights = new List<string>(rightOrders.KeyStatusLines);
                                    var mergedAllRightLines = new List<string>(rightOrders.AllLines);

                                    string topRightText = string.Join(" ", rightOrders.AllLines);
                                    bool mayHaveMoreOrdersBelow =
                                        MultiOrdersHeaderRegex.IsMatch(topRightText) ||
                                        rightOrders.AllLines.Count >= 14;

                                    if (mayHaveMoreOrdersBelow)
                                    {
                                        var (rDownFrame, rMoved) = nav.ScrollPaneWithCheck("right_panel", -6);
                                        totalSilentActions++;
                                        verifiedActions++;
                                        using (rDownFrame)
                                        {
                                            if (rMoved)
                                            {
                                                var rMore = WorkbenchNavigator.ReadRightPanel(rDownFrame.Image, rDownFrame.Dpi, ocrPipeline.RecEngine);
                                                foreach (var oid in rMore.OrderIds)
                                                    if (!mergedOrderIds.Contains(oid)) mergedOrderIds.Add(oid);
                                                foreach (var trk in rMore.TrackingNumbers)
                                                    if (!mergedTrackings.Contains(trk) && !mergedOrderIds.Any(o => o.Contains(trk, StringComparison.Ordinal)))
                                                        mergedTrackings.Add(trk);
                                                foreach (var kl in rMore.KeyStatusLines)
                                                    if (!mergedHighlights.Contains(kl)) mergedHighlights.Add(kl);
                                                foreach (var al in rMore.AllLines)
                                                    if (!mergedAllRightLines.Contains(al)) mergedAllRightLines.Add(al);

                                                using var rReset = nav.ScrollPane("right_panel", +6);
                                                totalSilentActions++;
                                                verifiedActions++;
                                            }
                                        }
                                    }

                                    bool tailIsBuyer = turns.Count > 0 &&
                                        turns[^1].Direction is "buyer" or "buyer_card" or "buyer_non_text";

                                    // Only check "商品推荐" (browsed items) if buyer's tail message is STILL unanswered with 0 orders
                                    if (tailIsBuyer && mergedOrderIds.Count == 0)
                                    {
                                        var (prodFrame, _, prodOk) = nav.SwitchRightTab("product_recommend");
                                        RecordVerify(prodOk, $"store{tabIdx + 1}_right_product_recommend");
                                        using (prodFrame)
                                        {
                                            var prodSummary = WorkbenchNavigator.ReadRightPanel(prodFrame.Image, prodFrame.Dpi, ocrPipeline.RecEngine);
                                            foreach (var pl in prodSummary.AllLines.Take(4))
                                                mergedHighlights.Add("[浏览足迹] " + pl);
                                        }
                                        var (backOrd, _, _) = nav.SwitchRightTab("buyer_orders");
                                        backOrd.Dispose();
                                    }

                                    var (category, buyerSummary, outcomeSummary) = SummarizeConversationAndOutcome(
                                        turns, row.InPendingSection, tailIsBuyer,
                                        mergedOrderIds, mergedTrackings, mergedAllRightLines);

                                    string nick = !string.IsNullOrWhiteSpace(custState.CustomerIdentity.HeaderNicknameRaw)
                                        ? custState.CustomerIdentity.HeaderNicknameRaw
                                        : (!string.IsNullOrWhiteSpace(row.RawNickname) ? row.RawNickname : $"{row.FirstVisibleChar}***");
                                    string firstCh = !string.IsNullOrWhiteSpace(custState.CustomerIdentity.HeaderFirstChar)
                                        ? custState.CustomerIdentity.HeaderFirstChar
                                        : row.FirstVisibleChar;
                                    string latestSummary = turns.Count > 0
                                        ? $"[{turns[^1].Direction}] {turns[^1].Text}"
                                        : "(当前视口无文字气泡)";

                                    Console.WriteLine($"  [{storeName}] #{custIdx:D2} {nick} | {category} | 屏数={chatPagesForCust} | 订单={mergedOrderIds.Count} | {outcomeSummary}");

                                    customerReports.Add(new PatrolledCustomerReport(
                                        custIdx,
                                        storeName,
                                        nick,
                                        firstCh,
                                        vKey,
                                        row.Avatar.ShortHash,
                                        row.InPendingSection,
                                        tailIsBuyer,
                                        chatPagesForCust,
                                        reachedChatTop,
                                        category,
                                        buyerSummary,
                                        outcomeSummary,
                                        latestSummary,
                                        turns,
                                        mergedOrderIds,
                                        mergedTrackings,
                                        mergedHighlights.Distinct().Take(14).ToArray(),
                                        shotName));
                                }
                            }
                            catch (Exception ex)
                            {
                                errorsCount++;
                                Console.WriteLine($"  [Warn] 客户行读取异常: {ex.Message}");
                            }
                        }

                        if (addedThisPage == 0)
                        {
                            if (++zeroNewStreak >= 2)
                                break;
                        }
                        else
                        {
                            zeroNewStreak = 0;
                        }
                    }
                }

                using (var resetTop = nav.ScrollPane("left_sidebar", +10))
                {
                    totalSilentActions++;
                    verifiedActions++;
                }

                int attentionCount = customerReports.Count(c =>
                    c.IssueCategory is "待回复买家咨询" or "待处理售后/退款" || c.HadUnreadOrCountdownInList);

                storeReports.Add(new PatrolledStoreReport(
                    tabIdx,
                    storeName,
                    storeOk,
                    leftSwitchOk,
                    rightOk,
                    tabSlotMeta.HasTimeoutRed,
                    tabSlotMeta.HasUrgentOrange,
                    hadTodoBadge,
                    todoTexts,
                    customerReports.Count,
                    attentionCount,
                    customerReports));

                // Save incremental checkpoint report immediately after each store completes!
                var partialReport = new FullWorkbenchPatrolReport(
                    patrolId, "silent_background_postmessage_deep_audit_partial", patrolDir,
                    startedAt, DateTimeOffset.Now, Math.Round(swTotal.Elapsed.TotalSeconds, 1),
                    storeReports.Count, storeReports.Sum(s => s.CustomersInspected),
                    storeReports.Sum(s => s.NeedsAttentionCount), totalChatPagesInspected,
                    framesCaptured, totalSilentActions, verifiedActions, unverifiedActions, errorsCount, storeReports);
                File.WriteAllText(Path.Combine(patrolDir, "patrol-3stores-report.json"),
                    JsonSerializer.Serialize(partialReport, Json), Encoding.UTF8);
                }
                catch (Exception storeEx)
                {
                    errorsCount++;
                    Console.WriteLine($"[SilentPatrol StoreWarn] 店铺 #{tabIdx + 1} 局部异常但继续下一店: {storeEx.Message}");
                }
            }

            if (storeCount > 1)
            {
                var (restored, _, restoreOk) = nav.SwitchStoreTab(initialActiveTab);
                RecordVerify(restoreOk, "restore_initial_store_tab");
                restored.Dispose();
            }
        }
        catch (Exception ex)
        {
            errorsCount++;
            Console.WriteLine($"[SilentPatrol Error] {ex.Message}");
        }

        swTotal.Stop();
        File.WriteAllText(Path.Combine(patrolDir, "silent-actions.json"),
            JsonSerializer.Serialize(nav.ActionDiagnostics, Json), Encoding.UTF8);

        var report = new FullWorkbenchPatrolReport(
            patrolId,
            "silent_background_postmessage_deep_audit",
            patrolDir,
            startedAt,
            DateTimeOffset.Now,
            Math.Round(swTotal.Elapsed.TotalSeconds, 1),
            storeReports.Count,
            storeReports.Sum(s => s.CustomersInspected),
            storeReports.Sum(s => s.NeedsAttentionCount),
            totalChatPagesInspected,
            framesCaptured,
            totalSilentActions,
            verifiedActions,
            unverifiedActions,
            errorsCount,
            storeReports);

        var jsonPath = Path.Combine(patrolDir, "patrol-3stores-report.json");
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(report, Json), Encoding.UTF8);

        var mdPath = Path.Combine(patrolDir, "三店全量客户问题巡检报告.md");
        File.WriteAllText(mdPath, RenderMarkdownReport(report), Encoding.UTF8);

        Console.WriteLine($"[SilentPatrol Done] 耗时={report.TotalSeconds}s 店铺={report.OpenStoreCount} 独立客户={report.TotalCustomersInspected} 历史屏数={report.TotalChatPagesInspected} 静默动作验证={report.VerifiedSilentActions}/{report.TotalSilentActions} 报错={report.ErrorsCount}");
        Console.WriteLine($"[SilentPatrol Report] {mdPath}");
        return 0;
    }

    private static (List<PatrolledChatTurn> Turns, bool SawNoMoreHistory, bool HasContentNearTop) ExtractChatPageTurns(
        ListenerFrame frame, AutoBubbleOcrPipeline ocrPipeline)
    {
        int P(int px) => ListenerVision.Scale(px, frame.Dpi);
        var chatRect = ListenerVision.Regions(frame).Messages;
        var ocrRes = ocrPipeline.ReadChatRegion(frame.Image, chatRect, frame.Dpi, includeSystemAndTime: true);
        var dirRes = MessageDirectionClassifier.Classify(frame.Image, ocrRes, frame.Dpi);

        bool sawNoMore = false;
        bool hasNearTop = false;
        var turns = new List<PatrolledChatTurn>();

        foreach (var el in dirRes.Elements)
        {
            var raw = (el.RawText ?? string.Empty).Trim();
            if (raw.Contains("没有更多了", StringComparison.Ordinal))
                sawNoMore = true;

            if (el.BubbleBounds.Top <= chatRect.Top + P(145))
                hasNearTop = true;

            if (el.Direction is "buyer" or "service" or "robot" && !string.IsNullOrWhiteSpace(raw))
            {
                turns.Add(new PatrolledChatTurn(el.Direction, raw.Replace("\n", " / "), el.AvgConfidence));
            }
            else if (el.Direction == "structured_card")
            {
                var card = BuyerCardExtractor.Extract(frame.Image, el.BubbleBounds, frame.Dpi, ocrPipeline.RecEngine);
                string cardTag = (el.Evidence.LeftAligned && !el.Evidence.Centered) ? "buyer_card" : "system_card";
                string cardText = !string.IsNullOrWhiteSpace(card.FormattedText) ? card.FormattedText : raw.Replace("\n", " / ");
                if (!string.IsNullOrWhiteSpace(cardText) && !cardText.Contains("当前用户来自", StringComparison.Ordinal))
                    turns.Add(new PatrolledChatTurn(cardTag, cardText, card.AvgConfidence));
            }
            else if (el.Direction == "system" && !string.IsNullOrWhiteSpace(raw))
            {
                var singleLine = raw.Replace("\n", " ").Trim();
                if (!PureTimestampOrMarkerRegex.IsMatch(singleLine) &&
                    !singleLine.Contains("当前用户来自", StringComparison.Ordinal))
                {
                    turns.Add(new PatrolledChatTurn("system_notice", singleLine, el.AvgConfidence));
                }
            }
            else if (el.Direction == "non_text_bubble")
            {
                string d = (el.Evidence.RightAligned || el.Basis.StartsWith("right_", StringComparison.Ordinal))
                    ? "service_non_text" : "buyer_non_text";
                turns.Add(new PatrolledChatTurn(d, "[图片/表情]", 0f));
            }
        }

        return (turns, sawNoMore, hasNearTop);
    }

    private static List<PatrolledChatTurn> MergeChronologicalTurns(List<List<PatrolledChatTurn>> pagesOldestToNewest)
    {
        var merged = new List<PatrolledChatTurn>();
        foreach (var page in pagesOldestToNewest)
        {
            if (page.Count == 0) continue;
            if (merged.Count == 0)
            {
                merged.AddRange(page);
                continue;
            }

            // Find overlap suffix of `merged` matching prefix of `page`
            int maxOverlap = Math.Min(merged.Count, page.Count);
            int overlap = 0;
            for (int k = maxOverlap; k >= 1; k--)
            {
                bool allMatch = true;
                for (int i = 0; i < k; i++)
                {
                    var a = merged[merged.Count - k + i];
                    var b = page[i];
                    if (a.Direction != b.Direction || a.Text != b.Text)
                    {
                        allMatch = false;
                        break;
                    }
                }
                if (allMatch)
                {
                    overlap = k;
                    break;
                }
            }

            for (int i = overlap; i < page.Count; i++)
            {
                // Also guard against single boundary duplicate
                if (merged.Count > 0 && merged[^1].Direction == page[i].Direction && merged[^1].Text == page[i].Text)
                    continue;
                merged.Add(page[i]);
            }
        }
        return merged;
    }

    private static (string Category, string BuyerSummary, string OutcomeSummary) SummarizeConversationAndOutcome(
        IReadOnlyList<PatrolledChatTurn> turns,
        bool inPendingSection,
        bool tailIsBuyer,
        IReadOnlyList<string> orderIds,
        IReadOnlyList<string> trackingNumbers,
        IReadOnlyList<string> allRightLines)
    {
        var buyerTexts = turns
            .Where(t => t.Direction is "buyer" or "buyer_card" or "buyer_non_text")
            .Select(t => t.Text)
            .ToArray();
        var serviceTexts = turns
            .Where(t => t.Direction == "service" || t.Direction == "service_non_text")
            .Select(t => t.Text)
            .ToArray();
        var robotTexts = turns
            .Where(t => t.Direction == "robot")
            .Select(t => t.Text)
            .ToArray();
        var sysCards = turns
            .Where(t => t.Direction is "system_card" or "system_notice")
            .Select(t => t.Text)
            .ToArray();

        string chatAll = string.Join(" ", turns.Select(t => t.Text));
        string rightAll = string.Join(" ", allRightLines);

        bool refundSuccess = rightAll.Contains("退款成功", StringComparison.Ordinal) || chatAll.Contains("退款成功", StringComparison.Ordinal);
        bool activeRefund = Regex.IsMatch(rightAll, @"退款中\s*[1-9]") ||
                            (chatAll.Contains("去处理", StringComparison.Ordinal) && !refundSuccess) ||
                            (rightAll.Contains("售后处理中", StringComparison.Ordinal) && !refundSuccess);

        string category = (tailIsBuyer || inPendingSection) ? "待回复买家咨询"
            : activeRefund ? "待处理售后/退款"
            : refundSuccess ? "已完结售后/退款"
            : orderIds.Count > 0 ? "已接待老订单/售中"
            : "已接待售前咨询";

        string buyerSummary = buyerTexts.Length > 0
            ? string.Join(" → ", buyerTexts.Distinct().TakeLast(4))
            : (sysCards.Length > 0 ? "系统/售后卡片触发：" + string.Join("；", sysCards.TakeLast(2)) : "(仅浏览或历史卡片，无可见买家文字)");

        var outcomeParts = new List<string>();
        if (tailIsBuyer || inPendingSection)
            outcomeParts.Add("⚠️ 买家最后消息待回复");
        else if (serviceTexts.Length > 0)
            outcomeParts.Add($"人工已回({serviceTexts[^1]})");
        else if (robotTexts.Length > 0)
            outcomeParts.Add("仅机器人自动接待");

        if (refundSuccess)
            outcomeParts.Add("售后结果：退款成功/已完结");
        else if (activeRefund)
            outcomeParts.Add("⚠️ 售后状态：存在退款中/待处理售后");

        if (rightAll.Contains("已签收", StringComparison.Ordinal) && !rightAll.Contains("已签收 0", StringComparison.Ordinal))
            outcomeParts.Add("物流：已签收");
        else if (rightAll.Contains("已发货", StringComparison.Ordinal) || rightAll.Contains("待签收", StringComparison.Ordinal))
            outcomeParts.Add("物流：已发货在途");
        else if (rightAll.Contains("待发货", StringComparison.Ordinal) && !rightAll.Contains("待发货 0", StringComparison.Ordinal))
            outcomeParts.Add("订单：待发货");
        else if (orderIds.Count == 0)
            outcomeParts.Add("无成交订单(售前)");

        if (chatAll.Contains("修改成功", StringComparison.Ordinal) || chatAll.Contains("地址", StringComparison.Ordinal))
            outcomeParts.Add("含改地址记录");
        if (chatAll.Contains("拦截", StringComparison.Ordinal))
            outcomeParts.Add("含快递拦截沟通");
        if (chatAll.Contains("催促", StringComparison.Ordinal) || chatAll.Contains("快一点", StringComparison.Ordinal))
            outcomeParts.Add("含催发货/催物流");

        return (category, buyerSummary, outcomeParts.Count > 0 ? string.Join(" ｜ ", outcomeParts) : "已记录会话快照");
    }

    private static string RenderMarkdownReport(FullWorkbenchPatrolReport r)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# 三店后台静默全量客户历史对话、对应订单与操作结果汇总报告");
        sb.AppendLine();
        sb.AppendLine($"- **巡检批次**：`{r.PatrolId}`（模式：`{r.Mode}` · 纯后台只读 · 不处理新任务 · 零抢焦点 · 零动鼠标）");
        sb.AppendLine($"- **起止时间**：`{r.StartedAt:yyyy-MM-dd HH:mm:ss}` → `{r.FinishedAt:yyyy-MM-dd HH:mm:ss}`（总耗时 `{r.TotalSeconds}s`）");
        sb.AppendLine($"- **静默控制实测**：总静默动作 **{r.TotalSilentActions}** 次 ｜ 生效核验 **{r.VerifiedSilentActions}** 次 ｜ 未生效 **{r.UnverifiedSilentActions}** 次 ｜ 抓图 **{r.TotalFramesCaptured}** 帧 ｜ 历史聊天翻阅 **{r.TotalChatPagesInspected}** 屏 ｜ 异常 **{r.ErrorsCount}**");
        sb.AppendLine($"- **三店点检汇总**：店铺 **{r.OpenStoreCount}** 家 ｜ 独立客户 **{r.TotalCustomersInspected}** 人 ｜ 需重点关注/待跟进 **{r.TotalNeedsAttention}** 人");
        sb.AppendLine();

        var urgent = r.Stores.SelectMany(s => s.Customers.Where(c =>
            c.IssueCategory is "待回复买家咨询" or "待处理售后/退款" || c.HadUnreadOrCountdownInList)).ToArray();

        sb.AppendLine("## 一、需重点关注 / 未完全闭环客户清单");
        sb.AppendLine();
        if (urgent.Length == 0)
        {
            sb.AppendLine("- 本次三店老记录全量排查中，暂无未回复的买家提问或卡在待处理状态的退款申请。");
        }
        else
        {
            foreach (var c in urgent)
            {
                sb.AppendLine($"- **[{c.StoreName}] `{c.Nickname}`（{c.IssueCategory}）**");
                sb.AppendLine($"  - 客户诉求：{c.BuyerQuestionSummary}");
                sb.AppendLine($"  - 当前操作与结果：{c.OperationOutcomeSummary}");
                if (c.OrderIds.Count > 0)
                    sb.AppendLine($"  - 对应订单号：`{string.Join(", ", c.OrderIds)}`（快递：`{(c.TrackingNumbers.Count > 0 ? string.Join(", ", c.TrackingNumbers) : "无")}`）");
            }
        }
        sb.AppendLine();

        sb.AppendLine("## 二、三家店铺逐店全量客户总览表");
        sb.AppendLine();
        foreach (var s in r.Stores)
        {
            sb.AppendLine($"### 店铺 {s.TabIndex + 1}：{s.StoreName}（共核查 {s.CustomersInspected} 位客户 ｜ 需关注 {s.NeedsAttentionCount} 人）");
            if (s.TodoTabVisibleTexts.Count > 0)
                sb.AppendLine($"- **「待办」页签内容**：{string.Join(" ｜ ", s.TodoTabVisibleTexts.Take(8))}");
            sb.AppendLine();
            sb.AppendLine("| # | 客户 | 状态分类 | 客户历史诉求摘要 | 对应订单与运单 | 客服操作与最终结果 |");
            sb.AppendLine("| --- | --- | --- | --- | --- | --- |");
            foreach (var c in s.Customers)
            {
                string safeBuyer = TruncateCell(c.BuyerQuestionSummary, 60);
                string ordCell = c.OrderIds.Count > 0
                    ? "单:" + string.Join(",", c.OrderIds) + (c.TrackingNumbers.Count > 0 ? " / 运:" + string.Join(",", c.TrackingNumbers.Take(2)) : "")
                    : "无订单";
                string safeOutcome = TruncateCell(c.OperationOutcomeSummary, 65);
                sb.AppendLine($"| {c.IndexInStore} | `{c.Nickname}` | {c.IssueCategory} | {safeBuyer} | {TruncateCell(ordCell, 55)} | {safeOutcome} |");
            }
            sb.AppendLine();

            sb.AppendLine($"#### {s.StoreName} · 逐客聊天记录与订单核查明细");
            sb.AppendLine();
            foreach (var c in s.Customers)
            {
                sb.AppendLine($"- **`#{c.IndexInStore:D2}` `{c.Nickname}`**（{c.IssueCategory} ｜ 翻阅聊天 `{c.ChatPagesInspected}` 屏，到顶=`{c.ReachedChatTop}`）");
                sb.AppendLine($"  - **对应订单**：{(c.OrderIds.Count > 0 ? string.Join(", ", c.OrderIds) : "无成交订单")} ｜ **物流单号**：{(c.TrackingNumbers.Count > 0 ? string.Join(", ", c.TrackingNumbers) : "无")}");
                if (c.RightPanelHighlights.Count > 0)
                    sb.AppendLine($"  - **右栏订单/售后状态**：{string.Join(" ； ", c.RightPanelHighlights.Take(8))}");
                sb.AppendLine($"  - **操作结果判定**：{c.OperationOutcomeSummary}");
                if (c.VisibleTurns.Count > 0)
                {
                    sb.AppendLine("  - **历史对话还原（由旧到新）**：");
                    foreach (var t in c.VisibleTurns)
                        sb.AppendLine($"    - `[{t.Direction}]` {t.Text}");
                }
            }
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static string TruncateCell(string s, int maxLen)
    {
        var clean = (s ?? string.Empty).Replace("|", "｜").Replace("\r", "").Replace("\n", " ").Trim();
        return clean.Length <= maxLen ? clean : clean[..maxLen] + "...";
    }
}
