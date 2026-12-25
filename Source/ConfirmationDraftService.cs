using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using System.Windows.Forms;

namespace PddP014Capture;

internal sealed record DraftInputCheck(bool HumanBusy, bool CustomerMatches, bool AnchorMatches, bool InputEmpty)
{
    public bool AlreadyAnswered { get; init; }
    public bool NewBuyerTurn { get; init; }
    public bool CaretUnresolved { get; init; }
}
internal sealed record DraftFillResult(string Outcome, string? Detail = null);
internal interface IConfirmationDraftPort
{
    DraftInputCheck Inspect(CustomerIdentityToken customer, string anchor);
    (bool Touched, bool Verified, string Detail) FillWithoutSending(CustomerIdentityToken customer, string anchor, string text);
}

// This port deliberately exposes no send operation. Even unconfirmed/partial writes are never retried blindly.
internal sealed class ConfirmationDraftService(
    IConfirmationDraftPort port, OrderedReplyLedger ledger, InboundQueueTracker queue, Action<string> notify)
{
    public DraftFillResult Process(string ticketId, CustomerIdentityToken customer, string anchor, string draft)
    {
        if (ledger.IsAnchorAlreadyHandled(customer.VisualCustomerKey, anchor))
        {
            queue.FinishEntry(null, customer, anchor, false, 0, DateTimeOffset.Now);
            return new("draft_fill_already_handled");
        }
        string text = NormalizeDraft(draft);
        if (string.IsNullOrWhiteSpace(text) || text.Length > 320 || ReplyLanguagePolicy.HasForbiddenCotton(text))
            return Park("draft_fill_invalid_text");
        var check = port.Inspect(customer, anchor);
        if (check.HumanBusy) return new("yielded_to_human", "draft_fill_deferred");
        if (check.AlreadyAnswered)
        {
            queue.FinishEntry(null, customer, anchor, true, 0, DateTimeOffset.Now);
            return new("draft_cancelled_already_answered");
        }
        if (check.CustomerMatches && !check.AnchorMatches && check.NewBuyerTurn)
            return new("draft_superseded_by_buyer");
        if (!check.CustomerMatches || !check.AnchorMatches) return Park("draft_fill_session_or_anchor_changed");
        if (check.CaretUnresolved) return new("deferred_before_paste", "editor_caret_unresolved");
        if (!check.InputEmpty) return Park("draft_fill_skipped_input_not_empty");

        var record = ledger.RecordDraftPlacement(ticketId, customer, anchor, text, "DraftFillInProgress", "before_first_input_write");
        (bool Touched, bool Verified, string Detail) fill;
        try { fill = port.FillWithoutSending(customer, anchor, text); }
        catch (Exception ex) { fill = (true, false, "input_write_exception:" + ex.GetType().Name); }
        if (!fill.Touched && !fill.Verified && DeferredCallbackBook.RetryableBeforePaste(fill.Detail))
        {
            ledger.UpdateDraftPlacement(record.ReplySeq, "DeferredBeforePaste", fill.Detail);
            return new("deferred_before_paste", fill.Detail);
        }
        string status = fill.Verified ? "DraftFilledAwaitingHuman" : "DraftFillUnconfirmed";
        ledger.UpdateDraftPlacement(record.ReplySeq, status, fill.Detail);
        queue.MarkDraftAwaitingHuman(customer, anchor, fill.Verified);
        if (!fill.Verified) return new(fill.Touched ? "draft_fill_unconfirmed_manual_review" : "draft_fill_aborted", fill.Detail);
        string message = $"【{customer.StoreName}】买家 {customer.RawNickname} 有待确认草稿已填入输入框";
        try { notify(message); }
        catch (Exception ex) { return new("draft_filled_awaiting_human", "notification_failed:" + ex.Message); }
        return new("draft_filled_awaiting_human", fill.Detail);

        DraftFillResult Park(string reason)
        {
            ledger.LockHandoffAnchor(ticketId, customer, anchor, reason, DateTimeOffset.Now);
            queue.FinishEntry(null, customer, anchor, false, 0, DateTimeOffset.Now);
            return new(reason);
        }
    }

    internal static string NormalizeDraft(string? text) => UnicodeClipboardPaste.CleanText(text);
}

internal sealed class LiveConfirmationDraftPort(WorkbenchNavigator nav, IWorkbenchDispatchPort dispatch) : IConfirmationDraftPort
{
    public DraftInputCheck Inspect(CustomerIdentityToken customer, string anchor)
    {
        if (dispatch.CheckHumanForegroundActivity(4).IsHumanOperating) return new(true, false, false, false);
        var obs = SessionDispatcher.ReadLatestFor(dispatch, customer, "draft-fill-check");
        if (dispatch.CheckHumanForegroundActivity(4).IsHumanOperating) return new(true, false, false, false);
        var cells = Convert.FromHexString(customer.AvatarCells48Hex);
        bool matched = SessionDispatcher.MatchesOpenHeader(obs.ScreenState.CustomerIdentity, customer, cells).Matched;
        bool sameAnchor = obs.Continuity.ActiveChatTailIsBuyer == true && obs.Continuity.LastBuyerAnchor?.AnchorId == anchor;
        bool answered = matched && obs.Continuity.ActiveChatTailIsBuyer == false;
        bool empty = matched && sameAnchor && nav.IsDraftEditorEmpty();
        if (!matched || !sameAnchor || !empty)
            Console.WriteLine($"  [DraftCheck] identity={matched} anchor={sameAnchor} answered={answered} editorEmpty={(matched && sameAnchor ? empty : (bool?)null)}");
        return new(false, matched, sameAnchor, empty)
        {
            AlreadyAnswered = answered,
            NewBuyerTurn = matched && !sameAnchor && obs.Continuity.ActiveChatTailIsBuyer == true &&
                obs.Continuity.LastBuyerAnchor?.VisualCustomerKey == customer.VisualCustomerKey,
            CaretUnresolved = matched && sameAnchor && !empty && nav.EditorBlockReason == "editor_caret_unresolved"
        };
    }

    public (bool Touched, bool Verified, string Detail) FillWithoutSending(CustomerIdentityToken customer, string anchor, string text) =>
        nav.SilentFillDraftWithoutSending(customer, text,
            () => { var c = Inspect(customer, anchor); return !c.HumanBusy && c.CustomerMatches && c.AnchorMatches && c.InputEmpty; },
            () => dispatch.CheckHumanForegroundActivity(4).IsHumanOperating);
}

internal static class DraftDesktopNotification
{
    public static void Show(string projectRoot, string message)
    {
        string normalized = Path.GetFullPath(projectRoot).TrimEnd('\\').ToLowerInvariant();
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..24];
        if (Mutex.TryOpenExisting($"Local\\P014Tray_{hash}_Instance", out var mutex))
        {
            mutex.Dispose();
            string dir = Path.Combine(projectRoot, "LiveRuns", "tray-notifications");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, $"{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}.json");
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(new { message, createdAt = DateTimeOffset.UtcNow }), Encoding.UTF8);
            File.Move(path + ".tmp", path);
            return;
        }
        var thread = new Thread(() =>
        {
            try
            {
            using var icon = new NotifyIcon { Icon = System.Drawing.SystemIcons.Information, Visible = true, Text = "AI客服: 待确认草稿" };
            using var context = new ApplicationContext();
            using var timer = new System.Windows.Forms.Timer { Interval = 10000 };
            timer.Tick += (_, _) => context.ExitThread();
            icon.ShowBalloonTip(10000, "AI客服: 待确认草稿", message, ToolTipIcon.Info);
            timer.Start(); Application.Run(context); icon.Visible = false;
            }
            catch (Exception ex) { Console.WriteLine("[MerchantConfirm] notification_failed:" + ex.GetType().Name); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }
}

internal static class ReplyLanguagePolicy
{
    internal static string TrimBoilerplate(string draft)
    {
        // Only remove standalone stock phrases. Do not shorten factual clauses,
        // instructions, amounts or questions about an unresolved order.
        string text = System.Text.RegularExpressions.Regex.Replace(draft.Trim(),
            @"^(?:亲亲|亲|尊敬的顾客|亲爱的顾客|亲爱的买家)[，,！!～~]\s*", "");
        text = System.Text.RegularExpressions.Regex.Replace(text,
            @"(?<=[。！？!～~])\s*(?:祝您购物愉快|祝您生活愉快|感谢您的支持与理解|欢迎继续选购|还有什么可以帮您的吗|有任何问题随时联系我们)[。！？?!～~]*$", "");
        return text.Any(char.IsLetterOrDigit) ? text : draft;
    }

    public static bool HasForbiddenCotton(string text)
    {
        string compact = new(text.Normalize(NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c)).ToArray());
        return compact.Contains("纯棉", StringComparison.Ordinal) || compact.Contains("100%棉", StringComparison.Ordinal);
    }
}
