using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace PddP014Capture;

internal sealed record DispatchFrameObservation(
    long FrameSequence,
    DateTimeOffset CapturedAt,
    string ScreenshotPng,
    string ScreenshotSha256,
    WorkbenchScreenState ScreenState,
    ContinuityStepResult Continuity,
    InboundQueueStepResult QueueState,
    InboundGateDecision WhitelistDecision,
    DirectionClassificationResult? Directions = null);

internal interface IWorkbenchDispatchPort
{
    (bool IsHumanOperating, string? Reason) CheckHumanForegroundActivity(double cooldownSeconds);
    DispatchFrameObservation ObserveCurrentScreen(string tag);
    DispatchFrameObservation ScrollToNewestChat(int pass);
    InboundAdmittedTicket? RereadTurn(DispatchFrameObservation frame, InboundQueueEntry current) => null;
    (DispatchFrameObservation Observation, bool Verified) SwitchStoreTab(int tabIndex, string tag);
    (DispatchFrameObservation Observation, bool Verified) SwitchLeftTab(string targetTab, string tag);
    (DispatchFrameObservation Observation, bool ContentChanged) ScrollSidebar(int wheelNotches, string tag);
    bool TryClickSidebarLoadMore();
    (DispatchFrameObservation Observation, bool Verified) ClickSidebarRow(Rectangle rowBounds, string? priorCustomerKey, string tag, long? pendingSeq = null);
}

internal sealed record DispatchStepResult(
    string Action,                      // "idle_no_pending_work" | "yielded_to_human" | "callback_ready_for_outbound_send" | "callback_aborted_or_cancelled" | "inbound_session_opened_and_locked" | "switched_to_alerting_store_tab" | "relocation_failed"
    string? Detail,
    string ActiveStoreName,
    CustomerIdentityToken? LockedCustomer,
    InboundQueueEntry? ActiveQueueEntry,
    InboundAdmittedTicket? AdmittedTicket,
    DeferredCallbackEntry? CallbackEntry,
    CustomerTailAnchor? FreshTailAnchor,
    double? MatchedHeaderAvatarDistance,
    int SilentUiActionsPerformed);

/// <summary>
/// Stage 3 Single-Window Background Silent Serial Session Dispatcher ("SessionDispatcher"):
/// Bridges Stage 2 (InboundQueue + InboundWhitelistGate) and Stage 4/6 (Reasoning + Outbound Reply):
///  1. Human-First Yield: If PddWorkbench is in the foreground AND the human operator moved the mouse or typed
///     within the cooldown window, immediately yields control without posting any background messages.
///     (When PddWorkbench is in the background behind the user's browser/other apps, operates 100% silently!)
///  2. Keep the open Stage 6 session through planning, refresh and pre-paste retries.
///  3. Pick other pending rows or stores only between sessions.
/// </summary>
internal sealed class SessionDispatcher : IDisposable
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly IWorkbenchDispatchPort _port;
    private readonly InboundQueueTracker _queue;
    private readonly DeferredCallbackBook _callbacks;
    private readonly StreamWriter? _auditWriter;
    private readonly Dictionary<string, int> _storeNameToTabIndex = new(StringComparer.Ordinal);
    // Anti ping-pong: a store tab is only rescued when its red countdown is lit (NOT the permanent orange "加急" tag),
    // and never re-entered within this cooldown, so the user never sees tabs flipping back and forth.
    private readonly Dictionary<int, DateTimeOffset> _lastRescueSwitchAt = new();
    private const double RescueCooldownSeconds = 45.0;
    private readonly int _maxSearchScrollPages;
    private readonly double _humanCooldownSeconds;
    internal const int MaxSessionAttempts = 3;
    private readonly Dictionary<long, int> _sessionAttempts = new();
    internal const int MaxRelocationAttempts = 2;
    internal const int MaxRelocationUiActions = 6;
    private readonly Dictionary<long, int> _relocationFailures = new();
    private readonly Dictionary<long, DateTimeOffset> _retryAfter = new();
    private readonly HashSet<long> _needsReread = [];
    private readonly HashSet<long> _retriedToolDrift = [];
    private readonly Dictionary<long, string> _supersededTurns = new();
    private readonly Dictionary<string, DateTimeOffset> _storeHoldUntil = new(StringComparer.Ordinal);
    private readonly Dictionary<int, int> _lastAlertSignature = new();
    private readonly Dictionary<int, int> _emptyRescueVisits = new();
    private readonly Dictionary<int, DateTimeOffset> _emptyRescueUntil = new();
    private readonly Dictionary<string, DateTimeOffset> _nextSurface = new();
    private DateTimeOffset _switchQuietUntil;
    private int? _lastActiveTab;
    private DateTimeOffset _activeSince;
    private int _localVisits;
    private readonly Dictionary<int,DateTimeOffset> _lastVisited=new();
    internal static bool RotateDue(int visits,TimeSpan dwell,bool busy,bool deadline) =>
        !busy && !deadline && (visits>=3 || dwell>=TimeSpan.FromSeconds(40));
    private int? _lastUrgentTab;
    private readonly Func<DateTimeOffset> _now;
    private readonly bool _surveyStores;
    private readonly HashSet<int> _toInspect = [];
    private int _tabCount, _newCount;
    internal bool SurveyPending => _toInspect.Count > 0;

    private void UpdateStoreList(WorkbenchScreenState state)
    {
        int count = state.StoreTabs.Count;
        if (!_surveyStores || count == 0) return;
        if (count == _tabCount) { _newCount = 0; return; }
        // Ignore a one-frame tab count change during rendering.
        if (_tabCount > 0 && _newCount != count) { _newCount = count; return; }
        _tabCount = count;
        _lastVisited.Clear();
        _newCount = 0;
        _storeNameToTabIndex.Clear();
        _lastRescueSwitchAt.Clear();
        _lastAlertSignature.Clear();
        _emptyRescueUntil.Clear();
        _emptyRescueVisits.Clear();
        _nextSurface.Clear();
        _toInspect.Clear();
        foreach (var tab in state.StoreTabs) _toInspect.Add(tab.TabIndex);
        Console.WriteLine($"[Recovery] survey_stores={count}");
    }

    public void HoldStoreForHuman(string store) => _storeHoldUntil[store] = _now().AddSeconds(60);
    private bool StoreHeld(string store) => _storeHoldUntil.TryGetValue(store, out var until) && until > _now();

    internal static DispatchFrameObservation ReadLatestFor(IWorkbenchDispatchPort port,
        CustomerIdentityToken target, string tag)
    {
        var frame = port.ObserveCurrentScreen(tag);
        if (frame.Continuity.RejectionReason != "new_messages_below_viewport" ||
            frame.ScreenState.StoreName != target.StoreName ||
            frame.ScreenState.CustomerIdentity.VisualCustomerKey != target.VisualCustomerKey) return frame;
        // Only the original rejected frame is safe to return on loss of identity.
        return RecoverViewport(port, frame, MaxRelocationUiActions, 4).Frame ?? frame;
    }

    internal static (DispatchFrameObservation? Frame, int Actions, bool Yielded) RecoverViewport(
        IWorkbenchDispatchPort port, DispatchFrameObservation start, int budget, double cooldown)
    {
        string? key = start.ScreenState.CustomerIdentity.VisualCustomerKey;
        var frame = start;
        int actions = 0;
        while (true)
        {
            var id = frame.ScreenState.CustomerIdentity;
            if (key == null || id.Status != "resolved_visual_customer" || id.VisualCustomerKey != key ||
                id.StoreName != start.ScreenState.StoreName || frame.ScreenState.StoreName != id.StoreName ||
                (!CurrentChat.Turn(key) && (id.HighlightedRowCount != 1 || id.MatchedSidebarRow?.IsHighlighted != true)))
                return (null, actions, false);
            if (port.CheckHumanForegroundActivity(cooldown).IsHumanOperating) return (null, actions, true);
            if (frame.Continuity.RejectionReason != "new_messages_below_viewport")
                return (frame, actions, false);
            if (actions >= Math.Min(3, budget)) return (null, actions, false);
            frame = port.ScrollToNewestChat(++actions);
            Console.WriteLine($"  [ChatViewport] pass={actions} below={frame.Continuity.RejectionReason == "new_messages_below_viewport"}");
        }
    }

    // Invoked immediately before DeepSeek, after relocation and before any paid API call.
    public InboundAdmittedTicket? PrepareForReasoning(InboundAdmittedTicket ticket, OrderedReplyLedger ledger)
    {
        if (ledger.IsAnchorAlreadyHandled(ticket.CustomerToken.VisualCustomerKey, ticket.LastBuyerAnchor.AnchorId))
        {
            FinishTicket(ticket, ticket.LastBuyerAnchor.AnchorId, false);
            return null;
        }
        var fresh = ReadLatestFor(_port, ticket.CustomerToken, "dispatch-before-deepseek");
        if (!MatchesOpenHeader(fresh.ScreenState.CustomerIdentity, ticket.CustomerToken,
                TryDecodeCells48(ticket.CustomerToken.AvatarCells48Hex)).Matched)
        {
            if (ticket.InboundQueueSeq is long seq) _needsReread.Add(seq);
            return null;
        }
        if (fresh.Continuity.ActiveChatTailIsBuyer == false)
        {
            ledger.RecordAlreadyAnswered(ticket, fresh.ScreenshotPng, fresh.CapturedAt);
            FinishTicket(ticket, fresh.Continuity.LastBuyerAnchor?.AnchorId ?? ticket.LastBuyerAnchor.AnchorId, true);
            Console.WriteLine($"  [PreDeepSeek] cust={ticket.CustomerToken.RawNickname} skipped=already_answered_on_screen");
            return null;
        }
        // Do not reason from an old transcript, an unknown tail, or a newly blocked inbound frame.
        if (fresh.Continuity.ActiveChatTailIsBuyer != true ||
            fresh.Continuity.LastBuyerAnchor?.AnchorId != ticket.LastBuyerAnchor.AnchorId ||
            fresh.WhitelistDecision.Ticket is not { } admitted ||
            admitted.CustomerToken.VisualCustomerKey != ticket.CustomerToken.VisualCustomerKey ||
            admitted.LastBuyerAnchor.AnchorId != ticket.LastBuyerAnchor.AnchorId)
        {
            if (fresh.Continuity.ActiveChatTailIsBuyer == true &&
                fresh.Continuity.LastBuyerAnchor is { } latest && latest.AnchorId != ticket.LastBuyerAnchor.AnchorId)
                RequestFreshTurn(ticket.CustomerToken, ticket.LastBuyerAnchor.AnchorId, "before_planning");
            return null;
        }
        // Rebuild consecutive buyer messages together from this fresh frame;
        // never concatenate remembered text from another selection.
        if (CurrentChat.Turn(admitted.CustomerToken.VisualCustomerKey) &&
            fresh.Continuity.LastBuyerAnchor.UnansweredTrailingBuyerCount > 1 &&
            fresh.QueueState.ActivePendingQueue.FirstOrDefault(q => q.IsCurrentlyOpenInHeader &&
                q.Token.VisualCustomerKey == admitted.CustomerToken.VisualCustomerKey) is { } open &&
            fresh.Directions != null)
        {
            // A shorter ticket may hide a risk flag in an earlier bubble.
            var rebuilt = _port.RereadTurn(fresh, open);
            return rebuilt == null ? null : rebuilt with { Context=admitted.Context, HeavyHoodieVerifiedOnScreen=admitted.HeavyHoodieVerifiedOnScreen };
        }
        return admitted;
    }

    internal bool TryRecoverToolDrift(InboundAdmittedTicket ticket, string reason = "post_tool_customer_drift")
    {
        if (ticket.InboundQueueSeq is not long seq || ticket.RequiresImmediateHumanHandoff ||
            _sessionAttempts.GetValueOrDefault(seq) >= MaxSessionAttempts ||
            !_queue.ActiveQueue.Any(q => q.QueueSeq == seq &&
                q.Token.StoreName == ticket.CustomerToken.StoreName &&
                q.Token.VisualCustomerKey == ticket.CustomerToken.VisualCustomerKey) ||
            !_retriedToolDrift.Add(seq)) return false;
        _needsReread.Add(seq);
        _retryAfter[seq] = _now().AddSeconds(2);
        Console.WriteLine($"  [TurnRefresh] seq={seq} reason={reason} action=discard_and_reread_once");
        return true;
    }

    // Only carry the obsolete anchor ID forward, never the old text or draft.
    public bool RequestFreshTurn(CustomerIdentityToken customer, string obsolete, string reason)
    {
        var active = _queue.ResumeFollowup(customer, _now());
        if (active == null)
        {
            Console.WriteLine($"  [TurnRefresh] reason={reason} action=no_unique_active_queue");
            return false;
        }
        long seq = active.QueueSeq;
        _supersededTurns[seq] = obsolete;
        _retryAfter.Remove(seq);
        Console.WriteLine($"  [TurnRefresh] seq={seq} reason={reason} action=discard_and_reread");
        return true;
    }

    internal bool DeferIfHumanActive(InboundAdmittedTicket ticket, string draft, IReadOnlyList<string> facts)
    {
        if (!_port.CheckHumanForegroundActivity(_humanCooldownSeconds).IsHumanOperating) return false;
        var now = _now();
        var cb = _callbacks.ParkSlowTicket(ticket.TicketId, ticket.CustomerToken, ticket.LastBuyerAnchor,
            ticket.LastBuyerAnchor.RawText, "human_during_planning", now);
        if (!_callbacks.SchedulePasteRetry(cb.CallbackId, draft, facts, false, now))
            _callbacks.RequireHandoff(cb.CallbackId, "cannot_resume_after_human");
        Console.WriteLine($"  [TurnRefresh] seq={ticket.InboundQueueSeq} action=wait_for_idle");
        return true;
    }

    private InboundAdmittedTicket? RefreshTurn(DispatchFrameObservation frame, InboundQueueEntry entry, string obsolete)
    {
        var id = frame.ScreenState.CustomerIdentity;
        if (id.Status != "resolved_visual_customer" || id.StoreName != entry.Token.StoreName ||
            id.VisualCustomerKey != entry.Token.VisualCustomerKey || !entry.IsCurrentlyOpenInHeader ||
            frame.Continuity.ActiveChatTailIsBuyer != true ||
            frame.Continuity.LastBuyerAnchor is not { TailIsBuyer:true } anchor ||
            anchor.VisualCustomerKey != id.VisualCustomerKey || anchor.AnchorId == obsolete ||
            frame.WhitelistDecision.BlockReason is not (null or "duplicate_buyer_anchor_suppressed")) return null;
        var ticket = frame.Directions != null
            ? _port.RereadTurn(frame, entry) : frame.WhitelistDecision.Ticket;
        if (ticket == null || ticket.CustomerToken.VisualCustomerKey != id.VisualCustomerKey ||
            ticket.CustomerToken.StoreName != id.StoreName || ticket.InboundQueueSeq != entry.QueueSeq ||
            ticket.LastBuyerAnchor.AnchorId != anchor.AnchorId ||
            (frame.Directions != null && ticket.AdmittedFrameSequence != frame.FrameSequence)) return null;
        return ticket;
    }

    private void FinishTicket(InboundAdmittedTicket ticket, string anchor, bool answered)
    {
        EndVisit();
        _queue.FinishEntry(ticket.InboundQueueSeq, ticket.CustomerToken, anchor, answered,
            ticket.AdmittedFrameSequence, DateTimeOffset.Now);
        if (!answered) HoldStoreForHuman(ticket.CustomerToken.StoreName);
    }

    public void HandleOutboundOutcome(InboundAdmittedTicket ticket, OutboundExecutionSummary result,
        OrderedReplyLedger ledger)
    {
        if (result.Outcome is "deferred_before_paste" or "reread_current_turn") return;
        bool answered = result.FreshCustomerMatched && result.FreshTailIsBuyer == false;
        string anchor = result.FreshCustomerMatched && !string.IsNullOrWhiteSpace(result.FreshBuyerAnchorId)
            ? result.FreshBuyerAnchorId : ticket.LastBuyerAnchor.AnchorId;
        if (answered)
            ledger.RecordAlreadyAnswered(ticket, null, DateTimeOffset.Now);
        else if (result.Outcome == "blocked_by_outbound_whitelist" && result.FreshCustomerMatched &&
                 result.FreshTailIsBuyer == true && anchor != ticket.LastBuyerAnchor.AnchorId &&
                 result.GateResult?.TriggeredRules.All(r => r.StartsWith("pre_send_buyer_anchor_changed:", StringComparison.Ordinal)) == true)
        {
            RequestFreshTurn(ticket.CustomerToken, ticket.LastBuyerAnchor.AnchorId, "before_send");
            return;
        }
        else if (result.Outcome is "blocked_by_outbound_whitelist" or "aborted_send_not_dispatched")
            ledger.LockHandoffAnchor(ticket.TicketId, ticket.CustomerToken, anchor,
                result.Detail ?? result.Outcome, DateTimeOffset.Now);
        FinishTicket(ticket, anchor, answered || result.Outcome == "settled_sent_and_verified_on_screen");
    }

    public SessionDispatcher(
        IWorkbenchDispatchPort port,
        InboundQueueTracker queue,
        DeferredCallbackBook callbacks,
        string? dispatchAuditJsonlPath = null,
        int maxSearchScrollPages = 2,
        double humanCooldownSeconds = 4.0,
        Func<DateTimeOffset>? clock = null, bool surveyStores = false)
    {
        _port = port;
        _queue = queue;
        _callbacks = callbacks;
        _maxSearchScrollPages = Math.Clamp(maxSearchScrollPages, 1, 2);
        _humanCooldownSeconds = Math.Max(0.5, humanCooldownSeconds);
        _now = clock ?? (() => DateTimeOffset.Now);
        _surveyStores = surveyStores;

        if (!string.IsNullOrWhiteSpace(dispatchAuditJsonlPath))
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(dispatchAuditJsonlPath));
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            _auditWriter = new StreamWriter(new FileStream(
                dispatchAuditJsonlPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            {
                AutoFlush = true
            };
        }
    }

    /// <summary>
    /// Executes one atomic dispatch decision cycle.
    /// </summary>
    private bool _wasBusy;

    // Scheduling ownership only. Never use the visit to authorize a draft, order
    // lookup or click. A changed turn must pass all gates with its own evidence.
    private sealed class Visit(InboundQueueEntry entry)
    {
        public readonly long Selection = CurrentChat.SelectionVersion;
        public InboundQueueEntry Entry = entry;
        public int MissingFrames;
    }
    private Visit? _visit;
    internal bool ServingCurrent => _visit != null;
    internal void EndVisit() => _visit = null;

    private DispatchStepResult? ContinueVisit(DispatchFrameObservation obs, out InboundQueueEntry? pinned)
    {
        pinned = null;
        if (_visit is not { } visit) return null;
        var prior = visit.Entry;
        var id = obs.ScreenState.CustomerIdentity;
        string store = prior.Token.StoreName;
        string key = prior.Token.VisualCustomerKey;
        DispatchStepResult Wait(string reason) => new("waiting_current_session", reason,
            store, prior.Token, prior, null, null, null, null, 0);

        if (visit.Selection != CurrentChat.SelectionVersion ||
            (obs.ScreenState.StoreName != store && obs.ScreenState.StoreName != "unknown_store"))
        {
            EndVisit();
            return Wait("selection_changed_discard_previous");
        }
        bool current = obs.ScreenState.StoreName == store && id.StoreName == store &&
            id.Status == "resolved_visual_customer" && CurrentChat.Turn(id.VisualCustomerKey);
        if (current && obs.Continuity.ActiveChatTailIsBuyer == false)
        {
            EndVisit();
            return null;
        }

        // A retry may be scheduled a few seconds in the future. Do not spend
        // the gap clicking another buyer, nor reuse this draft on a new turn.
        var retry = _callbacks.AllEntries.FirstOrDefault(c => c.CustomerToken.VisualCustomerKey == key &&
            c.Status is "ReadyToReply" or "ReadyForConfirmationDraft" or "ReadyForHandoff");
        if (retry != null && current)
        {
            if (id.VisualCustomerKey != key)
                _callbacks.ResolveWithoutReply(retry.CallbackId, "stale_turn_discarded", obs.CapturedAt);
            else if (retry.Status == "ReadyForHandoff" || _callbacks.Due(_now()).Any(c => c.CallbackId == retry.CallbackId))
                return null;
            else return Wait("before_paste_retry");
        }

        var open = current ? _queue.ActiveQueue.FirstOrDefault(q => q.IsCurrentlyOpenInHeader &&
            q.Token.StoreName == store && q.Token.VisualCustomerKey == id.VisualCustomerKey) : null;
        if (open == null)
        {
            if (++visit.MissingFrames < MaxSessionAttempts) return Wait("recheck_open_pane");
            EndVisit();
            _queue.FinishEntry(prior.QueueSeq, prior.Token, null, false, obs.FrameSequence, obs.CapturedAt);
            if (retry != null) _callbacks.ResolveWithoutReply(retry.CallbackId, "session_retry_limit", obs.CapturedAt);
            return new("session_retry_limit_handoff", "current_pane_unavailable", store, prior.Token,
                prior, null, null, null, null, 0);
        }
        visit.MissingFrames = 0;
        if (open.QueueSeq != prior.QueueSeq)
        {
            // Content changes can allocate a new queue sequence. Transfer only
            // the retry budget, never the previous customer's text or reply.
            _sessionAttempts[open.QueueSeq] = Math.Max(_sessionAttempts.GetValueOrDefault(open.QueueSeq),
                _sessionAttempts.GetValueOrDefault(prior.QueueSeq));
            Console.WriteLine($"  [Serial] reread seq={prior.QueueSeq}->{open.QueueSeq}");
        }
        visit.Entry = open;
        if (_retryAfter.TryGetValue(open.QueueSeq, out var retryAt) && _now() < retryAt)
            return Wait("before_current_reread");
        pinned = open;
        return null;
    }

    public DispatchStepResult Step()
    {
        int uiActions = 0;

        // 0. Human-First Yield Check (only yields when human is actively operating PddWorkbench in the foreground)
        var (humanBusy, humanReason) = _port.CheckHumanForegroundActivity(_humanCooldownSeconds);
        if (humanBusy)
        {
            if (CurrentChat.Enabled && !_wasBusy) CurrentChat.NewSelection();
            EndVisit();
            _wasBusy = true;
            var res = new DispatchStepResult(
                "yielded_to_human", humanReason, "unchanged_during_yield",
                null, null, null, null, null, null, 0);
            WriteAudit(res.Action, res.Detail, res.ActiveStoreName, null, null, null, null, null, null, 0);
            return res;
        }

        _wasBusy = false;
        // Observe current baseline state
        var obs = _port.ObserveCurrentScreen("dispatch-observe");
        UpdateStoreList(obs.ScreenState);
        RememberStoreTabMapping(obs.ScreenState);
        var activeTab = obs.ScreenState.StoreTabs.FirstOrDefault(t => t.IsActive)?.TabIndex;
        if (_lastActiveTab != activeTab)
        {
            _lastActiveTab = activeTab;
            _activeSince=_now();
            _localVisits=0;
            _nextSurface.Remove(obs.ScreenState.StoreName);
        }

        if(activeTab is int here) _lastVisited[here]=_now();
        if (ContinueVisit(obs, out var pinned) is { } wait) return wait;
        bool Eligible(DeferredCallbackEntry c) => _visit == null ||
            c.CustomerToken.VisualCustomerKey == _visit.Entry.Token.VisualCustomerKey;
        var handoff = _callbacks.AllEntries.FirstOrDefault(c => c.Status == "ReadyForHandoff" && Eligible(c));
        if (handoff is not null)
        {
            EndVisit();
            var reason = handoff.ResolutionNote ?? "background_handoff";
            _callbacks.ResolveWithoutReply(handoff.CallbackId, reason, obs.CapturedAt);
            var open = MatchesOpenHeader(obs.ScreenState.CustomerIdentity, handoff.CustomerToken,
                TryDecodeCells48(handoff.CustomerToken.AvatarCells48Hex)).Matched;
            if (!open || obs.Continuity.LastBuyerAnchor?.AnchorId == handoff.ParkedBuyerAnchor.AnchorId)
                _queue.ParkForHumanHandoff(handoff.CustomerToken.VisualCustomerKey,
                    handoff.ParkedBuyerAnchor.AnchorId, obs.FrameSequence, obs.CapturedAt);
            return new DispatchStepResult("background_handoff", reason, obs.ScreenState.StoreName, handoff.CustomerToken,
                null, null, handoff, handoff.ParkedBuyerAnchor, null, 0);
        }
        if (_callbacks.Due(_now()).FirstOrDefault(Eligible) is { } cb)
        {
            // The live turn key belongs only to the currently visible selection.
            // A stale paste retry must never navigate back to a different shop.
            if (CurrentChat.Turn(cb.CustomerToken.VisualCustomerKey) &&
                !MatchesOpenHeader(obs.ScreenState.CustomerIdentity, cb.CustomerToken, []).Matched)
            {
                _callbacks.ResolveWithoutReply(cb.CallbackId, "stale_turn_discarded", obs.CapturedAt);
                EndVisit();
                return new("callback_aborted_or_cancelled", "stale_turn_discarded", obs.ScreenState.StoreName,
                    null, null, null, cb, null, null, 0);
            }
            if (cb.SwitchBackAttempts >= MaxRelocationAttempts)
            {
                EndVisit();
                _callbacks.ResolveWithoutReply(cb.CallbackId, "callback_retry_limit", obs.CapturedAt);
                _queue.FinishEntry(null, cb.CustomerToken, cb.ParkedBuyerAnchor.AnchorId, false, obs.FrameSequence, obs.CapturedAt);
                return new DispatchStepResult("callback_aborted_or_cancelled", "callback_retry_limit",
                    obs.ScreenState.StoreName, cb.CustomerToken, null, null, cb, null, null, 0);
            }
            var (relocatedObs, found, headerDist, actionsUsed, failReason) =
                RelocateAndLockCustomer(obs, cb.CustomerToken, searchAllSessionsIfMissing: true);
            uiActions += actionsUsed;
            if (found && relocatedObs?.Continuity.RejectionReason == "new_messages_below_viewport")
            {
                var read = RecoverViewport(_port, relocatedObs, MaxRelocationUiActions - actionsUsed, _humanCooldownSeconds);
                uiActions += read.Actions;
                if (read.Yielded) return new("yielded_to_human", "callback_scroll_interrupted",
                    relocatedObs.ScreenState.StoreName, null,null,null,null,null,null,uiActions);
                if (read.Frame == null)
                {
                    found = false;
                    failReason = "latest_turn_not_visible_or_customer_changed";
                }
                else relocatedObs = read.Frame;
            }
            _callbacks.RecordSwitchBackAttempt(cb.CallbackId);

            if (!found || relocatedObs is null)
            {
                if (failReason == "turn_changed")
                {
                    _callbacks.ResolveWithoutReply(cb.CallbackId, "stale_turn_discarded", obs.CapturedAt);
                    return new("callback_aborted_or_cancelled","stale_turn_discarded",obs.ScreenState.StoreName,
                        null,null,null,cb,null,null,uiActions);
                }
                if (failReason == "clicked_row_header_mismatch" && !cb.RequiresMerchantConfirmation && cb.PasteRetries == 0)
                {
                    // An old generated answer must not follow a newly identified customer.
                    _callbacks.DiscardUnmatchedDraft(cb.CallbackId, _now());
                    foreach (var e in _queue.ActiveQueue.Where(e => e.Token.VisualCustomerKey == cb.CustomerToken.VisualCustomerKey))
                        _needsReread.Add(e.QueueSeq);
                    var aborted = new DispatchStepResult("callback_aborted_or_cancelled", "identity_changed_discard_draft",
                        (relocatedObs ?? obs).ScreenState.StoreName, cb.CustomerToken, null, null, cb, null, null, uiActions);
                    WriteAudit(aborted.Action, aborted.Detail, aborted.ActiveStoreName, cb.CustomerToken, null, null, cb, null, null, uiActions);
                    return aborted;
                }
                var failRes = new DispatchStepResult(
                    "relocation_failed",
                    $"callback_relocation_failed:{cb.CallbackId}:{failReason}",
                    (relocatedObs ?? obs).ScreenState.StoreName,
                    cb.CustomerToken, null, null, cb, null, headerDist, uiActions);
                WriteAudit(failRes.Action, failRes.Detail, failRes.ActiveStoreName, cb.CustomerToken, null, null, cb, null, headerDist, uiActions);
                return failRes;
            }

            // Strictly compare fresh LastBuyerAnchor against cb.ParkedBuyerAnchor to prevent stale/out-of-context replies!
            var verify = _callbacks.VerifyUponReturn(
                cb.CallbackId,
                relocatedObs.Continuity.LastBuyerAnchor,
                relocatedObs.Continuity.ActiveChatTailIsBuyer,
                relocatedObs.CapturedAt);

            if (verify.CanProceedToSend)
            {
                var okRes = new DispatchStepResult(
                    cb.RequiresMerchantConfirmation ? "callback_ready_for_draft_fill" : "callback_ready_for_outbound_send",
                    verify.Outcome,
                    relocatedObs.ScreenState.StoreName,
                    cb.CustomerToken,
                    null,
                    relocatedObs.WhitelistDecision.Ticket,
                    verify.UpdatedEntry,
                    relocatedObs.Continuity.LastBuyerAnchor,
                    headerDist,
                    uiActions);
                WriteAudit(okRes.Action, okRes.Detail, okRes.ActiveStoreName, cb.CustomerToken, null,
                    okRes.AdmittedTicket, verify.UpdatedEntry, okRes.FreshTailAnchor, headerDist, uiActions);
                return okRes;
            }
            else
            {
                // Buyer sent new messages during wait OR human already answered -> stale draft safely aborted!
                if (verify.Outcome == "aborted_buyer_sent_new_message" &&
                    relocatedObs.Continuity.ActiveChatTailIsBuyer == true &&
                    relocatedObs.Continuity.LastBuyerAnchor is { } newer &&
                    newer.VisualCustomerKey == cb.CustomerToken.VisualCustomerKey &&
                    newer.AnchorId != cb.ParkedBuyerAnchor.AnchorId)
                    RequestFreshTurn(cb.CustomerToken, cb.ParkedBuyerAnchor.AnchorId, "callback");
                if (verify.Outcome != "aborted_buyer_sent_new_message") EndVisit();
                var abortRes = new DispatchStepResult(
                    "callback_aborted_or_cancelled",
                    verify.Outcome,
                    relocatedObs.ScreenState.StoreName,
                    cb.CustomerToken,
                    null,
                    relocatedObs.WhitelistDecision.Ticket,
                    verify.UpdatedEntry,
                    relocatedObs.Continuity.LastBuyerAnchor,
                    headerDist,
                    uiActions);
                WriteAudit(abortRes.Action, abortRes.Detail, abortRes.ActiveStoreName, cb.CustomerToken, null,
                    abortRes.AdmittedTicket, verify.UpdatedEntry, abortRes.FreshTailAnchor, headerDist, uiActions);
                return abortRes;
            }
        }

        // =========================================================================
        // PRIORITY 2 (NORMAL SERIAL FIFO): Serve Head of InboundQueue (#1 -> #2 -> #3)
        // =========================================================================
        var nextEntry = pinned ?? PickNextDispatchableQueueEntry(obs);
        // Finish the current chat before changing stores. Outside that visit
        // a live deadline beats red dots, then rotate to the least visited shop.
        var nowForTabs=_now();
        bool EligibleTab(StoreTabSlot tab)
        {
            if(tab.IsActive || !tab.HasTimeoutRed) return false;
            bool changed=_lastAlertSignature.TryGetValue(tab.TabIndex,out var last) && last!=tab.BadgeSignature;
            if(nowForTabs<_switchQuietUntil && !(changed && tab.BadgeSignature==0 && tab.TabIndex==_lastUrgentTab)) return false;
            bool timed=tab.SecondsLeft is >=0 and <=180;
            if(!timed && _storeNameToTabIndex.Any(pair=>pair.Value==tab.TabIndex && StoreHeld(pair.Key))) return false;
            if(!changed && !timed && _emptyRescueUntil.GetValueOrDefault(tab.TabIndex)>nowForTabs) return false;
            return changed || !_lastRescueSwitchAt.TryGetValue(tab.TabIndex,out var when) ||
                (nowForTabs-when).TotalSeconds >= (timed?12:RescueCooldownSeconds);
        }
        var otherTabs=obs.ScreenState.StoreTabs.Where(EligibleTab)
            .OrderBy(t=>t.SecondsLeft??int.MaxValue)
            .ThenBy(t=>_lastVisited.GetValueOrDefault(t.TabIndex)).ToArray();
        bool serialBusy=pinned!=null || _visit!=null;
        var urgent=serialBusy ? null : otherTabs.FirstOrDefault(t=>t.SecondsLeft is >=0 and <=60);
        bool localTimed=nextEntry?.LatestCountdownSeconds!=null && nextEntry.Token.StoreName==obs.ScreenState.StoreName;
        // A newly opened pane must be processed before another store may preempt it.
        if(nextEntry?.IsCurrentlyOpenInHeader==true && nextEntry.Token.StoreName==obs.ScreenState.StoreName)
            urgent=null;
        if(urgent!=null && localTimed && Remaining(nextEntry!,nowForTabs)<=urgent.SecondsLeft+5) urgent=null;
        if (urgent==null && _surveyStores && RotateDue(_localVisits,nowForTabs-_activeSince,serialBusy,
            localTimed && Remaining(nextEntry!,nowForTabs)<=60))
            urgent=otherTabs.FirstOrDefault();
        if(urgent!=null) nextEntry=null;

        // If queue looks empty only because sidebar was scrolled away or on "待办" while "今日接待" / Store Tab has red alert -> surface top!
        bool inspectCurrent = activeTab.HasValue && _toInspect.Contains(activeTab.Value);
        if (inspectCurrent && StoreHeld(obs.ScreenState.StoreName)) _toInspect.Remove(activeTab!.Value);
        if (nextEntry is null && urgent == null && _queue.ActiveQueue.Count == 0 && !StoreHeld(obs.ScreenState.StoreName) &&
            (inspectCurrent || _now() >= _nextSurface.GetValueOrDefault(obs.ScreenState.StoreName)) &&
            (inspectCurrent || obs.QueueState.GlobalAlert.HasOffscreenPendingWarning ||
             obs.QueueState.GlobalAlert.TodayReceptionTabHasBadge ||
             obs.QueueState.GlobalAlert.ActiveStoreTabHasCountdown))
        {
            if (inspectCurrent)
            {
                if (_port.CheckHumanForegroundActivity(_humanCooldownSeconds).IsHumanOperating)
                    return new("yielded_to_human", "before_survey", obs.ScreenState.StoreName, null,null,null,null,null,null,0);
                _toInspect.Remove(activeTab!.Value);
            }
            _nextSurface[obs.ScreenState.StoreName] = _now().AddSeconds(
                _queue.HasParkedWork(obs.ScreenState.StoreName) ? 180 : 45);
            if (obs.ScreenState.ActiveLeftTab != "today_reception")
            {
                var (swObs, _) = _port.SwitchLeftTab("today_reception", "dispatch-surface-today");
                obs = swObs;
                uiActions++;
            }
            var (topObs, moved) = _port.ScrollSidebar(+10, "dispatch-surface-top");
            obs = topObs;
            uiActions++;

            nextEntry = PickNextDispatchableQueueEntry(obs);
        }

        if (nextEntry is not null)
        {
            _localVisits++;
            int attempts = _sessionAttempts.GetValueOrDefault(nextEntry.QueueSeq);
            if (attempts >= MaxSessionAttempts)
            {
                bool matched = MatchesOpenHeader(obs.ScreenState.CustomerIdentity, nextEntry.Token,
                    TryDecodeCells48(nextEntry.Token.AvatarCells48Hex)).Matched;
                _queue.FinishEntry(nextEntry.QueueSeq, nextEntry.Token,
                    matched ? obs.Continuity.LastBuyerAnchor?.AnchorId : null, false, obs.FrameSequence, obs.CapturedAt);
                EndVisit();
                var exhausted = new DispatchStepResult("session_retry_limit_handoff",
                    $"queue_seq_{nextEntry.QueueSeq}:max_attempts={MaxSessionAttempts}", obs.ScreenState.StoreName,
                    nextEntry.Token, nextEntry, null, null, obs.Continuity.LastBuyerAnchor, null, uiActions);
                WriteAudit(exhausted.Action, exhausted.Detail, exhausted.ActiveStoreName, nextEntry.Token,
                    nextEntry, null, null, exhausted.FreshTailAnchor, null, uiActions);
                return exhausted;
            }
            _sessionAttempts[nextEntry.QueueSeq] = attempts + 1;
            bool visibleRetry = _relocationFailures.GetValueOrDefault(nextEntry.QueueSeq) >= MaxRelocationAttempts;
            var (lockedObs, found, headerDist, actionsUsed, failReason) =
                RelocateAndLockCustomer(obs, nextEntry.Token, searchAllSessionsIfMissing: true, visibleOnly: visibleRetry,
                    pendingSeq: nextEntry.QueueSeq);
            uiActions += actionsUsed;

            if (failReason == "row_changed" && _queue.ActiveQueue.FirstOrDefault(q=>q.QueueSeq==nextEntry.QueueSeq) is { } remaining)
            {
                // Bounded retries belong to the same row. Never allocate a new
                // sequence on every failed click or re-open a settled thread.
                if (remaining.IsCurrentlyOpenInHeader)
                {
                    _needsReread.Add(remaining.QueueSeq);
                    _sessionAttempts[remaining.QueueSeq]=attempts;
                }
                else if (attempts+1 >= MaxSessionAttempts)
                    _queue.ParkRelocationMiss(remaining,obs.FrameSequence,obs.CapturedAt,true);
                else _retryAfter[remaining.QueueSeq]=_now().AddSeconds(3);
                return new("recheck_current_turn", failReason,obs.ScreenState.StoreName,null,null,null,null,null,null,uiActions);
            }
            if (failReason is "turn_changed" or "row_changed")
            {
                _queue.RetireTurn(nextEntry.QueueSeq, obs.FrameSequence, obs.CapturedAt);
                _needsReread.Remove(nextEntry.QueueSeq);
                return new("stale_turn_discarded",failReason,obs.ScreenState.StoreName,
                    null,null,null,null,null,null,uiActions);
            }
            if (found && lockedObs?.Continuity.RejectionReason == "new_messages_below_viewport")
            {
                var read = RecoverViewport(_port, lockedObs, MaxRelocationUiActions - actionsUsed, _humanCooldownSeconds);
                uiActions += read.Actions;
                if (read.Yielded)
                {
                    _sessionAttempts[nextEntry.QueueSeq] = attempts;
                    return new("yielded_to_human", "scroll_interrupted", lockedObs.ScreenState.StoreName,
                        null, null, null, null, null, null, uiActions);
                }
                if (read.Frame == null)
                {
                    found = false;
                    failReason = "latest_turn_not_visible_or_customer_changed";
                }
                else if (read.Frame.Continuity.ActiveChatTailIsBuyer == false)
                {
                    _needsReread.Remove(nextEntry.QueueSeq);
                    return new("already_answered_on_screen", "after_scroll", read.Frame.ScreenState.StoreName,
                        nextEntry.Token,nextEntry,null,null,read.Frame.Continuity.LastBuyerAnchor,headerDist,uiActions);
                }
                else lockedObs = read.Frame;
                _needsReread.Add(nextEntry.QueueSeq);
            }

            bool rebuilt = false;
            if (lockedObs != null && CurrentChat.Direct(nextEntry.Token.VisualCustomerKey) &&
                !_queue.ActiveQueue.Any(e => e.QueueSeq == nextEntry.QueueSeq))
            {
                _needsReread.Remove(nextEntry.QueueSeq);
                return new("turn_closed_on_screen",null,obs.ScreenState.StoreName,null,null,null,null,null,null,uiActions);
            }
            if (lockedObs != null && failReason != "latest_turn_not_visible_or_customer_changed" &&
                (failReason is "clicked_row_header_mismatch" or "stale_sidebar_identity" ||
                _needsReread.Contains(nextEntry.QueueSeq) ||
                (OpenPending(lockedObs) && lockedObs.WhitelistDecision.Ticket == null && lockedObs.Directions != null)))
            {
                var recovered = TryRebuild(nextEntry, lockedObs);
                if (recovered != null)
                {
                    lockedObs = recovered;
                    found = rebuilt = true;
                    headerDist = recovered.ScreenState.CustomerIdentity.BestAvatarDistance;
                    _needsReread.Remove(nextEntry.QueueSeq);
                    _retryAfter.Remove(nextEntry.QueueSeq);
                }
                else if (found || _needsReread.Contains(nextEntry.QueueSeq))
                {
                    _needsReread.Add(nextEntry.QueueSeq);
                    found = false;
                    failReason = "fresh_identity_unconfirmed";
                }
            }

            if (!found || lockedObs is null)
            {
                int failures = _relocationFailures.GetValueOrDefault(nextEntry.QueueSeq) + 1;
                _relocationFailures[nextEntry.QueueSeq] = failures;
                var latest = lockedObs ?? obs;
                if (failures < MaxRelocationAttempts)
                    _retryAfter[nextEntry.QueueSeq] = _now().AddSeconds(failReason switch {
                        "latest_turn_not_visible_or_customer_changed" => 3, "clicked_row_header_mismatch" => 12, _ => 30 });
                if (failures >= MaxRelocationAttempts)
                    _queue.ParkRelocationMiss(nextEntry, latest.FrameSequence, latest.CapturedAt,
                        final: visibleRetry || attempts + 1 >= MaxSessionAttempts);
                HoldStoreForHuman(nextEntry.Token.StoreName);
                string phase = visibleRetry ? "final_visible_check" : $"attempt={failures}/{MaxRelocationAttempts}";
                var identity = latest.ScreenState.CustomerIdentity;
                string diagnostic = failReason == "clicked_row_header_mismatch"
                    ? $":identity={identity.RejectionReason ?? "different_target"}:distance={identity.BestAvatarDistance:F2}"
                    : "";
                if (failures >= MaxRelocationAttempts) EndVisit();
                var failRes = new DispatchStepResult(
                    failures >= MaxRelocationAttempts ? "relocation_failed_handoff" : "relocation_failed",
                    $"queue_seq_{nextEntry.QueueSeq}_relocation_failed:{phase}:{failReason}{diagnostic}",
                    (lockedObs ?? obs).ScreenState.StoreName,
                    nextEntry.Token, nextEntry, null, null, null, headerDist, uiActions);
                WriteAudit(failRes.Action, failRes.Detail, failRes.ActiveStoreName, nextEntry.Token, nextEntry, null, null, null, headerDist, uiActions);
                return failRes;
            }

            // Refresh queue entry snapshot after header lock upgraded VisualCustomerKey
            var refreshedEntry = _queue.ActiveQueue.FirstOrDefault(q => q.QueueSeq == nextEntry.QueueSeq) ?? nextEntry;
            var admittedTicket = lockedObs.WhitelistDecision.Ticket;
            if (_supersededTurns.TryGetValue(refreshedEntry.QueueSeq, out var obsolete))
            {
                admittedTicket = RefreshTurn(lockedObs, refreshedEntry, obsolete);
                if (admittedTicket != null)
                {
                    _supersededTurns.Remove(refreshedEntry.QueueSeq);
                    Console.WriteLine($"  [TurnRefresh] seq={refreshedEntry.QueueSeq} action=fresh_ticket");
                }
                else
                    _retryAfter[refreshedEntry.QueueSeq] = _now().AddSeconds(2);
            }

            // If InboundWhitelistGate flagged immediate human handoff (e.g. WeChat diversion / 12315 dispute / refund card),
            // automatically park on LastBuyerAnchor so the window does NOT get stuck on a human-only ticket!
            string detail = $"locked_queue_seq_{refreshedEntry.QueueSeq}";
            if (rebuilt) detail += "+rebuilt_from_fresh_screen";
            if (admittedTicket is { RequiresImmediateHumanHandoff: true } &&
                lockedObs.Continuity.LastBuyerAnchor is { } handoffAnchor &&
                !string.IsNullOrWhiteSpace(refreshedEntry.Token.VisualCustomerKey))
            {
                _queue.ParkForHumanHandoff(
                    refreshedEntry.Token.VisualCustomerKey,
                    handoffAnchor.AnchorId,
                    lockedObs.FrameSequence,
                    lockedObs.CapturedAt);
                detail += "+auto_parked_for_human_handoff";
                HoldStoreForHuman(refreshedEntry.Token.StoreName);
            }

            if (admittedTicket?.RequiresImmediateHumanHandoff == true) EndVisit();
            else if (CurrentChat.Turn(refreshedEntry.Token.VisualCustomerKey) && _visit == null)
                _visit = new Visit(refreshedEntry);

            var res = new DispatchStepResult(
                "inbound_session_opened_and_locked",
                detail,
                lockedObs.ScreenState.StoreName,
                refreshedEntry.Token,
                refreshedEntry,
                admittedTicket,
                null,
                lockedObs.Continuity.LastBuyerAnchor,
                headerDist,
                uiActions);
            WriteAudit(res.Action, res.Detail, res.ActiveStoreName, refreshedEntry.Token, refreshedEntry,
                res.AdmittedTicket, null, res.FreshTailAnchor, headerDist, uiActions);
            return res;
        }

        // =========================================================================
        // PRIORITY 3 (CROSS-STORE RESCUE): Switch to Inactive Store Tab with Red Timeout / Urgent Alert
        // =========================================================================
        foreach (var tab in obs.ScreenState.StoreTabs.Where(t => !t.IsActive))
        {
            if (!_lastAlertSignature.TryGetValue(tab.TabIndex, out int last)) continue;
            if (tab.HasTimeoutRed && last == tab.BadgeSignature) continue;
            // Cleared badge, new count or a switch from a stale count to a live countdown.
            _lastAlertSignature.Remove(tab.TabIndex);
            _emptyRescueVisits.Remove(tab.TabIndex);
            _emptyRescueUntil.Remove(tab.TabIndex);
            _lastRescueSwitchAt.Remove(tab.TabIndex);
        }
        var alertingTab=serialBusy ? null : urgent ?? otherTabs.FirstOrDefault();

        if (alertingTab is not null)
        {
            if (_port.CheckHumanForegroundActivity(_humanCooldownSeconds).IsHumanOperating)
                return new("yielded_to_human","before_store_switch",obs.ScreenState.StoreName,null,null,null,null,null,null,uiActions);
            _lastRescueSwitchAt[alertingTab.TabIndex] = _now();
            _switchQuietUntil = _now().AddSeconds(12);
            _lastUrgentTab = alertingTab.TabIndex;
            _lastAlertSignature[alertingTab.TabIndex] = alertingTab.BadgeSignature;
            var (swStoreObs, verified) = _port.SwitchStoreTab(alertingTab.TabIndex, $"dispatch-rescue-store{alertingTab.TabIndex + 1}");
            uiActions++;
            RememberStoreTabMapping(swStoreObs.ScreenState);
            if (!_queue.ActiveQueue.Any(q => q.Token.StoreName == swStoreObs.ScreenState.StoreName))
            {
                int emptyVisits = Math.Min(3, _emptyRescueVisits.GetValueOrDefault(alertingTab.TabIndex) + 1);
                _emptyRescueVisits[alertingTab.TabIndex] = emptyVisits;
                // A changed badge bypasses this delay. Still rescan stale counts periodically
                // in case a new conversation replaced another without changing the number.
                _emptyRescueUntil[alertingTab.TabIndex] = _now().AddSeconds(
                    verified && alertingTab.BadgeSignature != 0 ? (_surveyStores ? 120 : 600) * emptyVisits : 45 * emptyVisits);
            }
            else { _emptyRescueVisits.Remove(alertingTab.TabIndex); _emptyRescueUntil.Remove(alertingTab.TabIndex); }

            var rescueRes = new DispatchStepResult(
                "switched_to_alerting_store_tab",
                $"switched_to_tab_{alertingTab.TabIndex}_verified_{verified}",
                swStoreObs.ScreenState.StoreName,
                null, null, swStoreObs.WhitelistDecision.Ticket, null,
                swStoreObs.Continuity.LastBuyerAnchor, null, uiActions);
            WriteAudit(rescueRes.Action, rescueRes.Detail, rescueRes.ActiveStoreName, null, null,
                rescueRes.AdmittedTicket, null, rescueRes.FreshTailAnchor, null, uiActions);
            return rescueRes;
        }

        // One bounded pass after binding. Pending conversations and urgent badges take precedence.
        var surveyTab = obs.ScreenState.StoreTabs.FirstOrDefault(t => !t.IsActive && _toInspect.Contains(t.TabIndex));
        if (!serialBusy && surveyTab != null && _queue.ActiveQueue.Count == 0 && !_callbacks.AllEntries.Any(e => e.ResolvedAt == null))
        {
            if (_port.CheckHumanForegroundActivity(_humanCooldownSeconds).IsHumanOperating)
                return new("yielded_to_human", "before_store_switch", obs.ScreenState.StoreName, null,null,null,null,null,null,uiActions);
            var (after, verified) = _port.SwitchStoreTab(surveyTab.TabIndex, "dispatch-recovery-survey");
            if (!verified) _toInspect.Remove(surveyTab.TabIndex);
            RememberStoreTabMapping(after.ScreenState);
            return new("recovery_store_survey", $"tab={surveyTab.TabIndex} verified={verified}",
                after.ScreenState.StoreName, null,null,null,null,null,null,uiActions + 1);
        }
        return new DispatchStepResult(
            "idle_no_pending_work", null, obs.ScreenState.StoreName,
            null, null, null, null, obs.Continuity.LastBuyerAnchor, null, uiActions);
    }

    internal static double Remaining(InboundQueueEntry e, DateTimeOffset now) =>
        e.LatestCountdownSeconds is int sec ? sec - (now - (e.CountdownReadAt ?? e.LastSeenAt)).TotalSeconds :
        180 - (now - e.FirstSeenAt).TotalSeconds;

    private InboundQueueEntry? PickNextDispatchableQueueEntry(DispatchFrameObservation obs)
    {
        var activeStoreName = obs.ScreenState.StoreName;
        var active = _queue.ActiveQueue;

        var now = _now();
        // An imminent deadline can preempt the current shop. Otherwise stay local.
        foreach (var candidate in active
                     .OrderByDescending(q => CurrentChat.Turn(q.Token.VisualCustomerKey) &&
                         q.IsCurrentlyOpenInHeader && q.Token.StoreName == activeStoreName &&
                         obs.Continuity.ActiveChatTailIsBuyer == true &&
                         obs.ScreenState.CustomerIdentity.VisualCustomerKey == q.Token.VisualCustomerKey)
                     .ThenByDescending(q=>q.LatestCountdownSeconds.HasValue && Remaining(q,now)<=45)
                     .ThenByDescending(q=>q.BuyerNudge)
                     .ThenByDescending(q=>q.LatestCountdownSeconds.HasValue)
                     .ThenBy(q => q.LatestCountdownSeconds.HasValue && Remaining(q, now) <= 60 ? Remaining(q, now) : double.MaxValue)
                     .ThenByDescending(q => q.Token.StoreName == activeStoreName)
                     .ThenBy(q => Remaining(q, now))
                     .ThenBy(q => q.QueueSeq))
        {
            // Skip customers parked in WaitingBackground (slow ticket still computing / awaiting merchant)
            string? visibleAnchor = obs.Continuity.ActiveChatTailIsBuyer == true &&
                MatchesOpenHeader(obs.ScreenState.CustomerIdentity, candidate.Token,
                    TryDecodeCells48(candidate.Token.AvatarCells48Hex)).Matched
                ? obs.Continuity.LastBuyerAnchor?.AnchorId : null;
            if (_callbacks.IsWaitingOnSameAnchor(candidate.Token.VisualCustomerKey, visibleAnchor))
                continue;
            if (_retryAfter.TryGetValue(candidate.QueueSeq, out var retryAt) && _now() < retryAt) continue;
            return candidate;
        }
        return null;
    }

    private DispatchFrameObservation? TryRebuild(InboundQueueEntry target, DispatchFrameObservation before)
    {
        if (before.ScreenState.StoreName != target.Token.StoreName ||
            _port.CheckHumanForegroundActivity(_humanCooldownSeconds).IsHumanOperating) return null;
        var fresh = _port.ObserveCurrentScreen("dispatch-rebuild");
        if (!StablePendingTurn(before, fresh))
        {
            // One extra read for an animation or a late avatar. No click or scroll.
            if (!OpenPending(fresh) || fresh.ScreenState.StoreName != target.Token.StoreName ||
                _port.CheckHumanForegroundActivity(_humanCooldownSeconds).IsHumanOperating) return null;
            before = fresh;
            fresh = _port.ObserveCurrentScreen("dispatch-rebuild-confirm");
            if (!StablePendingTurn(before, fresh)) return null;
        }
        var key = fresh.ScreenState.CustomerIdentity.VisualCustomerKey;
        if (_port.CheckHumanForegroundActivity(_humanCooldownSeconds).IsHumanOperating ||
            _callbacks.IsWaitingOnSameAnchor(key) || _callbacks.IsWaitingOnSameAnchor(target.Token.VisualCustomerKey)) return null;
        var entry = _queue.RebuildOpen(target, fresh);
        if (entry == null) return null;
        _needsReread.Add(target.QueueSeq);
        var ticket = _port.RereadTurn(fresh, entry);
        if (ticket == null || ticket.CustomerToken.VisualCustomerKey != key ||
            ticket.CustomerToken.StoreName != fresh.ScreenState.StoreName || ticket.InboundQueueSeq != entry.QueueSeq ||
            ticket.AdmittedFrameSequence != fresh.FrameSequence ||
            ticket.LastBuyerAnchor.AnchorId != fresh.Continuity.LastBuyerAnchor?.AnchorId) return null;
        return fresh with { WhitelistDecision = fresh.WhitelistDecision with { Decision = "admitted",
            BlockReason = null, Ticket = ticket, RiskTags = ticket.RiskTags } };
    }

    private static bool OpenPending(DispatchFrameObservation f) =>
        f.ScreenState.CustomerIdentity is { Status:"resolved_visual_customer", VisualCustomerKey:not null,
            MatchedSidebarRow: { InPendingSection:true } } id &&
        (CurrentChat.Turn(id.VisualCustomerKey) || (id is { HeaderAvatar.IsDistinct:true, HighlightedRowCount:1,
            MatchedSidebarRow.IsHighlighted:true, BestAvatarDistance: <= CustomerIdentityResolver.MaxStrongAvatarDistance })) &&
        id.StoreName == f.ScreenState.StoreName && id.StoreName != "unknown_store" &&
        (id.RunnerUpAvatarDistance ?? 999) > CustomerIdentityResolver.SimilarAvatarCollisionThreshold &&
        f.Continuity.ActiveChatTailIsBuyer == true && f.Continuity.LastBuyerAnchor is { TailIsBuyer:true } a &&
        a.VisualCustomerKey == id.VisualCustomerKey && a.ObservedFrameSequence == f.FrameSequence &&
        (f.WhitelistDecision.BlockReason == null || f.WhitelistDecision.BlockReason == "duplicate_buyer_anchor_suppressed");

    internal static bool StablePendingTurn(DispatchFrameObservation a, DispatchFrameObservation b) =>
        b.FrameSequence > a.FrameSequence && b.CapturedAt >= a.CapturedAt &&
        OpenPending(a) && OpenPending(b) && a.ScreenState.StoreName == b.ScreenState.StoreName &&
        a.ScreenState.CustomerIdentity.VisualCustomerKey == b.ScreenState.CustomerIdentity.VisualCustomerKey &&
        a.Continuity.LastBuyerAnchor!.AnchorId == b.Continuity.LastBuyerAnchor!.AnchorId;

    private (DispatchFrameObservation? Observation, bool Locked, double? HeaderAvatarDist, int UiActions, string? FailReason)
        RelocateAndLockCustomer(
            DispatchFrameObservation currentObs,
            CustomerIdentityToken target,
            bool searchAllSessionsIfMissing, bool visibleOnly = false, long? pendingSeq = null)
    {
        bool allowRebuild = pendingSeq.HasValue;
        int actions = 0;
        var obs = currentObs;
        byte[] targetCells = TryDecodeCells48(target.AvatarCells48Hex);

        if (visibleOnly && (obs.ScreenState.StoreName != target.StoreName ||
            FindBestSidebarRow(obs.ScreenState.SidebarRows, target, targetCells)?.Row.InPendingSection != true))
            return (obs, false, null, 0, "retry_target_no_longer_visible");

        // Step A: Ensure we are on the target customer's Store Tab
        if (!string.Equals(obs.ScreenState.StoreName, target.StoreName, StringComparison.Ordinal))
        {
            var switched = EnsureTargetStoreOpen(obs, target.StoreName, ref actions);
            if (!switched.Success || switched.Observation is null)
                return (switched.Observation, false, null, actions, "store_tab_not_found:" + target.StoreName);
            obs = switched.Observation;
        }

        // Step B: Check if target customer is ALREADY open & verified in the chat header right now!
        var (alreadyLocked, initDist) = MatchesOpenHeader(obs.ScreenState.CustomerIdentity, target, targetCells);
        if (alreadyLocked)
            return (obs, true, initDist, actions, null);

        // The correct row can already be open even if its original OCR token is stale.
        if (!CurrentChat.Direct(target.VisualCustomerKey) && allowRebuild && OpenPending(obs) && target.AvatarIsDistinct &&
            ComputeAvatarDistance(target, targetCells, obs.ScreenState.CustomerIdentity.MatchedSidebarRow!.Avatar) <= 5)
            return (obs, false, initDist, actions, "stale_sidebar_identity");

        // Never search history for an obsolete open chat. Fresh pending rows
        // have their own queue entry and must obtain a fresh ticket.
        if (CurrentChat.Turn(target.VisualCustomerKey))
            return (obs, false, null, actions, "turn_changed");
        // Step C: Search current visible sidebar rows first (zero scroll needed if right in front of us!)
        var directTry = TryClickMatchingRowInCurrentView(obs, target, targetCells, ref actions, pendingSeq);
        if (directTry.FailReason == "stale_sidebar_identity") return directTry;
        if (directTry.Locked)
            return directTry;
        if (directTry.Observation is not null)
            obs = directTry.Observation;
        if (CurrentChat.Seed(target.VisualCustomerKey))
        {
            if (pendingSeq.HasValue && _queue.ActiveQueue.Any(e=>e.QueueSeq==pendingSeq && e.IsCurrentlyOpenInHeader &&
                e.Token.VisualCustomerKey==obs.ScreenState.CustomerIdentity.VisualCustomerKey))
                return (obs,true,null,actions,null);
            return (obs, false, null, actions, "row_changed");
        }
        if (directTry.FailReason == "clicked_row_header_mismatch")
        {
            // Wait out the selection animation once. Do not click an ambiguous row on every page.
            var stable = _port.ObserveCurrentScreen("dispatch-recheck-header");
            var check = MatchesOpenHeader(stable.ScreenState.CustomerIdentity, target, targetCells);
            return (stable, check.Matched, check.AvatarDistance, actions, check.Matched ? null : "clicked_row_header_mismatch");
        }

        if (visibleOnly) return (obs, false, null, actions, "retry_target_no_longer_visible");
        // Step D: Search "今日接待" from top, then "全部会话" across up to _maxSearchScrollPages downward pages
        var tabsToSearch = searchAllSessionsIfMissing
            ? new[] { "today_reception", "all_sessions" }
            : new[] { "today_reception" };

        foreach (var tab in tabsToSearch)
        {
            if (actions >= MaxRelocationUiActions) break;
            if (obs.ScreenState.ActiveLeftTab != tab)
            {
                var (tabObs, _) = _port.SwitchLeftTab(tab, $"dispatch-search-{tab}");
                obs = tabObs;
                actions++;
            }

            if (actions >= MaxRelocationUiActions) break;

            var (topObs, _) = _port.ScrollSidebar(+10, $"dispatch-top-{tab}");
            obs = topObs;
            actions++;

            int maxPages = tab == "today_reception" ? 1 : _maxSearchScrollPages;
            for (int page = 0; page < maxPages; page++)
            {
                if (actions >= MaxRelocationUiActions) break;
                if (page > 0)
                {
                    var (downObs, moved) = _port.ScrollSidebar(-5, $"dispatch-scroll-{tab}-p{page}");
                    obs = downObs;
                    actions++;
                    if (!moved)
                    {
                        if (actions + 2 < MaxRelocationUiActions && _port.TryClickSidebarLoadMore())
                        {
                            actions++;
                            var (moreObs, _) = _port.ScrollSidebar(-4, $"dispatch-loadmore-{tab}-p{page}");
                            obs = moreObs;
                            actions++;
                        }
                        else
                        {
                            break;
                        }
                    }
                }

                var pageTry = TryClickMatchingRowInCurrentView(obs, target, targetCells, ref actions, pendingSeq);
                if (pageTry.Locked)
                    return pageTry;
                if (pageTry.FailReason != null) return pageTry;
                if (pageTry.Observation is not null)
                    obs = pageTry.Observation;
            }
        }

        return (obs, false, null, actions, "customer_not_found_in_sidebar_pages");
    }

    private (DispatchFrameObservation? Observation, bool Locked, double? HeaderAvatarDist, int UiActions, string? FailReason)
        TryClickMatchingRowInCurrentView(
            DispatchFrameObservation obs,
            CustomerIdentityToken target,
            byte[] targetCells,
            ref int actions, long? pendingSeq)
    {
        // One click per view; moving rows are re-observed within the bounded relocation budget.
        var curObs = obs;
        for (int retry = 0; retry < 1 && actions < MaxRelocationUiActions; retry++)
        {
            var match = FindBestSidebarRow(curObs.ScreenState.SidebarRows, target, targetCells);
            if (match == null && pendingSeq.HasValue && target.StoreName == curObs.ScreenState.StoreName &&
                FindRereadRow(curObs.ScreenState.SidebarRows, target, targetCells) is { } pending &&
                !_port.CheckHumanForegroundActivity(_humanCooldownSeconds).IsHumanOperating)
            {
                // This permits navigation only. Never authorize a draft by avatar alone.
                var (newFrame, _) = _port.ClickSidebarRow(pending.RowBounds,
                    curObs.ScreenState.CustomerIdentity.VisualCustomerKey, "dispatch-reopen-pending", pendingSeq);
                actions++;
                if (CurrentPendingTicket(newFrame, pendingSeq, target.StoreName))
                    return (newFrame, true, null, actions, null);
                return (newFrame, false, null, actions, "stale_sidebar_identity");
            }
            if (match is null)
                return (curObs, false, null, actions, null);

            string? priorKey = curObs.ScreenState.CustomerIdentity.VisualCustomerKey;
            var (afterClick, _) = _port.ClickSidebarRow(match.Value.Row.RowBounds, priorKey, "dispatch-click-row", pendingSeq);
            curObs = afterClick;
            actions++;

            if (CurrentPendingTicket(curObs, pendingSeq, target.StoreName))
                return (curObs, true, null, actions, null);
            var (locked, headerDist) = MatchesOpenHeader(curObs.ScreenState.CustomerIdentity, target, targetCells);
            if (locked)
                return (curObs, true, headerDist, actions, null);
        }

        return (curObs, false, null, actions, "clicked_row_header_mismatch");
    }

    // No callback or old draft may follow a freshly selected buyer.
    private bool CurrentPendingTicket(DispatchFrameObservation f, long? pendingSeq, string store)
    {
        if (pendingSeq is not long seq || f.ScreenState.StoreName != store ||
            f.ScreenState.CustomerIdentity is not { Status:"resolved_visual_customer",
                MatchedSidebarRow: { InPendingSection:true }, VisualCustomerKey:{ } key } selected ||
            (!CurrentChat.Turn(key) && (selected.HighlightedRowCount!=1 || selected.MatchedSidebarRow.IsHighlighted!=true)) ||
            f.WhitelistDecision.Ticket is not { } ticket || ticket.AdmittedFrameSequence != f.FrameSequence ||
            ticket.InboundQueueSeq != seq || ticket.CustomerToken.VisualCustomerKey != key ||
            ticket.CustomerToken.StoreName != store || f.Continuity.ActiveChatTailIsBuyer != true ||
            ticket.LastBuyerAnchor.AnchorId != f.Continuity.LastBuyerAnchor?.AnchorId ||
            _callbacks.IsWaitingOnSameAnchor(key, ticket.LastBuyerAnchor.AnchorId)) return false;
        return _queue.ActiveQueue.Any(q => q.QueueSeq == seq && q.IsCurrentlyOpenInHeader &&
            q.Token.VisualCustomerKey == key && q.LastSeenFrame == f.FrameSequence);
    }

    private (DispatchFrameObservation? Observation, bool Success) EnsureTargetStoreOpen(
        DispatchFrameObservation obs, string targetStoreName, ref int actions)
    {
        if (_storeNameToTabIndex.TryGetValue(targetStoreName, out int knownIdx) && actions < MaxRelocationUiActions &&
            knownIdx < obs.ScreenState.StoreTabs.Count)
        {
            var (sw, _) = _port.SwitchStoreTab(knownIdx, $"dispatch-store-{knownIdx}");
            actions++;
            RememberStoreTabMapping(sw.ScreenState);
            if (string.Equals(sw.ScreenState.StoreName, targetStoreName, StringComparison.Ordinal))
                return (sw, true);
            obs = sw;
        }

        foreach (var slot in obs.ScreenState.StoreTabs)
        {
            if (actions >= MaxRelocationUiActions) break;
            if (slot.IsActive && string.Equals(obs.ScreenState.StoreName, targetStoreName, StringComparison.Ordinal))
                return (obs, true);
            if (slot.IsActive)
                continue;

            var (sw, _) = _port.SwitchStoreTab(slot.TabIndex, $"dispatch-discover-store-{slot.TabIndex}");
            actions++;
            RememberStoreTabMapping(sw.ScreenState);
            if (string.Equals(sw.ScreenState.StoreName, targetStoreName, StringComparison.Ordinal))
                return (sw, true);
            obs = sw;
        }

        return (obs, false);
    }

    private void RememberStoreTabMapping(WorkbenchScreenState state)
    {
        if (string.IsNullOrWhiteSpace(state.StoreName) || state.StoreName == "unknown_store")
            return;
        var active = state.StoreTabs.FirstOrDefault(t => t.IsActive);
        if (active is not null)
            _storeNameToTabIndex[state.StoreName] = active.TabIndex;
    }

    internal static VisualSidebarCustomer? FindRereadRow(IReadOnlyList<VisualSidebarCustomer> rows,
        CustomerIdentityToken target, byte[] cells)
    {
        if (CurrentChat.Direct(target.VisualCustomerKey) || !target.AvatarIsDistinct || cells.Length != 48) return null;
        var close = rows.Where(r => ComputeAvatarDistance(target, cells, r.Avatar) <=
            CustomerIdentityResolver.MaxStrongAvatarDistance).Take(2).ToArray();
        return close.Length == 1 && close[0].InPendingSection && close[0].Avatar.IsDistinct &&
            ComputeAvatarDistance(target, cells, close[0].Avatar) <= 5 ? close[0] : null;
    }

    internal static (VisualSidebarCustomer Row, double Distance)? FindBestSidebarRow(
        IReadOnlyList<VisualSidebarCustomer> rows,
        CustomerIdentityToken target,
        byte[] targetCells)
    {
        if (CurrentChat.Direct(target.VisualCustomerKey))
        {
            var row = rows.FirstOrDefault(r => CurrentChat.SameRow(r,target));
            return row == null ? null : (row,0);
        }
        if (rows.Count == 0)
            return null;

        var ranked = rows
            .Select(r => (Row: r, Dist: ComputeAvatarDistance(target, targetCells, r.Avatar)))
            .Where(x => x.Dist <= (target.AvatarIsDistinct ? CustomerIdentityResolver.MaxStrongAvatarDistance : 5))
            .OrderBy(x => x.Dist)
            .ToArray();

        if (ranked.Length == 0 || (ranked.Length >= 2 && ranked[1].Dist - ranked[0].Dist < 6.0))
            return null;

        return ranked[0];
    }

    internal static (bool Matched, double? AvatarDistance) MatchesOpenHeader(
        VisualCustomerIdentity identity,
        CustomerIdentityToken target,
        byte[] targetCells)
    {
        if (CurrentChat.Direct(target.VisualCustomerKey) || identity.Basis == "current_chat")
            return (CurrentChat.Turn(target.VisualCustomerKey) && identity.Status == "resolved_visual_customer" &&
                identity.StoreName == target.StoreName && identity.VisualCustomerKey == target.VisualCustomerKey, null);
        if (identity.Status != "resolved_visual_customer" ||
            !string.Equals(identity.StoreName, target.StoreName, StringComparison.Ordinal) ||
            identity.HeaderAvatar is null)
        {
            return (false, null);
        }

        double dist = ComputeAvatarDistance(target, targetCells, identity.HeaderAvatar);
        if (string.Equals(identity.VisualCustomerKey, target.VisualCustomerKey, StringComparison.Ordinal))
            return (true, dist);

        return (dist <= (target.AvatarIsDistinct ? CustomerIdentityResolver.MaxSelectedAvatarDistance : 5), dist);
    }

    private static double ComputeAvatarDistance(CustomerIdentityToken token, byte[] decodedCells, BlurryAvatarVector other)
    {
        if (string.Equals(token.AvatarShortHash, other.ShortHash, StringComparison.Ordinal))
            return 0.0;
        if (decodedCells.Length != 48 || other.Cells48.Length != 48)
            return 999.0;

        double sumSq = 0;
        for (int i = 0; i < 48; i++)
        {
            int d = decodedCells[i] - other.Cells48[i];
            sumSq += d * d;
        }
        return Math.Sqrt(sumSq / 48.0);
    }

    private static byte[] TryDecodeCells48(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex) || hex.Length != 96)
            return [];
        try { return Convert.FromHexString(hex); }
        catch { return []; }
    }


    private void WriteAudit(
        string action,
        string? detail,
        string storeName,
        CustomerIdentityToken? customer,
        InboundQueueEntry? queueEntry,
        InboundAdmittedTicket? ticket,
        DeferredCallbackEntry? callback,
        CustomerTailAnchor? freshAnchor,
        double? headerAvatarDist,
        int silentActions)
    {
        _auditWriter?.WriteLine(JsonSerializer.Serialize(new
        {
            timestamp = DateTimeOffset.Now,
            action,
            detail,
            storeName,
            lockedCustomer = customer is null ? null : new
            {
                customer.StoreName,
                customer.VisualCustomerKey,
                customer.RawNickname,
                customer.FirstVisibleChar,
                customer.AvatarShortHash
            },
            queueSeq = queueEntry?.QueueSeq,
            ticketId = ticket?.TicketId,
            callbackId = callback?.CallbackId,
            callbackStatus = callback?.Status,
            freshTailAnchorId = freshAnchor?.AnchorId,
            matchedHeaderAvatarDistance = headerAvatarDist,
            silentUiActionsPerformed = silentActions
        }, Json));
    }

    public void Dispose() => _auditWriter?.Dispose();
}

/// <summary>
/// Real live adapter binding SessionDispatcher to 100% Silent Background WorkbenchNavigator + Stage 2 Pipeline.
/// </summary>
internal sealed class SilentLiveWorkbenchDispatchPort : IWorkbenchDispatchPort
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    [DllImport("user32.dll")]
    private static extern bool IsChild(IntPtr hWndParent, IntPtr hWnd);

    private readonly long _pddHwnd;
    private readonly string _runId;
    private readonly string _outputDir;
    private readonly WorkbenchNavigator _nav;
    private readonly AutoBubbleOcrPipeline _ocr;
    private readonly SessionMessageContinuity _continuity;
    private readonly InboundQueueTracker _queue;
    private readonly InboundWhitelistGate _whitelist;
    internal ServiceMonitor? Monitor { get; set; }
    internal int VisibleStores { get; private set; }
    private long _frameSeq;
    private readonly RecentChatProduct _product=new();

    public SilentLiveWorkbenchDispatchPort(
        long pddHwnd,
        string runId,
        string outputDir,
        WorkbenchNavigator nav,
        AutoBubbleOcrPipeline ocr,
        SessionMessageContinuity continuity,
        InboundQueueTracker queue,
        InboundWhitelistGate whitelist)
    {
        _pddHwnd = pddHwnd;
        _runId = runId;
        _outputDir = outputDir;
        _nav = nav;
        _ocr = ocr;
        _continuity = continuity;
        _queue = queue;
        _whitelist = whitelist;
        Directory.CreateDirectory(_outputDir);
    }

    public (bool IsHumanOperating, string? Reason) CheckHumanForegroundActivity(double cooldownSeconds)
    {
        _nav.CheckTarget();
        long fg = WindowFinder.GetForegroundWindow();
        if (fg == 0)
            return (false, null);

        bool pddIsForeground = fg == _pddHwnd || IsChild(new IntPtr(_pddHwnd), new IntPtr(fg));
        if (!pddIsForeground)
        {
            // User is working in Chrome/WeChat/Excel while PddWorkbench is safely in the background -> ZERO conflict!
            return (false, null);
        }

        var lii = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref lii))
            return (false, null);

        uint elapsedMs = unchecked((uint)Environment.TickCount - lii.dwTime);
        if (elapsedMs <= (uint)(cooldownSeconds * 1000))
        {
            return (true, $"human_operating_pdd_foreground:idle_ms={elapsedMs}");
        }

        return (false, null);
    }

    public DispatchFrameObservation ObserveCurrentScreen(string tag)
    {
        using var frame = _nav.CaptureSilent();
        return ProcessFrame(frame, tag);
    }

    public (DispatchFrameObservation Observation, bool Verified) SwitchStoreTab(int tabIndex, string tag)
    {
        var (frame, _, ok) = _nav.SwitchStoreTab(tabIndex);
        using (frame)
            return (ProcessFrame(frame, tag), ok);
    }

    public (DispatchFrameObservation Observation, bool Verified) SwitchLeftTab(string targetTab, string tag)
    {
        var (frame, _, ok) = _nav.SwitchLeftTab(targetTab);
        using (frame)
            return (ProcessFrame(frame, tag), ok);
    }

    public (DispatchFrameObservation Observation, bool ContentChanged) ScrollSidebar(int wheelNotches, string tag)
    {
        var (frame, moved) = _nav.ScrollPaneWithCheck("left_sidebar", wheelNotches);
        using (frame)
            return (ProcessFrame(frame, tag), moved);
    }

    public bool TryClickSidebarLoadMore() => _nav.TryClickLoadMoreInSidebar();

    public DispatchFrameObservation ScrollToNewestChat(int pass)
    {
        using var frame = _nav.ScrollPane("center_chat", pass switch { 1 => -8, 2 => -12, _ => -16 });
        return ProcessFrame(frame, "dispatch-read-newest");
    }

    public (DispatchFrameObservation Observation, bool Verified) ClickSidebarRow(Rectangle rowBounds, string? priorCustomerKey, string tag, long? pendingSeq = null)
    {
        var (frame, _, ok) = _nav.ClickCustomerRow(rowBounds, priorCustomerKey);
        using (frame)
            return (ProcessFrame(frame, tag, pendingSeq, rowBounds), ok);
    }

    private DispatchFrameObservation ProcessFrame(ListenerFrame frame, string tag,
        long? pendingSeq = null, Rectangle clicked = default)
    {
        long seq = ++_frameSeq;
        var now = DateTimeOffset.Now;
        string pngName = $"{seq:D6}-{tag}.png";
        string fullPng = Path.Combine(_outputDir, pngName);
        frame.Image.Save(fullPng, System.Drawing.Imaging.ImageFormat.Png);
        string sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(fullPng)));

        var state = WorkbenchNavigator.InspectScreen(frame.Image, frame.Dpi, _ocr.RecEngine);
        if (!WorkbenchHealth.Readable(state))
            throw new InvalidOperationException("pdd_layout_unreadable");
        _product.ObserveSelection(state.StoreName);
        VisibleStores = state.StoreTabs.Count;
        var chatRect = ListenerVision.Regions(frame).Messages;
        var ocrRes = _ocr.ReadChatRegion(frame.Image, chatRect, frame.Dpi, includeSystemAndTime: true);
        var rawChat = MessageDirectionClassifier.Classify(frame.Image, ocrRes, frame.Dpi);
        var dirRes = _queue.ForPendingBuyer(state.CustomerIdentity,rawChat,now);
        bool supplement=!ReferenceEquals(dirRes,rawChat);

        if (state.SidebarRows.Count > 0 && !string.IsNullOrWhiteSpace(state.StoreName) && state.StoreName != "unknown_store")
            _continuity.ObservePendingSidebarRows(state.StoreName, state.SidebarRows);

        var contStep = _continuity.ObserveFrame(
            _runId, seq, now, pngName, sha, chatRect, frame.Image, state.CustomerIdentity, dirRes,
            ocrFailed: false, captureDiscontinuity: false, emitBuyerOnly: false, dpi: frame.Dpi, recEngine: _ocr.RecEngine, verifiedRobotSupplement:supplement);

        Monitor?.Observe(state.CustomerIdentity, contStep, dirRes,
            _queue.ActiveQueue.Any(e => e.Token.VisualCustomerKey == state.CustomerIdentity?.VisualCustomerKey));
        if ((pendingSeq.HasValue || tag == "dispatch-observe") && _queue.BindSelectedPending(pendingSeq, clicked, seq, now,
            state.CustomerIdentity, state.SidebarRows, contStep))
            Console.WriteLine($"  [SessionDispatcher] current_selection frame={seq}");
        var qStep = _queue.ObserveFrame(
            _runId, seq, now, frame.Image, frame.Dpi, _ocr.RecEngine,
            state.CustomerIdentity, state.SidebarRows, contStep.ActiveChatTailIsBuyer, contStep.LastBuyerAnchor,supplement);

        var gateStep = _whitelist.EvaluateFrame(
            _runId, seq, now, pngName, sha, state.CustomerIdentity, dirRes, contStep, qStep);

        var retainedTicket = _whitelist.ResumeAdmittedTicket(gateStep, state.CustomerIdentity, contStep);
        if (retainedTicket is not null && gateStep.Ticket is null)
            gateStep = gateStep with { Ticket = retainedTicket };
        if (gateStep.Ticket is { RequiresImmediateHumanHandoff:true } sale &&
            sale.RiskTags.SequenceEqual(["active_after_sales_card"]) && state.ActiveRightTab=="buyer_orders" &&
            sale.CustomerToken.VisualCustomerKey==state.CustomerIdentity.VisualCustomerKey)
        {
            var panel=WorkbenchNavigator.ReadRightPanel(frame.Image,frame.Dpi,_ocr.RecEngine);
            var ids=panel.OrderIds.Distinct().ToArray();
            if(ids.Length==1 && panel.AllLines.Any(t=>System.Text.RegularExpressions.Regex.IsMatch(t,@"^全部\s*1(?!\d)")))
            {
                string material=ids[0]+"|"+sale.CustomerToken.VisualCustomerKey.Split(':').Last();
                var digest=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(material)));
                gateStep=gateStep with {Ticket=sale with {SaleReviewKey="sale:"+digest}};
            }
        }
        if (tag is "dispatch-before-deepseek" or "dispatch-read-newest" && gateStep.Ticket is { } candidate &&
            contStep.ActiveChatTailIsBuyer == true && candidate.LastBuyerAnchor.AnchorId == contStep.LastBuyerAnchor?.AnchorId)
        {
            var context = ConversationContext.Read(frame, state, rawChat, _ocr.RecEngine);
            context=_product.Resolve(context,candidate,now,
                rawChat.Elements.Count(e=>e.Direction=="structured_card"),rawChat.UncertainCount>0);
            context=context with {ReplyLimit=WorkbenchNavigator.VisibleReplyLimit(_nav.CheckedDraftEditorBounds(frame),frame.Dpi)};
            bool verified=context.VerifyHoodie(frame,_ocr.RecEngine,dirRes);
            Console.WriteLine($"  [Conversation] category={context.Category} source={context.Source} turns={context.Turns.Count} verifiedHoodie={verified} continuedProduct={context.Continued} clippedTitle={context.ClippedTitle?.Length>0}");
            gateStep = gateStep with { Ticket = candidate with { Context=context, HeavyHoodieVerifiedOnScreen=verified } };
        }

        return new DispatchFrameObservation(seq, now, pngName, sha, state, contStep, qStep, gateStep, dirRes);
    }

    public InboundAdmittedTicket? RereadTurn(DispatchFrameObservation frame, InboundQueueEntry current) =>
        frame.FrameSequence == _frameSeq && frame.Directions is { } direction
            ? _whitelist.Rebuild(_runId, frame, direction, _continuity, current) : null;
}

internal static class SessionDispatcherRunner
{
    // A confirmation ticket is never a send approval. Keep it out of the
    // editor even when resuming an older callback.
    internal static bool SaveForReview(OrderedReplyLedger ledger,CourierTasks tasks,bool live,
        string ticketId,CustomerIdentityToken customer,string anchor,string draft)
    {
        if (string.IsNullOrWhiteSpace(draft) || ledger.IsAnchorAlreadyHandled(customer.VisualCustomerKey,anchor))
            return false;
        ledger.RecordDraftPlacement(ticketId,customer,anchor,draft,"DraftSavedForReview","local_only_no_paste");
        if (live && tasks.Review(customer.StoreName,customer.RawNickname,"confirm:"+ticketId,
            "待确认草稿","仅保存到本地，未发送","核对当前对话后再处理",draft)==null)
            Console.WriteLine($"  [MerchantConfirm] reminder_unavailable ticket={ticketId} ledger_saved=true");
        return true;
    }

    public static int Command(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args.Length is < 4 or > 5 ||
            args[0] != "--dispatch-listen" ||
            string.IsNullOrWhiteSpace(args[1]) ||
            !int.TryParse(args[2], out int durationSeconds) || durationSeconds < 0 || durationSeconds > 86400 ||
            !int.TryParse(args[3], out int expectedSession) || expectedSession <= 0)
        {
            Console.Error.WriteLine("Usage: --dispatch-listen <output-root> <0-or-seconds> <expected-session> [--auto-send]");
            return 2;
        }
        bool cliAutoSend = args.Length == 5 && args[4] == "--auto-send";
        if (cliAutoSend && Environment.GetEnvironmentVariable("VISIONSELLER_ALLOW_SEND") != "1")
        {
            Console.Error.WriteLine("Automatic sending is disabled. Read the README before opting in.");
            return 2;
        }

        using var caller = System.Diagnostics.Process.GetCurrentProcess();
        if (caller.SessionId != expectedSession)
        {
            Console.Error.WriteLine($"dispatch_session_mismatch: expected={expectedSession} actual={caller.SessionId}");
            return 1;
        }

        var group = Environment.GetEnvironmentVariable("P014_RECOVERY_GROUP");
        bool managed = Guid.TryParseExact(group, "N", out _);
        var health = new WorkbenchHealth(Path.GetFullPath(args[1]), cliAutoSend,
            managed ? group! : Guid.NewGuid().ToString("N"));
        WindowCandidate targetWin;
        while (true)
        {
            var windows = WindowFinder.FindPddMainWindows();
            string probe = WorkbenchHealth.Probe(windows);
            if (probe == "bound")
            {
                targetWin = windows[0];
                health.Publish("checking");
                break;
            }
            health.Publish(probe);
            if (!managed || durationSeconds != 0) return WorkbenchHealth.LostWindow;
            if (File.Exists(Path.Combine(args[1], "STOP.flag"))) return 0;
            Thread.Sleep(5000);
        }

        var runId = Guid.NewGuid().ToString("N")[..12];
        var runDir = Path.Combine(Path.GetFullPath(args[1]), $"dispatch-{DateTime.Now:yyyyMMdd-HHmmss}-{runId}");
        Directory.CreateDirectory(runDir);

        using var lease = WorkbenchLease.Acquire(WorkbenchLease.Names);
        using var ocr = AutoBubbleOcrPipeline.TryCreateDefault()
            ?? throw new InvalidOperationException("paddle_ocr_pipeline_unavailable");
        using var continuity = new SessionMessageContinuity(
            Path.Combine(runDir, "customer-messages.jsonl"),
            Path.Combine(runDir, "customer-tail-anchors.jsonl"));
        using var queue = new InboundQueueTracker(Path.Combine(runDir, "inbound-queue.jsonl"));
        using var whitelist = new InboundWhitelistGate(Path.Combine(runDir, "inbound-whitelist.jsonl"));
        var callbacks = new DeferredCallbackBook(Path.Combine(runDir, "pending-callbacks.json"));

        var nav = new WorkbenchNavigator(targetWin.Hwnd, targetWin.ProcessId, ocr.RecEngine)
            { EditorEvidenceDirectory = runDir, Health = health };
        CurrentChat.Enabled = true;
        var port = new SilentLiveWorkbenchDispatchPort(targetWin.Hwnd, runId, runDir, nav, ocr, continuity, queue, whitelist);
        using var dispatcher = new SessionDispatcher(port, queue, callbacks, Path.Combine(runDir, "session-dispatch.jsonl"),
            surveyStores: true);

        var dsConfig = DeepSeekAgentConfig.Load();
        // The draft-only launcher must remain draft-only even if a saved config enables sending.
        bool autoSendEnabled = cliAutoSend;
        var toolBackend = new SilentLiveWorkbenchToolBackend(nav, ocr);
        using var toolExecutor = new ToolWhitelistExecutor(toolBackend, Path.Combine(runDir, "tool-whitelist-audit.jsonl"));
        using var planner = !string.IsNullOrWhiteSpace(dsConfig.ApiKey)
            ? new DeepSeekAgentPlanner(dsConfig, toolExecutor, auditJsonlPath: Path.Combine(runDir, "deepseek-agent.jsonl"))
            : null;

        using var outboundGate = new OutboundReplyGate(Path.Combine(runDir, "outbound-whitelist.jsonl"));
        var replyLedger = new OrderedReplyLedger(Path.Combine(runDir, "ordered-reply-ledger.json"));
        var outboundPort = new SilentLiveWorkbenchOutboundPort(runId, runDir, nav, ocr, continuity, queue, port);
        var outboundSender = new WorkbenchOutboundSender(outboundPort, outboundGate, replyLedger, queue, callbacks, autoSendEnabled);
        var confirmationLedger = new OrderedReplyLedger(Path.Combine(Path.GetFullPath(args[1]), "confirmation-draft-ledger.json"));
        string projectRoot = Directory.GetParent(Path.GetFullPath(args[1]))!.FullName;
        var courier = new CourierTasks(Path.GetFullPath(args[1]), message => DraftDesktopNotification.Show(projectRoot, message));
        var monitor = new ServiceMonitor(runDir, courier, autoSendEnabled);
        port.Monitor = monitor;
        using var log = new ListenerLog(runDir, "session-dispatcher", savesScreenshots: true);
        using var watcher = new WakeWatcher(WorkbenchPaths.DbRoot, WorkbenchPaths.PddLogRoot, log, logIndividualNotifications: true);

        using var stop = durationSeconds == 0
            ? new CancellationTokenSource()
            : new CancellationTokenSource(TimeSpan.FromSeconds(durationSeconds));

        void Manual(CustomerIdentityToken customer, string reason, string turn)
        {
            Console.WriteLine($"  [ManualReview] store={customer.StoreName} cust={customer.RawNickname} reason={reason}");
            monitor.Manual(customer, reason, turn);
        }

        var photos=new FleeceLining();
        void FinishPhoto(string ticket,CustomerIdentityToken target,string anchor,OutboundExecutionSummary sent)
        {
            if(!autoSendEnabled || !photos.Take(ticket,target,anchor,sent)) return;
            string status;
            try
            {
                status=outboundPort.PhotoPane is {} pane && pane.Customer.VisualCustomerKey==target.VisualCustomerKey
                    ? nav.SendFleecePhoto(pane,anchor,Path.Combine(runDir,$"fleece-{sent.LedgerRecord!.ReplySeq:D6}.png"))
                    : "text_pane_not_confirmed";
            }
            catch(Exception ex) { status="image_error_"+ex.GetType().Name; }
            Console.WriteLine($"  [FleecePhoto] ticket={ticket} text=verified image={status}");
            if(status!="verified_on_screen")
                courier.Review(target.StoreName,target.RawNickname,"fleece:"+ticket,"加绒内里图待核对",
                    "文字已发，图片未确认","请查看当前聊天记录，缺图时补发内里图，勿重复发文字。");
        }

        void HandleDispatchedStep(DispatchStepResult stepRes)
        {
            if (stepRes.Action == "callback_aborted_or_cancelled" && stepRes.CallbackEntry is { } cancelled)
                courier.RecordResult(cancelled.TicketId, stepRes.Action);
            if (stepRes.Action is "session_retry_limit_handoff" or "relocation_failed_handoff" && stepRes.LockedCustomer is { } lost)
                Manual(lost, stepRes.Action, runId + ":" + stepRes.ActiveQueueEntry?.QueueSeq);
            if (stepRes.CallbackEntry is { } stopped && (stepRes.Action == "background_handoff" || stepRes.Detail == "callback_retry_limit"))
            {
                replyLedger.LockHandoffAnchor(stopped.TicketId, stopped.CustomerToken, stopped.ParkedBuyerAnchor.AnchorId,
                    stepRes.Detail ?? stepRes.Action, DateTimeOffset.Now);
                Manual(stopped.CustomerToken, stepRes.Action, stopped.ParkedBuyerAnchor.AnchorId);
                return;
            }
            if (stepRes.Action == "callback_ready_for_draft_fill" && stepRes.CallbackEntry is { } draftCallback)
            {
                HandleConfirmation(draftCallback.TicketId, draftCallback.CustomerToken, draftCallback.ParkedBuyerAnchor.AnchorId,
                    draftCallback.PreparedReplyDraft ?? "", draftCallback.CallbackId);
                return;
            }
            if (stepRes.Action == "callback_ready_for_outbound_send" && stepRes.CallbackEntry is { } cb)
            {
                var sendRes = outboundSender.ProcessCandidateReply(
                    cb.TicketId,
                    cb.CallbackId,
                    cb.CustomerToken,
                    cb.ParkedBuyerAnchor.AnchorId,
                    cb.PreparedReplyDraft ?? "",
                    cb.VerifiedWorkbenchFacts ?? [cb.BuyerQuestionSummary]);
                FinishPhoto(cb.TicketId,cb.CustomerToken,cb.ParkedBuyerAnchor.AnchorId,sendRes);
                courier.RecordResult(cb.TicketId, sendRes.Outcome);
                if (sendRes is { Outcome:"blocked_by_outbound_whitelist", FreshCustomerMatched:true, FreshTailIsBuyer:true,
                        FreshBuyerAnchorId:not null } && sendRes.FreshBuyerAnchorId != cb.ParkedBuyerAnchor.AnchorId &&
                    sendRes.GateResult?.TriggeredRules.All(r => r.StartsWith("pre_send_buyer_anchor_changed:", StringComparison.Ordinal)) == true)
                    dispatcher.RequestFreshTurn(cb.CustomerToken, cb.ParkedBuyerAnchor.AnchorId, "callback_before_send");
                else if (sendRes.Outcome is not ("deferred_before_paste" or "reread_current_turn")) dispatcher.EndVisit();
                monitor.Outbound(cb.CustomerToken, cb.ParkedBuyerAnchor.AnchorId, sendRes);
                Console.WriteLine($"  [Stage6 Callback] cust={cb.CustomerToken.RawNickname} outcome={sendRes.Outcome} detail={sendRes.Detail}");
                return;
            }

            if (stepRes.Action == "inbound_session_opened_and_locked" && stepRes.AdmittedTicket is { } ticket)
            {
                void HandoffRisk(InboundAdmittedTicket blocked)
                {
                    dispatcher.EndVisit();
                    queue.ParkForHumanHandoff(blocked.CustomerToken.VisualCustomerKey, blocked.LastBuyerAnchor.AnchorId,
                        blocked.AdmittedFrameSequence, DateTimeOffset.Now);
                    dispatcher.HoldStoreForHuman(blocked.CustomerToken.StoreName);
                    var turn=blocked.LastBuyerAnchor.AnchorId;
                    if (blocked.RiskTags.SequenceEqual(["active_after_sales_card"]) &&
                        CurrentChat.Turn(blocked.CustomerToken.VisualCustomerKey))
                    {
                        queue.RememberParkedCard(blocked,DateTimeOffset.Now);
                        // Same frame contents survive a switch in selection generation.
                        // Deduplicate notifications only, never authorize an action.
                        if(blocked.SaleReviewKey!=null) turn=blocked.SaleReviewKey;
                    }
                    Manual(blocked.CustomerToken, "inbound_redline", turn);
                    replyLedger.LockHandoffAnchor(
                        blocked.TicketId, blocked.CustomerToken, blocked.LastBuyerAnchor.AnchorId,
                        "inbound_redline:" + string.Join(",", blocked.RiskTags), DateTimeOffset.Now);
                }
                if (ticket.RequiresImmediateHumanHandoff) { HandoffRisk(ticket); return; }

                if (planner is null)
                {
                    dispatcher.EndVisit();
                    Manual(ticket.CustomerToken, "planner_unavailable", ticket.LastBuyerAnchor.AnchorId);
                    queue.FinishEntry(ticket.InboundQueueSeq, ticket.CustomerToken, ticket.LastBuyerAnchor.AnchorId,
                        false, ticket.AdmittedFrameSequence, DateTimeOffset.Now);
                    return;
                }

                if (confirmationLedger.IsAnchorAlreadyHandled(ticket.CustomerToken.VisualCustomerKey, ticket.LastBuyerAnchor.AnchorId))
                {
                    queue.FinishEntry(ticket.InboundQueueSeq, ticket.CustomerToken, ticket.LastBuyerAnchor.AnchorId,
                        false, ticket.AdmittedFrameSequence, DateTimeOffset.Now);
                    dispatcher.HoldStoreForHuman(ticket.CustomerToken.StoreName);
                    dispatcher.EndVisit();
                    Console.WriteLine($"  [MerchantConfirm] cust={ticket.CustomerToken.RawNickname} outcome=draft_fill_already_handled");
                    return;
                }
                var prepared = dispatcher.PrepareForReasoning(ticket, replyLedger);
                if (prepared is null) return;
                ticket = prepared;
                if (ticket.RequiresImmediateHumanHandoff) { HandoffRisk(ticket); return; }
                monitor.Admit(ticket, stepRes.ActiveQueueEntry);

                var localPlan = courier.Prepare(ticket, () => toolExecutor.Execute(
                    new ToolCallRequest("courier-" + ticket.TicketId, CourierTasks.Tool, "{\"scroll_more\":false}"),
                    ticket.CustomerToken), autoSendEnabled);
                if (localPlan == null && FleeceLining.NeedsOrderCheck(ticket))
                {
                    var orders = toolExecutor.Execute(new ToolCallRequest("fleece-" + ticket.TicketId,
                        CourierTasks.Tool, "{\"scroll_more\":false}"), ticket.CustomerToken);
                    if (!orders.CustomerLockVerified)
                        localPlan = new AgentPlanOutcome("aborted_session_drift", "加绒发货", null, [],
                            orders.BlockOrErrorReason ?? "post_tool_customer_drift", 1, [CourierTasks.Tool], 0);
                    else
                        ticket = FleeceLining.ApplyOrderEvidence(ticket, orders);
                    Console.WriteLine($"  [FleecePhoto] ticket={ticket.TicketId} lock={orders.CustomerLockVerified} emptyOrders={ticket.Context?.EmptyOrderPanel}");
                }
                var outcome = localPlan ?? planner.PlanCurrentSessionAsync(ticket, stop.Token).GetAwaiter().GetResult();

                if (localPlan != null)
                    Console.WriteLine($"  [CourierPlan] decision={outcome.Decision} reason={outcome.HandoffOrConfirmReason}");
                else
                    Console.WriteLine($"  [Stage4-5 DeepSeek] cust={ticket.CustomerToken.RawNickname} decision={outcome.Decision} tools=[{string.Join(",", outcome.ToolsInvoked)}] ({outcome.ElapsedMs}ms) draft={outcome.ReplyDraft}");

                if (outcome.Decision == "aborted_session_drift" && outcome.DeferredCallbackId == null &&
                    outcome.HandoffOrConfirmReason is { } drift &&
                    (drift == "post_tool_customer_drift" || drift.StartsWith("pre_tool_customer_mismatch:", StringComparison.Ordinal)) &&
                    dispatcher.TryRecoverToolDrift(ticket, drift.Split(':')[0])) return;

                if (outcome.Decision == "auto_reply_ready" && !string.IsNullOrWhiteSpace(outcome.ReplyDraft))
                {
                    if(autoSendEnabled && outcome.IntentCategory=="加绒内里实拍" &&
                        FleeceLining.CaptionFor(ticket)==outcome.ReplyDraft)
                    {
                        photos.Register(ticket);
                        Console.WriteLine($"  [FleecePhoto] ticket={ticket.TicketId} image=planned");
                    }
                    if (autoSendEnabled && dispatcher.DeferIfHumanActive(ticket, outcome.ReplyDraft,
                        outcome.VerifiedWorkbenchFacts ?? [ticket.SanitizedBuyerTranscript])) return;
                    var sendRes = outboundSender.ProcessCandidateReply(
                        ticket.TicketId,
                        callbackId: null,
                        ticket.CustomerToken,
                        ticket.LastBuyerAnchor.AnchorId,
                        outcome.ReplyDraft,
                        outcome.VerifiedWorkbenchFacts ?? [ticket.SanitizedBuyerTranscript]);
                    FinishPhoto(ticket.TicketId,ticket.CustomerToken,ticket.LastBuyerAnchor.AnchorId,sendRes);
                    courier.RecordResult(ticket.TicketId, sendRes.Outcome);
                    if (autoSendEnabled && outcome.IntentCategory=="商品链接待核实")
                        courier.Review(ticket.CustomerToken.StoreName,ticket.CustomerToken.RawNickname,
                            "link:"+ticket.LastBuyerAnchor.AnchorId,"商品链接","买家要商品链接","核实对应商品后发送商品卡");
                    if (autoSendEnabled && outcome.IntentCategory=="裤装规格待核实")
                        courier.Review(ticket.CustomerToken.StoreName,ticket.CustomerToken.RawNickname,
                            "spec:"+ticket.LastBuyerAnchor.AnchorId,"核实商品规格","卫裤加绒选项未核实","查看该链接实际规格后答复");
                    dispatcher.HandleOutboundOutcome(ticket, sendRes, replyLedger);
                    monitor.Outbound(ticket.CustomerToken, ticket.LastBuyerAnchor.AnchorId, sendRes);
                    Console.WriteLine($"  [Stage6 Outbound] cust={ticket.CustomerToken.RawNickname} autoSend={autoSendEnabled} outcome={sendRes.Outcome} detail={sendRes.Detail}");
                }
                else if (outcome.Decision == "await_merchant_confirm" && !string.IsNullOrWhiteSpace(outcome.ReplyDraft))
                {
                    HandleConfirmation(ticket.TicketId, ticket.CustomerToken, ticket.LastBuyerAnchor.AnchorId,
                        outcome.ReplyDraft, outcome.DeferredCallbackId);
                }
                else
                {
                    dispatcher.EndVisit();
                    if (outcome.HandoffOrConfirmReason?.StartsWith("quality_review:")==true && autoSendEnabled)
                        courier.Review(ticket.CustomerToken.StoreName,ticket.CustomerToken.RawNickname,
                            "quality:"+ticket.LastBuyerAnchor.AnchorId,"话术复核",outcome.HandoffOrConfirmReason[15..],"核实商品或上下文后答复");
                    else if (localPlan == null || outcome.HandoffOrConfirmReason == "courier_task_unavailable")
                        Manual(ticket.CustomerToken, outcome.HandoffOrConfirmReason == "serial_planning_timeout"
                            ? "serial_planning_timeout" : outcome.Decision, ticket.LastBuyerAnchor.AnchorId);
                    replyLedger.LockHandoffAnchor(
                        ticket.TicketId, ticket.CustomerToken, ticket.LastBuyerAnchor.AnchorId,
                        $"{outcome.Decision}:{outcome.HandoffOrConfirmReason}", DateTimeOffset.Now);
                    if (!string.IsNullOrWhiteSpace(ticket.CustomerToken.VisualCustomerKey))
                        queue.ParkForHumanHandoff(ticket.CustomerToken.VisualCustomerKey, ticket.LastBuyerAnchor.AnchorId, ticket.AdmittedFrameSequence, DateTimeOffset.Now);
                    dispatcher.HoldStoreForHuman(ticket.CustomerToken.StoreName);
                    if (outcome.DeferredCallbackId is { } pendingId)
                        callbacks.ResolveWithoutReply(pendingId, outcome.Decision, DateTimeOffset.Now);
                }
            }
        }

        void HandleConfirmation(string ticketId, CustomerIdentityToken customer, string anchor, string draft,
            string? callbackId)
        {
            dispatcher.EndVisit();
            var now=DateTimeOffset.Now;
            bool saved=SaveForReview(confirmationLedger,courier,autoSendEnabled,ticketId,customer,anchor,draft);
            queue.FinishEntry(null,customer,anchor,false,0,now);
            if (callbackId!=null) callbacks.ResolveWithoutReply(callbackId,"local_review_only",now);
            Console.WriteLine($"  [MerchantConfirm] store={customer.StoreName} outcome=local_review_only saved={saved} editor_touched=false");
        }

        ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += onCancel;
        try
        {
            Console.WriteLine($"[P0-14 FullPipeline] version=VisionSeller-preview 启动 1~6 步全链路后台静默客服 (runId={runId}, deepseek={planner is not null}, autoSend={autoSendEnabled}, dir={runDir})");
            bool yielded = false;
            try
            {
                var first = dispatcher.Step();
                yielded = first.Action == "yielded_to_human";
                Console.WriteLine($"[SessionDispatcher] Baseline -> action={first.Action} store={first.ActiveStoreName} detail={first.Detail}");
                HandleDispatchedStep(first);
                health.Complete(yielded, port.VisibleStores);
            }
            catch (Exception firstEx) when (!stop.IsCancellationRequested)
            {
                int code = health.Fail(firstEx);
                Console.WriteLine($"  [Failed] baseline_error: {firstEx.GetType().Name}: {firstEx.Message} exit={code}");
                if (code != 0) return code;
            }

            long nextHealth = Environment.TickCount64 + 30000;
            while (!stop.IsCancellationRequested)
            {
                if (Environment.TickCount64 >= nextHealth)
                {
                    Console.WriteLine($"[Heartbeat] active={queue.ActiveQueue.Count} callbacks={callbacks.AllEntries.Count(e => e.ResolvedAt is null)} at={DateTimeOffset.Now:O}");
                    nextHealth = Environment.TickCount64 + 30000;
                }
                // Event-driven sleep: wait on WakeWatcher file signal, waking faster only if callbacks/queue are active
                bool hasPendingWork = dispatcher.ServingCurrent || health.Failures != 0 || dispatcher.SurveyPending ||
                    callbacks.AllEntries.Any(e => e.ResolvedAt is null) || queue.ActiveQueue.Count > 0;
                using var stepTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                monitor.Update(queue, replyLedger, callbacks, DateTimeOffset.Now);
                stepTimeout.CancelAfter(TimeSpan.FromMilliseconds(yielded ? 1000 : hasPendingWork ? 1500 : 12000));

                try
                {
                    _ = watcher.TakeAsync(stepTimeout.Token).GetAwaiter().GetResult();
                    Thread.Sleep(280);
                }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                {
                    // Pending work tick woke us up
                }

                if (stop.IsCancellationRequested)
                    break;

                try
                {
                    var stepRes = dispatcher.Step();
                    yielded = stepRes.Action == "yielded_to_human";
                    if (stepRes.Action != "idle_no_pending_work")
                    {
                        Console.WriteLine($"[SessionDispatcher] action={stepRes.Action} store={stepRes.ActiveStoreName} cust={stepRes.LockedCustomer?.RawNickname ?? "<no_locked_customer>"} uiActions={stepRes.SilentUiActionsPerformed} detail={stepRes.Detail}");
                        HandleDispatchedStep(stepRes);
                    }
                    health.Complete(yielded, port.VisibleStores);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception stepEx)
                {
                    int code = health.Fail(stepEx);
                    int consecutiveErrors = health.Failures;
                    string msg = $"[{DateTime.Now:HH:mm:ss}] step_error#{consecutiveErrors}: {stepEx.GetType().Name}: {stepEx.Message}";
                    Console.WriteLine($"  [Failed] {msg} exit={code}");
                    try { File.AppendAllText(Path.Combine(runDir, "errors.log"), msg + Environment.NewLine + stepEx + Environment.NewLine); } catch { }
                    if (code != 0) return code;
                    int backoffMs = 1500 * consecutiveErrors;
                    try { Task.Delay(backoffMs, stop.Token).GetAwaiter().GetResult(); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }

        return 0;
    }
}
