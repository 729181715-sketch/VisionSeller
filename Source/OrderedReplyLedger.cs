using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace PddP014Capture;

internal sealed record OrderedReplyRecord(
    long ReplySeq,
    string LedgerEntryId,
    string TicketId,
    string? CallbackId,
    CustomerIdentityToken CustomerToken,
    string TargetBuyerAnchorId,
    string ApprovedReplyText,
    string Status,                      // "DraftOnlyRecorded" | "ApprovedPendingSend" | "SentAwaitingBubbleVerify" | "SettledVerifiedOnScreen" | "ParkedHandoffLocked" | "BlockedOrAborted"
    string? VerificationScreenshotPng,
    string? ObservedOnScreenBubbleText,
    string? Note,
    DateTimeOffset CreatedAt,
    DateTimeOffset? SentAt,
    DateTimeOffset? SettledAt);

/// <summary>
/// Stage 6 Ordered Reply & Settlement Ledger ("有序回复与上屏销账账本 ordered-reply-ledger.json"):
///  1. Assigns strictly monotonic ReplySeq strongly bound to (VisualCustomerKey + TargetBuyerAnchorId).
///  2. Enforces strict idempotency across frames and process restarts: once a (VisualCustomerKey, TargetBuyerAnchorId)
///     is settled ("SettledVerifiedOnScreen", "DraftOnlyRecorded", or "ParkedHandoffLocked"), it can NEVER be
///     re-sent or re-queued in an infinite loop!
///  3. Separates "Sent" from "Settled": an outbound send is only marked "SettledVerifiedOnScreen" AFTER a fresh WGC
///     frame visually confirms the right-side blue `service` bubble appeared on screen!
/// </summary>
internal sealed class OrderedReplyLedger
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string? _persistPath;
    private readonly List<OrderedReplyRecord> _records = [];
    private long _nextReplySeq;

    public OrderedReplyLedger(string? persistFilePath = null)
    {
        _persistPath = string.IsNullOrWhiteSpace(persistFilePath) ? null : Path.GetFullPath(persistFilePath);
        LoadIfPresent();
    }

    public IReadOnlyList<OrderedReplyRecord> AllRecords => _records.ToArray();

    public bool IsAnchorAlreadyHandled(string? visualCustomerKey, string? buyerAnchorId)
    {
        if (string.IsNullOrWhiteSpace(visualCustomerKey) || string.IsNullOrWhiteSpace(buyerAnchorId))
            return false;

        return _records.Any(r =>
            r.Status is "ApprovedPendingSend" or "SendUncertain" or "SettledVerifiedOnScreen" or "DraftOnlyRecorded" or "ParkedHandoffLocked" or "SentAwaitingBubbleVerify" or "AlreadyAnsweredOnScreen" or "DraftSavedForReview" or "DraftFillInProgress" or "DraftFilledAwaitingHuman" or "DraftFillUnconfirmed" &&
            string.Equals(r.CustomerToken.VisualCustomerKey, visualCustomerKey, StringComparison.Ordinal) &&
            string.Equals(r.TargetBuyerAnchorId, buyerAnchorId, StringComparison.Ordinal));
    }

    public OrderedReplyRecord RecordDraftPlacement(string ticketId, CustomerIdentityToken customer, string anchor,
        string draft, string status, string note)
    {
        var rec = new OrderedReplyRecord(++_nextReplySeq, $"fill-{_nextReplySeq:D5}", ticketId, null,
            customer, anchor, draft, status, null, null, note, DateTimeOffset.Now, null, null);
        _records.Add(rec); SaveAtomic(); return rec;
    }

    public void UpdateDraftPlacement(long seq, string status, string note)
    {
        int i = _records.FindIndex(r => r.ReplySeq == seq);
        if (i < 0) return;
        _records[i] = _records[i] with { Status = status, Note = note, SettledAt = DateTimeOffset.Now };
        SaveAtomic();
    }

    public OrderedReplyRecord RecordAlreadyAnswered(InboundAdmittedTicket ticket, string? screenshot, DateTimeOffset now)
    {
        var rec = LockHandoffAnchor(ticket.TicketId, ticket.CustomerToken, ticket.LastBuyerAnchor.AnchorId,
            "human_or_platform_robot_already_answered", now);
        var updated = rec with { Status = "AlreadyAnsweredOnScreen", VerificationScreenshotPng = screenshot };
        _records[_records.IndexOf(rec)] = updated;
        SaveAtomic();
        return updated;
    }

    public OrderedReplyRecord BeginApprovedReply(
        string ticketId,
        string? callbackId,
        CustomerIdentityToken customerToken,
        string targetBuyerAnchorId,
        string approvedReplyText,
        bool draftOnlyMode,
        DateTimeOffset now)
    {
        var existing = _records.FirstOrDefault(r =>
            r.Status is "SettledVerifiedOnScreen" or "DraftOnlyRecorded" or "ApprovedPendingSend" &&
            string.Equals(r.CustomerToken.VisualCustomerKey, customerToken.VisualCustomerKey, StringComparison.Ordinal) &&
            string.Equals(r.TargetBuyerAnchorId, targetBuyerAnchorId, StringComparison.Ordinal));
        if (existing is not null)
            return existing;

        long seq = ++_nextReplySeq;
        string id = $"rpl-{seq:D5}-{targetBuyerAnchorId[..Math.Min(10, targetBuyerAnchorId.Length)]}";
        var rec = new OrderedReplyRecord(
            seq,
            id,
            ticketId,
            callbackId,
            customerToken,
            targetBuyerAnchorId,
            approvedReplyText,
            draftOnlyMode ? "DraftOnlyRecorded" : "ApprovedPendingSend",
            VerificationScreenshotPng: null,
            ObservedOnScreenBubbleText: null,
            Note: draftOnlyMode ? "outbound_whitelist_passed_draft_only_mode" : null,
            CreatedAt: now,
            SentAt: null,
            SettledAt: draftOnlyMode ? now : null);

        _records.Add(rec);
        SaveAtomic();
        return rec;
    }

    public OrderedReplyRecord? MarkSentAwaitingVerify(long replySeq, DateTimeOffset sentAt)
    {
        int idx = _records.FindIndex(r => r.ReplySeq == replySeq);
        if (idx < 0) return null;
        var updated = _records[idx] with
        {
            Status = "SentAwaitingBubbleVerify",
            SentAt = sentAt
        };
        _records[idx] = updated;
        SaveAtomic();
        return updated;
    }

    public OrderedReplyRecord? MarkSettledOnScreen(
        long replySeq,
        string verificationPng,
        string observedBubbleText,
        DateTimeOffset settledAt)
    {
        int idx = _records.FindIndex(r => r.ReplySeq == replySeq);
        if (idx < 0) return null;
        var updated = _records[idx] with
        {
            Status = "SettledVerifiedOnScreen",
            VerificationScreenshotPng = verificationPng,
            ObservedOnScreenBubbleText = observedBubbleText,
            Note = "blue_service_bubble_verified_on_wgc_frame",
            SettledAt = settledAt
        };
        _records[idx] = updated;
        SaveAtomic();
        return updated;
    }

    public OrderedReplyRecord LockHandoffAnchor(
        string ticketId,
        CustomerIdentityToken customerToken,
        string targetBuyerAnchorId,
        string handoffReason,
        DateTimeOffset now)
    {
        var existing = _records.FirstOrDefault(r =>
            r.Status == "ParkedHandoffLocked" &&
            string.Equals(r.CustomerToken.VisualCustomerKey, customerToken.VisualCustomerKey, StringComparison.Ordinal) &&
            string.Equals(r.TargetBuyerAnchorId, targetBuyerAnchorId, StringComparison.Ordinal));
        if (existing is not null)
            return existing;

        long seq = ++_nextReplySeq;
        string id = $"hnd-{seq:D5}-{targetBuyerAnchorId[..Math.Min(10, targetBuyerAnchorId.Length)]}";
        var rec = new OrderedReplyRecord(
            seq,
            id,
            ticketId,
            CallbackId: null,
            customerToken,
            targetBuyerAnchorId,
            ApprovedReplyText: "",
            Status: "ParkedHandoffLocked",
            VerificationScreenshotPng: null,
            ObservedOnScreenBubbleText: null,
            Note: handoffReason,
            CreatedAt: now,
            SentAt: null,
            SettledAt: now);

        _records.Add(rec);
        SaveAtomic();
        return rec;
    }

    public OrderedReplyRecord RecordBlockedAttempt(
        string ticketId,
        CustomerIdentityToken customerToken,
        string targetBuyerAnchorId,
        string rawDraft,
        string blockReason,
        DateTimeOffset now)
    {
        long seq = ++_nextReplySeq;
        string id = $"blk-{seq:D5}-{targetBuyerAnchorId[..Math.Min(10, targetBuyerAnchorId.Length)]}";
        var rec = new OrderedReplyRecord(
            seq,
            id,
            ticketId,
            CallbackId: null,
            customerToken,
            targetBuyerAnchorId,
            ApprovedReplyText: rawDraft,
            Status: "BlockedOrAborted",
            VerificationScreenshotPng: null,
            ObservedOnScreenBubbleText: null,
            Note: blockReason,
            CreatedAt: now,
            SentAt: null,
            SettledAt: now);

        _records.Add(rec);
        SaveAtomic();
        return rec;
    }

    private void LoadIfPresent()
    {
        if (_persistPath is null || !File.Exists(_persistPath))
            return;
        try
        {
            var raw = File.ReadAllText(_persistPath, Encoding.UTF8);
            var list = JsonSerializer.Deserialize<List<OrderedReplyRecord>>(raw, Json);
            if (list is { Count: > 0 })
            {
                _records.AddRange(list);
                _nextReplySeq = list.Max(r => r.ReplySeq);
            }
        }
        catch { }
    }

    private void SaveAtomic()
    {
        if (_persistPath is null) return;
        var dir = Path.GetDirectoryName(_persistPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var tmp = _persistPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_records, Json), Encoding.UTF8);
        File.Move(tmp, _persistPath, overwrite: true);
    }
}
