using System.Drawing;
using System.Drawing.Imaging;
using System.Security.Cryptography;

namespace PddP014Capture;

internal sealed record PostSendBubbleCheck(
    bool CustomerStillLocked,
    bool ServiceBlueBubbleConfirmedOnScreen,
    string? ObservedTailServiceText,
    string ScreenshotPng,
    string ScreenshotSha256);

internal interface IWorkbenchOutboundPort
{
    (VisualCustomerIdentity Identity, CustomerTailAnchor? TailAnchor, bool? TailIsBuyer, string ScreenshotPng)
        CapturePreSendFreshState(string tag, CustomerIdentityToken target);

    (bool Dispatched, string? AbortReason, PostSendBubbleCheck? PostCheck)
        SendApprovedAndVerifyOnScreen(OutboundGateCheckResult gateApproval, CustomerIdentityToken expectedCustomer, string expectedReplyText, string tag);
}

internal sealed record OutboundExecutionSummary(
    string Outcome,                     // "settled_sent_and_verified_on_screen" | "recorded_draft_only" | "blocked_by_outbound_whitelist" | "already_handled_idempotent_skip" | "aborted_send_not_dispatched" | "sent_but_onscreen_bubble_unconfirmed"
    string? Detail,
    OrderedReplyRecord? LedgerRecord,
    OutboundGateCheckResult? GateResult,
    string? FreshBuyerAnchorId = null,
    bool FreshCustomerMatched = false,
    bool? FreshTailIsBuyer = null);

/// <summary>
/// Stage 6 Outbound Reply Executor & On-Screen Verifier ("WorkbenchOutboundSender"):
/// Executes the strict 4-phase closing sequence for every auto-reply or ready callback:
///  Phase 1: Idempotency check against OrderedReplyLedger (never reply twice to the same Customer + BuyerAnchorId).
///  Phase 2: Capture fresh WGC frame millisecond before sending & run OutboundReplyGate (3rd hard whitelist:
///           blocks diversion, unauthorized money promises, hallucinated order/tracking IDs, customer drift, or buyer follow-up).
///  Phase 3: If DraftOnlyMode == true -> record approved draft in OrderedReplyLedger without clicking Send;
///           If AutoSendEnabled == true -> Unicode clipboard paste, verify editor text, then click Send.
///  Phase 4: Visually verify on a post-send WGC frame that the right-aligned blue `service` bubble matching our
///           text actually appeared on screen before marking OrderedReplyLedger = "SettledVerifiedOnScreen"!
/// </summary>
internal sealed class WorkbenchOutboundSender
{
    private readonly IWorkbenchOutboundPort _port;
    private readonly OutboundReplyGate _gate;
    private readonly OrderedReplyLedger _ledger;
    private readonly InboundQueueTracker _queue;
    private readonly DeferredCallbackBook _callbacks;
    private readonly bool _autoSendEnabled;

    public WorkbenchOutboundSender(
        IWorkbenchOutboundPort port,
        OutboundReplyGate gate,
        OrderedReplyLedger ledger,
        InboundQueueTracker queue,
        DeferredCallbackBook callbacks,
        bool autoSendEnabled)
    {
        _port = port;
        _gate = gate;
        _ledger = ledger;
        _queue = queue;
        _callbacks = callbacks;
        _autoSendEnabled = autoSendEnabled;
    }

    public OutboundExecutionSummary ProcessCandidateReply(
        string ticketId,
        string? callbackId,
        CustomerIdentityToken targetCustomer,
        string expectedBuyerAnchorId,
        string candidateReplyDraft,
        IReadOnlyList<string> verifiedFactCorpus,
        bool merchantExplicitlyApproved = false)
    {
        // Phase 1: Idempotency check (even across restarts!)
        if (_ledger.IsAnchorAlreadyHandled(targetCustomer.VisualCustomerKey, expectedBuyerAnchorId))
        {
            _queue.FinishEntry(null, targetCustomer, expectedBuyerAnchorId, false, 0, DateTimeOffset.Now);
            if (callbackId is not null)
                _callbacks.ResolveWithoutReply(callbackId, "anchor_already_handled", DateTimeOffset.Now);
            return new OutboundExecutionSummary(
                "already_handled_idempotent_skip",
                "anchor_already_settled_in_ordered_reply_ledger",
                null,
                null);
        }

        // Phase 2: Fresh WGC capture + 3rd Hard Whitelist (OutboundReplyGate)
        var pre = _port.CapturePreSendFreshState("outbound-presend", targetCustomer);
        var gateRes = _gate.EvaluateDraft(
            candidateReplyDraft,
            targetCustomer,
            expectedBuyerAnchorId,
            verifiedFactCorpus,
            pre.Identity,
            pre.TailAnchor,
            pre.TailIsBuyer,
            merchantExplicitlyApproved);

        if (!gateRes.Approved)
        {
            var blockedRec = _ledger.RecordBlockedAttempt(
                ticketId, targetCustomer, expectedBuyerAnchorId, candidateReplyDraft,
                gateRes.BlockReason ?? "outbound_whitelist_blocked", DateTimeOffset.Now);

            bool matched = SessionDispatcher.MatchesOpenHeader(pre.Identity, targetCustomer,
                DecodeCells(targetCustomer.AvatarCells48Hex)).Matched;
            // A new buyer bubble changes the live turn digest as well as the
            // anchor. Never send the old answer. Re-admit the visible pane from
            // scratch on the next serial step, without parking it as handled.
            if (!matched && pre.TailIsBuyer == true && pre.TailAnchor is { } latest &&
                pre.Identity.StoreName == targetCustomer.StoreName &&
                latest.VisualCustomerKey == pre.Identity.VisualCustomerKey &&
                latest.AnchorId != expectedBuyerAnchorId &&
                CurrentChat.SameSelection(targetCustomer, latest.VisualCustomerKey) &&
                gateRes.TriggeredRules.All(r =>
                    r.StartsWith("pre_send_buyer_anchor_changed:", StringComparison.Ordinal) ||
                    r.StartsWith("pre_send_customer_header_mismatch:", StringComparison.Ordinal)))
            {
                if (callbackId != null)
                    _callbacks.ResolveWithoutReply(callbackId, "stale_turn_discarded", DateTimeOffset.Now);
                return new("reread_current_turn", "discarded_before_paste", blockedRec,
                    gateRes, latest.AnchorId, false, true);
            }
            bool newerBuyerTurn = matched && pre.TailIsBuyer == true && pre.TailAnchor is not null &&
                pre.TailAnchor.AnchorId != expectedBuyerAnchorId &&
                gateRes.TriggeredRules.All(r => r.StartsWith("pre_send_buyer_anchor_changed:", StringComparison.Ordinal));
            if (!newerBuyerTurn)
                _queue.FinishEntry(null, targetCustomer,
                    matched ? pre.TailAnchor?.AnchorId ?? expectedBuyerAnchorId : expectedBuyerAnchorId,
                    matched && pre.TailIsBuyer == false, 0, DateTimeOffset.Now);
            if (callbackId is not null)
                _callbacks.ResolveWithoutReply(callbackId, gateRes.BlockReason ?? "outbound_blocked", DateTimeOffset.Now);

            return new OutboundExecutionSummary(
                "blocked_by_outbound_whitelist",
                gateRes.BlockReason,
                blockedRec,
                gateRes, pre.TailAnchor?.AnchorId, matched, pre.TailIsBuyer);
        }

        var ledgerEntry = _ledger.BeginApprovedReply(
            ticketId,
            callbackId,
            targetCustomer,
            expectedBuyerAnchorId,
            gateRes.CleanedReplyText,
            draftOnlyMode: !_autoSendEnabled,
            DateTimeOffset.Now);

        // Phase 3A: Safe Draft-Only Mode (when autoSendEnabled == false in config)
        if (!_autoSendEnabled)
        {
            if (callbackId is not null)
                _callbacks.MarkCompletedReplied(callbackId, DateTimeOffset.Now, "outbound_approved_draft_only");
            _queue.ParkForHumanHandoff(targetCustomer.VisualCustomerKey, expectedBuyerAnchorId, 0, DateTimeOffset.Now);

            return new OutboundExecutionSummary(
                "recorded_draft_only",
                "approved_by_outbound_whitelist_saved_without_clicking_send",
                ledgerEntry,
                gateRes);
        }

        // Phase 3B: Live Silent Background Type + Click Send + Phase 4 On-Screen Blue Bubble Verification!
        bool dispatched;
        string? abortReason;
        PostSendBubbleCheck? postCheck;
        try
        {
            (dispatched, abortReason, postCheck) = _port.SendApprovedAndVerifyOnScreen(
                gateRes, targetCustomer, gateRes.CleanedReplyText, $"outbound-postsend-rpl{ledgerEntry.ReplySeq:D4}");
        }
        catch (Exception ex)
        {
            // The port might have already pasted or clicked. Suppress re-entry even on a capture exception.
            dispatched = true; postCheck = null;
            abortReason = "send_state_uncertain:" + ex.GetType().Name;
        }

        if (!dispatched)
        {
            var now = DateTimeOffset.Now;
            var reason = abortReason ?? "send_not_dispatched";
            if (reason=="buyer_appended_after_ai_paste")
            {
                _ledger.UpdateDraftPlacement(ledgerEntry.ReplySeq,"SupersededBeforeClick",reason);
                if (callbackId!=null) _callbacks.ResolveWithoutReply(callbackId,reason,now);
                return new("reread_current_turn",reason,_ledger.AllRecords.Single(r=>r.ReplySeq==ledgerEntry.ReplySeq),gateRes);
            }
            bool deferred = false;
            if ((DeferredCallbackBook.RetryableBeforePaste(reason) || reason == "verified_paste_resume_pending") && pre.TailAnchor is not null)
            {
                callbackId ??= _callbacks.ParkSlowTicket(ticketId, targetCustomer, pre.TailAnchor,
                    pre.TailAnchor.RawText, "before_paste", now).CallbackId;
                deferred = _callbacks.SchedulePasteRetry(callbackId, gateRes.CleanedReplyText, verifiedFactCorpus, false, now);
                if (!deferred) reason = "paste_retry_limit:" + reason;
            }
            _ledger.UpdateDraftPlacement(ledgerEntry.ReplySeq, deferred ? "DeferredBeforePaste" : "ParkedHandoffLocked", reason);
            var record = _ledger.AllRecords.Single(r => r.ReplySeq == ledgerEntry.ReplySeq);
            if (deferred) return new("deferred_before_paste", reason, record, gateRes);
            if (callbackId is not null) _callbacks.ResolveWithoutReply(callbackId, reason, now);
            _queue.ParkForHumanHandoff(targetCustomer.VisualCustomerKey, expectedBuyerAnchorId, 0, now);
            return new("aborted_send_not_dispatched", reason, record, gateRes);
        }

        if (abortReason is not null)
            _ledger.UpdateDraftPlacement(ledgerEntry.ReplySeq, "SendUncertain", abortReason);
        else _ledger.MarkSentAwaitingVerify(ledgerEntry.ReplySeq, DateTimeOffset.Now);

        if (postCheck is { CustomerStillLocked: true, ServiceBlueBubbleConfirmedOnScreen: true })
        {
            var settled = _ledger.MarkSettledOnScreen(
                ledgerEntry.ReplySeq,
                postCheck.ScreenshotPng,
                postCheck.ObservedTailServiceText ?? gateRes.CleanedReplyText,
                DateTimeOffset.Now);

            if (callbackId is not null)
                _callbacks.MarkCompletedReplied(callbackId, DateTimeOffset.Now, "blue_bubble_verified_on_screen");
            _queue.FinishEntry(null, targetCustomer, expectedBuyerAnchorId, true, 0, DateTimeOffset.Now);

            return new OutboundExecutionSummary(
                "settled_sent_and_verified_on_screen",
                $"verified_bubble:{postCheck.ObservedTailServiceText}",
                settled,
                gateRes);
        }

        // Sent was clicked, so NEVER retry blindly (would risk double-sending!); park anchor safely for audit
        if (callbackId is not null)
            _callbacks.ResolveWithoutReply(callbackId, "sent_but_unconfirmed_no_retry", DateTimeOffset.Now);
        _queue.ParkForHumanHandoff(targetCustomer.VisualCustomerKey, expectedBuyerAnchorId, 0, DateTimeOffset.Now);
        return new OutboundExecutionSummary(
            "sent_but_onscreen_bubble_unconfirmed",
            abortReason ?? "sent_clicked_once_no_blind_retry_to_prevent_double_send",
            _ledger.AllRecords.FirstOrDefault(r => r.ReplySeq == ledgerEntry.ReplySeq),
            gateRes);
    }

    internal static bool CanonicalBubbleMatchesSent(string sentText, string? observedBubbleText)
    {
        if (string.IsNullOrWhiteSpace(sentText) || string.IsNullOrWhiteSpace(observedBubbleText))
            return false;

        static string Key(string s)
        {
            string compact = new(s.Normalize(System.Text.NormalizationForm.FormKC)
                .Where(c => !char.IsWhiteSpace(c)).ToArray());
            return compact.Replace('“','"').Replace('”','"').TrimEnd('。', '.', '!', '~', '！', '～', '，', ',');
        }
        var key = Key(sentText);
        return key.Any(char.IsLetterOrDigit) && key == Key(observedBubbleText);
    }

    internal static bool VerifiedPostText(string sent, ClassifiedChatElement? bubble, bool editorCleared, string cue)
    {
        if (bubble?.Direction != "service" || cue == "warning") return false;
        if (CanonicalBubbleMatchesSent(sent, bubble.RawText)) return true;
        // Post-click only. The OCR sometimes reads commas as Chinese full
        // stops, including after a gram unit. Never alter digits or units.
        if (!editorCleared || cue is not ("已读" or "未读") || !bubble.Evidence.RightAligned ||
            bubble.Evidence.BlueAreaRatio <= 0.35 || bubble.AvgConfidence < 0.9f || sent.Length < 12)
            return false;
        static string Compact(string s) => new(s.Normalize(System.Text.NormalizationForm.FormKC)
            .Where(c => !char.IsWhiteSpace(c)).ToArray());
        static bool Han(char c) => c is >= '\u4e00' and <= '\u9fff';
        string Quotes(string t) => t.Replace('“','"').Replace('”','"');
        var expected = Quotes(Compact(sent));
        var seen = Quotes(Compact(bubble.RawText));
        if (seen.Length != expected.Length) return false;
        int differences = 0;
        for (int i = 0; i < seen.Length; i++)
        {
            if (seen[i] == expected[i]) continue;
            if (++differences > 2) return false;
            if (expected[i] == ';' && seen[i] == ':' && i > 0 && i + 1 < seen.Length && (Han(seen[i+1]) || char.IsAsciiDigit(seen[i+1])) && !char.IsAsciiDigit(seen[i-1])) continue;
            if (expected[i] != ',' || seen[i] != '。' || i == 0 ||
                i + 1 == seen.Length || !Han(expected[i+1])) return false;
            bool afterGrams = i >= 2 && expected[i-1] is 'g' or 'G' && char.IsAsciiDigit(expected[i-2]);
            if (!Han(expected[i-1]) && !afterGrams && expected[i-1] is not ('%' or ')')) return false;
        }
        return differences == 1 || (differences == 2 && bubble.AvgConfidence >= .95f && expected.Length >= 20);
    }

    private static byte[] DecodeCells(string hex)
    {
        try { return Convert.FromHexString(hex); } catch { return []; }
    }
}

/// <summary>
/// Live silent adapter implementing IWorkbenchOutboundPort over WorkbenchNavigator + Stage 2 OCR/Continuity.
/// </summary>
internal sealed class SilentLiveWorkbenchOutboundPort : IWorkbenchOutboundPort
{
    private readonly string _runId;
    private readonly string _outputDir;
    private readonly WorkbenchNavigator _nav;
    private string? _buyerTextAtClick;
    private bool _alreadyVisible;
    private uint _tickBeforeClick;
    internal FleecePane? PhotoPane {get;private set;}
    private string? _photoTrail;
    internal static bool NewEcho(bool sameSelection, bool alreadyVisible, string? previous, string? current,
        bool cleared, string cue, string text, ClassifiedChatElement? bubble) =>
        sameSelection && !alreadyVisible && previous != null && current != null && previous != current &&
        cleared && cue is "已读" or "未读" && text.Length>=12 && bubble is { Direction:"service", AvgConfidence:>=.90f } &&
        bubble.Evidence.RightAligned && WorkbenchOutboundSender.VerifiedPostText(text,bubble,true,cue);
    private string? _transcriptAtClick;
    private readonly AutoBubbleOcrPipeline _ocr;
    private readonly SessionMessageContinuity _continuity;
    private readonly InboundQueueTracker _queue;
    private string? _expectedAnchor;
    private long _seqOffset = 500000;
    private readonly IWorkbenchDispatchPort? _dispatchPort;

    public SilentLiveWorkbenchOutboundPort(
        string runId,
        string outputDir,
        WorkbenchNavigator nav,
        AutoBubbleOcrPipeline ocr,
        SessionMessageContinuity continuity,
        InboundQueueTracker queue,
        IWorkbenchDispatchPort? dispatchPort = null)
    {
        _runId = runId;
        _outputDir = outputDir;
        _nav = nav;
        _ocr = ocr;
        _continuity = continuity;
        _queue = queue;
        _dispatchPort = dispatchPort;
    }

    public (VisualCustomerIdentity Identity, CustomerTailAnchor? TailAnchor, bool? TailIsBuyer, string ScreenshotPng)
        CapturePreSendFreshState(string tag, CustomerIdentityToken target)
    {
        if (_dispatchPort is not null)
        {
            var obs = SessionDispatcher.ReadLatestFor(_dispatchPort, target, tag);
            _expectedAnchor = obs.Continuity.LastBuyerAnchor?.AnchorId;
            return (obs.ScreenState.CustomerIdentity, obs.Continuity.LastBuyerAnchor,
                obs.Continuity.ActiveChatTailIsBuyer, obs.ScreenshotPng);
        }
        using var frame = _nav.CaptureSilent();
        var (png, _, state, _, cont) = InspectAndAdvance(frame, tag);
        _expectedAnchor = cont.LastBuyerAnchor?.AnchorId;
        return (state.CustomerIdentity, cont.LastBuyerAnchor, cont.ActiveChatTailIsBuyer, png);
    }

    public (bool Dispatched, string? AbortReason, PostSendBubbleCheck? PostCheck)
        SendApprovedAndVerifyOnScreen(
            OutboundGateCheckResult gateApproval,
            CustomerIdentityToken expectedCustomer,
            string expectedReplyText,
            string tag)
    {
        PhotoPane=null;
        bool StillWaiting(ListenerFrame frame)
        {
            var latest = InspectAndAdvance(frame, tag + "-before-click");
            _buyerTextAtClick = latest.Cont.LastBuyerAnchor?.RawText;
            _photoTrail=FleeceLining.IsCaption(expectedReplyText)
                ? PhotoTrail(PhotoSources(frame,latest.Dir,_buyerTextAtClick,_ocr.RecEngine),false) : null;
            _transcriptAtClick = CurrentChat.Transcript(frame);
            _tickBeforeClick = UnicodeClipboardPaste.LastInputTick();
            _alreadyVisible = latest.Dir.Elements.Any(e=>e.Direction is "service" or "robot" &&
                WorkbenchOutboundSender.CanonicalBubbleMatchesSent(expectedReplyText,e.RawText));
            return latest.Cont.ActiveChatTailIsBuyer == true && _expectedAnchor is not null &&
                latest.Cont.LastBuyerAnchor?.AnchorId == _expectedAnchor &&
                SessionDispatcher.MatchesOpenHeader(latest.State.CustomerIdentity, expectedCustomer,
                    Convert.FromHexString(expectedCustomer.AvatarCells48Hex)).Matched;
        }
        var (dispatched, abortReason, postFrame) = _nav.SilentTypeAndClickSendApproved(gateApproval, expectedCustomer, StillWaiting, _expectedAnchor);
        if (!dispatched || postFrame is null)
        {
            postFrame?.Dispose();
            return (dispatched, abortReason, null);
        }

        using (postFrame)
        {
            var check1 = VerifyBlueBubble(postFrame, expectedCustomer, expectedReplyText, tag);
            if (check1.ServiceBlueBubbleConfirmedOnScreen)
                return (true, null, check1);

            // Allow one extra 520ms render settle check (WITHOUT clicking Send again!) in case network echo took ~900ms
            Thread.Sleep(520);
            using var postFrame2 = _nav.CaptureSilent(excludePointer: true);
            var check2 = VerifyBlueBubble(postFrame2, expectedCustomer, expectedReplyText, tag + "-retryread");
            return (true, null, check2);
        }
    }

    // The fixed reply scrolls the product card behind the floating platform
    // badge. Compare the buyer question and preceding dialogue independently
    // of the card. A later capture still has to match the entire new pane.
    // A buyer may have just supplied a requested product card. Re-read the
    // same card on both frames for the photo check only. Do not substitute
    // an older text bubble or change the ordinary send gate.
    internal static DirectionClassificationResult PhotoSources(ListenerFrame frame,
        DirectionClassificationResult chat,string? buyerAtClick,PaddleOcrRecEngine rec)
    {
        if(buyerAtClick?.StartsWith("[买家卡片] 商品ID",StringComparison.Ordinal)!=true) return chat;
        var card=chat.Elements.Where(e=>e.Direction is "buyer" or "non_text_bubble" or "uncertain" ||
            e.Direction=="structured_card" && e.Evidence.LeftAligned && !e.Evidence.Centered)
            .OrderBy(e=>e.BubbleBounds.Top).LastOrDefault();
        if(card?.Direction!="structured_card") return chat with {Elements=[]};
        var read=BuyerCardExtractor.Extract(frame.Image,card.BubbleBounds,frame.Dpi,rec);
        if(read.FormattedText!=buyerAtClick) return chat with {Elements=[]};
        var source=card with {Direction="buyer",RawText=read.FormattedText,AvgConfidence=read.AvgConfidence};
        return chat with {Elements=chat.Elements.Select(e=>ReferenceEquals(e,card) ? source : e).ToArray()};
    }

    internal static string? PhotoTrail(DirectionClassificationResult chat,bool after)
    {
        var turns=chat.Elements.Where(e=>e.Direction is "buyer" or "service" or "robot")
            .OrderByDescending(e=>e.BubbleBounds.Top).ToArray();
        if(after && turns.FirstOrDefault()?.Direction!="service") return null;
        var pair=turns.Skip(after?1:0).Take(2).ToArray();
        if(pair.Length!=2 || pair[0].Direction!="buyer" || pair.Any(e=>e.AvgConfidence<.80f)) return null;
        var texts=pair.Select(e=>MessageEvidence.Canonical(e.RawText)).ToArray();
        if(texts.Any(string.IsNullOrEmpty) || texts[0]==texts[1]) return null;
        return $"{texts[0]}|{pair[1].Direction}|{texts[1]}";
    }

    internal static FleecePane? PhotoPaneAfterText(ListenerFrame frame,CustomerIdentityToken expectedCustomer,
        string expectedReplyText,VisualCustomerIdentity current,ClassifiedChatElement? lastBuyer,
        ClassifiedChatElement? lastSvc,string? buyerAtClick,uint tick,bool textMatches,bool cleared,
        string? beforeTrail,string? afterTrail,bool alreadyVisible)
    {
        if(!textMatches || !cleared || !FleeceLining.IsCaption(expectedReplyText) || lastBuyer==null ||
            lastBuyer.RawText!=buyerAtClick || lastSvc is not {Direction:"service"} ||
            lastBuyer.BubbleBounds.Bottom>lastSvc.BubbleBounds.Top ||
            current.StoreName!=expectedCustomer.StoreName || current.Status!="resolved_visual_customer" ||
            !CurrentChat.SameSelection(expectedCustomer,current.VisualCustomerKey)) return null;
        if(current.VisualCustomerKey!=expectedCustomer.VisualCustomerKey &&
            (alreadyVisible || beforeTrail==null || beforeTrail!=afterTrail ||
             !WorkbenchOutboundSender.CanonicalBubbleMatchesSent(expectedReplyText,lastSvc.RawText))) return null;
        if(CurrentChat.Transcript(frame) is not {} transcript) return null;
        return new(expectedCustomer,CurrentChat.Token(current),transcript,tick,frame.ScreenBounds,frame.Dpi);
    }

    private PostSendBubbleCheck VerifyBlueBubble(
        ListenerFrame frame,
        CustomerIdentityToken expectedCustomer,
        string expectedReplyText,
        string tag)
    {
        var (png, sha, state, dirRes, cont) = InspectAndAdvance(frame, tag);
        byte[] cells = [];
        if (!string.IsNullOrWhiteSpace(expectedCustomer.AvatarCells48Hex) && expectedCustomer.AvatarCells48Hex.Length == 96)
        {
            try { cells = Convert.FromHexString(expectedCustomer.AvatarCells48Hex); } catch { }
        }
        bool stillLocked = SessionDispatcher.MatchesOpenHeader(state.CustomerIdentity, expectedCustomer, cells).Matched;

        var lastSvc = dirRes.Elements
            .Where(e => e.Direction is "service" or "buyer" or "robot" or "non_text_bubble" ||
                (e.Direction == "structured_card" && e.Evidence.LeftAligned && !e.Evidence.Centered))
            .OrderBy(e => e.BubbleBounds.Top).ThenBy(e => e.BubbleBounds.Left).LastOrDefault();
        bool tailAnswered = cont.ActiveChatTailIsBuyer == false;
        var cue = lastSvc?.Direction == "service" ? _nav.DeliveryCue(frame, lastSvc.BubbleBounds) : "";
        bool cleared = _nav.IsClearedAfterSend(frame);
        // The sent bubble can push a previous card above the viewport. This
        // fallback is for settlement only, never for authorizing a click.
        var lastBuyer = dirRes.Elements.LastOrDefault(e => e.Direction == "buyer");
        if (!stillLocked && CurrentChat.Turn(expectedCustomer.VisualCustomerKey) &&
            state.StoreName == expectedCustomer.StoreName && cleared && tailAnswered &&
            cue is "已读" or "未读" && lastBuyer != null && lastSvc?.Direction == "service" &&
            !string.IsNullOrWhiteSpace(_buyerTextAtClick) && lastBuyer.RawText == _buyerTextAtClick &&
            lastBuyer.BubbleBounds.Bottom <= lastSvc.BubbleBounds.Top &&
            WorkbenchOutboundSender.VerifiedPostText(expectedReplyText,lastSvc,cleared,cue))
            stillLocked = true;
        // A newly delivered long echo can scroll both source bubbles out of view.
        // This evidence is for settlement only, never authorization to click.
        if (!stillLocked && state.StoreName == expectedCustomer.StoreName &&
            _tickBeforeClick == UnicodeClipboardPaste.LastInputTick() &&
            NewEcho(CurrentChat.SameSelection(expectedCustomer,state.CustomerIdentity.VisualCustomerKey),
                _alreadyVisible,_transcriptAtClick,CurrentChat.Transcript(frame),cleared,cue,expectedReplyText,lastSvc))
        {
            stillLocked=true;
            tailAnswered=true;
            Console.WriteLine("  [PostSend] newly_visible_exact_reply");
        }
        bool textMatches = (!CurrentChat.Turn(expectedCustomer.VisualCustomerKey) ||
                (_transcriptAtClick != null && _transcriptAtClick != CurrentChat.Transcript(frame))) &&
            stillLocked && tailAnswered &&
            WorkbenchOutboundSender.VerifiedPostText(expectedReplyText, lastSvc, cleared, cue);
        Console.WriteLine($"  [PostSend] locked={stillLocked} cleared={cleared} cue={cue} confirmed={textMatches}");

        if(FleeceLining.IsCaption(expectedReplyText))
        {
            var sources=PhotoSources(frame,dirRes,_buyerTextAtClick,_ocr.RecEngine);
            var source=sources.Elements.Where(e=>e.Direction=="buyer").OrderBy(e=>e.BubbleBounds.Top).LastOrDefault();
            PhotoPane=PhotoPaneAfterText(frame,expectedCustomer,expectedReplyText,state.CustomerIdentity,
                source,lastSvc,_buyerTextAtClick,_tickBeforeClick,textMatches,cleared,
                _photoTrail,_photoTrail==null ? null : PhotoTrail(sources,true),_alreadyVisible);
        }

        return new PostSendBubbleCheck(
            stillLocked,
            stillLocked && tailAnswered && textMatches,
            lastSvc?.RawText,
            png,
            sha);
    }

    private (string Png, string Sha, WorkbenchScreenState State, DirectionClassificationResult Dir, ContinuityStepResult Cont)
        InspectAndAdvance(ListenerFrame frame, string tag)
    {
        long seq = ++_seqOffset;
        var now = DateTimeOffset.Now;
        string png = $"{seq:D6}-{tag}.png";
        string full = Path.Combine(_outputDir, png);
        frame.Image.Save(full, ImageFormat.Png);
        string sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(full)));

        var state = WorkbenchNavigator.InspectScreen(frame.Image, frame.Dpi, _ocr.RecEngine);
        var chatRect = ListenerVision.Regions(frame).Messages;
        var ocrRes = _ocr.ReadChatRegion(frame.Image, chatRect, frame.Dpi, includeSystemAndTime: true);
        var rawChat = MessageDirectionClassifier.Classify(frame.Image, ocrRes, frame.Dpi);
        var dirRes = _queue.ForPendingBuyer(state.CustomerIdentity,rawChat,now);
        bool supplement=!ReferenceEquals(dirRes,rawChat);

        var cont = _continuity.ObserveFrame(
            _runId, seq, now, png, sha, chatRect, frame.Image, state.CustomerIdentity, dirRes,
            ocrFailed: false, captureDiscontinuity: false, emitBuyerOnly: false, dpi: frame.Dpi, recEngine: _ocr.RecEngine, verifiedRobotSupplement:supplement);

        _ = _queue.ObserveFrame(
            _runId, seq, now, frame.Image, frame.Dpi, _ocr.RecEngine,
            state.CustomerIdentity, state.SidebarRows, cont.ActiveChatTailIsBuyer, cont.LastBuyerAnchor,supplement);

        return (png, sha, state, dirRes, cont);
    }
}
