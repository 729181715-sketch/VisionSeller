using System.Drawing;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace PddP014Capture;

internal sealed record CustomerIdentityToken(
    string StoreName,
    string VisualCustomerKey,
    string AvatarShortHash,
    string AvatarCells48Hex,
    bool AvatarIsDistinct,
    string FirstVisibleChar,
    string RawNickname);

internal sealed record InboundQueueEntry(
    long QueueSeq,
    CustomerIdentityToken Token,
    string SignalKind,              // "countdown_red" | "avatar_red_dot" | "both"
    int? InitialCountdownSeconds,
    int? LatestCountdownSeconds,
    long FirstSeenFrame,
    DateTimeOffset FirstSeenAt,
    long LastSeenFrame,
    DateTimeOffset LastSeenAt,
    EvidenceBox LatestRowBounds,
    bool IsCurrentlyOpenInHeader,
    string Status,                  // "queued_pending" | "active_open" | "cleared_replied" | "parked_handoff"
    string? ParkedBuyerAnchorId = null,
    DateTimeOffset? CountdownReadAt = null, bool BuyerNudge = false);

internal sealed record GlobalPendingAlert(
    bool TodayReceptionTabHasBadge,
    bool ActiveStoreTabHasCountdown,
    int? StoreTabCountdownSeconds,
    bool HasOffscreenPendingWarning,
    bool TodoTabHasBadge = false);

internal sealed record InboundQueueStepResult(
    long FrameSequence,
    string StoreName,
    int VisiblePendingRowCount,
    int NewlyEnqueuedCount,
    int ClearedCount,
    GlobalPendingAlert GlobalAlert,
    IReadOnlyList<InboundQueueEntry> ActivePendingQueue,
    IReadOnlyList<InboundQueueEntry> NewlyEnqueued);

/// <summary>
/// Stage 2 Inbound FIFO Queue Tracker ("InboundQueue"):
///  1. Assigns strictly monotonic QueueSeq (#1, #2, #3...) by true arrival order so later arrivals pushing rows
///     downward in PDD's sidebar NEVER scramble FIFO order.
///  2. Tie-breaks simultaneous/startup pending rows deterministically: smaller remaining countdown seconds first,
///     then bottom-to-top for "全部会话" red-dot rows (since newer messages push to top).
///  3. Stores portable CustomerIdentityToken (including full 48-byte blurry avatar vector hex + first visible char)
///     instead of fixed coordinates so Step 3 can dynamically relocate moved rows.
///  4. Detects off-viewport pending arrivals via top store tab countdown ("172秒后超时 1") and "今日接待" tab red badge
///     even when the user scrolled the sidebar away from row 1 (verified on 000020-wgc.png).
///  5. Supports anti-infinite-loop handoff parking bound to LastBuyerAnchor.AnchorId: parked rows stay suppressed
///     while countdown continues ticking, and automatically re-enqueue if the buyer sends a newer message.
/// </summary>
internal sealed class InboundQueueTracker : IDisposable
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private sealed class MutableEntry
    {
        public required long QueueSeq { get; init; }
        public required CustomerIdentityToken Token { get; set; }
        public required byte[] Cells48 { get; set; }
        public required string SignalKind { get; set; }
        public int? InitialCountdownSeconds { get; init; }
        public int? LatestCountdownSeconds { get; set; }
        public DateTimeOffset? CountdownReadAt { get; set; }
        public required long FirstSeenFrame { get; init; }
        public required DateTimeOffset FirstSeenAt { get; init; }
        public required long LastSeenFrame { get; set; }
        public required DateTimeOffset LastSeenAt { get; set; }
        public required Rectangle LatestRowBounds { get; set; }
        public bool IsCurrentlyOpenInHeader { get; set; }
        public bool HasOpened { get; set; }
        public required string Status { get; set; }
        public string? ParkedBuyerAnchorId { get; set; }
        public ulong Preview { get; set; }
        public (string Store,ulong Text,ulong TimeAndText,int Slot)? Signal { get; set; }
        public bool BuyerNudge { get; set; }
        public bool LightWentOff { get; set; }
        public DateTimeOffset? VisibleRetryAfter { get; set; }
        public bool RelocationExhausted { get; set; }

        public InboundQueueEntry ToSnapshot() => new(
            QueueSeq,
            Token,
            SignalKind,
            InitialCountdownSeconds,
            LatestCountdownSeconds,
            FirstSeenFrame,
            FirstSeenAt,
            LastSeenFrame,
            LastSeenAt,
            EvidenceBox.From(LatestRowBounds),
            IsCurrentlyOpenInHeader,
            Status,
            ParkedBuyerAnchorId,
            CountdownReadAt, BuyerNudge);
    }

    private readonly StreamWriter? _writer;
    private readonly List<MutableEntry> _entries = [];
    private readonly Dictionary<string, string> _parkedHandoffAnchors = new(StringComparer.Ordinal);
    private long _nextQueueSeq;
    private bool _lastOffscreenWarning;

    public InboundQueueTracker(string? outputJsonlPath = null)
    {
        if (!string.IsNullOrWhiteSpace(outputJsonlPath))
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(outputJsonlPath));
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            _writer = new StreamWriter(new FileStream(outputJsonlPath, FileMode.Create, FileAccess.Write, FileShare.Read))
            {
                AutoFlush = true
            };
        }
    }

    public IReadOnlyList<InboundQueueEntry> ActiveQueue =>
        _entries
            .Where(e => e.Status is "queued_pending" or "active_open")
            .OrderBy(e => e.QueueSeq)
            .Select(e => e.ToSnapshot())
            .ToArray();

    // If a callback was in flight when the sidebar badge went away, keep its
    // original sequence. An actual answer or a parked turn has a non-null anchor.
    internal InboundQueueEntry? ResumeFollowup(CustomerIdentityToken customer, DateTimeOffset at)
    {
        var same = _entries.Where(e => e.Token.StoreName == customer.StoreName &&
            e.Token.VisualCustomerKey == customer.VisualCustomerKey).ToArray();
        var active = same.Where(e => e.Status is "active_open" or "queued_pending").ToArray();
        if (active.Length != 0) return active.Length == 1 ? active[0].ToSnapshot() : null;
        if (_parkedHandoffAnchors.ContainsKey(customer.VisualCustomerKey) ||
            same.LastOrDefault() is not { Status:"cleared_replied", ParkedBuyerAnchorId:null } old ||
            old.RelocationExhausted || (!CurrentChat.Turn(customer.VisualCustomerKey) && !old.Token.AvatarIsDistinct)) return null;
        old.Status = "queued_pending";
        old.IsCurrentlyOpenInHeader = false;
        WriteEvent("resume_after_sidebar_light_off", old.LastSeenFrame, at, customer.StoreName, old.ToSnapshot(), null);
        return old.ToSnapshot();
    }

    // Release by sequence too: header verification may have upgraded the visual key.
    public void FinishEntry(long? queueSeq, CustomerIdentityToken customer, string? anchorId,
        bool answered, long frameSequence, DateTimeOffset at)
    {
        string parkedAnchor = string.IsNullOrWhiteSpace(anchorId) ? "__unverified__" : anchorId;
        _parkedHandoffAnchors[customer.VisualCustomerKey] = parkedAnchor;
        foreach (var entry in _entries.Where(e => e.Token.StoreName == customer.StoreName &&
                     e.Status is "queued_pending" or "active_open" &&
                     ((queueSeq.HasValue && e.QueueSeq == queueSeq) ||
                     e.Token.VisualCustomerKey == customer.VisualCustomerKey)))
        {
            _parkedHandoffAnchors[entry.Token.VisualCustomerKey] = parkedAnchor;
            Remember(entry,answered);
            entry.Status = answered ? "cleared_replied" : "parked_handoff";
            entry.ParkedBuyerAnchorId = parkedAnchor;
            entry.LastSeenFrame = frameSequence;
            entry.LastSeenAt = at;
            WriteEvent(entry.Status, frameSequence, at, entry.Token.StoreName, entry.ToSnapshot(), null);
        }
    }

    // A bad OCR seed may already have a second entry from the newly opened row.
    // Preserve the original retry budget, but never reuse its transcript or draft.
    public InboundQueueEntry? RebuildOpen(InboundQueueEntry target, DispatchFrameObservation frame)
    {
        var id = frame.ScreenState.CustomerIdentity;
        if (id.Basis == "current_chat")
            return ActiveQueue.SingleOrDefault(q => q.QueueSeq == target.QueueSeq && q.IsCurrentlyOpenInHeader &&
                q.Token.StoreName == id.StoreName && q.Token.VisualCustomerKey == id.VisualCustomerKey &&
                id.VisualCustomerKey == target.Token.VisualCustomerKey && q.LastSeenFrame == frame.FrameSequence);
        if (id.Status != "resolved_visual_customer" || id.StoreName != target.Token.StoreName ||
            id.VisualCustomerKey is not { } key || id.HeaderAvatar is not { IsDistinct:true } avatar ||
            id.MatchedSidebarRow is not { IsHighlighted:true, InPendingSection:true, Avatar.IsDistinct:true } row ||
            id.HighlightedRowCount != 1 || _parkedHandoffAnchors.ContainsKey(key) ||
            _parkedHandoffAnchors.ContainsKey(target.Token.VisualCustomerKey)) return null;
        var active = _entries.Where(e => e.Token.StoreName == id.StoreName &&
            e.Status is "queued_pending" or "active_open").ToArray();
        var old = active.FirstOrDefault(e => e.QueueSeq == target.QueueSeq);
        if (old == null) return null;
        var verified = active.Where(e => e.IsCurrentlyOpenInHeader && e.Token.VisualCustomerKey == key).ToArray();
        if (verified.Length != 1) return null;
        var current = verified[0];
        if (current != old)
        {
            // Never transfer an unrelated row, even when its masked name matches.
            if (!old.Token.AvatarIsDistinct || BlurryDistance(old.Cells48, row.Avatar.Cells48) > 5 ||
                frame.ScreenState.SidebarRows.Any(r => r.RowBounds != row.RowBounds &&
                    BlurryDistance(old.Cells48, r.Avatar.Cells48) <= CustomerIdentityResolver.MaxStrongAvatarDistance))
                return null;
            current.Status = "superseded_by_rebuild";
            WriteEvent(current.Status, frame.FrameSequence, frame.CapturedAt, id.StoreName, current.ToSnapshot(), null);
        }
        old.Token = new CustomerIdentityToken(id.StoreName, key, avatar.ShortHash, Convert.ToHexString(avatar.Cells48),
            avatar.IsDistinct, id.HeaderFirstChar, CustomerIdentityResolver.DisplayNickname(id.HeaderNicknameRaw,
                row.RawNickname, id.HeaderFirstChar, avatar.ShortHash));
        old.Cells48 = avatar.Cells48.ToArray();
        old.LatestRowBounds = row.RowBounds;
        old.LastSeenAt = frame.CapturedAt;
        old.LastSeenFrame = frame.FrameSequence;
        old.Preview = row.Preview;
        old.SignalKind = ClassifySignalKind(row);
        old.LatestCountdownSeconds = row.CountdownSeconds;
        old.CountdownReadAt = row.CountdownSeconds.HasValue ? frame.CapturedAt : null;
        old.IsCurrentlyOpenInHeader = true;
        old.HasOpened = true;
        old.Status = "active_open";
        WriteEvent("customer_rebuilt", frame.FrameSequence, frame.CapturedAt, id.StoreName, old.ToSnapshot(), null);
        return old.ToSnapshot();
    }

    public void ParkRelocationMiss(InboundQueueEntry target, long frame, DateTimeOffset at, bool final)
    {
        var entry = _entries.FirstOrDefault(e => e.QueueSeq == target.QueueSeq &&
            e.Status is "queued_pending" or "active_open");
        if (entry == null) return; // a later frame may already have cleared or parked it
        // Current-chat handoff is terminal for this visible message. A new
        // sequence must not reset the relocation budget on the next scan.
        if (entry.Signal!=null) Remember(entry,false);
        entry.Status = "parked_handoff";
        entry.ParkedBuyerAnchorId = "__unverified__";
        entry.LastSeenFrame = frame;
        entry.LastSeenAt = at;
        entry.RelocationExhausted = final;
        entry.VisibleRetryAfter = final ? null : at.AddSeconds(45);
        _parkedHandoffAnchors[entry.Token.VisualCustomerKey] = entry.ParkedBuyerAnchorId;
        WriteEvent(final ? "relocation_exhausted" : "relocation_cooldown", frame, at,
            entry.Token.StoreName, entry.ToSnapshot(), null);
    }

    /// <summary>
    /// Park a customer for human handoff bound to their current LastBuyerAnchor.AnchorId.
    /// Prevents infinite re-entry while red countdown remains lit; automatically lifts if buyer sends a new message.
    /// </summary>
    public void ParkForHumanHandoff(string visualCustomerKey, string lastBuyerAnchorId, long frameSequence, DateTimeOffset at)
    {
        if (string.IsNullOrWhiteSpace(visualCustomerKey) || string.IsNullOrWhiteSpace(lastBuyerAnchorId))
            return;

        _parkedHandoffAnchors[visualCustomerKey] = lastBuyerAnchorId;
        var hit = _entries.FirstOrDefault(e =>
            e.Status is "queued_pending" or "active_open" &&
            string.Equals(e.Token.VisualCustomerKey, visualCustomerKey, StringComparison.Ordinal));
        if (hit is not null)
        {
            Remember(hit,false);
            hit.Status = "parked_handoff";
            hit.ParkedBuyerAnchorId = lastBuyerAnchorId;
            hit.LastSeenFrame = frameSequence;
            hit.LastSeenAt = at;
            WriteEvent("parked_handoff", frameSequence, at, hit.Token.StoreName, hit.ToSnapshot(), null);
        }
    }

    internal void RememberParkedCard(InboundAdmittedTicket ticket,DateTimeOffset now)
    {
        var hit=_entries.LastOrDefault(e=>e.Status=="parked_handoff" &&
            e.Token.VisualCustomerKey==ticket.CustomerToken.VisualCustomerKey &&
            e.ParkedBuyerAnchorId==ticket.LastBuyerAnchor.AnchorId);
        if(hit!=null) Remember(hit,false);
    }
    internal static bool SameParkedCard(bool uniquePreview,int? seconds,bool selected,string? key,string parkedKey) =>
        uniquePreview && seconds is null && (!selected || CurrentChat.Turn(key) &&
            key!.Split(':').Last()==parkedKey.Split(':').Last());

    public bool HasParkedWork(string store) => _entries.Any(e => e.Token.StoreName == store && e.ParkedBuyerAnchorId is not null && !e.LightWentOff);

    public void MarkDraftAwaitingHuman(CustomerIdentityToken customer, string anchor, bool verified)
    {
        FinishEntry(null, customer, anchor, false, 0, DateTimeOffset.Now);
        foreach (var entry in _entries.Where(e => e.Token.VisualCustomerKey == customer.VisualCustomerKey &&
                     e.Status == "parked_handoff" && e.ParkedBuyerAnchorId == anchor))
        {
            entry.Status = verified ? "draft_filled_awaiting_human" : "draft_fill_manual_review";
            WriteEvent(entry.Status, 0, DateTimeOffset.Now, customer.StoreName, entry.ToSnapshot(), null);
        }
    }

    internal void RetireTurn(long seq, long frame, DateTimeOffset now)
    {
        var old = _entries.FirstOrDefault(e => e.QueueSeq == seq && e.Status is "active_open" or "queued_pending");
        if (old == null) return;
        old.IsCurrentlyOpenInHeader = false;
        old.Status = "superseded_by_screen";
        WriteEvent(old.Status,frame,now,old.Token.StoreName,old.ToSnapshot(),null);
    }

    // Live rows are hints. Only the open pane can create a ticket or own a reply.
    // Only supplement an already opened, recent turn. A robot greeting in
    // scrollback must never create a new queue entry or reopen a parked case.
    private (string Key,string Question)? robotSource;
    private long? supplementFrom;

    internal DirectionClassificationResult ForPendingBuyer(VisualCustomerIdentity id,
        DirectionClassificationResult raw,DateTimeOffset now)
    {
        supplementFrom=null;
        if (!CurrentChat.Enabled || !CurrentChat.Turn(id.VisualCustomerKey) || raw.UncertainCount!=0 ||
            raw.ChatRead.Status=="newer_visible_content_uncertain") return raw;
        var messages=raw.Elements.Where(e=> e.Direction is not ("system_notice" or "time_divider" or "robot_suggestion_card"))
            .OrderBy(e=>e.BubbleBounds.Top).ToList();
        var robot=messages.LastOrDefault(e=>e.Direction=="robot");
        bool robotLast=robot!=null && ReferenceEquals(messages.LastOrDefault(),robot);
        if(robotLast) messages.RemoveAt(messages.Count-1);
        var tail=messages.AsEnumerable().Reverse().SkipWhile(e=>e.Direction=="structured_card" && e.Evidence.Centered)
            .TakeWhile(e=>e.Direction=="buyer" && e.AvgConfidence>=.85f).Reverse().ToArray();
        string question=string.Join("\n",tail.Select(e=>e.RawText.Trim()));
        // A robot reply may scroll the bubbles across a watermark and change
        // their pixel digest. Retain a digest of the *question only* for scheduling.
        static string Digest(string q)=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(q)));
        var digest=Digest(question);
        if(!robotLast)
        {
            robotSource=tail.Length>0 ? (id.VisualCustomerKey!,digest) : null;
            return raw;
        }
        if(robot is not {AvgConfidence:>=.90f,Evidence.HasRobotBadgeAbove:true} ||
            !ConversationContext.GenericRobot(question,robot.RawText)) return raw;
        var active=_entries.Where(e=>e.Status=="active_open" && e.Token.StoreName==id.StoreName &&
            CurrentChat.SameSelection(e.Token,id.VisualCustomerKey) &&
            now>=e.FirstSeenAt && now-e.FirstSeenAt<TimeSpan.FromSeconds(120)).ToArray();
        if(_parkedHandoffAnchors.ContainsKey(id.VisualCustomerKey!)) return raw;
        // The platform may have answered between admission and the first click.
        // A live countdown, one selected pending row and the exact current
        // queue seed are required. Never reopen old robot chats on startup.
        if(active.Length==0 && id.MatchedSidebarRow is {InPendingSection:true,IsHighlighted:true,
            CountdownSeconds:>=0 and <=180} row && id.HighlightedRowCount==1 &&
            _entries.Count(e=>e.Status=="queued_pending" && !e.HasOpened && e.Token.StoreName==id.StoreName &&
                e.Token.VisualCustomerKey==CurrentChat.Address(id.StoreName,row) &&
                e.Signal?.TimeAndText==row.MessageStamp && now-e.FirstSeenAt<TimeSpan.FromMinutes(2))==1)
            return raw with { Elements=raw.Elements.Where(e=>!ReferenceEquals(e,robot)).ToArray() };
        if(active.Length!=1) return raw;
        var source=active[0];
        if(source.Token.VisualCustomerKey!=id.VisualCustomerKey)
        {
            if (tail.Length==0 || MessageEvidence.Canonical(question).Length<4 || id.MatchedSidebarRow!=null ||
                robotSource is not {} prior || prior.Key!=source.Token.VisualCustomerKey) return raw;
            // The buyer may have sent height, weight, then the unit during
            // a single read. Require an exact prefix and agreement on weight.
            bool measurements=System.Text.RegularExpressions.Regex.IsMatch(question,
                @"^1[4-9]\d\n(?<weight>\d{2,3})\n\k<weight>(?:公斤|斤|kg|KG)$") &&
                (prior.Question==Digest(tail[0].RawText.Trim()) ||
                 prior.Question==Digest(string.Join("\n",tail.Take(2).Select(e=>e.RawText.Trim()))));
            if (prior.Question!=digest && !measurements) return raw;
            supplementFrom=source.QueueSeq;
        }
        return raw with { Elements=raw.Elements.Where(e=>!ReferenceEquals(e,robot)).ToArray() };
    }

    // A red dot can survive a human/robot reply, a handoff and many tab
    // changes. Remember the visible *message*, not the transient selection.
    private sealed record HandledSignal(string? Turn,int? Seconds,bool Answered,int Absent=0);
    private readonly Dictionary<(string Store,ulong Text,ulong TimeAndText,int Slot),HandledSignal> handledRows=new();

    private static (string Store,ulong Text,ulong TimeAndText,int Slot) SignalFor(
        string store,VisualSidebarCustomer row,IReadOnlyList<VisualSidebarCustomer> rows)
    {
        bool Duplicate(VisualSidebarCustomer r)=>r.Preview==row.Preview && r.MessageStamp==row.MessageStamp;
        int slot=rows.Count(Duplicate)>1 || (row.Preview & long.MaxValue)==0 ? row.RowBounds.Top : -1;
        return (store,row.Preview,row.MessageStamp,slot);
    }

    private void Remember(MutableEntry entry,bool answered)
    {
        if(entry.Signal is {} sig)
            handledRows[sig]=new(entry.Token.VisualCustomerKey.Split(':').Last(),entry.LatestCountdownSeconds,answered);
    }

    private InboundQueueStepResult ObserveCurrent(long frame, DateTimeOffset now, VisualCustomerIdentity id,
        IReadOnlyList<VisualSidebarCustomer> rows, GlobalPendingAlert alert, bool? buyer, CustomerTailAnchor? anchor,bool supplement,Bitmap? bitmap,int dpi,PaddleOcrRecEngine? rec)
    {
        string store = id.StoreName;
        var pending = rows.Where(r => r.InPendingSection).OrderBy(r => r.CountdownSeconds ?? int.MaxValue)
            .ThenByDescending(r => r.RowBounds.Top).ToArray();
        var added = new List<InboundQueueEntry>();
        int cleared = 0;
        var open = id.MatchedSidebarRow;
        var visible=pending.Select(r=>SignalFor(store,r,pending)).ToHashSet();
        foreach(var sig in handledRows.Keys.Where(k=>k.Store==store).ToArray())
        {
            var prior=handledRows[sig];
            // Two missed observations permit a later reappearance of the
            // same short message. A single rendering gap must not re-arm it.
            if(visible.Contains(sig)) { if(prior.Absent!=0) handledRows[sig]=prior with {Absent=0}; }
            else if(prior.Absent>=1) handledRows.Remove(sig);
            else handledRows[sig]=prior with {Absent=prior.Absent+1};
        }
        bool sameSlot(MutableEntry e, VisualSidebarCustomer row) =>
            e.Preview == row.Preview && (e.Signal==null || e.Signal==SignalFor(store,row,pending)) &&
            (pending.Count(r => r.Preview == row.Preview && r.MessageStamp==row.MessageStamp) == 1 ||
                Math.Abs(e.LatestRowBounds.Top-row.RowBounds.Top) < row.RowBounds.Height/2);
        var local = _entries.Where(e => e.Token.StoreName == store).ToArray();
        if (supplement && buyer==true && open==null && anchor?.VisualCustomerKey==id.VisualCustomerKey &&
            supplementFrom is long oldSeq && local.FirstOrDefault(e=>e.QueueSeq==oldSeq && e.Status=="active_open") is {} old)
        {
            // New token, new queue entry, new inbound evaluation. No previous
            // draft or approval can survive a different turn key.
            var fresh=new MutableEntry { QueueSeq=++_nextQueueSeq,Token=CurrentChat.Token(id),Cells48=[],
                FirstSeenFrame=frame,FirstSeenAt=old.FirstSeenAt,LastSeenFrame=frame,LastSeenAt=now,
                SignalKind="robot_supplement",LatestRowBounds=old.LatestRowBounds,Status="active_open",
                HasOpened=true,IsCurrentlyOpenInHeader=true };
            _entries.Add(fresh);
            added.Add(fresh.ToSnapshot());
            WriteEvent("robot_supplement_reread",frame,now,store,fresh.ToSnapshot(),alert);
        }
        supplementFrom=null;
        foreach (var e in local)
        {
            var row = pending.FirstOrDefault(r => sameSlot(e,r));
            if (e.ParkedBuyerAnchorId != null && row == null) e.LightWentOff = true;
            if (e.Status is not ("active_open" or "queued_pending")) continue;
            if (e.HasOpened && e.Token.VisualCustomerKey == id.VisualCustomerKey && buyer == false)
            {
                FinishEntry(e.QueueSeq,e.Token,anchor?.AnchorId,true,frame,now);
                cleared++;
                continue;
            }
            if (supplement && buyer==true && anchor?.VisualCustomerKey==id.VisualCustomerKey &&
                e.Status=="active_open" && e.Token.VisualCustomerKey==id.VisualCustomerKey && open==null)
                continue;
            if (row == null || e.HasOpened && (row != open || e.Token.VisualCustomerKey != id.VisualCustomerKey))
                RetireTurn(e.QueueSeq,frame,now);
        }
        foreach (var row in pending)
        {
            bool selected = row == open && CurrentChat.Turn(id.VisualCustomerKey);
            var sig=SignalFor(store,row,pending);
            if (selected && buyer == false)
            {
                handledRows[sig]=new(id.VisualCustomerKey!.Split(':').Last(),row.CountdownSeconds,true);
                foreach (var prior in local.Where(e=>e.Status=="queued_pending" && sameSlot(e,row)))
                    RetireTurn(prior.QueueSeq,frame,now);
                continue;
            }
            bool renewed=false;
            if(handledRows.TryGetValue(sig,out var done))
            {
                renewed=row.CountdownSeconds is int timer && (done.Seconds==null || timer>done.Seconds+10) ||
                    selected && buyer==true && anchor!=null && anchor.VisualCustomerKey==id.VisualCustomerKey &&
                    (done.Answered || done.Turn!=id.VisualCustomerKey!.Split(':').Last());
                if(!renewed) continue;
                handledRows.Remove(sig);
            }
            var entry = local.FirstOrDefault(e => e.Status is "queued_pending" or "active_open" && sameSlot(e,row));
            if (selected && !renewed && _parkedHandoffAnchors.TryGetValue(id.VisualCustomerKey!,out var handled) &&
                (anchor == null || handled == anchor.AnchorId || handled == "__unverified__")) continue;
            var token = selected ? CurrentChat.Token(id) :
                new CustomerIdentityToken(store,CurrentChat.Address(store,row),"","",false,"",
                    string.IsNullOrWhiteSpace(row.RawNickname) ? "待回复会话" : row.RawNickname);
            bool created = entry == null;
            bool bound = selected && entry?.HasOpened == false;
            entry ??= new MutableEntry { QueueSeq = ++_nextQueueSeq, Token=token, Cells48=[],
                SignalKind=ClassifySignalKind(row), FirstSeenAt=now, FirstSeenFrame=frame, LastSeenAt=now,
                LastSeenFrame=frame, LatestRowBounds=row.RowBounds, InitialCountdownSeconds=row.CountdownSeconds,
                Status="queued_pending" };
            entry.Token = token;
            entry.LatestRowBounds = row.RowBounds;
            entry.Preview = row.Preview;
            entry.Signal = sig;
            if(created && bitmap!=null && rec!=null)
            {
                // OCR once on admission for ordering only. Never use this text in a reply.
                int P(int v)=>ListenerVision.Scale(v,dpi);
                var box=row.RowBounds;
                var ink=Rectangle.FromLTRB(box.Left+P(46),box.Top+P(24),box.Right-P(97),box.Bottom-P(1));
                if(ink.Width>0 && ink.Height>0 && new Rectangle(Point.Empty,bitmap.Size).Contains(ink))
                {
                    var read=rec.Recognize(bitmap,ink,box,prePadded:true);
                    entry.BuyerNudge=read.Confidence>=.70 && ConversationContext.Nudge(read.RawText);
                }
            }
            entry.LatestCountdownSeconds = row.CountdownSeconds;
            entry.CountdownReadAt = row.CountdownSeconds.HasValue ? now : null;
            entry.IsCurrentlyOpenInHeader = entry.HasOpened = selected;
            entry.LastSeenFrame = frame;
            entry.LastSeenAt = now;
            entry.Status = selected ? "active_open" : "queued_pending";
            if (created)
            {
                _entries.Add(entry);
                added.Add(entry.ToSnapshot());
                WriteEvent("enqueued",frame,now,store,entry.ToSnapshot(),alert);
            }
            else if (bound) WriteEvent("selected_pending_bound",frame,now,store,entry.ToSnapshot(),alert);
        }
        var active = ActiveQueue;
        bool missing = (alert.TodayReceptionTabHasBadge || alert.ActiveStoreTabHasCountdown) &&
            pending.Length == 0 && active.Count == 0 && buyer != true;
        return new(frame, store, pending.Length, added.Count, cleared,
            alert with { HasOffscreenPendingWarning=missing }, active, added);
    }

    // A sidebar-only seed has never owned a conversation or a draft. Bind it
    // once to the row just opened, using only this frame's customer data.
    internal bool BindSelectedPending(long? seq, Rectangle clicked, long frame, DateTimeOffset now,
        VisualCustomerIdentity id, IReadOnlyList<VisualSidebarCustomer> rows, ContinuityStepResult continuity)
    {
        if (id.Basis == "current_chat") return false;
        if (id.Status != "resolved_visual_customer" || id.StoreName == "unknown_store" ||
            id.VisualCustomerKey is not { Length: > 0 } key || id.HighlightedRowCount != 1 ||
            id.MatchedSidebarRow is not { IsHighlighted:true, InPendingSection:true } row ||
            (seq.HasValue && row.RowBounds != clicked) || (row.Preview & 0x7FFF_FFFF_FFFF_FFFFUL) == 0 ||
            rows.Count(r => r.InPendingSection && r.Preview == row.Preview) != 1 ||
            continuity.ActiveChatTailIsBuyer != true ||
            continuity.LastBuyerAnchor is not { TailIsBuyer:true } anchor ||
            anchor.ObservedFrameSequence != frame || anchor.VisualCustomerKey != key ||
            _parkedHandoffAnchors.ContainsKey(key)) return false;

        var seed = _entries.FirstOrDefault(e => e.Status == "queued_pending" && !e.HasOpened &&
            (!seq.HasValue || e.QueueSeq == seq) && e.Token.StoreName == id.StoreName &&
            e.LatestRowBounds == row.RowBounds && e.LastSeenFrame == frame - 1 && e.Preview == row.Preview);
        if (seed is null || seed.ParkedBuyerAnchorId != null ||
            now < seed.LastSeenAt || now - seed.LastSeenAt > TimeSpan.FromSeconds(10) ||
            _parkedHandoffAnchors.ContainsKey(seed.Token.VisualCustomerKey) ||
            _entries.Any(e => e != seed && (e.Status is "queued_pending" or "active_open") &&
                e.Token.StoreName == id.StoreName && (e.Token.VisualCustomerKey == key ||
                e.Preview == row.Preview && e.LastSeenFrame == frame - 1))) return false;

        seed.Token = new CustomerIdentityToken(id.StoreName, key, row.Avatar.ShortHash,
            Convert.ToHexString(row.Avatar.Cells48), row.Avatar.IsDistinct, id.HeaderFirstChar,
            CustomerIdentityResolver.DisplayNickname(id.HeaderNicknameRaw, row.RawNickname,
                id.HeaderFirstChar, row.Avatar.ShortHash));
        seed.Cells48 = row.Avatar.Cells48.ToArray();
        seed.HasOpened = true;
        WriteEvent("selected_pending_bound", frame, now, id.StoreName, seed.ToSnapshot(), null);
        return true;
    }

    public InboundQueueStepResult ObserveFrame(
        string runId,
        long frameSequence,
        DateTimeOffset capturedAt,
        Bitmap? bitmap,
        int dpi,
        PaddleOcrRecEngine? recEngine,
        VisualCustomerIdentity? identity,
        IReadOnlyList<VisualSidebarCustomer>? sidebarRows = null,
        bool? activeChatTailIsBuyer = null,
        CustomerTailAnchor? activeLastBuyerAnchor = null, bool supplement=false)
    {
        var storeName = identity?.StoreName ?? "unknown_store";
        var rows = sidebarRows ?? identity?.SidebarRows ?? [];
        var globalAlert = bitmap is not null
            ? DetectGlobalPendingAlert(bitmap, dpi, recEngine)
            : new GlobalPendingAlert(false, false, null, false);

        if (string.IsNullOrWhiteSpace(storeName) || storeName == "unknown_store")
        {
            return new(frameSequence, storeName, 0, 0, 0, globalAlert, ActiveQueue, []);
        }

        if (identity?.Basis == "current_chat")
            return ObserveCurrent(frameSequence,capturedAt,identity,rows,globalAlert,activeChatTailIsBuyer,activeLastBuyerAnchor,supplement,bitmap,dpi,recEngine);

        string? openCustomerKey = identity?.Status == "resolved_visual_customer" ? identity.VisualCustomerKey : null;

        // A persistent sidebar dot is not a new turn. Only reopen on a new signal,
        // never on a tab switch, viewport movement or a ticking countdown alone.
        foreach (var old in _entries.Where(e => e.ParkedBuyerAnchorId != null && e.Token.StoreName == storeName))
        {
            var row = FindMatchingSidebarRow(old, rows);
            if (row == null) continue;
            if (!row.InPendingSection) { old.LightWentOff = true; continue; }
            if (openCustomerKey != null && IsSameCustomer(old, identity!) &&
                (activeChatTailIsBuyer == false || activeLastBuyerAnchor?.AnchorId == old.ParkedBuyerAnchorId))
                continue;
            bool reset = row.HasCountdown && row.CountdownSeconds > old.LatestCountdownSeconds + 10;
            if (row.CountdownSeconds.HasValue) old.LatestCountdownSeconds = row.CountdownSeconds;
            bool changed = row.Preview != 0 && old.Preview != 0 &&
                System.Numerics.BitOperations.PopCount(row.Preview ^ old.Preview) >= 5;
            if (!old.LightWentOff && !reset && !changed)
            {
                // Only a navigation miss may get this extra look. Reuse the sequence
                // so dispatch retains its hard attempt cap. Never wake human drafts.
                if (old.VisibleRetryAfter is not { } due || capturedAt < due ||
                    old.Status != "parked_handoff" || old.ParkedBuyerAnchorId != "__unverified__" ||
                    !old.Token.AvatarIsDistinct ||
                    _entries.Any(e => e != old && e.Token.StoreName == storeName &&
                        (e.Status is "active_open" or "queued_pending" || e.ParkedBuyerAnchorId != null) &&
                        MatchesRow(e, row))) continue;
                old.VisibleRetryAfter = null;
                old.Status = "queued_pending";
                old.ParkedBuyerAnchorId = null;
                _parkedHandoffAnchors.Remove(old.Token.VisualCustomerKey);
                WriteEvent("relocation_visible_retry", frameSequence, capturedAt, storeName, old.ToSnapshot(), globalAlert);
                continue;
            }
            _parkedHandoffAnchors.Remove(old.Token.VisualCustomerKey);
            if (openCustomerKey != null && IsSameCustomer(old, identity!)) _parkedHandoffAnchors.Remove(openCustomerKey);
            old.ParkedBuyerAnchorId = null;
        }

        // Header and sidebar avatar hashes can differ slightly. Lift all matching parked aliases
        // only on a positively observed newer buyer turn, never on a stale badge alone.
        if (openCustomerKey is not null && activeChatTailIsBuyer == true && activeLastBuyerAnchor is not null)
        {
            foreach (var entry in _entries.Where(e => e.ParkedBuyerAnchorId is not null &&
                         !e.RelocationExhausted && e.VisibleRetryAfter == null &&
                         (e.ParkedBuyerAnchorId != "__unverified__" || activeLastBuyerAnchor.ObservedAt > e.LastSeenAt.AddMinutes(2)) &&
                         e.ParkedBuyerAnchorId != activeLastBuyerAnchor.AnchorId &&
                         e.Token.StoreName == storeName && IsSameCustomer(e, identity!)))
            {
                _parkedHandoffAnchors.Remove(entry.Token.VisualCustomerKey);
                _parkedHandoffAnchors.Remove(openCustomerKey);
                entry.ParkedBuyerAnchorId = null;
                entry.Status = "cleared_replied";
            }
        }

        // If the open customer has a parked handoff anchor, check whether a NEW buyer message arrived to lift parking!
        if (openCustomerKey is not null && activeLastBuyerAnchor is not null &&
            _parkedHandoffAnchors.TryGetValue(openCustomerKey, out var parkedAnchorId) &&
            parkedAnchorId != "__unverified__" && activeChatTailIsBuyer == true &&
            !string.Equals(parkedAnchorId, activeLastBuyerAnchor.AnchorId, StringComparison.Ordinal))
        {
            _parkedHandoffAnchors.Remove(openCustomerKey);
            foreach (var pe in _entries.Where(e => e.Status == "parked_handoff" && e.Token.VisualCustomerKey == openCustomerKey))
                pe.Status = "cleared_replied";
        }

        int clearedCount = 0;

        // 1. Update existing active entries from visible sidebar rows + open header state
        foreach (var entry in _entries.Where(e => e.Status is "queued_pending" or "active_open").ToArray())
        {
            if (!string.Equals(entry.Token.StoreName, storeName, StringComparison.Ordinal))
                continue;

            var matchedRow = FindMatchingSidebarRow(entry, rows);
            bool isOpenNow = openCustomerKey is not null && IsSameCustomer(entry, identity!);

            if (matchedRow is not null)
            {
                entry.LatestRowBounds = matchedRow.RowBounds;
                entry.LastSeenFrame = frameSequence;
                entry.LastSeenAt = capturedAt;
                if (matchedRow.Preview != 0) entry.Preview = matchedRow.Preview;
                // A vanished countdown must not be reset to its last value on every new frame.
                if (matchedRow.CountdownSeconds.HasValue)
                {
                    entry.LatestCountdownSeconds = matchedRow.CountdownSeconds;
                    entry.CountdownReadAt = capturedAt;
                }
                if (matchedRow.InPendingSection)
                    entry.SignalKind = ClassifySignalKind(matchedRow);
            }

            bool previousOpen = entry.IsCurrentlyOpenInHeader;
            entry.IsCurrentlyOpenInHeader = isOpenNow;

            // Case A: Currently open in chat window
            if (isOpenNow && identity is not null)
            {
                entry.HasOpened = true;
                // Upgrade token with crisp header-verified VisualCustomerKey & FirstVisibleChar so InboundQueue
                // and customer-messages.jsonl share the exact same key!
                if (!string.IsNullOrEmpty(identity.VisualCustomerKey))
                {
                    entry.Token = entry.Token with
                    {
                        VisualCustomerKey = identity.VisualCustomerKey,
                        FirstVisibleChar = !string.IsNullOrEmpty(identity.HeaderFirstChar)
                            ? identity.HeaderFirstChar
                            : entry.Token.FirstVisibleChar,
                        RawNickname = CustomerIdentityResolver.DisplayNickname(identity.HeaderNicknameRaw,
                            identity.MatchedSidebarRow?.RawNickname ?? entry.Token.RawNickname,
                            identity.HeaderFirstChar, entry.Token.AvatarShortHash)
                    };
                }

                if (activeChatTailIsBuyer == false)
                {
                    // Merchant or robot has replied at the bottom of the open chat -> this queued item is answered!
                    entry.Status = "cleared_replied";
                    entry.ParkedBuyerAnchorId = activeLastBuyerAnchor?.AnchorId ?? "__answered__";
                    _parkedHandoffAnchors[entry.Token.VisualCustomerKey] = entry.ParkedBuyerAnchorId;
                    clearedCount++;
                    WriteEvent("cleared_replied", frameSequence, capturedAt, storeName, entry.ToSnapshot(), globalAlert);
                    continue;
                }

                if (entry.Status == "queued_pending")
                {
                    entry.Status = "active_open";
                    WriteEvent("active_open", frameSequence, capturedAt, storeName, entry.ToSnapshot(), globalAlert);
                }
                continue;
            }

            // Case B: Not currently open in header, visible in sidebar, and its pending light (red dot / countdown) is gone
            if (matchedRow is not null && !matchedRow.InPendingSection)
            {
                entry.Status = "cleared_replied";
                clearedCount++;
                WriteEvent("cleared_sidebar_light_off", frameSequence, capturedAt, storeName, entry.ToSnapshot(), globalAlert);
            }
        }

        // 2. Collect all currently pending visible sidebar rows and order simultaneous newcomers deterministically:
        //    smaller remaining countdown seconds first (arrived earlier), then bottom-to-top for red-dot rows!
        var pendingRows = rows
            .Where(r => r.InPendingSection)
            .OrderBy(r => r.CountdownSeconds.HasValue ? 0 : 1)
            .ThenBy(r => r.CountdownSeconds ?? int.MaxValue)
            .ThenByDescending(r => r.RowBounds.Top)
            .ToArray();

        var newlyEnqueued = new List<InboundQueueEntry>();

        foreach (var row in pendingRows)
        {
            bool isOpen = openCustomerKey is not null && identity is not null &&
                (ReferenceEquals(row, identity.MatchedSidebarRow) ||
                 (row.IsHighlighted && identity.HeaderAvatar is not null &&
                  BlurryDistance(row.Avatar.Cells48, identity.HeaderAvatar.Cells48) <= CustomerIdentityResolver.MaxSelectedAvatarDistance));

            var resolvedFirstChar = isOpen && !string.IsNullOrEmpty(identity!.HeaderFirstChar)
                ? identity.HeaderFirstChar
                : row.FirstVisibleChar;
            var resolvedRawNick = isOpen && !string.IsNullOrEmpty(identity!.HeaderNicknameRaw)
                ? identity.HeaderNicknameRaw
                : row.RawNickname;
            var vKey = isOpen && !string.IsNullOrEmpty(openCustomerKey)
                ? openCustomerKey
                : CustomerIdentityResolver.BuildVisualKey(storeName, row.Avatar.ShortHash);

            // Skip if parked for human handoff on the same buyer tail
            if (_parkedHandoffAnchors.ContainsKey(vKey))
                continue;
            if (_entries.Any(e => e.ParkedBuyerAnchorId is not null &&
                    e.Token.StoreName == storeName && MatchesRow(e, row)))
                continue;

            // Skip if already tracked in active queue
            var existing = _entries.FirstOrDefault(e =>
                e.Status is "queued_pending" or "active_open" &&
                string.Equals(e.Token.StoreName, storeName, StringComparison.Ordinal) &&
                MatchesRow(e, row));
            if (existing is not null)
                continue;

            // If already open and tail is NOT a buyer message (already replied), don't enqueue stale badge
            bool answeredOnArrival = isOpen && activeChatTailIsBuyer == false;
            var token = new CustomerIdentityToken(
                storeName,
                vKey,
                row.Avatar.ShortHash,
                Convert.ToHexString(row.Avatar.Cells48),
                row.Avatar.IsDistinct,
                resolvedFirstChar,
                CustomerIdentityResolver.DisplayNickname(resolvedRawNick, row.RawNickname, resolvedFirstChar, row.Avatar.ShortHash));

            var seq = answeredOnArrival ? 0 : ++_nextQueueSeq;
            var status = isOpen ? "active_open" : "queued_pending";
            var created = new MutableEntry
            {
                QueueSeq = seq,
                Token = token,
                Cells48 = row.Avatar.Cells48.ToArray(),
                SignalKind = ClassifySignalKind(row),
                Preview = row.Preview,
                InitialCountdownSeconds = row.CountdownSeconds,
                LatestCountdownSeconds = row.CountdownSeconds,
                CountdownReadAt = row.CountdownSeconds.HasValue ? capturedAt : null,
                FirstSeenFrame = frameSequence,
                FirstSeenAt = capturedAt,
                LastSeenFrame = frameSequence,
                LastSeenAt = capturedAt,
                LatestRowBounds = row.RowBounds,
                IsCurrentlyOpenInHeader = isOpen,
                HasOpened = isOpen,
                Status = status
            };

            _entries.Add(created);
            if (answeredOnArrival)
            {
                created.Status = "cleared_replied";
                created.ParkedBuyerAnchorId = activeLastBuyerAnchor?.AnchorId ?? "__answered__";
                continue;
            }
            var snap = created.ToSnapshot();
            newlyEnqueued.Add(snap);
            WriteEvent("enqueued", frameSequence, capturedAt, storeName, snap, globalAlert);
        }

        var activeSnapshot = ActiveQueue;
        bool offscreenWarn = (globalAlert.TodayReceptionTabHasBadge || globalAlert.ActiveStoreTabHasCountdown) &&
            pendingRows.Length == 0 &&
            activeSnapshot.Count == 0 &&
            activeChatTailIsBuyer != true;

        var finalAlert = globalAlert with { HasOffscreenPendingWarning = offscreenWarn };
        if (offscreenWarn != _lastOffscreenWarning)
        {
            _lastOffscreenWarning = offscreenWarn;
            if (offscreenWarn)
                WriteEvent("offscreen_pending_warning", frameSequence, capturedAt, storeName, null, finalAlert);
        }

        return new InboundQueueStepResult(
            frameSequence,
            storeName,
            pendingRows.Length,
            newlyEnqueued.Count,
            clearedCount,
            finalAlert,
            activeSnapshot,
            newlyEnqueued);
    }

    internal static GlobalPendingAlert DetectGlobalPendingAlert(Bitmap bitmap, int dpi, PaddleOcrRecEngine? recEngine)
    {
        int P(int px) => ListenerVision.Scale(px, dpi);
        var full = new Rectangle(Point.Empty, bitmap.Size);

        // 1. "今日接待" tab red unread badge box (around x=72..112, y=174..200) & "待办" tab red badge box (around x=192..234, y=174..200)
        var todayTabBadgeBox = Rectangle.Intersect(full, new Rectangle(P(72), P(174), P(40), P(26)));
        bool todayBadge = todayTabBadgeBox.Width >= P(8) && todayTabBadgeBox.Height >= P(8) &&
            ListenerVision.FindBadges(bitmap, todayTabBadgeBox, dpi).Count > 0;

        var todoTabBadgeBox = Rectangle.Intersect(full, new Rectangle(P(192), P(174), P(42), P(26)));
        bool todoBadge = todoTabBadgeBox.Width >= P(8) && todoTabBadgeBox.Height >= P(8) &&
            ListenerVision.FindBadges(bitmap, todoTabBadgeBox, dpi).Count > 0;

        // 2. Active top-left store tab ("172秒后超时 1" sits at x=4..158, y=4..38 when a conversation in Store 1 is timing out)
        var storeTabBox = Rectangle.Intersect(full, new Rectangle(P(4), P(4), P(156), P(34)));
        bool storeHasRed = storeTabBox.Width >= P(20) &&
            (CustomerIdentityResolver.HasCountdownRed(bitmap, storeTabBox, dpi) ||
             ListenerVision.FindBadges(bitmap, storeTabBox, dpi).Count > 0);
        int? storeSec = storeHasRed ? CustomerIdentityResolver.TryReadCountdownSeconds(bitmap, storeTabBox, recEngine, dpi) : null;

        return new GlobalPendingAlert(todayBadge, storeHasRed, storeSec, false, todoBadge);
    }

    private static string ClassifySignalKind(VisualSidebarCustomer row) =>
        row.HasCountdown && row.HasAvatarRedDot ? "both"
        : row.HasCountdown ? "countdown_red"
        : "avatar_red_dot";

    private static VisualSidebarCustomer? FindMatchingSidebarRow(MutableEntry entry, IReadOnlyList<VisualSidebarCustomer> rows)
    {
        var candidates = rows
            .Select(r => (Row: r, Dist: BlurryDistance(entry.Cells48, r.Avatar.Cells48)))
            .Where(x => x.Dist <= CustomerIdentityResolver.MaxStrongAvatarDistance)
            .OrderBy(x => x.Dist)
            .ToArray();

        if (candidates.Length == 0)
            return null;
        if (candidates.Length >= 2 && (candidates[1].Dist - candidates[0].Dist) < 6.0)
            return null; // Ambiguous twin avatar in sidebar -> do not guess row bounds
        return candidates[0].Row;
    }

    private static bool MatchesRow(MutableEntry entry, VisualSidebarCustomer row) =>
        BlurryDistance(entry.Cells48, row.Avatar.Cells48) <= CustomerIdentityResolver.MaxStrongAvatarDistance;

    private static bool IsSameCustomer(MutableEntry entry, VisualCustomerIdentity identity)
    {
        if (string.Equals(entry.Token.VisualCustomerKey, identity.VisualCustomerKey, StringComparison.Ordinal))
            return true;
        if (identity.HeaderAvatar is null)
            return false;
        return BlurryDistance(entry.Cells48, identity.HeaderAvatar.Cells48) <=
            (entry.Token.AvatarIsDistinct ? CustomerIdentityResolver.MaxSelectedAvatarDistance : 5);
    }

    private static double BlurryDistance(byte[] a, byte[] b)
    {
        if (a.Length != 48 || b.Length != 48) return 999.0;
        double sumSq = 0;
        for (int i = 0; i < 48; i++)
        {
            int d = a[i] - b[i];
            sumSq += d * d;
        }
        return Math.Sqrt(sumSq / 48.0);
    }


    private void WriteEvent(string eventKind, long frameSeq, DateTimeOffset at, string store,
        InboundQueueEntry? entry, GlobalPendingAlert? alert)
    {
        _writer?.WriteLine(JsonSerializer.Serialize(new
        {
            eventKind,
            frameSequence = frameSeq,
            observedAt = at,
            storeName = store,
            activeQueueCount = _entries.Count(e => e.Status is "queued_pending" or "active_open"),
            entry,
            globalAlert = alert
        }, Json));
    }

    public void Dispose() => _writer?.Dispose();
}
