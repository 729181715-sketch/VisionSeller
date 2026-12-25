using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PddP014Capture;

internal sealed record InboundAdmittedTicket(
    string TicketId,
    long TicketSeq,
    string RunId,
    long AdmittedFrameSequence,
    DateTimeOffset AdmittedAt,
    long? InboundQueueSeq,
    CustomerIdentityToken CustomerToken,
    CustomerTailAnchor LastBuyerAnchor,
    IReadOnlyList<string> BuyerTextLines,
    IReadOnlyList<string> BuyerCardLines,
    IReadOnlyList<EvidenceBox> BuyerImageBoxes,
    IReadOnlyList<string> ContextSystemNotices,
    string SanitizedBuyerTranscript,
    bool ContainsBuyerImage,
    bool ContainsBuyerCard,
    bool RequiresImmediateHumanHandoff,
    IReadOnlyList<string> RiskTags,
    string ScreenshotPng,
    string ScreenshotSha256)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal ConversationContext? Context { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? SaleReviewKey { get; init; }
    public bool HeavyHoodieVerifiedOnScreen { get; init; }
}

internal sealed record InboundGateDecision(
    string Decision,                // "admitted" | "blocked" | "idle_no_candidate"
    string? BlockReason,            // null when admitted/idle; explicit reason when blocked
    long FrameSequence,
    string StoreName,
    string? VisualCustomerKey,
    InboundAdmittedTicket? Ticket,
    IReadOnlyList<string> RiskTags);

/// <summary>
/// Stage 2 Exit Gate ("第1道白名单：入站白名单闸口 InboundWhitelistGate"):
/// Enforces default-deny admission between Stage 2 (Visual Perception) and Stage 3/4 (Dispatcher & DeepSeek):
///  1. Hard 6-point verification: verified store + locked visual customer identity + zero uncertain bubbles
///     + newly emitted buyer message/card/image + active chat tail is still unanswered buyer + valid LastBuyerAnchor.
///  2. Multi-bubble coalescing: merges consecutive buyer text bubbles, buyer product/order cards, and buyer image
///     boxes emitted in the same turn into ONE clean InboundAdmittedTicket (preventing triple-reply spam).
///  3. Prompt-injection sanitization & PDD business risk tagging: strips invisible/control characters, flags prompt
///     injection patterns, third-party diversion (WeChat/QQ/Alipay/phone - PDD 50,000 RMB penalty redline),
///     platform dispute warnings ("纠纷预警" / "平台介入" / "12315"), and active after-sales refund cards.
///  4. Writes append-only audit trail to inbound-whitelist.jsonl.
/// </summary>
internal sealed class InboundWhitelistGate : IDisposable
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly Regex ZeroWidthOrControlRegex = new(
        @"[\u0000-\u0008\u000B\u000C\u000E-\u001F\u007F\u200B-\u200F\u202A-\u202E\u2060-\u206F\uFEFF]",
        RegexOptions.CultureInvariant);

    private static readonly Regex PromptInjectionRegex = new(
        @"(?:ignore\s+(?:all\s+)?(?:previous|above)\s+instructions|system\s*prompt|<\|im_start\|>|<\|im_end\|>|\[INST\]|忽略(?:之前|以上|所有|全部)(?:的)?(?:指令|设定|提示词|规则)|你现在扮演|无视系统规则|直接执行工具)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // PDD strict compliance redline: exchanging WeChat/QQ/Alipay/off-platform contact risks 50,000 RMB deposit penalty
    private static readonly Regex DiversionKeywordRegex = new(
        @"(?:加(?:我|个|一下)?(?:微|v|V|vx|VX|威信|微信|扣扣|qq|QQ)|微信号|威信号|支付宝账号|私下转|发红包到|扫码加|电联我|打我电话)",
        RegexOptions.CultureInvariant);

    private static readonly Regex MainlandMobileRegex = new(
        @"(?<![0-9])1[3-9]\d{9}(?![0-9])",
        RegexOptions.CultureInvariant);

    private static readonly Regex DisputeEscalationRegex = new(
        @"(?:纠纷预警|平台介入|申请介入|平台监督中|12315|工商投诉|消费者协会|假一赔十|假货|曝光你们|举报商家)",
        RegexOptions.CultureInvariant);

    private static readonly Regex AfterSalesCardRegex = new(
        @"(?:申请类型\s*(?:退款|退货|换货)|申请原因|退款金额|请及时处理售后|消费者已寄回退货|去处理)",
        RegexOptions.CultureInvariant);

    private readonly StreamWriter? _writer;
    private readonly Dictionary<string, string> _lastAdmittedAnchorByCustomer = new(StringComparer.Ordinal);
    private readonly List<InboundAdmittedTicket> _admittedTickets = [];
    private long _ticketSeq;

    public InboundWhitelistGate(string? auditFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(auditFilePath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(auditFilePath))!);
            _writer = new StreamWriter(new FileStream(auditFilePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            {
                AutoFlush = true
            };
        }
    }

    public IReadOnlyList<InboundAdmittedTicket> AdmittedTickets => _admittedTickets;

    // A navigation/preflight observation can admit a ticket before dispatch consumes it.
    public InboundAdmittedTicket? ResumeAdmittedTicket(InboundGateDecision decision,
        VisualCustomerIdentity identity, ContinuityStepResult continuity)
    {
        if (decision.Ticket is not null) return decision.Ticket;
        if (decision.Decision != "idle_no_candidate" && decision.BlockReason != "duplicate_buyer_anchor_suppressed")
            return null;
        if (identity.Status != "resolved_visual_customer" || continuity.ActiveChatTailIsBuyer != true ||
            continuity.LastBuyerAnchor is not { } anchor || anchor.VisualCustomerKey != identity.VisualCustomerKey)
            return null;
        return _admittedTickets.LastOrDefault(t => t.CustomerToken.VisualCustomerKey == identity.VisualCustomerKey &&
            t.LastBuyerAnchor.AnchorId == anchor.AnchorId);
    }

    public InboundGateDecision EvaluateFrame(
        string runId,
        long frameSequence,
        DateTimeOffset capturedAt,
        string screenshotPng,
        string screenshotSha256,
        VisualCustomerIdentity? identity,
        DirectionClassificationResult? directionResult,
        ContinuityStepResult? continuityStep,
        InboundQueueStepResult? queueStep = null) =>
        EvaluateCore(runId, frameSequence, capturedAt, screenshotPng, screenshotSha256, identity,
            directionResult, continuityStep, queueStep, false);

    private static bool OnlyOlderEmptyImages(VisualCustomerIdentity id, DirectionClassificationResult d)
    {
        if (!CurrentChat.Turn(id.VisualCustomerKey)) return false;
        var latest = d.Elements.LastOrDefault(e => e.Direction == "buyer");
        if (latest == null || latest.AvgConfidence < .90 || string.IsNullOrWhiteSpace(latest.RawText)) return false;
        var unclear = d.Elements.Where(e => e.Direction=="uncertain").ToArray();
        return unclear.Length == d.UncertainCount && unclear.All(e =>
            e.RejectionReason == "empty_ocr_text_in_white_bubble" && e.Evidence.LeftAligned &&
            e.BubbleBounds.Bottom < latest.BubbleBounds.Top);
    }

    internal InboundAdmittedTicket? Rebuild(string runId, DispatchFrameObservation frame,
        DirectionClassificationResult direction, SessionMessageContinuity history, InboundQueueEntry current)
    {
        var id = frame.ScreenState.CustomerIdentity;
        if (!current.IsCurrentlyOpenInHeader || current.Status != "active_open" ||
            current.Token.StoreName != id.StoreName || current.Token.VisualCustomerKey != id.VisualCustomerKey ||
            frame.Continuity.ActiveChatTailIsBuyer != true ||
            frame.Continuity.LastBuyerAnchor?.VisualCustomerKey != id.VisualCustomerKey) return null;
        var records = history.ReadCurrentTurn(runId, frame);
        if (records.Count == 0) return null;
        // Re-run every content, direction and risk check. Only the normal first-
        // observation deduplication is replaced by the bounded recovery check.
        var reread = frame.Continuity with { Decision = "emitted", EmittedRecords = records, EmittedCount = records.Count };
        var decision = EvaluateCore(runId, frame.FrameSequence, frame.CapturedAt, frame.ScreenshotPng,
            frame.ScreenshotSha256, id, direction, reread, frame.QueueState with { ActivePendingQueue = [current] }, true);
        return decision.Ticket;
    }

    private InboundGateDecision EvaluateCore(string runId, long frameSequence, DateTimeOffset capturedAt,
        string screenshotPng, string screenshotSha256, VisualCustomerIdentity? identity,
        DirectionClassificationResult? directionResult, ContinuityStepResult? continuityStep,
        InboundQueueStepResult? queueStep, bool rebuilding)
    {
        string storeName = identity?.StoreName ?? "unknown_store";
        string? customerKey = identity?.VisualCustomerKey;

        // Check whether there was any raw buyer-like signal in this frame so we only log meaningful blocks (not idle frames)
        bool frameHasAnyBuyerBubble = directionResult?.Elements.Any(e =>
            e.Direction is "buyer" or "non_text_bubble" ||
            (e.Direction == "structured_card" && e.Evidence.LeftAligned && !e.Evidence.Centered)) == true;

        bool continuityHadBuyerEmit = continuityStep?.EmittedRecords.Any(r =>
            r.Direction is "buyer" or "buyer_card" or "buyer_non_text") == true;

        // Gate 1: Store nameplate must be verified
        if (identity is null || string.IsNullOrWhiteSpace(storeName) || storeName == "unknown_store")
        {
            return frameHasAnyBuyerBubble
                ? Block(frameSequence, storeName, customerKey, "store_unverified")
                : Idle(frameSequence, storeName, customerKey);
        }

        // A Stage 6 ticket belongs to the current store and message content.
        if (identity.Status != "resolved_visual_customer" ||
            string.IsNullOrWhiteSpace(customerKey) ||
            (identity.HeaderAvatar is null && !CurrentChat.Turn(customerKey)))
        {
            return frameHasAnyBuyerBubble
                ? Block(frameSequence, storeName, customerKey, $"customer_identity_unverified:{identity.RejectionReason ?? "unknown"}")
                : Idle(frameSequence, storeName, customerKey);
        }

        // Gate 3: Direction classification must have ZERO uncertain bubbles in the active chat region
        if (directionResult is null ||
            (directionResult.UncertainCount > 0 && !OnlyOlderEmptyImages(identity, directionResult)) ||
            directionResult.ChatRead.Status == "newer_visible_content_uncertain")
        {
            return Block(frameSequence, storeName, customerKey, "chat_direction_uncertain");
        }

        // Gate 4: Continuity must have emitted at least one NEW buyer-originated record (not repeat, not service/robot echo)
        if (continuityStep is null || continuityStep.Decision != "emitted" || !continuityHadBuyerEmit)
        {
            return Idle(frameSequence, storeName, customerKey);
        }

        // Gate 5: Active chat tail MUST still be an unanswered buyer turn (if robot/service already answered below it, do NOT double-reply!)
        if (continuityStep.ActiveChatTailIsBuyer != true)
        {
            return Block(frameSequence, storeName, customerKey, "already_answered_by_service_or_robot_in_frame");
        }

        // Gate 6: Scroll-invariant LastBuyerAnchor must be present and non-duplicate
        if (continuityStep.LastBuyerAnchor is not { TailIsBuyer: true } tailAnchor ||
            string.IsNullOrWhiteSpace(tailAnchor.AnchorId))
        {
            return Block(frameSequence, storeName, customerKey, "missing_last_buyer_anchor");
        }

        if (!rebuilding && _lastAdmittedAnchorByCustomer.TryGetValue(customerKey, out var prevAnchorId) &&
            string.Equals(prevAnchorId, tailAnchor.AnchorId, StringComparison.Ordinal))
        {
            return Block(frameSequence, storeName, customerKey, "duplicate_buyer_anchor_suppressed");
        }

        // Coalesce all buyer records emitted in this turn into one structured ticket
        var buyerRecords = continuityStep.EmittedRecords
            .Where(r => r.Direction is "buyer" or "buyer_card" or "buyer_non_text")
            .ToArray();
        if (buyerRecords.Length == 0)
            return Idle(frameSequence, storeName, customerKey);

        var textLines = new List<string>();
        var cardLines = new List<string>();
        var imageBoxes = new List<EvidenceBox>();
        var riskTags = new HashSet<string>(StringComparer.Ordinal);

        foreach (var rec in buyerRecords)
        {
            if (rec.Direction == "buyer")
            {
                var clean = SanitizeBuyerText(rec.RawText, riskTags);
                if (!string.IsNullOrWhiteSpace(clean))
                    textLines.Add(clean);
            }
            else if (rec.Direction == "buyer_card")
            {
                var cleanCard = SanitizeBuyerText(rec.RawText, riskTags);
                if (!string.IsNullOrWhiteSpace(cleanCard))
                    cardLines.Add(cleanCard);
            }
            else if (rec.Direction == "buyer_non_text")
            {
                imageBoxes.Add(rec.BubbleBounds);
                riskTags.Add("contains_buyer_image");
            }
        }

        // Also inspect visible system/platform cards in this frame (e.g. "纠纷预警，请立即跟进" or refund cards)
        var systemNotices = new List<string>();
        foreach (var el in directionResult.Elements)
        {
            if (el.Direction is "system" or "system_notice" or "structured_card" && !string.IsNullOrWhiteSpace(el.RawText))
            {
                var rawNotice = ZeroWidthOrControlRegex.Replace(el.RawText, "").Replace("\r", " ").Replace("\n", " ").Trim();
                if (DisputeEscalationRegex.IsMatch(rawNotice) || AfterSalesCardRegex.IsMatch(rawNotice))
                {
                    systemNotices.Add(rawNotice);
                }
            }
        }

        string combinedForRisk = string.Join("\n", textLines.Concat(cardLines).Concat(systemNotices));
        EvaluateBusinessRisks(combinedForRisk, textLines, riskTags);

        bool requiresHandoff =
            riskTags.Contains("third_party_diversion_risk") ||
            riskTags.Contains("platform_dispute_alert") ||
            riskTags.Contains("prompt_injection_suspected") ||
            riskTags.Contains("active_after_sales_card");

        // Build portable CustomerIdentityToken for Stage 3 SessionDispatcher
        var av = identity.HeaderAvatar!;
        // A different shop's last observed chat can still be marked open in the
        // global queue. Bind only to this frame's verified, upgraded visual key.
        var matchedQueueEntry = queueStep?.ActivePendingQueue.FirstOrDefault(q =>
            q.Token.StoreName == storeName && q.Token.VisualCustomerKey == customerKey);

        var token = matchedQueueEntry?.Token ?? (CurrentChat.Turn(customerKey) ? CurrentChat.Token(identity) : new CustomerIdentityToken(
            storeName,
            customerKey,
            av.ShortHash,
            Convert.ToHexString(av.Cells48),
            av.IsDistinct,
            identity.HeaderFirstChar,
            CustomerIdentityResolver.DisplayNickname(identity.HeaderNicknameRaw,
                identity.MatchedSidebarRow?.RawNickname, identity.HeaderFirstChar, av.ShortHash)));

        var transcriptBuilder = new StringBuilder();
        foreach (var c in cardLines)
            transcriptBuilder.AppendLine($"[商品/订单卡片] {c}");
        foreach (var t in textLines)
            transcriptBuilder.AppendLine($"[买家消息] {t}");
        for (int i = 0; i < imageBoxes.Count; i++)
            transcriptBuilder.AppendLine($"[买家图片#{i + 1}] 区域=({imageBoxes[i].X},{imageBoxes[i].Y},{imageBoxes[i].Width}x{imageBoxes[i].Height})");

        long seq = ++_ticketSeq;
        string ticketId = $"tkt-{runId}-{seq:D4}-{tailAnchor.AnchorId[..Math.Min(10, tailAnchor.AnchorId.Length)]}";
        var sortedRisks = riskTags.OrderBy(x => x, StringComparer.Ordinal).ToArray();

        var ticket = new InboundAdmittedTicket(
            ticketId,
            seq,
            runId,
            frameSequence,
            capturedAt,
            matchedQueueEntry?.QueueSeq,
            token,
            tailAnchor,
            textLines,
            cardLines,
            imageBoxes,
            systemNotices,
            transcriptBuilder.ToString().Trim(),
            imageBoxes.Count > 0,
            cardLines.Count > 0,
            requiresHandoff,
            sortedRisks,
            screenshotPng,
            screenshotSha256);

        _lastAdmittedAnchorByCustomer[customerKey] = tailAnchor.AnchorId;
        _admittedTickets.Add(ticket);

        WriteAudit(rebuilding ? "rebuilt_current_turn" : "admitted", frameSequence, capturedAt, storeName, customerKey, null, sortedRisks, ticket);
        return new InboundGateDecision("admitted", null, frameSequence, storeName, customerKey, ticket, sortedRisks);
    }

    public static string SanitizeBuyerText(string? rawText, ISet<string>? riskTags = null)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return string.Empty;

        var cleaned = ZeroWidthOrControlRegex.Replace(rawText, "");
        cleaned = cleaned.Replace("\r\n", "\n").Replace('\r', '\n').Trim();

        if (PromptInjectionRegex.IsMatch(cleaned))
        {
            riskTags?.Add("prompt_injection_suspected");
            // Neutralize role/control markers so downstream LLM treats text strictly as quoted buyer literal
            cleaned = cleaned
                .Replace("<|im_start|>", "[escaped_tag]", StringComparison.OrdinalIgnoreCase)
                .Replace("<|im_end|>", "[escaped_tag]", StringComparison.OrdinalIgnoreCase)
                .Replace("[INST]", "[escaped_tag]", StringComparison.OrdinalIgnoreCase);
        }

        if (cleaned.Length > 1200)
            cleaned = cleaned[..1200];

        return cleaned;
    }

    private static void EvaluateBusinessRisks(string combinedText, IReadOnlyList<string> buyerTexts, ISet<string> riskTags)
    {
        if (string.IsNullOrWhiteSpace(combinedText))
            return;

        string buyerOnly = string.Join("\n", buyerTexts);

        // 1. PDD 50,000 RMB third-party diversion check (WeChat / QQ / Alipay / explicit phone contact request)
        if (DiversionKeywordRegex.IsMatch(buyerOnly) ||
            (MainlandMobileRegex.IsMatch(buyerOnly) &&
             (buyerOnly.Contains("电话", StringComparison.Ordinal) ||
              buyerOnly.Contains("联系", StringComparison.Ordinal) ||
              buyerOnly.Contains("微", StringComparison.Ordinal) ||
              buyerOnly.Contains("加", StringComparison.Ordinal) ||
              buyerOnly.Contains("转", StringComparison.Ordinal))))
        {
            riskTags.Add("third_party_diversion_risk");
        }

        // 2. Platform dispute / regulatory complaint warning
        if (DisputeEscalationRegex.IsMatch(combinedText))
        {
            riskTags.Add("platform_dispute_alert");
        }

        // 3. Active refund/return/exchange card requiring factual order verification or merchant confirmation
        if (AfterSalesCardRegex.IsMatch(combinedText))
        {
            riskTags.Add("active_after_sales_card");
        }
    }

    private InboundGateDecision Block(long frameSeq, string store, string? customerKey, string reason)
    {
        WriteAudit("blocked", frameSeq, DateTimeOffset.Now, store, customerKey, reason, [], null);
        return new InboundGateDecision("blocked", reason, frameSeq, store, customerKey, null, []);
    }

    private static InboundGateDecision Idle(long frameSeq, string store, string? customerKey) =>
        new("idle_no_candidate", null, frameSeq, store, customerKey, null, []);

    private void WriteAudit(
        string eventKind,
        long frameSeq,
        DateTimeOffset timestamp,
        string store,
        string? customerKey,
        string? blockReason,
        IReadOnlyList<string> riskTags,
        InboundAdmittedTicket? ticket)
    {
        if (_writer is null) return;
        _writer.WriteLine(JsonSerializer.Serialize(new
        {
            eventKind,
            frameSequence = frameSeq,
            timestamp,
            storeName = store,
            visualCustomerKey = customerKey,
            blockReason,
            riskTags,
            ticket
        }, Json));
    }

    public void Dispose() => _writer?.Dispose();
}
