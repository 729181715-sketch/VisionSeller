using System.Text.Json;
using System.Text.RegularExpressions;

namespace PddP014Capture;

// Run-scoped observations only. Never decides whether a message can be sent.
internal sealed class ServiceMonitor(string runDir, CourierTasks tasks, bool live)
{
    private readonly Dictionary<long, string> warnings = new();
    private readonly Dictionary<string, DateTimeOffset> arrivals = new();
    private readonly HashSet<string> answered = new();
    private readonly HashSet<string> failures = new();
    private readonly HashSet<string> robotIssues = new();
    private string? previous;

    internal void Admit(InboundAdmittedTicket ticket, InboundQueueEntry? entry)
    {
        arrivals.TryAdd(ticket.TicketId, entry?.FirstSeenAt ?? ticket.AdmittedAt);
    }

    internal static (string Reason, string Suggestion)? RobotMismatch(string buyer, string response)
    {
        bool Asked(string pattern) => Regex.IsMatch(buyer, pattern);
        bool Said(string pattern) => Regex.IsMatch(response, pattern);
        const string logistics = "运费|发货|物流|快递|包邮|揽件";
        const string photos = "实拍|实物图|照片|实图|上身图|细节图|图片|拍一下";
        const string cotton = "面料|含棉|材质|棉质|成分";
        if (ConversationContext.GenericRobot(buyer,response))
            return ("机器人未解答具体问题","请核对该商品实际规格后补充回答。");
        if (Asked(photos) && !Asked(logistics) && Said(logistics) && !Said(photos))
            return ("问实拍却回复物流", "想看哪个颜色的实拍呀？");
        if (Asked(cotton) && !Asked(logistics) && Said(logistics) && !Said(cotton))
            return ("问面料却回复物流", "请先核对商品和款式，再说明对应的面料成分。");
        if (Asked("含棉|棉含量|面料|成分") &&
                Said(@"[0-9]+[％%]") && Said("不同款|两款") && !Said("分别|款式"))
                return ("成分可能混用", "请按商品规格分别核实成分。");
        return null;
    }

    internal void Observe(VisualCustomerIdentity? id, ContinuityStepResult step,
        DirectionClassificationResult chat, bool pendingBefore)
    {
        if (step.ActiveChatTailIsBuyer != false || step.LastBuyerAnchor is not { } a ||
            id is not { Status: "resolved_visual_customer", VisualCustomerKey: not null } ||
            a.VisualCustomerKey != id.VisualCustomerKey ||
            (!pendingBefore && id.MatchedSidebarRow?.InPendingSection != true &&
             !step.EmittedRecords.Any(r => r.Direction is "robot" or "service"))) return;

        var messages = chat.Elements.Where(e => e.Direction is "buyer" or "robot" or "service" or "non_text_bubble")
            .OrderBy(e => e.BubbleBounds.Top).ToList();
        int i = messages.FindLastIndex(e => e.Direction == "buyer");
        if (i < 0 || i == messages.Count-1 || messages[^1].Direction is not ("robot" or "service")) return;
        var replies = messages.Skip(i+1).ToArray();
        if (replies.Any(r => r.Direction=="service")) { answered.Add(a.AnchorId); return; }
        if (replies.Any(r => r.Direction != "robot" || r.AvgConfidence < .85f)) return;
        var issue = RobotMismatch(messages[i].RawText, string.Concat(replies.Select(r => r.RawText)));
        if (issue==null) { answered.Add(a.AnchorId); return; }
        if (!robotIssues.Add(a.AnchorId)) return;
        Console.WriteLine($"  [RobotReview] store={id.StoreName} reason={issue.Value.Reason}");
        var buyer = CustomerIdentityResolver.DisplayNickname(id.HeaderNicknameRaw,
            id.MatchedSidebarRow?.RawNickname ?? "", id.HeaderFirstChar, id.HeaderAvatar?.ShortHash ?? "");
        if (live) tasks.Review(id.StoreName, buyer, "robot:" + a.AnchorId, "核对机器人回复",
            issue.Value.Reason, "机器人未解答，请核实后补充", issue.Value.Suggestion);
    }

    internal void Manual(CustomerIdentityToken customer, string reason, string turn)
    {
        string key = reason=="inbound_redline" && turn.StartsWith("sale:",StringComparison.Ordinal)
            ? turn : customer.VisualCustomerKey + ":" + turn;
        var (type, detail, next) = reason switch
        {
            "sent_but_onscreen_bubble_unconfirmed" => ("发送待核实", "点击后未确认气泡", "先查聊天，勿重复发送"),
            "relocation_failed_handoff" => ("定位失败", "未锁定唯一买家", "请核对店铺和买家"),
            "serial_planning_timeout" => ("回复超时", "AI 未及时完成，未发送", "请查看当前对话并接手"),
            "session_retry_limit_handoff" => ("派单失败", "已达本轮重试上限", "请查看待回复列表"),
            "inbound_redline" => ("人工接管", "涉及敏感售后或风险", "请人工核实"),
            "draft_filled_awaiting_human" => ("确认草稿", "已填入，未发送", "核对最新聊天后处理"),
            "blocked_by_outbound_whitelist" => ("回复拦截", "发送前核验未通过", "请核对会话和话术"),
            "draft_fill_skipped_input_not_empty" or "aborted_input_box_contains_unsent_human_draft"
                => ("核对输入框", "已有未发送内容", "未覆盖，请核对草稿"),
            "aborted_send_not_dispatched" => ("发送中止", "未点击发送", "请检查输入框和聊天"),
            "post_paste_conversation_changed_no_send" or "conversation_changed_during_verification_no_send" or
            "post_paste_identity_changed_no_send" => ("核对输入框", "粘贴后会话有变化，未发送", "先看最新消息，勿直接发旧稿"),
            "outbound_paste_unverified_no_send" or "post_paste_input_changed_no_send" or
            "outbound_editor_changed_before_click_no_send" or "interrupted_draft_changed_manual_review" =>
                ("核对输入框", "粘贴后未核实全文，未发送", "请核对输入框内容和最新消息"),
            "handoff_to_human" => ("人工接管", "需要商家处理", "请查看聊天"),
            _ => ("人工复核", "未确认处理结果", "核对当前会话后处理")
        };
        if (type is "派单失败" or "定位失败" or "回复拦截" or "发送中止" or "核对输入框" or "人工复核")
            failures.Add(key);
        if (live) tasks.Review(customer.StoreName, customer.RawNickname, key, type, detail, next,
            alert: reason != "draft_filled_awaiting_human");
    }

    internal void Outbound(CustomerIdentityToken token, string anchor, OutboundExecutionSummary result)
    {
        if (result.FreshCustomerMatched && result.FreshTailIsBuyer == false)
        {
            answered.Add(result.FreshBuyerAnchorId ?? anchor);
            return;
        }
        if (result.Outcome == "blocked_by_outbound_whitelist" && result.FreshCustomerMatched &&
            result.FreshTailIsBuyer == true && result.FreshBuyerAnchorId != anchor &&
            result.GateResult?.TriggeredRules.All(r => r.StartsWith("pre_send_buyer_anchor_changed:")) == true) return;
        if (result.Outcome is "sent_but_onscreen_bubble_unconfirmed" or "aborted_send_not_dispatched" or "blocked_by_outbound_whitelist")
            Manual(token, result.Detail is "aborted_input_box_contains_unsent_human_draft" or
                "post_paste_conversation_changed_no_send" or "conversation_changed_during_verification_no_send" or
                "post_paste_identity_changed_no_send" or "outbound_paste_unverified_no_send" or
                "post_paste_input_changed_no_send" or "outbound_editor_changed_before_click_no_send" or
                "interrupted_draft_changed_manual_review" ? result.Detail : result.Outcome, anchor);
    }

    internal void Update(InboundQueueTracker queue, OrderedReplyLedger ledger, DeferredCallbackBook callbacks, DateTimeOffset now)
    {
        try
        {
            var active = queue.ActiveQueue;
            foreach (long seq in warnings.Keys.Where(k => !active.Any(q => q.QueueSeq == k)).ToArray())
            {
                tasks.CloseWarning(warnings[seq]);
                warnings.Remove(seq);
            }
            if (live)
            {
                foreach (var q in active.Where(q => SessionDispatcher.Remaining(q, now) <= 60 && !warnings.ContainsKey(q.QueueSeq)))
                {
                    string? revision = tasks.Review(q.Token.StoreName, q.Token.RawNickname,
                        Path.GetFileName(runDir) + ":deadline:" + q.QueueSeq, "优先跟进", "接近或超过回复时限", "请先查看最新聊天");
                    if (revision != null) warnings[q.QueueSeq] = revision;
                }
            }
            var records = ledger.AllRecords;
            var sent = records.Where(r => r.Status == "SettledVerifiedOnScreen").DistinctBy(r => r.TargetBuyerAnchorId).ToArray();
            var uncertain = records.Where(r => r.Status is "SendUncertain" or "SentAwaitingBubbleVerify").ToArray();
            var elapsed = sent.Where(r => r.SettledAt.HasValue && arrivals.ContainsKey(r.TicketId))
                .Select(r => (r.SettledAt!.Value - arrivals[r.TicketId]).TotalSeconds).Where(v => v >= 0).ToArray();
            var other = answered.Union(records.Where(r => r.Status == "AlreadyAnsweredOnScreen").Select(r => r.TargetBuyerAnchorId))
                .Except(sent.Concat(uncertain).Select(r => r.TargetBuyerAnchorId));
            var json = JsonSerializer.Serialize(new {
                Verified = sent.Length, Uncertain = uncertain.Length, Other = other.Count(), Failed = failures.Count,
                RobotReview = robotIssues.Count, Pending = active.Count, Urgent = warnings.Count,
                Callbacks = callbacks.AllEntries.Count(e => e.ResolvedAt == null),
                AverageSeconds = elapsed.Length > 0 ? Math.Round(elapsed.Average(), 1) : (double?)null, Samples = elapsed.Length
            });
            if (json == previous) return;
            string path = Path.Combine(runDir, "service-summary.json");
            File.WriteAllText(path + ".tmp", json);
            File.Move(path + ".tmp", path, true);
            previous = json;
        }
        catch (Exception ex) { Console.WriteLine($"  [ServiceStats] error={ex.GetType().Name}"); }
    }
}
