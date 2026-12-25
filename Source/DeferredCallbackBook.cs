using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace PddP014Capture;

internal sealed record DeferredCallbackEntry(
    string CallbackId,
    long CallbackSeq,
    string TicketId,
    CustomerIdentityToken CustomerToken,
    CustomerTailAnchor ParkedBuyerAnchor,
    string BuyerQuestionSummary,
    string ParkReason,                  // e.g. "slow_reasoning_exceeded_sla" | "awaiting_merchant_confirmation" | "async_tool_lookup"
    string Status,                      // "WaitingBackground" | "ReadyToReply" | "VerifiedForSend" | "CompletedReplied" | "AbortedBuyerSentNewMessage" | "CancelledAlreadyAnswered"
    string? PreparedReplyDraft,
    string? ResolutionNote,
    DateTimeOffset ParkedAt,
    DateTimeOffset? ReadyAt,
    DateTimeOffset? ResolvedAt,
    int SwitchBackAttempts = 0,
    IReadOnlyList<string>? VerifiedWorkbenchFacts = null,
    bool RequiresMerchantConfirmation = false,
    int PasteRetries = 0);

internal sealed record CallbackReturnVerification(
    bool CanProceedToSend,
    string Outcome,                     // "verified_anchor_unchanged" | "aborted_buyer_sent_new_message" | "cancelled_already_answered_by_human_or_robot" | "callback_not_found"
    DeferredCallbackEntry? UpdatedEntry);

/// <summary>
/// Stage 3 Slow-Ticket Deferred Callback Ledger ("待回访慢单账本 pending-callbacks.json"):
/// Solves the single-window serial bottleneck when one customer's issue takes a long time (deep reasoning or
/// waiting for merchant confirmation):
///  1. Parks (CustomerIdentityToken + LastBuyerAnchor + QuestionSummary) atomically to pending-callbacks.json
///     so SessionDispatcher can immediately release the PDD window to serve #2, #3 countdown customers.
///  2. Reloads unfinished entries ("WaitingBackground" / "ReadyToReply" / "VerifiedForSend") on startup so
///     owed replies are NEVER forgotten across restarts.
///  3. Once background work finishes (MarkReadyToReply), promotes entry to "ReadyToReply" so SessionDispatcher
///     preemptively switches back at highest priority after its current atomic UI action.
///  4. Upon switching back, strictly compares the fresh WGC frame's LastBuyerAnchor against ParkedBuyerAnchor:
///     - If unchanged & tail is still buyer -> VerifiedForSend!
///     - If buyer sent new follow-up messages during the wait -> AbortedBuyerSentNewMessage (prevents stale answer!).
///     - If human/robot already replied during the wait -> CancelledAlreadyAnswered (prevents double reply!).
/// </summary>
internal sealed class DeferredCallbackBook
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string? _persistPath;
    private readonly List<DeferredCallbackEntry> _entries = [];
    private long _nextSeq;

    public DeferredCallbackBook(string? persistFilePath = null)
    {
        _persistPath = string.IsNullOrWhiteSpace(persistFilePath) ? null : Path.GetFullPath(persistFilePath);
        LoadExistingIfPresent();
    }

    public IReadOnlyList<DeferredCallbackEntry> AllEntries { get { lock (this) return _entries.ToArray(); } }

    public static bool RetryableBeforePaste(string? reason) => reason is
        // No input was sent. The bounded callback must verify the pending
        // turn again, discarding it on new buyer input or an intervening reply.
        "pre_paste_turn_changed_no_send" or
        "yielded_to_human_before_paste" or "paste_desktop_locked_or_human_active" or
        "paste_activation_interrupted_by_human" or "paste_foreground_unlock_unavailable" or
        "paste_foreground_unavailable_after_bounded_recovery" or "paste_interrupted_before_focus" or
        "paste_editor_focus_failed" or "paste_editor_focus_not_verified" or
        "paste_focus_lost" or "paste_input_changed" or "paste_modifier_held" or "paste_clipboard_changed" or
        "clipboard_busy" or "clipboard_unstable_or_busy" or "clipboard_unicode_mismatch" or
        "paste_focus_input_or_clipboard_changed" or "draft_fill_final_guard_rejected" or "editor_caret_unresolved" or "paste_final_guard_rejected";

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)]
    public bool SchedulePasteRetry(string callbackId, string draft, IReadOnlyList<string>? facts,
        bool confirmation, DateTimeOffset now)
    {
        int idx = _entries.FindIndex(e => e.CallbackId == callbackId);
        if (idx < 0) return false;
        var entry = _entries[idx];
        if (entry.Status is not ("WaitingBackground" or "VerifiedForSend") || entry.PasteRetries >= 3)
            return false;
        _entries[idx] = entry with {
            Status = confirmation ? "ReadyForConfirmationDraft" : "ReadyToReply",
            PreparedReplyDraft = draft, RequiresMerchantConfirmation = confirmation,
            VerifiedWorkbenchFacts = facts ?? entry.VerifiedWorkbenchFacts,
            // First retry on the next eligible scan. Step still enforces the full human idle interval.
            ReadyAt = now.AddSeconds(entry.PasteRetries == 0 ? 1 : 6 << entry.PasteRetries),
            PasteRetries = entry.PasteRetries + 1,
            SwitchBackAttempts = 0, ResolutionNote = "deferred_before_paste"
        };
        SaveAtomic();
        return true;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)]
    public void RequireHandoff(string callbackId, string reason)
    {
        int idx = _entries.FindIndex(e => e.CallbackId == callbackId && e.Status == "WaitingBackground");
        if (idx < 0) return;
        _entries[idx] = _entries[idx] with { Status = "ReadyForHandoff", ResolutionNote = reason };
        SaveAtomic();
    }

    /// <summary>
    /// ReadyToReply entries ordered strictly FIFO by ReadyAt -> CallbackSeq (highest-priority preemptive callbacks).
    /// </summary>
    public IReadOnlyList<DeferredCallbackEntry> ReadyToReplyQueue => Due(DateTimeOffset.Now);
    public IReadOnlyList<DeferredCallbackEntry> Due(DateTimeOffset now) =>
        AllEntries
            .Where(e => e.PasteRetries == 0 || e.ReadyAt <= now)
            .Where(e => e.Status is "ReadyToReply" or "ReadyForConfirmationDraft")
            .OrderBy(e => e.ReadyAt ?? e.ParkedAt)
            .ThenBy(e => e.CallbackSeq)
            .ToArray();

    public IReadOnlyList<DeferredCallbackEntry> WaitingBackgroundEntries =>
        AllEntries
            .Where(e => e.Status == "WaitingBackground")
            .OrderBy(e => e.CallbackSeq)
            .ToArray();

    /// <summary>
    /// Returns true if this customer is currently parked in WaitingBackground on the EXACT SAME buyer tail anchor
    /// (meaning SessionDispatcher should skip them in InboundQueue and serve the next customer, UNLESS the buyer
    /// sent a brand-new follow-up message changing LastBuyerAnchor!).
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)]
    public bool IsWaitingOnSameAnchor(string? visualCustomerKey, string? currentAnchorId = null)
    {
        if (string.IsNullOrWhiteSpace(visualCustomerKey))
            return false;

        return AllEntries.Any(e =>
            e.Status is "WaitingBackground" or "ReadyToReply" or "ReadyForConfirmationDraft" or "ReadyForHandoff" &&
            e.CustomerToken.VisualCustomerKey == visualCustomerKey &&
            (string.IsNullOrWhiteSpace(currentAnchorId) || e.ParkedBuyerAnchor.AnchorId == currentAnchorId));
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)]
    public DeferredCallbackEntry ParkSlowTicket(
        string ticketId,
        CustomerIdentityToken customerToken,
        CustomerTailAnchor lastBuyerAnchor,
        string buyerQuestionSummary,
        string parkReason,
        DateTimeOffset parkedAt)
    {
        // Deduplicate if already parked on the exact same customer + anchor
        int existingIdx = _entries.FindIndex(e =>
            e.Status is "WaitingBackground" or "ReadyToReply" or "ReadyForConfirmationDraft" &&
            string.Equals(e.CustomerToken.VisualCustomerKey, customerToken.VisualCustomerKey, StringComparison.Ordinal) &&
            string.Equals(e.ParkedBuyerAnchor.AnchorId, lastBuyerAnchor.AnchorId, StringComparison.Ordinal));
        if (existingIdx >= 0)
            return _entries[existingIdx];

        // Supersede any older WaitingBackground entry for this same customer if anchor moved
        for (int i = 0; i < _entries.Count; i++)
        {
            if (_entries[i].Status == "WaitingBackground" &&
                string.Equals(_entries[i].CustomerToken.VisualCustomerKey, customerToken.VisualCustomerKey, StringComparison.Ordinal))
            {
                _entries[i] = _entries[i] with
                {
                    Status = "AbortedBuyerSentNewMessage",
                    ResolutionNote = "superseded_by_newer_parked_ticket",
                    ResolvedAt = parkedAt
                };
            }
        }

        long seq = ++_nextSeq;
        string cbId = $"cb-{seq:D4}-{lastBuyerAnchor.AnchorId[..Math.Min(10, lastBuyerAnchor.AnchorId.Length)]}";
        var entry = new DeferredCallbackEntry(
            cbId,
            seq,
            ticketId,
            customerToken,
            lastBuyerAnchor,
            buyerQuestionSummary,
            parkReason,
            "WaitingBackground",
            PreparedReplyDraft: null,
            ResolutionNote: null,
            parkedAt,
            ReadyAt: null,
            ResolvedAt: null,
            SwitchBackAttempts: 0);

        _entries.Add(entry);
        SaveAtomic();
        return entry;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)]
    public DeferredCallbackEntry? MarkReadyToReply(
        string callbackId,
        string preparedReplyDraft,
        DateTimeOffset readyAt,
        IReadOnlyList<string>? verifiedFacts = null)
    {
        int idx = _entries.FindIndex(e => string.Equals(e.CallbackId, callbackId, StringComparison.Ordinal));
        if (idx < 0)
            return null;

        var cur = _entries[idx];
        if (cur.Status is not ("WaitingBackground" or "ReadyToReply"))
            return cur;

        var updated = cur with
        {
            Status = "ReadyToReply",
            PreparedReplyDraft = preparedReplyDraft,
            ReadyAt = readyAt,
            VerifiedWorkbenchFacts = verifiedFacts ?? cur.VerifiedWorkbenchFacts
        };
        _entries[idx] = updated;
        SaveAtomic();
        return updated;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)]
    public void MarkReadyForConfirmation(string callbackId, string draft, DateTimeOffset at)
    {
        int idx = _entries.FindIndex(e => e.CallbackId == callbackId);
        if (idx < 0 || _entries[idx].Status is not ("WaitingBackground" or "ReadyForConfirmationDraft" or "VerifiedForSend")) return;
        _entries[idx] = _entries[idx] with { Status = "ReadyForConfirmationDraft", PreparedReplyDraft = draft,
            RequiresMerchantConfirmation = true, ReadyAt = at };
        SaveAtomic();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)]
    public DeferredCallbackEntry? RecordSwitchBackAttempt(string callbackId)
    {
        int idx = _entries.FindIndex(e => string.Equals(e.CallbackId, callbackId, StringComparison.Ordinal));
        if (idx < 0) return null;
        var updated = _entries[idx] with { SwitchBackAttempts = _entries[idx].SwitchBackAttempts + 1 };
        _entries[idx] = updated;
        SaveAtomic();
        return updated;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)]
    public DeferredCallbackEntry? ResolveAlreadyAnswered(string callbackId, DateTimeOffset now)
    {
        int idx = _entries.FindIndex(e => e.CallbackId == callbackId);
        if (idx < 0) return null;
        if (_entries[idx].ResolvedAt is not null) return _entries[idx];
        var cancelled = _entries[idx] with
        {
            Status = "CancelledAlreadyAnswered",
            ResolutionNote = "human_or_robot_already_replied_during_wait",
            ResolvedAt = now
        };
        _entries[idx] = cancelled;
        SaveAtomic();
        return cancelled;
    }

    /// <summary>
    /// Verifies on a fresh WGC frame after switching back that:
    ///  1. Human merchant / robot did NOT already answer while parked, AND
    ///  2. Buyer did NOT send newer follow-up messages altering LastBuyerAnchor.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)]
    public CallbackReturnVerification VerifyUponReturn(
        string callbackId,
        CustomerTailAnchor? freshTailAnchor,
        bool? freshChatTailIsBuyer,
        DateTimeOffset verifiedAt)
    {
        int idx = _entries.FindIndex(e => string.Equals(e.CallbackId, callbackId, StringComparison.Ordinal));
        if (idx < 0)
            return new(false, "callback_not_found", null);

        var cur = _entries[idx];

        // Case 1: Human customer service or robot already replied at the tail of the chat!
        if (freshChatTailIsBuyer == false)
        {
            var cancelled = ResolveAlreadyAnswered(callbackId, verifiedAt);
            return new(false, "cancelled_already_answered_by_human_or_robot", cancelled);
        }

        // Case 2: Buyer sent a newer message while waiting (AnchorId changed or missing) -> abort stale draft!
        if (freshChatTailIsBuyer != true || freshTailAnchor is null ||
            !string.Equals(freshTailAnchor.AnchorId, cur.ParkedBuyerAnchor.AnchorId, StringComparison.Ordinal))
        {
            var aborted = cur with
            {
                Status = "AbortedBuyerSentNewMessage",
                ResolutionNote = $"stale_anchor_mismatch:parked={cur.ParkedBuyerAnchor.AnchorId},fresh={freshTailAnchor?.AnchorId ?? "null"}",
                ResolvedAt = verifiedAt
            };
            _entries[idx] = aborted;
            SaveAtomic();
            return new(false, "aborted_buyer_sent_new_message", aborted);
        }

        // Case 3: Exact anchor match & buyer is still waiting at tail -> safe to proceed to Stage 6 Outbound Gate!
        var verified = cur with
        {
            Status = "VerifiedForSend",
            ResolutionNote = "tail_anchor_exact_match"
        };
        _entries[idx] = verified;
        SaveAtomic();
        return new(true, "verified_anchor_unchanged", verified);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)]
    public DeferredCallbackEntry? MarkCompletedReplied(string callbackId, DateTimeOffset completedAt, string? note = null)
    {
        int idx = _entries.FindIndex(e => string.Equals(e.CallbackId, callbackId, StringComparison.Ordinal));
        if (idx < 0) return null;
        var updated = _entries[idx] with
        {
            Status = "CompletedReplied",
            ResolutionNote = note ?? "reply_verified_on_screen",
            ResolvedAt = completedAt
        };
        _entries[idx] = updated;
        SaveAtomic();
        return updated;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)]
    public void DiscardUnmatchedDraft(string callbackId, DateTimeOffset at)
    {
        int i = _entries.FindIndex(e => e.CallbackId == callbackId && e.Status == "ReadyToReply");
        if (i < 0) return;
        _entries[i] = _entries[i] with { Status = "AbortedOrHandedOff", ResolutionNote = "identity_changed_discard_draft",
            PreparedReplyDraft = null, VerifiedWorkbenchFacts = null, ResolvedAt = at };
        SaveAtomic();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)]
    public void ResolveWithoutReply(string callbackId, string reason, DateTimeOffset at)
    {
        int idx = _entries.FindIndex(e => e.CallbackId == callbackId);
        if (idx < 0) return;
        _entries[idx] = _entries[idx] with { Status = "AbortedOrHandedOff", ResolutionNote = reason, ResolvedAt = at };
        SaveAtomic();
    }

    private void LoadExistingIfPresent()
    {
        if (_persistPath is null || !File.Exists(_persistPath))
            return;

        try
        {
            var raw = File.ReadAllText(_persistPath, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize<List<DeferredCallbackEntry>>(raw, Json);
            if (loaded is { Count: > 0 })
            {
                _entries.AddRange(loaded);
                _nextSeq = loaded.Max(e => e.CallbackSeq);
            }
        }
        catch
        {
            // Corrupted file never crashes startup; new writes will replace via atomic temp rename
        }
    }

    private void SaveAtomic()
    {
        if (_persistPath is null)
            return;

        var dir = Path.GetDirectoryName(_persistPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tmpPath = _persistPath + ".tmp";
        var json = JsonSerializer.Serialize(_entries, Json);
        File.WriteAllText(tmpPath, json, Encoding.UTF8);
        File.Move(tmpPath, _persistPath, overwrite: true);
    }
}
