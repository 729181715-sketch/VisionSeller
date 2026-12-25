using System.Drawing;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PddP014Capture;

internal sealed record ToolCallRequest(
    string ToolCallId,
    string ToolName,
    string RawArgumentsJson);

internal sealed record ToolExecutionResult(
    string ToolCallId,
    string ToolName,
    bool Allowed,
    bool ExecutedSuccessfully,
    bool CustomerLockVerified,
    string? BlockOrErrorReason,
    string ToolOutputJson,              // Returned directly as role="tool" content to DeepSeek
    int SilentUiActionsPerformed)
{
    internal bool EmptyOrderPanel {get;init;}
}

internal interface IWorkbenchReadOnlyToolBackend
{
    (bool CustomerStillLocked, string CurrentStore, string? CurrentCustomerKey) VerifyOpenCustomer(CustomerIdentityToken expectedCustomer);
    (IReadOnlyList<string> OrderIds, IReadOnlyList<string> TrackingNumbers, IReadOnlyList<string> KeyStatusLines, IReadOnlyList<string> AllLines, bool CustomerStillLocked, int UiActions)
        ReadBuyerOrdersAndLogistics(CustomerIdentityToken expectedCustomer, bool scrollMore);
    (IReadOnlyList<PatrolledChatTurn> ChronologicalTurns, int PagesRead, bool ReachedTop, bool CustomerStillLocked, int UiActions)
        ReadEarlierChatHistory(CustomerIdentityToken expectedCustomer, int maxPages);
    (IReadOnlyList<string> ProductLines, bool CustomerStillLocked, int UiActions)
        ReadBrowsedAndRecommendedProducts(CustomerIdentityToken expectedCustomer);
    (IReadOnlyList<string> TodoLines, bool CustomerStillLocked, int UiActions)
        ReadStoreTodoSummary(CustomerIdentityToken expectedCustomer);
}

/// <summary>
/// Stage 5 Local Read-Only Tool Whitelist Executor ("第2道白名单：工具执行白名单 ToolWhitelistExecutor"):
///  1. Default-Deny Policy: ONLY the 4 registered read-only workbench query tools are permitted. Any write,
///     refund, money-remit, price-change, send-message, shell, or unknown tool call is immediately blocked.
///  2. Strict Argument Sanitization: Parses JSON arguments safely and clamps scroll page bounds (1..3).
///  3. Mandatory Post-Tool Customer Lock Check: Verifies on the fresh WGC frame after every UI tool action
///     that the open chat header still belongs to expectedCustomer (48-byte avatar + first char). If the active
///     session drifted (e.g. human clicked elsewhere), blocks the tool result so Customer B's order data can
///     NEVER leak into Customer A's LLM context!
///  4. Writes append-only audit log to tool-whitelist-audit.jsonl.
/// </summary>
internal sealed class ToolWhitelistExecutor : IDisposable
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static readonly IReadOnlySet<string> AllowedToolNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "read_buyer_orders_and_logistics",
        "read_earlier_chat_history",
        "read_browsed_or_recommended_products",
        "read_store_todo_summary"
    };

    private readonly IWorkbenchReadOnlyToolBackend _backend;
    internal bool UsesLiveWindow => _backend is SilentLiveWorkbenchToolBackend;
    private readonly StreamWriter? _auditWriter;

    public ToolWhitelistExecutor(IWorkbenchReadOnlyToolBackend backend, string? auditJsonlPath = null)
    {
        _backend = backend;
        if (!string.IsNullOrWhiteSpace(auditJsonlPath))
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(auditJsonlPath));
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            _auditWriter = new StreamWriter(new FileStream(
                auditJsonlPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            {
                AutoFlush = true
            };
        }
    }

    /// <summary>
    /// OpenAI / DeepSeek compatible `tools` schema definition for the 4 whitelisted read-only workbench tools.
    /// </summary>
    public static object[] BuildDeepSeekToolsSchema() =>
    [
        new
        {
            type = "function",
            function = new
            {
                name = "read_buyer_orders_and_logistics",
                description = "在拼多多工作台右侧「买家订单」面板静默现查当前买家的全部真实订单号、订单状态(待发货/已发货/已签收/退款中/退款成功/换货状态)、商品规格尺码、实收金额、快递公司、运单号及最新物流轨迹。凡涉及催发货、查快递、改地址、退换货、核对拍下尺码颜色，必须先调用本工具现查事实，严禁猜测。",
                parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        scroll_more = new
                        {
                            type = "boolean",
                            description = "是否向下滚动右栏以读取第2、第3笔历史订单或完整中转物流（默认true）"
                        }
                    },
                    required = Array.Empty<string>()
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "read_earlier_chat_history",
                description = "在中间聊天窗口静默向上翻阅该买家的历史老聊天记录（读完自动滚回底部）。当买家说“按刚才说的办”、“之前答应我的”、“上次那件”或上下文不完整时调用。",
                parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        pages = new
                        {
                            type = "integer",
                            description = "向上翻阅的屏幕页数（1到3之间，默认2）"
                        }
                    },
                    required = Array.Empty<string>()
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "read_browsed_or_recommended_products",
                description = "静默切换右栏至「商品推荐」读取买家今日浏览/历史浏览的商品标题、拼团价格、总库存与销量（读完自动切回买家订单）。当售前买家未发商品卡片直接问“这件多重/多少钱/有没有货”时调用。",
                parameters = new
                {
                    type = "object",
                    properties = new { },
                    required = Array.Empty<string>()
                }
            }
        },
        new
        {
            type = "function",
            function = new
            {
                name = "read_store_todo_summary",
                description = "静默查看当前店铺左侧「待办」页签是否存在与该买家相关的平台催发货/售后工单提示（读完自动恢复原会话）。",
                parameters = new
                {
                    type = "object",
                    properties = new { },
                    required = Array.Empty<string>()
                }
            }
        }
    ];

    public ToolExecutionResult Execute(ToolCallRequest request, CustomerIdentityToken lockedCustomer)
    {
        string toolName = (request.ToolName ?? string.Empty).Trim();

        // 1. Hard Default-Deny Whitelist Gate
        if (!AllowedToolNames.Contains(toolName))
        {
            string reason = $"blocked_not_in_tool_whitelist:{toolName}";
            var payload = JsonSerializer.Serialize(new
            {
                ok = false,
                error = "tool_blocked_by_whitelist",
                detail = $"工具 '{toolName}' 不在本地只读白名单内，已拒绝执行。只允许查询事实，不允许执行任何写操作或赔付改单。"
            }, Json);
            var blocked = new ToolExecutionResult(request.ToolCallId, toolName, false, false, true, reason, payload, 0);
            WriteAudit(lockedCustomer, request, blocked);
            return blocked;
        }

        // 2. Pre-check that the locked customer is currently open before reading any panel
        var preLock = _backend.VerifyOpenCustomer(lockedCustomer);
        if (!preLock.CustomerStillLocked)
        {
            string reason = $"pre_tool_customer_mismatch:expected={lockedCustomer.VisualCustomerKey},actual={preLock.CurrentCustomerKey}";
            var payload = JsonSerializer.Serialize(new
            {
                ok = false,
                error = "session_drifted_before_tool",
                detail = "当前工作台激活客户已变化，暂停读取以防止跨客户串单。"
            }, Json);
            var drift = new ToolExecutionResult(request.ToolCallId, toolName, true, false, false, reason, payload, 0);
            WriteAudit(lockedCustomer, request, drift);
            return drift;
        }

        try
        {
            return toolName switch
            {
                "read_buyer_orders_and_logistics" => RunReadOrders(request, lockedCustomer),
                "read_earlier_chat_history" => RunReadEarlierChat(request, lockedCustomer),
                "read_browsed_or_recommended_products" => RunReadProducts(request, lockedCustomer),
                "read_store_todo_summary" => RunReadTodo(request, lockedCustomer),
                _ => throw new InvalidOperationException("unreachable_tool")
            };
        }
        catch (Exception ex)
        {
            string reason = $"tool_execution_exception:{ex.Message}";
            var payload = JsonSerializer.Serialize(new { ok = false, error = "tool_runtime_error", detail = ex.Message }, Json);
            var err = new ToolExecutionResult(request.ToolCallId, toolName, true, false, false, reason, payload, 0);
            WriteAudit(lockedCustomer, request, err);
            return err;
        }
    }

    private ToolExecutionResult RunReadOrders(ToolCallRequest req, CustomerIdentityToken cust)
    {
        bool scrollMore = true;
        if (!string.IsNullOrWhiteSpace(req.RawArgumentsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(req.RawArgumentsJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("scroll_more", out var sm) &&
                    sm.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    scrollMore = sm.GetBoolean();
                }
            }
            catch { /* default true */ }
        }

        var (orderIds, trackings, keyStatus, allLines, stillLocked, uiActions) =
            _backend.ReadBuyerOrdersAndLogistics(cust, scrollMore);

        if (!stillLocked)
            return FailPostDrift(req, cust, uiActions);

        var output = JsonSerializer.Serialize(new
        {
            ok = true,
            tool = req.ToolName,
            storeName = cust.StoreName,
            customerNickname = cust.RawNickname,
            orderCountDetected = orderIds.Count,
            orderIds,
            trackingNumbers = trackings,
            keyStatusHighlights = keyStatus,
            rawOrderPanelLines = allLines.Take(36).ToArray()
        }, Json);

        var res = new ToolExecutionResult(req.ToolCallId, req.ToolName, true, true, true, null, output, uiActions)
        { EmptyOrderPanel=ConversationContext.OrdersEmpty(orderIds,allLines) };
        WriteAudit(cust, req, res);
        return res;
    }

    private ToolExecutionResult RunReadEarlierChat(ToolCallRequest req, CustomerIdentityToken cust)
    {
        int pages = 2;
        if (!string.IsNullOrWhiteSpace(req.RawArgumentsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(req.RawArgumentsJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("pages", out var pg) &&
                    pg.TryGetInt32(out int parsed))
                {
                    pages = Math.Clamp(parsed, 1, 3);
                }
            }
            catch { /* default 2 */ }
        }

        var (turns, pagesRead, reachedTop, stillLocked, uiActions) =
            _backend.ReadEarlierChatHistory(cust, pages);

        if (!stillLocked)
            return FailPostDrift(req, cust, uiActions);

        var output = JsonSerializer.Serialize(new
        {
            ok = true,
            tool = req.ToolName,
            pagesInspected = pagesRead,
            reachedBeginningOfHistory = reachedTop,
            chronologicalMessages = turns.Select(t => new { role = t.Direction, text = t.Text }).ToArray()
        }, Json);

        var res = new ToolExecutionResult(req.ToolCallId, req.ToolName, true, true, true, null, output, uiActions);
        WriteAudit(cust, req, res);
        return res;
    }

    private ToolExecutionResult RunReadProducts(ToolCallRequest req, CustomerIdentityToken cust)
    {
        var (lines, stillLocked, uiActions) = _backend.ReadBrowsedAndRecommendedProducts(cust);
        if (!stillLocked)
            return FailPostDrift(req, cust, uiActions);

        var output = JsonSerializer.Serialize(new
        {
            ok = true,
            tool = req.ToolName,
            browsedAndRecommendedProductLines = lines.Take(28).ToArray()
        }, Json);

        var res = new ToolExecutionResult(req.ToolCallId, req.ToolName, true, true, true, null, output, uiActions);
        WriteAudit(cust, req, res);
        return res;
    }

    private ToolExecutionResult RunReadTodo(ToolCallRequest req, CustomerIdentityToken cust)
    {
        var (lines, stillLocked, uiActions) = _backend.ReadStoreTodoSummary(cust);
        if (!stillLocked)
            return FailPostDrift(req, cust, uiActions);

        var output = JsonSerializer.Serialize(new
        {
            ok = true,
            tool = req.ToolName,
            todoVisibleLines = lines.Take(20).ToArray()
        }, Json);

        var res = new ToolExecutionResult(req.ToolCallId, req.ToolName, true, true, true, null, output, uiActions);
        WriteAudit(cust, req, res);
        return res;
    }

    private ToolExecutionResult FailPostDrift(ToolCallRequest req, CustomerIdentityToken cust, int uiActions)
    {
        var payload = JsonSerializer.Serialize(new
        {
            ok = false,
            error = "session_drifted_during_tool",
            detail = "工具读取后复核发现当前窗口客户已切换，本轮读取结果已丢弃以防串单。"
        }, Json);
        var res = new ToolExecutionResult(req.ToolCallId, req.ToolName, true, false, false, "post_tool_customer_drift", payload, uiActions);
        WriteAudit(cust, req, res);
        return res;
    }

    private void WriteAudit(CustomerIdentityToken cust, ToolCallRequest req, ToolExecutionResult res)
    {
        _auditWriter?.WriteLine(JsonSerializer.Serialize(new
        {
            timestamp = DateTimeOffset.Now,
            storeName = cust.StoreName,
            customerKey = cust.VisualCustomerKey,
            customerNickname = cust.RawNickname,
            req.ToolCallId,
            req.ToolName,
            req.RawArgumentsJson,
            res.Allowed,
            res.ExecutedSuccessfully,
            res.CustomerLockVerified,
            res.BlockOrErrorReason,
            res.SilentUiActionsPerformed
        }, Json));
    }

    public void Dispose() => _auditWriter?.Dispose();
}

/// <summary>
/// Live silent backend binding ToolWhitelistExecutor directly to WorkbenchNavigator + AutoBubbleOcrPipeline.
/// Every action runs 100% silently in the background via PostMessage + WGC and re-verifies 3-in-1 customer lock!
/// </summary>
internal sealed class SilentLiveWorkbenchToolBackend : IWorkbenchReadOnlyToolBackend
{
    private static readonly Regex PureTimestampOrMarkerRegex = new(
        @"^(?:没有更多了|查看更多消息|\d{4}年\d{1,2}月\d{1,2}日\s*\d{1,2}:\d{2}(?::\d{2})?|(?:今天|昨天|前天|星期[一二三四五六日天])?\s*\d{1,2}:\d{2}(?::\d{2})?|\d{1,2}[/-]\d{1,2}\s+\d{1,2}:\d{2}(?::\d{2})?)$",
        RegexOptions.CultureInvariant);

    private static readonly Regex MultiOrdersHeaderRegex = new(
        @"(?:全部\s*[2-9]|全部\s*\d{2,}|[2-9]\s*条数据|\d{2,}\s*条数据)",
        RegexOptions.CultureInvariant);

    private readonly WorkbenchNavigator _nav;
    private readonly AutoBubbleOcrPipeline _ocr;

    public SilentLiveWorkbenchToolBackend(WorkbenchNavigator nav, AutoBubbleOcrPipeline ocr)
    {
        _nav = nav;
        _ocr = ocr;
    }

    public (bool CustomerStillLocked, string CurrentStore, string? CurrentCustomerKey) VerifyOpenCustomer(
        CustomerIdentityToken expectedCustomer)
    {
        using var frame = _nav.CaptureSilent();
        var state = WorkbenchNavigator.InspectScreen(frame.Image, frame.Dpi, _ocr.RecEngine);
        bool locked = IsLocked(state, expectedCustomer);
        return (locked, state.StoreName, state.CustomerIdentity.VisualCustomerKey);
    }

    public (IReadOnlyList<string> OrderIds, IReadOnlyList<string> TrackingNumbers, IReadOnlyList<string> KeyStatusLines, IReadOnlyList<string> AllLines, bool CustomerStillLocked, int UiActions)
        ReadBuyerOrdersAndLogistics(CustomerIdentityToken expectedCustomer, bool scrollMore)
    {
        int actions = 0;
        var (ordFrame, ordState, _) = _nav.SwitchRightTab("buyer_orders");
        actions++;

        var orderIds = new List<string>();
        var trackings = new List<string>();
        var highlights = new List<string>();
        var allLines = new List<string>();
        bool stillLocked;

        using (ordFrame)
        {
            stillLocked = IsLocked(ordState, expectedCustomer);
            if (!stillLocked)
                return ([], [], [], [], false, actions);

            var r1 = WorkbenchNavigator.ReadRightPanel(ordFrame.Image, ordFrame.Dpi, _ocr.RecEngine);
            orderIds.AddRange(r1.OrderIds);
            trackings.AddRange(r1.TrackingNumbers);
            highlights.AddRange(r1.KeyStatusLines);
            allLines.AddRange(r1.AllLines);
        }

        if (scrollMore && (MultiOrdersHeaderRegex.IsMatch(string.Join(" ", allLines)) || allLines.Count >= 14))
        {
            var (downFrame, moved) = _nav.ScrollPaneWithCheck("right_panel", -6);
            actions++;
            using (downFrame)
            {
                if (moved)
                {
                    var st2 = WorkbenchNavigator.InspectScreen(downFrame.Image, downFrame.Dpi, _ocr.RecEngine);
                    stillLocked = IsLocked(st2, expectedCustomer);
                    if (stillLocked)
                    {
                        var r2 = WorkbenchNavigator.ReadRightPanel(downFrame.Image, downFrame.Dpi, _ocr.RecEngine);
                        foreach (var oid in r2.OrderIds) if (!orderIds.Contains(oid)) orderIds.Add(oid);
                        foreach (var trk in r2.TrackingNumbers)
                            if (!trackings.Contains(trk) && !orderIds.Any(o => o.Contains(trk, StringComparison.Ordinal)))
                                trackings.Add(trk);
                        foreach (var kl in r2.KeyStatusLines) if (!highlights.Contains(kl)) highlights.Add(kl);
                        foreach (var al in r2.AllLines) if (!allLines.Contains(al)) allLines.Add(al);
                    }
                    using var resetFrame = _nav.ScrollPane("right_panel", +6);
                    actions++;
                }
            }
        }

        return (orderIds, trackings, highlights, allLines, stillLocked, actions);
    }

    public (IReadOnlyList<PatrolledChatTurn> ChronologicalTurns, int PagesRead, bool ReachedTop, bool CustomerStillLocked, int UiActions)
        ReadEarlierChatHistory(CustomerIdentityToken expectedCustomer, int maxPages)
    {
        int actions = 0;
        var buckets = new List<List<PatrolledChatTurn>>();
        bool reachedTop;
        bool stillLocked;

        using (var baseFrame = _nav.CaptureSilent())
        {
            var st0 = WorkbenchNavigator.InspectScreen(baseFrame.Image, baseFrame.Dpi, _ocr.RecEngine);
            stillLocked = IsLocked(st0, expectedCustomer);
            if (!stillLocked)
                return ([], 0, false, false, 0);

            var (t0, sawNoMore0) = ExtractTurns(baseFrame);
            buckets.Add(t0);
            reachedTop = sawNoMore0;
        }

        int pagesRead = 1;
        int scrolledUpNotches = 0;

        for (int p = 1; p <= Math.Clamp(maxPages, 1, 3) && !reachedTop; p++)
        {
            var (upFrame, moved) = _nav.ScrollPaneWithCheck("center_chat", +6);
            actions++;
            using (upFrame)
            {
                if (!moved)
                {
                    reachedTop = true;
                    break;
                }
                scrolledUpNotches += 6;
                pagesRead++;
                var (tUp, sawNoMoreUp) = ExtractTurns(upFrame);
                if (tUp.Count > 0)
                    buckets.Insert(0, tUp);
                if (sawNoMoreUp)
                    reachedTop = true;
            }
        }

        if (scrolledUpNotches > 0)
        {
            using var backBottom = _nav.ScrollPane("center_chat", -(scrolledUpNotches + 4));
            actions++;
            var stEnd = WorkbenchNavigator.InspectScreen(backBottom.Image, backBottom.Dpi, _ocr.RecEngine);
            stillLocked = IsLocked(stEnd, expectedCustomer);
        }

        return (MergeTurns(buckets), pagesRead, reachedTop, stillLocked, actions);
    }

    public (IReadOnlyList<string> ProductLines, bool CustomerStillLocked, int UiActions)
        ReadBrowsedAndRecommendedProducts(CustomerIdentityToken expectedCustomer)
    {
        int actions = 0;
        var (prodFrame, prodState, _) = _nav.SwitchRightTab("product_recommend");
        actions++;
        IReadOnlyList<string> lines;
        bool stillLocked;
        using (prodFrame)
        {
            stillLocked = IsLocked(prodState, expectedCustomer);
            lines = stillLocked
                ? WorkbenchNavigator.ReadRightPanel(prodFrame.Image, prodFrame.Dpi, _ocr.RecEngine).AllLines
                : [];
        }

        var (backFrame, backState, _) = _nav.SwitchRightTab("buyer_orders");
        actions++;
        using (backFrame)
        {
            stillLocked = stillLocked && IsLocked(backState, expectedCustomer);
        }

        return (lines, stillLocked, actions);
    }

    public (IReadOnlyList<string> TodoLines, bool CustomerStillLocked, int UiActions)
        ReadStoreTodoSummary(CustomerIdentityToken expectedCustomer)
    {
        int actions = 0;
        string prevLeftTab;
        using (var cur = _nav.CaptureSilent())
            prevLeftTab = WorkbenchNavigator.DetectActiveLeftTab(cur.Image, cur.Dpi);

        var (todoFrame, _, _) = _nav.SwitchLeftTab("todo");
        actions++;
        IReadOnlyList<string> lines;
        using (todoFrame)
        {
            lines = WorkbenchNavigator.ReadVisibleLeftListTexts(todoFrame.Image, todoFrame.Dpi, _ocr.RecEngine);
        }

        string restoreTab = prevLeftTab is "today_reception" or "all_sessions" ? prevLeftTab : "today_reception";
        var (restFrame, restState, _) = _nav.SwitchLeftTab(restoreTab);
        actions++;
        using (restFrame)
        {
            bool stillLocked = IsLocked(restState, expectedCustomer);
            return (lines, stillLocked, actions);
        }
    }

    private static bool IsLocked(WorkbenchScreenState state, CustomerIdentityToken expected)
    {
        byte[] cells = [];
        if (!string.IsNullOrWhiteSpace(expected.AvatarCells48Hex) && expected.AvatarCells48Hex.Length == 96)
        {
            try { cells = Convert.FromHexString(expected.AvatarCells48Hex); } catch { }
        }
        return SessionDispatcher.MatchesOpenHeader(state.CustomerIdentity, expected, cells).Matched;
    }

    private (List<PatrolledChatTurn> Turns, bool SawNoMore) ExtractTurns(ListenerFrame frame)
    {
        var chatRect = ListenerVision.Regions(frame).Messages;
        var ocrRes = _ocr.ReadChatRegion(frame.Image, chatRect, frame.Dpi, includeSystemAndTime: true);
        var dirRes = MessageDirectionClassifier.Classify(frame.Image, ocrRes, frame.Dpi);

        bool sawNoMore = false;
        var turns = new List<PatrolledChatTurn>();
        foreach (var el in dirRes.Elements)
        {
            var raw = (el.RawText ?? string.Empty).Trim();
            if (raw.Contains("没有更多了", StringComparison.Ordinal))
                sawNoMore = true;

            if (el.Direction is "buyer" or "service" or "robot" && !string.IsNullOrWhiteSpace(raw))
                turns.Add(new PatrolledChatTurn(el.Direction, raw.Replace("\n", " / "), el.AvgConfidence));
            else if (el.Direction == "structured_card")
            {
                var card = BuyerCardExtractor.Extract(frame.Image, el.BubbleBounds, frame.Dpi, _ocr.RecEngine);
                string tag = (el.Evidence.LeftAligned && !el.Evidence.Centered) ? "buyer_card" : "system_card";
                string txt = !string.IsNullOrWhiteSpace(card.FormattedText) ? card.FormattedText : raw.Replace("\n", " / ");
                if (!string.IsNullOrWhiteSpace(txt))
                    turns.Add(new PatrolledChatTurn(tag, txt, card.AvgConfidence));
            }
            else if (el.Direction is "system" or "system_notice" && !string.IsNullOrWhiteSpace(raw))
            {
                var one = raw.Replace("\n", " ").Trim();
                if (!PureTimestampOrMarkerRegex.IsMatch(one))
                    turns.Add(new PatrolledChatTurn("system_notice", one, el.AvgConfidence));
            }
            else if (el.Direction == "non_text_bubble")
            {
                string d = (el.Evidence.RightAligned || el.Basis.StartsWith("right_", StringComparison.Ordinal))
                    ? "service_non_text" : "buyer_non_text";
                turns.Add(new PatrolledChatTurn(d, "[图片/表情]", 0f));
            }
        }
        return (turns, sawNoMore);
    }

    private static List<PatrolledChatTurn> MergeTurns(List<List<PatrolledChatTurn>> buckets)
    {
        var merged = new List<PatrolledChatTurn>();
        foreach (var page in buckets)
        {
            if (page.Count == 0) continue;
            if (merged.Count == 0) { merged.AddRange(page); continue; }
            int maxK = Math.Min(merged.Count, page.Count);
            int overlap = 0;
            for (int k = maxK; k >= 1; k--)
            {
                bool ok = true;
                for (int i = 0; i < k; i++)
                {
                    if (merged[merged.Count - k + i].Direction != page[i].Direction ||
                        merged[merged.Count - k + i].Text != page[i].Text)
                    {
                        ok = false;
                        break;
                    }
                }
                if (ok) { overlap = k; break; }
            }
            for (int i = overlap; i < page.Count; i++)
            {
                if (merged.Count > 0 && merged[^1].Direction == page[i].Direction && merged[^1].Text == page[i].Text)
                    continue;
                merged.Add(page[i]);
            }
        }
        return merged;
    }
}
